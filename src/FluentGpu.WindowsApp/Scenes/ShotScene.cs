using FluentGpu.Controls;
using FluentGpu.Dsl;
using FluentGpu.Forms;
using FluentGpu.Foundation;
using FluentGpu.Render;
using FluentGpu.Hooks;
using FluentGpu.Scene;
using FluentGpu.Signals;

namespace FluentGpu;

/// <summary>
/// Deterministic single-scene host for <c>--screenshot</c> fidelity captures. Renders a chosen control/surface on a
/// known dark page so the engine's real D3D12 output can be diffed against a WinUI 3 reference (the screenshot loop
/// that replaces eyeball-guessing). Grows scene-by-scene as the 1:1 sweep proceeds.
/// </summary>
sealed class ShotScene : Component
{
    private readonly string _id;
    public ShotScene(string id) => _id = id;

    static readonly ColorF PageBg = ColorF.FromRgba(0x20, 0x20, 0x20);   // WinUI dark page background (#202020)

    public override Element Render() => _id switch
    {
        // Full-bleed: the whole gallery (regression check). WS7: "gallery"/"gallery:<key>"/"page:<key>" mount the
        // registry-driven GalleryShell (deep-linked); "page-content:<key>" renders the bare page on the standard dark
        // page (tight diffs). (The former "gallery-legacy" GalleryApp fallback is deleted in G8b — GalleryShell is the
        // sole shell.)
        "gallery" => Embed.Comp(() => new GalleryShell()),
        _ when _id.StartsWith("gallery:") => Embed.Comp(() => new GalleryShell { InitialPage = _id.Substring("gallery:".Length) }),
        _ when _id.StartsWith("page:") => Embed.Comp(() => new GalleryShell { InitialPage = _id.Substring("page:".Length) }),
        _ when _id.StartsWith("page-content:") => Embed.Comp(() => new OverlayHost
        {
            Child = new BoxEl
            {
                Grow = 1, Direction = 1, Fill = PageBg,
                Children = [FluentGpu.Generated.GalleryRegistry.Create(_id.Substring("page-content:".Length)) ?? new BoxEl()],
            },
        }),
        // The "Windows APIs" page's below-the-fold pillar cards (Shell / Power / Network), rendered directly so a
        // top-anchored screenshot can verify them without scrolling the full page (the device-height clamp hides them).
        "windowsapi-cards" => Embed.Comp(() => new OverlayHost
        {
            Child = new BoxEl
            {
                Grow = 1, Direction = 1, Fill = PageBg, Gap = 12f, Padding = new Edges4(28, 28, 28, 28),
                Children =
                [
                    Embed.Comp(() => new ShellCard()),
                    Embed.Comp(() => new PowerCard()),
                    Embed.Comp(() => new NetworkCard()),
                ],
            },
        }),
        // Tier-3 STENCIL PATH CLIP (gpu-renderer.md §6) — the needs-pixels proof for BoxEl.ClipPath. A 3x3 grid of
        // deliberately MIXED content (opaque plates, a gradient, a real bundled image, a glyph run) clipped to a heart
        // silhouette over the dark page. What to look for: the heart shape, the page background showing at the grid's
        // four corners, and a HARD (non-anti-aliased) edge — that last one is the CORRECT v1 appearance, not a defect
        // (the mask pre-pass discards below coverage 0.5; AA path clipping stays the S7.1 PushLayer route).
        // The opaque plates are the load-bearing cells: there is no stencil-tested clone of the no-blend opaque PSO, so
        // if the device ever forgets to force them onto the blended arm inside a scope they escape the heart as squares.
        "stencilclip" => CenterShot(StencilClipShot()),
        // The documented v1 COVERAGE HOLE, made visible: a drop shadow and an arc inside the same heart scope. Neither
        // pipeline has an EQUAL-tested clone, so both are clipped by the scope's SCISSOR only and spill past the
        // silhouette into the box's rectangle. That spill is EXPECTED here; `Diag "d3d12"/"stencilFallback"` counts it.
        "stencilclip-fallback" => CenterShot(StencilFallbackShot()),
        // SeriesEl (DrawOp.DrawSeries, gpu-renderer.md §3.1 / §5.3): three series over #161414 — a mirrored cyan wave
        // (Horizon), a baseline area with a 3-stop amplitude gradient (Aurora) and a white stroke ribbon (outlines).
        // Run: --screenshot series.png --shot series. v1 has NO AA fringe — soft gradient edges are the expected look.
        "series" => CenterShot(SeriesShot()),
        // PathEl.Morph (LessonMotionShots.cs): run with --offscreen --beat 10,30 --at ... to capture the glide mid-flight.
        "path-morph" => CenterShot(Embed.Comp(() => new PathMorphShot())),
        // PathEl.Space (LessonMotionShots.cs): the Mix lesson's take-apart; --offscreen --beat 10,130 --at ... mid-flight.
        "take-apart" => CenterShot(Embed.Comp(() => new TakeApartShot())),
        // Path-drop regression scene (LessonMotionShots.cs): 24 sibling wedges + opacity-0 Space planes beside a morph.
        "path-crowd" => CenterShot(Embed.Comp(() => new PathCrowdShot())),
        // Projected bar waveforms (LessonMotionShots.cs): six 150-bar paths with Space + Morph, re-tessellated every frame.
        "bars-apart" => CenterShot(Embed.Comp(() => new BarsApartShot())),
        // Edge-fade subsystem: alpha feather (+ optional blur) following the rounded corners (the curve).
        "edgefade" => new BoxEl
        {
            Grow = 1, Direction = 0, Fill = PageBg, Gap = 28f, Padding = new Edges4(48, 48, 48, 48), AlignItems = FlexAlign.Start,
            Children =
            [
                EfCard("Perimeter — follows the corners", EdgeFadeSpec.Perimeter(40f)),
                EfCard("Fade + blur", new EdgeFadeSpec(EdgeMask.All, 44f, 44f, 44f, 44f, FadeFalloff.Smoothstep, 1f, EdgeFadeMode.FadeAndBlur, 8f)),
                EfCard("Bottom only", new EdgeFadeSpec(EdgeMask.Bottom, 64f)),
            ],
        },
        // The d < 1 exactness case for the PURE-fade path (the composite's analytic feather): identical cards, but the page ground
        // is TRANSLUCENT, so the back buffer under every fade holds premultiplied pixels with alpha < 1 (what a Mica
        // window always composites through). The feather multiplies the premultiplied content in the composite, which is
        // exact for ANY backdrop alpha; a restore that re-blended a snapshot of the target would only match where the
        // backdrop is opaque, so this shot is the one that would visibly break it. Run it with --mica for the real Theme.WindowBackground = Transparent
        // path; the half-alpha ground below keeps d < 1 even in an opaque window.
        "edgefade-mica" => new BoxEl
        {
            Grow = 1, Direction = 0, Fill = ColorF.FromRgba(0x20, 0x20, 0x20, 0x80), Gap = 28f,
            Padding = new Edges4(48, 48, 48, 48), AlignItems = FlexAlign.Start,
            Children =
            [
                EfCard("Perimeter over d<1", EdgeFadeSpec.Perimeter(40f)),
                EfCard("Bottom only over d<1", new EdgeFadeSpec(EdgeMask.Bottom, 64f)),
                EfCard("Fade + blur (legacy path)", new EdgeFadeSpec(EdgeMask.All, 44f, 44f, 44f, 44f, FadeFalloff.Smoothstep, 1f, EdgeFadeMode.FadeAndBlur, 8f)),
            ],
        },
        // The REAL flyout through OverlayHost + the open animation (reproduces the live dropdown the user sees).
        "flyout" => Embed.Comp(() => new OverlayHost { Child = new BoxEl { Grow = 1, Fill = PageBg, Children = [Embed.Comp(() => new FlyoutLiveShot())] } }),
        "combobox-open" => OverlayShot(Embed.Comp(() => new ComboBoxOpenShot())),
        "combobox-editable-open" => OverlayShot(Embed.Comp(() => new ComboBoxEditableOpenShot())),
        "autosuggest-open" => OverlayShot(Embed.Comp(() => new AutoSuggestOpenShot())),
        "dropdown-open" => OverlayShot(Embed.Comp(() => new DropDownOpenShot())),
        "split-open" => OverlayShot(Embed.Comp(() => new SplitOpenShot())),
        "togglesplit-open" => OverlayShot(Embed.Comp(() => new ToggleSplitOpenShot())),
        "tooltip-open" => OverlayShot(Embed.Comp(() => new ToolTipOpenShot())),
        "teachingtip-open" => OverlayShot(Embed.Comp(() => new TeachingTipOpenShot())),
        "popup-open" => OverlayShot(Embed.Comp(() => new PopupOpenShot())),
        "flyout-open" => OverlayShot(Embed.Comp(() => new PlainFlyoutOpenShot())),
        "contentdialog-open" => OverlayShot(Embed.Comp(() => new ContentDialogOpenShot())),
        // Closing-sequence debug shots: run with --frames 45 to capture the real D3D path mid-close.
        "flyout-closing" => OverlayShot(Embed.Comp(() => new OverlayClosingShot(PopupChrome.Flyout))),
        "contentdialog-closing" => OverlayShot(Embed.Comp(() => new OverlayClosingShot(PopupChrome.Modal))),
        "teachingtip-closing" => OverlayShot(Embed.Comp(() => new OverlayClosingShot(PopupChrome.TeachingTip))),
        "atlas-stress" => CenterShot(Embed.Comp(() => new AtlasStressShot())),
        "text-snap" => new BoxEl { Grow = 1, Fill = PageBg, Children = [Embed.Comp(() => new TextSnapShot())] },
        "expander-open" => CenterShot(Embed.Comp(() => new ExpanderOpenShot())),
        "expander-reflow" => CenterShot(Embed.Comp(() => new ExpanderReflowShot())),
        "validation" => CenterShot(Embed.Comp(() => new ValidationShot())),
        "dropzone" => CenterShot(Embed.Comp(() => new DropZoneShot())),
        "pips" => CenterShot(Embed.Comp(() => new PipsPagerShot())),
        "selectorbar" => CenterShot(Embed.Comp(() => new SelectorBarShot())),
        "pivot" => CenterShot(Embed.Comp(() => new PivotShot())),
        "radiobuttons" => CenterShot(Embed.Comp(() => new RadioButtonsShot())),
        "menubar-open" => OverlayShot(Embed.Comp(() => new MenuBarOpenShot())),
        "tabview" => CenterShot(Embed.Comp(() => new TabViewShot())),
        "navigationview" => CenterShot(Embed.Comp(() => new NavigationViewShot())),
        "treeview" => CenterShot(Embed.Comp(() => new TreeViewShot())),
        "listview" => CenterShot(Embed.Comp(() => new ItemsViewListShot())),   // id kept stable; renders the List preset
        "itemsview" => CenterShot(Embed.Comp(() => new ItemsViewShot())),
        // Acrylic material proof (needs-pixels loop for the composite's acrylic backdrop pass): the flyout acrylic surface over
        // HIGH-CONTRAST saturated bars — the σ=30 DIP backdrop blur (AcrylicBrush.h:64 sc_blurRadius) must read as
        // soft color washes through the surface; over a flat page the blur would be invisible.
        "acrylic" => new BoxEl
        {
            Grow = 1, ZStack = true,
            Children =
            [
                new BoxEl
                {
                    Grow = 1, Direction = 0,   // saturated vertical bars fill the page behind the surface
                    Children =
                    [
                        new BoxEl { Grow = 1, Fill = ColorF.FromRgba(0xE8, 0x3C, 0x3C) },
                        new BoxEl { Grow = 1, Fill = ColorF.FromRgba(0xF5, 0xC5, 0x18) },
                        new BoxEl { Grow = 1, Fill = ColorF.FromRgba(0x18, 0xA0, 0x57) },
                        new BoxEl { Grow = 1, Fill = ColorF.FromRgba(0x2D, 0x7D, 0xF6) },
                        new BoxEl { Grow = 1, Fill = ColorF.FromRgba(0x8B, 0x3C, 0xC9) },
                        new BoxEl { Grow = 1, Fill = ColorF.FromRgba(0x20, 0x20, 0x20) },
                    ],
                },
                new BoxEl
                {
                    Grow = 1, AlignItems = FlexAlign.Center, Justify = FlexJustify.Center,
                    Children = [MenuPresenter()],
                },
            ],
        },
        _ => new BoxEl
        {
            Grow = 1,
            Fill = PageBg,
            AlignItems = FlexAlign.Center,
            Justify = FlexJustify.Center,
            Children = [Content(_id)],
        },
    };

