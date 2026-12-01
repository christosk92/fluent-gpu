using FluentGpu.Animation;
using FluentGpu.Dsl;
using FluentGpu.Foundation;
using FluentGpu.Hooks;
using FluentGpu.Reconciler;
using FluentGpu.Scene;
using FluentGpu.Scroll.Runtime;
using FluentGpu.Signals;

namespace FluentGpu.Controls;

/// <summary>
/// Imperative handle for an <see cref="ItemsView"/> (the WinUI methods that live on the control object:
/// ItemsView.idl:46-58 — CurrentItemIndex, StartBringItemIntoView, and the selection API via <see cref="Selection"/>).
/// Pass one to <c>ItemsView.Create</c>; the component wires it at mount.
/// </summary>
public sealed class ItemsViewController
{
    /// <summary>The ItemsView that wired this controller last. A controller outlives a keyed list swap: the INCOMING
    /// list wires it at its first render while the OUTGOING one is still fading out, and the outgoing list's unmount
    /// cleanup must not then null the incoming list's wiring (a bound list is autonomous and never re-renders to
    /// re-wire itself — the controller would stay dead for the life of the mount).</summary>
    internal object? Owner;
    internal Action<int, float, bool>? BringIntoViewImpl;
    internal Func<int>? GetCurrent;
    internal TryGetItemIndexDelegate? TryGetItemIndexImpl;
    internal Action<float>? ScrollByImpl;
    internal Action<float>? WheelNotchImpl;
    internal Action<float>? SetAutoScrollVelocityImpl;
    internal CorrectMeasuredExtentDelegate? CorrectMeasuredExtentImpl;
    internal Func<int, bool>? IsItemRealizedImpl;
    internal Func<float>? GetOffsetImpl;
    internal Func<NodeHandle>? GetViewportImpl;
    internal Action<IReadOnlyList<int>, Action>? BeginRemovalImpl;
    internal Action<Func<int, int>, Action>? RemapImpl;
    internal Action<Func<int, int>, Func<int, bool>?, float, Func<int, float>?, bool>? CommitMembershipImpl;
    internal Action<object>? ObserveInsertionMembershipImpl;
    internal Action<int>? ClearBandImpl;
    /// <summary>Marks the engine band committed (AnimEngine.CommitRevealBand) right before a collapse commit runs.</summary>
    internal Action<int>? CommitBandImpl;
    /// <summary>Stops a committed engine band presenting right away (SceneStore.RetireRevealBand) — the render that first sees
    /// its rows gone, ahead of the layout pass (the layout effect only releases the slot, after 6.3).</summary>
    internal Action<int>? RetireBandImpl;
    /// <summary>The owner's disclosure source version (DisclosureOptions.Version), or int.MinValue without one.</summary>
    internal Func<int>? SourceVersionImpl;
    internal readonly Signal<int> DisclosureVersion = new(0);
    /// <summary>The live disclosure bands, by slot (the engine's RevealBands slots on this view's viewport).</summary>
    internal readonly ItemRevealBand?[] Bands = new ItemRevealBand?[RevealBands.Capacity];
    /// <summary>One settle callback per slot, registered with the engine by the mounted view (AnimEngine.WhenSettled).</summary>
    internal readonly Action[] BandSettledActions;
    internal Action<ItemDisclosureDiagnostic>? DisclosureDiagnostic;
    /// <summary>The item count the mounted view last laid out (a collapse's commit-time count).</summary>
    internal int ObservedCount;
    private long _nextDisclosureOperationId;

    public ItemsViewController()
    {
        BandSettledActions = new Action[RevealBands.Capacity];
        for (int i = 0; i < BandSettledActions.Length; i++)
        {
            int slot = i;
            BandSettledActions[i] = () => BandSettled(slot);
        }
    }

    internal delegate bool TryGetItemIndexDelegate(float horizontalViewportRatio, float verticalViewportRatio,
                                                   out int index);
    internal delegate bool CorrectMeasuredExtentDelegate(IMeasuredVirtualLayout? layout, int index, float mainExtent);

    /// <summary>The REALIZED virtualized viewport node (<c>Null</c> before mount and for a non-virtual host). The seam a
    /// composing control needs to write per-viewport <c>ScrollState</c> knobs that a frozen-at-mount options record cannot
    /// express reactively — chiefly a snap interval derived from a live layout fit (a size-reactive pager's page stride).
    /// Read it inside a layout effect; the node is generation-checked by every <c>SceneStore</c> accessor.</summary>
    public NodeHandle Viewport => GetViewportImpl?.Invoke() ?? NodeHandle.Null;

    /// <summary>The live scroll offset along the view's scroll axis (DIP; 0 before the viewport realizes / for a
    /// non-virtual host). For a measured-layout correction, use <see cref="CorrectMeasuredExtent"/> so active scroll
    /// intents are rebased together with the visible anchor.</summary>
    public float ScrollOffset => GetOffsetImpl?.Invoke() ?? 0f;

    /// <summary>The live selection model — Select/Deselect/IsSelected/SelectAll/DeselectAll/InvertSelection
    /// (ItemsView.idl:53-58) are its methods; range-based, so they never realize items.</summary>
    public SelectionModel? Selection { get; internal set; }

    /// <summary>WinUI <c>CurrentItemIndex</c> (idl:46-47, default −1) — the keyboard-current item.</summary>
    public int CurrentItemIndex => GetCurrent?.Invoke() ?? -1;

    internal Action<int>? FocusItemImpl;

    /// <summary>Make <paramref name="index"/> the current item, bring it into view and give it keyboard focus (the bound
    /// list's roving tab stop follows). The way a fixed head above a list hands keyboard focus down into it. A no-op for
    /// a disabled or out-of-range index, and before the list mounts. Selection follows exactly as for a plain arrow key
    /// (Single with follow-focus and Extended select the item; None/Multiple leave the selection alone).</summary>
    public void FocusItem(int index) => FocusItemImpl?.Invoke(index);

    /// <summary>WinUI <c>StartBringItemIntoView(index, BringIntoViewOptions)</c> (idl:52): realizes the target by
    /// scrolling the virtualized viewport. <paramref name="alignmentRatio"/> NaN = minimal scroll (the default
    /// BringIntoViewOptions); 0 = align item start to viewport start, 1 = end to end (the Home/End ratios,
    /// ItemsViewInteractions.cpp:1013-1016). <paramref name="animate"/> true = SMOOTH-scroll to the target (a
    /// velocity-continuous <c>ScrollMove.Glide</c>, matching WinUI's <c>BringIntoViewOptions.AnimationDesired</c>);
    /// false (default) = snap immediately. Animated paging (e.g. a PagedShelf's chevrons) passes true.</summary>
    public void StartBringItemIntoView(int index, float alignmentRatio = float.NaN, bool animate = false)
        => BringIntoViewImpl?.Invoke(index, alignmentRatio, animate);

    /// <summary>Resolve the item under a normalized viewport point without realizing or enumerating the collection.
    /// Returns false before the virtual viewport has live layout geometry or when the point falls outside an item.</summary>
    public bool TryGetItemIndex(float horizontalViewportRatio, float verticalViewportRatio, out int index)
    {
        var resolve = TryGetItemIndexImpl;
        if (resolve is not null) return resolve(horizontalViewportRatio, verticalViewportRatio, out index);
        index = -1;
        return false;
    }

    /// <summary>Shift the virtualized viewport's offset by <paramref name="delta"/> DIP along its scroll axis — an
    /// INSTANT coordinate-frame rebase (<c>ScrollHandle.ShiftFrame</c>: it moves with the live plan, never starts a
    /// glide/coast). Unconditional; an ANCHOR correction after a structural change above the first visible
    /// row (a live reorder/insert shifting an index) goes through <see cref="PreserveAnchor"/>, which applies the
    /// scroll-anchoring suppression rules on top of this. No-op for non-virtual hosts. For the
    /// drag-reorder EDGE AUTO-SCROLL seam (a held nudge for as long as the pointer sits near the viewport edge), use
    /// <see cref="SetAutoScrollVelocity"/> instead — a one-shot instant shift is the wrong primitive for a continuous
    /// drag hold (see ItemsViewPresets' E5-L3 wiring).</summary>
    public void ScrollBy(float delta) => ScrollByImpl?.Invoke(delta);

    /// <summary>Wheel notches routed from ANOTHER element (<c>Element.WheelTarget</c> — a header laid out above this
    /// list): the viewport's handle authors a wheel notch (<c>ScrollHandle.WheelNow</c>) with the feel's
    /// <c>WheelNotchDip</c> per notch, so the list glides exactly as a device notch over its rows would.
    /// Never immediate (unlike <see cref="ScrollBy"/>); a no-op before mount and for a non-virtual host.</summary>
    public void WheelNotch(float notches) => WheelNotchImpl?.Invoke(notches);

    /// <summary>Scroll ANCHORING (CSS <c>overflow-anchor</c>): after a structural change ABOVE the first visible row —
    /// rows inserted or removed ahead of it — shift the offset by <paramref name="delta"/> so that row keeps its screen
    /// position. The same instant coordinate-frame rebase as <see cref="ScrollBy"/>, but SUPPRESSED while the viewport
    /// rests at its start edge: at offset 0 the user is looking at the
    /// top — a header, the first rows — and growth above the first row must push the rows down under it, never scroll
    /// the list to chase a row (Gecko skips anchor adjustments at a zero scroll position and while a restoration is
    /// still pending, i.e. the initial load). Returns true when the shift was applied. Use this — not
    /// <see cref="ScrollBy"/>, which stays a plain programmatic nudge — for every anchor correction.</summary>
    public bool PreserveAnchor(float delta)
    {
        // Gecko's rule: no anchor adjustment while resting at the start edge (offset 0) — growth above the first row
        // pushes the rows down under the user instead of scrolling the list to chase one.
        if (ScrollByImpl is null || delta == 0f || ScrollOffset <= 0.5f) return false;
        ScrollByImpl(delta);
        return true;
    }

    /// <summary>The drag-reorder EDGE AUTO-SCROLL seam: set (or replace) a continuous scroll velocity (DIP/s, signed
    /// along the view's scroll axis) for as long as the pointer holds near a viewport edge; 0 stops it. Authors a
    /// constant-velocity plan (<c>ScrollHandle.AutoScroll</c>) that moves smoothly and stops at the edge, rather than the
    /// per-event instant jump <see cref="ScrollBy"/> gives. No-op for non-virtual hosts.</summary>
    public void SetAutoScrollVelocity(float dipPerS) => SetAutoScrollVelocityImpl?.Invoke(dipPerS);

    /// <summary>Correct a cached measured extent, preserving the current visible anchor and every active scroll intent.
    /// This is the unrealized-row counterpart to the layout engine's normal measure feedback: use it when transient UI
    /// (for example, an expanded drawer) disappears while its virtual slot is off-screen and cannot remeasure itself.
    /// Returns false when this controller is not mounted on <paramref name="layout"/> or the request is invalid.</summary>
    public bool CorrectMeasuredExtent(IMeasuredVirtualLayout layout, int index, float mainExtent)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return CorrectMeasuredExtentImpl?.Invoke(layout, index, mainExtent) ?? false;
    }

    /// <summary>Correct the mounted viewport's own measured layout at <paramref name="index"/>. Same contract as
    /// <see cref="CorrectMeasuredExtent(IMeasuredVirtualLayout, int, float)"/> when the caller does not hold the
    /// layout instance (a closing expander that only knows the flat index).</summary>
    public bool CorrectMeasuredExtent(int index, float mainExtent)
        => CorrectMeasuredExtentImpl?.Invoke(null, index, mainExtent) ?? false;

    /// <summary>True when <paramref name="index"/> currently has a realized slot in this view's window.
    /// Off-screen (or unmounted) indices return false — an expanded drawer at such an index has no live node to
    /// remeasure, so the owner must correct the cached extent itself.</summary>
    public bool IsItemRealized(int index) => IsItemRealizedImpl?.Invoke(index) ?? false;

    /// <summary>Animate currently-realized rows at the supplied logical indices out, then invoke
    /// <paramref name="commit"/> exactly once to mutate the backing collection. Indices are sorted, de-duplicated and
    /// negative values discarded; unseen items are never realized merely to animate. Without removal choreography the
    /// operation degrades to an immediate commit.</summary>
    public void BeginRemoval(IReadOnlyList<int> indices, Action commit)
    {
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(commit);
        if (indices.Count == 0) { commit(); return; }

        var normalized = new int[indices.Count];
        int count = 0;
        for (int i = 0; i < indices.Count; i++)
            if (indices[i] >= 0) normalized[count++] = indices[i];
        if (count == 0) { commit(); return; }
        Array.Sort(normalized, 0, count);
        int unique = 1;
        for (int i = 1; i < count; i++)
            if (normalized[i] != normalized[unique - 1]) normalized[unique++] = normalized[i];
        if (unique != normalized.Length) Array.Resize(ref normalized, unique);

        var begin = BeginRemovalImpl;
        if (begin is null) commit();
        else begin(normalized, commit);
    }

    /// <summary>Commit a REORDER of the backing items (the same items at other indices) so every realized item keeps its slot: <paramref name="commit"/>
    /// runs exactly once to mutate the collection, then each realized slot moves to its item's new index, and the keyboard-current item and
    /// the selection follow their items. <paramref name="newIndexOf"/> answers an OLD index with the item's new one, or -1 for an item that
    /// is gone (it is called after the commit, so it must read a snapshot of the old order). Without the bound seam (a non-virtual or a
    /// keyed list) the operation degrades to the commit alone.</summary>
    public void RemapItems(Func<int, int> newIndexOf, Action commit)
    {
        ArgumentNullException.ThrowIfNull(newIndexOf);
        ArgumentNullException.ThrowIfNull(commit);
        if (RemapImpl is { } remap) remap(newIndexOf, commit);
        else commit();
    }

    /// <summary>The model ALREADY holds a new membership (a remote answer) and no row of the list has re-rendered for it yet: call it from the
    /// list's <see cref="ListOptions.Membership"/> observer (it runs ahead of the rows). Each realized slot takes its item's new index (same node,
    /// same subtree); the slot of an item that is gone, or whose old index <paramref name="leaves"/> names (it survives but leaves the live rows),
    /// retires as an exit orphan with its OLD content while it is on screen, with <see cref="ListOptions.Removal"/>'s recipe after
    /// <paramref name="exitDelayMs"/>. <paramref name="frameShift"/> is the anchor rebase this change applied (DIP, scroll axis): retired rows
    /// keep their place on screen. Without <paramref name="animate"/> retired slots are not kept: the list changes in place. The keyboard-current
    /// item and the selection follow their items. Indices are ITEM indices (a persistent prefix maps to itself). Without a removal recipe, the
    /// bound seam or a virtual host it degrades to the selection and current-item remap alone.</summary>
    public void CommitMembership(Func<int, int> newIndexOf, Func<int, bool>? leaves, float frameShift,
                                 Func<int, float>? exitDelayMs, bool animate)
    {
        ArgumentNullException.ThrowIfNull(newIndexOf);
        if (CommitMembershipImpl is { } commit) commit(newIndexOf, leaves, frameShift, exitDelayMs, animate);
        else Selection?.Remap(newIndexOf);
    }

    /// <summary>The optimistic-membership HANDOFF edge for a configured <see cref="InsertionOptions"/>: call it from a
    /// layout effect keyed on the backing collection's identity. A NEW token after a deposit means the real list has
    /// accepted the mutation, so the temporary gap closes into its FLIP instead of holding a blank intermediate frame.
    /// No-op without an insertion destination.</summary>
    public void ObserveInsertionMembership(object token)
    {
        ArgumentNullException.ThrowIfNull(token);
        ObserveInsertionMembershipImpl?.Invoke(token);
    }

    /// <summary>Begin a disclosure over one contiguous band, or REVERSE the one already running under the same key. Any
    /// number of keys run at once (four bands in flight per view; a fifth lands the oldest at its endpoint). Expand: the
    /// owner inserts the rows FIRST (in the same input turn), then calls this. Collapse: the rows stay until the band rests,
    /// then <paramref name="collapseCommit"/> runs exactly once (at the next frame's start) to remove them — a collapse
    /// reversed into an expand never commits. <paramref name="settled"/> runs when the latest direction comes to rest.</summary>
    public void BeginDisclosure(ItemDisclosureRange range, ItemDisclosureDirection direction,
                                Action? collapseCommit = null, Action? settled = null)
    {
        if (range.FirstIndex < 0) throw new ArgumentOutOfRangeException(nameof(range));
        if (range.Count <= 0) throw new ArgumentOutOfRangeException(nameof(range));
        if (string.IsNullOrEmpty(range.Key)) throw new ArgumentException("A stable logical key is required.", nameof(range));
        if (direction == ItemDisclosureDirection.Collapse && collapseCommit is null)
            throw new ArgumentNullException(nameof(collapseCommit));

        // A committed collapse under this key is superseded by the new disclosure: release its engine band now, or it keeps
        // clipping the reopened rows (its count never leaves CommitCount when the rows come straight back).
        for (int i = 0; i < Bands.Length; i++)
            if (Bands[i] is { Phase: ItemRevealPhase.Committed } done && string.Equals(done.Range.Key, range.Key, StringComparison.Ordinal))
            {
                ClearBandImpl?.Invoke(i);
                Bands[i] = null;
                Trace(ItemDisclosureDiagnosticKind.Cleared, done, ObservedCount);
            }
        int slot = SlotOf(range.Key);
        bool reverse = slot >= 0 && Bands[slot]!.Direction != direction;
        if (slot < 0)
        {
            slot = FreeSlot();
            if (slot < 0) { slot = OldestSlot(); FinishNow(slot); }
            Bands[slot] = new ItemRevealBand();
        }
        var band = Bands[slot]!;
        band.Range = range;
        band.Direction = direction;
        band.CollapseCommit = direction == ItemDisclosureDirection.Collapse ? collapseCommit : null;
        band.Settled = settled;
        band.Phase = ItemRevealPhase.Pending;
        band.Spliced = false;
        band.OperationId = ++_nextDisclosureOperationId;
        Trace(reverse ? ItemDisclosureDiagnosticKind.Reversed : ItemDisclosureDiagnosticKind.Queued, band, -1);
        DisclosureVersion.Value = DisclosureVersion.Peek() + 1;
    }

    private int SlotOf(string key)
    {
        for (int i = 0; i < Bands.Length; i++)
            if (Bands[i] is { Phase: not ItemRevealPhase.Committed } b && string.Equals(b.Range.Key, key, StringComparison.Ordinal)) return i;
        return -1;
    }

    private int FreeSlot()
    {
        for (int i = 0; i < Bands.Length; i++) if (Bands[i] is null) return i;
        return -1;
    }

    private int OldestSlot()
    {
        int best = 0;
        for (int i = 1; i < Bands.Length; i++) if (Bands[i]!.OperationId < Bands[best]!.OperationId) best = i;
        return best;
    }

    // A fifth concurrent band: the OLDEST lands at its endpoint now — the one place a disclosure snaps (four in flight on
    // one list is already past anything a user starts by hand).
    private void FinishNow(int slot)
    {
        if (Bands[slot] is not { } band) return;
        ClearBandImpl?.Invoke(slot);
        Bands[slot] = null;
        if (band.Direction == ItemDisclosureDirection.Collapse && band.Phase != ItemRevealPhase.Committed) band.CollapseCommit?.Invoke();
        band.Settled?.Invoke();
    }

    /// <summary>The view armed band <paramref name="slot"/> against <paramref name="count"/> items.</summary>
    internal void BandArmed(int slot, int count)
    {
        if (Bands[slot] is not { } band) return;
        band.Phase = ItemRevealPhase.Running;
        Trace(ItemDisclosureDiagnosticKind.Armed, band, count);
    }

    /// <summary>The engine reported band <paramref name="slot"/> at rest (next-frame callback).</summary>
    internal void BandSettled(int slot)
    {
        if (Bands[slot] is not { Phase: ItemRevealPhase.Running } band) return;
        if (band.Direction == ItemDisclosureDirection.Collapse)
        {
            band.Phase = ItemRevealPhase.Committed;
            band.CountAtCommit = ObservedCount;
            band.SourceVersionAtCommit = SourceVersionImpl?.Invoke() ?? int.MinValue;
            band.Retired = false;
            band.Spliced = false;
            Trace(ItemDisclosureDiagnosticKind.Committing, band, ObservedCount);
            // The engine band goes committed BEFORE the owner removes the rows: from the flush that drops them it adds no
            // delta and no clip, so this frame's 6.3 pass and scroll sync see exactly the laid-out extent (a list scrolled
            // to its end keeps its offset). The view's layout effect only releases the slot afterwards.
            CommitBandImpl?.Invoke(slot);
            band.CollapseCommit?.Invoke();
        }
        else Bands[slot] = null;   // the engine cleared the band when it rested open
        Trace(ItemDisclosureDiagnosticKind.Settled, band, ObservedCount);
        band.Settled?.Invoke();
        DisclosureVersion.Value = DisclosureVersion.Peek() + 1;
    }

    /// <summary>The view could not arm band <paramref name="slot"/> (no range, not a vertical virtual list): it lands now —
    /// a collapse still commits exactly once.</summary>
    internal void BandFailed(int slot, int count)
    {
        if (Bands[slot] is not { } band) return;
        Bands[slot] = null;
        Trace(ItemDisclosureDiagnosticKind.FailedToArm, band, count);
        if (band.Direction == ItemDisclosureDirection.Collapse) band.CollapseCommit?.Invoke();
        band.Settled?.Invoke();
    }

    /// <summary>A committed collapse's rows left the layout: its slot is released (the engine band stopped presenting at
    /// 6.3 of the same frame — CommitBandImpl).</summary>
    internal void BandCleared(int slot, int count)
    {
        if (Bands[slot] is not { } band) return;
        Bands[slot] = null;
        Trace(ItemDisclosureDiagnosticKind.Cleared, band, count);
    }

    /// <summary>The view unmounted: every band lands (a pending collapse commits, so the model ends where it was asked to).</summary>
    internal void ResetBands()
    {
        for (int i = 0; i < Bands.Length; i++)
        {
            if (Bands[i] is not { } band) continue;
            Bands[i] = null;
            if (band.Direction == ItemDisclosureDirection.Collapse && band.Phase != ItemRevealPhase.Committed) band.CollapseCommit?.Invoke();
            band.Settled?.Invoke();
        }
    }

    /// <summary>True when a COMMITTED collapse band's rows have left the model. With a resolver: it returned null (its
    /// contract: null, never an empty range, once the rows are gone) AND the model moved — the count changed, or the source
    /// version advanced past the commit (a commit that inserts rows elsewhere lands at an unchanged count). Without one: the
    /// count dropped by the band, or the source advanced at a changed count.</summary>
    internal static bool BandGone(ItemRevealBand band, int count, int sourceVer, Func<string, ItemDisclosureRange?>? resolve)
    {
        bool advanced = band.SourceVersionAtCommit != int.MinValue && sourceVer != band.SourceVersionAtCommit;
        return resolve is not null
            ? resolve(band.Range.Key) is null && (count != band.CountAtCommit || advanced)
            : count <= band.CountAtCommit - band.Range.Count || (advanced && count != band.CountAtCommit);
    }

    /// <summary>The bands' STRUCTURAL edits, applied to a splicing layout in the render that first observes the new count —
    /// an expand's insertion, a committed collapse's removal — so every surviving row keeps its measured extent.</summary>
    internal void SpliceDisclosures(ISplicingVirtualLayout layout, int count)
    {
        int have = layout.ItemCount;
        if (have < 0 || have == count) return;
        int diff = count - have;
        for (int i = 0; i < Bands.Length; i++)
        {
            if (Bands[i] is not { Spliced: false } b) continue;
            if (b.Direction == ItemDisclosureDirection.Expand && b.Phase != ItemRevealPhase.Committed && diff == b.Range.Count)
            {
                layout.Splice(b.Range.FirstIndex, 0, b.Range.Count);
                b.Spliced = true;
                return;
            }
            if (b.Phase == ItemRevealPhase.Committed && diff == -b.Range.Count)
            {
                layout.Splice(b.Range.FirstIndex, b.Range.Count, 0);
                b.Spliced = true;
                return;
            }
        }
    }

    private void Trace(ItemDisclosureDiagnosticKind kind, ItemRevealBand band, int itemCount)
        => DisclosureDiagnostic?.Invoke(new ItemDisclosureDiagnostic(kind, band.OperationId, band.Range, band.Direction, itemCount));
}

