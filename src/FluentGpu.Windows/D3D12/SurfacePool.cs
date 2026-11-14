using System.Threading;
using FluentGpu.Render;
using FluentGpu.Render.Tiles;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

using ColorF = FluentGpu.Foundation.ColorF;
using RectF = FluentGpu.Foundation.RectF;

namespace FluentGpu.Rhi.D3D12;

/// <summary>
/// The retained-tile surfaces (docs/plans/scroll-gpu-retained-tiles-implementation.md §A.2/§A.6): ONE BGRA8 texture per
/// logical tile surface slot the <see cref="SliceTable"/> hands out (a full 1024×512 tile, or an effect slice's bucketed
/// region), plus a pool of SCRATCH surfaces for the composite's offscreen work (group surfaces, degraded direct raster,
/// blur sources/levels, acrylic backdrops, inline folded groups). Render-thread-owned, like every <c>ComPtr</c> here.
/// <list type="bullet">
/// <item><b>States:</b> every surface rests in <c>PIXEL_SHADER_RESOURCE</c>; a raster pass transitions it to
/// <c>RENDER_TARGET</c> and back. No surface is ever a copy source or destination.</item>
/// <item><b>Descriptors:</b> RTVs live in a CPU-only heap (consumed at record time); SRVs are written into THIS frame's
/// bank of a shader-visible heap (<see cref="D3D12Device.FrameBankDepth"/> banks), so a recreated surface never rewrites
/// a descriptor an in-flight frame still samples.</item>
/// <item><b>Lifetime:</b> a replaced or trimmed texture retires behind the frame fence (never released while a submit
/// in flight references it). A tile slot's texture is trimmed ONLY when the <see cref="SliceTable"/> names the slot
/// (<see cref="TrimTiles"/> ← <c>CompositeFrame.TrimSurfaces</c>: no tile has held it for
/// <see cref="SliceTable.SurfaceTrimTurns"/> turns) — never on a clock of the pool's own. The pool cannot see every use of
/// a tile: a group / self-blur / acrylic backdrop re-drawn from its RETAINED result samples none of the tiles it was made
/// from, so a "last sampled" clock aged out tiles the table still placed as valid and the composite drew nothing there
/// (content vanished at idle, back only where a hover re-rastered a tile). Idle scratch trims on
/// <see cref="LayerTargetTrim"/>'s windows.</item>
/// <item><b>Retained derived surfaces:</b> a scratch holding a content-keyed result — a self-blur of tiles that did not
/// change, an acrylic backdrop over a frame beneath that did not change — is kept across turns under its key
/// (<see cref="Retain"/> / <see cref="FindRetained"/>) instead of being recomputed, and returns to the scratch pool once
/// unused for <see cref="RetainTurns"/> turns.</item>
/// </list>
/// </summary>
internal sealed unsafe class SurfacePool : IDisposable
{
    public const int ScratchCap = 128;

    /// <summary>A retained derived surface unused for this many composite turns returns to the scratch pool.</summary>
    public const int RetainTurns = 30;

    private struct Entry
    {
        public ID3D12Resource* Res;
        public int W, H;
        public D3D12_RESOURCE_STATES State;
        public int LastTurn;
        public long LastUseMs;       // scratch: wall clock of the latest lease (the idle path's clock: no turns advance when idle)
        public ulong LastUseFence;
        public uint Serial;          // bumped on every raster into the slot (content identity for derived caches)
        public bool InUse;           // scratch: leased this frame
        public uint SrvBanks;        // bit b: SRV bank b's descriptor describes Res (cleared whenever Res changes)
        public bool Retained;        // scratch: holds a content-keyed result across turns
        public ulong RetainKey;
        public int RetainAux;        // what the result needs to be drawn again (e.g. its downsample factor)
        public int CreatedTurn;      // tile: the turn its texture was (re)created — it holds no pixels a partial raster may keep
        public bool LastPartial;     // tile: its last raster wrote only LastDamage (tile px); the serial after it is Serial
        public PixelRect LastDamage;
        public int HeapSlot;         // tile: 0 = a committed texture, k + 1 = placed on heap k (TileHeapPool) at Block, Blocks long
        public int Block, Blocks;
        public bool NeedsInit;       // tile: placed this turn — the raster's barrier batch aliases it in and discards it first
    }

    private struct Retired { public ID3D12Resource* Res; public ulong Fence; public long Bytes; public int HeapSlot, Block, Blocks; }

    private readonly ID3D12Device* _device;
    private readonly int _tileCap;
    private readonly Entry[] _tiles;
    private readonly Entry[] _scratch = new Entry[ScratchCap];
    private readonly List<Retired> _retired = new(16);
    // Running totals of _retired, written by the render thread wherever the queue changes and read by the UI thread's
    // census sampler — which must never enumerate the render thread's live List (it threw "Collection was modified"
    // mid-navigation when a trim ran under the sampler).
    private long _retiredBytes;
    private int _retiredCount;
    private ID3D12DescriptorHeap* _rtvHeap;
    private ID3D12DescriptorHeap* _srvHeap;
    // The heaps' start handles never change for a heap object: read once (audit PERF r3 COMP — every TileSrv / ScratchSrv / Rtv
    // asked the driver again, ~6 % of a group repair's CPU).
    private D3D12_CPU_DESCRIPTOR_HANDLE _rtvStart, _srvCpuStart;
    private D3D12_GPU_DESCRIPTOR_HANDLE _srvGpuStart;
    private uint _rtvInc, _srvInc;
    private int _bank;
    private int _turn;
    // Placed tile textures (TileMemory.PlacedTiles): the pooled heaps, and the wall clock of the last composite turn (an EMPTY heap
    // is released only once the app has composited nothing for TileMemory.HeapIdleReleaseMs, one per idle tick).
    private readonly TileHeapPool? _heaps;
    private long _lastFrameMs;
    private long _committedCreated, _committedReleased;