    Element Content(string id) => id switch
    {
        // Sanity scene: a flat known-color rounded rect (proves the readback→PNG pipeline before trusting acrylic shots).
        "swatch" => new BoxEl { Width = 200, Height = 120, Corners = Radii.OverlayAll, Fill = ColorF.FromRgba(0x10, 0x7C, 0x10) },
        // Mimics a FOCUSED EditableText (accent 2px border + ~6% control fill) — must read as a hollow accent ring, NOT a filled blue box.
        "textfocus" => new BoxEl
        {
            Direction = 0, Width = 280, Height = 36, AlignItems = FlexAlign.Center, Padding = new Edges4(10, 0, 10, 0),
            Corners = Radii.ControlAll, Fill = Tok.FillControlDefault, BorderBrush = GradientSpec.Solid(Tok.AccentDefault), BorderWidth = 2f,
            Children = [new TextEl("saas") { Size = 14f, Color = Tok.TextPrimary }],
        },
        // Shadow diagnostics (no acrylic): does an opaque card cast the flyout shadow? a strong one?
        "shadowonly" => new BoxEl { Width = 160, Height = 200, Corners = Radii.OverlayAll, Fill = ColorF.FromRgba(0x2C, 0x2C, 0x2C), Shadow = Elevation.Flyout },
        "shadowstrong" => new BoxEl { Width = 160, Height = 200, Corners = Radii.OverlayAll, Fill = ColorF.FromRgba(0xFF, 0xFF, 0xFF), Shadow = new ShadowSpec(Blur: 40f, OffsetY: 12f, OffsetX: 0f, Color: ColorF.FromRgba(0, 0, 0, 0xC0)) },
        "ring" => ProgressRing.Determinate(0.7f, 160f),
        // Diagnostic: does composited BoxEl.Rotation work? A 30° red bar should render TILTED, not horizontal.
        "rottest" => new BoxEl { Width = 200, Height = 24, Corners = Radii.ControlAll, Fill = ColorF.FromRgba(0xE0, 0x30, 0x30), Rotation = 30f },
        "menu" => MenuPresenter(),
        // Corner-AA diagnostic: a translucent-fill + 1px solid-border rounded box (the unchecked-CheckBox case) blown up so
        // the corner smoothness is unmistakable. The 1px ring must follow a single smooth concentric arc, not a rough notch.
        "borderzoom" => new BoxEl
        {
            Direction = 0, Gap = 40f, AlignItems = FlexAlign.Center,
            Children =
            [
                // Faithful 8× magnification of the unchecked CheckBox box (20→160, radius 4→32, border 1→8).
                new BoxEl { Width = 160, Height = 160, Corners = CornerRadius4.All(32f), BorderWidth = 8f,
                    BorderColor = Tok.StrokeControlStrongDefault, Fill = Tok.FillControlAltSecondary },
                new BoxEl { Width = 160, Height = 160, Corners = CornerRadius4.All(32f), BorderWidth = 2f,
                    BorderColor = Tok.StrokeControlStrongDefault, Fill = Tok.FillControlAltSecondary },
            ],
        },
        // Control-parity shots: every interaction state on a card, diffed 1:1 against WinUI. The unchecked CheckBox /
        // unselected RadioButton must read as an OUTLINED box/ring (hairline strong-stroke + ~10% fill), never a solid
        // grey chip (the donut bug). The TextBox placeholder must be DIM and the caret would sit at x=0 (empty).
        "checkbox" => CardColumn(
            CheckBox.Create("Unchecked", UseSignal(CheckState.Unchecked)),
            CheckBox.Create("Checked", UseSignal(CheckState.Checked)),
            CheckBox.Create("Indeterminate", UseSignal(CheckState.Indeterminate))),
        "radiobutton" => CardColumn(
            RadioButton.Create("Option A", false),
            RadioButton.Create("Option B (selected)", true)),
        "toggle" => CardColumn(
            ToggleSwitch.Create(header: "Off"),
            ToggleSwitch.Create(UseSignal(true), header: "On")),
        "textbox" => CardColumn(
            TextBox.Create(options: new TextBox.TextBoxOptions { Placeholder = "Enter your name" }),
            TextBox.Create(options: new TextBox.TextBoxOptions { Placeholder = "you@example.com", Width = 280f, Header = "Email" })),
        _ => new TextEl($"unknown shot '{id}'") { Size = 16f, Color = Tok.TextPrimary },
    };

