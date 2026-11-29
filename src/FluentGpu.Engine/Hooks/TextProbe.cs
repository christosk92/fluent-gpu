// ── Hooks/TextProbe.cs — measure a text element at a width before layout runs, with the host's own pipeline ─────────────────
//
// A layout whose SIZES depend on how a text wraps (a cover that grows to the height of the words beside it, whose width in turn sets
// where those words wrap) must know a run's line count at a candidate width while it renders, before the frame's layout exists. The
// probe answers that with the host's text seam (InputHooks.Fonts) under the SAME TextStyle the reconciler lays the element out with
// (StyleOf is that one definition), so the probe and the drawn text wrap at the same words. It never interns the run's text (it measures
// the span through GetRangeRects): only the font family, which the element's own node interns and owns anyway.

using FluentGpu.Dsl;
using FluentGpu.Foundation;
using FluentGpu.Text;

namespace FluentGpu.Hooks;

/// <summary>Measure a <see cref="TextEl"/> at a wrap width from a component's render (the host's text seam, the reconciler's style).</summary>
public static class TextProbe
{
    /// <summary>The layout style of <paramref name="t"/> with its family interned as <paramref name="family"/>: the ONE mapping from an element to the
    /// style the layout, the recorder and this probe measure with.</summary>
    public static TextStyle StyleOf(TextEl t, StringId family)
        => new(family, t.Size, t.ResolvedWeight, t.Wrap, t.Trim, t.MaxLines,
            t.CharSpacing, t.LineHeight, t.LineStacking, t.LineBounds,
            MinSizeDip: float.IsNaN(t.MinSize) ? 0f : t.MinSize, Case: t.Case,
            Align: t.TextAlign, Features: t.FontFeatures, Fit: t.FitMode);

    /// <summary>How <paramref name="text"/>, drawn as <paramref name="t"/> (its size, weight, family, spacing; never its line cap, trim or auto-fit),
    /// lays out at <paramref name="maxWidth"/>: its <paramref name="lines"/> and the widest line's <paramref name="width"/>
    /// (<see cref="float.PositiveInfinity"/>: one line, its natural width). False when the host has no text seam (a tree with no host): the caller keeps
    /// its own fallback.</summary>
    public static bool TryMeasure(InputHooks? hooks, TextEl t, string text, float maxWidth, out int lines, out float width)
    {
        lines = 0;
        width = 0f;
        if (hooks?.Fonts is not { } fonts || hooks.Strings is not { } strings) return false;
        if (string.IsNullOrEmpty(text)) return true;
        var style = StyleOf(t with { MaxLines = 0, Trim = TextTrim.None, MinSize = float.NaN }, strings.Intern(t.FontFamily));
        Span<RectF> rects = stackalloc RectF[16];
        int n;
        try { n = fonts.GetRangeRects(text, in style, maxWidth, 0, text.Length, rects); }
        catch (NotSupportedException) { return false; }
        // One fragment per line for a left-to-right run; a mixed-direction line splits into several at the same top, counted once.
        float lastTop = float.NaN, left = float.PositiveInfinity, right = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            var r = rects[i];
            if (float.IsNaN(lastTop) || MathF.Abs(r.Y - lastTop) > 0.5f)
            {
                if (lines > 0) width = MathF.Max(width, right - left);
                lines++;
                lastTop = r.Y;
                left = float.PositiveInfinity;
                right = float.NegativeInfinity;
            }
            left = MathF.Min(left, r.X);
            right = MathF.Max(right, r.X + r.W);
        }
        if (lines > 0) width = MathF.Max(width, right - left);
        return true;
    }
}
