namespace FluentGpu.Foundation;

/// <summary>
/// A drop shadow / elevation descriptor (CSS box-shadow shape). Lives in Foundation so Scene/Render/Reconciler can
/// read it without referencing Dsl. Carried by an elevated node; the recorder emits a <c>DrawShadow</c> beneath the fill.
/// </summary>
public readonly record struct ShadowSpec(float Blur, float OffsetY, float OffsetX, ColorF Color, float Spread = 0f)
{
    public bool IsNone => Color.A <= 0f || (Blur <= 0f && Spread <= 0f && OffsetX == 0f && OffsetY == 0f);
}

/// <summary>
/// A circular-arc stroke (WinUI ProgressRing — a trimmed, round-capped ring). The arc is centred in the node's box with
/// radius (min(W,H)-Thickness)/2, a <see cref="Thickness"/>-wide stroke, swept from <see cref="StartDeg"/> for
/// <see cref="SweepDeg"/> degrees (0° = 12 o'clock, clockwise). The recorder emits a <c>DrawArc</c>; the GPU draws the SDF
/// arc with round caps. A full ring is SweepDeg = 360.
/// </summary>
public readonly record struct ArcSpec(ColorF Color, float Thickness, float StartDeg, float SweepDeg, bool RoundCaps = true)
{
    public bool IsNone => Color.A <= 0f || Thickness <= 0f || SweepDeg <= 0f;
}

/// <summary>
/// A retained stroked polyline with normalized trim controls. Points are local DIP coordinates inside the node's box;
/// trim values are path-distance fractions (0..1), so animation can reveal the stroke in draw order.
/// </summary>
public readonly record struct PolylineStrokeSpec(
    Point2 P0, Point2 P1, Point2 P2, Point2 P3, int PointCount,
    ColorF Color, float Thickness, float TrimStart = 0f, float TrimEnd = 1f, bool RoundCaps = true)
{
    public bool IsNone => Color.A <= 0f || Thickness <= 0f || PointCount < 2 || TrimEnd <= TrimStart;
}

/// <summary>
/// A retained tessellated vector path (gpu-renderer.md §5): its own fill (<see cref="Fill"/>/<see cref="Rule"/>) and/or
/// stroke (<see cref="StrokeColor"/>/<see cref="Stroke"/>) over an authored <see cref="Geometry"/>. Carried by
/// <c>PathEl</c> (a leaf, not a decoration — see that type's doc for why an arc/polyline stay <c>BoxEl</c> decorations
/// while a path does not).
/// <para><see cref="TrimStart"/>/<see cref="TrimEnd"/> are the AUTHORED stroke-trim fractions (0..1); the recorder's
/// NaN-sentinel fallback (the same two generic channels <c>DrawArc</c>/<c>DrawPolylineStroke</c> already consume —
/// <c>AnimChannel.StrokeTrimStart/End</c>) overrides them per frame WITHOUT reaching the realization cache key, so a
/// draw-on animation never re-tessellates. <see cref="TrimMode"/> mirrors <c>PathTrimSpace</c> (Render/PathTessellator.cs; 0 = PerContour,
/// 1 = WholePath) — carried as a raw byte here so Foundation does not need to reference Render's enum.</para>
/// <para><see cref="ViewBoxW"/>/<see cref="ViewBoxH"/> == 0 (the default) means <see cref="Geometry"/> is already
/// node-local DIP. Non-zero makes the recorder bake a uniform-fit (min-axis) scale into the node's world transform at
/// record time, so one authored path (e.g. a 24x24-unit icon) renders correctly at any box size — one authored
/// geometry, many box sizes, without re-authoring points per size.</para>
/// <para><see cref="Morph"/>/<see cref="MorphT"/>: an in-flight <c>PathEl.Morph</c>. <see cref="Geometry"/> is always the
/// TARGET (hit-testing and layout read it); the recorder draws <see cref="Morph"/>'s pose at the presented progress
/// <see cref="MorphT"/> (the <c>AnimChannel.PathMorph</c> side table) until it lands at exactly 1, which drops the state.</para>
/// <para><see cref="Space"/>/<see cref="SpaceFrom"/>/<see cref="SpaceT"/>/<see cref="Projector"/>: a <c>PathEl.Space</c>. The
/// presented space is <c>Space3D.Lerp(SpaceFrom, Space, SpaceT)</c> (null = identity; <c>AnimChannel.PathSpace</c> moves
/// SpaceT); while it is not the identity the recorder draws the geometry projected through it, via the
/// <see cref="Projector"/> scratch.</para>
/// </summary>
public readonly record struct PathSpec(
    PathData? Geometry, ColorF Fill, FillRule Rule, ColorF StrokeColor, StrokeStyle Stroke,
    float TrimStart = 0f, float TrimEnd = 1f, byte TrimMode = 0,
    float ViewBoxW = 0f, float ViewBoxH = 0f, bool HitTestGeometry = false,
    PathMorphState? Morph = null, float MorphT = 1f,
    Space3D? Space = null, Space3D? SpaceFrom = null, float SpaceT = 1f, PathProjectState? Projector = null)
{
    /// <summary>The space the path is drawn through this frame (the identity when it has none).</summary>
    public Space3D PresentedSpace
        => SpaceT == 1f || SpaceFrom is null ? Space ?? new Space3D() : Space3D.Lerp(SpaceFrom.Value, Space ?? new Space3D(), SpaceT);

    public bool IsNone
    {
        get
        {
            var g = Geometry;   // local narrowing — a property access (not a local/parameter) isn't reliably
                                 // null-narrowed by the nullable analyzer across `||` the way a local is.
            return g is null || g.VerbCount == 0 || (Fill.A <= 0f && (StrokeColor.A <= 0f || Stroke.IsNone));
        }
    }
}