    // The WinUI-Gallery "example card" surface (a slightly elevated dark panel) the controls sit on — this is the exact
    // context where the unchecked-CheckBox grey-chip bug was visible, so shots reproduce it 1:1.
    static Element CardColumn(params Element[] rows) => new BoxEl
    {
        Direction = 1, Gap = 16f, Padding = new Edges4(24, 24, 24, 24),
        Fill = ColorF.FromRgba(0x2B, 0x2B, 0x2B), Corners = Radii.OverlayAll,
        Children = rows,
    };

    static Element CenterShot(Element child) => new BoxEl
    {
        Grow = 1,
        Fill = PageBg,
        AlignItems = FlexAlign.Center,
        Justify = FlexJustify.Center,
        Padding = new Edges4(48, 48, 48, 48),
        Children = [child],
    };

    // ── SeriesEl (DrawOp.DrawSeries) ─────────────────────────────────────────────────────────────────────────────────
    // Static samples (a plain SeriesSamples value, version 1): the shot proves the three shapes + the amplitude ramp on
    // the real D3D12 pipeline. 181 samples = 6 chunks, 65 = 3, so chunk seams are in frame.
    static readonly float[] s_wave = Wave(181), s_ribbon = Ribbon(65);
    static float[] Wave(int n) { var a = new float[n]; for (int i = 0; i < n; i++) a[i] = 0.15f + 0.8f * MathF.Abs(MathF.Sin(i * 0.19f)) * (0.6f + 0.4f * MathF.Sin(i * 0.031f)); return a; }
    static float[] Ribbon(int n) { var a = new float[n]; for (int i = 0; i < n; i++) a[i] = 0.5f + 0.35f * MathF.Sin(i * 0.21f) + 0.1f * MathF.Sin(i * 0.53f); return a; }
    static Element SeriesShot() => new BoxEl
    {
        Width = 720f, Height = 360f, Direction = 1, Gap = 12f, Fill = ColorF.FromRgba(0x16, 0x14, 0x14),
        Children =
        [
            new SeriesEl { Width = 720f, Height = 150f, Shape = SeriesShape.Mirrored, Samples = new SeriesSamples(s_wave, s_wave.Length, 1u), Color = ColorF.FromRgba(0x2f, 0xc6, 0xdd) },
            new SeriesEl { Width = 720f, Height = 150f, Shape = SeriesShape.Baseline, Samples = new SeriesSamples(s_ribbon, s_ribbon.Length, 1u),
                           Gradient = new GradientSpec(GradientShape.Linear, 0f, [new GradientStop(0f, ColorF.FromRgba(0x2f, 0x9a, 0x6d, 200)), new GradientStop(0.7f, ColorF.FromRgba(0xf0, 0xa9, 0x3b, 200)), new GradientStop(1f, ColorF.FromRgba(255, 255, 255))]) },
            new SeriesEl { Width = 720f, Height = 36f, Shape = SeriesShape.Stroke, Thickness = 3f, Samples = new SeriesSamples(s_ribbon, s_ribbon.Length, 1u), Color = ColorF.FromRgba(255, 255, 255) },
        ],
    };

