using FluentGpu.Animation;
using System.Collections.Generic;
using FluentGpu.Dsl;
using FluentGpu.Foundation;
using FluentGpu.Scene;
using FluentGpu.Signals;

namespace FluentGpu.Controls;

public enum RepeatKind : byte { Stack, Grid, Custom, Wrap, Inline }

/// <summary>
/// A pluggable layout for <see cref="ItemsView"/> (the equivalent of WinUI's <c>Layout</c> object). A readonly struct
/// (no per-call allocation). Stack/Grid/Custom virtualize (only the window is realized); Wrap/Inline are non-virtual
/// (build the whole child list — use for SMALL collections like a nav pane or a toolbar). Measured/LinedFlow/SpanGrid/
/// HorizontalGrid ride the Custom slot (every layout object IS an <see cref="IVirtualLayout"/>; variable-extent ones
/// are <see cref="IMeasuredVirtualLayout"/> — E11-L0's one seam).
/// NOTE: the stateful layouts (Measured/LinedFlow/SpanGrid/Grouped) own realize tables — when the OWNING component
/// re-renders, hoist the layout instance (e.g. <c>UseMemo</c>) instead of calling the factory inline each render.
/// </summary>
public readonly struct RepeatLayout
{
    public readonly RepeatKind Kind;
    public readonly float Extent;          // Stack: item extent; Grid: item height (≤0 ⇒ measure rows); Wrap/Inline: gap
    public readonly float Gap;             // Grid: cell gap (between the cells of a row; also between rows unless <see cref="RowGap"/> is set)
    public readonly float RowGap;          // Grid: the gap between rows when it differs from <see cref="Gap"/> (NaN ⇒ the same: every single-gap grid)
    public readonly int Columns;           // Grid: fixed columns (0 when <see cref="MinCellWidth"/> drives responsive cols)
    public readonly float MinCellWidth;    // Grid auto/fit: min cell width → column count from cross size
    public readonly float Estimate;        // Grid auto/fit: initial row-height estimate before cells measure
    public readonly bool Horizontal;
    public readonly IVirtualLayout? CustomLayout;

    private RepeatLayout(RepeatKind kind, float extent, float gap, int columns, bool horizontal, IVirtualLayout? custom,
                         float minCellWidth = 0f, float estimate = 0f, float rowGap = float.NaN)
        => (Kind, Extent, Gap, Columns, Horizontal, CustomLayout, MinCellWidth, Estimate, RowGap) =
            (kind, extent, gap, columns, horizontal, custom, minCellWidth, estimate, rowGap);

    /// <summary>The gap between two rows of a grid: <see cref="RowGap"/>, or <see cref="Gap"/> where none was given.</summary>
    public float EffectiveRowGap => float.IsNaN(RowGap) ? Gap : RowGap;

    /// <summary>This grid with its own gap between rows (<see cref="Gap"/> stays the gap between the cells of a row): <c>GridFit(min, columnGap).WithRowGap(rowGap)</c>. A grid
    /// kind only; any other layout is returned unchanged. The single-gap factories (<see cref="Grid"/>, <see cref="GridAuto"/>, <see cref="GridFit"/>) are the same grid with the
    /// row gap equal to the column gap.</summary>
    public RepeatLayout WithRowGap(float rowGap)
        => Kind == RepeatKind.Grid ? new(Kind, Extent, Gap, Columns, Horizontal, CustomLayout, MinCellWidth, Estimate, rowGap) : this;

    /// <summary>Virtualized uniform stack (1-D).</summary>
    public static RepeatLayout Stack(float itemExtent, bool horizontal = false) => new(RepeatKind.Stack, itemExtent, 0, 0, horizontal, null);
    /// <summary>Virtualized uniform card grid (2-D, by row) at a fixed row height.</summary>
    public static RepeatLayout Grid(int columns, float itemHeight, float gap = 0f) => new(RepeatKind.Grid, itemHeight, gap, columns, false, null);
    /// <summary>Virtualized card grid with <b>measured row heights</b> (square art + text cards — no guessed text allowance).
    /// Rows correct to the max measured cell height at arrange time; <paramref name="estimateRowHeight"/> seeds scroll extent.</summary>
    public static RepeatLayout GridAuto(int columns, float gap = 0f, float estimateRowHeight = 120f)
        => new(RepeatKind.Grid, 0f, gap, columns, false, null, estimate: estimateRowHeight);
    /// <summary>Responsive measured grid: column count and cell width derive from the viewport cross size — callers pass only
    /// <paramref name="minCellWidth"/> + gap (the virtualized <c>AutoGrid</c> shape).</summary>
    public static RepeatLayout GridFit(float minCellWidth, float gap = 0f, float estimateRowHeight = 120f)
        => new(RepeatKind.Grid, 0f, gap, 0, false, null, minCellWidth, estimateRowHeight);
    /// <summary>Obsolete — use <see cref="GridAuto"/> or <see cref="GridFit"/> (measured rows) instead of guessing text height.</summary>
    [Obsolete("Use GridAuto or GridFit — measured rows replace aspect+textAllowance guessing.")]
    public static RepeatLayout AspectGrid(int columns, float aspect, float textAllowance, float gap = 0f)
        => new(RepeatKind.Custom, 0, 0, 0, false, new AspectGridVirtualLayout(columns, aspect, textAllowance, gap));
    /// <summary>Virtualized with ANY custom <see cref="IVirtualLayout"/>.</summary>
    public static RepeatLayout Custom(IVirtualLayout layout, bool horizontal = false) => new(RepeatKind.Custom, 0, 0, 0, horizontal, layout);
    /// <summary>Virtualized with a variable-extent <see cref="IMeasuredVirtualLayout"/> (estimate-then-correct + anchoring).</summary>
    public static RepeatLayout Measured(IMeasuredVirtualLayout layout, bool horizontal = false) => new(RepeatKind.Custom, 0, 0, 0, horizontal, layout);
    /// <summary>The WinUI <c>LinedFlowLayout</c> photo-wall (uniform-height lines, aspect-ratio widths). Stateful —
    /// hoist when the owner re-renders (see the struct remarks).</summary>
    public static RepeatLayout LinedFlow(float lineHeight, Func<int, float>? aspectRatio = null, float lineSpacing = 0f, float minItemSpacing = 0f)
        => new(RepeatKind.Custom, 0, 0, 0, false, new LinedFlowLayout(lineHeight, aspectRatio, lineSpacing, minItemSpacing));
    /// <summary>Uniform-row grid with item spanning (hero rows). Stateful — hoist when the owner re-renders.</summary>
    public static RepeatLayout SpanGrid(int columns, float rowHeight, float gap, Func<int, int> spanOf)
        => new(RepeatKind.Custom, 0, 0, 0, false, new SpanningGridVirtualLayout(columns, rowHeight, gap, spanOf));
    /// <summary>Horizontally-scrolling uniform grid (a shelf <paramref name="rows"/> cells tall), by column.</summary>
    public static RepeatLayout HorizontalGrid(int rows, float itemWidth, float gap = 0f)
        => new(RepeatKind.Custom, 0, 0, 0, true, new HorizontalGridVirtualLayout(rows, itemWidth, gap));
    /// <summary>Variable-extent uniform-list: every row seeds at <paramref name="estimatedExtent"/> and corrects to its
    /// measured extent on realize (Fenwick estimate-then-correct + scroll anchoring — the <c>MeasuredStackVirtualLayout</c>).
    /// Anchoring follows CSS <c>overflow-anchor</c>: a list resting at offset 0 has no anchor to keep, so growth above
    /// its first row pushes the rows down; a page's own anchor correction goes through
    /// <see cref="ItemsViewController.PreserveAnchor"/>, which applies the same rule.
    /// Stateful — hoist when the owner re-renders (see the struct remarks).</summary>
    public static RepeatLayout VariableList(float estimatedExtent, bool horizontal = false)
        => new(RepeatKind.Custom, 0, 0, 0, horizontal, new MeasuredStackVirtualLayout(estimatedExtent, horizontal));
    /// <summary>ANALYTIC variable-extent list: <paramref name="extentOf"/> reports a row's height straight from the
    /// host's own model, so an unmeasured row seeds at its REAL extent instead of one global estimate — which is what
    /// keeps the content extent and the scroll anchor still when the model inserts or removes rows in the MIDDLE of a
    /// list whose rows are not all the same height. It is a SEED, not a substitute for measurement: measure feedback
    /// still corrects any row the function cannot predict exactly, and <paramref name="estimatedExtent"/> is the
    /// fallback for a non-finite/non-positive answer. Called only on a seed/resize/splice — never per frame — so keep
    /// it allocation-free and cache the delegate (it is part of the layout's identity). Stateful — hoist when the owner
    /// re-renders (see the struct remarks).</summary>
    public static RepeatLayout Extents(Func<int, float> extentOf, float estimatedExtent, bool horizontal = false)
        => new(RepeatKind.Custom, 0, 0, 0, horizontal,
               new MeasuredStackVirtualLayout(estimatedExtent, horizontal, extentOf));
    /// <summary>Grouped flat list with measured rows + a sticky-header hook: <paramref name="headerIndices"/> (sorted
    /// ascending) are group-header flat indices — a header is just a measured item KIND. For <c>StickyHeaderIndexAt</c>
    /// keep your own <c>GroupedListVirtualLayout</c> and pass it via <see cref="Measured"/> instead. Stateful — hoist when
    /// the owner re-renders.</summary>
    public static RepeatLayout GroupedList(int[] headerIndices, float headerExtent, float itemEstimate)
        => new(RepeatKind.Custom, 0, 0, 0, false, new GroupedListVirtualLayout(headerIndices, headerExtent, itemEstimate));
    /// <summary>Non-virtual wrap (flex-wrap) — for small collections.</summary>
    public static RepeatLayout Wrap(float gap = 8f) => new(RepeatKind.Wrap, 0, gap, 0, false, null);
    /// <summary>Non-virtual stack (column/row) — for small collections (nav panes, toolbars).</summary>
    public static RepeatLayout Inline(bool horizontal = false, float gap = 0f) => new(RepeatKind.Inline, 0, gap, 0, horizontal, null);

    /// <summary>True when the two specs describe the same layout: every field by value, a custom layout by reference.</summary>
    public static bool SameGeometry(in RepeatLayout a, in RepeatLayout b)
        => a.Kind == b.Kind && a.Extent == b.Extent && a.Gap == b.Gap && a.EffectiveRowGap == b.EffectiveRowGap && a.Columns == b.Columns && a.MinCellWidth == b.MinCellWidth
        && a.Estimate == b.Estimate && a.Horizontal == b.Horizontal && ReferenceEquals(a.CustomLayout, b.CustomLayout);

    /// <summary><see cref="SameGeometry(in RepeatLayout, in RepeatLayout)"/> over two optional specs (both null is the same).</summary>
    public static bool SameGeometry(RepeatLayout? a, RepeatLayout? b)
        => a is { } x ? b is { } y && SameGeometry(in x, in y) : b is null;

    /// <summary>True when <paramref name="next"/> differs from <paramref name="current"/> only in a responsive grid's cell floor, its gaps (between the cells of a row and between rows)
    /// and its row estimate (a seed) — the changes a mounted <see cref="FluentGpu.Scene.GridVirtualLayout"/> re-fits in place.</summary>
    public static bool IsCellFloorRefit(in RepeatLayout current, in RepeatLayout next)
        => current.Kind == RepeatKind.Grid && next.Kind == RepeatKind.Grid && current.MinCellWidth > 0f && next.MinCellWidth > 0f
        && current.Extent == next.Extent && current.Columns == next.Columns
        && current.Horizontal == next.Horizontal && ReferenceEquals(current.CustomLayout, next.CustomLayout);
}