/// <summary>How a <c>SeriesEl</c> turns its samples into geometry (gpu-renderer.md §3.1 <c>DrawSeriesCmd</c>).</summary>
public enum SeriesShape : byte
{
    /// <summary>An area from the baseline up to each sample (bars-as-one-ribbon; Aurora).</summary>
    Baseline = 0,
    /// <summary>An area ± each sample about the baseline (a waveform; Horizon).</summary>
    Mirrored = 1,
    /// <summary>A constant-width ribbon through the sample polyline (outlines, Charts/Waveform later).</summary>
    Stroke = 2,
    /// <summary>A closed loop about the box centre: sample <c>i</c> of N sits at angle <c>2π·i/(N−1)</c> (0 = →, clockwise in
    /// screen space) and radius <c>sample · Amplitude · min(W, H)/2</c>, with samples and Amplitude clamped to 0..1 so the loop
    /// stays in its box (a 1.4:1 ellipse is a square series under a ScaleX); sample 0 and sample N−1 should match to close it.
    /// <c>Thickness</c> &gt; 0 draws a ribbon along the loop; ≤ 0 fills from the centre.</summary>
    Polar = 3,
}

/// <summary>What a <c>SeriesEl</c> gradient runs along: <see cref="Amplitude"/> (the baseline → a sample of 1.0, the v1
/// behaviour) or <see cref="Along"/> (the first sample → the last, e.g. a colour sweep across an oscilloscope line).</summary>
public enum SeriesGradientAxis : byte { Amplitude = 0, Along = 1 }

/// <summary>How a primitive's colour combines with what is already in its target (visualizer F4). <see cref="Additive"/>
/// adds light (colour ONE/ONE, alpha untouched): inside a transparent-cleared tile the tile then composites Over the page
/// as page + glow, so additive needs no layer. Inherited by a <c>BoxEl</c> subtree.</summary>
public enum PaintBlend : byte { SrcOver = 0, Additive = 1 }

/// <summary>How a repaint-boundary slice composites onto the back buffer (visualizer F4). <see cref="Screen"/> needs the
/// destination colour, so it exists only at composite time: <c>1 − (1 − s)(1 − d)</c>.</summary>
public enum LayerBlend : byte { SrcOver = 0, Screen = 1 }

/// <summary>A FEEDBACK boundary (visualizer F6, MilkDrop/G-Force trails): every advance draws the previous frame of this
/// boundary into itself through the bound warp, keeps <c>1 − Decay</c> of it (lerped toward <see cref="FadeTo"/>), then
/// paints this frame's content on top with <see cref="Fresh"/>. <see cref="Decay"/> is per ADVANCE (the app scales it by
/// dt / 16.7 ms so a trail looks the same at 60 and 144 Hz). <see cref="RasterScale"/> is the surface scale (0.5 default:
/// a quarter of the pixels, MilkDrop-authentic softness). The trail lives in a retained surface: memory pressure or a
/// device loss restarts it, never breaks it.</summary>
public readonly record struct FeedbackSpec(float Decay, float RasterScale = 0.5f, ColorF FadeTo = default, PaintBlend Fresh = PaintBlend.SrcOver)
{
    public bool IsNone => !(Decay > 0f);
    /// <summary>Advances a stopped trail keeps running until it is below one 8-bit step: ⌈ln(1/255) / ln(1 − Decay)⌉, capped at 240.</summary>
    public int SettleTurns => IsNone ? 0 : SettleTurnsFor(Decay);
    /// <summary><see cref="SettleTurns"/> for an effective per-advance <paramref name="decay"/> (a bound FeedbackDecay
    /// overrides the spec's); 0 when it does not decay.</summary>
    public static int SettleTurnsFor(float decay) => !(decay > 0f) ? 0
        : Math.Min(240, (int)MathF.Ceiling(MathF.Log(1f / 255f) / MathF.Log(MathF.Max(1e-4f, 1f - MathF.Min(decay, 0.9999f)))));
}

