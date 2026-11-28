using System.Runtime.InteropServices;
using System.Threading;

namespace FluentGpu.Foundation;

/// <summary>Which drawing operation each entry of a <see cref="PathData"/>'s verb stream performs, and therefore how
/// many <see cref="Point2"/> entries in the matching point stream it consumes: <see cref="MoveTo"/>/<see cref="LineTo"/>
/// consume 1 (the endpoint), <see cref="QuadTo"/> consumes 2 (one control point + the endpoint), <see cref="CubicTo"/>
/// consumes 3 (two control points + the endpoint), <see cref="Close"/> consumes 0 (it closes back to the current
/// subpath's <see cref="MoveTo"/> — no new point).</summary>
public enum PathVerb : byte { MoveTo = 0, LineTo = 1, QuadTo = 2, CubicTo = 3, Close = 4 }

/// <summary>The polygon fill rule (SVG/Direct2D semantics): <see cref="NonZero"/> winding (the default — a point is
/// filled when the signed edge-crossing count is non-zero) or <see cref="EvenOdd"/> (filled when the crossing count is
/// odd).</summary>
public enum FillRule : byte { NonZero = 0, EvenOdd = 1 }

/// <summary>Stroke end-cap shape (SVG/Direct2D <c>stroke-linecap</c>).</summary>
public enum LineCap : byte { Butt = 0, Round = 1, Square = 2 }

/// <summary>Stroke corner-join shape (SVG/Direct2D <c>stroke-linejoin</c>).</summary>
public enum LineJoin : byte { Miter = 0, Round = 1, Bevel = 2 }

/// <summary>
/// A path stroke's rendering parameters (gpu-renderer.md §5 <c>StrokePathCmd</c>). <see cref="MiterLimit"/> only
/// matters for <see cref="LineJoin.Miter"/> (Direct2D's <c>ID2D1StrokeStyle::GetMiterLimit</c> convention: the ratio of
/// miter length to stroke width beyond which the join falls back to bevel). <see cref="DashOn"/>/<see cref="DashOff"/>
/// are path-length units; both 0 (the default) means a solid stroke.
/// </summary>
public readonly record struct StrokeStyle(
    float Width, LineCap Cap = LineCap.Round, LineJoin Join = LineJoin.Round,
    float MiterLimit = 4f, float DashOn = 0f, float DashOff = 0f)
{
    /// <summary>No stroke at all (zero or negative width) — the tessellator emits no <c>StrokePathCmd</c>.</summary>
    public bool IsNone => Width <= 0f;
}

/// <summary>
/// A monotonically-increasing content-version stamp for a <see cref="PathData"/>. The only way to obtain a live one is
/// <see cref="Mint"/> — there is no public constructor — so a caller CANNOT construct a <see cref="PathData"/> (or call
/// <see cref="PathData.WithRule"/>) without naming a freshly-minted epoch at the call site. That makes a missed
/// content-version bump a COMPILE-TIME problem (you would have had to write <c>PathContentEpoch.Mint()</c> and simply
/// not use its result) rather than a silent stale geometry-cache bug: the path-realization cache key (gpu-renderer.md
/// §5.1, <c>PathRealizationKey</c>) folds in the epoch via the <see cref="PathData"/> it resolves to, so two instances
/// sharing a <see cref="PathData.GeometryId"/> but carrying different epochs correctly miss the tessellation cache
/// instead of replaying stale vertices.
/// </summary>
public readonly struct PathContentEpoch : IEquatable<PathContentEpoch>
{
    private static ulong s_next;

    /// <summary>The raw monotonic stamp. 0 (<see cref="IsNone"/>) is the sentinel for "never minted", i.e.
    /// <c>default(PathContentEpoch)</c>.</summary>
    public readonly ulong Value;

    private PathContentEpoch(ulong v) => Value = v;

    /// <summary>Mint a fresh, process-monotonic epoch. Call this exactly once per distinct content version — every
    /// <see cref="PathData"/> construction site must literally write <c>PathContentEpoch.Mint()</c>, or thread through
    /// one already minted for this exact content (as <c>PathGeometryTable</c> does when it interns).</summary>
    public static PathContentEpoch Mint() => new(Interlocked.Increment(ref s_next));

    /// <summary>True for <c>default(PathContentEpoch)</c> — a caller that bypassed <see cref="Mint"/>. A
    /// <see cref="PathData"/> built with a none epoch is treated as malformed input and degenerates to empty.</summary>
    public bool IsNone => Value == 0;

    public bool Equals(PathContentEpoch other) => Value == other.Value;
    public override bool Equals(object? obj) => obj is PathContentEpoch other && Equals(other);
    public override int GetHashCode() => Value.GetHashCode();
    public override string ToString() => IsNone ? "PathContentEpoch.None" : $"PathContentEpoch({Value})";
    public static bool operator ==(PathContentEpoch left, PathContentEpoch right) => left.Equals(right);
    public static bool operator !=(PathContentEpoch left, PathContentEpoch right) => !left.Equals(right);
}

