# Pitfalls — symptom → cause → fix

[← Guide index](./README.md)

Read this before debugging. Each row is a real failure mode of the signals-first model. 🤖 Agents: scan the
**Symptom** column to match what you're seeing.

## Reactivity

| Symptom | Cause | Fix |
|---|---|---|
| A run-once component shows a stale value forever | A `Component` whose `Render()` reads no signals renders **once**; `Ui.Text(sig.Value)` read the value one time | Use a bound prop: `new TextEl("") { Text = sig }` (signal-direct) or `Text = Prop.Of(() => f(sig.Value))`. In a render that should stay run-once, *everything dynamic* must be a bind / `For` / `Show`. |
| A binding never updates | The thunk used `.Peek()` (no subscribe) — or read a plain field, not a signal | Read `.Value` inside the thunk: `Transform = Prop.Of(() => Affine2D.Translation(sig.Value, 0))`. `.Value` subscribes the binding effect; `.Peek()` does not. |
| Setting a signal does nothing visible | Whatever should react never *read* that signal (no subscription exists) | Make the renderer/binding read `signal.Value` (in `Render()` to re-render, or in a bind thunk to update a node). |
| One cell stays stale after a list refresh | A bound row reads a reactive slot index but its bind captured a mount-time collection/snapshot; a fresh `Prop.Of` thunk on re-render does not replace the mounted thunk | Use `BoundItems.From`/`BoundItems.Project` with typed `ItemsView.CreateBound<T>`, and read `scope.Item.Value` inside every bound cell. Resolve actions from the current source instead of capturing an earlier row value. |
| A child component ignores new data from its parent | Constructor args are **frozen at mount** — the factory isn't re-invoked on parent re-render | Pass a **`Signal<T>`** or use **context**; the child reads `sig.Value`/`UseContext` and updates. Control factories should use a `Props` record + `Ctx.Provide` for runtime-changeable props. See [reactivity.md](./reactivity.md#props-dont-flow-through-constructors). |
| Infinite re-render / `Flush exceeded 1000 iterations` in logs | A `setState`/signal write happens **during render** (a render re-schedules itself) | Move the write into an event handler or `UseEffect`. Never write a signal a component reads from inside its own `Render()`. |
| Hooks throw / state lands in the wrong cell | Hooks called conditionally or in a loop — slot order shifted | Call hooks unconditionally, top-level, same order every render (the React rules-of-hooks; cells are slot-indexed). |
| `UseContext` returns the default, not the provided value | No `Ctx.Provide` ancestor for that channel above this component | Wrap the subtree in `Ctx.Provide(channel, value, child)`; the consumer must be a descendant. |
| `For`/`Show` doesn't update | The `When`/`Count`/`ItemAt` thunk read `.Peek()` or a non-signal | Read `.Value` inside the thunk so the boundary effect subscribes. |

## Performance