/// <summary>A stable contiguous logical range over an ItemsView's expanded item model.</summary>
public readonly record struct ItemDisclosureRange(string Key, int FirstIndex, int Count);

public enum ItemDisclosureDirection : byte { Expand, Collapse }

public enum ItemDisclosureDiagnosticKind : byte { Queued, Reversed, Armed, Committing, Settled, Cleared, FailedToArm }

public readonly record struct ItemDisclosureDiagnostic(ItemDisclosureDiagnosticKind Kind, long OperationId,
    ItemDisclosureRange Range, ItemDisclosureDirection Direction, int ItemCount);

internal enum ItemRevealPhase : byte { Pending, Running, Committed }

/// <summary>One disclosure band the controller tracks (slot = the engine RevealBands slot on the view's viewport).</summary>
internal sealed class ItemRevealBand
{
    public ItemDisclosureRange Range;
    public ItemDisclosureDirection Direction;
    public Action? CollapseCommit;
    public Action? Settled;
    public ItemRevealPhase Phase;
    public long OperationId;
    public int CountAtCommit = -1;
    /// <summary>The owner's source version when the collapse committed (int.MinValue = none); its advance is the clear signal.</summary>
    public int SourceVersionAtCommit = int.MinValue;
    /// <summary>The engine band already stopped presenting (RetireBandImpl) — set once by the render that saw the rows go.</summary>
    public bool Retired;
    public bool Spliced;
}

/// <summary>Per-item visual state handed to a custom <see cref="ItemContainerFactory"/> (the L4 skin seam).</summary>
public readonly record struct ItemChromeState(
    bool IsSelected, bool IsEnabled, bool ShowCheckbox, bool IsChecked, bool IsCurrent);

/// <summary>
/// Custom item-container factory — the E11-L4 SKIN seam: the List/Grid presets + TreeView supply their WinUI item
/// chrome (ListViewItemPresenter / GridView dual-border / TreeViewItem row) around the engine's ONE selection + keyboard
/// substrate. The returned BoxEl must wire <paramref name="onInteraction"/> (press/Enter/Space → the selector) and
/// <paramref name="onFocusChanged"/> (keyboard-current tracking), and should be <c>Focusable</c> so the engine focus
/// ring lands on items. Null ⇒ the default WinUI <see cref="ItemContainer"/> chrome.
/// </summary>
public delegate BoxEl ItemContainerFactory(
    int index, Element content, ItemChromeState state,
    Action<ItemContainerTrigger, KeyModifiers> onInteraction, Action<bool> onFocusChanged);

/// <summary>
/// THE premiere collection control (a deliberate, documented SUPERSET of WinUI <c>ItemsView</c>,
/// controls\dev\ItemsView) — E11-L3: the L2 repeater substrate + <see cref="SelectionModel"/> + the
/// <see cref="SelectorVisual"/> chrome presets + keyboard navigation/typeahead + StartBringItemIntoView + BUILT-IN
/// drag-reorder, composed. <see cref="List(System.Collections.Generic.IReadOnlyList{string}, Signal{int}, System.Action{int})"/>
/// and <see cref="Grid(System.Collections.Generic.IReadOnlyList{string}, int, float)"/> are the built-in presets (the
/// former ListView/GridView controls, folded onto ItemsView); the goal is no WinUI-style capability cliffs — every
/// layout × every selection mode × every selector × reorder works in any combination.
///
/// Three pluggable axes, each available with every other (the superset over WinUI's fixed ListView/GridView pairings):
/// • LAYOUT preset — any <see cref="RepeatLayout"/>: Stack, Grid, HorizontalStrip, LinedFlow (the WinUI photo-wall),
///   Measured, SpanGrid or a custom seam layout, over ONE virtualized viewport (<see cref="VirtualListEl"/>).
/// • SELECTION mode — None/Single/Multiple/Extended (<see cref="SelectionModel"/>, range-based: decoupled from realization).
/// • SELECTOR VISUAL — <see cref="Selector"/>: AccentPill (the WinUI ListView accent bar), Check (GridView corner check),
///   FullRow, Border (the default <see cref="ItemContainer"/>), None, or a custom <see cref="ContainerFactory"/> hook.
/// Every item template is wrapped in the chosen selector chrome (selection visuals, pointer states, multi-select
/// checkbox). Reorder (the WinUI live "siblings part to make room") rides the ONE substrate via
/// <see cref="ItemDisplacement"/> + <see cref="DisplacementVersion"/> — a capability WinUI's own ItemsView lacks.
///
/// Behavior contract (verified against the WinUI sources):
/// • SelectionMode None/Single/Multiple/Extended (ItemsView.idl:6-12; default Single, ItemsView.h s_defaultSelectionMode)
///   with the selector semantics in SelectionModel.OnInteractedAction/OnFocusedAction (Single/Multiple/ExtendedSelector.cpp).
/// • ItemInvoked gating (ItemsView.cpp:404-432 CanRaiseItemInvoked): requires IsItemInvokedEnabled; with
///   SelectionMode None, DoubleTap never invokes; with a selection mode active, Tap and Space select WITHOUT invoking
///   (Enter and DoubleTap invoke).
/// • Ctrl+A selects all in Multiple/Extended only (ItemsViewInteractions.cpp:35-50).
/// • Arrows move the current item per the layout's index orientation (ItemsViewInteractions.cpp:923-1102): a vertical
///   stack maps Up/Down to ±1 (Left/Right no-op), a grid maps Left/Right ±1 and Up/Down ±columns, custom layouts get
///   geometric nearest-in-direction. Every walk skips disabled items (the SharedHelpers::IsFocusableElement gate,
///   cpp:203/:321). Home/End bring item 0 / count−1 into view edge-aligned, then focus the first/last FOCUSABLE
///   element (cpp:990-1044); PageUp/Down run the railed three-phase page navigation (cpp:1103-1242). Keyboard moves
///   run the selector's OnFocusedAction and focus the realized container (engine focus ring).
/// • TabNavigation="Once" (ItemsView.xaml:7): ONE roving tab stop — the keyboard-current container; tab-in with no
///   current lands on the selected item (Single mode) else the first focusable item (the GettingFocus redirect,
///   ItemsViewInteractions.cpp:645-721).
/// • Typeahead: printable chars accumulate (1s reset) and jump to the first prefix-matching item, wrapping: a new search
///   starts after the current item (repeated first letters cycle), an extended prefix starts AT it (the item that matched
///   "ca" stays current on "cat"), and with no current item the scan starts at item 0 (the Win32 list typeahead shape;
///   the plan's L3 requirement).
/// • Selection is DECOUPLED from realization: SelectAll over 50k items stores one range; only the realized window
///   re-skins (this component subscribes to <c>SelectionModel.Version</c>).
/// </summary>
public sealed class ItemsView : Component, IPropsHost
{
    private const float TypeaheadResetMs = 1000f;
    private const int GeometricScan = 512;   // bounded candidate scan for custom-layout arrow nav
    // Reorder/placement displacement motion (WinUI's MoveItemsForLiveReorder "siblings part to make room"). The timing
    // is deliberately NOT a literal here: the control names the MOTION — MotionTok.ItemPlacement — and AnimEngine.SeedValue
    // resolves its dynamics + reduced-motion policy centrally, so a token retune and reduced motion (SnapEnd ⇒ the
    // displacement lands instantly instead of gliding) apply engine-wide without touching this control.
    // (Superseded a local Motion.ControlNormal/Easing.FluentDecelerate pair.)
    private static MotionTokenDef DisplacementMotion => MotionTok.ItemPlacement;
    private const float DisplacementEpsilon = 0.5f;   // sub-pixel: don't re-seed a track that is already at target

    /// <summary>The ambient BOUND-SLOT channel (E2): a slot root provides its own <see cref="RowScope"/> here —
    /// <c>Ctx.Provide&lt;RowScope?&gt;(ItemsView.SlotRow, scope.Row, content)</c> — so content INSIDE the slot learns it is
    /// slot-hosted without any template-signature change. A slot root owns invoke and focus (the roving tab stop,
    /// press/Enter/Space → <see cref="RowScope.OnInteraction"/>), and ONE RELEASE resolves ONE gesture owner
    /// (<c>docs/design/subsystems/input-a11y.md</c> "ONE RELEASE, ONE OWNER"), so hosted content must render click-less
    /// and focus-less; it reads the slot's <see cref="RowScope.IsFocused"/> (E1) for its focus-within chrome instead.
    /// Null (the default) ⇒ not inside a slot: the content owns its own click and focus.
    /// <para><c>PagedShelf</c> provides it on every card slot; a custom slot root over <see cref="CreateBound{T}"/>
    /// provides it itself. Provide it on the once-per-slot ROOT: the scope is the slot's for its whole life (a recycle
    /// writes its index signal, never the scope), so the provider boxes it once and never re-notifies — focus, selection
    /// and the item reach consumers through the scope's own signals. WinUI keeps the same split: an
    /// <c>ItemContainer</c> is the one invoke/select owner around a passive template
    /// (<c>ItemContainer.cpp:571-578</c> CanRaiseItemInvoked); Slint's <c>StandardListViewBase</c> owns current/focus and
    /// passes <c>is-selected</c>/<c>has-focus</c> into the passive <c>ListItem</c>
    /// (<c>internal/compiler/widgets/common/listview.slint:134-158</c>).</para></summary>
    public static readonly Context<RowScope?> SlotRow = new(null);

    /// <summary>Default list slot stride: ListViewItemMinHeight 40 + the 2+2 backplate margins {4,2,4,2}; cp1.a pins 8×44.
    /// (The default main-axis extent for <see cref="List(int, Func{int, Element}, ItemsSelectionMode, SelectionModel, Action{int}, Action{int}, Action{int}, bool, Action{int, int}, Func{int, string}, Func{int, bool}, ItemsViewController, Func{int, string}, float, float, float, float)"/>;
    /// the uniform virtualization stride for the List preset.)</summary>
    public const float ListItemExtent = 44f;

    // ── legacy simple surface (kept source-compatible: ItemsViewPage / MiscPages.cs uses Create(items, columns)) ──
    public IReadOnlyList<string> Items = [];
    public int Columns = 4;

    // ── full surface ──
    /// <summary>Item count when an <see cref="ItemTemplate"/> drives content (−1 ⇒ <see cref="Items"/>.Count).</summary>
    public int ItemCount = -1;
    public IReadSignal<int>? ItemCountSignal;
    /// <summary>The item CONTENT template (wrapped in an <see cref="ItemContainer"/> per item).</summary>
    public Func<int, Element>? ItemTemplate;
    /// <summary>The SIGNALS-FIRST bound row template (<see cref="CreateBound"/>): the row is built ONCE per slot from a
    /// <see cref="RowScope"/> of per-row read-signals, then recycled by a signal write (no rebuild, no remount, so a
    /// row containing a Component/Marquee/bound leaf never replays its Enter transition). Mutually exclusive with
    /// <see cref="ItemTemplate"/>/<see cref="ContainerFactory"/>; gated by <see cref="BoundMode"/>.</summary>
    public Func<RowScope, Element>? RowTemplate;

    // EP6: the live bound-list props (BoundListProps<TRow> via Embed.Comp(props, factory)); null for a propless mount. The latest
    // props object always supplies the template for NEW slots; the stamp rides a signal so only a stamp change re-renders.
    private IBoundListProps? _boundProps;
    private Signal<int>? _boundStamp;
    // The live layout's revision: bumped by ApplyProps when a later render asked for a different responsive cell floor (the only
    // layout change a mounted list re-fits in place; see IBoundListProps.LiveLayout). Render subscribes it.
    private Signal<int>? _layoutRev;
    private Func<RowScope, Element>? _buildBoundRow;

    /// <summary>The re-pushed props seam (<see cref="IPropsHost"/>): a <see cref="BoundListProps{TRow}"/> delivers the row
    /// template (latest write wins, no re-render) and the template stamp (equality-gated signal: a change re-renders this view
    /// once so the VirtualListEl carries the new stamp and the reconciler rebuilds every slot).</summary>
    void IPropsHost.ApplyProps(object props)
    {
        if (props is not IBoundListProps p) return;
        _boundProps = p;
        if (_boundStamp is null) _boundStamp = new Signal<int>(p.TemplateStamp);
        else _boundStamp.SetIfChanged(p.TemplateStamp);
        _layoutRev ??= new Signal<int>(0);
        if (p.LiveLayout is { } live && HasExplicitLayout && !RepeatLayout.SameGeometry(in live, in Layout)
            && RepeatLayout.IsCellFloorRefit(in Layout, in live))
        {
            Layout = live;
            _layoutRev.Value = _layoutRev.Peek() + 1;
        }
    }

    private Element BuildBoundRow(RowScope scope) => _boundProps!.Build(scope);
    /// <summary>True ⇒ the bound realize path (<see cref="RowTemplate"/> + <see cref="VirtualListEl.RowBind"/>): rows are
    /// persistent slots; selection/current/now-playing re-skin in place via per-row binds, never a list re-render.</summary>
    public bool BoundMode;
    /// <summary>Typeahead text per item (defaults to <see cref="Items"/> when it backs the view).</summary>
    public Func<int, string>? ItemText;
    /// <summary>Per-item enabled gate (disabled items dim to 0.3 and don't interact).</summary>
    public Func<int, bool>? IsItemEnabled;
    /// <summary>Per-item SELECTABLE gate (null ⇒ every item). A non-selectable item still takes focus and invokes, but
    /// interaction never runs the selector on it and Ctrl+A skips it (hero / header prefix rows of a mixed list).</summary>
    public Func<int, bool>? IsItemSelectable;
    /// <summary>See <see cref="ListOptions.OnEdgeNavigate"/>.</summary>
    public Action<int>? OnEdgeNavigate;
    /// <summary>L4 skin seam: replaces the default <see cref="ItemContainer"/> chrome (the List/Grid presets + TreeView).</summary>
    // Per-item chrome SKIN goes through the ContainerFactory/SelectorVisual seam; per-item VARIATION goes through the
    // PartDelta value seam (fill/fg/opacity/corner/padding/glyph as values, applied during construction — shape-stable,
    // 0-alloc, CI-enforced; docs/guide/control-fidelity.md §6).
    public ItemContainerFactory? ContainerFactory;
    /// <summary>Per-item VARIATION (fill/foreground/opacity/corner/padding/glyph as VALUES) baked into the chrome
    /// during construction — the legal per-item-customization seam (supersedes per-item TemplateParts in recycled
    /// scroll paths). Resolved ONCE per realized item and passed by value into every selector builder / ItemContainer.
    /// Must be a pure-value Func (no new/box/LINQ per call) — CI-enforced (control-fidelity §6).</summary>
    public Func<int, ItemChromeState, PartDelta>? PartDelta;
    /// <summary>The built-in selector-VISUAL preset (the user-pickable item chrome). Default <see cref="SelectorVisual.Border"/>
    /// = the existing <see cref="ItemContainer"/> chrome (current behavior). When <see cref="ContainerFactory"/> is set it
    /// wins (a custom skin overrides the preset); otherwise this picks one of the <see cref="SelectorVisuals"/> builders —
    /// AccentPill (ListView accent bar), Check (GridView corner check), FullRow, None — so any selector works with any
    /// layout × any selection mode (no WinUI capability cliffs). The List preset uses AccentPill, the Grid preset uses Check.</summary>
    public SelectorVisual Selector = SelectorVisual.Border;
    /// <summary>Stable per-item keys for the keyed diff (reorder projections need item-identity keys).</summary>
    public Func<int, string>? KeyOf;
    public RepeatLayout Layout;
    public bool HasExplicitLayout;
    public ItemsSelectionMode SelectionMode = ItemsSelectionMode.Single;   // ItemsView.h s_defaultSelectionMode
    /// <summary>External selection model (shared/multi-view); null ⇒ the component owns one.</summary>
    public SelectionModel? Selection;
    public bool IsItemInvokedEnabled;                                      // idl:41-42, default false
    public Action<int>? ItemInvoked;
    /// <summary><see cref="ListOptions.InvokeOnTap"/>: with a selection mode active, a Tap selects AND invokes (a DoubleTap then never invokes again).</summary>
    public bool InvokeOnTap;
    public Action? SelectionChanged;
    public ItemsViewController? Controller;
    /// <summary>The ONE app-facing handle over this view's live scroll viewport (scroll rework §9) — forwarded straight
    /// onto the built <see cref="VirtualListEl.Handle"/>; the host binds/unbinds it with the viewport node.</summary>
    public ScrollHandle? Handle;
    /// <summary>WinUI <c>ItemTransitionProvider</c> (ItemsView.idl:45, template-bound onto the inner repeater,
    /// ItemsView.xaml:30): the collection transition stamped onto each realized container root — Adds/Removes
    /// fade, Moves FLIP, 167ms decelerate (<see cref="ItemCollectionTransition"/>).</summary>
    public ItemCollectionTransition? Transition;