/// <summary>
/// An immutable, verb-preserving vector path: parallel <see cref="Verbs"/> and <see cref="Points"/> streams (the SVG/
/// Direct2D path-geometry shape — gpu-renderer.md §5), the <see cref="Rule"/> the tessellator and hit-test both fill
/// with (§5.1 — hit-test shares the fill RULE, not just the vertices), and a content <see cref="Epoch"/> that keys the
/// geometry-realization cache (§5.1).
///
/// <para>Deliberately a sealed CLASS, not a <c>record</c>: a record's compiler-generated <c>with</c> expression would
/// let a caller clone-and-tweak a <see cref="PathData"/> around the required epoch (e.g. swap in new <see cref="Points"/>
/// but keep the old <see cref="Epoch"/>) — exactly the silent-stale-cache bug <see cref="PathContentEpoch"/> exists to
/// make impossible. The only ways to get an instance are the one constructor and the explicit <see cref="WithRule"/>,
/// both of which demand a freshly-named epoch at the call site.</para>
///
/// <para>The ctor copies the input spans into private arrays: the caller's spans may point at stack or arena memory
/// that does not outlive the call (the array-bearing-sealed-class precedent is <c>SpanRun</c>/<c>SpanRunTable</c> in
/// this same file's sibling, SpanText.cs). Malformed input is clamped, never thrown — this repo's documented posture
/// for bad input (validation.md): a <c>default</c> (unminted) <see cref="PathContentEpoch"/>, a verb stream that does
/// not start with <see cref="PathVerb.MoveTo"/>, or a point count inconsistent with the verb stream (see
/// <see cref="PathVerb"/> for the exact per-verb counts) all produce an empty/degenerate instance — zero verbs, zero
/// points, an empty <see cref="ControlBounds"/> — instead of an exception.</para>
/// </summary>
public sealed class PathData
{
    private static readonly PathVerb[] s_emptyVerbs = [];
    private static readonly Point2[] s_emptyPoints = [];

    private readonly PathVerb[] _verbs;
    private readonly Point2[] _points;

    /// <summary>The content-version stamp named at construction. Two instances that are geometrically identical but
    /// minted with different epochs are DELIBERATELY treated as different cache keys (gpu-renderer.md §5.1) — the
    /// epoch, not a structural comparison, is the realization cache's source of truth.</summary>
    public PathContentEpoch Epoch { get; }

    /// <summary><c>PathGeometryTable</c>'s interning id for this instance, or 0 when not (yet) interned. Set exactly
    /// once, by the table, at registration time — no other caller should assign it.</summary>
    public int GeometryId { get; internal set; }

    /// <summary>The fill rule the tessellator and hit-test both honor.</summary>
    public FillRule Rule { get; }

    /// <summary>The bounding box of every point in <see cref="Points"/> — the PRE-flatten control-point hull (cubic/
    /// quadratic control points included, not just the on-curve endpoints) — suitable for a cheap cull/layout bound
    /// before any tessellation runs. <c>default</c> (empty) for a degenerate instance.</summary>
    public RectF ControlBounds { get; }

    /// <summary>The verb stream (the SVG command shape), parallel to <see cref="Points"/> per the per-verb point
    /// counts documented on <see cref="PathVerb"/>.</summary>
    public ReadOnlySpan<PathVerb> Verbs => _verbs;

    /// <summary>The point stream: on-curve endpoints and off-curve control points, in verb order.</summary>
    public ReadOnlySpan<Point2> Points => _points;

