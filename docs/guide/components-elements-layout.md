# Elements, layout, controls & theming

> **✅ Animation engine — signals-first rework landed + verified.** The declarative surface (`Transition`/`WhileHover`/`WhilePressed`/`WhileFocus`/`Enter`/`Exit`/`Stagger`/`Layout` + `UseSpringValue`/`UseAnimatedValue(DepKey)`) is now live, all over the unified `AnimValue` slab + analytical spring. The `Element` animation fields and `UseSpring`/`UseTransition`/`UseKeyframes`/`UseDrivenAnimation` hooks documented below still work (they seed the same slab; `AnimEngine` is its scheduler). Design, now implemented: [`../plans/animation-engine-rework-design.md`](../plans/animation-engine-rework-design.md).

[← Guide index](./README.md) · prerequisite: **[reactivity.md](./reactivity.md)**

## The element zoo

`Element` is an immutable record describing a node — cheap to build, never touches the scene directly. You compose
them in `Render()` and return the root. Build them with the `Ui.*` helpers (terse) or the records directly
(full control).

| Element | Builder | What it is |
|---|---|---|
| `BoxEl` | `VStack`/`HStack`/`Panel`/`ZStack`/`Card`/`Layer`/`Divider`/`Pill` | container + optional surface (fill/border/shadow/gradient/acrylic), the workhorse |
| `TextEl` | `Text`/`Heading`/`Icon` | a text/glyph run |
| `ImageEl` | `Image` | async, cached, residency-pinned bitmap (album art) |
| `ScrollEl` | `ScrollView` | clipping, scrolling viewport over one (oversized) child; `Scrolls = false` makes it a plain column on the same nodes (a rail that rides the page's scroller in another arrangement) |
| `SeriesEl` | `new SeriesEl { … }` (see [SeriesEl](#seriesel-a-bound-sample-series)) | a baseline area, a mirrored area or a stroke ribbon through ≤ 512 BOUND samples — per-frame geometry with no `PathData` |
| `GridEl` | `Grid`/`UniformGrid`/`AutoGrid` | CSS-grid container (Pixel/Star/Auto tracks) |
| `VirtualListEl` | `Virtual.List/Grid/VariableList/Custom`, `Repeater.ItemsRepeater` | virtualized collection (10k+ rows) |
| `ComponentEl` | `Embed.Comp(() => new C())`, `Embed.Comp(props, () => new C())` | embeds a child `Component` (2nd form re-pushes live props → `UseProps<T>()`; see [reactivity.md](./reactivity.md#props--re-pushed-to-the-child-embedcompprops-factory)) |
| `ContextProviderEl` | `Ctx.Provide(channel, value, child)` | provides an **ambient** context value (for concrete parent→child data prefer re-pushed props) |
| `ShowEl` / `ForEl` | `Flow.Show` / `Flow.For` | reactive conditional / keyed list |

### `Ui.*` builders (`src/FluentGpu.Engine/Dsl/Factories.cs`)

```csharp
VStack(float gap, params Element[] children)            // column flex
HStack(float gap, params Element[] children)            // row flex
Panel(Edges4 padding, float gap, params Element[] kids) // padded column
ZStack(params Element[] children)                       // overlay (last on top)
Spacer()                                               // flex spacer — grows to eat main-axis slack
Spacer(float px)                                       // rigid fixed gap on the main axis (never grows/shrinks)
Wrap(float gap, params Element[] children)             // horizontal wrap panel (children flow + wrap to lines)
Center(Element child)                                  // centers child on both axes in a box that fills its parent
AspectRatio(float ratio, Element child)                // box sized to width÷height (CSS aspect-ratio); derives the missing extent
Heading(string text)                                   // 28pt bold
Text(string text)                                      // 14pt body
Icon(string glyph, float size = 16, ColorF? color = null, string? family = null)
ScrollView(Element content, bool horizontal = false)
Image(string source, float w, float h, float corners = 0, ColorF? placeholder = null, string? blurHash = null, ImageTransition? transition = null)
Grid(TrackSize[] columns, float colGap, float rowGap, float rowHeight, params Element[] children)
UniformGrid(int columns, float gap, float rowHeight, params Element[] children)
AutoGrid(float minColWidth, float gap, float rowHeight, params Element[] children)   // responsive auto-fill
Card(params Element[] children)                         // Fluent card (fill+stroke+corners+shadow+pad)
Layer(Edges4 pad, params Element[] children)            // flyout/expander surface
Divider(bool vertical = false)                          // 1px hairline
SectionHeader(string title, string? caption = null)
Pill(string label, bool selected, Action onClick)
LinearGradient(float angleDeg, params GradientStop[] stops) / RadialGradient(params GradientStop[] stops)
```

### Modifiers (`src/FluentGpu.Engine/Dsl/Modifiers.cs`) — fluent per-element overrides

```csharp
box.Background(c).HoverColor(c).PressedColor(c).Border(c, width).Rounded(r).Pad(all) / .Pad(l,t,r,b)
   .Shadow(s).Elevate(preset).Gradient(g).BorderBrush(g, width).Acrylic(a)
   .Offset(dx,dy).Scale(s) / .Scale(sx,sy).Rotate(deg).Alpha(opacity)
text.Foreground(c).FontSize(px).Strong().Font(family).Wrapped().NoWrap().Trim().Ellipsis().MaxLines(n)
```

These return a `with`-copy — they don't fork a control's default style, so e.g. `Button.Accent(...).Rounded(20)`
just tweaks that one instance.

### Template parts (`src/FluentGpu.Engine/Dsl/TemplateParts.cs`) — lightweight styling of CONTROL internals

The one generic door into a control's template — CSS `::part` / WinUI lightweight styling, signals-native. Controls
export part-name consts (`Expander.PartHeader/PartChevron/PartClip/PartContent/PartRoot`) and a `Parts` field; app
code layers **any element props** onto any named part with a `with` expression:

```csharp
var stuck = new Signal<bool>(false);
new Expander
{
    Parts = new()
    {
        [Expander.PartHeader] = b => b with
        {
            ScrollBinds =                                      // CSS position:sticky — pin at top: 8px (one generic scroll bind)
            [
                new() { PinTop = 8f,                           //   clamp-to-top at an 8px inset
                        OnFlag = p => stuck.Value = p }        //   the :stuck observable — a PinTop bind's OnFlag fires per pin↔unpin flip
            ],
            Fill = stuck.Value ? Tok.FillSolidBase : b.Fill,   // restyle ANYTHING off the signal — reading subscribes
            BrushTransitionMs = Motion.ControlFast,            // …and the swap cross-fades (implicit brush transition)
        },
        [Expander.PartContent] = c => c with { Padding = Edges4.All(0) },   // edge-to-edge content
    },
}
```

Rules: (1) a modifier is a PURE `with`-copy of its input; (2) signal **reads** inside subscribe the owning control —
the granular `:stuck` restyle loop; never **write** a signal in a modifier, and use bound props (`Fill`/`Transform` set to a Func/signal)
for per-frame-hot values; (3) type-preserving — a modifier that changes the record type is ignored (parts *style*,
content **slots** like `Content`/`HeaderContent` *restructure*); (4) don't reshape `Children`; (5) the control
re-asserts its mechanics-critical props AFTER your modifier (toggle clicks, reflow specs, ref captures — chained, see
each part const's doc for the owned list), so you can restyle everything but break nothing; (6) one transform owner —
don't put a transform-owning `ScrollBinds` entry (a `PinTop` sticky / `StretchFromTop` hero bind) or a bound `Transform`
on a transform-owned part (e.g. the Expander clip mid-reveal, whose children the FlowReveal Parallax anchor shifts). **New per-control
styling knobs are banned**: if a prop's only job is to restyle one template part, it must be a Parts modifier instead.

`Expander.Options.AnimateContentResize` (default `true`) controls a distinct BEHAVIOUR, not a Parts style: `false`
scopes the 333/167ms disclosure tween to the open/close toggle itself, so a steady-open Expander whose content
resizes for an unrelated reason (e.g. a nested inline drawer expanding) re-lays out in one instant frame instead of
replaying the disclosure motion.

For a retained shared-element collapse, `MorphLeftTo` / `MorphTopTo` move the node's laid-out leading edges toward
viewport-space coordinates over the authored `ScrollRange`. The engine resolves the live source coordinate after
layout, including scroll and sticky-ancestor translation, so responsive heroes can morph their actual artwork, title,
and control nodes instead of cross-fading duplicate compact copies. Put the morph on a plain scene element (not a
`ComponentEl` anchor), use transform origin `(0,0)` when combining it with `ScaleUniform`, and keep one transform owner.

## Layout

Flexbox (Yoga-style) is the default; CSS-grid is available via `GridEl`. Key `BoxEl` layout props:

| Prop | Type | Notes |
|---|---|---|
| `Direction` | `byte` | 0 = row, 1 = column (default column) |
| `Gap` | `float` | inter-child spacing on the main axis |
| `Padding` / `Margin` | `Edges4` | inner / outer |
| `Width`/`Height`/`MinWidth`/`MinHeight`/`MaxWidth`/`MaxHeight` | `float` | `NaN` = auto/unset |
| `Grow`/`Shrink`/`Basis` | `float` | flex coefficients |
| `Justify` | `FlexJustify` | main-axis distribution |
| `AlignItems` / `AlignSelf` | `FlexAlign` | cross-axis alignment |
| `Wrap` | `bool` | wrap children to lines |
| `AspectRatio` | `float` | width÷height (CSS `aspect-ratio`); `NaN` = off. Derives the missing extent for a fluid box (the `Ui.AspectRatio` helper). One dimension stays unset, so an aspect box is never a layout boundary. |
| `ZStack` | `bool` | children overlay at the origin, painted in order (last on top) |
| `ClipToBounds` | `bool` | clip children — **and a layout-boundary signal** (see performance doc) |

Sizes are in DIP (device-independent pixels); the host scales by the monitor DPI. `Viewport.Size` (via
`UseContext`) gives the client size in DIP for responsive layout.

### `GridEl` auto-fill: `MinColWidth`, `MaxColumns`, `GridEl.AutoFillColumnCount`

`MinColWidth > 0` turns a `GridEl` into a responsive auto-fill grid (`Columns` ignored): it packs as many equal `1fr`
tracks as fit at that minimum and stretches them to the full width — CSS `repeat(auto-fill, minmax(min, 1fr))`.
`MaxColumns` (auto-fill only; `0` = unlimited) caps the packed count; the capped tracks **still share the whole width**
(they just grow past the minimum), so a "2–4 columns" grid is `MinColWidth = 232, MaxColumns = 4`.

The count is one public pure formula, shared by the layout engine (`FlexLayout.GridColCount`) and any app-side rule
that must predict it (a "2 rows × columns − 1 cells" plan, a skeleton with the loaded page's column count):

```csharp
int cols = GridEl.AutoFillColumnCount(innerW, minColWidth: 232f, colGap: 12f, maxColumns: 4);
// max(1, ⌊(innerW + gap) / (min + gap)⌋), clamped to maxColumns when > 0; 1 when innerW is ≤ 0 / NaN / ∞ or min ≤ 0
```

`innerW` is the grid's content width (its arranged width minus padding) — feed it the same width the grid will be laid
out at (e.g. from `UseMeasuredWidth`).

## Visuals on a `BoxEl`

`Fill`, `HoverFill`, `PressedFill`, `BorderColor`+`BorderWidth`, `Corners` (`CornerRadius4`), `Shadow` (`ShadowSpec`),
`Gradient` (`GradientSpec`, supersedes `Fill`), `BorderBrush` (gradient stroke — WinUI elevation border), `Acrylic`
(`AcrylicSpec`, per-node frosted glass). Composited (animate with no relayout): `OffsetX/OffsetY`, `ScaleX/ScaleY`,
`Rotation`, `Opacity`, plus interaction-driven `HoverScale`/`PressScale` (eased pop on hover/press).

**Where record-time hover/press comes from (interaction scopes).** A non-interactive box's `HoverFill`/`PressedFill`/
`HoverOpacity`/`TextHoverColor` follow the nearest *interaction scope* above it — the closest ancestor with a
click/pointer/pressed handler that is not `HoverScopeTransparent` (the same boundary rule as the hover cascade,
`IsNestedHoverBoundary`). Every scope starts its subtree from **its own** state: its eased `InteractionAnim` progress
when it has one, else its instant `Hovered`/`HoverWithin`/`Pressed` flags — never its ancestor's. So a card slot root
that only handles `OnPointerPressed`/`OnPointerReleased` (no anim row) still lights its own `HoverFill` children when
the pointer is on it, and an interactive row container that is merely `HoverWithin` (the pointer is somewhere in the
row) does not paint every card in it hovered. Want a listener that is *not* a scope (a ToolTip wrapper)? Set
`HoverScopeTransparent = true` — its subtree keeps reading the enclosing scope.

### `.Interactive(recipe)` — the one interactive-styling surface (`src/FluentGpu.Controls/Interaction.cs`)

Instead of hand-wiring `Fill`/`HoverFill`/`PressedFill` + a border ramp + `WhileHover`/`WhilePressed` on every clickable
surface, package them in an `InteractionRecipe` (a value struct) and apply it with one modifier. It's a **HYBRID** —
brushes ride the `BoxEl` field ramp (engine-serviced `HoverFade`/`PressFade`/`BrushFade`), geometry/opacity ride the
declarative `WhileHover`/`WhilePressed` + `Transition` motion token (the `press > focus > hover > rest` resolver):

```csharp
new BoxEl { OnClick = go }.Interactive(Interaction.Subtle);      // transparent → subtle hover/press
new BoxEl { OnClick = go }.Interactive(Interaction.Card);        // card fills + stroke + 0.985 spring press
new BoxEl { OnClick = go }.Interactive(myRecipe, isEnabled: on); // isEnabled=false → Disabled legs, no hover/press
new BoxEl { OnClick = go, Fill = on ? plate : ColorF.Transparent }.Interactive(Interaction.Subtle); // a caller-set brush wins while on

var myRecipe = new InteractionRecipe {                           // build your own
    Fill = new StateBrush(rest, hover, pressed, disabled),
    Stroke = StateBrush.Flat(Tok.StrokeCardDefault), StrokeWidth = 1f,
    HoverScale = 1.04f, PressScale = 0.96f,                       // 1 = none → While* scale
    HoverOpacity = 0.9f,                                         // NaN = none → While* opacity
    BrushMs = 83f, Motion = MotionTokenId.StandardSpring,        // brush cross-fade ms + While* dynamics
};
```

`.Interactive` is a pure `with`-expansion at construction (cold path, zero closures, zero per-frame alloc). Composition
rules it honors:
- **One transform owner.** If the box already carries a **bound `Transform`**, the recipe's `While*` motion half is
  skipped (the bound matrix owns the transform outright — a `While*` scale would fight it). The brush half still applies.
- **No stomping.** A `While*` leg the caller already set is preserved (caller wins), as is a caller-set `Transition`;
  channels the recipe doesn't name are untouched. A recipe with no motion (scales 1, opacities `NaN`) never touches
  `While*`/`Transition` at all.
- **`isEnabled: false`** applies the `Disabled` fill/stroke legs and sets `IsEnabled = false`, so the engine routes no
  hover/press progress (exactly how CheckBox/Button disable their ramps) and the motion half is suppressed.

**Theme-live presets** (get-only, re-read `Tok.*` on every access — a live theme/palette swap re-resolves them):

| Preset | Fill ramp | Stroke | Motion |
|---|---|---|---|
| `Interaction.Subtle` | transparent → `FillSubtleSecondary` → `FillSubtleTertiary` | none | none |
| `Interaction.ListRow` | same as Subtle (separate preset so list tuning can diverge) | none | none |
| `Interaction.Card` | `FillCardDefault` → `FillCardSecondary` | `Flat(StrokeCardDefault)` | `PressScale 0.985` + `StandardSpring` |
| `Interaction.Control` | `FillControlDefault` → `FillControlSecondary` → `FillControlTertiary` | `Flat(StrokeControlDefault)` | none |
| `Interaction.Tile` | `FillCardDefault` → `FillControlSecondary` → `FillControlTertiary` | `Flat(StrokeCardDefault)` | none |
| `Interaction.AccentGhost` | transparent → `AccentSubtle` → dimmer `AccentSubtle` | none | none |

> **Presets are an APP-AUTHORING surface. Framework controls keep their own WinUI-exact hand ramps — do NOT restyle a
> control (Button, CheckBox, list item, …) with a preset.** The recipe packages the *app's* clickable surfaces.

## Hooks reference (full)

State/derivation hooks are in **[reactivity.md](./reactivity.md)**. The rest:

### Animation (composited — no re-render, rides the compositor frame)
```csharp
UseSpring(AnimChannel ch, float to, SpringParams spring, DepKey deps = default)        // springs a channel to `to`
UseTransition(AnimChannel ch, float from, float to, float ms, Easing e, DepKey deps = default)
UseKeyframes(AnimChannel ch, Keyframe[] keys, float ms, bool loop = false, DepKey deps = default)
UseDrivenAnimation(AnimChannel ch, Keyframe[] keys, Func<float> source, float min, float max, DepKey deps = default)
// MotionHooks (extension methods on Component):
this.UseEntrance(float offsetPx = 24, object? key = null)   // Fluent show transition (TranslateY 24→0 + fade)
this.UseHoverScale(bool hovered, float to = 1.02f)          // card/button lift
```
These seed `AnimValue` slab channels on the component's node and animate by re-recording transform/opacity — **never
re-render, never relayout.** Prefer these (or a signal bound to a transform) for motion. `UseAnimatedValue(target, ms,
easing)` returns an eased scalar (lerp a color with it) and `UseSpringValue` its spring-backed sibling; under the
landed slab both advance on the compositor frame, so they are fine for continuous motion too.

**Enter/Exit delay (E20, Wavee Home redesign).** `EnterExit.DelayMs` (default `0f`) is an ENTER-only extra start
delay on an `Element.Enter` terminal (`(Opacity: 0f, Active: true, DelayMs: …)`), added on top of any parent
`Element.Stagger` delay a list/shelf already bakes in per child index (`index * Stagger`) — `AnimEngine.SeedEnter`,
the one place both Presence reveals and ordinary mounts seed a declarative enter, sums the two. A staggered zone's
own rows can therefore each carry a further individual hold (e.g. a card that should lag its siblings for a reason
besides its list position) without a second stagger group. Default `0f` sums to the pre-E20 delay exactly — no
behavior change for every existing `Enter`. `Exit` does not read this field.

### Images
```csharp
UseImage(string src, int decodePx, ImagePriority priority = ImagePriority.Visible, string? blurHash = null) // → ImageBinding (load state)
PrefetchImage(string src, int decodePx)                                                                     // warm before it scrolls in
```
`UseImage` subscribes the component to image-status changes (so a spinner→ready transition re-renders just it). To
actually paint, also use `Ui.Image(src, …)`. Album-art decode is off-thread, cached, residency-pinned while on screen.

### Lottie (`FluentGpu.Lottie` + `LottieView`)
```csharp
var source = LottieSource.FromFile(path);           // or FromString/FromUtf8 — parse+compile is lazy, cached, thread-safe
await LottieView.Preload(source);                    // optional: warm off the UI thread (~1-2ms/50KB asset)
LottieView.Create(source, size: 192f, new LottieOptions
{
    Loop = false, From = 0f, To = 0.5f,               // "play the first half once, then hold" (LottieOptions.RiseSetup)
    Recolor = c => c == brandBlue ? accent : c,        // applied ONCE at mount to every fill/stroke/mid-stop (RGB; alpha kept)
});
```
A Bodymovin/Lottie JSON document is parsed (`LottieParser`, a `Utf8JsonReader` forward walk — no DOM/reflection) and
compiled ONCE per `LottieSource` (`LottiePlan`, cached) into the SAME element/channel vocabulary every other Element
uses: a flat pre-order `BoxEl` group tree with `PathEl` fill/stroke leaves, driven by `AnimEngine.Keyframes` tracks —
no renderer/scene change, no per-frame geometry (every `PathData` is minted once at compile). `LottieOptions` (`Loop`,
`AutoPlay`, `From`/`To` window remap, `ReducedMotion` policy, `Recolor`) is frozen at mount like any component prop —
change it by remounting through a `Key`, not a live signal.

**Supported:** layer transform (position/anchor/scale/rotation/opacity, animated or static), shape/rect/ellipse
paths, fill/stroke paints (color, width, cap/join), trim paths (start/end/mode), precomp nesting + clipping, layer
visibility windows (`ip`/`op`), parenting, and 0-4 morphing bezier shapes per asset (compiled to a discrete "switch"
group of pre-baked samples with a step/Hold opacity track — never a per-frame morph, which would defeat geometry
caching). **Approximated** (each bumps `LottiePlan.Approximations`, reported per asset): gradient fills/strokes
(a solid mid-stop, not a real gradient — WinUI parity would need a new `FillPathGradient` opcode); animated stroke
width (an `Opacity = w(t)/w(last)` proxy — no engine stroke-width channel); animated color (frozen to its first key);
spatial position tangents (`to`/`ti` — falls back to a plain per-axis eased track, not an arc-length-sampled curve);
merge paths / repeaters (each child renders once, unmerged/unrepeated); an animated shape-group transform (baked to
its first-key value). **Dropped entirely** (`LottiePlan.DroppedLayers`): hidden layers, track-matte source/user
layers, layers with a Gaussian-blur/fill effect, and layers whose name matches `_emb|_shdw|shdw|emb_msk|Emboss|Shadow`
(ordinal, case-insensitive) — the decorative emboss/shadow convention Bodymovin exporters use. Not supported at all:
images, text layers, masks, expressions.

### SeriesEl (a bound sample series)
```csharp
sealed class Spectrum                                   // the producer: ONE reused buffer + ONE version signal
{
    public readonly float[] Buffer = new float[181];
    public readonly Signal<uint> Version = new(0u);
    public void Publish(ReadOnlySpan<float> v) { v.CopyTo(Buffer); Version.Value = Version.Peek() + 1; }   // rewrite, then bump
}

new SeriesEl
{
    Width = 720f, Height = 150f, Shape = SeriesShape.Mirrored,
    Samples = Prop.Of(() => new SeriesSamples(spectrum.Buffer, spectrum.Buffer.Length, spectrum.Version.Value)),   // .Value subscribes
    Gradient = new GradientSpec(GradientShape.Linear, 0f,                       // ≤ 4 stops BY AMPLITUDE (see below)
        [new GradientStop(0f, low), new GradientStop(0.7f, mid), new GradientStop(1f, peak)]),
}
```
`SeriesEl` is dynamic geometry from a **bound sample source** for the case `PathEl` cannot serve: a shape that changes
every frame (a spectrum, a waveform). A `PathData` per frame would mint a new content epoch and miss the realization
cache every time; `SeriesEl` has no `PathData` and no tessellation — the samples (0..1 heights, **at most 512**; extras are
dropped) travel with the draw command and the GPU expands them (`gpu-renderer.md` §5.3). `Samples : Prop<SeriesSamples>` is the
ordinary bound channel (a value, a `Prop.Of` thunk or a signal): `SeriesSamples(float[] array, int count, uint version)` is a view
over YOUR buffer, equal by array **identity + count + version**, so a producer rewrites the buffer and bumps `version` — the bind
re-fires once, copies the view into a scene-owned pooled array (so refilling the buffer for the next tick never mutates what a
frame already committed) and re-records just this node. Steady state allocates nothing. Fewer
than 2 samples (or an empty view) paints nothing and releases the pooled copy.

Three `Shape`s: **`Baseline`** (an area from the baseline up to each sample — the default baseline is the bottom edge),
**`Mirrored`** (an area ± each sample about the baseline — the default is the middle; the amplitude is measured against
HALF the height, so a sample of 1.0 reaches the top/bottom edge), **`Stroke`** (a `Thickness`-wide ribbon through the
polyline). `Baseline` (a fraction of the box height; `NaN` = the shape's default) and `Amplitude` (the height fraction a
sample of 1.0 reaches) tune the geometry; `Color` is the solid fill, and `Gradient` (≤ 4 stops, **offset 0 = the baseline, 1 = a sample
of 1.0**; its `Shape`/`AngleDeg` are ignored) replaces it with a ramp evaluated per pixel by amplitude. `Opacity` composes with
the ancestors'. `SeriesEl` is a leaf — no children, no pointer handlers, no declarative motion of its own (wrap it in a `BoxEl`
for `Enter`/`Exit`/`Layout`, exactly like `PathEl`). **No anti-aliased fringe in v1**: the fills are soft gradients and the
silhouette edge is hard. Preview it with `dotnet run --project src/FluentGpu.WindowsApp -- --screenshot series.png --shot series`.

## Controls (`src/FluentGpu.Controls/`)

Most controls are **element-returning factories** (call them in render); `NavigationView`/`PageHost` are `Component`s.
Every control has a `Style` record and reads theme tokens by default; most expose a global `…StyleOverride`, while
`Button` reads the axis-aware Button entry of the theme's control style table (`ControlStyles.ButtonStyle`, below).

**One creation idiom.** Every public control exposes exactly ONE canonical `X.Create(…)`; named variants are one-line
forwarders onto it — `Button.Accent/Standard/Subtle/Outline`, `InfoBadge.Dot/Count/Icon` (→ `InfoBadge.Create(kind, …)`),
`ProgressBar`/`ProgressRing`.`Determinate/Indeterminate` (→ `Create(FloatSignal? value = null, …)`, where a **null value =
indeterminate** and a signal = a determinate that tracks it), `NumberBox.CreateWithSpinners`. `Build` is never on the public
surface (`MenuFlyout.Build`→`MenuFlyout.Create`; `ItemContainer`/`CommandBarFlyout` bodies are internal). Controls without a
natural argument list take an **options record**: `NavigationView.Create(NavigationViewOptions)`,
`TitleBar.Create(TitleBarOptions)`, `OverlayHost.Create(Element child)`, and `TextBox`/`NumberBox` `.Create(signal, onChange,
…Options)`. (`NavigationView`/`TitleBar`/`OverlayHost` also keep their property-init fields for the in-repo probes/shells that
compose them directly, but `Create` is the documented path.)

```csharp
// Button = TWO orthogonal axes (Radix/CVA precedent): appearance selects the token ramp, size the geometry.
Button.Create(string label, Action onClick, ButtonAppearance appearance = Standard, ControlSize size = Medium,
              string? glyph = null, Style? style = null, bool isEnabled = true, TemplateParts? parts = null,
              ButtonPalette? palette = null)  // canonical — palette: swaps ONLY the color axis (Button.ButtonPalette.ForAccent(pageAccent) for a page/cover-accent Play button)
Button.Accent / Standard / Subtle / Outline(string label, Action onClick, Style? style = null, …)   // one-line sugar
IconButton.Create(string glyph, Action onClick, Style? style = null, …, ControlSize size = Medium)   // clamps Large→Medium (square)
ToggleButton.Create(string label, Signal<bool>? on = null, Action<bool>? onChange = null, Style? style = null, …, ControlSize size = Medium,
                     string? glyph = null, string? checkedGlyph = null, string? checkedLabel = null)   // glyph/checkedGlyph/checkedLabel: optional icon + checked-state content swap (E2)
ToggleButton.Controlled(string label, bool isChecked, Action<bool> onToggle, string? glyph = null, string? checkedGlyph = null,
                        string? checkedLabel = null, Style? style = null, …, ControlSize size = Medium)   // VALUE-CONTROLLED (no internal state) — a click calls onToggle(!isChecked) only; the checked value lives in the caller
RepeatButton.Create(string label, Action onClick, Style? style = null, …, ControlSize size = Medium)
HyperlinkButton.Create(string text, Action onClick, Style? style = null, …, ControlSize size = Medium)   // no appearance axis (link text, no fill)

Slider.Create(FloatSignal? value = null, Action<float>? onChange = null, SliderOptions? options = null,
              float length = 200, float thickness = 32, Style? = null, bool isEnabled = true, TemplateParts? = null)   // ONE API — signals-native (no re-render) ★
ScrollBar.Create(float fraction, FloatSignal? position = null, Action<float>? onChange = null, float length = 200, …)  // canonical = the full WinUI mouse scrollbar (signals-native); the legacy thin panning indicator is a distinct Create(float,float,Action,…) overload
SplitView.Create(pane, content, Signal<bool>? isPaneOpen = null, Action<bool>? onOpenChanged = null, …)   // controlled two-way pane state; light dismiss writes the signal + fires onOpenChanged
AnimatedIcon.Glyph(string glyph, float size = 16, ColorF? color = null, string? font = null, float hoverScale = 1.08f, float pressScale = 0.88f)
```

**Button variant axes.** `ButtonAppearance { Standard, Accent, Subtle, Outline }` and the kit-shared
`ControlSize { Small, Medium, Large }` are **orthogonal** — they are NOT a flattened product. Appearance dispatches
through one 4-arm `ButtonPalette` switch (the token ramp: fill/foreground/border + BackgroundSizing); size through one
3-arm `ControlMetrics` switch (padding/min-height/font/corner/icon). `Button.DefaultStyle(appearance, size)` composes
them into the same 24-member `Style` record, which survives as the **full-override escape hatch** (pass `style:` to win
outright). Standard/Accent are pixel-identical to before; Subtle uses the WinUI SubtleFillColor* ramp; Outline is a
documented Fluent-2 extension (solid stroke all states). `glyph:` adds a leading icon-font run. To restyle globally,
put a Button entry in the theme's control style table (`ThemeDefinition.Controls.With(ControlStyles.ButtonStyle, (appearance, size) => …)`, return a `Style`, or `null` to fall through to the composed default)
— it replaces the old per-appearance `AccentStyleOverride`/`StandardStyleOverride`. Sibling button-family controls
(`IconButton`/`ToggleButton`/`RepeatButton`/`HyperlinkButton`) adopt `ControlSize` too; a control may **clamp** an axis
value it can't honor (a small per-control table, Radix precedent): `IconButton` clamps `Large`→`Medium` to keep its
square glyph box sane, and `HyperlinkButton` doesn't expose the appearance axis at all (it is link text with no fill
chrome, so Subtle/Outline are meaningless).

**Compact (touch) sizes.** `ControlSize.Large` is the 40-DIP hit target a compact window asks for, and the non-button controls
take it too: `ContentDialog.CommandSize` (with `CommandMinWidth` and `UniformCommandWidths` so two 40-tall buttons share a narrow
card), `ComboBox.Create(…, size: ControlSize.Large)` (pass `width: float.NaN` to fill a column), `MenuFlyout.Create(…, size:)`
(40-DIP rows), `BreadcrumbBar.Create(…, size:)` and the toast lane's `ToastLaneStyle.ActionSize`. A NumberBox takes
`NumberBoxOptions.Style = NumberBox.DefaultStyle with { FieldHeight = 40 }`, a TextBox `TextBoxOptions.Height`; the title bar
narrows its lead pad and drag strip through `TitleBarOptions.RowSpacing`; the toast lane's margins and card widths come from the
`Toast.Lane` context (`Ctx.Provide(Toast.Lane, () => style, OverlayHost.Create(…))`). Every default is unchanged.

**`AccentSet` — a palette from any color.** `Tok.AccentDefault`/`AccentSecondary`/`AccentTertiary` shade the LIVE
system/override accent; `FluentGpu.Dsl.AccentSet.From(ColorF)` (`Dsl/Tokens.cs`) derives the SAME tiers (fill @
1.0/.90/.80 alpha, `.Subtle` @ .16, `.Text` the `AccentTextFillColorPrimary` shade, `.Ink`/`.InkSecondary` a
WCAG-picked on-fill ink) for a caller-held base color instead — a page/cover-extracted accent that never touches the
global `Tok` override. It shares its shade tier math with `Tok` (one function, `Tok.AccentFillShade`), so a custom
palette and the live accent read identically at the same base. `Button.ButtonPalette.ForAccent(ColorF)` builds an
Accent-shaped `ButtonPalette` from it — pass to `Button.Create(…, palette:)` for a Play button tinted by its page's
own accent rather than the OS/app accent.

**`ToggleButton`'s optional glyph/checked-label/pop (Follow, filter chips).** `glyph`/`checkedGlyph` add a leading
icon-font slot (`PartIcon` a `Style.GlyphSize`-square `BoxEl`, `PartGlyph` the `TextEl`); the glyph node's identity is
stable across a checked flip — only its codepoint swaps, never a remount — so `Style.OffGlyphForeground`/
`OnGlyphForeground` (null ⇒ ride the label's own ramp) and a checked-glyph POP both keep riding the same node.
`checkedLabel` swaps the label text while checked (`Style.LabelSwap` cross-fades it — the label IS keyed per logical
state there, so it *does* remount on the flip); `Style.ContentReflow` (a `LayoutTransition`, applied as the root's
`Animate`) lets that swap's width change reflow instead of snap. The pop (`Style.CheckedPopScale`/`CheckedPopMs`,
`MotionRecipes.Pulse`) fires ONLY on a USER-initiated false→true click — a click sets a `UseRef<bool>` flag *before*
writing the checked value, and a `UseLayoutEffect` keyed on the logical checked state consumes it exactly once;
a programmatic/data-driven flip (no click) never sets that flag, so it never pops. No glyph and no `checkedLabel` ⇒
the tree is byte-identical to the pre-E2 `ToggleButton` (still `[label]`, `Gap = 0`).
`ToggleButton.Controlled(label, isChecked, onToggle, …)` is the VALUE-CONTROLLED sibling of `Create` — the checked
value lives entirely in the caller (a signal, a saved-set membership check, …); a click calls
`onToggle(!isChecked)` and the control writes no checked state of its own (only the pop's click-vs-programmatic
bookkeeping is component-local, and it is never exposed).

**`Segmented` — presets via Parts, not knobs (E3, Wavee Home redesign).** `Segmented.Create(items, selectedIndex?,
onChange?, SegmentedOptions?)` is the compact 2–5-choice selector (`RadioButton` items by default; a `SelectionPill`
row tracks the selected item). Two named parts route content/chrome restyling per §6's rule ("could the caller write
`Parts[PartX] = el => el with {…}` instead? then they must"): `PartLabel` (the item's `TextEl` — e.g. a page-title
pivot's 28px/600 type in place of the default 14px control label) and `PartSelectionPillSlot` (the whole 3px
indicator ROW, not just the pill itself — `PartSelectionPill` — so `Visible = false` collapses the row out of
layout/paint/hit-test for a preset that carries selection through label weight/color instead). Two options extend the
keyboard/a11y surface without new knobs: `WrapFocus` (Left/Right wrap the roving focus stop at the ends instead of
clamping — off by default, byte-identical to pre-E3 output) and `ItemRole` (the per-item `AutomationRole`, default
`RadioButton`; set `AutomationRole.Tab` for a facet/pivot preset presented as a tablist). **The keyboard model is
unchanged:** arrows move the single roving focus stop only, they never select; click/Space/Enter commit selection on
the FOCUSED item. A facet pivot and a compact scroll-band preset (`FluentGpu.WindowsApp/Pages/BasicInputPages.cs`,
`SegmentedControlPage`) both read/write the SAME facet signal — two `Style`/`Parts` skins over one control, one
selection source of truth, the same pattern Home's `FacetRow` and its `CompactBand` use.
`SegmentedOptions.OnItemHoverChanged`/`OnItemFocusChanged` (E13, Wavee Home redesign, F24) hand back the hovered/
focused item's index (or `-1` for none) directly — they fire on EDGES only (once on enter/gain, once on leave/lose),
never a continuous stream of pointer moves and never a duplicate fire for the same edge. `OnItemFocusChanged` tracks
the roving FOCUS stop, same as arrows — not selection. Both replace the old per-item `Segmented.PartItem` closure
counter some callers used to recover an item's index and install their own `OnHoverMove`/`OnPointerExit`/
`OnFocusChanged` (an undocumented control internal); null (the default for both) wires nothing, so the tree is
byte-identical to pre-E13 output. `Style.ItemGap` (default `0f`, today's flush layout) is the root's item-row `Gap` —
a token bundle value, not a per-item margin. `Style.ItemPadding` (E19, Wavee Home redesign; default `default` — an
all-zero `Edges4`) is each item root's own `Padding`, applied independently of `ItemMinWidth` — e.g. a compact facet
band preset sets `(12,0,12,0)` so short pivot words ("All"/"Music"/…) get horizontal breathing room without widening
via a min-width floor that would also pad an already-wide label. Default zero is today's layout unchanged.

**`SelectorBar` — an optional `SelectorBarStyle` (E28, Wavee Home page-title pivot).** `SelectorBar.Create(items,
selectedIndex?, onChange?, parts?, icons?, style?)`; `style: null` is the stock WinUI template, byte-identical. A style sets the label type (`LabelSize`/`LineHeight`/`FontFamily`/
`CharSpacing`, and `RestWeight`/`SelectedWeight` — the label weight FOLLOWS selection), the foreground ramp
(`RestColor`/`SelectedColor`/`HoverColor`/`PressedColor`, null = the stock tokens), an optional hover/press plate
(`HoverFill`/`PressedFill` on the item's engine-serviced fill ramp — the 83 ms ControlFaster fade, radius 4),
`ShowPill = false` (no pill AND no reserved pill row), `ItemPadding`/`ItemHeight`/`ItemGap`, and `LeadingInset`
(a negative left margin on the first item so its TEXT, not its padding, sits on the page edge). Behaviour — roving
keys, the single tab stop, `onChange`, parts — is identical in every style.

**Trimmed rich text ends in the cut span's "…" (E29).** A `SpanTextEl` paragraph trimmed with `CharacterEllipsis`
draws the ellipsis in the style of the span the cut lands in (its face/weight, size and colour) — a 20-px semibold
title span + a 12-px tertiary subtitle span cut inside the subtitle ends in a small tertiary "…", not a base-size one —
and the cut reserves that ellipsis's own advance, so measure and render agree (`LineBreaker.FitEllipsisBySpan`). A glyph in a gap between spans, and plain `TextEl`, keep the base-style "…".

**Text alignment and tabular figures (`TextEl.TextAlign`, `TextEl.FontFeatures`; also on `SpanTextEl`).**
`TextAlign = TextAlign.Start | Center | End | Justify` places each line inside the text's OWN box, so a right-aligned
number no longer needs a `BoxEl { Justify = End }` wrapper (which broke for wrapped or stretched text). Give the text a
box wider than its content (`Width`, `Grow`, or a stretching column). Then:

```csharp
new TextEl(Prop.Of(() => $"{used.Value:0.0} GB")) { Grow = 1, TextAlign = TextAlign.End,
    FontFeatures = FontFeatures.TabularFigures }   // right-aligned, digits do not jitter as the value ticks
```

- A line's width leaves out its trailing spaces, so `"42  "` lines up exactly with `"42"`. A line wider than the box
  (no-wrap overflow) stays start-aligned and never moves left past the box. A trimmed line aligns by its trimmed
  width, including the "…".
- `Justify` spreads the spare width over the gaps between words on every line except the last line and lines that
  end in a hard break.
- Selection, caret, hit-testing, underline and strikethrough bars, and hyperlink rects all follow the aligned lines.
  The seam queries take an `alignWidth` (the node's laid width) for this. Alignment never changes the measured size.
- There is no paragraph direction yet: `Start` is left and `End` is right, even for RTL text.
- `FontFeatures` is a `[Flags]` set of OpenType features: `TabularFigures` (`tnum`), `LiningFigures` (`lnum`),
  `OldStyleFigures` (`onum`), `SlashedZero` (`zero`), and `StylisticSet01`..`StylisticSet20` (`ss01`..`ss20`). They
  apply to the whole run. A font that lacks a feature ignores it.

**`ProgressBar` — stretch to the parent (E5, Wavee Home redesign).** `ProgressBar.Indeterminate(width: float.NaN)` fills
whatever width its parent offers instead of a fixed DIP value (the facet-switch busy bar pinned across the content width
over a dimmed page). The resolved width is measured back from layout (quantum 4) and the sweep re-arms on every parent
resize; a finite `width` keeps the original bar untouched. The track is transparent in every indeterminate state — show a
1px track through the part, `parts[ProgressBar.PartTrack] = b => b with { Opacity = 1f }`.

### Charts (`src/FluentGpu.Controls/Charts/`)

Data-visualization primitives with one shared contract (the native port of shadcn/ui's `chart.tsx`): a `ChartSeries`
per series (key, label, colour, optional glyph — colour follows the entity, never its rank), a `CartesianData` table
(`Values[series][point]`, NaN = gap), and a frame (`CartesianChartOptions`) that owns the measured plot, axes, dashed
grid, hover crosshair + `ChartTooltip`, and keyboard stepping (←/→/Home/End/Esc). Every chart has `Style` +
`DefaultStyle` (tokens only) + `StyleOverride`. Default colours are a single-hue ramp off the accent
(`ChartPalette.Ramp`); a multi-hue palette is an app opt-in (`ChartPalette.Categorical`, fixed order, validated).

```csharp
var series = ChartPalette.Series([("desktop", "Desktop"), ("mobile", "Mobile")]);
var data = new CartesianData(months, series, [desktopValues, mobileValues]);

LineChart.Create(data, new LineChartOptions { Curve = ChartCurve.Monotone, Dots = ChartDotMode.Active },
                 new CartesianChartOptions { Width = 560, Height = 240, YAxis = new ChartAxisOptions { Show = true } });
AreaChart.Create(data, new AreaChartOptions { Stacking = ChartStacking.Stacked });        // NaN size = stretch (16:9)
BarChart.Create(data, new BarChartOptions { Orientation = ChartOrientation.Horizontal, Stacking = ChartStacking.Stacked,
                                            CellColor = (s, i, v) => v < 0 ? Tok.SystemFillCritical : null });
ChartLegend.Create(series, isActive: k => visible.Contains(k), toggleSeries: k => Flip(k));  // toggling is APP state
ChartTooltip.Content(data, index, new ChartTooltipOptions { Indicator = ChartTooltipIndicator.Line });

// Distribution primitives (the Wavee facts rail):
DensityPlot.Create(new DensityPlotModel(bpmValues, 60, 200) { Bands = bands, Marker = median, Ticks = ticks });   // KDE ridge + rug + clickable bands
SparkBars.Create(new SparkBarsModel(bars));                                                   // the 12-column stat-card strip
Waveform.Create(new WaveformModel(peaks, 64), progressSignal);                                // mirrored bars, bound played clip
```

Hover never re-renders series geometry (only the small active overlay subscribes to the index); pass your own
`Signal<int>` as `ActiveIndex` when the active category must persist or drive other UI. Pure maths is `ChartMath`
(KDE, nice ticks, stacking, curve controls, tick thinning).

### The controlled-input contract (every stateful control)

One uniform contract, so binding any stateful control is the same everywhere:

1. **Signal-in.** The canonical factory takes the controlled value as a **concrete signal** (`Signal<T>` / `FloatSignal`) — e.g. `ToggleSwitch.Create(Signal<bool> isOn)`, `CheckBox.Create(string, Signal<bool>)`, `RadioButtons.Create(items, Signal<int> selectedIndex)`. The control reads that signal *directly* (live) — you do **not** re-render the parent to change the value.
2. **`onChange` sugar.** An optional `Action<T>? onChange = null` runs on user interaction. Order is fixed: the control writes the signal **first**, then invokes `onChange`. A **programmatic** signal write (`sig.Value = …`) re-skins the control with **no** `onChange` echo (and never re-renders the owner) — so app code and user input can't feedback-loop.
3. **Auto-materialize.** Pass no signal and the control creates its own internal one (`isOn = null` ⇒ one code path — "uncontrolled" just means "the control made the signal"). `ToggleSwitch.Create()` toggles on its own; `ToggleSwitch.Create(mySig)` is externally controlled — same code path.
4. **The signal instance is a mount-time contract.** Swap the signal by re-keying the control (the reconciler re-wires element binds bound→bound on a re-render, but a control core's hooks/effects may hold the instance it mounted with).
5. **Closed callback-name set:** `onChange` (the controlled value), `onClick` / `onInvoked` (actions), `onCommit` / `onCancel` (editors), `onOpenChanged` (open state). There is no `onToggle` / `onSelect` / `onTextChanged` / `OnValueChanged`; `onChange` receives the NEW value (peek your own signal for the old one). The one documented exception is the **leaf `RadioButton`** (`bool isSelected, Action? onChange`) — the owning group/`RadioButtons` owns the shared selection signal.
```csharp
var on = UseSignal(false);
ToggleSwitch.Create(on, onChange: v => Save(v));   // v is the new value; `on` is live
```

★ **`Slider.Create` is the one slider API** (the old `Slider.Create(float,…)` / `Slider.Bind` / `Slider.Ranged` trio
is gone). It follows the controlled-input contract above: pass a `FloatSignal` (or omit it to auto-materialize), and a
drag writes that signal → the thumb/fill composited transforms update with **zero render/reconcile/layout**, at ANY
range (the slider-tank fix, now the default). `SliderOptions` (null ⇒ 0..1, tooltip enabled) carries range / step
snapping / ticks / vertical / header and the thumb value tooltip — the tooltip binds the same signal, so its readout
updates per-move without a bubble re-render (open/close is per-gesture-edge).

### Navigation
```csharp
var nav = new Navigator(new Route("home"));               // serializable back-stack
new PageHost(nav, route => Pages[route.Name]);            // renders top route; provides Nav.Context
// in any descendant:
var navigator = UseContext(Nav.Context);
navigator?.Push("details", itemId);                       // or .Pop(), .Replace(...)

// or the adaptive left nav:
new NavigationView {
    Items = [new NavItem("home","","Home"), …], Footer = [...], Header = "App",
    Content = key => Pages[key],
    OnSelect = key => { … },
    Navigator = nav,     // optional: select => nav.Replace(new Route(key)); initial selection follows nav.Current
};   // adapts Expanded/Compact/Minimal by Viewport.Size width (1008 / 641 thresholds)
```

#### Registry-driven routing (`RouteRegistry` + `[Route]`)

Instead of a hand-synced page switch, tag each page component with `[Route("key")]` and let the **RouteTableGenerator**
build the table at compile time (zero reflection, AOT-clean). `PageHost.Create(nav, registry)` then resolves the top
route through the registry — with a fallback for unknown keys, `KeepAlive` parking (state survives navigating away and
back), and per-route entrance transitions. One registry is the single source of truth for the page factory, and can
also derive a nav tree (`BuildNavTree`) and a search corpus (`BuildSearchIndex`).

```csharp
// 1. Tag pages (parameterless ctor, or a (Route)/(string) ctor to receive route.Arg):
[Route("home", Title = "Home", Icon = "", Category = "Main")]
sealed class HomePage : Component { public override Element Render() => body; }

[Route("playlist", KeepAlive = true)]
sealed class PlaylistPage : Component {
    public PlaylistPage(string id) { }                 // (string) ctor => gets route.Arg
    public override Element Render() => body;
}

// 2. Build the registry once and host it:
var registry = new RouteRegistry();
Routes.RegisterAll(registry);                          // generated from the [Route] attributes (FluentGpu.Generated)
registry.Add(new RouteDef("about", _ => Embed.Comp(() => new AboutPage())) { KeepAlive = true });  // runtime routes
registry.Fallback = r => Embed.Comp(() => new NotFoundPage());
var nav = new Navigator(new Route("home"));
PageHost.Create(nav, registry);                        // the one-liner router (Nav.Context + KeepAlive + transitions)
```

`RouteDef` carries `{ Title, Icon, Category, Order, ShowInNav, KeepAlive, Transition, SearchTerms }`. `NavTransition` is
`Default | None | Entrance` — `Default`/`Entrance` seed the engine's declarative `Enter`/`Transition` motion tokens on
the page root (a fade + slide-up), `None` snaps. Duplicate keys throw at runtime (`RouteRegistry.Add`) and are a compile
error from the generator (**FGRT001**); a page with no routable ctor is **FGRT002**, a non-`Component` is **FGRT003**.

### Overlays: Popup, Flyout & Toast

All three ride the shared `OverlayHost` (flip/nudge placement, live-anchor follow, focus save/restore, light-dismiss) —
mount one `OverlayHost.Create(root)` near the app root; resolve the service inside with `UseContext(Overlay.Service)`.

```csharp
// Controlled popup — open state owned by a Signal<bool> (the controlled-input contract). Light-dismiss / Escape write
// the signal BACK to false and fire onOpenChanged(false) once; a programmatic close (you set isOpen=false) never echoes.
var open = UseSignal(false);
Popup.Create(Button.Standard("Show", () => open.Value = !open.Value), () => body, open,
             onOpenChanged: v => …, placement: FlyoutPlacement.BottomLeft);

// Event-driven sugar (the ContextMenu.Attach precedent): chains OnClick (never clobbers) to open a content flyout.
var svc = UseContext(Overlay.Service);
Flyout.Attach(myBoxEl, svc, () => body);   // re-click closes via the light-dismiss scrim (no toggle state)
```

**Menus from buttons.** `IconButton.Menu(glyph, () => items, placement, toolTip:)` is the icon-only menu button (a "⋯"
or settings button in a toolbar or a small tool window). The items factory runs at each open (rows read live state); an
empty or all-disabled result opens nothing; re-click closes; Down/F4/Enter/Space open with the first row focused.
`DropDownButton.Create(label, items)` is the labelled one. Opening a menu yourself? Pass **`PopupOptions.Menu`**
(focus trap + light dismiss + `ConstrainToRootBounds = false`): the default options clamp the popup inside the window,
so a tall menu clips in a small window, while `PopupOptions.Menu` lets it escape into a popup window when it does not fit.
A frosted menu, CommandBar or flyout card that opens over a playing video leases a popup window for its frost on its own
(only the window's material can blur the video); nothing to pass.

```csharp
IconButton.Menu(Icons.More, () => [new MenuFlyoutItem("Settings", Icons.Settings, true, OpenSettings)], toolTip: "More");
svc.Open(() => anchor, () => MenuFlyout.Create(items, () => handle?.Close()), FlyoutPlacement.BottomLeft, PopupOptions.Menu);
```

**In-app toasts** live in a top-Z lane every `OverlayHost` auto-mounts (dormant when empty); the static API needs no
wiring:

```csharp
ToastHandle h = Toast.Show("Playlist saved.", new ToastOptions {
    Severity = InfoBarSeverity.Success,   // reuses InfoBar's severity visuals (shared SeverityVisuals — can't drift)
    Title = "Saved", DurationMs = 5000,   // 0 = sticky; auto-dismiss rides the host frame-clock timer queue
    ActionLabel = "Undo", OnAction = Undo, Closable = true });
Toast.MaxVisible = 3;   // stacked newest-nearest-edge, 8px gap; overflow waits in a FIFO queue. Toast.Placement = BottomRight.
Toast.CloseAll();       // hovering the strip PAUSES the remaining auto-dismiss time; enter/exit ride the Standard motion tokens.
```

> **Naming:** `FluentGpu.Controls.Toast` is the **in-app** toast (a card in the app window). It is a different type from
> `FluentGpu.WindowsApi.Notifications.Toast`, which raises an **OS notification** (Action Center) — different namespace,
> different surface. Alias one (`using OsToast = FluentGpu.WindowsApi.Notifications.Toast;`) when a file uses both.

**Anchor pinning** (`PopupOptions.PinsAnchor`, default true for anchored flyouts): while such an overlay is open its
anchor's auto-hide *scope* is pinned — auto-hide logic (a chrome idle-hide, a ToolTip dismissal timer) consults
`svc.IsAnchorPinned(scopeNode)` (true when an open pinning overlay is anchored inside that scope) and subscribes to
`svc.PinEpoch` for reactivity, so a picker opened from inside an auto-hiding surface keeps it alive. **Submenu
aim**: a menu cascade (`MenuFlyout`, a `CommandBarFlyout`'s overflow) stays open while the pointer travels from the
opening item toward the submenu's near edge (the macOS/Chrome hover-intent triangle), so passing sibling rows, gaps or
the space between popups neither closes it nor opens a sibling; a pointer that stops over a sibling gets it after the
WinUI MenuShowDelay. **Light dismiss is by bounds**: a press anywhere inside an input-blocking popup's card (padding,
headers, gaps, disabled rows) never dismisses it; only a press outside, Escape, or deactivation does.

### Virtualization (10k+ rows, bounded live nodes)
Every virtualized layout is a `RepeatLayout` preset; `ItemsView` (below) hosts them all. The low-level substrates:
```csharp
Repeater.ItemsRepeater(int count, Func<int,Element> template, in RepeatLayout layout, Func<int,string>? keyOf = null, int overscan = 4)
//   RepeatLayout.Stack(extent, horizontal) / .Grid(cols,h,gap) / .GridAuto / .GridFit / .Custom(IVirtualLayout)
//     .LinedFlow(lineHeight,…) / .SpanGrid(cols,rowH,gap,spanOf) / .HorizontalGrid(rows,w,gap)
//     .Measured(IMeasuredVirtualLayout) / .VariableList(estimate) / .GroupedList(headerIdx,headerH,itemEstimate)
//     .Wrap(gap) / .Inline(…)   ← non-virtual, for small collections
//   A grid's `gap` is the gap between the cells of a row AND between rows; `.WithRowGap(rowGap)` gives the rows their own (GridFit(min, 16).WithRowGap(12)).
//   A responsive grid (GridFit) re-fits its cell floor and BOTH gaps live on the mounted layout (anchor row kept), no remount.
```
Only the visible window (+overscan) is realized; scrolling recycles row nodes through the slab free-list. Provide a
stable `keyOf` so row state/identity survives recycling. In-window scroll is transform-only (no realize, no relayout).
`Repeater` is the advanced no-selection substrate; most apps want `ItemsView`. (`Virtual.*` are thin low-level
constructors used internally by `Repeater`/`ItemsView`; prefer the `RepeatLayout` presets.)

`LazyGrid` (`src/FluentGpu.Controls/LazyGrid.cs`) is the separate IN-PAGE substrate for a responsive grid with an
optional inline expanding drawer (rides the page's own `ScrollView`, not its own scroller); its `reveal:
ExpandedReveal` ctor option picks `Minimal` (default — move only as much as needed, do nothing if already visible) or
`AlignTop` (always land the clicked row's top under the sticky band, e.g. an artist page's album drawer).

### Collections — `ItemsView` and its presets
`ItemsView` is the premiere collection control: any `RepeatLayout` × any `SelectionModel` mode × any `SelectorVisual`
chrome × built-in drag-reorder, over one virtualized viewport. The former `ListView`/`GridView` controls are FOLDED
onto it as static presets (the control types no longer exist). The canonical **creation trio** takes the item count/
source + template + layout POSITIONALLY, and everything else in ONE `ListOptions` record:
```csharp
ItemsView.Create(count, itemTemplate, layout, options)                     // templated items (rebuilt per index)
ItemsView.CreateBound(count, rowScope => …, layout, options)               // signals-first bound slots (recycle by index-signal write)
ItemsView.CreateBound<T>(BoundItemsSource<T> items, scope => …, layout, options)   // typed bound slots (ListOptions<T>)
ItemsView.List(items, selectedIndex) / ItemsView.Grid(items, columns: 4)   // sugar presets forwarding to Create
```
`ListOptions` (a plain init-record, unpacked to component fields at factory time — the recycling hot path never reads it):
```csharp
new ListOptions {
  SelectionMode = ItemsSelectionMode.Multiple, Selection = model,     // selection
  IsItemInvokedEnabled = true, OnInvoked = i => …, OnChange = () => …,// invoke + selection-changed callbacks
  ItemText = i => …, IsItemEnabled = i => …, Controller = ctl,        // typeahead / enabled gate / imperative handle
  Overscan = 4, Grow = 1f, KeyOf = i => …, CountSignal = countSig,    // window + flex + keyed diff + reactive count
  Selector = SelectorVisual.AccentPill, ContainerFactory = …,         // item chrome (RenderItem path)
  PartDelta = (i, state) => new PartDelta(Fill: …, Corners: …),       // per-item VALUE variation (0-alloc, shape-stable)
  Transition = ItemCollectionTransition.Default,
  Scroll   = new ScrollOptions   { ScrollKey = …, SuppressScrollBar = …, AutoEdgeFade = …, OnScrollGeometryChanged = … },
  Reorder  = new ReorderOptions  { ItemDisplacement = …, DisplacementVersion = …, DraggedSlot = … },
  Insertion= new InsertionOptions{ AcceptKinds = […], IsSameList = …, SourceIndices = …, OnDeposit = … },  // drop/sort: the VIEW owns the geometry
  Entrance = new EntranceOptions { StaggerColdRealize = …, ItemFlipFrom = …, ItemFadeFrom = … },   // bound path
  // ── virtualization knobs ──
  ContentType   = i => rowKind(i),   // recycle-pool discriminator: heterogeneous rows only rebind within their type pool
  PersistentPrefixCount = 2,         // bound path: keep leading items mounted for native sticky/scroll-linked composition
  CacheExtentPx = 400f,              // pre-realize margin in PIXELS beyond the viewport (overrides row-based Overscan)
  RepaintBoundary = true,            // per-item paint isolation (IsolateLayout + clip) so an item can't relayout the list
  KeepAlive = i => rows[i].IsEditing,// #5: this row's slot parks HIDDEN off-window instead of recycling (state survives)
  KeepAliveCap = 8,                  // bounded keep-alive bucket (LRU-evicted beyond the cap — no leak)
}
```
- `SelectorVisual` picks the item chrome (AccentPill = the WinUI ListView accent bar; Check = the GridView corner
  check; FullRow = a full-bleed superset; Border = the default `ItemContainer` ring; None = app-drawn). A custom
  `ContainerFactory` overrides the preset.
- **Bound vs templated:** `Create` rebuilds a row Element per index (recycled by a window diff); `CreateBound` builds
  each row ONCE per slot and recycles by writing its index signal — a mid-edit `TextBox`/in-flight `UseResource` in a
  bound row survives recycling, and there is no Enter-transition replay.
- **`KeepAlive` (#5)** — a bound slot for a keep-alive item parks HIDDEN (detached, no layout/paint, effects/animations
  quiesced — the same `Flow.KeepAlive` parking mechanics) instead of index-rebinding when it scrolls off-window, so its
  live state is preserved until it re-enters the window or the bounded bucket (`KeepAliveCap`, default 8) LRU-evicts it.
- **`ContentType` (#16)** — heterogeneous bound rows (e.g. header vs track) only cheap-rebind within their content-type
  pool; a cross-type reuse rebuilds the slot (structure differs), never showing type-B data in a type-A subtree.
- **`PersistentPrefixCount`** — the first N bound items stay mounted as normal leading content children while the tail
  remains virtualized. Use it when a hero/header must own native `PinTop`, presented-height, or sticky-clip bindings and
  survive deep scroll. The retained prefix still occupies its logical layout slots and adds exactly N live roots to the
  ordinary window; it is not an overlay and not the hidden/parked `KeepAlive` state.
- **`CacheExtentPx` (#16)** — pixel pre-realize band; overscan stays row-based by default, this overrides it when set.
- **`RepaintBoundary` (#16)** — wraps each realized item container as a layout/paint boundary.
- Reorder rides the displacement channel (`ReorderOptions`); displaced siblings glide aside via an animated translate
  — a capability WinUI's own ItemsView lacks.
- **`Insertion` (`InsertionOptions`)** is the declarative drop/sort destination: the view already knows its viewport,
  scroll offset, measured item bands, persistent prefix and item count, so it owns slot resolution, the live gap
  (exactly `N × extent` for a same-list move, capped for a cross-list copy), the 2px accent line + terminal dot, the
  in-gap preview lifecycle, the source-row hide and the optimistic-membership handoff. You declare which payloads it
  takes, which rows they came from, and what to do on deposit — never a coordinate. See the drag & drop section below.

### `PagedShelf` — the size-reactive paged card rail (`src/FluentGpu.Controls/PagedShelf.cs`)
`PagedShelf.Create(items, cardAt, cardHeight, …)` fits equal cards to the measured width (`FillRowVirtualLayout.Fit`,
`[minCardW, maxCardW]`, `maxColumns`), virtualizes them through `ItemsView.CreateBound`, and pages them (chevrons /
`PipsPager` / hover edges / a `customPager`, or an external `ShelfController` when the pager lives in an app header).
The lead item (item 0) can be a wide hero:
```csharp
PagedShelf.Create(items, cardAt: SquareItem, cardHeight: CoverHeight,
    leadSpan: 2,                 // item 0 asks for 2 cells (a LIVE prop — re-pushed every render, like title/header)
    leadCardAt: WideLead,        // built for item 0 ONLY while that span is in effect; else cardAt, like any item
    leadMinColumns: 4);          // honour the span from 4 columns up (0 = the engine's half-row rule, 2*span+1)
```
- **The span is a request; the layout decides** (`FillRowVirtualLayout.EffectiveLeadSpan`): a single-row shelf honours
  `leadSpan` only once a page holds `FillRowVirtualLayout.MinColsFor(span, leadMinColumns)` columns — `2*span+1` by
  default (at least `span+1` ordinary cells beside the lead), or `max(span+1, leadMinColumns)` when the shelf sets its
  own minimum. Below that the lead collapses to a plain cell (never a lead that IS the row). Multi-row grids never span.
  That one helper is what the layout's geometry, the shelf's page count and the lead slot's template choice all share.
- **The template follows the cell, not the data** (`leadCardAt`): the shelf publishes the *effective* span on a
  signal only item 0's slot reads, so a resize that crosses the column threshold (or a live `leadSpan` push) re-renders
  exactly one card — `leadCardAt` mounts in a `2*cardW+gap` cell, `cardAt` in a plain one — as a keyed remount, never a
  hero patched into a square. With no `leadCardAt`, `cardAt` builds item 0 at every span, exactly as before.
- A span change also re-arranges the strip's viewport itself (`LayoutDirty | VirtualRangeDirty`) — the layout's
  `SetLeadSpan` is a field write, and nothing else would re-query `ItemRect` for cells already realized.
- `leadMinColumns`, like `snap`/`rows`/`lift`, is frozen mount configuration (it configures the hoisted layout instance);
  `leadSpan`/`leadCardAt` ride the re-pushed props.

**The `SkeletonProxy` idiom** — `PagedShelf`'s `ShelfProxy` above and `SettingsCard.Create`'s proxy
(`src/FluentGpu.Controls/SettingsCard.cs`) are both the same shape: `SkeletonDeriver` walks the author's real Element
tree to build the shimmer, but it can't see INTO a `ComponentEl` boundary — an opaque one falls back to one default
160-DIP bar, which is wrong for a control whose real content is a whole subtree (a shelf's cards; a settings card's
icon + header + description). The fix is `Embed.Comp(new ResponsiveBox.Props(w => RealContentAt(w), 0f, 0f), static
() => new ResponsiveBox()) with { DeriveRenderedOutput = true }` as the `Element.SkeletonProxy`: `DeriveRenderedOutput`
tells the reconciler to re-run the deriver over the `ResponsiveBox`'s OWN rendered output (the real content built at
its measured width) instead of stopping at the boundary, so the shimmer is the real icon/text/card shapes, sized to
the real slot — never a placeholder that reflows the moment data lands. `SettingsCard.Create`'s proxy hands
`Build(options, w)` straight through (it derives an icon bar + at least two text
bars, not one bar); `PagedShelf`'s `ShelfProxy` hands real cards at the fitted width instead of a placeholder.

## Window drag regions (`BoxEl.WindowDrag`)

In a custom-frame window (`AppOptions.CustomFrame = true` / `WindowDesc.CustomFrame`) any box can move the window. Declare
the role; never capture handles or push rects yourself:

```csharp
// A borderless overlay: the whole header drags the window; its buttons stay clickable.
new BoxEl
{
    Height = 40f, Padding = new Edges4(12, 0, 4, 0), AlignItems = FlexAlign.Center,
    WindowDrag = WindowDragRole.Drag,                    // or: header.WindowDragArea()
    OnContextRequested = e => OpenMyMenu(e),             // optional: right-click gets YOUR menu
    Children =
    [
        Text("Usage") with { Grow = 1f },
        new BoxEl { Children = [Button.Create("⟳", Refresh)] }.NoWindowDrag(),   // an interactive island
    ],
}
```

- **`Drag`** — the box's *visible* rect is a caption band: press-and-drag runs the OS move loop (Aero Snap included),
  double-click maximizes when the window is resizable. **`NoDrag`** — an island inside a drag area stays client; islands
  always beat drag bands. `WindowDragArea()` / `NoWindowDrag()` are the `BoxEl` modifiers (wrap a control in a `BoxEl`
  to mark it).
- **Live geometry, no effect of yours.** The host re-collects every declared box at frame phase 7.8 (after the scroll
  pose, before record): scrolling, resizing, transforms and ancestor clips are followed; a box scrolled out, collapsed
  (`Visible = false`), not hit-testable, or on a `Flow.KeepAlive`-parked page has no region. Nodes rendered into popup
  windows are skipped. The window receives a push only when the merged list actually changed.
- **Right-click.** A right-click on a drag band raises the nearest `OnContextRequested` under the point (the box's own
  or an ancestor's). With no handler the system menu (Restore / Move / Size / … / Close) still opens. Alt+Space is
  untouched.
- **Coexists with `TitleBar`.** App pushes through `InputHooks.SetTitleBarRegions` (the `TitleBar` control) compose with
  the engine list in first-match order: app islands + caption buttons → engine islands → engine drag bands → the app's
  catch-all caption band. So caption buttons always win and the title bar's band never shadows your island.
- **Standard frame:** the regions are ignored (the OS owns the caption); DEBUG builds print one diagnostic. Fullscreen has
  no non-client hit-test, so regions are inert there too. Regions are DIP and scale with DPI / app zoom automatically.

Gates: `--suite window-drag` (`gate.windowdrag.*` — order, flag, push-on-change, resize, retract, scroll, parked,
TitleBar coexistence, system-menu fallback, app context menu) and `gate.window.overlay-shape`.

## Drag & drop (declare intent, never coordinates)

Four one-liners cover the whole system (`src/FluentGpu.Controls/{DragDropFacade,DragChip,DragPreviewLayer,SortableMath}.cs`;
design canon: `docs/design/subsystems/input-a11y.md` §12 + `controls.md` §7.4):

```csharp
// 1. Draggable — defaults to DragLift.Stationary: the row STAYS in its slot dimmed to 0.4, and a chip is the visual.
row with { Draggable = Drag.Source(MyKinds.Resource, () => payload) }

// 2. The chip, declared ONCE per app as DATA — mount the layer at the app root (top of the root ZStack).
DragPreviewLayer.Of(DragChip.Resolve(state => state.Payload switch {
    TrackPayload p => new DragChipSpec(ArtSource: p.Art, Title: p.Name, Subtitle: p.Artist, Count: p.Tracks.Count),
    _              => DragChipSpec.None,
}))

// 3. A typed drop target — unwrap, caption, refusal, spotlight policy, spring-load and transparency are parameters.
DropTarget = Drop.Target<TrackPayload>(MyKinds.Resource,
    accepts: p => p.CanCopy, onDrop: (p, s) => Deposit(p),
    caption: p => $"Add {p.Count} tracks to {name}",
    refusalCaption: p => "Clear sorting to reorder",
    springLoadMs: 500, onSpringLoad: (p, s) => Expand(),
    transparent: p => IsSameList(p))            // "none of my business" — no accept, no refusal cue

// 4. A sortable list — see ListOptions.Insertion above.
```

- The framework renders the chip: opaque ≤280px card, art + title + subtitle, corner count badge + stacked backdrop
  for N≥2, a ~4° pickup tilt that FLASHES and eases flat, the caption row, a not-allowed glyph on refusal, the
  +16/+8 cursor offset and a window clamp. Apps supply data — never elements, never positions.
- **The chip follows on the compositor.** Its transform is BOUND to the engine's drag-position signals, so a pointer
  move re-renders nothing and allocates nothing; `UseDragState()`'s epoch is edge-triggered (begin/end, target,
  effect, refusal, caption, settle). Never place a preview from `state.Position` yourself.
- **A refusing target is transparent** — discovery continues to an accepting ancestor — so it is invisible unless you
  give it a `refusalCaption`. `DragState.Refused` (not `Effect == None`, which also means "over nothing") is what the
  not-allowed cue reads. Write the caption as the *reason and the fix* ("Clear sorting to reorder", "Can't edit this
  playlist"), never as a restatement of the failure — it is the only thing the user gets.
- **`refusalCaption` vs `transparent` — pick by whether the surface owes an explanation.** `accepts` returning false
  means "you aimed at me and the answer is no", and it must be paired with a `refusalCaption`. `transparent:` means
  "this gesture is none of my business": no acceptance, no cue, no spotlight, discovery walks past. Use it where a
  refusal would accuse scenery the drag is only crossing (a page body under a same-list reorder, a read-only album
  page's track table). The same choice exists on a list as `InsertionOptions.RefusalCaption` vs `.Transparent`.
- **Click-primary sources need a wider drag box.** A tab or a small nav row is clicked far more than it is dragged, and
  a mouse still travelling at button-down easily crosses the 4px box — promoting a drag and swallowing the click. Pass
  `Drag.Source(..., thresholdMultiplier: Drag.ClickPrimaryThresholdMultiplier)` (×2, WinUI's own list-item value). It
  scales the MOUSE box only; touch keeps the gesture arena's separate 8px slop.
- `BoxEl.BlocksDragArm` on a child (a card's play FAB, its "…" corner) stops the drag-arm walk, so pressing it is not
  a handle for dragging the card.
- Accessibility is outcome-equivalent, not a simulated keyboard drag: ship a menu command / Alt+Arrow that reaches the
  same mutation seam (`ReorderList.BlockLength` moves a multi-selection as one unit).

## Theming (`Tok` / `Theme`, `src/FluentGpu.Engine/Dsl/Tokens.cs`)

Read semantic tokens; never hard-code colors:

```csharp
Tok.FillCardDefault, Tok.StrokeControlDefault, Tok.TextPrimary, Tok.AccentDefault,
Tok.FillControlStrong /*slider rail*/, Tok.ScrollThumb, Tok.FocusOuter/FocusInner, Tok.ControlElevationBorder, …
```

```csharp
Tok.Use(ThemeKind.Dark);          // switch theme — one pointer write, re-themes the whole app
Tok.SetAccent(osAccentColor);     // inject the OS accent at startup
Tok.SetWindowBackground(color);   // Mica / window background
Tok.Use(myDefinition, ThemeKind.Dark);  // switch the WHOLE theme (colours, spacing, radii, type, motion, fonts) - a ThemeDefinition
var fonts = Tok.Definition.Fonts;                // typefaces: fonts.BodyPrimary, fonts.Icon (read at use)
```

`Theme.*` is a small back-compat facade forwarding to `Tok`. `FluentApp.Run` already wires the real OS accent + Mica.

The `Tok` color getters are **source-generated** (`TokAccessorGenerator`) from the `TokenSet` fields — a new
semantic brush on `TokenSet` gets its `Tok.*` accessor automatically (no hand-written forward to forget). Only
the getters with logic (accent-aware shades, the memoized elevation-border gradients, `WindowBackground`) stay
hand-written.

**On-media ink + scrim** (theme-invariant — ink over album art / video / dark scrims doesn't follow the theme):

```csharp
Tok.OnMediaPrimary / OnMediaSecondary / OnMediaTertiary   // white-alpha ink ramp (1.0 / 0.80 / 0.60)
Tok.MediaScrim                                             // black-alpha chip/pill/FAB scrim plate (~0.55)
Tok.ScrimBottom / Tok.ScrimTop                            // footer / hero scrim GradientSpecs (transparent↔black)
```

**On-accent contrast** — the legible ink (near-black or white) for text/icons on a solid accent fill, chosen by
the fill's WCAG luminance. `Tok.OnAccent` is **baked at accent-set time** (memoized per `Tok.Epoch`, which
`SetAccent`/`Use` bump), so paint reads a field with **zero per-frame contrast math**. For an arbitrary fill use
`ColorContrast.PickContrast(bg)` (near-black vs white) or `PickContrast(bg, darkInk, lightInk)`.

**Non-color tokens**: `Spacing` is the 4px grid (`XXS=2, XS=4, S=8, M=12, L=16, XL=20, XXL=24, XXXL=32, Gutter=24`)
with the semantic names (`PageWide/PageNarrow/Card/Inner/StackS/StackM/StackL` + `PagePadWide/PagePadNarrow/CardPad`
presets) re-pointed onto it. `Radii` adds `None=0, Card=8, Full=999` alongside `Control=4/Overlay=8/Pill=16`
(`ControlAll/CardAll/OverlayAll/PillAll/FullAll` presets). `Elevation`/`Typography` round out the non-color set. These are static PROPERTIES over `Tok.Definition` (`ThemeDefinition.Spacing`/`Radii`/`Type`/`Elevation`), so a `Tok.Use(definition, kind)` re-lays-out everything built from them: never read one into a `const`, a `static readonly` field or a parameter default (analyzer FGTH004 flags the fields). Start a custom theme from `ThemeDefinition.FluentDefault with { Spacing = ..., Radii = ... }`.

Next: **[rendering-and-performance.md](./rendering-and-performance.md)** — the frame pipeline and how to keep it fast.
