using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace FluentGpu.Rhi.D3D12;

/// <summary>
/// ONE persistently-mapped UPLOAD buffer per frame-in-flight, bump-allocated by every draw pipeline that used to own a
/// private worst-case instance ring (round-rect, shadow, arc, polyline, gradient, image, and the path lane's
/// vertex+index+instance blocks). The sizing/growth RULE lives in the engine-free
/// <see cref="UploadArenaPolicy"/> (headlessly gated); this class only owns the COM objects and the mapped pointers.
///
/// <para><b>Why:</b> nine private rings × <see cref="D3D12Device.FrameBankDepth"/> banks cost the sum of nine
/// independent worst cases (≈1.5 MiB per bank, 4.4 MiB resident) plus the 64 KiB placement granule each committed
/// buffer is padded to — while a real frame records a small fraction of ONE of them. On a UMA adapter every
/// CPU-visible heap is pinned host memory (the Adreno maps UPLOAD heaps PAGE_WRITECOMBINE and keeps the whole segment
/// resident), so those bytes are working set, not "GPU memory somewhere else".</para>
///
/// <para><b>Fence discipline (the invariant to preserve):</b> the device calls <see cref="BeginFrame"/> only after
/// the ring slot's fence value proved the submit that last used that bank has retired, so replacing the bank's
/// buffer there cannot race an in-flight GPU read. Growth happens ONLY there — never mid-frame — because a GPU virtual
/// address handed out by <see cref="TryReserve"/> must stay valid until the frame's LAST flush executes, and this
/// backend flushes several times per submit (one per layer/segment boundary). A frame that outgrows its bank is served
/// from OVERFLOW CHUNKS: extra mapped buffers created on the spot and owned by the bank, so every address already handed
/// out stays valid and nothing is dropped. They are released at the bank's next fenced <see cref="BeginFrame"/>, which
/// grows the bank itself to the frame's whole demand instead. Only a device that cannot create a buffer refuses.</para>
/// </summary>
internal sealed unsafe class UploadArena : IDisposable
{
    /// <summary>Per-bank starting size and ceiling — owned by <see cref="UploadArenaPolicy"/> (which also carries the
    /// full-frame worst case they are justified against, and the headless gate that asserts the ceiling still covers
    /// it). 3 × 384 KiB at launch (1.125 MiB) replaces the nine fixed rings' 3 × ≈1.48 MiB (4.45 MiB).</summary>
    internal const uint InitialBytes = UploadArenaPolicy.DefaultInitialBytes;
    internal const uint MaxBytes = UploadArenaPolicy.DefaultMaxBytes;

    private readonly UploadArenaPolicy _policy = new(D3D12Device.FrameBankDepth, InitialBytes, MaxBytes);
    private readonly ID3D12Resource*[] _res = new ID3D12Resource*[D3D12Device.FrameBankDepth];
    private readonly nint[] _cpu = new nint[D3D12Device.FrameBankDepth];   // persistently mapped base
    private readonly ulong[] _gpu = new ulong[D3D12Device.FrameBankDepth];
    private ID3D12Device* _device;   // non-owning; the device outlives every pipeline
    private int _bank;

    // Same-frame overflow chunks, MaxChunks per bank (flat: bank * MaxChunks + k). The active bank bumps through its last one.
    private const int MaxChunks = 8;
    private readonly ID3D12Resource*[] _ovRes = new ID3D12Resource*[D3D12Device.FrameBankDepth * MaxChunks];
    private readonly nint[] _ovCpu = new nint[D3D12Device.FrameBankDepth * MaxChunks];
    private readonly ulong[] _ovGpu = new ulong[D3D12Device.FrameBankDepth * MaxChunks];
    private readonly uint[] _ovCap = new uint[D3D12Device.FrameBankDepth * MaxChunks];
    private readonly int[] _ovCount = new int[D3D12Device.FrameBankDepth];
    private uint _ovCursor;     // bump offset into the active bank's last chunk
    private uint _ovFrameBytes; // overflow bytes reserved this frame (the demand the bank grows to)
    private long _ovLive;

