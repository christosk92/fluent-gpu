using System;
using System.Collections.Generic;
using FluentGpu.Foundation;
using FluentGpu.Scene;

namespace FluentGpu.Animation;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  ANIMATION ENGINE — the slab-based engine (the animation rework, LANDED and LIVE).
//
//  Despite the AnimScheduler.* file names, the class IS `AnimEngine` (a sealed partial split across these files): the
//  rework replaced the old `class Track` / `AnimEngine.cs` model in place (that file + InteractionAnimator.cs were
//  deleted). It owns the AnimValueSlab, the AnimClock, and the per-frame advance→fold→compose→apply tick built on
//  Generators (analytical spring) + absolute-time sampling. AppHost constructs it (`_anim = new AnimEngine`) and drives
//  it every frame (`_anim.Tick`) — this is the production engine, not a dormant substrate.
//
//  Core model implemented: spring (rebase/velocity-handoff retarget) + two-point eased, over the transform / opacity /
//  blur / presented-size / stroke-trim / clip channels, with the proven FromPaint-fold (preserves un-animated channels)
//  + compose ported verbatim from AnimEngine. Wake is per-row CADENCE (AnimClock.cs `Cadence` → `_cadencePeriodMs` +
//  `NextDueMs`, AnimScheduler.Parity.cs): a row states its own frame rate and the host waits for the earliest due one.
//  DONE since: structural enter/exit seeding, SizeMode.Relayout/Reflow (host worklists), ScaleCorrect, the Color channel
//  (brush subsumption), driven sources (Drive + Clocks). Residual PERF follow-ups (within the design's near-zero edge-alloc
//  bound — steady frames are already 0-alloc): the index-based SignalSource table (retires the DrivenClockTable closures)
//  + a shared multi-keyframe arena (retires the per-call Keyframe[] at one-shot Animate/Keyframes seeds).
//  Design: docs/plans/animation-engine-rework-design.md §6.4–§6.7.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

public sealed partial class AnimEngine
{
    private readonly SceneStore _scene;
    private readonly AnimValueSlab _slab = new();
    private readonly List<int> _doneScratch = new(64);   // dead-node slots (reclaim, no SettleRestore); pre-sized so a burst never grows the backing int[] mid-frame (0-alloc steady)
    private readonly List<int> _settledScratch = new(64);   // live rows that reached Done THIS tick, collected during PASS1 so CollectAndFreeDone needn't re-walk all nodes (finding #14)
    private AnimClock _clock;
    private int _parked;                                // live rows on KeepAlive-parked nodes (excluded from HasActive)
    // The previous tick's step — for a StartPending row, the step of the frame that HELD it at t=0 (its seed frame):
    // the reference its first real advance is capped against (PendingStartStep).
    private float _prevTickStepMs;
    // ADDITIVE BASE (CompositeOp.Add/Accumulate rows), per slot: the channel value the row composed ONTO last frame —
    // the Replace rows' output, or the node's un-animated value when the channel has none. PASS2 folds over the node's
    // CURRENT paint, which already holds last frame's additive contribution, so a channel no Replace row rewrites goes
    // back to this base first; without it a lone additive row compounded every frame (Tx += v per tick). NaN = not
    // composed yet. Grown at seed only (StampAdditiveSeed from Get), never in a frame phase.
    private float[] _additiveBase = new float[64];

    public AnimEngine(SceneStore scene) => _scene = scene;

    /// <summary>E21: the frame the next tick poses will not be SHOWN (the main window is still hidden behind its reveal gate, the
    /// window is frozen, or a restore hold keeps an older frame on the glass). Set by the host before every tick. While true a
    /// pending-start row (<see cref="AnimFlags.StartPending"/>: Enter, Stagger, Exit, a flow reveal) does not advance and keeps
    /// its seed-frame hold, so the first frame that IS shown poses it at t = 0 and its clock starts there. The choreography
    /// (order, delays, durations, curves) is unchanged, and a frame that is shown runs exactly as before.</summary>
    public bool HoldPendingStarts { get; set; }

    /// <summary>The scheduler's animation clock (the running sum of the frame steps): the time base the live theme cross-fade
    /// (E20) measures its shared timeline on, so a subtree that joins the fade late lands on the same curve.</summary>
    public double ClockNowMs => _clock.NowMs;

    /// <summary>Due-check slack (ms): a row whose period rounds to 17 ms must still be due on a 16.67 ms frame, and a
    /// 33 ms row on the fourth 8.33 ms tick. Chromium's begin-frame judder margin plays the same role.</summary>
    internal const double CadenceSlackMs = 0.5;

    // `--fg motion` (EngineSwitches.MotionDiag): projected-motion discrimination trace (structural seed/snap/tick).
    private static bool s_motionDiag => FluentGpu.Hosting.EngineSwitches.MotionDiag;

    /// <summary>Live, non-parked rows drive the loop — a parked subtree's looping animation can't defeat the idle stop.</summary>
    public bool HasActive => _slab.Count - _parked > 0;

    // ── frame entry ───────────────────────────────────────────────────────────────────────────────
    /// <summary>Advance the clock by the clamped wall delta (or the resume quantum) and run one tick. The headless
    /// determinism replay calls this with wallNowMs = lastNow + dtFixture, wasIdle=false ⇒ delta == dtFixture exactly.</summary>
    public void RunFrame(double wallNowMs, bool wasIdleOrThrottled)
    {
        _clock.Advance(wallNowMs, wasIdleOrThrottled);
        Tick(in _clock);
    }

