# FluentGpu — Subsystem Design: PAL + RHI + Windowing / Present

> **Owning subsystem:** the platform-abstraction layer (`FluentGpu.Pal` + `FluentGpu.Windows` Pal/), the
> render-hardware interface (`FluentGpu.Rhi` + `FluentGpu.Windows` D3D12/), and the windowing/present plumbing
> (Win32 window, DXGI flip-model swapchain, the multi-visual DirectComposition present-tree).
> This is the **swap line**: everything above it sees only POD descriptors, generational handles,
> spans, and an opaque `NativeHandle`; everything below it is OS/GPU-specific and lives in leaf
> assemblies referenced **only** by `Hosting`.
>
> **This doc is authoritative for** the PAL/RHI interface vocabulary, the Win32 reference impl, the
> D3D12 backend (device/queue/fence/heaps/D3D12MA, `SubmitDrawList`, `CopyBufferToTexture` + the
> texture-staging ring + the per-bucket texture pool), the DXGI+DComp present-tree, device-lost
> handling on the render thread, and the NEW PAL seams (`ISystemColors`, `IBackdropSource`,
> `IVideoPresenter`, `IVirtualMemory`, `IImageCodec`, the L10 cursor seam
> `IPlatformWindow.SetCursor`/`RegisterCustomCursor`, and `IPlatformLocale`). It **references, does not duplicate**, the
> shared contracts: threading (`hardened-v1-plan.md` §2/§4.1), COM (`dotnet10-csharp14-zero-alloc.md`
> §4 + `hardened-v1-plan.md` §4.2), memory/handles (`foundations.md`), scene/drawlist
> (`architecture-spec.md` §4.4/§4.5/§5.4), and the cross-subsystem frame loop (`architecture-spec.md`
> §4.8). Where this doc and a cross-cutting doc disagree, the cross-cutting doc wins and this doc is
> wrong; none are known to disagree (see CONTRADICTIONS at the end of the manifest).

---

## 0. Position in the stack & thread ownership (the single most important rule)

Per `hardened-v1-plan.md` §2.1: **the RENDER thread is the SOLE owner of every `ComPtr`, the
`RhiHandleTable`, the PSO cache, the upload/texture-staging rings, the GPU fence, the deferred-delete
ring, and the swapchain/DComp visuals.** The UI thread *touches zero COM, ever* — it cannot acquire a
backbuffer, map a buffer, or call `Present`. This is confinement-as-safety: refcount races are not
audited, they are structurally impossible because exactly one thread can `AddRef`/`Release`/`Dispose`.

Consequence for this subsystem:
- The **Win32 window + message pump runs on the UI thread** (`FluentGpu.Windows` Pal/). `WndProc` and DPI live
  on the UI thread because they are coupled to input and to the OS modal loops (`WM_ENTERSIZEMOVE`).
- The **D3D12 device, swapchain, DComp tree, and `Present` run on the RENDER thread** (`FluentGpu.Windows` D3D12/).
- The seam between them is the immutable `SceneFrame` snapshot (UI→render publish) and a small set of
  cross-thread single-aligned-word channels (device-lost reason, present-ack seq, resize request).
- `IVirtualMemory`, `IImageCodec`, `ISystemColors`, `IBackdropSource`, and `IVideoPresenter` placement
  vary by seam and are each pinned to a thread below (§9). `IImageCodec` runs on **worker threads**.

**Build-order note (`hardened-v1-plan.md` §6):** v1 ships single-thread-correct FIRST — the UI thread
both produces and consumes the snapshot (`QUARANTINE=0`), so "render thread owns ComPtr" is satisfied
trivially by there being one thread. The interfaces and ownership boundaries below are authored so the
render-thread split (build-order step 4) is a thread move, not a redesign.

```
        UI THREAD (FluentGpu.Windows/Pal/)             RENDER THREAD (FluentGpu.Windows/D3D12/)
 ┌───────────────────────────────┐            ┌──────────────────────────────────────────┐
 │ HWND · WndProc · PerMonitorV2  │  publish   │ ID3D12Device · DIRECT queue · ID3D12Fence │
 │ MsgWaitForMultipleObjectsEx    │  SceneFrame│ RTV/DSV/CBV-SRV-UAV heaps · D3D12MA       │
 │ InputEventRing (POD, drained)  │ ─────────► │ SubmitDrawList · UploadRing · StagingRing │
 │ ISystemColors / IBackdropSource│            │ per-bucket TexturePool · PSO cache        │
 │ (read OS state, no COM device) │ ◄───────── │ IDXGISwapChain3 · IDCompositionDevice     │
 └───────────────────────────────┘ present-ack │ IVideoPresenter (DComp child visuals)     │
                                    devlost-word└──────────────────────────────────────────┘
                                                          │  results-by-handle
                                                          ▼
                                                 WORKER POOL: IImageCodec (WIC) decode
```

Assemblies (per `architecture-spec.md` §3, `app-requirements-waveemusic.md` §5): interfaces in
`FluentGpu.Pal` and `FluentGpu.Rhi` (dep: `Foundation` only). Reference impls `FluentGpu.Windows` (Pal/ folder)
and `FluentGpu.Windows` (D3D12/ folder) are **leaves** (dep: their iface + `Foundation` + `FluentGpu.Windows` Interop/), referenced
**only by `Hosting`**. The WIC codec is a separate leaf `FluentGpu.Windows` (Wic/ folder) behind portable `IImageCodec`
(owned by `FluentGpu.Media` iface). `IVirtualMemory` is consumed by `Foundation`'s `ChunkedArena`.

---

## 1. PAL — platform / OS seam (`FluentGpu.Pal`, impl `FluentGpu.Windows` Pal/)

### 1.1 Core window / app / loop (folds `architecture-spec.md` §4.7; POD-only across the seam)

The one `object`-typed seam field is dead: present targets cross as the 8-byte POD `NativeHandle`.
Input crosses as a host-owned POD ring (`InputEventRing`), **never C# events** — the window
move-coalesces the >1 kHz `WM_INPUT`/`WM_POINTERUPDATE` flood and the host drains a
`ReadOnlySpan<InputEvent>` once per frame in phase 2. Zero delegate/closure allocation.

```csharp
namespace FluentGpu.Pal;

public enum NativeHandleKind : byte { None = 0, Hwnd = 1, NsView = 2, Headless = 3 }
public readonly struct NativeHandle              // 16B POD; the ONLY present-target representation
{ public readonly nint Value; public readonly NativeHandleKind Kind; }

public interface IPlatformApp : IDisposable
{
    IPlatformWindow CreateWindow(in WindowDesc d);
    IPlatformAppLoop CreateAppLoop();
    IClipboard Clipboard { get; }
    ISystemColors SystemColors { get; }          // NEW seam (§8.1) — process-lifetime singleton
    IBackdropSource Backdrop { get; }            // NEW seam (§8.2)
    Scale GetScaleForPoint(PointPx p);           // DPI for a virtual-desktop point (pre-window)
    void PostToUiThread(nint token);             // marshal a single aligned token (no closure)
}

public interface IPlatformWindow : IDisposable
{
    NativeHandle Handle { get; }                 // HWND on Win; NSView* on mac. Opaque to engine.
    Size2 ClientSizePx { get; }
    Scale Scale { get; }                         // EFFECTIVE scale = OS DPI (dpi/96) × app zoom (§1.2 DPI / app zoom)
    float Zoom => 1f;                            // the app-zoom factor folded into Scale (ZoomLadder steps; default none)
    void SetZoom(float zoom) { }                 // ZoomLadder.Clamp → re-derive Scale → request paint (host relayouts)
    bool IsOccluded { get; }
    bool IsMinimized { get; }                     // window-visibility source for the component activation lifecycle:
                                                  //   AppHost derives the Activation.IsActive ambient from the minimized
                                                  //   state (reconciler-hooks.md §0bis). As-built the Win/headless PAL
                                                  //   exposes WindowState State; IsMinimized == State==Minimized.
                                                  //   Occlusion is deliberately NOT an activation input (not portable).
    int  PumpInto(ref InputEventRing ring);      // drain WM_*/NSEvent → InputEvent/WindowEvent POD
    void SetTitle(string t);                     // the OS's title (taskbar, Alt+Tab); a string, not an interned id: a song's
                                                 //   title changes with the song
    void Show(); void Activate(); void RequestClose();
    void RequestFrame();                         // coalesced "produce a frame" (sets a dirty flag)
    void SetCursor(CursorId id);                 // L10 — apply the resolved cursor (Win32: SetCursor/LoadCursor,
                                                 //   re-asserted on WM_SETCURSOR). CursorId is the
                                                 //   InteractionInfo.CursorId column (scene-memory.md); not redefined here.
    void RegisterCustomCursor(CursorId id, ReadOnlySpan<byte> rgbaPremul,   // app cursor → CursorId range
                              Size2 sizePx, Point2 hotspot);
}
// L10 cursor seam: `Pal.Cocoa` mirrors `SetCursor`/`RegisterCustomCursor` via `NSCursor` (set()/addCursorRect).
// Consumed by input-a11y.md §17 (the CursorResolver walks the L2 hit route and calls SetCursor only on change).

public interface IPlatformAppLoop
{
    void RunBlocking(FrameCallback onFrame);     // one stable callback; no per-frame closure
    bool PumpOnce(out bool quit);
    void RequestFrame();
    void Post<TState>(TState s, Action<TState> cb);   // struct-state marshal to UI thread, no box
}

public delegate void FrameCallback(in FrameTime t);
public interface IClipboard { bool TryGetText(out string text); void SetText(ReadOnlySpan<char> t); }
public interface IImeSession { void SetCompositionRect(in RectPx caret); void Enable(bool on); }
```

`WindowEvent` (POD, in the same ring as `InputEvent`) carries `Resized`, `DpiChanged`, `Activated`,
`Occluded`, `ThemeChanged` (from `WM_SETTINGCHANGE("ImmersiveColorSet")` — drives `ISystemColors.Epoch`),
`CloseRequested`, and `DeviceLost` (mirrored from the render-thread word — see §6). The host reads these
in phase 1 (pump) and phase 2 (dispatch).

