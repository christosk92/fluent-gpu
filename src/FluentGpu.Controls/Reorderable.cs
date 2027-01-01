using FluentGpu.Dsl;
using FluentGpu.Foundation;
using FluentGpu.Input;
using FluentGpu.Reconciler;
using FluentGpu.Scene;
using FluentGpu.Signals;

namespace FluentGpu.Controls;

/// <summary>The four milestones of a reorder that a screen reader must hear (the Primer / React-Aria sortable model):
/// the lift, every slot change while lifted, the commit, and the abort. Nothing else is announced — a drag that never
/// leaves its home slot has no news in it.</summary>
public enum ReorderAnnounceKind : byte
{
    /// <summary>The item was lifted (Space, or a pointer promotion). "Grabbed X. Position 3 of 12."</summary>
    Grab,
    /// <summary>The pending insertion slot moved. Coalesced — see <see cref="Announcer.SayThrottled"/>.</summary>
    Move,
    /// <summary>The lift committed at <see cref="ReorderAnnounce.Slot"/>.</summary>
    Drop,
    /// <summary>The lift ended WITHOUT a local commit — Escape, a focus loss, or a release away from the list. A
    /// cross-list deposit also lands here: the item's new home is the DESTINATION's story, not this list's.</summary>
    Cancel,
}

/// <summary>Everything a <see cref="Reorderable"/> knows about one announcement milestone, so the app can compose (and
/// LOCALIZE) the sentence. <see cref="Index"/> is the lifted item's ORIGINAL index; <see cref="Slot"/> is the slot the
/// commit would land on right now (equal to <see cref="Index"/> at <see cref="ReorderAnnounceKind.Grab"/> and
/// <see cref="ReorderAnnounceKind.Cancel"/>); <see cref="Count"/> is the list length.</summary>
public readonly record struct ReorderAnnounce(ReorderAnnounceKind Kind, int Index, int Slot, int Count);

/// <summary>The ONE cross-list commit callback (plan E5-L3): the app removes the item from <paramref name="from"/>
/// at <paramref name="fromIndex"/> and inserts <paramref name="payload"/> into <paramref name="to"/> at
/// <paramref name="toIndex"/> — one atomic model mutation, both lists re-render from it (signals-first).
/// <paramref name="from"/> is null (and <paramref name="fromIndex"/> −1) when the drag came from a plain
/// <c>BoxEl.Draggable</c> of the shared kind rather than another <see cref="Reorderable"/> (a deposit-style insert).</summary>
public delegate void ReorderCrossCommit(object? payload, int fromIndex, Reorderable? from, Reorderable to, int toIndex);

/// <summary>The typed payload <see cref="Reorderable"/> items carry through the L2 <see cref="DragSession"/>:
/// the owning list, the item's ORIGINAL index there, and the app item (<see cref="Reorderable.ItemOf"/>). Any foreign
/// <c>DropTarget</c> accepting the kind reads <see cref="Item"/> (track row → sidebar playlist).</summary>
public sealed record ReorderPayload(Reorderable Owner, int Index, object? Item);

/// <summary>
/// E5-L3 — drag-reorder for ANY one-axis item list (incl. <c>Virtual.List</c>), composed from the engine layers
/// beneath it (plan Part B E5; user ruling: the Flutter Draggable/DragTarget + react-beautiful-dnd + SwiftUI model,
/// deliberately NOT WinUI's OLE loop): each item is an L2 <see cref="DragSource"/> of <see cref="Kind"/>, the list
/// body is ONE accepting <see cref="DropTargetSpec"/>, the slot math is <see cref="ReorderList"/> (WinUI's midpoint
/// rule + live-reorder dwell — ListViewBase_Partial_Reorder.cpp:984-1063, :50-51), sibling displacement is the
/// engine FLIP pipeline (each wrapped item carries a <c>LayoutTransition</c>; re-rendering the PROJECTED order moves
/// them through their springs), the ghost/lift visuals and the drop-glide are L1 <c>DragController</c>, and edge
/// auto-scroll is engine-level in <c>DragDropContext</c> (WinUI's 100px/150–1500px/s gradient) — this class adds none
/// of those mechanics, only the list semantics.
///
/// Usage (inside a component render):
/// <code>
///   var ro = UseMemo(() => new Reorderable("track") { OnReorder = (f, t) => Move(tracks, f, t) });
///   ro.Scene = Context.Scene; ro.RequestRender = Context.RequestRerender;
///   ro.ItemCount = tracks.Count; ro.ItemExtent = 48f;
///   return ro.List(Virtual.List(tracks.Count, 48f,
///       slot => ro.Item(ro.ItemAt(slot), RowFor(tracks[ro.ItemAt(slot)]), key: tracks[ro.ItemAt(slot)].Id)));
/// </code>
/// Render slots through <see cref="ItemAt"/> with STABLE per-item keys: mid-drag the projection moves the dragged
/// item to the dwell-committed slot, the keyed diff keeps node identity, and the FLIP pass animates the displaced
/// siblings (the part-to-make-room motion) while <c>DragController.Move</c> re-anchors the pointer-held visual.
///
/// VIRTUAL LISTS get the same live projection: <see cref="List"/> turns on <see cref="VirtualListEl.KeyedIdentity"/> for a
/// virtual body, so the window diff moves a keyed row's node to its projected slot instead of recycling it. A lifted row
/// can still leave the realized window (the dwell holds it home while an edge auto-scroll carries the list away); a
/// Stationary drag carries on through its chip (<c>DragDropContext.PruneDead</c>), and this class follows the gesture
/// through the drop target from then on (<see cref="OnTargetOver"/>, <see cref="OnTargetDrop"/>, the session's end): the
/// slot keeps tracking the pointer, a release over the list commits, and the row renders lifted wherever it re-enters.
///
/// CROSS-LIST: two Reorderables sharing a Kind. The target list accepts the foreign session, shows the insertion
/// line while hovered, and on drop routes the ONE <see cref="OnCrossCommit"/> (target's, else the source's) —
/// the source's gesture completion then cancels its local reorder instead of committing (no double mutation).
///
/// KEYBOARD lift mode (the react-beautiful-dnd a11y pattern): Space on a focused item lifts it (a pointer-free
/// reorder; the item dims to the L1 drag opacity with the lifted shadow), Up/Down (Left/Right when
/// <see cref="Horizontal"/>) move the insertion slot with NO dwell, Space drops (commits), Escape cancels, and
/// focus leaving the lifted item cancels. All slot moves re-render the projection → FLIP animates them.
///
/// A11Y: wire <see cref="AnnounceText"/> and every one of those milestones (and the pointer path's) reaches a screen
/// reader through the engine's live-region seam (<see cref="Announcer"/>), assertive and ~100 ms coalesced — the
/// keyboard lift has no other feedback channel at all, since displacement and the insertion line are purely visual.
/// </summary>
public sealed class Reorderable
{
    /// <summary>Keyboard-lift visual opacity — the SAME lift visual the pointer path gets from L1
    /// (WinUI <c>ListViewItemDragThemeOpacity</c> = 0.80 — microsoft-ui-xaml
    /// controls\dev\CommonStyles\ListViewItem_themeresources.xaml:7, identical in all ThemeDictionaries).</summary>
    public const float LiftOpacity = 0.80f;

