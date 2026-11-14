# fluent-gpu — Subsystem Design: Threading & the Render-Thread Seam

## 0. Scene-recording implementation amendment (2026-09-08)

This section supersedes historical command-only publication and header-copy/reverify descriptions below.
Windowed hosted rendering publishes a full `SceneRecordingSnapshot`, not UI-recorded draw commands.
Headless inline recording uses the same `SceneRecordingContext` implementation and snapshot read surface;
the byte-publisher overload remains a transport primitive for seam tests and inline command consumers.

UI owns reactive work, reconciliation, layout, input and authored scene state. Once layout is complete,
`SceneRenderFrame.Capture` copies live handles and recording columns, detached sparse payloads, image metadata,
span styles/rectangles, animation descriptions, popup-target descriptors and recording options into a reusable
publisher slot. A snapshot never retains the live `SceneStore`; scroll payloads omit UI layout participants.
The renderer owns walk stacks, damage/span-reuse scratch, copied measurement inputs, command arenas and animation
overlays. Mutable recorder scratch is per recording target, never process-static or shared with UI recording.

Text measurement inputs are a value-copied **sparse** projection, not renderer-mutable layout caches. Only the
publisher holding the slot's exclusive write claim may add, remove or grow those rows. Full capture rebuilds their
membership; incremental capture clears rows for changed/unreachable nodes and copies the current UI cache when
present. The renderer resolves a width from that captured two-entry value without writing it or consulting the live
UI cache. Handle-generation validation rejects a recycled occupant. A UI relayout cannot change a renderer-held
snapshot; a newly captured slot receives the new values under the ordinary claim/publication ordering. Storage and
reserve accounting are owned by `scene-memory.md` §2.6a; width/fallback/decoration semantics by `text.md`.

The recording projection carries sparse, immutable `TextStyle` values, not full `LayoutInput` records. Only an
exclusively claimed publisher slot may mutate their membership or storage. Font/span-bearing nontext rows retain
their existing resource pins independently of the UI. `TryGetTextStyle` validates handle generation; the text
recorder requires a captured row and fails explicitly if absent instead of substituting a default font. Storage
and reserve accounting are owned by `scene-memory.md` §2.6a.

Cold snapshot reclamation claims only a `Free` slot with the actual `Free → Writing` CAS, excluding the announced
slot; it never modifies a `Reading` frame, even after GPU retirement. It neither withdraws the publication token
nor advances publication/consumption clocks. A replacement is prewarmed twice outside protected frame phases;
these are not publications and cannot stamp popup activation sequences. New resource pins are acquired before
old pins are released. Successful replacement clears that slot's capture baseline so its next publication takes
a warmed full capture; failures preserve the old frame/pins and return the slot to `Free`. Policy values and
capacity accounting are owned by `scene-memory.md` §2.6a. The UI cold-maintenance scheduler below makes eligible
free-slot reclamation reachable even when no further paint occurs.

**UI-owned cold maintenance (2026-09-12).** `ColdMaintenanceDeadline` coalesces one monotonic 30-second deadline
per newly retained pixel-buffer episode or changed scene allocation/free revision. Arming an already pending
deadline neither postpones it nor requests another wake. `AppHost.RecommendedWaitMs` clamps the existing PAL wait,
including minimized waits, without changing the wake-reason mask or enabling a display-clock subscription.
`RunFrame` consumes due work after close/recovery gates and before posts, minimized/idle early-outs and protected
paint. It trims only UI-owned scene/pixel capacity and attempts eligible free snapshot slots against the committed
scene when no pending reconcile, full layout or modal loop invalidates that preparation. Snapshot deadlines retain
their own sustained-slack/cooldown policy; a `Reading` slot is not a timer candidate. The existing real-paint cold
preflight remains available when structural work has settled. No scene publication, animation tick, present-slot
credit, GPU submission or synchronous GPU fence wait is manufactured by maintenance.

Pixel-pool notification occurs after parking, outside the bucket lock, on the returning thread. The host coalesces
it into a bare window wake (not a UI post or frame request). It consumes the deadline before trimming so a later
concurrent return can rearm; subscriptions are removed on pool replacement/disposal, with disposal serialized
against an already copied worker callback. Scene trim attempts are revision-driven; animation-only changes and
unsuccessful attempts do not rearm, and a successful trim acknowledges its own revision. After draining eligible
work, a quiet host returns to an indefinite wait. Recovery-excluded maintenance never shortens that recovery wait.
This is finite cold CPU work, not a claim of literally zero wake cost or immediate GC/process-memory release.
`ColdMaintenanceTests` exercises deadline/coalescing, worker return, pool lifetime, actual idle/minimized host
draining without submission, scene-tail success/failure and snapshot cooldown. Render-owned image retirements
and render-target pool maintenance remain separate; this UI mechanism does not service them.

`SceneFramePublisher` uses three generation-stamped slots with `Free`, `Writing`, `Published`, `Reading`
phases. The consumer atomically claims the exact published generation **before** reading either its header
or payload; it releases its previous claim only after successfully claiming a replacement. Producer writes
only a claimed non-reader slot. Latest-wins replacement is bounded and nonblocking. A wake without a newer
publication does not release the current claim or advance `LastConsumedSeq`. A skipped scene publication
invalidates structural span reuse and backdrop damage; current scene adoptions conservatively repaint the
target in full. **Differential (incremental) snapshot publication IS implemented** — see §3.4; tighter
adoption damage is still not.

The writer prefers the oldest initialized writable snapshot, retaining the same generation-checked claim.
An extra slot used during a handover must not become dormant and pin `OldestSlotCaptureSeq` forever.
Scene record-dirty contributions retire independently by publication sequence for self versus descendant
and transform versus content. A continuously changing descendant cannot extend the lifetime of an already
consumed ancestor self-content mark; that stale mark would repaint the entire ancestor subtree.

`RenderCompositorAnimations` adopts stable instance/revision-stamped descriptions and independently evaluates
supported replace-mode spring/eased/keyframe tracks against the render display clock. Transform, opacity,
blur, clips, stroke trims, brush and interaction fades use renderer-local overlays — a **bounded row pool per
snapshot, sized by the publication's own animating-node count and never grown on the render thread**; see §3.5.
Keyframe storage is renderer-owned across slot replacement. Driven/additive, layout-restoring, trailing-anchor and reflow tracks
remain UI-owned; input, scroll simulation and arbitrary binding callbacks also remain UI work. Per-window
visibility parks the renderer's timeline; resume excludes parked elapsed time. `IRenderDisplayClock` is
owned by `pal-rhi.md` §1.1.1. A refresh-derived bounded fallback is used when that capability is unavailable.
No animation-only render turn advances the scene-consumption sequence.

Image reveals use a separate, unclamped wall clock owned by the shared `ImageCache` (including detached windows).
Its sample timestamp travels with image recording metadata; render extrapolation uses that exact anchor, never
the resynced animation delta. Reveals finish across hidden time without requesting hidden rendering. Per-window
pause/resume applies to authored compositor tracks, not this shared image clock. Sample before image completion
pumps and reconcile-time swaps so a new reveal never inherits an old idle timestamp.

After a successful present, a reverse claimed-slot mailbox publishes recording statistics, video-hole
rectangles and animation poses/completions. UI imports feedback before input/FLIP and rejects stale animation
instance/revision completions. A newly settled track wakes UI for cleanup. UI desired tracks remain resident
until that import; their count is not the renderer's active-motion count. Render-owned exit orphans request
a UI frame once trackless or past the existing reclaim deadline. An otherwise idle, visible UI bounds its wait
by the orphan's remaining wall-clock backstop, so absent completion feedback cannot disable reclamation;
minimized hosts still block until a message. The wake census reports render motion and presented-frame deltas
separately from UI desired tracks. Child hosts share the parent's
render thread but retain independent scene claims and timelines (§1.1.1). Resize, popup-target destruction and
device recovery invalidate target epochs while the render thread is parked; old epochs cannot submit.
Shutdown joins the renderer before releasing scene-resource pins or disposing the display-clock subscription.

CPU and GPU lifetime are separate obligations. Snapshot-owned string reader pins (`Pin`/`Unpin`, independent
of authored ownership and never turning permanent interned ids reclaimable) and span references survive arbitrarily
many UI ticks until their slot is writable again; the consumer does not read a global mutable span-layout
cache. Immutable path geometry is retained by snapshots, and realized path data is copied into fence-banked
GPU buffers during submit. `ImageUploadQueue` holds evictions while **any adopted host snapshot** can record
the image again. Once the last reader releases it, `ImageTextureStore` stamps retirements with the last
actual GPU submit fence; textures, descriptor slots, atlas cells and uploads are recycled only after that
fence completes. Neither a scene sequence nor a count of popup/main submissions substitutes for a GPU fence.

Gates: `SceneFrameOwnershipTests` covers pinned-slot overwrite and concurrent header/arena consistency;
`IndependentCompositorTests` runs twenty render ticks while UI is blocked for approximately 200 ms;
`SceneImageLifetimeTests` covers indefinitely retained scenes, shared-device readers and eviction/readoption;
VerticalSlice `SceneSnapshotChecks` and `CompositorAnimationChecks` cover detached values, generation and
span lifetime, warmed allocation, independent sampling, retarget, cancellation, visibility parking and the
compositor overlay's row-pool bound (sparsity at the scene high-water, the capacity fallback, tick allocation).
These headless gates do not establish GPU pixel parity or eliminate GPU/GC stalls. Scheduler deadlines
yield between complete callbacks, not inside live-mutating reconciliation; staged transactional reconciliation
is a separate outstanding requirement, not implied by this snapshot migration.

Assemblies: **`FluentGpu.Hosting`** (owns the threads, the publisher, the quarantine ledger, the
device-lost rendezvous, the worker pool) · **`FluentGpu.Render`** (the render-thread frame body:
record → batch → submit-call; owns the DrawList arenas) · **`FluentGpu.Windows` (D3D12/ folder)** (leaf; owns every
`ComPtr`, the GPU fence, the deferred-delete ring, the texture-staging ring, the DComp present-tree).

This is the deep, buildable design behind **`hardened-v1-plan.md` §2 (threading model) and §4.1 (the
render-thread seam)**. It goes deeper than the plan: the actual types, the exact memory-ordering, the
reclaim algorithm, the failure rendezvous, and the test ledger. It does **not** redesign the
cross-subsystem contracts — it consumes them. Where a shared type is owned elsewhere it is referenced,
not duplicated:

- SceneStore SoA columns, `NodeFlags`, the dirty worklist, `Mutate()` epoch chokepoint, `CleanSpanWitness`
  — **owned by Scene/Render** (`architecture-spec.md` §4.4/§4.5, §5.4; `gpu-renderer.md` §13).
- DrawList opcode set, `QuadInstance`, batcher, SortKey — **owned by Render** (`gpu-renderer.md` §3–§13).
- RHI surface (`IGpuDevice`/`ISwapchain`/`ICommandEncoder`/`SubmitDrawList`) — **owned by Rhi**
  (`architecture-spec.md` §4.7; `gpu-renderer.md` §2).
- Reconciler/Hooks effect timing, memo skip, `DepKey` — **owned by Reconciler** (`architecture-spec.md` §5.6).
- COM ruling, `[LibraryImport]`, hand-vtable `calli`, `[GeneratedComInterface]` split — **owned by the COM doc**
  (`dotnet10-csharp14-zero-alloc.md` §4; `hardened-v1-plan.md` §4.2).

This subsystem **owns** exactly: the 3-thread topology + single-writer table, `SceneFramePublisher`,
`SnapshotColumns`, `QuarantinePolicy`/`QuarantineLedger`, `ThreadGuard`, the render-private DrawList
arena ring, the render-frame ordering invariant, the **retire-fence handshake** that unifies CPU-slot
and GPU-resource lifetime, the device-lost cross-thread rendezvous, backpressure policy, the
`ReconcileSlicer`, the worker-pool harness, and the build-order gate.

Decisions are stated as MADE. Open items are `OQ-n`.

---

## 0. The one sentence, and the one honest caveat

**Safety rests on confinement + immutability — single-writer per piece of mutable state, immutable POD
snapshots across threads — not on a human auditing memory barriers forever.** Every hazard that reduces
to "one thread owns this refcount/slot/column" is SAFE-by-construction. There is exactly **one**
lock-free fence surface left (the publish/consume/retire handshake), and it is **MANAGED-sampled**:
there is no managed ThreadSanitizer, so its acquire/release correctness is reviewed + schedule-fuzzed +
golden-checked, never *proven*. We shrink the lock-free surface to that one named handshake and treat
any new lock-free shortcut as a standing review red-flag.

And the blunt operational truth carried from the plan: **production safety == CI coverage.** Every
`ThreadGuard.AssertWriter` / `QuarantineLedger` deterministic-throw is `[Conditional("FGGUARD")]`-erased
from the shipping NativeAOT binary, so in the customer's hands these hazards are caught by the corpus the
team maintained, not by the running app.

