using System.Runtime.InteropServices;
using System.Text;
using FluentGpu.Render;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace FluentGpu.Rhi.D3D12;

/// <summary>Per-draw uniform record for one <c>FillPath</c>/<c>StrokePath</c> (gpu-renderer.md §5), riding the SAME
/// shared root-signature SRV slot (t0) every other SDF pipeline uses (see <see cref="SdfSharedResources"/>). Layout
/// mirrors the HLSL <c>PathInst</c> struct field-for-field (natural StructuredBuffer packing — the exact convention
/// already proven by <see cref="PolylineStrokeInstance"/>/its HLSL <c>Inst</c>): color(4) + m(4) + t(2) + opacity(1)
/// + arcLenPx(1) + trimStart/trimEnd/dashOn/dashOff(4) = 16 floats, 64 bytes. Fills carry TrimStart=0, TrimEnd=1,
/// DashOn=0 — the full-cover window — so ONE shader/PSO serves both opcodes (see <see cref="Hlsl"/>); trim/dash are
/// PER-DRAW UNIFORMS here, never geometry, which is what lets a 60 Hz stroke-trim/dash animation stay a cache hit
/// against <see cref="PathRealizationCache"/> with zero re-tessellation.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PathInstance
{
    public float R, G, B, A;
    public float M11, M12, M21, M22;
    public float Dx, Dy, Opacity, ArcLenPx;
    public float TrimStart, TrimEnd, DashOn, DashOff;
}

/// <summary>One decoded <c>FillPath</c>/<c>StrokePath</c> draw: the <see cref="PathRealizationCache.Shared"/> slab
/// range to resolve/upload (deduped per frame — see <see cref="PathPipeline"/>) plus this draw's uniform record.</summary>
internal struct PathDrawItem
{
    public int VtxStart, VtxCount, IdxStart, IdxCount;
    public PathInstance Inst;
}

/// <summary>
/// The D3D12 TRIANGLELIST lane for tessellated path fills/strokes (gpu-renderer.md §5, BUILD-ROADMAP §1.5) — the
/// first real vertex+index buffer this backend has ever bound (every sibling SDF pipeline instances one shared unit
/// quad as a TRIANGLESTRIP; every image draws the same shared quad through a heap-bound SRV). Geometry comes from
/// <see cref="PathRealizationCache.Shared"/>'s retained slab (tessellated once, off the frame hot path); this
/// pipeline's only per-frame job is (a) copy each DISTINCT realization actually drawn into this frame's own
/// GPU-visible VB/IB exactly once (deduped by a fixed-capacity, open-addressed map reset every <see cref="BeginFrame"/>
/// — zero managed allocation), and (b) issue one <c>DrawIndexedInstanced</c> per path, offsetting the shared root
/// SRV (t0) to that draw's <see cref="PathInstance"/> record (the same GVA-offset mechanism every SDF pipeline uses
/// for its instance bank).
///
/// <para><b>Deliberately v1-simple:</b> the VB, the IB and the SRV instance records are all carved out of the
/// device's shared per-frame <see cref="UploadArena"/> (one persistently-mapped UPLOAD buffer per frame-in-flight,
/// begun under the frame fence) — so a frame that draws no path costs nothing, and the blocks are sized to measured
/// demand instead of a static worst case, growing between frames only (never a resize mid-frame) with
/// <c>_dropped</c>-on-overflow exactly as before. The GPU-resident-slab + per-vertex-PathIdx follow-up (one
/// <c>DrawIndexed</c> per RUN instead of per path) is intentionally descoped; <see cref="DrawsThisFrame"/> /
/// <see cref="UploadBytesThisFrame"/> exist so that decision is data-driven.</para>
///
/// <para><b>The one non-obvious trap (read before touching the <c>RecordAll</c> call site):</b> this pipeline
/// REBINDS the vertex buffer, the index buffer, AND the primitive topology (TRIANGLELIST, not the shared
/// TRIANGLESTRIP). It must therefore be entered/exited via an explicit <see cref="Begin"/> — the SAME pattern
/// <c>D3D12Device.RecordAll</c> uses for <c>PrimKind.Image</c> — and the call site MUST clear
/// <c>_sharedSdfStateBound</c> after binding, never route through <c>NoteSdfPipeBind</c>. If that flag is left
/// <c>true</c>, the NEXT Rect/Arc/Polyline/Gradient run sees "shared SDF state already bound" and skips rebinding
/// the shared quad VB + TRIANGLESTRIP topology — it then draws with THIS pipeline's VB/IB/topology still bound.
/// That is silent, intermittent visual corruption, and no headless gate can catch it (there are no GPU pixels in
/// the VerticalSlice harness) — only a real device with real pixels will ever show it.</para>
/// </summary>
internal sealed unsafe class PathPipeline : IDisposable
{
    // 16 B/vtx ⇒ 1 MiB/frame worst case — the GROWTH CAP, not a standing reservation. Sized for a dozen waveform areas of a
    // few hundred columns each re-tessellated every frame (a PathEl.Morph / PathEl.Space scene: ~1.7k vertices and ~5k
    // indices per 240-point area with its AA fringe); the former 16k/32k cap dropped the last plane of six every frame.
    private const int MaxVertices = 65536;
    private const int MaxIndices = 196608; // 4 B/idx ⇒ 768 KiB/frame worst case — likewise the growth cap
    // The per-block dedupe map (open-addressed, power of two): at its 75 % load the frame opens its next block, which starts a
    // fresh map, so it never fills. Instance records come from the arena, so draws per frame have no cap of their own.
    private const int MapCapacity = 1024;