    private readonly string[] _kinds;
    private readonly DropTargetSpec _dropSpec;

    private int[] _order = [];           // cached ProjectOrder (grow-only; identity when idle)
    private bool _orderValid;
    private float[] _extents = [];       // pooled variable-extent scratch (ExtentOf path; grow-only)
    private long _lastDeltaWallMs;       // wall-clock dwell advance between OnDragDelta events
    private bool _crossConsumed;         // this gesture's item was taken by ANOTHER list's drop → don't commit locally
    private int _kbLifted = -1;          // keyboard lift mode item (ORIGINAL index; −1 = none)
    private NodeHandle _listNode;        // List() wrapper node (cross-list insertion math + scroll offset)
    private bool _crossOver;             // a foreign session is hovering this list
    private int _crossInsert = -1;       // its current insertion slot (0..ItemCount)
    private bool _selfDrop;              // this gesture was RELEASED over this list (see RequireDropOnList)
    private float _liftOrigin;           // list content origin (window space, main axis) at lift — scroll baseline
    private float _pointerDelta;         // latest pointer main-axis travel since the press (window space)
    private NodeHandle _liftSource;      // the lifted item's node as the session first named it (Null until then)
    private bool _sourceLost;            // that node left the tree mid-gesture (virtualized away): follow the session instead
    private Func<DragState>? _lostState;    // the live drag of the window that lift is in, and its edges (the session's own, copied)
    private Signal<int>? _lostEpoch;
    private float _pressMain = float.NaN;   // the press point (window space, main axis), derived while the source was live

    public Reorderable(string kind)
    {
        Kind = kind;
        _kinds = [kind];
        _listNode = NodeHandle.Null;
        Core.OnCommit = (from, to) => OnReorder?.Invoke(from, to);
        // SettleOnDrop: a same-list release keeps the L1 drop-glide — the commit's FLIP retarget turns it into the
        // glide-into-the-new-slot motion (foreign deposit targets default to snap-home instead).
        _dropSpec = new DropTargetSpec(_kinds, OnTargetEnter, OnTargetOver, OnTargetLeave, OnTargetDrop)
        {
            SettleOnDrop = true,
            // The list's OWN gesture is always accepted (its commit path runs through the source's completion, and a
            // refused target would strand the drag with a not-allowed cue over its own list). Unset gates ⇒ accept
            // everything of the kind, which is the historical behavior.
            CanAccept = s => IsOwnPayload(s.Payload) || CanAcceptForeign is not { } gate || gate(s.Payload),
            RefusalCaption = s => IsOwnPayload(s.Payload) ? null : ForeignRefusalCaption?.Invoke(s.Payload),
        };
    }

    /// <summary>The drag kind this list emits AND accepts (the cast-free L2 discriminator).</summary>
    public string Kind { get; }

    /// <summary>The slot-math core (midpoint rule + dwell + displacement hints + projection). Exposed for advanced
    /// composition; normal consumers only read the surface properties here.</summary>
    public ReorderList Core { get; } = new();

    // ── consumer-supplied state (set every render — plain fields, signals-friendly) ───────────────
    /// <summary>Item count this render (drives <see cref="ReorderList.Begin"/> at lift).</summary>
    public int ItemCount;
    /// <summary>Uniform resting main-axis extent per item (ignored when <see cref="ExtentOf"/> is set).</summary>
    public float ItemExtent = 48f;
    /// <summary>Variable extents: resting main-axis extent per ORIGINAL index, sampled once into pooled storage — at
    /// lift for this list's own gesture, and on hover ENTRY for a foreign session (which has no local lift to sample
    /// from). Set it and the WHOLE geometry family reads the sampled prefix sums instead of an assumed pitch: the
    /// pointer→slot midpoint rule (<see cref="ReorderList.SlotAtOffset"/>), the same-list pending-slot cue and the
    /// cross-list <see cref="InsertionLine"/> boundary (<see cref="ReorderList.BoundaryOffset"/>). Leave it null and
    /// every one of them reduces to <see cref="ItemExtent"/> × index, byte for byte.
    /// <para>Gate: <c>e5dragdrop.reorder.varextent</c> (cross-list) + <c>e5dragdrop.reorder.varextent.samelist</c>.</para></summary>
    public Func<int, float>? ExtentOf;
    /// <summary>The container's main-axis Gap between items.</summary>
    public float Spacing;
    /// <summary>Main-axis content ahead of item 0 inside the <see cref="List"/> wrapper's scroll content (a virtual body
    /// whose first items are not lane items: a header, a card). The pointer → slot math of a FOREIGN session and the
    /// insertion line subtract it; a same-list drag measures relative travel and never needs it. Default 0.</summary>
    public float LeadExtent;
    /// <summary>Horizontal strip (TotalDx drives the slot math; Left/Right are the keyboard-lift arrows).</summary>
    public bool Horizontal;
    /// <summary>The scene (wire <c>Context.Scene</c>) — needed only for CROSS-LIST insertion math (pointer →
    /// slot) and the insertion-line offset; same-list reorder works without it.</summary>
    public SceneStore? Scene;
    /// <summary>Re-render request (wire <c>Context.RequestRerender</c> or a signal bump): fired whenever the
    /// projected order / lift / insertion-line state changed and the consumer must re-render the list.</summary>
    public Action? RequestRender;