    public SurfacePool(ID3D12Device* device, int tileCap)
    {
        _device = device;
        _tileCap = tileCap;
        _tiles = new Entry[tileCap];

        D3D12_DESCRIPTOR_HEAP_DESC rh = default;
        rh.Type = D3D12_DESCRIPTOR_HEAP_TYPE.D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
        rh.NumDescriptors = (uint)(tileCap + ScratchCap);
        ID3D12DescriptorHeap* rhp;
        Check(_device->CreateDescriptorHeap(&rh, __uuidof<ID3D12DescriptorHeap>(), (void**)&rhp), "SurfacePool.RtvHeap");
        _rtvHeap = rhp;
        _rtvStart = _rtvHeap->GetCPUDescriptorHandleForHeapStart();
        _rtvInc = _device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE.D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
        D3D12MemoryDiagnostics.Track(_rtvHeap, "Tiles.RtvHeap", (ulong)rh.NumDescriptors * _rtvInc);

        D3D12_DESCRIPTOR_HEAP_DESC sh = default;
        sh.Type = D3D12_DESCRIPTOR_HEAP_TYPE.D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        sh.NumDescriptors = (uint)((tileCap + ScratchCap) * D3D12Device.FrameBankDepth);
        sh.Flags = D3D12_DESCRIPTOR_HEAP_FLAGS.D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        ID3D12DescriptorHeap* shp;
        Check(_device->CreateDescriptorHeap(&sh, __uuidof<ID3D12DescriptorHeap>(), (void**)&shp), "SurfacePool.SrvHeap");
        _srvHeap = shp;
        _srvCpuStart = _srvHeap->GetCPUDescriptorHandleForHeapStart();
        _srvGpuStart = _srvHeap->GetGPUDescriptorHandleForHeapStart();
        _srvInc = _device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE.D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        D3D12MemoryDiagnostics.Track(_srvHeap, "Tiles.SrvHeap", (ulong)sh.NumDescriptors * _srvInc);
        if (FluentGpu.Render.Tiles.TileMemory.PlacedTiles) _heaps = new TileHeapPool(device);
        // The slice table's retention cap rounds to one pooled heap (eight full tiles): a tile no turn asked for may use the
        // room a heap already holds, never make the pool create another. Committed tiles have no granule.
        FluentGpu.Render.Tiles.TileBudget.RetentionGranuleBytes = _heaps is null ? 0 : TileHeapPool.TilesPerHeap * FluentGpu.Render.Tiles.TileBudget.TileBytes;
    }

    public ID3D12DescriptorHeap* SrvHeap => _srvHeap;

    /// <summary>MEMORY allocations / releases this pool made since it was built — committed textures and tile heaps (the raster
    /// cost counters: on the owner's UMA driver a release costs ~0.3 ms whatever its size, a create ~0.05–0.1 ms, both real
    /// per-turn CPU when they land in a turn). A placed texture allocates and frees no memory (<see cref="PlacedCreated"/> /
    /// <see cref="PlacedReleased"/>).</summary>
    public long TexturesCreated => _committedCreated + (_heaps?.HeapCreates ?? 0);
    public long TexturesReleased => _committedReleased + (_heaps?.HeapReleases ?? 0);
    public long PlacedCreated { get; private set; }
    public long PlacedReleased { get; private set; }
    public int TileCap => _tileCap;

    private static void Check(HRESULT hr, string what)
    {
        if ((int)hr < 0) throw new InvalidOperationException($"{what} failed: 0x{(uint)hr:X8}");
    }

    // ── frame ─────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Open composite turn <paramref name="turn"/> on SRV bank <paramref name="bank"/>: release every retired
    /// texture whose last use the GPU has passed, and trim idle SCRATCH (retire behind the fence). Tile textures trim only
    /// through <see cref="TrimTiles"/>.</summary>
    public void BeginFrame(int bank, int turn, ulong completedFence, bool weak)
    {
        _bank = bank;
        _turn = turn;
        _lastFrameMs = Environment.TickCount64;
        ScratchLeases = 0; ScratchPx = 0L; ScratchRefused = 0;
        DrainRetired(completedFence);
        for (int i = 0; i < _scratch.Length; i++)
        {
            ref Entry e = ref _scratch[i];
            if (e.Retained && turn - e.LastTurn > RetainTurns) e.Retained = false;   // stale result: back to the pool
            if (e.Res == null || e.InUse || e.Retained) continue;
            if (LayerTargetTrim.Classify(false, turn - e.LastTurn, weak) == LayerTrimVerdict.Retire) Retire(ref e);
        }
        EnforceFreeCap(turn, weak);
    }

    /// <summary>A DIRECT submit (a detached window, a windowed popup) leases scratch for its layers between two composite turns: its
    /// SRVs go into the bank of ITS ring slot, which is rewritten only once that slot's own fence has retired. The bank of the
    /// last composite turn (still in flight, or reused when its slot comes round) never sees a descriptor written for this submit.
    /// The turn stays the composite's: scratch that turn used is never replaced under it. Returns the bank in force, which the
    /// submit puts back when it ends.</summary>
    public int UseBank(int bank)
    {
        int was = _bank;
        _bank = bank;
        return was;
    }