    /// <summary>Number of entries in <see cref="Verbs"/>.</summary>
    public int VerbCount => _verbs.Length;

    /// <summary>Number of entries in <see cref="Points"/>.</summary>
    public int PointCount => _points.Length;

    /// <summary>The one constructor. <paramref name="epoch"/> is positional-first with no default, and
    /// <see cref="PathContentEpoch"/> has no usable public constructor — so every construction site must literally
    /// write <c>PathContentEpoch.Mint()</c> (or thread through one already minted for this exact content).
    /// <paramref name="controlBounds"/> is the pre-flatten control-point hull — the union of every point in
    /// <paramref name="points"/> — which the caller (typically the parser, which is already walking the point list as
    /// it builds it) computes and hands in rather than having the ctor re-scan the copied array a second time.</summary>
    public PathData(PathContentEpoch epoch, ReadOnlySpan<PathVerb> verbs, ReadOnlySpan<Point2> points,
        FillRule rule, in RectF controlBounds)
    {
        Epoch = epoch;
        Rule = rule;

        if (epoch.IsNone || !IsWellFormed(verbs, points))
        {
            _verbs = s_emptyVerbs;
            _points = s_emptyPoints;
            ControlBounds = default;
            return;
        }

        _verbs = verbs.ToArray();
        _points = points.ToArray();
        ControlBounds = controlBounds;
    }

    /// <summary>True iff <paramref name="verbs"/> is empty, or starts with <see cref="PathVerb.MoveTo"/> AND the point
    /// count it implies (per <see cref="PathVerb"/>'s documented per-verb counts) exactly matches
    /// <paramref name="points"/>'s length.</summary>
    private static bool IsWellFormed(ReadOnlySpan<PathVerb> verbs, ReadOnlySpan<Point2> points)
    {
        if (verbs.Length == 0) return points.Length == 0;
        if (verbs[0] != PathVerb.MoveTo) return false;

        int needed = 0;
        for (int i = 0; i < verbs.Length; i++)
        {
            needed += verbs[i] switch
            {
                PathVerb.MoveTo or PathVerb.LineTo => 1,
                PathVerb.QuadTo => 2,
                PathVerb.CubicTo => 3,
                _ => 0,   // Close
            };
        }
        return needed == points.Length;
    }

    /// <summary>A copy of this path with a different <see cref="Rule"/>, keyed by a fresh <paramref name="epoch"/> —
    /// changing the fill rule changes what gets tessellated and hit-tested, so it demands a new cache key exactly like
    /// a geometry edit does. The result starts un-interned (<see cref="GeometryId"/> 0).</summary>
    public PathData WithRule(PathContentEpoch epoch, FillRule rule) => new(epoch, _verbs, _points, rule, ControlBounds);

    /// <summary>True when <paramref name="other"/> has this path's exact verb stream (so the same point count): the one
    /// condition under which a <c>PathEl.Morph</c> interpolates point by point instead of snapping.</summary>
    public bool SameVerbs(PathData other)
        => MemoryMarshal.AsBytes(Verbs).SequenceEqual(MemoryMarshal.AsBytes(other.Verbs));

    /// <summary>True when <paramref name="other"/> has this path's exact verbs AND points (bitwise).</summary>
    public bool SameContent(PathData other)
        => SameVerbs(other) && MemoryMarshal.AsBytes(Points).SequenceEqual(MemoryMarshal.AsBytes(other.Points));

    /// <summary>The morph scratch (<see cref="PathMorphState"/>): <paramref name="shape"/>'s verbs and rule over a private
    /// point buffer the recorder rewrites in place on every morph frame, under ONE epoch minted here. The single licensed
    /// exception to this type's immutability: it never leaves the engine, only the recorder writes it, and every rewrite
    /// re-tessellates through <c>PathRealizationCache</c>'s refresh path (the key stays, its triangles are replaced), so no
    /// stale realization is ever replayed. <paramref name="hull"/> bounds every pose the morph can take.</summary>
    internal PathData(PathData shape, in RectF hull)
    {
        Epoch = PathContentEpoch.Mint();
        Rule = shape.Rule;
        _verbs = shape._verbs;          // immutable and shared: never written
        _points = shape._points.Length == 0 ? s_emptyPoints : new Point2[shape._points.Length];
        ControlBounds = hull;
    }