    /// <summary>SAME-LIST commit: (fromIndex, toIndex) in the ORIGINAL order — remove at from, insert at to
    /// (<see cref="ReorderList.Move{T}"/> applies it to an <c>IList&lt;T&gt;</c>).</summary>
    public Action<int, int>? OnReorder;
    /// <summary>CROSS-LIST commit (see <see cref="ReorderCrossCommit"/>). The drop TARGET's delegate runs; when it
    /// has none, the SOURCE's is used — set the one shared callback on both lists.</summary>
    public ReorderCrossCommit? OnCrossCommit;
    /// <summary>The app item carried as <see cref="ReorderPayload.Item"/> (what a foreign target receives).</summary>
    public Func<int, object?>? ItemOf;

    /// <summary>Live-reorder dwell before displaced items shift (WinUI LISTVIEW_LIVEREORDER_TIMER 200ms /
    /// GRIDVIEW 300ms — ListViewBase_Partial_Reorder.cpp:50-51). 0 ⇒ displacement follows the pointer immediately.</summary>
    public float DwellMs { get => Core.DwellMs; set => Core.DwellMs = value; }
    /// <summary>Advance the dwell from the wall clock on every drag delta (default). Set false for deterministic
    /// tests and drive <see cref="Advance"/> yourself (or set <see cref="DwellMs"/> = 0).</summary>
    public bool AutoDwell = true;
    /// <summary>Show the built-in 2px accent insertion line while a FOREIGN session hovers this list, and for
    /// same-list feedback when <see cref="LiveProject"/> is off. Default true.
    /// <para>Its geometry honours <see cref="ExtentOf"/> (cumulative extents, not index × pitch), so a mixed-height
    /// list draws the cue exactly where the commit lands. The one thing it still assumes is that item 0's resting start
    /// IS the origin of the <see cref="List"/> wrapper's content box — the line is a ZStack sibling of the body, so a
    /// wrapper carrying leading content or padding ahead of the first item shifts the cue by that much. Wrap only the
    /// items (<c>List(itemColumn)</c>), not a padded container around them.</para></summary>
    public bool ShowInsertionLine = true;
    /// <summary>Live mid-drag projection (default): <see cref="ItemAt"/> returns the PROJECTED order while lifted, so
    /// displaced siblings FLIP to make room (the rbd motion). REQUIRES keyed children (plain keyed children / <c>ForEl</c> /
    /// <c>Repeater</c>, or a <c>Virtual.List</c> body, whose window diff <see cref="List"/> switches to keyed moves): the
    /// diff moves nodes with their items. Off: the resting order holds during the drag and the insertion LINE shows the
    /// pending slot (commit still lands exactly where shown) — a list's own look choice, never a virtualization need.</summary>
    public bool LiveProject = true;

    // ── drop POLICY (all optional; unset ⇒ byte-identical to the pre-policy list) ──────────────────
    /// <summary>Lift styling for the item drag sources <see cref="Item"/> builds. Null (default) ⇒ the engine's ghost
    /// lift. Set <c>new DragVisualStyle { Lift = DragLift.Stationary, Opacity = Drag.SourceDimOpacity }</c> on a list
    /// whose app mounts a <see cref="DragPreviewLayer"/>, so the row dims in place and the CHIP is the moving visual
    /// (otherwise the row is lifted AND the chip is drawn — two visuals for one gesture).</summary>
    public DragVisualStyle? DragStyle;

    /// <summary>Capability gate for FOREIGN payloads (this list's own <see cref="ReorderPayload"/> is always accepted).
    /// False makes the list transparent to that payload — discovery continues to a compatible ancestor — instead of
    /// accepting a drop it would silently no-op. Null ⇒ every payload of <see cref="Kind"/> is accepted.</summary>
    public Func<object?, bool>? CanAcceptForeign;

    /// <summary>Why a kind-matched foreign payload was refused by <see cref="CanAcceptForeign"/> (see
    /// <see cref="DropTargetSpec.RefusalCaption"/> — a transparent target is otherwise indistinguishable from empty
    /// space). Null ⇒ the chip's not-allowed glyph alone.</summary>
    public Func<object?, string?>? ForeignRefusalCaption;

    /// <summary>Drop caption for an accepted foreign payload at the live insertion slot ("Add to queue"), refreshed on
    /// every move. Null ⇒ no caption. Same-list reorders never caption (their feedback is the displacement).</summary>
    public Func<object?, int, string?>? ForeignCaption;

    // ── a11y announcements (the Primer / React-Aria live-region model) ────────────────────────────
    /// <summary>Compose the screen-reader sentence for one reorder milestone, or null to say nothing. Wiring it makes
    /// the keyboard lift audible: without an announcement channel a pointer-free reorder has NO feedback at all — the
    /// displacement and the insertion line are both purely visual, which is why the position used to be injected into
    /// the lifted row's own children mid-lift (shifting the very content being moved).
    ///
    /// <para>Composition is the APP's because only the app can name the thing ("Liked Songs", "the Shortcuts section",
    /// "track 4") and only the app owns the locale. It runs on the EDGE that triggered it — a lift, a slot change, a
    /// commit — never per frame, so a normal <c>Loc.Format</c> here is fine; the delivery is coalesced for you
    /// (<see cref="Announcer.SayThrottled"/>), so a held arrow key speaks once per ~100 ms rather than per repeat.</para>
    ///
    /// <para>Null (the default) ⇒ this list announces nothing, byte-identical to the pre-announcement control. A host
    /// with no announce backend (headless, the slice, no assistive tech running) is silent regardless.</para></summary>
    public Func<ReorderAnnounce, string?>? AnnounceText;