    private SdfSharedResources _shared = null!;
    private ID3D12PipelineState* _pso;
    // Non-owning; the device outlives every pipeline (D3D12Device.Dispose releases the pipes first). Kept so the three
    // STENCIL PSOs below can be built LAZILY — on the first stencil scope of the process, not at bring-up — which is why
    // the startup PSO count (and the cold-start compile budget) is unchanged for an app that never clips to a path.
    private ID3D12Device* _device;
    // Tier-3 stencil path clip (gpu-renderer.md S6). All three are clones of the fill PSO above:
    //  _psoStencilIncr/_psoStencilDecr — the MASK PRE-PASS: color writes masked off entirely, blend off, stencil ALWAYS
    //    with INCR_SAT (push) / DECR_SAT (inner pop), PS = PSStencilMask (clip(cov - 0.5) => the HARD device-pixel edge
    //    the tier is defined to have; the tessellated AA fringe must not smear the mask).
    //  _psoStencilTest — the NORMAL blended fill/stroke PSO + StencilFunc EQUAL / all ops KEEP / write mask 0, so path
    //    draws INSIDE a scope are masked by the live nesting depth (OMSetStencilRef).
    private ID3D12PipelineState* _psoStencilIncr, _psoStencilDecr, _psoStencilTest;
    private bool _stencilPsosTried;

    // Vertex + index + instance storage all come from the device's SHARED per-frame UploadArena (one persistently-
    // mapped UPLOAD buffer per frame-in-flight) instead of three private FrameCount-deep buffers sized for a static
    // worst case. A frame that draws NO path therefore costs nothing at all — which is most frames.
    private UploadArena _arena = null!;
    // The vertex/index blocks are ONE reservation each, taken at the first Begin of a frame (the VB/IB views must name
    // a fixed base+size for the whole frame, so they cannot grow mid-frame — see UploadArena's lifetime rule). Their
    // size tracks MEASURED demand: start small, grow toward MaxVertices/MaxIndices when a frame overflows, exactly the
    // bounded-growth discipline the arena uses for its banks (and healed the same way — the device arms one more full
    // repaint whenever anything was dropped).
    private const int InitialVertices = 4096;   // 16 B/vtx ⇒ 64 KiB
    private const int InitialIndices = 8192;    // 4 B/idx ⇒ 32 KiB
    private int _geomVerts = InitialVertices, _geomIdx = InitialIndices;
    private int _wantVerts = InitialVertices, _wantIdx = InitialIndices;
    // The largest blocks the arena last granted: a grown block it refuses (its banks grow at the next frame) falls back to
    // these, so that frame still draws what fit before instead of no path at all.
    private int _grantedVerts = InitialVertices, _grantedIdx = InitialIndices;
    // The previous frame's uploads (every block's): an animated scene's next frame wants about as much, and a record that
    // copied spans (a plane holding still in its stagger delay) under-reports it. _spent* = this frame's earlier blocks.
    private int _lastVerts, _lastIdx, _spentVerts, _spentIdx;
    private PathVertex* _vtxBase;
    private uint* _idxBase;
    private D3D12_VERTEX_BUFFER_VIEW _vbView;
    private D3D12_INDEX_BUFFER_VIEW _ibView;
    private bool _geomReady;    // this frame's VB/IB blocks are reserved and bound
    private bool _geomTried;    // …and we only attempt the reservation once per frame
    private int _vtxCursor, _idxCursor, _drawCursor;
    private int _dropped;
    private long _uploadBytes;

    // Fixed-capacity, open-addressed, per-frame dedupe map: (VtxStart,VtxCount,IdxStart,IdxCount) — the realization's
    // identity in PathRealizationCache.Shared's slab (RealizationId is reserved/always-0 today; see PathPipeline's use
    // of this tuple as the dedupe key) -> (VtxBase,IdxBase) already uploaded into THIS frame's VB/IB. Reset in place
    // every BeginFrame (Array.Clear over the same backing array) — never reallocated, so this stays zero-alloc.
    private struct MapSlot { public bool Occupied; public int VtxStart, VtxCount, IdxStart, IdxCount, VtxBase, IdxBase; }
    private readonly MapSlot[] _map = new MapSlot[MapCapacity];
    private int _mapCount;

    public int DroppedInstances => _dropped;
    /// <summary>Paths actually drawn this frame (one DrawIndexedInstanced each) — feeds <c>Diag.Set("path","draws",…)</c>.</summary>
    public int DrawsThisFrame => _drawCursor;
    /// <summary>Bytes memcpy'd from <see cref="PathRealizationCache.Shared"/> into this frame's VB/IB (post-dedupe) —
    /// feeds <c>Diag.Set("path","uploadBytes",…)</c>, the data the GPU-resident-slab follow-up would be sized against.</summary>
    public long UploadBytesThisFrame => _uploadBytes;

