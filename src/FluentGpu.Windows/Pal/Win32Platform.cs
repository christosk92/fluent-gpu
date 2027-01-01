using System.Runtime.InteropServices;
using FluentGpu.Foundation;
using FluentGpu.Hosting;
using FluentGpu.Hooks;
using FluentGpu.Pal;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace FluentGpu.Pal.Windows;

/// <summary>Real Win32 PAL: <c>CreateWindowExW</c> + a static <c>WndProc</c> + a PeekMessage pump that drains WM_* into POD input.</summary>
public sealed unsafe partial class Win32App : IPlatformApp
{
    // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (HANDLE)-4 — render at native resolution (no OS bitmap-stretch blur).
    [LibraryImport("user32.dll")]
    private static partial int SetProcessDpiAwarenessContext(nint value);

    // SPI_GETMENUDROPALIGNMENT = 0x001B (WinUser.h) — left-handed "menus drop right-aligned" preference.
    private const uint SpiGetMenuDropAlignment = 0x001B;
    // SPI_GETWHEELSCROLLLINES = 0x0068 / SPI_GETWHEELSCROLLCHARS = 0x006C (WinUser.h) — the user's "wheel scrolls N
    // lines/chars per notch" preference. WHEEL_PAGESCROLL (UINT_MAX) means "one screen at a time" (page mode).
    private const uint SpiGetWheelScrollLines = 0x0068, SpiGetWheelScrollChars = 0x006C;
    private const uint WHEEL_PAGESCROLL = 0xFFFFFFFF;
    // SPI_GETCLIENTAREAANIMATION = 0x1042 (WinUser.h) — the OS "Show animations in Windows" accessibility preference
    // (Settings ▸ Accessibility ▸ Visual effects ▸ Animation effects). pvParam is a BOOL: TRUE = animations ENABLED, so
    // the engine's Dsl.Motion.ReducedMotion is its INVERSE. This is the exact source WinUI reads for the same purpose.
    private const uint SpiGetClientAreaAnimation = 0x1042;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoW(uint uiAction, uint uiParam, void* pvParam, uint fWinIni);

    public Win32App()
    {
        EnsureDpiAwareness();
        ReadSystemParams();
    }

    private static int s_dpiAwarenessSet;

    /// <summary>Make the process per-monitor-v2 DPI aware (once; later calls are no-ops). The <see cref="Win32App"/> ctor does
    /// it; code that must read monitors in physical px BEFORE the platform exists (a restored placement resolved for the
    /// first frame, <see cref="Win32Placement.Resolve"/>) calls it first so it reads the units the window will have.</summary>
    public static void EnsureDpiAwareness()
    {
        if (Interlocked.Exchange(ref s_dpiAwarenessSet, 1) == 0)
            SetProcessDpiAwarenessContext(unchecked((nint)(-4)));
    }

    /// <summary>One-time OS user-preference reads into <see cref="SystemParams"/> — the same sources WinUI consults:
    /// HKCU "Control Panel\Desktop" MenuShowDelay with the 400ms fallback (CascadingMenuHelper.cpp:83-95) and
    /// SPI_GETMENUDROPALIGNMENT handedness (Slider_Partial.cpp:2094-2099).</summary>
    private static void ReadSystemParams()
    {
        try
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "MenuShowDelay", null)
                    is string s && int.TryParse(s, out int delayMs) && delayMs >= 0)
                SystemParams.MenuShowDelayMs = delayMs;
        }
        catch { /* best-effort: keep the 400ms WinUI fallback */ }

        int dropRight = 0;
        if (SystemParametersInfoW(SpiGetMenuDropAlignment, 0, &dropRight, 0))
            SystemParams.MenuDropRightAligned = dropRight != 0;

        // POINTER_INFO.PerformanceCount shares the QPC domain with Stopwatch — publish the tick rate once so the
        // engine's velocity estimator can convert per-packet stamps to seconds (headless stays 0 = ms fallback).
        SystemParams.QpcFrequency = System.Diagnostics.Stopwatch.Frequency;

        ReadWheelScrollParams();
        ReadReducedMotion();
        ReadAdvancedEffects();
    }

    /// <summary>Publish the OS transparency preference into <see cref="FluentGpu.Dsl.Materials.AdvancedEffectsEnabled"/>
    /// - the engine's material VALUE, read where acrylic is emitted rather than branched on per surface. Exactly the
    /// <see cref="ReadReducedMotion"/> shape: read once at startup and again from every window's WM_SETTINGCHANGE (the
    /// theme broadcast carries it, but unconditionally is cheaper than parsing the area name twice), a plain bool write
    /// on the UI thread. Without this the blur was paid unconditionally - the user turning "Transparency effects" off
    /// changed nothing at all.</summary>
    internal static void ReadAdvancedEffects()
        => FluentGpu.Dsl.Materials.AdvancedEffectsEnabled = Win32Theme.TransparencyEffectsEnabled();

    /// <summary>Publish the OS animation preference into <see cref="FluentGpu.Dsl.Motion.ReducedMotion"/> — the engine's
    /// reduced-motion VALUE (never a branch in an authoring path: the motion helpers and the scroll/pager glides read it at
    /// seed time and write the destination directly instead of easing to it). Its doc has always said "host-set from
    /// SPI_GETCLIENTAREAANIMATION"; this is that host. Called once at startup AND from every window's WM_SETTINGCHANGE (the
    /// broadcast names no area for this preference, so the refresh is unconditional, like the wheel-lines pair) so toggling
    /// "Animation effects" takes effect live. A plain bool write on the UI thread: the OS dispatches WM_SETTINGCHANGE on the
    /// window's own thread, and the ctor runs on the thread that creates the app.</summary>
    internal static void ReadReducedMotion()
    {
        int animationsEnabled = 1;   // fail-open: an SPI failure must not silently disable every transition
        if (SystemParametersInfoW(SpiGetClientAreaAnimation, 0, &animationsEnabled, 0))
            FluentGpu.Dsl.Motion.ReducedMotion = animationsEnabled == 0;
    }

    /// <summary>Read SPI_GETWHEELSCROLLLINES/CHARS into <see cref="SystemParams"/> (scroll-feel-rework-v2 §3.2). Called
    /// once at startup and again from every window's WM_SETTINGCHANGE so a live "wheel scrolls N lines" change takes
    /// effect without a restart. WHEEL_PAGESCROLL ⇒ page mode (a notch pages instead of scaling by lines).</summary>
    internal static void ReadWheelScrollParams()
    {
        uint lines = 3;
        if (SystemParametersInfoW(SpiGetWheelScrollLines, 0, &lines, 0))
        {
            if (lines == WHEEL_PAGESCROLL) { SystemParams.WheelScrollPage = true; SystemParams.WheelScrollLines = 3; }
            else { SystemParams.WheelScrollPage = false; SystemParams.WheelScrollLines = lines == 0 ? 1 : (int)lines; }
        }
        uint chars = 3;
        if (SystemParametersInfoW(SpiGetWheelScrollChars, 0, &chars, 0))
            SystemParams.WheelScrollChars = (chars == 0 || chars == WHEEL_PAGESCROLL) ? 1 : (int)chars;
    }

    public IPlatformWindow CreateWindow(in WindowDesc desc) => new Win32Window(desc);
    public IClipboard Clipboard { get; } = new Win32Clipboard();

    // MONITOR_DEFAULTTONEAREST = 2 (WinUser.h) — the monitor nearest the point, never null.
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>Work area (desktop minus taskbar) of the monitor containing the point, in physical virtual-screen px.
    /// The same data WinUI's windowed popups place against (FlyoutBase_Partial.cpp:3382-3388 monitor bounds;
    /// Popup.cpp windowed placement) — <c>MonitorFromPoint(MONITOR_DEFAULTTONEAREST)</c> + <c>GetMonitorInfoW().rcWork</c>.</summary>
    public RectF GetWorkArea(Point2 screenPointPx) => WorkAreaAt(screenPointPx);

    /// <summary>The static form of <see cref="GetWorkArea"/> (it reads no instance state), for app code that places its own windows.</summary>
    public static RectF WorkAreaAt(Point2 screenPointPx)
    {
        POINT pt = new() { x = (int)MathF.Round(screenPointPx.X), y = (int)MathF.Round(screenPointPx.Y) };
        HMONITOR mon = MonitorFromPoint(pt, MonitorDefaultToNearest);
        if (mon == HMONITOR.NULL) return RectF.Infinite;
        MONITORINFO mi = default;
        mi.cbSize = (uint)sizeof(MONITORINFO);
        if (!GetMonitorInfoW(mon, &mi)) return RectF.Infinite;
        return new RectF(mi.rcWork.left, mi.rcWork.top, mi.rcWork.right - mi.rcWork.left, mi.rcWork.bottom - mi.rcWork.top);
    }

    /// <summary>A WS_POPUP | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP owned window — the engine
    /// analogue of WinUI's windowed CPopup HWND (Popup_Partial.cpp:1019 SetIsWindowed). Never activates; mouse input
    /// over it is forwarded to the owner <see cref="Win32Window"/> translated into owner-client DIP.</summary>
    public IPlatformPopupWindow? CreatePopupWindow(in PopupWindowDesc desc)
        => desc.Owner.Kind == NativeHandleKind.Hwnd ? new Win32PopupWindow(desc) : null;

    // ShellExecuteW = the Win32 equivalent of Launcher::LaunchUriAsync: "open" verb → the OS default protocol
    // handler (browser/mailto). Returns an HINSTANCE-alike (>32 = success) — ignored, best-effort like WinUI's
    // TryInvokeLauncher (HyperLinkButton_Partial.cpp:172). nShowCmd 1 = SW_SHOWNORMAL.
    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint ShellExecuteW(nint hwnd, string lpOperation, string lpFile, string? lpParameters, string? lpDirectory, int nShowCmd);

    /// <summary>WinUI HyperlinkButton NavigateUri launch (HyperLinkButton_Partial.cpp:172).</summary>
    public void OpenUri(string uri) => ShellExecuteW(0, "open", uri, null, null, 1);

    // ── single-instance activation redirect (IPlatformApp.ActivationRedirected) ──────────────────────────────────────
    // A second launch of a single-instance app forwards its activation URI to this running instance via WM_COPYDATA
    // (FluentGpu.WindowsApi.Activation.SingleInstanceGate). The message lands in Win32Window.Handle32 (the WM_COPYDATA
    // case), which routes it here through s_activationRedirected. Static bridge because the message arrives on the
    // window (not the app) and the static WndProc has no app instance in hand — the single-window v1 host model means
    // last-constructed app wins, mirroring how AppHost mirrors OpenUri onto InputHooks.Current.Default.
    private static Action<string>? s_activationRedirected;

    /// <inheritdoc/>
    public event Action<string>? ActivationRedirected
    {
        add => s_activationRedirected += value;
        remove => s_activationRedirected -= value;
    }

    /// <summary>Raise <see cref="ActivationRedirected"/> on the UI thread. Called by <see cref="Win32Window"/>'s
    /// WM_COPYDATA case (which the OS dispatches on the window's own thread), so subscribers run UI-thread-safe.</summary>
    internal static void RaiseActivationRedirected(string payload) => s_activationRedirected?.Invoke(payload);

    // ── thumbnail-toolbar click (IPlatformApp.ThumbButtonClicked) ───────────────────────────────────────────────────
    // WM_COMMAND / THBN_CLICKED lands in Win32Window.Handle32 and routes here (static bridge, same single-window
    // rationale as the activation redirect). Payload is the button id (LOWORD(wParam)) — a plain int, TerraFX-free.
    private static Action<int>? s_thumbButtonClicked;

    /// <inheritdoc/>
    public event Action<int>? ThumbButtonClicked
    {
        add => s_thumbButtonClicked += value;
        remove => s_thumbButtonClicked -= value;
    }

    /// <summary>Raise <see cref="ThumbButtonClicked"/> on the UI thread. Called by <see cref="Win32Window"/>'s
    /// WM_COMMAND / THBN_CLICKED case (OS-dispatched on the window's own thread).</summary>
    internal static void RaiseThumbButtonClicked(int id) => s_thumbButtonClicked?.Invoke(id);

    // ── app navigation command (IPlatformApp.AppNavigationCommand) ──────────────────────────────────────────────────
    // WM_APPCOMMAND lands in Win32Window.Handle32 and routes here (static bridge, same single-window rationale as the
    // activation redirect). This is the message Windows defines for a mouse's side buttons and for keyboards with
    // dedicated Back/Forward keys — the same one browsers listen to. Payload is a small enum-as-int so the seam stays
    // TerraFX-free: 0 = Back, 1 = Forward.
    private static Action<int>? s_appNavigationCommand;

    /// <inheritdoc/>
    public event Action<int>? AppNavigationCommand
    {
        add => s_appNavigationCommand += value;
        remove => s_appNavigationCommand -= value;
    }

    /// <summary>Raise <see cref="AppNavigationCommand"/> on the UI thread. Called by <see cref="Win32Window"/>'s
    /// WM_APPCOMMAND case (OS-dispatched on the window's own thread). Returns true when a subscriber existed, so the
    /// window can report the command as handled instead of letting DefWindowProc pass it up the shell chain.</summary>
    internal static bool RaiseAppNavigationCommand(int which)
    {
        var handler = s_appNavigationCommand;
        if (handler is null) return false;
        handler(which);
        return true;
    }

    // ── global hot keys (RegisterHotKey) ────────────────────────────────────────────────────────────────────────────
    // A system-wide shortcut (Wavee's Ctrl+Alt+M) is registered against the MAIN window, so WM_HOTKEY lands in its
    // Handle32 on the UI thread whether or not the app has the focus. Static bridge, the single-window rationale above.
    private static Action<int>? s_hotKeyPressed;
    private static nint s_hotKeyWindow;

    /// <summary>Fired on the UI thread with the id of a pressed global hot key (<see cref="TryRegisterHotKey"/>).</summary>
    public static event Action<int>? HotKeyPressed
    {
        add => s_hotKeyPressed += value;
        remove => s_hotKeyPressed -= value;
    }

    /// <summary>Register a system-wide hot key (<paramref name="modifiers"/>: MOD_ALT 1, MOD_CONTROL 2, MOD_SHIFT 4, MOD_WIN 8;
    /// MOD_NOREPEAT is added) against <paramref name="hwnd"/>. False when another app holds the combination (or no window): the
    /// caller fails quietly. UI thread.</summary>
    public static bool TryRegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey)
    {
        if (hwnd == 0) return false;
        s_hotKeyWindow = hwnd;
        return RegisterHotKeyNative(hwnd, id, modifiers | 0x4000u /*MOD_NOREPEAT*/, virtualKey) != 0;
    }

    /// <summary>Release a hot key <see cref="TryRegisterHotKey"/> took. UI thread.</summary>
    public static void UnregisterHotKey(int id)
    {
        if (s_hotKeyWindow != 0) UnregisterHotKeyNative(s_hotKeyWindow, id);
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "RegisterHotKey")]
    private static partial int RegisterHotKeyNative(nint hwnd, int id, uint modifiers, uint vk);
    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "UnregisterHotKey")]
    private static partial int UnregisterHotKeyNative(nint hwnd, int id);

    /// <summary>Raise <see cref="HotKeyPressed"/>. Called by <see cref="Win32Window"/>'s WM_HOTKEY case.</summary>
    internal static bool RaiseHotKey(int id)
    {
        var handler = s_hotKeyPressed;
        if (handler is null) return false;
        handler(id);
        return true;
    }

    // ── taskbar button created (IPlatformApp.TaskbarButtonCreated) ──────────────────────────────────────────────────
    // The registered "TaskbarButtonCreated" message lands in Win32Window.Handle32 (runtime msg id, not a WM_* const)
    // and routes here. Callers re-add thumbnail buttons after explorer restart.
    private static Action? s_taskbarButtonCreated;

    /// <inheritdoc/>
    public event Action? TaskbarButtonCreated
    {
        add => s_taskbarButtonCreated += value;
        remove => s_taskbarButtonCreated -= value;
    }

    /// <summary>Raise <see cref="TaskbarButtonCreated"/> on the UI thread (explorer posts the registered message on the
    /// window's own thread).</summary>
    internal static void RaiseTaskbarButtonCreated() => s_taskbarButtonCreated?.Invoke();

    // ── OS color settings change (IPlatformApp.SystemColorsChanged) ─────────────────────────────────────────────────
    // WM_SETTINGCHANGE("ImmersiveColorSet") lands in Win32Window.Handle32 and routes here (static bridge, same single-
    // window rationale as the activation redirect above). The host re-reads OS dark/accent and re-themes live.
    private static Action? s_systemColorsChanged;

    /// <inheritdoc/>
    public event Action? SystemColorsChanged
    {
        add => s_systemColorsChanged += value;
        remove => s_systemColorsChanged -= value;
    }

    /// <summary>Raise <see cref="SystemColorsChanged"/> on the UI thread (the OS dispatches WM_SETTINGCHANGE on the
    /// window's own thread), so subscribers run UI-thread-safe.</summary>
    internal static void RaiseSystemColorsChanged() => s_systemColorsChanged?.Invoke();

    public void Dispose() { }
}

/// <summary>Pure logical-to-physical minimum-size conversion shared by the Win32 message path and unit tests.</summary>
internal static class MinTrackSizing
{
    public static int DipToPx(float dip, uint dpi)
        => dip <= 0f ? 0 : (int)MathF.Ceiling(dip * (dpi == 0 ? 96u : dpi) / 96f);
}

/// <summary>Pure classification/deadline math for display-paced native input waits.
/// <para><b>Deferrable</b> = a message the paced wait may pump without ending the wait early, so the frame that consumes
/// it is produced on the display tick: pointer MOTION and its companions only. The two wheel packets
/// (<see cref="WmPointerWheel"/>/<see cref="WmPointerHWheel"/>) are URGENT (scroll rework §1 #3): a notch authors its
/// scroll plan synchronously during dispatch (the host's urgent scroll sink) and the render thread poses it on its next
/// compositor tick, so a wheel packet parked behind the paced wait would only add a refresh of notch-to-present latency.
/// Wheel packets are NOT <see cref="IsMotion"/> (that census counts pointer-motion messages only). This class owns no
/// DIP scale: the hi-res wheel branch emits fractional notches (<c>WheelClassifier.HiResNotch</c>) the engine travels
/// with the feel's <c>WheelNotchDip</c>.</para></summary>
internal static class PacedInputWaitClassifier
{
    internal const uint WmSetCursor = 0x0020;
    internal const uint WmNcMouseMove = 0x00A0;
    internal const uint WmMouseMove = 0x0200;
    internal const uint WmNcPointerUpdate = 0x0241;
    internal const uint WmPointerUpdate = 0x0245;
    internal const uint WmPointerWheel = 0x024E;
    internal const uint WmPointerHWheel = 0x024F;

    // Wheel is URGENT (scroll rework §1 #3): a notch authors its plan during message dispatch and must never wait
    // behind a paced frame, so WM_POINTERWHEEL/HWHEEL are deliberately NOT in this set.
    internal static bool IsDeferrable(uint message) => message is
        WmSetCursor or WmNcMouseMove or WmMouseMove or WmNcPointerUpdate or WmPointerUpdate;

    internal static bool IsMotion(uint message) => message is
        WmNcMouseMove or WmMouseMove or WmNcPointerUpdate or WmPointerUpdate;

