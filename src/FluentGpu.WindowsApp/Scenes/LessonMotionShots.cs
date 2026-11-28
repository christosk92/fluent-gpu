using FluentGpu.Animation;
using FluentGpu.Dsl;
using FluentGpu.Foundation;
using FluentGpu.Hooks;
using FluentGpu.Render;

namespace FluentGpu;

/// <summary>
/// <c>--shot path-morph</c>: <see cref="PathEl.Morph"/> on the three shapes a teaching waveform uses: a mirrored two-song
/// envelope (an area of 140 columns), a layer curve (a 41-point polyline over an area fill) and a dashed stroke. Each
/// <see cref="OffscreenShot.Beat"/> hands every path a new geometry with the same verb stream; the second beat lands
/// mid-flight, so the capture after it shows a retarget that starts from the presented pose.
/// <code>FluentGpu.WindowsApp.exe --screenshot C:/x/morph.png --shot path-morph --offscreen --w 900 --h 640
///   --frames 90 --beat 10,30 --at 9,14,20,29,34,44,90</code>
/// </summary>
sealed class PathMorphShot : Component
{
    const int Columns = 140, CurvePoints = 41;
    const float W = 760f, WaveH = 200f, LaneH = 120f;

    public override Element Render()
    {
        int beat = OffscreenShot.Beat.Value;
        var morph = MotionTokenDef.Eased(600f, Easing.FluentDecelerate);
        return new BoxEl
        {
            Direction = 1, Gap = 20f, Padding = new Edges4(24, 24, 24, 24), Fill = ColorF.FromRgba(0x16, 0x14, 0x14),
            Children =
            [
                new PathEl { Width = W, Height = WaveH, Geometry = Envelope(beat), Fill = ColorF.FromRgba(0x2f, 0xc6, 0xdd, 0xd0), Morph = morph },
                new BoxEl
                {
                    Width = W, Height = LaneH, ZStack = true, Fill = ColorF.FromRgba(0x22, 0x20, 0x20),
                    Children =
                    [
                        new PathEl { Width = W, Height = LaneH, Geometry = Lane(beat, area: true), Fill = ColorF.FromRgba(0xf0, 0xa9, 0x3b, 0x50), Morph = morph },
                        new PathEl { Width = W, Height = LaneH, Geometry = Lane(beat, area: false), StrokeColor = ColorF.FromRgba(0xf0, 0xa9, 0x3b),
                                     Stroke = new StrokeStyle(3f), Morph = morph },
                    ],
                },
                new PathEl { Width = W, Height = 60f, Geometry = Lane(beat + 1, area: false, h: 60f), StrokeColor = ColorF.FromRgba(255, 255, 255),
                             Stroke = new StrokeStyle(2f, LineCap.Butt, LineJoin.Round, 4f, 10f, 6f), Morph = morph },
            ],
        };
    }

    // The amplitude of song a/b at x (0..1) for state k: a crossfade whose centre moves with the state.
    static float Amp(int k, float x, bool songB)
    {
        float centre = k switch { 0 => 0.5f, 1 => 0.3f, 2 => 0.75f, _ => 0.55f };
        float fade = Math.Clamp((x - centre) / 0.25f + 0.5f, 0f, 1f);
        float env = 0.55f + 0.35f * MathF.Sin(x * (9f + 3f * k)) * MathF.Sin(x * 3.1f + k);
        return (songB ? fade : 1f - fade) * Math.Clamp(env, 0.1f, 1f);
    }

    // Two mirrored envelopes in one area: song A's top edge left to right, then song B's bottom edge back.
    static PathData Envelope(int k)
    {
        var b = new PathBuilder();
        float mid = WaveH * 0.5f;
        for (int i = 0; i < Columns; i++)
        {
            float x = i / (float)(Columns - 1);
            float y = mid - (Amp(k, x, false) + Amp(k, x, true)) * mid * 0.5f;
            if (i == 0) b.MoveTo(x * W, y); else b.LineTo(x * W, y);
        }
        for (int i = Columns - 1; i >= 0; i--)
        {
            float x = i / (float)(Columns - 1);
            b.LineTo(x * W, mid + (Amp(k, x, false) * 0.4f + Amp(k, x, true)) * mid * 0.6f);
        }
        b.Close();
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }

    // A layer curve: 41 points, as a stroke or (area) closed down to the lane's floor.
    static PathData Lane(int k, bool area, float h = LaneH)
    {
        var b = new PathBuilder();
        for (int i = 0; i < CurvePoints; i++)
        {
            float x = i / (float)(CurvePoints - 1);
            float y = h * (0.85f - 0.7f * Amp(k, x, k % 2 == 1));
            if (i == 0) b.MoveTo(x * W, y); else b.LineTo(x * W, y);
        }
        if (area) { b.LineTo(W, h); b.LineTo(0f, h); b.Close(); }
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }
}

