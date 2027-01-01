# FluentGpu — Subsystem Design: Virtualized Collections (lists, grids, grouping, incremental load)

**Author scope:** ONE subsystem — the realize-window-as-keyed-children virtualization runtime: the
`UseVirtual` / `UseInfiniteCollection` / `UseVisibleRange` hook trio, the `VirtualState` SoA column +
per-range `CancellationTokenSource`, recycling over the slab free-list (`FreeNode`/`CreateNode`, no second
recycle pool), the uniform vs variable-height policy, grouping projection + sticky headers, the
decode→measure feedback-loop break, incremental data load, and the recycle-correctness invariants. It is the
mechanism that makes WaveeMusic's 10k–100k-row lists, the image-residency budget, and the zero-per-frame
paint contract all hold at once.

This doc is the **authority** for: the `UseVirtual`/`UseInfiniteCollection`/`UseVisibleRange` hook semantics,
the `VirtualState` column SEMANTICS + per-range CTS lifecycle, the recycle correctness invariants
(request-epoch survives recycle; clear stale derived-brush/image columns; rows bind NO derived brushes), the
grouping flat-index→(kind,payload) projection, sticky-header pinning policy, the uniform-fast-path vs
variable-height anchoring **policy** (the extent-table *mechanics* are deferred to `layout.md`), the
incremental-load +1-frame-latency contract, the `NodeFlags.VirtualRangeDirty`/`StickyPinned` bits, and the
honest alloc claim. It **references — does not redesign** the shared contracts owned elsewhere:

- **Threading / publish / quarantine / 13-phase→thread map / build order** → `hardened-v1-plan.md` §2/§4.1/§6
  (canonical), `threading-render-seam.md` (concrete topology, `SnapshotColumns`, consume-gated quarantine).
- **Reconciler / hooks / keyed-LIS diff / `ISceneBackend` op set / effect timing / 3-signal memo skip /
  `DepKey`+`GcDepTable`** → `reconciler-hooks.md` (this doc owns only the hook *interaction*; §11 there
  cross-links here).
- **Layout: `LayoutKind`, extent-table mechanics, scroll model (content-box origin + `-ScrollOffset` viewport
  transform), pixel-snap, Grid tracks** → `layout.md` (placeholder; contracts in `architecture-spec.md`
  §5.5). This doc OWNS the *policy* (when uniform vs variable, what an anchor is, what a regroup invalidates);
  `layout.md` OWNS the *math* (`VirtualLayout` two-pass, Fenwick/BIT offset↔index, snap).
- **Media: `UseImage`/`UseMosaic`, `ImageRefTable`/`ImageRealization`, `DecodeScheduler` cancel ticket,
  `ResidencyManager`, the decode-bucket sizes, the small-image atlas** → `media-pipeline.md`
  (`UseVisibleRange` → image warm/cancel consumes these; this doc never touches image pixels).
- **Theming: derived-brush back-ref eviction, the page-level-only `UseDerivedBrush` invariant** → `theming.md`
  §9 (the binding cross-subsystem rule that rows bind no derived brushes).
- **Scene SoA columns, `NodeFlags`, the dirty worklist, clean-span rule, `Mutate()` epoch chokepoint** →
  `architecture-spec.md` §4.4/§4.5/§5.4 (scene-memory doc not yet written), `gpu-renderer.md` (clean-span
  rule + `SortKey`), `foundations.md` (Handle/SlabAllocator/ChunkedArena/ArrayPool/StringId).

---

## 0. The one-sentence thesis

> A virtualized collection is **not a control and not a new frame phase** — it is a single retained node with
> `LayoutKind.VirtualList/VirtualGrid` plus a hook trio that, each frame the visible range is dirty, calls the
> dev's `RenderItem(i)` **only for `[first,last)+overscan`**, mints stable-`ItemKey`'d `Element`s into a
> pooled `Element[]` window, and feeds them straight to the **existing keyed-LIS reconciler** — so recycling
> *is* `FreeNode`/`CreateNode` over the slab free-list, in-window scroll is a phase-7 transform-only frame,
> and the only managed allocation is the bounded-Gen0 phase-4 realize-delta of the rows that just **entered**.

Nothing about the reconciler, the DrawList opcode set, the RHI, or the PAL changes. The entire feature lands
in **Layout** (the `VirtualLayout` participant + extent table), **Scene** (two `NodeFlags` bits + one
`VirtualState` column), **Hooks** (the trio, in `FluentGpu.Reconciler` next to the other hooks), and
**Reconciler** (the keyed-LIS diff it already has). **No new assembly.**

---

## 1. Module placement & the dependency seam (no new assembly)

```
Foundation   ── Handle{u32 index,u32 gen}, NodeHandle, SlabAllocator<T:unmanaged>, ArrayPool<Element>,
             │   ChunkedArena, StringId, NodeFlags, DepKey/DepDeps
Scene        ── SceneStore SoA (+ VirtualState column, + NodeFlags.VirtualRangeDirty/StickyPinned),
             │   ISceneBackend; the VirtualState column SEMANTICS are owned HERE (this doc), the column
             │   STORAGE shape obeys scene-memory's SoA framework
Layout       ── LayoutKind.VirtualList/VirtualGrid + VirtualLayout two-pass + ExtentTable (Fenwick)
             │   [layout.md owns the math; this doc owns the policy that selects the path]
Reconciler   ── Reconciler + ChildReconciler (keyed-LIS, UNCHANGED) + the hook trio
             │   UseVirtual/UseInfiniteCollection/UseVisibleRange (built atop UseRef/UseEffect/UseReducer +
             │   the ported KeyedListDiff/ReactorListState)
Media        ── UseImage/UseMosaic + DecodeScheduler.Cancel + ResidencyManager (UseVisibleRange warms/cancels)
Theme        ── UseDerivedBrush (page-level ONLY; rows never call it — §6 invariant)
Hosting      ── 13-phase FrameLoop driver; the worker-pool + IPlatformAppLoop.Post edge for page fetch
```

**Critical invariant (foundations DAG, reconciler-hooks §1):** the virtualizer is **pure C# over
`ISceneBackend` + `Element` records + hook primitives**. It references no COM, no `ComPtr`, no command list,
no GPU fence; it is render-thread-ready by construction and identical between build-order step 1 (single
thread, quarantine=0) and step 4+ (render thread spawned, quarantine flipped behind the green race gate). The
only seam contract it must honor across the flip is **consume-gated slot reuse** (§5.4). The hooks live in
`FluentGpu.Reconciler` alongside the other hooks (per reconciler-hooks §1: `Media`/`Theme` provide hook
*compositions* on `Foundation` primitives; the virtualization trio is a *core* hook composition, so it is
homed in `Reconciler`, not a feature assembly).

---

## 2. The node model — one retained node, a window of keyed children

A virtualized collection is exactly **one** retained `SceneStore` node:

- `VisualKind = Container` (it draws nothing itself; it is a clip + a viewport).
- `LayoutKind = VirtualList` (1-D, the common case) or `VirtualGrid` (2-D wrap, e.g. an album shelf or the
  artist-discography grid). [`layout.md` owns `LayoutKind`; this doc names the two it adds.]
- `Flags |= ClipsToBounds` (the viewport clips the realized window; offscreen rows are simply not realized).
- A `VirtualState` slab row (§4) hangs off `PayloadRef`/a side slab keyed by node index.

Its **children** are the realized window: one child node per visible item index in `[first, last)` expanded by
overscan, **plus** zero or more group-header nodes (grouping, §7). Each child carries:

- `Key = ItemKey` — a 16-byte POD interning into the existing `StringId` key space (so the keyed-LIS diff is
  byte-for-byte unchanged). The dev supplies `KeyOf<T>` returning a stable per-item identity (a track id, a
  playlist guid); we intern it once per realize.
- The whole subtree the dev's `RenderItem(i)` returns (a row template — text + art `DrawImageCmd` + hit
  target). Survivors across a scroll boundary keep their `Element` via component memoization (the 3-signal
  skip, reconciler-hooks §6.3); only **ENTER** rows are freshly rendered.

The window node's parent is a normal scroller. **Scroll is layout-free** (architecture-spec §5.5,
`layout.md`): layout arranges realized content at the content-box origin and publishes `ContentSize`; the
`-ScrollOffset` translation is the **viewport-child `LocalTransform`** written by Input (phase 2) /
Animation (phase 7), marking `TransformDirty`/`PaintDirty` only — never `LayoutDirty`. The virtualizer reads
`ScrollOffset`/viewport to compute the window; it never writes the offset (Input owns it; Layout writes
`ContentSize`; Render reads the clip — ownership pinned in `layout.md`/architecture-spec §5.5).

**Recycling is `FreeNode`/`CreateNode` over the slab free-list — there is NO second recycle pool.** When an
item scrolls out of overscan, the keyed-LIS diff emits `RemoveChild` + the reconciler runs cleanups
synchronously (reconciler-hooks §4.4) + `DestroyNode` (gen-bump, columns to free list). When an item scrolls
in, the diff emits `CreateNode` + `InsertChild`. The slab free-list satisfies steady-state scroll churn with
**zero array growth** (foundations §1.2 geometric grow, never shrink) once the high-water window size is
reached. This is the explicit avoidance of WinUI's `ElementPool.ForceDetach` COM-detach pain
(architecture-spec §5.4, app-requirements §3.2): a free is a free-list push, not a COM teardown.

**Same-slot survivors update in place.** A parent re-render can rebuild the window's `Element`s without moving
the window (`RenderItem` re-ran for every realized slot). Survivors at the same slot with matching type + key
are diffed in place through the general update path — component rows therefore retain identity (instance, hook
state, measured extent) across a parent re-render; only scrolled-in/out rows mount/remove. The free-list
recycle above applies to rows *entering* the window, never to a rebuilt description of a row already in it.

---

## 3. The hook trio — `UseVirtual` / `UseInfiniteCollection` / `UseVisibleRange`

All three are fn-pointer-shaped: the user-supplied callbacks are **static-friendly delegates** (no per-row
closure capture), so realizing a window of 40 rows does not mint 40 closures. Deps are `ReadOnlySpan<DepKey>`
(reconciler-hooks §3.2/§3.4) lowered by the source generator to a `stackalloc DepKey[N]` (zero heap ≤4 deps).

