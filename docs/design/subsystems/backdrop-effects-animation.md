# fluent-gpu — Subsystem Design: Backdrop, Effects, and Connected/Implicit Animation

**Author scope:** ONE subsystem — the three meanings of "backdrop" (window Mica/Acrylic, editorial baked
backdrop, in-app live Acrylic), the `IEffectRunner` offscreen-effect seam, and connected/implicit/driven
animation built on the reworked `AnimValue` slab (see the rework banner below). Synced-lyrics *animation timing* lives here; lyrics *layout/
shaping* belongs to `FluentGpu.Media.LyricsLayoutEngine` (text seam) and is referenced, not redesigned.
**Video is out of scope** — the present-tree (`IVideoPresenter`, `DrawVideoCmd`, hole-punch, the multi-
visual DComp amendment to §5.1) is owned by `subsystems/media-pipeline.md`. This doc references the video
contract only where backdrop/animation must coexist with it (z-order, the same-Commit hole handshake).

> **✅ ANIMATION REWORK — LANDED + VERIFIED (this changes §5's as-built model).** The animation half (§5: connected /
> implicit / driven animation) has been reworked and the new engine is **as-built**: a POD **`AnimValue`** slab keyed
> `(node, channel)` + the analytical closed-form spring (sampled at absolute `t`, dt-deterministic) + a single
> fold-and-write-once compose pass + the declarative surface (`Transition`/`While*`/`Enter`/`Exit`/`Stagger`/`Layout`) +
> reduced-motion-as-a-value. The old phase-7 **`AnimTrack`** model + sub-stepped Euler + `InteractionAnimator` + the
> `AdvanceBrushAnims` ticker are **deleted** (hover/press/brush are now `HoverFade`/`PressFade`/`BrushFade` slab channels);
> `ConnectedAnimation` → `DetachedAnimSlab` / `SceneRecorder.RecordDetached` is wired behind the runtime property
> `ConnectedAnimation.DetachedFly` (set in code, default off). **The
> implemented design — now the canonical as-built reference for §5's animation contract — is
> [`docs/plans/animation-engine-rework-design.md`](../../docs/plans/animation-engine-rework-design.md)** (verified by 521
> VerticalSlice gates). The `AnimTrack`/Euler detail in §5 below is retained for the backdrop/effects-coexistence context
> + history; where it describes the motion *integration model*, the plan supersedes it. <!-- canon-allow: §5 animation model superseded by the implemented rework plan; AnimTrack/Euler text retained for backdrop-coexistence + history -->

**Authoritative inputs honored verbatim (referenced, never re-litigated):**
- THREADING: `hardened-v1-plan.md` §2 (13-phase→thread map, the PUBLISH seam, consume-gated quarantine,
  render-private ≥3 DrawList arenas, the two-fence split-resource retire). The render thread owns every
  `ComPtr`; the UI thread touches zero COM.
- SCENE/DRAWLIST: `architecture-spec.md` §4.4/§4.5, §5.4 (SoA columns, the 3 dirty axes + arena dirty-
  worklist, `WorldTransform[]` computed top-down in phase 7, the clean-span rule, `Detached` flag +
  deferred-free for exit animations).