`IPlatformApp` also exposes `event Action<string>? ActivationRedirected` — the **inbound twin of `OpenUri`**
(the outbound launch seam). It fires when a *second* launch of a single-instance app is redirected to this
already-running instance, carrying that launch's activation payload (a deep-link URI like `wavee://callback?…`,
or the empty string for a focus-only relaunch). Unlike `WindowEvent`, the payload is a managed string, so it
rides this side channel rather than the POD ring. The contract is **UI-thread delivery**: the Win32 backend
raises it synchronously from a `WM_COPYDATA` case in its `WndProc` (the OS dispatches a sent message on the
window's own thread), so subscribers may touch non-thread-safe host state (`AppHost.WakeFrame`) directly — no
marshal hop. A cross-thread producer (a future toast-COM activator firing on an agile-COM thread) MUST
`PostMessage` to the window first. It is a default-interface-method event whose default never fires, so the
headless PAL stays test-neutral and only the Win32 backend opts in. The producer lives outside the PAL in
`FluentGpu.WindowsApi.Activation` (`SingleInstanceGate` sends the `WM_COPYDATA`; `ProtocolRegistrar` writes the
`HKCU` scheme keys); `AppHost` subscribes next to the `OpenUri` wiring, stashes the payload, wakes a frame, and
re-raises its own `AppHost.ActivationRedirected` to app code at the top of `Paint` (see input-a11y / hosting).

`IPlatformApp` also exposes `event Action<int>? ThumbButtonClicked` — inbound clicks from the Windows 7+
thumbnail toolbar (`ITaskbarList3.ThumbBarAddButtons`, produced outside the PAL by
`FluentGpu.WindowsApi.Shell.TaskbarManager`). The payload is a plain `int` (the button's application-defined
id) so the engine stays TerraFX-free. The Win32 backend raises it synchronously from `WM_COMMAND` when
`HIWORD(wParam) == THBN_CLICKED (0x1800)`, carrying `LOWORD(wParam)`. The `WndProc` branch early-outs on any
other `WM_COMMAND` (menus/accelerators) with no allocation. Same **UI-thread + stash/drain** discipline as
`ActivationRedirected`: `AppHost` stashes the id, wakes a frame, and re-raises `AppHost.ThumbButtonClicked` at
the top of `Paint`; `FluentApp.ThumbButtonClicked` relays it to app code. Default-interface-method; headless
never fires.

`IPlatformApp` also exposes `event Action<int>? AppNavigationCommand` — a browser-style navigation command from
the OS: a mouse's side buttons (XButton1/2) or a keyboard Back/Forward key. Payload is `0 = Back`, `1 = Forward`
(a plain `int`, so the seam stays TerraFX-free). It is deliberately **not** a pointer button: the OS delivers
these as a command (`WM_APPCOMMAND`), not as a click at a position, and an app acts on them globally rather than
against whatever sits under the cursor. The Win32 backend reads `GET_APPCOMMAND_LPARAM(lParam)`, claims only
`APPCOMMAND_BROWSER_BACKWARD/FORWARD`, and reports handled (`1`) only when a subscriber exists — every other
command (media keys, volume) falls through to `DefWindowProc` so the shell still handles it. Relatedly, the Win32
pointer path maps `POINTER_CHANGE_FOURTH/FIFTHBUTTON_*` to button ids `3`/`4` instead of letting them fall
through to `0`; the engine ignores buttons `> 2`, so a side button can no longer synthesize a phantom LEFT click
over whatever the cursor happens to be on. Same **UI-thread + stash/drain** discipline as `ThumbButtonClicked`,
and the stash keeps only the LAST command of the frame (a mashed side button must not walk the whole history
stack in one frame). Default-interface-method; headless never fires, and macOS is expected to leave it silent
(no equivalent OS command).

`IPlatformApp` also exposes `event Action? TaskbarButtonCreated` — explorer's registered
`"TaskbarButtonCreated"` window message, broadcast when the window's taskbar button exists and again if
explorer restarts. `ThumbBarAddButtons` is only legal after the button exists; a shell restart discards any
previously added toolbar. The Win32 PAL registers the message once (`RegisterWindowMessageW`), allows it
through UIPI (`ChangeWindowMessageFilterEx` / `MSGFLT_ALLOW`), and forwards it with the same stash/drain as
`SystemColorsChanged`. **Known limitation:** the PAL does not itself re-add thumbnail buttons — callers must
re-invoke `TaskbarManager.SetThumbButtons` (after `NotifyTaskbarButtonCreated` to reset the add-once latch)
on this event. Calling `SetThumbButtons` after window show is the common-case first add; explorer-restart
without a subscriber leaves the toolbar empty until the next explicit set. Default-interface-method; headless
never fires.

### 1.1.1 Independent render display clock (as-built)

`IPlatformWindow.CreateRenderDisplayClock()` is an optional UI-thread factory (default `null`) returning one
render-consumer subscription. Its `IRenderDisplayClock` contract is `WaitHandle Tick`, `bool IsAvailable`,
`SetActive(bool)`, and `IDisposable`. The renderer owns arming and waiting; the host disposes only after the
render thread joins. No UI pacing wait may consume this subscription's tick or disarm it.

Win32 shares the existing `Win32CompositorClock` waiter and publishes to separate auto-reset events. The waiter
stays active while either UI or render asks, and parks when neither asks. A short signal/dispose lock prevents
handle recycling under a publisher; no frame, compositor wait, or managed callback runs while that lock is held.
Capability failure wakes the render subscription once so it can select its bounded software-paced fallback;
display reprobe also resumes an active render subscription. This creates no additional timer or waiter thread.
The production-pacing policy remains owned by [threading-render-seam.md §11.1](./threading-render-seam.md).

### 1.2 Win32 reference impl (`FluentGpu.Windows` Pal/) — UI thread

- **Window class:** `RegisterClassExW` once. Own redraw via DXGI/DComp, so `CS_HREDRAW|CS_VREDRAW`
  are **off** (no `WM_PAINT` storm on resize). `CreateWindowExW`.
- **Overlay shape (desktop widgets):** `WindowDesc.Topmost` (`WS_EX_TOPMOST`, live via `IPlatformWindow.SetTopmost`),
  `ToolWindow` (`WS_EX_TOOLWINDOW`: no taskbar button / Alt+Tab; a custom-frame tool window also drops `WS_SYSMENU`,
  or DWM draws its small close button over the reclaimed caption; the host asks DWM for `DWMWCP_ROUND` so it keeps
  the Win11 corners), `Resizable` (false: the thick frame stays for metrics/shadow/corners, `WM_NCHITTEST` maps
  the sizing edges to `HTBORDER`, no maximize box) and `Maximizable` (false: no maximize box alone, so neither a double-click
  on a caption region nor the system menu maximizes; the edges still size. `DetachedWindowRequest.Maximizable` passes it on:
  a window that is dragged by its whole surface is one caption). `FluentApp` surfaces them as `AppOptions.{Topmost,ToolWindow,
  Resizable,Acrylic}` plus `SetTopmost` / `SetWindowMaterialAcrylic` / `WindowBoundsPx` / `MoveWindowPx` /
  `ResizeWindow` (client DIP at the raw DPI scale). `Acrylic` = `DWMSBT_TRANSIENTWINDOW` on the same composited sheet
  as Mica.
- **DPI / app zoom:** `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` programmatically (manifest-free, AOT-
  friendly). **`Scale` is the current EFFECTIVE scale = the OS per-monitor DPI scale (dpi/96) × the browser-style
  app zoom.** `WindowDesc.Zoom` (trailing positional, default 1f) seeds the zoom; `IPlatformWindow.Zoom` /
  `SetZoom(float)` (default interface members — a zoom-less backend reports 1f / no-ops) change it live, sanitized
  via `ZoomLadder.Clamp` (the discrete step ladder and its cache rationale live on `FluentGpu.Foundation.ZoomLadder`).
  `WM_DPICHANGED` updates the raw DPI factor and RE-DERIVES the product (raw × zoom — zoom survives a monitor hop)
  and emits a `DpiChanged` `WindowEvent`; `SetZoom` re-derives it and requests a paint, and the host's per-frame
  `EnsureSize` treats ANY `Scale` change — DPI hop or zoom step — as a full-relayout event (the one existing
  scale route). A zoom step never changes the physical window size (browser behavior: the DIP viewport shrinks or
  grows instead; the min-track size stays physical). PerMonitorV2 snaps a straddling window to a single value, so
  `Scale` is one scalar (kept a `struct` so a future `DpiX/DpiY` extension is non-breaking). **DIP→px happens
  once** at the pump boundary using the window's current effective scale.

  **Raw vs effective — which factor a Win32 site uses.** OS-drawn/OS-measured chrome is sized by the monitor's
  DPI and must ignore zoom; anything expressed in engine DIPs converts with the effective product:

  | Raw DPI only (OS chrome) | Effective scale (engine-DIP-facing) |
  |---|---|
  | client↔outer frame conversion (`ClientToWindowPx`) | custom-frame titlebar hit-test regions (`TitleBarRegion` → `WM_NCHITTEST`) |
  | `WM_GETMINMAXINFO` min-track size (`MinClientSizeDip` × raw DPI) | DirectManipulation contact/delta → DIP conversion |
  | `WM_NCCALCSIZE` / frame metrics (`AdjustForFrame`) | `ScreenPtToDip` (popup placement / work-area queries) |
  | initial window sizing (`WindowDesc.SizePx` is physical) | OLE drop-target + input-pane (SIP) DIP conversion — both take the effective-scale provider instead of reading `GetDpiForWindow` raw |
- **WndProc:** a single `static [UnmanagedCallersOnly(CallConvs=[typeof(CallConvStdcall)])]` thunk in
  `WNDCLASSEXW.lpfnWndProc`. Per-window dispatch via a **`GCHandle` (Normal, lifetime = window) stored
  in `GWLP_USERDATA`** — set in `WM_NCCREATE` from the `CREATESTRUCT.lpCreateParams`, freed
  deterministically in `WM_NCDESTROY` (no `Weak`/null-target race). The thunk recovers the managed
  `Win32Window` via `GCHandle.FromIntPtr` and writes POD into the ring. No managed allocation per message.
- **Pump:** `MsgWaitForMultipleObjectsEx(handles:[latencyWaitable], QS_ALLINPUT, MWMO_INPUTAVAILABLE)`
  in single-thread v1 (wakes on the present latency waitable **or** an incoming message — keeps the
  pump responsive). On the render-thread split the UI thread waits only on input + the snapshot-consume
  signal; the latency waitable migrates to the render thread's present loop.
- **Modal loops:** during `WM_ENTERSIZEMOVE` the OS owns the pump; we render via an 8 ms `WM_TIMER` tick
  (and, for non-composited edge-resize, throttled `WM_SIZE` paints at ≤30 Hz). **`Composited` windows defer
  GPU resize + relayout until `WM_EXITSIZEMOVE`** — DComp keeps the last-presented buffer pinned at the visual
  top-left while the HWND grows (Mica void) or clips on shrink; **`SizedInModalLoop`** distinguishes pure
  titlebar **move** (ambient playback/seek ticks may still paint at ≤30 Hz) from edge **resize** (ambient-only
  ticks bail). Non-composited windows apply each throttled keep-alive tick live. Keep-alive paints skip redundant
  frames when only ambient animation is awake during edge resize, but still run when essential work is pending
  (layout, warming virtual lists, decode, drag dwell). `WM_EXITSIZEMOVE` triggers the settle resize (§5.3) with
  `HintSettlePresent`, armed from the published `RenderFrame.SettlePresent` (F101): an inline present runs one `DwmFlush`
  after the frame's video placement commit (`CompleteSettlePresent`); a render-thread present never flushes.
  **Opt-in live resize (`WindowDesc.LiveResize`, `DetachedWindowRequest.LiveResize`)**: a composited window whose layout is a
  function of its size (the mini player) skips the defer. Each size step paints at once, unthrottled, AHEAD of the rect: in
  `WM_WINDOWPOSCHANGING` (after USER32's min/max clamp) the window reports the coming client size (`PaintingAheadOfSize`),
  the host resizes the swapchain, lays out at that size (layout transitions suppressed, as in the loop) and waits until the
  frame was presented (`AppHost.WaitLiveResizePresent`: render turns until its publication was presented, at most three
  refresh periods), its GPU work retired before the flip (the render turn's geometry-motion fence wait); only then does the
  window take the rect, so the flip and the rect reach the same DWM composition and the `WM_SIZE` that follows paints
  nothing. This holds for an edge drag, for another program's `SetWindowPos` or Snap, and for the app's own sizes
  (`SetBoundsPx`); the client resize, full screen and the DPI rect are laid out by the host's own frame instead. An app asks for a
  size from inside that window's frame (a glide stepped by its frame clock), and a frame is never painted from inside another:
  `IDetachedVideoWindow.SetBounds` only holds the rect, the latest wins, and the window's next frame is the one painted ahead of it
  (`AppHost.AskBounds` / `PaintIntoAskedBounds`; in the OS's modal loop the keep-alive frame). One frame is one step, `BoundsPx`
  reads the held rect back, and a window that shows no frame (hidden, minimized, covered, not revealed) or is in full screen takes the
  rect at once. Set at once from inside the frame, the rect was on screen one or two compositions before its content: an
  unpainted strip at the growing edge. A step that arrives
  while the previous one is painting (a message pumped inside the paint) is held and applied from a posted message after
  it, never under it. A pop-out's present waits on its own slot (its previous present must have been composed), so a step
  costs about one refresh. The loop timer keeps its ≤30 Hz ticks under the move rule. Painting after the rect (at
  `WM_SIZE`) showed the previous step's frame in the new rect on 44-83 % of a top-left drag's frames (the still edges a
  step short of the window's); ahead of it, 0-6 % on the fast sweeps (filmed at 120 Hz). The residue is 1-2 px for one
  composition, with DWM's own window border drawn a pixel off in the same frame (on up to 22 % of a slow 1-4 px/step sweep).

  | Window | Move | Edge resize | Mouse-up |
  |---|---|---|---|
  | Composited | ≤30 Hz ambient ticks; no geometry resize | zero geometry paints; DComp pin-top-left | one settle paint |
  | Composited + `LiveResize` | ≤30 Hz ambient ticks; no geometry resize | every step: resize, relayout, present before the window takes the rect; ≤30 Hz ticks | one settle paint |
  | Non-composited | per-step paint (idle-skip when quiet) | ≤30 Hz live relayout | settle paint |

  `IPlatformWindow` exposes `InModalLoop`, `SizedInModalLoop`, `Composited`, `LiveResize` and `PaintingAheadOfSize` so `AppHost.DeferModalResize`
  and span-reuse policy can key off the same PAL state Win32 derives from `WM_ENTERSIZEMOVE`/`WM_SIZE`.
  `WindowDesc.MaxClientSizeDip` (`DetachedWindowRequest.MaxClientSizeDip`) sets `ptMaxTrackSize` per requested axis in
  `WM_GETMINMAXINFO` with the minimum's arithmetic (DIP at the live DPI, plus the frame), never below the minimum.

  **Content-driven MOVE: none — drag handles are `TitleBarHit.Caption` regions.** A throwaway Win32 probe
  (2026-09-22, `EnableMouseInPointer(TRUE)`) proved that a press which starts as a CLIENT `WM_POINTERDOWN` can never
  be handed to `DefWindowProc`'s SC_MOVE loop by posting `WM_NCLBUTTONDOWN`/`HTCAPTION` (the mpv `window-dragging`
  trick the removed `IPlatformWindow.BeginSystemMove` implemented): the loop entered ~500 ms AFTER the release, the
  window did not move during the drag, no `WM_POINTERUP` reached the window at all, and the loop did not end until
  the NEXT click — regardless of whether the in-loop pointer messages were consumed or passed to `DefWindowProc`
  (Microsoft's own docs: "If an application selectively consumes some pointer input and passes the rest to
  DefWindowProc, the resulting behavior is undefined"). A press that starts in the NON-CLIENT area (`WM_NCHITTEST` →
  `HTCAPTION`, i.e. a `TitleBarHit.Caption` region) entered the loop 63 ms after the press, moved the window, and
  ended within 2 ms of the release. The content-driven move was therefore removed outright (no legacy paths): a
  chromeless window's drag handle is a `TitleBarHit.Caption` region reported through `IPlatformWindow.SetTitleBarRegions`
  — the SAME path the main window's title bar already uses. Win32 enqueues `InputKind.WindowMoveSizeBegan` at
  `WM_ENTERSIZEMOVE` and `InputKind.WindowMoveSizeEnded` at `WM_EXITSIZEMOVE`, for EVERY loop (edge resizes included;
  consumers filter). Win32 also synthesizes the pointer's real position over a Caption region to the engine on the
  reserved NC pointer id, so content under the band still hovers/holds normally while the OS owns the drag. Always-on
  `[window.loop] begin` / `[window.move] end` / `[window.size] end` lines, one per gesture.
- **Programmatic MOVE (no resize) — `void IPlatformWindow.MoveToPx(Point2 outerOriginPx)`** (default no-op). The
  pure-move sibling of `SetBoundsPx`: restore a remembered outer ORIGIN without re-deriving the current size, and
  without `SetBoundsPx`'s implicit "this may also be a resize" shape. Win32: `SetWindowPos(hwnd, NULL, round(x),
  round(y), 0, 0, SWP_NOSIZE|SWP_NOZORDER|SWP_NOACTIVATE)` — `MathF.Round`, not a truncating cast (a restore→persist
  round-trip through a truncating cast drifts a pixel per cycle); `SetBoundsPx` was fixed to the same rounding.
  Onto a screen of another scale Windows rescales a window on the way (`WM_DPICHANGED`): right for a user's drag, wrong for a
  rect that was asked for, so `SetBoundsPx` applies its rect again and ends at it on any screen. A detached window without a
  restored rect is laid over its screen's work area first and then sized in its own `Scale`; the main window's belongs to another screen and
  carries the app zoom. Its minimum is `WindowDesc.MinClientSizeDip`, resolved like the maximum at the live DPI.
  Headless (`HeadlessWindow`) records `LastMoveToPx`/`MoveToCount` and does not touch `ClientSizePx`. The detached-
  window owner seam mirrors it: `IDetachedVideoWindow.MoveTo(Point2)` defaults to `SetBounds` with the window's
  CURRENT size (`BoundsPx`) for a backend with no standalone move primitive; `AppHost.DetachedWindowHandle.MoveTo`
  overrides straight to `IPlatformWindow.MoveToPx` to skip that read-back.
- **Window lifecycle — close veto, hide, park** *(as-built 2026-09; the notification-area app's seams).* Three
  default-interface members on `IPlatformWindow` plus portable decision types in `FluentGpu.Pal`
  (`Seams/Pal/WindowLifecycle.cs`):

  | Member / type | Contract | Win32 |
  |---|---|---|
  | `Func<CloseReason, bool>? CloseRequested` (default none) | asked on every close request; `true` keeps the window (the handler hid it), `false`/none closes. `CloseReason.SessionEnding` is reported but a veto is ignored (`WindowCloseGate.Decide`) | `WM_CLOSE` asks the gate before `DestroyWindow` and is consumed either way; `WM_QUERYENDSESSION` latches SessionEnding (not consumed — `DefWindowProc` answers TRUE); `WM_ENDSESSION(FALSE)` clears it |
  | `void Hide()` (default no-op) | leave the screen, taskbar and Alt+Tab without destroying anything | `ShowWindow(SW_HIDE)` |
  | `bool IsVisible` (default true) | the pull side, read every frame | the live `WS_VISIBLE` style (`IsWindowVisible`), never a mirrored field — an app's own `ShowWindow` is seen |
  | `WindowStatus(Placement, Visible)` / `.Parked` | parked = minimized OR hidden | — |
  | `WindowStateRelay` → `WindowStateChange` | per-frame samples → edges (`Minimized`/`Restored`/`Maximized`/`Hidden`/`Shown`/`Parked`/`Unparked`, several at once); the first sample seeds silently | — |

  **The host parks a hidden window exactly like a minimized one** (`AppHost.IsParked`): the minimize gate became the
  park gate (no Paint, `Activation.IsActive` false with the one-shot edge flush, the render thread paused via
  `_renderVisible`, `RecommendedWaitMs` −1, `ClampWaitToTimers` untouched). Two additions the hidden case needs: an
  UNCONSUMED park/un-park edge returns a 0 wait (a `Hide()`/`Show()` from app code posts nothing that would otherwise
  wake the loop; skipped during the device-lost rendezvous), and the parked branch delivers the stashed OS events —
  activation redirect, thumbnail click, app navigation, taskbar button created — before its flush, because Paint (their
  normal delivery point) never runs while parked; the OS colour change stays Paint-only (it feeds Paint's theme
  detection) and lands on the un-park frame. `AppHost.WindowStateChanged` is sampled once per `RunFrame` after the pump,
  parked frames included, and raised BEFORE the park gate so a minimize-to-tray handler can `Hide()` in the same frame;
  the park decision re-samples after a handler ran. Headless: `HeadlessWindow.IsVisible` is settable (default TRUE, so an
  unshown headless window is not parked), `Hide()` clears it, `CloseRequested` is a stored property. Relayed to apps as
  `FluentApp.CloseRequested`/`CloseWindow()`/`SetWindowVisible(bool)`/`WindowVisible`/`WindowStateChanged` and
  `AppOptions.StartHidden` (the window is created, never shown, so the first frame is already parked); the taskbar's own
  light/dark (`Personalize\SystemUsesLightTheme`, distinct from the app mode) is `Win32Theme.TaskbarUsesLightTheme` /
  `FluentApp.TaskbarUsesLightTheme()`. The icon itself is outside the PAL: `FluentGpu.WindowsApi.Shell.NotifyIcon`
  (its own hidden top-level callback window, `NOTIFYICON_VERSION_4`, re-add on `TaskbarCreated`). Gates:
  `FluentGpu.Engine.Tests` `WindowCloseGateTests`/`WindowStateRelayTests`/`HiddenWindowHostTests`.
- **Flat C exports:** `[LibraryImport]` for `D3D12CreateDevice`, `CreateDXGIFactory2`,
  `DCompositionCreateDevice`, `DWriteCreateFactory`, `RegisterClassExW`, `CreateWindowExW`,
  `SetProcessDpiAwarenessContext`, `GetDpiForWindow` (blittable `nint`/`Guid*`/`void**` no-marshal
  stubs; IIDs passed as `in iid` over pinned `"…"u8`). `[assembly: DisableRuntimeMarshalling]` proves
  blittability (CA1421) — per `dotnet10-csharp14-zero-alloc.md` §1.

### 1.3 Cross-platform boundary (macOS)

`Pal.Cocoa` implements the SAME interfaces: `NSWindow`/`NSView`, `CVDisplayLink` frame callback,
`NSEvent`→`InputEvent` POD ring, `NativeHandle{Kind=NsView}`, `backingScaleFactor`→`Scale`. Nothing
above `Hosting` recompiles; the per-OS factory in `Hosting` selects leaves with `#if WINDOWS`.

---

## 2. RHI — render-hardware seam (`FluentGpu.Rhi`, impl `FluentGpu.Windows` D3D12/) — render thread

Graphics-first. **Zero COM/pointers cross the interface** — generational handles + POD descs + spans
only. `SubmitDrawList` is the PRIMARY hot path; the per-opcode `ICommandEncoder` is the secondary API.

```csharp
namespace FluentGpu.Rhi;

public interface IGpuDevice : IDisposable
{
    GpuDeviceCaps Caps { get; }                  // PreferredBackBufferFormat, SupportsTearing, MsaaModes,
                                                 //   max texture dim, UMA flag, RootSignature tier
    DeviceLostToken LostToken { get; }           // render thread reads HRESULT; word mirrored to UI

    ISwapchain     CreateSwapchain(in SwapchainDesc d);          // d.PresentTarget is NativeHandle (POD)
    ShaderModuleHandle CreateShaderModule(in ShaderModuleDesc d);// DXIL bytes / .metallib
    PipelineHandle CreatePipeline(in GraphicsPipelineDesc d);    // immutable PSO; hash-deduped
    BufferHandle   CreateBuffer(in BufferDesc d);
    TextureHandle  CreateTexture(in TextureDesc d);              // COLD only: startup pools, atlas, layer RTs
    SamplerHandle  CreateSampler(in SamplerDesc d);

    void Destroy(TextureHandle h); void Destroy(BufferHandle h); // gen-bump → deferred-delete ring

    ICommandEncoder BeginFrame(in FrameContext ctx);
    void Submit(ICommandEncoder enc);
    void SubmitDrawList(ReadOnlySpan<byte> drawList,             // ── PRIMARY hot path
                        ReadOnlySpan<ulong> sortKeys,
                        in FrameContext ctx);
    void WaitIdle();
}

public interface ISwapchain : IDisposable
{
    Size2 SizePx { get; }
    TextureHandle CurrentBackBuffer { get; }
    void Resize(Size2 px);
    PresentResult Present(in PresentParams p);                  // DXGI Present → DComp Commit
}

public interface ICommandEncoder
{
    void BeginRenderPass(in RenderPassDesc p); void EndRenderPass();
    void SetPipeline(PipelineHandle p);
    void SetViewportScissor(in RectPx vp, in RectPx scissor);
    void BindConstants(uint slot, ReadOnlySpan<byte> data);
    void BindBuffer(uint slot, BufferHandle b, uint off);
    void BindTexture(uint slot, TextureHandle t, SamplerHandle s);
    void DrawInstanced(uint vtxPerInst, uint instCount, uint baseVtx, uint baseInst);
    void DrawIndexedInstanced(uint idxCount, uint instCount, uint baseIdx, int baseVtx, uint baseInst);
    void Barrier(ReadOnlySpan<ResourceBarrier> b);
    void ResolveTexture(TextureHandle src, TextureHandle dst);  // MSAA → single-sampled, in linear
    void UpdateBuffer(BufferHandle b, uint dstOff, ReadOnlySpan<byte> src);   // BUFFER ONLY
    void CopyBufferToTexture(BufferHandle staging, TextureHandle dst,         // ── NEW (image/video poster)
                             in TextureRegion region);
}
```

### 2.1 POD descriptors (selected; all blittable, sequential)

```csharp
public enum NativeHandleKind : byte { ... }            // (Pal — shared shape)
public readonly struct DeviceLostToken { public readonly uint Reason; public bool IsLost => Reason != 0; }

public struct SwapchainDesc {                          // NO COM; ColorSpace + format split folded
    public NativeHandle PresentTarget;                 // Kind==Hwnd → DComp-for-composition path
    public Size2 SizePx; public uint BufferCount;      // 3 (FLIP_DISCARD; == FRAME_COUNT, §5.1)
    public TextureFormat BackBufferFormat;             // B8G8R8A8_UNORM (flip-model + DComp reject _SRGB)
    public TextureFormat RtvFormat;                    // B8G8R8A8_UNORM_SRGB (blend/resolve in linear)
    public AlphaMode AlphaMode;                         // Premultiplied (DComp requirement)
    public PresentFlags Flags;                          // FrameLatencyWaitable | AllowTearing
    public ColorSpace ColorSpace;                       // sRGB
}

public struct GraphicsPipelineDesc {                   // immutable PSO; hash → dedup in PSO cache
    public ShaderModuleHandle Vs, Ps;                  // DXIL blobs (embedded; no runtime compile)
    public BlendDesc Blend; public RasterizerDesc Raster;
    public InputLayoutDesc Input; public uint SampleCount; // back buffer always 1
    public TextureFormat[] RtvFormats; public RootSigClass RootSig;
}

public struct BufferDesc   { public BufferKind Kind; public uint SizeBytes; public HeapKind Heap; }
public struct TextureDesc  { public Size2 SizePx; public TextureFormat Format; public TextureUsage Usage; }
public struct TextureRegion{ public uint DstX, DstY, Width, Height, Mip; public uint SrcRowPitchBytes; }
public struct PresentParams{ public uint SyncInterval; public PresentFlags Flags; public bool CompositionDirty; }
public struct FrameContext { public ulong FrameIndex; public TextureHandle Target; public Size2 SizePx; }
```

### 2.2 Where it lands in the 13-phase loop (and on which thread)

Per `architecture-spec.md` §4.8 re-cut by `hardened-v1-plan.md` §2.2:

| Phase | RHI/PAL action | Thread |
|---|---|---|
| 1 pump | `IPlatformWindow.PumpInto(ring)`; **read device-lost word + present-ack seq** (single Volatile reads) | UI |
| 2 input dispatch | drain ring; `WindowEvent.Resized/DpiChanged/ThemeChanged/DeviceLost` consumed | UI |
| 10 submit | leaf walks POD opcodes (devirtualized) → `ID3D12GraphicsCommandList` → `ExecuteCommandLists` → `Signal(fence)` | RENDER |
| 11 present | wait latency waitable (normally already paid before the frame was chosen — `TryTakePresentSlot`; skipped here while that credit is held) → `Present(SyncInterval, Flags)` → DComp `Commit` (only if composition dirty) → `Volatile.Write(present-ack)` | RENDER |
| 13 arena swap | drain deferred-delete ring behind retired fence; `StagingRing`/`UploadRing` reset behind fence | RENDER |

In single-thread v1 every row is the UI thread (one thread). Submit/present become the render thread at
build-order step 4. **The device-lost word + present-ack are the only render→UI channel** (single
aligned words, `Volatile`); the resize request is the only UI→render side channel besides `SceneFrame`.


### 2.3 `SubmitComposite` — the primary window's submit (AS-BUILT 2026-09)

The retained tiled composite adds ONE `IGpuDevice` member pair and its POD frame types — as-built definitions in
`src/FluentGpu.Engine/Seams/Rhi/Composite.cs` (this doc registers the seam; what a backend must DO with each field —
raster order, the render-pass discipline, what each `CompositeKind` draws, the present rule — is owned by
`gpu-renderer.md` §13.1):

- `bool SupportsComposite` (default false) and `void SubmitComposite(in CompositeFrame frame, ISwapchain target)` (default
  throws). Every backend that renders a PRIMARY window implements both (`HeadlessGpuDevice`, `D3D12Device`); the host has
  no other primary route. Render thread; spans only — no copies, no allocation. `target` is the swapchain the caller
  presents this turn and D3D12 REJECTS (throws) anything but its primary (the headless model only when
  `RejectNonPrimaryComposite` is set, so suites may run several primary hosts on one device): the composite route owns one device-wide
  tile pool and draws only into the primary back buffer, so a detached pop-out (or popup) that reached it would draw into
  the main window, spend its frame-latency credit and overwrite its retained tiles (F090 / F229). Secondary swapchains
  take `SubmitDrawList(..., target)`. `CompositeFrame.OwnerToken` (`SliceTable.OwnerId`, 0 = unstamped) names the slice
  table whose surface numbering the frame uses; D3D12 records the first owner after each tile-pool (re)build and counts
  `compositeOwnerMismatch` (throws in Debug) when another owner composites into the same pool. The per-target credit
  probe is `TryTakePresentSlot(ISwapchain target, int timeoutMs)` (the render thread probes a pop-out's own slot with a
  0 ms take before adopting its frame).
- `CompositeFrame` (a `ref struct`): the `FrameInfo`, the slice rows (`SliceRow`) and their concatenated streams, the
  tile raster list (`TileRaster`, visible first), the resident tile placements grouped by slice (`TilePlacement`), the
  painter-ordered `CompositeItem`s + their marker layers, the slices' damage and span indices, the staged
  `PresentParams`, `TrimSurfaces` — the tile surface slots whose textures the backend releases this turn (the table owns
  tile texture lifetime: a backend never trims a tile texture on a clock of its own, `gpu-renderer.md` §13.1g) — and
  `RasterDone` — the ONE span the backend writes (1 per raster it actually completed).
- `int LastLostPlacements` (default 0) — placements the last `SubmitComposite` skipped because their slot held no
  texture (a valid tile that composited nothing). Must be 0; carried on `TileCensus.LostPlacements`.
- `CompositeItem` / `CompositeKind` / `AcrylicRecipe` — one painter-ordered composite draw and its kind.
- `PresentParams` (as built a `ref struct` of device-px `PixelRect` dirty rects + an optional scroll rect/offset,
  `IsFull` when empty) — the composite frame's present CENSUS. It is **not** the §2.1 design sketch of the same name
  (sync interval / flags); the as-built `ISwapchain.Present()` takes no parameters, and the D3D12 `FLIP_DISCARD`
  target presents whole frames (`gpu-renderer.md` §13.1h).

Secondary swapchains (windowed popups, detached pop-outs) keep `SubmitDrawList` (`RepaintRoute.FullDirect`).

### 2.4 `ISwapchain.IsOccluded` and `InputHooks.WindowOccluded` (AS-BUILT 2026-10)

A per-target "is this target being shown?" read, and the host's one-per-frame publication of it. As-built members:
`Seams/Rhi/Rhi.cs` (`ISwapchain`), `Hooks/Context.cs` (`InputHooks`), `Hosting/AppHost.cs` (the publication: `RunFrame` → `PublishWindowOccluded`).

| Member | Contract |
|---|---|
| `ISwapchain.IsOccluded : bool` (default `false` — a synchronous backend never occludes) | **Per target.** `D3D12Swapchain`: `Frame.OccludedLatched \|\| Frame.LastPresentStoodDown` — the DXGI occlusion latch (`DXGI_STATUS_OCCLUDED` returned by a present) OR the present stand-down for a minimized / cloaked / hidden HWND (`IsHwndCovered` → `StandDownPresent`). `HeadlessSwapchain`: `Occluded \|\| PresentStandDown` (`Occluded` is the test seam modelling the latch; `HeadlessGpuDevice.PrimarySwapchain` is the first swapchain created, the window's). A pure read of two booleans the render thread writes; a one-frame-stale value is the intended semantics. Window DEACTIVATION (alt-tab) is **not** folded in — an inactive, uncovered window presents normally. |
| `InputHooks.WindowOccluded : Signal<bool>?` (null in a host-less tree) | Published by `AppHost.RunFrame` (`PublishWindowOccluded`) on **every** frame, ABOVE the park and idle gates — painted or not — as `parked \|\| primary.IsOccluded` with `SetIfChanged` (an unchanged value notifies nobody; a change schedules its readers, which is itself the wake that runs the frame's flush). `parked` (minimized / hidden) is the host's own sample: a parked host never presents, so a present-derived backend flag cannot report it. **Occlusion probe:** a backend clears its flags only inside a real present (D3D12 resets `LastPresentStoodDown` at the top of every `Present` and clears `OccludedLatched` on a successful `DXGI_PRESENT_TEST`), and a consumer that pauses on this hook lets the app idle — so while the swapchain reports occluded and the window is NOT parked, the host forces one full repaint (`RequestFullRepaintOnce`) every 250 ms of host-timer time (`RecommendedWaitMs` clamps the idle wait to it); the next frame publishes the cleared value. A component reads `.Value` to subscribe. Use it to stop a clock or a visualizer while nothing is shown; deliberately NOT `Activation.IsActive` (which also folds the app-side power gate) and NOT window activation. |

**Composition-swapchain caveat (a limit, not a gap).** A window on a COMPOSITION swapchain (`CreateSwapchainForComposition` —
every `Mica = true` host, which is the Wavee app) does NOT reliably receive `DXGI_STATUS_OCCLUDED`, so "covered by another
window" is not observable there: only the stand-down (minimized / cloaked / hidden) and the latch where a backend does return
it are. `WindowOccluded` therefore reads `false` under an opaque window parked on top of a composited one, and consumers must not
promise otherwise. Gate: `gate.occlusion.hook-follows-swapchain` (`SeriesSuite`); unit test
`HeadlessSwapchain_IsOccluded_FoldsTheLatchAndTheStandDown`.

---

### 2.5 The main-window reveal gate and the re-armable reveal exemption (AS-BUILT 2026-10, EP8)

A composited window shown before its swapchain has presented is a hollow or wrong-coloured rectangle, so the main window now
uses the pop-out rule (the hidden window + first-present reveal, `DetachedRevealGate`) behind a public host API.

| Member | Contract |
|---|---|
| `AppHost.BeginRevealGate(RevealGateOptions? = null)` | Main window, UI thread, window **hidden**. Arms the gate: the host is exempt from the hidden-window park (`_revealPending`, shared with the pop-out reveal) so the frame the reveal waits for paints into the hidden window; re-arms the swapchain exemption; requests a full repaint. A pop-out throws (it uses `BeginDetachedReveal`). |
| `RevealGateOptions { FirstFrameReady, TimeoutMs = 750 }` | `FirstFrameReady` is evaluated at the start of every frame while pending (null = ready); the first frame at which it is true records `PublishSequence` and asks for a fresh publication. `TimeoutMs` is the watchdog. |
| Reveal condition (`TryRevealMain`, after `RunFrame`) | `FirstFrameReady` was seen true **and** `ISwapchain.HasPresentedContent` **and** `RenderPresentSeq` is newer than the publication recorded at the ready edge (a stood-down present or a pre-ready frame never reveals), **or** the watchdog deadline. Then, once: `OnApplyThemeMaterial(Tok.Theme == Dark)` (OS material + dark attribute, and anything that changed while hidden, land **before** the window is visible), `IPlatformWindow.Show()`, `MainRevealed(RevealTiming)`, one `[reveal] main shown ...` line. |
| `ISwapchain.ArmRevealExemption()` (default no-op) | Forgets that the target ever presented content: `HasPresentedContent` reads false and the next present of a composited target is the exempt reveal frame again (`D3D12Device.Present`'s `revealFrame`). `BeginRevealGate` calls it, so a tray restore repaints into the hidden window and shows on that present instead of showing the last frame. |
| `AppOptions.RevealOnFirstPresent` / `FirstFrameReady` / `RevealTimeoutMs` (`FluentApp`) | Cold start calls `BeginRevealGate` instead of `window.Show()`; `FluentApp.SetWindowVisible(true)` re-arms it for every later show-from-hidden. Needs a composited window (`Mica`); a non-composited window logs and keeps show-first. While pending the `WindowStateChanged` relay reads the window as visible, so the real Show is not a second "shown" edge. |

**Composited-only (EP8 → EP9):** a non-composited HWND swapchain stands a hidden window's presents down (and DXGI reports a hidden
flip-model window as occluded), so there is no frame to pre-load and the gate does not apply; `RevealOnFirstPresent` is ignored (and
logged) for a window with `Composited = false`. Composition is now its own option (§2.6), so a window that needs the gate without a
backdrop uses `Composited = true` + `WindowMaterial.None`. Tests: `RevealGateTests` (headless window: show after the first ready present and after the material callback,
the watchdog, a stood-down present, re-arm for a show-from-hidden).

---

### 2.6 Window material, composited decoupled from Mica, and DWM writes ordered with the present (AS-BUILT 2026-10, EP9)

The system backdrop and the swapchain's composition are two decisions. `Seams/Pal/WindowMaterial.cs` owns the vocabulary and the one
policy function; the Windows backend and the host both read it.

| Member | Contract |
|---|---|
| `WindowMaterial { None, Mica, MicaAlt, Acrylic }` | The DWM system backdrop. `None` writes `DWMSBT_NONE` (a previous backdrop is really removed) and the frame clears to the **opaque** theme ground. |
| `WindowMaterialPolicy.Resolve(material, composited, customFrame)` | `TransparentGround = composited && material != None`; `ExtendGlass = TransparentGround && !customFrame` (a custom frame owns zero margins); `VideoCapable = composited`. A non-composited window keeps an opaque ground whatever the material (only its title bar can show a backdrop). |
| `AppOptions.Material : WindowMaterial?` / `AppOptions.Composited : bool?` | Null keeps the legacy rule (`Mica`/`MicaAlt` flags pick the material; composited iff `Mica`), so existing callers are unchanged. `Composited = true` + `Material = None` is the supported composited-without-backdrop window; video needs a composited swapchain and the entry point logs when it is off. The same value feeds `WindowDesc.Composited` (no redirection bitmap, the modal-resize paint rule) and the `D3D12Device` primary swapchain. |
| `FluentApp.SetWindowMaterial(WindowMaterial)` / `Material` / `Composited` | Live change. The host updates the ground (`Tok.ClearWindowBackground` for an opaque one, `Theme.WindowBackground = Transparent` with its inactive solid fallback otherwise) and requests a repaint, and the DWM write rides the ordered path below. `SetWindowMaterialAlt(bool)` is a wrapper. |
| `AppHost.SetWindowMaterial(material, dark, ordered = true)`, `WindowMaterialSink`, `SeedWindowMaterial` | The engine half (headless-testable): the sink is the backend's writer (Win32: `Win32Theme.ApplyWindowMaterial(hwnd, dark, material, composited, customFrame)` after `Win32Theme.AlignToDwm()` = `DwmFlush`). |
| `AppHost.QueueBeforePresent(Action)` | Any thread, main window. The work runs on the **presenting thread** (the render thread, or the UI thread inline) immediately before the first shown (not held) present whose publication is newer than the one current at the call (`MinPublishSeq = PublishSequence + 1`), exactly once, FIFO; a full repaint is requested so that present exists. A hidden window has nothing to order against and runs it at once; an item no present claims within 500 ms runs on the UI thread at the next frame start. Zero cost when the queue is empty (one volatile read per present). |
| `OnApplyThemeMaterial(dark)` | Unchanged: the live light/dark path keeps today's UI-thread write at the top of `Paint`. Only a material change (and the transaction, E5) uses the ordered path. |

Tests: `DwmOrderTests` (a recording headless swapchain + sink: write-then-present order, exactly once, FIFO, immediate when
unordered or hidden, the stale drain, the ground per material, the policy table, video-needs-composited, `MaterialPolicy`).
**Package note:** additive in the API (new options and members; the `Mica`/`MicaAlt` flags and the `Win32Theme.ApplyWindowMaterial` bool
overload remain), but `Mica = false` no longer writes `DWMSBT_TRANSIENTWINDOW` (it means `None`) and every non-glass window now writes
zero frame margins; ships with the 0.2.0 minor bump of the theming work.

---

## 3. D3D12 device, queues, fences, heaps, allocator (`FluentGpu.Windows` D3D12/)

Forked from ComputeSharp's compute-only `GraphicsDevice` (per `architecture-spec.md` §3b.3): keep
fence-wait, device-lost (`fence→MaxValue` + `RegisterWaitForSingleObject`), per-LUID device cache,
D3D12MA wiring, command-list pool. **Add** the DIRECT queue, RTV+DSV heaps, graphics command-list
recording, and graphics PSO path.

- **Device (as-built 2026-08):** `D3D12CreateDevice(adapter, FL_11_0)` via `[LibraryImport]`. Adapter chosen via
  `IDXGIFactory6` high-performance enum — software adapters skipped, pre-1803 falls back to the null-adapter
  default — WARP fallback for VMs/RDP (and the headless test path). The chosen adapter's identity is published
  once per device init/recovery on the always-on `[d3d12.adapter]` line and to sibling device creators (the
  D3D11 video-decode device pins to the same LUID).
- **Queue:** one DIRECT `ID3D12CommandQueue`. `ID3D12Fence` + an event; per-frame `Signal(++v)`.
- **Heaps:** RTV heap (back buffers + layer RTs), DSV heap (stencil-clip), one shader-visible
  CBV/SRV/UAV heap (atlas/image/glyph SRVs). All authored from scratch (not in the seed).
- **Allocator:** D3D12MA for textures/buffers we create (atlas pages, layer RTs, the per-bucket image
  textures, staging/upload heaps). **DXGI back buffers are NOT D3D12MA-managed** — they release through
  the swapchain and are special-cased in the deferred-delete ring.
- **PSO cache:** `GraphicsPipelineDesc` hashed → `ID3D12PipelineState` deduped. Native fixed set is
  pre-warmed at startup (SDF rect/rrect/shadow/glyph/image variants); Custom/effect/D2D-fallback blends
  warm lazily with a one-time hitch (`hardened-v1-plan.md` §4.3).
- **`HandleTable<TNative>`** (the one place COM ownership meets handles; `foundations.md` §1.2/§4.7):
  each handle → `{ ComPtr<...> Res, cached descriptors, current D3D12_RESOURCE_STATES }`. Uses the
  **separate `int[] _next` free-link array** (NOT the intrusive-first-4-bytes trick, which would stomp
  `ComPtr.ptr_` — `foundations.md` §4.2 BLOCKER). `Free` runs typed teardown (`slot.Res.Dispose()`)
  **before** reclaiming the slot. ALL of this is render-thread-confined.
- **COM bindings:** hot path (`ID3D12GraphicsCommandList`/`CommandQueue`/swapchain `Present`/DComp) =
  **GENERATED hand-vtable `calli`** from the harvested `*.comabi.json` (no human-typed slot;
  `dotnet10-csharp14-zero-alloc.md` §4 + `hardened-v1-plan.md` §4.2). DWrite **setup** / UIA / TSF / OLE
  = `[GeneratedComInterface]`/`[GeneratedComClass]` in `PlatformIntegration`. `ComPtr<T>` is
  render-thread-confined and **Move-only across the seam** (never shared by reference). No
  `System.Runtime.InteropServices.ComWrappers` on the hot path.

### 3.1 SubmitDrawList — the hot path (render thread)

`SubmitDrawList(ReadOnlySpan<byte> drawList, ReadOnlySpan<ulong> sortKeys, in FrameContext ctx)` walks
the POD opcode stream (see `architecture-spec.md` §4.5 / `gpu-renderer.md` for the opcodes) with
**concrete, devirtualized, inlinable** types — no per-draw interface dispatch:

```
record into a pooled DIRECT command list:
  Barrier(backbuffer: PRESENT → RENDER_TARGET)
  BeginRenderPass(RTV = _UNORM_SRGB)   // the DrawVideoCmd.Dst hole is ERASED in-stream at its paint slot,
                                       // not pre-cleared here (gpu-renderer.md §7.3)
  for each batch (radix-sorted by ulong sortKey):
      SetPipeline(PSO for batch.Kind)            // SDF rrect / shadow / glyph / image / video-hole
      BindConstants(viewport/transform CB)
      BindTexture(glyph atlas | image atlas | bucket texture)   // UVs resolved at batch time, never baked
      DrawInstanced(quad, batch.InstanceCount, ...)
  Barrier(backbuffer: RENDER_TARGET → PRESENT)
ExecuteCommandLists → queue.Signal(fence, ++v)
```

`DrawVideoCmd` is emitted at the video node's paint slot so chrome — later-painting siblings/descendants —
composites over the hole; ordering is **painter/tree order, not a pass bucket** (as-built; the ordering and
erase contract are owned by `gpu-renderer.md` §7.3). The batcher's UV-resolve has glyph + **`ImageRef`**
branches (atlas UVs resolved at batch time, never baked into the command — keeps eviction transparent;
`app-requirements-waveemusic.md` §3.1).

### 3.2 The instance `UploadRing` is ONE arena per frame-in-flight (as-built 2026-09)

Owner of this contract: this section. The instance/vertex/index upload store called `UploadRing` in §0/§2.2/§9
is **one** `UPLOAD`-heap `ID3D12Resource` per frame-in-flight (`FrameBankDepth` = `FRAME_COUNT` = 3),
persistently mapped, **bump-allocated by every draw pipeline that shares it** (round-rect, shadow, arc,
polyline, gradient, image, and the path lane's vertex + index + instance blocks). It is deliberately not N
private rings: nine per-pipeline rings each sized for that pipeline's own worst case cost the SUM of nine
worst cases (≈1.48 MiB per bank, ≈4.4 MiB resident) while a real frame records a small fraction of one or two
of them — and on a **UMA adapter every CPU-visible heap is pinned host memory**, so those bytes are working
set, not "GPU memory somewhere else". The glyph renderer keeps its own instance bank + atlas staging (they
grow on a different axis: cached glyph quads and dirty atlas rows).

Rules (implementation `FluentGpu.Windows/D3D12/UploadArena.cs`; the sizing/growth DECISION is the engine-free
`FluentGpu.Rhi.UploadArenaPolicy`, gated headlessly by the VerticalSlice `arena.*` checks):

- **Bank = `frameIndex % FrameBankDepth`,** selected once per submit in `SubmitDrawList` immediately after the
  frame fence proved that bank's last submit retired. Banks are created at `DefaultInitialBytes` (384 KiB —
  ≈1.7× a measured busy frame, so 1.125 MiB resident at launch instead of 4.45 MiB).
- **Growth happens ONLY at that point** — never mid-frame. A GPU virtual address handed out during a frame must
  stay valid until the frame's LAST flush executes (this backend flushes several command-list segments per
  submit), so a bank's buffer may be replaced only while nothing in flight can read it.
- **A frame that outgrows its bank refuses** the reservation (the pipeline records nothing and counts a drop —
  exactly what an over-its-own-cap run always did), folds the demand into the growth target, and each bank
  adopts the larger size at ITS next `BeginFrame`, so an episode heals within `FrameBankDepth` frames. The
  device turns any refusal into one more full, un-skippable repaint (the `TextRepaintPending` contract the
  glyph-bank overflow already uses), so the dropped content comes back.
- **Reservations are 16-byte aligned** (`D3D12_RAW_UAV_SRV_BYTE_ALIGNMENT` — what a root `StructuredBuffer` SRV
  address requires); every instance stride here is a multiple of 16, so sharing packs exactly as densely as the
  private rings did.
- **The ceiling stays ≥ the full-frame worst case** — the sum of every sharing pipeline's own per-frame cap
  (`UploadArenaPolicy.PipelineWorstCaseBytes` = 1,556,480 B). The per-pipeline `MaxInstances` constants survive
  as per-frame POLICY caps, not as standing memory. A composite turn's tile rasters and offscreen passes cannot
  exceed that sum either: a pipeline's cursor accumulates across every replay inside one frame.
- **The census counts it:** each bank is `D3D12MemoryDiagnostics.Track`ed (so it is inside `gpu bytes`), and
  `DiagGpuDetail` reports `upload: arena=… bank=…/… peak=… refused=…` — capacity *and* the largest real
  single-frame demand, which is what "right-sized" is measured against. Alongside it, the **first successful
  Present emits one always-on `[d3d12.mem] first-present total=… | <class>=…MiB×n …` line** (top classes by
  name prefix, `D3D12MemoryDiagnostics.BreakdownLine`): `gpu bytes` is a single total and cannot say WHICH
  class holds resident memory, and on UMA every class in it is pinned host memory — so the split is the only
  way to attribute a working-set regression (arena vs glyph atlas vs layer RTs vs back buffers) without a live
  capture. One line, one string, once per process.

---

## 4. Image / texture upload — `CopyBufferToTexture` + staging ring + per-bucket pool (NEW)

The RHI seam had **no** texture upload (`UpdateBuffer` is buffer-only). This is the single biggest
RHI gap WaveeMusic load-bears on. Three additions, all render-thread-owned:

### 4.1 `CopyBufferToTexture` (the encoder primitive)

```csharp
void CopyBufferToTexture(BufferHandle staging, TextureHandle dst, in TextureRegion region);
```
D3D12: `ID3D12GraphicsCommandList::CopyTextureRegion(dst=PlacedSubresourceFootprint, src=staging)` with
the row-pitch aligned to `D3D12_TEXTURE_DATA_PITCH_ALIGNMENT (256)`. Barriers
`COPY_DEST` → `PIXEL_SHADER_RESOURCE` are emitted around the copy. Metal: `MTLBlitCommandEncoder
copyFromBuffer:toTexture:`.

### 4.2 The texture-staging ring (separate from the instance `UploadRing`)

A dedicated, **MB-sized, fence-gated** ring of `UPLOAD`-heap `ID3D12Resource`s used **only** for
`CopyBufferToTexture` source bytes. It is **not** the instance/vertex/index `UploadRing` (which stays
per-frame-in-flight and serves the batcher). The decode worker writes CPU bytes into the staging ring's
mapped span; phase 13 drains copies; the ring slot is reclaimed when the in-flight fence that consumed
it retires. Sizing is explicit: `StagingBytes = maxUploadsPerFrame × maxBucketBytes × framesInFlight`.

```csharp
public sealed class TextureStagingRing {            // render-thread-private
    BufferHandle[] _blocks;                          // persistently-mapped UPLOAD heaps
    ulong[]        _retireFence;                      // per-block fence value gating reuse
    int            _head;
    Span<byte> Acquire(int bytes, out BufferHandle block, out uint offset); // bump; wraps behind fence
    void        Reset(ulong completedFence);          // phase 13, behind retired fence
}
```

### 4.3 The per-bucket texture pool (no `CreateTexture` in phases 6–13)

`CreateTexture` allocates a `HandleTable` slot **and** a `ComPtr` root — a managed allocation — so it
**must not run in the steady-state hot loop**. At startup, pre-allocate a pool of textures per decode
bucket (64/128/256/512 px, matching `ImageCacheService`). Phase 13 only does `CopyBufferToTexture` into
a **recycled** bucket texture + `ContentEpoch++` on the `ImageRealization`. `CreateTexture` runs only as
cold-path pool growth. Budget is stated: `Σ_bucket (bucket² × 4 bytes × pool-depth)` — so the phase-13
loop row is *honestly* 0-alloc.

```csharp
public sealed class TexturePool {                    // render-thread-private; per bucket index 0..3
    readonly Stack<TextureHandle>[] _free;            // pre-allocated at startup
    TextureHandle Rent(int bucket);                   // pop; grow (cold) if empty
    void          Return(TextureHandle h, int bucket);// on eviction, after deferred-delete fence retire
}
```

**13-phase placement (folds `app-requirements-waveemusic.md` §3.1):** P13 = byte-budgeted **two-lane**
`CopyBufferToTexture` drain (small thumbs vs large art/bakes) so a fling realizing ~30 thumbs fills in
1–2 frames while 512px bakes are rate-limited. P1 = `ResidencyManager` eviction sweep frees bucket
textures through the **deferred-delete ring keyed by in-flight fence** (§4.7 of the spec) and returns
them to the pool. The codec runs on workers (§9.5); the RHI never sees `string`/URI.

---

## 5. DXGI flip-model swapchain + the multi-visual DComp present-tree

### 5.1 Single-visual creation (the §5.1 base path)

On the render thread: `IDXGIFactory2.CreateSwapChainForComposition(queue, desc)` with
`B8G8R8A8_UNORM`, `BufferCount=3`, **`FLIP_DISCARD`** (preferred over `FLIP_SEQUENTIAL` for full-frame
UI), `PREMULTIPLIED`, `STRETCH`, `FRAME_LATENCY_WAITABLE | ALLOW_TEARING` → QI `IDXGISwapChain3`, then
`SetMaximumFrameLatency(1)` — **not** `BufferCount - 1` (AS-BUILT 2026-09: the present-queue depth is a
LATENCY decision, decoupled from the 3 CPU-side frame banks; depth 2 pre-paid a frame of input lag on every
frame because backpressure is permanent on a weak GPU, and the render loop now takes the slot before it
picks a frame — `IGpuDevice.TryTakePresentSlot(timeoutMs)`; see
[`budgets.md`](../budgets.md) §1 back-buffers row and [`threading-render-seam.md`](./threading-render-seam.md) §11.1).
Back-buffer **RTVs created as `B8G8R8A8_UNORM_SRGB`** (RTV format independent of buffer format — folds
the flip-model/DComp sRGB BLOCKER; blend+resolve in linear, hardware sRGB-encodes on write, output
premultiplied — the COLOR contract). Then DComp: `DCompositionCreateDevice(&IDCompositionDesktopDevice)`
→ `CreateTargetForHwnd(HWND)` → `CreateVisual` → `visual.SetContent(swapchain)` → `target.SetRoot(visual)`
→ `Commit()`.

### 5.2 The multi-visual present-tree (NEW — for video; `app-requirements-waveemusic.md` §3.4)

The single opaque swapchain visual cannot composite externally-decoded video. The present-tree becomes
a **root visual with N children**:

```
target.Root = rootVisual
  ├─ videoChildVisual   (z-below)  ← IVideoPresenter surface (external MediaPlayer/PlayReady)
  └─ uiSwapchainVisual  (z-above)  ← our IDXGISwapChain3 content (PREMULTIPLIED)
```

**Transparency protocol (hole-punch):** in the `DrawVideoCmd.Dst` region the UI back buffer is cleared
**transparent, premultiplied-0**, so the video child shows through. Scrim, transport controls, and
rounded-PiP corners are normal DrawList quads in the topmost UI visual, composited over by z-order.
`DrawVideoCmd` (shape owned by `gpu-renderer.md` §3.1 — `{ VideoSurfaceId Surface; RectF Dst; ImageHandle
PosterBlur; ImageHandle AlbumArt; float VideoReady; CornerRadius4 Radii; ClipHandle Clip }`) carries its own
sortkey `PassClass` ordering the alpha-punch below all chrome. The art/poster lower layers + the 3-layer
crossfade (art→poster→live, 180/220ms) are phase-7 composition animations.

**Window Mica/Acrylic** is a *third* meaning of backdrop and is PAL, not our pixels (§8.2): the root
clears transparent (premul-0) and DWM/`IBackdropSource` composes Mica through a DComp backdrop **sibling
visual below** the swapchain visual. Zero renderer change.

### 5.3 Per-frame present (render thread, zero-alloc)

```
wait MsgWaitForMultipleObjectsEx(latencyWaitable, QS_ALLINPUT)   // single-thread v1; render-thread waits on
                                                                  // present-latency only post-split
backIdx = swapchain.GetCurrentBackBufferIndex()
SubmitDrawList(...)                                               // §3.1 — barriers + render pass + draws
Present(SyncInterval, Flags)                                      // DXGI_PRESENT_ALLOW_TEARING when unsynced
if (compositionDirty) dcompDevice.Commit()                       // ONLY when a visual prop changed
                                                                  //   (video Place, backdrop, resize)
Volatile.Write(ref _presentAckSeq, frameSeq)                     // phase-12 passive effects read this on UI
```

**Occlusion:** `Present(... DXGI_PRESENT_TEST)` throttled to ~1 Hz (marked needs-validation against
DComp present-test semantics; fall back to `WM_ACTIVATEAPP` if unreliable). When occluded/minimized,
skip submit+present entirely.

### 5.4 Resize (folds the device-wide-WaitIdle BLOCKER)

On `WM_EXITSIZEMOVE` (live drag) / `WM_SIZE` (programmatic), the UI thread posts a resize request word;
the render thread: **CPU-wait only the in-flight fence values that referenced THIS swapchain's back
buffers** (NOT device-wide `WaitIdle` — other windows on the shared device keep rendering) →
gen-bump back-buffer handles → `IDXGISwapChain3.ResizeBuffers` → re-`GetBuffer`/re-create RTVs →
DComp `Commit` reasserts size + re-`Place`s the video child. During live drag, present-stretch for
smoothness; snap on exit. DPI change without a client-size change does **not** resize the swapchain
(back buffer is physical px); it bumps `ConfigVersion` to force relayout. An app-zoom step (`SetZoom`, §1.2) is
that scale-only case by construction — the physical client never changes — so it rides the same route.

### 5.5 Multi-window

One `IGpuDevice` (one device/queue/heaps/D3D12MA) shared; each window = one `ISwapchain` + a DComp
`Target`/`Visual` subtree. Per-window fence values, per-swapchain deferred-delete ring, per-swapchain
video-child set.

---

## 6. Device-lost — detected on the RENDER thread, marshaled to UI (folds the threading BLOCKER)

Two detectors, render-thread-resident:
1. **Primary:** the synchronous `Present()`/`Submit()`/`ExecuteCommandLists` HRESULT
   (`DXGI_ERROR_DEVICE_REMOVED`/`_RESET`/`_HUNG`), checked on the render thread immediately.
2. **Backstop:** the `RegisterWaitForSingleObject(fence→MaxValue)` callback runs on an **OS wait
   thread** (not UI, not render). It does **only** `Volatile.Write(ref _deviceLostReason, code)` +
   `IPlatformWindow.RequestFrame()` — it **never** touches a `ComPtr` or calls
   `GetDeviceRemovedReason`. Its `GCHandle` context is **Normal** (Hosting lifetime, freed
   deterministically on teardown — no `Weak`/null-target race).

**Marshal path:** the render thread, on detecting loss, sets `_deviceLostReason` and emits a
`DeviceLost` `WindowEvent` into the ring; the UI thread reads the word **once at phase 1** (a single
aligned `Volatile.Read`), pauses publishing, and rendezvouses with the render thread via the off-hot-path
`System.Threading.Lock` (the only place a real lock is used; `hardened-v1-plan.md` §7).

**Recovery (render thread, since it owns every ComPtr):** dispose device → recreate (the §3 selection loop
re-runs from scratch — an adapter that is truly gone fails its `D3D12CreateDevice` and falls out of the walk, so
recovery lands on the next-best one; there is **no blacklist** and no memory of the previous pick — WARP still the
terminal fallback) → recreate per-window swapchains + DComp trees + video children → **re-realize all GPU resources
from retained CPU state** (SceneStore SoA untouched; BrushTable/ClipTable re-upload; GlyphAtlas
re-rasterize from GlyphRunTable; the per-bucket image textures re-decode/re-upload from the
`ImageCache`'s retained source or re-request; PSOs recompile from the cached DXIL blobs) → mark whole
tree dirty → resume publishing. **Invariant:** the RHI stores only *realizations*; every GPU object is
reconstructible from CPU-side retained data. The UI thread's `SceneStore` is the source of truth and is
never touched by a device-lost event.

---

## 7. NEW PAL seam: `IVideoPresenter` (a compositor visual below the UI; FluentGpu never touches video pixels)

```csharp
namespace FluentGpu.Pal;

public readonly struct VideoSurfaceId { public readonly uint Value; }   // POD; opaque to engine

public interface IVideoPresenter
{
    VideoSurfaceId CreateSurface();                            // adds a composition visual below the swapchain
    void BindSurfaceHandle(VideoSurfaceId id, nuint dcompSurfaceHandle);   // surface-handoff + DRM attach point
    void Place(VideoSurfaceId id, in RectPx deviceRect, float opacity, int z); // off-loop transform poke
    void SetVisible(VideoSurfaceId id, bool visible);
    void Destroy(VideoSurfaceId id);
    void Commit();                                             // flush queued mutations in one compositor Commit (phase 11)
}
```

`FluentGpu.Windows` Pal/ → a Windows.UI.Composition sprite (as-built `FluentGpu.Windows/Pal/CompositionVideoPresenter.cs`,
`src/FluentGpu.Engine/Seams/Pal/IVideoPresenter.cs`: its surface brush, Stretch = Fill, stretches the swap chain's current buffer to
the placed rect, on the window's own non-topmost `DesktopWindowTarget` beneath the UI's DComp target; the DirectComposition presenter
that scaled by a declared content size was deleted on 2026-11-11) whose content is an external DirectComposition surface
**handle** the app's video backend produces (native in-process PlayReady CDM / clear `IMFMediaEngineEx`
windowless-swapchain). **`BindSurfaceHandle` is the surface-handoff seam** — an external owner creates the
handle (`DCompositionCreateSurfaceHandle` / `GetVideoSwapchainHandle`) and the Windows impl wraps it via
`ICompositorInterop::CreateCompositionSurfaceForHandle`; it is also the **single DRM attach point** (a PROTECTED handle
changes nothing else in the seam). Supersedes the earlier `GetMediaPlayerSink` sink-pull shape
<!-- canon-allow: names the superseded seam method on purpose -->. FluentGpu records only `DrawVideoCmd` (the
hole-punch) and pokes `Place`. **The heaviest continuous work is off our thread by construction** — this is the
one surface where single-thread v1 is an advantage: video composites on the OS compositor thread independent of
our loop.

- `VideoSurfaceRegistry` (`FluentGpu.Media`, portable) arbitrates a single surface by priority
  (theatre > PiP > sidebar); atomic handoff = no black frame.
- **Two-clock tear fix:** PiP drag moves the DComp child via `Place` **with the UI swapchain's hole presented
  on the same phase-11 frame turn as its DComp `Commit`**. The retained-tile composite redraws the whole back buffer
  and re-punches every hole every presented frame (`gpu-renderer.md` §7.3), so no damage-inflation rule exists.
- macOS: `AVPlayerLayer`/`CALayer` sibling under the `CAMetalLayer`.

13-phase: P11 `IVideoPresenter.Place` + the swapchain's hole on one frame turn; P8 emits the
hole-punch quads; no video pixel work, no relayout, ever on our thread.

---

## 8. NEW PAL seams: system colors, backdrop, virtual memory, image codec

### 8.1 `ISystemColors` (T1 live theming — UI thread read)

```csharp
public interface ISystemColors
{
    uint Epoch { get; }                          // bumped on WM_SETTINGCHANGE("ImmersiveColorSet")
    SystemColorSnapshot Snapshot { get; }        // fat (~112B) by-value: accent, HC palette, dark/light
    bool IsHighContrast { get; }
}
```
`FluentGpu.Windows` Pal/ reads `HKCU\…\Personalize` + `SPI_GETHIGHCONTRAST` + accent registry once at startup and
per `WM_SETTINGCHANGE`, bumping `Epoch`. The reactive context is **`Context<uint>` over `Epoch`**
(DepKey-projectable, boxless) — NOT `Context<SystemColorSnapshot>` (a 112B struct cannot project into a
16B `DepKey`; that would box). `UseSystemColors()` reads the fat snapshot by value from the stable
instance; the re-render trigger is the Epoch context change. Flow reuses the existing
`WM_SETTINGCHANGE → ThemeChanged WindowEvent → dirty-everything` path. HC bypasses the album-art
palette → `sys.HcHotlight`. macOS → `NSAppearance`/HC colors.

### 8.2 `IBackdropSource` (window Mica / Acrylic — PAL, not our pixels)

```csharp
public enum HostBackdropKind : byte { None, Mica, MicaAlt, Acrylic }
public interface IBackdropSource
{
    void SetWindowBackdrop(NativeHandle window, HostBackdropKind kind, ColorF tint);
}
```
`FluentGpu.Windows` Pal/ → `DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE)` and/or a DComp backdrop **sibling
visual below** our swapchain visual. Our root clears transparent (premul-0); DWM composes Mica through.
HC → `None` + opaque fill. macOS → `NSVisualEffectView`. **In-app Acrylic** (toast/add-to-playlist over
content) is NOT this seam — it is the renderer's composite-time `Backdrop` item (a mini-composite of the retained
tiles beneath → dual-Kawase blur → tint; `gpu-renderer.md` §13.1e).

### 8.3 `IVirtualMemory` (backs `ChunkedArena` — `foundations.md` §6 supersede)

```csharp
public interface IVirtualMemory
{
    nint Reserve(nuint bytes);                   // reserve address space, no commit
    void Commit(nint addr, nuint bytes);         // commit pages (O(1) add-chunk, addresses stable)
    void Decommit(nint addr, nuint bytes);       // EWMA high-water reclaim
    void Release(nint addr);
}
```
`FluentGpu.Windows` Pal/ → `VirtualAlloc(MEM_RESERVE)` / `VirtualAlloc(MEM_COMMIT)` / `VirtualFree`. macOS →
`mmap(PROT_NONE)` + `mmap(MAP_FIXED)` / `madvise(MADV_FREE)`. Supersedes the single-buffer per-frame
arena with the segmented `ChunkedArena` (reserve-then-commit, native-backed, no copy, **no LOH cliff**,
GC never sees it). A **native high-water counter — NOT the GC byte tripwire — gates chunk growth** (the
GC API cannot see `VirtualAlloc`'d memory). System-OOM on `Commit` is fatal (clean exception, not
corruption). Used by every arena: DrawList arenas (render-private, ≥3-deep), layout/LIS scratch.

### 8.4 `IImageCodec` (worker-thread decode → CPU bytes; no GPU readback)

```csharp
public interface IImageCodec
{
    bool Decode(ReadOnlySpan<byte> source, int targetBucketPx, Span<byte> dstBgra,
                out ushort naturalW, out ushort naturalH);   // constrained-decode to bucket
    bool TryDownsample16x16(ReadOnlySpan<byte> source, Span<byte> dst256);  // palette-extraction feed
}
```
Leaf `FluentGpu.Windows` (Wic/ folder) (WIC: `IWICImagingFactory` → `CreateDecoderFromStream` → `IWICBitmapScaler`
constrained to the bucket → `CopyPixels` into a **recycled CPU staging slab**). Runs entirely on the
**worker pool** (`hardened-v1-plan.md` §2.1) — pure function over immutable bytes, results by handle,
touches no SceneStore/RhiTable/fence. Palette extraction (`FluentGpu.Theme`) consumes the worker's CPU
staging block (or the optional 16×16 downsample) — **no GPU `ReadbackImage`** (a readback is a UI/render-
thread device stall and unnecessary since the decoder holds the pixels). macOS → ImageIO/`CGImageSource`.

### 8.5 `IPlatformLocale` (current-culture OS fact — UI thread read, versioned external-store shape)

```csharp
public enum MeasurementSystem : byte { Metric = 0, UsCustomary = 1 }

public readonly struct LocaleSnapshot                // fat by-value; re-read on demand, never put in a context
{
    public readonly StringId CurrentBcp47;           // culture name, e.g. "de-DE"; interned; feeds text.md TextLayoutRequest.locale
    public readonly char     DecimalSeparator;       // edge formatting (text.md / dsl-aot consume)
    public readonly char     GroupSeparator;
    public readonly DayOfWeek FirstDayOfWeek;
    public readonly MeasurementSystem Measurement;
    public readonly bool     IsRtlDefault;           // UI default reading order for the culture
}

public interface IPlatformLocale                     // modeled EXACTLY on ISystemColors (§8.1): Epoch + fat snapshot
{
    uint           Epoch       { get; }              // bumped on WM_SETTINGCHANGE (locale/region change)
    LocaleSnapshot GetSnapshot();                    // current-culture fact by value
}
```
`FluentGpu.Windows` Pal/ reads `GetUserDefaultLocaleName` + the regional `GetLocaleInfoEx` formatting fields once at
startup and per `WM_SETTINGCHANGE`, bumping `Epoch`. Like `ISystemColors`, the reactive context is
**`Context<uint>` over `Epoch`** (DepKey-projectable, boxless) — consumers subscribe to the Epoch and re-read
the fat `LocaleSnapshot` on demand; a fat `CultureInfo`/snapshot is **never** placed in a context (it would
box). This is a **versioned external-store-shaped seam** (`threading-render-seam.md` §12bis
`IExternalStore<TSnapshot>` shape, same as `ISystemColors`). `text.md`/`dsl-aot` consume it for edge
formatting + the baked-culture pick. **macOS:** `Pal.Cocoa` mirrors it via `NSLocale` (and the
`NSCurrentLocaleDidChangeNotification`); the formatter + baked blobs stay portable.

---

## 9. Thread-confinement & zero-alloc summary (which thread owns what)

| State / resource | Owning thread | Why safe |
|---|---|---|
| HWND, WndProc, GCHandle-in-USERDATA, DPI, `InputEventRing` writer | **UI** | input-coupled; OS calls WndProc on the creating thread |
| `ISystemColors`/`IBackdropSource` reads | **UI** | OS-state reads; no GPU device touch |
| Every `ComPtr`, `RhiHandleTable`, PSO cache, fence, deferred-delete ring | **RENDER** | single-writer refcount (confinement); `hardened-v1-plan.md` §2.1 |
| Swapchain, DComp tree, `IVideoPresenter` visuals, `Present` | **RENDER** | DComp/DXGI device-affine |
| `UploadRing`, `TextureStagingRing`, `TexturePool` | **RENDER** | mapped GPU heaps; fence-gated reset |
| `IImageCodec` decode + palette extraction | **WORKER** | pure fn over immutable bytes → CPU staging by handle |
| `ChunkedArena` / `IVirtualMemory` | UI for UI arenas; RENDER for DrawList arenas | each arena single-writer |
| device-lost word, present-ack seq, resize request | cross-thread single aligned words | `Volatile` both-directions; the only lock-free seam besides `SceneFrame` |

Zero per-frame managed allocation on phases 6–13: `Present`/`SubmitDrawList`/`CopyBufferToTexture` take
spans + handles + POD; the staging/upload rings and texture pool are pre-allocated and recycled;
`CreateTexture`/`CreateBuffer`/`CreatePipeline` are **cold-path only** (startup + pool growth +
device-lost rebuild). The only permitted per-frame GC is freshly-captured user closures at the edge
(phases 2/4). `ComPtr` is Move-only across the seam; nothing on the hot path uses ComWrappers.

---

## 10. Failure / edge cases

- **Device-lost mid-frame:** §6 — render thread aborts the frame, sets the word, rebuilds from CPU
  state. UI never touches a stale ComPtr.
- **Swapchain `ResizeBuffers` fails / 0-area window:** clamp to 1×1, skip present while minimized;
  re-`Place` video on restore.
- **Staging-ring exhaustion in one frame:** the two-lane byte budget (§4.3) caps uploads; overflow rolls
  to next frame (cross-fade hides the late thumb). Never a synchronous device stall.
- **Texture-pool exhaustion:** cold-path `CreateTexture` grows the bucket pool (one-time hitch),
  budget-capped; under hard budget the residency manager evicts LRU first.
- **DComp `Commit` storm:** `Commit` only when a visual prop changed (`compositionDirty`) — a pure
  scrubber redraw within the same swapchain visual does NOT `Commit`.
- **PerMonitorV2 straddle / monitor-DPI change:** `WM_DPICHANGED` snaps to one `Scale`, bumps
  `ConfigVersion`, forces relayout; back buffer resizes only on a client-size change. The app-zoom factor is
  re-folded into the new effective `Scale` (§1.2) — a monitor hop never resets zoom.
- **Occlusion / RDP / WARP:** test-present throttle; WARP adapter is the fallback and the headless test
  path. AA goldens use a perceptual tolerance vs hardware (WARP is not bit-identical).
- **Video surface lost (external decoder dies):** `IVideoPresenter.SetVisible(false)`, fall back to the
  poster/art lower layer (`DrawVideoCmd.PosterBlur`); `VideoReady` drives the crossfade back.
- **Two-clock PiP tear:** the `Place` move and the swapchain hole-punch land on the same phase-11 frame turn
  (§7).
- **OOM on `IVirtualMemory.Commit`:** clean fatal exception (not corruption); native high-water gates
  growth before this in normal operation.

---

## 11. Cross-platform (macOS) boundary

| Seam | macOS leaf | Maps from Windows |
|---|---|---|
| `IPlatformApp/Window/AppLoop` (`Pal.Cocoa`) | `NSWindow`/`NSView`, `CVDisplayLink`, `NSEvent`→ring, `NativeHandle{NsView}` | HWND/WM_*/PerMonitorV2 |
| `IGpuDevice/ISwapchain/ICommandEncoder` (`Rhi.Metal`) | `MTLDevice/CommandQueue/RenderPipelineState`, `CAMetalLayer`, `id<CAMetalDrawable>`=`CurrentBackBuffer`, `MTLRenderPassDescriptor`=`RenderPassDesc`, `MTLBlit copyFromBuffer:toTexture:`=`CopyBufferToTexture` | D3D12/DXGI flip + DComp |
| present compose | `CALayer` tree: `CAMetalLayer` + sibling video/backdrop layers (z-ordered) | multi-visual DComp tree |
| `IVideoPresenter` | `AVPlayerLayer`/`CALayer` sibling | DComp child visual |
| `ISystemColors` | `NSAppearance` / HC colors | `WM_SETTINGCHANGE` accent/HC |
| `IPlatformLocale` | `NSLocale` + `NSCurrentLocaleDidChangeNotification` | `GetUserDefaultLocaleName`/`GetLocaleInfoEx` + `WM_SETTINGCHANGE` |
| `IPlatformWindow.SetCursor`/`RegisterCustomCursor` | `NSCursor.set()`/`addCursorRect` | `SetCursor`/`LoadCursor`, `WM_SETCURSOR` |
| `IBackdropSource` | `NSVisualEffectView` | Mica via DWM/DComp |
| `IVirtualMemory` | `mmap`/`madvise` | `VirtualAlloc`/`VirtualFree` |
| `IImageCodec` | ImageIO/`CGImageSource` | WIC |
| Color | `CAMetalLayer.colorspace` (linear); atlas+linear-blend invariant maps cleanly | UNORM buffer + `_UNORM_SRGB` RTV + DComp PREMULTIPLIED |

**Must NOT leak above the seam:** `HWND/NSWindow/HRESULT/NSError/ComPtr/id<...>/ID3D12*/MTL*/IDXGI*/
IDComposition*/CAMetalLayer/WM_*/NSEvent`. Above sees only `Size2/Scale/PointPx`, opaque `NativeHandle`,
POD `InputEvent`/`WindowEvent`, the DrawList POD stream, generational handles, POD RHI descs,
`ISwapchain.Present`. The D2D1 fallback (`IEffectRunner`) is a Windows-only crutch and carries a
per-primitive Metal-milestone debt list (`hardened-v1-plan.md` §4.3).

---

## Changed vs the original synthesis

Amendments folded into this subsystem (each traceable to a cross-cutting doc):

1. **Render thread owns every ComPtr / swapchain / fence / heaps; UI thread touches zero COM.** Window +
   pump stay on the UI thread; device + present move to the render thread. (`hardened-v1-plan.md` §2.1,
   §4.1) — supersedes `architecture-spec.md` §6's "single UI/render thread"; v1 still ships single-thread
   first via `QUARANTINE=0`.
2. **Device-lost detected on the render thread (synchronous HRESULT primary), marshaled to UI by a single
   `Volatile` word + `WindowEvent`; OS-wait-thread backstop touches no ComPtr.** (`architecture-spec.md`
   §5.1 + `hardened-v1-plan.md` §2.3) — was an undifferentiated UI-thread concern.
3. **`ICommandEncoder.CopyBufferToTexture` + a dedicated MB-sized texture-staging ring + a startup
   per-bucket texture pool — NEW.** Texture upload no longer (incorrectly) rides the instance `UploadRing`;
   `CreateTexture` never runs in phases 6–13. (`app-requirements-waveemusic.md` §3.1/§5)
4. **Multi-visual DComp present-tree** (UI swapchain z-above a video child visual) + the **transparent
   premultiplied-0 hole-punch** clear protocol for `DrawVideoCmd.Dst`, replacing the single-visual §5.1
   present path. `DrawVideoCmd` sortkey orders the alpha-punch below all chrome.
   (`app-requirements-waveemusic.md` §3.4)
5. **Five NEW PAL seams:** `ISystemColors` (accent+HC+`Epoch`, reactive via `Context<uint>` not a fat
   struct), `IBackdropSource` (Mica/Acrylic), `IVideoPresenter` (POD `VideoSurfaceId`, DComp sibling),
   `IVirtualMemory` (reserve/commit backing `ChunkedArena`, native high-water gated — supersedes the
   single-buffer arena, `foundations.md` §6), `IImageCodec` (WIC leaf, worker-thread decode, no GPU
   readback). (`app-requirements-waveemusic.md` §5, `architecture-spec.md` §4.7)
6. **Resize CPU-waits only this swapchain's in-flight fences, not device-wide `WaitIdle`** — other windows
   on the shared device keep rendering. (`architecture-spec.md` §5.1)
7. **COM is generated-and-gated:** hot path (cmd-list/queue/`Present`/DComp) = GENERATED hand-vtable
   `calli` from a harvested `*.comabi.json` (no human-typed slot); cold (UIA/TSF/OLE/DWrite-setup) =
   `[GeneratedComInterface]`/`[GeneratedComClass]`; flat C exports = `[LibraryImport]`; no ComWrappers on
   the hot path; `ComPtr` render-thread-confined + Move-only across the seam.
   (`dotnet10-csharp14-zero-alloc.md` §4, `hardened-v1-plan.md` §4.2)
8. **Buffer `BGRA8_UNORM` / RTV `BGRA8_UNORM_SRGB` split, single-sampled back buffer, `ResolveTexture`
   for opt-in MSAA in linear, premultiplied output** — the COLOR contract folded as a hard
   present-creation requirement. (`architecture-spec.md` §4.7/§5.1)
9. **`HandleTable` pointer-bearing slabs use a separate `int[] _next` free-link** (not the
   intrusive-first-4-bytes trick, which stomps `ComPtr.ptr_`); `Free` disposes before slot reclaim.
   (`foundations.md` §4.2 BLOCKER)
10. **Input crosses as a POD `InputEventRing`, not C# events; present targets as POD `NativeHandle`** —
    the one `object`-typed seam field is eliminated. (`architecture-spec.md` §4.7)