    /// <summary>Release every retired texture whose last use the GPU has passed. Also the idle path's drain (a retire made
    /// between turns would otherwise wait for the next composite, which an idle app never runs).</summary>
    public void DrainRetired(ulong completedFence)
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (!LayerTargetTrim.CanRelease(_retired[i].Fence, completedFence)) continue;
            if (_retired[i].HeapSlot != 0)
            {
                // a placed tile: its block run goes back to the heap; no memory is freed (a placed release costs ~2 µs)
                _retired[i].Res->Release();
                _heaps!.Free(_retired[i].HeapSlot - 1, _retired[i].Block, _retired[i].Blocks);
                PlacedReleased++;
            }
            else
            {
                D3D12MemoryDiagnostics.Release(_retired[i].Res, "Tiles.Surface");
                long t0 = FluentGpu.Render.Tiles.TileMemory.HeapLog ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                _retired[i].Res->Release();
                _committedReleased++;
                if (t0 != 0)
                    Console.Error.WriteLine($"[tile-heaps] committed-release {_retired[i].Bytes / 1048576.0:F2}MiB " +
                        $"{(System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F3}ms");
            }
            Interlocked.Add(ref _retiredBytes, -_retired[i].Bytes);
            Interlocked.Decrement(ref _retiredCount);
            _retired.RemoveAt(i);
        }
    }

    /// <summary>Retired textures still waiting on the fence (the idle path asks whether to look again soon).</summary>
    public int RetiredCount => Volatile.Read(ref _retiredCount);

    // The FREE scratch (unleased, unretained) a pool keeps warm is byte-capped (LayerTargetTrim.FreeScratchCapBytes): the
    // oldest-used go first, and only slots unused for 2+ turns count, so a surface a repeating animation re-leases every
    // turn is never a victim and the cap cannot thrash a live effect.
    private void EnforceFreeCap(int turn, bool weak)
    {
        long cap = LayerTargetTrim.FreeScratchCapBytes(weak);
        while (true)
        {
            long free = 0; int victim = -1, oldest = int.MaxValue;
            for (int i = 0; i < _scratch.Length; i++)
            {
                ref Entry e = ref _scratch[i];
                if (e.Res == null || e.InUse || e.Retained || turn - e.LastTurn < 2) continue;
                free += LayerTargetBucket.Bytes(e.W, e.H);
                if (e.LastTurn < oldest) { oldest = e.LastTurn; victim = i; }
            }
            if (free <= cap || victim < 0) return;
            Retire(ref _scratch[victim]);
        }
    }

    /// <summary>The heaps' free capacity (empty heaps plus the free runs inside partly used ones) is above the free-surface cap and
    /// an empty heap can go: the housekeeping pass should run right after this turn (<see cref="TrimIdle"/> releases one heap per
    /// pass while the excess lasts).</summary>
    public bool HeapExcess(bool weak) => _heaps is { } h && h.EmptyCount > 0 && h.HeldBytes - h.UsedBytes > LayerTargetTrim.FreeScratchCapBytes(weak);

    /// <summary>Idle-path housekeeping on the wall clock (render thread, between turns): drain what the fence has passed and
    /// retire FREE scratch nothing has leased for <see cref="LayerTargetTrim.IdleMs"/>: an idle app runs no composite turn to
    /// age them. A retained derived result is left alone (re-drawing it is the point of keeping it). Returns the ms until it next
    /// has something to do (-1 = nothing pending).</summary>
    public int TrimIdle(long nowMs, ulong completedFence, bool weak)
    {
        DrainRetired(completedFence);
        long next = long.MaxValue;
        for (int i = 0; i < _scratch.Length; i++)
        {
            ref Entry e = ref _scratch[i];
            if (e.Res == null || e.InUse || e.Retained) continue;
            if (LayerTargetTrim.IsIdleFor(nowMs, e.LastUseMs, weak)) Retire(ref e);
            else next = Math.Min(next, LayerTargetTrim.IdleMs(weak) - (nowMs - e.LastUseMs));
        }
        if (RetiredCount > 0) next = Math.Min(next, 500);   // waiting on the fence
        if (_heaps is { } heaps && heaps.EmptyCount > 0)
        {
            // EMPTY heaps: all of them go once the app has composited nothing for HeapIdleReleaseMs (one per idle tick); while it
            // composites, only while the heaps' free capacity (empty heaps + free runs inside partly used ones) is above the pool's
            // free-surface cap (so the heaps hold at most that much more than their live surfaces, as the committed pool), one heap per pass —
            // and the pass runs again right after the next turn while the excess lasts. A driver release costs ~0.2–0.4 ms: it
            // runs after a present, never inside a turn, never two at once (today's trims released 8–24 textures in one turn).
            long quiet = nowMs - Volatile.Read(ref _lastFrameMs);
            bool idle = quiet >= FluentGpu.Render.Tiles.TileMemory.HeapIdleReleaseMs;
            long cap = LayerTargetTrim.FreeScratchCapBytes(weak);
            if (idle || heaps.HeldBytes - heaps.UsedBytes > cap)
            {
                heaps.ReleaseOneEmpty();
                if (heaps.EmptyCount > 0 && (idle || heaps.HeldBytes - heaps.UsedBytes > cap))
                    next = Math.Min(next, idle ? FluentGpu.Render.Tiles.TileMemory.HeapReleaseSpacingMs : 1);
            }
            if (!idle && heaps.EmptyCount > 0) next = Math.Min(next, FluentGpu.Render.Tiles.TileMemory.HeapIdleReleaseMs - quiet);
        }
        else if (_heaps is { } hc && hc.HeapCount >= 2 && hc.Version != _compactFailedAt)
        {
            // an idle compaction may empty a heap (D3D12Device.CompactTileHeapsIdle): look again once the app is idle
            long quiet = nowMs - Volatile.Read(ref _lastFrameMs);
            long wait = FluentGpu.Render.Tiles.TileMemory.HeapIdleReleaseMs - quiet;
            if (wait > 0) next = Math.Min(next, wait);
        }
        return next == long.MaxValue ? -1 : (int)Math.Max(1, next);
    }

    /// <summary>One surface (tile, or scratch at Slot − tile cap) of a heap compaction: its texture is copied from
    /// <see cref="Old"/> (on the sparsest heap) to <see cref="New"/> (placed in COPY_DEST on a free run of another heap).</summary>
    public struct HeapMove
    {
        public int Slot;
        public ID3D12Resource* Old, New;
        public D3D12_RESOURCE_STATES OldState;
        public int NewHeapSlot, NewBlock;
    }

    private HeapMove[] _moves = new HeapMove[64];
    private int _compactFailedAt = -1;   // TileHeapPool.Version of the last plan that could not empty its heap

    /// <summary>Idle compaction (render thread, between turns; the app has composited nothing for
    /// <see cref="FluentGpu.Render.Tiles.TileMemory.HeapIdleReleaseMs"/>, no empty heap and no fence-retired texture is pending):
    /// plan to move every surface of the sparsest heap into free runs of the others, so the heap empties and the idle path releases
    /// it. All or nothing: when a tile finds no room the planned runs are returned and nothing moves (and the same layout is not
    /// planned again). Returns the moves; the caller records the copies, then <see cref="CommitMoves"/>.</summary>
    public ReadOnlySpan<HeapMove> PlanCompaction(long nowMs)
    {
        if (_heaps is not { } hp || RetiredCount > 0 || hp.EmptyCount > 0) return default;
        if (nowMs - Volatile.Read(ref _lastFrameMs) < FluentGpu.Render.Tiles.TileMemory.HeapIdleReleaseMs) return default;
        if (hp.Version == _compactFailedAt) return default;
        return PlanMoves(hp);
    }

    private long _lastFrameCompactMs;

    /// <summary>In-frame compaction (render thread, at the start of a composite turn, before any raster): while the app keeps
    /// compositing, the idle compaction never runs, so the free runs inside partly used heaps grow with every page a session
    /// visits. When they exceed <see cref="FluentGpu.Render.Tiles.TileMemory.FragmentCapHeaps"/> heaps' worth, plan to move the
    /// sparsest heap's surfaces into the others (at most once per <see cref="FluentGpu.Render.Tiles.TileMemory.FrameCompactSpacingMs"/>);
    /// the caller records the copies into this turn's command list and <see cref="CommitMoves"/> with this turn's fence.</summary>
    public ReadOnlySpan<HeapMove> PlanFrameCompaction(long nowMs)
    {
        if (_heaps is not { } hp || hp.Version == _compactFailedAt) return default;
        if (nowMs - _lastFrameCompactMs < FluentGpu.Render.Tiles.TileMemory.FrameCompactSpacingMs) return default;
        if (hp.FragmentBytes <= FluentGpu.Render.Tiles.TileMemory.FragmentCapHeaps * (long)TileHeapPool.HeapBytes) return default;
        _lastFrameCompactMs = nowMs;
        return PlanMoves(hp);
    }

    private ReadOnlySpan<HeapMove> PlanMoves(TileHeapPool hp)
    {
        int victim = hp.Sparsest();
        if (victim < 0 || hp.FreeBlocksExcept(victim) < hp.UsedBlocks(victim)) { _compactFailedAt = hp.Version; return default; }
        int n = 0;
        bool ok = true;
        for (int i = 0; i < _tiles.Length + _scratch.Length && ok; i++)
        {
            ref Entry e = ref At(i);
            if (e.Res == null || e.HeapSlot != victim + 1) continue;
            if (e.InUse || e.NeedsInit) { ok = false; break; }   // (never at idle) a leased or never-initialized surface stays put
            if (!hp.Allocate(e.Blocks, victim, false, out int h, out int b)) { ok = false; break; }
            D3D12_RESOURCE_DESC rd = TargetDesc(e.W, e.H);
            D3D12_CLEAR_VALUE cv = default;
            cv.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            ID3D12Resource* res = null;
            if (_device->CreatePlacedResource(hp.Heap(h), (ulong)b * TileHeapPool.BlockBytes, &rd,
                    D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COPY_DEST, &cv, __uuidof<ID3D12Resource>(), (void**)&res) < 0 || res == null)
            {
                hp.Free(h, b, e.Blocks);
                ok = false; break;
            }
            if (n == _moves.Length) Array.Resize(ref _moves, n * 2);
            _moves[n++] = new HeapMove { Slot = i, Old = e.Res, New = res, OldState = e.State, NewHeapSlot = h + 1, NewBlock = b };
        }
        if (!ok)
        {
            for (int k = 0; k < n; k++)
            {
                _moves[k].New->Release();
                hp.Free(_moves[k].NewHeapSlot - 1, _moves[k].NewBlock, At(_moves[k].Slot).Blocks);
            }
            _compactFailedAt = hp.Version;
            return default;
        }
        return new ReadOnlySpan<HeapMove>(_moves, 0, n);
    }

    /// <summary>The copies of <see cref="PlanCompaction"/>'s moves are on the GPU behind <paramref name="fence"/>: each tile now
    /// IS its new texture (same pixels, same serial, same write record), resting in PIXEL_SHADER_RESOURCE; the old texture retires
    /// behind that fence and its run returns to the emptied heap at the drain.</summary>
    public void CommitMoves(ReadOnlySpan<HeapMove> moves, ulong fence)
    {
        for (int k = 0; k < moves.Length; k++)
        {
            ref readonly HeapMove m = ref moves[k];
            ref Entry e = ref At(m.Slot);
            // the old placed texture retires behind the copy (and any frame still sampling it); its run frees at the drain
            long bytes = LayerTargetBucket.Bytes(e.W, e.H);
            _retired.Add(new Retired { Res = m.Old, Fence = Math.Max(e.LastUseFence, fence), Bytes = bytes, HeapSlot = e.HeapSlot, Block = e.Block, Blocks = e.Blocks });
            Interlocked.Add(ref _retiredBytes, bytes);
            Interlocked.Increment(ref _retiredCount);
            // the tile keeps everything else (serial, write record, created turn: its pixels are the same)
            e.Res = m.New;
            e.HeapSlot = m.NewHeapSlot; e.Block = m.NewBlock;
            e.State = D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
            e.SrvBanks = 0;   // the next turn writes the new texture's SRV into its own bank
            e.LastUseFence = Math.Max(e.LastUseFence, fence);   // the copy writes the NEW texture at that fence: no retire before it
            _device->CreateRenderTargetView(e.Res, null, Rtv(m.Slot));
            PlacedCreated++;
            Compacted++;
        }
    }

    // tile k, or scratch k - tileCap (the RTV heap's index space)
    private ref Entry At(int k) => ref (k < _tiles.Length ? ref _tiles[k] : ref _scratch[k - _tiles.Length]);

    /// <summary>Surfaces moved by idle compaction since the pool was built.</summary>
    public long Compacted { get; private set; }

    /// <summary>Release every EMPTY tile heap now (a hidden window's memory release: nothing composites).</summary>
    public void ReleaseEmptyHeaps()
    {
        if (_heaps is null) return;
        while (_heaps.ReleaseOneEmpty()) { }
    }

    /// <summary>Retire (behind its last-use fence) the texture of every tile slot the <see cref="SliceTable"/> released this
    /// turn (<c>CompositeFrame.TrimSurfaces</c>: slots no tile holds). The slot's next raster re-creates its texture
    /// (<see cref="EnsureTile"/>). The ONLY way a tile texture is trimmed.</summary>
    public void TrimTiles(ReadOnlySpan<int> slots)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            int slot = slots[i];
            if ((uint)slot >= (uint)_tiles.Length) continue;
            ref Entry e = ref _tiles[slot];
            if (e.Res != null) Retire(ref e);
        }
    }

    /// <summary>Close the turn: every scratch lease returns to the free list.</summary>
    public void EndFrame()
    {
        for (int i = 0; i < _scratch.Length; i++) _scratch[i].InUse = false;
    }

    private void Retire(ref Entry e)
    {
        if (e.Res == null) { e = default; e.SrvBanks = 0; return; }
        long retiredBytes = LayerTargetBucket.Bytes(e.W, e.H);
        _retired.Add(new Retired { Res = e.Res, Fence = e.LastUseFence, Bytes = retiredBytes, HeapSlot = e.HeapSlot, Block = e.Block, Blocks = e.Blocks });
        Interlocked.Add(ref _retiredBytes, retiredBytes);
        Interlocked.Increment(ref _retiredCount);
        e = default;
        e.SrvBanks = 0;
    }

    /// <summary>Retire every texture (device recovery / teardown — the caller has drained the GPU).</summary>
    public void ReleaseAll()
    {
        for (int i = 0; i < _tiles.Length; i++)
            if (_tiles[i].Res != null)
            {
                if (_tiles[i].HeapSlot == 0) D3D12MemoryDiagnostics.Release(_tiles[i].Res, "Tiles.Surface");
                _tiles[i].Res->Release(); _tiles[i] = default; _tiles[i].SrvBanks = 0;
            }
        for (int i = 0; i < _scratch.Length; i++)
            if (_scratch[i].Res != null)
            {
                if (_scratch[i].HeapSlot == 0) D3D12MemoryDiagnostics.Release(_scratch[i].Res, "Tiles.Surface");
                _scratch[i].Res->Release(); _scratch[i] = default; _scratch[i].SrvBanks = 0;
            }
        foreach (var r in _retired) { if (r.HeapSlot == 0) D3D12MemoryDiagnostics.Release(r.Res, "Tiles.Surface"); r.Res->Release(); }
        _retired.Clear();
        _heaps?.ReleaseAll();   // every placed resource is released above
        Interlocked.Exchange(ref _retiredBytes, 0);
        Interlocked.Exchange(ref _retiredCount, 0);
    }

    // ── tiles ─────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The texture behind tile surface slot <paramref name="slot"/> at exactly <paramref name="w"/>×<paramref name="h"/>
    /// (created on first use or when the extent changed — the old texture retires behind the fence). Marks the slot used
    /// this turn and bumps its content serial (the caller is about to raster into it).</summary>
    public ID3D12Resource* EnsureTile(int slot, int w, int h, ulong frameFence)
    {
        ref Entry e = ref _tiles[slot];
        if (e.Res == null || e.W != w || e.H != h)
        {
            Retire(ref e);
            e.Res = CreatePooled(w, h, "Tiles.Surface", out e.HeapSlot, out e.Block, out e.Blocks);
            e.W = w; e.H = h;
            // a placed tile starts in RENDER_TARGET and is aliased in + discarded by the raster's barrier batch (TakeTileInit)
            e.NeedsInit = e.HeapSlot != 0;
            e.State = e.NeedsInit ? D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_RENDER_TARGET : D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
            _device->CreateRenderTargetView(e.Res, null, Rtv(slot));
            e.CreatedTurn = _turn;
        }
        e.LastTurn = _turn;
        e.LastUseFence = frameFence;
        e.Serial++;
        return e.Res;
    }

    /// <summary>A placed tile slot the composite SAMPLES this turn: stamps its last-use fence (a later trim retires the
    /// texture only once the GPU has passed it). False when the slot holds no texture — a placement the backend cannot
    /// honour; the caller skips it and counts it (<c>IGpuDevice.LastLostPlacements</c>, must be 0).</summary>
    public bool TouchTile(int slot, ulong frameFence)
    {
        if ((uint)slot >= (uint)_tiles.Length) return false;
        ref Entry e = ref _tiles[slot];
        if (e.Res == null) return false;
        e.LastTurn = _turn;
        e.LastUseFence = frameFence;
        return true;
    }

    public uint TileSerial(int slot) => (uint)slot < (uint)_tiles.Length ? _tiles[slot].Serial : 0u;

    /// <summary>The slot's texture was PLACED this turn on memory another tile may have used: true once, and the caller's
    /// barrier batch must alias it in (and discard it) before the raster — whose whole-surface CLEAR then defines every pixel,
    /// as a committed texture's zeroed memory never needed to (<see cref="TileFresh"/> forces that raster whole).</summary>
    public bool TakeTileInit(int slot)
    {
        if ((uint)slot >= (uint)_tiles.Length || !_tiles[slot].NeedsInit) return false;
        _tiles[slot].NeedsInit = false;
        return true;
    }

    /// <summary>The tile slot's texture was created THIS turn (by <see cref="EnsureTile"/>): it holds no previous pixels, so
    /// a partial raster into it must raster whole.</summary>
    public bool TileFresh(int slot) => (uint)slot < (uint)_tiles.Length && _tiles[slot].Res != null && _tiles[slot].CreatedTurn == _turn;

    /// <summary>Record what the raster that produced the slot's current serial wrote: only <paramref name="damage"/> (tile
    /// px) when <paramref name="partial"/>, else the whole surface. The partial-present diff repaints just that part of the
    /// tile's placement when its serial moved by exactly this raster.</summary>
    public void NoteTileWrite(int slot, bool partial, in PixelRect damage)
    {
        if ((uint)slot >= (uint)_tiles.Length) return;
        _tiles[slot].LastPartial = partial;
        _tiles[slot].LastDamage = partial ? damage : default;
    }

    /// <summary>What the slot's last raster wrote (see <see cref="NoteTileWrite"/>); false = the whole surface.</summary>
    public bool TileLastWrite(int slot, out PixelRect damage)
    {
        damage = default;
        if ((uint)slot >= (uint)_tiles.Length || !_tiles[slot].LastPartial) return false;
        damage = _tiles[slot].LastDamage;
        return true;
    }
    public ID3D12Resource* TileResource(int slot) => _tiles[slot].Res;
    public D3D12_CPU_DESCRIPTOR_HANDLE TileRtv(int slot) => Rtv(slot);
    public D3D12_GPU_DESCRIPTOR_HANDLE TileSrv(int slot) => Srv(ref _tiles[slot], slot);
    public D3D12_RESOURCE_STATES TileState(int slot) => _tiles[slot].State;
    public void SetTileState(int slot, D3D12_RESOURCE_STATES s) => _tiles[slot].State = s;

    // ── scratch ───────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Lease a scratch surface of at least <paramref name="w"/>×<paramref name="h"/> (bucketed with
    /// <see cref="LayerTargetBucket.Dim"/>) for the rest of this turn. −1 when every scratch slot is leased.</summary>
    public int AcquireScratch(int w, int h, ulong frameFence)
    {
        w = LayerTargetBucket.Dim(Math.Max(1, w));
        h = LayerTargetBucket.Dim(Math.Max(1, h));
        int best = -1;
        long bestArea = long.MaxValue;
        for (int i = 0; i < _scratch.Length; i++)
        {
            ref Entry e = ref _scratch[i];
            if (e.InUse || e.Retained || e.Res == null || e.W < w || e.H < h) continue;
            long area = (long)e.W * e.H;
            if (area > 4L * w * h) continue;   // far too large: create a right-sized one instead
            if (area < bestArea) { bestArea = area; best = i; }
        }
        if (best < 0)
        {
            for (int i = 0; i < _scratch.Length && best < 0; i++) if (_scratch[i].Res == null) best = i;
            if (best < 0)
            {
                // Every slot holds a texture: replace the least recently used idle one — never one used THIS turn. Its SRV
                // lives in this turn's descriptor bank, and draws recorded earlier in the same command list (a blur level, a
                // group source released after use) read that descriptor when the GPU executes them: re-creating the texture
                // rewrote it under them and they sampled the new, uninitialised surface (a blank or garbage group / blur for
                // that frame, kept by the partial-present PRESERVE route until something dirtied it again).
                int lru = int.MaxValue;
                for (int i = 0; i < _scratch.Length; i++)
                    if (!_scratch[i].InUse && _scratch[i].LastTurn < _turn && _scratch[i].LastTurn < lru) { lru = _scratch[i].LastTurn; best = i; }
                if (best >= 0) _scratch[best].Retained = false;
                if (best < 0) { ScratchRefused++; return -1; }
            }
            ref Entry n = ref _scratch[best];
            Retire(ref n);
            n.Res = CreatePooled(w, h, "Tiles.Scratch", out n.HeapSlot, out n.Block, out n.Blocks);
            n.W = w; n.H = h;
            // a placed scratch starts in RENDER_TARGET; its first barrier aliases it in and clears it whole (TakeScratchInit)
            n.NeedsInit = n.HeapSlot != 0;
            n.State = n.NeedsInit ? D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_RENDER_TARGET : D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
            _device->CreateRenderTargetView(n.Res, null, Rtv(_tileCap + best));
        }
        ref Entry s = ref _scratch[best];
        ScratchLeases++; ScratchPx += (long)w * h;
        s.Retained = false;   // an evicted retained result (every slot held a texture): its key no longer resolves
        s.InUse = true;
        s.LastTurn = _turn;
        s.LastUseMs = Environment.TickCount64;
        s.LastUseFence = frameFence;
        return best;
    }

    /// <summary>Scratch leases this turn and their bucketed pixel area — the OFFSCREEN work the composite needed
    /// (degraded segments, groups, self-blurs, acrylic backdrops, inline layers inside tiles).</summary>
    public int ScratchLeases { get; private set; }
    /// <summary>Scratch leases REFUSED this turn (every slot was leased) — whatever asked drew nothing. Expected 0; the
    /// composite ORs it into the raster's evidence flags and the device counters (evidence-diagnostics §A.3).</summary>
    public int ScratchRefused { get; private set; }
    public long ScratchPx { get; private set; }

    /// <summary>Retire every scratch texture, retained results included (each behind its fence), so the next leases create
    /// textures of exactly their bucket size. A probe's control between two captures: a sampled route (an upsample, a blur
    /// chain) maps its coordinates through the leased texture's size, and a larger pooled texture can move a coordinate
    /// across the filter's fixed-point weight step (≤ 1/255 on a gradient). Between frames only (render thread parked).</summary>
    public void DropScratch()
    {
        for (int i = 0; i < _scratch.Length; i++) Retire(ref _scratch[i]);
    }

    /// <summary>Scratch <paramref name="i"/> was PLACED this lease on memory another surface may have used: true once, and the
    /// caller (the scratch's first barrier) must alias it in and clear it whole to transparent black — what a committed texture
    /// starts with — before anything draws into or samples it.</summary>
    public bool TakeScratchInit(int i)
    {
        if ((uint)i >= (uint)_scratch.Length || !_scratch[i].NeedsInit) return false;
        _scratch[i].NeedsInit = false;
        return true;
    }

    public void ReleaseScratch(int i) { if ((uint)i < (uint)_scratch.Length && !_scratch[i].Retained) _scratch[i].InUse = false; }

    /// <summary>The scratch retained under <paramref name="key"/> by an earlier turn, leased for this one (−1 = none);
    /// <paramref name="aux"/> = what <see cref="Retain"/> stored with it.</summary>
    public int FindRetained(ulong key, ulong frameFence, out int aux)
    {
        for (int i = 0; i < _scratch.Length; i++)
        {
            ref Entry e = ref _scratch[i];
            if (!e.Retained || e.RetainKey != key || e.Res == null) continue;
            e.InUse = true;
            e.LastTurn = _turn;
            e.LastUseMs = Environment.TickCount64;
            e.LastUseFence = frameFence;
            aux = e.RetainAux;
            return i;
        }
        aux = 0;
        return -1;
    }

    /// <summary><see cref="FindRetained"/> for a result about to be REPAIRED in place (an unblurred group surface patched over
    /// the pixels that changed — <c>GroupDelta</c>): −1 unless a result is retained under <paramref name="key"/> AND nothing
    /// has drawn it this turn yet (it is about to stop being that content). Earlier turns' reads of it precede this turn's
    /// writes on the one queue.</summary>
    public int FindRetainedForRepair(ulong key, ulong frameFence)
    {
        for (int i = 0; i < _scratch.Length; i++)
        {
            ref Entry e = ref _scratch[i];
            if (!e.Retained || e.RetainKey != key || e.Res == null) continue;
            if (e.LastTurn == _turn) return -1;
            e.InUse = true;
            e.LastTurn = _turn;
            e.LastUseFence = frameFence;
            return i;
        }
        return -1;
    }

    /// <summary>Keep scratch <paramref name="i"/> (leased this turn) across turns under <paramref name="key"/>, replacing
    /// whatever was retained under it before — within <paramref name="capBytes"/> of retained surfaces in all
    /// (<c>TileBudget.RetainedBytesCap</c>): past it the least recently used retained results NOT used this turn return to
    /// the pool first; a result that still does not fit is simply not retained (recomputed next time).</summary>
    public void Retain(int i, ulong key, int aux, long capBytes = long.MaxValue)
    {
        if ((uint)i >= (uint)_scratch.Length) return;
        for (int k = 0; k < _scratch.Length; k++)
            if (k != i && _scratch[k].Retained && _scratch[k].RetainKey == key) _scratch[k].Retained = false;
        ref Entry e = ref _scratch[i];
        long mine = LayerTargetBucket.Bytes(e.W, e.H);
        long held = RetainedBytes - (e.Retained ? mine : 0L);
        while (held + mine > capBytes)
        {
            int lru = -1, oldest = int.MaxValue;
            for (int k = 0; k < _scratch.Length; k++)
                if (k != i && _scratch[k].Retained && _scratch[k].LastTurn < _turn && _scratch[k].LastTurn < oldest) { oldest = _scratch[k].LastTurn; lru = k; }
            if (lru < 0) { e.Retained = false; return; }
            _scratch[lru].Retained = false;
            held -= LayerTargetBucket.Bytes(_scratch[lru].W, _scratch[lru].H);
        }
        e.Retained = true;
        e.RetainKey = key;
        e.RetainAux = aux;
    }

    /// <summary>Scratch surfaces currently holding a retained result.</summary>
    public int RetainedCount
    {
        get { int n = 0; for (int i = 0; i < _scratch.Length; i++) if (_scratch[i].Retained) n++; return n; }
    }
    public ID3D12Resource* ScratchResource(int i) => _scratch[i].Res;
    public int ScratchW(int i) => _scratch[i].W;
    public int ScratchH(int i) => _scratch[i].H;
    public D3D12_CPU_DESCRIPTOR_HANDLE ScratchRtv(int i) => Rtv(_tileCap + i);
    public D3D12_GPU_DESCRIPTOR_HANDLE ScratchSrv(int i) => Srv(ref _scratch[i], _tileCap + i);
    public D3D12_RESOURCE_STATES ScratchState(int i) => _scratch[i].State;
    public void SetScratchState(int i, D3D12_RESOURCE_STATES s) => _scratch[i].State = s;

    // ── census ────────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Bytes held by scratch surfaces currently retaining a content-keyed result (groups, self-blurs, backdrops).</summary>
    public long RetainedBytes
    {
        get
        {
            long b = 0;
            for (int i = 0; i < _scratch.Length; i++)
                if (_scratch[i].Retained && _scratch[i].Res != null) b += LayerTargetBucket.Bytes(_scratch[i].W, _scratch[i].H);
            return b;
        }
    }

    /// <summary>Pooled-vs-in-use bytes (tile surfaces count as retained pins; scratch as in-use / free).</summary>
    public LayerTargetCensus TargetCensus
    {
        get
        {
            LayerTargetCensus c = default;
            for (int i = 0; i < _tiles.Length; i++)
                if (_tiles[i].Res != null) c = c.WithSlot(LayerTargetBucket.Bytes(_tiles[i].W, _tiles[i].H), inUse: false, retained: true);
            for (int i = 0; i < _scratch.Length; i++)
                if (_scratch[i].Res != null)
                    c = c.WithSlot(LayerTargetBucket.Bytes(_scratch[i].W, _scratch[i].H), _scratch[i].InUse && !_scratch[i].Retained, retained: _scratch[i].Retained);
            c = c.WithRetiredTotal(Interlocked.Read(ref _retiredBytes), Volatile.Read(ref _retiredCount));
            return c;
        }
    }

    /// <summary>The surface census (diagnostics, render thread): tile textures by size, and every scratch texture with
    /// what it is doing (leased this frame, holding a retained result, idle in the pool), plus fence-retired bytes.</summary>
    public string SurfaceCensus()
    {
        const double MiB = 1024.0 * 1024.0;
        var sb = new System.Text.StringBuilder(1024);
        var tileSizes = new SortedDictionary<string, (int N, long B)>(StringComparer.Ordinal);
        long tileBytes = 0; int tileN = 0;
        for (int i = 0; i < _tiles.Length; i++)
        {
            if (_tiles[i].Res == null) continue;
            long b = LayerTargetBucket.Bytes(_tiles[i].W, _tiles[i].H);
            string k = _tiles[i].W + "x" + _tiles[i].H;
            var v = tileSizes.GetValueOrDefault(k); tileSizes[k] = (v.N + 1, v.B + b);
            tileBytes += b; tileN++;
        }
        long inUse = 0, retained = 0, idle = 0; int nIn = 0, nRet = 0, nIdle = 0;
        var scratchSizes = new SortedDictionary<string, (int N, long B)>(StringComparer.Ordinal);
        for (int i = 0; i < _scratch.Length; i++)
        {
            ref Entry e = ref _scratch[i];
            if (e.Res == null) continue;
            long b = LayerTargetBucket.Bytes(e.W, e.H);
            string state = e.Retained ? "retained" : e.InUse ? "leased" : "idle";
            if (e.Retained) { retained += b; nRet++; } else if (e.InUse) { inUse += b; nIn++; } else { idle += b; nIdle++; }
            string k = state + " " + e.W + "x" + e.H;
            var v = scratchSizes.GetValueOrDefault(k); scratchSizes[k] = (v.N + 1, v.B + b);
        }
        sb.Append("surface-census tiles=").Append(tileN).Append(' ').Append((tileBytes / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(" MiB")
          .Append(" scratch leased=").Append(nIn).Append('/').Append((inUse / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
          .Append(" retained=").Append(nRet).Append('/').Append((retained / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
          .Append(" idle=").Append(nIdle).Append('/').Append((idle / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
          .Append(" retired=").Append((Interlocked.Read(ref _retiredBytes) / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(" MiB");
        if (_heaps is { } hp)
            sb.Append(" heaps=").Append(hp.HeapCount).Append('/').Append((hp.HeldBytes / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
              .Append(" MiB used=").Append((hp.UsedBytes / MiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
              .Append(" MiB created=").Append(hp.HeapCreates).Append(" released=").Append(hp.HeapReleases)
              .Append(" placed=").Append(PlacedCreated).Append('/').Append(PlacedReleased).Append(hp.NotZeroed ? " notZeroed" : "");
        sb.AppendLine();
        foreach (var kv in tileSizes) sb.Append("  tile ").Append(kv.Key).Append(" x").Append(kv.Value.N).Append(' ').Append((kv.Value.B / MiB).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).AppendLine(" MiB");
        foreach (var kv in scratchSizes) sb.Append("  scratch ").Append(kv.Key).Append(" x").Append(kv.Value.N).Append(' ').Append((kv.Value.B / MiB).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).AppendLine(" MiB");
        return sb.ToString();
    }

    /// <summary>Bytes held by tile surface textures.</summary>
    public long TileBytes
    {
        get { long b = 0; for (int i = 0; i < _tiles.Length; i++) if (_tiles[i].Res != null) b += LayerTargetBucket.Bytes(_tiles[i].W, _tiles[i].H); return b; }
    }

    // ── internals ─────────────────────────────────────────────────────────────────────────────────────────────────
    private D3D12_CPU_DESCRIPTOR_HANDLE Rtv(int index)
    {
        var h = _rtvStart;
        h.ptr += (nuint)index * _rtvInc;
        return h;
    }

    private D3D12_GPU_DESCRIPTOR_HANDLE Srv(ref Entry e, int index)
    {
        int slot = _bank * (_tileCap + ScratchCap) + index;
        // A bank's descriptor of this entry is written once per texture, not once per turn: it describes the same resource
        // until the entry's texture is replaced (Retire, a heap compaction), which clears the mask. A bank is the submission
        // ring's slot, reused only after the frame that read it retired, so rewriting it then was never needed for safety;
        // it cost one CreateShaderResourceView per placed surface per turn, whatever the turn changed.
        uint bank = 1u << _bank;
        if ((e.SrvBanks & bank) == 0)
        {
            var cpu = _srvCpuStart;
            cpu.ptr += (nuint)slot * _srvInc;
            D3D12_SHADER_RESOURCE_VIEW_DESC sd = default;
            sd.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            sd.ViewDimension = D3D12_SRV_DIMENSION.D3D12_SRV_DIMENSION_TEXTURE2D;
            sd.Shader4ComponentMapping = 0x1688;   // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
            sd.Anonymous.Texture2D.MipLevels = 1;
            _device->CreateShaderResourceView(e.Res, &sd, cpu);
            e.SrvBanks |= bank;
        }
        var gpu = _srvGpuStart;
        gpu.ptr += (ulong)slot * _srvInc;
        return gpu;
    }

    /// <summary>A tile or scratch texture: placed on a free block run of the pooled heaps (<see cref="TileHeapPool"/>), else (no
    /// heaps, a texture larger than half a heap, a heap that cannot be created) a committed texture as before.</summary>
    private ID3D12Resource* CreatePooled(int w, int h, string name, out int heapSlot, out int block, out int blocks)
    {
        heapSlot = 0; block = 0; blocks = 0;
        if (_heaps is null) return CreateTarget(w, h, name);
        D3D12_RESOURCE_DESC rd = TargetDesc(w, h);
        var info = _device->GetResourceAllocationInfo(0, 1, &rd);
        int n = TileHeapPool.BlocksFor(info.SizeInBytes);
        if (n == 0 || info.Alignment > TileHeapPool.BlockBytes || !_heaps.Allocate(n, out int hp, out int b))
            return CreateTarget(w, h, name);
        D3D12_CLEAR_VALUE cv = default;
        cv.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
        ID3D12Resource* res = null;
        if (_device->CreatePlacedResource(_heaps.Heap(hp), (ulong)b * TileHeapPool.BlockBytes, &rd,
                D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_RENDER_TARGET, &cv, __uuidof<ID3D12Resource>(), (void**)&res) < 0 || res == null)
        {
            _heaps.Free(hp, b, n);
            return CreateTarget(w, h, name);
        }
        PlacedCreated++;
        heapSlot = hp + 1; block = b; blocks = n;
        return res;
    }

    private static D3D12_RESOURCE_DESC TargetDesc(int w, int h)
    {
        D3D12_RESOURCE_DESC rd = default;
        rd.Dimension = D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        rd.Width = (ulong)w; rd.Height = (uint)h; rd.DepthOrArraySize = 1; rd.MipLevels = 1;
        rd.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM; rd.SampleDesc.Count = 1;
        rd.Layout = D3D12_TEXTURE_LAYOUT.D3D12_TEXTURE_LAYOUT_UNKNOWN;
        rd.Flags = D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
        return rd;
    }

    private ID3D12Resource* CreateTarget(int w, int h, string name)
    {
        _committedCreated++;
        D3D12_HEAP_PROPERTIES hp = default; hp.Type = D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC rd = TargetDesc(w, h);
        ulong bytes = D3D12MemoryDiagnostics.AllocationBytes(_device, &rd);
        // Optimized clear value = transparent black: every tile / scratch pass begins with a CLEAR to exactly that.
        D3D12_CLEAR_VALUE cv = default;
        cv.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
        ID3D12Resource* res;
        Check(_device->CreateCommittedResource(&hp, D3D12_HEAP_FLAGS.D3D12_HEAP_FLAG_NONE, &rd,
            D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, &cv, __uuidof<ID3D12Resource>(), (void**)&res), name);
        D3D12MemoryDiagnostics.Track(res, "Tiles.Surface", bytes != 0 ? bytes : (ulong)w * (ulong)h * 4UL);
        return res;
    }

    public void Dispose()
    {
        ReleaseAll();
        if (_rtvHeap != null) { D3D12MemoryDiagnostics.Release(_rtvHeap, "Tiles.RtvHeap"); _rtvHeap->Release(); _rtvHeap = null; }
        if (_srvHeap != null) { D3D12MemoryDiagnostics.Release(_srvHeap, "Tiles.SrvHeap"); _srvHeap->Release(); _srvHeap = null; }
    }
}