/// <summary>
/// WinUI <c>ItemCollectionTransition</c> mapped onto the engine's FLIP/<see cref="LayoutTransition"/> pipeline
/// (E11-L2): Moves = position FLIP (a reorder/removal slides the survivors), Adds = enter fade-in, Removes = exit
/// fade-out, all over WinUI's <c>ControlFastAnimationDuration</c> 167ms / decelerate spline (0,0,0,1) — the timing the
/// ItemContainer/Repeater storyboards use (ItemContainer.xaml:54-56 KeySpline="0,0,0,1" at ControlFastAnimationDuration).
/// Virtualized caveat (documented, deliberate): enter transitions also play when an item SCROLLS into the realized
/// window as a fresh mount — WinUI's LinedFlow behaves the same way for newly realized elements.
/// </summary>
public readonly record struct ItemCollectionTransition(
    bool AnimateAdds = true,
    bool AnimateRemoves = true,
    bool AnimateMoves = true,
    float DurationMs = 167f)
{
    // NOTE: must spell the arguments out — on a record struct the parameterless `new()` ZERO-initializes
    // (primary-ctor parameter defaults do not apply), which silently made Default an all-off 0ms transition.
    public static ItemCollectionTransition Default => new(AnimateAdds: true, AnimateRemoves: true, AnimateMoves: true, DurationMs: 167f);

    /// <summary>The engine-level spec each realized item root is stamped with (<see cref="BoxEl.Animate"/>).</summary>
    internal LayoutTransition ToSpec()
        => new(
            (AnimateMoves ? TransitionChannels.Position : TransitionChannels.None)
            | (AnimateAdds || AnimateRemoves ? TransitionChannels.Opacity : TransitionChannels.None),
            TransitionDynamics.Tween(DurationMs, Easing.FluentDecelerate),
            SizeMode.Auto,
            Enter: AnimateAdds ? new EnterExit(Opacity: 0f, Active: true) : default,
            Exit: AnimateRemoves ? new EnterExit(Opacity: 0f, Active: true) : default);
}