    /// <summary>The sizing/growth rule (census + diagnostics read through it).</summary>
    public UploadArenaPolicy Policy => _policy;

    /// <summary>Total bytes the arena holds (all banks) — added to the D3D12 resource census.</summary>
    public long LiveBytes => _policy.LiveBytes + _ovLive;

    /// <summary>True when a reservation was refused during the frame just recorded (⇒ content was dropped and the
    /// banks are growing; the device owes one more full repaint).</summary>
    public bool RefusedThisFrame => _policy.RefusedThisFrame;

    public void Init(ID3D12Device* device)
    {
        _device = device;
        for (int b = 0; b < D3D12Device.FrameBankDepth; b++) Allocate(b, _policy.InitialBytes);
    }

    /// <summary>Select this frame's bank (by <see cref="SubmissionRing"/> slot) and reset the bump cursor, growing the
    /// bank first if a previous frame asked for more. The bank is fenced at this point — see the type doc.</summary>
    public void BeginFrame(int slot)
    {
        bool grow = _policy.BeginFrame(slot, out int bank, out uint growTo);
        ReleaseChunks(bank);   // fenced with the bank: its last frame's overflow is no longer read
        if (grow) Allocate(bank, growTo);
        _bank = bank;
        _ovCursor = 0;
        _ovFrameBytes = 0;
    }

    /// <summary>
    /// Reserve <paramref name="bytes"/> of this frame's arena. On success <paramref name="cpu"/> is the mapped address
    /// to write and <paramref name="gva"/> the matching GPU virtual address (16-byte aligned — what a root
    /// StructuredBuffer SRV / vertex / index view requires). On failure nothing is consumed and the caller must record
    /// NOTHING (its command-list state stays untouched, like the old over-cap drop path).
    /// </summary>
    public bool TryReserve(int bytes, out byte* cpu, out ulong gva)
    {
        cpu = null;
        gva = 0;
        if (bytes <= 0) return false;
        nint mapped = _cpu[_bank];
        if (mapped == 0) return false;                       // bank could not be (re)allocated — device removed
        if (_policy.Fits((uint)bytes) && _policy.TryReserve((uint)bytes, out uint off))
        {
            cpu = (byte*)mapped + off;
            gva = _gpu[_bank] + off;
            return true;
        }
        return TryReserveOverflow((uint)bytes, out cpu, out gva) || _policy.TryReserve((uint)bytes, out _);   // the last: the refusal's bookkeeping
    }

    // The bank is full: bump through the bank's last overflow chunk, opening a new one (at least the bank's size, a whole
    // 64 KiB granule) when it cannot hold the reservation. Every address handed out earlier in the frame stays valid.
    private bool TryReserveOverflow(uint bytes, out byte* cpu, out ulong gva)
    {
        cpu = null; gva = 0;
        const uint Align = UploadArenaPolicy.Alignment, Granule = 64 * 1024;
        uint size = (bytes + Align - 1) & ~(Align - 1);
        int n = _ovCount[_bank], at = _bank * MaxChunks + n - 1;
        uint start = (_ovCursor + Align - 1) & ~(Align - 1);
        if (n == 0 || start + size > _ovCap[at])
        {
            if (n == MaxChunks) return false;
            uint want = Math.Max(size, Math.Max(_policy.BytesOf(_bank), UploadArenaPolicy.DefaultInitialBytes));
            want = (want + Granule - 1) / Granule * Granule;
            if (!CreateMapped(want, out ID3D12Resource* res, out nint p, out ulong g)) return false;
            at = _bank * MaxChunks + n;
            _ovRes[at] = res; _ovCpu[at] = p; _ovGpu[at] = g; _ovCap[at] = want;
            _ovCount[_bank] = n + 1;
            _ovLive += want;
            D3D12MemoryDiagnostics.Track(res, "Upload.Arena.Overflow", want);
            start = 0;
        }
        cpu = (byte*)_ovCpu[at] + start;
        gva = _ovGpu[at] + start;
        _ovCursor = start + size;
        _ovFrameBytes += size;
        _policy.NoteOverflow(_policy.Cursor + _ovFrameBytes);   // the bank grows to this whole frame at its next BeginFrame
        return true;
    }

