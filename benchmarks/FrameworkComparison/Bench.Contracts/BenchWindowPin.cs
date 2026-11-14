namespace Bench.Contracts;

/// <summary>
/// Keeps a frame-loop host's window uncovered for a display-paced (cadence) run, the same way the desktop-driven scenarios
/// place theirs: topmost, without activation. Both hosts call it at the same point (the window is laid out, nothing is
/// measured yet), so it is symmetric by construction.
/// <para>Why: a window that other windows completely cover is not on screen. FluentGPU parks such a window (F118: no record,
/// no present, like a minimized one), so every iteration of a covered run returned at once and the run reported ~0 ms frames
/// plus the cover transition as its worst frame (2026-11-14: 7 of 30 FluentGPU frame-loop runs were partly or wholly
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

    /// <summary>Why a pinned window may still not be on screen, for the notes of a run that had unpresented iterations: iconic /
    /// visible / DWM-cloaked, and the top-level window (class, process id) that owns the client centre. Metadata only, no pixels.</summary>
    public static string Describe(nint hwnd)
    {
        if (hwnd == 0) return "state=none.";
        bool iconic = Native.IsIconic(hwnd), visible = Native.IsWindowVisible(hwnd);
        int cloaked = 0;
        Native.DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out cloaked, sizeof(int));
        Native.GetClientRect(hwnd, out Native.RECT rc);
        var p = new Native.POINT { X = (rc.Right - rc.Left) / 2, Y = (rc.Bottom - rc.Top) / 2 };
        Native.ClientToScreen(hwnd, ref p);
        nint hit = Native.WindowFromPoint(p);
        nint root = hit == 0 ? 0 : Native.GetAncestor(hit, 2 /* GA_ROOT */);
        string owner = "self";
        if (root != hwnd)
        {
            var cls = new ushort[128];
            int n = Math.Max(0, Native.GetClassName(root, ref cls[0], cls.Length));
            Native.GetWindowThreadProcessId(root, out uint pid);
            var name = new char[n];
            for (int i = 0; i < n; i++) name[i] = (char)cls[i];
            owner = $"0x{root:X}({new string(name)},pid={pid})";
        }
        return $"state=iconic:{(iconic ? 1 : 0)},visible:{(visible ? 1 : 0)},cloaked:{cloaked},centreOwner:{owner}.";
    }
}