    // ── Tier-3 stencil path clip (gpu-renderer.md §6) ────────────────────────────────────────────────────────────
    // The same 32-unit heart the headless PathSuite.StencilClipChecks gates use, so the pixels and the gates describe
    // ONE silhouette. Minted ONCE: a fresh PathContentEpoch would key a fresh PathRealizationCache entry every frame.
    const string HeartD = "M16 29 C7 21 2 15.5 2 10 A6.5 6.5 0 0 1 16 6.5 A6.5 6.5 0 0 1 30 10 C30 15.5 25 21 16 29 Z";
    static readonly PathData s_heart = PathDataParser.Parse(HeartD, PathContentEpoch.Mint(), FillRule.NonZero);
    const float HeartViewBox = 32f;
    const float ClipBox = 384f;   // 3 x 128 — the grid exactly fills the clipping box
    const float Cell = 128f;

    static BoxEl HeartClip(params Element[] children) => new()
    {
        Width = ClipBox, Height = ClipBox,
        ClipPath = s_heart, ClipPathRule = FillRule.NonZero,
        ClipPathViewBoxW = HeartViewBox, ClipPathViewBoxH = HeartViewBox,
        Children = children,
    };

    // Nine distinct cells, one per covered pipeline class: six opaque plates (the Rect blended arm, forced), a linear
    // gradient (Gradient), a bundled PNG (Image), and a glyph run (Glyph). Row 2 centre carries the image so the crop
    // lands in the widest part of the heart.
    static Element StencilClipShot()
    {
        ColorF[] tints =
        [
            ColorF.FromRgba(0xE8, 0x3A, 0x59), ColorF.FromRgba(0xF2, 0x8C, 0x28), ColorF.FromRgba(0xF7, 0xD3, 0x2C),
            ColorF.FromRgba(0x3C, 0xC8, 0x6E), ColorF.FromRgba(0x22, 0xA8, 0xD8), ColorF.FromRgba(0x6A, 0x5A, 0xE0),
            ColorF.FromRgba(0xC8, 0x46, 0xC8), ColorF.FromRgba(0x1E, 0x8E, 0x9E), ColorF.FromRgba(0xD8, 0x60, 0x2C),
        ];
        var rows = new Element[3];
        for (int r = 0; r < 3; r++)
        {
            var cells = new Element[3];
            for (int c = 0; c < 3; c++)
            {
                int i = r * 3 + c;
                cells[c] = i switch
                {
                    4 => new ImageEl { Width = Cell, Height = Cell, Source = Assets.ControlImage("ColorPicker.png"), Placeholder = tints[i] },
                    1 => new BoxEl { Width = Cell, Height = Cell, Gradient = GradientSpec.Vertical(tints[1], tints[6]) },
                    // A tessellated PathEl (the Path lane's own EQUAL-tested clone) that deliberately OVERFLOWS the
                    // silhouette on the right — a path draw inside a stencil scope must be masked like everything else.
                    5 => new BoxEl
                    {
                        Width = Cell, Height = Cell, Fill = tints[5], ZStack = true,
                        AlignItems = FlexAlign.Center, Justify = FlexJustify.Center,
                        Children =
                        [
                            new PathEl
                            {
                                Geometry = s_heart, Rule = FillRule.NonZero,
                                ViewBoxW = HeartViewBox, ViewBoxH = HeartViewBox,
                                Width = Cell, Height = Cell,
                                Fill = ColorF.FromRgba(0xFF, 0xFF, 0xFF, 0xF0),
                            },
                        ],
                    },
                    7 => new BoxEl
                    {
                        Width = Cell, Height = Cell, Fill = tints[7],
                        AlignItems = FlexAlign.Center, Justify = FlexJustify.Center,
                        Children = [new TextEl("CLIP") { Size = 26f, Weight = 700, Color = ColorF.FromRgba(0xFF, 0xFF, 0xFF) }],
                    },
                    _ => new BoxEl { Width = Cell, Height = Cell, Fill = tints[i] },
                };
            }
            rows[r] = new BoxEl { Direction = 0, Children = cells };
        }
        return HeartClip(new BoxEl { Direction = 1, Children = rows });
    }

    // The honest coverage hole: Shadow and Arc have no EQUAL-tested PSO clone, so inside the scope they are bounded by
    // the scissor (the clip's device AABB) and NOT by the heart. A white plate marks the heart for comparison.
    static Element StencilFallbackShot() => HeartClip(new BoxEl
    {
        ZStack = true, Width = ClipBox, Height = ClipBox,
        AlignItems = FlexAlign.Center, Justify = FlexJustify.Center,
        Children =
        [
            // The COVERED reference: a plain rect fill, correctly heart-shaped.
            new BoxEl { Width = ClipBox, Height = ClipBox, Fill = ColorF.FromRgba(0x2E, 0x2E, 0x36) },
            // The UNCOVERED classes. The shadow's yellow halo and the arc's ring both spill to the box's rectangle.
            new BoxEl
            {
                Width = 140f, Height = 140f, Corners = Radii.OverlayAll,
                Fill = ColorF.FromRgba(0x3C, 0xC8, 0x6E),
                Shadow = new ShadowSpec(Blur: 80f, OffsetY: 0f, OffsetX: 0f, Color: ColorF.FromRgba(0xFF, 0xD0, 0x20, 0xFF)),
            },
        ],
    });

    // Edge-fade demo card: a bright rounded card whose content alpha dissolves at its edges, following the rounded
    // corners (the curve) — over the dark page so the feather is unmistakable.
    static Element EfCard(string label, EdgeFadeSpec spec) => new BoxEl
    {
        Direction = 1, Width = 280, Height = 200, Grow = 0, Justify = FlexJustify.Center, AlignItems = FlexAlign.Center,
        Padding = new Edges4(20, 20, 20, 20),
        Fill = ColorF.FromRgba(0x4C, 0x8B, 0xF5), Corners = CornerRadius4.All(28f), EdgeFade = spec,
        Children = [ new TextEl(label) { Size = 15f, Weight = 600, Color = ColorF.FromRgba(0xFF, 0xFF, 0xFF) } ],
    };

    static Element OverlayShot(Element child) => Embed.Comp(() => new OverlayHost
    {
        Child = new BoxEl
        {
            Grow = 1,
            Fill = PageBg,
            Padding = new Edges4(48, 48, 48, 48),
            Children = [child],
        },
    });

