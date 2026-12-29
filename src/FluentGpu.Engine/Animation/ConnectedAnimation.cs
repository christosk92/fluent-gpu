using System;
using System.Collections.Generic;
using FluentGpu.Foundation;
using FluentGpu.Scene;

namespace FluentGpu.Animation;

/// <summary>
/// Connected animation / shared-element (Hero) transitions (backdrop-effects-animation.md §5.4/§5.6/§5.9). A node
/// tagged with a shared key (<see cref="FluentGpu.Dsl.Element.MorphId"/>) flies its album-art image from the rect it
/// occupied on the LEAVING route to the rect it occupies on the ARRIVING route — drawn as an overlay above all page
/// content. Route transitions remain free of inner layout scissors; an opt-in local morph can instead carry its effective
/// ancestor crop through the flight so clipped header media is never resurrected outside its visible band.
///
/// Lifecycle: a node is registered by the reconciler (<see cref="NoteTagged"/>) and its laid-out rect + image are
/// remembered each frame (<see cref="Tick65"/>, phase 6.5, Bounds valid). A source snapshot is captured either at
/// click (<see cref="Begin"/>, forward nav) or on the source's unmount (<see cref="NoteUntagged"/>, reverse nav).
/// When a like-tagged node is live + laid out on the new route, <see cref="Tick65"/> seeds an overlay that springs
/// from the source rect to the dest rect; <see cref="Settle"/> retires it (revealing the real dest) once it arrives.
///
/// The single-slot-per-key snapshot supersedes on a second capture (releasing the prior pin); an unclaimed snapshot
/// expires after <see cref="MaxPendingAge"/> frames (fast nav-away / a dest that never mounts) — never leaking a pin.
/// Under reduced motion the whole thing degrades to the instant swap (no capture, no fly).
/// </summary>
/// <summary>How a connected-animation fly travels: a critically-damped (or springy) SPRING, or an EASED curve with any
/// <see cref="EasingSpec"/> — a named easing OR a custom cubic-bézier (<c>EasingSpec.CubicBezier(x1,y1,x2,y2)</c>) — over
/// a fixed duration. Set on <see cref="ConnectedAnimation.FlyMotion"/> (a tunable motion token).</summary>
public readonly struct ConnectedMotion
{
    public readonly bool IsSpring;
    public readonly SpringParams Spring;
    public readonly EasingSpec Easing;
    public readonly float DurationMs;

    private ConnectedMotion(bool spring, SpringParams sp, EasingSpec e, float dur) { IsSpring = spring; Spring = sp; Easing = e; DurationMs = dur; }

    /// <summary>A spring fly (velocity-continuous on interruption). Default uses a critically-damped 0.40s response.</summary>
    public static ConnectedMotion Springy(in SpringParams spring) => new(true, spring, default, 0f);
    /// <summary>An eased fly with a custom curve (named or cubic-bézier) over <paramref name="durationMs"/>.</summary>
    public static ConnectedMotion Eased(EasingSpec easing, float durationMs) => new(false, default, easing, durationMs);
    public static ConnectedMotion Default => Springy(SpringParams.FromResponse(0.32f, 1.0f));   // critically damped — smooth, no overshoot; tightened from 0.40s so a long Home→Detail fly settles into place instead of sailing
}

/// <summary>A one-shot connected-animation capture. The legacy string-only trigger continues to use the host's global
/// motion token; this request lets a local shared-layout transition choose its own motion without retuning route flies.
/// <paramref name="PreserveSourceOpacity"/> keeps a visibly-present source continuous during an in-page morph instead of
/// replaying the route-navigation materialize fade. <paramref name="EnableClipAnimation"/> carries the source's effective
/// ancestor clip into the overlay and eases it toward the destination clip, matching TransitionHelper's clip animation.</summary>
public readonly record struct ConnectedTransitionRequest(
    string Key,
    ConnectedMotion Motion,
    bool PreserveSourceOpacity = false,
    bool EnableClipAnimation = false)
{
    /// <summary>For an eased fly to a scrolling or scaling target, follow its visual bounds on the
    /// original timeline. Springs and clip morphs continue to use velocity-preserving retargeting.</summary>
    public bool FollowDestination { get; init; }
}

public sealed class ConnectedAnimation
{
    private readonly SceneStore _scene;
    private readonly AnimEngine _anim;
    private readonly ImageCache _images;

    // A live shared-element participant: its key + last-laid-out world rect/image (the reverse-capture source data).
    private struct Tag { public string Key; public RectF Rect; public bool HasRect; public int ImageId; public CornerRadius4 Corners; public byte Fit; }
    private readonly Dictionary<NodeHandle, Tag> _tagged = new();

    // Single-slot-per-key source snapshot awaiting a dest on the new route.
    private struct Snapshot
    {
        public RectF Rect;
        public int ImageId;
        public CornerRadius4 Corners;
        public byte Fit;
        public NodeHandle Source;
        public int Age;
        public float Opacity;
        public ConnectedMotion Motion;
        public bool PreserveSourceOpacity;
        public bool OwnsPin;
        public bool RestoreTaggedOnExpire;
        public RectF VisibleRect;
        public bool AnimateClip;
        public bool FollowDestination;
    }
    private readonly Dictionary<string, Snapshot> _pending = new();
    private readonly HashSet<string> _freshlyCaptured = new();   // keys captured by Begin() this frame ⇒ suppress the source's own NoteUntagged reverse-capture

    // In-flight overlay flies. Keyed so every live node carrying the key stays hidden under the overlay until it lands.
    // SrcCorners→DestCorners morph the rounding over the fly (a circular artist cover squaring into a card slot); Sx0 is
    // the seed scale, so the morph progress tracks the spring (1 at the source, 0-radius-delta at the dest).
    private struct Flight
    {
        public NodeHandle Overlay;
        public NodeHandle Dest;
        public string Key;
        public int ImageId;
        public int Age;
        public CornerRadius4 SrcCorners, DestCorners;
        public float Sx0, Sy0, Tx0, Ty0;
        public float LastDx, LastM11;
        public bool HasLast;
        public RectF DestRect;
        public RectF DestClip;
        public int DetSlot;
        public ConnectedMotion Motion;
        public bool AnimateClip;
        public bool FollowDestination;
    }
    private readonly List<Flight> _flights = new();
    // The detached rebuild (DetachedFly): the fly renders as a DetachedAnimSlab snapshot (SceneRecorder.RecordDetached)
    // instead of a live overlay node. Default off → the proven live-overlay path is unchanged (every existing gate holds).
    private readonly DetachedAnimSlab _detached = new();
    private bool _detachedFly => DetachedFly;
    private const int MaxFlightFrames = 240;   // defensive: force-retire a wedged fly (~4s) so an overlay can never get stuck

    // Reused scratch (alloc-free steady state): keys/nodes touched this frame.
    private readonly List<NodeHandle> _scratchNodes = new();
    private readonly List<string> _scratchKeys = new();

    private const int MaxPendingAge = 30;   // frames a snapshot waits for its dest before expiring (~0.5s — the detail
                                            // page's skeleton reserves a tagged cover slot immediately, so the dest mounts fast)
    private const float RevealMs = 180f;    // dest cross-fade-in once the overlay lands (stretched to match the calm fly)
    private const float FadeInMs = 220f;    // overlay materialize-in — paced to the ~0.7s spring so the cover breathes in

    /// <summary>The fly motion (a tunable "motion token" the theme/app can set) — a SPRING or an EASED curve with a
    /// custom <see cref="EasingSpec"/> + duration. Default: the CALM glide — an emphasized-decelerate bézier over
    /// 520 ms: a brisk (but not snappy) launch that covers most of the distance early, then a LONG soft ease-out so the
    /// cover settles gently into place. No bounce, no sluggish spring wind-up, no 300 ms mechanical snap.
    /// Set <c>FlyMotion = ConnectedMotion.Springy(...)</c> / <c>Eased(...)</c> to retune.</summary>
    public ConnectedMotion FlyMotion { get; set; } = ConnectedMotion.Eased(EasingSpec.CubicBezier(0.30f, 0.00f, 0.12f, 1.00f), 520f);