    // ── the tick: advance (Generators) → fold (FromPaint) → compose → free ───────────────────────────
    public void Tick(in AnimClock clock)
    {
        if (_traceNameCount > 0) TraceNames();         // `--fg frame-trace`: name the nodes seeded since the last tick
        if (_slab.Count == 0) return;                  // steady frame: zero work
        float step = clock.DeltaMs;
        double nowMs = clock.NowMs;                    // the cadence domain (same clock _lastAdvanceMs/_minDueAtMs use)
        _doneScratch.Clear();
        _settledScratch.Clear();

        // PASS 1 — advance every live, non-parked row to its value at absolute ElapsedMs. Iterates the slab's ACTIVE
        // NODE chain (W6/E12) — O(active nodes), not the Dictionary's O(high-water) entry-array enumeration. Per-node
        // work is order-independent (each row/fold touches only its own node), so chain order carries no semantics.
        for (int nodeIndex = _slab.FirstActiveNode; nodeIndex >= 0; nodeIndex = _slab.NextActiveNode(nodeIndex))
        {
            for (int s = _slab.HeadOnNode(nodeIndex); s >= 0; s = _slab.At(s).NextOnNode)
            {
                ref AnimValue r = ref _slab.At(s);
                if (!_scene.IsLive(r.Node)) { _doneScratch.Add(s); continue; }   // node unmounted → reclaim
                if (r.Has(AnimFlags.Parked)) continue;
                if (RenderOwnsCompositor && IsCompositorRow(in r)) continue;

                // CADENCE gate. A row with its own period (an explicit Cadence.At — a 10Hz HUD) only advances when it is due;
                // in between, Position is HELD and ElapsedMs is untouched, so the row simply isn't redrawn — the loop
                // itself may still be running at panel rate for something else. When it IS due, it steps by the REAL
                // elapsed since its own last advance (never the frame dt): rows sample at absolute ElapsedMs, so the
                // shimmer traverses its keyframes at 30Hz whether the host runs at 30 or 120 fps.
                float stepMs = step;
                bool justSeeded = r.Has(AnimFlags.JustSeeded);
                int periodMs = PeriodMsOf(s);
                // The SEED frame counts as the row's advance #0 (it shows the initial value): it is never held, and it
                // stamps the cadence so the first real step lands one period later and the host's wait is already the
                // row's own period on the very next RecommendedWaitMs.
                if (periodMs > 0)
                {
                    double lastAdvance = _lastAdvanceMs[s];
                    if (lastAdvance > 0d)
                    {
                        double sinceMs = nowMs - lastAdvance;
                        if (sinceMs < periodMs - CadenceSlackMs) continue;   // not due — hold this row entirely
                        stepMs = (float)sinceMs;
                    }
                    _lastAdvanceMs[s] = nowMs;
                }
                // PENDING START (structural enter/exit — AnimFlags.StartPending): the seed frame held this row at t=0, and
                // that frame is the one that first PRESENTED it. Its start time resolves THERE, so the first real advance
                // is the time from that presentation, not this frame's wall step — which also spans the seed frame's own
                // commit work (a page mount making the frame 40-60 ms long). Web Animations resolves a pending play at the
                // first frame after the commit (Gecko Animation::Tick/TryTriggerNow: "trigger on the next tick, with this
                // tick's timestamp"); Flutter's Ticker takes the first vsync after start() as elapsed 0.
                // E21: a frame that will not be shown is not a presentation. The row stays at t = 0 and keeps its seed-frame
                // hold (JustSeeded), so the first SHOWN frame poses t = 0 and the start resolves from there.
                if (HoldPendingStarts && r.Has(AnimFlags.StartPending))
                {
                    r.Flags |= AnimFlags.JustSeeded;
                    continue;
                }
                if (!justSeeded && r.Has(AnimFlags.StartPending))
                {
                    r.Flags &= ~AnimFlags.StartPending;
                    float rawStep = stepMs;
                    if (periodMs == 0) stepMs = PendingStartStep(stepMs, _prevTickStepMs);
                    if (FluentGpu.Hosting.FrameTrace.Enabled)
                        FluentGpu.Hosting.FrameTrace.Anim(FluentGpu.Hosting.TraceAnimPhase.Start, FluentGpu.Hosting.TraceAnimKind.Other,
                            (int)r.Node.Raw.Index, (int)r.Channel, render: false, double.NaN, rawStep, stepMs);
                }
                else if (justSeeded && r.Has(AnimFlags.StartPending) && FluentGpu.Hosting.FrameTrace.Enabled)
                    FluentGpu.Hosting.FrameTrace.Anim(FluentGpu.Hosting.TraceAnimPhase.Hold, FluentGpu.Hosting.TraceAnimKind.Other,
                        (int)r.Node.Raw.Index, (int)r.Channel, render: false, double.NaN, _prevTickStepMs);
                if (r.DelayRemainingMs > 0f && stepMs > 0f && !justSeeded)
                {
                    float consume = MathF.Min(r.DelayRemainingMs, stepMs);
                    r.DelayRemainingMs -= consume;
                    stepMs -= consume;
                    if (r.DelayRemainingMs > 0f)
                    {
                        // hold the start value while delayed (Eval at t=0 returns From/the seeded Position)
                        r.Position = Generators.Eval(in r.Gen, r.Kind, r.Gen.FromV, r.To, 0f).Value;
                        continue;
                    }
                }

                // The SEED frame renders the initial value (ElapsedMs stays 0); the advance begins next frame — matches
                // the old engine's first-frame hold (which the gates encode). Absolute-time sampling keeps it deterministic.
                if (justSeeded) r.Flags &= ~AnimFlags.JustSeeded;
                else if (!r.Has(AnimFlags.Paused)) r.ElapsedMs += stepMs;   // PAUSED (SetPaused): its clock stands still too
                // HELD (AnimEngine.SetHeld): the time runs on, the value stays where it stands — released, the row resumes
                // at the phase the clock has reached, like the render thread's hold. A PAUSED row stands still as well.
                if (r.Has(AnimFlags.Hold | AnimFlags.Paused)) continue;
                if (r.Kind == GenKind.Spring)
                {
                    float rd = RestDeltaFor(r.Channel);
                    Sample sp = Generators.EvalSpring(in r.Gen, r.To, r.ElapsedMs, rd, RestSpeedFor(r.Channel), out float vel);
                    r.Position = sp.Value; r.Velocity = vel;
                    if (sp.Done) r.Flags |= AnimFlags.Done;
                }
                else
                {
                    r.Position = AdvanceTimeline(s, ref r);   // Eased two-point / Keyframes / Driven (uses _keysBySlot + Clocks)
                }
                if (IsSideTableChannel(r.Channel)) WriteSideTable(r.Channel, r.Node, r.Position);   // brush/hover/press → side-table (not NodePaint)
                if (s_motionDiag && IsStructuralChannel(r.Channel))   // once per frame per animated structural row (SizeW/H/LayoutW/H/TranslateX/Y/ScaleX/Y)
                    System.Console.Error.WriteLine($"[motion-diag]   tick node={r.Node.Raw.Index} ch={r.Channel} val={r.Position:0.0}");
                if (r.Has(AnimFlags.Done)) _settledScratch.Add(s);   // #14: collect the just-settled live row now (PASS3 frees it without re-walking every node)
            }
        }

        // PASS 2 — per node: fold its live rows over the node's CURRENT paint (FromPaint preserves un-animated
        // channels — proven; the plan's seed-Default belongs to the Fork-1 compose pass), compose, mark dirty.
        // Same active-node chain as PASS1 (frees are deferred to PASS3, so the chain is stable across both walks).
        for (int nodeIndex = _slab.FirstActiveNode; nodeIndex >= 0; nodeIndex = _slab.NextActiveNode(nodeIndex))
        {
            int head = _slab.HeadOnNode(nodeIndex);
            if (head < 0) continue;
            // skip a node whose rows are all parked / not live
            NodeHandle node = _slab.At(head).Node;
            if (!_scene.IsLive(node)) continue;

            Accum acc = Accum.FromPaint(in _scene.Paint(node));
            bool any = false;
            uint replaced = 0;   // channels a Replace row rewrote this frame (bit = AnimChannel; the enum has < 32 entries)
            // Replace first, then additive — order can't clobber the base.
            for (int s = head; s >= 0; s = _slab.At(s).NextOnNode)
            {
                ref AnimValue r = ref _slab.At(s);
                if (r.Has(AnimFlags.Parked) || r.Has(AnimFlags.Additive) || IsSideTableChannel(r.Channel)
                    || (RenderOwnsCompositor && IsCompositorRow(in r))) continue;
                acc.Fold(r.Channel, Posed(in r, r.Position, in _scene.Bounds(node), _scene.DeviceScale), replace: true); any = true;
                replaced |= 1u << (int)r.Channel;
            }
            // Additive base: a channel no Replace row rewrote goes back to the base its additive rows composed onto last
            // frame (_additiveBase), and a row that settled THIS frame folds into that base (its end value holds, like a
            // settled Replace row's). Every additive row then stamps the base, and the live ones fold on top.
            uint restored = 0;
            for (int s = head; s >= 0; s = _slab.At(s).NextOnNode)
            {
                ref AnimValue r = ref _slab.At(s);
                if (!IsFoldedAdditive(in r)) continue;
                uint bit = 1u << (int)r.Channel;
                if ((restored & bit) == 0)
                {
                    restored |= bit;
                    float b = (replaced & bit) == 0 ? AdditiveBaseOf(s, r.Channel) : float.NaN;
                    if (!float.IsNaN(b)) acc.Fold(r.Channel, b, replace: true);
                }
                if (r.Has(AnimFlags.Done)) { acc.Fold(r.Channel, Posed(in r, r.Position, in _scene.Bounds(node), _scene.DeviceScale), replace: false); any = true; }
            }
            for (int s = head; s >= 0; s = _slab.At(s).NextOnNode)
                if (IsFoldedAdditive(in _slab.At(s))) _additiveBase[s] = acc.Composable(_slab.At(s).Channel);
            for (int s = head; s >= 0; s = _slab.At(s).NextOnNode)
            {
                ref AnimValue r = ref _slab.At(s);
                if (!IsFoldedAdditive(in r) || r.Has(AnimFlags.Done)) continue;
                acc.Fold(r.Channel, Posed(in r, r.Position, in _scene.Bounds(node), _scene.DeviceScale), replace: false); any = true;
            }
            if (any) Compose(node, in acc);
        }

        // PASS 3 — free settled / dead rows.
        foreach (int s in _doneScratch) FreeSlot(s);
        // settled (Done) rows discovered in PASS1's spring/eased branches:
        CollectAndFreeDone();

        // The wake census (min next-due + the display-rate-loop tripwire) is a pure function of the rows we just
        // walked, and every row's due time moved — so recompute it HERE rather than letting the Version memo answer
        // from a pre-tick scan. The host asks NextDueMs several times before the next tick; all of them are O(1).
        RecomputeCensus();
        _prevTickStepMs = step;   // the hold-frame step the next tick's StartPending rows are capped against
    }