    // ── drag-reorder displacement channel (the WinUI "siblings part to make room" over the positional recycler) ──
    /// <summary>Resting-index → target displacement in DIP at the current dwell-committed reorder target. The owning
    /// reorder substrate (the ListView/GridView/TreeView preset, via ReorderList.OffsetFor / OffsetFor2D over RESTING
    /// indices) supplies it; returns (0,0) for the dragged item and every non-displaced item. ItemsView seeds each
    /// realized row's AnimEngine TranslateX/Y track from this so displaced siblings glide aside (WinUI
    /// MoveItemsForLiveReorder). The seed is EDGE-triggered on <see cref="DisplacementVersion"/> (there is no
    /// per-realize hook), so a row recycled into the window mid-gesture carries its slot's translate until the next bump.</summary>
    public Func<int, (float dx, float dy)>? ItemDisplacement;
    /// <summary>Bumped by the owner on every drag-delta / dwell-commit; ItemsView subscribes (its <c>.Value</c>) so the
    /// frozen-ComponentEl boundary (Reconciler.cs:220-221 — a parent bump alone never re-renders this autonomous
    /// component) is crossed and the displacement edge-trigger re-seeds. This is the WinUI on-timer reorder cadence, NOT
    /// per frame.</summary>
    public IReadSignal<int>? DisplacementVersion;
    /// <summary>OPTIONAL redundant hint: the resting index currently pointer-dragged. The displacement seed already
    /// skips the dragged node UNCONDITIONALLY via its <see cref="NodeFlags.DragGhost"/> scene flag (its translate is
    /// owned by the DragController and must never be animated), so this is needed only by callers whose drag does not
    /// flow through that flag. NOTE: returning (0,0) from <see cref="ItemDisplacement"/> for the dragged item does NOT
    /// by itself make the seed a no-op — the seed animates the row's LIVE translate back to that 0, which is exactly
    /// the ownership conflict the DragGhost-flag skip prevents.</summary>
    public IReadSignal<int>? DraggedSlot;
    /// <summary>OPTIONAL FLIP start override for the displacement seed: when non-null for a resting index, that row's
    /// translate animation starts from THIS value instead of its live translate — the "first" of first-invert-play, so a
    /// data reorder can glide surviving rows old-position → new-position in the SAME bump that lands the new order
    /// (return the old-minus-new residual; the target stays <see cref="ItemDisplacement"/>, normally (0,0)). Null (the
    /// delegate or its per-item result) ⇒ the live translate — the velocity-continuous drag-reorder retarget.</summary>
    public Func<int, (float dx, float dy)?>? ItemFlipFrom;
    /// <summary>OPTIONAL per-row opacity seed consumed by the SAME displacement bump: non-null ⇒ animate the row's
    /// Opacity from the value to 1 after the per-row delay (an added-row ease-in with a stagger, without a slot remount —
    /// bound slots recycle, so mount-keyed Enter can't express this). The delay also staggers the row's translate seed.</summary>
    public Func<int, (float from, float delayMs)?>? ItemFadeFrom;
    /// <summary>OPTIONAL delay of a row's translate seed when it has no <see cref="ItemFadeFrom"/> seed (<see cref="EntranceOptions.ItemDelayMs"/>).</summary>
    public Func<int, float>? ItemDelayMs;
    /// <summary>Optional bound-slot removal choreography, invoked through <see cref="ItemsViewController"/>.</summary>
    public RemovalOptions? Removal;
    /// <summary>Remote membership observer (<see cref="ListOptions.Membership"/>), run at structural priority once per list.</summary>
    public MembershipOptions? Membership;
    public DisclosureOptions? Disclosure;
    /// <summary>Declarative insertion destination (<see cref="InsertionOptions"/>): the view mounts its own drop
    /// target and owns ALL insertion geometry — slot, exact live gap with virtual-removal accounting, the 2px accent
    /// line + terminal dot, the in-gap preview, the source-row hide and the commit/teardown lifecycle.</summary>
    public InsertionOptions? Insertion;

    /// <summary>Flex participation of the view (host box + viewport). 1 (default) = FILL the parent-given size — the
    /// hard-viewport path every big list wants (a Grow viewport never measures its content extent, so 10k rows stay
    /// windowed). 0 = NATURAL size: an unconstrained ItemsView measures to its layout's ContentExtent — WinUI's
    /// unconstrained ScrollView-over-ItemsRepeater shape (ItemsView.xaml template) — the gallery card shape.</summary>
    public float Grow = 1f;

    /// <summary>Scroll-edge cues for the virtualized viewport (controls.md §8.3) — the analytic edge feather at an
    /// overflowing edge so a long list reads as scrollable. <see cref="ScrollEdgeCues.Auto"/> (default) → the app
    /// default (ON, fade-only); <see cref="ScrollEdgeCues.None"/> opts out. Forwarded onto the built VirtualListEl.</summary>
    public ScrollEdgeCues EdgeCues = ScrollEdgeCues.Auto;
    /// <summary>Feather the overflowing edges even where <see cref="EdgeCues"/> is <see cref="ScrollEdgeCues.None"/> (or
    /// the app default is off): the same analytic edge feather a Fade edge cue resolves to (gpu-renderer.md §13.1e).
    /// Forwarded onto the built VirtualListEl. Default false.</summary>
    public bool AutoEdgeFade;
    /// <summary>Feather WIDTH in DIP for <see cref="AutoEdgeFade"/>; 0 (default) = the engine's standard band. Forwarded
    /// onto the built VirtualListEl — see <c>ScrollEl.AutoEdgeFadeBand</c>.</summary>
    public float AutoEdgeFadeBand;
    /// <summary>Never draw the conscious scrollbar for the virtualized viewport (a paged surface navigates by its
    /// pager, not a draggable bar). Forwarded onto the built VirtualListEl. Default false.</summary>
    public bool SuppressScrollBar;
    /// <summary>Scroll-position restoration key (see <see cref="VirtualListEl.ScrollKey"/>): a stable per-content identity
    /// so a revisit lands at the saved row on the first realized window. Forwarded onto the built VirtualListEl.</summary>
    public string? ScrollKey;
    /// <summary>Viewport-space top clip applied as one shared band to recyclable items after
    /// <see cref="PersistentPrefixCount"/>. NaN disables it.</summary>
    public float ItemClipTopInset = float.NaN;
    /// <summary>The live <see cref="ItemClipTopInset"/> (<see cref="ScrollOptions.ItemClipTopInsetSource"/>): read on every render when set.</summary>
    public IReadSignal<float>? ItemClipTopInsetSource;
    /// <summary>Top alpha-feather for the recyclable item band. Zero disables it.</summary>
    public float ItemClipTopFadeBand;
    /// <summary>How far the viewport reaches past the list's leading cross edge (<see cref="ScrollOptions.LeadingBleed"/>). Zero: none.</summary>
    public float LeadingBleed;
    /// <summary>Viewport-hydration hook forwarded onto the built VirtualListEl (see <c>VirtualListEl.OnVisibleRange</c>):
    /// the realized window moved → (first, last) exclusive. Fires only on a window CHANGE (never on a steady
    /// transform-only scroll frame) and reports the realized window INCLUDING the overscan halo, not the strictly-visible
    /// rows. Forwarded on BOTH virtual paths (RowBind and RenderItem).</summary>
    public Action<int, int>? OnVisibleRange;
    /// <summary>Declarative scroll-snap points forwarded onto the built VirtualListEl (see <c>ScrollEl.Snap</c>). Frozen at
    /// mount like every other unpacked option — a width-reactive interval must be written through
    /// <see cref="ItemsViewController.Viewport"/> instead. Null ⇒ the reconciler never touches the snap fields.</summary>
    public FluentGpu.Scene.SnapSpec? Snap;

    // ── research adjustment #16 — virtualization knobs (forwarded to the built VirtualListEl / applied per-container) ──
    /// <summary>Recycle-pool discriminator (bound path): heterogeneous rows only rebind within their content-type pool.</summary>
    public Func<int, int>? ContentType;
    /// <summary>Bound-path leading items kept mounted for native sticky/scroll-linked composition.</summary>
    public int PersistentPrefixCount;
    /// <summary>Realize and measure every item (forwarded to <see cref="VirtualListEl.MeasureAll"/>).</summary>
    public bool MeasureAll;
    /// <summary>Per-item paint isolation: wrap each realized item container as a layout/paint boundary (IsolateLayout + clip).</summary>
    public bool RepaintBoundary;
    // ── research adjustment #5 — keep-alive-but-hidden slot (bound path) ──
    /// <summary>Keep-alive predicate (bound path): an item whose slot must park hidden instead of index-rebinding off-window.</summary>
    public Func<int, bool>? KeepAlive;

    /// <summary>Legacy demo factory (compat): a single-selectable grid of labeled tiles, now riding the full
    /// L0–L3 substrate (virtualized grid + ItemContainer chrome + keyboard nav). Natural-sized (Grow 0): the demo
    /// grid sits in an auto-height gallery card, so the view measures to its grid's ContentExtent.</summary>
    public static Element Create(IReadOnlyList<string> items, int columns = 4)
        => Embed.Comp(() => new ItemsView { Items = items, Columns = columns, Grow = 0f });

    /// <summary>The canonical WinUI-shaped factory: templated items over any <see cref="RepeatLayout"/>. The ~20 former
    /// named arguments collapse into <paramref name="options"/> (a <see cref="ListOptions"/> record + the grouped
    /// <see cref="ScrollOptions"/>/<see cref="ReorderOptions"/> sub-records); the options are UNPACKED to the component's
    /// fields at factory time — the recycling hot path never reads the record.</summary>
    public static Element Create(int itemCount, Func<int, Element> itemTemplate, RepeatLayout layout,
                                 ListOptions? options = null)
    {
        var o = options ?? ListOptions.Default;
        return Embed.Comp(() => new ItemsView
        {
            ItemCount = itemCount,
            ItemTemplate = itemTemplate,
            Layout = layout,
            HasExplicitLayout = true,
            SelectionMode = o.SelectionMode,
            Selection = o.Selection,
            IsItemInvokedEnabled = o.IsItemInvokedEnabled,
            ItemInvoked = o.OnInvoked,
            InvokeOnTap = o.InvokeOnTap,
            SelectionChanged = o.OnChange,
            ItemText = o.ItemText,
            IsItemEnabled = o.IsItemEnabled,
            IsItemSelectable = o.IsItemSelectable,
            OnEdgeNavigate = o.OnEdgeNavigate,
            Controller = o.Controller,
            Handle = o.Scroll?.Handle,
            ContainerFactory = o.ContainerFactory,
            KeyOf = o.KeyOf,
            Grow = o.Grow,
            SuppressScrollBar = o.Scroll?.SuppressScrollBar ?? false,
            ScrollKey = o.Scroll?.ScrollKey,
            ItemClipTopInset = o.Scroll?.ItemClipTopInset ?? float.NaN,
            ItemClipTopInsetSource = o.Scroll?.ItemClipTopInsetSource,
            ItemClipTopFadeBand = o.Scroll?.ItemClipTopFadeBand ?? 0f,
            LeadingBleed = o.Scroll?.LeadingBleed ?? 0f,
            EdgeCues = o.Scroll?.EdgeCues ?? ScrollEdgeCues.Auto,
            AutoEdgeFade = o.Scroll?.AutoEdgeFade ?? false,
            AutoEdgeFadeBand = o.Scroll?.AutoEdgeFadeBand ?? 0f,
            OnVisibleRange = o.OnVisibleRange,
            Snap = o.Scroll?.Snap,
            Transition = o.Transition,
            Selector = o.Selector,
            ItemDisplacement = o.Reorder?.ItemDisplacement,
            DisplacementVersion = o.Reorder?.DisplacementVersion,
            DraggedSlot = o.Reorder?.DraggedSlot,
            PartDelta = o.PartDelta,
            ContentType = o.ContentType,
            PersistentPrefixCount = o.PersistentPrefixCount,
            MeasureAll = o.MeasureAll,
            RepaintBoundary = o.RepaintBoundary,
            ItemCountSignal = o.CountSignal,
            Removal = o.Removal,
            Membership = o.Membership,
            Disclosure = o.Disclosure,
            Insertion = o.Insertion,
        });
    }

    /// <summary>The SIGNALS-FIRST bound factory: the same WinUI ItemsView substrate (selection model, keyboard nav,
    /// typeahead, invoke, controller, reorder) but rows are PERSISTENT bound slots instead of a rebuilt-per-index
    /// template. <paramref name="rowTemplate"/> is invoked ONCE per visible slot with a <see cref="RowScope"/> (the
    /// index SIGNAL + reactive IsSelected/IsCurrent/IsEnabled predicates + the interaction/focus callbacks) and must
    /// return the COMPLETE slot root — express everything that varies by index as a bind that reads the scope, and wrap
    /// content in <see cref="SelectorVisualsBound"/> chrome (or a custom skin). Scrolling/selection/now-playing then
    /// re-skin in place via signal writes — no list re-render, no row rebuild, no Enter-transition replay. Requires a
    /// VIRTUAL layout (Stack/Grid/Custom); the small-collection Wrap/Inline fallback has no bound path.</summary>
    public static Element CreateBound(int itemCount, Func<RowScope, Element> rowTemplate, RepeatLayout layout,
                                      ListOptions? options = null)
    {
        var o = options ?? ListOptions.Default;
        return Embed.Comp(() => NewBoundView(itemCount, rowTemplate, layout, o));
    }

    /// <summary>The bound ItemsView both <c>CreateBound</c> families mount. <paramref name="rowTemplate"/> is null on the typed
    /// (props) path, where <see cref="BoundListProps{TRow}"/> supplies the template.</summary>
    private static ItemsView NewBoundView(int itemCount, Func<RowScope, Element>? rowTemplate, RepeatLayout layout, ListOptions o)
    {
        return new ItemsView
        {
            ItemCount = itemCount,
            ItemCountSignal = o.CountSignal,
            RowTemplate = rowTemplate,
            BoundMode = true,
            Layout = layout,
            HasExplicitLayout = true,
            SelectionMode = o.SelectionMode,
            Selection = o.Selection,
            IsItemInvokedEnabled = o.IsItemInvokedEnabled,
            ItemInvoked = o.OnInvoked,
            InvokeOnTap = o.InvokeOnTap,
            SelectionChanged = o.OnChange,
            ItemText = o.ItemText,
            IsItemEnabled = o.IsItemEnabled,
            IsItemSelectable = o.IsItemSelectable,
            OnEdgeNavigate = o.OnEdgeNavigate,
            Controller = o.Controller,
            Handle = o.Scroll?.Handle,
            Grow = o.Grow,
            SuppressScrollBar = o.Scroll?.SuppressScrollBar ?? false,
            ScrollKey = o.Scroll?.ScrollKey,
            ItemClipTopInset = o.Scroll?.ItemClipTopInset ?? float.NaN,
            ItemClipTopInsetSource = o.Scroll?.ItemClipTopInsetSource,
            ItemClipTopFadeBand = o.Scroll?.ItemClipTopFadeBand ?? 0f,
            LeadingBleed = o.Scroll?.LeadingBleed ?? 0f,
            EdgeCues = o.Scroll?.EdgeCues ?? ScrollEdgeCues.Auto,
            AutoEdgeFade = o.Scroll?.AutoEdgeFade ?? false,
            AutoEdgeFadeBand = o.Scroll?.AutoEdgeFadeBand ?? 0f,
            OnVisibleRange = o.OnVisibleRange,
            Snap = o.Scroll?.Snap,
            ItemDisplacement = o.Reorder?.ItemDisplacement,
            DisplacementVersion = o.Reorder?.DisplacementVersion,
            DraggedSlot = o.Reorder?.DraggedSlot,
            ItemFlipFrom = o.Entrance?.ItemFlipFrom,
            ItemFadeFrom = o.Entrance?.ItemFadeFrom,
            ItemDelayMs = o.Entrance?.ItemDelayMs,
            Removal = o.Removal,
            Membership = o.Membership,
            Disclosure = o.Disclosure,
            Insertion = o.Insertion,
            ContentType = o.ContentType,
            PersistentPrefixCount = o.PersistentPrefixCount,
            MeasureAll = o.MeasureAll,
            RepaintBoundary = o.RepaintBoundary,
            KeepAlive = o.KeepAlive,
        };
    }

    /// <summary>The typed bound factory. The collection snapshot and recycled slot index are resolved together through
    /// <paramref name="items"/>, so every row property can read <see cref="BoundItemScope{T}.Item"/> without capturing
    /// a mount-time list instance. The row template still runs once per slot; source changes re-run only computations
    /// that read the item signal. Typed callbacks resolve the current item at invocation time.</summary>
    public static Element CreateBound<T>(BoundItemsSource<T> items, Func<BoundItemScope<T>, Element> rowTemplate,
                                         RepeatLayout layout, ListOptions<T>? options = null)
    {
        ArgumentNullException.ThrowIfNull(rowTemplate);
        return CreateBound(items, (BoundItemScope<T> row, in RowStyleContext _) => rowTemplate(row), layout, options);
    }

    /// <summary>The typed bound factory with a <see cref="BoundRowTemplate{TRow}"/> (EP6) - the same list as
    /// <see cref="CreateBound{T}(BoundItemsSource{T}, Func{BoundItemScope{T}, Element}, RepeatLayout, ListOptions{T}?)"/>, delivered
    /// through the props channel (<see cref="BoundListProps{TRow}"/>). <paramref name="rowTemplate"/> still runs once per slot and
    /// additionally receives a <see cref="RowStyleContext"/> (<paramref name="metrics"/> + the theme's app roles).
    /// <paramref name="templateStamp"/> is the template generation: when a later render of this call passes a DIFFERENT value, every
    /// slot of the list (realized, Spare pool, content-type pools, keep-alive bucket) is rebuilt from the then-current template
    /// with the same index signals and the measured extents are reset, in one reconcile (inside the host's <c>SnapScope</c> when a
    /// transaction has one open). The same stamp never rebuilds: pass a value that changes exactly when the row shape the template
    /// builds changes (a theme/option template epoch), not a counter that moves on every render.</summary>
    public static Element CreateBound<T>(BoundItemsSource<T> items, BoundRowTemplate<T> rowTemplate,
                                         RepeatLayout layout, ListOptions<T>? options = null,
                                         int templateStamp = 0, object? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(rowTemplate);
        var o = options ?? new ListOptions<T>();

        // Typed callbacks WIN over the untyped ones (both resolve the current item at invocation time — no capture).
        Action<int, T>? typedInvoke = o.OnInvokedTyped;
        Action<int>? untypedInvoke = o.OnInvoked;
        Action<int>? invoke = typedInvoke is not null
            ? i => { if (items.TryPeek(i, out var item)) typedInvoke(i, item); }
            : untypedInvoke;

        Func<int, T, string>? typedText = o.ItemTextTyped;
        Func<int, string>? text = typedText is not null
            ? i => items.TryPeek(i, out var item) ? typedText(i, item) : string.Empty
            : o.ItemText;

        Func<int, T, bool>? typedEnabled = o.IsItemEnabledTyped;
        Func<int, bool>? enabled = typedEnabled is not null
            ? i => items.TryPeek(i, out var item) && typedEnabled(i, item)
            : o.IsItemEnabled;

        // Rebuild a base ListOptions with the bridged callbacks + the typed source's reactive count.
        var baseOptions = new ListOptions
        {
            SelectionMode = o.SelectionMode,
            Selection = o.Selection,
            IsItemInvokedEnabled = o.IsItemInvokedEnabled,
            OnInvoked = invoke,
            InvokeOnTap = o.InvokeOnTap,
            OnChange = o.OnChange,
            ItemText = text,
            IsItemEnabled = enabled,
            IsItemSelectable = o.IsItemSelectable,
            OnEdgeNavigate = o.OnEdgeNavigate,
            Controller = o.Controller,
            Grow = o.Grow,
            Selector = o.Selector,
            ContainerFactory = o.ContainerFactory,
            KeyOf = o.KeyOf,
            Transition = o.Transition,
            PartDelta = o.PartDelta,
            CountSignal = items.Count,
            Scroll = o.Scroll,
            Reorder = o.Reorder,
            Insertion = o.Insertion,
            Entrance = o.Entrance,
            Removal = o.Removal,
            Membership = o.Membership,
            Disclosure = o.Disclosure,
            ContentType = o.ContentType,
            PersistentPrefixCount = o.PersistentPrefixCount,
            MeasureAll = o.MeasureAll,
            RepaintBoundary = o.RepaintBoundary,
            KeepAlive = o.KeepAlive,
            OnVisibleRange = o.OnVisibleRange,
        };

        // The layout rides the props too: a later render's responsive cell floor re-fits the mounted grid (IBoundListProps.LiveLayout).
        var props = new BoundListProps<T>(rowTemplate, templateStamp, items, o.ItemComparer, metrics) { LiveLayout = layout };
        return Embed.Comp<ItemsView, BoundListProps<T>>(props, () => NewBoundView(items.Count.Peek(), null, layout, baseOptions));
    }

    // ── built-in presets (the former ListView/GridView controls, folded onto ItemsView) ──────────────
    // ItemsView.List(...) and ItemsView.Grid(...) are the built-in presets backed by the internal hook-bearing
    // components ItemsViewListPreset / ItemsViewGridPreset (the substrate needs hooks — UseMemo/UseSignal/UseRef/
    // conditional UseContext — which a plain static returning Element cannot host). The List preset uses AccentPill,
    // the Grid preset uses Check.

    /// <summary>The WinUI ListView simple surface: a vertical, single-selectable list over the labeled items, with the
    /// accent-bar selector. <paramref name="selectedIndex"/> is the controlled single-selection signal.</summary>
    public static Element List(IReadOnlyList<string> items,
                               Signal<int>? selectedIndex = null,
                               Action<int>? onSelectionChanged = null)
        => Embed.Comp(() => new ItemsViewListPreset { Items = items, SelectedIndex = selectedIndex ?? new Signal<int>(-1), OnSelectionChanged = onSelectionChanged });

    /// <summary>The full WinUI ListView-shaped preset: templated rows over the virtualized stack (the former
    /// <c>ListView.Create</c>).</summary>
    public static Element List(int itemCount, Func<int, Element> itemTemplate,
                               ItemsSelectionMode selectionMode = ItemsSelectionMode.Single,
                               SelectionModel? selection = null,
                               Action<int>? onItemClick = null,
                               Action<int>? onItemInvoked = null,
                               Action<int>? onSelectionIndexChanged = null,
                               bool canReorderItems = false,
                               Action<int, int>? onReorder = null,
                               Func<int, string>? itemText = null,
                               Func<int, bool>? isItemEnabled = null,
                               ItemsViewController? controller = null,
                               Func<int, string>? keyOf = null,
                               float itemExtent = ListItemExtent,
                               float width = float.NaN, float height = float.NaN, float grow = 0f)
        => Embed.Comp(() => new ItemsViewListPreset { ItemCount = itemCount, ItemTemplate = itemTemplate, SelectionMode = selectionMode, Selection = selection, OnItemClick = onItemClick, OnItemInvoked = onItemInvoked, OnSelectionChanged = onSelectionIndexChanged, CanReorderItems = canReorderItems, OnReorder = onReorder, ItemText = itemText, IsItemEnabled = isItemEnabled, Controller = controller, KeyOf = keyOf, ItemExtent = itemExtent, Width = width, Height = height, Grow = grow });