/// <summary>
/// Scroll-surface knobs for an <see cref="ItemsView"/> (grouped out of <see cref="ListOptions"/> so the common factory
/// call stays short). All forwarded onto the built <c>VirtualListEl</c> viewport.
/// </summary>
public sealed record ScrollOptions
{
    /// <summary>The ONE app-facing handle over this viewport's live scroll (scroll rework §9): bound by the host when
    /// the viewport realizes, unbound on unmount — the <c>ItemsView</c> parity of <c>ScrollEl.Handle</c>. Share it with
    /// an <see cref="AnnotatedScrollBarController"/>, a header's <c>Element.WheelTarget</c>, or drive it directly
    /// (<c>ScrollTo</c>/<c>ScrollBy</c>/<c>Offset</c>/<c>Motion</c>). Null ⇒ the host mints an internal handle.</summary>
    public FluentGpu.Scroll.Runtime.ScrollHandle? Handle { get; init; }
    /// <summary>Scroll-position restoration key (see <c>VirtualListEl.ScrollKey</c>): a stable per-content identity so a
    /// revisit lands at the saved row on the first realized window. Null ⇒ no restoration.</summary>
    public string? ScrollKey { get; init; }
    /// <summary>Never draw the conscious scrollbar for the virtualized viewport (a paged surface navigates by its pager).</summary>
    public bool SuppressScrollBar { get; init; }
    /// <summary>Scroll-edge cues for the virtualized viewport (controls.md §8.3) — the analytic edge feather at an
    /// overflowing edge (the content dissolves into whatever lies behind the viewport; no painted band, no guessed
    /// colour). <see cref="ScrollEdgeCues.Auto"/> (default) resolves to the app default; <see cref="ScrollEdgeCues.None"/>
    /// opts out. Forwarded onto the built viewport exactly like the <see cref="AutoEdgeFade"/> pair beside it —
    /// <c>ItemsView</c> already exposed this knob on its own builder surface, and this is the <c>CreateBound</c>/<c>Create</c>
    /// path's spelling of the same one.</summary>
    public ScrollEdgeCues EdgeCues { get; init; } = ScrollEdgeCues.Auto;
    /// <summary>Premium alpha-mask edge fade: feather the content's own alpha at the overflowing edges (one offscreen RT).</summary>
    public bool AutoEdgeFade { get; init; }
    /// <summary>Feather WIDTH in DIP for <see cref="AutoEdgeFade"/>; 0 (default) = the engine's standard band. Forwarded
    /// onto the built viewport — see <c>ScrollEl.AutoEdgeFadeBand</c>.</summary>
    public float AutoEdgeFadeBand { get; init; }
    /// <summary>Declarative scroll-snap points for the virtualized viewport (see <c>ScrollEl.Snap</c>): flings land exactly
    /// on a snap value; wheel/keyboard/programmatic stay hard-clamped. Null (default) ⇒ the reconciler never touches the
    /// snap fields, so a post-mount scene write survives.
    /// <para>This record is UNPACKED at factory time and FROZEN at mount (the component-props contract), so declare only a
    /// CONSTANT interval here — a row height, a fixed page stride. An interval that re-fits with the viewport width (a
    /// size-reactive pager's page stride) cannot be expressed declaratively; that owner writes
    /// <c>ScrollState.SnapInterval</c> onto its realized viewport instead (see <c>ItemsViewController.Viewport</c>).</para></summary>
    public FluentGpu.Scene.SnapSpec? Snap { get; init; }
    /// <summary>Optional viewport-space TOP inset that clips only recyclable items after
    /// <see cref="ListOptions.PersistentPrefixCount"/>. Persistent prefix items (for example a hero + sticky chrome)
    /// remain unclipped. The recorder applies one shared band clip without per-row paint writes; NaN disables it.</summary>
    public float ItemClipTopInset { get; init; } = float.NaN;
    /// <summary>A LIVE <see cref="ItemClipTopInset"/>: where set, the view reads it on every render (a change re-renders the view, which re-writes the
    /// band), so an inset that changes after mount (a pinned head that measures later, a chrome row that arrives) stays authoritative instead of being
    /// overwritten by the frozen <see cref="ItemClipTopInset"/> on the view's next reconcile. NaN disables the band, as the static value does.</summary>
    public IReadSignal<float>? ItemClipTopInsetSource { get; init; }
    /// <summary>Optional top alpha-feather, in DIP, applied to the same recyclable suffix as
    /// <see cref="ItemClipTopInset"/>. The hard inset remains authoritative for paint and input; this only softens the
    /// visible edge immediately below pinned prefix chrome. Zero (default) disables it.</summary>
    public float ItemClipTopFadeBand { get; init; }
    /// <summary>How far the virtualized viewport reaches past the list's LEADING cross edge (a vertical list's left, a horizontal list's top), in DIP, so
    /// an item may draw that far outside the list's box there (a display title's optical hang over the column's edge). The viewport and its slots span
    /// the reach, so an item sets its own content back in by as much; the list's box, its drop surface (the accent line, the gap preview, the
    /// spotlight's window) and everything around the list keep their place. Zero (default): the viewport is the list's box, as before.</summary>
    public float LeadingBleed { get; init; }
}