    /// <summary>The first real advance of a <see cref="AnimFlags.StartPending"/> row: <paramref name="stepMs"/> is the
    /// wall step since the frame that held it at t=0, <paramref name="heldStepMs"/> that hold frame's OWN step (the steady
    /// frame interval going in). A step more than two steady frames long spans the seed frame's commit work rather than
    /// presented time, so the start resolves at the held frame's presentation and this advance is one steady frame —
    /// the first presented frame after a long page mount starts the entrance at its beginning instead of mid-slide. No
    /// reference (a 0 or &gt; <see cref="AnimClock.MaxDeltaMs"/> hold step — a fast-forward or a resumed clock) leaves
    /// the step alone, so injected-dt replays and fixed-dt frames are unchanged. Pure.</summary>
    internal static float PendingStartStep(float stepMs, float heldStepMs)
        => heldStepMs > 0f && heldStepMs <= AnimClock.MaxDeltaMs && stepMs > 2f * heldStepMs ? heldStepMs : stepMs;

    private void CollectAndFreeDone()
    {
        // Free the rows that reached Done this tick, collected during PASS1's advance walk (finding #14) — no third walk
        // over every node. Kept separate from PASS1 so a free never mutates the chain mid-advance; frees route through
        // FreeSlot (parked census exact) after SettleRestore (resting value), preserving the original per-slot order.
        foreach (int s in _settledScratch)
        {
            AnimChannel ch = _slab.At(s).Channel;
            NodeHandle owner = _slab.At(s).Node;
            if (ch == AnimChannel.RevealExtent) QueueSettled(owner, ch);   // a reveal at rest: its owner's callback
            else if (IsRevealBand(ch))
            {
                // An OPENING band is done: present the laid-out rows as they are. A closing one rests at 0 until its owner's
                // commit removes the rows (BandSettled marks it committed first: it stops presenting the flush they leave).
                int slot = (int)ch - (int)AnimChannel.RevealBand0;
                if (_scene.TryGetRevealBand(owner, slot, out var band) && band.Opening) _scene.ClearRevealBand(owner, slot);
                QueueSettled(owner, ch);
            }
            // A reflow that eased toward the node's AUTO size (declared NaN) lands on the size solved when it was seeded: content that changed
            // under it since (a title that re-sets at the widths a docked panel's slide passes through) would snap the difference on the
            // restore. The host glides on from here instead (AppHost.RunReflowLayout, SettledToAuto).
            if (ch is AnimChannel.LayoutW or AnimChannel.LayoutH && float.IsNaN(_slab.At(s).RestoreTo) && _scene.IsLive(owner)
                && (_scene.Flags(owner) & NodeFlags.Exiting) == 0)
                SettledToAuto.Add((owner, ch, _slab.At(s).To));
            SettleRestore(s);
            FreeSlot(s);
        }
    }

    /// <summary>Reflow rows toward an AUTO size (declared NaN) that completed this tick: the node, the axis and the size the row landed on. The host
    /// compares each with the size the restore solves and, where the content changed under the row, glides on from the landed size
    /// (<see cref="ReflowContinue"/>) instead of letting the difference snap. Cleared by the host.</summary>
    public List<(NodeHandle Node, AnimChannel Channel, float Landed)> SettledToAuto { get; } = new();

    /// <summary>Glide a node whose reflow toward its auto size just landed on <paramref name="landed"/> on to <paramref name="solved"/>, the size its
    /// content now solves to, on the node's own reflow dynamics. False where the node no longer carries a reflow transition.</summary>
    internal bool ReflowContinue(NodeHandle node, AnimChannel ch, float landed, float solved)
    {
        if (!TryGetTransition(node, out var spec) || spec.Size != SizeMode.Reflow) return false;
        // From rest, critically damped: the row it continues has stopped, so the glide on starts slow instead of carrying most of a small residual
        // in its first frame (an eased tween of a short distance reads as a step).
        ReflowSize(node, ch, landed, solved, spec with { Dynamics = TransitionDynamics.Spring(0.30f, 1f), ExitDynamics = null, DelayMs = 0f }, slide: false);
        return Find(node, ch) >= 0;
    }

    private void FreeSlot(int slot)
    {
        ref AnimValue r = ref _slab.At(slot);
        NodeHandle node = r.Node;
        if (r.Has(AnimFlags.ClipAdded)) ReleaseReflowClip(node);   // reflow rows own the clip they added (see AnimFlags.ClipAdded)
        if (r.Has(AnimFlags.Parked)) _parked--;
        if (r.Channel == AnimChannel.RevealExtent) _revealRows--;
        ClearKeys(slot);
        _slab.Free(slot);
    }