- HOOKS/RECONCILE: `subsystems/reconciler-hooks.md` (the hook cell table, `DepKey`/`DepDeps`, effect
  timing, synchronous-on-unmount `RunCleanups`), `architecture-spec.md` §5.6 (structural enter/move/exit
  animations re-routed through this subsystem's handle-based API).
- RENDERER: `subsystems/gpu-renderer.md` §7 (PushLayer/PopLayer + the surface pool), §13.1 (the retained tiled
  composite — effect slices, the composite-time backdrop, retained self-blur surfaces), §0/§5.2 (`IEffectRunner` =
  D2D1/FXC behind a seam, the optional `Effects.D2D1` leaf, premul-alpha trap), `architecture-spec.md` §5.2 (`OQ-7`,
  resolved first to a persistent canvas RT and superseded 2026-09 by the retained tiled composite).
- ZERO-ALLOC/AOT: `dotnet10-csharp14-zero-alloc.md` (`[InlineArray]`, `allows ref struct` sink walk,
  C#14 compound assignment, `[LibraryImport]` for flat C, `[GeneratedComInterface]` for cold/warm COM,
  hand-vtable only on the generated hot path).
- APP FOLD-IN: `app-requirements-waveemusic.md` §3.4 (the requirement source; every "ADD" below is from it).

This document is decisive. Where a choice is made it is stated as MADE with the losing option and the
reason. Open questions are flagged `OQ-n`. New cross-subsystem contract additions are flagged `FA-n`.

---

## 0. The one-paragraph thesis

> Keep "backdrop" as **three physically different mechanisms that never share an implementation**: (1)
> *window* Mica/Acrylic is the OS compositor's pixels behind a transparent root — a pure PAL seam
> (`IBackdropSource`), **zero renderer change**; (2) the *editorial* backdrop is a **persistent baked
> texture** the app addresses as an ordinary `ImageHandle`, owned by a private cap-2 LRU and a separately-
> keyed blurred-source cache, **not** the shared per-frame surface pool; (3) *in-app* Acrylic is a live
> composite-time backdrop — a mini-composite of the retained tiles beneath the overlay, blurred and tinted, with no
> back-buffer read (as built: `gpu-renderer.md` §13.1e; it superseded the canvas-RT snapshot). All offscreen
> pixel work routes through one `IEffectRunner` seam (D2D1 on Windows, MPS later), so Metal is a leaf swap.
> **Connected and implicit animation** are entirely phase-7 `AnimTrack` writes into `LocalTransform`,
> `Opacity`, and a new cold `EffectAux` column — **always Transform/PaintDirty, never LayoutDirty** — with
> a dedicated `DetachedAnim` slab that survives the *synchronous-on-unmount* hook-cleanup contract and pins
> the animated `ImageHandle` for the animation's life. The `AnimTrack.DrivenClock` decouples the timeline
> source from the frame clock for scroll-fade and playback-synced lyrics. **`AnimTrack` carries a second
> integration MODE** — beside time-normalized easing, a **spring integrator** (mass/stiffness/damping + a
> velocity field on the track) so an interrupt **retargets** by seeding the new track with the instantaneous
> velocity (no snap, no overshoot bug); **`animateContentSize` / item-placement auto-layout-change tweens** are
> seeded from the double-buffered prev-frame `WorldBounds[]` (FrameCache) read at phase 6.5 vs the new
> phase-6 `Bounds` — a **transform** delta tween, never a relayout; **general shared-element** generalizes the
> connected-anim overlay to any tagged source/dest pair (not only album-art); and **motion tokens** (named
> durations/easings/spring constants) ride the theming token machinery so motion is themeable and reduced-
> motion-aware at one seam. All of it is **Transform/PaintDirty, never LayoutDirty**.

---

## 1. Where this subsystem lives (assemblies) and the data-flow

```
                         user hooks (UseImageBackdrop / UseImplicitTransition / UseConnectedAnimation /
                                     UseDrivenAnimation / UseAcrylic / UseReducedMotion)
                                            │ thin UseRef/UseMemo/UseEffect compositions
        ┌───────────── FluentGpu.Media (portable) ──────────────┐   ┌──── FluentGpu.Animation (portable) ────┐
        │ BackdropBaker, BackdropRtCache(cap-2), BlurredSrcCache │   │ AnimTrack, AnimEngine, DetachedAnimSlab │
        │  BakeTicket, AcrylicPass (FrameGraph step authoring)    │   │  Curve/Easing, DrivenClock, ReducedMotion│
        └───────────────────────┬────────────────────────────────┘   └──────────────────┬──────────────────────┘
                                │ writes EffectAux/LocalTransform/Opacity columns + ImageRefTable bakes
                                ▼  (UI thread phase 4/6.5/7 authoring → PUBLISH → render thread phase 8/13 execution)
        ┌──────────────── FluentGpu.Scene (SoA) ────────────────┐   columns: NodePaint, NEW EffectAux (cold slab),
        │ SceneStore + EffectAuxTable + BackdropRef + ImageRefTbl │   BackdropRef; opcodes via DrawList arenas
        └───────────────────────┬────────────────────────────────┘
                                ▼  (render thread, phase 8 record / 13 bake-drain — owns every ComPtr)
        ┌──────────────── FluentGpu.Render ─────────────────────┐   PushLayerCmd{Effect}, DrawImageCmd(baked RT),
        │ DrawListRecorder, Batcher, FrameGraph, LayerPool        │   DrawShadowCmd; AcrylicPass two-pass schedule
        └───────────────────────┬────────────────────────────────┘
              IEffectRunner seam │ (POD: EffectChain handle + src/dst TextureHandle + params; ZERO COM)
        ┌───────────────────────▼────────────────────────────────┐   ┌──── FluentGpu.Pal (iface) ────┐
        │ FluentGpu.Effects.D2D1 (OPTIONAL leaf, Hosting-only)    │   │ IBackdropSource, ISystemColors │
        │  D2D1 effect graph (GaussianBlur/Shadow), FXC noise PS,  │   └──────────────┬─────────────────┘
        │  ComputeSharp.D2D1 transpiler reuse (the noise kernel)   │     impl: FluentGpu.Windows (Pal/ folder)
        └──────────────────────────────────────────────────────────┘     (DWM/DComp backdrop sibling visual)
```

**Assembly placement (honors the §7 acyclic DAG + `app-requirements` §5 new-assembly fold-in):**

| Type / seam | Assembly | Why |
|---|---|---|
| `AnimTrack`, `AnimEngine`, `DetachedAnimSlab`, `Curve`/`Easing`, `Spring`/`SpringState`, `DrivenClock`, `ReducedMotionState`, `ContentSizeAnimator`, `SharedElementRegistry`, `MotionTokens` | **`FluentGpu.Animation`** (exists; dep Scene+Foundation) | Phase-7 timelines already specced to live here (§7 DAG). Springs/retarget/content-size/shared-element are all phase-7 column writers (Transform/PaintDirty). |
| `MotionTokenId`/`MotionTokenTable` *machinery* (named durations/easings/springs) | **`FluentGpu.Dsl`+`FluentGpu.SourceGen`** token machinery (referenced); **semantics here** | Reuses theming's `Tok.*` source-gen + `FrozenDictionary<TokenId,…>` per-theme table; this doc owns the *motion* token family + reduced-motion projection (§5.8). |
| `EffectAux` column, `BackdropRef`, `EffectChainTable` | **`FluentGpu.Scene`** (cold SoA slab + side table) | Co-located with `SceneStore`; read by record (phase 8). |
| `BackdropBaker`, `BackdropRtCache`, `BlurredSrcCache`, `BakeTicket`, `AcrylicPass` author-side | **`FluentGpu.Media`** (NEW, portable; dep Foundation + Rhi/Text iface) | Editorial backdrop shares the image-pipeline residency machinery from `media-pipeline.md`. |
| `UseImageBackdrop`/`UseAcrylic`/`UseImplicitTransition`/`UseConnectedAnimation`/`UseDrivenAnimation`/`UseSyncedLyrics`(timing)/`UseReducedMotion` | thin compositions in **`FluentGpu.Media`** + **`FluentGpu.Hooks`** convenience | `UseRef`/`UseMemo`/`UseEffect` over the above; `DepKey`-span deps. |
| `PushLayerCmd{Effect}` recording, `FrameGraph` two-pass scheduling, `LayerPool` | **`FluentGpu.Render`** | Offscreen RT machinery already owns layers (§7). |
| `IEffectRunner` (seam) | **`FluentGpu.Render`** interface; impl in **`FluentGpu.Effects.D2D1`** (OPTIONAL leaf) | Windows-only D2D1/FXC behind the seam; Metal supplies MPS. |
| `IBackdropSource`, `ISystemColors` (referenced) | **`FluentGpu.Pal`** iface; **`FluentGpu.Windows` (Pal/ folder)** impl | DWM/DComp; OS leaf referenced only by Hosting. |

All acyclic; `FluentGpu.Media`/`FluentGpu.Effects.D2D1`/`FluentGpu.Windows` (Pal/ folder) are referenced **only by
`Hosting`**. `Animation` already sits below `Hosting` in the §7 graph.

**Portability boundary in one sentence:** everything above the `IEffectRunner`/`IBackdropSource` seams is
portable C# (math, POD, column writes, FrameGraph policy); the only Windows code is `Effects.D2D1`
(D2D1/FXC) and `FluentGpu.Windows` Pal/ (DWM/DComp). macOS reimplements those two leaves (MPS + `NSVisualEffectView`)
and recompiles the rest unchanged.

---

## 2. The three backdrops, kept hard-separated

### 2.1 Window Mica / Acrylic — PAL only, zero renderer pixels (MADE)

The window background blur/tint is **the OS compositor's pixels behind our transparent root**, not anything
we paint. We expose one PAL seam and clear our root transparent so DWM composes Mica through.

```csharp
namespace FluentGpu.Pal;

public enum HostBackdropKind : byte { None, MicaBase, MicaAlt, AcrylicHost, Blurred }

public interface IBackdropSource          // owned by FluentGpu.Windows Pal/; referenced via Hosting
{
    // Idempotent; safe to call on theme/HC/accent change. tint is sRGB straight-alpha.
    void SetWindowBackdrop(NativeHandle window, HostBackdropKind kind, ColorF tint);
    bool TryGetEffective(NativeHandle window, out HostBackdropKind kind);   // HC may force None
    uint Epoch { get; }   // bumps on a host-backdrop capability change (rare); projects into DepKey
}
```

- **Windows impl (`FluentGpu.Windows` Pal/):** `DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_*)` for
  Mica/Mica-Alt/host-Acrylic on Win11; on older builds (no `DWMWA_SYSTEMBACKDROP_TYPE`) fall back to a
  **DComp backdrop sibling visual placed BELOW our swapchain visual** carrying a `CreateBackdropBrush`/
  blur effect group. Either way the **swapchain back buffer is cleared transparent (premul 0)** in the
  window-chrome region so the composited Mica shows through (the existing `BGRA8_UNORM` + `PREMULTIPLIED`
  DComp present from §5.1 already supports this; the only change is the *clear color is transparent*, set
  once at window setup — not per frame).
- **HC:** `ISystemColors` reports HighContrast → `IBackdropSource.SetWindowBackdrop(..., None)` + the root
  paints an **opaque** HC `sys.Window` fill (no transparency under HC, per the theming contract).
- **macOS:** `NSVisualEffectView` (`.material = .hudWindow`/`.sidebar`) behind a layer-backed transparent
  `CAMetalLayer`. Same seam, leaf swap.

**13-phase placement:** none. `SetWindowBackdrop` is called from a `UseEffect` (passive, phase 12) keyed on
`(HostBackdropKind, ISystemColors.Epoch, HighContrast)` — human-timescale, off the paint path. **Zero
DrawList opcode, zero renderer cost, zero per-frame work.** This is the cheapest of the three and the only
one with no GPU footprint of ours.

```csharp
// FluentGpu.Hooks convenience (Media-thin)
void UseWindowBackdrop(HostBackdropKind kind, ColorF tint);   // → UseEffect(SetWindowBackdrop, deps:(kind,tint,epoch,hc))
```

### 2.2 Editorial baked backdrop — a persistent baked RT, NOT the LayerPool (MADE)

The now-playing 6-layer editorial backdrop (blur + radial + linear + noise + vignette) recolors on every
track and must not stutter the 10k-row grid behind it. The losing option — baking through the shared per-
frame `LayerPool` — would let an expensive 60-DIP blur **starve** the group-opacity/clip RTs every other
node needs. MADE: **a private, persistent baked texture addressed as an ordinary `ImageHandle`**, so the
record path is a single `DrawImageCmd` over the baked RT and reuses the §4.5 clean-span machinery with **no
batcher special-casing**.

```csharp
namespace FluentGpu.Media;

// 32B POD recipe — the procedural backdrop description, hand-authored static-friendly.
public readonly struct BackdropRecipe
{
    public readonly float BlurDip;       // source Gaussian sigma in DIPs (~60 for now-playing)
    public readonly float Exposure;      // -1..+1 multiply on the blurred source
    public readonly Palette Radial;      // radial wash stops (from FluentGpu.Theme)
    public readonly Palette Linear;      // linear wash stops
    public readonly bool   Noise;        // film-grain overlay (optional Effects.D2D1 leaf)
    public readonly bool   Vignette;
    public BackdropDirty FieldsHash();   // for the bake key + debounce equality
}

// What UseImageBackdrop returns; the node binds it like any image.
public readonly record struct BackdropBinding(ImageHandle Baked, BackdropState State, BakeTicket Ticket);
public enum BackdropState : byte { FlatFill, BakingSource, Compositing, Ready, Failed }
```

**Two caches, two keys (folded — the load-bearing split):**

1. **`BlurredSrcCache`** — keyed `(uri StringId, sizeBucket)`. Holds the **expensive** product: the art
   downscaled and Gaussian-blurred. A track *recolor that keeps the same art* (e.g. theme flip, accent
   change) hits this cache and **never re-blurs**.
2. **`BackdropRtCache`** — cap-2 LRU, keyed `(uri, sizeBucket, recipeHash, themeKind)`. Holds the **final**
   composited editorial RT (blurred source + 5 cheap procedural quads). A genuine **art change** misses both
   and pays the full blur; a recolor misses only this cache and recomposites 5 cheap quads over the cached
   blurred source.

```csharp
public sealed class BackdropBaker          // FluentGpu.Media; bake JOBS are render-thread (own ComPtr)
{
    BackdropRtCache  _rt   = new(capacity: 2);            // LRU of final RTs (own pool, NOT LayerPool)
    BlurredSrcCache  _blur = new(capacity: 4);            // LRU of blurred sources keyed (uri,size)
    // each bake bucket = downscale ~0.5x then upsample at draw (blur is low-frequency) → memory ~0.25x
    public BakeTicket RequestBake(in BackdropKey key, ImageHandle artSrc, in BackdropRecipe r, BakePriority p);
}
```

- **Downscaled bake (MADE):** bake the source at **~0.5×** then upsample at draw. Blur is low-frequency; the
  visual delta is invisible and the RT memory drops ~4×. A 1024² now-playing backdrop bakes into a 512² RT.
- **`BakeTicket` — cancel / debounce / priority:**

```csharp
public readonly struct BakeTicket
{
    readonly Handle _h;                 // into a SlabAllocator<BakeJob> (gen-versioned → ABA-safe)
    public void Cancel();               // drop the in-flight bake (track changed before it landed)
    public void SetPriority(BakePriority p);
}
// Debounce: rapid track-changes coalesce — N skips → 1 bake. The job stamps a uint TargetGen
// (now-playing track sequence, shared with media-pipeline's palette TargetGen); a stale-gen result
// is dropped at publish (defeats the fix-artist-nav-flicker class of bug).
```

**The bake pipeline (where the work runs):**

```
phase 4 (UI): UseImageBackdrop(art, palette, sizePx, recipe)
   → probe BackdropRtCache(key). HIT → return Ready binding (one DrawImageCmd next frame). DONE.
   → MISS → return {FlatFill, dominant-color} binding NOW (alloc only on cache-miss slot create, mount-time)
            + RequestBake(...) → BakeTicket. Debounce: if a bake for this node is in-flight, Cancel old, re-arm.
phase 13 (RENDER thread, time-sliced — it owns every ComPtr):
   BackdropBaker.Drain():
     1. blurred-source MISS? IEffectRunner.Blur(art → blurredSrc RT)  [the expensive 60-DIP pass, rate-limited]
        else reuse cached blurred source
     2. composite: 5 procedural quads (radial, linear, exposure-multiply, noise, vignette) over blurred src
        into a fresh BackdropRtCache RT (via IEffectRunner gradient/SDF passes + optional noise PS)
     3. ImageRefTable.Get(bakedHandle).ContentEpoch++  → one-node re-record + cross-fade next frame
     4. evict LRU if cap-2 exceeded; free RT through the deferred-delete fence ring (§4.7, render-thread-only)
```

**The bake is render-thread-confined** — it allocates/uses RT textures and runs `IEffectRunner` (D2D1
ComPtr), both of which only the render thread may touch (`hardened-v1-plan.md` §2.1). The UI thread only
*requests* (a POD `BackdropKey` into the bake-job slab) and *consumes* the `ImageHandle`. **Cross-fade** on
a newly-`Ready` backdrop is the standard `ImageRealization.ContentEpoch`-bump → `CrossFade 0→1` in phase 7
(media-pipeline owns the image cross-fade; this subsystem just bakes into the same `ImageRefTable` slot).

- **Recolor cross-fade (MADE — opacity-only, no atlas thrash):** a track *recolor that keeps the art* derives
  the start+end backdrop RTs once and animates `Opacity` between two stacked `DrawImageCmd`s (exactly like
  the image cross-fade), so the 220 ms recolor **re-bakes nothing** mid-tick — it interpolates two already-
  baked RTs. This mirrors the theming-subsystem's "recolor = opacity crossfade" contract.
- **Failure / OOM:** RT alloc failure → `BackdropState.Failed`, fall back to a **flat dominant-color fill**
  (a `FillRoundRectCmd` with `PlaceholderRGBA`), **not** the spec's old "visually-wrong per-instance alpha."
  Logged once; the node stays renderable.

**`BackdropRef` Scene column / `DrawImageCmd`:** the node is `VisualKind.Image` carrying the baked
`ImageHandle`; **no new opcode** beyond the amended `DrawImageCmd` already owned by media-pipeline.
`BackdropRef` is a tiny cold side-table row `{BakeTicket ticket; ImageHandle baked; BackdropState state}`
attached only to the handful of backdrop nodes (not a per-node column).

### 2.3 In-app live Acrylic — a composite-time backdrop over the retained tiles (AS-BUILT 2026-09)

Toast / add-to-playlist / overlay Acrylic samples **live content behind the overlay**. The losing option —
"sample the render target under the overlay in the same pass" — has a read-after-write hazard (you cannot
SRV-sample the RT you are simultaneously rendering into). As built (the retained tiled composite,
`gpu-renderer.md` §13.1e) the hazard does not arise: an acrylic node is cut as an effect slice, and the composite
paints a `CompositeKind.Backdrop` item before it — a **mini-composite of the clear colour and every item painted
before it** (their retained tiles are SRVs) under the surface's rounded rect grown by the blur chain's reach, then the
dual-Kawase chain below, then the AcrylicBrush tint / luminosity / noise recipe (`AcrylicRecipe`). **Zero back-buffer
reads.** The earlier realization — pass A snapshotting a region of the persistent canvas RT at the `PushLayer`, then
blurring and compositing (`AcrylicCompositor`) — is deleted with the canvas.

```
composite plan:  … items painted before the acrylic …  →  Backdrop(rect, radii, recipe)  →  the acrylic slice's tiles
Backdrop:        mini-composite of everything beneath (rect ⊕ AcrylicKawaseMath.PadPx) → Kawase down × n → up × n
                 → tint + luminosity + noise → composite under the rounded rect
```

**Blur passes B/C — a dual-Kawase down/up chain (Wave B; ARM SIGGRAPH 2015 dual filter, shipped by KWin / picom /
Plasma Better Blur).** The LIVE-BACKDROP blur is NOT a separable Gaussian; it is a downsample/upsample pyramid.
`AcrylicKawaseMath.SelectChain` maps `sigmaPhys = BlurSigma·dpiScale` → **(iterations, per-pass offset)**: pass B runs
`iterations` downsample passes (each halving resolution with a **5-tap** bilinear kernel — center ½ + four half-texel
diagonal corners ⅛ each, ÷8 — building the **½, ¼, ⅛, 1/16** RT pyramid), pass C the matching `iterations` upsample
passes (**8-tap** tent, ÷12) folding back to full resolution. The blur radius grows with the iteration count in coarse
2× steps; the per-pass **offset** interpolates *smoothly* between those integer steps (KWin Phabricator D9848 model), so σ
is continuously controllable. The adopted equivalence is `σ_eff ≈ offset · 2^iterations · K` with `K = 1.25`
(`AcrylicKawaseMath.SigmaPerLevel`, calibrated by the WinUI σ=30 visual A/B); this lands the WinUI σ14…30 band in 3–4
iterations at `offset ∈ [1,2]` — e.g. `σ14→(3, 1.4)`, `σ20→(3, 2.0)`, `σ30→(4, 1.5)`, each round-tripping to its input σ.
The tap offsets are computed inline in HLSL from one cbuffer texel-size × offset (no arrays ⇒ no dynamic float4 component
indexing), and every sample is clamped to the level's used sub-rect. ~5% reads / 2% writes vs a full-res Gaussian at
large σ, visually indistinguishable (49.78 dB PSNR vs 97×97 Gaussian).

**Source (full resolution) + pad.** The mini-composite is built at **full region resolution** and the chain does all
the halving, so the pyramid levels are exactly ½, ¼, ⅛, 1/16 of the region and the pad/support math stays in clean
full-resolution units; the finest ½ level also preserves the crisp near-edge gradient a pre-halved source would soften.
The source pad is the chain's blur support `AcrylicKawaseMath.PadPx = ceil(2.5·offset·2^iterations) + 2^iterations` on
every side, clamped to the window — the actual geometric reach of the down+up passes, not a fixed constant.
`AcrylicKawaseMath` owns the σ→chain + support + level-dim contract (headless-gated, VerticalSlice
`gate.kawase.sigmaMapping` / `gate.kawase.padCoversSupport`); the D3D12 leaf runs the chain as `SliceCompositor`'s
`KawaseDown`/`KawaseUp` pixel-shader passes.

**The self-blur (own-content) path stays separable.** A self-blur (an effect slice or inline group blurring its OWN
rendered content, not the live backdrop — `gpu-renderer.md` §7.1) keeps the Flutter-Impeller / Skia **downsample-then-separable-Gaussian**
schedule owned by `AcrylicBackdropMath`: `down = pow2up(ceil(sigmaPhys / 4))` (clamped `[1,16]`) so the intermediate's
effective texel sigma `= sigmaPhys / down ≤ 4`, then a separable Gaussian rebuilt for that texel sigma (≤ 7 bilinear taps)
per `(sigma,down)` bucket from `AcrylicBackdropMath.BuildKernel` (headless-gated, VerticalSlice `64n`/`64n2`/`64n3`;
supersedes the earlier fixed `down = round(sigmaPhys/7.5)` / σ-7.5 kernel). `AcrylicBackdropMath` remains the owner of
the separable-path down-factor + kernel + pad + the shared region/stamp/bucket contract.
σ has **no floor**: below a pixel the kernel still spreads by exactly σ (sampling a Gaussian at whole texels loses part of
it, which `BuildKernel` gives back), so a blur that animates to 0 turns sharp step by step. (A floor of 1 px, shared with the
acrylic until 2026-12-31, held a `SoftReveal` soft for the second half of its entrance and let it snap in the last frame.)

```csharp
// FluentGpu.Render — authored as a FrameGraph step; recorded behind a PushLayerCmd.Effect chain.
public readonly struct AcrylicParams        // packed into EffectChain payload (POD)
{ public readonly float SigmaPx; public readonly ColorF Tint; public readonly float TintOpacity;
  public readonly float LuminosityOpacity; public readonly float NoiseOpacity; }
```

- **Retention (AS-BUILT 2026-09).** The blurred backdrop is **retained across turns keyed by everything beneath it**
  — the items before it (kind, placement, alpha, clip, feather, each tile's surface + raster serial), the clear
  colour, the region and the Kawase chain (`gpu-renderer.md` §13.1e). A turn that moved or re-rastered nothing beneath
  re-draws the retained result; a turn that did re-blurs it. Scrolling content INSIDE a stationary overlay is above the
  backdrop and does not touch the key. The earlier `LayerId`-keyed cache and its region-aware reuse contract (the
  quantized `BackdropStamp`, the tight damage-test region, the own-subtree damage carve-out baked into
  `PushLayerCmd.OwnDmg*`/`DamageEpoch`, and the `AcrylicScrollHold` scroll-cadence hold riding `FrameInfo.ScrollHold`)
  are **deleted** with `AcrylicCompositor`; the `PushLayerCmd` fields that fed them are no longer read by any backend.
- **Honest cost.** Content scrolling BENEATH a backdrop changes the key every frame, so the backdrop re-blurs at frame
  rate while it scrolls; the retained-tiles plan names this its acrylic-over-scroll risk and estimates ~0.1–0.2 ms for a
  1700×100 bar — not measured.
- `VisualKind.Backdrop` + `DrawBackdropCmd` (already stubs in `architecture-spec.md` §4.5) carry the live
  case; this subsystem fills in the two-pass schedule, not a new opcode.

---

## 3. The `IEffectRunner` seam — one offscreen-effect surface

All three backdrops' GPU pixel work (Gaussian blur, drop-shadow-on-a-group, noise, color-matrix) routes
through one seam so the heavy non-portable code stays in an **optional leaf** that a no-effects app trims.

```csharp
namespace FluentGpu.Render;     // INTERFACE here; impl is the Effects.D2D1 leaf

public enum EffectKind : byte { GaussianBlur, DropShadow, ColorMatrix, Noise, Transform3D, Composite }

public readonly struct EffectChain { internal readonly Handle H; }   // EffectChainTable row, POD params

public interface IEffectRunner            // render-thread-confined (owns ComPtr); POD across the seam
{
    // src/dst are engine ITexture handles (layer RTs / bucket RTs). No COM crosses this seam.
    void Run(in EffectChainDesc chain, TextureHandle src, TextureHandle dst, in EffectRect region);
    bool Supports(EffectKind kind);       // Metal MPS may not support Transform3D → caller falls back
}

public readonly struct EffectChainDesc    // POD; built from EffectChainTable rows
{ public readonly EffectKind Kind; public readonly float SigmaPx, Exposure;
  public readonly ColorMatrix Matrix; public readonly bool PremulInput; /* the alpha-trap flag */ }
```

- **Windows impl = `FluentGpu.Effects.D2D1`** (OPTIONAL leaf, Hosting-only): D2D1 `GaussianBlur`/`Shadow`
  effect graph for large-radius blur; the **noise** kernel is a `ComputeSharp.D2D1` FXC pixel shader (the
  one place the C#→HLSL transpiler is reused, per `gpu-renderer.md` §0). Carries the **documented straight-
  vs-premultiplied-alpha trap**: D2D1 effects default to straight alpha; our pipeline is premultiplied —
  `EffectChainDesc.PremulInput` selects the un-premultiply/re-premultiply wrap so the bake doesn't darken
  edges. Validated against a golden in `FluentGpu.Validation`.
- **Analytic shadows do NOT use this seam.** Rect/rrect drop shadows are the closed-form erf `DrawShadowCmd`
  (one instanced quad, no offscreen — `gpu-renderer.md` §4). `IEffectRunner.DropShadow` is the **fallback
  only** for per-corner-radius / arbitrary-path shadows (`architecture-spec.md` §5.2). So the common Fluent
  shadow case never touches an offscreen RT.
- **macOS:** `Effects.Metal` supplies `MPSImageGaussianBlur` + own kernels; `Supports(Transform3D)` may
  return false → the lyrics 3D fan degrades to 2D (below).
- **AOT/trim:** an app that uses no editorial backdrop, no live Acrylic, and no arbitrary-path shadows
  trims `Effects.D2D1` entirely (Hosting-only reference + `IEffectRunner` null-impl). Keeps the default
  binary small.

---

## 4. The `EffectAux` Scene column — the animatable effect parameters

Animation must move blur sigma / exposure / wash-alpha **without** re-recording geometry and **without**
LayoutDirty. These live in a **cold** SoA slab referenced by the hot `NodePaint` only for the ~handful of
nodes that animate effects (hero, now-playing, lyrics) — exactly the hot/cold split the §4.4 `LayoutAux`
amendment established.

```csharp
namespace FluentGpu.Scene;

// NEW cold column: SlabAllocator<EffectAux>, referenced from NodePaint by an EffectAuxRef (-1 = none).
[StructLayout(LayoutKind.Sequential)]                       // 32B; 0 for the common node (no slab row)
public struct EffectAux
{
    public float BlurSigma;        // live-acrylic / backdrop animated sigma
    public float Exposure;         // backdrop exposure tick
    public float WashAlpha;        // gradient-wash cross-fade alpha (recolor)
    public float CrossFade;        // 0..1 image/backdrop cross-fade (shared with media-pipeline)
    public ColorF Tint;            // animatable tint (premul-linear, realized once)
    public EffectChain Chain;      // -1 none; else the EffectChainTable row for the layer's IEffectRunner
}
```

- Writing `EffectAux` fields marks **`PaintDirty`** (the layer must re-composite) — never `LayoutDirty`.
- `BlurSigma`/`Exposure`/`WashAlpha`/`Tint` are read by the **batcher** (instance params) or the
  **FrameGraph** (layer effect params) at phase 8/9 — they do **not** force geometry re-record for the
  TransformDirty-only fast path; a sigma change is a `PaintDirty` re-composite of the one layer.
- `CrossFade` is the same field media-pipeline writes for image cross-fade; this subsystem reuses it for
  backdrop cross-fade so there is one cross-fade mechanism, not two.

**FA-1 (contract addition):** `EffectAux` (cold slab) + an `EffectAuxRef:int` in `NodePaint`, and
`EffectChainTable` (`SlabAllocator<EffectChainDesc>`) in `Scene`. Filed as net-new amendments per
`app-requirements` §3.4's "all net-new contract additions" note (these are NOT pre-existing stubs; only
`DrawBackdropCmd`/`PushLayer{Effect}`/`VisualKind.Backdrop`/`NeedsLayer` are the real existing stubs).

**FA-2 (as-built — the per-node self-blur + the Expressive Motion Kit).** The `AnimChannel.BlurSigma` channel is
realized today as a per-node **self-blur** (the element's OWN pixels, CSS `filter: blur()` — distinct from the backdrop
acrylic above): a dense `NodePaint.BlurSigma:float` column (default 0; owned by `scene-memory.md`), animated by
`AnimChannel.BlurSigma` (PaintDirty only, never LayoutDirty). When σ > 0 the recorder wraps the node's subtree in a
**`PushLayer{Blur}`** (a new `LayerKind.Blur`, registered with the DrawList opcodes in `gpu-renderer.md`): the subtree
gets a separable **dynamic-σ** Gaussian (animating, so weights are computed per-frame) and composites once at the group
alpha — as built an effect slice composited with its σ (or an inline group inside a tile past the effect budget), the
same machinery as an opacity group (`gpu-renderer.md` §7.1 / §13.1e). The **Expressive Motion Kit** (`MotionRecipes.*`,
`docs/guide/motion-recipes.md`) adopts transitions.dev's vocabulary on this engine: the named curves `Easing.SmoothOut`
(`cubic-bezier(0.22,1,0.36,1)`), `Overshoot`, `OvershootStrong`, `Pop` (added to the `Foundation.Easing` motion
vocabulary this doc owns), the `Dsl.Expressive` token set (durations/distances/scales/blur — distinct from the WinUI
`Motion`/`MotionSprings`), and ~15 named recipes. It is an opt-in app-author palette; framework controls keep their
Fluent curves. Origin-aware scale-open uses the existing `NodePaint.OriginX/OriginY` (`BoxEl.TransformOriginX/Y`).

The named control-level directional pair `MotionRecipes.SemanticZoomOut/In` uses only the already-owned opacity and
scale channels: zoom-out brings the overview from 1.08 to 1 while detail recedes from 1 to 0.94; zoom-in reverses those
roles. It deliberately never requests self-blur or a root layer — page-sized blur is outside the frame budget. Reduced
motion remains a value consumed by the token/animation machinery, so `SemanticZoom` never forks its control flow.

**FA-2b (as-built — persistent baked blur for static image treatments).** A static artwork blur must not use the
dynamic self-blur layer above. `ImageEl.BakedBlur = BakedBlurSpec(sigmaDip, resolutionScale)` requests a derived
`ImageHandle` keyed only by `{source handle, bucketed output size, sigma, resolution scale}`; viewport position,
clipping, crop focus, overlay, and mask are deliberately excluded. The source decode is shared with the crisp image.
While the source or bake is pending, the node draws that crisp source as its fallback; when the render-thread bake
publishes, the same node switches to the persistent derived texture. Steady paint is therefore one `DrawImageCmd` and
scroll changes only its transform — no `PushLayer`, intermediate RT, subtree replay, or Gaussian work.

The D3D12 lane (AS-BUILT 2026-09, `gpu-renderer.md` §13.1f) runs at most one bake per primary-swapchain submit on
its own DIRECT batch on the frame's queue, behind its own fence, never inside the frame's list (and never on a COMPUTE
queue: the Adreno X1-85's compute engine bugchecked the machine on 2026-11-07, see `gpu-renderer.md` §13.1f): the source resampled to the output size, then the
`AcrylicKawaseMath` dual-Kawase down/up chain as compute shaders, the last pass writing an RGBA8 UAV derivative that
`ImageTextureStore` publishes behind the batch's fence. Readiness is a fence compare, never a wait — until the bake
lands the node keeps drawing the crisp source. The
image pipeline applies `ImageEl.ColorOverlay` and `ImageEl.Mask` in the same image shader; those visual treatments do
not create effect layers and do not fork the baked-image cache key. Use dynamic `Element.Blur` only when the subtree
pixels or sigma truly change over time; use `BakedBlurSpec` for immutable artwork/card frost.

**FA-3 (`EnterExit.Blur` — the blur leg of a presence terminal).** The presence/exit terminal `EnterExit` (owned
here, on `LayoutTransition`) gains a `float Blur` field: `SeedEnter` seeds `AnimChannel.BlurSigma` Blur→0 on enter,
`SeedExit` seeds current→Blur on exit. An exit orphan renders until reclaimed and the recorder already honors BlurSigma
via the self-blur layer, so a *bounded* exiting element can blur out while its replacement blur-reveals in — the
two-layer cross-blur, same slot. As-built scope: the native skeleton-loading kit (`reconciler-hooks.md`, which owns that
swap) uses the Blur leg only on the ENTER half (`SoftReveal`); its exiting shimmer orphan cross-dissolves on **opacity
alone**, because the shimmer is a page-sized subtree and a page-sized blur group is exactly the effect-layer cliff FA-1
above warns about.

**FA-2a (SUPERSEDED 2026-09 — the self-blur pin cache is deleted).** The cross-frame self-blur "pin" (a region-sized
RT keyed by the position-independent `BlurPinKey`, its settle re-mint, edge-clamp and budget rules, in a separate
region-pin pool) went with the persistent canvas. As built, a leaf self-blur's result is a **retained surface keyed by
what it is made of** — σ, its source/output regions and placement, and every placed tile's surface + raster serial —
so a stationary blurred surface whose tiles did not change re-draws its cached blur, while a move, a σ change or a
re-rastered tile re-blurs (`gpu-renderer.md` §13.1e). The halo stays `SelfBlurRegion.TapRadius` (the exact support of
the downsample schedule `AcrylicBackdropMath` owns).

---

## 5. Connected / implicit / driven animation — the phase-7 `AnimTrack`

> **🔄 DECIDED REWORK (landing in phases) — read before editing §5.** This section is the **canon owner** of the animation engine and describes the **current as-built model** (`AnimTrack`/`AnimEngine`, `IntegrationMode` Eased/Spring sub-stepped Euler, `DrivenClockTable`, `InteractionAnimator`, `ConnectedAnimation`, the `BrushTransition`/`BrushAnim` ticker, the N phase-7 tickers). The engine is being reworked to a **signals-first** model — one POD **`AnimValue`** slab keyed `(node, channel)` `{value, velocity, target, generator}` (interpolates-from-current + auto-retargets on signal change); one **`AnimScheduler`** (per-source `CadenceClass`, `min(next-due)` wake); the **analytical closed-form spring** sampled at absolute `t` (replaces the sub-stepped Euler); **owner-column → single fold-and-write-once compose pass** (one write per node×channel); a declarative orchestration layer (`Transition`/`While*`/`Enter`/`Exit`/`Stagger`/`Layout` + `UseSpringValue`/`UseAnimatedValue`); one **`MotionTok`** registry; **reduced-motion as a value**. Full design + the §5-section-by-section migration map: [`../../docs/plans/animation-engine-rework-design.md`](../../docs/plans/animation-engine-rework-design.md) (research: [`…research-dossier.md`](../../docs/plans/animation-engine-research-dossier.md)). **§5 below stays canon until each rework phase lands and reconciles its subsection** (the per-phase `check-canon.ps1` supersession rules retire the named tokens only at that point — the current model is still in force). Registered as a §2 row in [`SPEC-INDEX.md`](../SPEC-INDEX.md).

**As-built: pacing is per animation source, not a host-wide ambient cap.** The interim host-wide ambient-FPS cap and
its two post-scroll defer windows (`AnimIsAmbient`, `AppHost.AmbientAnimationFps`, the 0.25 s display-rate grace
`_scrollGraceUntil` and the 0.45 s any-viewport hold `_mainScrollHoldUntil`) are deleted, along with
`AppHost.AmbientRate`/`AmbientRateMode`, `LatencySensitiveWake` and the `FG_ANIM_FPS` escape hatch — that whole
heuristic existed only to approximate "is this frame ambient" from the outside. Every slab animation row now carries
an explicit `Cadence` (`AnimEngine.Keyframes`/`UseKeyframes` take an optional `Cadence`; `null` resolves to
`Cadence.Display`, one-shot or `loop: true` — the engine-wide `DefaultLoopHz` loop rate was deleted on 2026-10-03: no
reference engine has one, and it made idle motion choppy on high-refresh panels), so a row's rate is a property
of the row, not inferred from what else is running. The host wakes at `min(AnimEngine.NextDueMs)`, quantized to a
whole number of the window's own refreshes and phased on the last present (`CadencePacing.QuantizedWaitMs` — 30 Hz on
a 120 Hz panel is every 4th refresh, on 50 Hz every 2nd); the wait token is `HostWaitKind.Cadence` (`cadence` in
`[fps] wait` lines). Because a row only advances when its own cadence says it is due, a scroll running the frame loop
at display rate no longer speeds up an unrelated 30 Hz shimmer — which is what made the scroll/mount grace windows
unnecessary rather than requiring a replacement hold. There is NO focus throttle: the GPUI-style
`AppHost.InactiveFrameIntervalMs` floor was deleted on 2026-10-03 — a visible window paces the same focused or not, as
in Chromium, Gecko, Flutter, WinUI and Avalonia; hidden/minimized/covered windows park instead. The one policy ceiling
is `AppHost.PowerCapFps` (default 0 = off), meant for the OS asking for less work (Windows Energy Saver): every motion
frame, frame-clock pollers included, is paced to at most that rate on the vblank lattice (`HostWaitKind.PowerCap`,
`power-cap` in `[fps] wait`), while scroll/drag/touch/repeat never are. The `[wake]` census splits its frame rate by
window focus (`focus act=…fps/…s inact=…fps/…s`). `FG_ADAPTIVE_FPS` is `AppOptions.AdaptiveGpuPacing`
(bool, default on). Live loops are counted in the `[wake]` census (`loop=<n>`) and `MemCensus` (`displayRateLoops`).

**As-built (scroll-perf W6/E12): the slab's active-node chain + census memo.** `AnimValueSlab` threads the node indices
that currently own rows on an intrusive doubly-linked chain (parallel `_nextActiveNode`/`_prevActiveNode` `int[]` keyed
by node index, grown only inside `Add` — reconcile/input-edge seeds, never frame phases 6–13; a node links on its first
row, unlinks O(1) on its last free). The tick's PASS1/PASS2 walks and the `LoopTrackCount`/`DisplayRateActive` census
iterate this chain — O(active nodes) — instead of enumerating the `_headByNode` Dictionary keys, whose entry-array
enumeration costs O(high-water concurrent animated nodes); the Dictionary remains the node→head lookup. The two census
reads are further memoized against a slab-mutation `Version` (bumped on `Add`/`Free`/`ClearNode` and, via `BumpVersion`,
at the seed paths that rewrite `Loop`/`DisplayRate` in place), since the host's `ComputeWakeReasons` evaluates them
several times per frame. Gate: `anim.activeChainMatchesDictionary`.

**As-built (rest-pose-relative While\*):** a `While*` `MotionTarget` (the owning struct is in `MotionTok.cs`) is a
DELTA on the node's AUTHORED rest pose, not an absolute target: offset/rotation/blur ADD, scale/opacity MULTIPLY, and
releasing every gesture state animates back to that authored pose — never to identity — via
`AnimScheduler.Structural.SeedTargetOver`. `Rotation` is a first-class gesture channel (`AnimChannel.Rotation`),
recoverable from a live node's composited transform the same way `Accum.FromPaint` decomposes it, so an eased
retarget departs from the live angle rather than snapping through 0. The hover edge (`AnimScheduler.Hover.cs`) also
cascades to non-boundary descendants' own `While*` rows, following the same boundary predicate as the existing
reveal/scale cascade; press and focus do not cascade (a press/focus state belongs to the control it was raised on).
Gates: `gate.anim.while.restPose`, `gate.anim.while.cascade`, `gate.anim.while.boundaryStops`,
`gate.anim.while.reducedMotion`, `gate.anim.rotation.currentValue`.

### 5.1 `AnimTrack` and the engine (owned here)

```csharp
namespace FluentGpu.Animation;

public enum AnimChannel : byte { TranslateX, TranslateY, ScaleX, ScaleY, Rotation,
                                 Opacity, BlurSigma, Exposure, WashAlpha, CrossFade, Tint }
public enum ClockKind   : byte { Frame, Driven }     // Frame = FrameTime.Delta; Driven = external ref

// NEW: the integration MODE — the load-bearing L7 fold. NOT another Easing enum entry.
public enum IntegrationMode : byte { Eased, Spring }  // Eased = time-normalized lerp; Spring = ODE integrate

[StructLayout(LayoutKind.Sequential)]                // 64B POD; lives in a SlabAllocator<AnimTrack>
public struct AnimTrack
{
    public NodeHandle Target;        // node whose column this writes (or a DetachedAnim slot)
    public AnimChannel Channel;
    public IntegrationMode Mode;     // NEW: Eased | Spring
    public ClockKind Clock;
    public AnimFlags Flags;          // Detached, PinsImage, Superseded, Completed, ReducedMotionExempt, Spring(redundant), AtRest
    // ── EASED-mode fields (Mode==Eased) ──
    public Easing Easing;            // enum → static fn-ptr table (no delegate, AOT-clean)
    public float ElapsedMs, DurationMs;
    // ── SPRING-mode fields (Mode==Spring) — the velocity field carried ON the track ──
    public float Position;           // current integrated value (the channel's live scalar)
    public float Velocity;           // NEW: instantaneous velocity (units/s); seeds retarget on interrupt
    public SpringParams Spring;      // mass/stiffness/damping (or critically-damped omega/zeta form)
    // ── shared (both modes) ──
    public float From, To;           // To is the spring's rest target; mutated by retarget (§5.7)
    public int   DrivenRef;          // -1 (frame clock) or index into the DrivenClockTable
}

[StructLayout(LayoutKind.Sequential, Size = 16)]     // 16B POD
public readonly struct SpringParams
{
    public readonly float Stiffness;   // k  (N/m analog) — higher = snappier
    public readonly float Damping;     // c  (Ns/m analog) — higher = less oscillation
    public readonly float Mass;        // m  — default 1.0 (most call sites)
    public readonly float RestEps;     // settle threshold on |To-Position| AND |Velocity| (default 0.01/0.5)
    // Helper constructors compute (k,c) from the friendlier (response, dampingRatio) iOS/Compose form:
    public static SpringParams FromResponse(float responseSec, float dampingRatio, float mass = 1f);
    public static SpringParams Critical(float responseSec, float mass = 1f); // dampingRatio = 1
}
```

**Why a MODE flag and not an `Easing.Spring` enum entry (MADE — the explicit L7 correction):** an easing is a
pure function `f(u)→[0,1]` over a *known-duration* normalized timeline; a spring has **no duration** and is a
**stateful ODE** whose trajectory depends on the carried `Velocity`. Encoding it as an easing entry would force
a fake duration and discard velocity at every interrupt — exactly the snap/overshoot bug. So `IntegrationMode`
selects the integrator and `Velocity` lives on the track. The `Easing` fn-ptr table is **untouched** (no delegate,
AOT-clean) and the spring path is a branchless `Mode==Spring` dispatch in `Tick`.

```csharp
public sealed class AnimEngine             // ticked in phase 7 (UI thread); writes Scene columns
{
    SlabAllocator<AnimTrack>  _active;      // attached tracks (target node is live in topology)
    DetachedAnimSlab          _detached;    // tracks whose target node has unmounted (§5.3)
    DrivenClockTable          _clocks;      // ref-float sources (scroll offset, playback ms)
    SharedElementRegistry     _shared;      // NEW (§5.4/§5.6): keyed source-rect provenance, single-slot
    ContentSizeAnimator       _content;     // NEW (§5.7): auto layout-delta transform tweens
    MotionTokenTable          _motion;      // NEW (§5.8): named durations/easings/springs (theme-bound)

    public void Tick(in FrameTime ft);      // advance both lists, compose, write columns, mark dirty
    // Per-node track index: a small map NodeHandle→TrackHead so retarget/supersede find the live track O(1).
    public Handle Seed(NodeHandle target, AnimChannel ch, in TrackSeed s);   // eased OR spring
    public void   Retarget(NodeHandle target, AnimChannel ch, float newTo);  // §5.7 velocity-handoff
}
```

**Tick algorithm (phase 7, after layout, before record — `architecture-spec.md` §4.8 line 7):** the two modes
share the loop; the branch is on `t.Mode`.

```
AnimEngine.Tick(ft):
  reduced = ReducedMotion.Enabled
  for each track t in _active ∪ _detached:           // index loops, no IEnumerable
     if t.Mode == Eased:                             // ── EASED integrator (unchanged) ──
        dt = (t.Clock == Frame) ? ft.DeltaMs : _clocks[t.DrivenRef].DeltaMsSince(t.lastSample)
        t.ElapsedMs += dt
        u  = clamp(t.ElapsedMs / t.DurationMs, 0, 1) // (Driven: u = clamp(drivenValue, 0, 1) directly)
        e  = (reduced && !t.ReducedMotionExempt) ? 1f : Easing.Eval(t.Easing, u)
        v  = lerp(t.From, t.To, e)
        if u >= 1: t.Flags |= Completed
     else:                                           // ── SPRING integrator (NEW) ──
        if reduced && !t.ReducedMotionExempt:        // reduced motion: snap to rest, zero velocity
           t.Position = t.To; t.Velocity = 0; t.Flags |= Completed
        else:
           // semi-implicit (symplectic) Euler, sub-stepped to stay stable at frame-time spikes.
           // Spring uses the FRAME clock only (a physical ODE; DrivenRef is ignored for Mode==Spring).
           dtTotal = ft.DeltaMs * 0.001f
           n  = max(1, ceil(dtTotal / MaxStableStep(t.Spring)))   // adaptive sub-stepping (stiff springs)
           h  = dtTotal / n
           for i in 0..n:
              a = (t.Spring.Stiffness*(t.To - t.Position) - t.Spring.Damping*t.Velocity) / t.Spring.Mass
              t.Velocity += a * h                    // semi-implicit: velocity first …
              t.Position += t.Velocity * h           // … then position (energy-stable vs explicit Euler)
           if abs(t.To - t.Position) < t.Spring.RestEps && abs(t.Velocity) < t.Spring.RestEps*50:
              t.Position = t.To; t.Velocity = 0; t.Flags |= (Completed | AtRest)
        v = t.Position
     applyChannel(t.Target, t.Channel, v)            // see channel→column map below
     // Completed tracks: attached → freed at phase 13 cleanup; detached → DetachedAnimSlab.Retire (§5.3)
```

- **`MaxStableStep` / sub-stepping (MADE):** semi-implicit Euler is unconditionally stable for an under-damped
  spring up to a step tied to the natural frequency `ω = sqrt(k/m)`; `MaxStableStep ≈ 0.5/ω`. A frame-time spike
  (GC pause, fling) is sub-stepped so a stiff spring **never explodes** — the integrator is robust to a 200 ms
  frame, not just 16 ms. This is the one place we deviate from "one update per frame" and it is **bounded**
  (`n` capped at 8; beyond that the spring is over-stiff for the display and snaps to rest — logged in DEBUG).
- **Spring tracks are frame-clock only.** A spring is a physical ODE in wall-time; pairing it with a `DrivenClock`
  (scroll/playback value source) is rejected at `Seed` (DEBUG assert) — driven channels use `Mode==Eased` with
  `u = clamp(drivenValue)`. (Scroll *rubber-band* that *feels* spring-like is still an `Eased`-over-`DrivenRef`
  track; a true scroll-release fling decay is the inertia integrator owned by `input-a11y.md`, not a spring here.)
- **`AnimEngine.Seed` returns a track `Handle`** (gen-versioned, into `_active`) so a hook can `Retarget`/cancel it;
  the per-node `NodeHandle→TrackHead` index makes "find the live track on this channel" O(1) for the interrupt path.

**Channel → column → dirty axis (the load-bearing invariant — folded verbatim):**

| Channel | Writes | Dirty axis |
|---|---|---|
| TranslateX/Y, ScaleX/Y, Rotation | `NodePaint.LocalTransform` (Affine2D) | **TransformDirty** (no re-record; batcher re-applies `WorldTransform`) |
| Opacity | `NodePaint.Opacity` | **PaintDirty** (or TransformDirty if no overlap → batcher composite) |
| BlurSigma, Exposure, WashAlpha, CrossFade, Tint | `EffectAux.*` (§4) | **PaintDirty** (layer re-composite) |

**NEVER LayoutDirty — including spring and content-size tracks.** Pop-in is `ScaleX/ScaleY` from 0.92→1.0,
**not** a size change; a hero scale never relayouts. A spring on `TranslateX` writes `LocalTransform` →
`TransformDirty`. The `animateContentSize` delta tween (§5.7) is a **transform** track on
`ScaleX/ScaleY`+`TranslateX/TranslateY` that visually interpolates the old→new world rect **without** re-running
layout (layout already produced the final `Bounds` at phase 6; the tween only animates the *visual* transform
toward identity). (Animating a genuine layout property is the rare opt-in `LayoutSelfDirty`-per-tick path
documented in §7 cross-cutting — not used by any animation this subsystem owns.)

> **SHIPPED — interaction-driven compositor effects (hover/press), record-time.** Two stateless,
> compositor-only interaction effects ride these same channels (driven by the controls layer, controls.md §1.1):
> (1) **Brush cross-fade** — `InteractionAnim.HoverT/PressT` (the `InteractionAnimator`, tuned to WinUI's ~83 ms
> `ControlFasterAnimationDuration`) lerps a node's `Fill`/`Border`/hover/press brushes at record time in
> `SceneRecorder.ResolveSurface`, using a **separate** `ColorF.LerpLinear` (sRGB→linear→lerp→sRGB) that honors the
> linear-blend/premultiplied color contract (SPEC-INDEX §2 color row) — the shared `ColorF.Lerp` is unchanged.
> This is a `PaintDirty`-only re-record, no component re-render. (2) **Composited SCALE** — `BoxEl.HoverScale`/
> `PressScale` + `InteractionAnim.HoverScale`/`PressScale`: the recorder scales a node about its centre
> (`ScaleX/ScaleY` → `LocalTransform`, **TransformDirty**) by the eased hover/press of its nearest **interactive
> ancestor** (e.g. a slider/scrollbar thumb grows on control hover). **Composited only — never changes layout or
> hit-test** (HitTest reads `Bounds`, not `LocalTransform`). Both honor reduced-motion (§5.8). These add no new
> column (they ride `LocalTransform`/the existing brush columns) and no new opcode.

**The descendant cascade — CASCADE THE REVEAL, NEVER THE CONTROL'S OWN STATE (canonical; this doc owns it).**
A hover/press edge on a container propagates `HoverTarget`/`PressTarget` into its subtree, and the two effect legs
have deliberately different reach:

- **REVEAL** (`HoverOpacity` / `PressedOpacity`) — follows its container **across an interaction boundary**. A
  hover-revealed child *is* the container's affordance appearing (a list row's `#`-cell play glyph, a card's corner
  "…", a track row's heart): the pointer is by definition not on it yet, so it cannot drive itself.
- **SCALE** (`HoverScale` / `PressScale`) — follows its container **only when the child is not itself interactive**.
  This is the "nearest **interactive** ancestor" wording above taken literally: a nested button *is* its own nearest
  interactive ancestor, and the dispatcher already gives it `Hovered` / `HoverWithin` / `Pressed` when the pointer is
  genuinely on it. Only a non-interactive **part** inherits (a slider thumb, an `AnimatedIcon` wrapper, an artwork
  zoom inside an inert stack).
- **FILL-ONLY** (`HoverFill`/`PressedFill` with no reveal and no scale) — never cascades; it owns no
  `InteractionAnim` row and tracks the real pointer.

The **boundary** is `HandlerMask & (ClickBit | PointerBit | PressedBit)` **and not `HoverScopeTransparentBit`** —
"does this node own its own interaction scope" — and it gates the scale leg *and* the recursion, never the reveal leg.
`BoxEl.HoverScopeTransparent` (`InteractionInfo.HoverScopeTransparentBit = 1<<20`, a discriminator owned by
`scene-memory.md`) marks a pointer **listener** that is not a scope — the ToolTip service wrapper, whose four pointer
handlers give it `PointerBit`: the cascade recurses through it, the reconciler's lazy-affordance **mount seed**
(`MountsInsideHoveredScope`) skips it and reads the first non-transparent interactive ancestor, and `SetHover(node,
false)` on a **reveal** whose nearest real scope is still `Hovered | HoverWithin` **re-resolves to on** (the pointer
left a card's play FAB back onto the card; the reveal is the card's affordance). Hit-testing and handler delivery are
unchanged. Hover and press apply the **same** predicate (press formerly used a looser bare interact-row gate, so the
two could disagree about who was driven), and the mount seed applies it too — otherwise a button that mounts or
re-keys inside a hovered card lights up with no pointer edge at all. `SceneRecorder`'s record-time `nodeInteractive`
test uses the plain interactive mask (a transparent wrapper's own eased `HoverT` still reaches fill-only children).

Both cascades formerly computed the boundary and then drove the child **anyway**, stopping only *beneath* it, so every
nested control carrying a scale grew when any interactive ancestor was hovered and dipped when it was pressed — a
container's whole button cluster responding to a gesture aimed at the container. A node carrying **both** a reveal and a
scale is driven (the reveal leg wins): opting into a container-driven reveal *is* the declaration that the container
drives it, which is why a reveal-and-zoom affordance keeps working unchanged. Gated by VerticalSlice `58b` (hover),
`58c` (press, superseding its own earlier assertion that a boundary is driven), `58d` (the mount seed), `58e`/`58f`
(the transparent listener: eager cascade + lazy seed), `58g` (the un-hover re-resolve) and `58h` (a real
`ToolTip.WrapStable` FAB under `AppHost`).

```csharp
// POD seed passed to AnimEngine.Seed — picks the mode; stackalloc-friendly, [InlineArray] for multi-channel.
public readonly struct TrackSeed
{
    public readonly IntegrationMode Mode;
    public readonly float From, To;
    // Eased:
    public readonly Easing Easing; public readonly float DurationMs;
    // Spring:
    public readonly SpringParams Spring; public readonly float InitialVelocity;  // seeds Velocity (retarget)
    public readonly ClockKind Clock; public readonly int DrivenRef; public readonly AnimFlags Flags;
    public static TrackSeed Eased(float from, float to, float ms, Easing e);
    public static TrackSeed SpringTo(float from, float to, in SpringParams k, float v0 = 0);
}
```

**Compose order for concurrent tracks on one node (MADE — fixed-order matrix multiply):** when a node has
both a pop-in scale and a connected-anim transform (eased or spring, in any mix), `AnimEngine` composes them in
a **fixed channel order** (Translate → Scale → Rotation) into one `LocalTransform`, so the result is
deterministic and order-independent of track insertion. **At most one track per (node, channel)** is live —
seeding a second on the same channel **retargets** the existing one (§5.7), it does not stack two integrators on
the same scalar. Opacity and effect channels are scalar and just multiply/overwrite.

### 5.2 Implicit transitions (`UseImplicitTransition`)

```csharp
// FluentGpu.Hooks convenience
void UseImplicitTransition(in TransitionSpec onShow, in TransitionSpec onHide);
public readonly struct TransitionSpec       // POD, stackalloc-friendly
{ public readonly AnimChannel Channel; public readonly float From, To, DurationMs; public readonly Easing Easing; }
```

- **Mount (show):** on first mount of a node carrying a transition, `AnimEngine` seeds the `onShow` tracks
  (e.g. `Opacity 0→1`, `ScaleY 0.96→1`) in phase 6.5 (after the node's first layout, so `Bounds` are valid).
- **Unmount (hide) — the lifecycle pin (folded, the critical correction):** the reconciler runs hook
  cleanups **synchronously on unmount** (`reconciler-hooks.md` §4.4) and recycles the handle. We do NOT
  free-run a node in the recycled topology slot. Instead, on unmount with a live `onHide`:
  1. Hook cleanups still run synchronously (subscriptions die — correct).
  2. The node's **paint columns** (`LocalTransform`, `Opacity`, `EffectAux`, `Bounds`, `Fill`/`Stroke`/
     `Corners`) are **copied into a `DetachedAnim` slab row** (see §5.3) and its **`ImageHandle` (if any)
     is refcount-pinned** so the texture survives the exit animation.
  3. The topology node sets the `Detached` `NodeFlag` and is deferred-freed (cascade-drained if the parent
     frees first — `architecture-spec.md` §5.4 already specs this).
  4. `AnimEngine` advances the detached `onHide` tracks from the **separate `_detached` list**; on
     completion (phase 13) the slot is freed, the gen bumped, and the `ImageHandle` un-pinned.

### 5.3 The `DetachedAnim` slab (owned here)

```csharp
namespace FluentGpu.Animation;

public sealed class DetachedAnimSlab
{
    // gen-versioned (ABA-safe); each row is a self-contained renderable snapshot, NOT a topology node.
    SlabAllocator<DetachedNode> _slab;       // DetachedNode = the copied paint columns + WorldTransform
    public Handle Detach(NodeHandle src, in TransitionSpec hide, ImageHandle pin /*or Null*/);
    public void   Retire(Handle h);          // phase 13: free row, gen++, un-pin ImageHandle via deferred-delete
}

[StructLayout(LayoutKind.Sequential)]        // the renderable snapshot (no GC ref)
public struct DetachedNode
{ public Affine2D LocalTransform; public float Opacity; public EffectAux Aux; public LayoutRect Bounds;
  public BrushHandle Fill, Stroke; public CornerRadius4 Corners; public ImageHandle PinnedImage;
  public Handle TrackHead; /* first AnimTrack in _detached for this node */ }
```

- **Why a separate slab (MADE):** the recycled topology slot may be immediately reused by a *new* mounted
  node next frame (the slab free-list pushes/pops). A detached exit animation must own an **independent,
  stable** renderable that cannot be overwritten by topology churn. The detached set is tiny (count of
  currently-exiting nodes — typically 0–3), so a small slab is right.
- **Recording detached nodes (phase 8):** the render-walk, after walking live topology, walks
  `DetachedAnimSlab` and emits the same opcodes (`DrawImageCmd`/`FillRoundRectCmd`/...) from the snapshot
  columns, with `WorldTransform` composed from the detached node's own `LocalTransform` (it has no live
  parent). They sort into the DrawList at the z they had at detach time (carried in the snapshot's sortkey).
- **Cascade + gen-bump at completion (phase 13):** when an exit track completes, `Retire` frees the row,
  bumps the gen (any stale `Handle` fails validation), and pushes the pinned `ImageHandle` un-pin onto the
  **deferred-delete fence ring** (render-thread-only) so the GPU texture is freed only after the last
  in-flight frame that referenced it (`hardened-v1-plan.md` §2.3 split-resource retire).

### 5.4 Connected animation (`UseConnectedAnimation`)

The album-art card flies from a grid thumbnail to the now-playing hero.

```csharp
public readonly record struct ConnectedHandle(StringId Key);
ConnectedHandle UseConnectedAnimation();         // dest registers; source tags with .Key("art:"+uri)
```

```
SOURCE side (grid card, the frame before navigation):
  phase 5 (reconcile): on the navigation that unmounts the source, snapshot its world-rect
     (from prev-frame WorldBounds[]) into a ConnectedRegistry keyed by the StringId.
     PIN the source ImageHandle for the animation's lifetime (MediaService.Pin) — released on
     completion/cancel. (Fixes the fast-track-change "overlay samples a dead slot" bug.)
DEST side (now-playing hero):
  phase 6.5 (layout-effect): read the dest node's laid-out Bounds → world-rect.
     If a ConnectedRegistry entry exists for the same Key:
        create a TRANSIENT OVERLAY node (a DetachedAnim row) that OWNS the pinned source texture,
        seed transform tracks: TranslateX/Y + ScaleX/Y from source-rect → dest-rect, 300ms, Easing.Smooth.
philosophy: the real source unmounts and the real dest is hidden until the overlay track completes;
            at completion the overlay retires and the dest art reveals (its own CrossFade).
```

- **Superseding navigation (MADE):** a second navigation while the first connected anim is in flight
  **cancels the prior track + releases its pin** before seeding the new one (no two overlays fighting; no
  leaked pin). The `ConnectedRegistry` entry is single-slot per Key.
- **Concurrent with pop-in:** if the dest hero also has an `onShow` pop-in, the two transform tracks on the
  overlay/dest compose via the fixed-order multiply (§5.1).
- **Pin lifetime:** the pin is held by the `DetachedNode.PinnedImage` field for the overlay's life; released
  by `Retire` (completion) or by the supersede-cancel path. The pin **survives the source node's
  synchronous unmount** — that is the whole point of routing it through the detached slab, not the recycled
  topology slot.
- **Connected animation is the album-art special case of the GENERAL shared-element transition (§5.6).** It is
  preserved verbatim as the convenience for the now-playing fly; the general form below is the same machinery
  with an arbitrary tagged source/dest and a snapshot of *all* paint columns (not only the image).

### 5.5 Driven clock (`AnimTrack.DrivenClock`) — scroll-fade and playback-synced lyrics

```csharp
namespace FluentGpu.Animation;

public sealed class DrivenClockTable           // ref-float sources; index = AnimTrack.DrivenRef
{
    // A driven clock is a value SOURCE, not a wall-clock. Sampled in phase 7.
    public int Register(GetDrivenValue source);          // returns DrivenRef
    public float Sample(int drivenRef);                  // current normalized/absolute value
}
public delegate float GetDrivenValue();        // e.g. () => scrollOffsetPx, () => playbackMs
```

- **Scroll-fade:** `DrivenRef → () => ScrollOffset`. The shy-banner / header fade is an `Opacity` (or
  `BlurSigma`) track whose `u` is `clamp(scrollOffset / fadeDistance, 0, 1)` — **time-independent**, driven
  by scroll position. Writes `Opacity`/`EffectAux` → PaintDirty, never LayoutDirty. (Sticky-header *pin* is
  a transform write owned by the virtualization subsystem, not here.)
- **Playback-synced lyrics:** `DrivenRef → () => IPlaybackClock.PositionMs`. The active lyric line's color
  ramp is driven by **playback ms, not frame ms** (so it stays synced across seek/pause/buffering). See §6.
- `UseDrivenAnimation`:

```csharp
void UseDrivenAnimation(NodeHandle target, AnimChannel ch, float from, float to,
                        GetDrivenValue source, float domainMin, float domainMax,
                        ReadOnlySpan<DepKey> deps);
```

### 5.6 General shared-element transition (`UseSharedElement`) — beyond connected (FOLDED L7c)

Connected animation (§5.4) is the album-art special case. The **general** shared-element transition lets *any*
node tagged with a key fly its full visual (transform + opacity + corners + fill + optional image) to a like-
tagged node in the next route — a list-thumbnail → detail-header, a tab → expanded-panel, a grid-cell →
modal. The losing option (connected-only) cannot animate non-image surfaces (a rounded card, a text header).

```csharp
// FluentGpu.Animation — single-slot-per-key provenance registry (generalizes ConnectedRegistry).
public sealed class SharedElementRegistry
{
    // Source-side snapshot, captured at phase 5 on the unmounting route.
    public readonly struct SharedSnapshot           // POD; the source's full renderable + world rect
    { public LayoutRect WorldRect; public Affine2D WorldTransform; public float Opacity;
      public CornerRadius4 Corners; public BrushHandle Fill; public ImageHandle PinnedImage; /* Null ok */
      public uint Seq; /* TargetGen — supersede/stale guard, shared with media-pipeline */ }

    public void Register(StringId key, in SharedSnapshot s);   // phase 5; single-slot per key (supersede)
    public bool TryTake(StringId key, out SharedSnapshot s);   // phase 6.5; dest consumes + clears slot
    public void Expire(uint olderThanSeq);                     // GC unclaimed slots (fast-nav no-dest)
}
public readonly record struct SharedElementHandle(StringId Key);
SharedElementHandle UseSharedElement(in SharedElementTransition t);   // both source and dest call it
public readonly struct SharedElementTransition       // POD, stackalloc-friendly
{ public readonly TrackSeed Transform;               // Eased OR Spring (the fly curve)
  public readonly bool MorphCorners, CrossFadeFill;  // animate corner-radius / fill cross-fade too
  public readonly bool PinImage; }
```

```
SOURCE (unmounting route, phase 5): SharedElementRegistry.Register(key, snapshot of ALL paint columns +
   prev-frame WorldBounds[] rect); pin ImageHandle iff PinImage. Single-slot per key.
DEST (mounting route, phase 6.5): TryTake(key) → if hit, create a TRANSIENT OVERLAY DetachedAnim row that
   owns the snapshot's renderable (and pinned image), seed TranslateX/Y+ScaleX/Y (and optional Rotation)
   from source world-rect → dest world-rect via t.Transform (eased OR spring); MorphCorners seeds a
   Corners interpolation on EffectAux-adjacent state; CrossFadeFill cross-fades the fill brush.
   The real dest is hidden until the overlay completes, then retires + reveals (§5.4 philosophy).
```

- **Reuses every connected-anim invariant verbatim:** single-slot supersede + pin-release-on-supersede, the
  pinned-handle-survives-synchronous-unmount routing through `DetachedAnimSlab`, the no-dest-within-timeout
  `Expire` clean no-op, and the reduced-motion → instant cross-fade degrade.
- **Spring fly (MADE):** `t.Transform` may be `TrackSeed.SpringTo(...)`; the overlay's transform tracks then
  spring to the dest rect and **retarget** (§5.7) if a *third* route arrives mid-fly — the in-flight overlay's
  current velocity seeds the new spring, so a rapid back-and-forth nav never snaps. This is the headline win of
  carrying velocity on the track.
- **Corner morph / fill cross-fade** are `EffectAux.CrossFade`/an added corner interpolation — `PaintDirty`,
  layer re-composite, never LayoutDirty.
- **macOS:** unchanged (pure portable column writes over the overlay machinery).

### 5.7 Spring usage hooks + retarget / velocity-handoff (FOLDED L7a)

```csharp
// FluentGpu.Hooks convenience over AnimEngine.Seed/Retarget. Spring or eased, retarget-aware.
void UseSpring(NodeHandle target, AnimChannel ch, float to, in SpringParams spring,
               ReadOnlySpan<DepKey> deps);          // re-seed/retarget when `to` (a dep) changes
void UseAnimatedValue(NodeHandle target, AnimChannel ch, float to, in MotionToken motion,
                      ReadOnlySpan<DepKey> deps);    // token-driven; motion token picks mode+curve (§5.8)
```

- **Retarget is the whole reason velocity lives on the track (MADE).** When `to` changes while a track on
  `(node, channel)` is still in flight, `AnimEngine.Retarget(node, ch, newTo)`:
  1. finds the **single live track** for that channel via the `NodeHandle→TrackHead` index (O(1));
  2. for `Mode==Spring`: **mutates `To := newTo` and LEAVES `Position` and `Velocity` untouched** — the
     integrator continues from the current state toward the new rest, so the motion has **C¹ continuity** (no
     position jump, no velocity discontinuity). This is iOS/Compose velocity-handoff.
  3. for `Mode==Eased`: an eased track cannot continue smoothly (it has no velocity state). MADE: on retarget
     **convert it to a spring** seeded with the *numerically-estimated* instantaneous velocity
     `(value_thisFrame − value_lastFrame)/dt` and the channel's default token spring, OR (the simpler default,
     selectable per call) **re-seed a fresh eased track** `From := currentValue, To := newTo` — which has a
     visible (but bounded) velocity kink. The default for interruptible gestures/drag is **spring** precisely
     so the handoff is smooth; eased→eased re-seed is the default for non-interactive timed transitions.
- **Interrupt sources:** a new prop value (dep change re-runs `UseSpring`), a gesture release handing off
  velocity from the `PointerFsm` inertia integrator (`input-a11y.md`) into a spring's `InitialVelocity`, or a
  superseding shared-element/connected nav (§5.4/§5.6).
- **Settle + retire:** a spring track marks `Completed|AtRest` when `|To−Position|` and `|Velocity|` fall under
  `RestEps`; the per-node index entry is cleared and the slab row freed at phase 13 (same retire path as eased).
- **Zero-alloc:** `Retarget` is a field mutation on an existing slab row (no new track unless eased→spring
  conversion, which allocates exactly one slab row, free-list-recycled).

### 5.8 `animateContentSize` / item-placement auto-layout-change tween (FOLDED L7b)

A list reorder, an expander open, a wrap-panel reflow, or a text-grow snaps a node from one laid-out size/
position to another in a single frame. `animateContentSize` (and per-item `animateItemPlacement`) makes that
change *visually continuous* — **without relayout** — by animating a transform from the node's **prev-frame
world rect** to its **new world rect**.

```csharp
// FluentGpu.Animation — reads the double-buffered prev-frame WorldBounds[] (FrameCache, scene-memory §6.3).
public sealed class ContentSizeAnimator
{
    // Called at phase 6.5 (Bounds valid) for nodes flagged AnimateContentSize / inside an animated container.
    public void Capture(NodeHandle node, in MotionToken motion);    // arm: remember motion + that it opts in
    public void SeedDeltas(in FrameCacheView prev, in SceneStore now); // diff prev WorldBounds vs new Bounds → tracks
}
void UseContentSizeAnimation(NodeHandle target, in MotionToken motion, ReadOnlySpan<DepKey> deps);
void UseItemPlacementAnimation(VirtualHandle list, in MotionToken motion);  // per-row placement (virtualization)
```

**The seed (MADE — the load-bearing FrameCache fold):**

```
phase 6  (layout):  layout writes the NEW Bounds[] (LOCAL) for the reflowed nodes — final positions/sizes.
phase 6.5 (UI):     for each opted-in node:
   prevWorldRect = FrameCache.Prev.WorldBounds[node]      // double-buffered, last frame's composed world rect
                                                          // (scene-memory §6.3; available read-only at 6.5)
   newWorldRect  = compose(now.Bounds[node], now.WorldTransform-so-far)   // this frame's target world rect
   if prevWorldRect exists (node was alive last frame) and rects differ beyond epsilon:
      // animate the VISUAL transform from "looks like prevRect" → identity (looks like newRect):
      sx0 = prevW/newW; sy0 = prevH/newH; tx0 = prevX-newX; ty0 = prevY-newY
      Seed ScaleX:  sx0→1   ; ScaleY:  sy0→1   ; TranslateX: tx0→0 ; TranslateY: ty0→0
         via motion (Eased OR Spring) — TransformDirty only, NEVER LayoutDirty.
   else (newly-mounted node): fall through to the implicit onShow (§5.2), not a placement tween.
phase 7  (animation): the tracks integrate toward identity; WorldTransform[] recomposed top-down as usual.
```

- **Why prev-frame `WorldBounds[]` and why phase 6.5 (MADE):** the prev-frame composed world rect is the only
  correct "where this node *visually was*" — local `Bounds` ignore ancestor scroll/transform. `FrameCache` already
  double-buffers `WorldBounds[]`/`SubtreeWorldBounds[]` for damage (scene-memory §6.3, architecture-spec §5.4); we
  **read** that prev buffer at 6.5 (it is UI-thread-owned, fully published from the *previous* frame — the same
  provenance the connected-anim source rect uses, resolving `OQ-2`). The gap analysis's "published at phase 5"
  means exactly this: the prev buffer is a stable read at the start of the new frame's authoring; we consume it at
  6.5 once the *new* `Bounds` exist. **No new column** — `WorldBounds[]` is derived FrameCache state, not a
  SceneStore column.
- **Never LayoutDirty (the keystone):** layout ran once (phase 6) and produced the final `Bounds`; the tween only
  animates `LocalTransform` toward identity. The node's layout footprint is the *new* size for the whole tween —
  siblings do **not** see an animating size, so there is **no per-frame relayout cascade** (the bug a naive
  "animate the height layout prop" would cause). This is Compose's `animateContentSize` semantics done as a pure
  transform.
- **Item placement (virtualization):** `UseItemPlacementAnimation` arms every realized row; on a reorder, each
  row whose index changed seeds a `TranslateY` delta from prev→new world rect. Recycled rows (new key in a reused
  slot) are treated as **mounts** (implicit onShow), not placement tweens — the `VirtualState` recycle epoch
  (scene-memory `VirtualState`) distinguishes "moved" from "recycled". Spring mode gives the canonical iOS list-
  reorder feel and retargets if a second reorder lands mid-flight.
- **Edge/failure:** a node with no prev-frame entry (first mount, just-realized row) gets the onShow path, not a
  delta from a garbage rect; a `FrameCache` miss (resize/device-lost full-rebuild frame) **skips** the tween (no
  prev world rect → snap, correct). Detached-slab cap (§9.10) bounds a reorder-storm.

### 5.8b `SizeMode.FlowReveal` — layout once, motion at paint time (AS-BUILT 2026-10)

An expand, collapse, mount, unmount or resize of a disclosure lands in LAYOUT in one pass. The motion is a single
spring on the node's PRESENTED vertical extent, applied at paint time: siblings, the parent and the scroll extent move
in lockstep with it, with no per-frame relayout, no component render and no allocation. `SizeMode.Reveal` (§5.8, the
presented-size clip window whose siblings do not follow) keeps its meaning and stays the `Auto` default; FlowReveal is
the mode for anything that opens and closes. It is appended after `Auto`, so no enum value moves.

- **The row.** `AnimChannel.RevealExtent` is one row per node that springs `P`, the PRESENTED extent (absolute DIP).
  The delta is derived every pass: `FlowDelta = P − layoutExtent` (an exit orphan holds no layout space, so its
  layoutExtent is 0). A retarget (a reverse, async content growth) is a plain spring retarget from the live value
  and velocity (`AnimEngine.Spring` rebake). No coordinate frame is shifted.
- **The spring.** `MotionTok.Reveal` = `SpringParams.FromResponse(0.31f, 1f)`: critically damped, ω = 2π/0.31 rad/s,
  no overshoot. Open and close run the SAME spring, so expand(t) + collapse(t) = travel. Chevrons rotate on the same
  token (`MotionTokenId.Reveal`) so the glyph and the edge land together.
- **The flow pass.** `AnimEngine.PropagateFlowReveals` runs twice a frame at most: at host 6.3 (seed, right after
  layout) and at phase 7.05 (after the tick). It collects the live `RevealExtent` rows (`CollectReveals`), deepest
  first (depth counts an exit orphan through its former visual parent), and calls `AddReveal` for each. `AddReveal`
  writes the node's `NodePaint.FlowDelta` and climbs the ancestors, adding each `FlowContribution`, until one of:
  a live reveal (sets `FlowInnerBit`, stop: the containing reveal combines it in its own turn); a vertical scroll
  content (`FlowBoundaryBit`, the overscan goes to the viewport, stop); `IsFlowBoundary` (`FlowBoundaryBit`, stop);
  or the contribution is below 1e-3 DIP. A column whose children move sets `FlowShiftsBit`. A revealing exit orphan
  in a column sets `FlowOrphanBit` on its visual parent with `FlowOrphanTop` and `FlowOrphanDelta`, which push the
  children laid out at or below `FlowOrphanTop` down.
- **Nesting: combine, never sum.** A reveal presents its own spring `P_own`. Only when an inner reveal's delta
  stopped at it this pass (`FlowInnerBit`; those deltas already sit in its `FlowDelta`) is it bounded:
  `shown = min(P_own, ContentExtent + FlowDelta)`, its content's PRESENTED bottom. With no inner reveal there is no
  bound, so a Resize whose content shrank outright closes over the space it still presents, exactly as it opened.
  The bound is NEVER the laid-out height `H`. A close lays out at its FINAL height (a clip at `Height = 0`, a Resize
  that shrank), so `min(P, H + …)` would present 0 from the seed frame and snap every close shut. The open is the
  mirror of the close: no commit snap either way.
- **Recorder and hit-test (`FlowCursor`).** A column with `FlowShiftsBit` is walked with a running Y shift: each child
  is placed at `+shift`, then `shift += child.FlowDelta`. `SceneRecorder` and `InputDispatcher.Hit` / `HitAny` walk it
  identically, so a click lands where its pixels are. `SceneStore.PresentedAbsoluteRect` (it walks the same `FlowCursor`) gives the presented rect of
  a node for geometry queries.
- **Visible-span clamp** (`RevealPlan.TryClamp`). Only the part of a move above `viewBottom + 8 DIP` animates; the
  rest is applied instantly where nobody can see it. A region entirely below the view snaps. A region entirely ABOVE it
  (`RevealPlan.IsAboveView`) snaps too, and the same frame shifts the scroll frame (`ScrollHandle.ShiftFrame`) by what
  the content below moved (scroll anchoring, `AnchorShift`), so the content the user is reading does not move.
- **Anchors.** `SizeAnchor.Leading` (default) is a wipe: the content stays put and the edge moves; used for list and
  tree rows and drawers. `SizeAnchor.Parallax` is for cards: the content trails the edge by
  `−min(24, 0.35·(contentExtent − P))` DIP.
- **Host 6.3 (`AppHost.SeedFlowRevealsPostLayout`).** Runs after layout and BEFORE layout effects and the post-layout
  scroll sync. **Capture on a timer-tick frame (as-built 2026-11-02):** the FLIP "before" capture runs on frames the
  host predicts will reconcile; an interval tick is not such a prediction (`HostTimerQueue.AnyDueStateChange` excludes
  it — capturing on every tick cost the seek rail a capture and a projection walk per playing frame). A tick that
  RE-RENDERS a component is still this frame's commit, so after the frame-clock drain `AppHost` opens the capture when
  none is open, a component-render row is queued (`ReactiveRuntime.HasPendingRowOfKind(Rows, RowKindComp)`) and the
  tree has bounds-animated nodes; a bind-only tick queues no render row and captures nothing. Without it a
  `UseInterval`-driven re-render under a FlowReveal host (a streaming Markdown column) landed every resize at once.
  It seeds this commit's resizes (from the FLIP capture of the laid-out height) and enters (present 0,
  then the laid-out height), then runs the flow pass once. While flow reveal work is pending, layout defers its
  scroll-offset clamp (`FlexLayout.DeferOffsetClamp`), and 6.3 clamps the offset against the PRESENTED content extent,
  so a collapse at the end of a scroller rides the max-offset edge down and the commit frame holds the offset. The
  later syncs (2.5, 7.05, 7.7) see a presented extent that only shrinks. With no reveal anywhere, 6.3 does not run
  and layout clamps exactly as before. `ApplyProjections` starts and snaps no reveal rows: 6.3 owns the FlowReveal height.
- **Realize overscan.** `ScrollState.RevealOverscan` = `max(0, layoutExtent − min(shown, To))` is the DIP the realize
  window reaches past the viewport bottom, so the rows a reveal pulls into view stay realized for its flight. The value
  is monotone over a flight, so the rows realize once on the seed frame and never per frame.
- **Settle.** `AnimEngine.WhenSettled(node, channel, callback)` fires once when the row reaches rest, on a snap, on a
  suppressed toggle (a projection mid-fling, a zero-height panel, a resize frame) and when the node dies (`ClearForIndex`:
  a recycled drawer, an orphan reclaimed by a reopen). Callbacks are queued by the tick, the snap or the death, and
  drained at the START of the next frame, outside the zero-alloc phases. This replaces the FrameClock poller
  components that watched `HasTracks`. The Expander uses it to unmount its content at close (§8 of the plan).
- **Enter and exit handoff.** A FlowReveal entrant that finds a revealing exit orphan of the same slot takes over its
  extent and velocity and reclaims it: no two copies and no restart from 0.
- **Reduced motion.** `FluentGpu.Dsl.Motion.ReducedMotion`, or a tween of 1 ms or less, snaps the size and the chevron
  (`ReducedMotionPolicy.SnapEnd`). The snap still runs the anchor shift and queues the settle. There is no fade substitute.
- **Recycle suppression.** A FlowReveal Enter or Exit inside a recycle (a rebind flush, `SuppressBoundTransitions > 0`)
  never seeds: from the app's view it is the same persistent row.
- **Zero-alloc.** The flow pass works in pre-sized scratch lists. The per-frame cost is the rows that are live, not the
  tree.

- **Virtual reveal bands (AS-BUILT 2026-10).** A sidebar band is a range of virtual rows (separate item roots), so it
  cannot be one FlowReveal node. It is up to `RevealBands.Capacity` (4) concurrent bands per vertical viewport: slot
  `i` is one `AnimChannel.RevealBand0..3` row on the viewport node, springing the band's PRESENTED height (0 … Extent)
  under the same `MotionTok.Reveal` spring. `ScrollState.Bands` holds the four named `RevealBand` fields and
  `ScrollState.BandMask` the live slots (scene-memory §2.7a). `AddBands` folds every live band into the content's
  FlowDelta in the same flow pass, and `FlowCursor.SetBands` walks them, so the recorder, hit-test and
  `PresentedAbsoluteRect` place the rows below a band exactly as they place a FlowReveal child. The model stays
  EXPANDED while a band closes and rests at 0; the owner's commit removes the rows at rest.
  **Committed-band handoff (zero delta at 6.3).** `ItemsViewController.BandSettled` runs at frame start
  (`DrainSettledCallbacks`): it marks the band committed (`AnimEngine.CommitRevealBand`, recording the viewport's
  `ItemCount` as `RevealBand.CommitCount`) right BEFORE it invokes the owner's commit. A committed band keeps
  presenting its rows at 0 while they are still modelled. From the flush that drops them (the `ItemCount` moves off
  `CommitCount`) `RevealBand.Presents` is false: `AddBands`, `FlowCursor` and `PresentedAbsoluteRect` contribute NO
  delta and NO clip, and `RevealBands.PresentingMask` drops the slot. So the commit frame's 6.3 flow pass and
  `SyncScrollPlansMidFrame` already see the laid-out extent. The ItemsView layout effect (6.5) only releases the slot.
  Clearing the band only at 6.5 is too late: 6.3 would subtract a phantom extent, and a list scrolled to its end would
  re-hold one band short, a permanent offset jump in the commit frame (gate `rv.band.8`).
  **Above-view snap.** A band move that lies wholly above the view snaps like any reveal (the visible-span clamp above),
  and the scroll frame shifts by what the content below moved, so the rows the user reads do not move.
  **Geometry.** `RevealBand.Top` and `Extent` are the content-local laid-out geometry, refreshed every flow pass from
  the layout. `RevealBands` uses named fields with explicit NaN-safe equality, never an `[InlineArray]`, because
  `ScrollState` is compared by default struct equality (the parity check) and the runtime throws from `Equals` on
  InlineArray-holding structs.

Gates: `rv.1`–`rv.16` (`RevealSuite`), `RevealPlanTests`, `FlowCursorTests`. Contract row: SPEC-INDEX.md §2.
Band gates: `rv.band.1`–`rv.band.8` (`RevealSuite`), `RevealBandsTests`.

### 5.9 Reduced motion

Interactive resizing is a separate policy from accessibility reduced motion. `Motion.LayoutTransitionsSuppressed` is
an owner-safe source bitmask used by the window move/size loop and app-owned resize grips. While set, layout projections
are **not started**: a bounds change snaps the node onto its just-laid-out geometry — its in-flight structural tracks
(the FLIP position/scale axes + the reveal/relayout/reflow size axes) are cancelled and its transform/presented-size
overrides cleared through the settle/restore path (`SizeMode.Relayout`'s declared-`LayoutInput` restore runs), so
geometry follows the pointer with no stale translate or overlap. A frame on which the window actually changed size
widens this past the modal loop — every FLIP node is snapped the same way before layout — so maximize/restore/snap and
programmatic resizes (which carry no modal loop) are covered too. Opacity/spinner feedback and the OS-derived
`Motion.ReducedMotion` value are unchanged: reduced motion keeps its own 1 ms terminal-path snap (and still cross-fades
opacity). `LayoutTransition.Axes` can restrict size projection to width or height, preventing an author-owned settling
dimension from taking over a continuously parent-owned dimension.

```csharp
public readonly struct ReducedMotionState { public readonly bool Enabled; public readonly uint Epoch; }
ReducedMotionState UseReducedMotion();         // reads PAL (SPI_GETCLIENTAREAANIMATION); Epoch projects to DepKey
```

- **Honors the OS setting** (`SystemParametersInfo(SPI_GETCLIENTAREAANIMATION)` via PAL; macOS
  `NSWorkspace.accessibilityDisplayShouldReduceMotion`). Reactive via an `Epoch` `Context<uint>` (boxless,
  same pattern as `ISystemColors.Epoch` in the theming subsystem) — **not** a fat struct context (would box
  into `DepKey`).
- **Policy (MADE):** when `Enabled`, `AnimEngine.Tick` **snaps every non-exempt track to its end value**
  (no motion) but **keeps opacity cross-fades** (fades are not "motion" and aid orientation — matches the
  platform reduced-motion convention). `AnimFlags.ReducedMotionExempt` marks the rare track that must still
  animate (e.g. a loading spinner). Connected / general shared-element animation under reduced motion = an
  instant opacity cross-fade at the dest (no fly). **Springs** snap to `To` with `Velocity := 0` (the Tick
  spring branch handles this — no half-second settle). **`animateContentSize` / item-placement** snap to the
  new rect (the visual transform jumps to identity) — the layout was already correct, so reduced motion just
  removes the tween. **Motion tokens (§5.10)** carry a `ReducedMotionPolicy` per token so the *theme* can mark a
  specific motion as "fade-only" or "exempt" centrally, rather than per call site.

### 5.9b Transaction snap scope — `SnapScope` (EP17, E17a/b)

```csharp
public readonly struct SnapScope : IDisposable { public static SnapScope Enter(AppHost host); public void Dispose(); }
```

Reduced motion (§5.9) is a process-wide accessibility value that still leaves a 1 ms track per channel; a **snap scope** is the
per-host, transient version for a whole-app transaction (a theme change) that must publish ONE coherent frame instead of a
cross-fade of hybrids. A depth counter on the `AppHost` makes it nest; only the outermost exit restores. While it is open:

- **Seeds land at their end value with no row.** The three seed primitives (`Spring`, `SeedEased`, `Keyframes` — `Animate`,
  `SeedChannel`/`SeedTerminal`, the brush/hover/press fades and the `UseTransition`-style hooks all funnel into them) write the end
  value through `ApplyImmediate` / the side tables and create no `AnimValue`, so `HasTracks` is already false in the publication
  that carries the commit. This covers `BrushTransitionMs` (the `BrushFade` row lands at T=1, retiring the `BrushAnim`), bound-channel
  transitions, and the `Transition` / `Enter` / `Exit` / `Stagger` / `Layout` surface. Size/reflow seeds settle to the laid-out size.
  Looping and additive rows, `Drive` rows, and the clip / stroke-trim channels are untouched. Tracks already running when the scope
  opens keep running (only seeds made inside it land).
- **Structural motion.** Mount Enters are not seeded; a removal frees the node at once (no Exit orphan, no keep-alive exit, no
  `PendingExitReflow`); `ApplyProjections` and `SeedFlowRevealsPostLayout` take their existing *suppressed* path (FLIPs snap to the
  laid-out bounds, FlowReveal and reveal bands land); connected animations skip their flight; an image swap is a hard cut.
- **Images.** `ImageCache.BeginReveal` takes its disabled-transition arm for any image that decodes inside the scope.
- **Clocks.** `FrameClock.Tick` / `PaceableTick` are not published, and `HostTimerQueue` is *held* (no drain, nothing due). On the
  outermost exit every armed timer is slid by the time it was held, so an interval resumes a full period after the exit and never
  replays the periods it missed (`UseInterval` re-arms from `NowMs`, so it could not burst anyway; `UseTimeout`/debounce keep their
  remaining time).
- The scope must be open while the frame(s) that publish the change run (seeds and FLIP capture happen at reconcile time). Only a
  transaction enters one; navigation, live option changes and light/dark never do, and with no scope open every path above is the
  existing one. Entering/leaving allocates nothing. Gates: `snap-scope` suite; tests `SnapScopeTests`.

### 5.9c Entrance clocks start at the first SHOWN frame (AS-BUILT — E21 / EP20, Classic tuning F11)

A pending-start row (`AnimFlags.StartPending`: `Enter`, `Stagger`, `Exit`, a flow reveal — everything `MarkStartPending` marks) already
resolves its start at the first frame that presents it (the seed frame holds t = 0). A frame that is presented but never **shown** is
not that frame: while the main window waits behind its reveal gate (fonts not ready yet), while a freeze holds presents (its capture
frame still presents), and while a restore hold keeps the pre-hide frame on the glass, the host sets `AnimEngine.HoldPendingStarts`
before the tick (`AppHost.EntrancesUnseen`). A held row does not advance, its `Stagger` delay is not spent, and it keeps its seed-frame
hold (`JustSeeded`), so the first shown frame poses t = 0 and the start resolves from there. The verdict rides the publication
(`RenderFrame.EntranceHeld`) to the render-thread compositor, which applies it per turn together with its own restore latch
(`RenderCompositorAnimations.HoldPendingStarts`: the row re-takes its hold instead of resolving its start). Choreography (order,
delays, durations, curves) is unchanged, and a frame that is shown runs exactly as before — a node mounted visible keeps today's
timeline. Tests: `EntranceFirstFrameTests` (UI scheduler 1/5/30 held frames vs a visible mount, a Stagger delay not spent while held,
the render compositor, and end to end a host behind `BeginRevealGate` against a visible host: identical opacity sequences from the
first shown frame).

### 5.10 Motion tokens — named durations / easings / springs as theme tokens (FOLDED L7d / L14-motion)

Motion is themeable. A **motion token** is a named, theme-resolved animation recipe (`MotionEmphasizedEnter`,
`MotionStandardSpring`, `MotionConnectedFly`) so call sites reference `Mot.StandardSpring` instead of
hand-typing `(stiffness:300, damping:25)`. This rides **theming's existing token machinery** (`theming.md`
owns `Tok.*`, the source-gen `FrozenDictionary<TokenId,…>` per-theme table, and `BrushRecipe`); this doc owns
the **motion** token *family*, its POD shape, and the reduced-motion projection — exactly the ownership split
the directive sets (scene-memory/theming own storage machinery; the feature doc owns semantics).

```csharp
namespace FluentGpu.Animation;

public readonly struct MotionToken                  // 24B POD; resolved from MotionTokenTable by MotionTokenId
{
    public readonly IntegrationMode Mode;           // Eased | Spring (a token CAN be either)
    public readonly Easing Easing; public readonly float DurationMs;     // when Mode==Eased
    public readonly SpringParams Spring;            // when Mode==Spring
    public readonly ReducedMotionPolicy Reduced;    // SnapEnd | KeepFade | Exempt — centralizes the policy
}
public enum ReducedMotionPolicy : byte { SnapEnd, KeepFade, Exempt }

// Build-time source-gen'd id family (the theming Tok.* mechanism, motion namespace).
public enum MotionTokenId : ushort
{ StandardEnter, StandardExit, EmphasizedEnter, EmphasizedExit, StandardSpring, ExpressiveSpring,
  ConnectedFly, ContentResize, ItemPlacement, ScrollFade, /* … */ }

public sealed class MotionTokenTable                // per-theme; built once at theme load (theming reuse)
{
    public ref readonly MotionToken Get(MotionTokenId id);   // O(1) FrozenDictionary lookup
    public uint Epoch { get; }                               // bumps on theme swap → projects into DepKey
}
// Convenience accessors, mirroring theming's `Tok.*`:
public static class Mot { public static MotionToken StandardSpring => /* table.Get(...) */; /* … */ }
```

- **Themeable + swappable (MADE):** a theme swap (`UseTheme`) rebuilds the `MotionTokenTable` exactly like the
  brush tables; in-flight tracks are **not** retargeted by a token change (motion mid-flight keeps its seeded
  constants — a token swap affects only *new* seeds), the same "recolor is opacity-only, re-bakes nothing"
  discipline theming uses. The `MotionTokenTable.Epoch` projects into `DepKey` so hooks keyed on a motion token
  re-seed on theme change at the next state change.
- **Density / accessibility scaling:** the table is the one place a global "animation speed" or
  `ReducedMotionPolicy` override is applied — a high-contrast or reduced-motion theme variant supplies a table
  whose tokens are all `SnapEnd`/`KeepFade`, so reduced motion is *also* expressible as a theme, not only the OS
  flag. (The OS flag still wins as the global gate in §5.9; the token policy is the per-motion refinement.)
- **Used by every animation in this doc:** implicit transitions, shared-element/connected fly, `animateContentSize`,
  item placement, and scroll-fade all take a `MotionToken` (the raw `TrackSeed`/`SpringParams` overloads remain
  for one-off call sites). This is what makes the system's motion *coherent* rather than per-component ad hoc.
- **AOT/zero-alloc:** `MotionToken` is blittable POD resolved by `ushort` id; no per-frame allocation, no string.
  The source-gen emits the id enum + the `Mot.*` accessors (no reflection), reusing the `dsl-aot.md` token gen.
- **macOS:** unchanged — pure portable POD + the portable token table; only the *values* may differ per platform
  theme.

---

## 6. Synced lyrics — animation timing (layout/shaping deferred to LyricsLayoutEngine)

This subsystem owns the **timing**, not the shaping. `FluentGpu.Media.LyricsLayoutEngine` (over the Text
seam) shapes lines via `ITextShaper` → cached `GlyphRunRealization`. The animation contract:

- **Per-syllable color = per-INSTANCE glyph color written by the phase-7 `AnimTrack` into the glyph instance
  data at batch time (MADE — folded).** It is **NOT** a `BrushHandle` re-bake (would mint a new handle every
  tick and break the clean-span invariant), and **NOT** a gradient-atlas row lerp (needs the missing texture-
  upload path). The active line's `DrivenClock` (playback ms) drives a per-syllable `t`; the batcher writes
  the lerped color into the glyph instance's `color` field directly.
- **The active line is `PaintDirty` and re-records its single glyph run every frame** — trivially within
  budget (one tiny node). Caching applies to **shaping** (the `GlyphRunRealization` is stable), not to
  per-frame instance emission. We explicitly drop the "clean-span reuse for the active line" framing.
- **Line scroll** = `LocalTransform` translate-Y track (TransformDirty).
- **Backdrop** = `UseImageBackdrop` (§2.2).
- **3D fan** (optional) = `PushLayer{Effect=Transform3D}` via the optional effects leaf;
  `IEffectRunner.Supports(Transform3D)` gates it — perspective is out of the core 2.5D `Affine2D` scope
  (`architecture-spec.md` §5.4 says 2.5D/perspective is out of scope for v1's `Affine2D`), so this is an
  effects-leaf-only capability that degrades to a flat 2D list on MPS/unsupported backends.

```csharp
LyricsBinding UseSyncedLyrics(LyricLines lines, IPlaybackClock clock);   // timing only; layout in Media
```

---

## 7. 13-phase placement + thread map (this subsystem's rows)

Per `hardened-v1-plan.md` §2.2, authoring is on the **UI thread**; execution (record/bake/effect-run) is on
the **RENDER thread** (the sole `ComPtr` owner). The PUBLISH(13a) seam sits between phase 7 and 8.

| Phase | Thread | This subsystem |
|---|---|---|
| 1 pump | UI | (window-backdrop epoch / reduced-motion epoch / `MotionTokenTable.Epoch` read from PAL/theme flag words — cheap) |
| 4 render | UI | `UseImageBackdrop`/`UseAcrylic`/`UseImplicit/Connected`/`UseSharedElement`/`UseDriven`/`UseSpring`/`UseAnimatedValue`/`UseContentSizeAnimation` hook bodies; cache probes; **`Retarget`** (on a `to`-dep change of an in-flight spring); mount-time edge alloc only |
| 5 reconcile | UI | connected/shared-element **source snapshot + pin** (`SharedElementRegistry.Register`, full paint columns + prev `WorldBounds[]` rect); unmount → **detach to `DetachedAnimSlab`** (copy paint columns, pin ImageHandle) |
| 6.5 layout-effects | UI | connected/shared-element **dest seed** (`TryTake`, reads laid-out `Bounds`); implicit `onShow` seed; **`ContentSizeAnimator.SeedDeltas`** (diff prev-frame `FrameCache.WorldBounds[]` vs new `Bounds` → transform delta tracks) — all Bounds-valid |
| **7 animation** | UI | **`AnimEngine.Tick`**: advance active + detached + driven tracks, **integrating eased OR spring (semi-implicit Euler, sub-stepped)** → write `LocalTransform`/`Opacity`/`EffectAux`; mark Transform/PaintDirty; recompose `WorldTransform[]` top-down; **never LayoutDirty** |
| PUBLISH (13a) | UI | `EffectAux`/`LocalTransform`/`Opacity` columns + `DetachedAnim` snapshots value-copied into `SnapshotColumns` (spring `Position`/`Velocity` stay UI-side track state, never published) |
| 8 record | RENDER | emit `DrawImageCmd`(baked backdrop) / `PushLayerCmd{Effect}` (acrylic/3D) / detached-node opcodes; clean-span memcpy for unchanged backdrop |
| 9 batch | RENDER | apply animated `WorldTransform` to cached quads (TransformDirty fast path); write per-instance lyric glyph color; layer effect params from `EffectAux` |
| 10–11 submit/present | RENDER | (the acrylic backdrop is a composite-time item — `gpu-renderer.md` §13.1e; the window-backdrop transparent clear is the composite pass's load op) |
| **13 bake-drain** | RENDER | `BackdropBaker.Drain` (time-sliced `IEffectRunner` blur+composite, byte-budgeted vs the image-upload ring); `DetachedAnimSlab.Retire` for completed exit tracks (free + gen-bump + deferred-delete un-pin) |
| 12 passive-effects | UI | `UseWindowBackdrop` `SetWindowBackdrop` PAL call (human-timescale) |

**Co-existence with video (referenced, owned by media-pipeline):** the live-Acrylic backdrop mini-composites
the items painted before it — including a video hole's `EraseVideoHole` item when the hole paints first — so it
frosts what the UI tiles hold there, never the video pixels (the video must not bleed under the acrylic,
`gpu-renderer.md` §7.3). The window-backdrop transparent clear and the video hole-punch are different regions and do
not conflict.

---

## 8. Zero-alloc + thread-confinement story

- **Phase 7 `AnimEngine.Tick` is 0-managed-alloc — eased AND spring:** index loops over
  `SlabAllocator<AnimTrack>` + the detached slab; `Easing.Eval` is a static fn-ptr table (`enum`→pointer, no
  delegate); the spring integrator is pure scalar arithmetic on the track's own `Position`/`Velocity` fields (a
  fixed `for i in 0..n` sub-step loop with `n` capped at 8 — no allocation, no recursion); channel apply is a
  `ref`-into-column store. No `IEnumerable`, no LINQ, no closure. The `NodeHandle→TrackHead` retarget index is a
  pre-grown slab-side `int[]` (no per-frame dictionary).
- **Parked-subtree quiescence (component activation lifecycle, owned by `reconciler-hooks.md` §0bis):** when
  `Flow.KeepAlive` parks a backgrounded page, `Reconciler.SetSubtreeParked` calls `AnimEngine.SetNodeParked(node, true)`
  (and the symmetric `ScrollAnimator.SetNodeParked`) per node. `Tick` then **skips** parked tracks/viewports (no advance,
  no fold — they resume from their current state on un-park), and `HasActive` **excludes** them via an O(1) maintained
  counter (`_parkedTrackCount` / `_parkedActive`). This is what stops a backgrounded tab's **looping** animation (skeleton
  shimmer, spinner) or a mid-fling scroll from keeping `HasActive` true forever and defeating the idle wake-stop. The
  `NodeFlags.Parked` marker also seeds a track born on an already-parked node (`Get`).
- **`TransitionSpec`/`AnimTrack`/`EffectAux`/`DetachedNode` are blittable POD** in slabs; `TransitionSpec`
  arrays passed to `UseImplicitTransition` are `stackalloc` spans (the `app-requirements` example uses
  `.Transition(onShow: stackalloc[]{...})`). Multi-spec buffers use `[InlineArray]` where fixed-arity.
- **C#14 compound assignment** for the transform compose accumulator (the `LocalTransform *= channelMatrix`
  fixed-order multiply) — the per-tick math mutates in place on the SoA struct, no temporaries.