/// <summary>
/// Drag-reorder displacement channel for an <see cref="ItemsView"/> — the WinUI "siblings part to make room" over the
/// positional recycler. Supplied by the owning reorder substrate (the List/Grid/TreeView preset). See the field docs on
/// <see cref="ItemsView"/> for the ownership contract (the dragged ghost is skipped via its <c>DragGhost</c> scene flag).
/// </summary>
public sealed record ReorderOptions
{
    /// <summary>Resting-index → target displacement (DIP) at the current dwell-committed reorder target.</summary>
    public Func<int, (float dx, float dy)>? ItemDisplacement { get; init; }
    /// <summary>Bumped by the owner on every drag-delta / dwell-commit; the view subscribes so the displacement re-seeds.</summary>
    public IReadSignal<int>? DisplacementVersion { get; init; }
    /// <summary>Optional redundant hint: the resting index currently pointer-dragged (the seed already skips it via the flag).</summary>
    public IReadSignal<int>? DraggedSlot { get; init; }
}

/// <summary>
/// THE declarative sortable/insertable-list surface (design ruling (f), level 4 — SwiftUI <c>dropDestination</c> /
/// dnd-kit <c>useSortable</c> / Framer <c>Reorder</c>): an app declares INTENT — which payloads this list takes, which
/// of its rows the payload came from, what to do on deposit — and <see cref="ItemsView"/> owns every coordinate.
///
/// <para>The view already knows its viewport rect, its live scroll offset, its virtual layout's MEASURED item bands,
/// its persistent prefix and its item count: the exact values apps used to shovel in by hand (a hard-coded leading
/// estimate against a measured list was one of the four documented "cannot drop in this mode" causes). Setting this
/// option makes the view mount its own <see cref="DropTargetSpec"/>, resolve the insertion slot (<see cref="SortableMath"/>,
/// centre-crossing trigger), open an exact live gap with virtual-removal accounting, draw the 2px accent line + terminal
/// dot, host the in-gap preview, hide same-list source rows and run the whole teardown/optimistic-handoff lifecycle.</para>
///
/// <code>
/// Insertion = new InsertionOptions {
///     AcceptKinds   = [MyKinds.Resource],
///     CanAccept     = p =&gt; …,                       // capability gate (kind is matched first, for free)
///     IsSameList    = p =&gt; …,                       // move vs copy semantics
///     SourceIndices = p =&gt; …,                       // dragged DISPLAY rows → virtual removal + hide
///     OnDeposit     = (p, slot) =&gt; CommitAsync(p, slot),
///     GapPreview    = (p, slot) =&gt; PreviewCards(p),
/// }
/// </code>
///
/// <para>Like every other option this record is UNPACKED and FROZEN at mount (the component-props contract), so its
/// delegates must read LIVE app state (a signal, a field on the owning component) rather than close over a snapshot.</para>
/// </summary>
public sealed record InsertionOptions
{
    /// <summary>Drag kinds this list accepts (the cheap ordinal first gate — see <see cref="DropTargetSpec"/>).</summary>
    public string[] AcceptKinds { get; init; } = [];
    /// <summary>Capability gate over the payload. False ⇒ the target is TRANSPARENT (discovery continues to a
    /// compatible ancestor) rather than accepting and silently no-op'ing the drop.</summary>
    public Func<object?, bool>? CanAccept { get; init; }
    /// <summary>True ⇒ the payload's rows came from THIS list: move semantics (sources hide, the gap is exactly
    /// N·extent, the effect is <see cref="DropEffect.Move"/>). False ⇒ a copy with a capped gap.</summary>
    public Func<object?, bool>? IsSameList { get; init; }
    /// <summary>The dragged rows as DISPLAY indices relative to the insertable range (0 = the first insertable item,
    /// NOT the first item). Drives virtual removal + the source-row hide; may be non-contiguous. Only consulted when
    /// <see cref="IsSameList"/> holds.</summary>
    public Func<object?, IReadOnlyList<int>?>? SourceIndices { get; init; }
    /// <summary>How many rows the payload carries (the gap/preview size for a CROSS-list copy; a same-list move counts
    /// <see cref="SourceIndices"/> instead). Null ⇒ 1.</summary>
    public Func<object?, int>? DraggedCount { get; init; }
    /// <summary>Commit the drop at <c>slot</c> — the RAW insertion slot in display space (0..count) the user aimed at.
    /// It is deliberately NOT pre-corrected for rows removed above it: a backend move convention that inserts "before
    /// the row currently at this index" already discounts them, and correcting twice moves the block twice.
    /// The result is "a mutation was issued": only <c>true</c> promises the membership snapshot that
    /// <see cref="ItemsViewController.ObserveInsertionMembership"/> hands the gap over to.</summary>
    public Func<object?, int, Task<bool>>? OnDeposit { get; init; }
    /// <summary>Optional in-gap preview content (the app owns the CARDS; the view owns their position and the gap).
    /// Null ⇒ the line alone marks the insertion point.</summary>
    public Func<object?, int, Element>? GapPreview { get; init; }
    /// <summary>Live leading and trailing insets across the list. Use when a full-width scroller has a narrower
    /// item column. These bounds apply to both the insertion hit area and its line and preview.</summary>
    public Func<(float Start, float End)>? CrossInsets { get; init; }
    /// <summary>Optional drop caption (<see cref="DragSession.Caption"/>) — "Move 3 tracks". Refreshed per move, and
    /// also once per frame while an edge auto-scroll is running (the destination re-projects under a still pointer,
    /// inside the 0-alloc frame region), so prefer a cached/precomputed string over interpolating one per call.</summary>
    public Func<object?, int, string?>? Caption { get; init; }
    /// <summary>Why a payload this list COULD have taken (its kind matched) was turned away by <see cref="CanAccept"/> —
    /// "Clear sorting to reorder", "Can't edit this playlist". A refusing target is transparent by design, so without
    /// this the user gets no signal at all and reads the whole feature as broken; the chip renders it beside the
    /// not-allowed glyph. See <see cref="DropTargetSpec.RefusalCaption"/>. Null ⇒ the glyph alone.</summary>
    public Func<object?, string?>? RefusalCaption { get; init; }
    /// <summary>Fired once after a deposit LANDS (the membership handoff, else the commit's success edge) with the
    /// landed <c>(slot, count)</c> — the seam an app renders its own post-drop flash from. The framework deliberately
    /// ships no app visual here beyond the line and the gap.</summary>
    public Action<int, int>? OnLanded { get; init; }
    /// <summary>The INSERTABLE sub-range of the item model, <c>(firstItem, count)</c>. Null ⇒
    /// <c>(PersistentPrefixCount, itemCount − PersistentPrefixCount)</c>. Lists that append rows the insertion does not
    /// address (a "Recommended" header + its rows) must bound it, or those rows ride the gap down.</summary>
    public Func<(int First, int Count)>? Range { get; init; }
    /// <summary>Preview cards, and the cross-list gap cap (default 3 — an exact-N gap for a 500-track copy would blow
    /// the viewport).</summary>
    public int PreviewCap { get; init; } = SortableMath.DefaultPreviewCap;
    /// <summary>Drag-dim participation (default <see cref="DropTargetVisualPolicy.Spotlight"/>).</summary>
    public DropTargetVisualPolicy VisualPolicy { get; init; } = DropTargetVisualPolicy.Spotlight;
    /// <summary>Per-session spotlight policy — return false for a same-list reorder so the app never dims for it.</summary>
    public Func<DragSession, bool>? SpotlightWhen { get; init; }
    /// <summary>Sit this gesture out entirely (<see cref="DropTargetSpec.Transparent"/>): no acceptance, no refusal
    /// cue, no spotlight — discovery walks past to the ancestors. Use it where the list could never take the payload
    /// ON THIS SURFACE, so <see cref="RefusalCaption"/> would be an accusation rather than an explanation (an album
    /// page's track table saying "Can't edit this playlist"). A list that CAN take drops and is turning this one away
    /// wants <see cref="CanAccept"/> + <see cref="RefusalCaption"/> instead.</summary>
    public Func<object?, bool>? Transparent { get; init; }
}