/// <summary>The STATIC half of a <c>SeriesEl</c>: shape, colour or ≤ 4-stop gradient by amplitude, stroke thickness,
/// the baseline (a fraction of the box height; NaN = the shape's default — 1 for Baseline/Stroke, 0.5 for Mirrored)
/// and the amplitude (the box-height fraction a sample of 1.0 reaches; for <see cref="SeriesShape.Mirrored"/> it is
/// measured against HALF the height, so a sample of 1.0 reaches the top/bottom edge from the 0.5 baseline). The SAMPLES
/// live in their own pooled side table (<c>SceneStore.Series.cs</c>), never in this struct. POD; the gradient's stops
/// array is copied by the snapshot.</summary>
public readonly record struct SeriesSpec(SeriesShape Shape, ColorF Color, GradientSpec? Gradient, float Thickness,
                                         float Baseline, float Amplitude, float Opacity,
                                         GradientSpec? GradientTo = null, SeriesGradientAxis GradientAxis = SeriesGradientAxis.Amplitude,
                                         bool AntiAlias = true, PaintBlend Blend = PaintBlend.SrcOver)
{
    /// <summary>The most samples one node carries; extras are dropped at write time.</summary>
    public const int MaxSamples = 512;
    /// <summary>Samples per recorded chunk (31 new + 1 shared edge sample).</summary>
    public const int ChunkSamples = 32;
}

/// <summary>
/// An arbitrary-path CLIP applied to a node and its whole subtree (gpu-renderer.md §6's tier-3 stencil clip). Carried
/// by a <c>BoxEl</c> whose <c>ClipPath</c> is set — which also implies <c>NodeFlags.ClipsToBounds</c>, so the node's
/// device box still bounds the scope as the tier-1 scissor and the clip's AABB narrows it further.
/// <para>HARD-EDGE tier by design: the mask pre-pass discards coverage below 0.5, giving a device-pixel silhouette.
/// Anti-aliased path clipping is §7.1's offscreen-layer route, not this one.</para>
/// <para><see cref="ViewBoxW"/>/<see cref="ViewBoxH"/> semantics are identical to <see cref="PathSpec"/>'s: 0 (the
/// default) means <see cref="Geometry"/> is already node-local DIP; non-zero bakes the same uniform-fit (min-axis)
/// scale into the clip's world transform at record time — and <c>InputDispatcher</c> mirrors it, so the clickable
/// silhouette and the painted one agree.</para>
/// </summary>
public readonly record struct ClipPathSpec(PathData? Geometry, FillRule Rule = FillRule.NonZero,
    float ViewBoxW = 0f, float ViewBoxH = 0f)
{
    public bool IsNone
    {
        get
        {
            var g = Geometry;   // local narrowing — see PathSpec.IsNone for why a property access isn't enough
            return g is null || g.VerbCount == 0;
        }
    }
}

/// <summary>One gradient stop: a normalized position (0..1 along the gradient axis) and its color.</summary>
public readonly record struct GradientStop(float Offset, ColorF Color);

public enum GradientShape : byte { Linear = 0, Radial = 1 }