    private void ReleaseChunks(int bank)
    {
        for (int k = 0; k < _ovCount[bank]; k++)
        {
            int at = bank * MaxChunks + k;
            if (_ovRes[at] == null) continue;
            _ovRes[at]->Unmap(0, null);
            D3D12MemoryDiagnostics.Release(_ovRes[at], "Upload.Arena.Overflow");
            _ovRes[at]->Release();
            _ovLive -= _ovCap[at];
            _ovRes[at] = null; _ovCpu[at] = 0; _ovGpu[at] = 0; _ovCap[at] = 0;
        }
        _ovCount[bank] = 0;
    }

    // (Re)create ONE bank at `bytes`. The old buffer is released immediately: BeginFrame is the only caller and the
    // device fenced this bank's last submit before it ran, so nothing in flight can still be reading it. A failure
    // (device removed) leaves the bank null and every reservation on it refuses — the pipelines then drop their runs
    // instead of writing through a stale pointer, which is the same posture the image store takes on a lost device.
    private void Allocate(int bank, uint bytes)
    {
        if (_device == null) return;
        Release(bank);
        if (!CreateMapped(bytes, out ID3D12Resource* res, out nint p, out ulong g)) return;
        _res[bank] = res;
        _cpu[bank] = p;
        _gpu[bank] = g;
        D3D12MemoryDiagnostics.Track(res, $"Upload.Arena[{bank}]", bytes);
        _policy.NoteGrown(bank, bytes);
    }

    // One persistently mapped UPLOAD buffer of `bytes`; false (nothing created) when the device refuses.
    private bool CreateMapped(uint bytes, out ID3D12Resource* created, out nint cpu, out ulong gpu)
    {
        created = null; cpu = 0; gpu = 0;
        if (_device == null) return false;
        D3D12_HEAP_PROPERTIES hp = default;
        hp.Type = D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_UPLOAD;
        D3D12_RESOURCE_DESC rd = default;
        rd.Dimension = D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_BUFFER;
        rd.Width = bytes;
        rd.Height = 1;
        rd.DepthOrArraySize = 1;
        rd.MipLevels = 1;
        rd.Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        rd.SampleDesc.Count = 1;
        rd.Layout = D3D12_TEXTURE_LAYOUT.D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        rd.Flags = D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_NONE;
        ID3D12Resource* res = null;
        if ((int)_device->CreateCommittedResource(&hp, D3D12_HEAP_FLAGS.D3D12_HEAP_FLAG_NONE, &rd,
                D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_GENERIC_READ, null,
                __uuidof<ID3D12Resource>(), (void**)&res) < 0 || res == null)
            return false;
        void* p;
        if ((int)res->Map(0, null, &p) < 0)
        {
            res->Release();
            return false;
        }
        created = res;
        cpu = (nint)p;
        gpu = res->GetGPUVirtualAddress();
        return true;
    }

    private void Release(int bank)
    {
        if (_res[bank] == null) return;
        _res[bank]->Unmap(0, null);
        D3D12MemoryDiagnostics.Release(_res[bank], "Upload.Arena");
        _res[bank]->Release();
        _res[bank] = null;
        _cpu[bank] = 0;
        _gpu[bank] = 0;
        _policy.NoteReleased(bank);
    }

    public void Dispose()
    {
        for (int b = 0; b < D3D12Device.FrameBankDepth; b++) { ReleaseChunks(b); Release(b); }
        _device = null;
    }
}