- **`allows ref struct` sink** for the detached-node DrawList walk (phase 8) — same devirtualized POD walk
  as the main record (`dotnet10` §leaf-walk).
- **Edge alloc only at mount:** a backdrop cache-miss creates one `BackdropRtCache`/`BlurredSrcCache` slot
  + one bake-job slab row; a connected/implicit/shared-element/spring/content-size anim creates `AnimTrack`
  slab rows (free-list-recycled on retire). **Retarget is field-mutation** of an existing spring row (0 alloc);
  the only retarget that allocates is the eased→spring *conversion* (exactly one slab row, recycled).
  `animateContentSize`/item-placement seed at most one transform track per channel per moved node, all from the
  slab free-list. All slab pushes (no GC array growth in steady state); the managed convenience hooks reuse the
  existing `List<HookCell>` edge.
- **Thread confinement (the keystone):** **the render thread owns every `ComPtr`** — so all `IEffectRunner`
  runs, all bake RT allocation/eviction, all surface-pool use, and all deferred-delete un-pins happen **on
  the render thread**, phase 8/13. The UI thread (phase 4–7) only writes POD columns and POD cache keys; it
  **never** touches a texture, an effect, or a ComPtr. `BakeTicket`/`EffectChain`/`AnimTrack`/
  `DetachedNode` are POD that cross the PUBLISH seam by value-copy; an `ImageHandle` is moved (pin transfers
  ownership intent, the actual refcount lives render-side). This makes the backdrop/effect path
  **safe-by-construction** under the seam, not audited.