```csharp
namespace FluentGpu.Reconciler;   // homed with the other hooks (reconciler-hooks §1)

// fn-pointer-shaped delegates — static-friendly, no per-row closure
public delegate Element RenderItem<T>(int index, in T item);   // dev's row template
public delegate T       GetItem<T>(int index);                 // pulls item i from the dev's backing store
public delegate ItemKey KeyOf<T>(int index, in T item);        // stable identity (16B → StringId space)

[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly struct ItemKey : IEquatable<ItemKey>           // POD; interns into StringId key space
{
    public readonly long Lo;      // e.g. low 64 bits of a track id hash, or a packed (groupId,localIndex)
    public readonly int  Hi;      // discriminant + high bits; high bit reserved for synthesized positional keys
    public readonly DepTag Kind;  // Track | Header | Skeleton | Positional (so the keyed map can't collide spaces)
    public bool Equals(ItemKey o) => Lo == o.Lo && Hi == o.Hi && Kind == o.Kind;
}

[StructLayout(LayoutKind.Sequential)]
public readonly struct VirtualSpec
{
    public LayoutKind Layout;          // VirtualList | VirtualGrid
    public float      ItemExtent;      // uniform fast-path row height/col width; 0 ⇒ MeasureItems=true
    public int        CrossAxisCount;  // VirtualGrid: columns (0 = derive from viewport / item cross size)
    public int        Overscan;        // rows realized beyond the viewport each side (default ~4)
    public ushort     GroupHeaderTypeId;// 0 = no grouping; nonzero forces MeasureItems=true (variable headers)
    public bool       MeasureItems;    // explicit variable-height; auto-forced true when ItemExtent==0 || grouped
}

// ── the trio ─────────────────────────────────────────────────────────────────────
public VirtualHandle UseVirtual<T>(int itemCount, RenderItem<T> renderItem, GetItem<T> getItem,
                                   KeyOf<T> keyOf, in VirtualSpec spec, ReadOnlySpan<DepKey> deps);

public InfiniteCollection<T> UseInfiniteCollection<T>(int totalCount, FetchPage<T> fetchPage,
                                   RenderItem<T> renderItem, KeyOf<T> keyOf, in VirtualSpec spec,
                                   ReadOnlySpan<DepKey> deps);   // composes UseInfiniteResource (§8)

public void UseVisibleRange(VirtualHandle v, RangeChanged onChange, ReadOnlySpan<DepKey> deps); // phase 6.5
```

`VirtualHandle` is a thin `readonly struct` wrapping the `VirtualState` slab handle + the host
`NodeHandle`; it is the token `UseVisibleRange`/`ScrollToIndex` reference.

### 3.1 `UseVirtual<T>` — the realize-window core (UI thread, phases 2/4/5)

```csharp
UseVirtual(itemCount, renderItem, getItem, keyOf, spec, deps):
    cell = ctx.UseRef<VirtualHandle>();              // persists across renders (mount-only edge alloc)
    if (first render) cell.Value = AllocVirtualState(host, spec);   // slab row
    st = ref backend.GetVirtualState(cell.Value);    // ref into the VirtualState slab column

    // datasource version: if deps changed (itemCount, source identity, spec), bump st.DataVersion,
    // mark VirtualRangeDirty (forces a re-realize even without a scroll boundary cross).
    if (!DepDeps.Equals(st.Deps, deps)) { st.DataVersion++; backend.MarkDirty(host, VirtualRangeDirty); st.Deps.CopyFrom(deps); }

    // Compute the target window from the committed previous-frame ScrollOffset + viewport + overscan.
    // Uniform: O(1) arithmetic (first = floor(off/extent)-overscan ...). Variable: ExtentTable.RangeForOffset
    // (Fenwick O(log n)) — math owned by layout.md; this doc just consumes [first,last).
    (first, last) = ComputeWindow(st, spec, scrollOffset, viewportExtent);

    // Only re-render the window if the range is dirty (boundary crossed) OR the datasource changed.
    if ((backend.Flags(host) & VirtualRangeDirty) != 0 || st.DataVersion != st.RealizedDataVersion) {
        // Window buffer = ArrayPool<Element>, NOT the cap-32 ObjectPool (§9 / foundations).
        var window = ArrayPool<Element>.Shared.Rent(last - first + groupHeaderCount(first,last));
        int w = 0;
        for (int i = first; i < last; i++) {
            // optionally interleave a group header before i (grouping §7) — flat-index projection
            if (IsGroupBoundary(i)) window[w++] = RenderGroupHeader(i);
            var item = getItem(i);                   // dev pulls item (data slab; may be a skeleton — §8)
            var el   = renderItem(i, in item)        // dev's row template (static delegate — no closure)
                         with { Key = intern(keyOf(i, in item)) };   // ItemKey → StringId
            window[w++] = el;
        }
        st.RealizedFirst = first; st.RealizedLast = last; st.RealizedDataVersion = st.DataVersion;
        // Hand the window straight to the EXISTING keyed-LIS reconciler as the host's children (§5).
        ReconcileChildren(host, window.AsSpan(0, w));
        ArrayPool<Element>.Shared.Return(window, clearArray: true);  // refs cleared so GC can collect rows
        backend.ClearFlag(host, VirtualRangeDirty);
    }
    return cell.Value;
```

`ReconcileChildren` is **not new code** — it is the ported `ChildReconciler.ReconcileKeyedMiddle`
(reconciler-hooks §5.4) over a `NodeChildCollection` on the host node, with all scratch on the per-frame
`ChunkedArena`. The window `Element[]` is the `oldChildren`/`newChildren` source the diff already expects
(reconciler-hooks holds prev-frame `Element`s per host node). Because `ItemKey` interns into `StringId`,
`KeyMatch`/`GetKey`/`ComputeLIS` are byte-for-byte unchanged: a scroll that keeps 36 of 40 rows produces a
4-enter/4-exit diff with the surviving 36 as a contiguous LIS run (zero moves).

**Main-axis content insets (viewport-aware "fill the width" layouts).** A viewport-aware layout (`IViewportVirtualLayout`,
e.g. the responsive card shelf) MAY expose leading/trailing main-axis **content insets** (`LeadInset`/`TrailInset`,
default 0). Contract: the host feeds a viewport already widened by `LeadInset+TrailInset`; the layout (a) fits cards to
the **inner** width `viewport − Lead − Trail` so the fitted card width is inset-independent, (b) shifts item *i*'s main
position by `+LeadInset` (`ItemRect`), (c) adds `Lead+Trail` to `ContentExtent`, and (d) offsets its realize-window query
by `−LeadInset`. This is pure allocation-free arithmetic; at 0 the geometry is byte-identical to the un-inset layout. Its
sole use is **halo/elevation bleed**: a card is inset from the clipping viewport edge so a hovered card's shadow paints
into the gutter instead of hard-clipping, while the widened-viewport/negative-margin shift keeps rest positions pixel-
identical (a page bring-into-view subtracts `LeadInset` so `page·cols·stride` still lands the card at its rest position).

**Lead-item span (E7 — `FillRowVirtualLayout.SetLeadSpan`/`LeadSpan`; half-row rule E11).** A `FillRowVirtualLayout`
with `Rows == 1` (the shelf shape) MAY dedicate item 0 to a wide "hero" lead — the Wavee Home CoverShelf/MixedCovers
lead when it carries a header image — occupying `s` cells instead of one. `s` is
`EffectiveLeadSpan = Rows == 1 && LeadSpan > 1 && PerPage > 2*LeadSpan ? LeadSpan : 1`: a multi-row grid never spans
its lead (a hero has no meaning stacked across rows), and — the E11 **half-row rule** — a single-row shelf honours the
raw `LeadSpan` only while at least `LeadSpan + 1` ordinary cells remain beside it (`PerPage > 2*LeadSpan`); once the
viewport narrows past that point the span **collapses to 1** (an ordinary, unspanned lead) rather than clamping down
to whatever column count remains. The earlier rule (`min(LeadSpan, PerPage)`) let a lead claim half a row or more —
down to being the row's *only* card once `PerPage` itself fell to the span — which reads as a broken shelf, not a
lead; the app passes `leadSpan: 2` unconditionally and relies on the collapse at 3–4 columns instead of gating it
itself. `SetLeadSpan` is a plain field write on the already-stateful, hoisted-and-reused layout instance — **LIVE**:
it takes effect on the very next geometry call, no remount, exactly like a resize re-fit.
- **Cell accounting.** Item 0 occupies cells `[0, s)`; every later item *i* occupies exactly one cell, at
  `i + s − 1` (`CellsOf(n) = n + s − 1` for `n ≥ 1`, `0` for `n ≤ 0` — the identity `CellsOf(n) == n` when `s == 1` is
  the byte-identical fallback every other formula below reduces to). `ItemRect` reads this directly: item 0's rect
  widens to `s·cardW + (s−1)·gap` at the lead inset; item *i ≥ 1*'s rect shifts to cell `i + s − 1`; `Window`'s
  cell→item mapping is the inverse (`ItemAtCell`); `ContentExtent` uses `CellsOf(n)` as its column count (`Rows == 1`
  only — a multi-row grid keeps its untouched `ColCount(n) = ⌈n/Rows⌉` row-major shape, a *different* accounting that
  `CellsOf` must never replace there).
- **Paging.** The page **stride stays a card edge** (`PerPage·(cardW+gap)`, unchanged by the span) — only which ITEM a
  page boundary lands on moves: `FirstItemOfPage(p) = p == 0 ? 0 : p·PerPage − (s−1)`, since the lead ate `s−1` extra
  cells out of page 0 that a non-spanning grid would have given to page-0 items, and every later page starts that many
  items earlier to compensate. Page COUNT is `⌈CellsOf(n) / PerPage⌉` (Rows == 1) — strictly `≥` the unspanned page
  count, and can tip a whole page higher once the span's extra cell crosses a `PerPage` boundary.
- **Keyboard nav for free.** `ItemsView`'s `RepeatKind.Custom` XY navigation (`NavigateGeometric`, ItemsView.cs) walks
  by `layout.ItemRect(i, cross)` alone — nearest-in-direction over real geometry, no shelf-side special case — so a
  span-aware `ItemRect` is the *entire* keyboard-nav contract: arrowing off the wide lead lands on its true visual
  neighbour with no further work.
- **PagedShelf's live prop (`Controls/PagedShelf.cs`).** `PagedShelf.Create(..., leadSpan: 1)` rides the SAME
  re-pushed-every-render channel as `title`/`header` (never the item-equality-gated data props) — it depends on DATA
  (does THIS lead item carry a header image?), which can flip after mount without remounting the shelf. A DEDICATED
  signal, not folded into the shelf's chrome record, so only the lead card's own realized slot (index 0 — the one
  place that reads it) re-renders on a span change; every other card is untouched. The shelf's own page math
  (`Controller.PageCount`/pips/the bring-into-view target) and the card template's width hint for index 0 both read
  the live value, so a 1→2→1 flip needs no remount anywhere in the chain.

### 3.2 `UseInfiniteCollection<T>` — incremental load (composes `UseInfiniteResource`)

`UseInfiniteCollection` = `UseVirtual` + a paged data layer (`UseInfiniteResource` from Reactor's
`Hooks/UseInfiniteResource.cs`, reused — reconciler-hooks §16). `totalCount` is known up front (the server
returns a total); `getItem(i)` returns either the loaded item or a **`LazyTrackItem` skeleton sentinel** if
page `floor(i/pageSize)` is not yet resident. The skeleton renders a shimmer row (a per-row animated gradient
**fill**, gradient-atlas row + animated UV in phase 7 — explicitly **not** a `PushLayer` offscreen RT;
app-requirements §3.2 worst-case). When the visible window touches an unloaded page, the layout/visible-range
machinery (§8) dispatches `fetchPage(p)` on the worker edge. See §8 for the +1-frame latency contract.

### 3.3 `UseVisibleRange` — the prefetch / image-warm bridge (phase 6.5, layout effect)