    /// <summary>OS / theme reduced-motion gate: when true, capture + fly are skipped (instant swap), per §5.9.</summary>
    public bool ReducedMotion { get; set; }

    /// <summary>Render the fly as a <see cref="DetachedAnimSlab"/> snapshot instead of a live overlay node (a runtime
    /// property, set in code; default off keeps the proven live-overlay path).</summary>
    public bool DetachedFly { get; set; }

    private static bool MorphLog => FluentGpu.Hosting.EngineSwitches.MorphLog;   // `--fg morph`

    public ConnectedAnimation(SceneStore scene, AnimEngine anim, ImageCache images)
    {
        _scene = scene; _anim = anim; _images = images;
    }

    /// <summary>The host keeps painting while a fly is in flight or a snapshot is waiting for its dest.</summary>
    public bool HasActive => _flights.Count > 0 || _pending.Count > 0 || _detached.HasActive;

    /// <summary>The detached-snapshot slab the flag-gated rebuild renders the fly through (SceneRecorder.RecordDetached).</summary>
    public DetachedAnimSlab Detached => _detached;

    /// <summary>Probe/diagnostic only: the first live shared-element key currently registered (preferring a <c>pl:</c>
    /// key — the preview-path detail). Lets a harness trigger a REAL Hero fly without knowing the catalog data. Null if none.</summary>
    public string? FirstTaggedKey
    {
        get
        {
            string? any = null;
            foreach (var kv in _tagged)
            {
                if (!_scene.IsLive(kv.Key)) continue;
                var k = kv.Value.Key;
                if (k.StartsWith("pl:", System.StringComparison.Ordinal)) return k;
                any ??= k;
            }
            return any;
        }
    }

    /// <summary>Spatial span-reuse scoping (scene-memory.md): collect the scene nodes whose ancestor-chain spans could go
    /// stale while a connected-animation fly or a pending capture is live. A fly HIDES/REVEALS its dest anchor (toggling
    /// <see cref="NodeFlags.Visible"/>) and PINS its source, so exactly those anchors' ancestor chains must be blocked from
    /// span reuse — the recorder then keeps the rest of the tree reusing while a Hero fly is in flight (no whole-canvas
    /// re-record). Clears <paramref name="into"/> first; alloc-free in steady state (no flights / no pending).</summary>
    public void CollectReuseBlockRoots(List<NodeHandle> into)
    {
        into.Clear();
        for (int i = 0; i < _flights.Count; i++)
        {
            var d = _flights[i].Dest;
            if (!d.IsNull && _scene.IsLive(d)) into.Add(d);
        }
        foreach (var kv in _pending)
        {
            var s = kv.Value.Source;
            if (!s.IsNull && _scene.IsLive(s)) into.Add(s);
        }
    }

    /// <summary>Probe/diagnostic only: collect the distinct live <c>pl:</c> shared-element keys (the home cards), so a
    /// harness can fly to several DIFFERENT (uncached) detail pages to measure the cold-mount-plus-fly cost.</summary>
    public void CollectTaggedKeys(System.Collections.Generic.List<string> into)
    {
        into.Clear();
        foreach (var kv in _tagged)
        {
            if (!_scene.IsLive(kv.Key)) continue;
            var k = kv.Value.Key;
            if (k.StartsWith("pl:", System.StringComparison.Ordinal) && k.Length > 3 && !into.Contains(k)) into.Add(k);
        }
    }

    // ── tagging (reconciler-driven) ──────────────────────────────────────────────────────────────
    /// <summary>Register a node as a shared-element participant for <paramref name="key"/> (its <c>MorphId</c>).</summary>
    public void NoteTagged(NodeHandle node, string key)
    {
        if (_tagged.TryGetValue(node, out var t))
        {
            if (t.Key == key) return;   // already tagged with this key
            // REASSIGNED to a different shared element on a REUSED node: the detail shell serves successive routes, so its
            // ONE cover node re-tags (album:A → album:B / a sidebar nav to another playlist) every navigation. A fly still
            // in flight under the OLD key is culling this node (Visible cleared + Opacity 0, re-applied each frame by
            // Tick65) — but Settle restores visibility BY KEY, so once the node carries the new key that old flight's
            // restore can never match it again and it stays record-culled forever: a permanently BLANK cover (only its
            // sibling shimmer paints). Release the cull now; Tick65 re-applies it under the new key next frame iff a fly
            // for `key` is genuinely in flight.
            ReleaseCull(node);
        }
        _tagged[node] = new Tag { Key = key };
    }

    // Undo a fly-cull (NodeFlags.Visible cleared + Opacity 0) left on a node whose shared-element key is being reassigned.
    // Guarded on the Visible flag: a normal (un-culled) re-tag must never stomp a live opacity value — only this animation
    // clears a content node's Visible, so Visible==0 on a tagged node means our own cull and nothing else.
    private void ReleaseCull(NodeHandle node)
    {
        if (!_scene.IsLive(node) || (_scene.Flags(node) & NodeFlags.Visible) != 0) return;
        _scene.SetFlagBits(node, NodeFlags.Visible);
        _scene.Paint(node).Opacity = 1f;
        _scene.Mark(node, NodeFlags.PaintDirty);
    }

    /// <summary>KeepAlive parked / un-parked a node. Reverse-fly capture on park is deferred to Phase 6 (capturing every
    /// parked tagged node on a forward nav floods the registry with snapshots that have no dest); for now this is a no-op.</summary>
    public void OnNodeParked(NodeHandle node, bool parked) { }

    /// <summary>The node is LEAVING the live route — freed (unmount, <paramref name="removeTag"/> = true) or parked by
    /// KeepAlive (<paramref name="removeTag"/> = false, the node stays a participant for when it un-parks). For a reverse
    /// transition (Back) this captures the node's remembered rect as a source snapshot so its art can fly back to the
    /// like-tagged dest on the route we are returning to — unless this key was just captured by <see cref="Begin"/>
    /// (the forward path owns it) or motion is reduced.</summary>
    public void CaptureOnLeave(NodeHandle node, bool removeTag)
    {
        if (removeTag) _tagged.Remove(node);   // cleanup; reverse-fly capture (Back) is Phase 6
    }

    // ── forward capture at click (app, before the nav route write) ───────────────────────────────
    /// <summary>Snapshot the live source tagged with <paramref name="key"/> just before navigation, so its art can fly
    /// to the dest on the new route. No-op under reduced motion or if no live source carries an image.</summary>
    public void Begin(string key) => Begin(new ConnectedTransitionRequest(key, FlyMotion));

