using System.Globalization;
using FluentGpu.Foundation;
using FluentGpu.Media;
using FluentGpu.Reconciler;
using FluentGpu.Signals;

namespace FluentGpu.Hosting;

/// <summary>The small-image atlas re-validation arms (<see cref="EngineSwitches.ImageAtlas"/>).</summary>
public enum ImageAtlasExperiment : byte
{
    /// <summary>Today's behaviour.</summary>
    Default = 0,
    /// <summary>UMA: pack thumbnails of up to 128 px into GPU-copied simultaneous-access pages.</summary>
    GpuCopy = 1,
    /// <summary>UMA: as <see cref="GpuCopy"/>, with the 256 px bucket packed too on 2048 px pages.</summary>
    GpuCopy256 = 2,
    /// <summary>Log the ROW_MAJOR / standard-swizzle capability bits and create variants once.</summary>
    RowMajorProbe = 3,
}

/// <summary>
/// The engine's runtime diagnostic toggles — plain static state, set in code (a host, a probe, a Diagnostics page) or
/// from the hosting process's command line through <see cref="Apply(ReadOnlySpan{string})"/>. There are NO environment
/// variable switches in the engine: an ambient variable silently changes a run nobody can see the cause of, while a
/// command-line flag is on the launch line of the process it changes. <c>FluentApp</c> applies its own process's
/// arguments once, before the window exists, so every FluentApp host (the gallery, Wavee, the benches) accepts:
/// <code>--fg name[,name...]</code> (or <c>--fg=name,...</c>), with names
/// <list type="bullet">
/// <item><c>diag</c> — engine <see cref="Diag"/> on (compiled-in builds) with its sink on stderr, plus the boot trace.</item>
/// <item><c>fps</c> — the periodic <c>[fps]</c> line.</item>
/// <item><c>pace</c> — every 1 Hz <c>[render.pace]</c> window, not only the anomalous ones.</item>
/// <item><c>alloc</c> / <c>alloc-types</c> — per-segment allocation probes / the process-global allocation-type listener.</item>
/// <item><c>mem</c> or <c>mem=N</c> — interval memory census every N seconds (default 5).</item>
/// <item><c>resize</c>, <c>motion</c>, <c>layout</c>, <c>layout-overflow</c>, <c>layout-verify</c> — their printouts.</item>
/// <item><c>render</c> — the render-budget tripwire (<see cref="RenderBudget"/>) and the device's submitted-area census.</item>
/// <item><c>img=FILTER</c> — narrow the image-cache trace (a <c>diag</c> run) to sources containing FILTER.</item>
/// <item><c>d3d-mem</c> — per-resource D3D12 allocation lines. <c>nc</c> — the non-client hit-test trace.</item>
/// <item><c>dump=MODE</c> — the one-shot scene dump.</item>
/// <item><c>shelf</c>, <c>morph</c> — the paged-shelf / connected-animation traces.</item>
/// <item><c>hidden=SHALLOW[:COVER[:DEEP[:HOLD]]]</c> (terms positional or named <c>shallow= cover= deep= hold=</c>) — park time in ms (or <c>max</c> = never) before a hidden window releases its memory:
/// SHALLOW for a minimized / tray-hidden window (default 2000), COVER for one only covered by another window (default 30000), DEEP for how long a minimized / tray-hidden one waits before the image textures go too (default 300000; never for a covered window), HOLD the longest ms a Deep restore holds its first frame (default 200, 0 = none); see <see cref="HiddenMemoryBudget"/>.</item>
/// <item><c>img-atlas=gpucopy|gpucopy256|rowmajor-probe</c>, <c>img-placed=256</c> — default-off re-validation arms for the UMA small-image
/// atlas (see <see cref="ImageAtlas"/> and <see cref="ImagePlaced256Query"/>).</item>
/// <item><c>no-guards</c> — the default-on DEBUG guards (BindContract, BackwardsWriteGuard, one-surface-per-player)
/// off, for a measurement that must not pay their per-write scans. <c>guards-throw</c> — every guard throws.</item>
/// <item><c>device-lost=N</c> — inject a device loss at frame N (the recovery path's test arm).</item>
/// <item><c>dxgi-lost=N</c> — once the main window has submitted N frames, the next swap chain buffer reallocation (resize the
/// window, or a popup) reports DXGI_ERROR_DEVICE_REMOVED while the D3D12 device stays healthy: the loss only DXGI reports (the
/// adapter that drives the display replaced under a live render device), which <c>device-lost</c>'s real removal never produces.
/// One shot (the recovery path's second test arm).</item>
/// <item><c>opaque</c> — an opaque HWND swapchain instead of the DWM Mica composition (A/B arm).</item>
/// <item><c>no-precise-wait</c> — the frame wait falls back from the high-resolution waitable timer.</item>
/// <item><c>no-vsync</c> — present at sync-interval 0 (diagnose present cap vs frame cost).</item>
/// <item><c>present-nowait</c> — a detached pop-out presents with DXGI_PRESENT_DO_NOT_WAIT and re-presents a refused frame on
/// a later turn instead of ever blocking the shared render thread in Present (A/B arm, default off).</item>
/// <item><c>backdrop-plane</c> — the full-window low-resolution backdrop on its own DComp plane below the UI (a measurement spike, default off).</item>
/// <item><c>gpu-timing</c> — start with the pass-granular GPU timeline on (<c>AppHost.GpuPassTimingEnabled</c>, the
/// same runtime toggle the Wavee Diagnostics "Tiles" card flips).</item>
/// <item><c>playready-sl2000</c> — the protected runtime never probes hardware PlayReady SL3000 (the <c>.3000</c> key system with a
/// "3000" video capability) and asks for the software SL2000 CDM it always did. Without it the runtime probes SL3000 and falls back to
/// SL2000 when the machine cannot grant it, and logs the negotiated level (F022; default off = probe on).</item>
/// <item><c>protected-keeper=off|launch|runtime|auto</c> — the protected composition keeper's A/B arm
/// (<see cref="FluentGpu.Media.ProtectedKeeperPolicy"/>): never, armed with the main window's first present, armed at this run's first
/// SL3000 negotiation, or the default lifetime (launch on an adapter a previous run negotiated SL3000 on, else at the negotiation).</item>
/// <item><c>ledger</c> or <c>ledger=PATH</c> — the per-frame <see cref="FrameLedger"/> on from the first frame (CPU, memory and GPU
/// for every frame); with a PATH, FluentApp writes the binary dump there and one CSV per stream beside it when the window closes.</item>
/// <item><c>group-repair-validate</c> — every unblurred group surface the composite repairs in place (only the rects that
/// changed redrawn) is also rendered whole into a second surface and the two are read back and compared at the next composite:
/// a <c>[group-repair]</c> line (<see cref="Diag.Line"/>: stderr with <c>diag</c>, else the host's sink) on every mismatch and a
/// running census every 600 checks (a validation arm: a GPU readback and a wait per checked repair).</item>
/// <item><c>test-input</c> — a window accepts the private registered message <c>FluentGpu.TestInput</c> (kind + client px in
/// wParam/lParam, see <c>Win32TestInput</c>) and turns it into the pointer events <c>WM_POINTER*</c> would, so an out-of-process
/// e2e driver can hover, click, drag and wheel without the physical mouse (default off).</item>
/// <item><c>shot-window=PATH</c> — capture the COMPOSED window (Mica/acrylic, the DWM frame, the video visuals: what the
/// user sees, unlike <c>--screenshot</c>'s swapchain readback) to a PNG at PATH, <c>shot-delay</c> ms (default 1500) after the
/// first presented frame; <c>shot-delay=MS</c> sets that delay; <c>shot-exit</c> ends the run after the capture. PATH cannot
/// contain a comma (the list separator). See <c>FluentApp.CaptureWindowPng</c>.</item>
/// <item><c>anim-scale=F</c> — a capture/inspection tool: the host scales every frame delta the animation clock advances by
/// (<see cref="AnimScale"/>; 0.5 = every engine animation, spring and layout transition takes twice as long, each frame still
/// one the engine really rendered). Media clocks and wall-clock timers are not scaled. Default 1 (no change).</item>
/// </list>
/// <item><c>no-partial-raster</c> — every invalid retained tile re-rasters whole (the sub-tile damage A/B arm,
/// <see cref="FluentGpu.Render.Tiles.TileDamage"/>). <c>damage-validate</c> — the backend re-rasters every partially
/// rastered tile whole into a shadow surface and compares the bytes (a mismatch is logged). <c>damage-log</c> — one line
/// per scheduled tile raster (slice, extent, reason, damage). <c>no-precise-present</c> — the partial-present diff dirties a
/// re-rastered tile's whole placement and takes the whole frame on an item-structure change (the pre-damage behaviour,
/// the A/B arm). <c>present-validate</c> — every primary composite is shadow-composited whole and compared with the back
/// buffer, and every Present1's dirty rects are checked against what changed since the last presented frame.
/// <c>present-structure-diff</c> — an item-structure change is diffed instead of taking the whole frame (investigation).
/// <c>pp-coverage=X</c> — the repaint share of the window from which the composite takes the whole-frame route (default 0.45;
/// investigation). <c>no-cover-start</c> — a repaint rect inside an opaque occluder clears and composites every item there
/// instead of starting at the occluder (the A/B arm). <c>no-zero-cull</c> — the D3D12 decoder draws ops whose effective alpha
/// is exactly 0 instead of skipping them (the A/B arm). <c>no-clear-fold</c> — a whole-frame composite clears to the frame's colour
/// and draws a window-covering ground fill instead of folding it into the clear (the A/B arm).
/// <c>no-partial-keep</c> — a slice with a dirty nested slice re-walks whole instead of keeping its own arena and walking only
/// the nested one (the A/B arm, <c>SceneRecorder.PartialKeep.cs</c>). <c>rewalk-validate</c> — every partial keep is re-walked
/// instead and checked: the bytes it would have kept, the inputs it would have re-entered with, the offsets it would have used.
/// <c>capture-selfcheck</c> — the DEBUG capture self-check on (off by default: one check re-captures the whole scene): the first
/// incremental capture of a streak and then every Nth is re-derived from scratch and compared, and every 16th elided publication.
/// <c>capture-validate</c> — every incremental scene capture is re-derived from scratch and compared column by column (the
/// self-check on every capture instead of every Nth; a summary line every 2 s). <c>no-ledgered-capture</c> — an
/// incremental capture always re-walks the reachable tree instead of copying only the ledgered rows when the tree's topology
/// is unchanged (the A/B arm, <c>SceneRecordingSnapshot.TryCaptureLedgered</c>).
/// <c>shape-census</c> — every text layout engine reports its shape-cache hits and misses (first-ever / already shaped by
/// another engine / re-shaped after its own eviction), shaping and re-wrap time and retained bytes every 5 s (diagnostic).
/// <c>shape-validate</c> — every shape-store hit is laid out again with a real shape and compared glyph by glyph (diagnostic).
/// <c>measure-census</c> — every real measure classified against the node's earlier ones in the frame (first / same width again /
/// new width by its distance), by phase, node kind and solve kind, every 5 s (diagnostic).
/// <c>no-measure-flat</c> — a re-measure inside the node's measure-validity interval descends anyway (the A/B arm of C1).
/// <c>measure-flat-ring</c> — the cross-pass ring also answers offers inside its slot's interval (experimental: unsound while
/// unmarked layout-input writers exist).
/// <c>measure-flat-validate</c> — every offer a measure-validity interval would answer is measured for real and compared (diagnostic).
/// <c>no-shape-prefetch</c> — first-visit text shapes inside its measure on the UI thread instead of on the shaping workers (the A/B arm).
/// <c>warp</c> — the D3D12 device runs on the WARP software adapter (a validator run off the hardware driver).
/// <c>raw-phase</c> — a slice under a composited transition layer rasters at its raw float placement even when that is a
/// whole pixel up to float noise (<c>SliceRecorder.FractionalPx</c>; the A/B arm). <c>phase-validate</c> — every composited
/// tile whose placement was snapped is re-rastered at the raw phase into a shadow surface and compared.
/// <c>no-op-footprints</c> — a tile replay decodes every op of its segment instead of skipping the primitives whose
/// footprint misses the tile (the A/B arm). <c>footprint-validate</c> — composited tiles are re-rastered without the skip
/// into a shadow surface and compared. <c>no-defer-geometry</c> — a non-visible tile of a slice whose geometry is moving
/// rasters every turn as before (the A/B arm of <c>SliceTable.DeferMovingGeometry</c>). <c>box-fade-test</c> — the edge-fade
/// distribution test compares item footprint boxes only, without the per-op refinement (the A/B arm). <c>group-fades</c> —
/// every edge fade composites through its group surface (the reference of the distribution's equivalence check).
/// <c>ink-validate</c> — every replayed glyph run's quads are checked against the glyph ink extent the fade distribution test
/// read for it (<c>GlyphInk</c>; breaches are logged). <c>committed-tiles</c> — one committed texture per tile surface instead of
/// placed resources in pooled heaps (the A/B arm of <see cref="FluentGpu.Render.Tiles.TileMemory.PlacedTiles"/>).
/// <c>heap-probe</c> — time committed / heap / placed creates and releases once at device init. <c>heap-log</c> — a line per
/// tile heap create / release. <c>pixel-slides</c> — a sliding transition layer re-rasters its members at their exact phase
/// every frame instead of compositing its group surface bilinearly (the A/B arm of the slide groups).
/// <c>no-window-sync</c> — a full-screen toggle changes the window at once instead of holding the window change for the first
/// frame presented at the new size (the A/B arm).</item>
/// Unknown names are reported once on stderr and ignored.
/// </summary>
public static class EngineSwitches
{
    public static bool DiagConsole;
    public static bool FpsLog;
    /// <summary>Print every <c>[render.pace]</c> window (<c>--fg pace</c>); by default only anomalous ones are printed.</summary>
    /// <summary><c>--fg sub-split</c>: a <c>[sub.split]</c> line on stderr every 256 composite submits, the mean CPU microseconds of
    /// each phase of the device's submit (D3D12Device.SubmitSplit.cs).</summary>
    /// <summary><c>--fg scroll-pose-mark-all</c>: the render-side scroll poser marks every non-transform effect row it reports
    /// changed (every row of each newly adopted publication), as before the same-value test (the A/B reference arm of
    /// SnapshotScrollPoseSink).</summary>
    public static bool ScrollPoseMarkAll;
    /// <summary><c>--fg pose-trail-all</c>: a render-owned animation row that re-poses an unchanged value lays its dirty trail
    /// on every tick, as before (its slice re-walks on every recorded turn): the A/B reference arm.</summary>
    public static bool PoseTrailAll;
    /// <summary><c>--fg pose-content-all</c>: a render-owned pose that only moves / scales / rotates its node marks it
    /// content-dirty, as before (a slice root recorded pose-free re-walks on every pose tick): the A/B reference arm.</summary>
    public static bool PoseContentAll;
    public static bool SubmitSplit;
    /// <summary><c>--fg backdrop-plane</c>: a measurement spike, default off. The stage's full-window low-resolution backdrop item
    /// is presented on its own small opaque DComp plane below the UI (D3D12Device.BackdropPlane.cs) and the UI back buffer writes
    /// it transparent, so it no longer dirties the UI frame every turn. Read every composite.</summary>
    public static bool BackdropPlane;
    public static bool PaceLog;
    public static bool AllocDiag;
    public static bool AllocTypes;
    /// <summary>Interval memory census period in seconds; 0 = off.</summary>
    public static int MemDiagSeconds;
    public static bool ResizeDiag;
    public static bool MotionDiag;
    /// <summary><c>--fg dissolve-ui-clock</c>: the theme dissolve on the UI thread's clock from the thaw call (before audit PERF r3 MOTION
    /// M1), for an owner A/B of the feel. Default off: the render thread's present-time clock, t = 0 on the first presented frame.</summary>
    public static bool DissolveUiClock;
    public static bool LayoutDiag;
    public static bool LayoutOverflow;
    public static bool LayoutVerify;
    public static bool RenderDiag;
    /// <summary>Image-cache trace source filter (null = trace every source while <see cref="Diag"/> is on).</summary>
    public static string? ImageTrace;
    public static bool D3DMemLog;
    public static bool NcDiag;
    /// <summary>Accept the <c>FluentGpu.TestInput</c> window message (<c>--fg test-input</c>); read once when the first window is created.</summary>
    public static bool TestInput;
    /// <summary>One-shot scene dump mode (null = off).</summary>
    public static string? SceneDump;
    public static bool ShelfLog;
    public static bool MorphLog;
    /// <summary>Inject a device loss at this frame ordinal (-1 = never).</summary>
    public static int ForceDeviceLostAtFrame = -1;
    /// <summary><c>--fg dxgi-lost=N</c>: once the primary target has submitted this many frames, the backend answers ONE swap chain
    /// buffer reallocation with DXGI_ERROR_DEVICE_REMOVED and leaves the device healthy (-1 = never). The fault arm for a loss that
    /// only DXGI reports; <see cref="ForceDeviceLostAtFrame"/> removes the device itself, which is a different path.</summary>
    public static int ForceDxgiLostAtFrame = -1;
    public static bool OpaqueWindow;
    /// <summary>High-resolution waitable-timer frame waits (default on).</summary>
    public static bool PreciseWait = true;
    /// <summary>A full-screen toggle holds the window's style + rect change until the render thread presents the first frame at
    /// the new client size, so DWM gets both in one refresh (default on; <c>--fg no-window-sync</c> changes the window at once).</summary>
    public static bool WindowSizeSync = true;
    /// <summary>Present at sync-interval 0 (+ ALLOW_TEARING) instead of 1.</summary>
    public static bool NoVsync;
    /// <summary>Start the host with its pass-granular GPU timeline on.</summary>
    public static bool GpuPassTiming;
    /// <summary>Non-blocking secondary present (F085, <c>--fg present-nowait</c>): a detached pop-out's Present carries
    /// DXGI_PRESENT_DO_NOT_WAIT, and a frame DXGI refuses (DXGI_ERROR_WAS_STILL_DRAWING) stays owed and is re-presented on a
    /// later turn - the shared render thread never waits inside a secondary window's Present. A HYPOTHESIS arm, default off:
    /// the child's present slot is already probed without waiting (F090), so the default is decided by PresentMon
    /// (MsBetweenDisplayChange) on both HWNDs with the pop-out playing, not by this flag's existence.</summary>
    public static bool NonBlockingSecondaryPresent;

