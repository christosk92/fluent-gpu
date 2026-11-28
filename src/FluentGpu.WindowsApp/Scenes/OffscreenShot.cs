using FluentGpu.Foundation;
using FluentGpu.Hosting;
using FluentGpu.Pal.Headless;
using FluentGpu.Signals;

namespace FluentGpu;

/// <summary>
/// <c>--screenshot &lt;png&gt; --shot &lt;id&gt; --offscreen</c>: the same <see cref="ShotScene"/> rendered through an
/// <see cref="OffscreenSurface"/> on the WARP adapter (nothing on screen, no focus, no hardware GPU) on the fixed 16 ms frame
/// clock, so motion is deterministic. <c>--at 4,10,16</c> writes <c>&lt;png stem&gt;.f&lt;N&gt;.png</c> after each listed
/// frame (default: the last one); <c>--beat 3,30</c> bumps <see cref="Beat"/> before each listed frame, which is how a
/// motion shot changes its state mid-run; <c>--frames N</c> is the run length. Every frame prints its
/// <see cref="FrameStats.HotPhaseAllocBytes"/> to stderr, so a shot doubles as the zero-allocation check for its motion.
/// <c>--reduced-motion</c> runs it with <see cref="FluentGpu.Dsl.Motion.ReducedMotion"/> on.
/// </summary>
static class OffscreenShot
{
    /// <summary>Bumped by the runner on every <c>--beat</c> frame; a motion shot reads it to step its state.</summary>
    public static readonly Signal<int> Beat = new(0);

    public static int Run(string shot, string png, int w, int h, int frames, int[] at, int[] beats, bool light, bool reducedMotion)
    {
        int exit = 1;
        // The recorder walks the tree recursively: give the host's thread the on-screen UI thread's stack (OffscreenSurface remarks).
        var thread = new Thread(() => exit = RunOnThread(shot, png, w, h, frames, at, beats, light, reducedMotion), OffscreenSurface.UiThreadStackBytes);
        thread.Start();
        thread.Join();
        return exit;
    }

    private static int RunOnThread(string shot, string png, int w, int h, int frames, int[] at, int[] beats, bool light, bool reducedMotion)
    {
        if (light) FluentGpu.Dsl.Theme.Dark = false;
        FluentGpu.Dsl.Motion.ReducedMotion = reducedMotion;
        var strings = new StringTable();
        if (!OffscreenSurface.TryCreate(strings, new OffscreenSurfaceOptions { SizeDip = new Size2(w, h) }, out var surface, out string? why))
        {
            Console.Error.WriteLine($"offscreen: no WARP surface ({why})");
            return 2;
        }
        using var app = new HeadlessPlatformApp();
        var fonts = surface.CreateFontSystem();
        var host = new AppHost(app, surface.Window, surface.Device, fonts, strings, new ShotScene(shot),
            frameTime: new FixedFrameTimeSource(16f));
        surface.Attach(host);
        string stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(png)) ?? ".", Path.GetFileNameWithoutExtension(png));
        int last = frames > 0 ? frames : (at.Length > 0 ? at[^1] : 6);
        long maxSteadyAlloc = 0;
        for (int f = 1; f <= last; f++)
        {
            bool beat = Array.IndexOf(beats, f) >= 0;
            if (beat) Beat.Value = Beat.Peek() + 1;
            FrameStats s = host.RunFrame();
            Console.Error.WriteLine($"frame {f}{(beat ? " beat" : "")}: hotAlloc={s.HotPhaseAllocBytes} cmds={s.DrawCommandCount}");
            // A beat frame re-renders (its allocation is the edge's); the frames between beats are the steady ones.
            if (!beat && f > 3 && s.HotPhaseAllocBytes > maxSteadyAlloc) maxSteadyAlloc = s.HotPhaseAllocBytes;
            if (Array.IndexOf(at, f) >= 0 || (at.Length == 0 && f == last))
            {
                string path = $"{stem}.f{f}.png";
                surface.WritePng(path);
                Console.Error.WriteLine($"offscreen: wrote {path}");
            }
        }
        Console.Error.WriteLine($"offscreen: max steady hotAlloc={maxSteadyAlloc} bytes ({surface.BackendName})");
        host.Dispose();
        fonts.Dispose();
        surface.Dispose();
        return 0;
    }

    /// <summary>"4,10,16" as frame numbers (blank or malformed entries are skipped).</summary>
    public static int[] ParseFrames(string? list)
    {
        if (string.IsNullOrWhiteSpace(list)) return [];
        var parts = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var r = new List<int>(parts.Length);
        foreach (var p in parts) if (int.TryParse(p, out int n) && n > 0) r.Add(n);
        r.Sort();
        return [.. r];
    }
}