`UseVisibleRange(v, onChange, deps)` is a **`UseLayoutEffect`** (phase 6.5 — `Bounds[]` are valid,
reconciler-hooks §4.1) that fires `onChange(new Range(first, last))` whenever the realized range changes. Its
two consumers:

1. **Media warm/cancel** (media-pipeline §3.1/§5): on range change, the dev (or a built-in adapter) calls
   `UseImage` for the now-visible rows (already happens inside `RenderItem`, but `UseVisibleRange` lets a
   *prefetch* margin beyond overscan warm decode for rows about to enter), and `DecodeScheduler.Cancel(ticket)`
   for rows that left overscan+prefetch margin. The cancel is driven by the per-range CTS (§4.2).
2. **Page prefetch** (§8): `UseInfiniteCollection` wires `onChange` to enqueue `fetchPage` for the page(s) the
   new range touches plus one-ahead.

`UseVisibleRange` runs at **6.5, not 12**, deliberately: scroll-into-view / image-warm must observe the
**arranged** window of *this* frame so warming starts a frame earlier than a passive effect would
(media-pipeline §6.5 row). It is the same phase `ScrollToIndex` uses.

### 3.4 Typed bound authoring (Operation ultra-fast GPU engine, P3)

`ItemsView.CreateBound<T>(BoundItemsSource<T> items, Func<BoundItemScope<T>, Element> rowTemplate, RepeatLayout,
ListOptions<T>?)` (`FluentGpu.Controls/ItemsView.cs`) is the signals-first bound path's **typed** entry point: the
row template runs **once per persistent slot** and every value that varies by index is expressed as a `Prop<T>`
(or a plain delegate) read from `BoundItemScope<T>.Item` — never re-derived by rebuilding the element tree.

**The item signal is equality-gated by construction.** `BoundItemsSource<T>.BindItem(IReadSignal<int> slotIndex,
ReactiveRuntime runtime, int itemStartIndex = 0, IEqualityComparer<T>? comparer = null)`
(`FluentGpu.Controls/BoundItemsSource.cs`) wraps the slot's resolved item in a `Memo<T>`: it recomputes on every
slot-index or source-snapshot change, but — per `Memo<T>`'s push/pull equality cut-off (Foundation/Signals) —
notifies its own subscribers **only when the resolved item actually differs** under `comparer` (default
`EqualityComparer<T>.Default`). `CreateBound<T>` always uses this overload (never the older ungated
`BindItem(IReadSignal<int>, int)`, kept only for non-hosted callers that have no `ReactiveRuntime` at hand); the
runtime comes from `RowScope.Runtime`, an `init`-only property the bound realize path in `ItemsView.Render()`
stamps onto every `RowScope` it constructs (`Runtime = Context.Runtime`) — `ListOptions<T>.ItemComparer` threads
through to the `BindItem` call. The practical effect: an "activity-only" republish of the upstream source (a new
list instance whose per-index *values* are unchanged) resolves every realized slot's item once, but fires **zero**
downstream channel effects — see `gate.bound.equal-republish-fires-nothing`.

**`FluentGpu.Controls/BoundItemScope.cs`** (`BoundItemScopeExtensions`) is the authoring surface: one extension
method per channel shape, each allocating **exactly one closure** (plus, for `Spans`, one `SpanBuffer`) at
template-build time and nothing further on any later rebind —

| Helper | Returns | Notes |
|---|---|---|
| `Text(sel)` | `Prop<string>` | |
| `Text<TKey>(keySel, FormatCache<TKey>, formatter)` | `Prop<string>` | routes through a caller-hoisted `FormatCache<TKey>` (Foundation) |
| `Color(sel)` | `Prop<ColorF>` | |
| `Opacity(sel)` | `Prop<float>` | |
| `Show(sel)` | `Prop<bool>` | binds `Element.Visible` (P1 presence channel) — **frequent** presence flips |
| `Image(sel)` | `Prop<string>` | null/empty → `""`, `ImageEl`'s existing "no image" convention |
| `Spans(fill)` | `Prop<TextSpans>` | one `SpanBuffer` per call site per slot (P2 bound spans) |
| `Number(sel)` | `Prop<string>` | via `FormatCache.Int` (dense, never cleared) |
| `Duration(selMs)` | `Prop<string>` | via `FormatCache.DurationMmSs` ("m:ss", cached by whole second) |
| `Value<TVal>(sel)` | `Prop<TVal>` | generic escape hatch for a non-string channel |
| `Signal<TVal>(sel, comparer?)` | `IReadSignal<TVal>` | an equality-gated `Memo<TVal>` for a sub-component's own reactive input |
| `Invoke(Action<T>)` | `Action` | resolves `Item.Peek()` — never `.Value` — at invocation |
| `Invoke(Action<T, PointerEventArgs>)` | `Action<PointerEventArgs>` | same, for `OnPointerPressed`/`OnPointerReleased` |
| `InvokeSpan(Action<T, int>)` | `Action<int>` | for `SpanTextEl.OnSpanClick` |
| `ShowWhen(pred, build)` | `ShowEl` | `Flow.Show` — a real mount/unmount for a **rare/expensive** branch |

**The one rule that matters** (stated on the extension class, repeated here because it is the thing to get
wrong): a cell that is present/hidden **frequently** (a chart glyph, a "now playing" cue, a badge that flips per
row) is `Show` → `Element.Visible` — shape-stable, the P1 presence channel does the layout-flow work, no
remount. A state that is **rare or expensive** to keep mounted (a spinner, a marquee, a retry line, a drawer) is
`ShowWhen` — `Flow.Show`, an actual mount/unmount. Reaching for `ShowWhen` on a frequent flip defeats shape
stability (the branch element gets rebuilt on every toggle); reaching for `Show` on a genuinely rare, heavy
branch keeps dead weight mounted for nothing.