/// <summary>
/// <c>--shot take-apart</c>: <see cref="PathEl.Space"/> as the Mix lesson's "take it apart" moment. Six planes (a plate and
/// a waveform each: the mix in front, five components behind it) share one camera; the first <see cref="OffscreenShot.Beat"/>
/// rotates the scene (rotateX 10, rotateY -56, scale 0.84, perspective 1700) and separates the planes along Z (mix 230,
/// components 140 / 58 / -24 / -106 / -188), staggered 130 ms; the second folds them back flat. Siblings are ordered back
/// to front (ascending Z), which holds in both poses.
/// <code>FluentGpu.WindowsApp.exe --screenshot C:/x/apart.png --shot take-apart --offscreen --w 900 --h 600
///   --frames 230 --beat 10,130 --at 9,30,50,70,90,129,150,170,230</code>
/// </summary>
sealed class TakeApartShot : Component
{
    const int Columns = 120;
    const float W = 720f, H = 260f;
    static readonly float[] Depth = [-188f, -106f, -24f, 58f, 140f, 230f];   // back to front; the last is the mix

    public override Element Render()
    {
        bool apart = OffscreenShot.Beat.Value % 2 == 1;
        var motion = MotionTokenDef.Eased(1150f, Easing.FluentDecelerate);
        var planes = new Element[Depth.Length * 2];
        for (int i = 0; i < Depth.Length; i++)
        {
            bool mix = i == Depth.Length - 1;
            Space3D space = apart
                ? new Space3D { RotateX = 10f, RotateY = -56f, Scale = 0.84f, TranslateZ = Depth[i], Perspective = 1700f, OriginX = W / 2, OriginY = H / 2 }
                : new Space3D { Perspective = 1700f, OriginX = W / 2, OriginY = H / 2 };
            // the front plane leaves first, as in the concept; each one 130 ms after the one before
            float delay = (Depth.Length - 1 - i) * 130f;
            ColorF ink = mix ? ColorF.FromRgba(0x2f, 0xc6, 0xdd) : Hue(i);
            planes[2 * i] = new PathEl
            {
                Width = W, Height = H, Geometry = Plate(), Space = space, SpaceMotion = motion, SpaceDelayMs = delay,
                Fill = ColorF.FromRgba(0x26, 0x24, 0x28, (byte)(mix ? 0xf0 : 0xb0)), StrokeColor = ColorF.FromRgba(255, 255, 255, 0x30),
                Stroke = new StrokeStyle(1f),
            };
            planes[2 * i + 1] = new PathEl
            {
                Width = W, Height = H, Geometry = Wave(mix ? -1 : i), Space = space, SpaceMotion = motion, SpaceDelayMs = delay,
                Fill = ink with { A = mix ? 0.95f : 0.85f },
            };
        }
        return new BoxEl { Width = W, Height = H, ZStack = true, Children = planes };
    }

    static ColorF Hue(int i) => i switch
    {
        0 => ColorF.FromRgba(0xf0, 0xa9, 0x3b), 1 => ColorF.FromRgba(0xe4, 0x5b, 0x7a), 2 => ColorF.FromRgba(0x8e, 0x7c, 0xf0),
        3 => ColorF.FromRgba(0x4c, 0xc2, 0x7e), _ => ColorF.FromRgba(0x5a, 0x9b, 0xf0),
    };

    // Component k's amplitude at x (0..1); the mix (k = -1) is their (scaled) sum.
    static float Amp(int k, float x)
    {
        if (k < 0) { float s = 0f; for (int j = 0; j < 5; j++) s += Amp(j, x); return MathF.Min(1f, s * 0.42f); }
        float centre = 0.12f + 0.19f * k;
        float bump = MathF.Exp(-MathF.Pow((x - centre) / 0.16f, 2f));
        return MathF.Max(0.04f, bump * (0.6f + 0.35f * MathF.Sin(x * (21f + 4f * k))));
    }

    static PathData Wave(int k)
    {
        var b = new PathBuilder();
        float mid = H * 0.5f, x0 = 28f, span = W - 56f, amp = H * 0.36f;
        for (int i = 0; i < Columns; i++)
        {
            float u = i / (float)(Columns - 1);
            float y = mid - Amp(k, u) * amp;
            if (i == 0) b.MoveTo(x0 + u * span, y); else b.LineTo(x0 + u * span, y);
        }
        for (int i = Columns - 1; i >= 0; i--)
        {
            float u = i / (float)(Columns - 1);
            b.LineTo(x0 + u * span, mid + Amp(k, u) * amp);
        }
        b.Close();
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }

    static PathData Plate()
    {
        const float r = 14f, k = 0.5523f * r;
        var b = new PathBuilder();
        b.MoveTo(r, 0f);
        b.LineTo(W - r, 0f); b.CubicTo(W - r + k, 0f, W, r - k, W, r);
        b.LineTo(W, H - r); b.CubicTo(W, H - r + k, W - r + k, H, W - r, H);
        b.LineTo(r, H); b.CubicTo(r - k, H, 0f, H - r + k, 0f, H - r);
        b.LineTo(0f, r); b.CubicTo(0f, r - k, r - k, 0f, r, 0f);
        b.Close();
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }
}

/// <summary>
/// <c>--shot path-crowd</c>: the two scenes the Mix lesson lost paths in. Left, a 24-wedge wheel (one PathEl per wedge).
/// Right, a morphing waveform with two <see cref="PathEl.Space"/> planes beside it at opacity 0 (mounted, not shown).
/// Each <see cref="OffscreenShot.Beat"/> morphs the waveform and turns the wheel's highlight; every wedge and the waveform
/// must draw on every frame.
/// </summary>
sealed class PathCrowdShot : Component
{
    const float R = 150f, Ring = 46f;

    public override Element Render()
    {
        int beat = OffscreenShot.Beat.Value;
        var wedges = new Element[24];
        for (int i = 0; i < 24; i++)
        {
            bool lit = i == (beat * 5) % 24;
            float hue = i / 24f;
            wedges[i] = new PathEl
            {
                // most wedges share one fill and stroke (the lesson's wheel: a neutral well, three keys in colour)
                Width = 2 * R, Height = 2 * R, Geometry = Wedge(i),
                Fill = lit ? ColorF.FromRgba(255, 255, 255) : i % 8 == 0 ? ColorF.FromRgba((byte)(120 + 120 * MathF.Sin(6.28f * hue)), 160, 200) : ColorF.FromRgba(0x3a, 0x38, 0x40),
                StrokeColor = ColorF.FromRgba(0x20, 0x20, 0x24), Stroke = new StrokeStyle(1.5f),
            };
        }
        var morph = MotionTokenDef.Eased(500f, Easing.FluentDecelerate);
        var space = new Space3D { RotateY = -40f, TranslateZ = 80f, Perspective = 1200f, OriginX = 180f, OriginY = 90f };
        return new BoxEl
        {
            Direction = 0, Gap = 40f, AlignItems = FlexAlign.Center,
            Children =
            [
                new BoxEl { Width = 2 * R, Height = 2 * R, ZStack = true, Children = wedges },
                new BoxEl
                {
                    Width = 360f, Height = 180f, ZStack = true,
                    Children =
                    [
                        new PathEl { Width = 360f, Height = 180f, Geometry = Band(beat + 7), Fill = ColorF.FromRgba(0xf0, 0xa9, 0x3b), Space = space, Opacity = 0f },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Band(beat + 9), Fill = ColorF.FromRgba(0xe4, 0x5b, 0x7a), Space = space with { TranslateZ = -60f }, Opacity = 0f },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Band(beat), Fill = ColorF.FromRgba(0x2f, 0xc6, 0xdd), Morph = morph },
                        // the lesson's finished mix: bar waveforms, 150 rectangles in one path each, six layers, morphing
                        new PathEl { Width = 360f, Height = 180f, Geometry = Bars(beat, 0), Fill = ColorF.FromRgba(0x8e, 0x7c, 0xf0), Morph = morph },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Bars(beat, 1), Fill = ColorF.FromRgba(0xf0, 0xa9, 0x3b, 0xb0), Morph = morph },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Bars(beat, 2), Fill = ColorF.FromRgba(0x4c, 0xc2, 0x7e, 0x90), Morph = morph },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Bars(beat, 3), Fill = ColorF.FromRgba(0xe4, 0x5b, 0x7a, 0x70), Morph = morph },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Bars(beat, 4), Fill = ColorF.FromRgba(0x5a, 0x9b, 0xf0, 0x60), Morph = morph },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Bars(beat, 5), Fill = ColorF.FromRgba(255, 255, 255, 0x40), Morph = morph },
                        new PathEl { Width = 360f, Height = 180f, Geometry = Band(beat + 3), StrokeColor = ColorF.FromRgba(255, 255, 255), Stroke = new StrokeStyle(2f), Morph = morph },
                    ],
                },
            ],
        };
    }

    static PathData Wedge(int i)
    {
        float a0 = i / 24f * MathF.Tau + 0.01f, a1 = (i + 1) / 24f * MathF.Tau - 0.01f;
        var b = new PathBuilder();
        const int Steps = 6;
        for (int s = 0; s <= Steps; s++)
        {
            float a = a0 + (a1 - a0) * s / Steps;
            float x = R + R * MathF.Cos(a), y = R + R * MathF.Sin(a);
            if (s == 0) b.MoveTo(x, y); else b.LineTo(x, y);
        }
        for (int s = Steps; s >= 0; s--)
        {
            float a = a0 + (a1 - a0) * s / Steps;
            b.LineTo(R + (R - Ring) * MathF.Cos(a), R + (R - Ring) * MathF.Sin(a));
        }
        b.Close();
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }

    // 150 mirrored bars (a rectangle subpath each): the shape that turned a joint sweep into bands x bars trapezoids.
    static PathData Bars(int k, int layer)
    {
        var b = new PathBuilder();
        const int N = 150;
        const float W = 360f / N;
        for (int i = 0; i < N; i++)
        {
            float u = i / (float)(N - 1);
            float h = 8f + 70f * MathF.Abs(MathF.Sin(u * (9f + k + layer) + 1.7f * layer)) * (0.4f + 0.6f * MathF.Abs(MathF.Sin(i * 1.37f + k)));
            float x = i * W + 0.5f;
            b.MoveTo(x, 90f - h); b.LineTo(x + W - 1f, 90f - h); b.LineTo(x + W - 1f, 90f + h); b.LineTo(x, 90f + h); b.Close();
        }
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }

    static PathData Band(int k)
    {
        var b = new PathBuilder();
        const int N = 110;
        for (int i = 0; i < N; i++)
        {
            float u = i / (float)(N - 1);
            float y = 90f - 70f * (0.3f + 0.6f * MathF.Abs(MathF.Sin(u * (7f + k) + k)));
            if (i == 0) b.MoveTo(u * 360f, y); else b.LineTo(u * 360f, y);
        }
        for (int i = N - 1; i >= 0; i--)
        {
            float u = i / (float)(N - 1);
            b.LineTo(u * 360f, 90f + 70f * (0.3f + 0.6f * MathF.Abs(MathF.Cos(u * (5f + k)))));
        }
        b.Close();
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }
}