    /// <summary>The WinUI GridView simple surface: a grid of labeled tiles with the corner-check selector (the former
    /// <c>GridView.Create</c>).</summary>
    public static Element Grid(IReadOnlyList<string> items, int columns = 4, float tileSize = 96f)
        => Embed.Comp(() => new ItemsViewGridPreset { Items = items, Columns = columns, TileSize = tileSize });

    /// <summary>The full WinUI GridView-shaped preset: templated tiles over the virtualized grid (the former
    /// <c>GridView.Create</c>).</summary>
    public static Element Grid(int itemCount, Func<int, Element> itemTemplate, int columns, float tileHeight,
                               ItemsSelectionMode selectionMode = ItemsSelectionMode.Single,
                               SelectionModel? selection = null,
                               Action<int>? onItemClick = null,
                               Action<int>? onItemInvoked = null,
                               Action? onSelectionChanged = null,
                               bool canReorderItems = false,
                               Action<int, int>? onReorder = null,
                               Func<int, string>? itemText = null,
                               Func<int, bool>? isItemEnabled = null,
                               ItemsViewController? controller = null,
                               Func<int, string>? keyOf = null,
                               float width = float.NaN, float height = float.NaN, float grow = 0f)
        => Embed.Comp(() => new ItemsViewGridPreset { ItemCount = itemCount, ItemTemplate = itemTemplate, Columns = columns, TileSize = tileHeight, SelectionMode = selectionMode, Selection = selection, OnItemClick = onItemClick, OnItemInvoked = onItemInvoked, OnSelectionChanged = onSelectionChanged, CanReorderItems = canReorderItems, OnReorder = onReorder, ItemText = itemText, IsItemEnabled = isItemEnabled, Controller = controller, KeyOf = keyOf, Width = width, Height = height, Grow = grow });

    // DEBUG-only frozen-props tripwire (ReuseGuard): ItemCount/Items freeze at mount like any ComponentEl field. A
    // reused ItemsView whose EFFECTIVE item count changed means the caller grew/refiltered the set without a remount
    // Key or a reactive count — the DiagnosticsPanel bug class. Const-gated so it's compiled out of release entirely.
    public override bool ChecksReuse => ReuseGuard.CompiledIn;
    public override void DebugCheckReuse(Component next)
    {
        if (next is not ItemsView n) return;
        if (ItemCountSignal is not null && n.ItemCountSignal is not null) return;
        int a = ItemCount >= 0 ? ItemCount : Items.Count;
        int b = n.ItemCount >= 0 ? n.ItemCount : n.Items.Count;
        if (a != b)
            ReuseGuard.Violation(this, nameof(ItemCount),
                $"item count {a}→{b} on a reused list — re-key the list wrapper so a set change remounts it "
              + "(scrollKey preserves the offset; the DetailTracks idiom), or drive the count reactively");
    }

    public override Element Render()
    {
        var hooks = UseContext(InputHooks.Current);
        var ownModel = UseMemo(static () => new SelectionModel(), DepKey.Empty);
        var current = UseSignal(-1);                       // CurrentItemIndex (idl:46-47, default −1)
        var viewportNode = UseRef(NodeHandle.Null);        // the VirtualListEl scene node (OnRealized capture)
        var ownHandle = UseMemo(static () => new ScrollHandle(), DepKey.Empty);   // the viewport's handle when the app supplies none
        var typeBuffer = UseRef(new System.Text.StringBuilder());
        var typeLastMs = UseRef(0L);
        var pendingFocus = UseRef(-1);
        var lastTabStop = UseRef(-1);                      // bound mode: the index currently holding the roving tab stop
        var tabStopNode = UseRef(NodeHandle.Null);         // bound mode: the slot root carrying that stop's Focusable flags
        var focusedSlot = UseRef<SlotFocus?>(null);        // bound mode: the slot whose root last took a focus edge (E1)
        // Bound mode: bumped only when a `current` move could not be serviced IN PLACE (its slot is not realized yet) —
        // the one wake that re-renders a bound list for a current move (see the `cur` read below + FollowTabStop).
        var focusTick = UseSignal(0);
        // Bound mode: the latest render's FollowTabStop, read by the current-tracking signal effect (whose body freezes
        // at mount) so the move always sees this render's scene/viewport/count helpers.
        var tabStopFollow = UseRef<Action<int>?>(null);
        // Bound mode: bumped when the tab-stop item enters/leaves the realized window or its slot rebinds, and the latest
        // render's SetSlotTabStop — both read by the re-sync signal effect (whose body freezes at mount).
        var tabStopResync = UseSignal(0);
        var tabStopPlace = UseRef<Action<int>?>(null);
        var insertionRef = UseRef<ItemsViewInsertion?>(null);
        var lastEntranceVer = UseRef(int.MinValue);        // last DisplacementVersion the entrance seeds were applied for
        var post = UsePost();                              // consumes no hook cell (safe to call unconditionally)

        // The framework-owned sortable core. Created once per mount (the options record is frozen at mount like every
        // other unpacked option), then fed the view's LIVE geometry below — the app never supplies a coordinate.
        ItemsViewInsertion? insertion = null;
        if (Insertion is { } insertionOptions)
            insertion = insertionRef.Value ??= new ItemsViewInsertion(insertionOptions);
        int insertionVer = insertion?.Version.Value ?? 0;   // subscribe — a gap open/retarget/clear re-seeds + re-previews

        var model = Selection ?? ownModel;
        int count = ItemCountSignal is { } cs ? cs.Value : ItemCount >= 0 ? ItemCount : Items.Count;
        model.ItemCount = count;
        model.Mode = SelectionMode;
        // RenderItem mode re-skins selection by re-rendering this window (the container template reads IsSelected at
        // build time), so it subscribes to Version. BOUND mode does NOT: each persistent row owns a bind that reads the
        // model directly (RowScope.IsSelected), so a programmatic selection change re-skins those rows with no ItemsView
        // re-render at all (0-alloc) — subscribing here would force a wasteful whole-window re-render per selection.
        if (!BoundMode) _ = model.Version.Value;           // subscribe — a selection change re-skins just this window
        // RenderItem mode SUBSCRIBES — a current move re-renders the window (the container template bakes IsCurrent +
        // the roving isTabStop at build time). BOUND mode PEEKS, for the same reason it skips Version above: each
        // persistent row re-skins through its own `isCurrent` bind, the roving tab stop is moved in place by the
        // current-tracking signal effect (FollowTabStop), and focus lands synchronously in MoveCurrent — so an arrow
        // between two realized rows is a pure focus move + flag toggle with NO ItemsView re-render (0-alloc). The one
        // bound move that still needs a render (the target slot not realized yet) wakes it through `focusTick`.
        int cur = BoundMode ? current.Peek() : current.Value;
        int focusTickVer = BoundMode ? focusTick.Value : 0;   // subscribe (bound) — the deferred-focus wake
        int dispVer = DisplacementVersion?.Value ?? 0;     // subscribe — reorder drag-delta/dwell re-seeds displacement
        int disclosureVer = Controller?.DisclosureVersion.Value ?? 0;
        int disclosureSourceVer = Disclosure?.Version?.Value ?? 0;

        // Forward the model's event for the life of this mount and take the forwarder off again on unmount (or a model
        // swap): an app-owned SelectionModel outlives a re-keyed list, and a forwarder left on it pins the dead ItemsView
        // and raises OnChange once more per remount. Each mount removes only its OWN delegate, so a keyed swap mounting
        // the successor before this cleanup runs is harmless.
        UseEffect(() =>
        {
            Action forward = () => SelectionChanged?.Invoke();
            model.SelectionChanged += forward;
            return () => model.SelectionChanged -= forward;
        }, DepKey.FromRef(model));

        // Resolve the layout spec → a (hoisted) IVirtualLayout. Stateful layout objects must be stable across
        // renders, so the instance is memoized on the spec's identity fields.
        _ = _layoutRev?.Value;   // subscribe — a re-fitted cell floor (ApplyProps) re-renders this view once
        RepeatLayout spec = HasExplicitLayout ? Layout : RepeatLayout.Grid(Math.Max(1, Columns), 80f, 8f);
        // A responsive grid's cell floor, its gaps (column and row) and its row estimate (a seed only) are NOT part of the memo's identity: the mounted GridVirtualLayout re-fits to
        // them in place (SetFit below), so its measured rows, the viewport's extent source and the scroll offset survive a tier crossing.
        bool responsiveGrid = spec.Kind == RepeatKind.Grid && spec.MinCellWidth > 0f;
        IVirtualLayout? layout = UseMemo<IVirtualLayout?>(
            () => spec.Kind switch
            {
                RepeatKind.Stack => new StackVirtualLayout(spec.Extent, spec.Horizontal),
                RepeatKind.Grid => new GridVirtualLayout(spec.Columns, spec.Extent, spec.Gap, spec.MinCellWidth,
                    spec.Estimate > 0f ? spec.Estimate : 120f, spec.RowGap),
                RepeatKind.Custom => spec.CustomLayout,
                _ => null,   // Wrap/Inline — non-virtual fallback
            },
            DepKey.From(HashCode.Combine(HashCode.Combine((int)spec.Kind, spec.Extent, responsiveGrid ? -1f : spec.Gap, responsiveGrid ? -1f : spec.EffectiveRowGap), HashCode.Combine(spec.Columns, responsiveGrid ? -1f : spec.MinCellWidth, responsiveGrid ? -1f : spec.Estimate, spec.Horizontal, spec.CustomLayout))));
        bool horizontal = spec.Horizontal;
        // The re-fit lands on THIS frame's layout pass: the grid applies the floor in its anchored-reseed seam (the anchor row keeps
        // its place) and the viewport is marked here, in the reconcile that runs before layout, so a crossing frame's FLIP capture
        // sees the reflowed cells as one move.
        if (responsiveGrid && layout is GridVirtualLayout liveGrid && liveGrid.SetFit(spec.MinCellWidth, spec.Gap, spec.EffectiveRowGap)
            && Context.Scene is { } refitScene && viewportNode.Value is { IsNull: false } refitVp && refitScene.IsLive(refitVp))
            refitScene.Mark(refitVp, NodeFlags.LayoutDirty | NodeFlags.VirtualRangeDirty);

        // ── the disclosure's STRUCTURAL count change, applied to the extent table before layout sees it ───────────────
        // A measured layout resolves a bare count change index-by-index, which is right for an append and wrong for the
        // middle: an expanded folder's children push the whole tail down one band, so every row below the edit would be
        // matched against a DIFFERENT row's extent (or, before ISplicingVirtualLayout existed, the whole table re-seeded
        // to one estimate). Splicing the known bands here — in the render that first observes the new count, ahead of the
        // layout pass that consumes it — keeps every surviving row's measured extent, which is also what makes the
        // band extent AnimEngine.BeginRevealBand / AddBands read (ItemRect over the band's rows) a real number instead of an
        // estimate. Idempotent: after the splice the layout's count matches and the guard stops firing.
        if (layout is ISplicingVirtualLayout splicing && Controller is { } spliceOwner)
            spliceOwner.SpliceDisclosures(splicing, count);

        // A committed collapse whose rows already left the model stops presenting NOW, in the render that first observes it.
        // The layout effect that releases the slot (6.5) runs after the 6.3 flow pass (AddBands), and at an unchanged count
        // (the commit inserted rows elsewhere) RevealBand.Presents would keep clipping/shifting the survivors until then.
        if (Controller is { } retireOwner && Context.Anim is { } retireAnim && viewportNode.Value is { IsNull: false } retireVp)
        {
            var retireResolve = Disclosure?.ResolveRange;
            for (int slot = 0; slot < retireOwner.Bands.Length; slot++)
                if (retireOwner.Bands[slot] is { Phase: ItemRevealPhase.Committed, Retired: false } rb
                    && ItemsViewController.BandGone(rb, count, disclosureSourceVer, retireResolve))
                {
                    retireAnim.RetireRevealBand(retireVp, slot);
                    rb.Retired = true;
                }
        }

        var sceneRef = Context.Scene;

        if (insertion is { } ins)
        {
            // Everything the insertion needs is ALREADY here: the scene, the memoized virtual layout (measured bands
            // included), the axis, the live item count and the persistent prefix. This is the whole point of ruling (f):
            // the values apps used to shovel into a hand-wired lane are the view's own state.
            ins.Scene = sceneRef;
            ins.Layout = layout;
            ins.Horizontal = horizontal;
            ins.ItemCount = count;
            ins.Prefix = Math.Clamp(PersistentPrefixCount, 0, count);
            ins.FallbackExtent = spec.Extent > 0f ? spec.Extent
                               : spec.Estimate > 0f ? spec.Estimate : ListItemExtent;
            ins.ViewportOf = () => viewportNode.Value;
            ins.Post = post;
        }

        // ── helpers (close over the locals above) ───────────────────────────────────────────────────

        float ViewportExtent()
        {
            if (sceneRef is null || viewportNode.Value.IsNull || !sceneRef.IsLive(viewportNode.Value)) return 0f;
            return sceneRef.TryGetScroll(viewportNode.Value, out var sc) ? (horizontal ? sc.ViewportW : sc.ViewportH) : 0f;
        }

        float CrossExtent()
        {
            if (sceneRef is null || viewportNode.Value.IsNull || !sceneRef.IsLive(viewportNode.Value)) return 0f;
            return sceneRef.TryGetScroll(viewportNode.Value, out var sc) ? (horizontal ? sc.ViewportH : sc.ViewportW) : 0f;
        }

        // The IsFocusableElement gate (SharedHelpers::IsFocusableElement; every WinUI adjacent/corner walk consults
        // it, ItemsViewInteractions.cpp:203/:321) — disabled items are skipped by keyboard navigation and typeahead.
        bool ItemEnabled(int i) => IsItemEnabled?.Invoke(i) != false;

        // First enabled item walking from <paramref name="start"/> by <paramref name="step"/> (±1); −1 = none.
        int FirstEnabled(int start, int step)
        {
            for (int i = start; (uint)i < (uint)count; i += step)
                if (ItemEnabled(i)) return i;
            return -1;
        }

        // Adjacent index walk that skips disabled items (the cpp GetAdjacentFocusableElementByIndex shape,
        // ItemsViewInteractions.cpp:296-330): step until an enabled item; hitting the edge stays put.
        int StepEnabled(int from, int step)
        {
            if (step == 0) return from;
            for (int i = from + step; (uint)i < (uint)count; i += step)
                if (ItemEnabled(i)) return i;
            return from;
        }

        // Targeting is OURS (an index resolves through the virtual layout MODEL, so this works for an item that is not
        // realized yet and therefore has no node); the move itself is the viewport's ScrollHandle.ScrollTo.
        void BringIntoView(int index, float alignmentRatio, bool animate)
        {
            if (sceneRef is null || layout is null || (uint)index >= (uint)count) return;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.HasScroll(vp)) return;   // non-virtual host: no-op
            ref ScrollState sc = ref sceneRef.ScrollRef(vp);
            float viewport = horizontal ? sc.ViewportW : sc.ViewportH;
            float cross = horizontal ? sc.ViewportH : sc.ViewportW;
            var rect = layout.ItemRect(index, cross);
            float itemStart = horizontal ? rect.X : rect.Y;
            float itemExtent = horizontal ? rect.W : rect.H;
            float offset = horizontal ? sc.OffsetX : sc.OffsetY;

            // A pinned persistent prefix (hero + sticky chrome) covers the top `ItemClipTopInset` of the viewport for every
            // recyclable item: that band is not visible space for them. Without this, "align to start" lands the item's
            // head UNDER the pinned chrome and "minimal scroll" calls an item hidden behind it already in view.
            float topInset = !horizontal && index >= sc.PersistentPrefixCount && sc.ItemClipTopInset > 0f ? sc.ItemClipTopInset : 0f;

            float target;
            if (float.IsNaN(alignmentRatio))
            {
                // Minimal scroll (default BringIntoViewOptions): only move when the item is outside the viewport.
                if (itemStart < offset + topInset) target = itemStart - topInset;
                else if (itemStart + itemExtent > offset + viewport) target = itemStart + itemExtent - viewport;
                else return;
            }
            else
            {
                // Home/End edge alignment (ItemsViewInteractions.cpp:1013-1016).
                target = itemStart - topInset - alignmentRatio * MathF.Max(0f, viewport - topInset - itemExtent);
                // A halo-bleed FillRowVirtualLayout positions item i at LeadInset+i·stride inside a viewport widened by
                // the same gutter; an aligned (paged) bring-into-view must land the item at its REST screen position
                // (the gutter), not flush to the widened edge — subtract the lead gutter so a page offset cancels to
                // i·stride and the card stays pixel-identical to the pre-inset shelf. Minimal-scroll (NaN, keyboard nav)
                // is left alone — keep-visible needs no gutter correction.
                if (layout is FillRowVirtualLayout frl && frl.LeadInset != 0f)
                    target -= frl.LeadInset;
            }

            // Animated (WinUI AnimationDesired) glides; snap (default) jumps. The plan clamps to [0, content − viewport].
            (sceneRef.ScrollHandleFor(vp) ?? Handle ?? ownHandle).ScrollTo(target, animate ? ScrollMove.Glide : ScrollMove.Immediate);
        }

        bool TryGetItemAtViewport(float horizontalRatio, float verticalRatio, out int index)
        {
            index = -1;
            if (sceneRef is null || count <= 0
                || !float.IsFinite(horizontalRatio) || !float.IsFinite(verticalRatio)) return false;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.TryGetScroll(vp, out var sc)) return false;
            var liveLayout = sc.Layout;
            if (liveLayout is null) return false;

            float viewportW = MathF.Max(0f, sc.ViewportW), viewportH = MathF.Max(0f, sc.ViewportH);
            float cross = horizontal ? sc.ContentH : sc.ContentW;
            if (cross <= 0f) cross = horizontal ? viewportH : viewportW;
            float main = horizontal
                ? sc.OffsetX + Math.Clamp(horizontalRatio, 0f, 1f) * viewportW
                : sc.OffsetY + Math.Clamp(verticalRatio, 0f, 1f) * viewportH;

            int candidate;
            if (liveLayout is IMeasuredVirtualLayout measured) candidate = measured.IndexAt(main, cross);
            else liveLayout.Window(count, cross, 1f, main, 0, out candidate, out _);
            candidate = Math.Clamp(candidate, 0, count - 1);