    /// <summary>Skip the PlayReady SL3000 probe (F022, <c>--fg playready-sl2000</c>): the protected runtime's CDM is the software SL2000 request
    /// it has always made. The default (false) probes the hardware key system first - SL3000 is used only where the machine grants it,
    /// otherwise the runtime falls back to SL2000 - and the negotiated level is logged once per runtime. Read once, when the native runtime
    /// is created: set it (the command line) before the first protected open.</summary>
    public static bool ForcePlayReadySl2000;

    /// <summary>Re-validation arms for the small-image atlas on a unified-memory (Adreno) adapter (<c>--fg img-atlas=VALUE</c>), all
    /// default off and read once when the image store is created: set them (the command line) before the window exists.
    /// <list type="bullet">
    /// <item><c>gpucopy</c> - thumbnails of up to 128 px pack into DEFAULT-heap simultaneous-access pages written by
    /// <c>CopyTextureRegion</c> on a COPY queue (the discrete path) instead of private CPU-written textures. The page is COMMON for
    /// life, promoted and decayed by the copy queue, never explicitly barriered. It has never run on the Adreno: the recorded hang
    /// (adreno-hang-fixes.md M1) was a vendor-acknowledged UMD defect in the UBWC / layout-transition path under a
    /// texture-upload-then-sample cadence, and this is the test of whether a simultaneous-access page (which most drivers
    /// keep uncompressed) avoids it. Soak it before believing anything.</item>
    /// <item><c>gpucopy256</c> - as <c>gpucopy</c> with the 256 px bucket packed too, on 2048 px pages (7x7 cells of 256). Pages only,
    /// never pool textures (those are not simultaneous-access). Every packed bucket then lives on 2048 px pages, so 64/128 px numbers
    /// are not comparable with <c>gpucopy</c>'s. Saves descriptors and resources, NOT bytes: 49 cells per 16 MiB page
    /// against 320 KiB per private texture.</item>
    /// <item><c>rowmajor-probe</c> - log the ROW_MAJOR capability bits (<c>CrossAdapterRowMajorTextureSupported</c>,
    /// <c>StandardSwizzle64KBSupported</c>) and the outcome of a few ROW_MAJOR / standard-swizzle create variants once at device creation.</item>
    /// </list></summary>
    public static ImageAtlasExperiment ImageAtlas;