    /// <summary>Reorder announcements are ASSERTIVE by default: the user is steering by them, so they must interrupt
    /// rather than queue behind whatever the reader was already saying. Set false for a list whose reorder is
    /// incidental.</summary>
    public bool AnnounceAssertive = true;

    /// <summary>Coalescing window for the MOVE announcements only (grab/drop/cancel are always immediate). The Primer /
    /// React-Aria default; raise it for a list whose rows are slow to describe, or make it deterministic in a test.</summary>
    public float AnnounceThrottleMs = Announcer.DefaultThrottleMs;

    /// <summary>Commit a POINTER reorder only when the gesture was actually released over THIS list (default false =
    /// the historical behavior: any completion commits at the dwell slot). A list whose items are also dragged OUT to
    /// foreign targets needs this: without it, dragging a row away and dropping it somewhere else still commits the
    /// local move the downward drag happened to project. Keyboard lift/drop is unaffected (it has no pointer release).</summary>
    public bool RequireDropOnList;

    // ── read surface (consumers render from these) ────────────────────────────────────────────────
    /// <summary>A lift is in flight on THIS list (pointer drag or keyboard lift).</summary>
    public bool IsLifted => Core.IsActive;
    /// <summary>The lifted item's ORIGINAL index (−1 when idle).</summary>
    public int LiftedIndex => Core.DraggedIndex;
    /// <summary>True while the lift is the pointer-free keyboard mode.</summary>
    public bool IsKeyboardLifted => _kbLifted >= 0;
    /// <summary>The dwell-committed slot the projection currently shows (−1 when idle).</summary>
    public int TargetIndex => Core.TargetIndex;
    /// <summary>The insertion line is showing: a foreign session hovers the list, OR a same-list lift with
    /// <see cref="LiveProject"/> off has a pending slot away from home (the virtual-list feedback mode).</summary>
    public bool InsertionVisible
        => (_crossOver && _crossInsert >= 0)
           || (!LiveProject && Core.IsActive && Core.PendingIndex != Core.DraggedIndex);

    /// <summary>The slot the line marks: the foreign session's insertion slot (0..<see cref="ItemCount"/>), else the
    /// same-list pending slot (−1 when nothing shows).</summary>
    public int InsertionIndex
        => _crossOver && _crossInsert >= 0 ? _crossInsert
            : !LiveProject && Core.IsActive ? Core.PendingIndex
            : -1;

    /// <summary>Main-axis offset (list-wrapper space, scroll-corrected) of the insertion boundary — where the
    /// built-in <see cref="InsertionLine"/> sits. Foreign sessions mark the slot boundary; a same-list
    /// (<see cref="LiveProject"/>-off) lift marks the resting start the dragged item will land at
    /// (<see cref="ReorderList.DraggedTargetStart"/>... computed at the PENDING slot for immediacy).</summary>
    public float InsertionLineOffset
    {
        get
        {
            float pos;
            if (_crossOver && _crossInsert >= 0)
            {
                pos = BoundaryOf(_crossInsert);
            }
            else
            {
                // Same-list pending slot p: the line sits at the boundary the item will insert at — above item p
                // when moving up, below item p when moving down (the midpoint-rule claim direction).
                int p = Core.PendingIndex;
                pos = BoundaryOf(p > Core.DraggedIndex ? p + 1 : p);
            }
            if (pos < 0f) pos = 0f;
            return pos + LeadExtent - ViewportScrollOffset();
        }
    }

    /// <summary>Boundary offset of a slot: the SAMPLED prefix sums when they describe the current list (the
    /// <see cref="ExtentOf"/> variable-extent path, C3), else the uniform pitch.</summary>
    private float BoundaryOf(int slot)
        => Sampled ? Core.BoundaryOffset(slot) : slot * (ItemExtent + Spacing) - Spacing * 0.5f;

    /// <summary>The resting geometry table currently describes THIS list (same item count).</summary>
    private bool Sampled => Core.Count > 0 && Core.Count == Math.Max(0, ItemCount);

    /// <summary>The list changed LENGTH under a live lift (a sync removed a row, the queue advanced, a tab closed): the
    /// projection and the lift-time (from, to) describe a list that no longer exists, so <see cref="ItemAt"/> falls back
    /// to identity and the drop cancels instead of moving whichever row now sits at the old index.</summary>
    private bool Stale => Core.IsActive && Core.Count != Math.Max(0, ItemCount);

    /// <summary>The ORIGINAL item index shown at <paramref name="slot"/> under the current projection (identity when
    /// idle): render slot s with the item at <c>ItemAt(s)</c> and the item's STABLE key — mid-drag the dragged item
    /// occupies the dwell-committed slot and the keyed diff + FLIP animate the displaced siblings. With
    /// <see cref="LiveProject"/> off this stays identity while lifted (virtual-list mode — the insertion line is the
    /// feedback; the commit reorders the model itself). A list whose <see cref="ItemCount"/> changed under the lift drops
    /// the projection (identity), so the result is always an index of the CURRENT list.</summary>
    public int ItemAt(int slot)
    {
        if (_sourceLost && Core.IsActive) SettleLostGesture();
        if (!Core.IsActive || !LiveProject || Stale) return slot;
        EnsureOrder();
        return (uint)slot < (uint)Core.Count ? _order[slot] : slot;
    }