> **Landed (2026-07-23) — async is DEFAULT-ON; env flags removed.** The Step 5 async flip is landed and is now the
> **default for every real windowed host** (`AppHost` selects `RenderLoopMode.Async`; a Headless window stays
> `RenderLoopMode.SingleThread` so the VerticalSlice gates are deterministic). The `FG_RENDER_THREAD` and
> `FG_RENDER_ASYNC` env flags are **deleted** — there is no runtime toggle. `RenderLoopMode.ForceSync` (render thread,
> UI blocks in `DrainSync`) survives only as an internal `AppHost` constructor override for seam tests/probes; nothing
> selects it by default. The 2026-07-03 dim-composite defect that once held async off is fixed (BindDComp deferred to the
> presenting thread's first present) and re-verified 2026-07-23 with on-screen desktop captures + a 4-minute resize/scroll
> soak (zero device-lost). The staged-landing narrative below is kept as history.

> **Implementation note (2026-07-01) — landing as Cut A.** Per `docs/plans/render-thread-seam-landing-plan.md` §2 the
> seam is being landed as **Cut A (submit-only)**: the per-frame carrier is a `RenderFrame` naming a finished DrawList in
> a `DrawListArenaRing`, and **record stays on the UI thread** (already sub-ms + zero-alloc; the measured stall is in
> submit/present). The **Cut B** `SceneFrame`/`SnapshotColumns` design in §2.1/§3 — record-on-render — remains the
> eventual target *only if* record ever shows on the UI-thread budget; the sections below describe it and are reconciled
> to Cut A section-by-section as the seam lands. **Steps 1 (foundation) + 4 (force-sync render thread, then default-off behind `FG_RENDER_THREAD` — a flag since deleted, see above; `RenderThread` submits/presents while the UI blocks in `DrainSync` — the async flip is Step 5, soak-gated) are LANDED + gate-green**
> (`SceneFramePublisher` + `DrawListArenaRing` + `QuarantineLedger` + `QuarantinePolicy`, wired as a UI-thread
> pass-through in `AppHost.Paint`; `Quarantine` logically 0). The `ThreadGuard`, quarantine-derivation (§5.1), publisher
> ordering (§2.2), 3-slot rule (§2.3) and arena-ring rationale (§6) apply to both cuts unchanged.

> **The UI thread is a dedicated 32 MB thread (2026-08-16).** `FluentApp.RunCore` runs the whole UI/frame loop —
> DPI awareness, window, device, pump — on a thread it creates with a **32 MB stack reserve** (`FluentApp.UiThreadStackBytes`),
> STA, joined by `Main`; it is *not* the process main thread. Reason: record stays on the UI thread (Cut A above) and
> `SceneRecorder.Walk` is recursive with a large frame (~21.5 KB optimized, several times that under the Debug JIT);
> on the apphost's default 1.5 MB main-thread reserve the recorder's stack-headroom guard tripped at ~68 levels in Release
> and at track-row depth in Debug, degrading by **not painting the deepest subtree** — silently. The reserve is committed
> on demand (no cost); the guard remains as the last-resort net and its trips are now counted
> (`SceneRecordStats.DepthAborts` → `FrameStats.DepthAborts`, `[record] depth-abort` Diag, one `Console.Error` line) and
> pinned by `gate.record.depth-abort-counts` / `gate.record.depth-budget-ui-stack`. `ThreadGuard` roles bind per thread
> at runtime, so nothing here assumes the process main thread; the render thread is unchanged.

> **Modal move/size (butter-smooth resize v2).** Today **`WndProc == the presenting thread`**: keep-alive modal paints
> (`WM_TIMER` / throttled `WM_SIZE`) call `AppHost.Paint` inline on that thread, including `Present()` and any
> one-shot `HintSettlePresent`/`DwmFlush` on settle (inline only, after the video placement commit; a render-thread
> present never flushes — F101). The WndProc budget invariant therefore applies directly — modal
> ticks must stay sub-ms on the UI thread. Under the async render loop (now the default; formerly behind the removed
> `FG_RENDER_THREAD`/`FG_RENDER_ASYNC` flags), **DirectComposition calls (`SetOffset`, `Commit`, `BindDComp`) remain
> confined to whichever thread presents** — this is exactly the deferral that fixed the dim-composite defect (`BindDComp`
> runs on the render thread's first present); the WndProc must not touch DComp without an explicit SPSC wake (see
> `pal-rhi.md` §1.2 modal table).
>
> **One window's modal loop does not freeze the others (F093).** The loop runs inside a `DispatchMessage` on the one UI
> thread, so the process frame loop (`FluentApp`: `RunFrame` + `TickDetachedHosts`) is suspended for the whole gesture. Each
> beat of the loop (`WM_TIMER`, every modal `WM_SIZE`) therefore raises `IPlatformWindow.ModalLoopTick` after the window's own
> paint decision; `AppHost.OnModalLoopTick` walks to the root host and, throttled to ~30 Hz by ONE shared stamp
> (`ModalPaintThrottle.ShouldSkipPeerTick`), calls the keep-alive `Paint` — never `RunFrame`, which pumps and dispatches
> messages and must not nest inside another window's dispatch — on every other live, unparked window. `Paint` drains posts,
> runs timers, flushes and records, and its modal idle skip makes a peer with nothing awake free. A pop-out's own swapchain
> resize is one latest-wins slot (`PostOwnResize`) applied once per render turn, so a live pop-out resize costs one
> `ResizeBuffers` per tick however many `WM_SIZE`s arrived.
>
> **A fullscreen pop-out parks the main window it covers (F118).** The DXGI occlusion latch is unreliable for a flip-model
> composition swapchain another top-level covers, so the primary host asks `WindowCoverPolicy.Covers` once per `RunFrame`
> (only when a child is fullscreen): the child is fullscreen, active, on screen and its outer rect contains the main window's
> (24 px tolerance for a maximized window's invisible border). The main window then parks exactly like a minimized one
> (`IsParked`, `InputHooks.WindowOccluded`) and un-parks on the first sample that fails (alt-tab, snap, exit fullscreen).
> Measurement-gated: no performance win is claimed; the general `SetWinEventHook` tracker is deliberately not built.

---

## 1. The 3-thread topology + single-writer confinement table

Three thread classes. Each piece of mutable state has **exactly one writer thread**. This is the entire
safety argument; the rest of the doc is mechanism.

```
┌─ UI THREAD ("the Reactor thread"; the OS message thread; STA for UIA/OLE) ───────────────────┐
│ SOLE WRITER OF: SceneStore SoA columns · LayoutCache · ComponentTable · HookCells ·          │
│   prev-Element retention · Brush/Clip/GlyphRun/Path INTERN side · skyline atlas PACKING math ·│
│   InputEventRing READ cursor · QuarantineLedger producer side · publish slot picker           │
│ RUNS phases 1–7, 6.5, PUBLISH(13a), 12 (passive effects, frame N+1)                           │
│ TOUCHES ZERO COM. No ComPtr, no command list, no GPU fence, ever. (FGCOM-pinned.)             │
└───────────────────────────────────────────────────────────────────────────────────────────────┘
        │  PUBLISH(13a): copy SnapshotColumns into a free SceneFrame slot → seal →
        │   Volatile.Write(_publishedIdx) (release) ; signal Channel<seq> cap-1 DropOldest (wakeup only)
        ▼
┌─ RENDER THREAD (one, dedicated, name "fgpu-render", thread-affinitized, outlives any frame) ──┐
│ SOLE WRITER & SOLE COM OWNER: every ComPtr · RhiHandleTable · PSO cache · instance UploadRing ·│
│   texture-staging ring · glyph GPU atlas pages · path tess slab · GPU fence · deferred-delete  │
│   ring · DComp device/visual-tree · render-private DrawList arenas (ring of >=3) ·             │
│   QuarantineLedger consumer side (_lastConsumedSeq writer) · DeviceLost recovery executor      │
│ RUNS phases 8–11 on the consumed snapshot: DRAIN(workers, atlas evict, retire) → record →      │
│   batch → submit → present (+ Volatile.Write present-ack)                                      │
│ DETECTS device-lost → Volatile.Write(reasonWord) → cross-thread rendezvous (§9)                │
└───────────────────────────────────────────────────────────────────────────────────────────────┘
        │  pure jobs by handle (decode/palette/page-fetch/tess-cold/glyph-RASTER-when-v2)
        ▼
┌─ WORKER POOL (owned threads, NOT ThreadPool; N = clamp(ProcessorCount-2, 2..6)) ──────────────┐
│ Pure functions over immutable inputs → POD results by handle. Touch NO SceneStore, NO RhiTable,│
│   NO GPU fence, NO ComPtr (decode via IImageCodec returns a managed/native pixel buffer the     │
│   render thread uploads). Each job AllocScope-wrapped. Results land in a lock-free MPSC ring,   │
│   drained by the render thread at phase-8 DRAIN. Carries a TargetGen for stale-drop.            │
└───────────────────────────────────────────────────────────────────────────────────────────────┘
```

### 1.1 The confinement table (binding; the `ThreadGuard` enforces it)

| Mutable state | Sole writer | Readers | Cross-thread mechanism |
|---|---|---|---|
| SceneStore columns (Topology/Bounds/NodePaint/Flags/…) | UI | UI; render reads **only via SnapshotColumns copy** | value-copy at PUBLISH |
| `WorldTransform[]` (composed phase 7) | UI | render (copied) | value-copy at PUBLISH |
| LayoutCache, ComponentTable, HookCells | UI | UI only | none |
| Brush/Clip/GlyphRun/Path **intern + content tables** | UI (append+mutate side) | render (read by handle) | **append-mostly, content-immutable; epoch-stamped** (§7) |
| InputEventRing | FluentGpu.Windows/Pal/ (write) / UI (read) | — | host-owned POD ring, drained once/frame |
| DrawList arenas (ring >=3) | render | render | render-private; UI never swaps/resets one |
| every `ComPtr`, RhiHandleTable, PSO, UploadRing, staging ring, atlas pages, GPU fence | render | render | none — COM never crosses the seam |
| `_publishedIdx`, sealed SceneFrame slot bytes | UI (write) → render (read) | — | Volatile release/acquire (§2) |
| `_consumeIdx`, `_lastConsumedSeq`, present-ack seq, device-lost reason | render (write) → UI (read) | — | Volatile both-directions (§2) |
| QuarantineLedger entries | UI (append on free) | UI (reclaim) | gated by `_lastConsumedSeq` (Volatile.Read) |
| deferred-delete ring (GPU resources) | render | render | keyed by GPU fence value |
| worker job results MPSC ring | worker (write) → render (read) | — | lock-free MPSC, `TargetGen`-guarded |
| **Detached child** (pop-out) UI state: scene, reconciler, layout, its `SceneFramePublisher` | UI (the one UI thread; the child is ticked inside the parent's loop) | render (via the child's own seam) | the child's OWN triple buffer + target epoch (§1.1.1) |
| **Detached child** swapchain, DComp presenter, retained frame, skip-submit baseline, `_presentOwed` / `_slotDeferred` | render (the parent's shared thread) | UI reads `HasPresentedContent` only | `DrainChildRenderSources` turn; created / released only under the park (§1.1.1) |
| the shared `ImageCache` | UI: ONE pumping host per loop iteration (§1.1.1) | every host | per-id `ImageStatusChanged` routes a completion to the owning host's nodes |

**The single most important decision: the render thread owns every `ComPtr`.** There is exactly one
thread that can `AddRef`/`Release`/`Dispose` any `ComPtr`, so the "COM-under-AOT cross-thread refcount
race" is not audited — it is impossible. Cost: the UI thread cannot touch a GPU resource. That is the
point. `SceneFrame` transfers ownership of *handles* (POD), never a `ComPtr` reference; a dedicated
`FGCOM` analyzer rule pins each COM object to one thread (`hardened-v1-plan.md` §4.2).

### 1.1.1 Detached children (pop-outs): who ticks, who presents, what the park covers (F113, AS-BUILT 2026-10)

The three-thread picture above is the primary window's. A **detached child** (the Wavee video pop-out; `AppHost` built with
`isDetachedChild: true`, opened by `OpenDetachedWindow`) is a second full `AppHost` that does NOT get a second render thread: it
shares the parent's device, fonts, strings and `ImageCache`, and the parent's single `fgpu-render` thread. One cadence and one
latency budget serve N swapchains, so the contract below is what keeps a pop-out from stalling the main window and back.

```
 UI THREAD (one)                                         RENDER THREAD (one, the parent's "fgpu-render")
 FluentApp loop:                                         loop turn (display tick / wake):
   parent.RunFrame()      -- pumps ImageCache --+          parent present turn -> parent seam -> PRIMARY swapchain
   parent.TickDetachedHosts()                   |            (credit, pacing, depth: the primary's own)
     child.RunFrame()     -- no pump -----------+          extraDrain = DrainChildRenderSources, once per turn:
       gate: at most 1 production per PARENT tick |          for each child (copy-on-write snapshot):
       publish -> CHILD seam (own triple buffer)  |            probe the CHILD's slot without waiting (busy => defer)
     child.TryRevealDetached                      |            TryAcquire its seam -> SubmitDrawList(child swapchain)
                                                  |            -> PresentFrame (blocking, or NoWait => owed) -> video drain
 UI THREAD, only under the park (Quiesce):        |          a FAILED child (RenderFailed latch) is skipped: no
   child create / dispose, primary resize         |            motion re-present, retry state cleared, video drained
   (swapchain + DComp COM: see the exception)     v
                                           the SAME ImageCache: the primary pumps it; the child routes per-id completions
```

- **Who ticks the child UI.** The one UI thread, inside the parent's loop (`FluentApp`: `RunFrame` then `TickDetachedHosts`, which
  also reaps a closed child and reveals a hidden one). Its production is gated to one frame per COMPOSITOR tick of the PARENT
  render thread's display clock (`ProductionGateBlocks`, F106); `CombineWait` ORs `WakeOnDisplayClock` across hosts so a shorter
  cadence wait never disarms it. A modal move/size loop of any window keeps every window ticking (`OnModalLoopTick`, F093).
- **Who presents.** The parent's render thread, on the child's OWN swapchain through the direct route
  (`SubmitDrawList(..., childTarget)`); a child never composites into the primary back buffer or numbers surfaces into the
  device-wide tile pool, and owns no retained-tile table (F090 / F229). A child's seam is its own publisher, target epoch and
  retained frame; the parent drains it in `DrainChildRenderSources`.
- **Per-target pacing.** Each child has its own present slot (probed without waiting, never blocking the shared thread: a busy
  slot defers and is retried on the next tick), its own present-queue depth policy and GPU sample, and its own pace evidence
  (`ChildPresentPace`, `PresentLedger.RecordChild`). A turn whose only motion is a child's presents nothing for the parent, and
  a parent publication is not delayed by a child (F094 / F097). A refused non-blocking present (`present-nowait`, F085) leaves
  the frame owed on that child alone.
- **What the park covers.** `RenderThread.Quiesce` is an interruptible rendezvous (F207). Child creation, the child's close
  (ONE park for unregister plus release, F117) and a primary resize take it. A child's own swapchain resize and a popup's
  create / dispose do NOT: they ride the render mailbox (`PostOwnResize`, `PopupRenderOp`) and are applied on the render thread
  at the top of a turn. A hidden, cloaked (F107) or covered (F118) host is PARKED: it paints nothing and its render motion
  pauses; a pop-out is created hidden and revealed after its first present (F115).
- **UI-thread COM under the park is an EXCEPTION, not the rule.** "The UI thread touches zero COM" holds for every frame-rate
  path. The park is the one sanctioned exception, because the render thread, the sole COM user, is stopped: the child's
  `CreateSwapchain` (`CreateSwapChainForComposition`, RTV heap, command list), `DisposeSwapchain` (the target's own fence wait,
  the DComp presenter release) and the primary's resize run on the UI thread inside the rendezvous. The primary host's own
  constructor creates its swapchain on the UI thread before any render thread exists, for the same reason. These calls are rare
  (an open, a close, a resize), bounded (the park is interruptible and the dispose waits only for its own target's fences) and
  never overlap a render-thread COM call.
- **One pump for the shared `ImageCache` (F108).** The primary pumps it on every `RunFrame`; a child neither pumps it, advances its
  presentation clock, ticks it nor clears its content-changed list, so the per-turn apply work is not done twice and the child
  is not woken for the primary's decodes. A child subscribes to `ImageStatusChanged` itself, so a completion for an image ITS
  nodes show marks those nodes dirty and wakes the child alone. Exception: while the primary is parked (its `RunFrame` returns
  before any pump) the child pumps the cache, or a pop-out playing with the main window minimized would never receive artwork.
- **A failed child (F109).** A non-device-loss exception in a child's submit latches `RenderFailed` once, logs one line and
  raises `IDetachedVideoWindow.OnRenderFailed` on the RENDER thread; the owner marshals to its UI thread and falls back inline
  (Wavee: `State.ReportClosed`). From the latch the child does nothing device-related: `HasOwnRenderMotion` is false (its live
  rows cannot hold the shared loop at the display tick), `DrainChildRenderSources` skips its present and motion re-present, and
  only its pending video placement is still drained, best-effort: that drain never throws on the shared render thread (a throw
  is logged once and stops further drains for that child).
- **Device loss (F099).** A child has no `DeviceLostCoordinator`: the parent's `RecoverDeviceAfterDump` is its only notice.
  `RecoverDevice` rebuilds every swapchain, so the recovery invalidates each child's target epoch, elision baseline and owed
  present on the render thread, applies its queued swapchain work after the rebuild, and posts it a full repaint
  (`MarkAllPaintDirty`, `_repaintTargetValid = false`, wake) on its UI thread.
- **Not budgeted by this design.** Whether one render thread can keep N high-refresh swapchains on cadence is measured, not
  designed: read the `[render.pace]` `child=` tail and the `PresentLedger` child rows (F244 split, F085 hypothesis) before adding
  a render thread per window.

### 1.2 `ThreadGuard` — deterministic single-writer enforcement

```csharp
namespace FluentGpu.Hosting.Threading;

public static class ThreadGuard
{
    // set ONCE at thread spawn; never reassigned.
    [ThreadStatic] private static ThreadRole t_role;
    private static int s_uiThreadId = -1, s_renderThreadId = -1;

    public enum ThreadRole : byte { Unbound = 0, Ui = 1, Render = 2, Worker = 3 }

    internal static void BindCurrent(ThreadRole role) { t_role = role; /* record id */ }

    [Conditional("FGGUARD")]                 // erased from shipping AOT; live in CI/asserts builds
    public static void AssertUi()     { if (t_role != ThreadRole.Ui)     ThrowWrongThread(ThreadRole.Ui); }
    [Conditional("FGGUARD")]
    public static void AssertRender() { if (t_role != ThreadRole.Render) ThrowWrongThread(ThreadRole.Render); }
    [Conditional("FGGUARD")]
    public static void AssertWorkerOrRender() { if (t_role is not (ThreadRole.Worker or ThreadRole.Render)) ThrowWrongThread(ThreadRole.Worker); }

    [DoesNotReturn] private static void ThrowWrongThread(ThreadRole expected)
        => throw new ThreadConfinementViolation(expected, t_role); // deterministic, never swallowed
}
```

`AssertWriter` style: every mutating SceneStore/RhiTable accessor opens with `ThreadGuard.AssertUi()` /
`AssertRender()`. Because it is **deterministic throw** (not a best-effort log) and runs under the
`FGGUARD` define in every CI build, a confinement violation **cannot reach a green PR**. It is the
SAFE-by-construction backstop for "someone wired a call onto the wrong thread."

`FGGUARD` is defined in: all unit/integration test configs, the `seam.race` soak build, the
fault-injection build. It is **undefined** in `Release`/`Ship` (AOT) — so the guard, and its
`ThreadStatic`/branch, vanish entirely. This is the "production safety == CI coverage" line.

---

## 2. `SceneFramePublisher` — triple-buffer, both-directions-volatile, the exact ordering

The publisher is the seam point. It carries the immutable per-frame snapshot from UI→render with one
release-store / acquire-load happens-before, and protects slot reuse with a symmetric consume index.

### 2.1 The POD snapshot (`SceneFrame`) and what lives in it

`SceneFrame` is a POD value (no GC ref except the *retained-table roots*, which are content-immutable and
addressed by handle). It is **Cut B**: record runs on the render thread, so the frame carries the inputs
record needs, not a finished DrawList.

```csharp
namespace FluentGpu.Hosting.Threading;

// One per triple-buffer slot. ~cache-line header + pointers into render-readable buffers.
public struct SceneFrame
{
    public ulong PublishSeq;                 // monotonic; the happens-before token
    public int   NodeCount;                  // live node count this frame
    public SnapshotColumns Columns;          // VALUE-COPIED hot columns (see §3)
    public DamageView Damage;                // device-space damage rects (<=16 or full-frame flag)
    public CapturedEpochs Epochs;            // per-realization-table epoch arrays captured at publish (§7)
    // Stable roots into append-mostly, content-immutable retained tables (read by handle on render thread):
    public RetainedTableRoots Tables;        // Brush/Clip/GlyphRun/Path/Image table base + count snapshot
    public FrameTimeInfo Time;               // delta, vsync target — for any render-thread-side timing
    public PresentIntent Present;            // VideoSurface placements, DComp-commit-needed flags (§10)
}
```

`SnapshotColumns`, `DamageView`, `CapturedEpochs`, `RetainedTableRoots` are all blittable POD; the
buffers they point at are render-readable (see §3 for the copy and the budget). **No SceneStore column
array is aliased into the SceneFrame** — they are value-copied, because the UI thread mutates them next
frame.

### 2.2 The publisher type and the exact memory-ordering

```csharp
public sealed class SceneFramePublisher
{
    private readonly SceneFrame[] _slots = new SceneFrame[3];   // triple-buffered
    private readonly SnapshotArena[] _slotArenas;               // 3 render-readable column arenas (one per slot)

    // both-directions-volatile (the critique fix): UI reads _consumeIdx before picking a free slot.
    private int  _publishedIdx = -1;        // written by UI (release), read by render (acquire)
    private int  _consumeIdx   = -1;        // written by render (release), read by UI (acquire)
    private ulong _publishSeq;              // UI-private monotonic counter
    private ulong _lastConsumedSeq;         // written by render (release), read by UI (acquire) — also feeds quarantine

    private readonly Channel<ulong> _wake;  // cap 1, DropOldest — WAKEUP/COALESCE ONLY, never the data path

    // ── UI THREAD ───────────────────────────────────────────────────────────────────────────
    public void Publish(in SnapshotRequest req)
    {
        ThreadGuard.AssertUi();
        int consumed = Volatile.Read(ref _consumeIdx);      // ACQUIRE — what render is/was reading
        int free = PickFreeSlot(_publishedIdx, consumed);   // never the published-not-yet-consumed slot, never the consuming slot
        ref SceneFrame f = ref _slots[free];

        ulong seq = ++_publishSeq;
        SnapshotColumns.CopyInto(_slotArenas[free], req, out f.Columns); // §3: the actual copy + budget
        f.PublishSeq = seq; f.NodeCount = req.NodeCount; f.Damage = req.Damage;
        f.Epochs = CapturedEpochs.Capture(req);             // §7: snapshot realization epochs
        f.Tables = RetainedTableRoots.Snapshot(req);
        f.Present = req.Present;

        Volatile.Write(ref _publishedIdx, free);            // RELEASE — publishes ALL stores above as visible-before
        _wake.Writer.TryWrite(seq);                         // coalescing wakeup; failure (full) is fine — render re-reads idx
    }

    // ── RENDER THREAD ───────────────────────────────────────────────────────────────────────
    public bool TryAcquire(out SceneFrame frame)
    {
        ThreadGuard.AssertRender();
        int idx = Volatile.Read(ref _publishedIdx);         // ACQUIRE — pairs with Publish release
        if (idx < 0) { frame = default; return false; }
        frame = _slots[idx];                                // POD copy of header; column buffers are slot-arena-backed
        Volatile.Write(ref _consumeIdx, idx);               // RELEASE — UI now knows this slot is in use
        Volatile.Write(ref _lastConsumedSeq, frame.PublishSeq); // RELEASE — drives consume-gated quarantine (§5)
        return true;
    }
}
```

**The happens-before, stated exactly.** All the field stores in `Publish` (the column memcpy, the epoch
capture, the table roots) are ordinary stores; the single `Volatile.Write(ref _publishedIdx, free)` is a
**release** that makes every prior store visible to any thread that performs the paired **acquire**
`Volatile.Read(ref _publishedIdx)` in `TryAcquire` and observes that value. .NET's `Volatile.Write`/`Read`
are release/acquire (ECMA-335 + the .NET memory model clarifications); on x64 and Arm64 this is the
correct and sufficient fence — no `Interlocked`, no full barrier needed on the hot publish path. The
**reverse** direction (`_consumeIdx`, `_lastConsumedSeq`, present-ack, device-lost reason) is *also*
volatile, so the UI thread's slot picker and quarantine-tick never race the render thread's reads/writes.

**Why not `Channel<SceneFrame>` as the data path.** A bounded `Channel` with `DropOldest` *coalesces*
correctly for wakeup but cannot be the data carrier: (a) it would box/queue the value with `ValueTask`
machinery on a path we want lock-free, and (b) DropOldest silently discards frames whose slots we must
still account for in quarantine. So the **channel is cap-1 DropOldest wakeup-only**; the triple buffer is
the data; **slot recycling is the retire-fence handshake (§5/§8), not the channel's drop callback.**

### 2.3 `PickFreeSlot` — why 3 slots, never 2

With 3 slots, at any instant the render thread may be reading slot `c` (`_consumeIdx`) and the UI thread
may have a freshly-published-but-not-yet-consumed slot `p` (`_publishedIdx`). The UI thread must write
into a slot that is **neither** — the third slot is always available. Two slots cannot guarantee this:
the UI thread could overwrite the slot the render thread is mid-read of (the both-directions-volatile read
of `_consumeIdx` makes the hazard *detectable*, but only 3 slots make it *avoidable* without blocking).

```csharp
static int PickFreeSlot(int published, int consuming)
{
    for (int i = 0; i < 3; i++) if (i != published && i != consuming) return i;
    return -1; // unreachable with 3 slots and at most 2 occupied; FGGUARD asserts
}
```

---

## 3. `SnapshotColumns` — what is copied, and the WorldTransform budget

The render thread must not read live SceneStore columns (the UI mutates them next frame). At PUBLISH the
UI copies the **paint-relevant subset** of each live node's columns into the slot's render-readable arena.

### 3.1 The copied set (~120 B/node, the record-needs subset)

```csharp
[StructLayout(LayoutKind.Sequential)]
public struct SnapshotColumns
{
    // base pointers into the slot arena; index = compacted live-node index (NOT the sparse slab index)
    public ArenaSpan<NodeHandle>   Handles;       // 8B  — identity + IsLive validation against captured gen
    public ArenaSpan<Affine2D>     WorldTransform;// 24B — composed top-down in phase 7 (the big one; see §3.2)
    public ArenaSpan<RectF>        BoundsLocal;   // 16B — node-local arrange result
    public ArenaSpan<NodePaintLite>NodePaint;     // ~48B — Fill/Stroke/Corners/Opacity/Clip/VisualKind/Layer/StrokeWidth
    public ArenaSpan<NodeFlags>    Flags;          // 4B  — render reads PaintDirty/TransformDirty/SubtreePaint/NeedsLayer/Hidden
    public ArenaSpan<int>          PayloadRef;     // 4B  — GlyphRun/Path/Image index for the per-kind opcode
    public ArenaSpan<TopologyLite> Topology;       // 16B — FirstChild/NextSibling/ChildCount (compacted) for the record walk order
}
```

**Clean-node fast copy.** A node whose `Flags` carry no Paint/Transform/Layout dirt and whose realization
epochs are unchanged is `memcpy`'d wholesale from the *previous* slot's `SnapshotColumns` (the back
snapshot), governed by the same `IsLive ∧ epoch-unchanged` rule the DrawList clean-span reuse uses
(`gpu-renderer.md` §13, `architecture-spec.md` §4.5). So the per-frame copy cost is
**O(changed nodes)** for everything *except* WorldTransform — see below.

What is **not** copied: LayoutInput (layout is done), LayoutAux, A11yInfo, FocusNav, InteractionInfo
(input/UIA read live UI-thread state, never the snapshot). Those stay UI-thread-confined.

### 3.2 The WorldTransform copy budget — the honest correction

**The WorldTransform copy is NOT damaged-only.** An ancestor transform change — a scroll, a camera/pan,
a parent scale animation — dirties `WorldTransform` for the *entire descendant set* while each
descendant's DrawList span stays clean (the `TransformDirty` fast path: the batcher re-applies the new
world transform to the cached instanced quads at submit, no re-record). So during any transform
animation/scroll the WorldTransform column must be fully re-copied for the affected subtree:

> **Budget: up-to-full-tree WorldTransform copy = `NodeCount × 24 B` per frame *during a transform
> animation or scroll***. At 5 000 nodes that is 120 KB/frame — sub-millisecond `memcpy`, but it is
> per-frame while the scroll is live, **not** "0.1 ms damaged-only." Steady idle (no transform dirt) is
> O(changed) again. This is the documented, accepted cost of Cut B + composition-style scrolling.

`OQ-1`: a *subtree-scoped* WorldTransform copy (copy only the dirtied subtree's contiguous compacted
range, leaving the rest memcpy-clean from the back snapshot) reduces this to O(scrolled subtree). It
requires the compaction order to keep a subtree contiguous, which the record-walk order already wants —
fold it in if the 5k-node full copy ever shows on the publish budget. Default v1: full-column copy on any
transform dirt (simpler, correct, measured sub-ms).

### 3.3 Zero-alloc

The three slot arenas are `SnapshotArena` instances backed by
`GC.AllocateUninitializedArray<byte>(cap, pinned: true)` (per `dotnet10` §A), grown only on a new
high-water node count (geometric ×2, never shrunk, old buffer deferred-freed behind the consume index).
The per-frame copy is `Buffer.MemoryCopy` / `Span.CopyTo` over those arenas. **Zero managed allocation at
PUBLISH** in steady state.

### 3.4 Differential (incremental) capture — IMPLEMENTED

`SceneRecordingSnapshot.CaptureIncremental(source, extraRoots, lastCapturedSeq)` refreshes a slot's snapshot
**in place**, copying only what changed since the publication that slot last captured; `Capture` (the full
copy) remains the fallback and the first capture. `SceneFramePublisher.PublishScene` chooses between them per
slot; `FrameStats.CapturedNodes` reports the nodes actually COPIED, so a coast frame reads a handful instead
of the tree.

**What incremental still does every time.** The reachability WALK — three topology-column reads per node —
runs on both paths. It is what keeps "a parked page's slots read as dead" and "an unparked page's slots come
back live" exact rather than approximately right, and it costs a fraction of what it saves (~17 dense column
copies plus ~25 sparse-table probes per node). Derived state that follows the reachable set rather than the
copied set — the referenced-image set and the live span-run set — is likewise re-derived every capture, from
the snapshot's OWN columns. The tiny lists (orphans, overlays, drag/spotlight roots, the removal ledger, the
scrollbar chrome and scroll-bind topology) are rebuilt in full every capture: all are budget-capped, and
rebuilding is cheaper than tracking deltas through them.