    /// <summary><c>--fg img-placed=256</c>: log (once, at device creation) the <c>GetResourceAllocationInfo</c> sizes of a 256 px
    /// BGRA texture at alignments 0 / 4 KiB / 64 KiB and of 1, 8 and 16 of them in one call - whether the driver's per-texture
    /// padding is per resource or per heap, i.e whether a placed-heap bucket for 256 px could save bytes. Query only, no behaviour.</summary>
    public static bool ImagePlaced256Query;

    /// <summary>The frame ledger from the first frame (<c>--fg ledger[=PATH]</c>); the path, when given, is <see cref="FrameLedger.DumpPath"/>.</summary>
    public static bool Ledger;
    /// <summary>Validate every in-place group-surface repair against a whole render of the same group (<c>--fg
    /// group-repair-validate</c>; the D3D12 backend's readback comparison).</summary>
    public static bool GroupRepairValidate;
    /// <summary>Create the D3D12 device on the WARP software adapter (<c>--fg warp</c>): a validator run off the hardware
    /// driver (is a difference the driver's or ours?). Read once, at device init. Default off.</summary>
    public static bool ForceWarp;
    /// <summary>Where <c>--fg shot-window=PATH</c> writes the composed-window PNG (null = no capture). Read once, when the
    /// FluentApp frame loop starts.</summary>
    public static string? ShotWindowPath;
    /// <summary>The <c>--fg shot-delay=MS</c> wait after the first presented frame before <see cref="ShotWindowPath"/> is
    /// captured (default 1500 — long enough for Mica, image decodes and entrance motion to settle).</summary>
    public static int ShotWindowDelayMs = 1500;
    /// <summary><c>--fg shot-exit</c>: end the run once <see cref="ShotWindowPath"/> has been captured.</summary>
    public static bool ShotWindowExit;
    /// <summary><c>--fg anim-scale=F</c> (0 &lt; F ≤ 4): the factor the host multiplies each frame delta of the animation clock by,
    /// a capture tool (slow motion that is still every real frame). The video's media clock and wall-clock timers keep real time.
    /// Default 1.</summary>
    public static float AnimScale = 1f;