            var rect = liveLayout.ItemRect(candidate, cross);
            float contentX = sc.OffsetX + Math.Clamp(horizontalRatio, 0f, 1f) * viewportW;
            float contentY = sc.OffsetY + Math.Clamp(verticalRatio, 0f, 1f) * viewportH;
            if (!rect.Contains(new Point2(contentX, contentY))) return false;
            index = candidate;
            return true;
        }

        // The REALIZED container node for an index: persistent-prefix indices map 1:1 to the leading children; a normal
        // index maps to prefix + index − FirstRealized (Null when outside the window). Non-virtual hosts (Wrap/Inline
        // fallback) have no scroll state: every container is a direct child of the captured host box, so ord == index.
        // Shared by FocusIndex and the bound-mode roving tab stop.
        NodeHandle SlotRootForIndex(int index)
        {
            if (sceneRef is null) return NodeHandle.Null;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp)) return NodeHandle.Null;
            NodeHandle first;
            int ord;
            if (sceneRef.TryGetScroll(vp, out var sc))
            {
                int prefix = Math.Clamp(sc.PersistentPrefixCount, 0, sc.ItemCount);
                if (index < prefix) ord = index;
                else
                {
                    ord = prefix + index - sc.FirstRealized;
                    if (index < sc.FirstRealized || index >= sc.LastRealized) return NodeHandle.Null;
                }
                first = sceneRef.FirstChild(sc.ContentNode);
            }
            else
            {
                ord = index;
                first = sceneRef.FirstChild(vp);
            }
            var n = first;
            for (int k = 0; k < ord && !n.IsNull; k++) n = sceneRef.NextSibling(n);
            return !n.IsNull && sceneRef.IsLive(n) ? n : NodeHandle.Null;
        }

        // Keyboard focus the REALIZED container for an index (focus lands regardless of the Focusable flag — SetFocus
        // gates only on Disabled — so the bound roving tab stop's cleared Focusable on non-current rows is no obstacle).
        void FocusIndex(int index, bool visual)
        {
            var focusNode = hooks.FocusNode;
            if (focusNode is null) return;
            var n = SlotRootForIndex(index);
            if (n.IsNull) return;
            focusNode(n, visual);
            // E1 re-stamp (RowScope.IsFocused). Landing focus on the node that ALREADY holds it fires no focus edge
            // (SetFocus: prev == node). A recycle no longer carries focus onto a slot's new item (the rebind's
            // OnSlotRebound drops it, so the next focus fires a real edge), but should a slot ever hold focus while showing
            // another item than the one focus arrived on, focusing it for `index` IS focus arriving on a new item, so stamp
            // it. The index check keeps a stale reference from stamping any slot but the one now showing `index`; an
            // unchanged stamp is an equality-gated no-op (allocation-free either way).
            if (focusedSlot.Value is { } slot && slot.Index.Peek() == index && hooks.GetFocus?.Invoke() == n)
                slot.Edge(true);
        }

        // Bound mode roving SINGLE tab stop (TabNavigation="Once"): the slot roots are built Focusable=false, so the tab
        // WALK skips them; this moves the one tab stop to the keyboard-current slot by toggling its scene focusability
        // flags IN PLACE — no re-render, mirroring the WriteColumns mirror (Reconciler: ii.Focusable ⇄ NodeFlags.Focusable).
        // Tracked by NODE, not index: a slot recycles (or parks and is re-taken) with its flags intact, so the node holding
        // the stop is cleared whatever item it shows now, and an index with no realized slot holds no stop until it
        // re-enters the window (the window re-sync effect below).
        void SetSlotTabStop(int stop)
        {
            if (sceneRef is null) return;
            var n = stop >= 0 ? SlotRootForIndex(stop) : NodeHandle.Null;
            var old = tabStopNode.Value;
            if (old != n && !old.IsNull && sceneRef.IsLive(old))
            {
                sceneRef.Interaction(old).Focusable = false;
                sceneRef.Unmark(old, NodeFlags.Focusable);
            }
            if (!n.IsNull)
            {
                sceneRef.Interaction(n).Focusable = true;
                sceneRef.Mark(n, NodeFlags.Focusable);
            }
            tabStopNode.Value = n;
            lastTabStop.Value = stop;
        }

        // Bound mode: move the roving tab stop to a NEW current index in place — the body of the current-tracking signal
        // effect below, so EVERY current write (arrow nav, a pointer interaction, focus arriving on a slot) moves the stop
        // with no ItemsView re-render. A target whose slot is not realized yet cannot be toggled now: wake ONE render
        // through `focusTick` (unless MoveCurrent already did — it left `pendingFocus` on this very index), and the
        // (cur, focusTick)-keyed layout effect below moves the stop post-layout, once the slot exists. Allocation-free:
        // scene flag writes + one equality-gated int signal write on the rare deferred path.
        void FollowTabStop(int stop)
        {
            if (lastTabStop.Value == stop) return;
            if (SlotRootForIndex(stop).IsNull)
            {
                if (pendingFocus.Value != stop) focusTick.Value = focusTick.Peek() + 1;
                return;
            }
            SetSlotTabStop(stop);
        }

        // Instant coordinate-frame rebase (drag-reorder anchor correction, e.g. DetailTracks.Choreograph — must land
        // THIS frame, exactly, never eased): shift the plan's frame (ScrollPlan.Shifted), which moves WITH every live
        // arc instead of interrupting one. WAKE, don't re-render — the host's frame step re-windows on the shifted plan.
        void ScrollByDelta(float delta)
        {
            if (sceneRef is null || delta == 0f) return;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.HasScroll(vp)) return;
            sceneRef.ScrollHandleFor(vp)?.ShiftFrame(delta);
            (Context.RequestFrame ?? Context.RequestRerender)();
        }

        // Edge auto-scroll seam (drag reorder near the viewport edge, E5-L3, ItemsViewPresets.OnDragDelta): a HELD
        // continuous scroll for as long as the pointer sits in the edge band — a constant-velocity plan
        // (ScrollHandle.AutoScroll), not a one-shot ShiftFrame (a per-pointer-move instant jump reads as micro-stutter at
        // drag speed; a velocity moves smoothly and stops cleanly with one AutoScroll(0) on leave/drop).
        void SetAutoScrollVelocity(float dipPerS)
        {
            if (sceneRef is null) return;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.HasScroll(vp)) return;
            sceneRef.ScrollHandleFor(vp)?.AutoScroll(dipPerS);
        }

        // An off-screen variable row cannot feed its collapsed size through ArrangeVirtualMeasured. Apply that one
        // explicit correction atomically with the SAME anchor-intent rebase as FlexLayout.RecordAnchorShift, so a live
        // wheel/programmatic/touch phase continues in the corrected coordinate space instead of undoing the pin.
        bool CorrectMeasuredExtent(IMeasuredVirtualLayout? expectedLayout, int index, float mainExtent)
        {
            if (sceneRef is null || !float.IsFinite(mainExtent) || mainExtent < 0f) return false;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.HasScroll(vp)) return false;
            ref ScrollState sc = ref sceneRef.ScrollRef(vp);
            if (sc.Layout is not IMeasuredVirtualLayout mounted) return false;
            if (expectedLayout is not null && !ReferenceEquals(sc.Layout, expectedLayout)) return false;
            expectedLayout = mounted;
            if ((uint)index >= (uint)sc.ItemCount) return false;

            bool horizontal = sc.Orientation == 1;
            float viewport = horizontal ? sc.ViewportW : sc.ViewportH;
            // The INNER cross the arrange paths use (the content's published cross extent, viewport-fallback) — see
            // ApplyScrollPosition's viewport-check comment: a viewport-vs-inner mismatch makes a width-keyed measured
            // layout reseed its extent table on every alternation between this seam and arrange (the felt jitter).
            float cross = horizontal ? (sc.ContentH > 0f ? sc.ContentH : sc.ViewportH)
                                     : (sc.ContentW > 0f ? sc.ContentW : sc.ViewportW);
            if (!(viewport > 0f) || !(cross > 0f)) return false;
            if (expectedLayout is IViewportVirtualLayout viewportLayout)
                viewportLayout.SetViewport(viewport, cross);
            _ = expectedLayout.ContentExtent(sc.ItemCount, cross); // initialize stateful measured layouts before SetMeasured

            float oldOffset = horizontal ? sc.OffsetX : sc.OffsetY;
            int anchorIndex = Math.Clamp(expectedLayout.IndexAt(oldOffset, cross), 0, sc.ItemCount - 1);
            float oldMain = horizontal ? expectedLayout.ItemRect(index, cross).W : expectedLayout.ItemRect(index, cross).H;
            if (oldMain == mainExtent) return true;

            float anchorBefore = expectedLayout.OffsetOf(anchorIndex, cross);
            expectedLayout.SetMeasured(index, mainExtent, cross);   // the layout-table mutation — kept verbatim
            float mainContent = expectedLayout.ContentExtent(sc.ItemCount, cross);
            // A correction ABOVE the anchor moved the anchor's own offset: shift the plan's frame by the same delta in this
            // call (the ONE extent write path, scroll rework §6) so the anchor row's screen position is unchanged.
            float delta = index < anchorIndex ? expectedLayout.OffsetOf(anchorIndex, cross) - anchorBefore : 0f;

            if (horizontal) sc.ContentW = mainContent; else sc.ContentH = mainContent;
            sc.AnchorIndex = anchorIndex;
            if (delta != 0f) sceneRef.ScrollHandleFor(vp)?.ShiftFrame(delta);
            sceneRef.Mark(vp, NodeFlags.LayoutDirty | NodeFlags.VirtualRangeDirty);
            (Context.RequestFrame ?? Context.RequestRerender)();
            return true;
        }

        // Element.WheelTarget seam (ItemsViewController.WheelNotch): the same WinUI glide a device notch over the rows
        // gets. Orientation follows the viewport (a horizontal shelf's header works too).
        void PostWheelNotch(float notches)
        {
            if (sceneRef is null || notches == 0f) return;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.HasScroll(vp)) return;
            sceneRef.ScrollHandleFor(vp)?.WheelNow(notches);
            (Context.RequestFrame ?? Context.RequestRerender)();
        }

        void MoveCurrent(int next, bool ctrl, bool shift, float alignmentRatio = float.NaN)
        {
            if ((uint)next >= (uint)count || !ItemEnabled(next)) return;   // disabled = not focusable (cpp:203/:321)
            BringIntoView(next, alignmentRatio, animate: false);
            model.OnFocusedAction(next, ctrl, shift);      // selection follows keyboard per mode (SelectorBase trio)
            if (current.Peek() != next)
            {
                if (BoundMode && !SlotRootForIndex(next).IsNull)
                {
                    // Bound + already realized: NO re-render follows a bound current move (Render peeks `current`), so
                    // focus the slot now — synchronously, like WinUI's SetFocusElementIndex. `current` is written FIRST so
                    // the slot's own focus-gained callback (RowScope.OnFocusChanged) sees it already current and writes
                    // nothing; the roving stop follows through the current-tracking signal effect (FollowTabStop).
                    pendingFocus.Value = -1;
                    current.Value = next;
                    FocusIndex(next, visual: true);
                }
                else
                {
                    pendingFocus.Value = next;             // focus the (re-realized) container post-render/layout
                    current.Value = next;
                    // Bound mode renders only on this wake (Render peeks `current`): the (cur, focusTick)-keyed layout
                    // effects below then land focus + the roving stop once the slot is realized.
                    if (BoundMode) focusTick.Value = focusTick.Peek() + 1;
                }
            }
            else
            {
                // No re-render coming — focus the realized node now. The latch MUST be cleared here: a stale
                // pendingFocus would re-fire on the NEXT current change (e.g. a click on another item) and yank
                // keyboard-visual focus back to this index (WinUI focuses synchronously and keeps no latch,
                // SetFocusElementIndex, ItemsViewInteractions.cpp:1313-1354).
                pendingFocus.Value = -1;
                FocusIndex(next, visual: true);
            }
        }

        int NavigateIndex(int from, int dx, int dy)
        {
            if (count == 0) return -1;
            if (from < 0) return FirstEnabled(0, +1);   // first arrow with no current → first focusable item
            switch (spec.Kind)
            {
                case RepeatKind.Stack:
                    // Index-based on the layout's scroll orientation only (ItemsViewInteractions.cpp:1051-1067);
                    // the walk skips disabled items (IsFocusableElement gate).
                    int dStack = spec.Horizontal ? dx : dy;
                    return dStack == 0 ? from : StepEnabled(from, dStack);
                case RepeatKind.Grid:
                {
                    // Left/Right = index ±1; Up/Down = ±columns (column-railed). Responsive grids read live column count.
                    int cols = spec.Columns > 0 ? spec.Columns
                        : layout is GridVirtualLayout gv ? gv.EffectiveColumns(CrossExtent()) : 1;
                    return StepEnabled(from, dx != 0 ? dx : dy * cols);
                }
                case RepeatKind.Custom:
                    return NavigateGeometric(from, dx, dy);
                default:
                    // Wrap/Inline (non-virtual) — linear index step on any arrow, skipping disabled.
                    return StepEnabled(from, dx + dy);
            }
        }

        // Direction-based nearest-center scan for custom layouts (the cpp GetAdjacentFocusableElementByDirection
        // shape, bounded to ±GeometricScan candidates).
        int NavigateGeometric(int from, int dx, int dy)
        {
            float cross = CrossExtent();
            if (cross <= 0f || layout is null)   // pre-layout fallback: index step (skipping disabled)
                return StepEnabled(from, dx + dy);
            var r = layout.ItemRect(from, cross);
            float cx = r.X + r.W * 0.5f, cy = r.Y + r.H * 0.5f;
            int best = from;
            float bestDist = float.MaxValue;
            int lo = Math.Max(0, from - GeometricScan), hi = Math.Min(count, from + GeometricScan + 1);
            for (int i = lo; i < hi; i++)
            {
                if (i == from || !ItemEnabled(i)) continue;   // IsFocusableElement gate (cpp:203)
                var c = layout.ItemRect(i, cross);
                float ix = c.X + c.W * 0.5f, iy = c.Y + c.H * 0.5f;
                bool inDirection =
                    (dx < 0 && ix < cx - 0.5f) || (dx > 0 && ix > cx + 0.5f) ||
                    (dy < 0 && iy < cy - 0.5f) || (dy > 0 && iy > cy + 0.5f);
                if (!inDirection) continue;
                // Favor the movement axis strongly, then the perpendicular offset (rail to the same column/row).
                float d = dx != 0
                    ? MathF.Abs(ix - cx) * 4096f + MathF.Abs(iy - cy)
                    : MathF.Abs(iy - cy) * 4096f + MathF.Abs(ix - cx);
                if (d < bestDist) { bestDist = d; best = i; }
            }
            return best;
        }

        // Whether a custom layout places items across its scroll axis (a lined flow, a span or shelf grid) rather than in one
        // line (a measured, grouped or extents list): any item near `from` whose cross-axis centre differs. Cold key path,
        // the same bounded ±GeometricScan window NavigateGeometric walks; before the first layout it is a line.
        bool CustomIsTwoD(int from)
        {
            float cross = CrossExtent();
            if (cross <= 0f || layout is null || count < 2) return false;
            int at = Math.Clamp(from, 0, count - 1);
            var r = layout.ItemRect(at, cross);
            float c = spec.Horizontal ? r.Y + r.H * 0.5f : r.X + r.W * 0.5f;
            int lo = Math.Max(0, at - GeometricScan), hi = Math.Min(count, at + GeometricScan + 1);
            for (int i = lo; i < hi; i++)
            {
                var o = layout.ItemRect(i, cross);
                float oc = spec.Horizontal ? o.Y + o.H * 0.5f : o.X + o.W * 0.5f;
                if (MathF.Abs(oc - c) > 0.5f) return true;
            }
            return false;
        }

        void OnRootKey(KeyEventArgs e)
        {
            // An Alt chord is never list navigation (Win32 lists see it as WM_SYSKEYDOWN): Alt+Left/Right falls
            // through to the app's Back/Forward accelerator, as NavigationView's HandleNavKey lets it.
            if (count == 0 || e.Alt) return;
            bool ctrl = e.Ctrl, shift = e.Shift;
            int from = current.Peek();
            switch (e.KeyCode)
            {
                case Keys.A when ctrl:
                    // Ctrl+A — Multiple/Extended only (ItemsViewInteractions.cpp:35-50). Extends WinUI: a repeat Ctrl+A
                    // when everything is already selected CLEARS it (toggle), giving a keyboard path back to no-selection.
                    if (SelectionMode is ItemsSelectionMode.Multiple or ItemsSelectionMode.Extended)
                    {
                        var selectable = IsItemSelectable;
                        if (selectable is null)
                        {
                            if (model.SelectedCount >= count) model.DeselectAll();
                            else model.SelectAll();
                        }
                        else
                        {
                            // Only the selectable runs: a hero/header prefix is never swept in. Cold key path; the
                            // predicate walk is O(count) with no allocation. All selectable rows already selected ⇒ clear.
                            bool any = false, allSelected = true;
                            for (int k = 0; k < count; k++)
                            {
                                if (!selectable(k)) continue;
                                any = true;
                                if (!model.IsSelected(k)) { allSelected = false; break; }
                            }
                            if (any)
                            {
                                if (allSelected) model.DeselectAll();
                                else
                                {
                                    int runStart = -1;
                                    for (int k = 0; k <= count; k++)
                                    {
                                        bool ok = k < count && selectable(k);
                                        if (ok) { if (runStart < 0) runStart = k; }
                                        else if (runStart >= 0) { model.SelectRange(runStart, k - 1); runStart = -1; }
                                    }
                                }
                            }
                        }
                        e.Handled = true;
                    }
                    return;
                case Keys.Escape:
                    // Escape clears the selection (a deliberate addition — the multi-select dismiss gesture).
                    if (SelectionMode != ItemsSelectionMode.None && model.SelectedCount > 0)
                    {
                        model.DeselectAll();
                        e.Handled = true;
                    }
                    return;
                case Keys.Home or Keys.End:
                {
                    // Scroll the list end into view corner-aligned (item 0 / count−1, alignment ratios 0/1,
                    // cpp:1009-1016), then make the first/last FOCUSABLE element current — WinUI focuses
                    // FindFirst/LastFocusableElement, not blindly index 0/count−1 (cpp:1028-1040).
                    bool home = e.KeyCode == Keys.Home;
                    BringIntoView(home ? 0 : count - 1, home ? 0f : 1f, animate: false);
                    int t = home ? FirstEnabled(0, +1) : FirstEnabled(count - 1, -1);
                    if (t >= 0) MoveCurrent(t, ctrl, shift);   // minimal scroll keeps the edge alignment above
                    if (t >= 0 && t == from) OnEdgeNavigate?.Invoke(home ? -1 : 1);
                    e.Handled = true;
                    return;
                }
                case Keys.Left or Keys.Right or Keys.Up or Keys.Down:
                {
                    int dx = e.KeyCode == Keys.Left ? -1 : e.KeyCode == Keys.Right ? 1 : 0;
                    int dy = e.KeyCode == Keys.Up ? -1 : e.KeyCode == Keys.Down ? 1 : 0;
                    // Only an arrow that acts in this layout is the list's (WinUI ItemsView/ListView): a cross-axis arrow
                    // stays unhandled, Ctrl/Shift chords included, so it bubbles to an outer scroller and the app's
                    // accelerators (Ctrl+Left/Right on a focused track row). A stack never moves across its axis; a grid or
                    // wrap always can; a custom layout can when its geometry is 2-D (a lined flow, a shelf grid of rows).
                    bool crossAxis = spec.Horizontal ? dy != 0 : dx != 0;
                    if (crossAxis && (spec.Kind is RepeatKind.Stack or RepeatKind.Inline
                                      || (spec.Kind == RepeatKind.Custom && !CustomIsTwoD(from)))) return;
                    int next = NavigateIndex(from, dx, dy);
                    if (next >= 0 && next != from) MoveCurrent(next, ctrl, shift);
                    else if (dy != 0)
                        OnEdgeNavigate?.Invoke(dy);   // ran off an end: a head above may take focus back
                    e.Handled = true;   // a nav key the list acts on never falls through to an outer scroller (cpp:806-807)
                    return;
                }
                case Keys.PageUp or Keys.PageDown:
                {
                    // Railed page navigation (ItemsViewInteractions.cpp:1103-1242): move one viewport from the
                    // current item's main-axis position while keeping the current cross-axis rail. If the jump
                    // falls past the realized/content edge, unrail to the first/last focusable element.
                    if (layout is null) return;
                    float cross = CrossExtent(); float page = ViewportExtent();
                    if (cross <= 0f || page <= 0f) return;
                    bool pageUp = e.KeyCode == Keys.PageUp;
                    int fromIdx = Math.Max(0, from);
                    var rect = layout.ItemRect(fromIdx, cross);
                    float rail = horizontal ? rect.Y + rect.H * 0.5f : rect.X + rect.W * 0.5f;
                    float main = horizontal ? rect.X : rect.Y;
                    int target = PageTargetNear(main + (pageUp ? -page : page), page, rail, cross);
                    if (target == from || target < 0)
                        target = pageUp ? FirstEnabled(0, +1) : FirstEnabled(count - 1, -1);
                    if (target >= 0 && target != from) MoveCurrent(target, ctrl, shift);
                    e.Handled = true;
                    return;
                }
            }
        }

        // The GetItemInternal shape (cpp:1146-1155) bounded to the control side: the nearest focusable item to a
        // one-page target main-axis position, preserving the keyboardNavigationReference cross-axis rail.
        int PageTargetNear(float targetMain, float windowExtent, float rail, float cross)
        {
            if (layout is null) return -1;
            float windowStart = MathF.Max(0f, targetMain - windowExtent * 0.5f);
            layout.Window(count, cross, windowExtent, MathF.Max(0f, windowStart), 0, out int f, out int l);
            int best = -1;
            float bestCross = float.MaxValue, bestMain = float.MaxValue;
            for (int i = Math.Max(0, f); i < Math.Min(count, l); i++)
            {
                if (!ItemEnabled(i)) continue;                 // forFocusableItemsOnly (cpp:1154)
                var r = layout.ItemRect(i, cross);
                float s = horizontal ? r.X : r.Y, ext = horizontal ? r.W : r.H;
                if (s < windowStart - 0.5f || s + ext > windowStart + windowExtent + 0.5f) continue;
                float cc = horizontal ? r.Y + r.H * 0.5f : r.X + r.W * 0.5f;
                float cd = MathF.Abs(cc - rail), md = MathF.Abs(s - targetMain);
                if (cd < bestCross - 0.5f || (cd < bestCross + 0.5f && md < bestMain))
                {
                    bestCross = cd; bestMain = md; best = i;
                }
            }
            return best;
        }

        void OnRootChar(CharEventArgs e)
        {
            if (count == 0 || e.Codepoint < 32) return;
            Func<int, string>? textOf = ItemText;
            if (textOf is null && Items.Count == count) { var items = Items; textOf = i => items[i]; }
            if (textOf is null) return;
            long now = Environment.TickCount64;
            var buf = typeBuffer.Value;
            if (now - typeLastMs.Value > (long)TypeaheadResetMs) buf.Clear();
            // Space never STARTS a search — it is selection-only in WinUI (the SpaceKey trigger,
            // ItemContainer.cpp:548-551; the engine routes chars independently of KeyDown.Handled) and the Win32
            // list rule keeps it out of an empty typeahead buffer. Mid-prefix spaces still match ("Bell La…").
            if (e.Codepoint == 32 && buf.Length == 0) return;
            typeLastMs.Value = now;
            bool extending = buf.Length > 0;   // read before the append: a surrogate pair is one keystroke, two units
            buf.Append(char.ConvertFromUtf32(e.Codepoint));
            string prefix = buf.ToString();
            // Win32 list typeahead: a NEW search starts after the current item so repeated first letters cycle the matches;
            // an EXTENDED prefix starts AT the current item, so "cat" keeps "Cat" instead of hopping to "Catalog" (and back
            // on the next key). No current item ⇒ scan from item 0 (max(0, −1)+1 used to skip it).
            int cur = current.Peek();
            int first = cur < 0 ? 0 : extending ? cur : cur + 1;
            for (int k = 0; k < count; k++)
            {
                int i = (first + k) % count;
                if (!ItemEnabled(i)) continue;   // disabled items can't take current/selection
                if (textOf(i).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    MoveCurrent(i, ctrl: false, shift: false);
                    e.Handled = true;
                    return;
                }
            }
        }

        // ItemContainer interaction → selector + ItemInvoked, per ItemsViewInteractions.cpp:820-919 and the
        // CanRaiseItemInvoked matrix (ItemsView.cpp:423-426).
        void OnItemInteraction(int i, ItemContainerTrigger trigger, KeyModifiers mods)
        {
            bool ctrl = (mods & KeyModifiers.Ctrl) != 0, shift = (mods & KeyModifiers.Shift) != 0;
            // Deliberate deviation from WinUI: a Ctrl/Shift double-click is a SELECTION gesture (the second click of a
            // rapid toggle/extend pair), never an invoke. WinUI would raise ItemInvoked on the DoubleTap regardless of
            // modifiers, which plays a track while the user is multi-selecting.
            if (trigger == ItemContainerTrigger.DoubleTap && (ctrl || shift)) trigger = ItemContainerTrigger.Tap;
            bool pointer = trigger is ItemContainerTrigger.Tap or ItemContainerTrigger.DoubleTap;
            // Pointer interactions bring a partially-visible item fully into view: ProcessInteraction passes
            // startBringIntoView = (focusState == FocusState::Pointer) into SetCurrentElementIndex →
            // element.StartBringIntoView() with default options (ItemsViewInteractions.cpp:894-895, :1340-1345) — and
            // WinUI's BringIntoViewOptions.AnimationDesired default is true, so this glides, it doesn't snap. Keyboard
            // triggers stay unanimated (animate: false, unchanged): the nav keys handle their own scrolling and an
            // arrow-key repeat must track the key, not chase an in-flight animation.
            if (pointer) BringIntoView(i, float.NaN, animate: true);
            if (current.Peek() != i) current.Value = i;
            // Roving tab stop: a press on a non-current container can't take pointer focus at the dispatch edge
            // (only the current container is in the tab order), so land focus here — FocusState::Pointer shows no
            // focus ring (visual: false). Key triggers arrive with the container already focused.
            if (pointer) FocusIndex(i, visual: false);
            // Every interaction runs the selector — WinUI raises ProcessInteraction per PointerReleased
            // (ItemsViewInteractions.cpp:831-834), so a double-click's SECOND release toggles AGAIN in Multiple
            // mode (net unchanged, MultipleSelector.cpp:55-62) and re-selects idempotently in Single/Extended.
            if (IsItemSelectable?.Invoke(i) != false) model.OnInteractedAction(i, ctrl, shift);
            if (IsItemInvokedEnabled && ItemInvoked is not null)
            {
                // InvokeOnTap (the ListView click shape): a plain Tap acts too (a Ctrl/Shift Tap stays a selection gesture), and the DoubleTap that follows
                // it does not act a second time.
                bool cannotInvoke =
                    (SelectionMode == ItemsSelectionMode.None && trigger == ItemContainerTrigger.DoubleTap) ||
                    (SelectionMode != ItemsSelectionMode.None &&
                     (trigger == ItemContainerTrigger.SpaceKey
                      || (trigger == ItemContainerTrigger.Tap && (!InvokeOnTap || ctrl || shift))
                      || (trigger == ItemContainerTrigger.DoubleTap && InvokeOnTap)));
                if (!cannotInvoke) ItemInvoked(i);
            }
        }

        if (Controller is { } ctl)
        {
            ctl.Owner = this;
            // WinUI StartBringItemIntoView scrolls/realizes but does NOT move focus (ItemsView.cpp:119-127).
            ctl.BringIntoViewImpl = BringIntoView;
            ctl.TryGetItemIndexImpl = TryGetItemAtViewport;
            ctl.GetCurrent = current.Peek;
            ctl.FocusItemImpl = i => MoveCurrent(i, false, false);
            ctl.Selection = model;
            ctl.ScrollByImpl = ScrollByDelta;
            ctl.WheelNotchImpl = PostWheelNotch;
            ctl.SetAutoScrollVelocityImpl = SetAutoScrollVelocity;
            ctl.CorrectMeasuredExtentImpl = CorrectMeasuredExtent;
            ctl.IsItemRealizedImpl = index =>
            {
                if (sceneRef is null) return false;
                var vp = viewportNode.Value;
                if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.TryGetScroll(vp, out var sc)) return false;
                if ((uint)index >= (uint)sc.ItemCount) return false;
                int prefix = Math.Clamp(sc.PersistentPrefixCount, 0, sc.ItemCount);
                if (index < prefix) return true;
                return index >= sc.FirstRealized && index < sc.LastRealized;
            };
            ctl.GetViewportImpl = () => viewportNode.Value;
            ctl.GetOffsetImpl = () =>
            {
                if (sceneRef is null) return 0f;
                var vp = viewportNode.Value;
                if (vp.IsNull || !sceneRef.IsLive(vp) || !sceneRef.TryGetScroll(vp, out var sc)) return 0f;
                return horizontal ? sc.OffsetX : sc.OffsetY;
            };
            var removal = Removal;
            var beginRemoval = Context.BeginVirtualRemoval;
            ctl.BeginRemovalImpl = removal is null || beginRemoval is null
                ? null
                : (indices, commit) => beginRemoval(
                    viewportNode.Value, indices, removal.Exit, removal.Motion, removal.StaggerMs, commit);
            var beginRemap = Context.BeginVirtualRemap;
            ctl.RemapImpl = beginRemap is null ? null : (newIndexOf, commit) => beginRemap(viewportNode.Value, newIndexOf, () =>
            {
                commit();
                // The keyboard-current item and the selection are indices too: they follow their items, never the slot positions.
                int cur = current.Peek();
                int moved = cur >= 0 ? newIndexOf(cur) : -1;
                if (moved >= 0 && moved != cur) current.Value = moved;
                model.Remap(newIndexOf);
            });
            var commitMembership = Context.CommitVirtualMembership;
            ctl.CommitMembershipImpl = (newIndexOf, leaves, frameShift, exitDelayMs, animate) =>
            {
                if (removal is not null && commitMembership is not null)
                    commitMembership(viewportNode.Value, newIndexOf, leaves, frameShift, exitDelayMs, removal.Exit, removal.Motion, animate);
                // The keyboard-current item and the selection are indices too: they follow their items, never the slot positions.
                int cur = current.Peek();
                int moved = cur >= 0 ? newIndexOf(cur) : -1;
                if (moved >= 0 && moved != cur) current.Value = moved;
                model.Remap(newIndexOf);
            };
            ctl.ClearBandImpl = slot => Context.Anim?.ClearRevealBand(viewportNode.Value, slot);
            ctl.CommitBandImpl = slot => Context.Anim?.CommitRevealBand(viewportNode.Value, slot);
            ctl.RetireBandImpl = slot => Context.Anim?.RetireRevealBand(viewportNode.Value, slot);
            ctl.SourceVersionImpl = Disclosure?.Version is { } sourceVersion ? () => sourceVersion.Peek() : null;
            ctl.DisclosureDiagnostic = Disclosure?.Diagnostic;
            ctl.ObserveInsertionMembershipImpl = insertion is null ? null : insertion.ObserveMembership;
        }


        // A remote membership change is committed ahead of every row (ListOptions.Membership): the owner's observer runs at structural
        // priority, so it can keep each slot with its item and retire the gone rows with their old content before any row re-renders.
        if (Membership is { } membership) UseStructuralEffect(membership.Observe);

        UseEffect(() =>
        {
            var ctl = Controller;
            if (ctl is null) return null;
            return () =>
            {
                // Only the list that owns the wiring may clear it (see ItemsViewController.Owner): a keyed swap mounts
                // the successor BEFORE this cleanup runs.
                if (!ReferenceEquals(ctl.Owner, this)) return;
                ctl.Owner = null;
                ctl.BringIntoViewImpl = null;
                ctl.TryGetItemIndexImpl = null;
                ctl.GetCurrent = null;
                ctl.FocusItemImpl = null;
                ctl.ScrollByImpl = null;
                ctl.WheelNotchImpl = null;
                ctl.SetAutoScrollVelocityImpl = null;
                ctl.CorrectMeasuredExtentImpl = null;
                ctl.IsItemRealizedImpl = null;
                ctl.GetViewportImpl = null;
                ctl.GetOffsetImpl = null;
                ctl.BeginRemovalImpl = null;
                ctl.RemapImpl = null;
                ctl.CommitMembershipImpl = null;
                ctl.ObserveInsertionMembershipImpl = null;
                ctl.ClearBandImpl = null;
                ctl.CommitBandImpl = null;
                ctl.RetireBandImpl = null;
                ctl.SourceVersionImpl = null;
                ctl.ResetBands();
                ctl.Selection = null;
            };
        }, DepKey.FromRef(Controller));

        // Band settle callbacks (the engine reports a band at rest at the next frame's start — no per-frame watcher).
        UseEffect(() =>
        {
            var ctl = Controller;
            var anim = Context.Anim;
            var vp = viewportNode.Value;
            if (ctl is null || anim is null || vp.IsNull) return null;
            for (int i = 0; i < RevealBands.Capacity; i++) anim.WhenSettled(vp, AnimEngine.RevealBandChannel(i), ctl.BandSettledActions[i]);
            return () => { for (int i = 0; i < RevealBands.Capacity; i++) anim.WhenSettled(vp, AnimEngine.RevealBandChannel(i), null); };
        },
        // keyed on the viewport too: the first render sees NodeHandle.Null (OnRealized fills it), and a remounted viewport
        // needs its callbacks re-registered under the new index/gen
        DepKey.From(HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Controller),
                                        viewportNode.Value.Raw.Index, viewportNode.Value.Raw.Gen)));

        // Arm / move / clear the bands after the changed item model has reconciled and laid out, but before paint: an
        // expanding band therefore starts at 0 instead of flashing once at full height. A committed collapse's band stopped
        // presenting at 6.3 of the frame its rows left the model (CommitBandImpl, the zero-delta handoff); here its slot is
        // only released.
        UseLayoutEffect(() =>
        {
            if (Controller is not { } ctl || Context.Anim is not { } anim) return;
            var viewport = viewportNode.Value;
            if (viewport.IsNull) return;
            ctl.ObservedCount = count;
            var resolve = Disclosure?.ResolveRange;
            for (int slot = 0; slot < ctl.Bands.Length; slot++)
            {
                if (ctl.Bands[slot] is not { } band) continue;
                if (band.Phase == ItemRevealPhase.Committed)
                {
                    if (!ItemsViewController.BandGone(band, count, disclosureSourceVer, resolve)) continue;
                    anim.ClearRevealBand(viewport, slot);
                    ctl.BandCleared(slot, count);
                    continue;
                }
                ItemDisclosureRange range = resolve?.Invoke(band.Range.Key) ?? band.Range;
                if (range.FirstIndex < 0 || range.Count <= 0 || range.FirstIndex + range.Count > count)
                {
                    if (band.Phase == ItemRevealPhase.Pending) { anim.ClearRevealBand(viewport, slot); ctl.BandFailed(slot, count); }
                    continue;
                }
                if (band.Phase == ItemRevealPhase.Running)
                {
                    if (range != band.Range) { band.Range = range; anim.SetRevealBandRange(viewport, slot, range.FirstIndex, range.Count); }
                    continue;
                }
                band.Range = range;
                if (anim.BeginRevealBand(viewport, slot, range.FirstIndex, range.Count, band.Direction == ItemDisclosureDirection.Expand))
                    ctl.BandArmed(slot, count);
                else
                {
                    anim.ClearRevealBand(viewport, slot);
                    ctl.BandFailed(slot, count);
                }
            }
        }, DepKey.From(HashCode.Combine(disclosureVer, disclosureSourceVer, count)));

        // A count shrink can strand `current` past the new end: nothing else re-targets it (its writers are the key,
        // pointer and focus paths), so Up/Down would step from a phantom index (StepEnabled stays put, the key is still
        // Handled), the RenderItem roving tab stop would name no realized container (Tab skips the list), and
        // CurrentItemIndex would hand the app an out-of-range index. Re-target it onto the last focusable item (−1 when
        // none) on the render that first observes the smaller count; a write here is an effect, never a render write.
        UseLayoutEffect(() =>
        {
            if (current.Peek() >= count) current.Value = FirstEnabled(count - 1, -1);
        }, DepKey.From(count));

        // Post-layout: focus the (now realized) keyboard-current container so the engine ring lands on it. Keyed on
        // (cur, focusTick): RenderItem mode re-renders on every current move (cur changes); bound mode renders only on
        // a focusTick wake (MoveCurrent/FollowTabStop's deferred path), and `cur` alone could repeat an old key there.
        UseLayoutEffect(() =>
        {
            int target = pendingFocus.Value;
            if (target >= 0) { pendingFocus.Value = -1; FocusIndex(target, visual: true); }
        }, DepKey.From(cur, focusTickVer));

        // Bound mode: the IN-PLACE roving tab stop for every current move. A SIGNAL effect (eager, re-runs inside the
        // flush on each `current` write) because Render no longer subscribes `current` in bound mode — a post-layout
        // effect keyed on a render's `cur` would never re-run for a move that renders nothing. Its body freezes at
        // mount, so it calls through `tabStopFollow` (refreshed below every render) to reach the latest helpers. The
        // run is allocation-free: Effect re-runs its cached body delegate, and FollowTabStop only toggles scene flags.
        tabStopFollow.Value = BoundMode ? FollowTabStop : null;
        UseSignalEffect(() =>
        {
            int c = current.Value;                         // subscribe — every current write re-runs this
            if (c >= 0) tabStopFollow.Value?.Invoke(c);
        });

        // Bound mode: re-place the stop when its item enters or leaves the realized window or its slot rebinds (scroll
        // recycle, a parked slot re-taken, a data-shift remap) — otherwise the flags ride the slot to whatever item it
        // shows next while the re-realized current item gets none. The VirtualListEl lifecycle hooks fire INSIDE realize
        // and only bump `tabStopResync`; this effect runs in the post-realize reactive flush, once FirstRealized and the
        // child order are final. Allocation-free: scene flag writes only.
        tabStopPlace.Value = BoundMode ? SetSlotTabStop : null;
        UseSignalEffect(() =>
        {
            _ = tabStopResync.Value;                       // subscribe — bumped by the window/rebind hooks
            tabStopPlace.Value?.Invoke(lastTabStop.Value);
        });

        // Bound mode: move the single roving tab stop to the keyboard-current slot IN PLACE (no re-render). RenderItem
        // mode bakes the tab stop into each container via isTabStop at build time; bound slots are built once, so the
        // stop is moved imperatively by toggling the old/new current slot's focusability flags post-layout. This
        // render-keyed pass covers the mount fallback (no current yet) and the deferred wake (a current move whose
        // slot was not realized when the signal effect above ran); the steady per-move path is that signal effect.
        UseLayoutEffect(() =>
        {
            if (!BoundMode) return;
            // The roving stop follows the keyboard-current item; with none yet, fall back so Tab can still ENTER the list
            // (the selected item in Single mode — the GettingFocus redirect — else the first item, realized at the top on
            // a fresh mount). An off-screen fallback simply finds no realized node and no-ops.
            int stop = cur >= 0 ? cur
                     : count == 0 ? -1
                     : SelectionMode == ItemsSelectionMode.Single && model.FirstSelectedIndex >= 0 ? model.FirstSelectedIndex : 0;
            if (lastTabStop.Value == stop) return;
            SetSlotTabStop(stop);
        }, DepKey.From(cur, focusTickVer));

        // ── reorder displacement seed (the WinUI "siblings part to make room" over the positional recycler) ──────────
        // Edge-triggered on DisplacementVersion (NOT per frame): the owner bumps it on each drag-delta/dwell-commit — the
        // WinUI MoveItemsForLiveReorder-on-timer cadence. The effect walks the REALIZED window and seeds each row's
        // AnimEngine TranslateX/Y track to its target displacement (in DIP), reading the row's CURRENT translate as the
        // animation start so a retarget is velocity-continuous. The track (not BoxEl.OffsetX/Y) owns the channel, so the
        // displacement survives every reconcile (ApplyBox only writes LocalTransform from a NON-ZERO static offset,
        // Reconciler.cs:935-947 — the rows carry none, so the AnimEngine track is never clobbered). NOTE: there is no
        // per-realize hook — the pass runs ONLY on this effect's own edge (dispVer/insertionVer), so a row recycled into
        // the window mid-gap keeps whatever translate its slot carried until the next bump. That is also why the reset
        // must be latched: see DisplacementEngaged below. The seed goes through AnimEngine.SeedValue under the
        // host-owned MotionTok.ItemPlacement token, so the ENGINE owns the dynamics and the reduced-motion policy; this
        // body is cold/edge-triggered, never a frame phase.
        UseLayoutEffect(() =>
        {
            var ins = insertion;
            // A configured insertion OWNS the displacement while its gap is open; the external ReorderOptions provider
            // (the non-insertion consumers) keeps working untouched otherwise. Virtual removal also drives a per-row
            // OPACITY seed — a same-list source is "in the chip", so it must HIDE, not merely dim (design ruling (a)).
            var disp = ins is { Active: true } ? ins.Displacement : ItemDisplacement;
            bool insHides = ins is not null && (ins.HidesSources || ins.OpacityEngaged);
            // The DISPLACEMENT channel's own latch, symmetric with the opacity one. A gap that moved rows owes them a
            // write back to (0,0) on its CLOSE edge, and the close edge is exactly the pass where `disp` has already
            // gone null (the plan cleared) — so keying the early-out on opacity facts alone strands every displaced row
            // at +GapExtent forever whenever nothing HID (a cross-list copy, or any owner that wires only
            // DisplacementVersion). The seed loop latches this on and the reset pass latches it back off.
            bool insEngaged = insHides || (ins is not null && ins.DisplacementEngaged);
            var anim = Context.Anim;
            if (anim is null || sceneRef is null) return;
            var motion = DisplacementMotion;           // one token read per bump (readonly POD — no per-row resolve, no alloc)
            // ENTRANCE seeds (the owner's FLIP/fade choreography) belong to exactly ONE DisplacementVersion bump: the
            // write that filled them. An insertion gap open/retarget/clear re-runs this effect on its OWN channel, and
            // replaying a spent choreography there is a phantom half-fade on rows that never moved (A8). Gate them on
            // the entrance channel's own edge — the app no longer has to hand-guard a shared bus.
            bool entranceEdge = lastEntranceVer.Value != dispVer;
            lastEntranceVer.Value = dispVer;
            var flip = entranceEdge ? ItemFlipFrom : null;   // optional FLIP start override (data-reorder glide)
            var fade = entranceEdge ? ItemFadeFrom : null;   // optional opacity seed + stagger delay (added-row ease-in)
            var lead = entranceEdge ? ItemDelayMs : null;     // optional delay of a glide with no fade (it waits for the rows leaving)
            if (disp is null && !insEngaged && flip is null && fade is null) return;
            var vp = viewportNode.Value;
            if (vp.IsNull || !sceneRef.IsLive(vp)) return;
            int dragged = DraggedSlot?.Peek() ?? -1;   // resting index whose translate DragController owns (skip the seed)

            NodeHandle first; int restingBase, prefix;
            if (sceneRef.TryGetScroll(vp, out var sc))
            {
                // Canonical realized-ordinal → item mapping (FlexLayout.VirtualIndex): the sticky persistent prefix
                // occupies the LEADING ordinals 1:1 and the recyclable window starts after it. A flat
                // FirstRealized + ord displaces the wrong rows entirely once a prefix exists (the sticky hero moves).
                prefix = Math.Clamp(sc.PersistentPrefixCount, 0, sc.ItemCount);
                restingBase = sc.FirstRealized;
                first = sceneRef.FirstChild(sc.ContentNode);
            }
            else
            {
                prefix = 0; restingBase = 0;           // non-virtual fallback (Wrap/Inline): ord == index
                first = sceneRef.FirstChild(vp);
            }

            var n = first;
            bool anyHidden = false, anyMoved = false;
            for (int ord = 0; !n.IsNull && sceneRef.IsLive(n); ord++, n = sceneRef.NextSibling(n))
            {
                int item = ord < prefix ? ord : restingBase + ord - prefix;
                // Skip the pointer-dragged ghost UNCONDITIONALLY. Its translate is owned by DragController, which
                // re-asserts it every move; OffsetFor(dragged)==0 does NOT make the seed a no-op here, because `fromY`
                // below is the LIVE drag translate, so |0 − fromY| > eps fires a Replace TranslateY track that fights
                // DragController for the node: AnimEngine.Tick folds it absolutely and overwrites the drag translate,
                // then DragController.RetargetFromRest double-counts the stomped origin per frame into an unbounded
                // runaway (the ghost flies off the page). The scene's DragGhost flag is the ground truth (set by
                // DragController.Promote/ApplyPresented), so this holds even when DraggedSlot is unwired (every preset
                // currently leaves it null) or its index doesn't align with the realized window.
                if ((sceneRef.Flags(n) & NodeFlags.DragGhost) != 0 || item == dragged) continue;
                (float dx, float dy) = disp is null ? (0f, 0f) : disp(item);   // (0,0) for non-displaced items
                anyMoved |= dx != 0f || dy != 0f;      // latch: this pass parted rows, so the close edge owes them a reset
                var fd = fade?.Invoke(item);           // opacity seed (from→1) + the row's stagger delay
                float delay = fd?.delayMs ?? lead?.Invoke(item) ?? 0f;
                ref NodePaint p = ref sceneRef.Paint(n);
                var f = flip?.Invoke(item);            // FLIP "first": start from the OLD visual position, not the live translate
                // The FLIP offset is ADDED to the row's live translate: a slot follows its item, so a second change landing mid-glide
                // continues from where the row is drawn instead of restarting from its resting place (a row at rest carries 0).
                float liveX = p.LocalTransform.Dx, liveY = p.LocalTransform.Dy;
                float? flipX = f is { } fx ? fx.dx + liveX : null, flipY = f is { } fy ? fy.dy + liveY : null;
                float fromX = flipX ?? liveX, fromY = flipY ?? liveY;   // deadband reference
                // `from:` is supplied ONLY for the FLIP override; null lets SeedValue read the row's LIVE value, which on
                // an in-flight placement row is a velocity-continuous retarget instead of a restart (the drag cadence
                // wants exactly that, and it equals `fromX/fromY` when the row is at rest).
                if (MathF.Abs(dx - fromX) > DisplacementEpsilon)
                    anim.SeedValue(n, AnimChannel.TranslateX, dx, in motion, from: flipX, delayMs: delay);
                if (MathF.Abs(dy - fromY) > DisplacementEpsilon)
                    anim.SeedValue(n, AnimChannel.TranslateY, dy, in motion, from: flipY, delayMs: delay);
                if (fd is { } o)
                    anim.SeedValue(n, AnimChannel.Opacity, 1f, in motion, from: o.from, delayMs: o.delayMs);
                if (!insHides) continue;
                // Virtual removal: hide the dragged rows, restore everyone else. Written through the SAME seed so it
                // survives recycling and so the restore is a glide, not a pop, when the gesture ends.
                float opacity = ins!.IsDraggedSource(item) ? 0f : 1f;
                if (opacity <= 0f) anyHidden = true;
                if (MathF.Abs(opacity - p.Opacity) > 0.01f)
                    anim.SeedValue(n, AnimChannel.Opacity, opacity, in motion, delayMs: delay);
            }
            if (ins is not null) { ins.OpacityEngaged = anyHidden; ins.DisplacementEngaged = anyMoved; }
        }, HashCode.Combine(dispVer, insertionVer));

        // ── item template: content wrapped in the WinUI ItemContainer chrome (or the L4 skin's chrome) ──
        bool multi = SelectionMode == ItemsSelectionMode.Multiple;
        Func<int, Element> content = ItemTemplate ?? DefaultTile;
        // Selector-preset chrome: a custom ContainerFactory wins; else pick a built-in SelectorVisuals builder by the
        // Selector field. Border ⇒ null ⇒ the existing ItemContainer.Build branch below (the default; keeps cp1.b +
        // the e11virt.11-18 ItemContainer pins untouched). The SelectorVisuals builders take `in ItemChromeState` (an
        // additive, readonly-passed shape, SelectorVisuals.cs), so each preset is bridged through a capture-free lambda
        // to the by-value ItemContainerFactory delegate — the compiler caches these as static singletons (zero per-render
        // alloc; the closures capture nothing).
        // NOTE: the public ItemContainerFactory delegate has a FIXED signature with NO PartDelta param, so it can't
        // carry a per-item delta. To keep that delegate untouched while still routing PartDelta to the BUILT-IN
        // presets, containerTemplate (below) calls the SelectorVisuals builder DIRECTLY with `in delta` whenever a
        // built-in Selector is active (ContainerFactory is null && Selector != Border); the `skin` indirection is used
        // ONLY for a custom ContainerFactory (whose author reads ItemChromeState itself — no delta routing). The Border
        // default flows the delta through ItemContainer.Build's partDelta: param.
        ItemContainerFactory? skin = ContainerFactory ?? Selector switch
        {
            SelectorVisual.AccentPill => (i, c, st, oi, of) => SelectorVisuals.AccentPill(i, c, in st, oi, of),
            SelectorVisual.Check      => (i, c, st, oi, of) => SelectorVisuals.Check(i, c, in st, oi, of),
            SelectorVisual.FullRow    => (i, c, st, oi, of) => SelectorVisuals.FullRow(i, c, in st, oi, of),
            SelectorVisual.None       => (i, c, st, oi, of) => SelectorVisuals.None(i, c, in st, oi, of),
            _                         => (ItemContainerFactory?)null,   // Border ⇒ keep the ItemContainer.Build path below
        };
        // True ⇒ a built-in SelectorVisuals preset is active (NOT a custom ContainerFactory, NOT Border) — the delta is
        // routed by a direct builder call in containerTemplate so it lands on the preset chrome.
        bool builtInSelector = ContainerFactory is null && Selector != SelectorVisual.Border;

        // TabNavigation="Once" (ItemsView.xaml:7): the view exposes ONE tab stop — the keyboard-current container.
        // Tab-in with no current lands on the selected item when SelectionMode is Single (the GettingFocus redirect
        // conditions, ItemsViewInteractions.cpp:662-684), else on the first focusable item (GetCornerFocusableItem,
        // cpp:705-710). Implemented as a roving TabStop (the RadioButtons IsTabStop pattern).
        int tabStop = cur;
        if (tabStop < 0 && SelectionMode == ItemsSelectionMode.Single)
        {
            int sel = model.FirstSelectedIndex;
            if (sel >= 0 && sel < count && ItemEnabled(sel)) tabStop = sel;
        }
        if (tabStop < 0) tabStop = FirstEnabled(0, +1);

        Func<int, ItemChromeState, PartDelta>? partDelta = PartDelta;
        Func<int, Element> containerTemplate = i =>
        {
            bool selected = model.IsSelected(i);
            bool enabled = IsItemEnabled?.Invoke(i) ?? true;
            var state = new ItemChromeState(selected, enabled, multi, multi && selected, i == cur);
            // Per-item VARIATION resolved ONCE per realized item (cold realize edge, never a frame phase) and passed BY
            // VALUE into the selector builder / ItemContainer. None ⇒ every `?? default` fallback preserves the preset
            // EXACTLY (so a null PartDelta is byte-for-byte the prior behavior). The Func must be pure-value.
            var delta = partDelta?.Invoke(i, state) ?? FluentGpu.Controls.PartDelta.None;
            // RESIDUAL (documented per S1b orders): these two closures allocate per realized item. The mechanically-
            // correct per-SLOT pool (grow-only, indexed by realize ORD so the SAME callback objects survive recycling)
            // is NOT installable in this pass — VirtualListEl.RenderItem is called with the ABSOLUTE item index and the
            // viewport ScrollState.FirstRealized is still the PREVIOUS window's value at call time (Reconciler
            // RealizeWindow writes FirstRealized AFTER the RenderItem build loop), and overlap-reuse skips RenderItem
            // entirely (Reconciler.cs:555) — so no reliable realize-ord is available to key a bounded pool without an
            // engine change. The C6 recycle shape-hash guard + the S3 steady-scroll HotPhaseAllocBytes==0 check reveal
            // whether closing this residual is required; pool here once an ord seam exists.
            Action<ItemContainerTrigger, KeyModifiers> interact = (t, m) => OnItemInteraction(i, t, m);
            Action<bool> focusChanged = got => { if (got && current.Peek() != i) current.Value = i; };
            // Built-in preset: call the SelectorVisuals builder DIRECTLY with `in delta` (the public ItemContainerFactory
            // delegate carries no delta — see the `skin` note above). Custom ContainerFactory: route through `skin`
            // (its author reads ItemChromeState itself; no delta). Border default: ItemContainer.Build with partDelta:.
            if (builtInSelector)
                return Selector switch
                {
                    SelectorVisual.AccentPill => SelectorVisuals.AccentPill(i, content(i), in state, interact, focusChanged, in delta),
                    SelectorVisual.Check      => SelectorVisuals.Check(i, content(i), in state, interact, focusChanged, in delta),
                    SelectorVisual.FullRow    => SelectorVisuals.FullRow(i, content(i), in state, interact, focusChanged, in delta),
                    SelectorVisual.None       => SelectorVisuals.None(i, content(i), in state, interact, focusChanged, in delta),
                    _                         => SelectorVisuals.None(i, content(i), in state, interact, focusChanged, in delta),
                };
            return skin is not null
                ? skin(i, content(i), state, interact, focusChanged)
                : ItemContainer.Build(
                    content(i),
                    isSelected: selected,
                    onInteraction: interact,
                    isEnabled: enabled,
                    showSelectionCheckbox: multi,
                    isChecked: multi && selected,
                    onFocusChanged: focusChanged,
                    isTabStop: i == tabStop,
                    partDelta: delta);
        };

        // ItemTransitionProvider (ItemsView.idl:45 → the inner repeater, ItemsView.xaml:30): stamp the collection
        // transition onto each realized container root. The non-virtual fallback (BuildNonVirtualList) wraps the
        // same way for its own child list.
        Func<int, Element> realizeTemplate = Transition is { } tr
            ? WrapTransition(containerTemplate, tr.ToSpec())
            : containerTemplate;

        // Bound (signals-first) realize: build the row ONCE per slot from a RowScope of per-row read-signals (the index
        // SIGNAL + IsSelected/IsCurrent/IsEnabled predicates + the interaction/focus callbacks). A recycle/selection is
        // then a signal write into existing slots — no row rebuild, no remount, no Enter replay (the flash fix).
        Func<IReadSignal<int>, Element>? rowBind = null;
        Action<int>? onSlotWindow = null;
        Action<int, int>? onSlotRebind = null;
        // EP6: with live BoundListProps the template is the props' (latest write) and the stamp is read here, so a stamp change -
        // and only a stamp change - re-renders the view and reaches the reconciler as VirtualListEl.TemplateStamp.
        Func<RowScope, Element>? boundTemplate = RowTemplate;
        int templateStamp = 0;
        if (BoundMode && _boundProps is not null)
        {
            templateStamp = _boundStamp!.Value;
            boundTemplate = _buildBoundRow ??= BuildBoundRow;
        }
        if (BoundMode && boundTemplate is { } rowTpl)
        {
            // The tab-stop re-sync triggers: the stop's item entering/leaving the window, or a rebind onto/off it.
            onSlotWindow = index =>
            {
                if (index == lastTabStop.Value) tabStopResync.Value = tabStopResync.Peek() + 1;
            };
            onSlotRebind = (previous, next) =>
            {
                int stop = lastTabStop.Value;
                if (previous == stop || next == stop) tabStopResync.Value = tabStopResync.Peek() + 1;
            };
            rowBind = index =>
            {
                // Created ONCE per slot (RealizeBoundWindow invokes rowBind only while growing slots), retained by the
                // slot's bind effects, disposed with the slot. The predicates read model.Version/current + the index
                // signal, so a selection/current change OR a recycle re-fires exactly the binds that read them — with
                // NO Memo (Memo.OnStale propagates eagerly, so it adds no dedup over a thunk, only lifetime coupling).
                Func<bool> isSelected = () => { _ = model.Version.Value; return model.IsSelected(index.Value); };
                Func<bool> isCurrent = () => current.Value == index.Value;
                Func<bool> isEnabled = IsItemEnabled is null ? static () => true : () => IsItemEnabled(index.Value);
                Action<ItemContainerTrigger, KeyModifiers> interact = (t, m) => OnItemInteraction(index.Value, t, m);
                // E1 — the slot's focus fact (RowScope.IsFocused), born WITH the slot: one signal per persistent slot,
                // nothing per rebind. Written from the slot root's own focus edge, beside the keyboard-current update;
                // `focusedSlot` remembers which slot took the last edge so FocusIndex can re-stamp a slot that recycled
                // while focused (see SlotFocus / FocusIndex).
                var focus = new SlotFocus(index);
                Action<bool> focusChanged = got =>
                {
                    focus.Edge(got);
                    if (got) focusedSlot.Value = focus;
                    else if (ReferenceEquals(focusedSlot.Value, focus)) focusedSlot.Value = null;
                    if (got && current.Peek() != index.Value) current.Value = index.Value;
                };
                return rowTpl(new RowScope(index, isSelected, isCurrent, isEnabled, interact, focusChanged)
                    { Runtime = Context.Runtime, IsFocused = focus });
            };
        }

        // #16 RepaintBoundary: isolate each realized item container's layout/paint (IsolateLayout + ClipToBounds) so an
        // item's internal invalidation can't escape to relayout the whole list. Applied to the virtual realize paths.
        if (RepaintBoundary)
        {
            if (rowBind is { } rb)
                rowBind = i => { var e = rb(i); return e.Is(out BoxEl b) ? b with { IsolateLayout = true, ClipToBounds = true } : e; };
            var rt = realizeTemplate;
            realizeTemplate = i => { var e = rt(i); return e.Is(out BoxEl b) ? b with { IsolateLayout = true, ClipToBounds = true } : e; };
        }

        // Wheel line-height hint (ScrollState.LineDip, S6): a fixed main-axis pitch is one Windows "line" — a stack
        // row's extent, a grid row's height plus its gap; measured/custom layouts carry no hint (viewport rule).
        float lineDip = spec.Kind switch
        {
            RepeatKind.Stack when spec.Extent > 0f => spec.Extent,
            RepeatKind.Grid when spec.Extent > 0f => spec.Extent + spec.EffectiveRowGap,
            _ => 0f,
        };

        Element itemsHost = rowBind is not null && layout is not null
            // Bound slots: the RowBind path (RealizeBoundWindow) — persistent rows, recycle by index-signal write.
            ? new VirtualListEl
            {
                ItemCount = count,
                ItemLayout = layout,
                RowBind = rowBind,
                TemplateStamp = templateStamp,
                PersistentPrefixCount = PersistentPrefixCount,
                MeasureAll = MeasureAll,
                ContentType = ContentType,       // #16 recycle-pool discriminator (bound path)
                KeepAlive = KeepAlive,           // #5 keep-alive-but-hidden bucket (bound path)
                Horizontal = horizontal,
                EdgeCues = EdgeCues,
                AutoEdgeFade = AutoEdgeFade,
                AutoEdgeFadeBand = AutoEdgeFadeBand,
                SuppressScrollBar = SuppressScrollBar,
                ScrollKey = ScrollKey,
                Handle = Handle ?? ownHandle,
                ScrollLineDip = lineDip,
                ItemClipTopInset = ItemClipTopInsetSource?.Value ?? ItemClipTopInset,
                ItemClipTopFadeBand = ItemClipTopFadeBand,
                OnVisibleRange = OnVisibleRange,   // viewport-driven hydration (realized-window change)
                Snap = Snap,
                Grow = Grow,
                OnRealized = h => viewportNode.Value = h,
                EntranceGroup = true,   // a navigation entrance staggers the realized items the viewport shows (WinUI ListView/GridView)
                OnItemPrepared = onSlotWindow,     // bound roving tab stop re-sync (window enter/leave + rebind)
                OnItemClearing = onSlotWindow,
                OnItemIndexChanged = onSlotRebind,
            }
            : layout is not null
            ? new VirtualListEl
            {
                ItemCount = count,
                ItemLayout = layout,
                RenderItem = realizeTemplate,
                KeyOf = KeyOf,
                MeasureAll = MeasureAll,
                Horizontal = horizontal,
                EdgeCues = EdgeCues,
                AutoEdgeFade = AutoEdgeFade,
                AutoEdgeFadeBand = AutoEdgeFadeBand,
                SuppressScrollBar = SuppressScrollBar,
                ScrollKey = ScrollKey,
                Handle = Handle ?? ownHandle,
                ScrollLineDip = lineDip,
                ItemClipTopInset = ItemClipTopInsetSource?.Value ?? ItemClipTopInset,
                ItemClipTopFadeBand = ItemClipTopFadeBand,
                OnVisibleRange = OnVisibleRange,   // viewport-driven hydration (realized-window change)
                Snap = Snap,
                // Grow rides through to the viewport: 1 = fill the parent (hard viewport, never content-measured);
                // 0 = natural — FlexLayout.MeasureViewport sizes a non-flexing viewport to the layout's ContentExtent
                // (the gallery card shape; D1).
                Grow = Grow,
                OnRealized = h => viewportNode.Value = h,
                EntranceGroup = true,   // a navigation entrance staggers the realized items the viewport shows (WinUI ListView/GridView)
            }
            // Wrap/Inline small-collection fallback (always a BoxEl) — capture the host box so FocusIndex can
            // walk its children (ord == index; no scroll state).
            : BuildNonVirtualList(count, containerTemplate, KeyOf, Transition, in spec)
                with { OnRealized = h => viewportNode.Value = h, EntranceGroup = true };

        // Declarative insertion: the view hosts its OWN drop surface — the list body, the in-gap preview and the
        // accent line stacked over one accepting target. Every consumer that sets Insertion gets the premiere
        // destination by declaration; a view without it is byte-identical to before (no wrapper node at all).
        // A leading bleed (ScrollOptions.LeadingBleed): the viewport reaches past the list's leading cross edge by a negative margin, so an item may
        // draw there; the list's box (and the drop surface below) stays where it was.
        bool bleed = false;
        if (LeadingBleed > 0f && itemsHost.Is(out VirtualListEl reach))
        {
            itemsHost = reach with { Margin = horizontal ? new Edges4(0f, -LeadingBleed, 0f, 0f) : new Edges4(-LeadingBleed, 0f, 0f, 0f) };
            bleed = true;
        }

        if (insertion is { } insHost)
        {
            Element[] cues = [Embed.Comp(() => new ItemsViewInsertionPreview(insHost)), insHost.Line()];
            itemsHost = new BoxEl
            {
                Key = "fg-insertion-host",
                // With a bleeding viewport the host leaves the clip to the viewport (which reaches past it) and clips the line and the preview in a layer
                // of their own: they, and the spotlight's window (the host's box), stay on the list's box.
                ZStack = true, Grow = Grow, Shrink = 1f, MinHeight = 0f, ClipToBounds = !bleed,
                DropTarget = insHost.Spec,
                OnRealized = insHost.Options.CrossInsets is null ? null : insHost.RealizeHost,
                Children = insHost.Options.CrossInsets is { } insets
                    ? [itemsHost, InsetCues(cues, horizontal, insets)]
                    : bleed
                        ? [itemsHost, new BoxEl { ZStack = true, ClipToBounds = true, HitTestVisible = false, Children = cues }]
                        : [itemsHost, cues[0], cues[1]],
            };
        }

        Element[] rootChildren = [itemsHost];

        return new BoxEl
        {
            // The root stacks along the LIST axis (D1 hygiene): a vertical view is a column so Grow distributes the
            // missing axis to the viewport; a horizontal shelf stays a row. Cross axis fills via the default stretch.
            Direction = horizontal ? (byte)0 : (byte)1,
            Grow = Grow,
            OnKeyDown = OnRootKey,      // bubbles up from the focused ItemContainer (dispatcher key routing)
            OnCharInput = OnRootChar,   // typeahead
            Children = rootChildren,
        };
    }

    private static BoxEl InsetCues(Element[] cues, bool horizontal, Func<(float Start, float End)> insets)
    {
        BoxEl Spacer(Func<float> size) => new()
        {
            Width = horizontal ? float.NaN : Prop.Of(size),
            Height = horizontal ? Prop.Of(size) : float.NaN,
            HitTestVisible = false,
        };
        return new BoxEl
        {
            Direction = horizontal ? (byte)1 : (byte)0, HitTestVisible = false,
            Children =
            [
                Spacer(() => insets().Start),
                new BoxEl { ZStack = true, Grow = 1f, Basis = 0f, MinWidth = 0f, MinHeight = 0f,
                    ClipToBounds = true, HitTestVisible = false, Children = cues },
                Spacer(() => insets().End),
            ],
        };
    }

    /// <summary>The legacy demo tile (label centered in the grid cell) — used when no <see cref="ItemTemplate"/> is set.</summary>
    private Element DefaultTile(int i)
        => new BoxEl
        {
            Grow = 1f,
            AlignItems = FlexAlign.Center,
            Justify = FlexJustify.Center,
            Children = [new TextEl(i < Items.Count ? Items[i] : string.Empty) { Size = 13f, Color = Tok.TextPrimary }],
        };

    /// <summary>Stamp the collection-transition spec onto each item ROOT (only a <see cref="BoxEl"/> can carry
    /// <c>Animate</c>; an explicit author spec wins) — the ItemTransitionProvider seam (ItemsView.idl:45) shared by
    /// both the virtual realize template and <see cref="BuildNonVirtualList"/>.</summary>
    private static Func<int, Element> WrapTransition(Func<int, Element> template, LayoutTransition spec)
        => i =>
        {
            var el = template(i);
            return el.Is(out BoxEl b) && b.Animate is null ? b with { Animate = spec } : el;
        };

    /// <summary>Wrap/Inline small-collection fallback (<see cref="RepeatKind.Wrap"/>/<see cref="RepeatKind.Inline"/>):
    /// build the WHOLE keyed child list up front (no virtualization/recycling — for small collections like a nav
    /// pane or a toolbar).</summary>
    private static BoxEl BuildNonVirtualList(int count, Func<int, Element> template, Func<int, string>? keyOf,
                                             ItemCollectionTransition? transition, in RepeatLayout spec)
    {
        Func<int, Element> tpl = transition is { } tr ? WrapTransition(template, tr.ToSpec()) : template;
        var children = count <= 0 ? [] : new Element[count];
        for (int i = 0; i < count; i++)
        {
            var el = tpl(i);
            children[i] = keyOf is null ? el : el with { Key = keyOf(i) };
        }
        return spec.Kind == RepeatKind.Wrap
            ? new BoxEl { Direction = 0, Wrap = true, Gap = spec.Gap, Children = children }
            : new BoxEl { Direction = spec.Horizontal ? (byte)0 : (byte)1, Gap = spec.Gap, Children = children };
    }
}