**The capture ledger (`SceneStore.Capture.cs`).** `_recordDirtyStamp` answers a RENDERER question ("what must
be re-recorded") and is deliberately incomplete for a COPY question: layout writes `Bounds` across a whole
subtree off one dirty ancestor, `ClearTransformDirty`/`ClearRecordDirty` mutate the flag and dirty-bit columns
with no mark at all, and hover/press/focus flip `NodeFlags` without a record mark. So the store keeps a second,
copy-shaped ledger: `NoteCaptureChanged(idx)` stamps one node (no ancestor walk — a copy is per-node), and
every mutation of a captured column must either call it or be covered by `NoteBulkMutation()`, the escape
hatch that forces the next capture of every slot to be full. Layout passes (`FlexLayout.BeginMeasurePass`) and
reconciler commits (`Reconciler.WriteColumns`) take the escape hatch wholesale — they write half the columns
across arbitrary subtrees and enumerating the rest precisely would be an audit whose single miss is a
stale-pixel bug. Coast frames do neither, which is exactly why they stay incremental. `NodeFlags` is read
through a by-VALUE `Flags(h)`; writers go through `SetFlagBits`/`ClearFlagBits`/`Mark`/`Unmark`, so the
compiler — not a reviewer — enforces that no flag write escapes the ledger.

**Validity is conservative and self-declared.** `CanCaptureIncremental` refuses on: a different store instance;
a baseline that is not the one the snapshot holds; a publication counter that has not advanced; a store whose
node high-water shrank (`TrimExcessCapacity`); a ledger floor risen past the baseline; or any bulk mutation
since the baseline. It returns false rather than guessing, and the caller falls back to a full copy — the
fallback is the normal answer on any frame that reconciled or laid out, not an error path.

**The three-slot ledger retention rule.** The publisher's slots hold snapshots of three different publications,
so the store's ledgers cannot be trimmed by the consumed sequence alone: the OLDEST slot's next incremental
refresh needs every delta since ITS baseline. `SceneFramePublisher.OldestSlotCaptureSeq` is the minimum
capture sequence across the slots **that have actually captured** (a never-written slot is excluded, not
counted as publication 0 — in the steady state only two of the three rotate, and counting the third as 0
would pin every ledger open forever). The host then trims to
`min(LastConsumedSeq, OldestSlotCaptureSeq)` for the record-dirty and pending-removal ledgers, and to
`OldestSlotCaptureSeq` for the capture ledger, immediately after `NotePublished` — which is now called
*before* `ClearTransformDirty`/`ClearRecordDirty` so the ledger entries those clears produce are stamped
against the NEXT publication rather than the one just captured.

**Parity is the definition of correct.** An incremental refresh is right iff the snapshot it produces is
column-for-column indistinguishable from a from-scratch capture of the same store at the same instant
(`SceneRecordingSnapshot.EqualsForParity`). In a DEBUG/`FLUENTGPU_DIAG` build that opts in
(`SceneRecordingSnapshot.ParityMode`: `--fg capture-selfcheck` samples the first capture of each incremental streak and then
every Nth, `--fg capture-validate` every capture) incremental
captures are re-derived in full into a scratch snapshot and compared; on a divergence it reports the offending column and
REDOES the publication as a full capture, so the frame stays correct while the audit stays loud. It is off by default:
one verification re-captures the whole scene whatever changed (12.9 ms on a docked-queue page in Debug, the idle
13-22 ms frames of 2026-11-07), and an interactive Debug run must cost what changed. Release compiles the check out. Gates: `gate.capture.incremental-coast` (a scroll-only frame copies ≤ 8 nodes where a
full capture copies 204, with column parity), `gate.capture.gap-union` (a slot that skipped two publications
still reaches full parity against its own older baseline), `gate.capture.add-remove-parity` (adds, removes and
a recycled slot index, interleaved with incremental captures), `gate.capture.string-refcount-no-churn`
(a stable retained set and zero Pin/Unpin churn across four incremental coast captures),
`gate.capture.capacity-trim-falls-back` (a column trim is detected as invalid and the fallback is exact), plus
`IncrementalCaptureTests` for the publisher-side slot baselines.

### 3.5 The compositor overlay — a bounded row pool, not a per-node column (2026-09-09)

`RenderCompositorAnimations` poses nodes on the render thread by writing an **overlay** over the snapshot's authored
columns, never into them (`gate.compositor-authored-isolation`). Three payloads can be overlaid: `NodePaint` (transform,
opacity, blur, clips, stroke trims, presented extent), `InteractionAnim` (the hover/press fades) and `BrushAnim`
(the implicit brush transition).

**What this used to cost.** The overlay was three DENSE columns plus four per-node epoch stamps, all sized at the
snapshot's node high-water: `344 + 88 + 60 + 4×4 = 508 B` **per node per snapshot**, and there are three publisher
slots. At the 32 768-node high-water the native ARM64 tour reached, that is `508 × 32 768 = 15.875 MiB` per snapshot
and **47.625 MiB across the three slots** — for a workload where `mem.sample` reports **28–61** live animation tracks.
The overlay was sized by how big the scene *is*, when the only thing that matters is how many nodes *animate*.

**What it costs now.** Per snapshot: a bounded pool of `OverlayRow` (all three payloads plus a node index and three
presence bits — 500 B/row), a 4-byte-per-node `int` node→row lookup, the existing 4-byte-per-node dirty-epoch stamp,
and one spill row. At 32 768 slots and the 256-row default reserve that is **381 KiB per snapshot, 1.117 MiB across the
three slots** — a **46.5 MiB** reduction, and the `MaxCompositorRows = 4096` ceiling caps it at 1.95 MiB of rows per
snapshot however pathological the scene. A row is bound to a node on its first touch in an overlay epoch and carries
all three payloads, so multiple channels on one node share one row; the presence bits are what make a *reused* row read
as empty, so pooled payloads are never cleared.

**Who may size it — the load-bearing rule.** The pool is reserved **on the publisher side, at exclusive capture time,
and never grown during a compositor tick**: the render thread allocates nothing (`gate.compositor-alloc`,
`gate.compositor-row-alloc`). `SceneRenderFrame.Capture` calls `SceneRecordingSnapshot.ReserveCompositorRows` **after**
`AnimEngine.CaptureCompositorAnimations` has filled that slot's `CompositorAnimationSnapshot`, passing its
`DistinctNodeCount`; the reserve is that demand plus `CompositorRowHeadroom = 32`, floored at
`MinCompositorRows = 256`, capped at `MaxCompositorRows`, and monotone like every other snapshot buffer. Because the
renderer adopts the animation snapshot and the scene snapshot **from the same slot** (`AppHost`:
`Adopt(sceneFrame.Animations, sceneFrame.Scene, …)`, and an animation-only turn re-ticks that same retained slot), the
rows a tick can ask for are exactly the distinct nodes that publication described: **on the host path the pool cannot
overflow.**

**Epoch reset is O(rows), not O(nodes).** `BeginCompositorOverlay` releases the previous epoch's rows by walking the
rows in use and zeroing their lookup entries — each row remembers its own node index, so the reset needs no topology
walk and survives a capture that changed the tree. Only the ancestor **dirty** propagation still uses a per-node epoch
stamp (`_overlayDirtyEpoch`), because an ancestor is marked without owning a row and epoch stamping keeps that O(1) to
reset. Ancestor dirty propagation, multiple channels per node, epoch rollover, recapture, parked/cancelled tracks and
generations, retargeting, cancellation, visibility parking and multi-axis composition are all unchanged — the existing
`CompositorAnimationChecks` gates are the definition of that.

**The documented overflow fallback.** A caller that drives a tick against a snapshot whose capture never described
those animations (the public API used directly, and `gate.compositor-row-overflow`) can exhaust the pool. The pool then
does not grow, does not allocate and does not throw. Deterministically: the surplus write lands in a discard sink
seeded from the node's authored row (so a caller's `ref` write stays well-defined and is simply not published), the
node's **ancestor dirty chain is still marked** so it re-records, and the peak demand is remembered in
`CompositorRowDemand`. The **next capture reserves that demand** and from that publication on every value lands. No
animation state is ever lost: trajectories, velocities and the feedback poses live in `RenderCompositorAnimations`, not
in the overlay, so an overflow costs at most one tick of one node presented at its authored pose, and it self-heals at
the next publication rather than persisting.

Gates: `gate.compositor-row-sparse` (at the 32 768-node high-water with three animating nodes the overlay backing is
O(reserved rows) — 256 rows, under 512 KiB, >30× under the deleted dense figure computed from the real struct sizes),
`gate.compositor-row-overflow` (320 animating nodes against a 256-row pool: the pool is not grown, nothing is
allocated, 256 nodes are posed, the other 64 present their authored pose while still record-dirty, the demand is
recorded, and the next capture reserves it and poses all 320), `gate.compositor-row-alloc` (200 nodes × 2 channels over
the sparse path allocate 0 bytes across 64 render ticks), plus the pre-existing
`gate.compositor-{ui-stall,authored-isolation,alloc,spring-retarget,park-cancel,ui-partition,key-storage-owned,visibility-pause,multi-axis-compose,parked-rows-free}`.

---

## 4. The render-frame ordering invariant (phase 8 internal order)

The render thread, on each acquired `SceneFrame`, executes a **fixed internal order**. Getting this order
wrong is the difference between "redraw" and "use-after-free / stale-pixel." The invariant:

```
RENDER FRAME (one acquired SceneFrame):
  R0. DRAIN
       a. drain worker MPSC result ring → upload decoded textures via texture-staging ring,
          intern palette results, mark GlyphRun realizations ready. (TargetGen-guarded: stale dropped.)
       b. atlas eviction: compute the live-reference set FROM THE SNAPSHOT'S COMMAND STREAM INTENT
          (the GlyphRun/Image handles the snapshot will reference), evict only never-referenced slots,
          BUMP the realization content-epoch for any slot that moved/repacked.
       c. RETIRE: DrainRetired() — pop the deferred-delete ring entries whose keyed GPU fence has
          completed AND whose seq < _lastConsumedSeq, and ComPtr.Dispose them (§8). Pop CPU-slot
          retire-requests likewise. (Both fences cleared, ordered.)
  R1. RENDER-LOCAL EPOCH VALIDATION
       For each clean DrawList span we intend to reuse: compare the LIVE realization epoch (just
       possibly-bumped in R0b) against the per-span epoch RECORDED INTO THIS RENDER THREAD'S OWN
       BACK ARENA. Mismatch ⇒ the span is stale ⇒ re-record it. This comparison is RENDER-THREAD-LOCAL:
       both the live epoch and the recorded epoch are read by the render thread; ZERO cross-thread
       epoch staleness. (Contrast: a UI-captured epoch could be stale by the time render evicts.)
  R2. RECORD  (phase 8) — walk the snapshot topology; clean spans memcpy from the render-private BACK
       arena into the FRONT arena; dirty subtrees re-recorded; SortKeys into the parallel ulong[].
  R3. BATCH   (phase 9) — radix sort, overlap-aware coalesce, resolve glyph UVs now (atlas pinned).
  R4. SUBMIT  (phase 10) — SubmitDrawList → ExecuteCommandLists → Signal(GPU fence, thisSubmitValue).
  R5. PRESENT (phase 11) — latency-wait → Present → DComp Commit (incl. video hole-punch §10) →
       Volatile.Write(present-ack seq).
```

**Why DRAIN → evict → epoch-validate → record, in that order.** Eviction (R0b) may repack the atlas and
bump epochs; validation (R1) must therefore run **after** eviction so it sees the post-eviction epoch;
record (R2) must run **after** validation so a span invalidated by an evict is re-recorded, not reused.
The eviction liveness set is computed from the snapshot's command-stream *intent* (which handles this
frame references), so a glyph/image referenced by a clean span this frame is never evicted out from under
it. This is the keystone ordering fix from `hardened-v1-plan.md` §4.1.

---

## 5. CONSUME-GATED quarantine — `QuarantinePolicy` / `QuarantineLedger`

The original synthesis reclaimed SceneStore slots by *publish* count while the proof requires *consume*
count — a real use-after-free under DropOldest coalescing (UI publishes p+1, p+2 while render is still
reading the snapshot taken at p, whose columns alias slots the UI is about to reuse). Fixed:

### 5.1 The constant is derived, not magic

```csharp
public static class QuarantinePolicy
{
    // QUARANTINE = the maximum number of frames a snapshot can be IN FLIGHT before the producer
    // is guaranteed the consumer has moved past it. With one render thread reading one published
    // slot at a time, that is the render-in-flight depth.
    public const int RenderInFlightDepth = 1;          // one render thread, one consumed frame at a time
    public const int Quarantine = RenderInFlightDepth + 1; // +1 belt-and-suspenders slack

    // compile-time assertion that nobody hardcoded a "2"
    static QuarantinePolicy()
        => Debug.Assert(Quarantine == RenderInFlightDepth + 1, "quarantine must be derived");
}
```

`Quarantine` is **compile-asserted as a derived constant**, never a literal `2`. In the single-thread
build order (phase 1, §11) it is logically **0** because the UI thread both produces and consumes — no
slot is in flight across threads.

### 5.2 The reclaim rule (the keystone)

> A SceneStore slot freed during production of frame `p` is **reclaimable only when
> `_lastConsumedSeq > p`** — i.e. the render thread has acquired a strictly-later snapshot and therefore
> can no longer be reading the columns that aliased that slot. The render thread `Volatile.Write`s
> `_lastConsumedSeq` on each `TryAcquire` (release); the UI thread `Volatile.Read`s it (acquire) at the
> quarantine-tick.

```csharp
public sealed class QuarantineLedger
{
    private readonly ArenaRing<FreedSlot> _pending;     // (slabIndex, gen, freedAtSeq)

    // UI thread, during reconcile FreeNode:
    public void OnFreed(int slabIndex, uint gen, ulong currentPublishSeq)
    {
        ThreadGuard.AssertUi();
        _pending.Push(new FreedSlot(slabIndex, gen, currentPublishSeq));
    }

    // UI thread, once per frame at PUBLISH-tick (after Publish):
    public void Tick(SceneStore store, SceneFramePublisher pub)
    {
        ThreadGuard.AssertUi();
        ulong consumed = pub.LastConsumedSeq;            // Volatile.Read acquire
        while (_pending.TryPeek(out var s) && consumed > s.FreedAtSeq + (ulong)(QuarantinePolicy.Quarantine - 1))
        {
            _pending.Pop();
            store.ReclaimSlot(s.SlabIndex);              // NOW safe: the freeing snapshot is no longer in flight
        }
    }
}
```

The generation bump on `FreeNode` (Foundation §1) means any stale `NodeHandle` captured in an in-flight
snapshot fails `IsLive(slotGen)` validation even before reclaim — so the render thread reading a
quarantined-but-not-yet-reclaimed slot sees a *handle that no longer validates*, never live garbage. The
quarantine then guarantees the *bytes* are not overwritten until the snapshot referencing them is gone.
Belt (gen-fail) and suspenders (quarantine) together.

### 5.3 `ThreadGuard` + ledger = deterministic throw on violation

The `seam.race` test (`hardened-v1-plan.md` §4.5) pauses the render thread for 3+ publishes and asserts
**no slot is reclaimed** until `_lastConsumedSeq` advances. A reclaim before that point trips a
`QuarantineLedger` deterministic-throw in the `FGGUARD` build. This is the SAFE-by-construction guard for
the slot-reuse hazard.

---

## 6. The render-private DrawList arena ring (>= 3 deep)

The original synthesis left the 2-deep DrawList arenas swapped/reset by the **UI thread** while the
**render thread** memcpy'd clean spans from the back arena — a torn-DrawList race the single-thread v1
never had (the UI could reset/overwrite the back arena mid-memcpy). Fixed:

> **The render thread owns N >= 3 DrawList arenas. Record reads its OWN previous arena (the back). The UI
> thread NEVER swaps or resets a DrawList arena.** The front/back/in-flight roles rotate render-locally.

```csharp
// render-thread-PRIVATE
public sealed class DrawListArenaRing
{
    private readonly DrawListArena[] _arenas;   // N >= 3, each: byte[] cmds + ulong[] sortkeys, pinned
    private int _front, _back, _inFlight;       // indices; rotated by the render thread only

    public DrawListArena Front => _arenas[_front];   // record target this frame
    public DrawListArena Back  => _arenas[_back];    // clean-span source (previous frame's record)

    public void Rotate()                        // render thread, after present-submit
    {
        ThreadGuard.AssertRender();
        // the arena that was front becomes back; the arena whose GPU work is still in flight is held;
        // the freed third arena becomes the new front. >=3 guarantees a free arena always exists.
        _inFlight = _front;                     // its instance buffers may still be GPU-referenced
        (_front, _back) = (FreeArenaIndex(), _front);
    }
}
```

Why >= 3: at submit time the *front* arena's recorded commands feed instance buffers the GPU is still
reading (in flight until its fence completes); the *back* arena is the clean-span source for the next
record. A third arena is the one the next record writes into. With only 2 you would have to either block
on the GPU fence before recording (re-importing the stall) or overwrite an in-flight arena (corruption).
The §9 memory accounting in `hardened-v1-plan.md` reflects **3× arenas**.

The instance/vertex `UploadRing` (gpu-renderer §12) is double/triple-buffered on the same principle and
reset behind its own GPU fence — it is render-thread-private, so no cross-thread concern beyond the fence.

---

## 7. Realization epochs across the seam (brush/clip degenerate; glyph/path/image managed)

Clean-span reuse is valid IFF every referenced handle `IsLive` **AND** its realization content-epoch is
unchanged **AND** its baked-geometry hash is unchanged (`architecture-spec.md` §5.4). The threading
concern is *where the epoch is read*:

- **Brush/Clip tables are content-hash deduped** — content cannot change under a stable handle — so their
  "epoch" degenerates to `IsLive`. No cross-thread epoch needed. SAFE-by-construction.
- **GlyphRun / Path-tess / Image-atlas are mutated in place** (atlas repack, tessellation refresh, image
  re-decode). Their epoch is **bumped at the single `Mutate()` chokepoint** and the bump is observed
  **render-thread-locally** (§4 R1): the render thread captured the epoch when it recorded the span into
  its own back arena, and re-reads the live epoch (post-eviction) on the same thread. The UI never
  participates in this comparison — eliminating cross-thread epoch staleness.
- `CapturedEpochs` in the `SceneFrame` carries the **UI-side** view of the epoch arrays at publish, used
  only to decide *clean-node column memcpy* (§3.1). The *DrawList* clean-span decision is render-local
  (§4 R1). These are two distinct uses of the epoch and must not be conflated.

The `Mutate()` chokepoint and `CleanSpanWitness` (baked-geometry-hash validator) are owned by Scene/Render
(`architecture-spec.md` §5.4); this subsystem only fixes *which thread reads which epoch when*.

---

## 8. The retire-fence handshake — unifying CPU-slot + GPU-resource lifetime

Two orthogonal lifetime problems meet at split resources (a brush's GPU realization, a glyph atlas page,
a layer RT): the **CPU slot** must survive until no in-flight snapshot references it (UI→render,
quarantine §5), and the **GPU resource** must survive until no in-flight GPU submit references it
(render→GPU, the deferred-delete ring). A split resource must clear **both fences, ordered.**

```csharp
// render-thread-only (lives in FluentGpu.Windows D3D12/ leaf; the ONLY thread that Disposes a ComPtr)
public sealed class RhiHandleTable<TNative>
{
    private readonly DeferredDeleteRing _ring;   // entries keyed by (gpuFenceValue, sceneFrameSeq)

    // Called when the render thread learns (from the snapshot) a handle was freed at publish `p`.
    public void RetireDeferred(Handle h, ulong freedAtSeq)
    {
        ThreadGuard.AssertRender();
        // do NOT push to the GPU delete ring yet. Tag it; it becomes eligible only when BOTH:
        //   (1) _lastConsumedSeq > freedAtSeq        (CPU: no in-flight snapshot references the slot)
        //   (2) gpuFence >= maxInFlightSubmitValue   (GPU: no in-flight command list references the resource)
        _ring.Stage(h, freedAtSeq, requiredGpuFence: _maxSubmittedFenceValue);
    }

    public void DrainRetired(ulong lastConsumedSeq, ulong completedGpuFence)   // §4 R0c
    {
        ThreadGuard.AssertRender();
        while (_ring.TryPeekEligible(lastConsumedSeq, completedGpuFence, out var e))
        {
            _ring.Pop();
            e.Resource.Dispose();        // ComPtr.Release → 0; render-thread-confined refcount, safe
            // slot reclaim (CPU side) is the UI thread's QuarantineLedger.Tick (§5) — ordered after this is observed
        }
    }
}
```

**The ordered handshake, in words:** when the UI frees a split-resource handle at publish `p`, the
retire-request is tagged `seq = p`. The render thread does **not** push it onto the GPU delete ring until
`_lastConsumedSeq > p` (no snapshot still reads it) **and** keys the ring entry on the max in-flight
submit fence `>= p`'s submit (no command list still reads it). Only when *both* the consume index and the
GPU fence have passed does the `ComPtr` get `Dispose`d. This closes the premature-GPU-free-across-the-seam
window the critique found, and it mirrors the proven GPU deferred-delete pattern — which is exactly why
it is the *one* lock-free surface we are willing to keep (it reuses a pattern with a 30-year track record).

DXGI-owned back buffers are special-cased: they release via the swapchain on `ResizeBuffers`, never
through D3D12MA / the delete ring (gpu-renderer §12, architecture-spec §4.7).

---

## 9. Device-lost cross-thread rendezvous

Device-lost (TDR, GPU reset, driver upgrade, `DXGI_ERROR_DEVICE_REMOVED`) is detected on the render
thread but recovered cooperatively, because recovery touches retained CPU state the UI thread owns.

### 9.1 Detection (two sources, render thread + OS wait thread)

1. **Primary: synchronous HRESULT** from `Present()` / `Submit()` on the render thread →
   `Volatile.Write(ref _deviceLostReason, code)`.