    /// <summary>Capture a source with request-local motion. If the same key is already flying, its presented overlay becomes
    /// the new source so a threshold reversal starts where the cover is instead of snapping to either endpoint. That start is
    /// the UI's view of the overlay: exact while the UI owns its rows, but the last imported compositor pose once the render
    /// thread owns them. The reversal is a fresh instance, which the render thread does not re-base, so a render-owned cover
    /// can start a frame or two behind the pixels on screen.</summary>
    public void Begin(ConnectedTransitionRequest request)
    {
        if (ReducedMotion || string.IsNullOrEmpty(request.Key)) return;
        ConnectedMotion motion = NormalizeMotion(request.Motion);
        bool follow = request.FollowDestination && !motion.IsSpring && !request.EnableClipAnimation;
        if (TryCaptureFlight(request.Key, motion, follow, out Snapshot interrupted))
        {
            interrupted.FollowDestination = follow && !interrupted.AnimateClip;
            Register(request.Key, interrupted);
            _freshlyCaptured.Add(request.Key);
            return;
        }

        foreach (var kv in _tagged)
        {
            if (kv.Value.Key != request.Key || !_scene.IsLive(kv.Key)) continue;
            ref NodePaint p = ref _scene.Paint(kv.Key);
            if (p.ImageId == 0) continue;
            var sr = follow ? VisualBounds(kv.Key) : _scene.AbsoluteRect(kv.Key);
            if (MorphLog) System.Console.Error.WriteLine($"[morph] Begin key={request.Key} src node={kv.Key.Raw.Index} rect=({sr.X:0},{sr.Y:0},{sr.W:0},{sr.H:0}) img={p.ImageId}");
            Register(request.Key, new Snapshot
            {
                Rect = sr,
                ImageId = p.ImageId,
                Corners = follow ? RelativeCorners(kv.Key) : p.Corners,
                Fit = p.ImageFit,
                Source = kv.Key,
                Opacity = p.Opacity,
                Motion = motion,
                PreserveSourceOpacity = request.PreserveSourceOpacity,
                VisibleRect = request.EnableClipAnimation ? EffectiveVisibleRect(kv.Key) : RectF.Infinite,
                AnimateClip = request.EnableClipAnimation,
                FollowDestination = follow,
            });
            _freshlyCaptured.Add(request.Key);
            return;
        }
    }

    private ConnectedMotion NormalizeMotion(ConnectedMotion motion)
        => !motion.IsSpring && motion.DurationMs <= 0f ? FlyMotion : motion;

    private void Register(string key, Snapshot snap)
    {
        if (_pending.TryGetValue(key, out var old))
        {
            if (old.OwnsPin) _images.Unpin(new ImageHandle(old.ImageId));
            if (old.RestoreTaggedOnExpire) { SetTaggedVisible(key, true); SetTaggedOpacity(key, 1f, fade: false); }
        }
        if (!snap.OwnsPin)
        {
            _images.Pin(new ImageHandle(snap.ImageId));   // survive the source's synchronous unmount until the fly retires
            snap.OwnsPin = true;
        }
        _pending[key] = snap;
    }

    // A second Begin for an in-flight key is a reversal/retarget. Capture the overlay's presented rect (the UI's view: the
    // exact pixels when the UI owns the rows, the last imported compositor pose when the render thread does - see Begin),
    // transfer the existing image pin to a pending snapshot, and leave the old tagged endpoint culled until the new
    // destination mounts. The app flips its Flow.Show signal immediately after this call.
    private bool TryCaptureFlight(string key, ConnectedMotion requested, bool follow, out Snapshot snapshot)
    {
        for (int i = _flights.Count - 1; i >= 0; i--)
        {
            var f = _flights[i];
            if (f.Key != key || !_scene.IsLive(f.Overlay)) continue;
            MorphCorners(in f);
            ref NodePaint p = ref _scene.Paint(f.Overlay);
            float progress = FlightProgress(in f, in p.LocalTransform);
            snapshot = new Snapshot
            {
                Rect = PresentedRect(f.Overlay),
                ImageId = f.ImageId,
                Corners = follow && !f.AnimateClip ? RelativeCorners(f.Overlay) : p.Corners,
                Fit = p.ImageFit,
                Source = f.Dest,
                Opacity = p.Opacity,
                Motion = ScaleMotion(requested, progress),
                PreserveSourceOpacity = true,
                OwnsPin = true,
                RestoreTaggedOnExpire = true,
                VisibleRect = f.AnimateClip ? EffectiveVisibleRect(f.Overlay) : RectF.Infinite,
                AnimateClip = f.AnimateClip,
            };
            FreeFlight(in f);                         // pin deliberately transfers to snapshot
            _flights.RemoveAt(i);
            if (_flights.Count == 0) _scene.OverlayClip = RectF.Infinite;
            return true;
        }
        snapshot = default;
        return false;
    }

    private RectF PresentedRect(NodeHandle node)
    {
        ref RectF b = ref _scene.Bounds(node);
        var t = _scene.Paint(node).LocalTransform;
        float w = b.W * t.M11, h = b.H * t.M22;
        float cx = b.X + b.W * 0.5f + t.Dx, cy = b.Y + b.H * 0.5f + t.Dy;
        return new RectF(cx - w * 0.5f, cy - h * 0.5f, w, h);
    }

    private RectF VisualBounds(NodeHandle node)
    {
        ref RectF b = ref _scene.Bounds(node);
        return WorldTransform(node).TransformBounds(new RectF(0f, 0f, b.W, b.H));
    }

    // Recompose the recorder's node-local→window transform without allocating an ancestor list.
    private Affine2D WorldTransform(NodeHandle node)
    {
        NodeHandle parent = _scene.Parent(node);
        Affine2D world = parent.IsNull ? Affine2D.Identity : WorldTransform(parent);
        if (!parent.IsNull)
        {
            ref NodePaint pp = ref _scene.Paint(parent);
            world = world.Translate(pp.ChildShiftX, pp.ChildShiftY);
        }

        ref RectF b = ref _scene.Bounds(node);
        ref NodePaint p = ref _scene.Paint(node);
        world = world.Translate(b.X, b.Y);
        if (!p.LocalTransform.IsIdentity)
        {
            float ox = b.W * p.OriginX, oy = b.H * p.OriginY;
            world = world.Translate(ox, oy).Multiply(p.LocalTransform).Translate(-ox, -oy);
        }
        return world;
    }

    // The pixels a tagged node can actually contribute after every ancestor's presented extent / authored clip. A local
    // detail-header morph uses this instead of resurrecting the clipped portion in the unbounded overlay band.
    private RectF EffectiveVisibleRect(NodeHandle node)
    {
        if (!_scene.IsLive(node)) return default;
        RectF visible = VisualBounds(node);
        for (NodeHandle n = node; !n.IsNull; n = _scene.Parent(n))
        {
            ref NodePaint p = ref _scene.Paint(n);
            Affine2D world = WorldTransform(n);
            if ((_scene.Flags(n) & NodeFlags.ClipsToBounds) != 0)
            {
                ref RectF b = ref _scene.Bounds(n);
                float w = float.IsNaN(p.PresentedW) ? b.W : p.PresentedW;
                float h = float.IsNaN(p.PresentedH) ? b.H : p.PresentedH;
                visible = visible.Intersect(world.TransformBounds(new RectF(0f, 0f, w, h)));
            }
            if (!p.ClipRect.IsInfinite)
                visible = visible.Intersect(world.TransformBounds(p.ClipRect));
            if (visible.IsEmpty) break;
        }
        return visible;
    }

    // Map a window-space visible rectangle into an overlay's model-local space. `presented` is where the overlay's full
    // model box currently lands after FLIP; the normalized crop therefore survives translate/scale and reversal.
    private static RectF LocalClip(in RectF visible, in RectF presented, float modelW, float modelH)
    {
        if (visible.IsInfinite || presented.W <= 0f || presented.H <= 0f) return RectF.Infinite;
        float l = Math.Clamp((visible.X - presented.X) / presented.W, 0f, 1f) * modelW;
        float t = Math.Clamp((visible.Y - presented.Y) / presented.H, 0f, 1f) * modelH;
        float r = Math.Clamp((visible.Right - presented.X) / presented.W, 0f, 1f) * modelW;
        float b = Math.Clamp((visible.Bottom - presented.Y) / presented.H, 0f, 1f) * modelH;
        return RectF.FromLTRB(l, t, r, b);
    }

    private static bool IsFullClip(in RectF clip, float w, float h) =>
        clip.IsInfinite ||
        (MathF.Abs(clip.X) < 0.01f && MathF.Abs(clip.Y) < 0.01f &&
         MathF.Abs(clip.Right - w) < 0.01f && MathF.Abs(clip.Bottom - h) < 0.01f);

    private static bool SameRect(in RectF a, in RectF b, float eps = 0.01f) =>
        (a.IsInfinite && b.IsInfinite) ||
        (!a.IsInfinite && !b.IsInfinite &&
         MathF.Abs(a.X - b.X) <= eps && MathF.Abs(a.Y - b.Y) <= eps &&
         MathF.Abs(a.W - b.W) <= eps && MathF.Abs(a.H - b.H) <= eps);