    // ── compose (ported from AnimEngine.Tick, lines 698-727) ─────────────────────────────────────────
    private void Compose(NodeHandle node, in Accum acc)
    {
        ref NodePaint p = ref _scene.Paint(node);
        // Snapshot before write — skip TransformDirty/PaintDirty when compose is a true no-op so skip-submit can elide
        // frames for settled hover/press fades and springs at rest that still tick while active.
        Affine2D prevTf = p.LocalTransform;
        float prevOp = p.Opacity, prevBlur = p.BlurSigma, prevSw = p.PresentedW, prevSh = p.PresentedH;
        float prevTrimS = p.StrokeTrimStart, prevTrimE = p.StrokeTrimEnd;
        RectF prevClip = p.ClipRect;
        var tf = Affine2D.Translation(acc.Tx, acc.Ty);
        if (acc.Rot != 0f) tf = tf.Multiply(Affine2D.Rotation(acc.Rot * (MathF.PI / 180f)));
        if (acc.Sx != 1f || acc.Sy != 1f) tf = tf.Multiply(Affine2D.Scale(acc.Sx, acc.Sy));
        // Channel ownership: while a node is the lifted drag visual, DragController owns its transform and opacity for
        // the whole gesture (it re-anchors the translate off the node's CURRENT resting origin every move). Writing
        // them here stomps the drag translate, which RetargetFromRest then double-counts into a per-frame runaway —
        // and a hover/press MotionTarget on a dragged card would fight the lift. Every other channel still composes.
        bool wroteXf = false;
        if ((_scene.Flags(node) & NodeFlags.DragGhost) == 0)
        {
            wroteXf = prevTf != tf || prevOp != acc.Op;
            p.LocalTransform = tf;
            p.Opacity = acc.Op;
        }
        float blur = MathF.Max(0f, acc.Blur);
        bool wrotePaint = prevBlur != blur;
        p.BlurSigma = blur;
        if (!float.IsNaN(acc.Sw)) { wrotePaint |= prevSw != acc.Sw; p.PresentedW = acc.Sw; }
        if (!float.IsNaN(acc.Sh)) { wrotePaint |= prevSh != acc.Sh; p.PresentedH = acc.Sh; }
        if (!float.IsNaN(acc.TrimStart)) { wrotePaint |= prevTrimS != acc.TrimStart; p.StrokeTrimStart = acc.TrimStart; }
        if (!float.IsNaN(acc.TrimEnd)) { wrotePaint |= prevTrimE != acc.TrimEnd; p.StrokeTrimEnd = acc.TrimEnd; }
        if (!float.IsNaN(acc.ClipL) || !float.IsNaN(acc.ClipT) || !float.IsNaN(acc.ClipR) || !float.IsNaN(acc.ClipB))
        {
            ref RectF cb = ref _scene.Bounds(node);
            float cl = float.IsNaN(acc.ClipL) ? 0f : acc.ClipL;
            float ct = float.IsNaN(acc.ClipT) ? 0f : acc.ClipT;
            float cr = float.IsNaN(acc.ClipR) ? cb.W : acc.ClipR;
            float cbm = float.IsNaN(acc.ClipB) ? cb.H : acc.ClipB;
            var clip = RectF.FromLTRB(cl, ct, cr, cbm);
            wrotePaint |= prevClip != clip;
            p.ClipRect = clip;
        }
        if (wroteXf || wrotePaint)
            _scene.Mark(node, NodeFlags.TransformDirty | NodeFlags.PaintDirty);
        // Relayout-mode presented-size change → the host re-solves this subtree (live re-wrap).
        if ((!float.IsNaN(acc.Sw) || !float.IsNaN(acc.Sh)) && (_scene.Flags(node) & NodeFlags.Relayouting) != 0)
            IncrementalRoots.Add(node);
        // SizeMode.Reflow: write the interpolated size into LAYOUT input + dirty the parent — the host re-solves the
        // boundary scope right after this tick, so siblings reflow at the eased size before record (port AnimEngine:733-742).
        if (!float.IsNaN(acc.Lw) || !float.IsNaN(acc.Lh))
        {
            ref LayoutInput li = ref _scene.Layout(node);
            if (!float.IsNaN(acc.Lw)) li.Width = acc.Lw;
            if (!float.IsNaN(acc.Lh)) li.Height = acc.Lh;
            // Exit orphans are detached: their last live Bounds stay at the open size unless we write the Size track
            // into them. ClipsToBounds scissors to Bounds, so a frozen full-height box paints over the rows below.
            if ((_scene.Flags(node) & NodeFlags.Exiting) != 0)
            {
                ref RectF b = ref _scene.Bounds(node);
                if (!float.IsNaN(acc.Lw)) b = new RectF(b.X, b.Y, acc.Lw, b.H);
                if (!float.IsNaN(acc.Lh)) b = new RectF(b.X, b.Y, b.W, acc.Lh);
            }
            MarkReflowLayoutDirty(node);
            _reflowWrote = true;
            ReflowRoots.Add(node);
            ReflowSizeWritten?.Invoke(node);
        }
    }

    // ── seeding (the core public API; mirrors AnimEngine so the AppHost flip is near-drop-in) ────────
    // Animate routes through Keyframes (a 2-keyframe track) exactly as the old AnimEngine did — so the EasingSpec
    // overload carries custom cubic-beziers with full fidelity (the segment easing is preserved). The per-call
    // Keyframe[] alloc matches AnimEngine (parity); the shared keyframe arena is the follow-up.
    public void Animate(NodeHandle node, AnimChannel channel, float from, float to, float durationMs,
                        Easing easing = Easing.EaseInOut, CompositeOp composite = CompositeOp.Replace, float delayMs = 0f)
        => Keyframes(node, channel, [new(0f, from, Easing.Linear), new(1f, to, easing)], durationMs, false, composite, delayMs);

    public void Animate(NodeHandle node, AnimChannel channel, float from, float to, float durationMs,
                        EasingSpec easing, CompositeOp composite = CompositeOp.Replace, float delayMs = 0f)
        => Keyframes(node, channel, [new(0f, from, Easing.Linear), new(1f, to, easing)], durationMs, false, composite, delayMs);

    /// <summary>Evaluate an easing curve (kept for source compatibility with AnimEngine.Ease; impl lives in Foundation).</summary>
    public static float Ease(Easing e, float t) => Easings.Ease(e, t);

    /// <summary>Seed the implicit brush cross-fade as a unified-engine track (0→1 over durationMs) whose value is written
    /// to <c>BrushAnim.T</c> each tick — replacing the deleted per-frame <c>AdvanceBrushAnims</c> ticker. No first-frame
    /// hold (the old ticker advanced immediately), so the brush-transition gates (E3/cp7.g) are unaffected.</summary>
    public void SeedBrushFade(NodeHandle node, float durationMs)
        => SeedEased(node, AnimChannel.BrushFade, 0f, 1f, durationMs, Easing.Linear);

    /// <summary>E20: seed the brush cross-fade part-way along a shared timeline — progress <paramref name="fromT"/> → 1 over the
    /// <paramref name="remainingMs"/> that timeline has left, so a node that joins a running theme fade late (a parked page
    /// that comes back mid-fade) shows the same <c>T</c> as the nodes that started with it. Linear, like every brush fade.</summary>
    public void SeedBrushFade(NodeHandle node, float remainingMs, float fromT)
        => SeedEased(node, AnimChannel.BrushFade, fromT, 1f, remainingMs, Easing.Linear);

    /// <summary>Seed (or retarget) a 0-ALLOC two-point eased track From→To over durationMs with a NAMED curve — no
    /// Keyframe[] (AdvanceTimeline's two-point branch reads Gen.FromV/To/EaseId directly). No first-frame hold: the fade
    /// advances immediately, matching the deleted AdvanceBrushAnims/InteractionAnimator tickers. This is the 0-alloc seed
    /// the side-table fades (brush/hover/press) need on the hot path — Animate() routes through Keyframes(), which
    /// allocates a Keyframe[] per call (fine for one-shot enter/exit, not for frequent hover/press/brush edges).</summary>
    public void SeedEased(NodeHandle node, AnimChannel channel, float from, float to, float durationMs, Easing ease)
    {
        if (Snapping && TryLandAtEnd(node, channel, to)) return;   // SnapScope: end value now, no row
        int s = Get(node, channel, false);
        ref AnimValue r = ref _slab.At(s);
        r.Kind = GenKind.Eased;
        r.Gen = Generators.BakeEased(from, durationMs <= 0f ? 1f : durationMs, ease);
        r.To = to;
        r.Position = from; r.Velocity = 0f; r.ElapsedMs = 0f; r.DelayRemainingMs = 0f;
        r.Flags &= ~(AnimFlags.Done | AnimFlags.Driven | AnimFlags.Loop | AnimFlags.JustSeeded);
        r.DrivenSrc = AnimValue.WallClock;
        ClearKeys(s);   // ensure no stale Keyframe[] → AdvanceTimeline takes the 0-alloc two-point branch
        _slab.BumpVersion();   // a retarget can rewrite Loop in place (no slab call) — keep the census memo honest
    }

    /// <summary>Channels that drive a side-table (BrushAnim.T / InteractionAnim.HoverT/PressT) rather than NodePaint —
    /// PASS1 writes them directly; PASS2 skips them so they never touch the transform/paint accumulator. The subsumption
    /// seam for the deleted AdvanceBrushAnims + InteractionAnimator tickers.</summary>
    private static bool IsSideTableChannel(AnimChannel ch)
        => ch == AnimChannel.BrushFade || ch == AnimChannel.HoverFade || ch == AnimChannel.PressFade
           || IsRevealBand(ch) || ch == AnimChannel.GlyphWipeSplit || ch == AnimChannel.RevealExtent || ch == AnimChannel.PathMorph
           || ch == AnimChannel.PathSpace;

