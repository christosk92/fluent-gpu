using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FluentGpuBench;

/// <summary>
/// Diagnostic only (<c>--mem-report &lt;path&gt;</c>, never passed by the runner): where the process's private bytes live at
/// the moment the bench writes its result. A VirtualQuery walk of the whole address space, every committed region grouped
/// by its reservation and classified (GC heap, NT heaps, thread stacks, images, the rest), set beside the GC's own picture
/// and the engine's D3D12 ledger. On the Adreno UMA driver GPU allocations are ordinary private commit, so they appear in
/// the "other private" rows, by reservation size.
/// </summary>
internal static unsafe class MemReport
{
    private static readonly string? s_path = PathFromArgsUncached();
    internal static string? PathFromArgs() => s_path;
    private static string? PathFromArgsUncached()
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "--mem-report");
        return i >= 0 && i + 1 < args.Length ? Path.GetFullPath(args[i + 1]) : null;
    }

    /// <summary>One "[mem-report] mark" line on stderr with the process's private bytes now (only with --mem-report).</summary>
    internal static void Mark(string label, FluentGpu.Hosting.AppHost? host = null)
    {
        if (PathFromArgs() is null) return;
        PROCESS_MEMORY_COUNTERS_EX2 pmc = default;
        pmc.cb = (uint)sizeof(PROCESS_MEMORY_COUNTERS_EX2);
        GetProcessMemoryInfo(GetCurrentProcess(), &pmc, pmc.cb);
        var gc = GC.GetGCMemoryInfo();
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[mem-report] mark {label} private={pmc.PrivateUsage / 1048576.0:0.00} ws={pmc.WorkingSetSize / 1048576.0:0.00} gcCommitted={gc.TotalCommittedBytes / 1048576.0:0.00} gcAllocated={GC.GetTotalAllocatedBytes() / 1048576.0:0.00}") + (host is null ? "" : Tiles(host)));
    }

    private static string Tiles(FluentGpu.Hosting.AppHost host)
    {
        var t = host.LastTileCensus;
        return string.Create(CultureInfo.InvariantCulture,
            $" tiles: turn={t.Turn} slices={t.Slices} live={t.LiveTiles} resident={t.ResidentTiles} residentMiB={t.ResidentBytes / 1048576.0:0.0} budgetMiB={t.BudgetBytes / 1048576.0:0.0} retainMiB={t.RetentionBytes / 1048576.0:0.0} visibleNeedMiB={t.VisibleNeedBytes / 1048576.0:0.0} sched={t.Scheduled} rastered={t.Rastered} evicted={t.Evicted} items={t.Items}");
    }

    internal static void WriteIfRequested(string label)
    {
        string? path = PathFromArgs();
        if (path is null) return;
        try { File.WriteAllText(path, Build(label)); }
        catch (Exception ex) { Console.Error.WriteLine("[mem-report] failed: " + ex); }
    }

    private const uint MEM_COMMIT = 0x1000, MEM_PRIVATE = 0x20000, MEM_MAPPED = 0x40000, MEM_IMAGE = 0x1000000;
    private const uint PAGE_GUARD = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State, Protect, Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb, PageFaultCount;
        public nint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage,
            PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct THREADENTRY32 { public uint dwSize, cntUsage, th32ThreadID, th32OwnerProcessID; public int tpBasePri, tpDeltaPri; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct THREAD_BASIC_INFORMATION { public int ExitStatus; public nint TebBaseAddress, UniqueProcess, UniqueThread, AffinityMask; public int Priority, BasePriority; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_HEAP_ENTRY { public nint lpData; public uint cbData; public byte cbOverhead, iRegionIndex; public ushort wFlags; public nint a, b, c; }

    [DllImport("kernel32")] private static extern nint VirtualQuery(nint addr, MEMORY_BASIC_INFORMATION* mbi, nint len);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("psapi")] private static extern int GetProcessMemoryInfo(nint process, PROCESS_MEMORY_COUNTERS_EX2* c, uint cb);
    [DllImport("kernel32")] private static extern uint GetModuleFileNameW(nint module, char* buf, uint size);
    [DllImport("kernel32")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32")] private static extern int Thread32First(nint snap, THREADENTRY32* e);
    [DllImport("kernel32")] private static extern int Thread32Next(nint snap, THREADENTRY32* e);
    [DllImport("kernel32")] private static extern nint OpenThread(uint access, int inherit, uint tid);
    [DllImport("kernel32")] private static extern int CloseHandle(nint h);
    [DllImport("ntdll")] private static extern int NtQueryInformationThread(nint thread, int cls, THREAD_BASIC_INFORMATION* info, int len, int* ret);
    [DllImport("kernel32")] private static extern uint GetProcessHeaps(uint count, nint* heaps);
    [DllImport("kernel32")] private static extern int HeapWalk(nint heap, PROCESS_HEAP_ENTRY* e);
    [DllImport("kernel32")] private static extern int HeapLock(nint heap);
    [DllImport("kernel32")] private static extern int HeapUnlock(nint heap);

    private sealed class Reservation
    {
        public nint Base;
        public long Reserved, Committed, CommittedRw;
        public uint Type, FirstProtect;
        public string Kind = "";
        public string Detail = "";
    }

    private static string Build(string label)
    {
        const double MiB = 1024.0 * 1024.0;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(16 * 1024);
        PROCESS_MEMORY_COUNTERS_EX2 pmc = default;
        pmc.cb = (uint)sizeof(PROCESS_MEMORY_COUNTERS_EX2);
        GetProcessMemoryInfo(GetCurrentProcess(), &pmc, pmc.cb);
        sb.Append(inv, $"label={label} private={pmc.PrivateUsage / MiB:0.00} ws={pmc.WorkingSetSize / MiB:0.00} privateWs={pmc.PrivateWorkingSetSize / MiB:0.00} peakWs={pmc.PeakWorkingSetSize / MiB:0.00} peakPagefile={pmc.PeakPagefileUsage / MiB:0.00} sharedCommit={pmc.SharedCommitUsage / MiB:0.00}").AppendLine();

        // Stacks: each thread's TEB names its stack (NT_TIB StackBase / StackLimit; DeallocationStack at TEB+0x1478 on 64-bit).
        var stackBases = new Dictionary<nint, string>();
        nint snap = CreateToolhelp32Snapshot(0x4, 0);
        int threads = 0;
        if (snap != -1)
        {
            THREADENTRY32 te = default; te.dwSize = (uint)sizeof(THREADENTRY32);
            uint pid = (uint)Environment.ProcessId;
            for (int ok = Thread32First(snap, &te); ok != 0; ok = Thread32Next(snap, &te))
            {
                if (te.th32OwnerProcessID != pid) continue;
                threads++;
                nint h = OpenThread(0x0040 /* QUERY_INFORMATION */, 0, te.th32ThreadID);
                if (h == 0) continue;
                THREAD_BASIC_INFORMATION tbi; int ret;
                if (NtQueryInformationThread(h, 0, &tbi, sizeof(THREAD_BASIC_INFORMATION), &ret) >= 0 && tbi.TebBaseAddress != 0)
                {
                    nint stackBase = *(nint*)(tbi.TebBaseAddress + 8);
                    MEMORY_BASIC_INFORMATION m;
                    if (VirtualQuery(stackBase - 1, &m, sizeof(MEMORY_BASIC_INFORMATION)) != 0)
                        stackBases[m.AllocationBase] = "tid " + te.th32ThreadID.ToString(inv);
                }
                CloseHandle(h);
            }
            CloseHandle(snap);
        }

        // NT heaps: the reservations their regions live in.
        var heapBases = new Dictionary<nint, string>();
        nint* heaps = stackalloc nint[256];
        uint nh = GetProcessHeaps(256, heaps);
        for (uint i = 0; i < nh && i < 256; i++)
        {
            if (HeapLock(heaps[i]) == 0) continue;
            PROCESS_HEAP_ENTRY e = default;
            while (HeapWalk(heaps[i], &e) != 0)
            {
                if ((e.wFlags & 0x1) == 0) continue;   // PROCESS_HEAP_REGION
                MEMORY_BASIC_INFORMATION m;
                if (VirtualQuery(e.lpData, &m, sizeof(MEMORY_BASIC_INFORMATION)) != 0)
                    heapBases[m.AllocationBase] = "heap#" + i.ToString(inv);
            }
            HeapUnlock(heaps[i]);
        }

        var res = new Dictionary<nint, Reservation>();
        MEMORY_BASIC_INFORMATION mbi;
        nint addr = 0;
        while (VirtualQuery(addr, &mbi, sizeof(MEMORY_BASIC_INFORMATION)) != 0)
        {
            if (mbi.State != 0x10000 /* MEM_FREE */)
            {
                if (!res.TryGetValue(mbi.AllocationBase, out var r))
                    res[mbi.AllocationBase] = r = new Reservation { Base = mbi.AllocationBase, Type = mbi.Type, FirstProtect = mbi.AllocationProtect };
                r.Reserved += mbi.RegionSize;
                if (mbi.State == MEM_COMMIT)
                {
                    r.Committed += mbi.RegionSize;
                    // Commit charge of an image/mapping is only its writable (private copy-on-write) pages.
                    if ((mbi.Protect & 0xCC) != 0) r.CommittedRw += mbi.RegionSize;   // RW, WRITECOPY, EXEC_RW, EXEC_WC
                    if ((mbi.Protect & PAGE_GUARD) != 0 && r.Kind == "") r.Kind = "stack?";
                }
            }
            nint next = mbi.BaseAddress + mbi.RegionSize;
            if (next <= addr) break;
            addr = next;
        }

        char* name = stackalloc char[520];
        foreach (var r in res.Values)
        {
            if (r.Type == MEM_IMAGE)
            {
                r.Kind = "image";
                uint n = GetModuleFileNameW(r.Base, name, 520);
                r.Detail = n > 0 ? Path.GetFileName(new string(name, 0, (int)n)) : "?";
            }
            else if (r.Type == MEM_MAPPED) r.Kind = "mapped";
            else if (stackBases.TryGetValue(r.Base, out var t)) { r.Kind = "stack"; r.Detail = t; }
            else if (heapBases.TryGetValue(r.Base, out var hb)) { r.Kind = "ntheap"; r.Detail = hb; }
            else if (r.Reserved >= 1L << 32) r.Kind = "gc-range";   // the GC's regions reserve (256 GiB) and its bookkeeping
            else if (r.Kind == "stack?") r.Kind = "stack-unnamed";
            else r.Kind = "private";
        }

        var gc = GC.GetGCMemoryInfo();
        sb.Append(inv, $"gc heapSize={gc.HeapSizeBytes / MiB:0.00} committed={gc.TotalCommittedBytes / MiB:0.00} fragmented={gc.FragmentedBytes / MiB:0.00} promoted={gc.PromotedBytes / MiB:0.00} gen0/1/2={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} totalAllocated={GC.GetTotalAllocatedBytes() / MiB:0.00} index={gc.Index} kind={gc.Generation}").AppendLine();
        var gens = gc.GenerationInfo;
        for (int g = 0; g < gens.Length; g++)
            sb.Append(inv, $"  gen{(g == 3 ? "LOH" : g == 4 ? "POH" : g.ToString(inv))} before={gens[g].SizeBeforeBytes / MiB:0.00} after={gens[g].SizeAfterBytes / MiB:0.00} fragAfter={gens[g].FragmentationAfterBytes / MiB:0.00}").AppendLine();

        if (FluentGpu.Rhi.D3D12.D3D12Device.LastVideoMemory is { Valid: true } vm)
            sb.Append(inv, $"dxgi localUsage={vm.LocalCurrentUsage / MiB:0.00} nonLocalUsage={vm.NonLocalCurrentUsage / MiB:0.00} tracked={vm.TrackedResourceBytes / MiB:0.00} n={vm.TrackedResourceCount} atlasPages={vm.AtlasPages} glyphs={vm.CachedGlyphs}").AppendLine();
        sb.Append(inv, $"threads={threads} heaps={nh}").AppendLine();

        // Totals by kind. "charge" = what counts toward private bytes: all commit for private memory, writable pages for images/mappings.
        sb.AppendLine("by kind (committed / charge MiB, reservations):");
        foreach (var g in res.Values.GroupBy(r => r.Kind).OrderByDescending(g => g.Sum(r => r.Type == MEM_PRIVATE ? r.Committed : r.CommittedRw)))
        {
            long com = g.Sum(r => r.Committed);
            long charge = g.Sum(r => r.Type == MEM_PRIVATE ? r.Committed : r.CommittedRw);
            sb.Append(inv, $"  {g.Key,-14} {com / MiB,9:0.00} {charge / MiB,9:0.00}  n={g.Count()}").AppendLine();
        }
        long totalCharge = res.Values.Sum(r => r.Type == MEM_PRIVATE ? r.Committed : r.CommittedRw);
        sb.Append(inv, $"  sum-charge {totalCharge / MiB:0.00} vs PrivateUsage {pmc.PrivateUsage / MiB:0.00}").AppendLine();

        sb.AppendLine("images with private pages (MiB):");
        foreach (var r in res.Values.Where(r => r.Kind == "image" && r.CommittedRw >= 64 * 1024).OrderByDescending(r => r.CommittedRw))
            sb.Append(inv, $"  {r.CommittedRw / MiB,8:0.00}  {r.Detail}").AppendLine();

        sb.AppendLine("private reservations by size (committed MiB, count, reserved MiB):");
        foreach (var g in res.Values.Where(r => r.Kind is "private" or "gc-range" or "ntheap" or "stack" or "stack-unnamed")
                     .GroupBy(r => (r.Kind, Size: r.Committed))
                     .OrderByDescending(g => g.Sum(r => r.Committed)).Take(60))
        {
            long com = g.Sum(r => r.Committed);
            sb.Append(inv, $"  {com / MiB,8:0.00}  x{g.Count(),-4} each={g.Key.Size / 1024.0,10:0}K  reserved={g.Sum(r => r.Reserved) / MiB,10:0.00}  {g.Key.Kind}  prot=0x{g.First().FirstProtect:X}").AppendLine();
        }
        return sb.ToString();
    }
}