    private static ConnectedMotion ScaleMotion(ConnectedMotion motion, float fraction)
    {
        if (motion.IsSpring) return motion;
        float baseMs = motion.DurationMs > 0f ? motion.DurationMs : 1f;
        float floorMs = MathF.Min(120f, baseMs);
        return ConnectedMotion.Eased(motion.Easing,
            Math.Clamp(baseMs * Math.Clamp(fraction, 0f, 1f), floorMs, baseMs));
    }

    private static float FlightProgress(in Flight f, in Affine2D t)
    {
        float bestWeight = 0f, progress = 1f;
        void Candidate(float weight, float value)
        {
            if (weight <= bestWeight) return;
            bestWeight = weight;
            progress = Math.Clamp(value, 0f, 1f);
        }
        Candidate(MathF.Abs(f.Tx0), MathF.Abs(f.Tx0) < 0.001f ? 1f : 1f - t.Dx / f.Tx0);
        Candidate(MathF.Abs(f.Ty0), MathF.Abs(f.Ty0) < 0.001f ? 1f : 1f - t.Dy / f.Ty0);
        Candidate(MathF.Abs(f.Sx0 - 1f) * MathF.Max(1f, f.DestRect.W),
            MathF.Abs(f.Sx0 - 1f) < 0.001f ? 1f : (t.M11 - f.Sx0) / (1f - f.Sx0));
        Candidate(MathF.Abs(f.Sy0 - 1f) * MathF.Max(1f, f.DestRect.H),
            MathF.Abs(f.Sy0 - 1f) < 0.001f ? 1f : (t.M22 - f.Sy0) / (1f - f.Sy0));
        return progress;
    }

    // ── phase 6.5: remember rects, seed flies to arrived dests, expire stale ─────────────────────
    /// <summary>Called once per frame after layout (Bounds valid, before the anim tick): refresh every live tag's
    /// remembered rect/image, seed a fly for any pending snapshot whose dest is now live + laid out, and age out
    /// snapshots that never found a dest. Allocation-free in steady state (no tags / no pending / no flights).</summary>
    public void Tick65()
    {
        // 1. Remember the current laid-out rect + image of every live tag (the reverse-capture source data) and drop dead ones.
        if (_tagged.Count > 0)
        {
            _scratchNodes.Clear();
            foreach (var node in _tagged.Keys) _scratchNodes.Add(node);
            for (int i = 0; i < _scratchNodes.Count; i++)
            {
                var node = _scratchNodes[i];
                if (!_scene.IsLive(node)) { _tagged.Remove(node); continue; }
                if (!OnLiveTree(node)) continue;   // parked/detached: keep the last-good rect for a reverse capture
                ref NodePaint p = ref _scene.Paint(node);
                RectF r = _scene.AbsoluteRect(node);
                var t = _tagged[node];
                if (r.W > 1f && r.H > 1f) { t.Rect = r; t.HasRect = true; }
                t.ImageId = p.ImageId; t.Corners = p.Corners; t.Fit = p.ImageFit;
                _tagged[node] = t;
            }
        }

        // 2. Seed flies: for each pending snapshot, find a live dest tagged with the same key (NOT the source) and fly to it.
        if (_pending.Count > 0)
        {
            _scratchKeys.Clear();
            foreach (var key in _pending.Keys) _scratchKeys.Add(key);
            for (int i = 0; i < _scratchKeys.Count; i++)
            {
                string key = _scratchKeys[i];
                if (!_pending.TryGetValue(key, out var snap)) continue;
                NodeHandle dest = FindDest(key, snap.Source, out RectF destRect);
                if (!dest.IsNull)
                {
                    if (snap.FollowDestination) destRect = VisualBounds(dest);
                    BeginFly(key, in snap, destRect, _scene.Paint(dest).Corners, dest);
                    _pending.Remove(key);                       // claimed: the pin transfers to the flight
                }
                else if (++snap.Age > MaxPendingAge)
                {
                    if (MorphLog) System.Console.Error.WriteLine($"[morph] EXPIRE key={key} (no dest found in {MaxPendingAge} frames)");
                    _images.Unpin(new ImageHandle(snap.ImageId));   // no dest laid out in time → release the pin, drop the snapshot
                    if (snap.RestoreTaggedOnExpire)
                    {
                        SetTaggedVisible(key, true);
                        SetTaggedOpacity(key, 1f, fade: false);
                    }
                    _pending.Remove(key);
                }
                else _pending[key] = snap;                       // dest not yet laid out on the live route — wait a frame
            }
        }

        // Keep every live node tagged with an in-flight key hidden so the flying overlay is the only copy on screen —
        // re-applied each frame so a real cover mounting mid-fly (the skeleton→art swap) doesn't flash under the overlay.
        // Hide via BOTH opacity (the cross-fade origin) AND the Visible flag: the recorder CULLS the !Visible dest
        // (SceneRecorder.Walk skips it) instead of blending a full-size cover at alpha 0 every fly frame (wasted fill-rate).
        for (int i = 0; i < _flights.Count; i++) { SetTaggedOpacity(_flights[i].Key, 0f, fade: false); SetTaggedVisible(_flights[i].Key, false); }

        // Bound the overlay band to the page content region while a fly is in flight, so a flying cover stays on the page
        // (never sails over the sidebar / window chrome) — RectF.Infinite (the unbounded band) when nothing is flying.
        _scene.OverlayClip = _flights.Count > 0 ? ComputeFlyClip() : RectF.Infinite;

        _freshlyCaptured.Clear();
    }

    // The clip rect for the overlay band: the union of every in-flight dest's OUTERMOST clip ancestor (the page's
    // content card — NOT the inner rail scissor, so the cover still clears the rail) in window DIP. Infinite when no
    // dest carries a clip ancestor, degrading to the historical unbounded band. Only called while flights exist.
    private RectF ComputeFlyClip()
    {
        RectF clip = default; bool any = false;
        for (int i = 0; i < _flights.Count; i++)
        {
            if (!_scene.IsLive(_flights[i].Dest)) continue;   // dest freed mid-fly: skip (mirrors DestReady's IsLive guard)
            NodeHandle c = OutermostClipAncestor(_flights[i].Dest);
            if (c.IsNull || !_scene.IsLive(c)) continue;
            RectF r = _scene.AbsoluteRect(c);
            if (r.W <= 0f || r.H <= 0f) continue;
            clip = any ? UnionRect(clip, r) : r;
            any = true;
        }
        return any ? clip : RectF.Infinite;
    }

    // Walk dest→root and keep the HIGHEST (closest to root) ancestor that clips its children — the page content card,
    // above the rail's scroll scissor — so the fly is bounded to the page yet never cut off by the narrow rail.
    private NodeHandle OutermostClipAncestor(NodeHandle node)
    {
        NodeHandle best = default;
        for (var n = node; !n.IsNull && n != _scene.Root; n = _scene.Parent(n))
            if ((_scene.Flags(n) & NodeFlags.ClipsToBounds) != 0) best = n;
        return best;
    }

    private static RectF UnionRect(RectF a, RectF b)
    {
        float x = MathF.Min(a.X, b.X), y = MathF.Min(a.Y, b.Y);
        float r = MathF.Max(a.X + a.W, b.X + b.W), bot = MathF.Max(a.Y + a.H, b.Y + b.H);
        return new RectF(x, y, r - x, bot - y);
    }