2. **Backstop: `RegisterWaitForSingleObject`** on the device-lost fence (`fence → MaxValue` trick,
   gpu-renderer §17, architecture-spec §5.1). The callback runs on an **OS wait thread** and does
   **only** `Volatile.Write(ref _deviceLostReason, code)` + `RequestFrame()`. It **never** touches a
   `ComPtr` and never calls `GetDeviceRemovedReason` (that is the render thread's job). The `GCHandle` for
   the callback context is **Normal** (tied to Hosting lifetime), freed deterministically on teardown — no
   `Weak`/null-target race.

### 9.2 The rendezvous protocol

```
DETECT (render thread or wait thread): Volatile.Write(_deviceLostReason, code); RequestFrame();

UI THREAD phase 1 (pump): reads Volatile.Read(_deviceLostReason) ONCE. If set:
   - STOP publishing new SceneFrames (set a publisher pause flag the render thread observes).
   - Mark the WHOLE tree dirty (every node PaintDirty) — recovery will re-record everything.
   - Signal the render thread to enter RECOVER mode (a volatile recovery-request word).

RENDER THREAD, on observing RECOVER (before TryAcquire):
   1. WaitIdle / abandon in-flight (the device is gone; fences won't complete — use the recovery path,
      not WaitForSingleObject which would hang). Dispose the dead device + all ComPtr (render-thread-confined).
   2. Recreate device (next-best adapter → WARP fallback), recreate per-window swapchains + DComp visuals.
   3. RE-REALIZE GPU resources from retained CPU state: BrushTable/ClipTable re-upload (linear-premul
      recompute), GlyphAtlas re-rasterize from GlyphRunTable, image textures re-decode-or-re-upload from
      ImageRefTable, PSOs recompile from cached DXIL blobs, gradient atlas re-bake.
   4. Clear the recovery word (Volatile.Write).

UI THREAD: on observing recovery-cleared, resume publishing; the whole-tree-dirty frame re-records fully.
```

**Invariant (the reason this is tractable): the RHI stores only realizations; every GPU object is
reconstructible from CPU-side retained data.** SceneStore SoA is untouched by device-lost. The handle
*values* stay valid (the HandleTable slots persist; only the native `ComPtr` behind each is rebuilt), so
no managed-tree state is lost — recovery is a re-realization, not a reload.

The rendezvous uses a `System.Threading.Lock` (`dotnet10` §G) **only** for the off-hot-path
mode-transition handshake (pause/recover/resume), never on a per-frame path.

---

## 10. Present-tree, video hole-punch, and the present-ack (phase 11, render thread)

The DComp present-tree is a **multi-visual** tree owned by the render thread (architecture-spec §4.7,
WaveeMusic fold-in): the UI swapchain visual is z-above a child **video visual** supplied by the PAL
`IVideoPresenter` seam. `DrawVideoCmd` (emitted at the video node's paint slot, before its chrome — painter
order, no pass bucket) erases a **transparent premultiplied-0 hole** into the UI's pixels (re-punched in the back
buffer by the retained-tile composite every presented frame) so the video child
visual shows through (`gpu-renderer.md` §7.3).

- **Placement is frame-sourced (F070 / F183, AS-BUILT 2026-10).** `VideoSurfaceRegistry` is UI-thread-only state: the pump
  writes rects, visibility and handles into it and the render thread NEVER reads it. At every PUBLISH
  (`SceneFramePublisher.PublishScene` / `Publish`, right after the phase-7.2 pump) the host copies every live slot into a POD
  `VideoPresentIntent` block carried by the published slot (`RenderFrame.VideoIntentCount`, read through
  `SceneFramePublisher.VideoIntents(rf)`, stable while the consumer retains the claim, exactly like the command arena). The
  snapshot is STATE, not an event log: each publication carries the full intent of every live slot, so a publication the render
  thread skips is superseded by the next and a `ReleasePending` or a handle bind can never be dropped; the two event-like intents
  are idempotent through a per-slot incarnation (`Gen`) and a handle sequence (`HandleSeq`), so a stale snapshot of a freed
  slot cannot resurrect it and an older source never overwrites a newer handle. `VideoSurfaceRegistry.HasUnpublishedChanges`
  makes an intent that only changes the video (not the scene) defeat the UI's skip-submit, so a publication is always owed.
- `VideoPlacementApplier` (render thread, one per host) is the SOLE consumer. Per turn (`ApplyTurn`) it adopts the presented frame's
  snapshot and applies it to `IVideoPresenter` with the FRAME's scale, in the scope the turn earns: **Full** (the turn presents, or its
  frame is already on the glass: create / bind / geometry / destroy), **ContentOnly** (the record was elided: create and bind only;
  the elided publication's own geometry was applied by the turn that recorded it, and a held move or destroy waits for a turn that
  presents the matching hole), **ReleasesOnly** (the present stood down: releases only, placements stay pending) and **Structural**
  (the early drain, below). The applier owns everything the old drain wrote from the render thread: surface ids, the bound handle, the
  failed-bind backoff, the bound bits.