/// <summary>
/// THE framework-owned sortable core behind <see cref="InsertionOptions"/> — everything a live insertion needs, driven
/// entirely from the view's OWN geometry. It owns the <see cref="DropTargetSpec"/>, resolves the slot through
/// <see cref="SortableMath"/> against the virtual layout's MEASURED bands, publishes the reflow plan (one
/// <see cref="InsertionPlan"/>, so gap and preview can never disagree), and runs the drop/teardown lifecycle
/// (epoch-gated commit, optimistic-membership handoff, unconditional clear on a refusal or a dead viewport).
/// <para>Steady-state cost per pointer move: no allocation — the source-index buffer is grow-only and every geometry
/// query is arithmetic over the layout seam.</para>
/// </summary>
internal sealed class ItemsViewInsertion
{
    internal const float LineThickness = 2f;      // researched insertion cue: a 2px accent line…
    internal const float TerminalDot = 8f;        // …with an 8px terminal dot at its leading end (colourblind-legible)

    /// <summary>Bumped whenever the published plan changes — the ItemsView subscribes, so the displacement seed and the
    /// in-gap preview both re-run on exactly the same edge (the two can never show different slots).</summary>
    internal readonly Signal<int> Version = new(0);
    /// <summary>Viewport-space main-axis position of the gap's leading edge (a bound transform, not a re-render).</summary>
    internal readonly Signal<float> Offset = new(0f);
    internal readonly Signal<int> SlotSignal = new(-1);