/// <summary>
/// Entrance / cold-realize choreography for a BOUND <see cref="ItemsView"/> (<c>CreateBound</c>). Bound rows recycle
/// (mount-keyed Enter can't express a per-row add/glide), so these ride the same displacement bump that lands the order.
/// </summary>
public sealed record EntranceOptions
{
    /// <summary>Optional FLIP start override for the displacement seed (glide surviving rows old→new in the same bump).</summary>
    public Func<int, (float dx, float dy)?>? ItemFlipFrom { get; init; }
    /// <summary>Optional per-row opacity seed (from→1 after a stagger delay) — an added-row ease-in without a slot remount.</summary>
    public Func<int, (float from, float delayMs)?>? ItemFadeFrom { get; init; }
    /// <summary>Optional delay (ms) of a row's FLIP seed when it has no <see cref="ItemFadeFrom"/> seed: a row that glides may wait for the rows
    /// leaving above it. Null (the delegate or its result 0) ⇒ the glide starts at once. Consumed on the entrance edge only, like the two above.</summary>
    public Func<int, float>? ItemDelayMs { get; init; }
}

/// <summary>Removal choreography for a bound <see cref="ItemsView"/>. The controller first detaches any realized
/// matching slots into the engine's exit-orphan layer, then invokes the caller's data mutation exactly once. Unseen
/// items disappear structurally without being realized just to animate.</summary>
public sealed record RemovalOptions
{
    /// <summary>Presented-space terminal for each realized removed row.</summary>
    public EnterExit Exit { get; init; } = new(Dy: -Spacing.XS, Opacity: 0f, Active: true);
    /// <summary>Named exit recipe; defaults to the engine's standard structural exit.</summary>
    public MotionTokenId Motion { get; init; } = MotionTokenId.StandardExit;
    /// <summary>Optional per-row deal delay. The composing control chooses the value from its motion vocabulary.</summary>
    public float StaggerMs { get; init; }
}