- **Posed travel.** The render thread re-poses scroll and compositor animations on composite-only turns, which moves the hole with no
  UI pump. `SliceRecorder.PlaceVideoErases` records each hole's UNCLIPPED posed rect and the composite clip that cut it, keyed by the
  registry token the `DrawVideoCmd` carries (`SceneRecordingContext.PosedVideoHoles`). The snapshot carries the hole origin the UI
  painted (`HasHoleOrigin`, only when the tracked node's rect IS the placed rect); the applier moves the video by
  `posed hole origin - published hole origin` and re-clips its viewport by the posed clip (a hole scrolled fully under a header hides
  the video there). So a composite-only turn moves the video exactly as far as the hole, in the same turn.
- **Results come back by mailbox, not by touching UI state.** The applier posts per slot the surface it created, whether it is
  bound AND composed, and release-complete (`VideoSurfaceRegistry.PostResult`, one short lock around a fixed-size array); the UI
  thread folds them into the `Surface` / `Bound` signals and frees the slot in `ImportResults` (top of `PumpPending` and `Acquire`),
  matching on the incarnation. `RecordingFeedback` is published only by turns that record, and the early drain and elided turns have
  none, so these results use the registry's own mailbox instead; the render thread never writes a `Signal` or the pump counters.
  The early structural drain (a handle arriving with no publication behind it) reads a small content mailbox - handle, sequence and
  release flag, never geometry - under the same lock; `VideoSurfaceRegistry.StructuralVersion` is the O(1) gate.
- **A wake that is only the video pump publishes no scene (F098).** `AppHost.RunFrame` runs the coalesced pump itself when the wake
  mask is exactly `VideoPumpPending` (no input, layout clean, nothing wrote a transform; async hosts with a render thread only). A
  pump that wrote no intent ends the turn (`VideoOnlyQuietTurns`: no capture, no post, no record). One that wrote only registry
  intents parks their snapshot in `SceneFramePublisher.TryPostVideoOnly` and wakes the loop with `WakeForVideo`; the loop's
  `preTurn` (`ApplyVideoOnlyPost`) takes it and applies it against the retained frame's posed holes and scale, with no slot take, no
  record and no present. A present that stood down applies releases only, and an owed present (a detached child's refused frame,
  not yet on the glass) is held the same way - the post is adopted content-only and the retry's drain places it when that frame
  lands, so a hole-punched video never leads the frame that carries its hole. The post is state like a publication's snapshot, ordered by the same rules: it is made only when the first
  publication exists and none is outstanding (`HasPendingFrame` false), a full publication carrying a snapshot discards a parked
  post, and each snapshot is stamped (`VideoPresentIntent.Seq`) so the applier adopts geometry only from a snapshot at least as
  new as the one it holds - a retained frame re-read on an elided or motion turn can no longer pull a newer placement back. A
  pump that wrote a signal or dirtied layout, a table with a release pending (a destroy stays coupled to the present), or an
  outstanding publication all take the ordinary frame, which carries the intents as before.
- **Stage B - one composition for the hole and the video, on a geometry-motion turn only.** When the apply that follows a present
  will MOVE an already-placed surface (`VideoPlacementApplier.PrepareGeometry`), the host arms `ISwapchain.HintGeometryMotionPresent`:
  the present first waits (bounded at one 60 Hz refresh, polling the fence, counted as `motionFenceWait` / `motionFenceTimeout`)
  for the frame's own GPU work, then presents, then commits the new placement AT ONCE (`CommitVideoComposition`, per target)
  with no DwmFlush in between (F101), so the flip carrying the new hole and the video's new rect become eligible for the same DWM
  composition instead of landing a queue depth apart. Every other turn keeps F080's one commit at the end of the turn; steady
  playback and idle never enter the mode. A turn whose GPU work outruns the bound presents anyway (one skewed frame).
- **FluentGpu never touches video pixels** (externally decoded — `MediaPlayerElement`/PlayReady). The
  heaviest continuous workload is off our threads by construction. This is why the video present-tree is a
  v1 deliverable that is *single-thread-friendly* (WaveeMusic §"v1-safe").

**Follow-up (NOT built): Stage C, one DComp visual for the card.** The structural end state is a single transaction:
the UI plane as an `IDCompositionDynamicTexture` (`IDCompositionDevice6::PresentCompositionTextures` + ONE `Commit()` that also
carries the video placement, Windows 11 24H2+ / build 26100+, hand-generated vtables for NativeAOT, with Stage B kept as the
fallback; the latency waitable and DXGI frame statistics would have to be re-plumbed), and optionally promoting the floating /
PiP card to its own composition layer under a parent that also parents the video child, so a drag is one `SetOffset` plus one
`Commit` with no UI re-render. Until then the two flushes (the swapchain `Present`, the DComp `Commit`) are not one transaction:
Stage B makes them land together on a motion turn in the common case; residual skew is not removed by this work, and masking it
(an opaque backing under each underlay, F086; bitmap interpolation, F073; a 1 px inset hole under the card's own border) belongs to
those separate items.

After present, the render thread `Volatile.Write`s the **present-ack seq** (the `PublishSeq` of the frame
just presented). The UI thread reads it at phase 1 / phase 12 to know which passive effects (frame N+1)
are now safe to run (`seq <= last-presented`, <= 1 frame latency).

The `IVideoPresenter`, `ISystemColors`, `IBackdropSource`, `IVirtualMemory`, `IImageCodec` PAL seams are
**owned by the PAL/Media docs**; this subsystem only pins *which thread calls them*: `IVideoPresenter`,
`IBackdropSource` (GPU bake), `IImageCodec` upload → **render thread**; `IImageCodec` *decode* → **worker
pool**; `ISystemColors`/`IVirtualMemory` → UI thread (reserve/commit at the SceneStore growth edge).

---

### 10.1 Frame freeze - `AppHost.Freeze` / `Thaw` (EP10, E2)

```csharp
public FreezeToken Freeze();                                                  // UI thread; the window and every pop-out
public void Thaw(FreezeToken t, DissolveSpec d = default, DwmPlan? dwm = null);
public readonly record struct DissolveSpec(float Ms);                         // Cut = 0 ms
public sealed record DwmPlan(Action? AtThawStart = null, Action? AtThawEnd = null);
public sealed class FreezeToken { bool IsCaptured; Task WhenCaptured; FreezeEnd End; }   // End: Thawed | CutByResize | CutByWatchdog
public event Action<FreezeToken, FreezeEnd>? FreezeEnded;                     // + FreezeWatchdogMs (2000), FreezeState, IsFrozen
// seams: ISwapchain.SupportsFrameDissolve / CaptureSnapshot() -> IFrameSnapshot / DissolveNextPresent(snapshot, t) / LastPresentDissolved
```

A theme transaction must not show a hybrid frame. Like the restore hold, the freeze is a property of the PUBLICATION: each frame carries a
`FreezeKind` (`RenderFrame.Freeze`, plus `DissolveT`) that the UI decides and the presenting side obeys per adopted frame.

- **Capture.** `Freeze()` arms the capture; the FIRST frame published afterwards is the outgoing tree (`FreezeKind.Capture`): submitted and
  presented as usual, and the presenting side snapshots the target's back buffer before the flip (`ISwapchain.CaptureSnapshot`:
  premultiplied colour WITH alpha, alpha-0 video holes and transparent Mica regions kept, nothing flattened). The app awaits
  `FreezeToken.WhenCaptured` (every participating window has published its capture) and only then changes anything. **Deviation from
  the sketch:** the sketch captures synchronously; a synchronous capture would need a paint inside `Freeze()` (re-entrant from a handler),
  so the handshake moves the app's first write after the capture frame instead.
- **Hold.** Every later frame is `FreezeKind.Hold` (also `PresentHeld`): recorded and submitted so uploads, the glyph atlas and copies
  land, never flipped (`HoldNextPresent`). `DecideHold` decides a freeze frame by its directive alone: the restore hold's faithful-frame
  extension does not apply, and a freeze hold does not latch the restore state. The owed-present retry carries the directive (the
  handling lives in `PresentFrame`). Capture, Dissolve and Release frames are never skipped by the byte-identical-frame elision.
- **While frozen.** The input ring drops pointer, key, char and scroll events before the dispatcher (window-lifecycle events pass),
  the urgent wheel sink and the scroll pump are gated, in-flight interactions are cancelled at `Freeze()`, windowed popups cannot open,
  and `VideoPlacementApplier.DeferAll` makes every apply path a no-op: video releases (and creations and moves) wait for the thaw frame.
  A video inside a `Flow.Persist` subtree (E7, `reconciler-hooks.md`) is not released by a root swap at all: the new root's slot adopts
  it, or it stays parked with its surface, and the park timer (held with the other timers by the snap scope) cannot release it under a
  held frame. So the thaw frame either keeps it (adopted) or applies nothing for it until the park time has passed after the thaw.
- **Snap scope.** The freeze owns a `SnapScope` (E17a) on every frozen host, so the transaction's changes land at their end values and
  the FrameClock and timers stand still. It ends at `Thaw()` and at a cut.
- **Cuts.** A resize or DPI/zoom change cuts the freeze (`FreezeFrameStart`, right after `EnsureSize`, before the frame flushes) on the
  precedent of `EvaluateRestoreHold(resized)`: the snap scope ends first, the cut frame is the `Release` frame, and the tier crossing the
  resize owes commits on the next non-resized frame and animates (technical-plan §3.3 rule 8; `TierCrossingTests`). A 2 s watchdog
  (`FreezeWatchdogMs`, on the host timer clock, with a wait clamp so an idle loop still wakes) cuts the same way. A thaw of a cut token is a no-op.
- **Thaw.** `Thaw` puts the host in `Dissolving`: each frame is `FreezeKind.Dissolve` with `t = elapsed / Ms` and the presenting side arms
  `DissolveNextPresent(snapshot, t)`: `out = (1-t)·S + t·N` on premultiplied colour AND alpha (`FrameDissolve.Blend`; not src-over, so an
  alpha-0 hole in both frames stays a hole), a FULL present over a transparent clear so DWM composes it over the live backdrop. The
  last frame is `Release`: a normal present, the snapshot disposed (the freeze's one extra texture). `DwmPlan.AtThawStart` runs before
  the first dissolve frame is published, `AtThawEnd` before the last (both run on a cut that follows a thaw). EP9's present hook will move
  the invocation onto the present index; the ordering contract is the same. Pop-outs thaw in the same call, each on its own swapchain.
- **Backends.** A swapchain that cannot snapshot or dissolve (`SupportsFrameDissolve` false) still freezes; its thaw is a CUT. The
  headless swapchain implements the seam (a summary of the frame in the back buffer stands in for pixels; `RecordPresents` logs each
  present as Normal, Held or Dissolve). NuGet: a binary-breaking change for compiled consumers, so it joins the 0.2.0 minor bump:
  `RenderFrame` (a public struct) gained `Freeze` and `DissolveT`, `SceneFramePublisher.Publish`/`PublishScene` gained optional
  parameters (baked into call sites), `DrawGlyphRunCmd`/`DrawGlyphRunGradientCmd` grew by one field when E19 landed, and
  `ISwapchain` gained four default-implemented members (source-compatible for implementers, but a backend must opt in to dissolve).
- **D3D12** (`D3D12Device.FrameDissolve.cs`; every D3D12 swapchain reports `SupportsFrameDissolve` true). `CaptureSnapshot` copies the
  back buffer the capture frame's submit drew (after the submit, before the flip: the frame about to be presented, never the front
  buffer) into a retained BGRA texture with its alpha and its own one-descriptor SRV heap, on a small command list of the device's own
  (two allocators, fenced), so no frame bank or recording state is touched. A dissolve present lerps the back buffer IN PLACE right
  before the flip: the back buffer holds N (composited over the frame's transparent clear), one full-target quad of the composite
  `Dissolve` pipeline loads S and writes `(1-t)·S`, and the blend `ONE / BLEND_FACTOR(t)` adds `t·N` - the formula exactly, on all four
  channels, with no copy of N. That present is WHOLE (no `Present1` rects), the present after it is whole (`PpNeedFullPresent`: its
  dirty rects would describe N against the previous N, not the lerp DWM shows), and the lerped back buffer forgets its partial-present
  age (`_ppBufTurn = 0`), so the next frame into it is composited whole and no `FLIP_SEQUENTIAL` buffer keeps a stale lerped pixel.
  The lerp runs before the geometry-motion fence wait, so a video-moving thaw frame waits for it too. The armed dissolve is one-shot: a
  held or stood-down present consumes it without drawing; a refused non-blocking present that is re-presented without a new submit
  does not lerp the lerped buffer twice. A snapshot of another size (a resize the cut has not reached yet), a disposed one, or one a
  device loss released presents the frame as it is; a failed capture returns null and the thaw is a cut. `Dispose` releases the
  texture once its last GPU use retired (drained by the next present). Gates: `FluentGpu.Windows.Tests` `FrameDissolveTests` on the
  WARP adapter (CaptureBgra readback: every channel within one 8-bit step of the formula at t = 0, ¼, ½, ¾, 1; alpha-0 holes stay
  holes; the snapshot equals the presented S and is unchanged after the dissolve; the dissolve and the following present are whole;
  a held present neither draws nor flips; no double lerp; a mis-sized or disposed snapshot presents as is; the texture is released).
  **Deviation from the sketch:** the sketch re-composites the pre-freeze publication into the snapshot and adds a `Dissolve` composite
  item; the backend copies the back buffer the capture submit drew instead (the same pixels, with no second composite), and the
  dissolve is a present-time pass over the finished back buffer, so it serves the direct route (pop-outs) and the composite route alike.

### 10.2 Settle - `AppHost.Settle` (EP11, E17c)

```csharp
public Task<SettleResult> Settle(SettleSpec? spec = null);                    // UI thread; inside a snap scope; one at a time
public sealed record SettleSpec(int MaxPasses = 6, int MaxMs = 250)            // + ImageSoftWaitMs (150), FontsReady (Func<bool>?), FontWaitMs (1000)
public sealed record SettleResult(int Passes, bool TimedOut, IReadOnlyList<string> UnsettledKeys);   // + WorkPasses, ElapsedMs, FontWaitMs, ImagesUndecoded, Cut
public event Action<SettleResult>? Settled;  public bool IsSettling { get; }
```

A theme transaction (E5) applies its change under the freeze and then settles, so the frame the thaw dissolves to is final, not
the first frame of a cascade of measured corrections. The settle adds no frame path of its own: every pass is an ordinary
(held) frame, and the settle only judges it.

- **A pass** is one `Paint`: flush the scheduled renders and effects, lay out, run the layout effects (where the measured hooks
  write), run the passive effects. `SettlePassStart` (right after the freeze's frame start) takes the measured-change baseline;
  `SettleAfterPass` (right after phase 12) judges it.
- **Quiet** = no measured value changed during the pass (`MeasureMemory`'s change serial, bumped by every measured hook and keyed
  capture), no scheduled render or effect (`ReactiveRuntime.HasPending`), layout clean, no pending tier crossing, no virtual list
  still warming, and the same for every detached pop-out in the snap. The snap scope (E17a/b) makes tickers and intervals unable
  to keep it busy. UI posts are not awaited (a page without its data settles on its skeleton, as a fresh navigation would).
- **Then it waits without frames** for `FontsReady` and for the PINNED images that have no texture yet
  (`ImageCache.CountPinnedUndecoded`: decoding, or a canceled leftover awaiting its retry), the images up to `ImageSoftWaitMs`
  from the settle's start; past it they keep their final-size placeholder and reveal after the thaw, as production does. An
  image landing wakes the next pass; a font poll (16 ms) and the deadlines are folded into the idle wait (`ClampWaitToSettle`)
  and the wake mask (`SettleNeedsFrame`, `FrameNeeded`). A headless host paints every turn while it settles: its clock only
  moves on painted frames, so its deadlines would otherwise never pass.
- **Caps**: `MaxPasses` passes that still changed something (waiting passes do not count), `MaxMs` from the moment the fonts are
  ready, `FontWaitMs` for the fonts. A cap completes the task normally with `TimedOut`, the keys journaled in the last pass
  (keyed hooks by key, unkeyed ones by call site) and the pending kinds (`render-pending`, `layout-dirty`, `tier-pending`,
  `virtuals-warming`, `pop-out`, `fonts`), plus one `image:<source>` per undecoded pinned image. Logs: one always-on
  `[settle] passes= work= ms= fontsMs= images= timedOut= cut=` line per settle and `[settle-timeout] ... unsettled=` on a
  timeout (`Diag.Line`; a settle is a per-transaction event, never per frame).
- **Cut**: the snap scope closing under the settle (a resize or the watchdog cuts the freeze) or the host's disposal ends it as
  `Cut`. The settle never thaws: the transaction does.
- **Keyed measurement** (`MeasureMemory`, owned by `reconciler-hooks.md` §0bis): `UseMeasuredWidth(key)` / `UseMeasuredBounds(key)`
  and the keyed `Responsive.Of(key, ...)` start a remounted region at its remembered size, so the first pass is already final;
  an unkeyed measured region costs one more pass.
- Gates: Engine.Tests `SettleTests` (keyed remount, unkeyed remount, scope separation, LRU bound, the snap requirement, first-pass
  settle under a freeze, the pass cap with the `[settle-timeout]` line, pinned image hold and soft wait, the fonts gate and its
  timeout, tickers and intervals, the resize cut, disposal); VerticalSlice `settle` (keyed vs unkeyed `Responsive.Of`, the
  freeze-apply-settle-thaw transaction keyed and unkeyed with no present while settling, a waiting pass allocates nothing).

### 10.3 Theme transaction - `AppHost.RunThemeTransaction` (EP14, E5)

```csharp
public Task<ThemeTransactionResult> RunThemeTransaction(ThemeTransactionRequest r);     // main window, UI thread
public sealed record ThemeTransactionRequest(ThemeDefinition Next, ThemeKind Kind, Action Apply)
{ PrewarmSet Prewarm; Action? Rollback; Action? CloseTransients; DissolveSpec Dissolve = 250 ms; SettleSpec? Settle;
  Action? OnCommitted; Action<Exception>? OnFailed; string? Label; }
public sealed record PrewarmSet { FontSet? Fonts; IReadOnlyList<ImagePrewarm>? Images; int MaxMs = 1500; }
public sealed record ThemeTransactionResult(ThemeTransactionOutcome Outcome) { SettleResult? Settle; double PrewarmMs, LatencyMs; Exception? Error; }
public enum ThemeTransactionOutcome { Committed, Cut, RolledBack, Superseded, Immediate, Canceled }
public IReadSignal<bool> ThemeTransactionBusy { get; }  public bool IsThemeTransactionRunning { get; }
// InputHooks (main window only): RunThemeTransaction, ThemeTransactionBusy, IsThemeTransactionRunning
```

A theme switch, or a change to a definition's NON-colour tables, reaches the screen as one settled frame under a frozen snapshot
(light/dark and colour-only changes never come here: they keep the live cross-fade). The transaction is a state machine stepped
by the host's own frames (`TxFrameStart` right after the freeze's frame start, `TxAfterPass` right after the settle judged its
pass; `TxNeedsFrame` / `ClampWaitToTransaction` keep the loop awake), so no `await` and no continuation runs off the UI thread.

1. **Prewarm**, UI live: `Fonts.Preload(Prewarm.Fonts)` on a worker (the freeze waits for it up to `MaxMs`; with no face source,
   as headless, nothing is waited for), the images start decoding at prefetch priority (never waited for here).
   `ThemeTransactionBusy` turns true after 100 ms (the originating control's busy ring) and false at the freeze.
2. **Close transients**: `CloseTransients` (the app knows which popup hosts the originating control and keeps it). Gestures are
   not cancelled.
3. **Freeze** this window and every detached pop-out (§10.1; nothing of the page is captured, owner Q26).
4. **Apply flush**, in the first frame after the capture, under the freeze's snap scope: `Tok.Use(Next, Kind)`, the material's
   ground (`ApplyMaterialGround`, no DWM write), then `Apply()` (the app's root swap or in-place change). That frame's flush
   re-renders every component for the new definition and is the first settle pass. While the transaction owns the frame the live
   path's `OnApplyThemeMaterial` stays silent (`_txOwnsDwm`).
5. **Settle** (§10.2) with `Settle ?? SettleSpec.Default` and the fonts gate on `Next.Fonts`.
6. **Thaw** with `Dissolve` and the DWM plan of E2's table, derived from the material pair (`Next.Materials.For(Kind)`, null keeps
   the current one) and the dark flag: equal → no write; translucent → `None` at thaw END; otherwise at thaw START. The write is
   queued to the presenting thread (`QueueBeforePresent`), so it lands immediately before the first (or last) dissolve present.
   Pop-outs thaw in the same call.
7. **Committed**: `OnCommitted` at thaw start; one `[theme-tx] <label> outcome= prewarmMs= latencyMs= settlePasses= settleTimedOut=`
   line per transaction (`latencyMs` = request → thaw start, wall clock).

- **Rollback.** From the apply flush to the thaw the reconciler's `RenderFaultSink` is armed: a component whose render throws is
  contained (it renders an empty box, so the reconcile that mounted it completes and the tree stays consistent) and recorded;
  `TxAfterPass` ends the settle as cut and the next frame restores the previous definition, kind and material ground and calls
  `Rollback` (the app re-activates its previous state and swaps the root back), flushes that under the same freeze and thaws with a
  CUT. A throw out of `Apply` itself, or out of `Paint` (an effect), takes the same path (`TxAbsorbFault`); a restored tree that
  keeps throwing (more than 4 frames) ends the transaction and propagates. Outcome `RolledBack`, `OnFailed(ex)`; only the
  snapshot was ever shown. Outside a transaction a throwing render propagates exactly as before.
- **Cuts.** A resize, DPI change or the watchdog cuts the freeze as always (§10.1): cut before the capture, the change applies
  unfrozen; cut under the settle, the change is already applied. Either way the DWM write is made at once and the outcome is `Cut`.
- **Coalescing.** A request while one runs waits; only the latest waiting request is kept (the replaced one completes
  `Superseded`); it starts at the next frame after the running one finished (and after its dissolve: a freeze never nests).
- **Immediate.** A window that shows nothing (hidden, minimized, parked, revealing) or a disposed host applies at once with no
  freeze (`Immediate`). Disposal completes a running transaction (`Cut` when applied, else `Canceled`) and a waiting one (`Canceled`).
- **Deviations from the sketch (technical-plan E5):** no `NextRoot` (the host's root component is fixed; the app's `Apply` swaps a
  component of another type under it, which remounts everything below); no `DetachedHosts` (the host freezes, settles and thaws
  its own pop-outs); no `DwmPlan` member (derived from the definition's `MaterialPolicy` as above); `Rollback`, `CloseTransients`,
  `Settle`, `Label` added; the result is a `ThemeTransactionResult`.
- **D3D12.** The D3D12 backend dissolves (§10.1), so on Windows the thaw is the 250 ms dissolve over the live DWM backdrop, as on
  the headless backend.
- Gates: Engine.Tests `ThemeTransactionTests` (the glass S / held / `(1-t)·S + t·N` / N with no motion at thaw start, a throwing
  template and a throwing apply roll back, resize and watchdog cuts, coalescing, the immediate path, the hooks seam, the four DWM
  rows, a pop-out frozen and thawed in the same call, all driven through `RunFrame`); VerticalSlice `theme-transaction`
  (100 transactions alternating geometry and root type with a ticker running: 0 `settle-timeout`, glass per transaction, no motion
  at thaw start, rollback showing only S).



Two regimes, both off the lock-free hot path:

- **Normal — DropOldest coalesce.** The wakeup `Channel<seq>` is cap-1 DropOldest: if the render thread is
  behind, intermediate publish wakeups coalesce; the render thread always acquires the **latest** published
  slot (`_publishedIdx` is last-writer-wins), so it never renders a stale frame when a newer one exists.
  Frame-drop backpressure for free; newest frame wins. The triple buffer + quarantine make dropping safe
  (the dropped frame's slots are quarantined, not reused, until consumed).
- **Degenerate — bounded-T block then drop-frame.** If the render thread is *sustainedly* stalled (a real
  GPU present-wait after the latency-waitable saturates), the UI thread, when it cannot pick a free slot
  (all 3 occupied because none consumed), blocks for **at most T = one vsync** on a
  `System.Threading.Lock` + condition (off-hot-path), then **drops this frame's publish** and proceeds to
  phase 12. This is the irreducible coupling: you cannot render-ahead infinitely. Bounded, named, and the
  same ultimate limit WinUI's compositor has.

The `seam.race` soak **sweeps channel-capacity and reader-stall as fuzz parameters** — it must validate
the *relationship* (consume-gated reclaim holds under arbitrary stall), not hard-code quarantine=2
(`hardened-v1-plan.md` §4.5).

### 11.1 The display-phase gate — production backpressure (LANDED)

DropOldest above makes over-production *safe*. It does not make it *free*, and the cost is not the wasted
work — it is **temporal aliasing**, which is a correctness problem for motion.

Moving `Present()` to the render thread removed the UI thread's only vsync reference: in the sync path the
present block itself paced the loop. What replaced it was a wall-clock cap (`AsyncDisplayPaceMs`), and a
cap can bound how OFTEN the loop produces but never WHEN. Measured on a 120 Hz panel (`ops/diag` bundle
20260725-080953, 29,867 latency rows, operator-scored): the loop woke on input, on the DirectManipulation
pump deadline, and on the 7 ms cap, producing ~1.3 frames per present with a sample-time floor of 0.4 ms.
Presents were metronomic (p50 8.33 ms, ~zero OS-attested missed slots, zero missed deadlines) — but which
publish happened to be newest at each vblank varied, so the POSITIONS shown were sampled 6–15 ms apart.
Even cadence, uneven motion: the operator scored STEADY 1–3 while GLUED scored 3–4.

The gate is therefore an invariant on production, not a throttle:

> **Never produce more than one frame per compositor tick.**

`AppHost.ProductionGateBlocks()` compares the current `_frameTickSeq` against `_lastProducedTickSeq` and
declines the frame (an early-out, `Rendered: false`, counted as `ProductionDeclines`) when this tick already
produced one — each decline is a frame `DropOldest` would have discarded anyway. It is open when async is off
(the sync path present-throttles), when the platform has no display clock (the software pace wait is the
pacer), and on the first frame after an idle/cadence-paced wait (ticks were not counted, so that frame must
not wait a vblank). Production therefore inherits the display's phase from the tick, not from the present ack.
*(HISTORY: this was once keyed on `PublishSeq` vs `RenderThread.PresentAck` — "never produce while a published
frame is unpresented". Keying on the tick is the same ceiling in steady state and does not couple production
to present latency, which matters now that the render loop reserves its present slot before acquiring.)*

**The waitable is `SetMaximumFrameLatency(1)` by default and the render loop takes its slot BEFORE it
chooses a frame (AS-BUILT 2026-09; supersedes the depth-2 experiment below).** `RenderThread.PresentTurn`
calls `IGpuDevice.TryTakePresentSlot(timeoutMs)` ahead of `SceneFramePublisher.TryAcquire`, so the frame that
reaches the glass is the freshest one that existed when the slot opened. The waitable is a **semaphore**, so
one successful take is a credit exactly one `Present` spends: the backend tracks it
(`D3D12Swapchain.LatencyCreditHeld`; a take while it is held returns true at once) and skips its own
submit-time wait while it is held. `false` means the slot did not open within `timeoutMs` and no credit was
taken — nothing to undo; `−1` is the backend's liveness-bounded wait (a lost device must not wedge the loop).
Every present holds a credit — a fresh publication AND a motion re-present of the retained scene (a tick-only
turn takes the credit exactly like a publish turn). Only a turn that presents nothing takes none: a bare
wake (no pending publication, no motion — gated on `SceneFramePublisher.HasPendingFrame`) and a paced turn
whose tick was already presented for (`skippedTicks`) return before the take. This is the order Windows
Terminal's `AtlasEngine` and makepad both use. The depth is adaptive, 1..2: `PresentQueueDepthPolicy` moves
it to 2 once the GPU-execution EMA reaches 0.8 of the refresh for 8 fresh samples and back to 1 below 0.6,
and the present-time prediction follows the depth in force ([`scroll.md`](./scroll.md) §8).

**The render loop's park is interruptible, and flyouts and pop-out resizes no longer park it (F207, AS-BUILT
2026-10).** The UI parks the loop with `RenderThread.Quiesce` only where a COM object the render thread may touch is
released or rebuilt (a primary window resize, a detached child's create / dispose, one-shot GPU work). The loop honours
the request only at the top of a turn, and a turn can sit in a present-slot wait for up to the 1 s liveness bound — so
the UI used to wait that out (measured 274 ms and 602 ms UI freezes). `RenderThread` now owns a manual-reset
`_parkRequested` event: `Quiesce` signals it beside `_wake.Set()` and the parked loop resets it once it is resumed (not
at the gate: `Quiesce` raises the flag before the event, so a reset at the gate could leave the event signaled with no park
pending and every later slot wait would end at once). Its handle goes to the device through `IGpuDevice.SetSubmitAbortHandle(nint)` (before the loop starts; cleared
again after the join), and every slot wait — `TryTakePresentSlot` in both forms, the grace wait and the submit's own
`WaitForLatency` — waits on `{latency waitable, grace timer, abort}` with the **waitable at index 0**: a slot that is open
still wins a tie, and an abort alone takes NOTHING (the take returns false, the credit stays un-held, a submit's wait
skips its credit). `PresentTurn` treats a false take while a park is requested as "park now": it presents nothing and does
not run the liveness retake. The pending publication presents on the first turn after `Resume`. Evidence:
`FrameStats.QuiesceWaitMsMax` and a rate-limited `[render.quiesce] ms=` line (waits over 4 ms).

The popup mailbox (`AppHost.PopupRenderOp`) carries `Create` and `Dispose` as well as the resize / chrome / fade ops, all
naming the popup SLOT: opening a flyout creates the PAL window on the UI thread, runs `IGpuDevice.PrepareSwapchainCreate`
there (the D3D12 backend brings up its Windows.UI.Composition compositor for an acrylic popup, which binds to the creating
thread's DispatcherQueue, and only the UI thread pumps one) and posts `Create`, the render thread
builds the swapchain (it is the ComPtr owner, so the INCIDENT 2026-09 create-under-recording race cannot occur) and
`RecordPopups` resolves `slot.Swapchain` when it records (null ⇒ not created yet / already released ⇒ skipped; the window
stays hidden until `HasPresentedContent`). Closing hides the window, posts `Dispose`, and the render thread releases the
swapchain and posts the HWND back for the UI thread to destroy (the window outlives its composition swapchain). A detached
child's OWN swapchain resize rides its mailbox too (`ResizeOwn`, applied on the shared render thread; the UI invalidates
the target epoch first, so a stale-size frame is never presented against the resized swapchain), and a child attaches to
the parent's render sources through a copy-on-write array without parking. Child creation (one park, for the swapchain), the
child's close and the primary resize keep the park (now bounded by the interruptible wait); a pop-out's close takes ONE park
for unregistering the child AND disposing it (F117/F110; the component-tree unmount and the window destruction stay outside
it). Async device-lost recovery applies the queued popup ops right after `RecoverDevice`; teardown purges them and releases the
slots directly.

**A pop-out is created hidden and shown after its first present; closing it waits only on its own fences (F115 / F117 / F110,
AS-BUILT 2026-10).** The pop-out window is composited (no redirection bitmap), so a window shown before its swapchain has a
presented frame is an empty or see-through topmost rectangle. `OpenDetachedWindow` therefore leaves the HWND hidden (placement
and chrome measurement work on a hidden window), builds the host, and arms `BeginDetachedReveal`; `TickDetachedHosts` runs the
child's frame and then `TryRevealDetached`, which calls `Show` (and the topmost choice) exactly once when
`ISwapchain.HasPresentedContent` is true, or after `DetachedRevealGate.TimeoutMs` (750 ms) as the fallback. While the reveal is
pending the host is exempt from the hidden-window park, the cloak park and the production gate (a parked host never paints the
frame the reveal waits for), and its wait is clamped to `DetachedRevealGate.PollMs` because the present is acknowledged on the
render thread, which does not wake the UI loop. The D3D12 present already exempts a composited target's first (reveal) frame from
the covered-window stand-down. `DisposeSwapchain` waits for `TargetFenceHorizon(target.Frame)` (the target's own fence ledger,
the rule `Resize` follows), not a device-wide `WaitForGpu`, so a pop-out or flyout close no longer drains the main window's
queued frames. Open cost is split in the always-on `[detached] reveal windowMs= ctorMs= firstFrameMs= firstPresentMs= timedOut=`
line (also `IDetachedVideoWindow.OpenTiming` / `OnRevealed`); `WindowDesc.SkipDropAndTouchpad` skips the OLE drop target and the
DirectManipulation viewport for the video pop-out. Warm reuse of a hidden host (SW_HIDE and park on close) is not done: it would
need an explicit un-park path and the reveal gate already removes the visible cost.

**A clock-paced turn catches up instead of queueing behind a late frame (`SlotCatchUp`, AS-BUILT
2026-09-29).** A paced turn (motion live and a display clock ticking) takes the credit with a grace of
`SlotCatchUp.GraceFraction` = 0.15 of a refresh (2 ms at 120 Hz). A slot still busy after the grace means
the previous present missed its vblank: the latency semaphore re-signals only after the NEXT vblank
(+0.2–0.7 ms, measured 2026-09-29), so waiting would present this tick's frame one vblank late, and every
later turn would inherit that phase (runs of 55–86 consecutive turns measured with frames costing 1–3 ms).
While the frames fit `SlotCatchUp.FitFraction` = 0.70 of the refresh (a cost EMA of render work + retired
GPU ms — never the wake lag or slot wait, which in a late run ARE the lateness) the turn presents NOTHING — the queued frame owns this vblank; the tick is not marked presented, so
`MotionTickRun` charges it at the next present — and the next tick presents on time. Never queue behind a
late frame: Chromium viz's "swap throttled" (no draw while a swap is pending) and Gecko's "too many pending
frames" (skip the composite, retry next vsync) are the same rule. Over-budget frames keep the unbounded wait
and the depth policy owns them (its 0.8 engage sits above the 0.70 fit), so the half-rate cliff stays
closed; a catch-up followed by a busy slot within `HoldTicks` = 2 backs off for `BackoffTicks` = 120.
Unpaced turns (no motion, or no clock) keep the unbounded wait. A wake that re-runs the turn on the skipped
tick (a UI publication landing mid-tick) skips again without a slot take or a policy call
(`RenderThread._catchUpTickSeq`). The grace is bounded by a HIGH-RESOLUTION waitable timer waited beside the
latency waitable (the waitable is index 0, so a tie goes to the slot; a timer win takes no credit): a plain
2 ms timeout rounds to the process timer resolution (15.6 ms by default) and would swallow the ~8.5 ms retire.
It is not a throttle: still one present per
tick — it refuses to queue a frame that could only land late. Evidence: `RenderThread.CatchUpSkips`,
`[render.pace] catchUp= costEma= backoff=` ([`scroll.md`](./scroll.md) §8, §10.6).

**Pacing is per target; a pop-out's motion is not the parent's present (F094 / F097).** The loop's
`needsTick` is any render motion (the parent's or a detached child's) and keeps the display clock armed; the
parent's own present decisions follow `ownMotion` (`AppHost.HasOwnRenderMotion`) alone. A turn whose only motion is a
child's presents nothing for the parent: it takes no primary credit, counts no motion present, does not mark the parent's
tick spent and does not extend the parent's motion run (a parent publication landing in the same tick then presents at
once instead of waiting a vblank), while `extraDrain` still drains every child on its own swapchain. A parent publication
with no parent motion is unpaced, like an idle publish. A child probes ITS OWN slot without waiting (a busy slot defers,
which is its catch-up), follows ITS OWN depth policy (`IGpuDevice.SetPresentQueueDepth(ISwapchain, int)`: the child's GPU
sample, the child's policy, the child's swapchain; never the primary's), and feeds its attested ledger from its own
DXGI frame statistics (the DWM-global sample stays the primary's). Evidence: a `[detached] attach target= route= swapchain=`
line once per child, the `child=[t<id>(presents deferred slotWaitAvg slotWaitMax lagMax workMax)]` tail of `[render.pace]`
(`ChildPresentPace`), child rows in a separate `PresentLedger` ring (`RecordChild`), and `[render.depth] target=<id>`.

**Where a slow present turn blocked (F244).** `work=` in `[render.pace] worst(...)` is the whole of
`SubmitPresentOnRenderThread`; a 100-320 ms worst with `run=` ~5 ms and `gpuMs=` 3-9 says the thread was off-CPU somewhere in
it. The worst present's work is now split with plain QPC stamps (no allocation, no extra syscall): `stage` (popup mailbox +
image staging), `rec` (adopt/tick + scene record or compose), `sub` (CPU side of the device submit), `fence` (back-buffer /
ring-slot frame-fence wait inside the submit), `lat` (a latency-waitable wait paid inside the submit when the credit was not
already held), `pres` (`IDXGISwapChain::Present`), `video` (the hole-punch drain that rides the turn), `other` (what the phases
do not cover: a preempted thread, the feedback publish), and `blocker=` names the largest of them, the present-slot take
(`slot=`, the wait that precedes the turn) included. The device reports `lat` and `fence` per target
(`ISwapchain.GetLastSubmitWaits`); the host stamps the rest (`AppHost.BuildPresentSplit`, `PresentSplit`) and the render
thread samples the split only when a present sets a new worst. The Wavee `mem.sample` line carries `pageFaults` /
`pageFaultsDelta` / `pageFaultsPerSec` (the process counter, soft + hard) so an off-CPU block under high machine memory load
can be told from DWM / the present queue. A diagnostic only: nothing here is a pacing input.

**What `work=` does not contain: the children's drain (F215, order AS-BUILT 2026-10-05).** `_extraDrain` (every detached child's
present on its own swapchain) runs BEFORE the primary's present decision, so no worst present's `work=` includes it — but the
worst present's `lag=` (tick → done) DOES: a pop-out that submits, spins its Stage-B motion fence (up to `MotionFenceCapMs`, 16 ms)
or waits its back-buffer fence sits between the parent's wake and the parent's slot take, and pushes the parent's present later
in the same tick. The `[render.pace]` line therefore ends with `childDrain(avg= max= n=)`: the wall time of that call per turn in
the 1 s window, stamped with two QPC reads and no allocation. A parent `lag=` far above `wake= + slot= + work=` with a large
`childDrain` max IS the pop-out, and the `child=` tail says which child; a small `childDrain` clears it. The pop-out's open is timed the same way: `[detached] reveal ... renderPresentMs=` (the render thread's own stamp
of the child's first successful present, against `firstPresentMs`, when the UI noticed it) and `[detached] first.video.bind ms=` (the
first surface handle the child's presenter accepted, `VideoPlacementApplier.FirstBindQpc`: the picture, not just the frame).

**A pop-out produces once per parent tick (F106).** A detached child has no compositor clock of its own, so its UI-side
`ProductionGateBlocks` samples the PARENT render thread's clock (`RenderThread.TryGetDisplayTick`, `AppHost.PacingClock`):
declines a second production inside the same tick exactly as the primary does, so input over either window, a media
post or a ticker no longer makes several child publications (each a bare wake of the shared render thread) per vblank. The
child's frame clock and its render-side present time (`RenderTurnTickQpc`) are anchored to that current tick, not to the
parent thread's last PACED turn (stale while only the pop-out animates). A tick older than ~two refreshes of a 30 Hz panel
reads as "no clock" and leaves the child unpaced, so a parked clock can never starve it. The loop's combined wait ORs
`WakeOnDisplayClock` across hosts whichever finite timeout wins (`AppHost.CombineWait`), so the main window's shorter cadence
wait never disarms the shared compositor clock under a pop-out that wants the vblank. The gate sits after the pump and
the wake reasons persist across a declined turn, so the child's video drain waits at most one tick, never starves.

**Non-blocking secondary present (F085, `--fg present-nowait`, default off).** A HYPOTHESIS arm: the child's slot is already
probed without waiting, so a Present that blocks the shared thread needs a full queue behind a held credit. With the switch a
child's Present carries `DXGI_PRESENT_DO_NOT_WAIT` (`ISwapchain.PresentNoWait`); `DXGI_ERROR_WAS_STILL_DRAWING` queues
nothing, spends no credit (`LatencyCreditHeld` stays set, so the next submit does not wait twice) and leaves the frame owed
(`AppHost._presentOwed`): `DrainChildRenderSources` re-presents it on a later turn, or a fresh publication supersedes it.
The video placement apply (`VideoPlacementApplier.ApplyTurn`: DComp Place/Destroy/bind) is NOT run for a refused present: it rides
the turn whose UI frame actually lands (the retry, or the superseding publication), so a video never moves or disappears ahead
of the swapchain frame that carries its hole; the pending intents stay dirty in the applier's shadow meanwhile. A disposed target
never reports a refusal (`LastPresentRefused` is reset before the `Disposed` early-out), so it cannot keep a frame owed.
Refusals are counted in the child's pace token (`skipped=`). The default is decided by PresentMon on both HWNDs
(`MsBetweenDisplayChange`) with the pop-out playing, not by the flag's existence.

**Video structural drain before the slot wait; one composition commit per turn (F208 / F080, AS-BUILT 2026-10).** A pop-out's
surface used to be created and bound only inside its host's `SubmitPresentOnRenderThread`, i.e. after the parent's own present
decision and its slot wait (a measured 0.7-1.5 s on a fresh frame). `RenderThread` now takes a `preTurn` hook, run after the resize
/ device-lost gates and BEFORE `PresentTurn` (so also on a bare wake): `AppHost.DrainVideoStructuralPreTurn` drains the popup
render actions, then `VideoPlacementApplier.ApplyStructural` (off the registry's content mailbox) for this host and every non-failed child,
then one commit. ONLY create and bind (plus the initial placement of a surface created in that pass, when a publication already delivered
its geometry) move early; `Place` moves of an existing surface and
`Release` destroys stay coupled to the UI frame's present (the two-clock tear lock: a visual created early sits z-below the UI
swapchain, so it shows only through a hole the UI punches after the slot's `Bound` edge). A handle arriving (`Bind` / `Rebind`)
calls `VideoSurfaceRegistry.StructuralWake`, wired to `RenderThread.WakeForVideo` (any thread, the child's to its PARENT's loop),
so the drain runs with no UI publication. The hint `VideoPlacementApplier.HasStructuralWork` makes a clean call O(1); a presenter that cannot attach yet
(`IVideoPresenter.CanAttachSurfaces`, false until its first Present binds the DComp graph) is left to the first coupled drain.
The coupled applies (`DrainVideoForPresentTurn`) now only APPLY (`IVideoPresenter.ApplyPending`); the device commit
(`IGpuDevice.CommitVideoComposition`, then `VideoPlacementApplier.PublishCommitted` per host: readiness is published only after
the commit) is made in two places, each right after the present whose hole it belongs with: a detached child that presented with
placement work applied commits inside `DrainChildRenderSources`, right after ITS flip (`VideoPlacementApplier.HasUncommittedApply`;
a MOVE of an on-screen surface committed even earlier, Stage B), and the parent's work lands in the loop's post-turn
(`CommitVideoTurnAfterPresent`), after the parent's present decision. The children drain BEFORE that decision (F241, see below),
and the parent's slot wait between the two can cross a vblank, which is why the child does not wait for the post-turn commit. A present that stood down (`LastPresentStoodDown`)
applies releases only (`VideoApplyScope.ReleasesOnly`): its placements stay pending for the next real present. An UNPACED turn's slot take
is the liveness form bounded at `max(2 x refresh, 34 ms)` (`RenderThread.UnpacedSlotBoundMs`, passed as a negative timeout;
-1 stays the backend's 1 s) and proceeds with the credit held, so a minimized / cloaked primary whose presents never retire costs
two refreshes instead of a second; every such timeout is counted (`IGpuDevice.SlotLivenessTimeouts`, `slotTimeouts=` in
`[render.pace]`) and one rate-limited `[d3d12.present] slot liveness timeout` line names the primary's HWND state, queue depth and
present counters. Measure with PresentMon on both HWNDs (the bounded take may move the block into `Present`, a hypothesis).


**No window is throttled for losing focus; a covered one parks; a pop-out is served first (F241 / F239, AS-BUILT 2026-10-05).**
The audit proposed a background-window throttle (`InactiveFrameIntervalMs` on every autonomous wake, `HostWaitKind.InactiveThrottle`,
`RenderLoopThrottleMs` / `SleepOutMotionThrottle` on the render loop, `RenderCompositorAnimations.LoopFloorMs` on loop rows) and a
static weak-tier cadence cap (`TierCadenceCap`, `HostWaitKind.TierPaced`). None of it is built: the owner's motion policy
(2026-10-03) forbids slowing VISIBLE motion for focus, for the GPU tier or for what plays beside it. What is built instead:

- **The children drain first.** `RenderThread.Loop` runs `extraDrain` (`DrainChildRenderSources`: each detached child's
  non-blocking slot probe, record, submit and present on its own swapchain, plus the child's deferred-placement commit) BEFORE
  `PresentTurn`, so a pop-out's present never queues behind the primary's slot take — the one blocking step of a turn (up to a
  vblank while paced, the liveness bound when the queue is full). Nothing is paced: the parent's present is delayed only by the
  child's record + submit (`childDrain` on `[render.pace]`), and an unfocused main window keeps its display-rate motion.
  `postTurn` (`CommitVideoTurnAfterPresent`) is the parent's commit. Pinned by `RenderThreadPacingTests.ChildrenDrain_...` and,
  through the real `AppHost` callbacks on a headless host (`AppHost.InstallRenderThreadForTest`), by `RenderTurnCommitWiringTests`.
- **Occlusion parks like minimize; focus parks nothing.** `AppHost.PublishRenderMotionPolicy` mirrors ONE fact UI to render: the
  primary swapchain's `IsOccluded`. A host whose swapchain reports occluded (covered by the other window, or cloaked) pauses its
  render motion through the same `Pause`/`Resume` the minimize edge uses; the occlusion probe still forces one full repaint every
  `OcclusionProbeIntervalMs`, so the un-occlusion is heard and the mirror clears. `IsActive` is not read by any pacing path
  (gates `gate.motion.no-focus-throttle`, `gate.motion.occlusion-mirrors-to-render`).
- **Marquees glide, a bounded number of times.** A pass is one one-shot keyframe row at the display cadence (null) with sub-pixel
  samples — no 30/60 Hz cadence, no device-pixel snap (the audit's `PixelSnap` variant was dropped by the owner on 2026-10-05). The
  line rests at its start, passes twice after its text or identity changes (and while hovered), and the pauses between are host
  timers, so a resting or pausing marquee holds no row and no frame (audit B11, 2026-10-24: the endless ping-pong on a shared 14 s
  cycle parked a short overflow at its tail for most of the cycle). It goes home and holds its passes while unseen: a covered,
  cloaked or minimised window (`InputHooks.WindowOccluded`), an inactive (parked or collapsed) subtree, an `allowed` gate, a line
  scrolled out of the window. A `Marquee.Group` keeps a surface's lines (the bar's title and artists) from moving at once.
- **The GPU governor is the one GPU-based throttle, and it measures the main window alone.** Its engage/release thresholds are
  the fixed 10 / 8 ms on the host's own whole-frame GPU execution sample; a live video surface, a pop-out or the GPU tier never
  move them (the audit's period-relative, weak-tier-with-video pair, F250, was withdrawn: video must never lower the main
  window's frame rate). The image-upload drain's per-turn budget likewise no longer halves while video is live.

**Why depth 2 was withdrawn.** `FRAME_COUNT - 1` = 2 (AS-BUILT 2026-08) was chosen to buy one frame of
CPU/GPU run-ahead so a frame costing slightly over one refresh would not quantize to half rate at 144/165
Hz, on the assumption that "the present queue never actually reaches depth 2 while the pipeline keeps up".
**Measurement killed that assumption** (`docs/plans/wavee/scroll-feel-investigation-2026-09-10.md`): on a
120 Hz panel with a weak Adreno the GPU costs ~5 ms of the 8.33 ms refresh on *every* scroll frame, so
backpressure is permanent — the render thread sat 5-8.6 ms per frame inside the waitable and the frame on
the glass had been produced two vblanks earlier (DWM composes one later ⇒ ~25 ms finger-to-photon while the
frame counter read a healthy 120 fps). Depth 2 therefore pre-paid a frame of input lag on every frame rather
than absorbing a rare overrun. At depth 1 an over-budget frame shows as ONE missed vblank instead. Note the
present-queue depth is now a **latency** decision, deliberately decoupled from `FRAME_COUNT` (still 3 — the
CPU-written bank depth, a memory decision); `FrameBankingTests` asserts the two as independent literals.

**The production invariant above is unchanged**: it is enforced on the *engine* seam by `PublishSeq` vs
`PresentAck`, not by DXGI queue depth, so exactly one unpresented published frame is still the ceiling (see
[`budgets.md`](../budgets.md) §1, back-buffers row).

Three properties make this safe rather than a latency trade:

- **Input is not gated.** The gate sits after phase-2 dispatch, so contact samples keep landing in the
  resampler's history; the next produced frame folds all of them (`ScrollTuning.ResampleLatencyMs`).
- **The declined frames are exactly the ones DropOldest was about to discard**, so nothing that could have
  been seen is lost.
- **A stall ceiling** (two measured refresh periods) keeps the gate an optimization, never a liveness
  dependency — an occluded or stalled render thread stops acking and the loop must keep running.

Async only; force-sync already blocks in `DrainSync` and headless is single-threaded, so the VerticalSlice
gates are unperturbed.

Measured after (3 paired synthetic runs, `ops/diag/analyze-cadence.py`): publishes per present
1.29 → **1.000**, presented sample-time spread (p05–p95) 7.8 ms → **1.7 ms** on an 8.33 ms refresh, the
sub-millisecond production floor 0.4 ms → 7.4 ms, UI frames 156/s → 119/s, present interval unchanged at
8.30 ms.

Clock-sample skew is reported **within** a run, never as "constant" off equal medians. The first
measurement claimed constancy from three identical medians (−20.30 ms = −(refresh + `ResampleLatencyMs`));
a histogram of the same bundles showed the distribution was in fact bimodal — 72% inside a 2 ms mode, but
**~16% about one refresh late**. Equal medians cannot distinguish a tight single mode from a mode plus a
tail, so the packager and analyzer both report **modal concentration** alongside the percentiles.

That late tail was the gate's own lost-wake race, since fixed: the first implementation read the ack and
*then* armed, so a present landing in between saw "not armed", skipped the wake, and the UI slept to the
stall ceiling. The handshake is now arm-then-recheck with a full barrier on each side (`DisplayPhaseGate`),
because a release-store followed by an acquire-load does not order StoreLoad on x86 or ARM. After the fix,
on matched populations (3 paired runs): frames within 1 ms of the modal skew **24.9/24.6/25.7% → 92.3/93.3/
94.0%**, and the one-refresh-late cluster fell from ~16% to ~5%. Note the skew percentiles are only emitted
for frames that actually resampled a contact — a frame that sampled nothing has no sampling error, and
including it produced a plausible number derived from frame-start alone.

**The synthetic figures understate the problem on the path users actually complain about.** They come from
`SendInput` wheel packets, which cannot reach DirectManipulation. The operator-scored touchpad capture
shows a publish:present ratio of **2.24** during scroll, not 1.29 — DM drag over-produces far harder than
a wheel chase. Cadence numbers from synthetic input bound the frame loop; they do not bound the feel.

The same defect in wall-clock form applies to `AmbientFrameWaitMs`, which now anchors its deadline to the
last present and quantizes to whole refresh periods — a 60 cap on a 120 Hz panel means "every 2nd vblank",
not a 16.67 ms timer beating against 8.33 ms.

#### 11.1.1 Arm-at-publish — closing the producing-frame hole (LANDED)

The gate above is polled at the **top** of a frame. A cycle that actually produced content therefore ran its
whole record → layout → PUBLISH with the gate **disarmed**, and `OnRenderPresentAck` elides its wake whenever
the gate is unarmed (it must — a 120 Hz present cadence otherwise posts 120 wakes/s at a loop that is not
waiting; video playback presents continuously with nothing parked on it). So on exactly the frames that
produced content, the ack delivered nothing and the loop fell back to the wall-clock cap. Measured
(`ops/diag/sessions/live-20260802-094300`, 36 min): ~7.9 ms production against an 8.333 ms grid, ~4% of slots
slipped, **115 fps on a 120 Hz panel**.

`DisplayPhaseGate.ArmAtPublish(publishSeq, nowTicks)` arms for the frame just handed over, and is called in
`Paint` immediately after `SceneFramePublisher.Publish` and **before** `RenderThread.WakeAsync` — the ordering
is load-bearing, since an ack landing in that gap would find the gate unarmed. It uses the **same fenced
arm-then-recheck handshake** as `Blocks()` (arming without the recheck loses the wake to a present that lands
between the two operations; `Interlocked.Exchange`, not a release store, because StoreLoad is unordered on x86
and ARM alike).

Two invariants:

- **It never counts a gated frame.** `GatedFrames` is the census of frames *declined* — the evidence that the
  gate drops exactly what DropOldest would have discarded. A publish is a frame that was produced.
- **It shares one stretch with `Blocks()`,** so a later poll measures the stall ceiling from the **publish**
  stamp. The present is owed from the moment the frame was handed over, not from whenever the next poll comes
  round. Only `Blocks()` may open the gate on the ceiling; publishing never does.

`Blocks()` is unchanged, so its existing test contract stands verbatim.

#### 11.1.2 The display clock and the wake seam (LANDED)

The gate restores phase for frames that are **owed a present**. Frames that are not — an elided submit (no
present, so no ack) and an unarmed async pace wait — still had nothing but a wall-clock timer. Two PAL seam
members close that:

| Seam member | Contract |
|---|---|
| `PlatformWaitRequest.WakeOnDisplayClock` | A **request**, not a contract: end this wait on the display's clock as well as its usual sources. A backend without one (headless, a remote session where the probe fails) ignores it and the wall-clock timeout remains the pacer. |
| `IPlatformWindow.WakePresent()` | The **present-ack** wake: the render thread has presented a publication a UI-thread waiter is blocked on. Defaults to `Wake()`, so a backend that draws no distinction is unchanged. |

**Status (2026-11-14).** The phase gate this section describes was retired with the compositor-tick pacing of
scroll-v3 (2026-08-18): production pacing is on the display tick, the UI no longer sleeps on acks, and the
`WakePresent` seam was deleted with it. It is back with one narrow job. `AppHost.WaitForPresent(publishSeq, timeoutMs)`
blocks a UI thread until a publication has been presented (a benchmark's mutation-to-present stop point, a probe
waiting for its frame); it arms the publication it waits for with the arm-then-recheck handshake of §11.1.1
(`Interlocked.Exchange` the arm, then re-read the ack), and `NotePresented` calls `WakePresent` after its full-fenced
ack write **only when an armed waiter's publication has been presented**, so a loop that waits for nothing pays one
volatile read per present and gets no extra wake. Win32 signals the waitable `WaitForWork` already includes and posts
no `WM_NULL` (a message left unpumped makes every later `MWMO_INPUTAVAILABLE` wait of a waiter that does not pump
return at once). Without it a waiter polled the ack on a 1 ms timer, and the poll quantum plus the timer's wake
latency (0.2 / 1.2 / 1.5 ms at p50 / p90 / p99, 15 ms at worst, measured 2026-11-14) landed on every frame time
measured that way.

The Win32 display clock is `Win32CompositorClock`: one background thread (`fgpu-vblank`) parked in
`DCompositionWaitForCompositorClock`, republishing each tick as an auto-reset event the message-loop wait
includes in its handle set. Chosen over `IDXGIOutput::WaitForVBlank` because it is a **flat dcomp export** — no
`ComPtr` crosses a thread, so it stays clear of the render thread's COM confinement (§1.1); no output
enumeration and no re-enumeration when the window moves monitors (DWM tracks that); and it takes a timeout, so
the waiter is cancellable instead of blocking forever on a stalled display. The export **forbids concurrent
callers**, hence exactly one owned waiter thread and no public wait entry point.

Three properties keep it honest:

- **Capability probe, not a flag.** The clock is always available wherever the dcomp export exists — a single
  transient `WAIT_FAILED` no longer marks it permanently unavailable. Instead, a wait failure degrades to one
  synthesized tick at the lattice period (Gecko's software-vsync / GPUI's `Sleep(interval)` fallback), an
  instant return within half a period of the previous tick is ignored (Chromium's double-tick filter), and
  published stamps snap to a constant lattice `prev + period`, resyncing on more than 2 ms of drift (Gecko).
  Only a **missing export** is permanent — `Reprobe()` on a display change still clears even that. A tick is
  one vblank of the *window's* display: when the window's monitor is slower than the DWM-global compositor
  clock, the PAL decimates the published ticks to the window's refresh period (slots), stamping each slot on
  the window's lattice — the phase is still DWM's, only the rate is the window's. Remote sessions remain the
  known missing-export case. There is no environment switch — new behavior is the unconditional default.
- **Power.** The clock is armed only for the *duration* of a display-paced wait and parks on an event
  otherwise, so idle, minimized (`Idle(-1)`) and non-paced loops spawn no compositor wait at all.
- **Who asks.** `PaceSkipSubmit` (no present ⇒ no ack) and **unarmed** async pace waits set
  `WakeOnDisplayClock`. An **armed** phase-gate wait deliberately does not: the ack *is* its phase reference,
  and a per-tick wake would re-enter the loop while the gate is still armed and immediately gate again — the
  same busywork the ceiling wait exists to avoid. **One exception**, §11.1.4: while the present thread
  attests a sustained one-vblank slip, the ack is not a phase reference but the 60 Hz *attractor*, so the
  armed wait does ask for the clock — and `PhaseGateBlocks` **opens** on that tick rather than re-gating on
  it, which is what keeps the busywork objection satisfied.

#### 11.1.3 Pacing constants are refresh-derived (LANDED)

`AsyncDisplayPaceMs` was a hardcoded `7`, which is the 120 Hz answer and the wrong number everywhere else: at
60 Hz it wakes the loop twice per refresh, at 240 Hz it is a whole refresh late. It is now

> `AppHost.DeriveAsyncPaceMs(refreshMs) = clamp(floor(refreshMs) − 1, 3, 32)`

— just under one refresh, so the loop is ready *before* each vblank without free-spinning between them:
7 @ 120 Hz, 15 @ 60, 5 @ 144, 3 @ 240. Public and pure, so `gate.wake.paceDerivedFromRefresh` locks the
arithmetic and the clamp without a live panel; the clamp is what a bogus or missing refresh period lands on.
`PhaseGateCeilingMs` was already derived (two measured refresh periods, clamped 8–34 ms).

A **varying** wait value is safe here only because `IsDisplayRateWait` classifies by **branch**
(`HostWaitKind`), never by timeout value. Were it value-based, a refresh change would make a wait that *is*
display-rate stop matching, every animating async frame would resync the frame clock, `NextDeltaMs()` would
return 0, and one-shot enter transitions would freeze at their initial state. That is a known breakage class,
not a style point.

`DmManualUpdatePacer` no longer exists (`Win32Platform.cs` notes its removal) — the DirectManipulation pump is
per-produced-frame now, so there is no separate pacer interval left to derive from the refresh rate.

**A fallback is not a pace — the skip-submit floor returns the CEILING, not `DeriveAsyncPaceMs` (LANDED).**
The floor's contract (§11.1.2, "Who asks") is that the *compositor tick* paces an elided frame and the
wall-clock value is a pure fallback for when the clock is unavailable. A fallback must therefore be **longer**
than one refresh. Returning `DeriveAsyncPaceMs` — deliberately *just under* a refresh — made the wall clock
**race the tick and always win**, so production paced off a 7 ms timer instead of the 8.33 ms vblank and drifted
off the panel's phase entirely. Measured on a 120 Hz panel: **219 fps of record-only frames**, present intervals
smeared **8–50 ms with no vsync quantisation**, ~157 frames/s hash-elided
(`ops/diag/sessions/live-20260814-152702-freescroll`). The branch now returns `PhaseGateCeilingMs()` — two
refresh periods, the same backstop shape the gate already uses — so the tick fires first and anchors production
to the vblank, and a clockless backend paces byte-identical frames at 2R, which costs nothing because those
frames produce no pixels by construction.

The branch is also no longer `!_asyncActive`-gated. It was scoped to the sync path while its own rationale
("an elided submit skips Present — the loop's only pacer") applies verbatim to async, where the elision is far
more common; it now sits **below** the armed-gate branch so an armed gate keeps the present-ack as its phase
reference, per "Who asks" above. `pace-skip` is consequently a live token on the shipping default — `ops/diag/AGENT.md`
carries the corresponding correction.

#### 11.1.4 The armed-gate slip re-phase (LANDED)

The gate's phase reference is the present-ack, and the ceiling is its only other wake source. On a 120 Hz
panel those two numbers do not overlap the way the design assumed:

> `PhaseGateCeilingMs() = clamp(round(refreshMs × 2), 8, 34)` = **17 ms**, and a one-slot-late ack interval
> is **16.67 ms**.

So after a *single* slipped vblank the system enters a **stable fixed point**. The render thread's
frame-latency waitable settles one refresh later, acks land 16.67 ms apart, the armed wait sleeps toward 17
and is always woken by the ack first (`CeilingEscapes` structurally **never** fires), production follows the
acks at 60 Hz, and the next present is therefore late for exactly the same reason. It is self-sustaining, and
nothing inside the gate can observe it: **every publish IS presented — one refresh late, forever**, which is
precisely the state the gate calls healthy. Measured live (`ops/diag/sessions/live-20260804-073148`): `latW`
pinned near 15.9 ms for minutes, DXGI attesting exactly one missed vsync per present, present intervals
bimodal at 8.3 / 16.6 ms.

**The detector (`Hosting/Threading/PresentSlipDetector.cs`).** The signature exists in exactly one place — the
interval between consecutive presents — so the classifier lives at the present site. `OnPresent(nowQpc,
refreshQpc)` is called from `AppHost.NotePresented`, on whichever thread returned from `Present()`, and bands
the interval against the measured refresh period `R`:

| Interval | Class | Effect |
|---|---|---|
| `< 1.5R` | healthy | streak → 0; **disengage** |
| `[1.5R, 2.5R)` | one slip | streak++; **engage** at 3 consecutive, bumping `Episode` |
| `>= 2.5R` | other | streak → 0; **disengage**; never engages |

The hysteresis is asymmetric on purpose. Three consecutive one-slips (~25 ms at 120 Hz) is long enough that a
single scheduling hiccup cannot trip it and short enough that the lock breaks before it is perceptible; one
healthy interval stands it back down, because past that point the escape has done its job and holding the
compositor tick armed is the busywork §11.1.2 objects to. The `>= 2.5R` band is not a bigger slip to fix — it
is an idle gap, occlusion, a minimized window, or a GPU that genuinely cannot hold the panel rate, and forcing
a deliberately-slow loop to panel rate is the one way this could make things worse.

Every mutation is on the present thread; the UI thread only reads `RephaseWanted` / `Episode` through volatile
loads. Unlike the ack handshake there is no StoreLoad pair to fence, because nothing here is a *wake* — a read
that lands one present stale costs at most one frame of delay in engaging or disengaging.

**The escape.** While engaged, the armed wait sets `WakeOnDisplayClock` (the §11.1.2 exception) and
`AppHost.PhaseGateBlocks` **opens the gate and produces** instead of delegating to `Blocks()`:

> `AppHost.ShouldRephaseEscape(rephaseWanted, gateArmed, lastWaitKind, escapesInEpisode, budget)`
> `= rephaseWanted && gateArmed && lastWaitKind == PaceAsync && escapesInEpisode < budget`

Pure and internal, so `gate.wake.armedSlipRephase` locks the truth table without a live panel, the same idiom
as `DeriveAsyncPaceMs` (§11.1.3). Producing — not merely waking — is the whole point: a tick-woken frame that
re-gates is pure busywork, while a tick-woken frame that publishes re-anchors the present chain to the vblank
the tick came from, and DropOldest makes the over-production safe.

Three guards keep it from ping-ponging:

- **Kind must be `PaceAsync`.** The cadence and adaptive-governor branches precede the armed branch in
  `RecommendedWaitMsCore` and produce `HostWaitKind.Cadence` / `HostWaitKind.AdaptiveGpu`. A deliberately-paced loop
  presents at ~2R *by construction*; without this guard its own cadence's signature would drag it back to panel rate.
- **A per-episode budget (8).** A scene that truly cannot sustain the rate keeps producing the 2R cadence no
  matter how often the chain is re-anchored. The budget makes that cost bounded (~65 ms of re-phasing at
  120 Hz) instead of permanent; a new `Episode` resets it, so the bound is per lock, not per process.
- **Armed.** Armed means a publish is actually owed a present. Unarmed there is nothing to release, and that
  branch already asks for the display clock.

**Why the QPC delta and not `PresentRefreshCount`.** DXGI's attested vblank ordinal is the stronger signal and
it is what confirmed the diagnosis, but it is only populated when present statistics are available and it is
read on the *UI* side during latency-row assembly. The QPC delta is always on, is owned by the thread that
already took the stamp, and costs one subtraction. If the QPC signature ever proves noisy in the field, the
attested count is the named fallback — the bands and the hysteresis are unchanged by which source feeds them.

**Census semantics are unchanged.** A re-phase escape **opens** the gate; it never counts a decline
(`GatedFrames` stays the census of frames DropOldest would have discarded) and it is not a ceiling escape
(`CeilingEscapes` stays the liveness backstop, which in the locked state was never firing — that is the whole
finding). It has its own counter, `AppHost.PhaseGateRephaseEscapes`, surfaced as `rephD` in the `[fps]` line
next to `gateD`.

---

## 12. Interruptible reconcile on the UI thread — slice, carry-forward, AND discard-and-restart

Reconcile is **pure** (no `ISceneBackend`-observable mutation is visible across the seam until PUBLISH) — that purity
is FluentGpu's load-bearing asset (gap analysis §3, §5.4) and it is what makes *both* of the interrupt modes below
safe-by-construction rather than audited. This section pins the seam-side invariants for the two modes and the
**carry-forward effect/enqueue gen-stamp contract** that makes a partial pass consistent.

The hook-side machinery (lanes, `UseTransition`/`startTransition`, the phase-3 update queue, `RenderContext`
generation) is **owned by `reconciler-hooks.md`** (§6–§8); this subsystem references it and pins *the seam invariants
the work loop must hold* and *when effects may drain*.

### 12.1 The base mode — time-sliced, carry-forward, atomic-on-complete (default)

- **Time-sliced reconcile on the UI thread.** `ReconcileSlicer` is deadline-driven: it reconciles within a budget
  (`RenderPriorityPolicy` 16 ms), and if it overruns it **never publishes a half-built tree** — it carries the
  partially-reconciled scratch forward and completes next frame, publishing only when the diff is whole. Input dispatch
  (phase 2) hit-tests the **last-published-consistent** topology (a UI-owned `Bounds` double-buffer), never the
  in-flight reconcile.

```csharp
public ref struct ReconcileSlicer
{
    long _deadlineTicks;
    public bool ShouldYield() => Stopwatch.GetTimestamp() >= _deadlineTicks;
    // atomic-on-complete: caller only flips the published topology pointer when Done==true
}
```

### 12.2 P4 — INTERRUPTIBLE DISCARD-AND-RESTART reconcile (folded into core, not deferred)

The gap analysis (P4) left discard-restart deferred and only specified the *precondition*. Per the no-defer directive
it is now a **fully-specified core mode**. It is the React `workLoopConcurrent` shape — *safe here for exactly the same
reason*: reconcile is pure, and **nothing it produces is observable before PUBLISH**, so an in-progress reconcile can
be thrown away with zero rollback.

**The work loop.** Reconcile descends the dirty host path as a unit of work per node. Before each unit, the loop reads
the highest pending lane (owned by `reconciler-hooks.md`'s phase-3 update queue, exposed read-only here as
`ILaneScheduler.HighestPending`). If a **strictly-higher-priority lane** arrived than the lane this pass is rendering
(`_renderingLane`), the loop **abandons** the in-progress scratch and restarts from the dirty root for the new lane.

```csharp
// UI thread. The slicer + lane check are the only two interrupt sources.
public ref struct ReconcileWorkLoop
{
    long             _deadlineTicks;
    LaneSet          _renderingLane;       // the lane(s) this pass committed to render (from reconciler-hooks)
    ILaneScheduler   _lanes;               // read-only seam onto the phase-3 update queue
    ref ReconcileScratch _scratch;         // arena-backed, UI-private, NOT ISceneBackend

    public ReconcileOutcome Step()
    {
        ThreadGuard.AssertUi();
        while (_scratch.HasWork)
        {
            // INTERRUPT 1 — a higher-priority lane preempts: DISCARD and restart from root.
            if (_lanes.HasHigherPendingThan(_renderingLane))
                return ReconcileOutcome.DiscardRestart;   // caller resets scratch, re-picks lane, re-enters

            // INTERRUPT 2 — deadline: yield, CARRY the partial scratch forward (§12.1).
            if (Stopwatch.GetTimestamp() >= _deadlineTicks)
                return ReconcileOutcome.YieldCarryForward;

            _scratch.AdvanceOneUnit();      // pure: writes ReconcileScratch, never ISceneBackend
        }
        return ReconcileOutcome.Complete;   // ONLY now is PUBLISH eligible
    }
}

public enum ReconcileOutcome : byte { DiscardRestart, YieldCarryForward, Complete }
```

**Why DiscardRestart is free and safe (the invariant, stated as a guard):**

> **THE NO-MUTATION-BEFORE-PUBLISH INVARIANT.** Between the start of phase 5 (reconcile) and PUBLISH(13a), the
> reconcile work loop writes **only** `ReconcileScratch` (a UI-private, arena-backed structure: the keyed-LIS work
> buffers, the pending `CreateNode`/`Move`/`Remove` op list, the per-element `Diff` masks) — it does **NOT** call any
> `ISceneBackend.WriteX`/`CreateNode`/`DestroyNode`/`MarkDirty`. The backend ops are *staged* in scratch and *applied*
> in one burst only on `ReconcileOutcome.Complete`, immediately before layout+publish. Therefore a `DiscardRestart`
> simply resets the arena (`O(1)`); there is nothing committed to roll back, and **no half-mutated SceneStore can
> ever be snapshotted.**

This is the harder, hardened form of the existing "atomic-on-complete" rule (§12.1). The base mode already *delays*
the backend burst to completion; the discard mode *requires* it and additionally requires the scratch to be
restart-clean. Concretely: `CreateNode` slot picks are *reserved* (gen-bumped) but the columns are written into scratch
shadow rows, not the live SoA, until `Complete`; on `DiscardRestart` the reserved slots are returned to the free list
(no quarantine needed — they were never snapshotted).

**`ThreadGuard` enforcement of the invariant.** A new guard surface, `ThreadGuard.AssertNoBackendMutationInReconcile`,
arms a `[ThreadStatic] bool t_inReconcile` for the duration of the work loop; every `ISceneBackend` mutator opens with
`AssertNotMidReconcile()` so a stray live-SoA write *during* reconcile is a deterministic throw under `FGGUARD`, not a
silent tear that only discard-restart would expose:

```csharp
public static class ThreadGuard   // (extends §1.2)
{
    [ThreadStatic] private static bool t_inReconcile;

    [Conditional("FGGUARD")] public static void EnterReconcile() { AssertUi(); t_inReconcile = true; }
    [Conditional("FGGUARD")] public static void ExitReconcile()  { t_inReconcile = false; }

    // Called at the top of every live-SoA ISceneBackend mutator (NOT the scratch writers).
    [Conditional("FGGUARD")]
    public static void AssertNotMidReconcile()
    {
        if (t_inReconcile) throw new ReconcilePurityViolation();  // live SoA touched before the Complete burst
    }
}
```

So discard-restart safety is **two guards deep**: (1) the SoA mutators are gated by `AssertNotMidReconcile` (you
*cannot* mutate observable state mid-pass), and (2) the `ConcurrentRecord_MatchesSingleThreadedGolden` golden
(§18) is extended to a **discard-restart equality test**: a fuzz schedule that injects a higher-lane preemption at
every unit boundary must produce a final published `SceneFrame` **byte-identical** to the un-interrupted single-pass
result. Purity is thereby *checked*, since there is no managed TSan (§0).

**Edge cases.**
- *Starvation:* a continuously-arriving higher lane could discard forever. The lane scheduler (reconciler-hooks §7)
  caps consecutive discards; on the cap the loop **promotes to a blocking single-pass** for the current highest lane
  (ignores further preemption for that one pass) so forward progress is guaranteed. The seam only needs to honor the
  `ReconcileOutcome` it is handed — the promotion decision lives lane-side.
- *Interaction with carry-forward (§12.1):* the two interrupts are mutually exclusive per `Step()` — discard wins over
  yield (a higher lane invalidates the carried partial regardless), so a carried-forward partial is dropped the instant
  a higher lane appears. There is no "carry a partial of lane A while rendering lane B" state to reason about.
- *Effects enqueued in the discarded pass:* gated and dropped — see §12.4 (P5).

### 12.3 The seam-side external-store consistency contract (P3) — see §12bis

External-store tearing is a *seam* problem (a store mutates between snapshot and PUBLISH while reconcile is sliced), so
its full design is §12bis below. It shares this section's no-mutation-before-PUBLISH invariant: the pre-PUBLISH tear
re-check is the seam's last line before sealing the frame.

### 12.4 P5 — CARRY-FORWARD vs DISCARD effect/enqueue gen-stamp contract (folded into core)

Effects are enqueued during reconcile (phase 5) and drained at phase 6.5 (layout) / phase 12 (passive) — the
`EffectScheduler` and `EffectRef` are **owned by `reconciler-hooks.md` §4.3**. The seam concern the gap analysis (P5)
flagged as *unspecified* is now pinned: **what happens to effects enqueued in a pass that was carried-forward or
discarded before it completed.** The rule is a generation gate keyed on the **`RenderContext.Generation`** stamp
(reconciler-hooks §3, `ComponentSlotData.Generation`).

> **THE DRAIN-ONLY-AFTER-COMPLETE RULE.** `EffectScheduler.FlushLayout`/`FlushPassive` are invoked **only after a
> `ReconcileOutcome.Complete`** — never after `YieldCarryForward`, never after `DiscardRestart`. PUBLISH(13a) is the
> gate: phases 6/6.5/7/PUBLISH/12 run **iff** phase 5 returned `Complete` this frame. A frame that only sliced or
> discarded re-requests frame N+1 and runs **none** of layout/effects/publish.

That alone handles the common case. The gen-stamp handles the **straddle case** the gap analysis named precisely: an
effect enqueued during frame N's *partial* (carried-forward) pass whose owning component **re-renders in frame N+1's
completion** — the effect cell may have new deps, or the component may have unmounted. Without a gate, the phase-6.5/12
drain would run a stale effect body closed over a superseded `RenderContext` state.

**Mechanism.** Each `EffectRef` carries the `RenderContext.Generation` captured at enqueue. The component's generation
is bumped (reconciler-hooks §3) every time `BeginRender` runs for that slot. At drain, an `EffectRef` whose captured
generation **≠** the cell owner's *current* generation is **skipped and its `PendingCleanup` is still run** (the
cleanup must fire even for a superseded effect, matching React's cleanup-before-create discipline):

```csharp
// EffectScheduler.Drain — the gen-stamped form (reconciler-hooks §4.3 owns the type; this is the seam-pinned rule)
internal readonly record struct EffectRef(RenderContext Ctx, int Cell, uint EnqueuedGen);

private static void Drain(List<EffectRef> q)
{
    // PHASE A — cleanups ALWAYS run (even superseded), cleanup-before-create.
    for (int i = 0; i < q.Count; i++) q[i].Ctx.RunPendingCleanup(q[i].Cell);
    // PHASE B — new effect bodies run ONLY for the current generation; straddle/discarded ones are skipped.
    for (int i = 0; i < q.Count; i++)
        if (q[i].Ctx.Generation == q[i].EnqueuedGen)        // gen-stamp gate
            q[i].Ctx.RunPendingEffect(q[i].Cell);
    q.Clear();
}
```

**Carry-forward semantics, pinned:**
- A partial pass that yields (`YieldCarryForward`) **does not drain** — its enqueued `EffectRef`s sit in the scheduler
  lists across the frame boundary. When N+1 completes the *same* lane, the component either (a) did not re-render → the
  cell's generation is unchanged → the effect runs normally, or (b) re-rendered → generation bumped → the straddled
  `EffectRef` is gen-skipped at drain and the *fresh* `EffectRef` (enqueued in N+1 with the new gen) runs instead. No
  double-run, no stale-state run.
- A **discarded** pass's enqueued `EffectRef`s are likewise carried in the lists but are guaranteed gen-mismatched
  after the restart re-renders their owners (or the owner unmounted → its slot generation advanced on free → mismatch);
  the cleanup still fires. **The scheduler lists are never speculatively cleared on discard** — clearing is the drain's
  job and the drain only runs after Complete, so the gen-gate is the single source of truth. This avoids a second
  lock-free surface (no cross-pass list surgery).
- **Unmount during a discarded/partial pass:** unmount cleanups run **synchronously during reconcile remove**
  (reconciler-hooks §4.4) — but in the discard mode those removes are *staged in scratch* (§12.2), so the synchronous
  cleanup is itself staged and only executes in the `Complete` burst. A discarded pass therefore runs **zero** unmount
  cleanups for nodes it never committed — correct, because those nodes were never observable. This is the one place the
  "cleanups run synchronously in phase 5" rule (reconciler-hooks §4.4) must be read as "synchronously **in the Complete
  burst**," and this subsystem pins that reading.

**Honest scope.** The gen-stamp + drain-only-after-Complete is a **single-thread (UI) contract** — no cross-thread
fence is added; it is ordinary UI-thread sequencing. It does not widen the one lock-free surface (§0).

### 12.5 Opt-in / spike-gated / MANAGED: off-thread reconcile

Moving `Component.Render()` + diff to a worker is React-Fiber-class work. The discard-restart loop (§12.2) is its
on-the-UI-thread precursor and shares its invariant. Off-thread reconcile remains **opt-in / spike-gated / MANAGED**
(it adds a third lock-free surface and a deep-immutability proof obligation): when it lands it requires the snapshot to
**copy** Element inputs into worker-owned arena slices (not `ReadOnlyMemory` views over aliasable arrays — the
deep-immutability analyzer cannot prove non-aliasing otherwise), and it inherits §12.2's no-mutation-before-PUBLISH
invariant unchanged (the worker writes only its private `ReconcileScratch` copy).

---

## 12bis. External-store consistency across the seam (P3) — `IExternalStore` + frame-start snapshot + pre-PUBLISH tear re-check

**P3 folded into core (was: "specify-now / dormant in v1").** `UseObservable`/`UseResource` read **live external
sources** (an `IObservable<T>`, a model object, a cache). In the single-pass v1 there is no tearing window; the instant
reconcile slices (§12.1) or discard-restarts (§12.2), a store that mutates *between* the read at frame start and PUBLISH
can **tear** — two consumers in the same frame observe two different store states, and the published `SceneFrame`
encodes an inconsistent tree. This is React's `useSyncExternalStore` problem, and the fix is the same shape, pinned at
*our* seam: a **frame-start immutable snapshot** + a **pre-PUBLISH tear re-check** that demotes to a blocking single
pass on mismatch.

The corpus already ships the proven instance of this shape: **`ISystemColors`** is volatile-published, written only on
OS change, read **by-value-on-demand** through a stable instance carrying an **`Epoch`** change-trigger — i.e. a
`(getSnapshot, version)` pair, with `Context<uint>`-over-`Epoch` as the boxless change-check (reconciler-hooks §8,
SPEC-INDEX color row references the `ISystemColors` seam). §12bis **generalizes that exact `Epoch`+by-value-snapshot
shape** to arbitrary stores.

### 12bis.1 The contract (`IExternalStore<TSnapshot>`)

The hook surface (`UseObservable`/`UseResource` signatures, the cell layout) is **owned by `reconciler-hooks.md`
(data-hooks)**; this subsystem owns the **seam contract**: the snapshot must be immutable, frame-start-stable, and
re-checkable just before PUBLISH.

```csharp
// Owned here as the SEAM contract; the hook that consumes it is reconciler-hooks data-hooks.
public interface IExternalStore<TSnapshot> where TSnapshot : struct   // value snapshot: blittable, no tear by aliasing
{
    /// Coarse monotonic version, like ISystemColors.Epoch. Cheap to read; bumped on ANY store mutation.
    /// MUST be readable from the UI thread without blocking the store's writer.
    uint Version { get; }

    /// Returns an IMMUTABLE by-value snapshot of the store as of the call. Pure; no side effects.
    /// Generalizes ISystemColors' "read the 112B SystemTint by value on demand."
    TSnapshot GetSnapshot();

    /// Register a change callback that marks the consuming component dirty + requests frame N+1.
    /// The callback marshals onto the UI thread via IPlatformAppLoop.Post (reconciler-hooks setState path).
    IDisposable Subscribe(StoreChangedCallback onChanged);
}

public readonly record struct StoreChangedCallback(IReRenderSink Sink, NodeHandle Owner);
```

**Why a `struct TSnapshot` by-value.** A reference snapshot can be mutated under the reader (the `ISystemColors`
lesson: the 112-byte `SystemTint` is read by value precisely so a consumer cannot alias the live mutable record). The
contract therefore *requires* the snapshot to be a value type the consumer copies; for stores whose state is genuinely
a large object graph, the store must expose an immutable projection (a frozen DTO / a `ChunkedArena`-backed POD view)
as `TSnapshot` — the read-side immutability is the store author's obligation, asserted by the deep-immutability
analyzer where the snapshot crosses into hook state.

### 12bis.2 Frame-start snapshot + version capture (UI thread, phase 4)

When a component reads `UseObservable(store)`/`UseResource(store)` during phase 4 (render), the hook:
1. reads `store.Version` (cheap, coarse) → `cell.CapturedVersion`,
2. calls `store.GetSnapshot()` → `cell.Snapshot` (the value the component renders against this frame),
3. caches `(CapturedVersion, Snapshot)` so **all reads of this store within this frame return the same snapshot**
   (frame-start stability — the per-frame referential cache `useSyncExternalStore` relies on). A second consumer of the
   same store this frame gets the *cached* snapshot, never a fresh `GetSnapshot()`, so two consumers can never tear
   *within* a single render pass.

These captures are recorded into a UI-thread-private **`StoreReadLedger`** for the frame:

```csharp
// UI-thread-private; reset each frame (arena-backed, zero-alloc steady state).
internal sealed class StoreReadLedger
{
    private readonly ArenaList<StoreRead> _reads;   // (storeId, capturedVersion, IExternalStoreVersioned)
    public void Record(int storeId, uint version, IExternalStoreVersioned store) { ThreadGuard.AssertUi(); /* dedup by storeId */ }
    public bool AnyVersionMoved()                   // pre-PUBLISH re-check (§12bis.3)
    {
        ThreadGuard.AssertUi();
        foreach (ref readonly var r in _reads)
            if (r.Store.Version != r.CapturedVersion) return true;   // a store mutated mid-frame
        return false;
    }
    public void Reset() => _reads.Clear();          // O(1) at frame end
}
```

`IExternalStoreVersioned` is the non-generic base exposing only `uint Version` so the ledger can re-check heterogeneous
stores without boxing the snapshot type.

### 12bis.3 The pre-PUBLISH tear re-check (the seam's last line)

Immediately **before** `SceneFramePublisher.Publish` (the very end of phase 7, before 13a), the UI thread runs the tear
re-check. This is the `useSyncExternalStore` "re-read in commit, bail if changed" mechanism, placed at *our* commit
point (PUBLISH):

```csharp
// UI thread, end of phase 7, immediately before PUBLISH(13a).
if (reconcileWasSliced && _storeLedger.AnyVersionMoved())
{
    // A store mutated between frame-start snapshot and now, AND this frame was not a single atomic pass.
    // DEMOTE to a blocking single-pass frame: re-render this frame synchronously to completion with the
    // fresh snapshots, ignoring the slice deadline, so the published tree is internally consistent.
    RerunFrameBlockingSinglePass();   // re-enter phase 4 with deadline=∞ and lane preemption disabled
    // then fall through to PUBLISH with a tear-free tree.
}
```

**Why gated on `reconcileWasSliced`.** If the frame was a single uninterrupted pass (the common case, and *always* the
case in single-thread build step 1), the snapshot was captured and the tree built with no yield in between, so a
version move that happened entirely after the pass simply schedules frame N+1 via the `Subscribe` callback — there is
**no tear to fix** and the re-check is skipped. The expensive blocking re-render is paid **only** when (a) slicing or
discard-restart actually split the pass across a store mutation **and** (b) a version moved. This keeps the contract
**dormant-cost in v1** (gap analysis: "dormant in v1's single-pass model") while making it *correct* the moment slicing
flips on — exactly the latent-tear the gap analysis warned retrofitting would miss.

**Thread story.** Everything in §12bis is **UI-thread-confined**: snapshot capture, the ledger, the re-check, the
blocking re-render all run on the UI thread in phases 4–7. `store.Version` is a single volatile word the store's writer
(possibly a worker or OS thread, e.g. `ISystemColors` on the OS theme-change thread) publishes with a release store and
the UI reads with an acquire load — this is the **same both-directions-volatile discipline as the publisher** (§2) and
adds **no new lock-free surface**: it reuses the existing "one volatile version word per store" pattern that
`ISystemColors.Epoch` already validates. The snapshot bytes themselves never cross a thread mutably (value-copy).

**Zero-alloc.** `StoreReadLedger` is arena-backed and reset O(1) per frame; `GetSnapshot()` returns a value type into a
hook cell (no box); the re-check is a pointer walk over the ledger. Zero managed allocation on the steady-state path.

**macOS boundary.** Pure C# over POD + one volatile word per store — recompiles unchanged. `ISystemColors` itself is a
PAL seam (owned by theming/PAL) whose macOS backing differs, but the `IExternalStore`/ledger/re-check shape is
platform-agnostic.

---

## 13. The worker pool

```csharp
public sealed class WorkerPool
{
    // owned threads, NOT ThreadPool — predictable priority, no starvation under GC, AllocScope-wrapped.
    private readonly Thread[] _threads;        // N = clamp(ProcessorCount-2, 2..6)
    private readonly MpScRing<WorkerJob> _in;  // UI posts jobs (struct, no closure)
    private readonly MpScRing<WorkerResult> _out; // render thread drains at phase-8 DRAIN
}
```

- Jobs are **pure functions over immutable inputs → POD results by handle**: image decode (`IImageCodec`),
  palette extraction, page-fetch, cold path tessellation, and (v2) glyph rasterization. They touch **no**
  SceneStore, **no** RhiTable, **no** GPU fence, **no** `ComPtr`. Decode produces a pixel buffer the
  **render thread** uploads via `CopyBufferToTexture` + the texture-staging ring (architecture-spec §4.7).
- Each job carries a **`uint TargetGen`** (now-playing/visible-window sequence). The render thread drops a
  result whose `TargetGen` is stale at dequeue — fixing the artist-nav/scroll-recycle flicker class
  (WaveeMusic §"Cancellation").
- Results land in a lock-free **MPSC** ring (multi-producer workers, single-consumer render thread). The
  ring is the second-and-last lock-free surface; it is a textbook MPSC and is fuzz-tested alongside the
  publisher.
- Off-thread `setState` (a worker `Post`ing back) marshals onto the UI thread via
  `IPlatformAppLoop.Post<TState>(state, staticCallback)` (struct-state, no closure box) and schedules
  **frame N+1** — there is no synchronous same-frame apply (architecture-spec §5.6).

---

## 14. Where each phase lands — the final thread map

| Phase | Thread | This subsystem's role |
|---|---|---|
| 1 pump | UI | read `_deviceLostReason` + present-ack seq (single Volatile words) |
| 2 input-dispatch | UI | hit-test last-published-consistent topology; never the in-flight snapshot |
| 3 hook-flush | UI | — |
| 4 render | UI | gated by memo skip (owned by Reconciler); `UseObservable`/`UseResource` capture frame-start store snapshot+version into `StoreReadLedger` (§12bis) |
| 5 reconcile | UI | `ReconcileWorkLoop` — slice/carry-forward **and** discard-and-restart (§12.2); `EnterReconcile`/`ExitReconcile` guard arms; backend ops **staged in scratch**, applied only on `Complete`; `QuarantineLedger.OnFreed` on every committed `FreeNode`. **Phases 6→PUBLISH→12 run iff this returned `Complete`** (§12.4) |
| 6 layout | UI | runs only after reconcile `Complete` |
| 6.5 layout-effects | UI | `EffectScheduler.FlushLayout` — gen-stamp gated (§12.4); drains only after a complete reconcile |
| 7 animation | UI | compose `WorldTransform[]` (the §3.2 copy budget originates here); **end of 7: pre-PUBLISH tear re-check** `_storeLedger.AnyVersionMoved()` → blocking single-pass on mismatch (§12bis.3) |
| **PUBLISH (13a)** | **UI** | `SceneFramePublisher.Publish` + `SnapshotColumns.CopyInto` + `QuarantineLedger.Tick` + `StoreReadLedger.Reset` |
| 8 record | **RENDER** | DRAIN → evict → render-local epoch validation → record (the §4 invariant) |
| 9 batch | **RENDER** | radix sort, overlap-aware coalesce, glyph UV resolve |
| 10 submit | **RENDER** | `SubmitDrawList` → `Signal(fence)` |
| 11 present | **RENDER** | latency-wait → Present → `IVideoPresenter.Place` → DComp Commit → present-ack |
| 12 passive-effects | UI | frame N+1, for `seq <= present-ack`; `EffectScheduler.FlushPassive` — gen-stamp gated (§12.4) |
| (13 arena-swap) | **RENDER** | `DrawListArenaRing.Rotate` + `UploadRing` reset behind fence; **not** a UI-thread step in the seam build |
| (background) | WORKER | decode/palette/fetch jobs; results drained at phase-8 DRAIN |

Note the divergence from the single-thread spec's "phase 13 arena swap on the UI thread": with the seam,
the DrawList arena rotation is **render-local** (§6) and happens after submit on the render thread; the UI
thread's per-frame arenas (DSL/reconcile scratch) reset independently on the UI thread.

---

## 15. Zero-alloc + thread-confinement story (summary)

- **Publish path:** `SnapshotColumns.CopyInto` is `Span.CopyTo`/`Buffer.MemoryCopy` over pinned,
  uninitialized, geometric-grow arenas — **0 managed allocations** in steady state. The triple `SceneFrame`
  slots and 3 snapshot arenas are allocated once; growth is rare and deferred-freed behind the consume
  index.
- **Render path:** record/batch/submit walk POD over render-private arenas via the
  `Walk<TSink> where TSink : IDrawSink, allows ref struct` devirtualized walk (`dotnet10` §B) — **0
  allocations**. The retire/quarantine rings are arena-backed.
- **Worker path:** each job is `AllocScope`-wrapped; results are POD in the MPSC ring. Decode buffers are
  `ArrayPool<byte>` rented and returned after upload (edge, not phases 8–13).
- **Locks:** `System.Threading.Lock` only off the hot path — device-lost rendezvous, degenerate
  backpressure block. The hot publish/consume/retire path is lock-free Volatile + the GPU fence.
- **COM confinement:** every `ComPtr` is render-thread-confined; the `SceneFrame` carries only POD handles;
  no `ComWrappers` on any hot path (`dotnet10` §4). The `FGCOM` analyzer pins each COM object to one thread.

---

## 16. Failure / edge cases

- **Render thread paused 3+ publishes** (debugger, GPU stall): wakeups coalesce; UI quarantine grows but
  is bounded by the publisher's 3 slots — at the 4th un-consumed publish the UI hits the degenerate
  bounded-T block (§11) and drops the frame. No reclaim occurs (`_lastConsumedSeq` static) → no UAF.
- **Worker result arrives after its node was unmounted / recycled:** `TargetGen` mismatch at dequeue →
  dropped. The decoded buffer is returned to `ArrayPool`. No stale upload.
- **Atlas eviction wants to evict a slot a clean span references:** impossible — the eviction liveness set
  is computed from the snapshot's command-stream intent (§4 R0b); referenced slots are pinned.
- **Forgotten epoch bump (split resource mutated without `Mutate()`):** caught by the independent
  content-byte oracle (hash of realization backing bytes) in CI fault-injection, and by the render-local
  epoch comparison degrading to "redraw-not-corrupt" (worst case a stale-pixel frame, CI-caught, never a
  crash) — `hardened-v1-plan.md` §3 ledger.
- **Bounds-move-without-PaintDirty:** the `CleanSpanWitness` records a baked-geometry hash and the
  validator recomputes dest rects from current `Bounds[]/WorldTransform[]` — a span whose device-space
  geometry moved is re-recorded even if its handle/epoch are unchanged (owned by Scene §5.4; this
  subsystem ensures the validation runs render-local at §4 R1).
- **Device-lost during recovery (double fault):** the recovery executor retries with the next adapter →
  WARP; if WARP also fails, clean fatal exception (not corruption). SceneStore intact.
- **Publisher slot picker cannot find a free slot:** unreachable with 3 slots and <=2 occupied; an
  `FGGUARD` assert fires if it ever does (a logic bug, not a race).
- **`Channel<seq>` write fails (full):** benign — DropOldest means the latest seq is what matters and the
  render thread re-reads `_publishedIdx` on its next loop regardless of the channel.

---

## 17. Cross-platform (macOS) boundary

The seam is **almost entirely portable.** `SceneFramePublisher`, `SnapshotColumns`, `QuarantineLedger`,
`ThreadGuard`, `DrawListArenaRing`, `ReconcileSlicer`, `WorkerPool`, the present-ack and device-lost
*protocol* are pure C# over POD and Volatile — they live in `FluentGpu.Hosting`/`FluentGpu.Render` and
recompile unchanged on macOS.

What changes below the seam (leaf-only):
- **GPU fence / deferred-delete ring / retire-fence handshake:** D3D12 `ID3D12Fence` →
  Metal `MTLSharedEvent` / `MTLCommandBuffer` completion handler. The *handshake shape* (stage on consume
  index + GPU completion, ordered Dispose) is identical; only the fence primitive differs.
- **Present-tree + hole-punch:** DComp multi-visual → CoreAnimation `CALayer` tree with a
  `CAMetalLayer` sibling for video. `IVideoPresenter` is the seam; the render-thread placement call is the
  same.
- **Device-lost:** DXGI `DEVICE_REMOVED` + `RegisterWaitForSingleObject` → Metal device-removal
  notification (`MTLDeviceNotificationHandler`). The render-thread-confined recovery + re-realize-from-CPU
  invariant is identical.
- **Render thread affinity:** `Thread` + name + (Windows) `SetThreadDescription` / quality-of-service →
  macOS QoS class `USER_INTERACTIVE`. Same `Thread` API.
- **Worker pool:** fully portable (owned `Thread`s).

The macOS port inherits the entire confinement table and the one lock-free handshake unchanged. There is
**no managed TSan on either platform** — the MANAGED-sampled caveat (§0) is cross-platform.

---

## 18. Test ledger (what makes the MANAGED surface trustworthy)

| Test | What it proves | Build |
|---|---|---|
| `Render_NeverObserves_RecycledSlot` | pause render 3+ publishes; assert no slot reclaimed until `_lastConsumedSeq` advances; assert in-flight snapshot handles fail `IsLive` after free | FGGUARD |
| `ConcurrentRecord_MatchesSingleThreadedGolden` | 10^6-frame schedule-fuzz; render-thread output **byte-identical** to the single-thread golden | FGGUARD |
| `seam.race` soak (SPIKE) | **sweeps** channel-cap + reader-stall as fuzz params; ThreadGuard + QuarantineLedger deterministic-throw stay silent; nightly streak required before flipping quarantine 0→derived | FGGUARD, nightly |
| `Publisher_HappensBefore` | inject a delay between the column store and the `_publishedIdx` release; assert the acquirer never reads a torn column (stress + relacy-style schedule enumeration where feasible) | FGGUARD |
| `RetireFence_BothFences` | free a split resource at seq p with GPU work in flight; assert `Dispose` happens only after `_lastConsumedSeq > p` AND the keyed fence completes | FGGUARD |
| `DeviceLost_Rendezvous` | inject `DEVICE_REMOVED` on the render thread mid-frame; assert UI pauses publish, render re-realizes from CPU, no `ComPtr` touched off the render thread, tree intact | FGGUARD |
| `DiscardRestart_MatchesSingleThreadedGolden` (P4) | inject a higher-lane preemption at **every unit boundary** of phase 5; assert (a) `AssertNotMidReconcile` never throws (no live-SoA write mid-pass), (b) reserved-but-discarded slots are returned without quarantine, (c) the final published `SceneFrame` is **byte-identical** to the un-interrupted single-pass golden | FGGUARD |
| `CarryForward_EffectGenStamp` (P5) | enqueue an effect in a carried-forward partial pass, force the owner to re-render in N+1's completion; assert the straddled `EffectRef` is gen-skipped at drain, its `PendingCleanup` still ran, and the fresh `EffectRef` ran exactly once (no double-run, no stale-state run); assert FlushLayout/FlushPassive ran **only** after a `Complete` reconcile | FGGUARD |
| `ExternalStore_NoTear` (P3) | two consumers of one `IExternalStore`; mutate the store's `Version` between a sliced pass's two unit boundaries; assert both consumers rendered the **same** frame-start snapshot, the pre-PUBLISH re-check tripped `AnyVersionMoved`, the frame demoted to a blocking single pass, and the published tree is internally consistent. Single-pass (unsliced) variant asserts the re-check is **skipped** (dormant cost) | FGGUARD |
| render-thread present-stall bench | sustained GPU stall; assert UI input latency stays bounded and quarantine is non-growing (drops frames, doesn't leak) | perf gate |

The honest line repeated for the record: these are **samples + a golden + schedule-fuzz**, not a proof.
The one lock-free fence's acquire/release correctness rests on review + the above corpus. We bought safety
back by shrinking the lock-free surface to exactly the publisher handshake (+ the MPSC worker ring), both
reusing patterns with long track records.

---

## 19. Build order (safety is never speculative)

This subsystem ships **single-thread-correct first** and flips parallelism only behind a green race gate
(`hardened-v1-plan.md` §6):

1. **Single-thread, behind the snapshot SHAPE — *with the no-mutation-before-PUBLISH invariant + the P3/P5
   contracts landed from day one*.** Build `SceneFramePublisher` / `SnapshotColumns` / `QuarantineLedger` and run
   them **single-threaded**: the UI thread both `Publish`es and `TryAcquire`s; `Quarantine = 0` logically. Land
   **(P5)** the drain-only-after-`Complete` rule + the `EffectRef` gen-stamp (§12.4), **(P3)** the `StoreReadLedger`
   capture + pre-PUBLISH tear re-check (§12bis — dormant-cost, but the *hook shape* and the ledger are present so
   nothing retrofits), and the `EnterReconcile`/`AssertNotMidReconcile` guard arming (§12.2) — even though slicing is
   off, the SoA mutators are gated now so the invariant is true before any interrupt exists. All CI gates green here,
   including `ExternalStore_NoTear` (single-pass variant) and `CarryForward_EffectGenStamp`.
2. **(COM hardening + validation spine land here — owned by other docs; this subsystem depends on them
   being green before any thread spawns.)**
3. **Turn on time-slicing + carry-forward, then DISCARD-AND-RESTART (P4), still single render-consumer.** Enable
   `ReconcileWorkLoop` slicing (§12.1) and the discard-restart interrupt (§12.2) keyed off the reconciler-hooks lane
   scheduler. This is where `DiscardRestart_MatchesSingleThreadedGolden` and the sliced variant of
   `ExternalStore_NoTear` must go green — both run before the render thread is even spawned, because P4/P3 are
   **UI-thread contracts**. (Discard-restart is correct here precisely because the backend burst is staged in scratch
   and nothing is observable across the seam yet.)
4. **Spawn the render thread; keep quarantine=0 via single-consumer.** Move record/batch/submit/present to
   the render thread reading the published snapshot; migrate `ComPtr` ownership to it; install the >=3
   render-private arenas and the retire-fence handshake for slot recycling. Run **with the render thread
   but no slot reuse in flight yet** (force-sync drain).
5. **Flip quarantine 0 → derived depth, under the race gate.** Only after `seam.race` (swept params) +
   `ConcurrentRecord_MatchesSingleThreadedGolden` are green for the required nightly streak. Add the
   present-stall bench.
6. **Off-thread tessellation + glyph raster** (quarantine >= 2 proven): copy-isolated worker arenas + the
   deferred-free slab ring + per-worker AllocScope.
7. **Off-thread reconcile (opt-in), Metal fence/present-tree.** Spike-gated, MANAGED, not default — inherits the
   §12.2 no-mutation-before-PUBLISH invariant verbatim (worker writes only its private `ReconcileScratch`).

> **The correct single-thread v1 is genuinely safer than the seam until snapshot lifetime, bounded
> backpressure, consume-gated quarantine, and the retire-fence are all landed and `seam.race` (swept) is
> green.** That is why we ship single-thread first.

---

## 20. Changed vs the original synthesis (amendments folded)

- **Quarantine is CONSUME-gated, not publish-gated.** The original reclaimed slots by publish count while
  the proof requires consume count — a real UAF under DropOldest coalescing. Now: reclaim only when
  `_lastConsumedSeq > freedSeq`; `Quarantine = RenderInFlightDepth + 1`, **compile-asserted**, never a
  magic `2`.
- **DrawList arenas are render-thread-PRIVATE and >= 3-deep.** The original let the UI thread swap/reset
  2-deep arenas while the render thread memcpy'd clean spans from the back arena — a torn-DrawList race.
  Now the render thread owns N >= 3 arenas and rotates them locally; the UI thread never touches one.
- **Both-directions-volatile publish.** The original published with a one-directional release. Now the UI
  thread `Volatile.Read`s `_consumeIdx` (acquire) before picking a free slot, so it can never overwrite the
  slot the render thread is reading.
- **`Channel<SceneFrame>` demoted to a cap-1 DropOldest WAKEUP signal**; the triple buffer is the data path
  and **slot recycling is the retire-fence handshake**, not the channel's drop callback.
- **Render-frame ordering invariant pinned: DRAIN → atlas-evict (bump epochs) → render-LOCAL epoch
  validation → record.** Eviction liveness is computed from the snapshot's command-stream intent; epoch
  comparison is render-thread-local (the recorded epoch lives in the render's own back arena), eliminating
  cross-thread epoch staleness.
- **Split-resource retire deferred behind BOTH fences, ordered** (consume index AND GPU fence) — closes the
  premature-GPU-free-across-the-seam window.
- **WorldTransform copy budget corrected to up-to-full-tree (`NodeCount × 24 B`) during scroll/transform
  animation**, not "0.1 ms damaged-only." `OQ-1` offers a subtree-scoped reduction.
- **Device-lost is a cross-thread rendezvous**: the OS wait-thread callback only `Volatile.Write`s a reason
  word + `RequestFrame()`; primary detection is the synchronous HRESULT; recovery is render-thread-confined
  and re-realizes from retained CPU state. Normal (not Weak) `GCHandle`.
- **Backpressure named**: DropOldest coalesce (normal) / bounded-T-block then drop-frame (degenerate,
  T = one vsync). `seam.race` **sweeps** channel-cap + reader-stall rather than hard-coding quarantine=2.
- **Off-thread tessellation/glyph-raster DESCOPED from the single-thread phase and sequenced behind the
  seam** (quarantine >= 2) — the original wrongly claimed they were safe at quarantine=0.
- **Time-sliced reconcile defaults to atomic-on-complete on the UI thread**; off-thread reconcile is
  opt-in/spike-gated/MANAGED.
- **INTERRUPTIBLE DISCARD-AND-RESTART reconcile (P4) is now CORE, not deferred.** The §12.1 base mode is joined by a
  fully-specified `ReconcileWorkLoop` that abandons an in-progress pass when a higher lane arrives — safe because the
  backend ops are staged in `ReconcileScratch` and nothing is observable before PUBLISH. Pinned with the
  no-mutation-before-PUBLISH invariant, the `AssertNotMidReconcile` guard, and a byte-identical discard-restart golden.
- **External-store consistency (P3) is now CORE**: `IExternalStore<TSnapshot>` (`Version` + by-value `GetSnapshot` +
  `Subscribe`), generalized from the proven `ISystemColors` Epoch shape; frame-start snapshot capture into a UI-private
  `StoreReadLedger`; a pre-PUBLISH tear re-check that demotes to a blocking single pass on a version-move-under-slicing.
  Dormant-cost in single-pass v1, correct the instant slicing flips on. No new lock-free surface (one volatile version
  word per store, the `ISystemColors` discipline).
- **Carry-forward effect/enqueue gen-stamp contract (P5) is now CORE**: drain-only-after-`Complete`; `EffectRef`
  gen-stamped with `RenderContext.Generation`; straddled/discarded effects gen-skipped at drain while cleanups still
  fire. A pure UI-thread contract — no fence added.
- **Multi-visual DComp present-tree + video hole-punch + present-ack** folded in from the WaveeMusic
  requirements; `IVideoPresenter`/`IBackdropSource`/`IImageCodec` thread-assignment pinned (decode→worker,
  upload/place→render).
- **Honesty preserved**: the one lock-free fence is MANAGED-sampled (no managed TSan); all guards are
  `[Conditional("FGGUARD")]`-erased from shipping AOT, so production safety == CI coverage. P3/P4/P5 add **zero** new
  lock-free surfaces — they are UI-thread sequencing + the existing one-volatile-word-per-store pattern.

---

## 21. Implemented from the gap analysis

This doc folds the following `core-fundamentals-gap-analysis.md` items **into core** (no v2 deferral):

| Gap | Was (gap analysis) | Now (this doc) | Where |
|---|---|---|---|
| **P3 — External-store consistency** (`useSyncExternalStore`-analog on `UseObservable`/`UseResource`) | "Specify-now; dormant in v1; latent the moment slicing flips on; painful to retrofit" | Full core design: `IExternalStore<TSnapshot>` `(Version, GetSnapshot, Subscribe)` generalized from the `ISystemColors` Epoch + by-value-snapshot shape; frame-start `StoreReadLedger` capture; **pre-PUBLISH tear re-check** demoting to a blocking single pass on version-move-under-slicing | §12bis (+ §12.3, phase map §14, build step 1/3, test `ExternalStore_NoTear`) |
| **P4 — Interruptible discard-and-restart reconcile** | "Defer feature; enforce precondition now" | Fully designed `ReconcileWorkLoop` work loop that abandons an in-progress pass on a higher-lane arrival; the **no-`ISceneBackend`-mutation-before-PUBLISH invariant** + `ThreadGuard.AssertNotMidReconcile` + a byte-identical discard-restart golden | §12.2 (+ phase map §14, build step 3, test `DiscardRestart_MatchesSingleThreadedGolden`) |
| **P5 — Carry-forward effect/enqueue gen-stamp consistency** | "Fold-soon (spec); the interaction is unspecified" | Pinned contract: **drain-only-after-`Complete`**; `EffectRef` gen-stamped with `RenderContext.Generation`; straddled/discarded effects gen-skipped while cleanups still fire; unmount cleanups staged in scratch (read "synchronously in the Complete burst") | §12.4 (+ phase map §14, build step 1, test `CarryForward_EffectGenStamp`) |

**Boundaries respected (referenced, not redesigned).** Lanes / `UseTransition` / `startTransition` / the phase-3
update queue / `RenderContext` generation / the `UseObservable`/`UseResource` *hook signatures* / `EffectScheduler` +
`EffectRef` *type* are **owned by `reconciler-hooks.md`** — this doc consumes `ILaneScheduler` read-only and pins only
the *seam invariants* (work-loop purity, drain timing, snapshot/re-check placement). `ISystemColors` and any
`IExternalStore` backing are PAL/theming seams. The `ReconcileScratch`/keyed-LIS structure and `ISceneBackend` mutator
set are owned by Scene/Reconciler; this doc pins only that they are staged, not live, until `Complete`.