/// <summary>
/// A gradient fill. <see cref="AngleDeg"/> is the linear axis (0 = left-to-right, 90 = top-to-bottom). Up to 4 stops are
/// carried into the POD draw command; extras are ignored. When set on a node it supersedes the solid fill at record time.
/// </summary>
public readonly record struct GradientSpec(GradientShape Shape, float AngleDeg, GradientStop[] Stops)
{
    public const int MaxStops = 4;

    /// <summary>WinUI <c>MappingMode="Absolute"</c> (StartPoint 0,0 EndPoint 0,N): the stop ramp occupies this many
    /// PHYSICAL px along the axis — outside the band the edge stop's color holds — instead of stretching over the
    /// node's full extent. The ControlElevationBorder confines its blend to a 3px band
    /// (Common_themeresources_any.xaml:186). 0 (default) = relative-to-bounds. Applied as a record-time stop-offset
    /// remap, so the POD command and the gradient shader are unchanged.</summary>
    public float AxisLengthPx { get; init; }

    /// <summary>Anchor the absolute band at the END of the axis instead of the start — the engine encoding of WinUI's
    /// <c>RelativeTransform ScaleTransform ScaleY="-1"</c> mirror on elevation brushes (light ControlElevationBorder,
    /// Common_themeresources_any.xaml:382-390; AccentControlElevationBorder both themes :198-205/:397-404): the
    /// darker secondary edge sits at the BOTTOM. Only meaningful with <see cref="AxisLengthPx"/> &gt; 0.</summary>
    public bool AnchorEnd { get; init; }

    /// <summary>Radial-only: the gradient origin in node-relative 0..1 space (0,0 = top-left, 0.5,0.5 = centre). The
    /// default centres the radial (the historical behaviour). Ignored for <see cref="GradientShape.Linear"/>.</summary>
    public Point2 RadialCenter { get; init; } = new(0.5f, 0.5f);

    /// <summary>Radial-only: the gradient radius in node-relative 0..1 units per axis (a stop offset of 1.0 lands this
    /// far from <see cref="RadialCenter"/>). Default 0.5,0.5 reproduces the old centre-to-edge ramp. An ellipse in
    /// pixels when the node isn't square (matches WinUI <c>RadiusX/RadiusY</c> + <c>RelativeToBoundingBox</c>).</summary>
    public Point2 RadialRadius { get; init; } = new(0.5f, 0.5f);

    /// <summary>A solid "gradient" (one stop) - so a flat border and a gradient border are the SAME knob (BorderBrush).</summary>
    public static GradientSpec Solid(ColorF color) => new(GradientShape.Linear, 0f, [new GradientStop(0f, color)]);

    /// <summary>A vertical 2-stop linear gradient (top to bottom).</summary>
    public static GradientSpec Vertical(ColorF top, ColorF bottom) => new(GradientShape.Linear, 90f, [new GradientStop(0f, top), new GradientStop(1f, bottom)]);
}

/// <summary>A left→right WIPE fill for a glyph run — a general text-reveal effect (the lyrics karaoke uses it, but it is
/// app-neutral: progress text, sweep reveals, …). <see cref="Split"/> (0..1) is a fraction of the run's content IN
/// READING ORDER: the replay lays a wrapped run's visual lines END-TO-END (line 1 left→right, then line 2, …) over glyph
/// EDGES (first glyph's left edge → last glyph's right edge). The boundary is PER-PIXEL, not per-glyph: the fill mixes
/// <see cref="Before"/> (behind the boundary) → <see cref="After"/> (ahead of it) across a <see cref="Softness"/>-wide
/// feather band, so a glyph straddling the boundary renders half sung / half unsung, and the replay remaps the band's
/// endpoints so <see cref="Split"/>==1 fully clears the run's trailing edge (and ==0 leaves it wholly unsung).
/// <para><see cref="Lift"/> is a pure vertical DIP offset with NO scale component (verified frame-by-frame against Apple
/// Music, 2026-08-03): a glyph the boundary has not reached yet sits <see cref="Lift"/> DIP BELOW its baseline and rises
/// smoothly to it as the feather band sweeps across it (the rise spans exactly the <see cref="Softness"/> window); once
/// swept, a glyph is rock-solid and never moves again. Glyphs do NOT magnify at the boundary — the ≈1.12× per-glyph
/// "char pop" the replay used to couple to <c>Lift &gt; 0</c> was refuted by that footage and removed.</para>
/// Carried in a sparse scene side-table and emitted as <c>DrawGlyphRunGradient</c>. A run whose wipe has SETTLED
/// (<see cref="Split"/> ≤ 0 or ≥ 1) is a constant fill and the backend replays it through the plain single-color glyph
/// path instead, pixel-identically — so only the run actually mid-wipe pays gradient cost. Advancing
/// <see cref="Split"/> per frame is reshape-free.</summary>
public readonly record struct GlyphWipe(ColorF Before, ColorF After, float Split, float Softness = 0.06f, float Lift = 0f)
{
    /// <summary>The length (DIP) of the run the split sweeps, in reading order: what a split ANIMATED on the render thread
    /// (<c>AnimChannel.GlyphWipeSplit</c>) steps along in whole DIPs (<see cref="QuantizeSplit"/>). 0 = the text node's own
    /// width, which is the run of a single line. A WRAPPED run is longer (its lines laid end to end): an author that steps
    /// its own writes along the measured run sets it here, and the render thread then steps exactly as it would.</summary>
    public float Run { get; init; }

    /// <summary><paramref name="split"/> rounded to whole DIPs of a <paramref name="run"/>-DIP run, the settled ends (at or
    /// past 0 and 1) exact; a run of 1 DIP or less leaves it as is.</summary>
    public static float Quantize(float split, float run)
        => run > 1f && split > 0f && split < 1f ? MathF.Round(split * run) / run : split;

    /// <summary><paramref name="split"/> stepped along this wipe's <see cref="Run"/>, or along <paramref name="nodeWidth"/>
    /// (DIP) when it names none: the step the render thread poses.</summary>
    public float QuantizeSplit(float split, float nodeWidth) => Quantize(split, Run > 0f ? Run : nodeWidth);
}