    /// <summary>Displacement hint passthrough (<see cref="ReorderList.OffsetFor"/>) for offset-hint consumers that
    /// render the RESTING order with translation hints instead of the projected order. Do not combine an authored
    /// offset hint with a FLIP <c>Animate</c> on the same node (see the ReorderList class remarks).</summary>
    public float OffsetFor(int originalIndex) => Core.OffsetFor(originalIndex);

    /// <summary>Deterministic dwell driver (tests / a FrameClock subscriber when <see cref="AutoDwell"/> is off).
    /// Returns true when the shown target changed (a re-render was requested).</summary>
    public bool Advance(float dtMs)
    {
        if (!Core.Advance(dtMs)) return false;
        AnnounceMove();
        Changed();
        return true;
    }

    // ── element wrappers ──────────────────────────────────────────────────────────────────────────

    /// <summary>Wrap one item's content: an L2 <see cref="DragSource"/> of <see cref="Kind"/> (payload =
    /// <see cref="ReorderPayload"/>, resolved once at promotion), the L1 lifecycle wired into the slot math, a FLIP
    /// <c>LayoutTransition</c> (default <see cref="LayoutTransition.Slide"/>) for the displacement motion, focusable
    /// with the keyboard lift-mode keys, and the keyboard-lift visuals when lifted that way (the pointer path gets
    /// identical visuals from L1). <paramref name="index"/> is the ORIGINAL item index (pass <c>ItemAt(slot)</c>).
    ///
    /// <para><b>The wrapper is a flex ROW</b> (<c>BoxEl.Direction</c> defaults to 0), so
    /// <paramref name="content"/> sits on its MAIN axis and, with no <c>Grow</c>, arranges at its own MEASURED CONTENT
    /// WIDTH — not the slot's. Content that must FILL the slot has to say so itself:
    /// <c>Grow = 1f, Shrink = 1f, MinWidth = 0f</c> (the <c>MinWidth</c> keeps a long title eliding instead of pushing
    /// the row past the column). Two shipped bugs came from missing it: the customizer outline's cards measured to
    /// their own titles ("Pinned" wide, "Playlists" narrow — fixed at <c>SidebarOutlineView.cs:313-322</c>), and a
    /// sidebar reorder-band row drew its hover/selected fill plate at the title's width. A consumer that instead pins
    /// an explicit <c>Width</c> on the returned wrapper (the top-bar strip does) is equally fine.</para></summary>
    public Element Item(int index, Element content, string? key = null, LayoutTransition? transition = null)
    {
        bool kbLifted = _kbLifted == index;
        // The lifted row came back into the realized window after its first node was virtualized away (the drag carries on
        // through its chip): it renders with the lift's look itself, the dim and hit-test opt-out L1 gave the first node.
        bool lostLift = _sourceLost && Core.IsActive && _kbLifted < 0 && Core.DraggedIndex == index;
        return new BoxEl
        {
            Key = key ?? "reorder#" + index,
            Draggable = new DragSource(Kind, () => new ReorderPayload(this, index, ItemOf?.Invoke(index)))
            {
                Style = DragStyle,
            },
            OnDragStarted = _ => BeginGesture(index),
            OnDragDelta = OnDelta,
            OnDragCompleted = e => { Track(Horizontal ? e.TotalDx : e.TotalDy); CompleteGesture(); },
            OnDragCanceled = CancelGesture,
            OnKeyDown = e => OnItemKey(index, e),
            OnFocusChanged = got => { if (!got && _kbLifted == index) KbCancel(); },   // rbd: losing focus drops the lift
            Focusable = true,
            Animate = transition ?? LayoutTransition.Slide,
            // Keyboard-lift visuals (the pointer path gets these from DragController.Promote):
            Opacity = kbLifted ? LiftOpacity : lostLift ? LostLiftOpacity : 1f,   // ListViewItemDragThemeOpacity 0.80
            Shadow = kbLifted ? Elevation.Flyout : (ShadowSpec?)null,     // the lifted depth class (matches DragShadow)
            HitTestVisible = !lostLift,
            Children = [content],
        };
    }

    /// <summary>Wrap the list body as the ONE accepting drop target of <see cref="Kind"/> (a ZStack so the
    /// insertion-line overlay can ride above the body): same-list releases commit through the gesture completion,
    /// foreign sessions get the insertion line + <see cref="OnCrossCommit"/>. Captures the wrapper node for the
    /// pointer→slot math (set <see cref="Scene"/>).</summary>
    public Element List(Element body)
    {
        // A virtual body diffs its window by key, so the projection moves the rows' nodes (their FLIP slides them aside).
        if (LiveProject && body is VirtualListEl { KeyedIdentity: false } virtualBody) body = virtualBody with { KeyedIdentity = true };
        if (_sourceLost && Core.IsActive) SettleLostGesture();
        Element[] children = InsertionVisible && ShowInsertionLine
            ? new[] { body, InsertionLine() }
            : new[] { body };
        return new BoxEl
        {
            ZStack = true,
            Grow = 1f,
            DropTarget = _dropSpec,
            OnRealized = h => _listNode = h,
            Children = children,
        };
    }

    /// <summary>The built-in cross-list insertion indicator: a 2px accent bar at the insertion boundary, stretched
    /// across the list (rbd's insertion cue; WinUI's native cue is displacement, which same-list reorder gets via
    /// FLIP). Non-hit-testable. Consumers composing their own <see cref="List"/> wrapper can place it manually from
    /// <see cref="InsertionVisible"/>/<see cref="InsertionLineOffset"/>.</summary>
    public Element InsertionLine()
        => new BoxEl
        {
            Key = "reorder-insertion-line",
            Width = Horizontal ? 2f : float.NaN,
            Height = Horizontal ? float.NaN : 2f,
            Fill = Tok.AccentDefault,
            OffsetX = Horizontal ? InsertionLineOffset - 1f : 0f,
            OffsetY = Horizontal ? 0f : InsertionLineOffset - 1f,
            HitTestVisible = false,
        };

    // ── pointer gesture (L1 lifecycle → slot math) ───────────────────────────────────────────────

