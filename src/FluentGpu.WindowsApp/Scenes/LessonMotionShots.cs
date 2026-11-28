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