    private void WriteSideTable(AnimChannel ch, NodeHandle node, float v)
    {
        switch (ch)
        {
            case AnimChannel.BrushFade: _scene.SetBrushAnimT((int)node.Raw.Index, v); break;
            case AnimChannel.HoverFade: _scene.SetInteractT(node, press: false, v); break;
            case AnimChannel.PressFade: _scene.SetInteractT(node, press: true, v); break;
            case >= AnimChannel.RevealBand0 and <= AnimChannel.RevealBand3: _scene.SetRevealBandPresented(node, (int)ch - (int)AnimChannel.RevealBand0, v); break;
            case AnimChannel.GlyphWipeSplit: _scene.SetGlyphWipeSplit(node, v); break;
            case AnimChannel.RevealExtent: break;   // read straight off the row by PropagateFlowReveals
            case AnimChannel.PathMorph: _scene.SetPathMorphT(node, v); break;
            case AnimChannel.PathSpace: _scene.SetPathSpaceT(node, v); break;
        }
    }

    /// <summary>Active hover/press fade rows — the census that replaces <c>InteractionAnimator.ActiveCount</c> (a walk
    /// over active rows; read by the MemCensus diagnostic, not the hot path).</summary>
    public int HoverPressTrackCount
    {
        get
        {
            int n = 0;
            for (int nodeIndex = _slab.FirstActiveNode; nodeIndex >= 0; nodeIndex = _slab.NextActiveNode(nodeIndex))
                for (int s = _slab.HeadOnNode(nodeIndex); s >= 0; s = _slab.At(s).NextOnNode)
                {
                    AnimChannel c = _slab.At(s).Channel;
                    if (c == AnimChannel.HoverFade || c == AnimChannel.PressFade) n++;
                }
            return n;
        }
    }

    /// <summary>Spring toward <paramref name="to"/>. If a spring already runs on this node+channel it RETARGETS by
    /// rebase (read current value+velocity, reset ElapsedMs, re-bake A/B) — velocity-continuous, no snap (plan §6.7).
    /// <paramref name="initialVelocity"/> seeds v0 on the FRESH-seed path only (a gesture release injecting its lift
    /// speed into the settle spring); a retarget already carries the live row's velocity and ignores it.</summary>
    public void Spring(NodeHandle node, AnimChannel channel, float to, in SpringParams spring,
                       float? initial = null, float initialVelocity = 0f,
                       CompositeOp composite = CompositeOp.Replace, float delayMs = 0f)
    {
        if (Snapping && composite == CompositeOp.Replace && TryLandAtEnd(node, channel, to)) return;   // SnapScope: end value now, no row
        int existing = Find(node, channel);
        if (existing >= 0 && _slab.At(existing).Kind == GenKind.Spring)
        {
            ref AnimValue e = ref _slab.At(existing);
            float curV = e.Position, curVel = e.Velocity;     // current state from the last tick
            e.To = to;
            e.Gen = Generators.BakeSpring(in spring, x0: curV - to, v0: curVel);
            e.ElapsedMs = 0f; e.DelayRemainingMs = 0f;        // retarget keeps moving (no first-frame hold)
            e.Flags &= ~(AnimFlags.Done | AnimFlags.JustSeeded);
            StampCompositorSeed(existing, newInstance: false, explicitFrom: false);
            _slab.BumpVersion();   // in-place flag rewrite — keep the census memo honest
            return;
        }
        int s = Get(node, channel, composite != CompositeOp.Replace);
        ref AnimValue r = ref _slab.At(s);
        float start = initial ?? CurrentValue(node, channel);
        r.Kind = GenKind.Spring;
        r.To = to; r.Position = start; r.Velocity = initialVelocity; r.ElapsedMs = 0f;
        r.Gen = Generators.BakeSpring(in spring, x0: start - to, v0: initialVelocity);
        r.DelayRemainingMs = MathF.Max(0f, delayMs);
        // A spring runs on wall-time: drop a Drive() row's signal source with its flag (as Keyframes/SeedEased do), or the
        // census reads it as signal-woken (never timer-due) and the compositor refuses it — it would stall mid-flight.
        r.Flags = (r.Flags & ~(AnimFlags.Done | AnimFlags.Loop | AnimFlags.Driven)) | AnimFlags.JustSeeded;
        r.DrivenSrc = AnimValue.WallClock;
        _slab.BumpVersion();   // Get may retarget an existing slot in place (no slab call) — keep the census memo honest
    }

    /// <summary>Re-seed a spring FROM <paramref name="from"/> toward <paramref name="to"/>, keeping the live row's velocity
    /// (times <paramref name="velocityScale"/>). For a retarget whose caller has CHANGED the channel's basis (a re-based
    /// model box): <see cref="Spring"/>'s retarget continues from the row's own old-basis position, which would jump; this
    /// one starts at the caller's re-based value: the row's value times <paramref name="velocityScale"/>, plus a shift. A
    /// render-owned row's value here is only the last imported feedback pose, so the render thread moves that start by how
    /// far its own pose has run since, scaled the same way (<see cref="MarkSeedRelative"/>), instead of stepping back.
    /// With no live spring row it is a fresh <see cref="Spring"/> seed from <paramref name="from"/>.</summary>
    internal void RebaseSpring(NodeHandle node, AnimChannel channel, float to, in SpringParams spring, float from,
                               float velocityScale = 1f)
    {
        if (Snapping && TryLandAtEnd(node, channel, to)) return;   // SnapScope: end value now, no row
        int existing = Find(node, channel);
        if (existing < 0 || _slab.At(existing).Kind != GenKind.Spring)
        {
            Spring(node, channel, to, in spring, initial: from);
            return;
        }
        ref AnimValue e = ref _slab.At(existing);
        float uiBase = e.Position, vel = e.Velocity * velocityScale;
        e.To = to; e.Position = from; e.Velocity = vel;
        e.Gen = Generators.BakeSpring(in spring, x0: from - to, v0: vel);
        e.ElapsedMs = 0f; e.DelayRemainingMs = 0f;        // keeps moving (no first-frame hold), like a retarget
        e.Flags &= ~(AnimFlags.Done | AnimFlags.JustSeeded);
        StampCompositorSeed(existing, newInstance: false, explicitFrom: true);
        MarkSeedRelative(existing, uiBase, velocityScale);
        _slab.BumpVersion();   // in-place flag rewrite — keep the census memo honest
    }

    /// <summary>The tween counterpart of <see cref="RebaseSpring"/>: an <see cref="Animate"/> FROM <paramref name="from"/>,
    /// the caller's re-basing of the row's current value (times <paramref name="driftScale"/>, plus a shift), so a
    /// render-owned row continues from the render thread's pose rather than the older imported one.</summary>
    internal void RebaseTween(NodeHandle node, AnimChannel channel, float from, float to, float durationMs, EasingSpec easing,
                              float driftScale = 1f)
    {
        int existing = Find(node, channel);
        float uiBase = existing >= 0 ? _slab.At(existing).Position : float.NaN;
        Animate(node, channel, from, to, durationMs, easing);
        if (!float.IsNaN(uiBase)) MarkSeedRelative(Find(node, channel), uiBase, driftScale);
    }