    private void BeginGesture(int index)
    {
        _kbLifted = -1;
        _crossConsumed = false;
        _selfDrop = false;
        _lastDeltaWallMs = Environment.TickCount64;
        _pointerDelta = 0f;
        _liftSource = NodeHandle.Null;
        _sourceLost = false;
        _pressMain = float.NaN;
        _liftOrigin = ContentOrigin();
        BeginCore(index);
        Announce(ReorderAnnounceKind.Grab, index);
        InvalidateOrder();   // projection starts as identity (target == dragged) — no render needed yet
    }

    private void OnDelta(DragEventArgs e) => Follow(Horizontal ? e.TotalDx : e.TotalDy);

    /// <summary>Re-run the slot math for the pointer's travel since the press, plus the dwell advance.</summary>
    private void Follow(float pointerDelta)
    {
        Track(pointerDelta);
        if (!AutoDwell) return;
        long now = Environment.TickCount64;
        float dt = _lastDeltaWallMs == 0 ? 0f : Math.Clamp(now - _lastDeltaWallMs, 0, 1000);
        _lastDeltaWallMs = now;
        Advance(dt);
    }

    /// <summary>The pending slot for <paramref name="pointerDelta"/>, measured in CONTENT space: a scroll since the lift
    /// (the drag's own edge auto-scroll, a wheel notch, an ancestor page scroll) carried the rows under a pointer that
    /// may not have moved at all, so it counts as travel — the slot is the one under the pointer, not the one the
    /// pointer's on-screen distance would reach in an unscrolled list.</summary>
    private void Track(float pointerDelta)
    {
        if (!Core.IsActive || _kbLifted >= 0) return;
        _pointerDelta = pointerDelta;
        bool pendingChanged = Core.Update(pointerDelta + _liftOrigin - ContentOrigin());
        if (pendingChanged && !LiveProject) RequestRender?.Invoke();   // the insertion line tracks the pending slot
    }

    private void CompleteGesture()
    {
        if (!Core.IsActive && _kbLifted < 0) { _selfDrop = false; _crossConsumed = false; return; }   // already settled (a lost source's drop)
        if (_crossConsumed)
        {
            // The item was deposited into ANOTHER Reorderable — its OnCrossCommit mutated both models; committing
            // the local move too would double-apply. Drop the hints only.
            _crossConsumed = false;
            AnnounceEnd(ReorderAnnounceKind.Cancel);
            Core.Cancel();
        }
        else if (Stale)
        {
            // The list changed length mid-drag: the lift-time (from, to) would move whichever row now sits at `from`.
            AnnounceEnd(ReorderAnnounceKind.Cancel);
            Core.Cancel();
        }
        else if (RequireDropOnList && !_selfDrop)
        {
            // Released away from this list (a foreign deposit target, or empty space): the downward travel that got
            // the pointer there is NOT a reorder intent. Drop the hints; the foreign target owns the outcome.
            AnnounceEnd(ReorderAnnounceKind.Cancel);
            Core.Cancel();
        }
        else
        {
            // Announced BEFORE Complete(): Complete resets the slot state, so the settled position has to be read while
            // it still exists — and OnReorder's re-render must not beat the sentence that describes it.
            AnnounceEnd(ReorderAnnounceKind.Drop);
            Core.Complete();   // fires OnReorder(from, to) iff the slot actually changed
        }
        _selfDrop = false;
        _sourceLost = false;
        Changed();
    }

    private void CancelGesture()
    {
        _crossConsumed = false;
        _selfDrop = false;
        _sourceLost = false;
        AnnounceEnd(ReorderAnnounceKind.Cancel);
        Core.Cancel();
        Changed();
    }

    /// <summary>The lifted row's node left the tree mid-gesture (<see cref="_sourceLost"/>), so its L1 completion and cancel
    /// can never arrive. Read during the consumer's render: it subscribes that render to the drag's edges (the epoch of the
    /// window the drag runs in, bumped at the session's end), and once the session is over without a drop on this list
    /// (<see cref="OnTargetDrop"/> commits one) it ends the lift here — state only, no re-render request (this IS the render).</summary>
    private void SettleLostGesture()
    {
        if (_lostEpoch is { } epoch) _ = epoch.Value;
        if (_lostState?.Invoke() is { Active: true }) return;
        _sourceLost = false;
        _selfDrop = false;
        AnnounceEnd(ReorderAnnounceKind.Cancel);
        Core.Cancel();
        InvalidateOrder();
    }

    /// <summary>The look a lifted row takes when it re-enters the window after its first node was virtualized away: the
    /// Stationary dim of its <see cref="DragStyle"/> (the engine default when none).</summary>
    private float LostLiftOpacity => DragStyle?.Opacity ?? DragVisualStyle.Default.Opacity;

    // ── announcements ─────────────────────────────────────────────────────────────────────────────

    /// <summary>A milestone with a KNOWN slot (the lift, where slot == index).</summary>
    private void Announce(ReorderAnnounceKind kind, int index) => Announce(kind, index, index);

    private void Announce(ReorderAnnounceKind kind, int index, int slot)
    {
        // Ordered so the common case (no announcer wired, or no assistive client) costs one null check and never
        // composes a string: composition is the expense, the raise is already gated inside the backend.
        if (AnnounceText is not { } compose || !Announcer.IsAvailable) return;
        Announcer.Say(compose(new ReorderAnnounce(kind, index, slot, Math.Max(0, ItemCount))), AnnounceAssertive);
    }

    /// <summary>The slot moved while lifted. THROTTLED (<see cref="AnnounceThrottleMs"/>): a held arrow key and a
    /// pointer crossing rows both emit far more changes than a reader can speak, and an un-coalesced channel reads back
    /// a position the user left several rows ago. A change inside the window is DROPPED, not queued — the terminal
    /// Drop/Cancel announcement is what states the settled result, which is why it is a plain (unthrottled) Say.</summary>
    private void AnnounceMove()
    {
        if (AnnounceText is not { } compose || !Announcer.IsAvailable || !Core.IsActive) return;
        var a = new ReorderAnnounce(ReorderAnnounceKind.Move, Core.DraggedIndex, Core.PendingIndex,
                                    Math.Max(0, ItemCount));
        Announcer.SayThrottled(compose(a), AnnounceAssertive, AnnounceThrottleMs);
    }