    // The live dest for a key: a tagged node other than the (now-gone) source, that is ATTACHED TO THE LIVE TREE (not a
    // KeepAlive-parked cached page — whose detached AbsoluteRect would be ~origin) and actually LAID OUT (non-degenerate
    // rect). Prefers a node carrying an image; falls back to a bare placeholder box (the detail skeleton's reserved cover
    // slot). Returns Null (caller waits a frame) until such a dest exists — fixes "flew to (0,0)" and "first nav no-show".
    private NodeHandle FindDest(string key, NodeHandle source, out RectF rect)
    {
        rect = default;
        NodeHandle fallback = default; RectF fallbackRect = default;
        foreach (var kv in _tagged)
        {
            if (kv.Value.Key != key || kv.Key == source || !_scene.IsLive(kv.Key) || !OnLiveTree(kv.Key)) continue;
            RectF r = _scene.AbsoluteRect(kv.Key);
            if (r.W <= 1f || r.H <= 1f) continue;   // tagged but not yet arranged on the live route → wait
            if (_scene.Paint(kv.Key).ImageId != 0) { rect = r; return kv.Key; }   // prefer a real-image cover
            if (fallback.IsNull) { fallback = kv.Key; fallbackRect = r; }
        }
        rect = fallbackRect;
        return fallback;
    }

    // Is the node attached to the live scene root (vs. a KeepAlive-parked / detached subtree)? Few candidates per frame.
    private bool OnLiveTree(NodeHandle node)
    {
        for (var n = node; !n.IsNull; n = _scene.Parent(n)) if (n == _scene.Root) return true;
        return false;
    }

    // A scroll-linked ancestor can scale the artwork without changing its local radius.
    // Interpolate radius fractions for a moving target so a circle stays circular at every size.
    private CornerRadius4 RelativeCorners(NodeHandle node)
    {
        ref var b = ref _scene.Bounds(node);
        return LerpCorners(default, _scene.Paint(node).Corners, 1f / MathF.Max(1f, MathF.Min(b.W, b.H)));
    }

    // Morph the overlay's corner rounding from the source's to the dest's over the fly — a circular artist cover squares
    // into a card slot. A no-op when both are the same radius (albums). Progress tracks the scale spring (source → identity).
    private void MorphCorners(in Flight f)
    {
        if (!_scene.IsLive(f.Overlay)) return;
        ref NodePaint p = ref _scene.Paint(f.Overlay);
        if (f.FollowDestination)
        {
            ref var b = ref _scene.Bounds(f.Overlay);
            var relative = LerpCorners(f.SrcCorners, f.DestCorners, FlightProgress(in f, in p.LocalTransform));
            p.Corners = LerpCorners(default, relative, MathF.Min(b.W, b.H));
            return;
        }
        float span = 1f - f.Sx0;
        float prog = MathF.Abs(span) < 0.001f ? 1f : Math.Clamp((p.LocalTransform.M11 - f.Sx0) / span, 0f, 1f);
        p.Corners = LerpCorners(f.SrcCorners, f.DestCorners, prog);
    }

    private static CornerRadius4 LerpCorners(CornerRadius4 a, CornerRadius4 b, float t) => new(
        a.TopLeft + (b.TopLeft - a.TopLeft) * t,
        a.TopRight + (b.TopRight - a.TopRight) * t,
        a.BottomRight + (b.BottomRight - a.BottomRight) * t,
        a.BottomLeft + (b.BottomLeft - a.BottomLeft) * t);

    private void BeginFly(string key, in Snapshot snap, RectF dest, CornerRadius4 destCorners, NodeHandle destNode)
    {
        if (dest.W <= 0f || dest.H <= 0f) { _images.Unpin(new ImageHandle(snap.ImageId)); return; }
        if (MorphLog) System.Console.Error.WriteLine($"[morph] Fly key={key} src=({snap.Rect.X:0},{snap.Rect.Y:0},{snap.Rect.W:0},{snap.Rect.H:0}) dest=({dest.X:0},{dest.Y:0},{dest.W:0},{dest.H:0})");

        RectF sourceClip = snap.AnimateClip
            ? LocalClip(snap.VisibleRect, snap.Rect, dest.W, dest.H)
            : RectF.Infinite;
        RectF destVisible = snap.AnimateClip ? EffectiveVisibleRect(destNode) : RectF.Infinite;
        RectF destClip = snap.AnimateClip
            ? LocalClip(destVisible, dest, dest.W, dest.H)
            : RectF.Infinite;
        bool animateClip = snap.AnimateClip &&
            (!IsFullClip(sourceClip, dest.W, dest.H) || !IsFullClip(destClip, dest.W, dest.H));

        RetireFlightsForKey(key);   // velocity-handoff lite: a rapid re-nav to the same key retires the old overlay so flies never stack

        var ov = _scene.CreateNode(8 /* ImageEl */);
        ref NodePaint p = ref _scene.Paint(ov);
        p = NodePaint.Default;
        p.VisualKind = VisualKind.Image;
        p.ImageId = snap.ImageId;
        p.ImageFit = snap.Fit;
        p.Corners = snap.FollowDestination ? LerpCorners(default, snap.Corners, MathF.Min(dest.W, dest.H)) : snap.Corners;
        ref RectF b = ref _scene.Bounds(ov);
        b = dest;   // the overlay's model box IS the dest rect; the seed transform places it at the source initially
        _scene.SetFlagsRaw(ov, (_scene.Flags(ov) & ~NodeFlags.HitTestVisible) | NodeFlags.Visible);   // never intercept input

        // FLIP seed: translate the centre from dest→source and scale by the size ratio, so frame 0 already draws at the
        // source rect (no flash); springs drive both back to identity (== exactly covering the dest rect). Scale is about
        // the node centre (NodePaint.Origin 0.5,0.5), matching the recorder's transform-origin composition.
        float sx = snap.Rect.W / dest.W, sy = snap.Rect.H / dest.H;
        float tx = (snap.Rect.X + snap.Rect.W * 0.5f) - (dest.X + dest.W * 0.5f);
        float ty = (snap.Rect.Y + snap.Rect.H * 0.5f) - (dest.Y + dest.H * 0.5f);
        p.LocalTransform = Affine2D.Translation(tx, ty).Multiply(Affine2D.Scale(sx, sy));
        if (animateClip) p.ClipRect = sourceClip;

        if (!_detachedFly) _scene.AddOverlay(ov);   // detached rebuild draws via RecordDetached instead (overlay node stays engine-animated, undrawn)
        // Materialize-in: a short opacity fade so the cover eases into view rather than hard-popping at the source rect.
        // The source card has just unmounted on a forward nav (and the dest is hidden under us), so there's no double
        // image — only the overlay carries the art for this fade. Starts at a small floor (not 0) so the cover is never
        // a fully-transparent frame even if a tick were skipped, and keeps the shared element more continuous. Independent
        // of the translate/scale fly + the corner morph.
        if (snap.PreserveSourceOpacity)
        {
            float opacity = snap.Opacity > 0f ? snap.Opacity : 1f;
            p.Opacity = opacity;
        }
        else
        {
            _anim.Animate(ov, AnimChannel.Opacity, 0.12f, 1f, FadeInMs, Easing.SmoothOut);
        }
        var motion = NormalizeMotion(snap.Motion);
        if (motion.IsSpring)
        {
            _anim.Spring(ov, AnimChannel.ScaleX, 1f, motion.Spring, initial: sx);
            _anim.Spring(ov, AnimChannel.ScaleY, 1f, motion.Spring, initial: sy);
            _anim.Spring(ov, AnimChannel.TranslateX, 0f, motion.Spring, initial: tx);
            _anim.Spring(ov, AnimChannel.TranslateY, 0f, motion.Spring, initial: ty);
            if (animateClip)
            {
                _anim.Spring(ov, AnimChannel.ClipL, destClip.X, motion.Spring, initial: sourceClip.X);
                _anim.Spring(ov, AnimChannel.ClipT, destClip.Y, motion.Spring, initial: sourceClip.Y);
                _anim.Spring(ov, AnimChannel.ClipR, destClip.Right, motion.Spring, initial: sourceClip.Right);
                _anim.Spring(ov, AnimChannel.ClipB, destClip.Bottom, motion.Spring, initial: sourceClip.Bottom);
            }
        }
        else   // eased — a custom EasingSpec (named or cubic-bézier) over a fixed duration
        {
            float dur = motion.DurationMs;
            _anim.Animate(ov, AnimChannel.ScaleX, sx, 1f, dur, motion.Easing);
            _anim.Animate(ov, AnimChannel.ScaleY, sy, 1f, dur, motion.Easing);
            _anim.Animate(ov, AnimChannel.TranslateX, tx, 0f, dur, motion.Easing);
            _anim.Animate(ov, AnimChannel.TranslateY, ty, 0f, dur, motion.Easing);
            if (animateClip)
            {
                _anim.Animate(ov, AnimChannel.ClipL, sourceClip.X, destClip.X, dur, motion.Easing);
                _anim.Animate(ov, AnimChannel.ClipT, sourceClip.Y, destClip.Y, dur, motion.Easing);
                _anim.Animate(ov, AnimChannel.ClipR, sourceClip.Right, destClip.Right, dur, motion.Easing);
                _anim.Animate(ov, AnimChannel.ClipB, sourceClip.Bottom, destClip.Bottom, dur, motion.Easing);
            }
        }

        SetTaggedOpacity(key, 0f, fade: false); SetTaggedVisible(key, false);   // hide the real dest under the flying overlay (record-culled; Tick65 re-applies each frame)
        int detSlot = -1;
        if (_detachedFly)   // rebuild: snapshot the fly into the DetachedAnimSlab; SyncDetached mirrors the engine-animated paint each frame, RecordDetached draws it
        {
            detSlot = _detached.Detach(_detached.OpenGroup(destNode, PresenceMode.Sync));
            ref DetachedNode dn = ref _detached.At(detSlot);
            dn.Kind = (byte)VisualKind.Image; dn.ImageId = snap.ImageId; dn.Fit = snap.Fit;
        }
        _flights.Add(new Flight
        {
            Overlay = ov,
            Dest = destNode,
            Key = key,
            ImageId = snap.ImageId,
            SrcCorners = snap.Corners,
            DestCorners = snap.FollowDestination ? RelativeCorners(destNode) : destCorners,
            Sx0 = sx,
            Sy0 = sy,
            Tx0 = tx,
            Ty0 = ty,
            DestRect = dest,
            DestClip = destClip,
            DetSlot = detSlot,
            Motion = motion,
            AnimateClip = animateClip,
            FollowDestination = snap.FollowDestination,
        });
    }