/// <summary>A bound list whose model already holds a NEW membership when it hears of it (a remote answer, another device): the owner diffs
/// the old order against the new one and calls <see cref="ItemsViewController.CommitMembership"/>, which keeps each realized slot with its
/// item and retires the slots of rows that left as exit orphans with their OLD content. That works only while no row has re-rendered as
/// its new item, so <see cref="Observe"/> runs at STRUCTURAL priority (<c>RenderContext.UseStructuralEffect</c>).</summary>
public sealed record MembershipOptions
{
    /// <summary>Runs at mount and whenever a signal it read moves, AHEAD of every row of this list in that flush: diff there and call
    /// <see cref="ItemsViewController.CommitMembership"/>. It may diff, call the controller and bump a version signal, nothing else.</summary>
    public required Action Observe { get; init; }
}

/// <summary>The disclosure seam of a bound virtual list (docs/plans/smooth-reveal-implementation.md §10). The owner starts
/// or reverses a band with <see cref="ItemsViewController.BeginDisclosure"/>; this record lets the view re-find each band
/// as the model moves under it.</summary>
public sealed record DisclosureOptions
{
    /// <summary>Re-render trigger for the model the bands index (a plan version). A committed collapse band is released once
    /// its rows are gone AND the count changed OR this version advanced past the commit, so bump it with every publish (a
    /// commit that inserts rows elsewhere lands at an unchanged count).</summary>
    public IReadSignal<int>? Version { get; init; }
    /// <summary>A band's CURRENT range by its key, or null once its rows are gone (a committed collapse). It MUST return null
    /// (not an empty range, not the stale one) once the band's rows left the model: that is what releases the band and stops
    /// it presenting. Optional: without
    /// it a band keeps its armed range and a collapse clears when the count has dropped by the band.</summary>
    public Func<string, ItemDisclosureRange?>? ResolveRange { get; init; }
    /// <summary>Optional cold-path lifecycle trace. Invoked from controller/layout/effect work, never paint or input.</summary>
    public Action<ItemDisclosureDiagnostic>? Diagnostic { get; init; }
}