**Bound rows own the scope (E9).** Every bound row template receives a `RowScope` (`BoundItemScope<T>.Row`) carrying
`OnInteraction`/`OnFocusChanged` — the SAME seam `ItemContainerFactory`'s `onInteraction`/`onFocusChanged` parameters
give a `RenderItem`-mode container (`ItemContainer.Build`, `SelectorVisualsBound.None`): the slot root is built
`Focusable = false` (bound mode's roving SINGLE tab stop moves imperatively via `ItemsView.SetSlotTabStop`, never a
re-render) and wires `OnPointerReleased`/`OnKeyDown` (Enter/Space)/`OnFocusChanged` straight onto `scope.Row`. A
bound row that skips this wiring gives `ItemsView` no `current` item to navigate from at all — arrow keys, the roving
tab stop, and `ListOptions<T>.IsItemInvokedEnabled`/`OnInvokedTyped` all go silently inert, which is exactly the gap
`PagedShelf`'s `BindCard` (`Controls/PagedShelf.cs`) had before E9: its slot root now consumes `RowScope` the same
way, and `PagedShelf.Create`'s new `onInvoke: Action<T, int>?` parameter rides the shelf's existing re-pushed-props
channel (alongside `CardAt`/`KeyOf`/`OnVisibleRange`, per component-props-contract's "Retained shelf authoring") to
`ListOptions<T>.OnInvokedTyped`. The card template itself must declare **neither** `Focusable` **nor**
`OnClick`/`OnPointerReleased` — the slot root is the one and only invoke/focus target; a template that also wires its
own click fights the roving tab stop.

**Slot focus and slot discovery (2026-10, Wavee #157/#159).** `RowScope.IsFocused` (`IReadSignal<bool>?`, an `init`
property stamped beside `Runtime`) tells content INSIDE a slot that the roving tab stop sits on its slot root — the
WinUI `ListViewItemPresenter`-receives-container-state / Slint `has-focus` split: the container owns focus, a passive
item reads it. One per persistent slot, never minted on a rebind; it records the item index focus arrived on and reads
`at == Index`, because a rebind fires no focus edge (the dispatcher keeps its handle on the node) — a recycled slot
therefore reads false, and `ItemsView.FocusIndex` re-stamps it when focus lands again on the same node. It mirrors the
slot root's OWN edge: focus moving onto a control inside the slot counts as a loss, so content that wants focus-within
ORs in a routed `OnFocusChanged` wrapper of its own. `ItemsView.SlotRow` (`Context<RowScope?>`) lets a card discover
that it is inside a bound slot at all, so ONE card component can render click-less and focus-less there and own its
click everywhere else; `PagedShelf.BindCard` provides it on the once-per-slot root (cards built outside a slot — the
measured-mode probe cells, the skeleton proxy — read null). Gates: `gate.shelf.keyboard.slotrow`,
`gate.virt.rowFocus.{follows,recycle,perSlot}`.

`FluentGpu.Engine/Foundation/FormatCache.cs`: `FormatCache<TKey>` is a bounded `Dictionary<TKey,string>` (cap
`FormatCache<TKey>.Capacity` = 4096; a miss past the cap **clears the whole table** rather than evicting
piecemeal — no per-entry LRU bookkeeping on the hot path). `FormatCache.Int` is a separate, dense, **never
cleared** `string[]` grown to the highest index seen (a UI's visible-integer range is bounded and stable, unlike
an arbitrary keyed domain). `FormatCache.MmSs`/`HhMmSs` are the two shared keyed caches behind
`FormatCache.DurationMmSs`/`DurationHhMmSs`. UI-thread affine throughout, like `StringTable`. Gate:
`gate.bound.format-cache-bounded`.

Shape-stable bound controls built on this surface: `PersonPicture.Bound(Prop<string> displayName,
Prop<string> imageUrl, float size, ColorF? fill)` (`FluentGpu.Controls/PersonPicture.cs`) always mounts an
`ImageEl` (bound `Source`, empty ⇒ paints nothing) **over** an initials `TextEl` layer whose `Visible` is bound
to "image empty" — never a photo-vs-initials element-shape branch, unlike the eager `PersonPicture.Create`.
`ToolTip.Wrap(Element target, Prop<string?> text, float grow, float showDelayMs)` (`FluentGpu.Controls/ToolTip.cs`)
resolves its bound text every render; null/empty renders `target` alone that render (no hover/focus/press/
safe-zone wiring), while every hook still runs in the same order every render (hook-order safety — the emptiness
check happens **after** every `Use*` call, gating only the final wrap/wiring, never a hook call itself). The
`ToolTip` component instance is still one per wrapped target (re-pushed props, reused across re-renders per the
existing `Embed.Comp(props, factory)` idiom) — a true "no component per target, service reads text at hover
time" design is **not** implemented this phase; see the P3 progress notes. Gate:
`gate.bound.personpicture-tooltip-shape-stable` (`SceneStore.LiveCount` constant across image/tooltip-text
flips).

---

## 4. The `VirtualState` column — semantics + per-range cancellation

`VirtualState` is a **slab-backed** (`SlabAllocator<VirtualState>`, unmanaged) SoA side-column keyed by the
host node (one row per virtualized collection — there are O(screens) of these, not O(items), so the slab is
tiny). It is **not** arena-backed: it must survive across frames (it carries the realized range, the data
version, and the live cancel ticket). The **storage shape** obeys scene-memory's SoA framework; the
**semantics below are owned here**.

```csharp
[StructLayout(LayoutKind.Sequential)]                 // unmanaged; SlabAllocator<VirtualState>
public struct VirtualState
{
    public NodeHandle Host;                // the virtual-list container node
    public LayoutKind Layout;              // VirtualList | VirtualGrid (mirrors VirtualSpec.Layout)
    public int        ItemCount;           // total logical items (incl. headers in the flat index space)
    public int        RealizedFirst;       // [first,last) currently realized as children
    public int        RealizedLast;
    public uint       DataVersion;         // bumped on deps change / regroup / page apply
    public uint       RealizedDataVersion; // the DataVersion the realized window reflects
    public float      ItemExtent;          // uniform path; 0 ⇒ variable (extent table, layout.md)
    public int        ExtentTableRef;      // -1 uniform; else index into layout.md's slab-backed ExtentTable
    public int        AnchorIndex;         // topmost visible item index at last commit (scroll anchoring §5)
    public StringId   AnchorKey;           // its ItemKey — survives extent correction / regroup
    public float      AnchorOffsetWithin;  // sub-item offset of the anchor at last commit (px)
    public ushort     RangeCts;            // index into the per-range CTS table (§4.2); 0 = none
    public ushort     PrefetchMargin;      // rows beyond overscan to warm (media) / pages to prefetch (data)
    public uint       GroupVersion;        // bumped on regroup; invalidates the extent table + resets anchor
    public DepDeps    Deps;                // last UseVirtual deps (inline; reconciler-hooks §3.4)
}
```

### 4.1 What each field is FOR (the semantics this doc owns)

- **`DataVersion` vs `RealizedDataVersion`** is the *re-realize gate*. A change to `itemCount`, the datasource
  identity, the spec, or a page apply bumps `DataVersion`; phase 4 re-realizes only when
  `DataVersion != RealizedDataVersion` **or** `VirtualRangeDirty` is set. Steady in-window scroll touches
  neither (it is a transform-only frame), so phase 4 does nothing.
- **`RealizedFirst/Last`** is the source of truth for "which item index maps to which child slot," used by the
  keyed diff and by page-apply re-derivation (§8).
- **`Anchor{Index,Key,OffsetWithin}`** is the scroll-anchoring contract (variable path, §5): on an extent
  correction or regroup, the viewport is re-pinned to `AnchorKey`'s new offset so an above-viewport size
  change does not jump the viewport. The anchor is keyed on the **`ItemKey`** (not the index) so it survives
  a regroup that renumbers indices.
- **`ExtentTableRef`** points at layout.md's per-item extent table (Fenwick/BIT, estimated-then-corrected).
  This doc *uses* it (offset↔index, `ContentSize`) but does not implement it.

### 4.2 Per-range `CancellationTokenSource` lifecycle (owned here)

Each `VirtualState` carries **one `RangeCts`** — a token into a pooled CTS table (mirroring
`DecodeScheduler`'s pooled `CancellationTokenSource[]`, media-pipeline §4):

```csharp
internal sealed class RangeCancellation        // one per VirtualState; pooled, reset on host destroy
{
    readonly CancellationTokenSource[] _cts;    // index = RangeCts; reset (not realloc) on recycle
    public ushort Begin();                       // allocate a CTS for the current live range
    public void   Cancel(ushort ticket);         // a range exited overscan+prefetch → cancel its work
    public CancellationToken Token(ushort ticket);
}
```

**Lifecycle:** when a range becomes live (`UseVisibleRange` fires), the page fetches and image decodes it
triggers are tagged with `Token(RangeCts)`. When the range **exits** the overscan+prefetch margin — i.e. a
fling carries the viewport far past it — `Cancel(RangeCts)` cancels the page fetch (the worker dequeues, sees
`IsCancellationRequested`, drops without work — §8) and the image decode (`DecodeScheduler.Cancel(ticket)`,
media-pipeline §4). On host `DestroyNode`, the CTS is reset and returned to the pool (synchronous, in the
reconcile-remove cleanup — reconciler-hooks §4.4). This is the structural answer to "fling past 500 rows":
the blown-past work is **cancelled, not completed** (app-requirements §3.2 worst-case).

> **Note on layering vs Media's cancel ticket.** Media owns a *per-image* `CancelTicket`
> (`DecodeScheduler`); this doc owns a *per-range* `RangeCts` that is the *parent* of the per-image cancels
> for that range. A range cancel cascades to its rows' image cancels — but the deeper backstop is the
> **request-epoch** (§5.1), which drops a late callback even if a cancel races.

---

## 5. Recycle correctness invariants (the part the critiques hunt)

These four invariants are what make `FreeNode`/`CreateNode` recycling safe under fling velocity. Each is
**pinned regardless of remaining virtualization detail** (app-requirements §3.2).

### 5.1 Request-epoch survives recycle (the stale-callback backstop)

A recycled node gets the **same slab slot** as a freed one only after the consume-gated quarantine clears it
(§5.4) — but even within the legal window, a *late async callback* (an image decode or page fetch that
completes after its row recycled to a new track) must not write into the new occupant. The defense is the
**request-epoch carried in a `UseRef` hook cell**, not the `NodeHandle` generation:

- `NodeHandle.gen` bumps on **free**, not on **recycle-to-a-new-key-in-the-same-component-slot**. A row that
  scrolls out and a *different* row that scrolls in get different handles (free + create), so the gen check
  catches a closure that outlived the destroy. But a row component that is *memoized and recycled to a new
  key* (the keyed diff updates it in place) keeps its handle — so gen is the wrong epoch for that case.
- The **request-epoch** (a `uint` in the `UseImage`/page-fetch hook cell, media-pipeline §5/§3.1) is bumped
  every time the row binds a *new* request. A completing decode/fetch carries the epoch it was issued under;
  on `Post`-back to the UI thread, it is dropped if `cell.Epoch != completion.Epoch`. This survives recycle
  because the hook cell persists across renders (it is a `UseRef`), and it is independent of `NodeHandle`
  generation. **This is the load-bearing recycle backstop** (media-pipeline §7.4, app-requirements §3.2.2).

### 5.2 Clear stale derived-brush / image columns on recycle

On recycle to a new key, the reconciler either (a) **re-runs the row component** — deps changed (new track
id / image src / palette), so `UseImage` re-requests and any derived column is rewritten — OR (b) **explicitly
clears** any derived-brush/`ImageHandle` column on the recycled slot so no stale handle survives into the new
occupant's first paint. Because of §6 (rows bind no derived brushes), there is *nothing for Theme to clear*;
the only per-row derived column is the `ImageHandle`, owned by Media, which the request-epoch + re-run already
rebinds. The `WriteVisual`/`WritePayload` mask diff (reconciler-hooks §5.3) naturally overwrites the changed
columns; the explicit-clear path is the belt-and-suspenders for a component that *conditionally* binds an
image (so a row that had art and recycles to a row without art clears the column rather than showing the prior
art).

### 5.3 Rows bind NO derived brushes (the cross-subsystem invariant)

This is **theming.md §9 verbatim**, restated here because it is what keeps recycle O(1) for Theme:

> **List rows MUST NOT bind T2 (album-art) derived brushes.** Row `Fill`/`Foreground` are **T0 static token
> handles only** (`Tok.TextPrimary`, `Tok.SurfaceCard`, …). Only **page-level** surfaces — hero card,
> now-playing backdrop, right panel, the palette-tinted page header — bind `UseDerivedBrush`/`UseDynamicColor`,
> and there are O(1) of those per screen.

If a row bound a per-track derived brush, every recycle would mint/evict derived brushes at scroll velocity —
defeating `BrushCache`, thrashing the derived-brush→node back-ref multimap (theming §8), and risking
stale-brush spans on recycled slots. Keeping rows on theme-stable static tokens means a recycle re-binds only
text content + an `ImageHandle` (Media's residency story), never a derived brush. A row art thumbnail is a
`DrawImageCmd`/`ImageHandle` — **not** a Theme brush; Theme never touches row art. The `WgpuAnalyzer` should
flag `UseDerivedBrush` inside a `RenderItem` body as a warning (build-time enforcement of the invariant).

### 5.4 Consume-gated slot reuse across the render-thread seam

A node slot freed during production of frame `p` is reusable only when `_lastConsumedSeq > p`
(`QUARANTINE = RenderInFlightDepth + 1` (belt-and-suspenders, compile-asserted); hardened §2.3,
threading-render-seam §5.5/reconciler-hooks §5.5). The virtualizer does **not** special-case this — it just
`DestroyNode`s exited rows; the `QuarantineLedger` (Scene) parks the slot until the render thread has consumed
past `p`, so a recycled slot can never be observed by the render thread reading an in-flight snapshot. In
single-thread build-order step 1, quarantine=0 and the case degenerates (UI produces+consumes). The keyed-LIS
diff is correct either way: it never reuses a slot within the same frame it freed it.

### 5.5 Recycle snaps transitions (Operation ultra-fast GPU engine, P3)

A recycle is a **content** change on an already-mounted, already-*displayed* slot — the node itself never
un-mounts. Without a special rule, a bound-channel write that happens to also be a transition trigger (the P1
`Element.Visible` false→true edge seeding its declared `Enter`; a future bound `Fill`/`BorderColor` seeding a
`BrushFade`/spring the way the static write path already does at `WriteColumns`) would read as "this thing just
appeared" and animate — visibly wrong for what the app sees as the *same persistent row*, now pointing at
different data.

`TreeReconciler.SuppressBoundTransitions` (`FluentGpu.Engine/Reconciler/Reconciler.cs`) is a re-entrancy-safe
depth counter (`PushSuppressBoundTransitions()` returns an `IDisposable` scope) the **host** pushes around every
place a recycle's bound writes can land:

- `AppHost.FlushRebindsToQuiescence` — the unbudgeted post-realize `_runtime.Flush()` call that actually **runs**
  a recycled slot's rebound channel effects (a signal write just marks a computation dirty; the effect body runs
  later, at the next `Flush`). This is the call that matters for `RebindBoundSlot`-driven recycles, since the
  index-signal write itself (`Reconciler.cs`, `RebindBoundSlot`) is just `slot.Index.Value = index` — the actual
  channel effect fire (and any transition seed inside it) happens here.
- `TreeReconciler.RealizeWindow`'s single bound-realize dispatch site (the one call that fans out to
  `RealizeBoundWindow`/`RealizeBoundWindowExtended`/`RealizeBoundWindowWithPersistentPrefix`) — covers both a
  genuinely NEW slot's cold mount (`Mount(root, el)`, whose `runNow: true` bound-effect first fire could
  otherwise seed a spurious transition) and every `RebindBoundSlot` call inside that same realize pass.