    /// <summary>The morph scratch's writable points (see the internal constructor).</summary>
    internal Span<Point2> ScratchPoints => _points;

    /// <summary>Set only on a projection scratch (<see cref="PathProjectState"/>): its contours are known not to overlap,
    /// decided on the UNPROJECTED geometry. A projection maps disjoint shapes to disjoint shapes, but their boxes can
    /// overlap after it (a tilted row of bars), so the tessellator's own box test would refuse the per-contour route.</summary>
    internal bool KnownDisjoint { get; set; }
}

/// <summary>
/// One in-flight <c>PathEl.Morph</c>: the points that were on screen when the morph (re)started (<see cref="From"/>,
/// immutable once built) and a scratch <see cref="PathData"/> with the target's verbs that the recorder poses each frame:
/// point i = lerp(From[i], target[i], t), t being the presented <c>AnimChannel.PathMorph</c> progress. Built by the
/// reconciler on the edge where a geometry changes (all allocation happens there); the recorder only writes the scratch.
/// A retarget builds a NEW state from the presented pose, so a state is never shared by two morphs.
/// </summary>
public sealed class PathMorphState
{
    private readonly Point2[] _from;
    private readonly PathData _scratch;
    private float _posedT = float.NaN;
    private ushort _posedScaleQ;

    /// <summary>A morph from <paramref name="from"/> (the presented points, <paramref name="target"/>'s point count) to
    /// <paramref name="target"/>.</summary>
    internal PathMorphState(Point2[] from, PathData target)
    {
        _from = from;
        RectF t = target.ControlBounds;
        float l = t.X, tp = t.Y, r = t.Right, b = t.Bottom;
        for (int i = 0; i < from.Length; i++)
        {
            Point2 p = from[i];
            if (p.X < l) l = p.X; if (p.X > r) r = p.X;
            if (p.Y < tp) tp = p.Y; if (p.Y > b) b = p.Y;
        }
        _scratch = new PathData(target, RectF.FromLTRB(l, tp, r, b));
    }

    /// <summary>The points this morph started from.</summary>
    internal ReadOnlySpan<Point2> From => _from;

    /// <summary>Write the pose at progress <paramref name="t"/> toward <paramref name="target"/> into
    /// <paramref name="dst"/> (target's point count). <paramref name="state"/> null = no morph: the target itself.</summary>
    internal static void Pose(PathMorphState? state, PathData target, float t, Span<Point2> dst)
    {
        ReadOnlySpan<Point2> to = target.Points;
        if (state is null || state._from.Length != to.Length) { to.CopyTo(dst); return; }
        ReadOnlySpan<Point2> from = state._from;
        for (int i = 0; i < to.Length; i++)
            dst[i] = new Point2(from[i].X + (to[i].X - from[i].X) * t, from[i].Y + (to[i].Y - from[i].Y) * t);
    }

    /// <summary>Recorder side: the geometry to draw at progress <paramref name="t"/>. <paramref name="refresh"/> is true when
    /// the scratch was re-posed (a new t) or is drawn at another scale than last time, so the caller must re-tessellate
    /// rather than hit the scratch's previous realization. Zero allocation.</summary>
    internal PathData Present(PathData target, float t, ushort scaleQ, out bool refresh)
    {
        refresh = false;
        if (t != _posedT)
        {
            Pose(this, target, t, _scratch.ScratchPoints);
            _posedT = t;
            refresh = true;
        }
        if (scaleQ != _posedScaleQ) { _posedScaleQ = scaleQ; refresh = true; }
        return _scratch;
    }
}