- **Stale-result discipline:** every bake/palette job carries a `uint TargetGen` (now-playing track
  sequence, shared with media-pipeline); a result whose gen ≠ the node's current gen is dropped at publish.
  `DetachedAnim`/`AnimTrack` handles are gen-versioned so a captured stale handle fails validation.

---

## 9. Failure / edge cases

1. **Backdrop RT OOM:** `BackdropState.Failed` → flat dominant-color `FillRoundRectCmd`; logged once; node
   stays renderable. No per-instance-alpha "visually-wrong" fallback.
2. **Rapid track-change storm:** debounce (N skips → 1 bake) + `BakeTicket.Cancel` on each change + the
   `TargetGen` drop-at-publish guard. Worst case: one blur per ~settled track, recolors reuse the blurred
   source.
3. **Unmount during an exit animation already in flight:** the node is already detached; a second unmount of
   the same source is a no-op (topology slot already recycled). The detached track runs to completion.
4. **Connected-anim source unmounts before dest mounts (fast nav):** the pinned `ImageHandle` survives in
   the `ConnectedRegistry`/detached slot; if no dest appears within a timeout, the registry entry expires,
   the pin releases, and no overlay is created (clean no-op, no leak).
5. **Superseding connected nav:** prior track cancelled + pin released before the new track seeds.
6. **Reduced motion toggled mid-animation:** the `Epoch` context change re-renders; in-flight tracks snap to
   end on the next `Tick` (motion stops immediately; opacity fades complete).