/// <summary>
/// A per-node acrylic (frosted glass): the engine samples the canvas behind the node, resolves transparent backdrop
/// through <see cref="Fallback"/>, blurs it (<see cref="BlurSigma"/>), then applies WinUI's luminosity/tint recipe.
/// Realized as an effect slice whose backdrop the composite blurs (gpu-renderer.md §13).
/// </summary>
// <paramref name="FeatherTop"/> (0 = off): feather the composited frost in from the TOP over this fraction of the
// layer's own height, so the frosted band dissolves continuously into the crisp backdrop instead of a hard edge (the
// Apple-Music editorial-card look). A fraction (not px) so it stays proportional to an auto-sized band; the top corners
// fade out under it, so a bottom-only-rounded band can round ALL corners and still read square-topped.
public readonly record struct AcrylicSpec(ColorF Tint, float TintOpacity, float BlurSigma, float NoiseOpacity, float LuminosityOpacity, ColorF Fallback, float FeatherTop = 0f)
{
    public AcrylicSpec(ColorF tint, float tintOpacity, float blurSigma, float noiseOpacity, float luminosityOpacity)
        : this(tint, tintOpacity, blurSigma, noiseOpacity, luminosityOpacity, tint) { }

    // WinUI 3 AcrylicBrush_themeresources.xaml source values. The renderer follows AcrylicBrush.cpp:
    // backdrop SourceOver opaque FallbackColor -> GaussianBlur(30) -> luminosity blend -> tint/color blend -> noise.
    public static AcrylicSpec InAppDefault => new(ColorF.FromRgba(0x2C, 0x2C, 0x2C), 0.15f, 30f, 0.02f, 0.96f, ColorF.FromRgba(0x2C, 0x2C, 0x2C));
    public static AcrylicSpec InAppBase => new(ColorF.FromRgba(0x20, 0x20, 0x20), 0.50f, 30f, 0.02f, 0.96f, ColorF.FromRgba(0x1C, 0x1C, 0x1C));

    // MenuFlyoutPresenter and CommandBarFlyoutPresenter use DesktopAcrylicTransparentBrush plus
    // AcrylicBackgroundFillColorDefaultBackdrop. In-canvas reproduction uses that same acrylic recipe.
    // NOTE: Flyout/FlyoutLight are the per-theme RAW recipes — controls should read the theme-aware
    // `Tok.AcrylicFlyout` (FluentGpu.Dsl Tokens.cs) instead of hard-binding the dark constant.
    public static AcrylicSpec Flyout => InAppDefault;
    public static AcrylicSpec FlyoutLight => new(ColorF.FromRgba(0xFC, 0xFC, 0xFC), 0.0f, 30f, 0.02f, 0.85f, ColorF.FromRgba(0xF9, 0xF9, 0xF9));

    /// <summary>The CPU reference of the acrylic composite — what the backdrop shader produces for ONE already-blurred
    /// backdrop sample (noise excluded: it is a per-pixel dither, not part of the colour). Blur is a no-op over a
    /// uniform backdrop, so over a flat colour this IS the shader's answer, which is what makes it gateable headlessly.
    /// <para>Recipe, in the shader's order (AcrylicBrush.cpp:446-452,500-517 → the composite's acrylic recipe pass): resolve the
    /// possibly-transparent backdrop over the opaque <see cref="Fallback"/>; LUMINOSITY-blend the tint at
    /// <see cref="LuminosityOpacity"/> (takes the tint's lightness, KEEPS the backdrop's hue and saturation); then
    /// COLOR-blend the tint at <see cref="TintOpacity"/> (takes the tint's hue/saturation at the luminosity result's
    /// lightness).</para>
    /// <para>The luminosity step is why acrylic is not a flat plate and why "how opaque is it?" is the wrong question:
    /// the dark in-app recipe pins lightness hard (LuminosityOpacity .96) yet passes the backdrop's CHROMA through
    /// almost untouched, so a dark flyout over a saturated page reads as that page's hue, desaturated and darkened —
    /// never neutral grey. A surface that reads neutral grey over a coloured page is not running this at all.</para></summary>
    public ColorF CompositeOver(ColorF backdrop)
    {
        // WinUI resolves the backdrop over the OPAQUE FallbackColor first (a transparent backdrop acrylics against the
        // fallback, not against black).
        float ia = 1f - Math.Clamp(backdrop.A, 0f, 1f);
        float br = backdrop.R * backdrop.A + Fallback.R * ia;
        float bg = backdrop.G * backdrop.A + Fallback.G * ia;
        float bb = backdrop.B * backdrop.A + Fallback.B * ia;

        float tl = Luminance(Tint.R, Tint.G, Tint.B);
        SetLuminance(br, bg, bb, tl, out float lr, out float lg, out float lb);
        float lum = Math.Clamp(LuminosityOpacity, 0f, 1f);
        lr = br + (lr - br) * lum; lg = bg + (lg - bg) * lum; lb = bb + (lb - bb) * lum;

        SetLuminance(Tint.R, Tint.G, Tint.B, Luminance(lr, lg, lb), out float cr, out float cg, out float cb);
        float tOp = Math.Clamp(TintOpacity, 0f, 1f);
        return new ColorF(lr + (cr - lr) * tOp, lg + (cg - lg) * tOp, lb + (cb - lb) * tOp, 1f);
    }

    /// <summary>Rec.709 relative luminance — the shader's <c>Lum()</c>, and the quantity the luminosity blend transplants.</summary>
    private static float Luminance(float r, float g, float b) => r * 0.2126f + g * 0.7152f + b * 0.0722f;

    /// <summary>The Photoshop non-separable <c>SetLum</c> + <c>ClipColor</c> pair (identical to the shader): shift the
    /// colour to the target luminance, then compress it back toward that luminance if the shift pushed a channel out of
    /// [0,1] — which is what keeps hue stable instead of clipping it toward white/black.</summary>
    private static void SetLuminance(float r, float g, float b, float target, out float or_, out float og, out float ob)
    {
        float d = target - Luminance(r, g, b);
        r += d; g += d; b += d;
        float l = Luminance(r, g, b);
        float n = Math.Min(r, Math.Min(g, b));
        float x = Math.Max(r, Math.Max(g, b));
        if (n < 0f)
        {
            float k = l / Math.Max(l - n, 1e-5f);
            r = l + (r - l) * k; g = l + (g - l) * k; b = l + (b - l) * k;
        }
        if (x > 1f)
        {
            float k = (1f - l) / Math.Max(x - l, 1e-5f);
            r = l + (r - l) * k; g = l + (g - l) * k; b = l + (b - l) * k;
        }
        or_ = Math.Clamp(r, 0f, 1f); og = Math.Clamp(g, 0f, 1f); ob = Math.Clamp(b, 0f, 1f);
    }
}