    internal static int RemainingMilliseconds(long deadlineQpc, long nowQpc)
    {
        long ticks = deadlineQpc - nowQpc;
        if (ticks <= 0) return 0;
        return Math.Max(1, (int)Math.Ceiling(ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
    }
}

public sealed unsafe partial class Win32Window : IPlatformWindow, IInputPacingSource
{
    // Win32 ABI constants (stable; defined locally to avoid TerraFX's per-prefix constant classes).
    private const uint WM_NCCREATE = 0x0081, WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_SIZE = 0x0005,
                       WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104,
                       WM_KEYUP = 0x0101, WM_SYSKEYUP = 0x0105, WM_SYSCHAR = 0x0106,
                       WM_CHAR = 0x0102, WM_ACTIVATE = 0x0006, WM_SETCURSOR = 0x0020, WM_CAPTURECHANGED = 0x0215,
                       // Sent when the OS is about to run something that must own input exclusively (a system modal
                       // dialog, a menu/scrollbar tracking loop it starts itself, drag-drop) — the one loss signal
                       // neither WM_POINTERCAPTURECHANGED nor WM_CAPTURECHANGED covers, since some of those paths
                       // never actually take capture away from us before running. Input-capture hardening cancels the
                       // held primary contact on it and returns false so DefWindowProc still completes the cancel.
                       WM_CANCELMODE = 0x001F,
                       WM_COPYDATA = 0x004A,   // single-instance activation redirect (SingleInstanceGate → ActivationRedirected)
                       WM_COMMAND = 0x0111,    // menu/accelerator/control; HIWORD==THBN_CLICKED (0x1800) = thumb-toolbar click
                       WM_APPCOMMAND = 0x0319, // mouse side buttons / Back-Forward keys (browser-style navigation)
                       WM_SETTINGCHANGE = 0x001A,   // OS settings change; lParam names the area ("ImmersiveColorSet" = dark-mode/accent)
                       WM_IME_STARTCOMPOSITION = 0x010D, WM_IME_ENDCOMPOSITION = 0x010E, WM_IME_COMPOSITION = 0x010F,
                       WM_IME_SETCONTEXT = 0x0281,
                       // Modal move/size loop keep-alive: DefWindowProc runs its OWN message pump while the user drags the
                       // window, so the app's frame loop is suspended. WM_SIZE already pumps a paint during a live RESIZE;
                       // a pure MOVE fires neither WM_SIZE nor WM_PAINT, so content froze and trailed the cursor. We bracket
                       // the loop (ENTER/EXITSIZEMOVE), repaint per position change (WM_MOVE), and run a timer so animations
                       // stay live even while the mouse is held still mid-drag. Safe only because keep-alive paints no longer
                       // block on vblank (IGpuDevice.SuppressLatencyWaitOnce); a blocking paint here would stall each step.
                       WM_MOVE = 0x0003, WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232, WM_TIMER = 0x0113,
                       WM_DROPFILES = 0x0233,   // OS file/folder drop (DragAcceptFiles); wParam = HDROP
                       WM_WINDOWPOSCHANGING = 0x0046,  // a LiveResize window paints the coming size ahead of it (PaintAheadOfSize)
                       WM_WINDOWPOSCHANGED = 0x0047;   // the placement edge outside the modal loop (PlacementChanged)

    private const nuint MoveLoopTimerId = 1;   // SetTimer id for the modal move/size loop keep-alive pump
    private const nuint LiftTimerId = 2;       // SetTimer id for the touchpad wheel-fallback silence-lift check (fires even when no frames pump)
    private const nuint PendingBoundsTimerId = 3;   // SetTimer id: a held full-screen window change no present committed is applied anyway
    private const nuint PresenceTimerId = 4;        // SetTimer id: the pointer-presence watch (SetPointerPresenceWatch)
    private const uint PresenceWatchMs = 100;
    private const uint PendingBoundsTimeoutMs = 250;
    private const uint CommitWaitMs = 100;          // the presenting thread's one bounded wait for the window thread to apply the change
    // ── Pointer input (EnableMouseInPointer): the WM_MOUSE* client stream is retired — mouse, touch and pen all arrive
    //    here as WM_POINTER* (PT_MOUSE/PT_TOUCH/PT_PEN/PT_TOUCHPAD). One contact = one PointerId; implicit contact→window capture
    //    replaces the SetCapture refcount. WM_POINTERWHEEL/HWHEEL REPLACE WM_MOUSEWHEEL/HWHEEL once mouse-in-pointer is on.
    private const uint WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247,
                       WM_POINTERLEAVE = 0x024A, WM_POINTERCAPTURECHANGED = 0x024C,
                       WM_POINTERWHEEL = 0x024E, WM_POINTERHWHEEL = 0x024F,
                       // DM_POINTERHITTEST (directmanipulation.h): the first message of a touchpad manipulation over a
                       // DManip-registered hwnd — the cue to SetContact(pointerId) for PT_TOUCHPAD (scroll-feel-rework-v2 §7).
                       DM_POINTERHITTEST = 0x0250;
    // ── hi-res wheel = fractional notches; touchpad wheel fallback = a contact stream ─────────────────────────────
    // A hi-res (sub-notch) MOUSE wheel has no lift: each packet is a FRACTIONAL notch (raw/120,
    // WheelClassifier.HiResNotch) on the same accumulating cubic a detented notch rides — WinUI InteractionTracker /
    // Chromium / Firefox smooth-wheel — so 120 raw units travel exactly one notch whether they arrive as one packet or
    // twenty, and the content stops where the wheel stopped (no silence-detected "lift", no coast).
    // Only TOUCHPAD-evidenced packets outside DirectManipulation (e.g. a pan over a popup) still form a Begin/Sample/End
    // contact stream (ScrollSource.Touchpad, DIP via WheelClassifier.TouchpadWheelSample) whose lift is packet silence
    // (PumpInto / LiftTimerId) — that End is flagged LiftDetectedLate.
    /// <summary>Default packet-silence (ms) after which a touchpad wheel-fallback gesture ends before any cadence is observed. The live
    /// threshold is <see cref="_fbLiftMs"/>, adaptive = clamp(1.4×median inter-packet gap, 50, 120). The End is
    /// stamped with the LAST packet's QPC/time, never the detection wall-clock.</summary>
    private const uint FallbackLiftDefaultMs = 80;
    private const uint FallbackLiftMinMs = 50, FallbackLiftMaxMs = 120;
    private uint _fbLiftMs = FallbackLiftDefaultMs;   // the live, cadence-adaptive silence threshold
    private bool _fbActive;         // a touchpad wheel-fallback contact stream is live (touchpad-evidenced packets flowing)
    private uint _fbLastMs;         // last fallback packet's message time — the synthesized lift stamp
    private long _fbLastQpc;        // last fallback packet's QPC stamp — the synthesized lift stamp
    private Point2 _fbLastPos;      // last fallback packet's position (the End position)
    private uint _fbPointerId;      // the pointer id the live stream opened with (one gesture at a time)
    // Observed inter-packet gaps (ms), a fixed ring — the adaptive lift threshold is 1.4× their median.
    private const int GapRingSize = 8;
    private readonly uint[] _gapRing = new uint[GapRingSize];
    private int _gapCount, _gapHead;
    // The silence-lift CHECK clock. MUST be monotonic wall time, never GetMessageTime (which only advances when a
    // message is RETRIEVED — a two-finger pan moves no cursor, so after the last packet nothing advanced it).
    private long _fbLastTick;       // Environment.TickCount64 when the last fallback packet was handled
    private long _fbLastArmTick;    // Environment.TickCount64 of the last SetTimer(LiftTimerId) arm
    private const long ISC_SHOWUICOMPOSITIONWINDOW = 0x80000000L;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const int HTCLIENT = 1;
    // ── custom-frame (WindowDesc.CustomFrame) non-client constants ────────────────────────────────────────────────────
    private const uint WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084, WM_NCACTIVATE = 0x0086,
                       WM_NCMOUSEMOVE = 0x00A0, WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2,
                       WM_NCLBUTTONDBLCLK = 0x00A3, WM_NCRBUTTONUP = 0x00A5, WM_NCMOUSELEAVE = 0x02A2,
                       WM_SYSCOMMAND = 0x0112;
    // Non-client pointer stream (mouse-in-pointer): caption interaction arrives as WM_NCPOINTER* — wParam packs the
    // pointer id in the LOW word and the WM_NCHITTEST result in the HIGH word (HTCAPTION/HTMIN/HTMAX/HTCLOSE); lParam is
    // physical SCREEN px (same as the legacy WM_NCLBUTTON* path). WM_NCHITTEST itself is unaffected and stays as-is.
    private const uint WM_NCPOINTERUPDATE = 0x0241, WM_NCPOINTERDOWN = 0x0242, WM_NCPOINTERUP = 0x0243;
    private const uint SIZE_MINIMIZED = 1;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const int HTCAPTION = 2, HTMINBUTTON = 8, HTMAXBUTTON = 9, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14,
                      HTCLOSE = 20;
    private const uint SC_SIZE = 0xF000, SC_MOVE = 0xF010, SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030,
                       SC_CLOSE = 0xF060, SC_RESTORE = 0xF120;
    private const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;
    private const uint TME_LEAVE = 0x0002, TME_NONCLIENT = 0x0010;
    private const uint MF_BYCOMMAND = 0x0, MF_ENABLED = 0x0, MF_GRAYED = 0x1;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint SWP_FRAMECHANGED = 0x0020, SWP_NOSIZE = 0x0001;
    // Page-mode (SPI WHEEL_PAGESCROLL) per-notch line-equivalent: the producer cannot see the viewport, so it approximates
    // ~0.875·vp by a fixed lines multiplier on the notch count.
    private const float PageScrollLinesEquivalent = 8.75f;
    // POINTER_INPUT_TYPE (winuser.h): the physical device class behind a WM_POINTER message.
    private const uint PT_TOUCH = 2, PT_PEN = 3, PT_MOUSE = 4, PT_TOUCHPAD = 5;
    // POINTER_BUTTON_CHANGE_TYPE (winuser.h): which button transitioned on this WM_POINTERDOWN/UP — maps a PT_MOUSE
    // contact back onto the engine's 0=left/1=right/2=middle convention (touch down is always the primary action; a pen
    // contact is primary unless its barrel is held, SECONDBUTTON = Windows' pen right-click).
    private const uint POINTER_CHANGE_FIRSTBUTTON_DOWN = 1, POINTER_CHANGE_FIRSTBUTTON_UP = 2,
                       POINTER_CHANGE_SECONDBUTTON_DOWN = 3, POINTER_CHANGE_SECONDBUTTON_UP = 4,
                       POINTER_CHANGE_THIRDBUTTON_DOWN = 5, POINTER_CHANGE_THIRDBUTTON_UP = 6,
                       POINTER_CHANGE_FOURTHBUTTON_DOWN = 7, POINTER_CHANGE_FOURTHBUTTON_UP = 8,
                       POINTER_CHANGE_FIFTHBUTTON_DOWN = 9, POINTER_CHANGE_FIFTHBUTTON_UP = 10;
    // Synthetic PointerId for caption events the NC path injects into the client stream — high enough never to collide
    // with a real OS pointer id (and past InputEventRing.IdSlots so it is simply not coalesced against a real contact).
    private const uint NcSyntheticPointerId = NonClientInput.SyntheticPointerId;   // shared with InputDispatcher's NC fallback
    // Private posted message: open the system menu at (x, y) screen px OUTSIDE the frame (IPlatformWindow.ShowSystemMenu
    // is called from input dispatch; TrackPopupMenu runs a modal loop, so it must not run inside RunFrame). WM_APP range.
    private const uint WM_FG_SHOWSYSMENU = 0x8000 + 0x0F51;
    // Private posted message: apply the held full-screen window change (IPlatformWindow.CommitPendingBounds from the render
    // thread). wParam = the pending change's generation; a message for an older one is a no-op.
    private const uint WM_FG_COMMITBOUNDS = 0x8000 + 0x0F52;
    // Private posted message: apply the size step held while the previous one painted ahead (PaintAheadOfSize). Posted when the step
    // arrives, so it runs after the previous step's SetWindowPos completed and before any step queued after it.
    private const uint WM_FG_APPLYHELDSTEP = 0x8000 + 0x0F53;
    // Private posted message: run a driven size loop (DriveSizeLoop). Posted, so it runs from the pump outside any frame, where a user's
    // press on the frame enters DefWindowProc's own loop.
    private const uint WM_FG_DRIVESIZELOOP = 0x8000 + 0x0F54;

    // `--fg nc` (EngineSwitches.NcDiag): trace custom-frame caption-button non-client input — which WM_NC* messages actually arrive over a
    // button and whether synthesis runs — to stderr. Off by default (zero cost); diagnoses "no hover / clicks don't
    // fire" with evidence instead of guesses.
    private static bool s_ncDiag => FluentGpu.Hosting.EngineSwitches.NcDiag;
    // Default-on production path; `--fg no-precise-wait` is the same-binary A/B/fallback switch.
    private static bool s_preciseWait => FluentGpu.Hosting.EngineSwitches.PreciseWait;

    private const uint CS_VREDRAW = 0x0001, CS_HREDRAW = 0x0002;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WsMaximize = 0x01000000;
    private const uint WsMaximizeBox = 0x00010000, WsSysMenu = 0x00080000, WsExTopmost = 0x00000008, WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000, WsExAppWindow = 0x00040000;
    /// <summary>WindowDesc.NoActivate: shows never activate, an activation redirect never brings the window up.</summary>
    private bool _noActivate;
    /// <summary>The window was created never to take the foreground (WindowDesc.NoActivate).</summary>
    internal bool NeverActivates => _noActivate;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int SW_MAXIMIZE = 3;
    private const int SW_SHOWNOACTIVATE = 4;   // WinUser.h — restores a minimized window to its last size/position without activating it
    private const int CW_USEDEFAULT = unchecked((int)0x80000000);
    private const int SW_SHOW = 5, SW_HIDE = 0;
    private const uint WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
    private const uint PM_NOREMOVE = 0x0000, PM_REMOVE = 0x0001;
    private const uint QS_ALLINPUT = 0x04FF;
    private const uint MWMO_INPUTAVAILABLE = 0x0004;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002; // Windows 10 1803+
    private const uint TIMER_MODIFY_STATE = 0x0002;
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint WAIT_OBJECT_0 = 0x00000000, WAIT_TIMEOUT = 0x00000102, WAIT_FAILED = 0xFFFFFFFF;
    private const int GWLP_USERDATA = -21;
    private const int IDC_ARROW = 32512;
    private const uint SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040, SWP_HIDEWINDOW = 0x0080;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    // OS file/folder drop is handled by Win32DropTarget (a hand-rolled OLE IDropTarget registered via RegisterDragDrop);
    // its shell32/ole32 P/Invokes live there. (The WM_DROPFILES constant below is retained but inert — RegisterDragDrop
    // suppresses WM_DROPFILES.)

    // ── single-instance tag (docs/plans/evidence-diagnostics-implementation.md §A.7) ──
    // The primary of a single-instance app stamped its instance id on FluentGpu.Pal.InstanceIdentity when it won the
    // election; the window it creates carries that id's tag as a window property, so a secondary launch of the SAME id
    // redirects here and one of ANOTHER id (a --profile run beside the user's own) never does (SingleInstanceGate).
    [LibraryImport("user32.dll", EntryPoint = "SetPropW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInstanceProp(nint hWnd, string lpString, nint hData);

    // ── pointer-input interop (winuser.h; not in TerraFX's static-import set, declared locally like the Win32App P/Invokes) ──
    // EnableMouseInPointer is process-wide and irreversible: after it, the mouse no longer raises WM_MOUSE*/WM_MOUSEWHEEL —
    // it raises WM_POINTER* with PT_MOUSE. Returns FALSE if a hook/another component already disabled the conversion.
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnableMouseInPointer([MarshalAs(UnmanagedType.Bool)] bool fEnable);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerType(uint pointerId, uint* pointerType);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerInfo(uint pointerId, POINTER_INFO* pointerInfo);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerDevice(nint device, POINTER_DEVICE_INFO* pointerDevice);

    // Drains the OS-coalesced history of ONE pointer's WM_POINTERUPDATE: entriesCount entries, NEWEST first (index 0).
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerInfoHistory(uint pointerId, uint* entriesCount, POINTER_INFO* pointerInfo);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerTouchInfo(uint pointerId, POINTER_TOUCH_INFO* touchInfo);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPointerPenInfo(uint pointerId, POINTER_PEN_INFO* penInfo);

    // Display-refresh query (diagnostic-only, --fg fps resize line). GetDeviceCaps(VREFRESH) on the window DC reports the
    // vertical refresh (Hz) of the display this window is on — the honest panel/mode rate to compare against the observed
    // present cadence (a maximize that locks to 60 on a logged 120 Hz panel is a present/GPU miss-vblank, not a mode drop).
    private const int VREFRESH = 116;   // wingdi.h GetDeviceCaps index
    [LibraryImport("user32.dll")] private static partial nint GetDC(nint hWnd);
    [LibraryImport("user32.dll")] private static partial int ReleaseDC(nint hWnd, nint hdc);
    [LibraryImport("gdi32.dll")] private static partial int GetDeviceCaps(nint hdc, int index);

    /// <summary>Vertical refresh (Hz) of the display this window is currently on, via <c>GetDeviceCaps(VREFRESH)</c> on the
    /// window DC. Returns 0 when unknown (the driver reports 0/1 = "device default"). Diagnostic-only (the --fg fps
    /// resize line); call sparingly (once per size change), not per frame. DirectManipulation no longer has a pacer to
    /// re-point at this rate — it is driven once per PRODUCED frame from <see cref="FluentGpu.Pal.FrameClock"/>
    /// (scroll-v3-plan-2026-08-17.md §5.2), not a fixed millisecond interval.</summary>
    public int CurrentRefreshHz()
    {
        nint hdc = GetDC((nint)_hwnd);
        if (hdc == 0) return 0;
        try { int hz = GetDeviceCaps(hdc, VREFRESH); return hz <= 1 ? 0 : hz; }
        finally { ReleaseDC((nint)_hwnd, hdc); }
    }

    // POINTER_INFO (winuser.h) — common to every pointer type. Sequential layout; only the fields the pump reads are
    // named meaningfully, the remainder are padding-faithful placeholders so the OS writes land at the right offsets.
    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType;            // POINTER_INPUT_TYPE (PT_TOUCH/PT_PEN/PT_MOUSE/PT_TOUCHPAD)
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public nint sourceDevice;           // HANDLE
        public nint hwndTarget;             // HWND
        public POINT ptPixelLocation;       // predicted SCREEN px (motion-corrected for touch)
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;                 // message timestamp (system tick); 0 ⇒ fall back to Now()
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;       // POINTER_BUTTON_CHANGE_TYPE
    }

    private const uint POINTER_DEVICE_TYPE_TOUCH_PAD = 4;
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct POINTER_DEVICE_INFO
    {
        public uint displayOrientation;
        public nint device;
        public uint pointerDeviceType;
        public nint monitor;
        public uint startingCursorId;
        public ushort maxActiveContacts;
        public fixed char productString[520];
    }

    // POINTER_TOUCH_INFO (winuser.h) — pressure is 0..1024 (0 when the digitizer reports none).
    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT rcContact;
        public RECT rcContactRaw;
        public uint orientation;
        public uint pressure;               // 0..1024
    }

    // POINTER_PEN_INFO (winuser.h) — pressure is 0..1024 (0 when the digitizer reports none).
    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;               // 0..1024
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    private const string ClassName = "FluentGpuWindow";
    private static ushort s_atom;
    [ThreadStatic] private static Win32Window? s_constructing;

    private readonly HWND _hwnd;
    // Precision-touchpad wheel detection (latched per gesture). A detented mouse wheel always reports the HIWORD delta as
    // an EXACT multiple of WHEEL_DELTA (120); a precision touchpad streams high-resolution sub-120 / non-multiple deltas
    // (MS "highResolutionScrollingAware" docs; Chromium uses the same signature). GetPointerInfo/GetPointerDevice do NOT
    // surface PT_TOUCHPAD for these PT_MOUSE-promoted wheel messages on this hardware, so the delta signature — not the
    // device API — is the reliable classifier. We latch the mode for the whole gesture and only re-evaluate after an idle
    // gap, so a stray 120-multiple mid-stream can't flip the physics path (a true mouse is always 120-multiples).
    private uint _lastWheelMs;
    // The pure wheel classifier (FluentGpu.Scroll.Runtime.WheelClassifier): device evidence → Touchpad; sub-notch delta →
    // hi-res; else a detented mouse — latched per gesture, re-evaluated after a WheelClassifier.GestureGapMs silence.
    private FluentGpu.Scroll.Runtime.WheelClassifier _wheelClassifier;
    // Detented signed per-axis carryover: accumulate raw ×120 units, emit whole notches per 120 crossed, keep the
    // signed remainder. Reset with the gesture on an idle gap.
    private int _wheelAccumX, _wheelAccumY;
    // The host's URGENT scroll sink (IPlatformWindow.SetScrollInputSink): a wheel notch is delivered synchronously from
    // the message itself so its plan is authored before any frame runs; null ⇒ queue it like every other event.
    private Action<FluentGpu.Scroll.Runtime.ScrollInputEvent>? _scrollSink;

    /// <inheritdoc cref="IPlatformWindow.SetScrollInputSink"/>
    public void SetScrollInputSink(Action<FluentGpu.Scroll.Runtime.ScrollInputEvent>? sink) => _scrollSink = sink;

    /// <summary>Deliver a scroll input: synchronously through the urgent sink when the host installed one, else queued.</summary>
    private void DeliverScroll(in FluentGpu.Scroll.Runtime.ScrollInputEvent e, PointerKind pointer, uint timestampMs)
    {
        if (_scrollSink is { } sink) sink(e);
        else _queue.Enqueue(InputEvent.ForScroll(in e, pointer, timestampMs));
    }


    private readonly Dictionary<nint, bool> _touchpadDeviceCache = new();   // source HANDLE -> POINTER_DEVICE_TYPE_TOUCH_PAD
    private readonly GCHandle _self;
    private sealed class PendingInputQueue
    {
        private readonly InputEventRing _ring = new();
        internal long MoveEvents;
        internal long CoalescedMoveEvents;

        internal void Enqueue(InputEvent input)
        {
            int before = _ring.Count;
            _ring.Write(in input);
            if (input.Kind == InputKind.PointerMove)
            {
                MoveEvents++;
                if (_ring.Count == before) CoalescedMoveEvents++;
            }
        }

        internal int MoveTo(InputEventRing destination) => _ring.MoveTo(destination);
    }

    internal readonly record struct InputPacingDiagnostics(
        long MotionMessages, long MoveEvents, long CoalescedMoveEvents, long DeadlineWakes, long UrgentBreaks);

    private readonly PendingInputQueue _queue = new();
    private long _pacedMotionMessages, _pacedDeadlineWakes, _pacedUrgentBreaks;

    internal InputPacingDiagnostics InputPacingSnapshot => new(
        _pacedMotionMessages, _queue.MoveEvents, _queue.CoalescedMoveEvents, _pacedDeadlineWakes, _pacedUrgentBreaks);
    /// <summary><see cref="IInputPacingSource"/>: the monotonic count of paced waits a non-deferrable message broke early,
    /// mirrored onto <see cref="FrameStats.PacedUrgentBreaks"/> by the host every frame (always-on P0 counter). Must sit
    /// at ~0 during a wheel glide now that wheel packets are deferrable.</summary>
    public long PacedUrgentBreaks => _pacedUrgentBreaks;
    private Win32TextInput _textInput = null!;   // created right after the HWND exists (WndProc IME cases route to it)
    private UiaProviderCcw* _uiaProvider;        // the window's minimal UIA root provider (the live-region announcer)
    private int _w, _h;
    // The EFFECTIVE scale (px per engine DIP) = _rawDpiScale × _zoom — every engine DIP↔px conversion in this file
    // reads it (hit-testing, pointer/wheel px→DIP, touchpad calibration, popup placement). OS-chrome metrics (frame
    // outsets, resize bands, min-track sizing) deliberately do NOT: they query GetDpiForWindow raw, because app zoom
    // must never resize the OS frame.
    private float _scale = 1f;
    private float _rawDpiScale = 1f;   // the OS per-monitor DPI scale alone (dpi/96) — updated on WM_DPICHANGED
    private float _zoom = 1f;          // the browser-style app zoom (ZoomLadder-clamped); survives monitor hops
    private bool _closed;
    // Detached-window minimum CLIENT size (physical px); (0,0) = no clamp (the primary window is untouched). Converted to
    // a window (outer) minimum in the WM_GETMINMAXINFO handler via AdjustWindowRectExForDpi (client → window rect).
    // Descriptor minimum CLIENT size (logical DIP) is resolved against the live per-monitor DPI on each query.
    private readonly Size2 _minClientDip;
    private Size2 _minClientPx;
    // WindowDesc.MaxClientSizeDip: the opt-in maximum CLIENT size (logical DIP), resolved against the live DPI on each
    // WM_GETMINMAXINFO exactly like the descriptor minimum; an empty axis keeps USER32's maximum tracking size.
    private readonly Size2 _maxClientDip;
    private DropRegistration? _dropReg;   // OS file/folder drop registration (Win32DropTarget IDropTarget); null = not registered
    // The DirectManipulation touchpad producer (scroll-feel-rework-v2 §7, Phase D). null = unavailable (MTA thread /
    // CoCreate failed) OR session-disabled after a wedge — either way the §3.3 wheel-fallback classifier owns the
    // touchpad. Created per top-level window only (Win32PopupWindow has none → popups keep the fallback, §7).
    private Win32DirectManipulation? _dm;

    // ── custom-frame state (WindowDesc.CustomFrame): engine-reported NC regions + NC-pointer synthesis ──────────────
    private readonly bool _customFrame;
    // WindowDesc.Composited: the visible pixels are a DComp flip surface bound to the HWND (WS_EX_NOREDIRECTIONBITMAP, no
    // redirection bitmap). DWM re-composites that surface at the HWND's new screen position on a pure move, so a composited
    // window needs NO per-step WM_MOVE repaint to track the cursor — the per-step paint is pure overhead/lag there.
    private readonly bool _composited;
    // WindowDesc.LiveResize: a composited window that paints every size step at once (no throttle), ahead of the size
    // (PaintAheadOfSize), and keeps its move-loop keep-alive ticks during the resize, instead of the composited full defer.
    private readonly bool _liveResize;
    // PaintAheadOfSize: inside the WM_WINDOWPOSCHANGING whose size the host is painting (IPlatformWindow.PaintingAheadOfSize), the
    // client size that frame was presented at (its WM_SIZE needs no second paint), and the size before it (UserResizeEpoch compares
    // the WM_SIZE with that, not with the size already reported ahead).
    private bool _paintingAhead;
    private int _aheadW, _aheadH, _aheadFromW, _aheadFromH;
    private bool _aheadTaken;        // the last WM_SIZE was that size: what the window shows of it is painted
    private WINDOWPOS _heldStep;     // a step that arrived inside the previous step's paint (ApplyHeldStep)
    private bool _heldStepPending;
    // > 0 while the engine's own SetWindowPos runs (a client-size, full-screen or DPI change, or the bounds of a window without
    // LiveResize): the host is already laying that size out or will at its next frame, so no frame is painted ahead of it from inside
    // the call. The bounds of a LiveResize window are not such a call: see SetBoundsPx.
    private int _engineWindowPos;
    // WindowDesc.Resizable false: the edge/corner sizing hits answer HTBORDER and the maximize box is dropped. The thick
    // frame itself stays, so the frame metrics (AdjustForFrame), the DWM shadow and the rounded corners are unchanged.
    private readonly bool _resizable;
    // The creation styles: AdjustForFrame's standard-frame branch must match them (a tool window has a shorter caption).
    private readonly uint _style, _exStyle;
    private TitleBarRegion[] _ncRegions = [];
    private int _ncRegionCount;
    private TitleBarHit _ncHover = TitleBarHit.Client;   // Client = "none of our buttons" sentinel in NC context
    private TitleBarHit _ncPress = TitleBarHit.Client;
    private bool _ncInside;       // pointer currently in the non-client area (clears stale engine hover on entry)
    private bool _ncTracking;     // TME_NONCLIENT leave-tracking armed (legacy WM_NCMOUSE* fallback only)
    private bool _ncPointerSeen;  // a WM_NCPOINTER* arrived → the legacy WM_NCMOUSE* fallback stands down (no double-fire)
    private bool _active = true;  // WM_(NC)ACTIVATE — IsActive pull side
    // ── the primary contact (input-capture hardening) ───────────────────────────────────────────────────────────────
    // The primary mouse/pen contact currently down in the client (set/cleared in PointerDownUp, cleared on its
    // WM_POINTERCAPTURECHANGED and by every loss path through CancelPrimaryContact).
    private uint _primaryDownId;
    private bool _primaryDown;
    // The pen contact went down with its barrel held (PenContactButton): its release is the secondary (context) action
    // whatever ButtonChangeType the up carries.
    private bool _penBarrelContact;
    // ── input capture hardening (2026-09-22) ────────────────────────────────────────────────────────────────────────
    // Mouse-in-pointer's implicit per-contact capture (§ above) is the ONLY thing that used to hold a drag: nothing
    // stopped that implicit capture from being silently dropped mid-gesture — a WM_POINTERLEAVE synthesizes a park move
    // to OffscreenDip (-10000,-10000) for whatever contact is still "down" in engine terms, and a latched OnDrag node
    // (a Slider track scrub, a captured drag) took that as a real sample: the picture (or the slider thumb) flings
    // across the desktop to the offscreen park point. A REAL Win32 SetCapture on the primary mouse press closes every
    // one of the OS-visible loss paths (WM_CAPTURECHANGED, WM_CANCELMODE) with one signal, on top of the existing
    // per-pointer WM_POINTERCAPTURECHANGED; CancelPrimaryContact is the ONE place that tears the engine's notion of
    // "primary contact held" down, so every loss path funnels through the same cancel + the same diagnostic line.
    private bool _captureHeld;   // true between the primary MOUSE press's SetCapture and its release/loss
    private bool _fullscreen;
    private bool _windowedWasZoomed;
    private nint _windowedStyle;
    private RECT _windowedRect;
    private int _windowedClientW, _windowedClientH;   // the client size when full screen was entered: the exit's target client size
    // A full-screen window change held for the first frame presented at its client size (SetFullscreen, deferred path): the
    // style + rect wait here until the presenting thread commits them (CommitPendingBounds), or the timer applies them anyway.
    private volatile bool _boundsPending;
    private bool _pendingOn;
    private RECT _pendingRect;
    private nint _pendingStyle;
    private int _pendingClientW, _pendingClientH;
    private long _pendingSinceQpc;
    private bool _applyingPending;            // inside ApplyPendingBounds's SetWindowPos (its WM_SIZE needs no paint)
    private bool _changingStyle;              // inside ApplyFullscreenBounds's style change: a WM_SIZE there is not the window's new size
    private bool _styleChangeSized;           // ...and one arrived, and was not adopted
    private volatile int _pendingGen;         // bumped per deferred request; WM_FG_COMMITBOUNDS carries the one it was posted for
    private volatile int _commitPostedGen;    // the generation a commit was already posted for: later presents do not wait again
    private HANDLE _boundsAppliedEvent;       // auto-reset: the window thread applied the held change (lazy)
    private uint _windowThreadId;             // the thread that created the HWND (its messages run there)
    private HANDLE _preciseWaitTimer;       // lazy one-shot timer for display-rate waits
    private bool _preciseWaitUnavailable;   // sticky creation failure => plain timeout forever
    private HANDLE _presentAckEvent;        // auto-reset: general cross-thread Wake signal waited with messages (not message-only)
    private Win32CompositorClock? _compositorClock;
    // The window's TRUE per-monitor refresh period (Stopwatch/QPC domain; 0 = unknown), re-derived by
    // OnDisplayChanged on WM_DISPLAYCHANGE and WM_EXITSIZEMOVE. NOT read from DwmGetCompositionTimingInfo(HWND.NULL),
    // which is primary-monitor-global by API contract and so never notices a window dragged onto a secondary
    // display running a different rate. Cached — QueryDisplayConfig is a cold, multi-syscall query, never run per frame.
    private long _displayRefreshPeriodQpc;
    // The monitor DisplayRefreshPeriodQpc was last derived for — set alongside it in OnDisplayChanged. WM_MOVE
    // compares against this (cheap: one MonitorFromWindow call, no allocation) to catch a monitor hop that fires
    // neither WM_DISPLAYCHANGE nor WM_EXITSIZEMOVE (a keyboard snap / Win+Shift+Arrow move).
    private HMONITOR _monitor;
    private bool _wasZoomed;      // WM_SIZE edge-detect → InputKind.WindowStateChanged
    private bool _inMoveSizeLoop; // WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE modal loop
    private bool _sizedInMoveSizeLoop; // true once this modal loop has delivered WM_SIZE (edge resize, not pure titlebar move)
    private long _lastModalPaintMs;
    // One modal loop's cost, reported once at WM_EXITSIZEMOVE: "sluggish" is otherwise unfalsifiable. ticks = how many
    // keep-alive WM_TIMERs the loop let through at all (the loop peeks for mouse input and can starve them), paints =
    // how many of those actually asked for a frame.
    private long _moveLoopStartMs;
    private int _moveLoopTicks, _moveLoopPaints;
    private const int ModalResizeMinIntervalMs = 33;   // ~30 Hz live relayout for redirection-bitmap windows / move ticks
    private static readonly Point2 OffscreenDip = new(-10000f, -10000f);

    // ── single-instance activation redirect (WM_COPYDATA receiver) ──────────────────────────────────────────────────
    // COPYDATASTRUCT is not in the TerraFX static-import surface, so it is declared locally (the file's convention for
    // ABI shapes TerraFX omits; SetForegroundWindow IS in TerraFX and is used directly, like ShowWindow/SetWindowPos
    // elsewhere here). The cookie MUST equal FluentGpu.WindowsApi.Activation.SingleInstanceGate.ActivationCopyDataCookie
    // ('F''G''A''C') — the two assemblies are independent peers and cannot share the constant.
    private const nuint ActivationCopyDataCookie = 0x46474143;
    private const uint THBN_CLICKED = 0x1800;          // winuser.h — thumbnail-toolbar click notification
    // WM_APPCOMMAND (winuser.h): the command is GET_APPCOMMAND_LPARAM(lParam) = HIWORD(lParam) & ~FAPPCOMMAND_MASK.
    private const int FAPPCOMMAND_MASK = 0xF000;
    private const int APPCOMMAND_BROWSER_BACKWARD = 1, APPCOMMAND_BROWSER_FORWARD = 2;
    private const uint MsgfltAllow = 1;                // MSGFLT_ALLOW — ChangeWindowMessageFilterEx
    private static uint s_taskbarButtonCreatedMsg;     // RegisterWindowMessageW("TaskbarButtonCreated")
    private static uint s_testInputMsg;                // RegisterWindowMessageW("FluentGpu.TestInput"); 0 unless --fg test-input

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public nuint dwData; public uint cbData; public nint lpData; }

    public Win32Window(in WindowDesc desc)
    {
        float requestedW = MathF.Max(1f, desc.SizePx.Width);
        float requestedH = MathF.Max(1f, desc.SizePx.Height);
        _w = (int)requestedW;
        _h = (int)requestedH;
        _customFrame = desc.CustomFrame;   // must be set BEFORE CreateWindowExW: WM_NCCALCSIZE fires during creation
        _composited = desc.Composited;     // gates the WM_MOVE per-step repaint: DWM relocates the DComp surface on a pure move
        _minClientDip = desc.MinClientSizeDip; // WM_GETMINMAXINFO may run inside CreateWindowExW
        _maxClientDip = desc.MaxClientSizeDip;
        _liveResize = desc.LiveResize && desc.Composited;
        _resizable = desc.Resizable;       // WM_NCHITTEST may run inside CreateWindowExW
        // A custom-frame TOOL window keeps no system menu: DWM otherwise draws its small caption close button over the
        // reclaimed caption strip (the client's top-right corner) — the engine draws all the chrome there is.
        _style = StyleFor(desc.Resizable, desc.ToolWindow, desc.CustomFrame, desc.Maximizable);
        _noActivate = desc.NoActivate;
        // NoActivate: WS_EX_NOACTIVATE keeps a click (and the system) from activating it; WS_EX_APPWINDOW keeps its taskbar button.
        _exStyle = (desc.Composited ? (uint)WS_EX_NOREDIRECTIONBITMAP : 0u)
            | (desc.Topmost ? WsExTopmost : 0u) | (desc.ToolWindow ? WsExToolWindow : 0u)
            | (desc.NoActivate ? WsExNoActivate | WsExAppWindow : 0u);
        _self = GCHandle.Alloc(this);

        HINSTANCE hinst = GetModuleHandleW(null);

        if (s_atom == 0)
        {
            // Process-wide + irreversible: route the mouse through the unified WM_POINTER pipeline (PT_MOUSE) so the one
            // pump path serves mouse, touch and pen. Done once at first window creation, before any window exists.
            EnableMouseInPointer(true);
            // Explorer broadcasts this registered message when the window's taskbar button exists (and again if
            // explorer restarts). ThumbBarAddButtons is only legal after it; cached once, compared in Handle32.
            fixed (char* tbb = "TaskbarButtonCreated")
                s_taskbarButtonCreatedMsg = RegisterWindowMessageW(tbb);
            if (FluentGpu.Hosting.EngineSwitches.TestInput)
                fixed (char* tim = Win32TestInput.MessageName)
                    s_testInputMsg = RegisterWindowMessageW(tim);
            fixed (char* cn = ClassName)
            {
                WNDCLASSEXW wc = default;
                wc.cbSize = (uint)sizeof(WNDCLASSEXW);
                wc.style = CS_HREDRAW | CS_VREDRAW;
                wc.lpfnWndProc = &StaticWndProc;
                wc.hInstance = hinst;
                wc.hCursor = LoadCursorW(default, (char*)IDC_ARROW);
                // Window icon (taskbar / Alt-Tab / NC): load the deployed multi-res app .ico explicitly. This sets the
                // LIVE window's icon (overriding any stale per-exe icon cache) and is id-independent — LoadIcon(hinst,1)
                // fails because the .NET SDK doesn't fix the <ApplicationIcon> at resource id 1. AppContext.BaseDirectory
                // is the exe/asset dir for run / AOT-publish / MSIX-install alike. Null-safe (no-op if the .ico is absent).
                nint appIcon = LoadAppIcon();
                if (appIcon != 0) { wc.hIcon = (HICON)appIcon; wc.hIconSm = (HICON)appIcon; }
                wc.lpszClassName = cn;
                s_atom = RegisterClassExW(&wc);
            }
        }

        RECT rc = new() { left = 0, top = 0, right = _w, bottom = _h };
        AdjustForFrame(&rc);
        int createX = CW_USEDEFAULT, createY = CW_USEDEFAULT, createW = rc.right - rc.left, createH = rc.bottom - rc.top;
        uint createStyle = _style;

        // A RESTORED placement (WindowDesc.InitialBoundsPx): the window is created AT the resolved normal rect, on the monitor
        // it lies on (so it is born at that monitor's DPI), and maximized there through WS_MAXIMIZE with that rect as its
        // restore rect. CreateWindowEx applies the maximize while the window is still hidden, so the host's first layout, its
        // swapchain and the first frame are already at the final size: nothing moves or resizes once it is shown.
        bool restore = desc.InitialBoundsPx.W > 1f && desc.InitialBoundsPx.H > 1f;
        WindowRestorePlan plan = default;
        if (restore)
        {
            plan = Win32Placement.Resolve(desc.InitialBoundsPx, desc.InitialMaximized && desc.Resizable && desc.Maximizable, desc.CustomFrame, desc.Resizable, desc.ToolWindow);
            createX = (int)plan.BoundsPx.X; createY = (int)plan.BoundsPx.Y;
            createW = (int)plan.BoundsPx.W; createH = (int)plan.BoundsPx.H;
            if (plan.Maximized) createStyle |= WsMaximize;
        }

        s_constructing = this;
        fixed (char* cn = ClassName)
        fixed (char* title = desc.Title)
        {
            _hwnd = CreateWindowExW(
                _exStyle, cn, title, createStyle,
                createX, createY, createW, createH,
                HWND.NULL, HMENU.NULL, hinst, (void*)GCHandle.ToIntPtr(_self));
        }
        s_constructing = null;
        _windowThreadId = GetCurrentThreadId();
        if (InstanceIdentity.Current is { Length: > 0 } instanceId)
            SetInstanceProp((nint)_hwnd.Value, InstanceIdentity.WindowPropertyName, (nint)InstanceIdentity.TagOf(instanceId));
        _textInput = new Win32TextInput(_hwnd);
        // The SIP occluded-rect arithmetic converts screen px → engine DIP, so it needs the EFFECTIVE scale
        // (DPI × zoom) — not the raw window DPI it could query itself.
        _textInput.EffectiveScale = () => _scale <= 0f ? 1f : _scale;
        // UIPI otherwise drops the registered TaskbarButtonCreated broadcast (explorer → this HWND). Best-effort.
        if (s_taskbarButtonCreatedMsg != 0)
            ChangeWindowMessageFilterEx(_hwnd, s_taskbarButtonCreatedMsg, MsgfltAllow, null);
        // Create this before the window is handed to AppHost: Wake may be called from the render thread, so lazy
        // creation in Wake/WaitForWork would race and could leave the waiter observing a different handle.
        _presentAckEvent = CreateEventW(null, BOOL.FALSE, BOOL.FALSE, null);

        // Re-run WM_NCCALCSIZE under the custom-frame policy (it already ran during creation with _customFrame set,
        // but a frame-changed pass is the documented way to make the new client geometry stick).
        if (_customFrame)
        {
            SetWindowPos(_hwnd, HWND.NULL, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        _wasZoomed = IsZoomed(_hwnd);

        uint dpi = GetDpiForWindow(_hwnd);
        _rawDpiScale = dpi == 0 ? 1f : dpi / 96f;
        _zoom = ZoomLadder.Clamp(desc.Zoom);
        _scale = _rawDpiScale * _zoom;
        // The physical window size is seeded from the RAW DPI scale only — deliberately NOT the effective scale: a
        // persisted zoom must not grow (or shrink) the physical window at startup. Browser behavior: the window stays
        // put and the DIP viewport shrinks/grows instead (ClientSizePx / _scale — the host's EnsureSize re-lays-out).
        // A restored placement is already the outer rect the user left: it is not resized to SizePx.
        if (!restore)
            ResizeClientPhysical((int)MathF.Round(requestedW * _rawDpiScale), (int)MathF.Round(requestedH * _rawDpiScale));

        RefreshClientSize();
        if (restore)
        {
            var outer = OuterBoundsPx;
            Diag.Line(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[window.placement] created rect={outer.X:0},{outer.Y:0},{outer.W:0},{outer.H:0} normal={plan.BoundsPx.X:0},{plan.BoundsPx.Y:0},{plan.BoundsPx.W:0},{plan.BoundsPx.H:0} " +
                $"max={(IsZoomed(_hwnd) ? 1 : 0)} client={_w}x{_h} predicted={plan.ClientSizeDip.Width * plan.DpiScale:0}x{plan.ClientSizeDip.Height * plan.DpiScale:0} dpi={dpi} clamped={(plan.Clamped ? 1 : 0)}"));
        }
        // Seed the true per-monitor refresh so a caller reading DisplayRefreshPeriodQpc before the first
        // WM_DISPLAYCHANGE/WM_EXITSIZEMOVE still gets a real value instead of the "unknown" 0. _compositorClock is
        // still null here, so OnDisplayChanged's Reprobe call is a harmless no-op at this point.
        OnDisplayChanged();

        // Register this top-level window as an OS file/folder drop target via the SAFE hand-rolled OLE IDropTarget
        // (Win32DropTarget) — restoring drag-over HOVER feedback (DragEnter/Over/Leave → the engine external-drop seam)
        // and the OS drop-effect cursor, which WM_DROPFILES cannot. Best-effort: null on a non-STA thread / if it fails
        // (the window then receives no OS drops). Revoked in Dispose. (RegisterDragDrop SUPPRESSES WM_DROPFILES.)
        // Drop points enter the engine as layout DIP, so the px→DIP divide must use the EFFECTIVE scale (DPI × zoom).
        // F110: a window that opts out (WindowDesc.SkipDropAndTouchpad - the video pop-out) skips the OLE registration and the
        // DirectManipulation viewport below; both stay null, which every reader and Dispose already treat as "not registered".
        _dropReg = desc.SkipDropAndTouchpad ? null : Win32DropTarget.Register(_hwnd, () => _scale <= 0f ? 1f : _scale);

        // The DirectManipulation touchpad CONTACT producer: emits a Begin/Sample/End ScrollSource.Touchpad contact stream
        // from real PT_TOUCHPAD contacts — no OS inertia is configured; the fling is authored by the engine from the
        // contact ring at the lift. Created AFTER the drop target so COM is already STA-init'd. Null on failure ⇒ the
        // touchpad wheel-fallback contact stream (WheelClassifier rule 1) owns the touchpad.
        _dm = desc.SkipDropAndTouchpad ? null : Win32DirectManipulation.TryCreate(this, _hwnd);

        // A minimal UIA root provider for the window (served via WM_GETOBJECT) + the live-region announcer the app reaches
        // through InputHooks.Announce. Best-effort a11y: a null/failed provider just means no screen-reader announcements.
        _uiaProvider = UiaProviderCcw.Create((nint)_hwnd);
        // Process-wide seam, first live window wins: a pop-out / secondary window must not take the announcer over from the main
        // window (and, below, must not null it on close). Dispose releases it only when THIS window still owns it.
        if (FluentGpu.Hooks.InputHooks.Current.Default.Announce is null)
        {
            _announceDelegate = AnnounceUia;
            FluentGpu.Hooks.InputHooks.Current.Default.Announce = _announceDelegate;
        }
    }

    /// <summary>Desired-client → window-rect outsets. Standard frame: <c>AdjustWindowRectEx</c>. Custom frame: the
    /// caption is reclaimed as client (WM_NCCALCSIZE keeps the top at 0 inset), so only the L/R/B thin frame remains.</summary>
    private void AdjustForFrame(RECT* rc)
    {
        if (!_customFrame)
        {
            AdjustWindowRectEx(rc, _style, false, _exStyle);
            return;
        }
        uint dpi = _hwnd != HWND.NULL ? GetDpiForWindow(_hwnd) : 96u;
        if (dpi == 0) dpi = 96u;
        int padded = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        int fx = padded + GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi);
        int fy = padded + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi);
        rc->left -= fx; rc->right += fx; rc->bottom += fy;   // top unchanged: the client extends to the window top
    }