7. **`IEffectRunner.Supports(kind)` false (Metal MPS lacks Transform3D):** 3D lyrics fan degrades to flat
   2D; backdrop noise degrades to no-noise (the `Noise` recipe flag is ignored). No crash, documented
   downgrade.
8. **Live Acrylic on a secondary swapchain** (a windowed popup / detached pop-out — the direct `SubmitDrawList`
   route, whose opacity / blur / edge-fade layers render through scratch surfaces as the main window's do): the acrylic paints its opaque `FallbackColor` (WinUI's no-transparency answer)
   instead of a frost (`gpu-renderer.md` §13.1).
9. **Device-lost during a bake:** the bake RTs are GPU realizations reconstructible from CPU state
   (`architecture-spec.md` §5.1 invariant) — recovery re-bakes from the retained `BackdropRecipe` + art
   `ImageHandle`; no managed-tree loss.
10. **Detached-slab exhaustion (pathological exit-animation flood):** the slab grows geometrically (never
    shrinks); a hard cap on concurrent detached nodes (e.g. 64) snaps the oldest exit animations to their
    end + retires them, bounding memory.
11. **Driven clock source throws / NaN:** `Sample` clamps NaN to the last good value; a thrown source is
    isolated (try/catch-log) and the track holds its last value — never propagates into the frame loop.