    /// <summary>Apply every <c>--fg</c> flag in <paramref name="args"/>.</summary>
    public static void Apply(ReadOnlySpan<string> args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--fg" && i + 1 < args.Length) ApplyList(args[++i]);
            else if (a.StartsWith("--fg=", StringComparison.Ordinal)) ApplyList(a.Substring(5));
        }
    }

    /// <summary>Apply one comma-separated switch list (<c>fps,layout,mem=10</c>).</summary>
    public static void ApplyList(string list)
    {
        foreach (string raw in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = raw.IndexOf('=');
            string name = eq < 0 ? raw : raw.Substring(0, eq);
            string? value = eq < 0 ? null : raw.Substring(eq + 1);
            if (!ApplyOne(name, value)) Console.Error.WriteLine($"[fg] unknown engine switch '{raw}' (ignored)");
        }
    }

    private static bool ApplyOne(string name, string? value)
    {
        switch (name)
        {
            case "diag":
                DiagConsole = true;
                Diag.Enabled = Diag.CompiledIn;
                return true;
            case "fps": FpsLog = true; return true;
            case "pace": PaceLog = true; return true;
            case "sub-split": SubmitSplit = true; return true;
            case "backdrop-plane": BackdropPlane = true; return true;
            case "scroll-pose-mark-all": ScrollPoseMarkAll = true; return true;
            case "pose-trail-all": PoseTrailAll = true; return true;
            case "pose-content-all": PoseContentAll = true; return true;
            case "alloc": AllocDiag = true; return true;
            case "alloc-types": AllocTypes = true; return true;
            case "mem":
                MemDiagSeconds = value is not null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec) && sec > 0 ? sec : 5;
                return true;
            case "resize": ResizeDiag = true; return true;
            case "motion": MotionDiag = true; return true;
            case "dissolve-ui-clock": DissolveUiClock = true; return true;
            case "layout": LayoutDiag = true; return true;
            case "layout-overflow": LayoutOverflow = true; return true;
            case "layout-verify": LayoutVerify = true; return true;
            case "render":
                RenderDiag = true;
                RenderBudget.Enabled = RenderBudget.CompiledIn;
                return true;
            case "img": ImageTrace = string.IsNullOrEmpty(value) ? null : value; return ImageTrace is not null;
            case "d3d-mem": D3DMemLog = true; return true;
            case "nc": NcDiag = true; return true;
            case "test-input": TestInput = true; return true;
            case "dump": SceneDump = string.IsNullOrEmpty(value) ? "1" : value; return true;
            case "shelf": ShelfLog = true; return true;
            case "morph": MorphLog = true; return true;
            case "no-guards":
                BindContract.Enabled = false;
                BackwardsWriteGuard.Enabled = false;
                OneSurfacePerPlayerGuard.Enabled = false;
                return true;
            case "guards-throw":
                BindContract.ThrowOnViolation = BindContract.CompiledIn;
                BackwardsWriteGuard.ThrowOnViolation = BackwardsWriteGuard.CompiledIn;
                FluentGpu.Hooks.ReuseGuard.ThrowOnViolation = FluentGpu.Hooks.ReuseGuard.CompiledIn;
                OneSurfacePerPlayerGuard.ThrowOnViolation = OneSurfacePerPlayerGuard.CompiledIn;
                return true;
            case "device-lost":
                ForceDeviceLostAtFrame = value is not null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int f) && f > 0 ? f : -1;
                return ForceDeviceLostAtFrame > 0;
            case "dxgi-lost":
                ForceDxgiLostAtFrame = value is not null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dl) && dl > 0 ? dl : -1;
                return ForceDxgiLostAtFrame > 0;
            case "opaque": OpaqueWindow = true; return true;
            case "no-precise-wait": PreciseWait = false; return true;
            case "no-vsync": NoVsync = true; return true;
            case "present-nowait": NonBlockingSecondaryPresent = true; return true;
            case "gpu-timing": GpuPassTiming = true; return true;
            case "playready-sl2000": ForcePlayReadySl2000 = true; return true;
            case "protected-keeper":
                switch (value)
                {
                    case "off": FluentGpu.Media.ProtectedKeeperPolicy.Switch = FluentGpu.Media.ProtectedKeeperSwitch.Off; return true;
                    case "launch": FluentGpu.Media.ProtectedKeeperPolicy.Switch = FluentGpu.Media.ProtectedKeeperSwitch.Launch; return true;
                    case "runtime": FluentGpu.Media.ProtectedKeeperPolicy.Switch = FluentGpu.Media.ProtectedKeeperSwitch.Runtime; return true;
                    case "auto": FluentGpu.Media.ProtectedKeeperPolicy.Switch = FluentGpu.Media.ProtectedKeeperSwitch.Auto; return true;
                    default: return false;
                }
            case "frame-trace":
                // `--fg frame-trace[=PATH]`: the frame/animation/input timeline (FrameTrace.cs); started by the platform once the host exists.
                FrameTrace.RequestedPath = value ?? "";
                return true;
            case "ledger":
                Ledger = true;
                if (!string.IsNullOrEmpty(value)) FrameLedger.DumpPath = value;
                return true;
            case "group-repair-validate": GroupRepairValidate = true; return true;
            case "no-partial-raster": FluentGpu.Render.Tiles.TileDamage.Enabled = false; return true;
            case "damage-validate": FluentGpu.Render.Tiles.TileDamage.Validate = true; return true;
            case "phase-validate": FluentGpu.Render.Tiles.TileDamage.PhaseValidate = true; return true;
            case "footprint-validate": FluentGpu.Render.Tiles.TileDamage.FootprintValidate = true; return true;
            case "no-op-footprints": FluentGpu.Render.Tiles.TileDamage.OpFootprints = false; return true;
            case "no-defer-geometry": FluentGpu.Render.Tiles.SliceTable.DeferMovingGeometry = false; return true;
            case "raw-phase": FluentGpu.Render.SliceRecorder.CanonicalPhase = false; return true;
            case "box-fade-test": FluentGpu.Render.SliceRecorder.BoxFadeTest = true; return true;
            case "committed-tiles": FluentGpu.Render.Tiles.TileMemory.PlacedTiles = false; return true;
            case "heap-probe": FluentGpu.Render.Tiles.TileMemory.HeapProbe = true; return true;
            case "heap-log": FluentGpu.Render.Tiles.TileMemory.HeapLog = true; return true;
            case "pixel-slides": FluentGpu.Render.SliceRecorder.SlideGroups = false; return true;
            case "ink-validate": FluentGpu.Render.Tiles.TileDamage.InkValidate = true; return true;
            case "group-fades": FluentGpu.Render.SliceRecorder.GroupFadesSwitch = true; return true;
            case "rewalk-validate": FluentGpu.Render.SceneRecordingContext.PartialKeepValidate = true; return true;
            case "capture-validate": FluentGpu.Scene.SceneRecordingSnapshot.ParityMode = FluentGpu.Scene.SceneRecordingSnapshot.CaptureParityMode.Every; return true;
            case "capture-selfcheck":
                if (FluentGpu.Scene.SceneRecordingSnapshot.ParityMode == FluentGpu.Scene.SceneRecordingSnapshot.CaptureParityMode.Off)
                    FluentGpu.Scene.SceneRecordingSnapshot.ParityMode = FluentGpu.Scene.SceneRecordingSnapshot.CaptureParityMode.Sampled;
                return true;
            case "no-ledgered-capture": FluentGpu.Scene.SceneRecordingSnapshot.LedgeredCaptureEnabled = false; return true;
            case "mount-census": FluentGpu.Reconciler.TreeReconciler.MountCensusEnabled = true; return true;
            case "shape-census": FluentGpu.Text.TextDiagnostics.ShapeCensus = true; return true;
            case "measure-census": FluentGpu.Layout.FlexLayout.MeasureCensusEnabled = true; return true;
            case "no-measure-flat": FluentGpu.Layout.FlexLayout.MeasureFlatEnabled = false; return true;
            case "measure-flat-ring": FluentGpu.Layout.FlexLayout.MeasureFlatRingEnabled = true; return true;
            case "measure-flat-validate": FluentGpu.Layout.FlexLayout.MeasureFlatValidate = true; return true;
            case "shape-validate": FluentGpu.Text.TextDiagnostics.ShapeValidate = true; return true;
            case "no-shape-prefetch": FluentGpu.Text.TextDiagnostics.NoShapePrefetch = true; return true;
            case "no-partial-keep": FluentGpu.Render.SceneRecordingContext.PartialKeepEnabled = false; return true;
            case "no-window-sync": WindowSizeSync = false; return true;
            case "damage-log": FluentGpu.Render.Tiles.TileDamage.Log = true; return true;
            case "no-precise-present": FluentGpu.Render.Tiles.TileDamage.PrecisePresent = false; return true;
            case "present-structure-diff": FluentGpu.Render.Tiles.TileDamage.PresentStructureDiff = true; return true;
            case "no-cover-start": FluentGpu.Render.Tiles.TileDamage.CoverStart = false; return true;
            case "no-zero-cull": FluentGpu.Render.Tiles.TileDamage.ZeroAlphaCull = false; return true;
            case "no-clear-fold": FluentGpu.Render.Tiles.TileDamage.ClearFold = false; return true;
            case "pp-coverage":
                if (value is null || !float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float ppc) || !(ppc > 0f) || ppc > 1.01f) return false;
                FluentGpu.Render.Tiles.TileDamage.PartialPresentMaxCoverage = ppc;
                return true;
            case "present-validate": FluentGpu.Render.Tiles.TileDamage.PresentValidate = true; return true;
            case "warp": ForceWarp = true; return true;
            case "shot-window": ShotWindowPath = string.IsNullOrWhiteSpace(value) ? null : value; return ShotWindowPath is not null;
            case "shot-delay":
                if (value is null || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int shotMs) || shotMs < 0) return false;
                ShotWindowDelayMs = shotMs;
                return true;
            case "shot-exit": ShotWindowExit = true; return true;
            case "anim-scale":
                if (value is null || !float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float animScale) || !(animScale > 0f) || animScale > 4f) return false;
                AnimScale = animScale;
                return true;
            case "hidden": return HiddenMemoryBudget.TryApply(value);
            case "img-atlas":
                switch (value)
                {
                    case "gpucopy": ImageAtlas = ImageAtlasExperiment.GpuCopy; return true;
                    case "gpucopy256": ImageAtlas = ImageAtlasExperiment.GpuCopy256; return true;
                    case "rowmajor-probe": ImageAtlas = ImageAtlasExperiment.RowMajorProbe; return true;
                    default: return false;
                }
            case "img-placed": ImagePlaced256Query = value == "256"; return ImagePlaced256Query;
            default: return false;
        }
    }
}