    private void RetireFlightsForKey(string key)
    {
        for (int i = _flights.Count - 1; i >= 0; i--)
        {
            if (_flights[i].Key != key) continue;
            var f = _flights[i];
            if (Diag.CompiledIn && Diag.Enabled)
                Diag.Event("morph", $"retire key={key} reason=renav img={f.ImageId} age={f.Age}");
            _images.Unpin(new ImageHandle(f.ImageId));
            FreeFlight(in f);
            _flights.RemoveAt(i);
        }
        SetTaggedVisible(key, true);   // a retired fly (rapid re-nav) must never leave the dest record-culled (invisible)
    }

    // ── phase 7 (after the anim tick): retire landed flies ───────────────────────────────────────
    /// <summary>Retire any fly whose springs have settled (or whose overlay was freed): reveal the real dest with a
    /// short cross-fade, release the image pin, and free the overlay node.</summary>
    public void Settle()
    {
        for (int i = _flights.Count - 1; i >= 0; i--)
        {
            var f = _flights[i];
            f.Age++;
            // The dest re-laid or moved under an in-flight fly — the page settling (the cover slot's early/estimated
            // size fixing up, a Responsive re-fit) or a scroll. RETARGET the flight at the live rect: re-base the
            // overlay so THIS frame's pixels don't move, re-aim the springs at the new identity — the fly bends to the
            // true target instead of landing on the stale rect and snap-jumping in ("arrives bigger, then jumps, with
            // a flash"). Only a HUGE displacement (the page scrolled far away) still retires and snaps — chasing a
            // target across the whole window reads worse than a cut.
            if (_scene.IsLive(f.Dest) && OnLiveTree(f.Dest))
            {
                RectF cur = f.FollowDestination ? VisualBounds(f.Dest) : _scene.AbsoluteRect(f.Dest);
                if (f.FollowDestination)
                    FollowVisualBounds(in f, in cur);
                else if (cur.W > 1f && cur.H > 1f && RectDiffers(in cur, in f.DestRect, 1f))
                {
                    if (RectDiffers(in cur, in f.DestRect, BigJumpPx))
                    {
                        if (Diag.CompiledIn && Diag.Enabled)
                            Diag.Event("morph", $"retire key={f.Key} reason=big-jump img={f.ImageId} age={f.Age} " +
                                $"was={f.DestRect.X:0}x{f.DestRect.Y:0}+{f.DestRect.W:0}x{f.DestRect.H:0} " +
                                $"now={cur.X:0}x{cur.Y:0}+{cur.W:0}x{cur.H:0}");
                        SetTaggedVisible(f.Key, true); SetTaggedOpacity(f.Key, 1f, fade: false);
                        _images.Unpin(new ImageHandle(f.ImageId));
                        FreeFlight(in f);
                        _flights.RemoveAt(i);
                        continue;
                    }
                    RetargetFlight(ref f, in cur);
                    _flights[i] = f;
                }
            }
            bool overlayDead = !_scene.IsLive(f.Overlay);
            bool wedged = f.Age >= MaxFlightFrames;   // defensive backstop so an overlay can never get stuck
            // Settled = within ~0.6px / 0.6% of identity AND no longer moving frame-to-frame. The "not moving" test is what
            // lets a SPRINGY (overshoot) motion play out fully — it keeps moving through the identity crossing until it damps
            // — while still retiring at the visual rest, not the spring's tiny RestEps tail (~1s later).
            bool settled = false;
            if (!overlayDead)
            {
                var t = _scene.Paint(f.Overlay).LocalTransform;
                bool moving = !f.HasLast || MathF.Abs(t.Dx - f.LastDx) > 0.25f || MathF.Abs(t.M11 - f.LastM11) > 0.0025f;
                f.LastDx = t.Dx; f.LastM11 = t.M11; f.HasLast = true;
                bool nearId = MathF.Abs(t.Dx) < 0.6f && MathF.Abs(t.Dy) < 0.6f && MathF.Abs(t.M11 - 1f) < 0.006f && MathF.Abs(t.M22 - 1f) < 0.006f;
                settled = nearId && !moving;
            }
            bool flying = !overlayDead && _anim.HasTracks(f.Overlay) && !settled && !wedged;
            if (flying)
            {
                MorphCorners(in f);   // morph the rounding source→dest over the fly (circle→square for an artist cover)
                _flights[i] = f; continue;
            }
            // Clip tracks restore the Infinite sentinel when they settle. Hold a partially clipped destination crop
            // while waiting for its own image so the landed overlay cannot reveal pixels outside the live ancestor clip.
            if (!overlayDead && f.AnimateClip)
            {
                ref NodePaint op = ref _scene.Paint(f.Overlay);
                RectF landedClip = IsFullClip(f.DestClip, f.DestRect.W, f.DestRect.H)
                    ? RectF.Infinite
                    : f.DestClip;
                if (!SameRect(op.ClipRect, landedClip))
                {
                    op.ClipRect = landedClip;
                    _scene.Mark(f.Overlay, NodeFlags.PaintDirty);
                }
            }
            // LANDED — but HOLD the overlay (which carries the already-decoded source art) over the dest until the dest's
            // OWN image has decoded + revealed, so the hand-off is seamless (no music-note placeholder flash on reveal).
            if (!overlayDead && !wedged && !DestReady(f.Dest))
            {
                // Diagnostic only: the landed overlay is HOLDING because the real dest's own image is not revealed yet.
                // Sampled (first frame + every 30th) so a long hold cannot flood the trace.
                if (Diag.CompiledIn && Diag.Enabled && (f.Age <= 1 || f.Age % 30 == 0))
                    Diag.Event("morph", $"hold key={f.Key} reason=dest-not-ready age={f.Age} destImg={DestImageId(f.Dest)}");
                _flights[i] = f; continue;
            }
            // Restore visibility + SNAP the real dest to opaque (no fade): it is the SAME cover at the SAME rect as the
            // landed overlay, so an instant reveal is seamless — whereas a fade sets opacity=1 then (since _anim.Tick
            // already ran this frame, before Settle) restarts it from 0 next frame, the 1-2 frame full→dim→up flicker.
            if (Diag.CompiledIn && Diag.Enabled)
                Diag.Event("morph", $"retire key={f.Key} " +
                    $"reason={(overlayDead ? "overlay-dead" : wedged ? "wedged" : "landed")} " +
                    $"img={f.ImageId} age={f.Age} destImg={DestImageId(f.Dest)}");
            SetTaggedVisible(f.Key, true); SetTaggedOpacity(f.Key, 1f, fade: false);
            _images.Unpin(new ImageHandle(f.ImageId));
            FreeFlight(in f);
            _flights.RemoveAt(i);
        }
        if (_flights.Count == 0) _scene.OverlayClip = RectF.Infinite;   // last fly retired — release the band clip
    }