    // VS bakes the Affine2D exactly like PolylineStrokePipeline; PS applies arc-length TRIM then DASH as per-frame
    // UNIFORMS (never geometry — see PathInstance's doc), then the tessellated AA fringe (Cov) is the only
    // anti-aliasing (MSAA is off everywhere in this renderer). Fills pass trimStart=0/trimEnd=1/dashOn=0 so this one
    // shader/PSO serves DrawOp.FillPath and DrawOp.StrokePath both.
    private const string Hlsl = """
struct PathInst {
    float4 color;
    float4 m;
    float2 t; float opacity; float arcLenPx;
    float trimStart; float trimEnd; float dashOn; float dashOff;
};
StructuredBuffer<PathInst> gInst : register(t0);
cbuffer Root : register(b0) { float2 gViewport; };

struct VSOut {
    float4 pos : SV_Position;
    float4 color : TEXCOORD0;
    float2 covS : TEXCOORD1;
    float4 trimDash : TEXCOORD2;    // trimStart, trimEnd, dashOn, dashOff
    float2 opacityArc : TEXCOORD3;  // opacity, arcLenPx
};

VSOut VSMain(float2 posLocal : POSITION, float2 covS : TEXCOORD0, uint iid : SV_InstanceID)
{
    PathInst it = gInst[iid];
    float2 world = float2(it.m.x * posLocal.x + it.m.z * posLocal.y + it.t.x,
                           it.m.y * posLocal.x + it.m.w * posLocal.y + it.t.y);
    float2 ndc = float2(world.x / gViewport.x * 2.0 - 1.0, 1.0 - world.y / gViewport.y * 2.0);
    VSOut o;
    o.pos = float4(ndc, 0.0, 1.0);
    o.color = it.color;
    o.covS = covS;
    o.trimDash = float4(it.trimStart, it.trimEnd, it.dashOn, it.dashOff);
    o.opacityArc = float2(it.opacity, it.arcLenPx);
    return o;
}

float4 PSMain(VSOut i) : SV_Target
{
    float s = i.covS.y;
    // Arc-length trim: a per-frame UNIFORM window over the baked normalized contour position — never re-tessellated.
    if (s < i.trimDash.x || s > i.trimDash.y) discard;
    float dashOn = i.trimDash.z;
    if (dashOn > 0.0)
    {
        float per = dashOn + i.trimDash.w;
        if (frac(s * i.opacityArc.y / per) * per > dashOn) discard;
    }
    // The tessellated AA fringe (Cov, 0 outer -> 1 inside) IS the anti-aliasing — no fwidth, no MSAA (SampleDesc.Count=1).
    float a = i.color.a * i.opacityArc.x * saturate(i.covS.x);
    return float4(i.color.rgb * a, a);
}

// clip_stencil (gpu-renderer.md S4's shader table): the MASK pre-pass for a tier-3 stencil path clip. Same VS, same
// geometry; the ONLY job is to decide, per sample, in-or-out. The half-coverage line is the boundary — the tessellator's
// AA fringe (Cov ramping 0..1 across ~a pixel) must NOT smear into the mask, or a nested DECR_SAT would leave a fringe
// of stuck stencil values. That is exactly why this tier is HARD-EDGE by design (S7.1 keeps the AA'd route on PushLayer).
// Color writes are masked off at the PSO (RenderTargetWriteMask = 0), so the return value never reaches the RTV.
float4 PSStencilMask(VSOut i) : SV_Target
{
    clip(i.covS.x - 0.5);
    return float4(0.0, 0.0, 0.0, 0.0);
}
""";

    public void Init(ID3D12Device* device, SdfSharedResources shared, UploadArena arena)
    {
        _shared = shared;
        _device = device;
        _arena = arena;
        BuildPipeline(device);
    }

    private static void Check(HRESULT hr, string what)
    {
        if ((int)hr < 0) throw new InvalidOperationException($"{what} failed: 0x{(uint)hr:X8}");
    }

    private static ID3DBlob* Compile(string entry, string target)
        => ShaderCompiler.Compile(Hlsl, entry, target, "path");