    private void RefreshClientSize()
    {
        RECT cr;
        GetClientRect(_hwnd, &cr);
        _w = cr.right - cr.left;
        _h = cr.bottom - cr.top;
    }

    public NativeHandle Handle => new(_hwnd, NativeHandleKind.Hwnd);
    public Size2 ClientSizePx => _pinnedSurfacePx.Width > 0f ? _pinnedSurfacePx : new(_w, _h);

    // The capture surface (HarnessOptions.SurfaceSizeDip): when set, the host sees THIS client size and DPI scale instead of
    // the HWND's, so a review capture lays out and rasterises at a size the monitor cannot hold (2560 or 3840 DIP at scale 1
    // on a 1664-DIP screen). The composition swapchain is sized from it; the window on screen shows its top-left corner.
    private Size2 _pinnedSurfacePx;
    private bool _pinnedSurface;

    /// <summary>Pin the client size the host reads to <paramref name="sizePx"/> and the OS DPI scale to
    /// <paramref name="dpiScale"/>, whatever the HWND's real size and monitor (the screenshot harness's capture surface).
    /// Call before the host is created. A pinned window ignores WM_SIZE / WM_DPICHANGED for its reported size and scale,
    /// and its pointer input is not mapped to the pinned surface: a capture run is hands-off.</summary>
    internal void PinSurface(Size2 sizePx, float dpiScale)
    {
        _pinnedSurfacePx = new Size2(MathF.Max(1f, MathF.Round(sizePx.Width)), MathF.Max(1f, MathF.Round(sizePx.Height)));
        _pinnedSurface = true;
        _rawDpiScale = dpiScale > 0f ? dpiScale : 1f;
        _scale = _rawDpiScale * _zoom;
        PaintRequested?.Invoke();
    }

    /// <summary>The EFFECTIVE scale (px per engine DIP): OS per-monitor DPI scale × app <see cref="Zoom"/>.</summary>
    public float Scale => _scale;

    /// <summary>The browser-style app zoom factor folded into <see cref="Scale"/> (1f = 100%; ZoomLadder-clamped).</summary>
    public float Zoom => _zoom;

    /// <summary>Set the app zoom: clamp via <see cref="ZoomLadder"/>, fold into the effective <see cref="Scale"/>, and
    /// request a paint — the host's per-frame EnsureSize sees the Scale change and runs the full relayout/re-raster
    /// path (the same one a WM_DPICHANGED monitor hop takes). The physical window is untouched: the DIP viewport
    /// changes instead (browser behavior).</summary>
    public void SetZoom(float zoom)
    {
        float z = ZoomLadder.Clamp(zoom);
        if (z == _zoom) return;
        _zoom = z;
        _scale = _rawDpiScale * _zoom;
        PaintRequested?.Invoke();
    }
    public bool IsClosed => _closed;
    public bool InModalLoop => _inMoveSizeLoop;   // WM_ENTERSIZEMOVE..WM_EXITSIZEMOVE — host suppresses redundant keep-alive paints
    public bool Composited => _composited;
    public bool LiveResize => _liveResize;
    public bool PaintingAheadOfSize => _paintingAhead;
    public bool SizedInModalLoop => _sizedInMoveSizeLoop;
    public Action? PaintRequested { get; set; }
    /// <summary>Raised on every keep-alive beat of THIS window's modal move/size loop (see <see cref="IPlatformWindow.ModalLoopTick"/>):
    /// the host repaints the OTHER windows of the process from it, since this loop starves the frame loop that normally ticks them.</summary>
    public Action? ModalLoopTick { get; set; }

    /// <summary>True = skip this modal WM_SIZE paint (non-composited edge-resize throttle).</summary>
    private bool ThrottleModalResizePaint()
        => ModalPaintThrottle.ShouldSkip(Environment.TickCount64, ref _lastModalPaintMs, _sizedInMoveSizeLoop, ModalResizeMinIntervalMs);

    /// <summary>True = skip this modal WM_TIMER keep-alive (≤30 Hz during move or non-composited live resize).</summary>
    private bool ThrottleModalTickPaint()
        => ModalPaintThrottle.ShouldSkip(Environment.TickCount64, ref _lastModalPaintMs, true, ModalResizeMinIntervalMs);

    /// <summary>Screen position of client (0,0) in physical px (<c>ClientToScreen</c>) — the DIP→screen bridge for
    /// popup-window placement and per-monitor work-area queries.</summary>
    public Point2 ClientOriginPx
    {
        get
        {
            POINT pt = default;
            ClientToScreen(_hwnd, &pt);
            return new Point2(pt.x, pt.y);
        }
    }

    // ── popup-window support (Win32PopupWindow forwards its mouse input here, owner-client coords) ──────────────────
    internal HWND Hwnd => _hwnd;
    internal float ScaleInternal => _scale;
    internal void EnqueueExternal(in InputEvent e) => _queue.Enqueue(e);

    /// <summary>Inject a synthetic input event onto the SAME queue the WndProc feeds (parity with HeadlessPlatform.QueueInput):
    /// it is drained by <see cref="PumpInto"/> into the dispatcher ring identically to a real OS message, so a test/diagnostic
    /// harness exercises the full hit-test → routing → inertia path (not the WriteScrollOffset bypass). UI-thread only.</summary>
    public void QueueInput(in InputEvent e) => _queue.Enqueue(e);

    public void Show()
    {
        ShowWindow(_hwnd, _noActivate ? SW_SHOWNOACTIVATE : SW_SHOW);
        UpdateWindow(_hwnd);
    }

    /// <summary><c>SW_HIDE</c>: the window leaves the screen, the taskbar and Alt+Tab, and keeps its HWND, swapchain and
    /// scene. The host parks on the next frame (<see cref="WindowStatus.Parked"/>); <see cref="Show"/> brings it back.</summary>
    public void Hide() => ShowWindow(_hwnd, SW_HIDE);

    /// <inheritdoc cref="IPlatformWindow.CaptionWhereInert"/>
    public Func<Point2, bool>? CaptionWhereInert { get; set; }

    /// <inheritdoc cref="IPlatformWindow.ShowNoActivate"/>
    public void ShowNoActivate()
    {
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        UpdateWindow(_hwnd);
    }

    /// <inheritdoc cref="IPlatformWindow.SetMaterial"/>
    public void SetMaterial(WindowMaterial material, bool dark)
    {
        Win32Theme.ApplyWindowMaterial((nint)_hwnd, dark, material, _composited, _customFrame);
        Win32Theme.ApplyRoundCorners((nint)_hwnd);
    }

    /// <summary>The live <c>WS_VISIBLE</c> style — not a field mirrored from <see cref="Show"/>/<see cref="Hide"/>, so a
    /// window an app shows through its own <c>ShowWindow</c> call is never left parked.</summary>
    public bool IsVisible => IsWindowVisible(_hwnd) != 0;

    private const uint DwmwaCloaked = 14;   // DWMWA_CLOAKED
    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int DwmGetCloakedAttribute(nint hwnd, uint attr, out int value, uint size);

    /// <summary>The live <c>DWMWA_CLOAKED</c> state (another virtual desktop, a shell transition). A failed query reads
    /// uncloaked - the safe direction: a window that cannot be asked is never parked.</summary>
    public bool IsCloaked => DwmGetCloakedAttribute((nint)_hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) >= 0 && cloaked != 0;

    // F118: per-window occlusion. The process-wide win-event hooks (Win32WindowOcclusion, on a thread of their own) are acquired
    // on the first read of OcclusionEpoch (the host reads it every frame, on the UI thread) and released with the last window.
    // 0 = not asked yet (or released while minimized / hidden), 1 = registered, 2 = unavailable (the host then never parks for a cover).
    private Action? _occlusionWake;
    private Win32WindowOcclusion.Registration? _occlusionReg;
    private int _occlusionHooks;

    /// <inheritdoc cref="IPlatformWindow.OcclusionEpoch"/>
    /// <remarks>A MINIMIZED or HIDDEN window holds no hooks (0, untracked): it is parked by its own state, can never be
    /// cover-parked, presents nothing, and its restore or show arrives as a message of its own. Holding them, every top-level
    /// window event on the desktop (a window moving, reordering, showing, taking the foreground) was delivered to this thread
    /// and woke its parked loop, which then re-armed the wake by reading the epoch: ~20-50 empty loop iterations a second
    /// for as long as the window stayed minimized while the user worked elsewhere (audit PERF r2). The first read on screen
    /// re-acquires them and returns a fresh epoch, so the cover test runs again on the un-park frame. A window on screen (a
    /// covered one included) is woken only by the events that can change its own verdict (Win32WindowOcclusion.Concerns).</remarks>
    public long OcclusionEpoch
    {
        get
        {
            if (IsIconic(_hwnd) || IsWindowVisible(_hwnd) == 0)
            {
                if (_occlusionHooks == 1) { Win32WindowOcclusion.Release(_occlusionReg!); _occlusionReg = null; _occlusionHooks = 0; }
                return 0;
            }
            if (_occlusionHooks == 0)
            {
                _occlusionWake ??= Wake;
                _occlusionReg = Win32WindowOcclusion.Acquire((nint)_hwnd, _occlusionWake);
                _occlusionHooks = _occlusionReg is null ? 2 : 1;
            }
            return _occlusionReg is { } reg ? Win32WindowOcclusion.ConsumeEpoch(reg) : 0;
        }
    }

    /// <inheritdoc cref="IPlatformWindow.CopyOccluderRectsPx"/>
    public int CopyOccluderRectsPx(Span<RectF> into) => _occlusionReg is { } reg
        ? Win32WindowOcclusion.CopyOccluders(reg, into)   // also tells the hook thread which windows' events concern this one
        : Win32WindowOcclusion.CopyOccluders((nint)_hwnd, into);

    /// <inheritdoc cref="IPlatformWindow.CloseRequested"/>
    public Func<CloseReason, bool>? CloseRequested { get; set; }

    // WM_QUERYENDSESSION / WM_ENDSESSION feed it; WM_CLOSE asks it (IPlatformWindow.CloseRequested).
    private WindowCloseGate _closeGate;

    /// <summary>Resize the window so the client area is exactly w×h px (drives a real WM_SIZE → resize path). For tests.</summary>
    public void SetClientSize(int w, int h)
        => ResizeClientPhysical(w, h);

    /// <summary>Resize the client area to <paramref name="widthDip"/>×<paramref name="heightDip"/> DIP at the RAW DPI scale —
    /// the startup sizing rule (app zoom never resizes the physical window). Outer position is kept.</summary>
    public void SetClientSizeDip(float widthDip, float heightDip)
        => ResizeClientPhysical((int)MathF.Round(MathF.Max(1f, widthDip) * _rawDpiScale),
            (int)MathF.Round(MathF.Max(1f, heightDip) * _rawDpiScale));

    /// <inheritdoc cref="IPlatformWindow.SetClientSizePx"/>
    public void SetClientSizePx(Size2 px)
    {
        _fitTargetW = Math.Max(1, (int)MathF.Ceiling(px.Width));
        _fitTargetH = Math.Max(1, (int)MathF.Ceiling(px.Height));
        ResizeClientPhysical(_fitTargetW, _fitTargetH);
    }

    /// <inheritdoc cref="IPlatformWindow.MinClientSizeDip"/>
    public Size2 MinClientSizeDip => _minClientDip;
    public Size2 MaxClientSizeDip => _maxClientDip;

    /// <inheritdoc cref="IPlatformWindow.UserResizeEpoch"/>
    public long UserResizeEpoch => _userResizeEpoch;
    private long _userResizeEpoch;
    // Client size + raw DPI at WM_ENTERSIZEMOVE: WM_EXITSIZEMOVE bumps the epoch only when the user's loop changed the size.
    private int _moveLoopStartW, _moveLoopStartH;
    private float _moveLoopStartDpi;
    // A size change OUTSIDE the move/size loop the engine did not ask for — a Win+Arrow / Snap-layout snap (keyboard and
    // flyout snaps run no modal loop) — also counts as the user's resize, once a size-to-content target exists. Excluded:
    // the engine's own ResizeClientPhysical (_hostResizing — an OS clamp of that request is not the user), a DPI change
    // (WM_DPICHANGED's suggested rect: the raw DPI moved since the last WM_SIZE), and maximize/minimize/restore edges (a
    // WM_SIZE whose kind or the previous one's is not SIZE_RESTORED).
    private int _fitTargetW, _fitTargetH;   // the last SetClientSizePx target (physical px); 0 = never issued
    private bool _hostResizing;
    private nuint _lastSizeKind;            // the previous WM_SIZE's wParam (SIZE_RESTORED = 0)
    private float _lastSizeDpi;             // _rawDpiScale at the previous WM_SIZE

    // A sizing-edge hit (HTLEFT..HTBOTTOMRIGHT) becomes HTBORDER: the frame still shows, it just does not resize.
    private static LRESULT NoResizeHit(LRESULT hit)
        => (nint)hit is >= HTLEFT and <= HTBOTTOMRIGHT ? (LRESULT)HTBORDER : hit;

    private void ResizeClientPhysical(int w, int h)
    {
        if (_boundsPending) ApplyPendingBounds("flush");   // a held full-screen change first: this resize frames the window it leaves
        RECT rc = new() { left = 0, top = 0, right = w, bottom = h };
        AdjustForFrame(&rc);
        _hostResizing = true;   // the WM_SIZE this raises (synchronously) is the engine's, not the user's — see _fitTargetW
        try { SetOwnWindowPos(0, 0, rc.right - rc.left, rc.bottom - rc.top, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE); }
        finally { _hostResizing = false; }
        RefreshClientSize();
    }

    public void SetTitle(string title)
    {
        if (!_closed) fixed (char* t = title) SetWindowTextW(_hwnd, t);
    }
    public IPlatformTextInput TextInput => _textInput;

    // ── custom-titlebar seam (IPlatformWindow; live only when WindowDesc.CustomFrame) ────────────────────────────────

    /// <summary>Store the engine-reported NC regions (CLIENT DIP — converted to physical px at hit-test time so DPI
    /// hops need no re-report beyond the engine's own relayout push). Reused buffer; copy is per-relayout, not per-frame.</summary>
    public void SetTitleBarRegions(ReadOnlySpan<TitleBarRegion> regions)
    {
        if (_ncRegions.Length < regions.Length) _ncRegions = new TitleBarRegion[Math.Max(8, regions.Length)];
        regions.CopyTo(_ncRegions);
        _ncRegionCount = regions.Length;
#if DEBUG
        // BoxEl.WindowDrag needs a custom frame: a standard frame answers WM_NCHITTEST itself and ignores the regions.
        if (!_customFrame && !_windowDragNoCustomFrameNoted)
            foreach (var r in regions)
                if ((r.Flags & TitleBarRegionFlags.AppContextMenu) != 0)
                {
                    _windowDragNoCustomFrameNoted = true;
                    System.Console.Error.WriteLine("[fluentgpu] BoxEl.WindowDrag has no effect: the window was created without " +
                        "WindowDesc.CustomFrame (AppOptions.CustomFrame) — a standard frame owns its own caption.");
                    break;
                }
#endif
    }
#if DEBUG
    private bool _windowDragNoCustomFrameNoted;
#endif