    // Free a retired flight's overlay node AND release its detached snapshot (flag-gated). One chokepoint so EVERY
    // removal site (rapid re-nav, dest-moved, landed) releases the slab slot — a leaked InUse row would keep drawing.
    private void FreeFlight(in Flight f)
    {
        if (_scene.IsLive(f.Overlay)) { _scene.RemoveOverlay(f.Overlay); _scene.FreeSubtree(f.Overlay); }
        if (f.DetSlot >= 0) _detached.Retire(f.DetSlot);
    }

    /// <summary>Mirror each in-flight overlay's engine-animated paint into its DetachedNode snapshot — the flag-gated
    /// rebuild's per-frame step (called after the anim tick, before record; the recorder's <c>RecordDetached</c> draws the
    /// snapshots, so the overlay node is never added to the scene). The world composition matches the recorder's
    /// overlay band exactly (T(bounds) ∘ transform-about-origin), so the detached fly is pixel-identical to the live one.</summary>
    public void SyncDetached()
    {
        if (!_detachedFly || _flights.Count == 0) return;
        for (int i = 0; i < _flights.Count; i++)
        {
            var f = _flights[i];
            if (f.DetSlot < 0 || !_scene.IsLive(f.Overlay)) continue;
            ref NodePaint p = ref _scene.Paint(f.Overlay);
            ref RectF b = ref _scene.Bounds(f.Overlay);
            ref DetachedNode d = ref _detached.At(f.DetSlot);
            float ox = b.W * p.OriginX, oy = b.H * p.OriginY;
            Affine2D world = Affine2D.Translation(b.X, b.Y);
            if (!p.LocalTransform.IsIdentity)
                world = world.Multiply(Affine2D.Translation(ox, oy)).Multiply(p.LocalTransform).Multiply(Affine2D.Translation(-ox, -oy));
            d.WorldTransform = world;
            d.Bounds = b;
            d.Opacity = p.Opacity;
            d.ClipRect = p.ClipRect;
            d.Corners = p.Corners;
            d.Fill = p.Fill;
            d.ImageId = p.ImageId;
            d.Fit = p.ImageFit;
            d.Kind = (byte)VisualKind.Image;
        }
    }

    // The dest's own cover image has decoded AND its placeholder→image cross-fade has fully revealed — so revealing it
    // under the retiring overlay shows the finished art, never the music-note placeholder. A bare placeholder dest
    // (skeleton box, no image) is "ready" immediately.
    /// <summary>Diagnostics only (the <c>morph</c> trace): the dest node's image handle id, or 0 / -1 when it has none /
    /// is dead — so a hold or a retire line can be joined to the matching <c>img</c> events by id.</summary>
    private int DestImageId(NodeHandle dest) => _scene.IsLive(dest) ? _scene.Paint(dest).ImageId : -1;

    private bool DestReady(NodeHandle dest)
    {
        if (!_scene.IsLive(dest)) return true;
        int img = _scene.Paint(dest).ImageId;
        if (img == 0) return true;
        var h = new ImageHandle(img);
        return _images.StateOf(h) == ImageState.Ready && _images.CrossFadeOf(h) >= 0.99f;
    }

    // True once the dest has MOVED appreciably from the rect the overlay was seeded to chase (the page SCROLLED while the
    // fly is in flight). The overlay band is fixed window-space, so a moved dest means the overlay is heading to a ghost
    // position — the caller retires the fly and snaps the dest in where it ACTUALLY is now.
    // Retarget threshold: a dest displaced beyond this (a far scroll) retires-and-snaps instead of chasing.
    private const float BigJumpPx = 240f;

    private static bool RectDiffers(in RectF a, in RectF b, float eps) =>
        MathF.Abs(a.X - b.X) > eps || MathF.Abs(a.Y - b.Y) > eps ||
        MathF.Abs(a.W - b.W) > eps || MathF.Abs(a.H - b.H) > eps;

    // An eased flight already draws lerp(source, initial destination, progress). Add progress
    // times the destination's visual displacement. Adjust the box under the animated transform
    // (scale about centre), never its channels: repeated wheel input cannot restart the tween.
    private void FollowVisualBounds(in Flight f, in RectF target)
    {
        if (!_scene.IsLive(f.Overlay) || target.W <= 0f || target.H <= 0f) return;
        ref RectF box = ref _scene.Bounds(f.Overlay);
        var t = _scene.Paint(f.Overlay).LocalTransform;
        if (t.M11 <= 0f || t.M22 <= 0f) return;
        var initial = f.DestRect;
        float progress = FlightProgress(in f, in t);
        float dw = (target.W - initial.W) * progress;
        float dh = (target.H - initial.H) * progress;
        float w = initial.W + dw / t.M11, h = initial.H + dh / t.M22;
        var next = new RectF(
            initial.X + (target.X - initial.X) * progress + (initial.W + dw - w) * .5f,
            initial.Y + (target.Y - initial.Y) * progress + (initial.H + dh - h) * .5f, w, h);
        if (SameRect(in box, in next)) return;
        box = next;
        _scene.Mark(f.Overlay, NodeFlags.PaintDirty);
    }