    // The flyout presenter card as OverlayHost builds it (transparent fill + flyout acrylic + 1px stroke + corner 8),
    // rendered statically so the acrylic material can be diffed against WinUI without overlay/animation timing.
    static Element MenuPresenter()
    {
        var items = new[]
        {
            new MenuFlyoutItem("Open", Icons.Document),
            new MenuFlyoutItem("Save", Icons.Accept),
            new MenuFlyoutItem("Refresh", Icons.Refresh),
            MenuFlyoutItem.Separator,
            new MenuFlyoutItem("Rename", Icons.Tag),
            new MenuFlyoutItem("Delete", Icons.Cancel, false),
        };
        return new BoxEl
        {
            Direction = 1,
            Fill = ColorF.Transparent,
            Acrylic = Tok.AcrylicFlyout,
            BorderColor = Tok.StrokeFlyoutDefault,
            BorderWidth = 1f,
            Corners = Radii.OverlayAll,
            Shadow = Elevation.Flyout,
            Padding = new Edges4(0, 2, 0, 2),
            Children = [MenuFlyout.Create(items, () => { })],
        };
    }
}

/// <summary>A real DropDownButton that auto-opens its MenuFlyout through OverlayHost on mount — so a screenshot captures
/// the ACTUAL flyout path (overlay + acrylic + open animation), reproducing the live dropdown the user complained about.</summary>
sealed class FlyoutLiveShot : Component
{
    public override Element Render()
    {
        var svc = UseContext(Overlay.Service);
        var anchor = UseRef<NodeHandle>(default);
        var opened = UseRef<bool>(false);
        long tick = UseContext(FrameClock.Tick);   // re-run the open effect each frame until the anchor is realized

        UseLayoutEffect(() =>
        {
            if (opened.Value || anchor.Value.IsNull) return;
            opened.Value = true;
            var items = new[]
            {
                new MenuFlyoutItem("Send", Icons.Document),
                new MenuFlyoutItem("Reply", Icons.Accept),
                new MenuFlyoutItem("Reply All", Icons.More),
                MenuFlyoutItem.Separator,
                new MenuFlyoutItem("Delete", Icons.Cancel, false),
            };
            svc.Open(() => anchor.Value, () => MenuFlyout.Create(items, () => { }), FlyoutPlacement.BottomLeft);
        }, tick);

        return new BoxEl
        {
            Direction = 1,
            Padding = new Edges4(48, 48, 48, 48),
            Children =
            [
                new BoxEl
                {
                    Direction = 0, AlignSelf = FlexAlign.Start, AlignItems = FlexAlign.Center, Gap = 8f,
                    MinHeight = 32f, Padding = new Edges4(11, 5, 11, 6), Corners = Radii.ControlAll,
                    BorderWidth = 1f, BorderBrush = Tok.ControlElevationBorder, Fill = Tok.FillControlDefault,
                    OnRealized = h => anchor.Value = h,
                    Children =
                    [
                        new TextEl("Email") { Size = 14f, Color = Tok.TextPrimary },
                        new TextEl(Icons.ChevronDown) { Size = 10f, Color = Tok.TextSecondary, FontFamily = Tok.Definition.Fonts.Icon },
                    ],
                },
            ],
        };
    }
}

static class ShotCards
{
    public static Element Column(params Element[] rows) => new BoxEl
    {
        Direction = 1,
        Gap = 16f,
        Padding = new Edges4(24, 24, 24, 24),
        Fill = ColorF.FromRgba(0x2B, 0x2B, 0x2B),
        Corners = Radii.OverlayAll,
        Children = rows,
    };
}

sealed class ComboBoxOpenShot : Component
{
    static readonly string[] Colors =
    [
        "Blue",
        "Green",
        "Red",
        "Yellow",
    ];

    public override Element Render()
    {
        var selected = UseSignal(0);
        return new BoxEl
        {
            Direction = 1,
            Gap = 16f,
            Children =
            [
                new TextEl("A ComboBox") { Size = 20f, Bold = true, Color = Tok.TextPrimary },
                ComboBox.Create(Colors, selected, width: 298f, openOnMount: true),
            ],
        };
    }
}

sealed class ComboBoxEditableOpenShot : Component
{
    static readonly string[] Colors =
    [
        "Blue",
        "Green",
        "Red",
        "Yellow",
    ];

    public override Element Render()
    {
        var selected = UseSignal(1);
        var text = UseSignal("Green");
        return new BoxEl
        {
            Direction = 1,
            Gap = 16f,
            Children =
            [
                new TextEl("An editable ComboBox") { Size = 20f, Bold = true, Color = Tok.TextPrimary },
                ComboBox.Create(Colors, selected, editable: true, text: text, width: 298f, openOnMount: true),
            ],
        };
    }
}

sealed class AutoSuggestOpenShot : Component
{
    static readonly string[] Suggestions =
    [
        "Apple",
        "Apricot",
        "Banana",
        "Blueberry",
        "Cherry",
        "Grape",
        "Mango",
        "Orange",
        "Peach",
        "Pear",
    ];

    public override Element Render()
    {
        var text = UseSignal("sa");
        return new BoxEl
        {
            Direction = 1,
            Gap = 16f,
            Children =
            [
                new TextEl("An AutoSuggestBox") { Size = 20f, Bold = true, Color = Tok.TextPrimary },
                Embed.Comp(() => new AutoSuggestBox
                {
                    Suggestions = Suggestions,
                    Placeholder = "Search",
                    Width = 450f,
                    Text = text,
                    DebounceMs = 0f,
                }),
            ],
        };
    }
}

sealed class DropDownOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new DropDownButton
    {
        Label = "Options",
        Items = MenuItems(),
        OpenOnMount = true,
    });

    internal static IReadOnlyList<MenuFlyoutItem> MenuItems() =>
    [
        new MenuFlyoutItem("Open", Icons.Document),
        new MenuFlyoutItem("Save", Icons.Accept),
        new MenuFlyoutItem("Refresh", Icons.Refresh),
        MenuFlyoutItem.Separator,
        new MenuFlyoutItem("Delete", Icons.Cancel, false),
    ];
}

sealed class SplitOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new SplitButton
    {
        Label = "Paste",
        Glyph = Icons.Document,
        OnInvoke = () => { },
        Items =
        [
            new MenuFlyoutItem("Paste as text", Icons.Document),
            new MenuFlyoutItem("Paste special", Icons.Document),
        ],
        OpenOnMount = true,
    });
}

sealed class ToggleSplitOpenShot : Component
{
    public override Element Render()
    {
        var on = UseSignal(true);
        return Embed.Comp(() => new ToggleSplitButton
        {
            Label = "Toggle split",
            IsChecked = on,
            Items = DropDownOpenShot.MenuItems(),
            OpenOnMount = true,
        });
    }
}