    /// <summary>Open the system menu at <paramref name="screenPx"/> — posted to the window so <c>TrackPopupMenu</c>'s
    /// modal loop runs from the message pump, never inside the engine frame that dispatched the right-click.</summary>
    public void ShowSystemMenu(Point2 screenPx)
    {
        int x = (int)MathF.Round(screenPx.X), y = (int)MathF.Round(screenPx.Y);
        PostMessageW(_hwnd, WM_FG_SHOWSYSMENU, 0, (LPARAM)(nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF)));
    }

    /// <summary>The shell titlebar context menu at (<paramref name="x"/>, <paramref name="y"/>) screen px with
    /// shell-correct enable states; the chosen command is posted back as WM_SYSCOMMAND. Alt+Space keeps working through
    /// DefWindowProc (SC_KEYMENU is not intercepted).</summary>
    private static void ShowSystemMenuCore(HWND hWnd, int x, int y)
    {
        HMENU sys = GetSystemMenu(hWnd, false);
        if (sys == HMENU.NULL) return;
        bool zoomed = IsZoomed(hWnd), canMaximize = ((uint)GetWindowLongPtrW(hWnd, GWL_STYLE) & WsMaximizeBox) != 0;
        EnableMenuItem(sys, SC_RESTORE, MF_BYCOMMAND | (zoomed ? MF_ENABLED : MF_GRAYED));
        EnableMenuItem(sys, SC_MOVE, MF_BYCOMMAND | (zoomed ? MF_GRAYED : MF_ENABLED));
        EnableMenuItem(sys, SC_SIZE, MF_BYCOMMAND | (zoomed ? MF_GRAYED : MF_ENABLED));
        EnableMenuItem(sys, SC_MAXIMIZE, MF_BYCOMMAND | (zoomed || !canMaximize ? MF_GRAYED : MF_ENABLED));
        EnableMenuItem(sys, SC_MINIMIZE, MF_BYCOMMAND | MF_ENABLED);
        // No SetMenuDefaultItem: the Win11 shell's RIGHT-CLICK caption menu has no default (bold) item —
        // only the icon double-click path defaults to Close.
        int cmd = (int)TrackPopupMenu(sys, TPM_RETURNCMD | TPM_RIGHTBUTTON, x, y, 0, hWnd, null);
        if (cmd != 0) PostMessageW(hWnd, WM_SYSCOMMAND, (WPARAM)(nuint)cmd, 0);
    }

    public WindowState State
        => IsZoomed(_hwnd) ? WindowState.Maximized : IsIconic(_hwnd) ? WindowState.Minimized : WindowState.Normal;

    public bool IsActive => _active;

    public bool IsFullscreen => _fullscreen;

    /// <summary>The whole monitor this window is nearest to (<c>rcMonitor</c>, not the work area), in physical px; empty when
    /// the OS cannot say. One <c>MonitorFromWindow</c> + <c>GetMonitorInfoW</c> per call: read from the video pump (a coalesced
    /// UI turn), never per frame.</summary>
    public FluentGpu.Media.SizeI MonitorSizePx
    {
        get
        {
            MONITORINFO mi = default;
            mi.cbSize = (uint)sizeof(MONITORINFO);
            HMONITOR monitor = MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == HMONITOR.NULL || !GetMonitorInfoW(monitor, &mi)) return default;
            return new FluentGpu.Media.SizeI(mi.rcMonitor.right - mi.rcMonitor.left, mi.rcMonitor.bottom - mi.rcMonitor.top);
        }
    }

    public void SetFullscreen(bool fullscreen)
    {
        // A change still held for its first frame is applied first: the request below samples the window it left (a rapid
        // on→off must restore from the real borderless state, and off→on must sample the real windowed one).
        if (_boundsPending) ApplyPendingBounds("flush");
        if (_fullscreen == fullscreen) return;
        bool wasIconic = IsIconic(_hwnd);
        if (fullscreen)
        {
            // A minimized window has no usable geometry: GetWindowRect reads its (-32000,-32000) parking spot (the "windowed"
            // rect saved below would send the exit to nowhere, and the monitor sampled from it is whichever one that
            // point is nearest, not the one the window lives on), and WS_MINIMIZE rides along in the saved style, so the
            // window would stay iconic — parked, with no picture — under a fullscreen flag. Restore it first (no
            // activation), THEN sample everything from the real window: the monitor it is on at the moment of the request.
            if (IsIconic(_hwnd)) ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _windowedWasZoomed = IsZoomed(_hwnd);
            _windowedStyle = GetWindowLongPtrW(_hwnd, GWL_STYLE);
            RECT windowedRect = default;
            GetWindowRect(_hwnd, &windowedRect);
            _windowedRect = windowedRect;

            MONITORINFO mi = default;
            mi.cbSize = (uint)sizeof(MONITORINFO);
            HMONITOR monitor = MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);
            if (!GetMonitorInfoW(monitor, &mi)) return;
            _windowedClientW = _w; _windowedClientH = _h;

            _fullscreen = true;
            RECT r = mi.rcMonitor;
            nint style = _windowedStyle & ~(nint)WS_OVERLAPPEDWINDOW;
            if (!TryDeferBounds(true, style, r, r.right - r.left, r.bottom - r.top, wasIconic))
                ApplyFullscreenBounds(true, style, r, "immediate", 0);
        }
        else
        {
            _fullscreen = false;
            RECT r = _windowedRect;
            // The re-maximize edge case (see ApplyFullscreenBounds) needs its ShowWindow right after the restore: immediate.
            bool immediate = _windowedClientW <= 0 || _windowedClientH <= 0 || (_windowedWasZoomed && !IsZoomed(_hwnd));
            if (immediate || !TryDeferBounds(false, _windowedStyle, r, _windowedClientW, _windowedClientH, wasIconic))
                ApplyFullscreenBounds(false, _windowedStyle, r, "immediate", 0);
        }
        _queue.Enqueue(new InputEvent(InputKind.WindowStateChanged, default, 0, 0, TimestampMs: Now()));
    }

    /// <summary>The full-screen window change itself (style + rect), both paths: at the request (immediate) or when the held
    /// change is applied (<see cref="ApplyPendingBounds"/>).</summary>
    private void ApplyFullscreenBounds(bool on, nint style, RECT r, string sync, double heldMs)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Taking the frame off makes DefWindowProc re-measure the client area from inside SetWindowLongPtr (every entry but the first):
        // a WM_SIZE with the size of the rect the window is about to leave. The rect on the next line brings the real one, so that size is
        // not adopted: it used to run two whole host frames inside the change, the first laid out at a size the window never shows, while
        // the presenting thread waited for the change.
        _changingStyle = true;
        _styleChangeSized = false;
        try { SetWindowLongPtrW(_hwnd, GWL_STYLE, style); }
        finally { _changingStyle = false; }
        SetOwnWindowPos(r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        // The rect changed nothing (the window already had it), so no WM_SIZE followed: the size from the style change stands after all.
        RECT client = default;
        if (_styleChangeSized && GetClientRect(_hwnd, &client) && client.right > 0 && client.bottom > 0
            && (client.right != _w || client.bottom != _h))
        {
            _w = client.right; _h = client.bottom;
            PaintRequested?.Invoke();
        }
        NoteFullscreenEdge(on, t0, r, sync, heldMs);
        // Entering fullscreen never un-maximized the window (only its STYLE and rect changed), so in the common case
        // it is still WS_MAXIMIZE-flagged and _windowedRect already IS the maximized geometry — the restore above is
        // the whole job and a second SW_MAXIMIZE is a redundant geometry change (another WM_NCCALCSIZE +
        // WM_WINDOWPOSCHANGED + swapchain resize, i.e. a guaranteed RepaintFullReason.TargetInvalidated frame).
        // Only re-maximize when the zoomed state was genuinely lost while fullscreen.
        if (!on && _windowedWasZoomed && !IsZoomed(_hwnd)) ShowWindow(_hwnd, SW_MAXIMIZE);
    }

    /// <summary>Hold the full-screen window change for the first frame presented at its client size (EngineSwitches.WindowSizeSync):
    /// the client size is reported at once (<see cref="ClientSizePx"/>), so the host resizes the swapchain, lays out and renders at
    /// the new size as it would after the change, and its presenting thread commits the change right before that frame's present
    /// (<see cref="CommitPendingBounds"/>): DWM gets the new rect and the frame drawn for it in the same refresh. False = change at once.</summary>
    private bool TryDeferBounds(bool on, nint style, RECT r, int clientW, int clientH, bool wasIconic)
    {
        if (!FluentGpu.Hosting.EngineSwitches.WindowSizeSync || !SyncBoundsWithPresent || _pinnedSurface || _closed) return false;
        if (wasIconic || IsIconic(_hwnd) || IsWindowVisible(_hwnd) == 0) return false;
        if (clientW <= 0 || clientH <= 0 || (clientW == _w && clientH == _h)) return false;
        if (_boundsAppliedEvent == HANDLE.NULL) _boundsAppliedEvent = CreateEventW(null, BOOL.FALSE, BOOL.FALSE, null);
        if (_boundsAppliedEvent == HANDLE.NULL) return false;
        _pendingOn = on;
        _pendingRect = r;
        _pendingStyle = style;
        _pendingClientW = clientW; _pendingClientH = clientH;
        _w = clientW; _h = clientH;   // ClientSizePx: the host's EnsureSize sees the new size on its next frame
        _pendingSinceQpc = System.Diagnostics.Stopwatch.GetTimestamp();
        _pendingGen++;
        _boundsPending = true;        // last: the presenting thread reads the record only after this
        SetTimer(_hwnd, PendingBoundsTimerId, PendingBoundsTimeoutMs, null);
        // The synchronous WM_SIZE inside SetWindowPos used to ask for this frame: keep starting the new-size frame as early.
        PaintRequested?.Invoke();
        return true;
    }

    /// <summary>Window thread: apply the held full-screen change now (<paramref name="how"/>: present / timer / flush). No-op when
    /// nothing is pending. Clears the pending flag only after SetWindowPos returned, then releases a presenting thread waiting
    /// in <see cref="CommitPendingBounds"/>.</summary>
    private void ApplyPendingBounds(string how)
    {
        if (!_boundsPending || _hwnd == HWND.NULL || _closed) return;
        KillTimer(_hwnd, PendingBoundsTimerId);
        double heldMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _pendingSinceQpc) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _applyingPending = true;
        _hostResizing = true;   // the engine's change, never the user's resize (UserResizeEpoch), even if the OS clamps it
        try { ApplyFullscreenBounds(_pendingOn, _pendingStyle, _pendingRect, how, heldMs); }
        finally { _applyingPending = false; _hostResizing = false; }
        _boundsPending = false;
        if (_boundsAppliedEvent != HANDLE.NULL) SetEvent(_boundsAppliedEvent);
    }

    public bool SyncBoundsWithPresent { get; set; }
    public bool HasPendingBounds => _boundsPending;
    public Size2 PendingBoundsClientPx => new(_pendingClientW, _pendingClientH);

    /// <summary>Apply the held full-screen change now (<see cref="IPlatformWindow.CommitPendingBounds"/>). On the window's thread it
    /// applies directly; from the presenting thread it posts to the window's thread and waits ONCE, at most
    /// <see cref="CommitWaitMs"/>: a stalled UI thread never hangs presentation (the present goes ahead and the posted message
    /// still applies the change when the UI thread runs). A change already posted for is not waited on again.</summary>
    public void CommitPendingBounds()
    {
        if (!_boundsPending || _closed) return;
        if (GetCurrentThreadId() == _windowThreadId) { ApplyPendingBounds("present"); return; }
        int gen = _pendingGen;
        if (_commitPostedGen == gen) return;   // already posted (and timed out) for this change: present straight through
        HANDLE ev = _boundsAppliedEvent;
        if (ev == HANDLE.NULL) return;
        _commitPostedGen = gen;
        ResetEvent(ev);
        if (!_boundsPending || _pendingGen != gen) return;   // applied (or replaced) meanwhile: nothing to wait for
        if (!PostMessageW(_hwnd, WM_FG_COMMITBOUNDS, (WPARAM)(nuint)(uint)gen, 0)) return;
        if (WaitForSingleObject(ev, CommitWaitMs) == WAIT_TIMEOUT)
            FluentGpu.Foundation.Diag.Line(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[window.fullscreen] commit wait timed out after {CommitWaitMs} ms: presenting; the window change follows when the UI thread runs"));
    }

    // The always-on [window.fullscreen] line (one per edge): how long the style change + SetWindowPos took on this thread (it
    // dispatches WM_NCCALCSIZE / WM_SIZE synchronously, so it includes whatever those run) and the client size it left; sync =
    // how the change was applied (immediate at the request, or held and applied by the present / the timer / a later request).
    private void NoteFullscreenEdge(bool on, long t0, RECT outer, string sync, double heldMs)
    {
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        FluentGpu.Foundation.Diag.Line(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[window.fullscreen] on={(on ? 1 : 0)} setWindowPosMs={ms:F2} outer={outer.right - outer.left}x{outer.bottom - outer.top} client={_w}x{_h} sync={sync} heldMs={heldMs:F2}"));
    }

    public void Minimize() => PostMessageW(_hwnd, WM_SYSCOMMAND, SC_MINIMIZE, 0);

    public void ToggleMaximize()
        => PostMessageW(_hwnd, WM_SYSCOMMAND, IsZoomed(_hwnd) ? SC_RESTORE : SC_MAXIMIZE, 0);

    public void CloseWindow() => PostMessageW(_hwnd, WM_CLOSE, 0, 0);

    // ── detached-window seam (the pop-out video mini-player) ──────────────────────────────────────────────────────────

    public void SetSystemTransitions(bool enabled) => Win32Theme.SetTransitionsDisabled((nint)_hwnd.Value, !enabled);

    public void SetTopmost(bool topmost)
    {
        // HWND_TOPMOST (-1) / HWND_NOTOPMOST (-2). Persistent (unlike a one-shot bring-to-front); position/size/activation
        // left untouched so it never steals focus or fights the user's placement.
        var insertAfter = (HWND)(nint)(topmost ? -1 : -2);
        SetWindowPos(_hwnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    // MathF.Round, not a truncating (int) cast: a sub-pixel outer rect (a persisted DIP→px placement scaled back up,
    // or a monitor-relative fit-to-content size) used to lose up to ~1px toward zero on every axis — invisible on a
    // single call, but a restore-then-persist round-trip (read OuterBoundsPx back, save it, restore it next launch)
    // drifted the window a pixel per cycle. W/H are also floored at 1 (not just MathF.Max'd pre-cast): Max(1f, x) is
    // exact for x ≥ 1, but for 0 < x < 1 the OLD (int) cast still produced 0 after truncation — MoveToPx below never
    // touches size at all, so this fix is scoped to the one call site that can request a degenerate size.
    public void SetBoundsPx(RectF outerBoundsPx)
    {
        int x = (int)MathF.Round(outerBoundsPx.X), y = (int)MathF.Round(outerBoundsPx.Y);
        int cx = (int)MathF.Max(1f, MathF.Round(outerBoundsPx.W)), cy = (int)MathF.Max(1f, MathF.Round(outerBoundsPx.H));
        if (!_liveResize) { SetOwnWindowPos(x, y, cx, cy, SWP_NOZORDER | SWP_NOACTIVATE); return; }
        // A LiveResize window takes a size its app asks for as it takes a step of an edge drag: painted ahead of the rect
        // (PaintAheadOfSize). The host calls this outside its own frame (AppHost.PaintIntoAskedBounds).
        _aheadTaken = false;
        SetWindowPos(_hwnd, HWND.NULL, x, y, cx, cy, SWP_NOZORDER | SWP_NOACTIVATE);
        // The size change left the whole client invalid (CS_HREDRAW | CS_VREDRAW), and the frame just shown is that paint: without this a
        // WM_PAINT drew a second frame for every step.
        if (_aheadTaken) ValidateRect(_hwnd, null);
    }

    /// <summary>The engine's own sizing <c>SetWindowPos</c>: the host asked for this size and lays it out on its own frame, so no
    /// frame is painted ahead of it (<see cref="PaintAheadOfSize"/>) from inside the call.</summary>
    private void SetOwnWindowPos(int x, int y, int cx, int cy, uint flags)
    {
        _engineWindowPos++;
        try { SetWindowPos(_hwnd, HWND.NULL, x, y, cx, cy, flags); }
        finally { _engineWindowPos--; }
    }

    // DriveSizeLoop's request (UI thread only): the client size to reach in physical px, and over how long.
    private int _driveLoopW, _driveLoopH, _driveLoopMs;

    /// <summary>Drive this window's own move/size loop the way a user's edge drag does, without the mouse or the cursor (no
    /// SendInput, no SetCursorPos): from the pump (posted), WM_ENTERSIZEMOVE, then a <c>SetWindowPos</c> every ~16 ms that eases the
    /// client size to <paramref name="widthDip"/> x <paramref name="heightDip"/> DIP over <paramref name="ms"/> (the right/bottom edge
    /// dragged; each raises WM_SIZE synchronously inside the loop, as the user's own steps do), the loop's messages dispatched between
    /// steps (its keep-alive WM_TIMER beats, WM_PAINT: what DefWindowProc's loop dispatches while the mouse moves), then WM_EXITSIZEMOVE.
    /// Every host path a real drag takes runs: InModalLoop and the WindowResize suppression, the composited defer of the resize to the
    /// loop's end, the deferred tier commit, the keep-alive throttles. Not exercised: DefWindowProc's own mouse tracking and WM_SIZING
    /// (the engine handles neither), and the DWM stretch of the held frame (a compositor matter). Returns at once; the loop runs on
    /// the next pump and blocks the frame loop for its length, as a real drag does. UI thread only.</summary>
    public void DriveSizeLoop(float widthDip, float heightDip, int ms)
    {
        if (_hwnd == HWND.NULL) return;
        _driveLoopW = (int)MathF.Round(MathF.Max(1f, widthDip) * _rawDpiScale);
        _driveLoopH = (int)MathF.Round(MathF.Max(1f, heightDip) * _rawDpiScale);
        _driveLoopMs = Math.Max(0, ms);
        PostMessageW(_hwnd, WM_FG_DRIVESIZELOOP, 0, 0);
    }

    private void RunDrivenSizeLoop(HWND hWnd)
    {
        RECT c0; GetClientRect(hWnd, &c0);
        int w0 = c0.right - c0.left, h0 = c0.bottom - c0.top, w1 = _driveLoopW, h1 = _driveLoopH;
        int steps = Math.Max(1, _driveLoopMs / 16);
        Diag.Line($"[window.loop] driven {w0}x{h0} -> {w1}x{h1} px over {_driveLoopMs} ms ({steps} steps)");
        SendMessageW(hWnd, WM_ENTERSIZEMOVE, 0, 0);
        long start = Environment.TickCount64;
        MSG msg;
        for (int i = 1; i <= steps; i++)
        {
            float t = (float)i / steps;
            float e = t * t * (3f - 2f * t);   // a hand's ease in and out
            RECT rc = new() { left = 0, top = 0, right = (int)MathF.Round(w0 + (w1 - w0) * e), bottom = (int)MathF.Round(h0 + (h1 - h0) * e) };
            AdjustForFrame(&rc);
            // The user's step, not the engine's: no SetOwnWindowPos, no _hostResizing (the WM_SIZE counts as the loop's).
            SetWindowPos(hWnd, HWND.NULL, 0, 0, rc.right - rc.left, rc.bottom - rc.top, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            long due = start + (long)i * _driveLoopMs / steps;
            while (Environment.TickCount64 < due)
            {
                if (PeekMessageW(&msg, HWND.NULL, 0, 0, PM_REMOVE))
                {
                    if (msg.message == 0x0012 /* WM_QUIT */) { PostQuitMessage((int)(nint)msg.wParam); goto end; }
                    TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
                else MsgWaitForMultipleObjectsEx(0, null, (uint)Math.Max(1L, due - Environment.TickCount64), QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            }
        }
    end:
        SendMessageW(hWnd, WM_EXITSIZEMOVE, 0, 0);
    }

    /// <summary>WM_WINDOWPOSCHANGING of a <see cref="LiveResize"/> window (after USER32's min/max clamp): when the window is about
    /// to take another client size (an edge drag of the modal loop, Snap, another program's <c>SetWindowPos</c>, the app's own
    /// <see cref="SetBoundsPx"/>), report that size now and paint it (<see cref="PaintingAheadOfSize"/>): the host lays it out and presents
    /// it with its GPU work done, and only then does the window take the rect. A frame painted at the WM_SIZE, after the rect change,
    /// reached DWM a composition after the rect on most steps (the mini player's filmed drags: 26-69 % of the drag frames showed the
    /// previous step's frame in the new rect, the still edges a step short of the window's).</summary>
    private void PaintAheadOfSize(HWND hWnd, WINDOWPOS* wp)
    {
        if ((wp->flags & SWP_NOSIZE) != 0 || _engineWindowPos > 0 || _fullscreen || _pinnedSurface || _closed) return;
        if (_paintingAhead)
        {
            // A newer step arrived while the previous one is being painted (a message pumped inside the paint dispatched another
            // program's queued SetWindowPos). The previous rect is applied when that paint returns and would land OVER this newer one
            // (the window stepping back a frame later, after a frame of the old content in the newer rect): hold this step instead
            // and apply it once the previous one completed (WM_FG_APPLYHELDSTEP). A later one held meanwhile replaces it.
            _heldStep = *wp;
            if (!_heldStepPending) _heldStepPending = PostMessageW(hWnd, WM_FG_APPLYHELDSTEP, 0, 0);
            if (_heldStepPending) wp->flags |= SWP_NOSIZE | SWP_NOMOVE;
            return;
        }
        if (IsIconic(hWnd) || IsWindowVisible(hWnd) == 0) return;
        RECT wr, cr;
        if (GetWindowRect(hWnd, &wr) == 0 || GetClientRect(hWnd, &cr) == 0) return;
        // The frame's share of the outer size is the window's current one (a size step keeps the style and DPI; a WM_SIZE at another
        // client size than this one paints as usual).
        int nw = wp->cx - (wr.right - wr.left - cr.right), nh = wp->cy - (wr.bottom - wr.top - cr.bottom);
        if (nw <= 0 || nh <= 0 || (nw == _w && nh == _h)) return;
        _aheadFromW = _w; _aheadFromH = _h;
        _w = nw; _h = nh;   // ClientSizePx: the host's EnsureSize sees the coming size
        _aheadW = nw; _aheadH = nh;
        if (_inMoveSizeLoop) { _lastModalPaintMs = Environment.TickCount64; _moveLoopPaints++; }
        _paintingAhead = true;
        try { PaintRequested?.Invoke(); }
        finally { _paintingAhead = false; }
    }

    /// <summary>WM_FG_APPLYHELDSTEP: the step held while the previous one was painting (<see cref="PaintAheadOfSize"/>), applied now,
    /// through the same paint-ahead path.</summary>
    private void ApplyHeldStep(HWND hWnd)
    {
        if (!_heldStepPending) return;
        _heldStepPending = false;
        WINDOWPOS h = _heldStep;
        SetWindowPos(hWnd, HWND.NULL, h.x, h.y, h.cx, h.cy, (h.flags & SWP_NOMOVE) | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Pure move (outer origin only, physical virtual-screen px) — <see cref="SetBoundsPx"/>'s sibling that
    /// never touches size: <c>SWP_NOSIZE</c> so a caller restoring a remembered POSITION (the detached mini-player
    /// re-docking to where the user last dragged it, independent of whatever size it happens to be at right now)
    /// cannot race a concurrent resize by having to read the current size back first.</summary>
    public void MoveToPx(Point2 outerOriginPx)
        => SetWindowPos(_hwnd, HWND.NULL, (int)MathF.Round(outerOriginPx.X), (int)MathF.Round(outerOriginPx.Y),
            0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

    /// <summary>The window's current OUTER rect (physical virtual-screen px) — the read side of
    /// <see cref="SetBoundsPx"/>, so the host can ask where the user actually left a secondary window (client origin +
    /// client size cannot answer that for a window with a frame).</summary>
    public RectF OuterBoundsPx
    {
        get
        {
            RECT rc;
            if (GetWindowRect(_hwnd, &rc) == 0) return default;
            return new RectF(rc.left, rc.top, rc.right - rc.left, rc.bottom - rc.top);
        }
    }

    /// <summary>Store the minimum CLIENT size (physical px). (0,0) = no clamp (the default — the primary window is
    /// unaffected). The WM_GETMINMAXINFO handler converts it to a window (outer) minimum so the user cannot drag the
    /// frame below a usable video size.</summary>
    public void SetMinClientSizePx(Size2 px) => _minClientPx = px;

    // True while this window composites a live video child visual (pushed by the host's video drain). It exempts the
    // window from the composited edge-resize paint defer below: the child visual is placed FROM the frame loop, so with
    // zero frames it keeps its pre-resize geometry while the frame moves under it. Volatile — written on the render/
    // submit thread at the drain, read here on the window thread inside the modal loop.
    private volatile bool _hasLiveVideo;

    public void SetHasLiveVideo(bool hasLiveVideo) => _hasLiveVideo = hasLiveVideo;

    // The window style a WindowDesc creates (the ctor's own rule), so a placement resolved before the window exists
    // (Win32Placement.Resolve) frames it exactly as the ctor will. The maximize box changes no metric of the frame.
    private static uint StyleFor(bool resizable, bool toolWindow, bool customFrame, bool maximizable = true)
    {
        uint style = resizable && maximizable ? WS_OVERLAPPEDWINDOW : WS_OVERLAPPEDWINDOW & ~WsMaximizeBox;
        if (toolWindow && customFrame) style &= ~WsSysMenu;
        return style;
    }

    /// <summary>The frame a window of this shape adds around its client at <paramref name="dpi"/> (physical px per edge):
    /// <c>AdjustWindowRectExForDpi</c> for a standard frame; a custom frame reclaims the caption (top 0), keeping the L/R/B
    /// thin frame — the same arithmetic as <see cref="ClientToWindowPx"/>. For a window that does not exist yet.</summary>
    internal static void FrameInsets(bool customFrame, bool resizable, bool toolWindow, uint dpi,
        out int left, out int top, out int right, out int bottom)
    {
        if (dpi == 0) dpi = 96u;
        if (!customFrame)
        {
            RECT rc = default;
            AdjustWindowRectExForDpi(&rc, StyleFor(resizable, toolWindow, false), false, toolWindow ? WsExToolWindow : 0u, dpi);
            left = -rc.left; top = -rc.top; right = rc.right; bottom = rc.bottom;
            return;
        }
        int padded = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        left = right = padded + GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi);
        bottom = padded + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi);
        top = 0;
    }

    /// <summary>Raised on the window's thread when its placement may have changed: the end of an OS move/size loop, and a
    /// move, resize, maximize, minimize, restore, show or hide that happened outside one (a keyboard snap, code, a DPI hop,
    /// full screen). Never inside the loop, so a drag is one call. Keep it cheap: it runs inside the window procedure.</summary>
    public Action? PlacementChanged { get; set; }

    /// <summary>The window's normal (restore) placement as it is now — see <see cref="WindowPlacement"/>. While full screen it
    /// is the placement full screen returns to. Window thread only.</summary>
    public WindowPlacement Placement
    {
        get
        {
            if (_closed) return default;
            bool visible = IsWindowVisible(_hwnd) != 0;
            bool iconic = IsIconic(_hwnd);
            bool tool = (_exStyle & WsExToolWindow) != 0;
            if (_fullscreen)
            {
                if (_windowedWasZoomed)
                    return new WindowPlacement(Win32Placement.NormalRectScreenPx(_hwnd, tool, out _), true, iconic, visible, true);
                RECT r = _windowedRect;
                return new WindowPlacement(new RectF(r.left, r.top, r.right - r.left, r.bottom - r.top), false, iconic, visible, true);
            }
            if (IsZoomed(_hwnd) || iconic)
            {
                var normal = Win32Placement.NormalRectScreenPx(_hwnd, tool, out bool toMax);
                return new WindowPlacement(normal, !iconic || toMax, iconic, visible, false);
            }
            return new WindowPlacement(OuterBoundsPx, false, false, visible, false);
        }
    }

    // client (physical px) → window (outer) size, adding the current frame for this window's style/exstyle/DPI. Standard
    // frame ⇒ AdjustWindowRectExForDpi; a custom frame reclaims the caption as client (WM_NCCALCSIZE keeps the top inset
    // at 0), so only the L/R/B thin frame is added — mirroring AdjustForFrame.
    private void ClientToWindowPx(HWND hWnd, int clientW, int clientH, out int windowW, out int windowH)
    {
        RECT rc = new() { left = 0, top = 0, right = clientW, bottom = clientH };
        if (!_customFrame)
        {
            uint style = (uint)GetWindowLongPtrW(hWnd, GWL_STYLE);
            uint exStyle = (uint)GetWindowLongPtrW(hWnd, GWL_EXSTYLE);
            uint dpi = GetDpiForWindow(hWnd);
            if (dpi == 0) dpi = 96u;
            AdjustWindowRectExForDpi(&rc, style, false, exStyle, dpi);
        }
        else
        {
            uint dpi = GetDpiForWindow(hWnd);
            if (dpi == 0) dpi = 96u;
            int padded = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            int fx = padded + GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi);
            int fy = padded + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi);
            rc.left -= fx; rc.right += fx; rc.bottom += fy;
        }
        windowW = rc.right - rc.left;
        windowH = rc.bottom - rc.top;
    }

    /// <summary>First engine region matching <paramref name="px"/>,<paramref name="py"/> (client PHYSICAL px) → its
    /// HT code; 0 = no region. Report order is the priority order (islands → buttons → caption catch-all).</summary>
    private int HitTestRegions(int px, int py, bool buttonsOnly)
    {
        float s = _scale <= 0f ? 1f : _scale;
        for (int i = 0; i < _ncRegionCount; i++)
        {
            ref readonly TitleBarRegion r = ref _ncRegions[i];
            bool isButton = r.Hit is TitleBarHit.MinButton or TitleBarHit.MaxButton or TitleBarHit.CloseButton;
            if (buttonsOnly && !isButton) continue;
            RectF rc = r.RectDip;
            if (px < rc.X * s || px >= (rc.X + rc.W) * s || py < rc.Y * s || py >= (rc.Y + rc.H) * s) continue;
            return r.Hit switch
            {
                TitleBarHit.MinButton => HTMINBUTTON,
                TitleBarHit.MaxButton => HTMAXBUTTON,
                TitleBarHit.CloseButton => HTCLOSE,
                TitleBarHit.Caption => HTCAPTION,
                _ => HTCLIENT,
            };
        }
        return 0;
    }

    /// <summary>Does the FIRST region matching the NC message's screen point (<paramref name="lp"/>) — the same
    /// first-match walk WM_NCHITTEST runs — carry <see cref="TitleBarRegionFlags.AppContextMenu"/> on a caption band?
    /// True routes a caption right-click to the app instead of the system menu.</summary>
    private bool AppContextMenuRegionAtScreen(HWND hWnd, long lp)
    {
        POINT pt = new() { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) };
        ScreenToClient(hWnd, &pt);
        if (IsZoomed(hWnd) && pt.y < 0) pt.y = 0;   // maximized: the caption row sits at negative client y — fold to row 0
        float s = _scale <= 0f ? 1f : _scale;
        for (int i = 0; i < _ncRegionCount; i++)
        {
            ref readonly TitleBarRegion r = ref _ncRegions[i];
            RectF rc = r.RectDip;
            if (pt.x < rc.X * s || pt.x >= (rc.X + rc.W) * s || pt.y < rc.Y * s || pt.y >= (rc.Y + rc.H) * s) continue;
            return r.Hit == TitleBarHit.Caption && (r.Flags & TitleBarRegionFlags.AppContextMenu) != 0;
        }
        return false;
    }

    private static TitleBarHit NcHitFromCode(long ht) => ht switch
    {
        HTMINBUTTON => TitleBarHit.MinButton,
        HTMAXBUTTON => TitleBarHit.MaxButton,
        HTCLOSE => TitleBarHit.CloseButton,
        HTCAPTION => TitleBarHit.Caption,
        _ => TitleBarHit.Client,   // sentinel: an island or no region at all
    };

    /// <summary>Resolve the engine caption-button hit for an NC pointer/mouse message from its SCREEN position
    /// (lParam) using the SAME region test WM_NCHITTEST uses. The packed hit-test code carried in the message's
    /// wParam is unreliable here (observed under mouse-in-pointer: the WM_NCPOINTER* wParam high word decodes to
    /// Client even when WM_NCHITTEST returns HTMIN/HTMAX/HTCLOSE for the identical pixel) — so we re-derive from
    /// the position, which the live HITTEST trace proves correct.</summary>
    private TitleBarHit NcHitAtScreen(HWND hWnd, long lp)
    {
        POINT pt = new() { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) };
        ScreenToClient(hWnd, &pt);
        if (IsZoomed(hWnd) && pt.y < 0) pt.y = 0;   // maximized: the caption row sits at negative client y — fold to row 0
        return NcHitFromCode(RegionOrInertHit(pt.x, pt.y));
    }

    /// <summary>The client-pixel answer WM_NCHITTEST gives below its caption buttons and top resize band, and the one the NC
    /// pointer stream classifies its messages with: the engine regions first (first match wins), then, on a drag-anywhere
    /// window (<see cref="CaptionWhereInert"/>), HTCAPTION over an inert pixel; 0 when neither claims it. One test for both
    /// sides: when the NC stream re-derived from the regions alone, a drag-anywhere pixel answered HTCAPTION to the OS but
    /// read as Client here, so its hover was parked offscreen instead of moved to the real point (the mini player's hover
    /// chrome showed only after the pointer crossed a button).</summary>
    private int RegionOrInertHit(int px, int py)
    {
        int hit = HitTestRegions(px, py, buttonsOnly: false);
        if (hit != 0) return hit;
        if (CaptionWhereInert is { } inert && px >= 0 && py >= 0 && px < _w && py < _h)
        {
            float sc = _scale <= 0f ? 1f : _scale;
            if (inert(new Point2(px / sc, py / sc))) return HTCAPTION;
        }
        return 0;
    }

    /// <summary>An NC message's SCREEN position (lParam) as client DIP — the real point a caption-region hover is
    /// synthesized at.</summary>
    private Point2 ScreenLpToDip(long lp)
        => ScreenPtToDip(new POINT { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) });

    /// <summary>Center of the reported region for <paramref name="hit"/>, in DIP — the synthetic-pointer target that
    /// drives the engine button's hover/press exactly like a real pointer.</summary>
    private Point2 NcCenterDip(TitleBarHit hit)
    {
        for (int i = 0; i < _ncRegionCount; i++)
        {
            if (_ncRegions[i].Hit != hit) continue;
            RectF r = _ncRegions[i].RectDip;
            return new Point2(r.X + r.W * 0.5f, r.Y + r.H * 0.5f);
        }
        return OffscreenDip;
    }

    // ── shared NC → engine synthesis (WM_NCPOINTER* and the legacy WM_NCMOUSE*/WM_NCLBUTTON* fallback feed identical
    //    events). Synthesized client events carry NcSyntheticPointerId so they never collide/coalesce with real contacts.

    /// <summary>NC hover over <paramref name="ncHit"/> → engine PointerMove: at the button center over an engine button,
    /// at the pointer's REAL position (<paramref name="lp"/>, screen px) over a <see cref="TitleBarHit.Caption"/> region —
    /// every update, so the content under a drag band hovers, reveals and holds exactly as it would over client area
    /// (the pop-out's title band) while the OS keeps the press — or offscreen elsewhere. Returns true (consumed, no
    /// classic NC UI) only over an engine button; false to fall through otherwise.</summary>
    private bool NcHover(HWND hWnd, TitleBarHit ncHit, long lp, out LRESULT result)
    {
        result = default;
        if (s_ncDiag) System.Console.Error.WriteLine($"[NC] hover-msg hit={ncHit} ncPointerSeen={_ncPointerSeen} inside={_ncInside}");
        bool changed = !_ncInside;   // client → NC crossing: pull engine hover off whatever was hovered
        _ncInside = true;
        if (ncHit != _ncHover) { _ncHover = ncHit; changed = true; }
        if (ncHit == TitleBarHit.Caption)
        {
            NoteHoverIn(NcSyntheticPointerId, PointerKind.Mouse, caption: true);
            _queue.Enqueue(new InputEvent(InputKind.PointerMove, ScreenLpToDip(lp), 0, 0,
                Mods: Mods(), TimestampMs: Now(), PointerId: NcSyntheticPointerId));
            PaintRequested?.Invoke();
            return false;   // DefWindowProc keeps its own caption tracking (the press → the move loop, double-click)
        }
        if (ncHit != TitleBarHit.Client) NoteHoverIn(NcSyntheticPointerId, PointerKind.Mouse, caption: true);   // a caption button is in the window
        if (changed)
        {
            _queue.Enqueue(new InputEvent(InputKind.PointerMove,
                ncHit == TitleBarHit.Client ? OffscreenDip : NcCenterDip(ncHit), 0, 0,
                Mods: Mods(), TimestampMs: Now(), PointerId: NcSyntheticPointerId));
            PaintRequested?.Invoke();   // NC interactions can arrive while the frame loop idles
        }
        if (ncHit != TitleBarHit.Client) { result = 0; return true; }   // eat over engine buttons (no classic NC UI)
        return false;
    }

    /// <summary>NC press on <paramref name="ncHit"/> → engine PointerDown at the button center. A caption region, an
    /// island and the resize frame fall through to DefWindowProc (the OS move/size loop — the ONLY way content moves a
    /// window under mouse-in-pointer — and double-click maximize).</summary>
    private bool NcPress(TitleBarHit ncHit, out LRESULT result)
    {
        result = default;
        if (s_ncDiag) System.Console.Error.WriteLine($"[NC] press-msg hit={ncHit}");
        if (ncHit is TitleBarHit.Client or TitleBarHit.Caption) return false;
        _ncPress = ncHit;
        _queue.Enqueue(new InputEvent(InputKind.PointerDown, NcCenterDip(ncHit), 0, 0,
            Mods: Mods(), TimestampMs: Now(), PointerId: NcSyntheticPointerId));
        PaintRequested?.Invoke();
        result = 0;
        return true;   // consumed: DefWindowProc would draw the classic NC button press
    }

    /// <summary>NC release → click (engine OnClick invokes Minimize/ToggleMaximize/Close) when over the pressed button,
    /// else cancel (offscreen up clears the pressed state without firing). Falls through if no NC press was held.</summary>
    private bool NcRelease(TitleBarHit ncHit, out LRESULT result)
    {
        result = default;
        if (s_ncDiag) System.Console.Error.WriteLine($"[NC] release-msg hit={ncHit} press={_ncPress}");
        if (_ncPress == TitleBarHit.Client) return false;
        _queue.Enqueue(new InputEvent(InputKind.PointerUp,
            ncHit == _ncPress ? NcCenterDip(_ncPress) : OffscreenDip, 0, 0,
            Mods: Mods(), TimestampMs: Now(), PointerId: NcSyntheticPointerId));
        _ncPress = TitleBarHit.Client;
        PaintRequested?.Invoke();
        result = 0;
        return true;
    }

    /// <summary>Whether an NC pointer DOWN/UP transitioned the primary button. Mouse-in-pointer delivers EVERY physical
    /// button as WM_NCPOINTERDOWN/UP (the client path reads the same ButtonChangeType for right/middle clicks), so a
    /// right, middle or side click on Min/Max/Close used to arrive as a left click and run the button's action. A
    /// non-primary change, or a contact whose info can no longer be read, falls through to DefWindowProc: no engine
    /// click, and a side button still reaches WM_APPCOMMAND for back/forward.</summary>
    private bool NcPrimaryButton(WPARAM wParam)
    {
        POINTER_INFO pi;
        if (!GetPointerInfo(GET_POINTERID_WPARAM(wParam), &pi)) return false;
        Decode(in pi, out PointerKind kind, out _, out _, out _);
        return NcPrimaryChange(kind, pi.pointerType, pi.ButtonChangeType);
    }

    /// <summary>The NC caption-button rule: only the engine's primary button (0, see <see cref="PointerButton"/>) presses
    /// or clicks an engine caption button. Right (1), middle (2), the side buttons (3/4) and a pen barrel never do.</summary>
    internal static bool NcPrimaryChange(PointerKind kind, uint pointerType, uint buttonChangeType)
        => PointerButton(kind, pointerType, buttonChangeType) == 0;

    private CursorId _cursor = CursorId.Arrow;
    private readonly HCURSOR[] _cursorCache = new HCURSOR[11];

    /// <summary>Set the client-area cursor (applied immediately and re-asserted on every WM_SETCURSOR over the client).</summary>
    public void SetCursor(CursorId id)
    {
        _cursor = id;
        ApplyCursor();
    }

    private void ApplyCursor()
        => TerraFX.Interop.Windows.Windows.SetCursor(CursorFor(_cursor));

    private HCURSOR CursorFor(CursorId id)
    {
        if (id == CursorId.Hidden) return HCURSOR.NULL;
        int slot = id.Value is >= 0 and < 11 ? id.Value : 0;
        HCURSOR h = _cursorCache[slot];
        if (h != HCURSOR.NULL) return h;
        h = LoadCursorW(default, (char*)IdcFor(id));
        _cursorCache[slot] = h;
        return h;
    }

    private static int IdcFor(CursorId id) => id.Value switch
    {
        1 => 32513,   // IDC_IBEAM
        2 => 32649,   // IDC_HAND
        3 => 32644,   // IDC_SIZEWE
        4 => 32645,   // IDC_SIZENS
        5 => 32642,   // IDC_SIZENWSE
        6 => 32643,   // IDC_SIZENESW
        7 => 32646,   // IDC_SIZEALL
        8 => 32515,   // IDC_CROSS
        9 => 32648,   // IDC_NO
        10 => 32514,  // IDC_WAIT
        _ => IDC_ARROW,
    };

    /// <summary>Minimized or hidden: no contact can start on a window nobody can touch, so the DirectManipulation idle drain has nothing
    /// to drain and its 250 ms beat would only wake a parked loop four times a second for nothing.</summary>
    private bool IsParkedForScroll() => IsIconic(_hwnd) || !IsWindowVisible(_hwnd);

    public int PumpInto(InputEventRing ring)
    {
        MSG msg;
        while (PeekMessageW(&msg, HWND.NULL, 0, 0, PM_REMOVE))
            DispatchQueuedMessage(&msg);
        // Idle drain (scroll-v3-plan-2026-08-17.md §5.2): DirectManipulation's manual-update queue must never sit
        // forever. PumpScroll only runs from Paint while ScrollProducerLive (a contact engaged/pending or RUNNING), so
        // an Enabled-but-idle producer needs its own periodic beat here — every wake, not every produced frame.
        if (_dm is { Enabled: true } dm && !dm.Live && Environment.TickCount64 - dm.LastUpdateMs >= 250 && !IsParkedForScroll())
            dm.UpdateIdle();
        TryEmitFallbackLift();   // touchpad-fallback silence lift (also fires off the LiftTimer when the loop is idle — see below)
        return _queue.MoveTo(ring);
    }

    /// <summary>
    /// The ONE per-produced-frame DirectManipulation <c>Update</c> (<c>IPlatformWindow.PumpScroll</c>,
    /// scroll-v3-plan-2026-08-17.md §5.2): called from <c>AppHost.Paint</c> AFTER the display-phase gate, at a lattice-
    /// snapped instant — never before it, so a frame-aligned producer never issues an <c>Update</c> against a frame the
    /// gate turns out to decline. Every contact event that one <c>Update</c> produces (at most one
    /// <see cref="InputKind.Scroll"/> Sample per produced frame per contact, plus a Begin/End on a status edge) is stamped
    /// <see cref="FluentGpu.Scroll.Runtime.ContactStamp.ForFrame"/> of <paramref name="clock"/> — the NEXT tick's present
    /// (<c>PresentQpc + RefreshQpc</c>), the first render turn guaranteed to see it, so the render read of this same tick
    /// shows the previous sample whichever side of the UI's write it lands on (<c>Win32DirectManipulation.UpdateFrame</c>).
    /// <para>Also drives the touchpad wheel-fallback's silence-lift check (<see cref="TryEmitFallbackLift"/>) at this
    /// same frame-aligned instant — <see cref="PumpInto"/> already checks it on every wake and the
    /// <see cref="LiftTimerId"/> WM_TIMER checks it when the loop is fully idle, but a live scroll-producing session
    /// wants the lift decision tied to the frame clock, not message-pump jitter.</para>
    /// <para>Returns only the events THIS call enqueued: <see cref="PumpInto"/> already drained <see cref="_queue"/>
    /// earlier this frame (before the phase gate), so whatever lands in it between here and there is exactly this
    /// call's own production — the same "move whatever's pending" shape <see cref="PumpInto"/> uses.</para>
    /// </summary>
    public int PumpScroll(in FrameClock clock, InputEventRing ring)
    {
        if (_dm is { Enabled: true } dm && dm.Live) dm.UpdateFrame(in clock);
        TryEmitFallbackLift();
        return _queue.MoveTo(ring);
    }

    /// <summary>True while DirectManipulation has a contact engaged/pending or RUNNING, or a touchpad wheel-fallback
    /// gesture is live — either way the host must produce one frame per refresh so <see cref="PumpScroll"/> is pumped
    /// every vblank (scroll-v3-plan-2026-08-17.md §5.2).</summary>
    public bool ScrollProducerLive => (_dm?.Live ?? false) || _fbActive;

    private void DispatchQueuedMessage(MSG* msg)
    {
        // DirectManipulation (§7): feed every message to ProcessInput BEFORE dispatch. When DM owns an active touchpad
        // contact it consumes the packet so it never reaches the WndProc wheel fallback.
        if (_dm is { Enabled: true } dm && dm.ProcessInput(msg)) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), loopBefore = _moveLoopStartMs;
        TranslateMessage(msg);
        DispatchMessageW(msg);
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        // Always-on, one line per SLOW dispatch (never per message): the frame ledger's `pumpMs` only says the UI thread sat in
        // message dispatch (a 1.18 s pump stall in a real-data bench, 2026-10-21), not WHICH message. A modal move/size or menu
        // loop runs inside its own dispatch by design; `modal` marks a dispatch that entered one, so a reader can set those aside.
        if (ticks > SlowDispatchTicks)
            Diag.Line($"[window.msg.slow] msg=0x{msg->message:X4} wParam=0x{(nuint)msg->wParam:X} ms={ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0} " +
                      $"modal={(_moveLoopStartMs != loopBefore ? 1 : 0)} own={(msg->hwnd == _hwnd ? 1 : 0)}");
    }

    /// <summary>A message dispatch longer than this (25 ms: three 120 Hz frames) is logged as <c>[window.msg.slow]</c>.</summary>
    private static readonly long SlowDispatchTicks = System.Diagnostics.Stopwatch.Frequency / 40;

    /// <summary>The device stamp for a wheel packet, and the ONE place that records how good it is.
    ///
    /// The hi-res branch has always resolved <c>POINTER_INFO.PerformanceCount</c>; the DETENTED branch enqueued
    /// <c>QpcTicks: 0</c>, which silently degrades every latency figure derived from a wheel gesture to millisecond
    /// message time. Since the same pointer id is already in hand, the identical lookup costs one call and upgrades the
    /// only non-contact path that can carry a hardware stamp at all.
    ///
    /// Deliberately NOT fixed by calling <c>EnableMouseInPointer(TRUE)</c>: that is callable once per process, is
    /// irreversible, and re-routes input app-wide — a behaviour fork inside the instrument, which would change the very
    /// feel being measured. Record the provenance instead and let the packager refuse sub-tick percentiles below
    /// <see cref="FluentGpu.Foundation.GenStampQuality.Hardware"/>.</summary>
    private long WheelStampQpc(uint wheelPid)
    {
        POINTER_INFO pi;
        if (GetPointerInfo(wheelPid, &pi) && pi.PerformanceCount != 0) return unchecked((long)pi.PerformanceCount);
        return System.Diagnostics.Stopwatch.GetTimestamp();   // no device stamp: the moment WE received the message
    }

    /// <summary>Fallback-gesture lift (scroll-feel-rework-v2 §5/§6): the touchpad wheel packets have gone silent for the
    /// cadence-adaptive <see cref="_fbLiftMs"/> window ⇒ the contact (or its OS momentum tail) ended, so synthesize the
    /// ScrollEnd (flagged <c>LiftDetectedLate</c>, so the dispatcher authors the release from what is shown now). Idempotent (guarded by <see cref="_fbActive"/> + the monotonic elapsed check), so it is safe to call from
    /// BOTH the per-frame <see cref="PumpInto"/> AND the <see cref="LiftTimerId"/> WM_TIMER — the timer guarantees the check
    /// runs even when the frame loop is fully idle (no PumpInto). Silence is measured on the MONOTONIC clock
    /// (Environment.TickCount64), never GetMessageTime (which freezes between messages). The ScrollEnd is STAMPED with the
    /// LAST packet's message time/QPC, never the detection wall-clock — the velocity window must evaluate against the true
    /// lift or it always reads "stopped" and kills every fallback fling.</summary>
    private void TryEmitFallbackLift()
    {
        if (!_fbActive || Environment.TickCount64 - _fbLastTick < _fbLiftMs) return;
        EndFallbackContact();
    }

    /// <summary>Closes the live touchpad wheel-fallback contact now (idempotent): the End is stamped at the LAST packet and
    /// flagged <c>LiftDetectedLate</c>.</summary>
    private void EndFallbackContact()
    {
        if (!_fbActive) return;
        _fbActive = false;
        KillTimer(_hwnd, LiftTimerId);
        DeliverScroll(new FluentGpu.Scroll.Runtime.ScrollInputEvent(FluentGpu.Scroll.Runtime.ScrollSource.Touchpad,
            FluentGpu.Scroll.Runtime.ScrollGesture.End, _fbLastQpc, _fbLastPos, 0f, 0f, _fbPointerId, Mods()) { LiftDetectedLate = true },
            PointerKind.Touchpad, _fbLastMs);
    }

    /// <summary>Deposit one observed inter-packet gap (ms) into the fixed median ring (§6 lift adaptivity).</summary>
    private void PushGap(uint gapMs)
    {
        _gapRing[_gapHead] = gapMs;
        _gapHead = (_gapHead + 1) % GapRingSize;
        if (_gapCount < GapRingSize) _gapCount++;
    }

    /// <summary>The cadence-adaptive lift window = clamp(1.4 × median observed inter-packet gap, 50, 120) ms (§6). Before
    /// any cadence is observed it stays at the 80 ms default. Zero-alloc: a stackalloc copy + insertion sort of ≤8 gaps.</summary>
    private uint AdaptiveLiftMs()
    {
        if (_gapCount == 0) return FallbackLiftDefaultMs;
        Span<uint> tmp = stackalloc uint[GapRingSize];
        for (int i = 0; i < _gapCount; i++) tmp[i] = _gapRing[i];
        for (int i = 1; i < _gapCount; i++)   // insertion sort (tiny n)
        {
            uint v = tmp[i]; int j = i - 1;
            while (j >= 0 && tmp[j] > v) { tmp[j + 1] = tmp[j]; j--; }
            tmp[j + 1] = v;
        }
        uint median = tmp[_gapCount / 2];
        float lift = 1.4f * median;
        if (lift < FallbackLiftMinMs) lift = FallbackLiftMinMs;
        if (lift > FallbackLiftMaxMs) lift = FallbackLiftMaxMs;
        return (uint)lift;
    }


    /// <summary>The wheel classifier (scroll-v3-plan-2026-08-17.md §5.3): three rules, latched per gesture (a
    /// <see cref="WheelGestureGapMs"/> idle gap re-evaluates), in priority order: (1) authoritative device evidence
    /// (<see cref="WheelSourceEvidenceOf"/> / <see cref="PointerKindOf"/> → PT_TOUCHPAD) ⇒ hi-res; (2) sub-notch
    /// granularity (<paramref name="notch"/> not an exact multiple of 120) ⇒ hi-res (a free-spin mouse wants
    /// 1:1-ish motion, not detents); (3) otherwise ⇒ detented mouse. Rules 1/2 only ever LATCH hi-res true for the
    /// gesture (never flip back), so a stray packet mid-stream can't toggle the physics path.
    ///
    /// <para>DirectManipulation arbitration: while <see cref="Win32DirectManipulation.Live"/> (a contact
    /// engaged/pending or a manipulation RUNNING), this packet's device evidence decides ownership — a POSITIVELY
    /// IDENTIFIED physical mouse takes over immediately
    /// (<see cref="Win32DirectManipulation.TryStopForPhysicalWheel"/> ends the manipulation with a synchronous
    /// ScrollEnd, then this same packet classifies fresh below); a touchpad, or a source the OS cannot positively
    /// resolve, stays DM-owned and this packet is swallowed (DM already reports that motion through its own phase
    /// stream — <see cref="TraceWheelSwallow"/> leaves a trace row so a capture never reads as "no wheel event").
    /// There is no synthesized-burst defense left to run: that heuristic's premise (runway exhaustion mid-INERTIA
    /// producing spurious exact-±120 bursts) cannot occur now that DM never enters OS INERTIA (§5.2).</para>
    ///
    /// <para>Shared by the owner window's own WM_POINTERWHEEL/HWHEEL case and <see cref="ForwardPopupPointerWheel"/>
    /// (<paramref name="fromPopup"/> = true): the wheel gesture state (the classifier latch,
    /// <see cref="_fbActive"/>, the inter-packet gap ring, <see cref="_fbLastQpc"/>) is owner-window state shared
    /// with popups — one gesture at a time. DirectManipulation is never live over a popup HWND (DM_POINTERHITTEST
    /// only ever fires for the window under the pointer), so a precision-touchpad pan over a flyout falls straight
    /// through rule 1 into the touchpad contact stream below, and the popup subtree gets the same engine-owned
    /// fling a main-window pan gets (<c>WheelPt(lp)</c> already maps screen → OWNER dip, so the emitted event hits
    /// the popup subtree).</para></summary>
    internal void HandlePointerWheel(uint pid, long lp, short notch, bool horizontal, bool fromPopup)
    {
        _ = fromPopup;
        uint nowMs = Now();
        uint wheelGapMs = nowMs - _lastWheelMs;   // packet spacing (huge on the first-ever packet — fine)
        bool streamIdle = wheelGapMs > (uint)FluentGpu.Scroll.Runtime.WheelClassifier.GestureGapMs;
        _lastWheelMs = nowMs;
        if (streamIdle) { _wheelAccumX = 0; _wheelAccumY = 0; }

        DmWheelSourceEvidence sourceEvidence = WheelSourceEvidenceOf(pid);
        if (sourceEvidence != DmWheelSourceEvidence.Touchpad && PointerKindOf(pid) == PointerKind.Touchpad)
            sourceEvidence = DmWheelSourceEvidence.Touchpad;
        var evidence = sourceEvidence switch
        {
            DmWheelSourceEvidence.Touchpad => FluentGpu.Scroll.Runtime.WheelDeviceEvidence.PrecisionTouchpad,
            DmWheelSourceEvidence.PhysicalMouse => FluentGpu.Scroll.Runtime.WheelDeviceEvidence.Mouse,
            _ => FluentGpu.Scroll.Runtime.WheelDeviceEvidence.Unknown,
        };

        // DM owns the touchpad while it is live: its packets never reach the wheel path (swallowed). Only a positively
        // identified physical mouse pre-empts a live manipulation.
        if (_dm is { Enabled: true, Live: true } dm)
        {
            if (evidence == FluentGpu.Scroll.Runtime.WheelDeviceEvidence.Mouse) { dm.TryStopForPhysicalWheel(); _wheelClassifier.Reset(); }
            else return;
        }

        var source = _wheelClassifier.Classify(notch, evidence, streamIdle ? double.PositiveInfinity : wheelGapMs);
        var mods = Mods();
        long qpc = WheelStampQpc(pid);
        var pt = WheelPt(lp);

        if (source == FluentGpu.Scroll.Runtime.ScrollSource.MouseWheelHiRes)
        {
            // A hi-res (free-spin) MOUSE wheel: every packet is a fractional notch on the accumulating wheel cubic — no
            // contact, no silence lift, no coast. A gesture the classifier first latched touchpad and now resolves to a
            // physical mouse closes its contact first.
            if (FluentGpu.Scroll.Runtime.WheelClassifier.IsPinchSynthesis(source, mods)) return;   // Ctrl + hi-res = the OS's legacy pinch synthesis
            EndFallbackContact();
            DeliverScroll(FluentGpu.Scroll.Runtime.WheelClassifier.HiResNotch(notch, horizontal, qpc, pt, pid, mods), PointerKind.Mouse, nowMs);
            return;
        }

        if (source == FluentGpu.Scroll.Runtime.ScrollSource.Touchpad)
        {
            // Touchpad-evidenced packets outside DirectManipulation: a contact STREAM in DIP (one notch's raw 120 = the
            // feel's notch distance) — Begin on the first packet, Sample per packet, End on packet silence.
            if (FluentGpu.Scroll.Runtime.WheelClassifier.IsPinchSynthesis(source, mods)) return;   // Ctrl + touchpad = the OS's legacy pinch synthesis
            if (!streamIdle && wheelGapMs > 0 && wheelGapMs < 500) PushGap(wheelGapMs);
            else if (streamIdle) { _gapCount = 0; _gapHead = 0; }
            _fbLiftMs = AdaptiveLiftMs();
            bool streamBegins = !_fbActive;
            if (streamBegins)
            {
                _fbPointerId = pid;
                DeliverScroll(new FluentGpu.Scroll.Runtime.ScrollInputEvent(FluentGpu.Scroll.Runtime.ScrollSource.Touchpad,
                    FluentGpu.Scroll.Runtime.ScrollGesture.Begin, qpc, pt, 0f, 0f, pid, mods), PointerKind.Touchpad, nowMs);
            }
            _fbActive = true;
            _fbLastMs = nowMs; _fbLastQpc = qpc; _fbLastPos = pt;
            long nowTick = Environment.TickCount64;
            _fbLastTick = nowTick;
            if (streamBegins || nowTick - _fbLastArmTick >= _fbLiftMs / 2)
            {
                SetTimer(_hwnd, LiftTimerId, _fbLiftMs, null);
                _fbLastArmTick = nowTick;
            }
            DeliverScroll(FluentGpu.Scroll.Runtime.WheelClassifier.TouchpadWheelSample(notch, horizontal,
                FluentGpu.Scroll.Diag.ScrollTunables.Current.TouchpadWheelDip, qpc, pt, _fbPointerId, mods), PointerKind.Touchpad, nowMs);
            return;
        }

        // Detented mouse: signed per-axis carryover — whole notches per 120 crossed, the remainder kept. Wheel-lines
        // scale the notch count by lines/3 (chars/3 horizontally); page mode uses the fixed page-equivalent multiplier.
        int wholeV = horizontal ? 0 : FluentGpu.Scroll.Runtime.WheelClassifier.Carryover(ref _wheelAccumY, notch);
        int wholeH = horizontal ? FluentGpu.Scroll.Runtime.WheelClassifier.Carryover(ref _wheelAccumX, notch) : 0;
        if (wholeV == 0 && wholeH == 0) return;
        float axisMul = SystemParams.WheelScrollPage ? PageScrollLinesEquivalent
                      : ((horizontal ? SystemParams.WheelScrollChars : SystemParams.WheelScrollLines) / 3f);
        // +notch = away (vertical: flipped to "positive = toward the content end") / right (horizontal: no flip).
        DeliverScroll(FluentGpu.Scroll.Runtime.WheelClassifier.DetentNotch(wholeV, wholeH, axisMul, qpc, pt, pid, mods), PointerKind.Mouse, nowMs);
    }

    public void WaitForWork(int timeoutMs)
        => WaitForWork(new PlatformWaitRequest(timeoutMs));

    public void WaitForWork(in PlatformWaitRequest request)
    {
        int timeoutMs = request.TimeoutMs;
        // An Enabled-but-idle DirectManipulation producer owes PumpInto's idle-drain beat every 250 ms (see PumpInto) —
        // clamp so no host wait (however long/indefinite) starves it. A live gesture instead wakes every produced
        // frame via ScrollProducerLive, so no clamp is needed there.
        if (_dm is { Enabled: true } dm && !dm.Live && (timeoutMs < 0 || timeoutMs > 250) && !IsParkedForScroll())
            timeoutMs = 250;

        if (request.InputWakePolicy is PlatformInputWakePolicy.CoalescePointerMotion && timeoutMs > 0)
        {
            WaitForPacedWork(timeoutMs, request.WakeOnDisplayClock);
            return;
        }
        WaitForImmediateWork(timeoutMs, request.WakeOnDisplayClock);
    }

    /// <summary>The display clock for this window, created on first use. Null when the host never asked for one, or once
    /// the runtime probe has ruled it out (remote session / missing export) — the caller then keeps its wall-clock
    /// timeout, which is the pre-existing behavior.</summary>
    private Win32CompositorClock? DisplayClockOrNull(bool wanted)
    {
        if (!wanted || _closed) return null;
        _compositorClock ??= new Win32CompositorClock(refreshPeriodHintQpc: _displayRefreshPeriodQpc);
        return _compositorClock.IsAvailable ? _compositorClock : null;
    }

    public IRenderDisplayClock? CreateRenderDisplayClock()
    {
        if (_closed) return null;
        _compositorClock ??= new Win32CompositorClock(refreshPeriodHintQpc: _displayRefreshPeriodQpc);
        return _compositorClock.CreateRenderSubscription();
    }

    /// <summary>The always-present half of the wait handle set: the general cross-thread wake, the phase-critical
    /// present-ack wake, and (when the caller asked and the probe holds) the compositor tick. Returns the count written.
    /// Writes at most 3 of the caller's 4 slots — the 4th is reserved for the precise timer.</summary>
    private uint FillWakeHandles(HANDLE* handles, Win32CompositorClock? clock)
    {
        uint n = 0;
        if (_presentAckEvent != HANDLE.NULL) handles[n++] = _presentAckEvent;
        if (clock is not null) handles[n++] = clock.TickEvent;
        return n;
    }

    private void WaitForImmediateWork(int timeoutMs, bool wakeOnDisplayClock)
    {
        Win32CompositorClock? clock = DisplayClockOrNull(wakeOnDisplayClock);
        SetDisplayClockArmed(clock, wakeOnDisplayClock);
        {
            HANDLE* handles = stackalloc HANDLE[4];
            uint n = FillWakeHandles(handles, clock);

            if (s_preciseWait && timeoutMs > 0 && timeoutMs <= 50 && TryEnsurePreciseWaitTimer())
            {
                LARGE_INTEGER due;
                due.QuadPart = -(long)timeoutMs * 10_000L;
                HANDLE timer = _preciseWaitTimer;
                if (SetWaitableTimer(timer, &due, 0, null, null, false))
                {
                    handles[n] = timer;
                    if (MsgWaitForMultipleObjectsEx(
                            n + 1, handles, (uint)(timeoutMs + 16), QS_ALLINPUT, MWMO_INPUTAVAILABLE) != WAIT_FAILED)
                        return;
                }
                DisablePreciseWait();
            }

            uint timeout = timeoutMs < 0 ? 0xFFFFFFFF : (uint)timeoutMs;
            if (timeoutMs != 0 && n > 0)
            {
                MsgWaitForMultipleObjectsEx(n, handles, timeout, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                return;
            }
            MsgWaitForMultipleObjectsEx(0, null, timeout, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        }
    }

    /// <summary>The compositor clock stays armed ACROSS frames while the host wants display pacing (a tick landing
    /// mid-frame is counted, not lost) and parks only when a wait arrives without the request — idle, ambient, HUD,
    /// minimized — so a quiet app runs no compositor wait.</summary>
    private void SetDisplayClockArmed(Win32CompositorClock? clock, bool wanted)
    {
        if (wanted) clock?.Arm();
        else _compositorClock?.Disarm();
    }

    private void WaitForPacedWork(int timeoutMs, bool wakeOnDisplayClock)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long deadline = start + (long)Math.Ceiling(timeoutMs * (System.Diagnostics.Stopwatch.Frequency / 1000.0));
        Win32CompositorClock? clock = DisplayClockOrNull(wakeOnDisplayClock);
        SetDisplayClockArmed(clock, wakeOnDisplayClock);
        {
            HANDLE timer = HANDLE.NULL;
            bool precise = false;

            if (s_preciseWait && timeoutMs <= 50 && TryEnsurePreciseWaitTimer())
            {
                LARGE_INTEGER due;
                due.QuadPart = -(long)timeoutMs * 10_000L;
                timer = _preciseWaitTimer;
                precise = SetWaitableTimer(timer, &due, 0, null, null, false);
                if (!precise) DisablePreciseWait();
            }

            HANDLE* handles = stackalloc HANDLE[4];
            uint handleCount = FillWakeHandles(handles, clock);
            // The wake handles were written in FillWakeHandles' fixed order; recover the indices from the same
            // conditions so the signalled-handle bookkeeping below stays in step with the set that was actually built.
            int ackIndex = _presentAckEvent != HANDLE.NULL ? 0 : -1;
            int tickIndex = clock is not null ? ackIndex + 1 : -1;
            int timerIndex = -1;
            if (precise) { timerIndex = (int)handleCount; handles[handleCount++] = timer; }

            while (true)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                int remainingMs = PacedInputWaitClassifier.RemainingMilliseconds(deadline, now);
                if (remainingMs == 0) { _pacedDeadlineWakes++; return; }
                uint coarseTimeout = precise ? (uint)(remainingMs + 16) : (uint)remainingMs;
                uint result = MsgWaitForMultipleObjectsEx(
                    handleCount, handleCount == 0 ? null : handles, coarseTimeout, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                if (result == WAIT_FAILED) return;
                if (result == WAIT_TIMEOUT) { _pacedDeadlineWakes++; return; }
                if (result >= WAIT_OBJECT_0 && result < WAIT_OBJECT_0 + handleCount)
                {
                    int signaled = (int)(result - WAIT_OBJECT_0);
                    if (signaled == timerIndex) _pacedDeadlineWakes++;
                    return; // wake, present ack, compositor tick and the deadline are all frame-worthy
                }
                if (result != WAIT_OBJECT_0 + handleCount) return;

                bool removed = false;
                MSG msg;
                while (PeekMessageW(&msg, HWND.NULL, 0, 0, PM_NOREMOVE))
                {
                    if (!PacedInputWaitClassifier.IsDeferrable(msg.message))
                    {
                        _pacedUrgentBreaks++;
                        return; // leave urgent input queued for the ordinary frame pump
                    }
                    if (!PeekMessageW(&msg, HWND.NULL, 0, 0, PM_REMOVE)) break;
                    removed = true;
                    if (PacedInputWaitClassifier.IsMotion(msg.message)) _pacedMotionMessages++;
                    DispatchQueuedMessage(&msg);

                    // The phase signal stays urgent even while a continuous motion stream keeps the queue nonempty:
                    // deferring a compositor tick (or a cross-thread wake) behind motion is exactly the phase drift being fixed.
                    if (ackIndex >= 0 && WaitForSingleObject(_presentAckEvent, 0) == WAIT_OBJECT_0) return;
                    if (tickIndex >= 0 && WaitForSingleObject(clock!.TickEvent, 0) == WAIT_OBJECT_0) return;
                    if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                    {
                        _pacedDeadlineWakes++;
                        return;
                    }
                }
                if (!removed) return; // spurious message wake: avoid a zero-time spin
            }
        }
    }

    private bool TryEnsurePreciseWaitTimer()
    {
        if (_preciseWaitTimer != HANDLE.NULL) return true;
        if (_preciseWaitUnavailable) return false;
        HANDLE timer = CreateWaitableTimerExW(
            null, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_MODIFY_STATE | SYNCHRONIZE);
        if (timer == HANDLE.NULL)
        {
            _preciseWaitUnavailable = true;
            return false;
        }
        _preciseWaitTimer = timer;
        return true;
    }

    private void DisablePreciseWait()
    {
        if (_preciseWaitTimer != HANDLE.NULL)
        {
            CloseHandle(_preciseWaitTimer);
            _preciseWaitTimer = HANDLE.NULL;
        }
        _preciseWaitUnavailable = true;
    }

    /// <summary>Thread-safe wake (IPlatformWindow.Wake): signal the present-ack waitable AND post a benign WM_NULL so a
    /// blocked <see cref="WaitForWork"/> returns. The event is what the phase-gate ack depends on; WM_NULL remains for
    /// pumps that only peek messages. PostMessageW / SetEvent are both thread-safe.</summary>
    public void Wake()
    {
        if (_presentAckEvent != HANDLE.NULL) SetEvent(_presentAckEvent);
        PostMessageW(_hwnd, 0u /* WM_NULL */, 0, 0);
    }

    /// <summary>The display clock the host paces production on (<see cref="IPlatformWindow.DisplayClock"/>): a
    /// snapshot of the compositor clock's tick seq + vblank instant. Unavailable until the first display-paced wait
    /// created the clock, or once the runtime probe ruled the export out (remote sessions).</summary>
    public DisplayClockSample DisplayClock
    {
        get
        {
            var c = _compositorClock;
            return c is { IsAvailable: true }
                ? new DisplayClockSample(true, c.TickSeq, c.TickQpc, c.MeasuredRefreshPeriodQpc, c.IgnoredReturns, c.SlotDrops, c.Decimating)
                : default;
        }
    }

    /// <summary>The window's TRUE per-monitor refresh period (Stopwatch/QPC domain; 0 = unknown), re-derived on
    /// WM_DISPLAYCHANGE, WM_EXITSIZEMOVE and a monitor-changing WM_MOVE by <see cref="OnDisplayChanged"/> — see that
    /// method's doc for why DwmGetCompositionTimingInfo(HWND.NULL) cannot answer this. Cheap to read (a cached
    /// field); the engine seam's counterpart defaults to 0, so a host that never wires this up degrades exactly like
    /// it did before this existed. Also paces <see cref="Win32CompositorClock"/>'s published tick lattice
    /// (<c>SetWindowPeriodQpc</c>): when the window's monitor is slower than the DWM-global compositor clock, the
    /// clock decimates its ticks down to this period instead of publishing every DWM tick.</summary>
    public long DisplayRefreshPeriodQpc => _displayRefreshPeriodQpc;

    /// <summary>Re-derive <see cref="DisplayRefreshPeriodQpc"/> after a display topology change: a monitor
    /// added/removed/reconfigured (WM_DISPLAYCHANGE), a drag that may have crossed monitors (WM_EXITSIZEMOVE — the
    /// one reliable settle point for a pure titlebar move, since neither WM_DISPLAYCHANGE nor WM_DPICHANGED fires for
    /// a same-DPI, different-refresh monitor hop), or a WM_MOVE whose cheap <c>MonitorFromWindow</c> recheck found
    /// <see cref="_monitor"/> stale (a keyboard snap / Win+Shift+Arrow hop fires neither of the other two messages —
    /// Gecko re-probes its monitor every vsync loop iteration; this is the per-window equivalent). Re-caches
    /// <see cref="_monitor"/> too, so the WM_MOVE recheck has a fresh baseline. Also re-probes the compositor clock
    /// and pushes it the new period: a display topology change is exactly the moment
    /// <c>DCompositionWaitForCompositorClock</c> can fail once (Win32CompositorClock's own doc), and its old
    /// behavior — <c>MarkUnavailable</c> latching off for the whole process on a single transient failure — is
    /// precisely the bug this reprobe exists to recover from; <c>SetWindowPeriodQpc</c> keeps the clock's slot
    /// lattice paced to whichever monitor the window is on right now.</summary>
    private void OnDisplayChanged()
    {
        _monitor = MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);
        _displayRefreshPeriodQpc = DisplayInfo.ForWindow((nint)_hwnd).RefreshPeriodQpc;
        _compositorClock?.Reprobe();
        _compositorClock?.SetWindowPeriodQpc(_displayRefreshPeriodQpc);
    }

    private Action<string, bool>? _announceDelegate;   // the exact delegate this window installed on InputHooks.Default (identity-compared on Dispose)

    /// <summary>Raise a screen-reader announcement (UIA live region) on this window's provider — wired onto
    /// <see cref="FluentGpu.Hooks.InputHooks"/>.Announce. Best-effort; a no-op when no assistive tech is listening.</summary>
    internal void AnnounceUia(string text, bool assertive) => Win32Uia.Announce(_uiaProvider, text, assertive);

    public void Dispose()
    {
        if (_occlusionReg is not null) Win32WindowOcclusion.Release(_occlusionReg);
        _occlusionReg = null;
        _occlusionHooks = 2;
        Win32DropTarget.Revoke(_dropReg);   // RevokeDragDrop + free the CCW before the HWND dies
        _dropReg = null;
        _dm?.Dispose();   // DManip: Stop/RemoveEventHandler/Disable/Abandon/Deactivate + Release all + free the sink CCW (needs a live HWND for Deactivate)
        _dm = null;
        _textInput?.DisposeSip();   // release the WinRT InputPane refs + SIP event subscriptions before the HWND dies
        _boundsPending = false;   // a held full-screen change dies with the window: nothing to apply
        if (_hwnd != HWND.NULL) { KillTimer(_hwnd, MoveLoopTimerId); KillTimer(_hwnd, LiftTimerId); KillTimer(_hwnd, PendingBoundsTimerId); KillTimer(_hwnd, PresenceTimerId); DestroyWindow(_hwnd); }
        // Stop the vblank waiter BEFORE the events it and the render thread signal are closed.
        _compositorClock?.Dispose();
        _compositorClock = null;
        if (_preciseWaitTimer != HANDLE.NULL) { CloseHandle(_preciseWaitTimer); _preciseWaitTimer = HANDLE.NULL; }
        if (_presentAckEvent != HANDLE.NULL) { CloseHandle(_presentAckEvent); _presentAckEvent = HANDLE.NULL; }
        if (_boundsAppliedEvent != HANDLE.NULL) { CloseHandle(_boundsAppliedEvent); _boundsAppliedEvent = HANDLE.NULL; }
        // The UIA provider CCW is intentionally LEAKED (not freed): UIA may still hold a ref after the HWND dies and a
        // synchronous free would risk a use-after-free. A few bytes, one per window, reclaimed at process exit.
        if (_uiaProvider != null)
        {
            _uiaProvider = null;
            var hooks = FluentGpu.Hooks.InputHooks.Current.Default;
            if (_announceDelegate is not null && ReferenceEquals(hooks.Announce, _announceDelegate)) hooks.Announce = null;
            _announceDelegate = null;
        }
        if (_self.IsAllocated) _self.Free();
    }

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadImageW_File(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    /// <summary>Load the app's deployed multi-res icon (<c>assets/AppIcon/appicon.ico</c>, beside the exe) as an HICON
    /// for the window class. IMAGE_ICON=1, LR_LOADFROMFILE=0x10 | LR_DEFAULTSIZE=0x40. Returns 0 if the file is absent.</summary>
    private static nint LoadAppIcon()
    {
        string ico = Path.Combine(AppContext.BaseDirectory, "assets", "AppIcon", "appicon.ico");
        return File.Exists(ico) ? LoadImageW_File(0, ico, 1, 0, 0, 0x10 | 0x40) : 0;
    }

    [UnmanagedCallersOnly]
    private static LRESULT StaticWndProc(HWND hWnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == WM_NCCREATE)
        {
            CREATESTRUCTW* cs = (CREATESTRUCTW*)(nint)lParam;
            SetWindowLongPtrW(hWnd, GWLP_USERDATA, (nint)cs->lpCreateParams);
        }

        nint ud = GetWindowLongPtrW(hWnd, GWLP_USERDATA);
        Win32Window? self = ud != 0 ? GCHandle.FromIntPtr(ud).Target as Win32Window : s_constructing;
        if (self is not null && self.Handle32(hWnd, msg, wParam, lParam, out LRESULT r)) return r;
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private bool Handle32(HWND hWnd, uint msg, WPARAM wParam, LPARAM lParam, out LRESULT result)
    {
        result = default;
        // TaskbarButtonCreated is a registered (runtime) message — cannot live in the compile-time WM_* switch.
        // One uint compare per message; the id is 0 until the first window registers it.
        if (s_taskbarButtonCreatedMsg != 0 && msg == s_taskbarButtonCreatedMsg)
        {
            Win32App.RaiseTaskbarButtonCreated();
            return false;   // don't consume — DefWindowProc still runs
        }
        if (s_testInputMsg != 0 && msg == s_testInputMsg) { HandleTestInput(wParam, lParam); result = 0; return true; }
        long lp = (long)(nint)lParam;
        switch (msg)
        {
            case WM_DESTROY: _closed = true; PostQuitMessage(0); return true;
            case WM_CLOSE:
                // Ask the app first (IPlatformWindow.CloseRequested): a close-to-tray app keeps the window and hides it.
                // A session-end close is never kept (WindowCloseGate). Consumed either way — DefWindowProc would destroy.
                if (!_closeGate.ShouldDestroy(CloseRequested)) return true;
                _closed = true; DestroyWindow(hWnd); return true;
            case WM_QUERYENDSESSION:
                // Logoff / shutdown / the Restart Manager: every later WM_CLOSE is a session-end close. Not consumed —
                // DefWindowProc answers TRUE (refusing only makes a real logoff hang on this window).
                _closeGate.OnQueryEndSession();
                return false;
            case WM_ENDSESSION:
                _closeGate.OnEndSession((nuint)wParam != 0);   // FALSE = someone cancelled the end; closes are user closes again
                return false;
            case Win32Uia.WM_GETOBJECT:
                // Hand the UIA root provider to a connecting client; non-UIA object ids fall through to DefWindowProc.
                if (Win32Uia.HandleGetObject((nint)hWnd, (nint)wParam, (nint)lParam, _uiaProvider, out nint uiaRes)) { result = (LRESULT)uiaRes; return true; }
                return false;
            case WM_ERASEBKGND: result = (LRESULT)1; return true;   // we paint every pixel — suppress the flicker-erase
            case WM_GETMINMAXINFO:
                // Clamp only opted-in axes. A primary window requests a logical-DIP floor through WindowDesc; detached
                // windows retain the dynamic physical-px setter. No request keeps USER32's default for that axis.
                bool clampW = _minClientPx.Width > 0f || _minClientDip.Width > 0f;
                bool clampH = _minClientPx.Height > 0f || _minClientDip.Height > 0f;
                // WindowDesc.MaxClientSizeDip: the opt-in ceiling, per axis, with the same DIP-to-px and frame arithmetic.
                bool capW = _maxClientDip.Width > 0f, capH = _maxClientDip.Height > 0f;
                if (clampW || clampH || capW || capH)
                {
                    // Preserve USER32's unrequested axis/limits, but explicitly replace opted-in axes: a responsive app
                    // may deliberately support a width below the generic top-level minimum.
                    result = DefWindowProcW(hWnd, msg, wParam, lParam);
                    uint dpi = GetDpiForWindow(hWnd);
                    if (dpi == 0) dpi = 96u;
                    int clientW = _minClientPx.Width > 0f
                        ? (int)MathF.Ceiling(_minClientPx.Width)
                        : MinTrackSizing.DipToPx(_minClientDip.Width, dpi);
                    int clientH = _minClientPx.Height > 0f
                        ? (int)MathF.Ceiling(_minClientPx.Height)
                        : MinTrackSizing.DipToPx(_minClientDip.Height, dpi);
                    ClientToWindowPx(hWnd, clientW, clientH, out int minW, out int minH);
                    MINMAXINFO* mmi = (MINMAXINFO*)(nint)lParam;
                    if (clampW) mmi->ptMinTrackSize.x = minW;
                    if (clampH) mmi->ptMinTrackSize.y = minH;
                    if (capW || capH)
                    {
                        ClientToWindowPx(hWnd, MinTrackSizing.DipToPx(_maxClientDip.Width, dpi),
                            MinTrackSizing.DipToPx(_maxClientDip.Height, dpi), out int maxW, out int maxH);
                        // Never below the minimum: USER32 resolves a crossed pair by the maximum, which would shrink the floor.
                        if (capW) mmi->ptMaxTrackSize.x = Math.Max(maxW, mmi->ptMinTrackSize.x);
                        if (capH) mmi->ptMaxTrackSize.y = Math.Max(maxH, mmi->ptMinTrackSize.y);
                    }
                    return true;
                }
                return false;
            case WM_SIZE:
                // Iconic size is 0×0 — adopting it would churn a degenerate swapchain resize + full relayout, and the
                // zoom edge-detect below would mis-fire on the maximized→minimize edge (IsZoomed false while iconic).
                if ((nuint)wParam == SIZE_MINIMIZED) { _lastSizeKind = SIZE_MINIMIZED; return true; }
                if (_changingStyle) { _styleChangeSized = true; return true; }   // not the new size: see ApplyFullscreenBounds
                if (_inMoveSizeLoop) _sizedInMoveSizeLoop = true;
                bool heldSizeArrived = false;   // ApplyPendingBounds's own WM_SIZE, at the size the host already rendered
                {
                    int nw = (int)(lp & 0xFFFF), nh = (int)((lp >> 16) & 0xFFFF);
                    // …and the window already reported it: an intermediate WM_SIZE in the held period (adopted by the host)
                    // means this one paints as usual.
                    heldSizeArrived = _applyingPending && nw == _pendingClientW && nh == _pendingClientH && _w == nw && _h == nh;
                    // …or the size PaintAheadOfSize already presented (and nothing re-reported the client size since).
                    bool aheadArrived = _aheadW > 0 && nw == _aheadW && nh == _aheadH && _w == nw && _h == nh;
                    int fromW = aheadArrived ? _aheadFromW : _w, fromH = aheadArrived ? _aheadFromH : _h;
                    _aheadW = _aheadH = 0;
                    _aheadTaken = aheadArrived;
                    heldSizeArrived |= aheadArrived;
                    nuint kind = (nuint)wParam;
                    // IPlatformWindow.UserResizeEpoch, the no-modal-loop half (see _fitTargetW): a restored→restored size
                    // change the engine did not request, at an unchanged DPI, that is not the last size-to-content target.
                    if (!_inMoveSizeLoop && !_hostResizing && !_fullscreen && _fitTargetW > 0
                        && kind == 0 && _lastSizeKind == 0 && _rawDpiScale == _lastSizeDpi
                        && (nw != fromW || nh != fromH) && (nw != _fitTargetW || nh != _fitTargetH))
                        _userResizeEpoch++;
                    _lastSizeKind = kind;
                    _lastSizeDpi = _rawDpiScale;
                    _w = nw; _h = nh;
                }
                if (_customFrame)
                {
                    // Maximize/restore edge → the custom titlebar re-glyphs max↔restore (and re-reports regions
                    // through the relayout the size change triggers).
                    bool zoomedNow = IsZoomed(hWnd);
                    if (zoomedNow != _wasZoomed)
                    {
                        _wasZoomed = zoomedNow;
                        _queue.Enqueue(new InputEvent(InputKind.WindowStateChanged, default, 0, 0, TimestampMs: Now()));
                    }
                }
                if (_inMoveSizeLoop)
                {
                    // Live video is the ONE exemption from the composited full defer: with no frames the video visual
                    // keeps its pre-resize rect while the frame moves under it, so the picture lags the window. Fall
                    // through to the throttled paint so the hole and the child are recomputed together.
                    // A LiveResize window paints EVERY step, unthrottled: the host lays out and presents at this size before
                    // returning (the newest size always wins: the loop sends the next WM_SIZE only after this one returned).
                    // The stamp holds the keep-alive timer off while steps arrive (the step's frame already advanced motion).
                    // A step painted ahead of its size (PaintAheadOfSize) is not painted again.
                    if (_liveResize) { if (!heldSizeArrived) { _lastModalPaintMs = Environment.TickCount64; _moveLoopPaints++; PaintRequested?.Invoke(); } }
                    else if (!(_composited && !_hasLiveVideo) && !ThrottleModalResizePaint()) PaintRequested?.Invoke();
                    // The peers beat even when this window defers its own paint (F093): the loop's timer can be starved by
                    // the mouse-input peeking, and the other windows must not freeze with it. The host throttles the round.
                    ModalLoopTick?.Invoke();
                    return true;
                }
                // A held full-screen change applied at its present: the host already laid out and rendered this size, and a
                // paint here would run a whole host frame inside SetWindowPos while the presenting thread waits. A size the
                // prediction missed (an OS clamp) paints as before and the normal resize path corrects it.
                if (!heldSizeArrived) PaintRequested?.Invoke();
                return true;
            case 0x02E0:   // WM_DPICHANGED (WinUser.h — not surfaced by the TerraFX static-import set)
            {
                // Per-Monitor V2: the OS does NOT bitmap-stretch — it hands us the new DPI + a suggested window rect
                // on the target monitor and expects us to adopt both. Update the scale FIRST (the SetWindowPos below
                // raises WM_SIZE → the host's resize path re-lays-out in DIPs / re-rasterizes glyphs at the new
                // scale), then take the suggested rect so the window keeps its apparent (DIP) size across monitors.
                if (!_pinnedSurface)
                {
                    _rawDpiScale = ((uint)wParam & 0xFFFF) / 96f;   // LOWORD = X DPI (X and Y are always equal)
                    _scale = _rawDpiScale * _zoom;                  // app zoom survives the monitor hop
                }
                RECT* suggested = (RECT*)(nint)lParam;
                // No explicit OnDisplayChanged() call here: this SetWindowPos moves the window (no SWP_NOMOVE), and
                // USER32 dispatches WM_MOVE synchronously (SendMessage, not PostMessage) before SetWindowPos returns
                // — so the WM_MOVE case's MonitorFromWindow recheck below already runs inline, on this same thread,
                // before RefreshClientSize/PaintRequested fire.
                SetOwnWindowPos(suggested->left, suggested->top,
                    suggested->right - suggested->left, suggested->bottom - suggested->top,
                    SWP_NOZORDER | SWP_NOACTIVATE);
                RefreshClientSize();
                PaintRequested?.Invoke();
                return true;
            }
            case 0x007E:   // WM_DISPLAYCHANGE (WinUser.h — not surfaced by the TerraFX static-import set)
                // A monitor was added/removed/reconfigured (resolution, refresh rate, or arrangement). Re-derive the
                // TRUE per-monitor refresh this window is now on — the fix for the bug where the pacer's rate came
                // from DwmGetCompositionTimingInfo(HWND.NULL), primary-monitor-global, and so never noticed the
                // change. Don't consume: DefWindowProcW still runs (same posture as WM_SETTINGCHANGE above).
                // The protected composition keeper leaves DWM's tree until the topology is quiet (ProtectedKeeperPolicy).
                FluentGpu.Media.ProtectedKeeperPolicy.NoteDisplayChange();
                OnDisplayChanged();
                return false;
            case WM_PAINT:
                PaintRequested?.Invoke();
                ValidateRect(hWnd, null);
                return true;
            case WM_SETTINGCHANGE:
                // OS Settings change. When the changed area is the immersive color set (Settings ▸ Colors: app dark/light
                // flip or accent change) notify the host so it can re-read OS state and re-theme live. lParam is an
                // LPCWSTR naming the area (may be null for some broadcasts). Don't consume it — let DefWindowProc run too.
                if ((nint)lParam != 0 && Marshal.PtrToStringUni((nint)lParam) == "ImmersiveColorSet")
                    Win32App.RaiseSystemColorsChanged();
                // Re-read the wheel-lines/chars preference (scroll-feel-rework-v2 §3.1/§3.2) so a live "wheel scrolls N
                // lines" change takes effect immediately — the broadcast carries no specific area for it, so refresh
                // unconditionally (a cheap pair of SPI reads).
                Win32App.ReadWheelScrollParams();
                // …and the reduced-motion accessibility preference (SPI_GETCLIENTAREAANIMATION), for the same reason: the
                // broadcast carries no area name for it, so refresh unconditionally (one cheap SPI read).
                Win32App.ReadReducedMotion();
                // …and the transparency preference (Personalize\EnableTransparency), the WinUI AcrylicBrush gate.
                Win32App.ReadAdvancedEffects();
                return false;
            case WM_ENTERSIZEMOVE:
                // Entered the OS modal move/size loop. Arm a ~120 Hz timer so frames keep flowing (animations, caret,
                // scroll settle) even when the user holds the window still mid-drag — WM_MOVE alone fires only on motion.
                _inMoveSizeLoop = true;
                _sizedInMoveSizeLoop = false;
                // EVERY loop's start reaches the engine (edge resizes included — consumers filter): the pop-out holds its
                // chrome from here to WindowMoveSizeEnded. Content can only start a loop through a TitleBarHit.Caption
                // region (WM_NCHITTEST → HTCAPTION): a press that begins as CLIENT pointer input cannot be handed to
                // DefWindowProc's loop under mouse-in-pointer (measured 2026-09-22: a posted WM_NCLBUTTONDOWN/HTCAPTION
                // entered the loop ~500 ms AFTER the release, never moved the window during the drag, and the loop did not
                // end until the next click — no WM_POINTERUP reached the window at all, consumed or not).
                _queue.Enqueue(new InputEvent(InputKind.WindowMoveSizeBegan, default, 0, 0, TimestampMs: Now()));
                Diag.Line("[window.loop] begin");   // always-on, one line per gesture (never per frame)
                _lastModalPaintMs = 0;
                _moveLoopStartMs = Environment.TickCount64;
                _moveLoopTicks = 0;
                _moveLoopPaints = 0;
                _moveLoopStartW = _w; _moveLoopStartH = _h; _moveLoopStartDpi = _rawDpiScale;
                SetTimer(hWnd, MoveLoopTimerId, 8, null);
                return true;
            case WM_EXITSIZEMOVE:
                KillTimer(hWnd, MoveLoopTimerId);
                _inMoveSizeLoop = false;
                bool sized = _sizedInMoveSizeLoop;
                _sizedInMoveSizeLoop = false;
                // IPlatformWindow.UserResizeEpoch: the user's frame drag changed the client size. A drag onto a monitor of
                // another DPI resizes through WM_DPICHANGED's suggested rect, not by the user's hand — not counted.
                if (sized && (_w != _moveLoopStartW || _h != _moveLoopStartH) && _rawDpiScale == _moveLoopStartDpi)
                    _userResizeEpoch++;
                // EVERY loop's end reaches the engine (edge resizes included — consumers filter): the chrome hold taken at
                // WindowMoveSizeBegan releases here.
                _queue.Enqueue(new InputEvent(InputKind.WindowMoveSizeEnded, default, 0, 0, TimestampMs: Now()));
                {
                    long loopMs = Environment.TickCount64 - _moveLoopStartMs;
                    string cost = $"ms={loopMs} ticks={_moveLoopTicks} paints={_moveLoopPaints} " +
                        $"fps={(loopMs > 0 ? _moveLoopPaints * 1000.0 / loopMs : 0):0.#} video={(_hasLiveVideo ? 1 : 0)}";
                    if (_liveResize) cost += " live=1";
                    // `paints` counts keep-alive frames (chrome fades), never motion: a composited window's pixels follow the
                    // move inside DWM without a repaint. A LiveResize window also counts each WM_SIZE step it painted (live=1).
                    // `size` is any loop that resized (a snap preview latches it too).
                    Diag.Line(sized ? $"[window.size] end {cost}" : $"[window.move] end {cost}");
                }
                // A pure titlebar drag between two monitors fires no WM_DISPLAYCHANGE (the desktop topology didn't
                // change) and no WM_DPICHANGED either when the two monitors share a DPI but differ in refresh rate —
                // so this settle point is the one reliable place a cross-monitor drag ends. Re-derive here too.
                OnDisplayChanged();
                PaintRequested?.Invoke();   // one settle frame at the final position
                PlacementChanged?.Invoke(); // the gesture's one placement edge (the loop's own moves were held back below)
                return true;
            case WM_TIMER:
                if ((nuint)wParam == PresenceTimerId) { CheckPointerPresence("watch"); return true; }
                if ((nuint)wParam == MoveLoopTimerId)
                {
                    // Composited edge-resize: full defer (zero paints), unless the window opted in to LiveResize. Composited
                    // pure move + non-composited + LiveResize: throttled keep-alives so ambient animation can advance without
                    // flooding the modal loop.
                    if (_inMoveSizeLoop) _moveLoopTicks++;
                    // A LiveResize window keeps these ticks through an edge resize, as for a move (animations run mid-drag).
                    if (!(_composited && _inMoveSizeLoop && _sizedInMoveSizeLoop && !_hasLiveVideo && !_liveResize)
                        && !(_inMoveSizeLoop && ThrottleModalTickPaint()))
                    {
                        if (_inMoveSizeLoop) _moveLoopPaints++;
                        PaintRequested?.Invoke();
                    }
                    // Every beat of the loop, painted or deferred, also ticks the OTHER windows (F093): the loop suspends the
                    // frame loop that ticks them, so without this the main window freezes while a pop-out is dragged, and the
                    // pop-outs while the main window is. The host throttles the round and paints only (never a frame).
                    if (_inMoveSizeLoop) ModalLoopTick?.Invoke();
                    return true;
                }
                if ((nuint)wParam == LiftTimerId)
                {
                    // Touchpad wheel-fallback silence-lift check driven by a short monotonic timer so it fires even when the frame
                    // loop is fully idle (scroll-feel-rework-v2 §5/§6). The WM_TIMER also wakes a blocked WaitForWork, so
                    // the enqueued ScrollEnd is drained by the very next PumpInto. Idempotent (elapsed-guarded) with the
                    // per-frame check; whichever runs first disarms and KillTimers.
                    TryEmitFallbackLift();
                    return true;
                }
                if ((nuint)wParam == PendingBoundsTimerId)
                {
                    // No present committed the held full-screen change in time (no frame at its size reached a present):
                    // apply it anyway. A tick left over from an earlier change (re-armed since) finds too little elapsed and waits.
                    KillTimer(hWnd, PendingBoundsTimerId);
                    if (_boundsPending && (System.Diagnostics.Stopwatch.GetTimestamp() - _pendingSinceQpc) * 1000
                        < (long)PendingBoundsTimeoutMs / 2 * System.Diagnostics.Stopwatch.Frequency)
                        SetTimer(hWnd, PendingBoundsTimerId, PendingBoundsTimeoutMs, null);
                    else ApplyPendingBounds("timer");
                    return true;
                }
                return false;
            case WM_MOVE:
                // Composited window: the visible pixels are a DComp flip surface bound to the HWND, which DWM re-composites
                // at the new screen position on a pure move — no app repaint is needed for the content to track the window,
                // so the per-step paint is dropped (it's pure record+submit+present overhead that lags the modal loop). The
                // WM_ENTERSIZEMOVE 8 ms timer keeps animations/caret live mid-drag and WM_EXITSIZEMOVE paints one settle
                // frame at the final position — both unchanged. Non-composited / redirection-bitmap windows still repaint
                // per step so their content doesn't trail the cursor.
                // Cheap monitor recheck (one syscall, no allocation): a keyboard snap / Win+Shift+Arrow hop moves the
                // window to a different-refresh monitor without ever firing WM_DISPLAYCHANGE or WM_EXITSIZEMOVE (no
                // modal move/size loop runs), so this is the one place left that can catch it — Gecko's per-vsync
                // monitor re-probe, applied per-window instead of per-frame.
                if (MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST) != _monitor) OnDisplayChanged();
                if (!_composited) PaintRequested?.Invoke();
                return true;
            case WM_WINDOWPOSCHANGING when _liveResize:
                result = DefWindowProcW(hWnd, msg, wParam, lParam);   // USER32's min/max track clamp first: the size the window takes
                PaintAheadOfSize(hWnd, (WINDOWPOS*)(nint)lParam);
                return true;
            case WM_WINDOWPOSCHANGED:
                // PlacementChanged outside the modal loop: a keyboard / Snap-layout snap, maximize, minimize, restore, show,
                // hide, full screen, a DPI hop or code moved the window. Inside the loop every step is held back for the one
                // WM_EXITSIZEMOVE edge. Not consumed: DefWindowProc still turns it into WM_SIZE / WM_MOVE.
                if (!_inMoveSizeLoop && PlacementChanged is { } placementChanged)
                {
                    uint posFlags = ((WINDOWPOS*)(nint)lParam)->flags;
                    if ((posFlags & (SWP_NOMOVE | SWP_NOSIZE)) != (SWP_NOMOVE | SWP_NOSIZE)
                        || (posFlags & (SWP_SHOWWINDOW | SWP_HIDEWINDOW)) != 0)
                        placementChanged();
                }
                return false;
            // ── pointer input (mouse-in-pointer: PT_MOUSE/PT_TOUCH/PT_PEN all arrive here) ──────────────────────────────
            // The client moved means we are no longer in the NC area: if a caption press was held and dragged into the
            // client (the NC path holds no capture), cancel it exactly like the NC-leave path, then let real pointer
            // updates own hover again.
            case WM_POINTERUPDATE:
                if (_ncPress != TitleBarHit.Client)
                {
                    _ncPress = TitleBarHit.Client;
                    // The NC press was synthesized on NcSyntheticPointerId — its cancel MUST carry the same reserved id so
                    // it releases ONLY the synthetic NC slot and can never cancel a real contact (a real mouse is id 0).
                    _queue.Enqueue(new InputEvent(InputKind.PointerUp, OffscreenDip, 0, 0,
                        TimestampMs: Now(), PointerId: NcSyntheticPointerId));
                }
                if (_ncInside)
                {
                    // NC → client crossing: park the synthetic NC pointer, or whatever it last hovered (a caption band at
                    // its real position, a caption button at its center) would keep its hover — and its hold — forever.
                    _ncInside = false; _ncHover = TitleBarHit.Client;
                    _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0,
                        TimestampMs: Now(), PointerId: NcSyntheticPointerId));
                }
                PointerUpdate(GET_POINTERID_WPARAM(wParam));
                return true;
            case WM_POINTERDOWN:
                PointerDownUp(GET_POINTERID_WPARAM(wParam), down: true);
                return true;
            case WM_POINTERUP:
                PointerDownUp(GET_POINTERID_WPARAM(wParam), down: false);
                return true;
            case WM_POINTERLEAVE:
            {
                // The hovering pointer left the window (the WM_POINTER analogue of WM_MOUSELEAVE): clear engine hover so
                // it never sticks. Mouse parks the cursor offscreen; a touch/pen contact that lifted already sent its up.
                // ORDER MATTERS for the held primary contact: cancel it FIRST, before the offscreen park move below is
                // even queued — so a latched OnDrag/drag-reorder node's capture is already torn down by the time the
                // (-10000,-10000) sample would otherwise reach it. This is the exact defect the capture hardening
                // exists to close: unfixed, that sample reads as a real drag delta and the picture/thumb flings to the
                // park point (the pop-out-fling bug).
                uint leaveId = GET_POINTERID_WPARAM(wParam);
                LeaveProbe probe;
                if (leaveId == _primaryDownId && _primaryDown)
                {
                    probe = ProbeLeave(leaveId, out _);
                    LogPointerLeave(leaveId, in probe, "cancel");
                    CancelPrimaryContact("pointer-leave");
                }
                else if (TryHandOverPointer(leaveId, out probe)) { LogPointerLeave(leaveId, in probe, "handover"); return true; }   // onto one of our own popup windows: not a leave
                else LogPointerLeave(leaveId, in probe, "park");
                NoteHoverOut();
                _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0,
                    Pointer: PointerKindOf(leaveId), TimestampMs: Now(), PointerId: leaveId));
                return true;
            }
            case WM_POINTERCAPTURECHANGED:
            {
                // Per-pointer capture loss (gesture stolen, contact aborted): cancel just THAT contact's interaction —
                // the dispatcher releases that PointerId's capture/press without firing a click. The HELD primary
                // contact funnels through CancelPrimaryContact (releases the real SetCapture too, and emits the one
                // diag line); any OTHER live contact (a second touch/pen point) keeps the original bare per-id cancel.
                uint capId = GET_POINTERID_WPARAM(wParam);
                if (capId == _primaryDownId && _primaryDown) { CancelPrimaryContact("pointer-capture-changed"); return true; }
                _queue.Enqueue(new InputEvent(InputKind.PointerCancel, default, 0, 0,
                    Pointer: PointerKindOf(capId), TimestampMs: Now(), PointerId: capId));
                return true;
            }
            case DM_POINTERHITTEST:
                // DirectManipulation (§7): claim PT_TOUCHPAD contacts for DManip; leave mouse/touch/pen to the normal
                // path. On SetContact success we consume the message (result 0, no DefWindowProc) — the proven dm-probe
                // shape. Non-touchpad / DM-disabled falls through to DefWindowProc exactly as before (no behavior change).
                if (_dm is { Enabled: true } dmhit)
                {
                    uint hitPid = GET_POINTERID_WPARAM(wParam);
                    PointerKind hitKind = PointerKindOf(hitPid);
                    if (hitKind == PointerKind.Touchpad)
                    {
                        POINTER_INFO hpi;
                        Point2 hitDip = GetPointerInfo(hitPid, &hpi) ? ScreenPtToDip(hpi.ptPixelLocation) : default;
                        if (dmhit.SetContact(hitPid, hitDip)) { result = 0; return true; }
                        // SetContact failure already logged inside; fall through so the OS keeps its default handling.
                    }
                    // A rejected hit-test means DM will NOT own this gesture — the OS then promotes it to WM_POINTERWHEEL
                    // synthesis and the wheel classifier's device-evidence rule (HandlePointerWheel) catches it.
                }
                return false;
            case WM_POINTERWHEEL:
            case WM_POINTERHWHEEL:
            {
                // HIWORD(wParam) = signed notch delta (×120). WM_POINTERWHEEL = VERTICAL, WM_POINTERHWHEEL = horizontal.
                short notch = unchecked((short)((ulong)(nuint)wParam >> 16));
                HandlePointerWheel(GET_POINTERID_WPARAM(wParam), lp, notch, horizontal: msg == WM_POINTERHWHEEL, fromPopup: false);
                return true;
            }
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                // `--fg frame-trace`: F8 drops a "felt wrong" mark in the trace at the moment it is pressed (the owner's recording sessions).
                if ((int)(nuint)wParam == 0x77 /* VK_F8 */ && (lp & (1L << 30)) == 0 && FluentGpu.Hosting.FrameTrace.Enabled)
                    FluentGpu.Hosting.FrameTrace.Mark("f8", "felt-wrong");
                // lParam bit 30 = the key was already down (keyboard auto-repeat).
                _queue.Enqueue(new InputEvent(InputKind.Key, default, 0, (int)(nuint)wParam,
                    Mods: Mods(), IsRepeat: (lp & (1L << 30)) != 0, TimestampMs: Now()));
                // Swallow Alt-chord menu activation (we route access keys ourselves) — but keep Alt+F4 = system close.
                return msg != WM_SYSKEYDOWN || (int)(nuint)wParam != 115 /* VK_F4 */;
            case WM_KEYUP:
            case WM_SYSKEYUP:
                _queue.Enqueue(new InputEvent(InputKind.KeyUp, default, 0, (int)(nuint)wParam, Mods: Mods(), TimestampMs: Now()));
                return true;
            case WM_CHAR:
                // TranslateMessage (run in the pump) synthesizes WM_CHAR from WM_KEYDOWN → the layout/IME-resolved
                // UTF-16 code unit, carried in the InputEvent.KeyCode slot (a non-BMP character arrives as two; the
                // InputDispatcher joins the surrogate pair). Editing/navigation keys still arrive via WM_KEYDOWN.
                _queue.Enqueue(new InputEvent(InputKind.Char, default, 0, (int)(nuint)wParam, Mods: Mods(), TimestampMs: Now()));
                return true;
            case WM_SYSCHAR:
                // TranslateMessage also turns the Alt+character WM_SYSKEYDOWN consumed above into WM_SYSCHAR. DefWindowProc
                // would answer it with SC_KEYMENU, and with no menu bar the system-menu tracker finds no mnemonic and plays
                // the default beep on every access key / Alt+Enter. The keydown already carried the chord, so consume it,
                // except Alt+Space, which still opens the system menu.
                return (int)(nuint)wParam != ' ';
            case WM_ACTIVATE:
                _active = ((nuint)wParam & 0xFFFF) != 0;
                if (!_active) NoteHoverOut();   // the blur is the leave (the dispatcher drops the pointer); the next move re-enters
                _queue.Enqueue(new InputEvent(_active ? InputKind.WindowFocus : InputKind.WindowBlur, default, 0, 0, TimestampMs: Now()));
                return true;
            case WM_COPYDATA:
            {
                // Single-instance activation redirect: a second launch forwarded its activation URI to us via
                // SendMessageTimeoutW (FluentGpu.WindowsApi.Activation.SingleInstanceGate). dwData must equal the agreed
                // cookie (kept in sync with SingleInstanceGate.ActivationCopyDataCookie — the two assemblies are
                // independent peers and can't share the constant). Delivered on the UI thread (the OS dispatches a sent
                // message on the receiver's thread), so RaiseActivationRedirected → AppHost.WakeFrame is UI-thread-safe.
                var cds = (COPYDATASTRUCT*)(nint)lParam;
                if (cds is not null && cds->dwData == ActivationCopyDataCookie)
                {
                    string uri = cds->cbData >= sizeof(char)
                        ? new string((char*)cds->lpData, 0, (int)(cds->cbData / sizeof(char)))
                        : string.Empty;
                    if (!_noActivate) SetForegroundWindow(hWnd);   // bring our window up (the sender granted us foreground via ASFW_ANY); never a NoActivate window
                    Win32App.RaiseActivationRedirected(uri);
                    result = (LRESULT)1;   // TRUE = handled (WM_COPYDATA convention)
                    return true;
                }
                return false;
            }
            case WM_COMMAND:
                // Thumbnail-toolbar click: HIWORD(wParam) == THBN_CLICKED. WM_COMMAND also fires for menus/accelerators
                // — cheap reject first so those take DefWindowProc with zero alloc (no string, no delegate alloc).
                if (((nuint)wParam >> 16) != THBN_CLICKED) return false;
                Win32App.RaiseThumbButtonClicked(unchecked((int)((nuint)wParam & 0xFFFF)));
                result = (LRESULT)0;
                return true;
            case 0x0312:   // WM_HOTKEY: a global hot key registered against this window (Win32App.TryRegisterHotKey)
                if (!Win32App.RaiseHotKey(unchecked((int)(nint)wParam))) return false;
                result = (LRESULT)0;
                return true;
            case WM_APPCOMMAND:
            {
                // Mouse side buttons / keyboard Back-Forward keys. The command is the high word of lParam with the device
                // bits masked off. Only the two navigation commands are claimed; everything else (media keys, volume)
                // falls through to DefWindowProc so the shell still handles it.
                int cmd = unchecked((int)(((ulong)(nint)lParam >> 16) & ~(ulong)FAPPCOMMAND_MASK));
                int which = cmd == APPCOMMAND_BROWSER_BACKWARD ? 0 : cmd == APPCOMMAND_BROWSER_FORWARD ? 1 : -1;
                if (which < 0 || !Win32App.RaiseAppNavigationCommand(which)) return false;
                result = (LRESULT)1;   // "handled" per WM_APPCOMMAND docs
                return true;
            }
            case WM_SETCURSOR:
            {
                // Re-assert the engine-chosen cursor while over the client area — and over a CAPTION REGION, whose hover
                // the NC synthesis delivers to the engine at its real position (NcHover): the content under the band
                // (the pop-out's title band, Cursor = SizeAll) resolves its cursor like any client node, and without this
                // arm DefWindowProc would answer every WM_SETCURSOR over HTCAPTION with the arrow, flickering against
                // the engine's own SetCursor. Everything else (resize frame, engine buttons) stays DefWindowProc's.
                long ht = (long)(nint)lParam & 0xFFFF;
                if (ht == HTCLIENT || (ht == HTCAPTION && _ncInside && _ncHover == TitleBarHit.Caption))
                {
                    ApplyCursor(); result = (LRESULT)1; return true;
                }
                return false;
            }
            case WM_CAPTURECHANGED:
                // Whole-window legacy capture loss. Mouse-in-pointer's implicit PER-POINTER capture is unaffected by
                // this message (its loss surfaces as WM_POINTERCAPTURECHANGED above, already handled) — but the REAL
                // SetCapture taken on the primary mouse press (input-capture hardening, PointerDownUp) IS a legacy
                // capture, and this is its only OS loss signal. lParam is the HWND GAINING capture (0 = none). Our OWN
                // release (ReleaseHeldCapture) clears _captureHeld BEFORE calling ReleaseCapture(), so the synchronous
                // WM_CAPTURECHANGED that call sends here observes _captureHeld already false and is correctly a no-op;
                // anything ELSE stealing capture while we still believe we hold it (_captureHeld true, a DIFFERENT
                // window in lParam — a system dialog, a native control, a modal loop we did not start) is exactly the
                // external-loss case this handler cancels.
                if (_captureHeld && (nint)lParam != (nint)_hwnd) CancelPrimaryContact("capture-changed");
                return true;
            case WM_CANCELMODE:
                // The OS is about to run something that must own input exclusively (a system modal dialog, a
                // menu/scrollbar tracking loop it starts itself, OLE drag-drop) — the one loss signal that fires
                // whether or not capture actually changes hands first, so it is checked independently of
                // _captureHeld/_primaryDown state (CancelPrimaryContact no-ops when nothing is held). Return false:
                // DefWindowProc's own WM_CANCELMODE handling (releasing menu/scrollbar tracking, etc.) still must run.
                CancelPrimaryContact("cancel-mode");
                return false;

            // ── custom frame (WindowDesc.CustomFrame): strip the caption, keep the resize frame (Terminal recipe) ────
            case WM_NCCALCSIZE when _customFrame && !_fullscreen && (nuint)wParam != 0:
            {
                // DefWindowProc insets all four edges by the standard frame (caption included on top); restoring the
                // original top reclaims the caption strip as client while keeping the thin L/R/B frame — DWM shadow,
                // Win11 rounded corners and the L/R/B resize borders all stay system-handled.
                NCCALCSIZE_PARAMS* p = (NCCALCSIZE_PARAMS*)(nint)lParam;
                int savedTop = p->rgrc[0].top;
                DefWindowProcW(hWnd, msg, wParam, lParam);
                p->rgrc[0].top = savedTop;
                if (IsZoomed(hWnd))
                {
                    // Maximized windows hang their frame off-screen on every edge; DefWindowProc already pulled L/R/B
                    // back in — the reclaimed top must be inset too or the bar renders above the screen edge.
                    uint dpi = GetDpiForWindow(hWnd);
                    p->rgrc[0].top += GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi) + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi);
                }
                result = 0;
                return true;
            }

            case WM_NCHITTEST when _customFrame && !_fullscreen:
            {
                // lParam = SCREEN px → client px. Priority: engine caption buttons (they win even inside the top
                // resize band — the Win11 Fitts corner: close stays clickable at y=0), then the top resize band
                // (restored only; L/R/B borders remain DefWindowProc's via the kept thin frame), then the engine
                // regions (islands → HTCLIENT, drag band → HTCAPTION), else DefWindowProc.
                POINT pt = new() { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) };
                ScreenToClient(hWnd, &pt);
                bool zoomed = IsZoomed(hWnd);
                // Maximized, the NCCALCSIZE top inset puts the physical screen-top row at NEGATIVE client y — fold it
                // onto the first hittable row so the Fitts slam-zone still reaches close/max/min and the drag band.
                if (zoomed && pt.y < 0) pt.y = 0;
                int button = HitTestRegions(pt.x, pt.y, buttonsOnly: true);
                if (s_ncDiag && button != 0)
                    System.Console.Error.WriteLine($"[NC] HITTEST button={button} pt=({pt.x},{pt.y}) regions={_ncRegionCount} zoomed={zoomed}");
                if (button != 0) { result = (LRESULT)button; return true; }
                if (!zoomed && pt.y >= 0 && _resizable)
                {
                    uint dpi = GetDpiForWindow(hWnd);
                    int rb = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi) + GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi);
                    if (pt.y < rb)
                    {
                        if (pt.x < rb) { result = (LRESULT)HTTOPLEFT; return true; }
                        if (pt.x >= _w - rb) { result = (LRESULT)HTTOPRIGHT; return true; }
                        int caption = HitTestRegions(pt.x, pt.y, buttonsOnly: false);
                        if (caption == HTCAPTION) { result = (LRESULT)HTCAPTION; return true; }
                        result = (LRESULT)HTTOP;
                        return true;
                    }
                }
                // The engine regions, then drag anywhere: an inert client pixel is the caption (the edges stay
                // DefWindowProc's resize borders).
                int hit = RegionOrInertHit(pt.x, pt.y);
                if (hit != 0) { result = (LRESULT)hit; return true; }
                if (_resizable) return false;
                result = NoResizeHit(DefWindowProcW(hWnd, msg, wParam, lParam));
                return true;
            }

            // WindowDesc.Resizable false on the standard frame: same sizing-edge mapping as the custom-frame case above.
            case WM_NCHITTEST when !_resizable && !_fullscreen:
                result = NoResizeHit(DefWindowProcW(hWnd, msg, wParam, lParam));
                return true;

            // NC pointer → synthesized engine input: HTMIN/HTMAX/HTCLOSE and HTCAPTION pixels are non-client, so client
            // WM_POINTER* never arrives there. Translating the NC stream into pointer events — at the button's center for
            // the buttons, at the REAL position over a caption region — drives the engine-drawn buttons' InteractionAnimator
            // ramps and the content under a drag band (hover, reveal, hold) exactly like a real pointer. Under
            // mouse-in-pointer the caption mouse arrives here (WM_NCPOINTER*); the legacy WM_NCMOUSE*/WM_NCLBUTTON* cases
            // below stay as a fallback for flows that still emit them, suppressed once a pointer message has been seen.
            // wParam: LOW word = pointer id (unused — caption synthesis uses one reserved id), HIGH word = the
            // WM_NCHITTEST result; lParam = SCREEN px (the OS already drag/size-loops via DefWindowProc for HTCAPTION).
            case WM_NCPOINTERUPDATE when _customFrame:
                _ncPointerSeen = true;
                if (!_ncTracking || !_ncInside)
                {
                    // Arm NC leave-tracking so WM_NCMOUSELEAVE still tears the NC hover/press down when the contact leaves
                    // the caption straight off-window (the pointer stream has no NC-specific leave of its own). Re-armed on
                    // every entry into the NC stream, not only after a WM_NCMOUSELEAVE cleared the flag: a client press's
                    // SetCapture or a move loop can end the OS tracking with no leave, and the flag would then never re-arm
                    // it (a drag-anywhere window like the mini player would lose its leave from an inert pixel for good).
                    TRACKMOUSEEVENT tme = new() { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME_LEAVE | TME_NONCLIENT, hwndTrack = hWnd };
                    TrackMouseEvent(&tme);
                    _ncTracking = true;
                }
                if (s_ncDiag) System.Console.Error.WriteLine($"[NC] NCPOINTERUPDATE wParam=0x{(ulong)(nuint)wParam:X} hi-decode={NcHitFromCode((long)((nuint)wParam >> 16))} derived={NcHitAtScreen(hWnd, lp)}");
                return NcHover(hWnd, NcHitAtScreen(hWnd, lp), lp, out result);

            case WM_NCPOINTERDOWN when _customFrame:
                _ncPointerSeen = true;
                if (!NcPrimaryButton(wParam)) { result = 0; return false; }   // right/middle/side: never a caption click
                return NcPress(NcHitAtScreen(hWnd, lp), out result);

            case WM_NCPOINTERUP when _customFrame:
                _ncPointerSeen = true;
                // A non-primary up while a press is held (the left let go as an UPDATE first, then the right) cancels it:
                // Client never matches the held button, so NcRelease sends the offscreen up instead of a click. With no
                // press held it falls through to DefWindowProc like the down did.
                return NcRelease(NcPrimaryButton(wParam) ? NcHitAtScreen(hWnd, lp) : TitleBarHit.Client, out result);

            case WM_NCMOUSEMOVE when _customFrame:
            {
                if (_ncPointerSeen) { result = 0; return false; }   // the WM_NCPOINTER* path owns NC synthesis
                if (!_ncTracking)
                {
                    TRACKMOUSEEVENT tme = new() { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME_LEAVE | TME_NONCLIENT, hwndTrack = hWnd };
                    TrackMouseEvent(&tme);
                    _ncTracking = true;
                }
                return NcHover(hWnd, NcHitAtScreen(hWnd, lp), lp, out result);
            }

            case WM_NCMOUSELEAVE when _customFrame:
                _ncTracking = false;
                if (_ncInside)
                {
                    _ncInside = false; _ncHover = TitleBarHit.Client;
                    NoteHoverOut();   // off the window from a caption pixel (the client crossing clears _ncInside first)
                    Diag.Line("[pointer] leave nc -> park");   // one per caption-stream leave (an edge): the evidence a drag-anywhere window's leave arrived
                    if (_ncPress != TitleBarHit.Client)
                    {
                        // NC presses have no capture: leaving the NC area cancels the press (offscreen up, no click) — on
                        // the reserved id, the only slot NC synthesis ever writes.
                        _ncPress = TitleBarHit.Client;
                        _queue.Enqueue(new InputEvent(InputKind.PointerUp, OffscreenDip, 0, 0,
                            TimestampMs: Now(), PointerId: NcSyntheticPointerId));
                    }
                    _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0,
                        TimestampMs: Now(), PointerId: NcSyntheticPointerId));
                    PaintRequested?.Invoke();
                }
                return false;   // let DefWindowProc finish its own tracking teardown

            // DBLCLK rides the same path: NC double-clicks ALWAYS produce WM_NCLBUTTONDBLCLK (CS_DBLCLKS only affects
            // client messages) — unhandled it reaches DefWindowProc with HTMAX/HTMIN/HTCLOSE and posts a SECOND
            // SYSCOMMAND on top of the engine click. Treated as a press, a double-click decomposes into two clean
            // engine clicks; HTCAPTION still falls through so double-click-to-maximize on the drag band keeps working.
            case WM_NCLBUTTONDOWN when _customFrame:
            case WM_NCLBUTTONDBLCLK when _customFrame:
                if (_ncPointerSeen) { result = 0; return false; }
                return NcPress(NcHitAtScreen(hWnd, lp), out result);

            case WM_NCLBUTTONUP when _customFrame:
                if (_ncPointerSeen) { result = 0; return false; }
                return NcRelease(NcHitAtScreen(hWnd, lp), out result);

            case WM_NCRBUTTONUP when _customFrame && (long)(nuint)wParam == HTCAPTION:
            {
                // An engine BoxEl.WindowDrag band (TitleBarRegionFlags.AppContextMenu): route the right-click to the app
                // as a synthetic right press/release at the click point (the NC synthetic slot); the dispatcher raises the
                // nearest OnContextRequested and, when nothing handles it, calls ShowSystemMenu — the menu still opens.
                if (AppContextMenuRegionAtScreen(hWnd, lp))
                {
                    // The SAME maximized fold AppContextMenuRegionAtScreen applied (the caption row sits at negative
                    // client y): without it the synthetic press lands above row 0, the engine hit-test misses the band's
                    // OnContextRequested and the dispatcher falls back to the system menu.
                    Point2 at = ScreenLpToDip(lp);
                    if (IsZoomed(hWnd) && at.Y < 0f) at = new Point2(at.X, 0f);
                    _queue.Enqueue(new InputEvent(InputKind.PointerDown, at, 1, 0,
                        Mods: Mods(), TimestampMs: Now(), PointerId: NcSyntheticPointerId));
                    _queue.Enqueue(new InputEvent(InputKind.PointerUp, at, 1, 0,
                        Mods: Mods(), TimestampMs: Now(), PointerId: NcSyntheticPointerId));
                    PaintRequested?.Invoke();
                    result = 0;
                    return true;
                }
                // Any other caption band: the shell titlebar context menu, as before.
                ShowSystemMenuCore(hWnd, (short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                result = 0;
                return true;
            }

            case WM_FG_SHOWSYSMENU:   // IPlatformWindow.ShowSystemMenu (posted: runs from the pump, outside the frame)
                ShowSystemMenuCore(hWnd, (short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                result = 0;
                return true;

            case WM_FG_DRIVESIZELOOP:   // DriveSizeLoop (posted: runs from the pump, outside the frame, where a real loop starts)
                RunDrivenSizeLoop(hWnd);
                result = 0;
                return true;

            case WM_FG_APPLYHELDSTEP:
                ApplyHeldStep(hWnd);
                result = 0;
                return true;

            case WM_FG_COMMITBOUNDS:   // IPlatformWindow.CommitPendingBounds from the presenting thread (posted)
                // Only the change it was posted for: a late message for an already applied one is a no-op, and never applies
                // a newer request before ITS first frame is presented.
                if (_boundsPending && (uint)(nuint)wParam == (uint)_pendingGen) ApplyPendingBounds("present");
                result = 0;
                return true;

            case WM_NCACTIVATE when _customFrame:
                // Track activation for the IsActive pull (WM_ACTIVATE drives the engine focus/blur events); lParam -1
                // stops DefWindowProc repainting the classic NC title it thinks it owns.
                _active = (nuint)wParam != 0;
                result = DefWindowProcW(hWnd, msg, wParam, (LPARAM)(-1));
                return true;
            // IME composition: we render the composition inline, so the system composition window is suppressed
            // (WM_IME_SETCONTEXT strips ISC_SHOWUICOMPOSITIONWINDOW; WM_IME_STARTCOMPOSITION is consumed) and the
            // composition events flow to the sink directly (strings can't ride the POD ring).
            case WM_IME_SETCONTEXT:
                result = DefWindowProcW(hWnd, msg, wParam, (LPARAM)(nint)(lp & ~ISC_SHOWUICOMPOSITIONWINDOW));
                return true;
            case WM_IME_STARTCOMPOSITION:
                _textInput?.OnStartComposition();   // null only during CreateWindowExW
                return true;   // consumed → no default composition window
            case WM_IME_COMPOSITION:
                _textInput?.OnComposition(lp);
                return true;
            case WM_IME_ENDCOMPOSITION:
                _textInput?.OnEndComposition();
                return false;  // let DefWindowProc finish the IME teardown
        }
        return false;
    }

    // GET_POINTERID_WPARAM (winuser.h): the pointer id is the LOW word of wParam on every WM_(NC)POINTER* message.
    private static uint GET_POINTERID_WPARAM(WPARAM wParam) => (uint)((nuint)wParam & 0xFFFF);

    // --fg test-input: one Win32TestInput message → the SAME InputEvents WM_POINTER* produces (move/down/up/leave through the
    // PointerMove/PointerDown/PointerUp events, a notch through the detented wheel path), on the reserved test pointer id so a
    // driver never collides with a real contact. Client px → DIP with the window scale, exactly like ScreenPtToDip.
    private void HandleTestInput(WPARAM wParam, LPARAM lParam)
    {
        Win32TestInput.Decode((nuint)wParam, (nint)lParam, out var kind, out int xPx, out int yPx, out short notch);
        float s = _scale <= 0f ? 1f : _scale;
        var dip = new Point2(xPx / s, yPx / s);
        uint id = Win32TestInput.PointerId;
        switch (kind)
        {
            case Win32TestInput.Kind.Move:
                _queue.Enqueue(new InputEvent(InputKind.PointerMove, dip, 0, 0, Mods: Mods(), TimestampMs: Now(), PointerId: id));
                break;
            case Win32TestInput.Kind.Down:
            case Win32TestInput.Kind.RightDown:
                _queue.Enqueue(new InputEvent(InputKind.PointerDown, dip, kind == Win32TestInput.Kind.Down ? 0 : 1, 0,
                    Mods: Mods(), TimestampMs: Now(), PointerId: id));
                break;
            case Win32TestInput.Kind.Up:
            case Win32TestInput.Kind.RightUp:
                _queue.Enqueue(new InputEvent(InputKind.PointerUp, dip, kind == Win32TestInput.Kind.Up ? 0 : 1, 0,
                    Mods: Mods(), TimestampMs: Now(), PointerId: id));
                break;
            case Win32TestInput.Kind.Leave:
                _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0, Mods: Mods(), TimestampMs: Now(), PointerId: id));
                break;
            case Win32TestInput.Kind.Wheel:
            {
                int whole = FluentGpu.Scroll.Runtime.WheelClassifier.Carryover(ref _wheelAccumY, notch);
                if (whole == 0) break;
                float axisMul = SystemParams.WheelScrollPage ? PageScrollLinesEquivalent : SystemParams.WheelScrollLines / 3f;
                DeliverScroll(FluentGpu.Scroll.Runtime.WheelClassifier.DetentNotch(whole, 0, axisMul, 0, dip, id, Mods()), PointerKind.Mouse, Now());
                break;
            }
            default: return;
        }
        PaintRequested?.Invoke();   // input can arrive while the frame loop idles
    }

    // One coalesced WM_POINTERUPDATE: drain the OS-side history (highest-rate samples the pump missed) OLDEST→newest so
    // the ring re-coalesces to the latest per contact. One screen→client→DIP convert per sample (never double-converted).
    private void PointerUpdate(uint pointerId)
    {
        POINTER_INFO* hist = stackalloc POINTER_INFO[PointerHistoryMax];
        uint count = PointerHistoryMax;
        if (GetPointerInfoHistory(pointerId, &count, hist) && count > 0)
        {
            if (count > PointerHistoryMax) count = PointerHistoryMax;
            for (int i = (int)count - 1; i >= 0; i--)   // history is newest-first; emit oldest→newest
                EmitPointerMove(in hist[i]);
            return;
        }
        POINTER_INFO pi;
        if (GetPointerInfo(pointerId, &pi)) EmitPointerMove(in pi);
    }

    // POINTER_FLAG_FIRSTBUTTON / POINTER_FLAG_INCONTACT (winuser.h) — the "still down" bits EmitPointerMove checks
    // against the held primary contact. FIRSTBUTTON is the mouse's own left-button-down flag (mouse-in-pointer reports
    // every physical button as one of the FIRST..FIFTHBUTTON bits); INCONTACT is the generic "still touching/pressed"
    // bit every OTHER pointer type (pen, touch) carries instead — a pen's primary action has no button bit at all.
    private const uint POINTER_FLAG_INRANGE = 0x00000002, POINTER_FLAG_INCONTACT = 0x00000004, POINTER_FLAG_FIRSTBUTTON = 0x00000010;

    private void EmitPointerMove(in POINTER_INFO pi)
    {
        Decode(in pi, out PointerKind kind, out float pressure, out uint time, out long qpc);
        // A move for the held primary contact whose "still down" bit has already cleared means the physical release
        // happened without our WM_POINTERUP ever reaching PointerDownUp (dropped/coalesced in the OS's own history,
        // or a message-order race draining GetPointerInfoHistory) — cancel the stale hold BEFORE this move is
        // enqueued, so a latched OnDrag node never takes one more sample past the real release.
        if (_primaryDown && pi.pointerId == _primaryDownId)
        {
            bool stillDown = IsMouseButtonStream(kind, pi.pointerType)
                ? (pi.pointerFlags & POINTER_FLAG_FIRSTBUTTON) != 0
                : (pi.pointerFlags & POINTER_FLAG_INCONTACT) != 0;
            if (!stillDown) CancelPrimaryContact("move-without-button");
        }
        var dipPos = ScreenPtToDip(pi.ptPixelLocation);
        NoteHoverIn(pi.pointerId, kind);
        _queue.Enqueue(new InputEvent(InputKind.PointerMove, dipPos, 0, 0,
            Mods: Mods(), Pointer: kind, TimestampMs: time, PointerId: pi.pointerId, Pressure: pressure, QpcTicks: qpc));
    }

    // WM_POINTERDOWN/UP. Touch "down" is the primary action (button 0), pen too unless its barrel is held (button 1);
    // a PT_MOUSE contact reports which physical button transitioned via ButtonChangeType so right/middle clicks survive. Implicit contact→window capture means no
    // SetCapture refcount: the OS streams this contact's updates+up to us until it breaks contact.
    private void PointerDownUp(uint pointerId, bool down)
    {
        POINTER_INFO pi;
        if (!GetPointerInfo(pointerId, &pi)) return;
        Decode(in pi, out PointerKind kind, out float pressure, out uint time, out long qpc);
        bool mouseStream = IsMouseButtonStream(kind, pi.pointerType);
        int button = PointerButton(kind, pi.pointerType, pi.ButtonChangeType);
        if (kind == PointerKind.Pen) button = PenContactButton(down, button, ref _penBarrelContact);
        var dipPos = ScreenPtToDip(pi.ptPixelLocation);
        // The primary mouse/pen contact (input-capture hardening): the one contact every OS-visible loss path cancels
        // through CancelPrimaryContact. Touch (and a raw PT_TOUCHPAD finger) never qualifies; a touchpad CURSOR rides the
        // mouse stream (IsMouseButtonStream). A finger's implicit capture is the whole story.
        if ((mouseStream || kind == PointerKind.Pen) && button == 0)
        {
            if (down)
            {
                _primaryDownId = pointerId; _primaryDown = true;
                // A REAL Win32 capture layered on top of mouse-in-pointer's implicit per-contact one (input-capture
                // hardening, field comment above). MOUSE ONLY — button 0 covers Pen too, but SetCapture has no
                // pen-specific meaning here and pen's implicit capture already tracks reliably; widening this to
                // Pen/Touch would fire WM_CAPTURECHANGED on every stylus hover-to-contact transition for nothing.
                if (mouseStream) { SetCapture(_hwnd); _captureHeld = true; }
            }
            else if (pointerId == _primaryDownId)
            {
                _primaryDown = false;
                ReleaseHeldCapture();   // clears _captureHeld BEFORE the call — see ReleaseHeldCapture's own doc
            }
        }
        _queue.Enqueue(new InputEvent(down ? InputKind.PointerDown : InputKind.PointerUp, dipPos,
            button, 0, Mods: Mods(), Pointer: kind, TimestampMs: time, PointerId: pointerId, Pressure: pressure, QpcTicks: qpc));
    }

    /// <summary>Tear down the primary held contact — the ONE place every loss path funnels through (a stolen capture,
    /// <c>WM_CANCELMODE</c>, a <c>WM_POINTERLEAVE</c> that arrives while still held, a move packet whose button bit
    /// already cleared): clear the engine's "primary
    /// down" bookkeeping, release the real capture (see <see cref="ReleaseHeldCapture"/> for the ordering), and enqueue
    /// a <see cref="InputKind.PointerCancel"/> for it — the same shape <c>WM_POINTERCAPTURECHANGED</c> already emits,
    /// so a latched <c>OnDrag</c>/drag-reorder node tears down through its ordinary cancel path. A no-op if nothing is
    /// held (every loss path can call this unconditionally). ONE always-on line per cancel — never per move, the
    /// budgets.md "always-on plain counter" posture, not a per-frame flood.</summary>
    private void CancelPrimaryContact(string why)
    {
        if (!_primaryDown) return;
        uint id = _primaryDownId;
        PointerKind kind = PointerKindOf(id);
        _primaryDown = false;
        ReleaseHeldCapture();
        _queue.Enqueue(new InputEvent(InputKind.PointerCancel, default, 0, 0,
            Pointer: kind, TimestampMs: Now(), PointerId: id));
        Diag.Line($"[pointer] cancel id={id} why={why}");
    }

    /// <summary>Release the real Win32 capture taken on the primary mouse press (<see cref="PointerDownUp"/>).
    /// <c>_captureHeld</c> is cleared BEFORE calling <c>ReleaseCapture()</c>: that API sends <c>WM_CAPTURECHANGED</c>
    /// SYNCHRONOUSLY — before it returns — to this same window, and the <c>WM_CAPTURECHANGED</c> handler reads
    /// <c>_captureHeld</c> to decide whether the loss is OURS (already tearing down, ignore) or EXTERNAL (something
    /// else stole capture — cancel). Clearing it first makes our own release read as "already handled" instead of a
    /// second, redundant cancel racing the one already in flight.</summary>
    private void ReleaseHeldCapture()
    {
        if (!_captureHeld) return;
        _captureHeld = false;
        ReleaseCapture();
    }

    // ── windowed-popup pointer forwarding (Win32PopupWindow → owner) ─────────────────────────────────────────────────
    // A windowed (out-of-bounds) popup HWND owns its own message pump but no dispatcher; under mouse-in-pointer ITS input
    // also arrives as WM_POINTER* (the retired WM_MOUSE* never fires), so it forwards the pointer stream here. The owner
    // re-decodes from the shared OS pointer id and converts SCREEN px → OWNER DIP (ScreenPtToDip targets the owner hwnd),
    // so the single dispatcher hit-tests the popup subtree at its scene coordinates exactly like the in-window path.
    internal void ForwardPopupPointerUpdate(uint pointerId) => PointerUpdate(pointerId);
    internal void ForwardPopupPointerDownUp(uint pointerId, bool down) => PointerDownUp(pointerId, down);

    // WM_POINTERWHEEL/HWHEEL over the popup: HIWORD(wParam) = signed notch (×120), lParam = SCREEN px — same sign/DIP
    // semantics as the owner's own wheel path. Runs through the SAME classifier as the owner window's own wheel case
    // (scroll-v3-plan-2026-08-17.md §5.3, "the popup hole"): a precision-touchpad pan over a flyout now takes rule 1
    // into the touchpad engine-owned-fling contact stream (a hi-res mouse, rule 2, into fractional notches) instead of
    // being hard-coded to detented travel, which
    // used to send 3.6-6× the intended distance over a popup list. DM is never live over a popup HWND, so the
    // arbitration inside HandlePointerWheel is a no-op here in practice.
    internal void ForwardPopupPointerWheel(uint pointerId, long lp, short notch, bool horizontal)
        => HandlePointerWheel(pointerId, lp, notch, horizontal, fromPopup: true);

    // WM_POINTERCAPTURECHANGED over the popup: the contact's implicit capture broke — cancel just THAT PointerId's
    // interaction in the dispatcher (no click), the same per-id cancel the owner emits for its own capture loss.
    internal void ForwardPopupPointerCancel(uint pointerId) =>
        _queue.Enqueue(new InputEvent(InputKind.PointerCancel, default, 0, 0,
            Pointer: PointerKindOf(pointerId), TimestampMs: Now(), PointerId: pointerId));

    // WM_POINTERLEAVE over the popup: the hovering pointer left the popup HWND. Leaving onto the desktop sends the owner
    // nothing, so without the park the last in-popup hover (a menu item's plate, HoverWithin, a hover-opened cascade, the
    // dispatcher's last pointer position) stays latched until the mouse comes back to the main window. Leaving onto
    // ANOTHER window of this one (the owner, a sibling or nested popup) is a handover, not a leave (TryHandOverPointer).
    // The HELD primary contact is left alone. Its press took a real SetCapture on the OWNER (PointerDownUp), and that
    // capture move can itself deliver this leave to the popup mid-press, so cancelling or parking here would kill the
    // click (or feed a latched drag the offscreen sample). The owner's stream and loss paths own that contact now.
    internal void ForwardPopupPointerLeave(uint pointerId)
    {
        if (_primaryDown && pointerId == _primaryDownId) return;
        if (TryHandOverPointer(pointerId, out var probe)) { LogPointerLeave(pointerId, in probe, "handover", popup: true); return; }
        LogPointerLeave(pointerId, in probe, "park", popup: true);
        NoteHoverOut();
        _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0,
            Pointer: PointerKindOf(pointerId), TimestampMs: Now(), PointerId: pointerId));
    }

    /// <summary>
    /// A WM_POINTERLEAVE from one window of this host (the owner or one of its windowed popups) is a HANDOVER when the
    /// still-hovering pointer now stands over another window of the same host: crossing from a menu's popup HWND into
    /// its cascade's, from a cascade back to its parent, or between a popup and the owner. All of them feed ONE
    /// dispatcher that hit-tests one scene, so the pointer never left the app: the handover emits a move at its REAL
    /// position (the dispatcher's hover moves straight from the old window's content to the new one's) instead of the
    /// offscreen park that ends a real leave.
    ///
    /// <para><b>Why the park was wrong here.</b> Windows posts the old window's WM_POINTERLEAVE and the new window's
    /// first WM_POINTERUPDATE in either order. Parked first, every popup-to-popup crossing read as "the pointer left the
    /// menu" for a beat: the open row's exit armed its cascade's delay-close with an offscreen pointer, a hover-pending
    /// sub-menu row lost its open timer, and when the park came AFTER the new window's update and the pointer then rested,
    /// the dispatcher kept the offscreen point as the pointer, so the new row's hover, its open timer and every
    /// "is the pointer inside the menu chain" check read a pointer that was nowhere (the Claude usage widget's four
    /// windowed cascade levels: the deeper levels could not be reached or kept). A pointer that is not in range (a lifted
    /// touch contact), or is over a window that is not ours, still parks. Any depth of nested popups works: every popup
    /// HWND is owned by this host's window, and the owner chain is walked, not one level.</para>
    /// </summary>
    private bool TryHandOverPointer(uint pointerId, out LeaveProbe probe)
    {
        probe = ProbeLeave(pointerId, out POINTER_INFO pi);
        if (!probe.InRange || probe.Under != LeaveUnder.Own) return false;
        HWND root = probe.Root;
        // Onto the owner it is a handover over its CLIENT content and over a caption pixel (a drag band, or any inert pixel
        // of a drag-anywhere window): the non-client stream hovers a caption pixel at its real point too (NcHover), so
        // parking it would only undo that move when this leave lands after the NC stream's first update (the two arrive
        // in either order), dropping the hover of a pointer that rests just past a button. Its caption buttons, frame and
        // resize borders park as before: the NC stream hovers those at a button centre or not at all.
        if (root == _hwnd)
        {
            nint lp = (nint)(((pi.ptPixelLocation.y & 0xFFFF) << 16) | (pi.ptPixelLocation.x & 0xFFFF));
            nint ht = (nint)SendMessageW(_hwnd, WM_NCHITTEST, default, (LPARAM)lp);
            probe.Ht = ht;
            if (ht != HTCLIENT && ht != HTCAPTION) return false;
        }
        EmitPointerMove(in pi);
        PaintRequested?.Invoke();   // the handover can land while the frame loop idles
        return true;
    }

    // ── the pointer-presence watch: the leaves the OS never sends ─────────────────────────────────────────────────────
    // The pointer-in-window edge (InputDispatcher.PointerInWindow) is built from messages: a move inside, then the park a
    // WM_POINTERLEAVE / WM_NCMOUSELEAVE brings. Some leaves bring no message to anyone this window hears: a windowed popup
    // of ours (a menu hanging past the window edge) hidden or destroyed under the pointer leaves the dispatcher holding the
    // popup's last point, and a window shown over a resting pointer, or a window under it hidden or minimised, need not
    // re-route a pointer that does not move. Controls that hide on a window leave (the media chrome's YouTube rule) then
    // stayed up. Two checks close it, both ending in the same park a real leave makes: a popup that hides asks at once,
    // and while a surface watches (SetPointerPresenceWatch) a 100 ms timer asks while the pointer rests in the window.
    // The answer is the OS's: the window under the cursor (WindowFromPoint), ours (client, a drag band, a caption button) or
    // one of our popups, else out. A held button or the move loop defers to the release, as the dispatcher does.
    private bool _presenceWatch, _presenceTimer;
    private bool _hoverIn;              // the last mouse/pen move put a pointer in this window or a popup of ours; no park since
    private uint _hoverId;              // that pointer's id (the park carries it)
    private PointerKind _hoverKind;

    public void SetPointerPresenceWatch(bool on)
    {
        _presenceWatch = on;
        UpdatePresenceTimer();
    }

    /// <summary>A mouse/pen move went into this window's stream (client, a popup of ours), or the caption stream hovered a
    /// caption pixel (<paramref name="caption"/>: no real pointer id to remember).</summary>
    private void NoteHoverIn(uint pointerId, PointerKind kind, bool caption = false)
    {
        if (kind == PointerKind.Touch) return;
        if (!caption) { _hoverId = pointerId; _hoverKind = kind; }
        if (_hoverIn) return;
        _hoverIn = true;
        UpdatePresenceTimer();
    }

    private void NoteHoverOut()
    {
        if (!_hoverIn) return;
        _hoverIn = false;
        UpdatePresenceTimer();
    }

    private void UpdatePresenceTimer()
    {
        bool want = _presenceWatch && _hoverIn && _hwnd != HWND.NULL;
        if (want == _presenceTimer) return;
        _presenceTimer = want;
        if (want) SetTimer(_hwnd, PresenceTimerId, PresenceWatchMs, null);
        else KillTimer(_hwnd, PresenceTimerId);
    }

    /// <summary>A windowed popup of this window was hidden or destroyed: if the pointer was on it and is now over nothing of
    /// ours, that is a leave no window will ever report.</summary>
    internal void RevalidatePointerAfterPopup() => CheckPointerPresence("popup-closed");

    /// <summary>Ask the OS whether the pointer this window's stream last saw inside is still over this window or a popup of
    /// ours; when it is not, park it (both streams) exactly as a real leave does, with one always-on line.</summary>
    private void CheckPointerPresence(string why)
    {
        if (!_hoverIn) return;
        if (_primaryDown || _inMoveSizeLoop || _ncPress != TitleBarHit.Client) return;   // a held button: its release decides
        POINT pt;
        if (!GetCursorPos(&pt)) return;
        if (CursorOverOwn(pt, out string under)) return;
        _hoverIn = false;
        UpdatePresenceTimer();
        Diag.Line(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[pointer] leave id={_hoverId} kind={_hoverKind} screen={pt.x},{pt.y} under={under} -> {why}"));
        if (_ncInside) { _ncInside = false; _ncHover = TitleBarHit.Client; }
        _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0,
            Pointer: _hoverKind, TimestampMs: Now(), PointerId: _hoverId));
        _queue.Enqueue(new InputEvent(InputKind.PointerMove, OffscreenDip, 0, 0,
            TimestampMs: Now(), PointerId: NcSyntheticPointerId));
        PaintRequested?.Invoke();   // the loop may be idle: the park must be dispatched now
    }

    /// <summary>Is screen point <paramref name="pt"/> over this window's content (client, a caption band, a caption
    /// button; its resize frame is outside, as for a WM_POINTERLEAVE) or over one of its windowed popups? Another
    /// top-level window of the app (a pop-out or the mini player, owned or not) is not this window.</summary>
    private bool CursorOverOwn(POINT pt, out string under)
    {
        HWND hit = WindowFromPoint(pt);
        if (hit == HWND.NULL) { under = "none"; return false; }
        HWND root = GetAncestor(hit, 2 /* GA_ROOT */);
        if (root == _hwnd)
        {
            nint lp = (nint)(((pt.y & 0xFFFF) << 16) | (pt.x & 0xFFFF));
            nint ht = (nint)SendMessageW(_hwnd, WM_NCHITTEST, default, (LPARAM)lp);
            under = "self ht=" + ht.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return ht is HTCLIENT or HTCAPTION or HTMINBUTTON or HTMAXBUTTON or HTCLOSE;
        }
        if (IsOwnWindow(root) && Win32PopupWindow.IsPopupWindow(root)) { under = "popup"; return true; }
        under = IsOwnWindow(root) ? "own" : "foreign";
        return false;
    }

    private enum LeaveUnder : byte { None, Own, Foreign }

    /// <summary>Where a leaving pointer stands (the leave log line and the handover decision): in range or not, its screen
    /// pixel, the top-level window under it (ours, foreign, none) and, for the owner, its WM_NCHITTEST result.</summary>
    private struct LeaveProbe
    {
        public bool InRange;
        public int X, Y;
        public LeaveUnder Under;
        public HWND Root;
        public nint Ht;   // -1: not asked (only the owner's own pixels are hit-tested)
    }

    private LeaveProbe ProbeLeave(uint pointerId, out POINTER_INFO pi)
    {
        var probe = new LeaveProbe { Ht = -1 };
        POINTER_INFO info;
        if (!GetPointerInfo(pointerId, &info)) { pi = default; return probe; }
        pi = info;
        probe.X = info.ptPixelLocation.x; probe.Y = info.ptPixelLocation.y;
        if ((info.pointerFlags & POINTER_FLAG_INRANGE) == 0) return probe;
        probe.InRange = true;
        HWND under = WindowFromPoint(info.ptPixelLocation);
        if (under == HWND.NULL) return probe;
        probe.Root = GetAncestor(under, 2 /* GA_ROOT */);
        probe.Under = IsOwnWindow(probe.Root) ? LeaveUnder.Own : LeaveUnder.Foreign;
        return probe;
    }

    /// <summary>Always-on, one line per WM_POINTERLEAVE (an edge, never per frame): what the leaving pointer stands on and
    /// what the platform made of it (park = the dispatcher's off-screen leave, handover = moved onto another window of
    /// ours, cancel = a held contact torn down, then parked).</summary>
    private void LogPointerLeave(uint pointerId, in LeaveProbe probe, string outcome, bool popup = false)
    {
        string under = probe.Under switch { LeaveUnder.Own => "own", LeaveUnder.Foreign => "foreign", _ => "none" };
        string ht = probe.Ht == -1 ? "-" : probe.Ht.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Diag.Line(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[pointer] leave id={pointerId} kind={PointerKindOf(pointerId)}{(popup ? " from=popup" : "")} screen={probe.X},{probe.Y} under={under}{(probe.InRange ? "" : " range=out")} ht={ht} -> {outcome}"));
    }

    /// <summary>Is top-level <paramref name="hwnd"/> this host's window or a popup owned by it (directly or through other popups)?</summary>
    private bool IsOwnWindow(HWND hwnd)
    {
        for (HWND w = hwnd; w != HWND.NULL; w = GetWindow(w, GW_OWNER))
            if (w == _hwnd) return true;
        return false;
    }

    // WM_SETCURSOR over the popup's client: re-assert the engine-chosen cursor (I-beam/hand/resize) exactly like the
    // owner's own WM_SETCURSOR arm. The popup is WS_POPUP, not a child, so DefWindowProc never consults the owner and would
    // answer every move with the popup class arrow, and PublishCursor only re-sends on a change, so nothing restores it.
    internal void ForwardPopupSetCursor() => ApplyCursor();

    // Classify a contact + read its normalized pressure and timestamp. PT_TOUCH/PT_PEN pressure is 0..1024 (0 = the
    // digitizer reports none → keep 1 like a mouse); dwTime may be 0 (injected/synthetic) → fall back to the message clock.
    private void Decode(in POINTER_INFO pi, out PointerKind kind, out float pressure, out uint time, out long qpc)
    {
        time = pi.dwTime != 0 ? pi.dwTime : Now();
        qpc = unchecked((long)pi.PerformanceCount);   // QPC domain == Stopwatch domain (SystemParams.QpcFrequency)
        // Stamp provenance for the diagnostics latency row: this is the OS device stamp, the best grade available, but
        // only genuinely calibrated when the digitizer itself reports scan timestamps — which is why the bundle's error
        // budget still carries the unmeasured 0-8ms device-to-host leg at a 125 Hz report rate.
        if (IsTouchpadDevice(in pi))
        {
            kind = PointerKind.Touchpad;
            pressure = 1f;
            return;
        }
        switch (pi.pointerType)
        {
            case PT_TOUCH:
            {
                kind = PointerKind.Touch;
                POINTER_TOUCH_INFO ti;
                pressure = GetPointerTouchInfo(pi.pointerId, &ti) && ti.pressure != 0 ? ti.pressure / 1024f : 1f;
                return;
            }
            case PT_PEN:
            {
                kind = PointerKind.Pen;
                POINTER_PEN_INFO pp;
                pressure = GetPointerPenInfo(pi.pointerId, &pp) && pp.pressure != 0 ? pp.pressure / 1024f : 1f;
                return;
            }
            case PT_TOUCHPAD:
                kind = PointerKind.Touchpad;
                pressure = 1f;
                return;
            default:
                kind = PointerKind.Mouse;
                pressure = 1f;
                return;
        }
    }

    // Strong wheel-source evidence used only for live-DM ownership transfer. Unknown never means mouse: promoted
    // precision-touchpad wheels can report PT_MOUSE, so a source device that GetPointerDevice cannot resolve stays on
    // the conservative hold/confirm path.
    private DmWheelSourceEvidence WheelSourceEvidenceOf(uint pointerId)
    {
        POINTER_INFO pi;
        if (!GetPointerInfo(pointerId, &pi)) return DmWheelSourceEvidence.Unknown;
        if (pi.pointerType == PT_TOUCHPAD) return DmWheelSourceEvidence.Touchpad;
        if (pi.pointerType != PT_MOUSE || pi.sourceDevice == 0) return DmWheelSourceEvidence.Unknown;
        POINTER_DEVICE_INFO device;
        if (!GetPointerDevice(pi.sourceDevice, &device)) return DmWheelSourceEvidence.Unknown;
        return device.pointerDeviceType == POINTER_DEVICE_TYPE_TOUCH_PAD
            ? DmWheelSourceEvidence.Touchpad
            : DmWheelSourceEvidence.PhysicalMouse;
    }

    // Device-class tag used by wheel/leave/capture. Some precision-touchpad stacks expose the message-level pointer type
    // as PT_MOUSE; sourceDevice -> POINTER_DEVICE_INFO is the physical-device authority in that case.
    private PointerKind PointerKindOf(uint pointerId)
    {
        POINTER_INFO pi;
        if (GetPointerInfo(pointerId, &pi))
        {
            if (IsTouchpadDevice(in pi)) return PointerKind.Touchpad;
            return pi.pointerType switch
            {
                PT_TOUCH => PointerKind.Touch,
                PT_PEN => PointerKind.Pen,
                _ => PointerKind.Mouse,
            };
        }
        uint type;
        if (!GetPointerType(pointerId, &type)) return PointerKind.Mouse;
        return type switch
        {
            PT_TOUCH => PointerKind.Touch,
            PT_PEN => PointerKind.Pen,
            PT_TOUCHPAD => PointerKind.Touchpad,
            _ => PointerKind.Mouse,
        };
    }

    private bool IsTouchpadDevice(in POINTER_INFO pi)
    {
        if (pi.pointerType == PT_TOUCHPAD) return true;
        if (pi.sourceDevice == 0) return false;
        if (_touchpadDeviceCache.TryGetValue(pi.sourceDevice, out bool cached)) return cached;
        POINTER_DEVICE_INFO device;
        bool touchpad = GetPointerDevice(pi.sourceDevice, &device) &&
                        device.pointerDeviceType == POINTER_DEVICE_TYPE_TOUCH_PAD;
        _touchpadDeviceCache[pi.sourceDevice] = touchpad;
        return touchpad;
    }

    // The mouse-in-pointer BUTTON stream: a real mouse, or a precision-touchpad CURSOR that Decode tags Touchpad from its
    // sourceDevice while the message itself is PT_MOUSE. Its two-finger tap / click zones report the physical button in
    // ButtonChangeType exactly like a mouse, and it wants the same primary-contact capture hardening. Keyed on the
    // message type, not the device class, so a raw PT_TOUCHPAD finger contact (DirectManipulation's) is unaffected.
    internal static bool IsMouseButtonStream(PointerKind kind, uint pointerType) =>
        kind == PointerKind.Mouse || pointerType == PT_MOUSE;

    // A pen's barrel button held in contact is Windows' pen right-click (POINTER_FLAG_SECONDBUTTON): map it onto the
    // engine's button 1 so it opens the context menu instead of activating. Any other pen change (FIRSTBUTTON, the
    // eraser) and every touch contact stay the primary action.
    internal static int PointerButton(PointerKind kind, uint pointerType, uint buttonChangeType) =>
        IsMouseButtonStream(kind, pointerType) ? ButtonForChange(buttonChangeType)
        : kind == PointerKind.Pen && (buttonChangeType is POINTER_CHANGE_SECONDBUTTON_DOWN or POINTER_CHANGE_SECONDBUTTON_UP) ? 1
        : 0;

    // A pen is ONE contact with one action, decided at the DOWN edge. Pressing or letting go of the barrel mid-stroke
    // flips FIRST/SECONDBUTTON under the held contact, so the up's own ButtonChangeType can name the other button: the
    // release reuses the press's decision so a plain tap never strands its primary press and a barrel tap never turns
    // back into a left click.
    internal static int PenContactButton(bool down, int reported, ref bool barrelContact)
    {
        if (down) { barrelContact = reported == 1; return reported; }
        int button = barrelContact ? 1 : 0;
        barrelContact = false;
        return button;
    }

    internal static int ButtonForChange(uint change) => change switch
    {
        POINTER_CHANGE_SECONDBUTTON_DOWN or POINTER_CHANGE_SECONDBUTTON_UP => 1,
        POINTER_CHANGE_THIRDBUTTON_DOWN or POINTER_CHANGE_THIRDBUTTON_UP => 2,
        // The side buttons (XButton1/2) must NOT fall through to 0 — that made a mouse "back" press arrive as a LEFT
        // click and activate whatever sat under the cursor. The engine ignores buttons > 2 (InputDispatcher's
        // `if (e.Button != 0) break;`), so distinct ids make them inert here; navigation rides WM_APPCOMMAND instead,
        // which is the message Windows defines for those buttons and the one browsers use.
        POINTER_CHANGE_FOURTHBUTTON_DOWN or POINTER_CHANGE_FOURTHBUTTON_UP => 3,
        POINTER_CHANGE_FIFTHBUTTON_DOWN or POINTER_CHANGE_FIFTHBUTTON_UP => 4,
        _ => 0,   // FIRSTBUTTON (left) or no/other change
    };

    internal static KeyModifiers Mods()
    {
        KeyModifiers m = KeyModifiers.None;
        if ((GetKeyState(VK_SHIFT) & 0x8000) != 0) m |= KeyModifiers.Shift;
        if ((GetKeyState(VK_CONTROL) & 0x8000) != 0) m |= KeyModifiers.Ctrl;
        if ((GetKeyState(VK_MENU) & 0x8000) != 0) m |= KeyModifiers.Alt;
        if ((GetKeyState(VK_LWIN) & 0x8000) != 0 || (GetKeyState(VK_RWIN) & 0x8000) != 0) m |= KeyModifiers.Win;
        return m;
    }

    internal static uint Now() => unchecked((uint)GetMessageTime());

    // POINTER_INFO.ptPixelLocation and the WM_POINTER* lParam are both SCREEN px (DPI-aware window) — map to client, then
    // DIP, ONCE, so it matches the DIP scene bounds (the same screen→client→DIP path the wheel uses).
    private Point2 ScreenPtToDip(POINT screen)
    {
        ScreenToClient(_hwnd, &screen);
        float s = _scale <= 0f ? 1f : _scale;
        return new Point2(screen.x / s, screen.y / s);
    }

    // WM_POINTERWHEEL/HWHEEL lParam carries SCREEN coords — map to client, then DIP.
    private Point2 WheelPt(long lp)
    {
        POINT pt = new() { x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF) };
        ScreenToClient(_hwnd, &pt);
        float s = _scale <= 0f ? 1f : _scale;
        return new Point2(pt.x / s, pt.y / s);
    }

    // Upper bound on OS-coalesced samples drained per WM_POINTERUPDATE: a stackalloc slab (no heap), generous for a
    // 60-240 Hz frame against a >1 kHz digitizer; any excess is harmlessly clamped (the ring re-coalesces to the latest).
    private const int PointerHistoryMax = 64;
}