/// <summary>
/// A path's place in a 3D scene seen through a perspective camera — CSS <c>perspective(Perspective)</c> on a stage whose
/// perspective-origin and transform-origin are (<see cref="OriginX"/>, <see cref="OriginY"/>), with
/// <c>rotateX(RotateX) rotateY(RotateY) scale(Scale)</c> on the scene and <c>translateZ(TranslateZ)</c> on the plane:
/// a geometry point p maps to q = RX · RY · S · (p − origin, TranslateZ), then to origin + q.xy · d / (d − q.z). Degrees
/// and DIP, in the space the path's <c>Geometry</c> is authored in (node-local DIP without a view box). +Z is toward the
/// viewer, +Y down. <see cref="Perspective"/> 0 = no foreshortening. The parameterless value is the identity (draws
/// exactly as a path without a space). Never use <c>default(Space3D)</c>: its Scale is 0.
/// </summary>
public readonly record struct Space3D
{
    public float RotateX { get; init; }
    public float RotateY { get; init; }
    public float TranslateZ { get; init; }
    public float Scale { get; init; }
    public float Perspective { get; init; }
    public float OriginX { get; init; }
    public float OriginY { get; init; }

    public Space3D() { Scale = 1f; }

    /// <summary>True when every point maps to itself (no rotation, depth or scale), whatever the camera and origin.</summary>
    public bool IsIdentity => RotateX == 0f && RotateY == 0f && TranslateZ == 0f && Scale == 1f;

    /// <summary>Every field interpolated by <paramref name="t"/> (a CSS transition's per-function interpolation).</summary>
    public static Space3D Lerp(in Space3D a, in Space3D b, float t) => new()
    {
        RotateX = a.RotateX + (b.RotateX - a.RotateX) * t,
        RotateY = a.RotateY + (b.RotateY - a.RotateY) * t,
        TranslateZ = a.TranslateZ + (b.TranslateZ - a.TranslateZ) * t,
        Scale = a.Scale + (b.Scale - a.Scale) * t,
        Perspective = a.Perspective + (b.Perspective - a.Perspective) * t,
        OriginX = a.OriginX + (b.OriginX - a.OriginX) * t,
        OriginY = a.OriginY + (b.OriginY - a.OriginY) * t,
    };

    /// <summary>The scene point <paramref name="p"/> is carried to (before the camera): x, y relative to the origin, z
    /// toward the viewer. Sort planes back to front by the Z of their centres.</summary>
    public (float X, float Y, float Z) ToScene(Point2 p)
    {
        var k = new Kernel(in this);
        return k.ToScene(p);
    }

    /// <summary>Where <paramref name="p"/> lands on screen (same space as <paramref name="p"/>) — the recorder's mapping, for
    /// placing an unprojected label or caption at a plane's projected point. A point at or behind the camera is pinned just
    /// in front of it.</summary>
    public Point2 Project(Point2 p)
    {
        var k = new Kernel(in this);
        return k.Project(p);
    }

    /// <summary>Project every point of <paramref name="src"/> into <paramref name="dst"/> (the trig evaluated once).</summary>
    public void ProjectAll(ReadOnlySpan<Point2> src, Span<Point2> dst)
    {
        var k = new Kernel(in this);
        int n = Math.Min(src.Length, dst.Length);
        for (int i = 0; i < n; i++) dst[i] = k.Project(src[i]);
    }

    private readonly struct Kernel
    {
        private readonly float _ox, _oy, _s, _z, _cy, _sy, _cx, _sx, _d;

        public Kernel(in Space3D sp)
        {
            _ox = sp.OriginX; _oy = sp.OriginY; _s = sp.Scale; _z = sp.TranslateZ; _d = sp.Perspective;
            float ry = sp.RotateY * (MathF.PI / 180f), rx = sp.RotateX * (MathF.PI / 180f);
            _cy = MathF.Cos(ry); _sy = MathF.Sin(ry); _cx = MathF.Cos(rx); _sx = MathF.Sin(rx);
        }

        public (float X, float Y, float Z) ToScene(Point2 p)
        {
            float x = (p.X - _ox) * _s, y = (p.Y - _oy) * _s;
            float x1 = _cy * x + _sy * _z, z1 = -_sy * x + _cy * _z;   // rotateY (CSS rotate3d(0,1,0,a))
            float y2 = _cx * y - _sx * z1, z2 = _sx * y + _cx * z1;     // rotateX (CSS rotate3d(1,0,0,a))
            return (x1, y2, z2);
        }

        public Point2 Project(Point2 p)
        {
            var (x, y, z) = ToScene(p);
            float k = _d > 0f ? _d / MathF.Max(_d - z, _d * 1e-3f) : 1f;
            return new Point2(_ox + x * k, _oy + y * k);
        }
    }
}