Every place that seeds a bound-channel transition checks the counter and **snaps instead of animating** when
it is non-zero — today that is exactly the P1 presence false→true Enter seed in
`Reconciler.Presence.cs`:`BindPresence` (`&& SuppressBoundTransitions == 0 &&` guards the `anim.SeedEnter(...)`
call); a future bound `Fill`/`BorderColor`/`Corners` transition seed (§3.4's equality-gated static channels —
`HoverFill`/`PressedFill`/`BorderColor`/`Corners`/`RadialGradientCenter`/`TextEl.Color`/`ImageEl.Placeholder` —
are gated on WRITE today, not yet wired to seed a `BrushFade`; the static write path already does at
`WriteColumns`, §3.4's table) would check the same counter the same way. No app code ever decides "this is a
recycle" — the engine derives it purely from *where the write physically happens*.

Gate: `gate.bound.transition-snaps-on-recycle` (`BoundTemplateSuite`, VerticalSlice `bound` suite) — a live
(non-recycle) `Visible` false→true edge on an already-realized row seeds a real `AnimEngine` track (verified via
`AnimEngine.TryGetTrackValue(node, AnimChannel.Opacity, out _)` on the specific node, not the global
`HasActive`, since a scroll jump can perturb unrelated tracks like a scrollbar fade); the SAME persistent slot
node, reached through a bound-window recycle instead, seeds nothing on that node — it snaps.

---

### 5.6 Bound-row templates and the stamp-driven slot rebuild (EP6)

A bound slot's subtree is built once and recycled by an index-signal write, so a new row template can never reach a slot
that already exists. The explicit edge is `VirtualListEl.TemplateStamp` (engine) / `BoundListProps<TRow>.TemplateStamp`
(`ItemsView.CreateBound(items, BoundRowTemplate<T>, layout, options, templateStamp:, metrics:)`):

- `ItemsView.CreateBound` (typed) is an `Embed.Comp(props, factory)` of the `ItemsView` with `BoundListProps<TRow>` (template,
  stamp, source, comparer, metrics) delivered through `IPropsHost.ApplyProps`: the template and metrics are latest-write values,
  the stamp rides an equality-gated signal. A parent that hands a fresh delegate every render therefore re-renders nothing; only a
  stamp change re-renders the view, which then carries the new stamp on its `VirtualListEl`.
- `BoundRowTemplate<TRow>(BoundItemScope<TRow> row, in RowStyleContext ctx)`: `RowStyleContext` exposes the active theme's
  `AppRoles` (`App<T>()`) and the list-level `Metrics` object the application supplied (`MetricsAs<T>()`). The template still
  runs once per slot.
- The reconciler remembers the stamp the slots were built under (`VirtualEntry.BuiltStamp`). A pass that sees a different stamp
  (before it consults the extent source) drops the extent source (and reseeds a `MeasuredStackVirtualLayout`), then rebuilds EVERY
  slot: the realized slots, the persistent prefix, the Spare pool, the content-type pools and the keep-alive bucket. Each slot
  keeps its index signal; the new subtree is mounted from the current `RowBind`, replaces the old one in the same position or
  pool (parked ones are re-parked), and the old subtree is freed at once (no exit orphan). All of it happens in the reconcile that
  sees the stamp, so one publication carries the new template everywhere. The mounts run inside the realize pass, which already
  snaps bound transitions; under a `SnapScope` the reconciler's `SnapMotion` checks keep every seed at its end value. An unchanged
  stamp rebuilds nothing, whatever the `RowBind` closure identity does (it serves only newly created slots).
- The recycle hit rate is preserved: the pools are rebuilt, not dropped, so the next grow still takes a parked slot instead of
  cold-mounting. Frame phases 6-13 stay allocation-free; the rebuild itself is a reconcile-edge flush.
- Analyzer FGTH003 (Info; promote per project): a bound row template or a keyed `Virtual.List` row may not contain `Embed.Comp`,
  `Slots.View`, `ctx.View`, `Flow.*`, `Ctx.Provide`, `Skel.*` or the boundary element records.
- Gates: VerticalSlice suite `bound-rows` (`gate.boundrows.*`); analyzer tests `RowTemplateBoundaryAnalyzerTests`.

---

### 5.7 Keyed identity on the RenderItem path, and a reorder's live projection (frames lane, 2026-11-07)

`VirtualListEl.KeyedIdentity` makes a RenderItem viewport diff its window like a plain keyed list whose off-screen rows are
simply not built (`Reconciler.ReconcileWindowCore`, pass 1b and the edge rule):

- a keyed row realized at another slot of the old window keeps its node (moved, diffed in place), so its layout transition
  carries it to the new slot; a keyed row never takes or lends another item's node through the plain-tree recycler;
- a row mounted because the window reached it (its index was outside the old window) seeds no Enter, and a row the window
  leaves is freed without its Exit; a row that appears or disappears where the window already was plays its Enter / Exit.
  The viewport's first realize mounts like a plain list.

`Reorderable.List` turns it on for a virtual body, so live projection (`Reorderable.LiveProject`, the default) works over a
virtual list: the displaced rows slide aside through their FLIP exactly as in a plain keyed list. A lifted row can still leave
the realized window (the dwell holds it home while an edge auto-scroll carries the list); a Stationary drag carries on through
its chip (`DragDropContext.PruneDead`), and `Reorderable` follows the gesture through its drop target from then on: the slot
tracks the session's pointer against the press point, a release over the list commits there, the session's end without one
cancels (read on the consumer's next render through the drag epoch of the window the drag runs in, `DragSession.LiveEpoch`: a
detached window's drag is not the main window's), and the row renders lifted (the Stationary dim, no hit test) wherever it
re-enters the window.

`ExtentTableVirtualLayout` is the exact-geometry stack for KNOWN unequal extents (a queue's headers, rows, "show more" rows,
a lead card): the owner restates every extent each render, prefix sums answer offsets and windowing is a binary search, so the
scroll extent, a row's offset and a reorder's slot math agree from the first frame. An item stated negative is measured (its
magnitude the estimate) and corrected on realize like any measured list. The Wavee queue panels (WinUI, Classic, Zune) are one
such virtual list: lead items, the lane's slots, the tail.

## 6. Uniform fast path vs variable-height + anchoring (POLICY owned here; mechanics in layout.md)

The single most important *policy* decision (the mechanics — `VirtualLayout` two-pass, the Fenwick offset↔index
table, pixel-snap — are deferred to `layout.md`):

### 6.1 Uniform fast path — `MeasureItems=false`, `ItemExtent>0`

`ContentSize = ItemCount × ItemExtent`; `[first,last)` is **O(1) arithmetic**
(`first = floor(scrollOffset/extent) − overscan`, `last = ceil((scrollOffset+viewport)/extent) + overscan`);
no per-item measurement, no extent table (`ExtentTableRef = -1`). This is the path every WaveeMusic track list
takes.

> **The track-row height decision (folded, app-requirements §3.2):** track rows are authored `MinHeight=56`
> (to allow wrap/equalizer/density), which is *technically variable* — but Wavee **pins a fixed row height per
> density at the app layer** so the uniform path stays valid. The virtualizer's policy: **`ItemExtent` must be
> a fixed, density-derived constant the app supplies; it must never be the late-arriving image `NaturalSize`**
> (see §6.3). A list that genuinely needs intrinsic per-row height opts into the variable path explicitly.

### 6.1a Steady-scroll realize budget, velocity overscan, mount deferral (scroll-perf E4/E5/E6)

Three cooperating policies flatten the realize-cost spikes a fast fling / a shelf-of-rails scrolling into view
would otherwise cause, **subordinate to one hard safety invariant**:

> **VISIBLE-EXEMPTION INVARIANT (binding — prevents the scroll-flicker blank-row regression):** on EVERY recorded
> frame the **visible range plus one guard row per side** (the *mandatory band*) is realized —
> `FirstRealized ≤ visibleFirst ∧ LastRealized ≥ visibleLast`. The budget and the velocity skew below may only
> ever govern the OVERSCAN halo *beyond* the mandatory band; they can never clip a visible row. This is what makes
> the post-Tick re-realize catch-up (`threading-render-seam` phase 7.6) sufficient by construction.

- **E5 — velocity-proportional directional overscan (FIXED-SUM skew).** `VirtualWindowing.DirectionalOverscan`
  redistributes the fixed `2·Overscan` row budget toward the scroll direction: ahead = `Overscan + k`, behind =
  `Overscan − k`, where `k = clamp(⌈|FlingVelocity|·0.12 / avgExtent⌉, 0, Overscan−1)` (`avgExtent = ContentExtent /
  ItemCount`, O(1)). The two halves **always sum to `2·Overscan`**, so the realized WINDOW WIDTH is
  velocity-independent — the load-bearing property that keeps the persistent-slot bound path (§5) zero-alloc (a
  width that grew/shrank with velocity would churn slots in frame phases 6–13). At rest (`|v| ≤ 1 px/s`) both halves
  are `Overscan` — byte-identical to the pre-E5 symmetric window. `NeedsRealize`'s per-side guard is half the skewed
  overscan on that side, so a fling requests the re-realize earlier on the ahead edge (and later on the receding
  edge) — the hard coverage check (`visible ⊄ realized ⇒ realize`) remains as the net beneath it.
  <!-- canon-allow: fixed-sum skew is the zero-alloc-preserving realization of the design's "velocity overscan" -->
- **E4 — steady-scroll realize budget.** A per-frame row pool (`SteadyRealizeRowsPerFrame = 12`), shared across
  every realize call in a Paint (pre-layout, the D1 after-layout loop, the phase-7.6 catch-up) and reset on the
  `FrameEpoch` tick. The mandatory band is realized unconditionally (budget-exempt); the budget clips only the
  overscan refill, extending toward the desired window on the velocity side first. On a deficit the viewport stays
  `VirtualRangeDirty` (the remainder trickles in over subsequent frames) and an O(1) census
  (`HasBudgetDeferredVirtuals`) keeps the host awake until it catches up. The floor is a REFILL RATE, and a flat rate
  is the failure mode: the mandatory band grows by however many rows the visible edge crossed this frame, which scales
  with fling velocity and is uncapped (that is the anti-flicker invariant, not a bug), while a flat 12 rows/frame
  refills the surrounding halo at a velocity-independent rate. Under a sustained fast fling consumption therefore
  outruns refill, the halo drains frame over frame, and once it is empty every row entering the mandatory band is a
  COLD realize instead of a warm recycler hit — `comps` and realize-ms climb in lockstep until deceleration lets it
  drain back. This is the common case for a single fast-scrolling list, not an edge case reserved for many competing
  viewports; the fix is E4b below (a rate fix, not a window-size fix).
- **E4b — velocity-scaled realize-budget ceiling.** The per-frame pool is a floor lifted toward a ceiling by the
  rate the visible edge is consuming rows: `budget = SteadyRealizeRowsPerFrame + clamp(⌈|FlingVelocity| ·
  SteadyRealizeVelocityFactor / avgExtent⌉, 0, SteadyRealizeRowsCeiling − SteadyRealizeRowsPerFrame)`, with
  `SteadyRealizeRowsCeiling = 36`, `SteadyRealizeVelocityFactor = 0.20`, and `avgExtent = ContentExtent / ItemCount`
  (the O(1) value E5 already computes at the same call site — nothing new is measured). `|FlingVelocity| / avgExtent`
  is rows/second, so the extra term is "roughly the rows the edge will consume in the next 0.20 s", capped at 3× the
  floor. At rest and at slow scroll the extra term is 0 and behavior is byte-identical to the flat floor. All added
  arithmetic is scalar `int`/`float` — the pool computation adds no managed allocation to frame phases 6–13.
  **Safety argument:** this changes only how many rows may be realized PER FRAME. The desired window handed to the
  clip is still E5's fixed-sum `2·Overscan` window, and the clip never widens it — so the realized WINDOW WIDTH stays
  velocity-independent and the persistent-slot bound path (§5) keeps its zero-alloc guarantee unchanged (see E5 above
  for why that fixed sum is load-bearing). E4b makes the halo reach that same ceiling sooner; it never raises it.
- **E6 — scene-owned virtual-dirty queue.** `SceneStore` appends a viewport to a pre-sized `_virtualRangeDirty` list
  on the `VirtualRangeDirty` 0→1 edge (mirrors the `_layoutDirty` idiom). `ReRealizeVirtuals` iterates THAT queue —
  never a full scan of the `_virtuals` dictionary — swap-removing an entry once its window fully realizes; a
  budget-/warm-deferred entry stays queued. It returns "made structural progress" (a re-check that moves no window
  returns false) so the two-pass post-layout loops don't burn a pass on a purely budget-deferred viewport.
- **Nested-rail mount deferral.** `MountVirtual` realizes with overscan 0 (the visible cards + guard only) and marks
  `VirtualRangeDirty`, so a rail scrolling into view lands its visible content in the mount frame and trickles its
  overscan halo in over later frames via the same budget — flattening the all-rails-mount-at-once spike.
- **Persistent bound prefix.** `PersistentPrefixCount=N` changes the attached coverage set to
  `[0,N) ∪ [FirstRealized,LastRealized)`: the first N bound slots retain fixed index signals and remain the leading
  content children, while only the second interval recycles. Layout maps child ordinals through that union, focus lookup
  includes the prefix offset, and `NeedsRealize` evaluates only the uncovered tail. This is the native sticky/
  scroll-linked composition seam (for example a collapsing hero plus list chrome), not a second overlay and not the
  hidden parked state of `KeepAlive`. Its live-node budget is exactly ordinary window + N; zero preserves the original
  recycler path byte-for-byte.

- **Slot pool at the high-water mark + receding-side retention (as-built 2026-09-17).** The bound recycler
  (`RealizeBoundWindow`) never removes a surplus slot. When the desired window is narrower than the slot list, the
  unmatched slots are **parked** on the viewport's spare list: detached from the content node (out of layout, paint,
  hit-test and focus traversal — the same mechanics as the keep-alive park above), `NodeFlags.Parked` (render-effects
  and animations quiesced, `UseIsActive()` false), hover/press/focus flags cleared and the dispatcher's focus dropped
  if it was inside, images unpinned (`SetSubtreeResourcesActive(false)`, as a keep-alive park with
  `ReleaseInactiveResources`). The index signal is **kept**, not rewritten: a sentinel rebind would run every channel
  of every parked row through the rebind flush for rows nobody can see (fires, writes, the template's own formatting
  allocations), and the rows a shrink parks are the first ones the next flutter or reversal wants back. So a parked
  slot behaves like a keep-alive slot — its channels re-evaluate only if ITS item changes upstream, writing columns on
  a detached node (bounded by the pool size; no paint, no image pin). A grow takes from the spare list before it ever
  calls `rowBind` + `Mount`: a spare still bound to the entering index is reserved first (re-attach, zero writes);
  otherwise a leaving slot is recycled, then any spare (one index-signal write), then a fresh mount. **Bound:** `Slots + Spare` never exceeds the widest window the
  viewport has realized — the E5 fixed sum `visible + 2 guard + 2·Overscan` (± the one-row alignment flutter of a
  `ceil`-based layout window), so the worst case is that many parked subtrees per list, live for the list's lifetime.
  **Release:** on the list's unmount (spares are detached, so they are freed explicitly), and when `ItemCount` falls
  below `Slots + Spare` — trimmed to exactly `ItemCount` slots on the next realize pass at kernel rest (`Activity ==
  Idle`, no user scroll, velocity under the fling guard); a shrink under motion keeps the viewport `VirtualRangeDirty`
  until that idle pass. The retention half lives in the E4 clip: while the kernel is moving, `ClipRealizeBudget` pads
  the budget-clipped window back into the previously realized range — receding side first — up to the pool size, so a
  budget-starved frame, a deceleration or a direction reversal recycles slots across the halo instead of shrinking the
  window and cold-mounting the same rows a few frames later; at rest the clip shrinks to the desired window as before.
  The pad never adds an unrealized row, never exceeds the pool and never changes the "overscan owed" verdict, so the
  visible-exemption invariant and the E4/E4b refill-rate contract are untouched. Scope: every bound path. The extended
  keep-alive/content-type recycler parks its surplus and cross-type leaving rows in the same pool and takes a spare only
  for a row of the type its subtree was built for (the bound then holds per content type); keep-alive rows still park in
  their own bucket. Gates:
  `gate.virt.slotPoolGrowShrinkGrow`, `gate.virt.slotPoolParkedInvisibleUnfocusable`,
  `gate.virt.slotPoolTrimsOnIdleCountShrink`, `gate.virt.slotPoolReversalNoColdMounts`,
  `gate.virt.slotPoolFlingAllocCeiling` (`ScrollSuite.SlotPoolChecks`).

