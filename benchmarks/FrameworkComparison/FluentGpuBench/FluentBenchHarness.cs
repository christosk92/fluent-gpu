using System.Diagnostics;
using System.Reflection;
using Bench.Contracts;
using FluentGpu.Hosting;
using FluentGpu.Pal;
using FluentGpu.Rhi;
using FluentGpu.Rhi.D3D12;

namespace FluentGpuBench;

internal static class FluentBenchHarness
{
    internal static bool Run(AppHost host, IPlatformWindow window, IGpuDevice device)
    {
        // Harness entry: the device, window and app tree are live and the first frame has not been published yet.
        long harnessEntryQpc = Stopwatch.GetTimestamp();
        BenchOptions options = FluentBenchState.Options;
        var gpu = device as D3D12Device;
        bool rawCpu = !string.Equals(options.Pass, "cadence", StringComparison.OrdinalIgnoreCase);

        void Frame()
        {
            if (rawCpu && gpu is not null)
            {
                gpu.SuppressLatencyWaitOnce();
                gpu.SuppressVsyncOnce();
            }
            host.RunFrame();
        }

        // The present acknowledgement of the newest publication, event-driven: the render thread wakes this wait when Present()
        // returns (AppHost.WaitForPresent). It used to poll LastPresentPublishSeq on a 1 ms timer, so every frameMs carried the
        // poll quantum plus the timer's wake latency (0.2 / 1.2 / 1.5 ms at p50 / p90 / p99 on 2026-11-14, 15 ms at worst).
        void WaitForPublishedFrame() => host.WaitForPresent(host.PublishSequence, 2000);

        if (BenchScenarios.IsColdLoad(options.Scenario))
        {
            BenchTrace.Log.PhaseStart("FluentGpu", options.Scenario, "startup", 1, BenchClock.ProcessStartQpc);
            int drivenFrames = 0;
            if (host.PublishSequence == 0) { Frame(); drivenFrames = 1; }
            WaitForPublishedFrame();
            long stop = Stopwatch.GetTimestamp();
            var stats = host.LastStats;
            var marks = new ColdStartMarks
            {
                EngineReadyMs = TicksToMs(harnessEntryQpc - BenchClock.ProcessStartQpc),
                FirstPresentMs = TicksToMs(stop - BenchClock.ProcessStartQpc),
                DrivenFrames = drivenFrames,
            };
            WriteResult(options, BenchClock.ProcessStartQpc, stop,
                [TicksToMs(stop - BenchClock.ProcessStartQpc)], [CpuWork(stats)], stats.HotPhaseAllocBytes,
                "Process module initialization to render-thread acknowledgement of the first published frame. " +
                "engineReadyMs is module init to harness entry (device, window and app tree live, nothing published yet); " +
                $"firstPresentMs is the same anchor to the stop point; diagnostic-driven frames={drivenFrames}.",
                marks);
            return true;
        }

        if (host.PublishSequence == 0) Frame();
        WaitForPublishedFrame();

        if (BenchScenarios.IsDesktopDriven(options.Scenario))
        {
            // Desktop-driven: the shared driver thread resizes / re-themes the window and judges the composed desktop.
            // The host runs its ORDINARY interactive loop (return false), exactly as a shipping app does.
            string version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
            LiveWindowDriver.Start(options, new LiveWindowTarget
            {
                Framework = "FluentGpu",
                FrameworkVersion = version,
                Hwnd = window.Handle.Value,
                PostToUi = host.Post,
                CloseOnUi = FluentGpu.FluentApp.CloseWindow,
                ApplyThemeOnUi = (id, dark) => FluentBenchState.ApplyTheme(host, id, dark),
            });
            return false;
        }

        for (int i = 0; i < options.WarmupFrames && !window.IsClosed; i++)
        {
            WaitForPublishedFrame();
            FluentBenchState.PaintFrameId(i, Stopwatch.GetTimestamp(), logMutation: false);
            FluentBenchState.Mutate(i);
            Frame();
        }

        // `--fg alloc-types` attribution: AppHost drives AllocTypeProfiler.MaybeReport from its interactive loop, which
        // DiagnosticRun replaces — so the harness has to tick it itself or the profiler never prints. Diagnostic-only:
        // the switch is off in every measured run, and the check is a cached bool.
        bool allocTypes = FluentGpu.Hosting.EngineSwitches.AllocTypes;
        long componentRenders = 0;
        // Cadence: keep the window uncovered (BenchWindowPin, the same call the WinUI host makes). A covered window parks, so
        // its iterations would publish nothing and return at once; `unpresented` counts any that still did (it must be 0).
        string pinNote = rawCpu ? "" : " " + BenchWindowPin.PinTopmost(window.Handle.Value);
        int unpresented = 0;

        FluentPacingTrace.Begin(options.PacingTracePath, options.Iterations, host);
        var frameMs = new double[options.Iterations];
        var cpuMs = new double[options.Iterations];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        BenchTrace.Log.PhaseStart("FluentGpu", options.Scenario, "measure", options.Iterations, start);
        for (int i = 0; i < options.Iterations && !window.IsClosed; i++)
        {
            WaitForPublishedFrame();
            long t0 = Stopwatch.GetTimestamp();
            BenchTrace.Log.MutationStart("FluentGpu", options.Scenario, i, t0);
            FluentBenchState.PaintFrameId(i, t0, logMutation: true);
            FluentBenchState.Mutate(i + options.WarmupFrames);
            ulong publishedBefore = host.PublishSequence;
            Frame();
            if (!rawCpu) WaitForPublishedFrame();
            long t1 = Stopwatch.GetTimestamp();
            if (!rawCpu && host.PublishSequence == publishedBefore && unpresented++ == 0)
                pinNote += $" firstUnpresented={i} " + BenchWindowPin.Describe(window.Handle.Value);
            BenchTrace.Log.MutationAck("FluentGpu", options.Scenario, i, t1);
            double cpu = CpuWork(host.LastStats);
            frameMs[i] = TicksToMs(t1 - t0);
            cpuMs[i] = cpu;
            FluentPacingTrace.Record(i, t0, t1, host, device, host.LastStats, cpu);
            if (allocTypes) { AllocTypeProfiler.MaybeReport(); componentRenders += host.LastStats.ComponentsRendered; }
        }
        if (allocTypes)
            Console.Error.WriteLine($"[bench] componentRenders={componentRenders} over {options.Iterations} iterations " +
                                    $"({componentRenders / (double)options.Iterations:0.00}/op)");
        long stopQpc = Stopwatch.GetTimestamp();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        FluentPacingTrace.WriteIfEnabled();
        // `--fg ledger=PATH` (diagnostic only, never passed by the runner): the interactive loop dumps the frame ledger on
        // exit, which DiagnosticRun replaces, so the harness dumps it here. Joined to the pacing trace by publish seq.
        if (FluentGpu.Hosting.EngineSwitches.Ledger) FluentGpu.Hosting.FrameLedger.DumpIfRequested();
        string notes = rawCpu
            ? "Vsync and the swap-chain latency wait were suppressed; cpuWorkMs excludes fence/present waits."
            : "Display-paced cadence pass; frameMs includes presentation pacing.";
        if (FluentBenchState.ScrollValidityNote() is { } scroll) notes += " " + scroll;
        if (!rawCpu) notes += pinNote + $" unpresented={unpresented}.";
        WriteResult(options, start, stopQpc, frameMs, cpuMs, allocated, notes);
        return true;
    }

    private static double CpuWork(in FrameStats s)
        => s.FlushMs + s.LayoutMs + s.AnimMs + s.RecordMs + Math.Max(0d, s.SubmitMs - s.FenceWaitMs - s.PresentMs);

    private static double TicksToMs(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    private static void WriteResult(
        BenchOptions options,
        long start,
        long stop,
        double[] frameMs,
        double[] cpuMs,
        long allocated,
        string notes,
        ColdStartMarks? coldStart = null)
    {
        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        string version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        BenchResult result = BenchResult.Create(
            "FluentGpu", version, options, start, stop, frameMs, cpuMs, allocated,
            process.WorkingSet64, process.PrivateMemorySize64, notes, coldStart);
        result.Write(options.OutputPath);
        BenchTrace.Log.PhaseStop("FluentGpu", options.Scenario, "measure", frameMs.Length, stop);
        BenchTrace.Log.ResultWritten("FluentGpu", options.Scenario, options.OutputPath);
    }
}