/// <summary>A static bitmap blur baked once into a persistent derived image. Unlike a self-blur (<c>BoxEl.Blur</c>),
/// this does not create a scene layer: after the bake completes the image is an ordinary textured quad and pure
/// translation (scrolling) performs no blur work. <see cref="ResolutionScale"/> trades bake/residency cost for detail;
/// large editorial blurs are low-frequency, so 0.5 is the production default.</summary>
public readonly record struct BakedBlurSpec(float SigmaDip, float ResolutionScale = 0.5f)
{
    public bool IsNone => SigmaDip <= 0f || ResolutionScale <= 0f;
    public float ClampedResolutionScale => Math.Clamp(ResolutionScale, 0.25f, 1f);
}

/// <summary>Which edges an <see cref="EdgeFadeSpec"/> feathers (a bit mask).</summary>
[System.Flags]
public enum EdgeMask : byte { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8, Horizontal = Left | Right, Vertical = Top | Bottom, All = 15 }

/// <summary>The alpha falloff curve across an edge-fade band. Smoothstep (default) avoids the visible linear shoulder.</summary>
public enum FadeFalloff : byte { Linear = 0, Smoothstep = 1, Cubic = 2 }

/// <summary>Leaf-local image alpha feather. This is evaluated by the image pixel shader, so it adds no offscreen
/// layer. Band depths are DIPs in the image's arranged box; enabled edges fade from transparent at the boundary to
/// opaque at the inner edge of the band.</summary>
public readonly record struct ImageMaskSpec(
    EdgeMask Edges, float BandLeft, float BandTop, float BandRight, float BandBottom,
    FadeFalloff Falloff = FadeFalloff.Smoothstep, float Intensity = 1f)
{
    public ImageMaskSpec(EdgeMask edges, float band, FadeFalloff falloff = FadeFalloff.Smoothstep, float intensity = 1f)
        : this(edges, band, band, band, band, falloff, intensity) { }

    public bool IsNone => Edges == EdgeMask.None || Intensity <= 0f
        || (BandLeft <= 0f && BandTop <= 0f && BandRight <= 0f && BandBottom <= 0f);
}