### 6.2 Variable-height path — `MeasureItems=true`, anchoring

Forced whenever `ItemExtent==0` **or** `GroupHeaderTypeId != 0` (headers are variable — image-bearing Liked
Songs group headers, a hero-as-first-row). Mechanics (layout.md): a **slab-backed** per-item extent table
(NOT arena — this is the explicit fix of the source designs' arena/slab contradiction; the table persists
across frames) with a **Fenwick/BIT** for O(log n) offset↔index, **estimated-then-corrected** extents (an
unmeasured item uses an estimate; on realize+measure the table corrects), and **scroll-anchoring on the
topmost visible item's `ItemKey`**:

> **Anchoring policy (owned here):** before applying an extent correction or a regroup, capture
> `Anchor{Index,Key,OffsetWithin}` = the topmost visible item + its sub-item scroll offset. After the
> correction recomputes offsets, re-derive `ScrollOffset` so `AnchorKey` lands at `AnchorOffsetWithin` again.
> This makes an above-viewport extent correction (a header that measured taller than estimated) **not jump the
> viewport** — the user's place in the list is stable even as off-screen estimates settle.
>
> When a re-pin lands mid-gesture, its delta is propagated to the scroll integrator as a coordinate shift so live
> scroll intents move with it rather than fighting the correction; see `docs/plans/scroll-feel-rework-v2-design.md`
> §2.5 (anchor re-pin as a coordinate shift the integrator consumes).

> **Count changes RESIZE, never re-seed (owned here).** An item-count change must not discard the extents the table
> already corrected. Re-seeding every item to one estimate moves the content extent by the whole
> (measured − estimate) sum in a single frame, so the anchor above re-pins against a stale offset and every row on
> both sides of the edit visibly shuffles as it re-measures — the more so the more the list MIXES extents. The table
> therefore exposes `Resize(n, estimate)` (survivors keep their extents; only the appended tail seeds) and, for a
> host that knows the shape of the change, `Splice(at, removed, inserted, estimate)` (the tail below the edit
> survives at its shifted indices too). A disclosure/expander — which knows exactly the band it inserts or removes —
> hands that band over through `ISplicingVirtualLayout.Splice` BEFORE layout observes the new count, which is also
> what makes the disclosure's own travel distance real geometry rather than an estimate. A layout whose extents are a
> pure function of the host's model can skip the guess entirely and supply an ANALYTIC per-index seed
> (`RepeatLayout.Extents`); measurement still corrects whatever the function cannot predict exactly.

### 6.3 The decode→measure feedback-loop break (owned here, the critical anti-loop)

`UseImage` returns a `NaturalSize` (media-pipeline §6) **only for app-level aspect math** — the dev MUST bind
row height to the **fixed decode bucket**, never the late-arriving natural size. If row height were a function
of the decoded image's natural size:

1. The row realizes at an estimated height → layout → paint.
2. The image decodes (off-thread) → `NaturalSize` arrives a frame later → row re-measures → height changes.
3. The height change shifts every later row → extent-table correction → re-realize the window → new images
   warm at new buckets → decode → **goto 2**.

This is an unbounded decode→measure→relayout loop. The break is structural: **row height is bound to the fixed
decode bucket** (a quantized size class, media-pipeline), so a decode completing **never** changes layout —
the image fills its pre-sized slot (object-fit cover/contain inside a fixed rect). `NaturalSize` is reported
for the dev's aspect math (e.g. a hero image that genuinely wants intrinsic aspect on a *non-virtualized*
surface) and is explicitly forbidden from feeding the layout of a virtualized row (media-pipeline §6 guard,
restated here as a virtualization invariant).

---

## 7. Grouping — flat index → (kind, payload) projection; sticky headers as phase-7 transform

**The virtualizer does not group.** The app supplies a **flat `index → (kind, payload)` projection** over a
single flat index space that interleaves headers and items:

```csharp
public enum ItemKind : byte { Item, GroupHeader }
public delegate (ItemKind kind, int payload) FlatProjection(int flatIndex);
// e.g. Liked Songs grouped by first-letter: flatIndex 0 → (GroupHeader, 'A'),
//      1..k → (Item, trackIndex), k+1 → (GroupHeader, 'B'), ...
```

The dev's `RenderItem`/`RenderGroupHeader`/`KeyOf`/`GetItem` all operate on this flat index. A header is just
another item in the flat space (with `ItemKind.GroupHeader` and `ItemKey.Kind=Header`); the keyed-LIS diff
treats it identically. `GroupHeaderTypeId != 0` forces `MeasureItems=true` (headers are variable).

**A regroup** (the dev changes the grouping key — sort by date vs artist) is a **`deps` change** on
`UseVirtual`:
- It bumps `GroupVersion` + `DataVersion` → `VirtualRangeDirty`.
- It **invalidates the extent table** (layout.md) — the flat index space changed, so cached extents are stale.
- It **resets the anchor to a stable post-regroup key** — pick an `ItemKey` that exists in both groupings (a
  track id is stable across a sort change) so the viewport stays near the same content.
- It **re-seeds `ContentSize`** from the new flat count.

### 7.1 In-page uniform grids: control-level band projection

`LazyGrid` may project app-supplied bands into one monotone control-local unit space: each band contributes an
optional fixed-height header unit followed by its uniform card rows. This remains consistent with “the virtualizer
does not group”: the app owns band boundaries and labels, while the control owns only prefix sums, global-index ↔
band-row mapping, exact spacer extent, and anchor preservation when the band plan changes. One collection facet uses
one `LazyGrid`; composing one grid/virtualizer per band is forbidden because each instance would independently observe
the same page scroller, reserve an estimated extent, and compete to preserve its anchor.

These in-page band headers are deliberately **not sticky**. `LazyGrid` realizes only the current row window, and the
existing `PinTop` parent clamp cannot express “push this header out at the next unrealized header” without nesting
competing clip/transform policies. True sticky section headers remain the `LazySection` seam: phase-7
`NodeFlags.StickyPinned` behavior described below applies when that engine primitive owns the full flattened section
projection.