12. **Stiff spring + frame-time spike (GC pause / fling):** the semi-implicit integrator is sub-stepped to
    `MaxStableStep ≈ 0.5/ω`, `n` capped at 8; beyond the cap the spring is over-stiff for the display refresh and
    **snaps to rest** (logged in DEBUG). A `NaN`/`Inf` in `Position`/`Velocity` (pathological constants) is caught
    by a finite-check at apply and snaps the track to `To` — never writes a `NaN` transform into the column.
13. **Retarget on a channel with no live track:** `Retarget` is a no-op that seeds a fresh track (it degenerates
    to `Seed`); no crash, no orphan velocity.
14. **`animateContentSize` with no prev-frame `WorldBounds[]`:** newly-mounted / just-realized node → falls to the
    implicit onShow path, never a delta from an uninitialized rect. A full-rebuild frame (resize/theme/device-lost)
    has no valid prev `FrameCache` → the tween is **skipped** (snap to new rect, correct).
15. **Reorder/placement storm (1000-row shuffle):** each moved row seeds one transform track; the `DetachedAnim`
    cap and a per-frame seed budget (default 256 placement tracks/frame, rest snap) bound the work; springs that
    cannot keep up snap to rest. No relayout cascade (transform-only).
16. **General shared-element with non-image source (card/text):** the snapshot copies the full paint columns
    (`Fill`/`Corners`/`Opacity`/transform); `PinImage=false` means no texture pin — the overlay renders the
    rounded-rect/text from the snapshot, same retire path. A missing dest within timeout → `Expire` clean no-op.