/// <summary>Edge-fade effect: feather the content alpha (Fade), blur it (Blur), or both near the edge band.</summary>
public enum EdgeFadeMode : byte { Fade = 0, Blur = 1, FadeAndBlur = 2 }

/// <summary>
/// A per-element EDGE FADE (gpu-renderer.md / controls.md §8.3): feather the element's content alpha to transparent — and
/// optionally blur it — over a band near the chosen edges, so it dissolves into whatever is behind (horizontal scrollers,
/// cards leaving the viewport, panels). Realized as a <c>PushLayer{EdgeFade}</c> offscreen layer (the subtree renders at
/// full alpha into a pooled RT, then composites once while the per-edge feather attenuates the premultiplied alpha) — one
/// RT per faded element, so fade the VIEWPORT, never each row.
///
/// <para>The feather follows the BOUNDARY, not just straight edges: where a rounded corner's two adjacent edges both
/// fade, the band hugs the corner ARC (the curve) instead of the straight edge — so a rounded card dissolves cleanly
/// around its corners. (The corner radii come from the element's <c>Corners</c>.)</para>
/// </summary>
public readonly record struct EdgeFadeSpec(
    EdgeMask Edges, float BandLeft, float BandTop, float BandRight, float BandBottom,
    FadeFalloff Falloff = FadeFalloff.Smoothstep, float Intensity = 1f,
    EdgeFadeMode Mode = EdgeFadeMode.Fade, float BlurSigma = 0f)
{
    /// <summary>One uniform band depth for every enabled edge (the common case).</summary>
    public EdgeFadeSpec(EdgeMask edges, float band, FadeFalloff falloff = FadeFalloff.Smoothstep, float intensity = 1f)
        : this(edges, band, band, band, band, falloff, intensity) { }

    /// <summary>No effect (nothing enabled / fully transparent intensity / zero band with no blur).</summary>
    public bool IsNone => Edges == EdgeMask.None || Intensity <= 0f
        || (BandLeft <= 0f && BandTop <= 0f && BandRight <= 0f && BandBottom <= 0f && Mode == EdgeFadeMode.Fade);

    /// <summary>Per-edge band depth (DIP) for an edge bit, 0 when that edge is not enabled.</summary>
    public readonly float Band(EdgeMask edge) => (Edges & edge) == 0 ? 0f
        : edge switch { EdgeMask.Left => BandLeft, EdgeMask.Top => BandTop, EdgeMask.Right => BandRight, _ => BandBottom };

    /// <summary>The fade applies only while the element's own <c>.StickyClip</c> is ENGAGED — a composite-time parameter of
    /// the clip, applied on the same render turn that poses the cut (the band line becomes the edge it dissolves at), and
    /// absent at rest, when the element's own top must not be softened. The replacement for switching an <c>EdgeFade</c> on
    /// and off by a re-render off an <c>engaged:</c> signal, which lands at least one publication after the clip (RCA
    /// 2026-09-25 F(ii): <c>[scroll.engaged.present] ticksAfterCross=2</c>). Meaningful only on a <c>.StickyClip</c>
    /// element; anywhere else the fade never applies.</summary>
    public bool WhileStuck { get; init; }

    /// <summary>An OVERFLOW CUE over horizontally translated content (a marquee's moving line): &gt; 0 = how far (DIP) the
    /// content runs past this element's right edge at translate 0. The left/right bands then feather only an edge with
    /// content hidden past it, ramped by how much is hidden there — <see cref="ResolveOverflow"/> of the content's POSED
    /// <c>TranslateX</c>, resolved by the recorder on the turn that poses it. The content is the first TRANSLATED node down
    /// this element's FIRST-CHILD chain (at most <see cref="OverflowChainDepth"/> nodes, so a component anchor between the
    /// element and its moving root is transparent; the walk stops at a scaled or rotated node, and only first children
    /// count). A translate animated on the render thread therefore moves the fade
    /// with it on the same frame, with no UI render and no lag; the alternative (mirroring the translate into a signal
    /// and re-rendering a new spec) re-rendered the element at the UI's frame rate and drew the fade a frame or more
    /// behind the text. 0 = off (the authored bands as they are).</summary>
    public float OverflowTail { get; init; }

    /// <summary>With <see cref="OverflowTail"/>: &gt; 0 = the content REPEATS with this period (DIP), a second copy of a run
    /// <see cref="OverflowRun"/> wide following the first at this distance (a marquee's loop: the run, a gap, the run again). The
    /// translate is then read modulo the period, and an edge feathers only while GLYPHS of either copy are hidden past it, so the
    /// left band ramps out again as the copy's start arrives and the wrap at the period's end (translate -period ≡ 0) changes no
    /// pixel. 0 = one run (the plain tail cue).</summary>
    public float OverflowPeriod { get; init; }

    /// <summary>With <see cref="OverflowPeriod"/>: the width (DIP) of ONE copy of the repeated run.</summary>
    public float OverflowRun { get; init; }

    /// <summary>How many nodes down the first-child chain an <see cref="OverflowTail"/> cue looks for the translated content.</summary>
    public const int OverflowChainDepth = 4;

    /// <summary>The distance (DIP) over which an <see cref="OverflowTail"/> band ramps from nothing to its authored depth —
    /// the same runway a scroll viewport's automatic edge fade uses.</summary>
    public const float OverflowRunway = 24f;

    /// <summary>This spec with its left/right bands resolved for a first child posed at <paramref name="childTranslateX"/>
    /// (DIP; negative = scrolled toward the tail): an edge feathers only while more than ½ DIP of content is hidden past it,
    /// at its authored band times min(1, hidden / <see cref="OverflowRunway"/>). Top/bottom pass through as authored. A spec
    /// without <see cref="OverflowTail"/> is returned unchanged. Pure, so the recorder and the tests agree on it.</summary>
    public EdgeFadeSpec ResolveOverflow(float childTranslateX)
    {
        if (OverflowTail <= 0f) return this;
        float hiddenLeft = MathF.Max(0f, -childTranslateX);
        float hiddenRight = MathF.Max(0f, OverflowTail - hiddenLeft);
        if (OverflowPeriod > OverflowRun && OverflowRun > OverflowTail)
        {
            // A looped run: p = how far into the period the content stands; the left edge cuts the first copy while p < run, the right
            // edge cuts the first copy while p < tail and the second once its start has crossed in (p >= period - viewport).
            float p = hiddenLeft % OverflowPeriod;
            float viewport = OverflowRun - OverflowTail;
            hiddenLeft = p < OverflowRun ? p : 0f;
            hiddenRight = p < OverflowTail ? OverflowTail - p
                : p >= OverflowPeriod - viewport ? OverflowPeriod + OverflowTail - p : 0f;
        }
        EdgeMask edges = Edges & EdgeMask.Vertical;
        float left = 0f, right = 0f;
        if ((Edges & EdgeMask.Left) != 0 && hiddenLeft > 0.5f)
        {
            edges |= EdgeMask.Left;
            left = BandLeft * MathF.Min(1f, hiddenLeft / OverflowRunway);
        }
        if ((Edges & EdgeMask.Right) != 0 && hiddenRight > 0.5f)
        {
            edges |= EdgeMask.Right;
            right = BandRight * MathF.Min(1f, hiddenRight / OverflowRunway);
        }
        return this with { Edges = edges, BandLeft = left, BandRight = right, OverflowTail = 0f, OverflowPeriod = 0f, OverflowRun = 0f };
    }

    public static EdgeFadeSpec Horizontal(float band = 24f) => new(EdgeMask.Horizontal, band);
    public static EdgeFadeSpec Vertical(float band = 24f) => new(EdgeMask.Vertical, band);
    public static EdgeFadeSpec Perimeter(float band = 24f) => new(EdgeMask.All, band);
}