sealed class ToolTipOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new ToolTip
    {
        Target = Button.Standard("Hover target", () => { }),
        Text = "Use this control to choose the active option.",
        OpenOnMount = true,
    });
}

sealed class TeachingTipOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new TeachingTip
    {
        TriggerLabel = "Show tip",
        Title = "Try filters",
        Subtitle = "Narrow results quickly",
        Body = "Use filters to reduce the list before opening a detail view.",
        IconGlyph = Icons.Search,
        ActionButtonContent = "Got it",
        CloseButtonContent = "Close",
        OpenOnMount = true,
    });
}

sealed class PopupOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new PopupDemo
    {
        TriggerLabel = "Show popup",
        Text = "This content is displayed in a popup above the page.",
        OpenOnMount = true,
    });
}

sealed class PlainFlyoutOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new FlyoutButton
    {
        Label = "Open flyout",
        OpenOnMount = true,
        Content = () => new BoxEl
        {
            Direction = 1,
            Gap = 12f,
            Children =
            [
                new TextEl("All items will be removed.") { Size = 14f, Bold = true, Color = Tok.TextPrimary },
                Button.Accent("Yes, delete", () => { }),
            ],
        },
    });
}

sealed class ContentDialogOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new ContentDialog
    {
        TriggerLabel = "Show dialog",
        Title = "Save your work?",
        Message = "Lorem ipsum dolor sit amet, adipisicing elit.",
        PrimaryText = "Save",
        SecondaryText = "Don't Save",
        CloseText = "Cancel",
        DefaultButton = ContentDialog.DefaultBtn.Primary,
        OpenOnMount = true,
    });
}

/// <summary>
/// Deterministic close-animation shot. The overlay opens after the anchor realizes, settles, then closes at a fixed
/// frame-clock tick. Capture with <c>--frames 45</c> to inspect a mid-close frame on the real D3D path.
/// </summary>
sealed class OverlayClosingShot : Component
{
    private readonly PopupChrome _chrome;

    public OverlayClosingShot(PopupChrome chrome) => _chrome = chrome;

    public override Element Render()
    {
        var svc = UseContext(Overlay.Service);
        var anchor = UseRef<NodeHandle>(default);
        var handle = UseRef<OverlayHandle?>(null);
        long tick = UseContext(FrameClock.Tick);

        UseLayoutEffect(() =>
        {
            if (anchor.Value.IsNull) return;
            if (handle.Value is null)
            {
                var opts = new PopupOptions(
                    FocusTrap: _chrome == PopupChrome.Modal,
                    DismissBehavior: _chrome == PopupChrome.Modal ? DismissBehavior.Modal : DismissBehavior.LightDismiss,
                    Chrome: _chrome);
                handle.Value = svc.Open(() => anchor.Value, Body, FlyoutPlacement.BottomLeft, opts);
            }
            else if (tick >= 42 && handle.Value.IsOpen)
            {
                handle.Value.Close();
            }
        }, tick);

        return new BoxEl
        {
            Direction = 1,
            Gap = 16f,
            Children =
            [
                new TextEl(_chrome == PopupChrome.Modal ? "ContentDialog closing" : _chrome == PopupChrome.TeachingTip ? "TeachingTip closing" : "Flyout closing")
                {
                    Size = 20f, Bold = true, Color = Tok.TextPrimary,
                },
                Button.Accent("Anchor", () => { }) with { OnRealized = h => anchor.Value = h },
            ],
        };
    }

    Element Body()
    {
        if (_chrome == PopupChrome.Modal)
        {
            return new BoxEl
            {
                Direction = 1,
                Width = 480f,
                Corners = Radii.OverlayAll,
                Fill = Tok.FillSolidBase,
                BorderColor = Tok.StrokeSurfaceDefault,
                BorderWidth = 1f,
                Shadow = Elevation.Dialog,
                ClipToBounds = true,
                Children =
                [
                    new BoxEl
                    {
                        Direction = 1,
                        Padding = Edges4.All(24f),
                        Gap = 12f,
                        Fill = Tok.FillCardDefault,
                        Children =
                        [
                            new TextEl("Save your work?") { Size = 20f, Bold = true, Color = Tok.TextPrimary },
                            new TextEl("Lorem ipsum dolor sit amet, adipisicing elit.") { Size = 14f, Color = Tok.TextPrimary },
                        ],
                    },
                    new BoxEl { Height = 1f, Fill = Tok.StrokeCardDefault },
                    new BoxEl
                    {
                        Direction = 0,
                        Gap = 8f,
                        Padding = Edges4.All(24f),
                        Fill = Tok.FillSolidBase,
                        Children =
                        [
                            Button.Accent("Save", () => { }) with { MinWidth = 130f, MaxWidth = 202f, Height = 32f },
                            Button.Standard("Don't Save", () => { }) with { MinWidth = 130f, MaxWidth = 202f, Height = 32f },
                            Button.Standard("Cancel", () => { }) with { MinWidth = 130f, MaxWidth = 202f, Height = 32f },
                        ],
                    },
                ],
            };
        }

        return new BoxEl
        {
            Direction = 1,
            Width = _chrome == PopupChrome.TeachingTip ? 320f : 260f,
            Gap = 8f,
            Padding = Edges4.All(16f),
            Corners = Radii.OverlayAll,
            Fill = Tok.FillCardDefault,
            BorderColor = Tok.StrokeSurfaceDefault,
            BorderWidth = 1f,
            Shadow = _chrome == PopupChrome.TeachingTip ? Elevation.Dialog : null,
            Children =
            [
                new TextEl(_chrome == PopupChrome.TeachingTip ? "This is the title" : "All items will be removed.")
                {
                    Size = 16f, Bold = true, Color = Tok.TextPrimary,
                },
                new TextEl(_chrome == PopupChrome.TeachingTip ? "And this is the subtitle" : "Do you want to continue?")
                {
                    Size = 14f, Color = Tok.TextPrimary,
                },
            ],
        };
    }
}

sealed class ExpanderOpenShot : Component
{
    public override Element Render() => new BoxEl
    {
        Width = 420f,
        Children =
        [
            Expander.Create("Advanced options",
                new BoxEl
                {
                    Direction = 1,
                    Gap = 8f,
                    Children =
                    [
                        new TextEl("Hidden content, revealed when the Expander is expanded.") { Size = 14f, Color = Tok.TextPrimary, Wrap = TextWrap.Wrap },
                        Button.Standard("An action", () => { }),
                    ],
                },
                initiallyExpanded: true),
        ],
    };
}