| Symptom | Cause | Fix |
|---|---|---|
| Dragging a slider tanks FPS | A `setState` per pointer-move re-renders the owning component every frame | Pass a `FloatSignal` to `Slider.Create` (compositor bypass — the one slider API), or hand-bind the value to `Transform`. Confirm `FrameStats.Rendered == false` on drag. |
| A small change relayouts the whole page | No layout boundary above the change → the up-walk reaches the root → full layout | Give the enclosing container explicit `Width`+`Height`+`ClipToBounds=true` so it's a boundary. See [rendering-and-performance.md](./rendering-and-performance.md#scoped-relayout). |
| `HotPhaseAllocBytes > 0` (zero-alloc check fails) | Allocation inside a bind thunk or hot effect body (`new`, LINQ, boxing, per-call closure) | Capture everything once at mount; the thunk must only read + write existing state. No allocation in phases 6–13. |
| Whole app re-renders on one interaction | State lives too high (at the root), so the root's render-effect runs | Move state down into the component that owns it; or bind the hot value instead of `setState`. |
| List with thousands of items is slow / leaks nodes | Not virtualized, or no stable `keyOf` | Use `Virtual.List`/`Repeater.ItemsRepeater` with `keyOf: i => stableId`. Only the window is realized; rows recycle. |
| Scroll re-realizes/relayouts every frame | (rare) something marks the viewport dirty each frame | In-window scroll is transform-only by design; check you aren't re-rendering the list component each frame (move its state out / bind it). |
| A virtualized list/grid allocates on every scroll frame (`HotPhaseAllocBytes > 0`) | A per-item closure or a per-item `TemplateParts` modifier is rebuilt on each realize; or a `PartDelta` lambda calls `new`/`Animate`/LINQ per item | Vary per-item chrome through `PartDelta` VALUES only (pure-value lambda, no allocation); keep the skin on the `ContainerFactory`/`SelectorVisual` seam; per-item structure uses `Opacity=0`/`Width=0` invisible-part flips, never add/remove children. See [control-fidelity §6](./control-fidelity.md#6-template-parts--one-generic-door-no-styling-knobs). |

## Layout & visuals

| Symptom | Cause | Fix |
|---|---|---|
| Content vanishes / is clipped to a tiny box | A `ClipToBounds` ancestor has zero/!wrong size, or a presented-size animation clipped it on frame 1 | Check the node's `Width`/`Height`; dump with `--fg dump`. Boundaries need real sizes. |
| A static `OffsetX`/`ScaleX`/`Opacity` you set "snaps back" each frame | An animation **or a bound `Transform`/`Opacity`** owns that channel; the reconciler won't also write the static value (else it'd fight the animator) | Drive the value through the bind/animation, not both. Pick one owner per channel. |
| Element not clickable | `HitTestVisible = false`, zero size, or no handler | Give it size and an `OnClick`/`OnPointerDown`; `HitTestVisible` defaults true. Bindable like `Visible`/`Fill` (E15) — a bound `false` clears the flag with no re-render; check for a thunk stuck at `false`, not just a static literal. |
| I set `.Sticky`/`Visible`/`Enter`/`Exit`/`Transition`/`WhileHover`/`Stagger`/`Layout`/`RelativeTo`/`MorphId` directly on an `Embed.Comp(...)` and nothing happened | These are base-`Element` props; before E14 (2026-09) a `ComponentEl` anchor never ran `Reconciler.WriteColumns` — `Mount` returned at `MountComponent` before reaching it and the `Update` reuse branch returned early too, so they were silently dropped | Fixed: `Reconciler.WriteAnchorColumns` now applies exactly this base-`Element` subset to the anchor from both `MountComponent` and the reuse branch (`component-props-contract.md` "Base props on the embed"). Layout-SHAPE props (`Fill`/`Margin`/`Shrink`/`Grow`/`Animate`/…) are still `BoxEl`-only and have no meaning on a transparent anchor — use the control's `Parts[PartRoot]` door for those instead. |
| A card's hover-revealed FAB / "…" (`HoverOpacity`) never appears once wrapped in `ToolTip.Wrap`, or stays hidden on grid cards | A wrapper with pointer handlers owns `PointerBit`, so the hover cascade and the lazy-mount seed treat it as the reveal's interaction scope — and it is never hovered itself | `ToolTip.Wrap` already sets `BoxEl.HoverScopeTransparent = true`; set it on any other pointer-listening wrapper that is not a control in its own right (gates `58e`–`58h`). |
| `CS0117: 'TextEl'/'ImageEl'/… does not contain a definition for 'HitTestVisible'` (or `OnClick`/`Focusable`/`Role`/`Cursor`/`Draggable`/`DropTarget`/`Repeats`/`TabStop`/…) | Interaction properties are declared only on `BoxEl`, not the abstract `Element` base — leaf element types (`TextEl`, `SpanTextEl`, `ImageEl`, `GridEl`, `ScrollEl`, `PolylineStrokeEl`, `IconLayerEl`, `IconGlyphEl`) don't have them | Put `Role`/`Focusable`/`Cursor`/`OnClick`/etc. on the enclosing `BoxEl`, not the leaf child. You almost never need to touch hit-testing on the child at all: cursor and hover-color resolution **walk up the ancestor chain** to the nearest node with an explicit `Cursor`, so a bare `TextEl` inside a `Cursor=Hand` Box "just works" — give the text only `Color`/`HoverColor`(/`PressedColor`), and the click/cursor/focus behavior on the Box. (Established idiom: `StageChrome.PivotLink`, `ContextBand.Link`, `LibraryPage.TitleLink`.) |
| Tab walks over buttons that are not on screen (a pinned bar before the page has scrolled) | `Opacity = 0` and `HitTestVisible = false` leave a control a Tab stop | Bind `BoxEl.TabSkip` on the part to the same signal: Tab and the arrow keys pass the box and everything in it by. |
| What a component plans from its parts' measured places (a scroll effect's range, a room's width) trails by one frame while a panel or a header eases | `SizeMode.Reflow` moves the parts after the frame's renders | `protected override bool FollowsLayout => true` on that component: it renders again in the same frame, after the ease's layout step. |
| Text doesn't wrap | `Wrap = NoWrap` (default) or no width constraint to wrap against | `text.Wrapped()` + a bounded width (explicit `Width` or a stretching parent). |
| Colors look wrong across themes | Hard-coded `ColorF` instead of tokens | Read `Tok.*` (e.g. `Tok.TextPrimary`, `Tok.FillCardDefault`); they follow `Tok.Use(theme)`. |
| `UseMeasuredBounds`/`UseMeasuredWidth` re-renders every frame (a "measured-bounds feedback loop") | The rendered root's size is **derived from its own measured size** — reading the measured value changes layout, which changes the measured value, forever | Measure an **outer, fixed** node instead of one whose size the render controls, or add a `quantum` to `UseMeasuredWidth` to absorb sub-quantum wobble. The value lands **one frame late** by design (written during layout ⇒ re-render next frame — never same-frame); a same-frame layout-effect sees the *previous* value. `--fg diag` (DEBUG) warns after >8 consecutive changing frames. |