/// <summary>
/// <c>--shot bars-apart</c>: the take-apart's "sum" plate — six 150-bar waveform paths and a plate, all with
/// <see cref="PathEl.Space"/> and <see cref="PathEl.Morph"/>. Odd beats tilt the plate into the scene, every beat morphs the
/// bars, so the projected bars re-tessellate every frame. Each layer has its own opaque colour on a strip of its own, so
/// a frame that dropped a layer is countable from the pixels.
/// </summary>
sealed class BarsApartShot : Component
{
    const float W = 720f, H = 300f;
    static readonly ColorF[] Inks =
    [
        ColorF.FromRgba(255, 0, 0), ColorF.FromRgba(0, 255, 0), ColorF.FromRgba(0, 0, 255),
        ColorF.FromRgba(255, 255, 0), ColorF.FromRgba(255, 0, 255), ColorF.FromRgba(0, 255, 255),
    ];

    public override Element Render()
    {
        int beat = OffscreenShot.Beat.Value;
        var cam = new Space3D { Perspective = 1700f, OriginX = W / 2, OriginY = H / 2 };
        var space = beat % 2 == 1 ? cam with { RotateX = 10f, RotateY = -56f, Scale = 0.84f, TranslateZ = 230f } : cam;
        var motion = MotionTokenDef.Eased(1150f, Easing.FluentDecelerate);
        var morph = MotionTokenDef.Eased(600f, Easing.FluentDecelerate);
        var kids = new Element[7];
        kids[0] = new PathEl { Width = W, Height = H, Geometry = Plate(), Fill = ColorF.FromRgba(0x26, 0x24, 0x28), Space = space, SpaceMotion = motion, Morph = morph };
        for (int l = 0; l < 6; l++)
            kids[l + 1] = new PathEl { Width = W, Height = H, Geometry = Bars(beat, l), Fill = Inks[l], Space = space, SpaceMotion = motion, Morph = morph };
        return new BoxEl { Width = W, Height = H, ZStack = true, Children = kids };
    }

    // Layer l owns the strip l of six across the plate's height: 150 bars whose heights change with the beat.
    static PathData Bars(int k, int l)
    {
        var b = new PathBuilder();
        const int N = 150;
        float bw = (W - 40f) / N, strip = (H - 20f) / 6f, mid = 10f + strip * (l + 0.5f);
        for (int i = 0; i < N; i++)
        {
            float h = strip * (0.12f + 0.36f * MathF.Abs(MathF.Sin(i * (0.21f + 0.03f * l) + 1.3f * k)));
            float x = 20f + i * bw;
            b.MoveTo(x, mid - h); b.LineTo(x + bw * 0.7f, mid - h); b.LineTo(x + bw * 0.7f, mid + h); b.LineTo(x, mid + h); b.Close();
        }
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }

    static PathData Plate()
    {
        var b = new PathBuilder();
        b.MoveTo(0f, 0f); b.LineTo(W, 0f); b.LineTo(W, H); b.LineTo(0f, H); b.Close();
        return b.Finish(PathContentEpoch.Mint(), FillRule.NonZero);
    }
}