    /// <summary>The lift ended. A Drop reports the slot the commit lands on (<c>ReorderList.Complete</c> commits the
    /// PENDING slot, not the dwell-shown target, so that is the honest number); a Cancel reports the home slot.</summary>
    private void AnnounceEnd(ReorderAnnounceKind kind)
    {
        if (!Core.IsActive) return;
        int from = Core.DraggedIndex;
        Announce(kind, from, kind == ReorderAnnounceKind.Drop && Core.PendingIndex >= 0 ? Core.PendingIndex : from);
    }

    private void BeginCore(int index)
    {
        int count = Math.Max(0, ItemCount);
        if (ExtentOf is { } extentOf && count > 0)
        {
            if (_extents.Length < count)
            {
                int cap = _extents.Length > 0 ? _extents.Length : 8;
                while (cap < count) cap *= 2;
                _extents = new float[cap];
            }
            for (int i = 0; i < count; i++) _extents[i] = extentOf(i);
            Core.Begin(index, _extents.AsSpan(0, count), Spacing);
        }
        else
        {
            Core.Begin(index, count, ItemExtent, Spacing);
        }
    }

    // ── keyboard lift mode (rbd a11y: Space lifts, arrows move, Space drops, Escape cancels) ──────

    private void OnItemKey(int index, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space && !e.IsRepeat)
        {
            if (_kbLifted < 0 && !Core.IsActive) KbLift(index);
            else if (_kbLifted == index) KbDrop();
            else return;   // Space on another item while one is lifted: ignore (focus change cancels anyway)
            e.Handled = true;
            return;
        }
        if (_kbLifted != index) return;
        if (e.KeyCode == Keys.Escape)
        {
            KbCancel();
            e.Handled = true;
            return;
        }
        int back = Horizontal ? Keys.Left : Keys.Up;
        int fwd = Horizontal ? Keys.Right : Keys.Down;
        if (e.KeyCode == back || e.KeyCode == fwd)
        {
            if (Core.MoveTarget(e.KeyCode == back ? -1 : 1)) { AnnounceMove(); Changed(); }
            e.Handled = true;   // a lifted item's arrows never fall through to list nav / scrolling
        }
    }

    private void KbLift(int index)
    {
        _kbLifted = index;
        _crossConsumed = false;
        BeginCore(index);
        // THE keyboard lift's only feedback channel: displacement and the insertion line are purely visual, so without
        // this a pointer-free reorder is silent from lift to commit.
        Announce(ReorderAnnounceKind.Grab, index);
        Changed();   // re-render: the item takes the lift visuals
    }

    private void KbDrop()
    {
        _kbLifted = -1;
        if (Stale)
        {
            AnnounceEnd(ReorderAnnounceKind.Cancel);   // the list changed length under the lift: never commit stale indices
            Core.Cancel();
        }
        else
        {
            AnnounceEnd(ReorderAnnounceKind.Drop);   // before Complete() resets the slot state
            Core.Complete();   // commits at the shown slot (pending == target in keyboard mode)
        }
        Changed();
    }

    private void KbCancel()
    {
        _kbLifted = -1;
        AnnounceEnd(ReorderAnnounceKind.Cancel);
        Core.Cancel();
        Changed();
    }

    // ── drop-target handlers (the list body's DropTargetSpec) ─────────────────────────────────────

    private void OnTargetEnter(DragSession s)
    {
        // A foreign session needs a slot before any LOCAL lift exists, so the resting geometry has never been sampled.
        // Refresh it once per hover entry (cold) — that is what makes the cross-list slot math variable-extent aware.
        if (!Core.IsActive) SampleRest();
        OnTargetOver(s);
    }

    private void SampleRest()
    {
        int count = Math.Max(0, ItemCount);
        if (count == 0) return;
        if (ExtentOf is { } extentOf)
        {
            if (_extents.Length < count)
            {
                int cap = _extents.Length > 0 ? _extents.Length : 8;
                while (cap < count) cap *= 2;
                _extents = new float[cap];
            }
            for (int i = 0; i < count; i++) _extents[i] = extentOf(i);
            Core.Sample(_extents.AsSpan(0, count), Spacing);
        }
        else Core.Sample(count, ItemExtent, Spacing);
    }

    private void OnTargetOver(DragSession s)
    {
        if (IsOwnPayload(s.Payload))
        {
            // Same-list: displacement, no line. The engine re-runs OnOver every frame of an edge auto-scroll with the
            // pointer still, so re-project the last pointer travel against the content that scrolled under it.
            if (!Core.IsActive || _kbLifted >= 0) return;
            float main = Horizontal ? s.Position.X : s.Position.Y;
            if (_liftSource.IsNull) _liftSource = s.Source;
            else if (!_sourceLost && (s.Source != _liftSource || Scene is { } scene && !scene.IsLive(_liftSource)))
            {
                // The row was virtualized away (the session reparented onto the root): no more L1 deltas, completion or cancel
                // from it. Track the session's pointer against the press point instead, and render the row lifted if it returns.
                _sourceLost = true;
                (_lostState, _lostEpoch) = (s.LiveState, s.LiveEpoch);
                Changed();
            }
            if (!_sourceLost) _pressMain = main - _pointerDelta;   // the press point, refreshed while the source still reports
            Follow(_sourceLost && !float.IsNaN(_pressMain) ? main - _pressMain : _pointerDelta);
            return;
        }
        int slot = SlotFromPosition(s.Position);
        // Captioned per move, not per slot change: the engine clears Session.Caption on every target change, so a
        // caption published only on the slot edge would vanish the moment the pointer re-entered from a sibling target.
        if (ForeignCaption is { } caption) s.Caption = caption(s.Payload, slot);
        if (!_crossOver || slot != _crossInsert)
        {
            _crossOver = true;
            _crossInsert = slot;
            RequestRender?.Invoke();
        }
    }

    private void OnTargetLeave(DragSession s)
    {
        if (!_crossOver) return;
        _crossOver = false;
        _crossInsert = -1;
        RequestRender?.Invoke();
    }

    private void OnTargetDrop(DragSession s)
    {
        int to = SlotFromPosition(s.Position);
        bool hadLine = _crossOver;
        _crossOver = false;
        _crossInsert = -1;

        if (s.Payload is ReorderPayload rp)
        {
            if (ReferenceEquals(rp.Owner, this))
            {
                _selfDrop = true;   // the release happened HERE — RequireDropOnList lists may now commit
                // Same-list: the gesture completion commits (SettleOnDrop glide) — unless the lifted row's node is gone, whose
                // completion can never fire: commit at the release point here.
                if (_sourceLost && Core.IsActive && _kbLifted < 0)
                {
                    if (!float.IsNaN(_pressMain)) Track((Horizontal ? s.Position.X : s.Position.Y) - _pressMain);
                    CompleteGesture();
                }
                return;
            }
            rp.Owner._crossConsumed = true;                // the source's completion cancels its local reorder
            var commit = OnCrossCommit ?? rp.Owner.OnCrossCommit;
            commit?.Invoke(rp.Item, rp.Index, rp.Owner, this, to);
        }
        else
        {
            // A plain BoxEl.Draggable of the shared kind dropped here: deposit-style insert (no source list).
            OnCrossCommit?.Invoke(s.Payload, -1, null, this, to);
        }
        if (hadLine) RequestRender?.Invoke();
    }

    /// <summary>This payload is THIS list's own lifted item (the same-list gesture), rather than a foreign session.</summary>
    private bool IsOwnPayload(object? payload)
        => payload is ReorderPayload rp && ReferenceEquals(rp.Owner, this);

    // ── geometry (cross-list pointer → slot; cold per-move path) ─────────────────────────────────

    /// <summary>Insertion slot (0..<see cref="ItemCount"/>) for a window-space position: the midpoint rule in CONTENT
    /// space (wrapper origin + inner scroll offset), over the SAMPLED prefix sums when they describe this list — so an
    /// <see cref="ExtentOf"/> list resolves the slot exactly instead of assuming a uniform pitch (C3). Without
    /// <see cref="Scene"/> the wrapper origin/scroll are unknown and 0 is assumed (lists at the window origin only).</summary>
    private int SlotFromPosition(Point2 abs)
    {
        int count = Math.Max(0, ItemCount);
        if (count == 0) return 0;
        float main = Horizontal ? abs.X : abs.Y;
        if (Scene is { } scene && !_listNode.IsNull && scene.IsLive(_listNode))
        {
            var r = scene.AbsoluteRect(_listNode);
            main -= Horizontal ? r.X : r.Y;
            main += ViewportScrollOffset();
        }
        main -= LeadExtent;
        if (Sampled) return Core.SlotAtOffset(main);
        float pitch = ItemExtent + Spacing;
        if (pitch <= 0f) return 0;
        int item = (int)MathF.Floor(main / pitch);
        float within = main - item * pitch;
        int slot = within > ItemExtent * 0.5f ? item + 1 : item;   // past the midpoint ⇒ insert AFTER the item
        return Math.Clamp(slot, 0, count);
    }

    /// <summary>Window-space main-axis position of the list's content origin: the wrapper's absolute start (which
    /// carries every ANCESTOR scroll) minus the offset of a scroll viewport inside it. 0 without <see cref="Scene"/>.</summary>
    private float ContentOrigin()
    {
        if (Scene is not { } scene || _listNode.IsNull || !scene.IsLive(_listNode)) return 0f;
        var r = scene.AbsoluteRect(_listNode);
        return (Horizontal ? r.X : r.Y) - ViewportScrollOffset();
    }

    private float ViewportScrollOffset()
    {
        if (Scene is not { } scene || _listNode.IsNull || !scene.IsLive(_listNode)) return 0f;
        var vp = FindScrollableWithin(scene, _listNode);
        if (vp.IsNull || !scene.TryGetScroll(vp, out var sc)) return 0f;
        return Horizontal ? sc.OffsetX : sc.OffsetY;
    }

    /// <summary>The scroll viewport carrying the list rows: the wrapper itself or a descendant within two levels
    /// (the wrapped body is typically the <c>Virtual.List</c>/<c>ScrollEl</c> viewport directly). Cold path.</summary>
    private static NodeHandle FindScrollableWithin(SceneStore scene, NodeHandle root)
    {
        if ((scene.Flags(root) & NodeFlags.Scrollable) != 0) return root;
        for (var c = scene.FirstChild(root); !c.IsNull; c = scene.NextSibling(c))
        {
            if ((scene.Flags(c) & NodeFlags.Scrollable) != 0) return c;
            for (var g = scene.FirstChild(c); !g.IsNull; g = scene.NextSibling(g))
                if ((scene.Flags(g) & NodeFlags.Scrollable) != 0) return g;
        }
        return NodeHandle.Null;
    }

    // ── projection cache ──────────────────────────────────────────────────────────────────────────

    private void Changed()
    {
        InvalidateOrder();
        RequestRender?.Invoke();
    }

    private void InvalidateOrder() => _orderValid = false;

    private void EnsureOrder()
    {
        if (_orderValid) return;
        int n = Core.Count;
        if (n > 0)
        {
            if (_order.Length < n)
            {
                int cap = _order.Length > 0 ? _order.Length : 8;
                while (cap < n) cap *= 2;
                _order = new int[cap];
            }
            Core.ProjectOrder(_order.AsSpan(0, n));
        }
        _orderValid = true;
    }
}