## Lifecycle & effects

| Symptom | Cause | Fix |
|---|---|---|
| `UseEffect` cleanup never runs | The `Action` overload has no return-cleanup channel | Return an `Action?`: `UseEffect(() => { …; return () => dispose(); })`. The returned cleanup runs before each re-run and once at unmount (auto-tracked or deps-gated). |
| Cleanup-returning effect never re-runs / a fire-only effect fires only once | The lambda's `return`ed `Action` bound to the cleanup overload | Intentional for a cleanup effect. For a **fire-only** effect write a block body `() => { X(); }` (no `return <expr>`) so it binds to the plain `Action` overload. |
| A no-deps `UseEffect(fn)` re-runs unexpectedly | It's **auto-tracked** now (the default): any signal the body reads re-runs it | If you want run-once, pass `DepKey.Empty`: `UseEffect(fn, DepKey.Empty)`. If you want it keyed, pass a `DepKey` of the values it should follow. |
| `UseEffect(fn, DepKey.FromRef(x))` re-runs every render | A fresh lambda/instance each render is a new identity | `FromRef` keys on object **identity**, not `Equals` — pass a stable instance (hold it in `UseRef`/`UseMemo`), or key on a scalar/string instead. An in-place mutation of the same instance does **not** re-fire. |
| `UseEffect(fn, someArray)` won't compile | `params object[]` deps were removed — the one dep shape is `DepKey` | Convert: scalars/tuples convert implicitly (`, count` / `, (name, i)`); `>4` scalars use `DepKey.From(HashCode.Combine(...))` or `DepKey.Combine`; mount-once is `DepKey.Empty`. |
| Animation hook seems to do nothing | The hook seeds on `HostNode`, set after the first layout; or `deps` never changed | Animation hooks (`UseSpring` etc.) run in phase 6.5 once mounted; pass a `DepKey` `deps` that changes to re-target (`DepKey.Empty` = seed once). |
| A removed node lingers briefly | It has an exit animation (`BoxEl.Animate` with an `Exit`) — it's an orphan animating out | Expected; it's reclaimed on settle. Not a leak. |
| State lost when a component's element *type* changes at a position | Type-flip at a position remounts (state-loss is intentional) | Keep the element type stable at a position, or use a `Key`/`For` to preserve identity. |