    /// <summary>The ItemsView displacement provider while a gap is open (one delegate, bound once — the seed loop
    /// calls it per realized row and must not allocate).</summary>
    internal readonly Func<int, (float dx, float dy)> Displacement;

    internal readonly InsertionOptions Options;
    internal readonly DropTargetSpec Spec;

    internal SceneStore? Scene;
    internal IVirtualLayout? Layout;
    internal Func<NodeHandle>? ViewportOf;
    internal Action<Action>? Post;
    internal bool Horizontal;
    internal int ItemCount;
    internal int Prefix;
    internal float FallbackExtent = ItemsView.ListItemExtent;
    /// <summary>Latched by the displacement seed: source rows are currently hidden, so the next pass must run even
    /// after the gesture ends (to animate them back to full opacity).</summary>
    internal bool OpacityEngaged;
    /// <summary>Latched by the displacement seed (mirror of <see cref="OpacityEngaged"/>): rows are currently parted by
    /// the gap, so the next pass must run even once the plan is gone — that pass is the one that writes them back to
    /// (0,0). Without it a gap that hid nothing (a cross-list copy; an owner wiring only <c>DisplacementVersion</c>)
    /// closes with its rows stranded at +GapExtent, overlapping the rows below and leaving a blank band.</summary>
    internal bool DisplacementEngaged;