    /// <summary>Bring <paramref name="node"/>'s presentation rows (an entrance's opacity, translate, scale, rotation, blur) to their rest targets
    /// now: each is re-seeded as a 1 ms tween at its target, so the next tick composes the rest pose and frees it. A part a skeleton reveal holds
    /// in place (SkeletonReveal.RevealAround) takes no mount entrance either: it was already on screen as itself.</summary>
    internal void SettlePresentation(NodeHandle node)
    {
        Span<(AnimChannel Channel, float To)> rows = stackalloc (AnimChannel, float)[8];
        int n = 0;
        for (int s = _slab.HeadOnNode((int)node.Raw.Index); s >= 0 && n < rows.Length; s = _slab.At(s).NextOnNode)
        {
            ref AnimValue r = ref _slab.At(s);
            if (r.Channel is AnimChannel.Opacity or AnimChannel.TranslateX or AnimChannel.TranslateY or AnimChannel.ScaleX or AnimChannel.ScaleY
                or AnimChannel.Rotation or AnimChannel.BlurSigma)
                rows[n++] = (r.Channel, r.To);
        }
        for (int i = 0; i < n; i++) Animate(node, rows[i].Channel, rows[i].To, rows[i].To, 1f, Easing.Linear);
    }

    public void Cancel(NodeHandle node, AnimChannel channel)
    {
        int s = Find(node, channel);
        if (s >= 0) FreeSlot(s);
    }

    public void CancelAll(NodeHandle node)
    {
        int idx = (int)node.Raw.Index;
        // adjust the parked census before the bulk clear
        for (int s = _slab.HeadOnNode(idx); s >= 0; s = _slab.At(s).NextOnNode)
        {
            if (_slab.At(s).Has(AnimFlags.Parked)) _parked--;
            if (_slab.At(s).Has(AnimFlags.ClipAdded)) ReleaseReflowClip(node);   // ClearNode bypasses FreeSlot
            if (_slab.At(s).Channel == AnimChannel.RevealExtent) _revealRows--;
        }
        _slab.ClearNode(idx);
    }

    /// <summary>Quiesce / resume a node's rows on a KeepAlive park edge (idempotent; keeps the parked census exact).</summary>
    public void SetNodeParked(NodeHandle node, bool parked)
    {
        for (int s = _slab.HeadOnNode((int)node.Raw.Index); s >= 0; s = _slab.At(s).NextOnNode)
        {
            ref AnimValue r = ref _slab.At(s);
            bool was = r.Has(AnimFlags.Parked);
            if (was == parked) continue;
            if (parked) { r.Flags |= AnimFlags.Parked; _parked++; }
            else { r.Flags &= ~AnimFlags.Parked; _parked--; }
        }
    }

    /// <summary>Write one already-cancelled animation channel to retained paint immediately. This is the composition
    /// equivalent of WinUI's direct <c>Visual.Offset/Scale/Opacity</c> reset: unlike seeding a zero-distance timeline,
    /// the new value is observable by geometry reads in the same layout-effect drain. The caller owns cancellation.</summary>
    internal void ApplyImmediate(NodeHandle node, AnimChannel channel, float value)
    {
        if (!_scene.IsLive(node)) return;
        if (IsSideTableChannel(channel))
        {
            WriteSideTable(channel, node, value);
            return;
        }

        var acc = Accum.FromPaint(in _scene.Paint(node));
        acc.Fold(channel, value, replace: true);
        Compose(node, in acc);
    }

    /// <summary>Hold (or release) the row on <paramref name="node"/>/<paramref name="channel"/> IN PLACE: while held its
    /// value stays exactly where it stands — on the render thread, the value it last posed, which is the pixel on screen —
    /// and its time keeps running, so a release resumes at the phase the clock has reached (a looping meter frozen under
    /// a hover picks up its loop where it would have been, never restarting it). Nothing is re-seeded and a held row asks
    /// for no frames. No-op without a live row. Re-seeding the channel clears the hold.</summary>
    public void SetHeld(NodeHandle node, AnimChannel channel, bool held)
    {
        int s = Find(node, channel);
        if (s < 0) return;
        ref AnimValue r = ref _slab.At(s);
        if (r.Has(AnimFlags.Hold) == held) return;
        if (held) r.Flags |= AnimFlags.Hold; else r.Flags &= ~AnimFlags.Hold;
        _slab.BumpVersion();   // in-place flag rewrite — keep the census memo honest
    }

    /// <summary>Pause (or resume) the row on <paramref name="node"/>/<paramref name="channel"/> IN PLACE: a
    /// <see cref="SetHeld"/> whose CLOCK stops too (<see cref="AnimFlags.Paused"/>, its own flag beside a hold's). While paused its value stays the pixel on
    /// screen and it asks for no frames; resumed, it continues from the exact phase it stopped at, so an ambient loop (a
    /// drift, a Ken Burns pan) paused for minutes picks up where it stood instead of jumping to wherever its clock would
    /// have run. No-op without a live row. Re-seeding the channel clears the pause. Resuming releases only a pause, never a
    /// plain <see cref="SetHeld"/> hold.</summary>
    public void SetPaused(NodeHandle node, AnimChannel channel, bool paused)
    {
        int s = Find(node, channel);
        if (s < 0) return;
        ref AnimValue r = ref _slab.At(s);
        if (r.Has(AnimFlags.Paused) == paused) return;
        if (paused) r.Flags |= AnimFlags.Paused; else r.Flags &= ~AnimFlags.Paused;
        _slab.BumpVersion();   // in-place flag rewrite — keep the census memo honest
    }

    /// <summary>The live value of an in-flight row (so an interrupting tween departs from where it is, not a recomputed
    /// endpoint). False = no live row → caller uses its resting value.</summary>
    public bool TryGetTrackValue(NodeHandle node, AnimChannel channel, out float value)
    {
        int s = Find(node, channel);
        if (s >= 0 && !_slab.At(s).Has(AnimFlags.Done)) { value = _slab.At(s).Position; return true; }
        value = 0f; return false;
    }

    /// <summary>How far the node's live translate rows have it from where they rest: for each live, undriven TranslateX/Y row,
    /// its position minus its target, summed per axis. True when the node has a live translate or scale row at all (a scale
    /// moves its rect too, which this cannot express, so a caller that needs the rest rect knows it is not there yet:
    /// <paramref name="scaling"/>). A node's rest rect is <c>SceneStore.AbsoluteRect</c> minus these offsets summed up its parent
    /// chain (the connected navigation flight's destination). O(rows on the node), allocation-free.</summary>
    internal bool RestOffset(NodeHandle node, out float dx, out float dy, out bool scaling)
    {
        dx = 0f; dy = 0f;
        scaling = false;
        bool live = false;
        for (int s = _slab.HeadOnNode((int)node.Raw.Index); s >= 0; s = _slab.At(s).NextOnNode)
        {
            ref readonly AnimValue r = ref _slab.At(s);
            if (r.Has(AnimFlags.Done)) continue;
            switch (r.Channel)
            {
                case AnimChannel.TranslateX: live = true; if (!r.Has(AnimFlags.Driven)) dx += r.Position - r.To; break;
                case AnimChannel.TranslateY: live = true; if (!r.Has(AnimFlags.Driven)) dy += r.Position - r.To; break;
                case AnimChannel.ScaleX or AnimChannel.ScaleY: live = true; scaling = true; break;
            }
        }
        return live;
    }

    /// <summary>Does <paramref name="node"/> have a live (unsettled) row on <paramref name="channel"/>? O(rows on the node).</summary>
    internal bool HasLiveRow(NodeHandle node, AnimChannel channel)
    {
        int s = Find(node, channel);
        return s >= 0 && !_slab.At(s).Has(AnimFlags.Done);
    }