// REPRO: a NARROW expander (body wraps to 2 lines) driven through collapse -> re-expand, so a --frames 70 screenshot
// captures the settled post-reflow state. Mirrors the user's gallery case (width-constrained wrapping body + the toggle).
sealed class ExpanderReflowShot : Component
{
    public override Element Render()
    {
        var tick = UseContext(FrameClock.Tick);   // subscribe -> re-render every frame so the toggle schedule advances
        var open = UseSignal(true);               // start expanded
        var frame = UseRef(0);
        UseEffect(() =>
        {
            frame.Value++;
            if (frame.Value == 4) open.Value = false;        // collapse
            else if (frame.Value == 28) open.Value = true;   // re-expand after the 167ms collapse settles
        }, tick);
        return new BoxEl
        {
            Direction = 1,
            Width = 440f,   // gallery-like content width: the body wraps boundary-proximate (2 lines)
            Children =
            [
                ExampleCard.Build("A simple Expander",
                    Embed.Comp(() => new Expander
                    {
                        Header = "This text is collapsible",
                        Content = new BoxEl
                        {
                            Direction = 1,
                            Gap = 8f,
                            Children =
                            [
                                new TextEl("Hidden content, revealed when the Expander is expanded.") { Size = 14f, Color = Tok.TextPrimary, Wrap = TextWrap.Wrap },
                                Button.Standard("An action", () => { }),
                            ],
                        },
                        IsExpanded = open,
                    }),
                    code: "Expander.Create(\"This text is collapsible\", VStack(8, Body(text), Button), initiallyExpanded: true)"),
            ],
        };
    }
}

// form-validation.md — the invalid state rendered statically: three deliberately-wrong fields whose errors are revealed
// on mount (form.Validate()) so the screenshot shows the red border + message row + touched-gating result.
sealed class ValidationShot : Component
{
    static readonly System.Text.RegularExpressions.Regex EmailRx = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$");
    readonly Signal<string> _email = new("not-an-email");
    readonly Signal<string> _pwd = new("12345");
    readonly Signal<string> _confirm = new("99999");

    public override Element Render()
    {
        UseEffect(() =>
        {
            FluentGpu.Localization.Localization.DefaultCulture = "en-US";
            FluentGpu.Localization.Localization.LoadFolder(System.IO.Path.Combine(System.AppContext.BaseDirectory, "assets", "loc"));
            if (string.IsNullOrEmpty(FluentGpu.Localization.Localization.CurrentCulture))
                FluentGpu.Localization.Localization.SetCulture("en-US");
        }, LocOnce);

        var form = UseForm();
        var email = UseField(_email, Rules.Required("validation.required"), Rules.Matches(EmailRx, "validation.email"));
        var pwd = UseField(_pwd, Rules.MinLength(8, "validation.minlen"));
        var confirm = UseField(_confirm, new FieldOptions<string> { Timing = ValidationTiming.OnChange },
                               Rules.Equals(_pwd, "validation.match"));

        // Reveal the (deliberately invalid) fields on mount so the static capture shows the error styling.
        UseEffect(() => form.Validate(), RevealOnce);

        return ShotCards.Column(
            TextBox.Create(_email, options: new TextBox.TextBoxOptions { Header = "Email", Width = 340f, Field = email }),
            TextBox.Create(_pwd, options: new TextBox.TextBoxOptions { Header = "Password", Width = 340f, Field = pwd }),
            TextBox.Create(_confirm, options: new TextBox.TextBoxOptions { Header = "Confirm password", Width = 340f, Field = confirm }));
    }

    static readonly DepKey LocOnce = "val-shot-loc";
    static readonly FluentGpu.Hooks.DepKey RevealOnce = FluentGpu.Hooks.DepKey.Empty;
}

// The DropZone hover overlay (seeded visible) — verifies the opaque accent panel + inset dashed ring + icon/title/
// subtitle, on the dark page, without needing a live drag.
sealed class DropZoneShot : Component
{
    public override Element Render() => Embed.Comp(() => new DropZone
    {
        Accept = ["os.files"],
        OnDrop = _ => { },
        InitiallyOver = true,
        Content = new BoxEl
        {
            Direction = 1, Gap = 8f, Width = 460f, Height = 200f,
            AlignItems = FlexAlign.Center, Justify = FlexJustify.Center,
            Padding = Edges4.All(16), Corners = Radii.ControlAll, Fill = Tok.FillSolidBase,
            Children =
            [
                new TextEl(Icons.Download) { Size = 30f, FontFamily = Tok.Definition.Fonts.Icon, Color = Tok.TextTertiary },
                new TextEl("Drop files / folders here") { Size = 14f, Weight = 600, Color = Tok.TextPrimary },
                new TextEl("0 item(s)") { Size = 12f, Color = Tok.TextSecondary },
            ],
        },
    });
}

sealed class PipsPagerShot : Component
{
    public override Element Render()
    {
        var sel = UseSignal(2);
        return ShotCards.Column(PipsPager.Create(7, sel));
    }
}

sealed class SelectorBarShot : Component
{
    static readonly string[] Items = ["Recent", "Favorites", "Shared"];

    public override Element Render()
    {
        var sel = UseSignal(1);
        return ShotCards.Column(SelectorBar.Create(Items, sel));
    }
}

sealed class PivotShot : Component
{
    static readonly string[] Headers = ["Photos", "Albums", "People"];

    public override Element Render() => new BoxEl
    {
        Width = 520f,
        Height = 220f,
        Corners = Radii.OverlayAll,
        BorderColor = Tok.StrokeCardDefault,
        BorderWidth = 1f,
        ClipToBounds = true,
        Children = [Pivot.Create(Headers)],
    };
}

sealed class RadioButtonsShot : Component
{
    static readonly string[] Options = ["Small", "Medium", "Large"];

    public override Element Render()
    {
        var sel = UseSignal(1);
        return ShotCards.Column(RadioButton.Group(Options, sel));
    }
}

sealed class MenuBarOpenShot : Component
{
    public override Element Render() => Embed.Comp(() => new MenuBar
    {
        OpenIndexOnMount = 0,
        Menus =
        [
            new MenuBarItem("File",
            [
                new MenuFlyoutItem("New", Icons.Document),
                new MenuFlyoutItem("Open", Icons.Folder),
                MenuFlyoutItem.Separator,
                new MenuFlyoutItem("Exit", Icons.Cancel),
            ]),
            new MenuBarItem("Edit",
            [
                new MenuFlyoutItem("Cut"),
                new MenuFlyoutItem("Copy"),
                new MenuFlyoutItem("Paste"),
            ]),
            new MenuBarItem("View",
            [
                new MenuFlyoutItem("Zoom in"),
                new MenuFlyoutItem("Zoom out"),
            ]),
        ],
    });
}

sealed class TabViewShot : Component
{
    static readonly string[] Tabs = ["Home", "Documents", "Settings"];