    private void BuildPipeline(ID3D12Device* device)
    {
        ID3DBlob* vs = Compile("VSMain", "vs_5_1");
        ID3DBlob* ps = Compile("PSMain", "ps_5_1");
        byte[] posSem = Encoding.ASCII.GetBytes("POSITION\0");
        byte[] texSem = Encoding.ASCII.GetBytes("TEXCOORD\0");
        fixed (byte* pos = posSem)
        fixed (byte* tex = texSem)
        {
            D3D12_INPUT_ELEMENT_DESC* elems = stackalloc D3D12_INPUT_ELEMENT_DESC[2];
            elems[0] = default;
            elems[0].SemanticName = (sbyte*)pos;
            elems[0].SemanticIndex = 0;
            elems[0].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT;
            elems[0].InputSlot = 0;
            elems[0].AlignedByteOffset = 0;
            elems[0].InputSlotClass = D3D12_INPUT_CLASSIFICATION.D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA;
            elems[1] = default;
            elems[1].SemanticName = (sbyte*)tex;
            elems[1].SemanticIndex = 0;
            elems[1].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT;
            elems[1].InputSlot = 0;
            elems[1].AlignedByteOffset = 8;   // PathVertex { X, Y, Cov, S } — Cov/S start after the 8-byte XY
            elems[1].InputSlotClass = D3D12_INPUT_CLASSIFICATION.D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA;

            D3D12_GRAPHICS_PIPELINE_STATE_DESC pd = default;
            pd.pRootSignature = _shared.RootSignature;
            pd.VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = vs->GetBufferPointer(), BytecodeLength = vs->GetBufferSize() };
            pd.PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = ps->GetBufferPointer(), BytecodeLength = ps->GetBufferSize() };
            pd.InputLayout = new D3D12_INPUT_LAYOUT_DESC { pInputElementDescs = elems, NumElements = 2 };
            pd.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE.D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
            pd.NumRenderTargets = 1;
            pd.RTVFormats[0] = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            pd.SampleDesc.Count = 1;   // MSAA off — this renderer is single-sample everywhere; the tessellated Cov fringe is the AA
            pd.SampleMask = uint.MaxValue;
            pd.RasterizerState.FillMode = D3D12_FILL_MODE.D3D12_FILL_MODE_SOLID;
            pd.RasterizerState.CullMode = D3D12_CULL_MODE.D3D12_CULL_MODE_NONE;   // winding is arbitrary (PathSweep/PathStroker make no front-face guarantee)
            pd.RasterizerState.DepthClipEnable = BOOL.TRUE;
            pd.BlendState.RenderTarget[0].BlendEnable = BOOL.TRUE;
            pd.BlendState.RenderTarget[0].SrcBlend = D3D12_BLEND.D3D12_BLEND_ONE;   // premultiplied SrcOver, like every sibling pipeline
            pd.BlendState.RenderTarget[0].DestBlend = D3D12_BLEND.D3D12_BLEND_INV_SRC_ALPHA;
            pd.BlendState.RenderTarget[0].BlendOp = D3D12_BLEND_OP.D3D12_BLEND_OP_ADD;
            pd.BlendState.RenderTarget[0].SrcBlendAlpha = D3D12_BLEND.D3D12_BLEND_ONE;
            pd.BlendState.RenderTarget[0].DestBlendAlpha = D3D12_BLEND.D3D12_BLEND_INV_SRC_ALPHA;
            pd.BlendState.RenderTarget[0].BlendOpAlpha = D3D12_BLEND_OP.D3D12_BLEND_OP_ADD;
            pd.BlendState.RenderTarget[0].RenderTargetWriteMask = (byte)D3D12_COLOR_WRITE_ENABLE.D3D12_COLOR_WRITE_ENABLE_ALL;
            pd.DepthStencilState.DepthEnable = BOOL.FALSE;
            pd.DepthStencilState.StencilEnable = BOOL.FALSE;