/// <summary>
/// The consolidated options record for the <see cref="ItemsView"/> creation trio (<c>Create</c> / <c>CreateBound</c>).
/// The ~20 named factory arguments collapse into this one record + the grouped sub-records
/// (<see cref="Scroll"/>/<see cref="Reorder"/>/<see cref="Entrance"/>); it is UNPACKED to the component's fields at
/// factory time — the recycling hot path NEVER reads the record. Callers construct it with an object initializer:
/// <c>new ListOptions { SelectionMode = ItemsSelectionMode.Multiple, OnInvoked = i => … }</c>.
/// </summary>
public record ListOptions
{
    /// <summary>Selection semantics — None/Single/Multiple/Extended (default Single, WinUI <c>ItemsView.h</c>).</summary>
    public ItemsSelectionMode SelectionMode { get; init; } = ItemsSelectionMode.Single;
    /// <summary>External selection model (shared / multi-view); null ⇒ the view owns one.</summary>
    public SelectionModel? Selection { get; init; }
    /// <summary>WinUI <c>IsItemInvokedEnabled</c> (default false) — gates whether Enter/DoubleTap raise <see cref="OnInvoked"/>.</summary>
    public bool IsItemInvokedEnabled { get; init; }
    /// <summary>The invoke callback (WinUI <c>ItemInvoked</c>): the item index, gated by the invoke matrix.</summary>
    public Action<int>? OnInvoked { get; init; }
    /// <summary>With a selection mode active, a pointer Tap ALSO raises <see cref="OnInvoked"/> (the WinUI ListView's <c>IsItemClickEnabled</c> shape: a
    /// click selects and acts, so clicking the item already selected still acts; Enter acts; arrows, Space and a Ctrl/Shift click only move and
    /// select; a DoubleTap's second press does not act twice). Needs <see cref="IsItemInvokedEnabled"/>. Default false: the ItemsView matrix (a Tap only selects).</summary>
    public bool InvokeOnTap { get; init; }
    /// <summary>Selection-changed callback (WinUI <c>SelectionChanged</c>).</summary>
    public Action? OnChange { get; init; }
    /// <summary>Typeahead text per item (defaults to the string items when they back the view).</summary>
    public Func<int, string>? ItemText { get; init; }
    /// <summary>Per-item enabled gate (disabled items dim + don't interact / take focus).</summary>
    public Func<int, bool>? IsItemEnabled { get; init; }
    /// <summary>Per-item selectable gate (null ⇒ all). Non-selectable items still focus/invoke but interaction never runs
    /// the selector on them and Ctrl+A selects only the selectable runs (hero / header prefix rows).</summary>
    public Func<int, bool>? IsItemSelectable { get; init; }
    /// <summary>Arrow navigation ran off an END of the list: −1 for Up/Home at the first enabled item, +1 for Down/End at
    /// the last. The key stays handled (nav keys never fall through to an outer scroller); the callback lets a fixed head
    /// above or below the list take focus back. Null ⇒ nothing happens at the ends (today's behaviour).</summary>
    public Action<int>? OnEdgeNavigate { get; init; }
    /// <summary>Imperative handle (CurrentItemIndex / StartBringItemIntoView / ScrollBy / Selection).</summary>
    public ItemsViewController? Controller { get; init; }
    /// <summary>Flex participation of the view: 1 (default) = fill the parent (hard viewport); 0 = natural (measures to ContentExtent).</summary>
    public float Grow { get; init; } = 1f;
    /// <summary>Built-in selector-visual preset (AccentPill / Check / FullRow / Border / None). RenderItem path only.</summary>
    public SelectorVisual Selector { get; init; } = SelectorVisual.Border;
    /// <summary>L4 skin seam: replaces the default <c>ItemContainer</c> chrome. RenderItem path only.</summary>
    public ItemContainerFactory? ContainerFactory { get; init; }
    /// <summary>Stable per-item keys for the keyed diff (reorder projections need item-identity keys). RenderItem path only.</summary>
    public Func<int, string>? KeyOf { get; init; }
    /// <summary>WinUI <c>ItemTransitionProvider</c> — Adds fade, Removes fade, Moves FLIP. RenderItem path only.</summary>
    public ItemCollectionTransition? Transition { get; init; }
    /// <summary>Per-item VARIATION (fill/fg/opacity/corner/padding/glyph as values) baked into the chrome. RenderItem path only.</summary>
    public Func<int, ItemChromeState, PartDelta>? PartDelta { get; init; }
    /// <summary>Reactive item count (crosses the frozen-ComponentEl boundary so a set change re-windows without a remount).</summary>
    public IReadSignal<int>? CountSignal { get; init; }

    /// <summary>Scroll-surface knobs (scrollKey / suppress-bar / auto-edge-fade / geometry observer).</summary>
    public ScrollOptions? Scroll { get; init; }
    /// <summary>Drag-reorder displacement channel.</summary>
    public ReorderOptions? Reorder { get; init; }
    /// <summary>Declarative insertion/sortable destination — the view owns ALL the geometry (see
    /// <see cref="InsertionOptions"/>). Supersedes hand-wired drop lanes; coexists with <see cref="Reorder"/> (an
    /// external displacement provider still applies when no insertion gap is open).</summary>
    public InsertionOptions? Insertion { get; init; }
    /// <summary>Entrance / cold-realize choreography (bound path).</summary>
    public EntranceOptions? Entrance { get; init; }
    /// <summary>Removal choreography invoked through <see cref="ItemsViewController.BeginRemoval"/> (bound path).</summary>
    public RemovalOptions? Removal { get; init; }
    /// <summary>Remote membership changes (bound path): the observer that commits them ahead of the rows (<see cref="MembershipOptions"/>).
    /// Retired rows exit with <see cref="Removal"/>'s recipe.</summary>
    public MembershipOptions? Membership { get; init; }
    /// <summary>Optional virtualized contiguous disclosure source.</summary>
    public DisclosureOptions? Disclosure { get; init; }