    public override Element Render() => new BoxEl
    {
        Width = 560f,
        Height = 240f,
        Corners = Radii.OverlayAll,
        BorderColor = Tok.StrokeCardDefault,
        BorderWidth = 1f,
        ClipToBounds = true,
        Children = [TabView.Create(Tabs)],
    };
}

sealed class NavigationViewShot : Component
{
    public override Element Render() => new BoxEl
    {
        Width = 760f,
        Height = 420f,
        Corners = Radii.OverlayAll,
        BorderColor = Tok.StrokeCardDefault,
        BorderWidth = 1f,
        ClipToBounds = true,
        Children =
        [
            Embed.Comp(() => new NavigationView
            {
                Initial = "home",
                Header = "Library",
                Items =
                [
                    new NavItem("home", Icons.Home, "Home"),
                    new NavItem("files", Icons.Folder, "Files")
                    {
                        InitiallyExpanded = true,
                        Children =
                        [
                            new NavItem("recent", Icons.Clock, "Recent"),
                            new NavItem("shared", Icons.Share, "Shared"),
                        ],
                    },
                    new NavItem("settings", Icons.Settings, "Settings"),
                ],
                Content = key => new BoxEl
                {
                    Padding = Edges4.All(24f),
                    Children = [new TextEl("Content: " + key) { Size = 18f, Color = Tok.TextPrimary }],
                },
            }),
        ],
    };
}

sealed class TreeViewShot : Component
{
    static readonly TreeNode[] Roots =
    [
        new("Documents", new TreeNode("Invoices"), new TreeNode("Reports")),
        new("Pictures", new TreeNode("Screenshots"), new TreeNode("Wallpapers")),
        new("Music"),
    ];

    public override Element Render() => new BoxEl
    {
        Width = 320f,
        Corners = Radii.OverlayAll,
        BorderColor = Tok.StrokeCardDefault,
        BorderWidth = 1f,
        Padding = new Edges4(0, 6, 0, 6),
        Children = [TreeView.Create(Roots)],
    };
}

// D1 — the exact gallery ItemsView List-preset card (Width=280, 8 natural rows, accent pill on row 0): Width=280
// with NO height anywhere above the list. Must render 8 natural-sized rows (8 × 44) with the accent selection pill
// on row 0 — this card rendered as an empty panel before the D1 fix.
sealed class ItemsViewListShot : Component
{
    static readonly string[] Items = ["Cappuccino", "Latte", "Espresso", "Macchiato", "Americano", "Mocha", "Flat White", "Cortado"];
    public override Element Render()
    {
        var selected = UseSignal(0);
        return new BoxEl
        {
            Width = 280f,
            Corners = Radii.OverlayAll,
            BorderColor = Tok.StrokeCardDefault,
            BorderWidth = 1f,
            Padding = new Edges4(0, 4, 0, 4),
            Children = [ItemsView.List(Items, selected)],
        };
    }
}

// Glyph vertical pixel-snap proof: 12 copies of the SAME 14px label, each pushed down by an extra 0.1 DIP of top
// padding, so the run's device baseline phase sweeps a bit more than one device pixel down the column. With the
// glyph-run Y snap, all 12 rows rasterize byte-identical (modulo a whole-pixel shift); without it, the fractional
// rows blit an integer-baseline atlas bitmap at a fractional device Y through the LINEAR sampler and the bottom
// coverage row fades — the intermittent "text shaved at the bottom" report. Verified numerically off the PNG.
sealed class TextSnapShot : Component
{
    public override Element Render()
    {
        var rows = new List<Element>(12);
        for (int i = 0; i < 12; i++)
            rows.Add(new BoxEl
            {
                Height = 30f,
                Padding = new Edges4(0f, i * 0.1f, 0f, 0f),
                Children = [new TextEl("Source code") { Size = 14f, Color = ColorF.FromRgba(0xFF, 0xFF, 0xFF) }],
            });
        return new BoxEl { Grow = 1, Direction = 1, Padding = Edges4.All(20f), Children = [.. rows] };
    }
}

// Glyph-atlas overflow proof (run with --frames 14): the first frames rasterize ~1,200 distinct Segoe Fluent glyphs
// at THREE sizes (≈6.2 M px² of coverage vs the 4.19 M px² atlas — guaranteed overflow → generational reset), then
// the storm unmounts and only a sentinel line remains. A correct reset re-shapes the sentinel from the fresh
// generation → the screenshot shows crisp readable text. The pre-fix behavior cached overflowed glyphs at the atlas
// origin, so the sentinel (and every later glyph) rendered as corrupt fragments.
sealed class AtlasStressShot : Component
{
    public override Element Render()
    {
        var tick = UseContext(FrameClock.Tick);
        bool storm = tick < 6;

        var kids = new List<Element>
        {
            new TextEl("Atlas generation reset OK — the quick brown fox 0123456789") { Size = 16f, Color = ColorF.FromRgba(0xFF, 0xFF, 0xFF) },
            new TextEl("       ") { Size = 20f, Color = ColorF.FromRgba(0x4C, 0xC2, 0xFF), FontFamily = Tok.Definition.Fonts.Icon },
        };

        if (storm)
        {
            // A FRESH glyph set per frame: the cache key includes the quantized size, so size = 20 + tick rasterizes
            // 1,200 new entries each storm frame (~1 M px² of coverage per frame → guaranteed overflow by frame ~5).
            // All rows sit inside the viewport — record-time culling must not skip the shaping.
            const int Count = 1200, PerRow = 60;
            float size = 20f + tick;
            for (int row = 0; row < Count / PerRow; row++)
            {
                var sb = new System.Text.StringBuilder(PerRow);
                for (int i = 0; i < PerRow; i++) sb.Append((char)(0xE700 + row * PerRow + i));
                kids.Add(new TextEl(sb.ToString()) { Size = size, Color = ColorF.FromRgba(0x80, 0x80, 0x80), FontFamily = Tok.Definition.Fonts.Icon });
            }
        }

        return new BoxEl { Direction = 1, Gap = 2f, Width = 1320f, Children = kids.ToArray() };
    }
}

// D1 — the gallery ItemsView shape (MiscPages.cs): the legacy 4-column tile grid in an auto-height host; the view
// must size to its grid's ContentExtent (2 rows × 80 + 8 gap = 168) — was an empty panel before the D1 fix.
sealed class ItemsViewShot : Component
{
    static readonly string[] Items = ["Photo 1", "Photo 2", "Photo 3", "Photo 4", "Photo 5", "Photo 6", "Photo 7", "Photo 8"];
    public override Element Render() => new BoxEl
    {
        Width = 420f,
        Children = [ItemsView.Create(Items, columns: 4)],
    };
}