            ID3D12PipelineState* pso;
            Check(device->CreateGraphicsPipelineState(&pd, __uuidof<ID3D12PipelineState>(), (void**)&pso), "Path.CreateGraphicsPipelineState");
            _pso = pso;
        }
        vs->Release();
        ps->Release();
    }

    /// <summary>Build the three tier-3 stencil PSOs on FIRST USE (a process that never clips to a path pays nothing at
    /// bring-up). Shaders come back from <see cref="ShaderCompiler"/>'s content-hashed DXBC disk cache, so this is a
    /// file read on a warm machine, not three D3DCompile calls. Failure is recorded once and never retried — the caller
    /// then degrades the scope to a plain scissor (the honest tier-1 fallback), exactly like a missing opaque PSO
    /// degrades the rect fast path.</summary>
    private void EnsureStencilPsos()
    {
        if (_stencilPsosTried) return;
        _stencilPsosTried = true;
        if (_device == null) return;

        ID3DBlob* vs = null, psMask = null, psFill = null;
        try
        {
            vs = Compile("VSMain", "vs_5_1");
            psMask = Compile("PSStencilMask", "ps_5_1");
            psFill = Compile("PSMain", "ps_5_1");
            byte[] posSem = Encoding.ASCII.GetBytes("POSITION\0");
            byte[] texSem = Encoding.ASCII.GetBytes("TEXCOORD\0");
            fixed (byte* pos = posSem)
            fixed (byte* tex = texSem)
            {
                D3D12_INPUT_ELEMENT_DESC* elems = stackalloc D3D12_INPUT_ELEMENT_DESC[2];
                elems[0] = default;
                elems[0].SemanticName = (sbyte*)pos;
                elems[0].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT;
                elems[0].AlignedByteOffset = 0;
                elems[0].InputSlotClass = D3D12_INPUT_CLASSIFICATION.D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA;
                elems[1] = default;
                elems[1].SemanticName = (sbyte*)tex;
                elems[1].Format = DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT;
                elems[1].AlignedByteOffset = 8;
                elems[1].InputSlotClass = D3D12_INPUT_CLASSIFICATION.D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA;

                D3D12_GRAPHICS_PIPELINE_STATE_DESC pd = default;
                pd.pRootSignature = _shared.RootSignature;
                pd.VS = new D3D12_SHADER_BYTECODE { pShaderBytecode = vs->GetBufferPointer(), BytecodeLength = vs->GetBufferSize() };
                pd.InputLayout = new D3D12_INPUT_LAYOUT_DESC { pInputElementDescs = elems, NumElements = 2 };
                pd.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE.D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
                pd.NumRenderTargets = 1;
                pd.RTVFormats[0] = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
                pd.DSVFormat = StencilPso.DsvFormat;
                pd.SampleDesc.Count = 1;
                pd.SampleMask = uint.MaxValue;
                pd.RasterizerState.FillMode = D3D12_FILL_MODE.D3D12_FILL_MODE_SOLID;
                // CullMode is already NONE on the fill PSO — the tessellator makes no front-face guarantee, so INCR_SAT
                // must fire for BOTH windings or half the mask would be missing.
                pd.RasterizerState.CullMode = D3D12_CULL_MODE.D3D12_CULL_MODE_NONE;
                pd.RasterizerState.DepthClipEnable = BOOL.TRUE;

                // -- mask pre-pass (INCR_SAT): no color, no blend, stencil ALWAYS. -----------------------------------
                pd.PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = psMask->GetBufferPointer(), BytecodeLength = psMask->GetBufferSize() };
                pd.BlendState.RenderTarget[0].BlendEnable = BOOL.FALSE;
                pd.BlendState.RenderTarget[0].RenderTargetWriteMask = 0;   // the mask writes stencil ONLY
                pd.DepthStencilState = StencilPso.Mask(D3D12_STENCIL_OP.D3D12_STENCIL_OP_INCR_SAT);
                ID3D12PipelineState* incr;
                if ((int)_device->CreateGraphicsPipelineState(&pd, __uuidof<ID3D12PipelineState>(), (void**)&incr) < 0) return;
                _psoStencilIncr = incr;

                pd.DepthStencilState = StencilPso.Mask(D3D12_STENCIL_OP.D3D12_STENCIL_OP_DECR_SAT);
                ID3D12PipelineState* decr;
                if ((int)_device->CreateGraphicsPipelineState(&pd, __uuidof<ID3D12PipelineState>(), (void**)&decr) < 0) return;
                _psoStencilDecr = decr;

                // -- the stencil-TESTED draw PSO: the normal blended fill/stroke arm + EQUAL/KEEP/write-mask-0. ------
                pd.PS = new D3D12_SHADER_BYTECODE { pShaderBytecode = psFill->GetBufferPointer(), BytecodeLength = psFill->GetBufferSize() };
                pd.BlendState.RenderTarget[0].BlendEnable = BOOL.TRUE;
                pd.BlendState.RenderTarget[0].SrcBlend = D3D12_BLEND.D3D12_BLEND_ONE;
                pd.BlendState.RenderTarget[0].DestBlend = D3D12_BLEND.D3D12_BLEND_INV_SRC_ALPHA;
                pd.BlendState.RenderTarget[0].BlendOp = D3D12_BLEND_OP.D3D12_BLEND_OP_ADD;
                pd.BlendState.RenderTarget[0].SrcBlendAlpha = D3D12_BLEND.D3D12_BLEND_ONE;
                pd.BlendState.RenderTarget[0].DestBlendAlpha = D3D12_BLEND.D3D12_BLEND_INV_SRC_ALPHA;
                pd.BlendState.RenderTarget[0].BlendOpAlpha = D3D12_BLEND_OP.D3D12_BLEND_OP_ADD;
                pd.BlendState.RenderTarget[0].RenderTargetWriteMask = (byte)D3D12_COLOR_WRITE_ENABLE.D3D12_COLOR_WRITE_ENABLE_ALL;
                pd.DepthStencilState = StencilPso.EqualTest();
                ID3D12PipelineState* test;
                if ((int)_device->CreateGraphicsPipelineState(&pd, __uuidof<ID3D12PipelineState>(), (void**)&test) < 0) return;
                _psoStencilTest = test;
            }
        }
        catch { /* a stencil PSO is an ENHANCEMENT: on failure the device falls back to the scope's plain scissor */ }
        finally
        {
            if (vs != null) vs->Release();
            if (psMask != null) psMask->Release();
            if (psFill != null) psFill->Release();
        }
    }

    /// <summary>True once the stencil PSOs exist (or could be built) — the device asks BEFORE opening a scope so a PSO
    /// build failure degrades the whole scope to a plain scissor instead of leaving an unmasked subtree.</summary>
    public bool EnsureStencilReady()
    {
        EnsureStencilPsos();
        return _psoStencilIncr != null && _psoStencilDecr != null && _psoStencilTest != null;
    }

    /// <summary>Draw ONE stencil mask pre-pass for a tier-3 clip: the same
    /// <see cref="PathRealizationCache.Shared"/> realization <c>FillPath</c> would draw, through the INCR_SAT
    /// (<paramref name="decr"/> = false, a push) or DECR_SAT (<paramref name="decr"/> = true, an inner pop) PSO, with
    /// color writes masked off. Binds root signature / VB / IB / topology itself (this pipeline owns its own IA state —
    /// see the type doc's trap), so the caller MUST invalidate its command-state cache afterwards.</summary>
    public bool RecordStencilMask(ID3D12GraphicsCommandList* cmd, in PathDrawItem item, float vpW, float vpH, bool decr)
    {
        if (item.VtxCount <= 0 || item.IdxCount <= 0) return false;
        if (!EnsureStencilReady()) return false;
        EnsureGeometry();                                    // this frame's VB/IB blocks (idempotent per frame)
        if (!_geomReady) { _dropped++; return false; }
        if (!TryResolveOrUpload(item.VtxStart, item.VtxCount, item.IdxStart, item.IdxCount, out int vtxBase, out int idxBase, out _))
        {
            _dropped++;
            return false;
        }
        // Reserved BEFORE any command-list write so a full arena leaves the bound state untouched.
        if (!_arena.TryReserve(sizeof(PathInstance), out byte* dst, out ulong gva)) { _dropped++; return false; }

        cmd->SetGraphicsRootSignature(_shared.RootSignature);
        _shared.SetViewportConstants(cmd, vpW, vpH);
        cmd->SetPipelineState(decr ? _psoStencilDecr : _psoStencilIncr);
        cmd->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var vbv = _vbView;
        cmd->IASetVertexBuffers(0, 1, &vbv);
        var ibv = _ibView;
        cmd->IASetIndexBuffer(&ibv);

        _drawCursor++;
        *(PathInstance*)dst = item.Inst;
        cmd->SetGraphicsRootShaderResourceView(1, gva);
        cmd->DrawIndexedInstanced((uint)item.IdxCount, 1, (uint)idxBase, vtxBase, 0); GpuDrawCount.Frame++;
        return true;
    }

    /// <summary>Reset every per-frame cursor, INCLUDING the dedupe map (cleared in place — no reallocation, no
    /// growth), and adopt any vertex/index block growth a previous frame's overflow asked for. The arena banks
    /// themselves are begun (and grown) by the device once per frame, under the frame fence.</summary>
    public void BeginFrame(int slot)
    {
        _ = slot;
        _geomVerts = _wantVerts; _geomIdx = _wantIdx;   // growth lands between frames, never mid-frame
        _geomReady = false; _geomTried = false;
        _vtxBase = null; _idxBase = null;
        _lastVerts = _spentVerts + _vtxCursor; _lastIdx = _spentIdx + _idxCursor;   // what the previous frame uploaded
        _spentVerts = 0; _spentIdx = 0;
        _vtxCursor = 0; _idxCursor = 0; _drawCursor = 0; _dropped = 0; _uploadBytes = 0;
        Array.Clear(_map, 0, MapCapacity);
        _mapCount = 0;
    }

    // Reserve THIS frame's vertex + index blocks from the shared arena — once, on the first Begin of the frame (the
    // bound VB/IB views must stay valid until the frame's last flush executes). A refusal (the frame's whole upload
    // budget is spent) leaves _geomReady false, so every Record this frame drops instead of drawing through an
    // unbound/stale buffer; the arena has already folded the demand into its growth target. A GROWN block the arena
    // refuses retries at the last granted size first (the refusal already owes the host a repaint, which takes the grown
    // block once the banks have grown).
    private void EnsureGeometry()
    {
        if (_geomTried) return;
        _geomTried = true;
        if (!TryReserveGeometry(_geomVerts, _geomIdx, out byte* vtx, out ulong vtxGva, out byte* idx, out ulong idxGva))
        {
            if (_geomVerts <= _grantedVerts && _geomIdx <= _grantedIdx) return;
            _geomVerts = Math.Min(_geomVerts, _grantedVerts); _geomIdx = Math.Min(_geomIdx, _grantedIdx);
            if (!TryReserveGeometry(_geomVerts, _geomIdx, out vtx, out vtxGva, out idx, out idxGva)) return;
        }
        _grantedVerts = _geomVerts; _grantedIdx = _geomIdx;
        int vbBytes = _geomVerts * sizeof(PathVertex);
        int ibBytes = _geomIdx * sizeof(uint);
        _vtxBase = (PathVertex*)vtx;
        _idxBase = (uint*)idx;
        _vbView = new D3D12_VERTEX_BUFFER_VIEW
        {
            BufferLocation = vtxGva,
            SizeInBytes = (uint)vbBytes,
            StrideInBytes = (uint)sizeof(PathVertex),
        };
        _ibView = new D3D12_INDEX_BUFFER_VIEW
        {
            BufferLocation = idxGva,
            SizeInBytes = (uint)ibBytes,
            Format = DXGI_FORMAT.DXGI_FORMAT_R32_UINT,
        };
        _geomReady = true;
    }

    // ONE reservation for both blocks (the index block right after the vertex block; a whole number of 16 B vertices keeps
    // it 4-aligned), so a refusal spends nothing and the fallback size can still be granted.
    private bool TryReserveGeometry(int verts, int indices, out byte* vtx, out ulong vtxGva, out byte* idx, out ulong idxGva)
    {
        int vbBytes = verts * sizeof(PathVertex);
        if (!_arena.TryReserve(vbBytes + indices * sizeof(uint), out vtx, out vtxGva)) { idx = null; idxGva = 0; return false; }
        idx = vtx + vbBytes;
        idxGva = vtxGva + (ulong)vbBytes;
        return true;
    }

    /// <summary>Size this frame's vertex/index block for what the record that feeds it realized
    /// (<see cref="PathRealizationCache.RecordVertexDemand"/>) or the previous frame uploaded, whichever is more, up to the
    /// static cap, instead of finding out by dropping draws: a morphing or projected scene re-tessellates (and re-uploads)
    /// every path every frame. Call after <see cref="BeginFrame"/>, before the first path draw.</summary>
    public void Presize(int vertexDemand, int indexDemand)
    {
        const int Quantum = 1024;
        // the larger of this record's realizations and the previous frame's uploads, with a quarter of headroom for the motion
        vertexDemand = Math.Max(vertexDemand, _lastVerts) * 5 / 4;
        indexDemand = Math.Max(indexDemand, _lastIdx) * 5 / 4;
        int v = Math.Min(MaxVertices, (vertexDemand + Quantum - 1) / Quantum * Quantum);
        int i = Math.Min(MaxIndices, (indexDemand + Quantum - 1) / Quantum * Quantum);
        if (v > _geomVerts) { _geomVerts = v; if (v > _wantVerts) _wantVerts = v; }
        if (i > _geomIdx) { _geomIdx = i; if (i > _wantIdx) _wantIdx = i; }
    }

    // Open the frame's next vertex/index block: at least this block's size and big enough for the upload that did not fit.
    // The dedupe map indexes a block's own bases, so it starts over. The previous block stays bound for the draws already
    // recorded against it (the arena keeps every reservation alive until the frame retires).
    private bool NextBlock(int vtxNeed, int idxNeed)
    {
        int verts = Math.Max(_geomVerts, vtxNeed), indices = Math.Max(_geomIdx, idxNeed);
        if (!TryReserveGeometry(verts, indices, out byte* vtx, out ulong vtxGva, out byte* idx, out ulong idxGva)) return false;
        _spentVerts += _vtxCursor; _spentIdx += _idxCursor;
        _geomVerts = verts; _geomIdx = indices;
        _vtxBase = (PathVertex*)vtx;
        _idxBase = (uint*)idx;
        _vbView = new D3D12_VERTEX_BUFFER_VIEW
        {
            BufferLocation = vtxGva, SizeInBytes = (uint)(verts * sizeof(PathVertex)), StrideInBytes = (uint)sizeof(PathVertex),
        };
        _ibView = new D3D12_INDEX_BUFFER_VIEW
        {
            BufferLocation = idxGva, SizeInBytes = (uint)(indices * sizeof(uint)), Format = DXGI_FORMAT.DXGI_FORMAT_R32_UINT,
        };
        _vtxCursor = 0; _idxCursor = 0;
        Array.Clear(_map, 0, MapCapacity);
        _mapCount = 0;
        return true;
    }

    /// <summary>This frame dropped a draw for want of vertex/index block room and a bigger block lands next frame: the
    /// device owes the host one more full frame (a drop at the static cap is not growth and owes nothing).</summary>
    public bool GrowthPending => _dropped > 0 && (_wantVerts > _geomVerts || _wantIdx > _geomIdx);

    // A frame overflowed its vertex/index block: remember a bigger one (at least double, capped at the static
    // MaxVertices/MaxIndices worst case) for the NEXT frame. Bounded and monotonic — it never shrinks mid-session, so
    // a page that once needed the full block keeps it.
    private void DemandGeometry(int verts, int indices)
    {
        int wantV = Math.Min(MaxVertices, Math.Max(verts, _geomVerts * 2));
        int wantI = Math.Min(MaxIndices, Math.Max(indices, _geomIdx * 2));
        if (wantV > _wantVerts) _wantVerts = wantV;
        if (wantI > _wantIdx) _wantIdx = wantI;
    }

    /// <summary>Enter the Path lane: bind the shared root signature (verbatim — same b0/t0 layout every SDF pipe
    /// uses), this pipeline's own PSO, TRIANGLELIST topology, and THIS FRAME's real vertex+index buffers. Callers
    /// MUST treat this exactly like <c>ImagePipeline.Begin</c> — an explicit, un-deduped rebind whenever the bound
    /// pipe transitions into Path — and must clear <c>_sharedSdfStateBound</c> afterward (see this type's doc for
    /// why <c>NoteSdfPipeBind</c> would be wrong here).</summary>
    public void Begin(ID3D12GraphicsCommandList* cmd, float vpW, float vpH, bool stencilTest = false)
    {
        EnsureGeometry();
        cmd->SetGraphicsRootSignature(_shared.RootSignature);
        _shared.SetViewportConstants(cmd, vpW, vpH);
        // Inside a tier-3 stencil scope the path lane draws through the EQUAL-tested clone (the device has already set
        // OMSetStencilRef to the live nesting depth). A missing clone means the scope degraded to a plain scissor, in
        // which case the normal PSO is exactly the right thing to bind.
        cmd->SetPipelineState(stencilTest && _psoStencilTest != null ? _psoStencilTest : _pso);
        cmd->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        // No geometry this frame ⇒ bind no VB/IB (they would be stale/absent). Record drops every draw in that state,
        // so nothing is ever issued against an unbound buffer.
        if (!_geomReady) return;
        var vbv = _vbView;
        cmd->IASetVertexBuffers(0, 1, &vbv);
        var ibv = _ibView;
        cmd->IASetIndexBuffer(&ibv);
    }

    /// <summary>Record one path draw: resolve (or upload, on a per-frame dedupe MISS) its geometry range from
    /// <see cref="PathRealizationCache.Shared"/> into this frame's VB/IB, append its uniform record, and issue one
    /// <c>DrawIndexedInstanced</c>. Returns false (nothing recorded, <see cref="DroppedInstances"/>++) when the
    /// fixed-capacity instance bank, vertex bank, index bank, or dedupe map is full — never resizes mid-frame.
    /// An empty realization (VtxCount/IdxCount == 0, e.g. a not-yet-tessellated or degenerate path) is a legitimate
    /// no-op, not a drop.</summary>
    public bool Record(ID3D12GraphicsCommandList* cmd, in PathDrawItem item)
    {
        if (item.VtxCount <= 0 || item.IdxCount <= 0) return true;

        if (!_geomReady) { _dropped++; return false; }
        if (!TryResolveOrUpload(item.VtxStart, item.VtxCount, item.IdxStart, item.IdxCount, out int vtxBase, out int idxBase, out bool newBlock))
        {
            _dropped++;
            return false;
        }
        if (newBlock)
        {
            // The frame outgrew its block mid-run: this draw and the ones after it read the next block.
            var vbv = _vbView;
            cmd->IASetVertexBuffers(0, 1, &vbv);
            var ibv = _ibView;
            cmd->IASetIndexBuffer(&ibv);
        }
        // The uniform record is its own small arena reservation (16-byte aligned; PathInstance is a 64 B multiple of
        // that, so consecutive draws pack exactly as densely as the old private bank did).
        if (!_arena.TryReserve(sizeof(PathInstance), out byte* dst, out ulong gva)) { _dropped++; return false; }

        _drawCursor++;
        *(PathInstance*)dst = item.Inst;
        cmd->SetGraphicsRootShaderResourceView(1, gva);
        // BaseVertexLocation (vtxBase) is added by the GPU to every index it fetches from the IB — the tessellator's
        // index values are LOCAL/0-based into their own vertex range (see PathSweep/PathStroker), so the SAME index
        // bytes copied verbatim from PathRealizationCache.Shared.Indices resolve correctly once offset by vtxBase.
        cmd->DrawIndexedInstanced((uint)item.IdxCount, 1, (uint)idxBase, vtxBase, 0); GpuDrawCount.Frame++;
        return true;
    }

    // Resolve (VtxStart,VtxCount,IdxStart,IdxCount) — the realization's identity in the retained slab — against this
    // block's dedupe map; upload once into the tail of the block's VB/IB on a genuine miss. A block that cannot take the
    // upload (or whose map is at its load limit) is followed by a NEXT block from the arena (newBlock: the caller rebinds
    // VB/IB): a frame's paths never drop for room, whatever the presize guessed.
    private bool TryResolveOrUpload(int vtxStart, int vtxCount, int idxStart, int idxCount, out int vtxBase, out int idxBase, out bool newBlock)
    {
        newBlock = false;
        int mask = MapCapacity - 1;
        int hash = HashKey(vtxStart, vtxCount, idxStart, idxCount) & mask;
        int i = hash, start = i;
        while (_map[i].Occupied)
        {
            if (_map[i].VtxStart == vtxStart && _map[i].VtxCount == vtxCount &&
                _map[i].IdxStart == idxStart && _map[i].IdxCount == idxCount)
            {
                vtxBase = _map[i].VtxBase; idxBase = _map[i].IdxBase;
                return true;
            }
            i = (i + 1) & mask;
            if (i == start) { vtxBase = 0; idxBase = 0; return false; }   // map full (linear-probe wrapped) — fixed capacity, never grown
        }

        // MISS. Keep the map's load factor <= ~75% (mirrors PathRealizationCache.Insert's own rule) and require both
        // this frame's vertex and index BLOCKS to have room — never a partial upload. Block exhaustion also records a
        // bigger block for the next frame (bounded by the static MaxVertices/MaxIndices worst case).
        if ((_mapCount + 1) * 4 >= MapCapacity * 3
            || vtxCount > _geomVerts - _vtxCursor || idxCount > _geomIdx - _idxCursor)
        {
            DemandGeometry(_spentVerts + _vtxCursor + vtxCount, _spentIdx + _idxCursor + idxCount);   // one block next frame
            if (!NextBlock(vtxCount, idxCount)) { vtxBase = 0; idxBase = 0; return false; }
            newBlock = true;
            i = HashKey(vtxStart, vtxCount, idxStart, idxCount) & mask;   // the map was cleared with the block
        }

        var srcVtx = PathRealizationCache.Shared.Vertices.Slice(vtxStart, vtxCount);
        var srcIdx = PathRealizationCache.Shared.Indices.Slice(idxStart, idxCount);
        srcVtx.CopyTo(new Span<PathVertex>(_vtxBase + _vtxCursor, vtxCount));
        srcIdx.CopyTo(new Span<uint>(_idxBase + _idxCursor, idxCount));

        vtxBase = _vtxCursor; idxBase = _idxCursor;
        _uploadBytes += (long)vtxCount * sizeof(PathVertex) + (long)idxCount * sizeof(uint);
        _vtxCursor += vtxCount; _idxCursor += idxCount;

        _map[i] = new MapSlot { Occupied = true, VtxStart = vtxStart, VtxCount = vtxCount, IdxStart = idxStart, IdxCount = idxCount, VtxBase = vtxBase, IdxBase = idxBase };
        _mapCount++;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int HashKey(int a, int b, int c, int d)
    {
        unchecked
        {
            int h = a;
            h = h * 397 ^ b;
            h = h * 397 ^ c;
            h = h * 397 ^ d;
            return h & 0x7FFFFFFF;
        }
    }

    public void Dispose()
    {
        // No vertex/index/instance buffers to release: the shared UploadArena owns them (disposed by the device).
        if (_pso != null) _pso->Release();
        if (_psoStencilIncr != null) { _psoStencilIncr->Release(); _psoStencilIncr = null; }
        if (_psoStencilDecr != null) { _psoStencilDecr->Release(); _psoStencilDecr = null; }
        if (_psoStencilTest != null) { _psoStencilTest->Release(); _psoStencilTest = null; }
    }
}
