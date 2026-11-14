namespace Bench.Contracts;

/// <summary>
/// Keeps a frame-loop host's window uncovered for a display-paced (cadence) run, the same way the desktop-driven scenarios
/// place theirs: topmost, without activation. Both hosts call it at the same point (the window is laid out, nothing is
/// measured yet), so it is symmetric by construction.
/// <para>Why: a window that other windows completely cover is not on screen. FluentGPU parks such a window (F118: no record,
/// no present, like a minimized one), so every iteration of a covered run returned at once and the run reported ~0 ms frames
/// plus the cover transition as its worst frame (2026-11-14: 5 of 25 FluentGPU frame-loop runs were partly or wholly
/// covered by other desktop windows). WinUI keeps presenting a covered window, so the same desktop activity left its
/// numbers alone, and the comparison silently mixed covered and uncovered runs.</para>
/// <para>The position is unchanged (no move, no size): only the Z-order is pinned.</para>
/// </summary>
public static class BenchWindowPin
{
    /// <summary>Pin <paramref name="hwnd"/> topmost without activating it. Returns a note for the result's notes field.</summary>
    public static string PinTopmost(nint hwnd)
    {
        if (hwnd == 0) return "pin=none.";
        bool ok = Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        return ok ? "pin=topmost." : "pin=failed.";
    }
}