/// <summary>
/// The recorder-owned scratch a <c>PathEl.Space</c> draws through: a <see cref="PathData"/> with the source geometry's verbs
/// whose points are the source's projected by the presented <see cref="Space3D"/>. Built by the reconciler (the edge's one
/// allocation) for one verb stream; the recorder re-projects in place only when the space, the source or the scale moved.
/// </summary>
public sealed class PathProjectState
{
    private readonly PathData _scratch;
    private PathData? _source;
    private Space3D _posed;
    private ushort _posedScaleQ;
    private bool _any;

    // Per-contour control-point boxes of the source (the disjointness test before projection), sized at construction.
    private readonly float[] _x0, _x1, _y0, _y1, _keys;
    private readonly int[] _order;

    // The scratch's ControlBounds stay the unprojected hull: nothing reads a PathData's ControlBounds at record time (the
    // command bounds are the realization's own, projected).
    internal PathProjectState(PathData shape)
    {
        _scratch = new PathData(shape, shape.ControlBounds);
        int contours = 0;
        foreach (PathVerb v in shape.Verbs) if (v == PathVerb.MoveTo) contours++;
        _x0 = new float[contours]; _x1 = new float[contours]; _y0 = new float[contours]; _y1 = new float[contours];
        _keys = new float[contours]; _order = new int[contours];
    }

    /// <summary>True when this scratch can carry <paramref name="geometry"/>'s verb stream.</summary>
    internal bool Fits(PathData? geometry) => geometry is not null && geometry.SameVerbs(_scratch);

    /// <summary>Recorder side: <paramref name="source"/> (the target geometry, or a morph's pose — <paramref name="sourceMoved"/>
    /// says its points were just rewritten) projected through <paramref name="space"/>. <paramref name="refresh"/> as
    /// <see cref="PathMorphState.Present"/>. Zero allocation.</summary>
    internal PathData Present(PathData source, in Space3D space, ushort scaleQ, bool sourceMoved, out bool refresh)
    {
        refresh = false;
        if (!_any || sourceMoved || !ReferenceEquals(source, _source) || space != _posed)
        {
            space.ProjectAll(source.Points, _scratch.ScratchPoints);
            if (sourceMoved || !ReferenceEquals(source, _source) || !_any) _scratch.KnownDisjoint = ContoursDisjoint(source);
            _source = source; _posed = space; _any = true;
            refresh = true;
        }
        if (scaleQ != _posedScaleQ) { _posedScaleQ = scaleQ; refresh = true; }
        return _scratch;
    }

    // True when no two contours' control-point boxes overlap (a curve stays inside its control hull, so this is safe for
    // curves too). Sorted by left edge; each box is tested only against the boxes that start before it ends.
    private bool ContoursDisjoint(PathData source)
    {
        ReadOnlySpan<PathVerb> verbs = source.Verbs;
        ReadOnlySpan<Point2> pts = source.Points;
        int m = -1, pi = 0;
        for (int vi = 0; vi < verbs.Length; vi++)
        {
            int take = verbs[vi] switch { PathVerb.MoveTo or PathVerb.LineTo => 1, PathVerb.QuadTo => 2, PathVerb.CubicTo => 3, _ => 0 };
            if (verbs[vi] == PathVerb.MoveTo)
            {
                if (++m >= _x0.Length) return false;
                _x0[m] = _y0[m] = float.MaxValue; _x1[m] = _y1[m] = float.MinValue;
            }
            for (int k = 0; k < take && m >= 0; k++, pi++)
            {
                Point2 p = pts[pi];
                if (p.X < _x0[m]) _x0[m] = p.X; if (p.X > _x1[m]) _x1[m] = p.X;
                if (p.Y < _y0[m]) _y0[m] = p.Y; if (p.Y > _y1[m]) _y1[m] = p.Y;
            }
        }
        int n = m + 1;
        if (n < 2) return false;
        for (int c = 0; c < n; c++) { _order[c] = c; _keys[c] = _x0[c]; }
        _keys.AsSpan(0, n).Sort(_order.AsSpan(0, n));   // keys with items: the sort that allocates nothing
        for (int i = 0; i < n; i++)
        {
            int ci = _order[i];
            for (int j = i + 1; j < n && _x0[_order[j]] < _x1[ci]; j++)
            {
                int cj = _order[j];
                if (_y0[cj] < _y1[ci] && _y0[ci] < _y1[cj]) return false;
            }
        }
        return true;
    }
}