## Workflow (🤖 agents especially)

| Symptom | Cause | Fix |
|---|---|---|
| Canon gate fails after editing `docs/design/` | A stale/superseded token reappeared in the live design tree | Fix the token, or add `<!-- canon-allow: reason -->`; re-run `powershell -File docs/design/check-canon.ps1`. Usage docs go in `docs/guide/`, not `docs/design/` (the gate scans `docs/design/` only). |
| Added an `Element` type but it doesn't render | Not wired into the reconciler | Give it a free `ElementTypeId`, then handle it in `Reconciler.Mount`/`Update` (and `ChildrenOf` if it has children). |
| AOT publish fails at the native link step | The shell isn't a VS Developer environment (`link.exe`/`vswhere` not on PATH) | The managed/IL-AOT analysis still validated; run the publish from a VS Developer prompt for the final native link. Don't treat the link error as a code defect. |
| Claimed a fix works without evidence | No verification run | Show the harness output / `FrameStats` (`Rendered`, `ComponentsRendered`, `HotPhaseAllocBytes`). Evidence before assertions. |

## Analyzer diagnostics (FGRP)

The in-repo Roslyn analyzer flags reactivity mistakes at build time (`FluentGpu.SourceGen`; warnings unless noted).

| Symptom | Rule | Fix |
|---|---|---|
| Frozen Element content slot — a child never shows updated content | FGRP001 (Warning) | Content assigned as a field inside `Embed.Comp(() => new T { … })` freezes at mount. Re-push via `Embed.Comp(props, factory)` + `[Props]`/`UseProps<T>`, use `Ctx.Provide`, or remount with a changed `Key`. |
| A bound channel never updates after the first render (or only when its owner re-renders) | FGRP002 (Warning) | A `Prop.Of` thunk captured a `var v = sig.Value;` snapshot — it refreshes only when the enclosing render re-runs (never in a run-once template). Read the signal's `.Value` *inside* the thunk instead. |
| A bind thunk fires once then goes dead | FGRP003 (Warning) | The `Prop.Of` thunk reads only `.Peek()` (no subscription). Read `.Value` inside it, or bind the signal directly. |
| An element expression statement has no effect | FGRP004 (Warning) | `Element` is immutable; a modifier (`box.Rounded(8);`) or `new BoxEl { … };` returns a new element you discarded — return/assign/add it to a children list. |
| A hook in a loop shifts state between iterations on reorder | FGRP005 (Info) | Positional-cell hooks key by per-line ordinal + index; key rows with `Flow.For` (a keyed child per item) or hoist the state out of the loop. Conditional hooks are fine. |
| A dep-gated effect/memo re-runs every render | FGRP006 (Warning) | `DepKey.FromRef(new …/lambda)` keys off a fresh identity each render. Hoist the reference or key on a value projection (`DepKey.From(...)`). |
| A declared channel silently paints `default(T)` | FGRP007 (Warning) | `default(Prop<T>)` is a static `default(T)`, not "unset". Give every `Prop<T> { get; init; }` channel on an `Element` record an explicit initializer (`= Tok.Foo` / `= 1f` / `= default`). |

## Quick self-check before committing an engine change

1. `dotnet build src/FluentGpu.slnx` — clean (Debug).
2. If you touched reactivity/layout/render: confirm `FrameStats.Rendered`/`ComponentsRendered`/`HotPhaseAllocBytes`
   are what you expect on the relevant interaction.
3. If you edited `docs/design/`: `powershell -File docs/design/check-canon.ps1` exits 0.