**Sticky group headers** are a **phase-7 transform write**, not a layout change and not a special clip:

```
stickyHeaderLocalTransform.dy = min(scrollOffset, nextHeaderOrigin − headerExtent)
```

The active group's header is pinned to the viewport top (translate-Y) until the next header pushes it up. This
is written in phase 7 (animation/transform), marks `TransformDirty`/`PaintDirty` only (never `LayoutDirty`),
and the pinned header node is flagged `NodeFlags.StickyPinned` so it is **excluded from clean-span memcpy**
(its WorldTransform changes every scroll frame while its DrawList span stays clean — the batcher re-applies
the new transform to the cached quads, gpu-renderer §13 / threading-render-seam §3.2). Without `StickyPinned`
the clean-span reuse would memcpy a stale baked position; with it, the recorder re-records the pinned header's
span each frame the sticky offset moves (trivial — one header).

---

## 8. Incremental data load — the +1-frame latency contract

`UseInfiniteCollection` rides the existing worker + `IPlatformAppLoop.Post<TState>` edge (no new threading):

```
Cold open of a 10k list (app-requirements §3.2 worst-case):
  P4  ContentSize = 10k × 56 computed instantly (uniform path); getItem(i) returns LazyTrackItem skeletons
      for the ~40 window rows (page 0 not yet resident) → ~40 skeleton (shimmer-fill) rows realized.
  P6.5 UseVisibleRange fires → enqueue fetchPage(0) on the worker (tagged Token(RangeCts)).
  ───── worker decodes page 0 (off the frame loop) ─────
  later: worker Post<TState>(pageResult) onto the UI thread → applies into the data slab,
         bumps DataVersion, marks VirtualRangeDirty, RequestFrame(N+1).   ← NO synchronous re-loop
  P4(N+1) DataVersion != RealizedDataVersion → re-realize the CURRENT window (re-derive [first,last) from the
          NOW scroll offset — the user may have scrolled while the page loaded). getItem now returns real items.
  P5(N+1) keyed-LIS diff: the skeleton rows and the real rows share ItemKey (the key is the track id, stable
          across skeleton→real) → the diff UPDATES in place (not enter/exit); only IsLoaded-flipped rows
          PaintDirty; rows that scrolled off are exit-diffed; off-window page rows land in the data slab only.
  P8(N+1) re-record ONLY the ~40 PaintDirty rows; memcpy the 9,960 clean spans (no reset of the whole list).
```

**The contract: minimum +1 frame from page-arrival to pixels.** A worker page-result `Post` marks dirty +
schedules **frame N+1** — there is **no same-frame phase-3 apply** (architecture-spec §5.4 / reconciler-hooks
§4.2: v1 has no synchronous re-loop). On apply, the virtualizer re-derives the *current* realized window
(because the viewport may have moved during the fetch) and `PaintDirty`s only rows still realized; off-screen
fetched items populate the data slab without realizing nodes.

**Backpressure:** `fetchPage` requests ride a bounded `Channel<PageFetch>` with priority-drop of off-screen
requests under a fling (media-pipeline §4 `DecodeScheduler` discipline); `Cancel(RangeCts)` on range-exit
drops blown-past fetches. The skeleton→real transition is a `Post`+N+1 dirty, never a layout change (row height
is the fixed bucket, §6.3), so a page arriving never re-flows the list.

---

## 9. Zero-alloc story (the honest claim)

| Frame kind | Allocation |
|---|---|
| **In-window scroll** (no item boundary crossed) | **Transform-only frame** (phase 7 `-ScrollOffset` write). ~0 alloc. No phase-4 render, no reconcile, no realize. |
| **Boundary cross** (scroll crosses an item edge) | Re-render the **delta** rows only (ENTER rows). Phase-4 realize-delta allocates **bounded Gen0**: `Element` records for entered rows + one pooled `Element[]` window chunk (from `ArrayPool<Element>.Shared`). Survivors keep their `Element` via the 3-signal memo skip. |
| **Paint machinery (phases 6–13)** | **0 managed alloc.** Keyed-LIS scratch is `ChunkedArena` spans (reconciler-hooks §5.4); recycle is slab free-list push/pop; clean rows memcpy their DrawList spans; the window subtree re-records only ENTER/PaintDirty rows. |
| **Page apply (N+1)** | Bounded Gen0 (re-realize the window once). |

**The honest claim (folded — app-requirements §3.2, the central correction):** *phases 6–13 paint machinery
is 0-alloc; phase-4 realize-delta is bounded Gen0 (`Element` records + the pooled `Element[]` window chunk).*
It is **not** zero — it is **O(Δ-entered-rows) Gen0**, CI-gated by the per-phase alloc-tripwire (which asserts
==0 for phases 6–13 and a bounded budget for phase 4 during realize) + the process-wide BDN backstop
(hardened §4.5, validation.md).

**The `ArrayPool<Element>` ruling (CRITICAL — foundations / app-requirements §5 / reconciler-hooks §11).** The
window buffer is rented from `ArrayPool<Element>.Shared`, sized to `window + overscan + headers`, and returned
(cleared) each realize. It is **NOT** the cap-32 `ObjectPool<class>`: the cap-32 pool is an *edge* pool that
would **overflow precisely during list realization** (a 40+-row window exceeds cap 32). Renting from
`ArrayPool` reuses backing arrays across realizes (no churn) and clears refs on return so realized `Element`s
are collectable. This is the single most-cited critique catch (painpoints §99); getting it wrong reintroduces
GC pressure exactly where virtualization was supposed to remove it.

**The typed bound path's addendum (Operation ultra-fast GPU engine, P3).** `ItemsView.CreateBound<T>` (§3.4)
adds no NEW allocation category — a recycle is still "write the slot's index signal, let the equality-gated
binds settle" — but tightens two things the untyped bound path left to the app author: (1) `BoundItemScope<T>`'s
helpers each close over exactly one delegate (plus, for `Spans`, one reused `SpanBuffer`) at template-build
time, so a 1000-row template with ~15 bound channels per row realizes with **zero** additional per-channel
allocation on a steady recycle frame; (2) `FormatCache`/`FormatCache<TKey>` (§3.4) turn "format this int/duration
into a label" from a per-rebind `string` allocation into a dictionary/array probe against a string the process
already owns. Gate `gate.bound.typed-template-zero-alloc` (`BoundTemplateSuite`, VerticalSlice `bound` suite)
holds a 1000-row typed template to `HotPhaseAllocBytes == 0` on a settled steady frame and
`RebindFlushAllocBytes ≤ 2 KB` on the frame that actually shifts/recycles slots, with the template's own
`Builds` counter unchanged across the shift (a recycle is a signal rebind, never a template rebuild).

---

## 10. 13-phase placement + thread (canonical map)

All virtualizer work is on the **UI thread** (it mutates `SceneStore`/`VirtualState`/hook cells; it touches no
`ComPtr`/command list/fence — render-thread-ready by confinement, reconciler-hooks §12). Phase numbering is the
canonical 13-phase loop (architecture-spec §4.8; PUBLISH at 13a per hardened §2.2).

| Phase | Thread | Virtualization work |
|---|---|---|
| **1 pump** | UI | (nothing virtualization-specific) |
| **2 input-dispatch** | UI | Scroll/wheel/drag updates `ScrollOffset` (Input owns it). Set `NodeFlags.VirtualRangeDirty` **only if the offset crossed an item boundary** (uniform: `floor` changed; variable: Fenwick range changed). In-window scroll sets nothing here → transform-only frame. |
| **3 hook-flush** | UI | (nothing) |
| **4 render** | UI | If `VirtualRangeDirty` **or** `DataVersion != RealizedDataVersion`: `RenderItem` the new window into the pooled `Element[]` (§3.1). Else skip entirely (memoized). `getItem` may return skeletons (§8). |
| **5 reconcile** | UI | Keyed-LIS diff of the window vs prev children: ENTER → `CreateNode`+`InsertChild`; EXIT → `RemoveChild`+synchronous cleanups+`DestroyNode` (slot reuse consume-gated, §5.4). UPDATE survivors in place via mask diff — including same-slot survivors whose `Element` was rebuilt by a parent re-render (matching type+key ⇒ in-place diff; component rows keep identity; only scrolled-in/out rows mount/remove). |
| **6 layout** | UI | `VirtualLayout` two-pass (layout.md): extents → realized-row arrange. Uniform = O(1) `ContentSize`; variable = Fenwick + anchoring (§6.2). Writes `Bounds[]` (LOCAL) for realized rows + `ContentSize`. |
| **6.5 layout-effects** | UI | `UseVisibleRange.onChange` fires (range valid against arranged `Bounds`); `ScrollToIndex` (a layout effect) seeks. Media warm + page prefetch dispatched here (§3.3). `setState` here ⇒ mark dirty + N+1 (no sync re-loop). |
| **7 animation** | UI | `-ScrollOffset` → viewport-child `LocalTransform` (TransformDirty only — layout-free scroll). Sticky-header pin transform (§7). Skeleton shimmer animated-UV tick. Compose `WorldTransform[]` top-down. |
| **PUBLISH 13a** | UI | `SnapshotColumns.CopyInto` a free `SceneFrame` slot. WorldTransform of the whole realized window is re-copied during a live scroll (the documented up-to-subtree budget, threading-render-seam §3.2). `StickyPinned`/realized rows participate; nothing virtualization-special. |
| **8 record** | RENDER | Walk the realized window; ENTER/PaintDirty rows re-record; clean rows memcpy from the render-private prior arena (`IsLive ∧ epoch ∧ baked-geom hash`, gpu-renderer §13). Sticky-pinned header excluded from memcpy (§7). |
| **9 batch** | RENDER | Radix-sort sortkeys; the batcher re-applies the new `WorldTransform` to cached row quads (TransformDirty fast path — a scroll re-records nothing). |
| **10 submit / 11 present** | RENDER | Unchanged. |
| **12 passive-effects** | UI (N+1) | Page-fetch `Post` results applied here are *not* — they `RequestFrame(N+1)`; passive effects (subscriptions) for the collection run normally. |
| **13 arena swap** | RENDER/UI | Per-frame `ChunkedArena` reset (the keyed-LIS scratch); render-private DrawList arenas swapped by the render thread. |

**The one cross-thread contract:** slot reuse is consume-gated (§5.4). Everything else is single-writer on the
UI thread; the render thread only ever reads the published immutable snapshot.

---

## 11. Failure modes & edge cases

1. **Fling past 500 rows.** In-window frames are transform-only (0 realize). Each boundary frame diffs a
   ~40-key window (~few enter/exit, slab free-list, 0 paint-alloc). Blown-past page fetches + image decodes are
   `Cancel(RangeCts)`'d as ranges exit the prefetch margin (§4.2). No unbounded work; no per-frame realize of
   the whole list.
2. **`ItemCount` shrinks below `RealizedLast`** (items removed under the viewport). `DataVersion` bumps; phase-4
   re-realize clamps `[first,last)` to the new count; exited rows are removed-diffed; the anchor re-pins to
   `AnchorKey` if it still exists, else to the nearest surviving index.