    private int[] _sources = [];
    private int _sourceCount;
    private object? _payload;
    private InsertionPlan _plan;
    private NodeHandle _dragSource;
    private NodeHandle _host;

    // Gesture-local policy snapshot. A re-render mid-drag (a live membership push, a breakpoint cross, a sort change)
    // must not move the range the user is aiming at out from under the pointer. The GEOMETRY is read live instead —
    // it comes from the layout seam, which is self-consistent by construction.
    private bool _gesture;
    private int _gFirst, _gCount;
    private bool _gSameList;

    // Commit / optimistic-membership handoff.
    private object? _membershipToken, _commitBaseline;
    private int _commitEpoch;
    private bool _awaiting, _landedPending;
    private int _landedSlot, _landedCount;

    internal ItemsViewInsertion(InsertionOptions options)
    {
        Options = options;
        Displacement = DisplacementForItem;
        Spec = new DropTargetSpec(options.AcceptKinds, Enter, Over, Leave, Drop)
        {
            CanAccept = s => Accepts(s.Payload),
            VisualPolicy = options.VisualPolicy,
            SpotlightWhen = options.SpotlightWhen,
            Transparent = options.Transparent is not null || options.CrossInsets is not null ? Skips : null,
            RefusalCaption = options.RefusalCaption is { } why ? s => why(s.Payload) : null,
        };
    }

    internal void RealizeHost(NodeHandle host) => _host = host;

    private bool Skips(DragSession session)
    {
        if (Options.Transparent?.Invoke(session.Payload) == true) return true;
        if (Options.CrossInsets is not { } insets || Scene is not { } scene || !scene.IsLive(_host)) return false;
        var (start, end) = insets();
        var bounds = scene.AbsoluteRect(_host);
        float cross = Horizontal ? session.Position.Y - bounds.Y : session.Position.X - bounds.X;
        float extent = Horizontal ? bounds.H : bounds.W;
        return cross < start || cross >= extent - end;
    }

    internal bool Active => _plan.IsActive;
    internal bool HidesSources => _plan.IsActive && _plan.SameList && _sourceCount > 0;
    internal ReadOnlySpan<int> Sources => _sources.AsSpan(0, _sourceCount);
    internal bool IsDraggedSource(int item) => _plan.IsHiddenSource(item, Sources);

    /// <summary>The owner's optimistic-membership edge (see <see cref="ItemsViewController.ObserveInsertionMembership"/>):
    /// a NEW snapshot means the real list accepted the mutation, so the temporary gap can close into its FLIP without a
    /// blank intermediate frame.</summary>
    internal void ObserveMembership(object token)
    {
        _membershipToken = token;
        if (!_awaiting || ReferenceEquals(_commitBaseline, token)) return;
        _awaiting = false;
        Clear(releaseOverride: false);   // deferred: the gesture already ended, and with it the controller's release
        FireLanded();
    }

    // ── drop-target lifecycle ───────────────────────────────────────────────────────────────────────

    private void Enter(DragSession s)
    {
        (_gFirst, _gCount) = ResolveRange();
        _gSameList = Options.IsSameList?.Invoke(s.Payload) ?? false;
        _gesture = true;
        Over(s);
    }

    private void Over(DragSession s)
    {
        if (!Accepts(s.Payload)) { Clear(); return; }
        var scene = Scene;
        var getVp = ViewportOf;
        if (scene is null || getVp is null) { Clear(); return; }
        var vp = getVp();
        // A dead / not-yet-realized viewport cannot place a slot. Tear the projection DOWN instead of bailing bare: a
        // plain return strands the last gap and its preview at a stale offset for the rest of the gesture (A6).
        if (vp.IsNull || !scene.IsLive(vp)) { Clear(); return; }

        float offset = 0f, cross = 0f;
        if (scene.TryGetScroll(vp, out var sc))
        {
            offset = Horizontal ? sc.OffsetX : sc.OffsetY;
            cross = Horizontal ? sc.ViewportH : sc.ViewportW;
        }
        (int first, int count) = _gesture ? (_gFirst, _gCount) : ResolveRange();
        float leading = LeadingOf(first, cross);
        float extent = RepresentativeExtent(first, count, cross);
        if (!(extent > 0f)) { Clear(); return; }

        var rect = scene.AbsoluteRect(vp);
        float pointer = Horizontal ? s.Position.X - rect.X : s.Position.Y - rect.Y;
        float contentOffset = pointer + offset;
        int slot = SlotAt(contentOffset, first, count, leading, extent, cross);

        bool same = _gesture ? _gSameList : Options.IsSameList?.Invoke(s.Payload) ?? false;
        bool payloadChanged = !ReferenceEquals(_payload, s.Payload);
        if (payloadChanged)
        {
            _payload = s.Payload;
            CaptureSources(s.Payload, same, first, count);
        }
        int dragged = same && _sourceCount > 0 ? _sourceCount
                    : Math.Max(1, Options.DraggedCount?.Invoke(s.Payload) ?? 1);

        var plan = SortableMath.Plan(first, count, slot, dragged, extent, same, Options.PreviewCap);
        var sources = Sources;
        Offset.Value = plan.PreviewY(leading, offset, sources);
        // The press-source row is the ONE node DragController also writes opacity on (Stationary dim). L1 Move runs
        // before this L2 Over in every dispatch path, so the hide lands last and wins for the frame; the anim seed in
        // the displacement pass covers the post-reconcile re-assert. Only a source INSIDE this viewport is ours —
        // a foreign session's source (or an external drag rooted at the scene root) must never be touched.
        _dragSource = Contains(scene, vp, s.Source) ? s.Source : NodeHandle.Null;
        HideDragSource(scene, plan.SameList && _sourceCount > 0);

        s.Effect = same ? DropEffect.Move : DropEffect.Copy;
        if (Options.Caption is { } caption) s.Caption = caption(s.Payload, slot);

        if (plan == _plan && !payloadChanged) return;
        _plan = plan;
        SlotSignal.Value = plan.IsActive ? slot : -1;
        Bump();
    }

    private void Leave(DragSession _)
    {
        _gesture = false;
        if (!_awaiting) Clear();
    }

    private void Drop(DragSession s)
    {
        var plan = _plan;
        object? payload = s.Payload;
        // Accept is answered against the gesture snapshot; the scope closes only afterwards.
        bool accepted = plan.IsActive && Accepts(payload) && Options.OnDeposit is not null;
        _gesture = false;
        if (!accepted) { Clear(); return; }

        _commitBaseline = _membershipToken;
        int epoch = ++_commitEpoch;
        _landedSlot = plan.Slot;
        _landedCount = plan.DraggedCount;
        var commit = Options.OnDeposit!(payload, plan.Slot);
        // Hold the gap open only while a commit that can still publish a membership snapshot is in flight — that
        // snapshot is the handoff edge ObserveMembership waits for. A commit that already resolved WITHOUT issuing a
        // mutation owns no handoff, so latching on it would strand the gap forever.
        _awaiting = !commit.IsCompletedSuccessfully || commit.Result;
        _landedPending = _awaiting;
        if (!_awaiting) Clear();
        _ = CompleteAsync(commit, epoch);
    }

    /// <summary>The teardown fallback. The fast path is <see cref="ObserveMembership"/> handing the gap to the real
    /// list; a commit that faults, or that the backend collapses without publishing, still ends the wait here.</summary>
    private async Task CompleteAsync(Task<bool> commit, int epoch)
    {
        bool ok = false;
        try { ok = await commit.ConfigureAwait(false); }
        catch { ok = false; }
        finally
        {
            void Finish()
            {
                if (epoch != _commitEpoch) return;
                if (!ok) _landedPending = false;
                if (_awaiting) { _awaiting = false; Clear(releaseOverride: false); }   // deferred — see ObserveMembership
                FireLanded();
            }
            var post = Post;
            if (post is null) Finish(); else post(Finish);
        }
    }

    private void FireLanded()
    {
        if (!_landedPending) return;
        _landedPending = false;
        Options.OnLanded?.Invoke(_landedSlot, _landedCount);
    }

    /// <param name="releaseOverride">Also release <c>SceneStore.DragSourceOpacityOverride</c>. False on the DEFERRED
    /// teardowns (a membership hand-off / a commit that completes after the gesture): by then the drag is over and the
    /// controller has already released the override, so a late write would clear the dim a NEWER drag is holding —
    /// strobing that gesture's press-source row back to 0.4 while its siblings stay hidden.</param>
    private void Clear(bool releaseOverride = true)
    {
        bool changed = _plan.IsActive || _payload is not null || _sourceCount != 0;
        if (HidesSources && Scene is { } scene) HideDragSource(scene, false, releaseOverride);
        _plan = default;
        _payload = null;
        _sourceCount = 0;
        _dragSource = NodeHandle.Null;
        if (SlotSignal.Peek() >= 0) SlotSignal.Value = -1;
        // Opacity/DisplacementEngaged force one more seed pass so hidden rows animate back to full opacity and parted
        // rows glide back to (0,0). Both latches clear themselves inside that pass.
        if (changed || OpacityEngaged || DisplacementEngaged) Bump();
    }

    private void Bump() => Version.Value = Version.Peek() + 1;

    // ── policy ──────────────────────────────────────────────────────────────────────────────────────

    private bool Accepts(object? payload) => Options.CanAccept?.Invoke(payload) ?? true;

    private (int First, int Count) ResolveRange()
    {
        int total = Math.Max(0, ItemCount);
        if (Options.Range?.Invoke() is { } r)
        {
            int f = Math.Clamp(r.First, 0, total);
            return (f, Math.Clamp(r.Count, 0, total - f));
        }
        int prefix = Math.Clamp(Prefix, 0, total);
        return (prefix, total - prefix);
    }

    private void CaptureSources(object? payload, bool sameList, int first, int count)
    {
        _sourceCount = 0;
        if (!sameList || Options.SourceIndices is not { } resolve) return;
        var list = resolve(payload);
        if (list is null || list.Count == 0) return;
        if (_sources.Length < list.Count)
        {
            int cap = _sources.Length > 0 ? _sources.Length : 8;
            while (cap < list.Count) cap *= 2;
            _sources = new int[cap];                       // grow-only: a gesture pays this at most once
        }
        int n = 0;
        for (int i = 0; i < list.Count; i++)
        {
            int display = list[i];
            if ((uint)display < (uint)count) _sources[n++] = first + display;   // → absolute item space
        }
        _sourceCount = SortableMath.Normalize(_sources.AsSpan(0, n), int.MaxValue);
    }

    // ── geometry (all read from the view's own layout seam — never an app estimate) ──────────────────

    /// <summary>MEASURED content-space offset of the first insertable item: with a hero + chrome persistent prefix
    /// that is the real height those two items measured, which is exactly what the app used to guess.</summary>
    private float LeadingOf(int first, float cross)
    {
        var layout = Layout;
        if (first <= 0) return 0f;
        if (layout is null) return first * FallbackExtent;
        if (first >= ItemCount) return layout.ContentExtent(Math.Max(0, ItemCount), cross);
        var r = layout.ItemRect(first, cross);
        return Horizontal ? r.X : r.Y;
    }

    private float RepresentativeExtent(int first, int count, float cross)
    {
        var layout = Layout;
        if (layout is null || count <= 0 || first >= ItemCount) return FallbackExtent;
        var r = layout.ItemRect(first, cross);
        float e = Horizontal ? r.W : r.H;
        return e > 0f ? e : FallbackExtent;
    }

    private int SlotAt(float contentOffset, int first, int count, float leading, float extent, float cross)
    {
        if (count <= 0) return 0;                          // empty list: slot 0 (the drop appends, never discards)
        // A MEASURED layout answers "which item's band holds this offset" in O(log n) — the exact fix for a variable
        // row (an open versions drawer) making a uniform-stride slot land rows off.
        if (Layout is IMeasuredVirtualLayout measured)
        {
            int index = Math.Clamp(measured.IndexAt(contentOffset, cross), first, first + count - 1);
            float start = measured.OffsetOf(index, cross);
            var band = Layout!.ItemRect(index, cross);
            return SortableMath.SlotFromBand(contentOffset, index - first, start,
                Horizontal ? band.W : band.H, count);
        }
        return SortableMath.SlotFromOffset(contentOffset, leading, extent, count);
    }

    private (float dx, float dy) DisplacementForItem(int item)
    {
        float d = _plan.DisplacementFor(item, Sources);
        return Horizontal ? (d, 0f) : (0f, d);
    }

    /// <summary>Is <paramref name="node"/> inside this view's viewport? (Bounded parent walk — the drag source of a
    /// FOREIGN session, or the scene root of an external drag, is not ours to dim.)</summary>
    private static bool Contains(SceneStore scene, NodeHandle viewport, NodeHandle node)
    {
        if (node.IsNull || viewport.IsNull || node == viewport || !scene.IsLive(node)) return false;
        var n = node;
        for (int depth = 0; depth < 64 && !n.IsNull; depth++)
        {
            n = scene.Parent(n);
            if (n == viewport) return true;
        }
        return false;
    }

    private void HideDragSource(SceneStore scene, bool hide, bool releaseOverride = true)
    {
        // The press-source row has TWO owners while a same-list insertion is open: this virtual removal (0 — the row is
        // "in the chip") and DragController's Stationary re-assert, which re-writes the source's authored dim on every
        // mid-drag reconcile, AFTER the frame's animation compose. Publish the hidden value as the drag's source-opacity
        // override so the re-assert agrees instead of strobing this one row back to 0.4 while its siblings stay hidden.
        // Written before the node guard: the teardown must release the override even when the row itself is gone.
        if (hide || releaseOverride) scene.DragSourceOpacityOverride = hide ? 0f : null;
        var node = _dragSource;
        if (node.IsNull || !scene.IsLive(node)) return;
        ref NodePaint p = ref scene.Paint(node);
        float target = hide ? 0f : 1f;
        if (!hide && p.Opacity >= 1f) return;
        if (hide && p.Opacity <= 0f) return;
        p.Opacity = target;
        scene.Mark(node, NodeFlags.PaintDirty);
    }

    // ── elements (the framework's own cue; the app supplies only the in-gap CONTENT) ─────────────────

    /// <summary>The 2px accent insertion line with its 8px terminal dot, positioned by a bound transform (no
    /// re-render per move) and faded out while no gap is open.</summary>
    internal Element Line()
    {
        var dot = new BoxEl
        {
            Key = "dot", Width = TerminalDot, Height = TerminalDot, Shrink = 0f,
            Corners = Radii.PillAll, Fill = Tok.AccentDefault,
        };
        var bar = new BoxEl
        {
            Key = "bar", Grow = 1f, Shrink = 1f,
            Width = Horizontal ? LineThickness : float.NaN,
            Height = Horizontal ? float.NaN : LineThickness,
            Fill = Tok.AccentDefault,
        };
        return new BoxEl
        {
            Key = "fg-insertion-line",
            Direction = Horizontal ? (byte)1 : (byte)0,
            AlignItems = FlexAlign.Center,
            Width = Horizontal ? TerminalDot : float.NaN,
            Height = Horizontal ? float.NaN : TerminalDot,
            Shrink = 0f, HitTestVisible = false,
            Opacity = Prop.Of(() => SlotSignal.Value >= 0 ? 1f : 0f),
            Transform = Prop.Of(LineTransform),
            Transition = MotionTok.ControlFaster,
            Children = [dot, bar],
        };
    }

    private Affine2D LineTransform()
    {
        float at = Offset.Value - TerminalDot * 0.5f;
        return Horizontal ? Affine2D.Translation(at, 0f) : Affine2D.Translation(0f, at);
    }

    internal InsertionPlan PlanPeek => _plan;
    internal object? PayloadPeek => _payload;
}

/// <summary>The in-gap preview host: the framework owns the gap's SIZE and POSITION; the app's
/// <see cref="InsertionOptions.GapPreview"/> owns the cards drawn in it. The idle branch keeps the SAME key as the
/// active one — an unkeyed idle box against a keyed active one remounts the subtree on every open and close (A13).
/// <para>BOTH branches declare the SAME BOUND <c>Transform</c>, and that is load-bearing, not tidiness: a binding is
/// created only at MOUNT (<c>Reconciler.BindNode</c>; a re-render re-wires it only bound→bound), and the shared key
/// makes this node's reuse permanent — so an idle branch that omitted the binding (a static↔bound flip) left it never
/// wired, <c>LocalTransform</c> stuck at identity, and the gap-sized card arranged at the ZStack's top-left
/// (viewport y = 0) while the line and the gap sat at the real slot (B1; the engine's own DEBUG <c>[bindcontract]</c>
/// tripwire names this defect class). The thunk is a method group that reads <c>Horizontal</c> and the slot LIVE, so
/// the binding tracks them between this component's renders (a render-time local captured in a lambda would only
/// refresh when this component re-renders).</para></summary>
internal sealed class ItemsViewInsertionPreview : Component
{
    private readonly ItemsViewInsertion _owner;
    public ItemsViewInsertionPreview(ItemsViewInsertion owner) => _owner = owner;

    public override Element Render()
    {
        _ = _owner.Version.Value;                          // the ONE re-render edge (same edge the gap displacement uses)
        var plan = _owner.PlanPeek;
        var payload = _owner.PayloadPeek;
        var template = _owner.Options.GapPreview;
        if (!plan.IsActive || payload is null || template is null)
            return new BoxEl
            {
                Key = "fg-insertion-preview", Height = 0f, Shrink = 0f, HitTestVisible = false,
                Transform = Prop.Of(PreviewTransform),
            };

        bool horizontal = _owner.Horizontal;
        float gap = plan.GapExtent;
        return new BoxEl
        {
            Key = "fg-insertion-preview",
            Direction = horizontal ? (byte)0 : (byte)1,
            Width = horizontal ? gap : float.NaN,
            Height = horizontal ? float.NaN : gap,
            Shrink = 0f, HitTestVisible = false, ClipToBounds = true,
            Transform = Prop.Of(PreviewTransform),
            Children = [template(payload, plan.Slot)],
        };
    }

    /// <summary>The gap's leading edge in VIEWPORT space — the same <c>Offset</c> the accent line rides, so the card
    /// and the line can never disagree. Identity while no slot is open: a gesture torn down mid-flight must not leave
    /// the (zero-extent) idle box parked at a stale translation.</summary>
    private Affine2D PreviewTransform()
    {
        if (_owner.SlotSignal.Value < 0) return Affine2D.Identity;
        float at = _owner.Offset.Value;
        return _owner.Horizontal ? Affine2D.Translation(at, 0f) : Affine2D.Translation(0f, at);
    }
}
