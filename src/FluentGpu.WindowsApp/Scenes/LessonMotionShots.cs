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