    /// <summary>Does a live (unsettled) row drive the node's pose: its opacity, translate or scale? An entrance cascade leaves such a
    /// node to the track that owns it (its own mount Enter, a hover lift), since its paint is then not its authored rest.</summary>
    internal bool DrivesPose(NodeHandle node)
    {
        for (int s = _slab.HeadOnNode((int)node.Raw.Index); s >= 0; s = _slab.At(s).NextOnNode)
        {
            ref readonly AnimValue r = ref _slab.At(s);
            if (r.Has(AnimFlags.Done)) continue;
            if (r.Channel is AnimChannel.Opacity or AnimChannel.TranslateX or AnimChannel.TranslateY or AnimChannel.ScaleX or AnimChannel.ScaleY)
                return true;
        }
        return false;
    }

    // ── chain helpers ────────────────────────────────────────────────────────────────────────────
    private int Find(NodeHandle node, AnimChannel ch)
    {
        for (int s = _slab.HeadOnNode((int)node.Raw.Index); s >= 0; s = _slab.At(s).NextOnNode)
            if (_slab.At(s).Channel == ch) return s;
        return -1;
    }

    /// <summary>Whether the replace row on <paramref name="ch"/> is still running toward <paramref name="to"/> on its own
    /// clock: not settled, looping, signal-driven, held or paused (a re-seed is what releases those). Re-seeding such a
    /// row toward the same value only restarts it (see <c>SeedGesture</c>).</summary>
    private bool HeadsTo(NodeHandle node, AnimChannel ch, float to)
    {
        for (int s = _slab.HeadOnNode((int)node.Raw.Index); s >= 0; s = _slab.At(s).NextOnNode)
        {
            ref AnimValue r = ref _slab.At(s);
            if (r.Channel != ch || r.Has(AnimFlags.Additive)) continue;
            return r.To == to && !r.Has(AnimFlags.Done | AnimFlags.Loop | AnimFlags.Driven | AnimFlags.Hold | AnimFlags.Paused);
        }
        return false;
    }

    private int Get(NodeHandle node, AnimChannel ch, bool additive)
    {
        int idx = (int)node.Raw.Index;
        if (!additive)
            for (int s = _slab.HeadOnNode(idx); s >= 0; s = _slab.At(s).NextOnNode)
                if (_slab.At(s).Channel == ch && !_slab.At(s).Has(AnimFlags.Additive))
                {
                    ClearKeys(s);
                    ResetCadence(s);   // a re-seed inherits nothing: display rate unless this seed asks for a cadence
                    _slab.At(s).Flags &= ~(AnimFlags.SnapDevicePx | AnimFlags.Hold | AnimFlags.Paused);   // …nor a pixel snap, a hold or a pause
                    StampCompositorSeed(s, newInstance: false, explicitFrom: true);
                    return s;
                }
        var seed = new AnimValue { Node = node, Channel = ch };
        if (additive) seed.Flags |= AnimFlags.Additive;
        if ((_scene.Flags(node) & NodeFlags.Parked) != 0) { seed.Flags |= AnimFlags.Parked; _parked++; }
        int added = _slab.Add(idx, in seed);
        if (ch == AnimChannel.RevealExtent) _revealRows++;
        // The ONLY place the cadence side arrays grow — the same seed-time path that grows the slab's own _rows
        // (never a frame phase), and the write that stops a recycled slot inheriting its predecessor's cadence.
        ResetCadence(added);
        if (additive) StampAdditiveSeed(added);   // the row's additive base starts un-composed (PASS2 stamps it)
        StampCompositorSeed(added, newInstance: true, explicitFrom: true);
        return added;
    }

    /// <summary>An additive row PASS2 folds: live (not parked) on a NodePaint channel. Additive rows are never compositor
    /// rows (<see cref="IsCompositorRowStatic"/>), so the render thread never owns one.</summary>
    private static bool IsFoldedAdditive(in AnimValue r)
        => r.Has(AnimFlags.Additive) && !r.Has(AnimFlags.Parked) && !IsSideTableChannel(r.Channel);

    /// <summary>The base the additive rows on <paramref name="ch"/> composed onto last frame: the first stamp from
    /// <paramref name="first"/> (the channel's first additive row on the node's chain) on. A row seeded since is NaN, and
    /// <see cref="AnimValueSlab.Add"/> PREPENDS, so the older rows keep their order and all carry the same stamp.
    /// NaN = none yet (the channel's first frame composes onto the current paint, which holds no additive contribution).</summary>
    private float AdditiveBaseOf(int first, AnimChannel ch)
    {
        for (int s = first; s >= 0; s = _slab.At(s).NextOnNode)
        {
            ref AnimValue r = ref _slab.At(s);
            if (r.Channel == ch && IsFoldedAdditive(in r) && !float.IsNaN(_additiveBase[s])) return _additiveBase[s];
        }
        return float.NaN;
    }

    /// <summary>Grow <see cref="_additiveBase"/> to cover <paramref name="slot"/> and mark the fresh additive row
    /// un-composed. Called from <see cref="Get"/> ONLY — a seed-time path, never a frame phase.</summary>
    private void StampAdditiveSeed(int slot)
    {
        if (slot >= _additiveBase.Length)
        {
            int cap = _additiveBase.Length == 0 ? 64 : _additiveBase.Length;
            while (cap <= slot) cap *= 2;
            Array.Resize(ref _additiveBase, cap);
        }
        _additiveBase[slot] = float.NaN;
    }

    // Positions and extents in DIP (a bounds FLIP's translate, a Reflow / Relayout / Reveal size) rest in device pixels
    // (Generators.DevicePxRestDelta / DevicePxRestSpeed): the 0.01/s speed floor kept the stage's Cinema <-> Theatre pane spring
    // re-solving layout ~20 frames after its last visible pixel, and every such frame moved the video placement that follows it.
    private float RestDeltaFor(AnimChannel ch)
        => ch is AnimChannel.RevealExtent or (>= AnimChannel.RevealBand0 and <= AnimChannel.RevealBand3) ? 0.5f
         : Generators.IsDipPositionChannel(ch) ? Generators.DipRest(Generators.DevicePxRestDelta, _scene.DeviceScale)
         : Generators.RestDelta;

    // RevealExtent and the reveal bands are in DIP: rest once the edge is within RestDeltaFor (0.5 DIP) and slower than
    // 8 DIP/s (< 0.07 DIP per 120 Hz frame) — the normalized 0.01/s floor held a 90-DIP reveal ~0.75 s (and the Expander's
    // unmount with it), and a 494-DIP sidebar band ~0.2 s past where it visibly landed (its collapse commit with it).
    private float RestSpeedFor(AnimChannel ch)
        => ch is AnimChannel.RevealExtent or (>= AnimChannel.RevealBand0 and <= AnimChannel.RevealBand3) ? 8f
         : Generators.IsDipPositionChannel(ch) ? Generators.DipRest(Generators.DevicePxRestSpeed, _scene.DeviceScale)
         : Generators.RestSpeed;