    // ── research adjustment #16 — virtualization knobs (opt-in; unset ⇒ byte-identical to the pre-knob path) ──
    /// <summary>Recycle-pool discriminator: <c>index → contentType</c>. Heterogeneous rows only recycle/rebind within
    /// their own content-type pool — a cross-type reuse forces a full element rebuild instead of a cheap rebind. Null ⇒
    /// one homogeneous pool (today's behavior). BOUND path (<c>CreateBound</c>) only.</summary>
    public Func<int, int>? ContentType { get; init; }
    /// <summary>BOUND path only: keep the first N logical items mounted as normal leading content children while all
    /// later items continue to recycle. Use this for native sticky/scroll-linked prefix composition; default 0.</summary>
    public int PersistentPrefixCount { get; init; }
    /// <summary>Realize and measure EVERY item (<see cref="FluentGpu.Reconciler.VirtualListEl.MeasureAll"/>): offsets
    /// computed from the layout use real heights for rows far off screen. Virtualization is bounded by the count — for
    /// short documents only (a few hundred rows). Off by default.</summary>
    public bool MeasureAll { get; init; }
    /// <summary>Per-item paint isolation: wrap each realized item container as a layout/paint boundary
    /// (<c>IsolateLayout</c> + <c>ClipToBounds</c>) so an item's internal invalidation can't escape to relayout the list.
    /// Off by default.</summary>
    public bool RepaintBoundary { get; init; }

    // ── research adjustment #5 — keep-alive-but-hidden third slot state (opt-in; null ⇒ no keep-alive bucket) ──
    /// <summary>Keep-alive predicate: <c>index → true</c> marks an item whose BOUND slot must NOT be index-rebound when it
    /// scrolls off-window. Its subtree (a mid-edit TextBox, an in-flight <c>UseResource</c>) parks HIDDEN — detached, no
    /// layout/paint cost, render-effects/animations quiesced (the same <c>Flow.KeepAlive</c> parking mechanics) — and its
    /// slot is excluded from the recycle pool until the item re-enters the window or the bucket evicts it (LRU). BOUND
    /// path (<c>CreateBound</c>) only. Null ⇒ no bucket (recycled slots lose live state, today's behavior).</summary>
    public Func<int, bool>? KeepAlive { get; init; }

    // ── viewport-driven hydration (opt-in; null ⇒ byte-identical to the pre-hook path) ──
    /// <summary>Prefetch / hydration hook forwarded onto the built <c>VirtualListEl.OnVisibleRange</c>: the realized
    /// window moved → <c>(first, last)</c>, <c>last</c> EXCLUSIVE. This is the seam a page batches "hydrate the rows the
    /// user is at" from (extended metadata over a long list) WITHOUT dropping to the raw <c>Virtual.Measured</c> factory
    /// and losing selection, keyboard nav, the recycle pools and the entrance/insertion choreography this record owns.
    /// Both factory paths forward it (<c>CreateBound</c>'s bound slots and <c>Create</c>'s templated items).
    /// <para>Two semantics that otherwise bite the caller. (1) It fires ONLY when the realized window actually CHANGED —
    /// a steady transform-only scroll frame never reaches it — so treat it as a change EDGE, never a per-frame tick, and
    /// never rely on it to re-run for a window that did not move. (2) The pair is the REALIZED window INCLUDING the
    /// overscan halo (velocity-sized, scroll rework §6), NOT the strictly-visible rows: it
    /// deliberately runs ahead of the viewport so a prefetch lands before the row is on screen. A caller that needs the
    /// exactly-visible band must narrow the range itself.</para>
    /// <para>Called from the reconciler's realize path (cold edge, never paint or input), so keep the body allocation-free
    /// and cheap — batch the URIs and hand them to an async pump rather than doing work inline.</para></summary>
    public Action<int, int>? OnVisibleRange { get; init; }

    /// <summary>The shared default (Single selection, overscan 4, grow 1, Border selector).</summary>
    public static ListOptions Default { get; } = new();
}

/// <summary>
/// The typed options record for <see cref="ItemsView.CreateBound{T}"/>. Adds the typed callbacks that resolve the current
/// item at invocation time (so a row callback never captures a mount-time list instance); the untyped members of the base
/// record still apply. The typed callbacks WIN over the untyped ones when both are set.
/// </summary>
public sealed record ListOptions<T> : ListOptions
{
    /// <summary>Typed invoke callback: <c>(index, item)</c>.</summary>
    public Action<int, T>? OnInvokedTyped { get; init; }
    /// <summary>Typed typeahead text: <c>(index, item) → string</c>.</summary>
    public Func<int, T, string>? ItemTextTyped { get; init; }
    /// <summary>Typed per-item enabled gate: <c>(index, item) → bool</c>.</summary>
    public Func<int, T, bool>? IsItemEnabledTyped { get; init; }
    /// <summary>Equality comparer for the per-slot bound item (<see cref="ItemsView.CreateBound{T}"/> always resolves
    /// <see cref="BoundItemScope{T}.Item"/> through <see cref="BoundItemsSource{T}.BindItem"/>'s equality-gated overload):
    /// an equal republish of the source snapshot then recomputes the slot's item once but fires ZERO downstream channel
    /// effects. Defaults to <see cref="EqualityComparer{T}.Default"/> — supply one for a reference/record type whose
    /// default equality is too coarse or too fine for your row shape.</summary>
    public IEqualityComparer<T>? ItemComparer { get; init; }
}