    /// <summary>Re-aim an in-flight fly at the dest's LIVE rect: re-base the overlay's model box on the new rect and
    /// recompute the transform so the CURRENT visual rect is unchanged this frame (no visible discontinuity), then
    /// re-seed the motion toward the new identity. The corner morph's progress is preserved across the re-basing.</summary>
    private void RetargetFlight(ref Flight f, in RectF newDest)
    {
        if (!_scene.IsLive(f.Overlay)) { f.DestRect = newDest; return; }
        ref NodePaint p = ref _scene.Paint(f.Overlay);
        ref RectF b = ref _scene.Bounds(f.Overlay);

        // Current corner-morph progress in the OLD basis (MorphCorners tracks M11 from Sx0 → 1).
        var t = p.LocalTransform;
        float span = 1f - f.Sx0;
        float prog = MathF.Abs(span) < 0.001f ? 1f : Math.Clamp((t.M11 - f.Sx0) / span, 0f, 1f);

        // The visual rect the overlay occupies THIS frame (recorder composes T(bounds) ∘ about-centre(local)).
        float vw = b.W * t.M11, vh = b.H * t.M22;
        float vcx = b.X + b.W * 0.5f + t.Dx, vcy = b.Y + b.H * 0.5f + t.Dy;
        RectF currentVisual = new(vcx - vw * 0.5f, vcy - vh * 0.5f, vw, vh);
        RectF currentClipWorld = RectF.Infinite;
        RectF currentClip = RectF.Infinite;
        RectF destClip = RectF.Infinite;
        if (f.AnimateClip)
        {
            currentClipWorld = p.ClipRect.IsInfinite
                ? currentVisual
                : WorldTransform(f.Overlay).TransformBounds(p.ClipRect).Intersect(currentVisual);
            currentClip = LocalClip(currentClipWorld, currentVisual, newDest.W, newDest.H);
            RectF destVisible = EffectiveVisibleRect(f.Dest);
            destClip = LocalClip(destVisible, newDest, newDest.W, newDest.H);
        }

        // Re-base: model box = the live dest rect; transform re-derived so the visual rect is bit-identical this frame.
        float oldW = b.W, oldH = b.H;
        b = newDest;
        float sx = vw / newDest.W, sy = vh / newDest.H;
        float tx = vcx - (newDest.X + newDest.W * 0.5f), ty = vcy - (newDest.Y + newDest.H * 0.5f);
        p.LocalTransform = Affine2D.Translation(tx, ty).Multiply(Affine2D.Scale(sx, sy));
        if (f.AnimateClip) p.ClipRect = currentClip;
        _scene.Mark(f.Overlay, NodeFlags.TransformDirty | NodeFlags.PaintDirty);

        // Re-seed the motion from the re-based state toward the new identity (== exactly covering the live dest). Each
        // re-seed names its basis change: scale is visual/box, so it (and its rate) scales by old/new; translate is a
        // constant shift; the clip is box-local. With a render thread `t` is the last imported feedback pose, a frame or
        // two behind the pixels, and the renderer re-bases its own pose by the same change instead of stepping back.
        float kx = oldW / newDest.W, ky = oldH / newDest.H;
        float progressNow = FlightProgress(in f, in t);
        var motion = f.Motion;
        if (motion.IsSpring)
        {
            // The rows hold OLD-basis values (scale of the old box), so a plain Spring retarget would continue from them
            // over the new box and jump. Rebase each from its new-basis value, carrying the velocity into the new basis:
            // scale is visual/box, so its rate scales by old/new; translate is a constant shift; the clip is box-local.
            _anim.RebaseSpring(f.Overlay, AnimChannel.ScaleX, 1f, motion.Spring, sx, kx);
            _anim.RebaseSpring(f.Overlay, AnimChannel.ScaleY, 1f, motion.Spring, sy, ky);
            _anim.RebaseSpring(f.Overlay, AnimChannel.TranslateX, 0f, motion.Spring, tx);
            _anim.RebaseSpring(f.Overlay, AnimChannel.TranslateY, 0f, motion.Spring, ty);
            if (f.AnimateClip)
            {
                _anim.RebaseSpring(f.Overlay, AnimChannel.ClipL, destClip.X, motion.Spring, currentClip.X, 1f / kx);
                _anim.RebaseSpring(f.Overlay, AnimChannel.ClipT, destClip.Y, motion.Spring, currentClip.Y, 1f / ky);
                _anim.RebaseSpring(f.Overlay, AnimChannel.ClipR, destClip.Right, motion.Spring, currentClip.Right, 1f / kx);
                _anim.RebaseSpring(f.Overlay, AnimChannel.ClipB, destClip.Bottom, motion.Spring, currentClip.Bottom, 1f / ky);
            }
        }
        else
        {
            float floorMs = MathF.Min(120f, motion.DurationMs);
            float dur = Math.Clamp(motion.DurationMs * (1f - progressNow), floorMs, motion.DurationMs);
            _anim.RebaseTween(f.Overlay, AnimChannel.ScaleX, sx, 1f, dur, motion.Easing, kx);
            _anim.RebaseTween(f.Overlay, AnimChannel.ScaleY, sy, 1f, dur, motion.Easing, ky);
            _anim.RebaseTween(f.Overlay, AnimChannel.TranslateX, tx, 0f, dur, motion.Easing);
            _anim.RebaseTween(f.Overlay, AnimChannel.TranslateY, ty, 0f, dur, motion.Easing);
            if (f.AnimateClip)
            {
                _anim.RebaseTween(f.Overlay, AnimChannel.ClipL, currentClip.X, destClip.X, dur, motion.Easing, 1f / kx);
                _anim.RebaseTween(f.Overlay, AnimChannel.ClipT, currentClip.Y, destClip.Y, dur, motion.Easing, 1f / ky);
                _anim.RebaseTween(f.Overlay, AnimChannel.ClipR, currentClip.Right, destClip.Right, dur, motion.Easing, 1f / kx);
                _anim.RebaseTween(f.Overlay, AnimChannel.ClipB, currentClip.Bottom, destClip.Bottom, dur, motion.Easing, 1f / ky);
            }
            motion = ConnectedMotion.Eased(motion.Easing, dur);
        }

        // Corner morph continuity: keep the eased progress across the basis change (MorphCorners reads (M11-Sx0)/(1-Sx0)).
        if (prog >= 0.99f) f.SrcCorners = f.DestCorners;
        f.Sx0 = prog < 0.99f ? (sx - prog) / (1f - prog) : sx;
        f.Sy0 = sy;
        f.Tx0 = tx;
        f.Ty0 = ty;
        f.Motion = motion;
        if (f.AnimateClip) f.DestClip = destClip;
        f.DestCorners = _scene.IsLive(f.Dest) ? _scene.Paint(f.Dest).Corners : f.DestCorners;
        f.DestRect = newDest;
        f.HasLast = false;   // the settle detector's last-frame samples are in the old basis — re-prime
    }

    // Set the opacity of every live node tagged with `key` (the real cover, the skeleton slot, the parked source). Used
    // to hide the dest under the flying overlay and to cross-fade it back in on landing.
    private void SetTaggedOpacity(string key, float op, bool fade)
    {
        foreach (var kv in _tagged)
        {
            if (kv.Value.Key != key || !_scene.IsLive(kv.Key)) continue;
            ref NodePaint p = ref _scene.Paint(kv.Key);
            if (MathF.Abs(p.Opacity - op) <= 0.0001f) continue;
            p.Opacity = op;
            _scene.Mark(kv.Key, NodeFlags.PaintDirty);
            if (fade && op > 0f) _anim.Animate(kv.Key, AnimChannel.Opacity, 0f, op, RevealMs, Easing.FluentDecelerate);
        }
    }

    // Toggle the RECORD-visibility of every live node tagged with `key`: clear NodeFlags.Visible during a fly so the
    // SceneRecorder skips the hidden dest entirely (it culls !Visible at the top of Walk) — cheaper than recording +
    // blending a full-size cover at alpha 0 each frame — and restore it on reveal/retire. Layout, decode and crossfade
    // progress are unaffected (none gate on Visible), so the fly target rect + the seamless hand-off are unchanged.
    private void SetTaggedVisible(string key, bool visible)
    {
        int flipped = 0;
        foreach (var kv in _tagged)
        {
            if (kv.Value.Key != key || !_scene.IsLive(kv.Key)) continue;
            bool current = (_scene.Flags(kv.Key) & NodeFlags.Visible) != 0;
            if (current == visible) continue;
            if (visible) _scene.SetFlagBits(kv.Key, NodeFlags.Visible);
            else _scene.ClearFlagBits(kv.Key, NodeFlags.Visible);
            _scene.Mark(kv.Key, NodeFlags.PaintDirty);
            flipped++;
        }
        // Diagnostic only, EDGE-triggered (this is re-applied to every in-flight key every frame, so logging
        // unconditionally would bury the trace). H5: a cover that "flashes out then back in" while a fly is around is a
        // culled tagged dest — visible=0 then visible=1 on the same key is exactly that, with no image work involved.
        if (Diag.CompiledIn && Diag.Enabled && flipped > 0)
            Diag.Event("morph", $"tagged-visible key={key} visible={(visible ? 1 : 0)} nodes={flipped} flights={_flights.Count}");
    }
}