    /// <summary>The node's current value on a channel (read from composited paint) — the fresh spring's start point.
    /// Ported from AnimEngine.CurrentValue.</summary>
    private float CurrentValue(NodeHandle node, AnimChannel ch)
    {
        ref NodePaint p = ref _scene.Paint(node);
        return ch switch
        {
            AnimChannel.TranslateX => p.LocalTransform.Dx,
            AnimChannel.TranslateY => p.LocalTransform.Dy,
            // Scale is the matrix COLUMN's length, as Accum.FromPaint reads it: Compose builds Translation * Rotation *
            // Scale, so on a rotated node the diagonal is scale·cos(rotation), and a fresh `from: null` scale row on a
            // tilted card (a WhileHover Scale over Rotation -11) started at 0.982 — it shrank before it grew. An
            // unrotated node keeps the signed diagonal, so a mirror flip still reads -1.
            AnimChannel.ScaleX => p.LocalTransform.M12 == 0f ? p.LocalTransform.M11
                : MathF.Sqrt(p.LocalTransform.M11 * p.LocalTransform.M11 + p.LocalTransform.M12 * p.LocalTransform.M12),
            AnimChannel.ScaleY => p.LocalTransform.M21 == 0f ? p.LocalTransform.M22
                : MathF.Sqrt(p.LocalTransform.M21 * p.LocalTransform.M21 + p.LocalTransform.M22 * p.LocalTransform.M22),
            AnimChannel.Opacity => p.Opacity,
            AnimChannel.SizeW => !float.IsNaN(p.PresentedW) ? p.PresentedW : _scene.Bounds(node).W,
            AnimChannel.SizeH => !float.IsNaN(p.PresentedH) ? p.PresentedH : _scene.Bounds(node).H,
            AnimChannel.LayoutW => _scene.Bounds(node).W,
            AnimChannel.LayoutH => _scene.Bounds(node).H,
            AnimChannel.RevealExtent => _scene.Bounds(node).H,
            AnimChannel.BlurSigma => p.BlurSigma,
            AnimChannel.StrokeTrimStart => !float.IsNaN(p.StrokeTrimStart) ? p.StrokeTrimStart : 0f,
            AnimChannel.StrokeTrimEnd => !float.IsNaN(p.StrokeTrimEnd) ? p.StrokeTrimEnd : 1f,
            AnimChannel.PathMorph => _scene.TryGetPath(node, out var morphing) ? morphing.MorphT : 1f,
            AnimChannel.PathSpace => _scene.TryGetPath(node, out var spaced) ? spaced.SpaceT : 1f,
            >= AnimChannel.RevealBand0 and <= AnimChannel.RevealBand3 => _scene.TryGetRevealBand(node, (int)ch - (int)AnimChannel.RevealBand0, out var band) && float.IsFinite(band.Presented) ? band.Presented : 0f,
            // Rotation IS recoverable — Accum.Decompose is exact for a T·R·S transform (rotation composed BEFORE scale
            // in Compose: tf = Translation * Rotation * Scale; a mirror keeps its sign on a scale axis). Matches
            // Accum.FromPaint's decomposition below, so a fresh CurrentValue read and a
            // live PASS2 fold agree on the same node. Before this arm existed, an eased `from: null` gesture-channel
            // retarget (SeedTargetOver → SeedChannel with initial=null) departed from 0 regardless of the live angle —
            // a rotated node would visibly snap to 0° and ease FROM there instead of from where it already was.
            AnimChannel.Rotation => Accum.RotationOf(in p.LocalTransform),
            _ => 0f,
        };
    }

    // ── fold accumulator (ported from AnimEngine.Accum) ──────────────────────────────────────────────
    internal struct Accum
    {
        public float Tx, Ty, Sx, Sy, Rot, Op, Sw, Sh, TrimStart, TrimEnd;
        public float ClipL, ClipT, ClipR, ClipB;
        public float Lw, Lh;
        public float Blur;

        /// <summary>Split <paramref name="tf"/>'s linear part into Compose's R(<paramref name="rotDeg"/>)·S(<paramref name="sx"/>,
        /// <paramref name="sy"/>). A mirror (negative determinant) keeps its sign on a scale axis instead of reading as a
        /// 180° turn: ScaleX = -1 decomposed as |sx|·R(180°) re-composed to diag(-1,-1), flipping the glyph upside down
        /// the moment any row (even an opacity fade) composed the node. The sign rides X when the mapped X axis points
        /// left (M11 &lt; 0, so the residual rotation stays within ±90°), else Y, so an authored Scale(-1,1) / Scale(1,-1)
        /// comes back exactly as written.</summary>
        internal static void Decompose(in Affine2D tf, out float sx, out float sy, out float rotDeg)
        {
            sx = MathF.Sqrt(tf.M11 * tf.M11 + tf.M12 * tf.M12);
            sy = MathF.Sqrt(tf.M21 * tf.M21 + tf.M22 * tf.M22);
            float rx = tf.M11, ry = tf.M12;
            if (tf.M11 * tf.M22 - tf.M12 * tf.M21 < 0f)
            {
                if (tf.M11 < 0f) { sx = -sx; rx = -rx; ry = -ry; }
                else sy = -sy;
            }
            rotDeg = (rx != 0f || ry != 0f) ? MathF.Atan2(ry, rx) * (180f / MathF.PI) : 0f;
        }

        /// <summary>The rotation <see cref="Decompose"/> reads: CurrentValue's Rotation start point, so a fresh read and a
        /// live PASS2 fold agree on the same node (mirrored ones included).</summary>
        internal static float RotationOf(in Affine2D tf)
        {
            Decompose(in tf, out _, out _, out float rotDeg);
            return rotDeg;
        }

        public static Accum FromPaint(in NodePaint p)
        {
            var tf = p.LocalTransform;
            Decompose(in tf, out float sx, out float sy, out float rot);
            var a = new Accum
            {
                Tx = tf.Dx, Ty = tf.Dy, Sx = sx == 0f ? 1f : sx, Sy = sy == 0f ? 1f : sy, Rot = rot,
                Op = p.Opacity, Sw = p.PresentedW, Sh = p.PresentedH,
                TrimStart = p.StrokeTrimStart, TrimEnd = p.StrokeTrimEnd,
                ClipL = float.NaN, ClipT = float.NaN, ClipR = float.NaN, ClipB = float.NaN,
                Lw = float.NaN, Lh = float.NaN, Blur = p.BlurSigma,
            };
            if (!p.ClipRect.IsInfinite)
            {
                a.ClipL = p.ClipRect.X; a.ClipT = p.ClipRect.Y; a.ClipR = p.ClipRect.Right; a.ClipB = p.ClipRect.Bottom;
            }
            return a;
        }

        public void Fold(AnimChannel ch, float v, bool replace)
        {
            bool add = !replace;
            switch (ch)
            {
                case AnimChannel.TranslateX: Tx = add ? Tx + v : v; break;
                case AnimChannel.TranslateY: Ty = add ? Ty + v : v; break;
                case AnimChannel.ScaleX: Sx = add ? Sx * v : v; break;
                case AnimChannel.ScaleY: Sy = add ? Sy * v : v; break;
                case AnimChannel.Rotation: Rot = add ? Rot + v : v; break;
                case AnimChannel.Opacity: Op = add ? Op * v : v; break;
                case AnimChannel.SizeW: Sw = v; break;
                case AnimChannel.SizeH: Sh = v; break;
                case AnimChannel.StrokeTrimStart: TrimStart = v; break;
                case AnimChannel.StrokeTrimEnd: TrimEnd = v; break;
                case AnimChannel.ClipL: ClipL = v; break;
                case AnimChannel.ClipT: ClipT = v; break;
                case AnimChannel.ClipR: ClipR = v; break;
                case AnimChannel.ClipB: ClipB = v; break;
                case AnimChannel.LayoutW: Lw = v; break;
                case AnimChannel.LayoutH: Lh = v; break;
                case AnimChannel.BlurSigma: Blur = add ? Blur + v : v; break;
            }
        }

        /// <summary>The value <see cref="Fold"/> composes onto for <paramref name="ch"/> (add / multiply). NaN for a channel
        /// a fold always overwrites — it has no additive base.</summary>
        public readonly float Composable(AnimChannel ch) => ch switch
        {
            AnimChannel.TranslateX => Tx, AnimChannel.TranslateY => Ty, AnimChannel.ScaleX => Sx, AnimChannel.ScaleY => Sy,
            AnimChannel.Rotation => Rot, AnimChannel.Opacity => Op, AnimChannel.BlurSigma => Blur, _ => float.NaN,
        };
    }
}