17. **Theme swap mid-spring:** `MotionTokenTable` rebuilds; in-flight spring keeps its seeded constants (no
    retarget-by-token); only the next seed uses the new token. No discontinuity.

---

## 10. Cross-platform (macOS) boundary

| Concern | Windows | macOS (leaf swap) |
|---|---|---|
| Window backdrop | `IBackdropSource` → DWM `DWMWA_SYSTEMBACKDROP_TYPE` / DComp backdrop visual | `NSVisualEffectView` material; same `IBackdropSource` seam |
| Offscreen effects | `Effects.D2D1` (D2D1 blur/shadow + FXC noise) | `Effects.Metal` (`MPSImageGaussianBlur` + kernels) behind `IEffectRunner` |
| Reduced motion | `SPI_GETCLIENTAREAANIMATION` | `accessibilityDisplayShouldReduceMotion` |
| 3D lyrics fan | `IEffectRunner.Supports(Transform3D)`=true (D2D1 3D transform) | likely false → flat 2D degrade |
| Spring / retarget / content-size / shared-element / motion tokens | pure C# scalar ODE + column writes | **identical** — no platform code; the spring integrator, `SharedElementRegistry`, `ContentSizeAnimator`, `MotionTokenTable` are portable math/POD |
| Everything else | — | **unchanged**: `AnimEngine`, `DetachedAnimSlab`, `DrivenClock`, `BackdropBaker` policy, the `EffectAux` column, the FrameGraph schedule, all hook authoring — pure portable C# over the seams |