3. **Duplicate `ItemKey`s** (the dev's `KeyOf` is not unique). The keyed map keeps last-write (reconciler-hooks
   §17.7); LIS still produces a valid (suboptimal) move set; no crash; diagnostic logged. Documented as a dev
   bug — `KeyOf` must be a stable unique identity.
4. **Decode→measure→relayout loop** — **prevented** by binding row height to the fixed decode bucket, never
   `NaturalSize` (§6.3). The `WgpuAnalyzer` should warn if a virtualized row's height expression references
   `UseImage(...).NaturalSize`.
5. **Stale async callback into a recycled slot** — dropped by the **request-epoch** in the hook cell (§5.1),
   not by `NodeHandle` generation (which does not bump on in-place recycle).
6. **Regroup mid-scroll.** `GroupVersion` bumps → extent table invalidated, anchor reset to a stable
   cross-grouping `ItemKey`, `ContentSize` re-seeded (§7). The viewport stays near the same content.
7. **Window buffer overflow vs cap-32 pool** — impossible: the window buffer is `ArrayPool<Element>`, never the
   cap-32 `ObjectPool` (§9, the explicit foundations / app-requirements §5 guard).
8. **A row binds a derived brush** (violates §5.3) — recycle would thrash `BrushCache`/the back-ref multimap.
   Caught by the `WgpuAnalyzer` warning; the runtime invariant is that rows carry only T0 static token
   `BrushHandle`s.
9. **`ScrollToIndex` to an unrealized variable-height index.** Uses the extent table's estimated offset to seek
   immediately; on the next frame the realized rows correct extents and the anchor re-pins so the target lands
   precisely (no visible jump because the target itself becomes the anchor).
10. **Empty collection / `ItemCount==0`.** `ContentSize=0`; no children realized; the host node clips an empty
    viewport; no work in any phase.
11. **Page fetch fails** (network error). The skeleton stays; `UseInfiniteResource` surfaces the error to the
    dev's error state (a retry affordance row); the failed range's CTS is not auto-cancelled (retry reuses it).
12. **Sticky header at the very top / bottom of the list.** `min(scrollOffset, nextHeaderOrigin − headerExtent)`
    naturally clamps: at the top the header sits at its own origin; pushed by the next header it slides up
    exactly one header's worth. No special-casing.

---

## 12. NativeAOT implications

- **No per-row closures.** `RenderItem`/`GetItem`/`KeyOf`/`FlatProjection` are fn-pointer-shaped delegates the
  dev supplies once (static methods or cached instance delegates), not minted per realize. Realizing 40 rows
  allocates 40 `Element` records (edge, bounded Gen0) but **0 delegates**.
- **`ItemKey`/`VirtualState`/`VirtualSpec` are blittable `unmanaged`** — `VirtualState` lives in a
  `SlabAllocator<T:unmanaged>`; `ItemKey` interns to `StringId`. No reflection, no boxing.
- **Generic instantiation is bounded.** `UseVirtual<T>`/`UseInfiniteCollection<T>` instantiate per item type
  `T` (finite, compile-known set — `Track`, `Album`, `Artist`, …); the heavy machinery (window realize, keyed
  diff, extent table) is **non-generic** (operates on `Element`/`NodeHandle`/`ItemKey`), so there is no
  generic-explosion of the diff/layout core per `T`.
- **No COM, no `ComPtr`, no command list, no fence** — the subsystem is pure C# over `ISceneBackend` + hooks
  (reconciler-hooks §14/§15). The macOS port ships it unchanged.
- **Source-gen.** Deps spans are lowered by `HookDepsGenerator` (dsl-aot §, reconciler-hooks §3.4); the row
  `Element`'s `Diff`/`MountWriter` are the same source-gen'd per-element switch every node uses.

---

## 13. Cross-platform / macOS boundary

**Everything in this subsystem is portable (zero Windows, zero D3D, zero COM, zero `ComPtr<T>`).** The
virtualizer is pure C# over `ISceneBackend`, `Element` records, the hook primitives, and the layout extent
table — all portable assemblies (`Reconciler`, `Scene`, `Layout`). It depends on Media/Theme only through
their *hooks* (`UseImage`, and the §5.3 *invariant* that rows do not call `UseDerivedBrush`), which are
themselves portable (the OS-specific decode/composite lives below the RHI/PAL/Text seams, ≥2 layers down).

| Concern | Portable? | Notes |
|---|---|---|
| `UseVirtual`/`UseInfiniteCollection`/`UseVisibleRange`, `VirtualState`, the keyed-LIS realize | **Yes** | Pure C# over `ISceneBackend` + `Element` |
| Extent table / `VirtualLayout` two-pass / anchoring | **Yes** | In `Layout` (the cleanest seam in the system — zero OS/GPU dep, architecture-spec §5.5) |
| Scroll input (`ScrollOffset` updates) | **Yes (PAL behind it)** | Wheel/touch/trackpad events arrive as portable `InputEvent`; macOS `NSEvent` momentum scroll maps to the same `-ScrollOffset` transform + inertia integrator (input-a11y) |
| Page fetch off-thread `Post` | **Yes (PAL)** | `IPlatformAppLoop.Post<TState>` — Windows message loop / macOS CFRunLoop, leaf-behind |
| Image warm/cancel via `UseVisibleRange` | **Yes** | `DecodeScheduler.Cancel` is portable; only the WIC/CoreImage codec leaf differs (media-pipeline) |

The macOS/Metal port reimplements only the PAL app-loop + the RHI/Text/codec leaves; the virtualization
subsystem ships **unchanged**. The one portability nuance worth naming: **momentum/inertial scrolling**
differs by platform (Windows precision-touchpad inertia vs macOS native momentum events) — but it is absorbed
entirely by the Input subsystem's inertia integrator feeding the same `ScrollOffset`; the virtualizer only
ever reads the resulting offset and never knows the source.

---

## 14. The SnapshotColumns / column-layout split (stated explicitly, per ownership resolution)

Per the cross-cutting ownership resolution: **threading-render-seam.md owns `SceneFrame`/`SnapshotColumns`/
`CopyInto` (the publisher-side POD); scene-memory owns the COLUMN LAYOUT those snapshot.** This subsystem adds
to neither's *shape* — it adds:
- two `NodeFlags` bits (`VirtualRangeDirty`, `StickyPinned`) read by phase-2/4 (UI) and, for `StickyPinned`,
  by phase-8 record (RENDER, via the snapshotted `Flags` column);
- one `VirtualState` SoA slab column whose **semantics** this doc owns and whose **storage shape** obeys
  scene-memory's SoA framework.

`VirtualState` is **NOT** part of `SnapshotColumns` — it is UI-thread-confined (like `LayoutInput`,
`InteractionInfo`, `A11yInfo`; threading-render-seam §3.1 "what is not copied"). The render thread never reads
`VirtualState`; by the time it records, the realized window is already child nodes with their own snapshotted
`Bounds`/`WorldTransform`/`NodePaint`/`Flags` (the standard ~120B/node copied set). The only virtualization
field the render thread observes is `NodeFlags.StickyPinned` (in the copied `Flags` column), which excludes the
pinned header from clean-span memcpy. So the split is: **virtualizer mutates `VirtualState` + realized child
columns on the UI thread → PUBLISH copies the realized children's standard `SnapshotColumns` → render thread
records them like any other nodes**, with `StickyPinned` the single bit that crosses.

---

## Changed vs the original synthesis

The amendments folded into this actualization (each ratifying a contract or closing a critique finding):

1. **`NodeFlags.VirtualRangeDirty`/`StickyPinned` are distinct bits, NOT the existing `Realized` bit.**
   `NodeFlags.Realized=1<<12` means "has a cached text/path realization still valid" (architecture-spec §2);
   conflating it with "row in the realized window" was the source-design naming bug. `VirtualRangeDirty` /
   `StickyPinned` are contiguous free bits (`1<<13`/`1<<14`, app-requirements §3.2), semantically separate.
2. **Recycling is `FreeNode`/`CreateNode` over the slab free-list — there is NO second `RecyclePool`.** The
   keyed-LIS diff *is* the recycler; the slab free-list *is* the pool. This avoids WinUI's `ElementPool`
   COM-detach pain (architecture-spec §5.4).
3. **The window buffer is `ArrayPool<Element>.Shared`, NEVER the cap-32 `ObjectPool`.** The cap-32 pool
   overflows precisely during list realization (a 40+-row window); this is the critique's CRITICAL catch
   (painpoints §99, app-requirements §5).
4. **Honest alloc claim:** in-window scroll = transform-only (~0); boundary = bounded-Gen0 delta-row render +
   pooled `Element[]` window; phases 6–13 paint machinery 0-alloc; only **ENTER** rows re-render (survivors
   memoized). It is O(Δ) Gen0, not zero — CI-gated (hardened §4.5).
5. **The `VirtualState` column is slab-backed (NOT arena-backed)** — it survives across frames (realized range,
   data version, live cancel ticket, anchor); the source designs' arena/slab contradiction is fixed in favor
   of the slab. Its semantics are owned here; its storage shape obeys scene-memory.
6. **Per-range `CancellationTokenSource` lifecycle** (allocate on live-range, cancel on overscan+prefetch exit,
   reset on host destroy) is the structural fling-cancellation; the **request-epoch in the hook cell** (NOT
   `NodeHandle` generation) is the deeper stale-callback backstop that survives in-place recycle (§5.1).
7. **Uniform vs variable policy owned here; extent-table mechanics deferred to `layout.md`.** Track rows pin a
   fixed app-layer density height to keep the uniform O(1) path valid; variable is forced when grouped or
   `ItemExtent==0`, with slab-backed Fenwick extents + `ItemKey`-anchored scroll correction.
8. **The decode→measure feedback-loop break:** row height binds the fixed decode bucket, never the late
   `NaturalSize` — a decode completing never changes layout, so no decode→measure→relayout loop (§6.3).
9. **Grouping = app-supplied flat `index→(kind,payload)` projection** (the virtualizer does not group); sticky
   headers = a **phase-7 transform** (`min(scrollOffset, nextHeaderOrigin−headerExtent)`) excluded from
   clean-span memcpy via `StickyPinned` — not a layout change, not an offscreen layer.
10. **Incremental load = +1-frame latency**, worker `Post` marks dirty + `RequestFrame(N+1)` (no synchronous
    re-loop — architecture-spec §5.4 / reconciler-hooks §4.2); skeleton→real shares `ItemKey` so it updates in
    place; shimmer is an animated gradient **fill**, not a `PushLayer` RT.
11. **Rows bind NO derived brushes** (theming §9 cross-subsystem invariant): row `Fill`/`Foreground` are T0
    static token handles only; only O(1)-per-screen page-level surfaces call `UseDerivedBrush`. This is what
    keeps recycle O(1) for Theme (no `BrushCache`/back-ref thrash at scroll velocity).
12. **Consume-gated slot reuse** across the render-thread seam (`QUARANTINE = RenderInFlightDepth + 1`
    (belt-and-suspenders, compile-asserted); =0 single-thread step 1): the virtualizer just `DestroyNode`s; the `QuarantineLedger`
    parks the slot. No virtualization special-casing.