The portable surface (`FluentGpu.Animation` — now incl. the spring integrator, `SharedElementRegistry`,
`ContentSizeAnimator`, `MotionTokenTable` —, `FluentGpu.Media` backdrop policy, `FluentGpu.Scene`
`EffectAux`, `FluentGpu.Render` FrameGraph) recompiles unchanged. Only `Effects.D2D1` and `FluentGpu.Windows` Pal/
have Metal/AppKit counterparts. **The reduced-motion OS flag** (`SPI_GETCLIENTAREAANIMATION` /
`accessibilityDisplayShouldReduceMotion`) is the only platform touch in the animation path.

---

## 11. Worst case — 60fps animated UI + recolor + lyrics + (video coexisting)

Per `app-requirements` §6: video composites on the OS compositor thread (media-pipeline), independent of
our loop. This subsystem's per-frame cost on a busy now-playing screen:

- **Recolor:** 0 per-frame *except* the 220 ms cross-fade, which is **opacity-only over two pre-baked RTs**
  (re-bakes nothing). A genuine art change pays one downscaled 60-DIP blur off the frame loop (phase-13
  render-thread, byte-budgeted) → a one-frame cold hitch hidden by the flat-fill → cross-fade.
- **Lyrics:** the active line re-records one tiny glyph run/frame with per-instance color from the playback
  clock — within budget.
- **Connected/implicit/shared-element/scroll-fade:** all phase-7 column writes; transform tracks are
  TransformDirty (no re-record, batcher re-applies). Detached exit anims add 0–3 tiny renderables.
- **Springs:** scalar ODE per live spring track (typically <50 concurrent: gesture handoffs, pop-ins,
  shared-element flies); sub-µs even at hundreds. No re-record — a spring on a transform channel rides the
  TransformDirty fast path exactly like an eased transform.
- **`animateContentSize` / item-placement on a reorder:** one transform track per moved row, seeded once at the
  reorder frame from prev-frame `WorldBounds[]`; then pure phase-7 integration + the TransformDirty batcher
  re-apply. **No relayout** during the tween (layout ran once); seed budget bounds a mass shuffle.
- **Live Acrylic:** the blurred backdrop is **retained keyed by everything beneath it** (§2.3,
  `gpu-renderer.md` §13.1e) — so scrolling inside a stationary overlay reuses the blur, and any change beneath
  (including a paint-only one, which re-rasters a tile) refreshes it on that turn.

No relayout (content-size is transform-only), no video pixel work, no per-tick gradient/atlas re-bake. The only
render-thread GPU spend is the rate-limited backdrop blur and the at-rest acrylic snapshot.

---

## 12. Open questions / amendment requests

- `FA-1` — ratify `EffectAux` (cold `SlabAllocator` column + `EffectAuxRef:int` in `NodePaint`) +
  `EffectChainTable` in `Scene`, and `BackdropRef` side-table. Net-new contract additions (§4).
- `FA-2` — ratify `AnimTrack.DrivenClock` / `ClockKind`/`DrivenClockTable` in `FluentGpu.Animation` and the
  `ISceneBackend.WriteAnim` path (phase-7 column write without a reconcile). Named net-new in
  `app-requirements` §3.4.
- `FA-3` — confirm `DetachedAnim` lifetime: detach-on-unmount copies paint columns to a separate slab and
  pins the `ImageHandle`; retire on completion frees + gen-bumps + deferred-delete un-pins. This is the
  fold against the synchronous-on-unmount `RunCleanups` contract (`reconciler-hooks.md` §4.4).
- `FA-4` (NEW — the L7 fold) — ratify the second **`IntegrationMode` (Spring)** on `AnimTrack` (the carried
  `Position`/`Velocity` + `SpringParams`, the semi-implicit sub-stepped integrator), the `NodeHandle→TrackHead`
  retarget index + `AnimEngine.Retarget` (C¹ velocity-handoff; eased→spring conversion), the
  `SharedElementRegistry` (generalizes `ConnectedRegistry` to any tagged source/dest, full paint-column snapshot),
  the `ContentSizeAnimator` (phase-6.5 prev-frame-`WorldBounds[]` → transform delta tracks, never LayoutDirty),
  and the **`MotionTokenTable`/`MotionTokenId` motion-token family** riding theming's `Tok.*` machinery. All in
  `FluentGpu.Animation`; all phase-7 column writers; all pure portable C#. **AnimTrack grows 48B→64B** (still POD,
  one slab). Reference: scene-memory `WorldBounds`/`FrameCache` (§6.3), theming token table machinery.
- `OQ-1` (inherited, resolved) — live-Acrylic's source: first the persistent canvas RT (`gpu-renderer.md` `OQ-7`),
  superseded 2026-09 by the mini-composite of the retained tiles (§2.3).
- `OQ-2` (RESOLVED) — connected/shared-element source-rect **and** `animateContentSize`/item-placement prev-rect
  provenance: prev-frame `WorldBounds[]` (double-buffered `FrameCache`, `architecture-spec.md` §5.4 /
  scene-memory §6.3) is the source. It is a UI-owned double buffer fully published from the *previous* frame, so
  it is a stable read at the start of authoring (the "published at phase 5" the gap analysis names); both the
  source snapshot (phase 5) and the content-size delta seed (phase 6.5) read it. Confirmed: yes.
- `OQ-3` — backdrop bake budget vs image-upload budget share the same phase-13 render-thread byte budget;
  confirm the two-lane split (thumbs/large-art from media-pipeline + backdrop bakes) gives backdrop a
  bounded slice so a fling does not starve a now-playing bake. Default: a dedicated low-priority backdrop
  lane, rate-limited to ~1 bake/frame.

---

## 13. Changed vs the original synthesis

Amendments folded from `app-requirements-waveemusic.md` §3.4 and the cross-cutting hardenings, vs a naive
first-pass synthesis:

1. **Three backdrops are three mechanisms, never one.** Window Mica = PAL only (zero renderer pixels);
   editorial = persistent baked RT with its **own cap-2 LRU** (NOT the shared `LayerPool`, which it would
   starve); in-app Acrylic = explicit two-pass FrameGraph step (the naive "sample the live RT in-pass" has a
   read-after-write hazard).
2. **Editorial bake caches the blurred SOURCE separately, keyed `(uri,size)`**, from the final composited RT
   (keyed `(uri,size,recipe,theme)`) — so a **recolor reuses the blurred source** and only an **art change**
   pays the expensive 60-DIP blur. Bake is **downscaled ~0.5×** (blur is low-frequency).
3. **Recolor is opacity-only over two pre-baked endpoint RTs** — re-bakes nothing mid cross-fade (kills the
   per-tick atlas/gradient thrash the naive recolor implied).
4. **`BakeTicket` cancel/debounce + `TargetGen` drop-at-publish** — fixes the `fix-artist-nav-flicker` class
   of stale-result bug for backdrops, sharing the media-pipeline `TargetGen` sequence.
5. **`IEffectRunner` is the one offscreen seam; `Effects.D2D1` is an OPTIONAL trimmable leaf**, carrying the
   documented **straight-vs-premultiplied-alpha trap** (`EffectChainDesc.PremulInput`). Analytic erf shadows
   do NOT use it (only per-corner/arbitrary-path shadows fall back to it).
6. **Animation lifecycle is pinned against the synchronous-on-unmount hook contract** — the naive "free-run a
   Detached node" is wrong because `reconciler-hooks` §4.4 runs cleanups synchronously and recycles the slot.
   Fix: a dedicated **`DetachedAnim` slab** holds a stable renderable snapshot; the exit anim runs from a
   separate list; gen-bump + deferred-delete at completion.
7. **Connected animation pins the source `ImageHandle` for the animation's lifetime** (released on
   completion/cancel) — fixes the fast-track-change "overlay samples a dead slot" bug; superseding nav
   cancels the prior track + releases the pin.
8. **All transform/opacity/effect-aux writes are Transform/PaintDirty, NEVER LayoutDirty** — pop-in is a
   `Scale`, not a size change; effect sigma/exposure/wash are `EffectAux` (PaintDirty). The TransformDirty
   fast path means transform tracks do not re-record.
9. **`AnimTrack.DrivenClock`** decouples the timeline from the frame clock for **scroll-fade** (driven by
   `ScrollOffset`) and **playback-synced lyrics** (driven by `IPlaybackClock.PositionMs`, NOT frame ms — so
   lyrics stay synced across seek/pause/buffering).
10. **Per-syllable lyric color = per-INSTANCE glyph data at batch time**, NOT a `BrushHandle` re-bake (would
    break the clean-span invariant) and NOT a gradient-atlas lerp (needs the missing texture-upload path).
    The active line re-records its single glyph run every frame.
11. **`EffectAux` is a cold slab column** (hot/cold split, §4.4 pattern), referenced only by the handful of
    effect-animating nodes — not a per-node hot column.
12. **Reduced-motion via a boxless `Context<uint>` Epoch** (snaps non-exempt tracks to end, keeps opacity
    fades) — matching the theming subsystem's `ISystemColors.Epoch` pattern, not a fat-struct context.
13. **Execution is render-thread-confined** (every `ComPtr`, every `IEffectRunner` run, every bake RT, every
    deferred-delete) per `hardened-v1-plan.md` §2; the UI thread only writes POD. This makes the path safe-
    by-construction under the parallel seam, not audited — and is single-thread-correct first (UI thread
    produces+consumes, quarantine=0) per the build order.
14. **Live Acrylic's source** was BLOCKED on the canvas-RT (`OQ-7`) decision; it shipped on the canvas RT and is
    now (2026-09) a composite-time mini-composite of the retained tiles (§2.3, `gpu-renderer.md` §13.1e).
15. **Spring is a second INTEGRATION MODE on `AnimTrack`, not an `Easing` enum entry** — the carried
    `Velocity` field + semi-implicit sub-stepped integrator give it state; an easing is a stateless `f(u)`. This
    is the precondition for retarget.
16. **Retarget = C¹ velocity-handoff** — an interrupt mutates `To` and leaves `Position`/`Velocity` intact (no
    snap, no overshoot); eased tracks convert to spring (or re-seed) on interrupt. The headline correctness win
    over a duration-based model.
17. **`animateContentSize` / item-placement are TRANSFORM tweens seeded from prev-frame `WorldBounds[]`** read at
    phase 6.5 — layout runs ONCE (phase 6), the tween animates `LocalTransform` toward identity, so there is **no
    per-frame relayout cascade** (the bug a naive "animate the height" would cause). Compose semantics, never
    LayoutDirty.
18. **General shared-element generalizes connected animation** — any tagged source/dest, full paint-column
    snapshot (not only album-art image); connected is the image special case. Spring fly + retarget on rapid nav.
19. **Motion tokens (named durations/easings/springs) ride theming's token machinery** — `MotionTokenId`/
    `MotionTokenTable` via the `Tok.*` source-gen + per-theme `FrozenDictionary`; this doc owns the motion family
    + the per-token `ReducedMotionPolicy`. Motion is themeable, swappable, and reduced-motion-expressible as a
    theme variant, not hand-typed per call site. **No more "Tier-3/defer" framing for motion tokens — they are
    core.**

---

## Implemented from the gap analysis

This doc now folds the following `core-fundamentals-gap-analysis.md` rows into CORE (no defer / no v2 / no
out-of-scope for the assigned gaps):

| Gap row | What it asked | Folded into CORE here |
|---|---|---|
| **L7 (a) springs + velocity hand-off** | spring as a second integration *mode* on `AnimTrack` (velocity field + integrating Tick, *not* an Easing enum entry); retarget seeding velocity from instantaneous | §5.1 `IntegrationMode`/`SpringParams`/carried `Velocity`; §5 Tick spring branch (semi-implicit, sub-stepped); §5.7 `UseSpring`/`AnimEngine.Retarget` (C¹ handoff, eased→spring conversion) |
| **L7 (b) auto layout-change animation** | `animateContentSize`/`animateItemPlacement` seeded from double-buffered prev-frame `WorldBounds[]` (FrameCache, published phase 5) | §5.8 `ContentSizeAnimator`/`UseContentSizeAnimation`/`UseItemPlacementAnimation`; transform delta seeded at 6.5 from prev `WorldBounds[]`, never LayoutDirty; `OQ-2` resolved |
| **L7 (c) shared-element beyond connected** | general shared-element (not connected-only) | §5.6 `SharedElementRegistry`/`UseSharedElement` — any tagged source/dest, full paint-column snapshot; §5.4 connected anim is now the image special case |
| **L7 (d) motion tokens** (was "Tier 3") | named durations/easings/springs as theme tokens | §5.10 `MotionToken`/`MotionTokenId`/`MotionTokenTable` riding theming's `Tok.*` machinery; per-token `ReducedMotionPolicy`. **Promoted from Tier-3-defer to core.** |
| **L14-motion** (was "deferred; reserve seams") | general shared-element + motion tokens (the motion halves of L14) | designed into core as §5.6 + §5.10 above (the "reserve seams only" framing is removed for motion). |

Cross-cutting contracts referenced (not redesigned): **scene-memory.md §6.3** (`WorldTransform[]` derived,
`WorldBounds[]`/`SubtreeWorldBounds[]` double-buffered in `FrameCache`; `EffectAux`/`AnimTrack` slab placement),
**theming.md §3/§6** (`Tok.*` token machinery, `FrozenDictionary<TokenId,…>` per-theme table, `Epoch`→`DepKey`
pattern), **reconciler-hooks.md §4.4/§5** (synchronous-on-unmount `RunCleanups`, phase-6.5 layout-effect timing,
`WriteAnim` path), **architecture-spec.md §4.8/§5.4** (phase-7 animation, never-LayoutDirty, `WorldTransform`
top-down), **input-a11y.md** (`PointerFsm` inertia integrator that hands velocity into a spring on gesture
release). All assigned gaps are FULLY SPECIFIED + BUILDABLE in core; none deferred.
