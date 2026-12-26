# `DuneNetworking` — Modular Implementation & Verification Plan

**Document ID:** `DUNE-NET-PLAN`  
**Version:** `1.0.0`  
**Companion Spec:** [DUNE-NET-SPEC.md](../specs/DUNE-NET-SPEC.md)  
**Target Solution:** [DuneNetworking.sln](../../DuneNetworking.sln)  
**Prerequisite SDK:** `.NET 11` SDK (`net11.0`, C# 15) installed on build machine

---

## 1. Target Repository & Project Structure

```text
DuneNetworking/
├── DuneNetworking.sln
├── Directory.Build.props                # net11.0, Nullable, ImplicitUsings, TreatWarningsAsErrors, AllowUnsafeBlocks=false
├── docs/
│   ├── specs/
│   │   └── DUNE-NET-SPEC.md
│   └── plans/
│       └── DUNE-NET-PLAN.md
├── src/
│   └── DuneNetworking/
│       ├── DuneNetworking.csproj        # IsAotCompatible=true, InternalsVisibleTo Tests & Benchmarks
│       ├── Contracts/
│       │   ├── ConnectionHandle.cs
│       │   ├── ConnectionContext.cs
│       │   ├── FrameLease.cs
│       │   ├── ConnectResult.cs
│       │   ├── DisconnectReason.cs
│       │   ├── IFrameWriter.cs
│       │   ├── ITransportCallbacks.cs
│       │   ├── LengthPrefixWidth.cs
│       │   ├── ListenerOptions.cs
│       │   ├── NetworkHostOptions.cs
│       │   └── SendStatus.cs
│       ├── Buffers/
│       │   ├── PooledSlab.cs
│       │   ├── PinnedSlabPool.cs
│       │   ├── ReceiveSlabBuffer.cs
│       │   └── OutboundBipBuffer.cs
│       ├── Framing/
│       │   ├── FrameParseStatus.cs
│       │   └── LengthPrefixFramer.cs
│       ├── Connections/
│       │   ├── SocketGate.cs
│       │   ├── FreeSlotStack.cs
│       │   ├── ConnectionSlot.cs
│       │   └── ConnectionTable.cs
│       ├── Endpoints/
│       │   ├── TcpServerListener.cs
│       │   └── TcpClientDialer.cs
│       ├── Timeouts/
│       │   └── TimeoutReaper.cs
│       └── NetworkHost.cs
├── tests/
│   └── DuneNetworking.Tests/
│       ├── DuneNetworking.Tests.csproj  # xUnit + Microsoft.NET.Test.Sdk
│       ├── Contracts/
│       │   └── NetworkHostOptionsTests.cs
│       ├── Buffers/
│       │   ├── PinnedSlabPoolTests.cs
│       │   ├── PinnedSlabPoolOomTests.cs
│       │   ├── ReceiveSlabBufferTests.cs
│       │   └── OutboundBipBufferTests.cs
│       ├── Framing/
│       │   └── LengthPrefixFramerTests.cs
│       ├── Connections/
│       │   ├── SocketGateTests.cs
│       │   ├── ConnectionLifecycleTests.cs
│       │   └── BackpressurePauseResumeTests.cs
│       ├── Endpoints/
│       │   ├── TcpServerListenerTests.cs
│       │   └── TcpClientDialerTests.cs
│       ├── Timeouts/
│       │   └── TimeoutReaperTests.cs
│       └── Integration/
│           ├── ZeroAllocationGateTests.cs
│           └── ChaosSoakTests.cs
└── benchmarks/
    └── DuneNetworking.Benchmarks/
        ├── DuneNetworking.Benchmarks.csproj # BenchmarkDotNet (net11.0-compatible)
        ├── FramerBenchmarks.cs
        ├── BipBufferBenchmarks.cs
        └── LoopbackThroughputBenchmarks.cs
```

---

## 2. Phased Execution Plan

Every phase builds one isolated module, compiles with `0` warnings (`TreatWarningsAsErrors=true`), adheres to the **Dune Exception Standard** (`0` `try/catch` blocks on all hot paths and teardown paths), and passes its test gate before the next phase starts.

```mermaid
flowchart LR
    P0["Phase 0\nSkeleton & Contracts"] --> P1["Phase 1\nBuffers Module"]
    P1 --> P2["Phase 2\nFraming Module"]
    P2 --> P3["Phase 3\nSocketGate & Connections"]
    P3 --> P4["Phase 4\nEndpoints, Reaper & Host"]
    P4 --> P5["Phase 5\n0-Alloc Gate, Soak & AOT"]
```

---

### Phase 0 — Solution Skeleton & Public Contracts

**Goal:** Establish build properties, create all `.csproj` projects registered in `DuneNetworking.sln`, implement all public value types/interfaces/options validation, and verify `dotnet test`.

1. **Create `Directory.Build.props`:**
   - `TargetFramework`: `net11.0` (C# 15 default, no `preview` flag)
   - `Nullable`: `enable`, `ImplicitUsings`: `enable`, `TreatWarningsAsErrors`: `true`, `AllowUnsafeBlocks`: `false`.
2. **Create Projects & Register in `DuneNetworking.sln`:**
   - `src/DuneNetworking/DuneNetworking.csproj` (`<IsAotCompatible>true</IsAotCompatible>`, `InternalsVisibleTo` for `DuneNetworking.Tests` and `DuneNetworking.Benchmarks`).
   - `tests/DuneNetworking.Tests/DuneNetworking.Tests.csproj` (xUnit).
   - `benchmarks/DuneNetworking.Benchmarks/DuneNetworking.Benchmarks.csproj` (BenchmarkDotNet).
3. **Implement `Contracts/`:**
   - `ConnectionHandle` (`sizeof == 8`, `Generation == 0` invalid sentinel).
   - `ConnectionContext` (backed by `ConnectionSlot` reference with explicit `get`/`set` `Tag`), `FrameLease` (idempotent `Dispose()`), `LengthPrefixWidth`, `SendStatus`, `DisconnectReason`, `ConnectResult`.
   - `IFrameWriter` (compatible with `where TWriter : IFrameWriter, allows ref struct`) and `ITransportCallbacks` (`OnFrame(ConnectionContext, FrameLease)`).
   - `NetworkHostOptions` & `ListenerOptions` (`Backlog = 2048`, `MaxInFlightReceiveSlabs = 16`) with `ValidateAndNormalize()` resolving nullable derived defaults and enforcing `Environment.Is64BitProcess` + buffer bounds (`<= 16 MiB`).
4. **Phase 0 Exit Gate:**
   - `NetworkHostOptionsTests`: verifies derived defaults (e.g., `MaxConnections = 32` auto-clamps `PreAllocatedConnections = 32`; `HeaderWidth = OneByte` auto-defaults `MaxPayloadLength = 255`) and boundary throws for invalid sizes.
   - `dotnet test DuneNetworking.sln -c Release` passes with 0 warnings.

---

### Phase 1 — `Buffers` Module (`PooledSlab`, `PinnedSlabPool`, `ReceiveSlabBuffer`, `OutboundBipBuffer`)

**Goal:** Build and exhaustively unit-test the zero-copy POH memory circuits and ref-counted slab rotation in complete isolation from sockets.

1. **`PooledSlab` & `PinnedSlabPool`:**
   - Multi-slot POH super-block growth (`slicesPerBlock = Math.Max(1, TargetSuperBlockBytes / sliceBytes)`, capped to `MaxSlices`), pre-warming `preAllocatedCount` slices in constructor.
   - `PooledSlab.AsPinnedMemory(int subOffset, int count)` via `MemoryMarshal.CreateFromPinnedArray`.
   - Atomic `AddRef()` / `Release()` triggering pool return (`remaining == 0`) and owner backpressure wakeup (`remaining == 0` or `remaining == 1` when paused).
   - Thread-safe O(1) `TryRent` / `Return` with `DEBUG` double-return detection and cold-path `catch (OutOfMemoryException)` rollback inside `TryAllocateNextSuperBlockLocked()`.
2. **`ReceiveSlabBuffer`:**
   - `LeaseFrame(int headerBytes, int payloadBytes)` → mints `FrameLease` (`AddRef()`) and advances `_readOffset`.
   - `TryPrepareWriteMemory(int requiredFrameBytes, out Memory<byte> writeMemory, out bool poolExhausted)`:
     - Fast reset when drained & `_refCount == 1`.
     - Write-ahead in same slab even when external `FrameLease`s exist (`_refCount > 1`).
     - In-place tail compaction when `_refCount == 1`.
     - Slab rotation via `_recvPool` when `_refCount > 1` (bounded by `MaxInFlightReceiveSlabs`).
3. **`OutboundBipBuffer`:**
   - Region A `[_aStart .. _aEnd)`, in-flight marker `_inFlightEnd`, Region B `[0 .. _bEnd)`.
   - Non-mutating `TryReserve` (0-work rollback), `CommitWrite`, `AcquireSendChunk`, and `CompleteSend` handling partial writes and Region B → Region A promotion.
4. **Phase 1 Exit Gate (`Buffers/*Tests.cs`):**
   - **Pinning Zero-Alloc Test:** Call `slab.AsPinnedMemory(0, 1024).Pin()` and `SocketAsyncEventArgs.SetBuffer(memory)` 10,000 times and assert **`0` bytes** allocated.
   - **`ReceiveSlabBuffer` Lease & Rotation Tests:** Hold `FrameLease`s across multiple writes and slab rotations; assert held payload spans remain 100% intact across subsequent writes/rotations, slabs return to `_recvPool` the instant their last `FrameLease` is disposed, and `TryPrepareWriteMemory` always yields `Length > 0` across 100,000 randomized patterns.
   - **`OutboundBipBuffer` Randomized Fuzz Tests:** Fuzz 500,000 mixed variable-size reservations, rollbacks, partial `CompleteSend` completions, and Region A ↔ B wrap-arounds asserting exact byte-for-byte fidelity and zero overwrite of `[_aStart .. _inFlightEnd)`.

---

### Phase 2 — `Framing` Module (`LengthPrefixFramer`)

**Goal:** Build and test the socket-free `{1, 2, 4}`-byte LE framing parser, `FrameLease` minting, and Slowloris timestamp logic.

1. **`LengthPrefixFramer`:**
   - Parameterized by `LengthPrefixWidth` (`1`, `2`, `4`) and `maxPayloadLength`.
   - `TryReadFrame(ref ReceiveSlabBuffer buffer, out FrameLease lease, out int requiredBytes)` returning `FrameParseStatus` (`FrameReady`, `NeedMoreData`, `ProtocolError`).
   - Unsigned single-branch bounds check: `(uint)(payloadLen - 1) >= (uint)_maxPayloadLength`.
   - `UpdatePartialFrameClock(int unreadBytes, int framesDeliveredInBatch, long nowTicks, ref long partialFrameStartTicks)`.
2. **Phase 2 Exit Gate (`LengthPrefixFramerTests.cs`):**
   - All 3 header widths (`1`, `2`, `4` bytes LE), including `65,536+` byte payloads on `FourBytes`.
   - Trickle tests (`1 byte`, `7 bytes`, full batch at a time) verifying identical payloads, mutable `FrameLease.Payload` in-place modification safety, and slab return on `lease.Dispose()`.
   - Protocol error tests (`length == 0`, `length == maxPayloadLength + 1`, `0xFFFF_FFFF` overflow guard) and Slowloris clock non-reset tests.

---

### Phase 3 — `Connections` Module (`SocketGate`, `FreeSlotStack`, `ConnectionSlot`, `ConnectionTable`)

**Goal:** Implement lock-free `SocketGate`, full-duplex iterative receive/send loops (with isolated cold-path BCL boundary guards around synchronous socket throws), `FrameLease` handoff, cold-path TCP backpressure pause/resume, `Disconnect` / `DisconnectAfterFlush`, and strict lifecycle ordering.

1. **`SocketGate`:**
   - 32-bit atomic `_state` (`CloseRequestedBit | ActiveBorrowers`), `Reset`, `TryBorrow`, `Return`, `RequestClose`, single-winner `DisposeSocket`.
2. **`FreeSlotStack` & `ConnectionTable`:**
   - Pre-allocated `ConnectionSlot[MaxConnections]`, dual `PinnedSlabPool` (`_recvPool`, `_sendPool`), `FreeSlotStack` (`0 .. MaxConnections - 1`), monotonic `HighWaterSlotIndex`, `ActiveSlotCount`, `ActiveFlushingCount`.
3. **`ConnectionSlot`:**
   - Reusable `_recvSaea`, `_sendSaea`, `RecvContinuationWorkItem`, `SendContinuationWorkItem`.
   - `TryActivate`: dual slab rent + partial-rent rollback, publish `CloseMode.Open` last, invoke `OnConnected`, start `RunReceiveLoop`.
   - `RunReceiveLoop` + `ProcessReceiveCompletion`: top-of-completion `CloseMode != Open` guard, `SocketGate.TryBorrow` + call-frame `+1` `_activeIoOps` (isolated cold-path sync-throw boundary), cold-path `_backpressureLock` pause/resume with store-load fence, `RemoteClosed` flush-on-FIN.
   - `TrySend<TWriter>` (`allows ref struct`) & `SpanFrameWriter`: `_sendLock` serialization into `OutboundBipBuffer`, outside-lock `IssueSendLoop` via `SocketGate` (isolated cold-path sync-throw boundary, full-duplex!), `BytesTransferred <= 0` error guard, `_socketGate.RequestClose(graceful: true)` on flush drain (`Socket.Shutdown(SocketShutdown.Send)` before `Dispose()`).
   - `Disconnect` (`Flushing → Aborted` reason overwrite for `FlushTimeout`/`TransportError`/`HostShutdown`), `DisconnectAfterFlush`, and `FinalizeSlot` (`OnDisconnected` with valid `ctx.Tag` / `TryGetTag`, then clear `Tag` and advance `_generation` before returning slot to `FreeSlotStack`).
4. **Phase 3 Exit Gate (`SocketGateTests.cs`, `ConnectionLifecycleTests.cs`, `BackpressurePauseResumeTests.cs`):**
   - **`SocketGate` 16-Thread Hammer Test:** 1,000,000 concurrent `TryBorrow`/`Return`/`RequestClose` races verifying `Dispose` fires **exactly once**, zero borrows succeed after dispose, and zero disposes overlap active borrows.
   - **Ordering & Teardown Race Stress Test:** 200 concurrent loopback connections exchanging full-duplex bursts while external threads hammer `TrySend`, `Disconnect`, and `DisconnectAfterFlush`; assert `0` `ObjectDisposedException`s, `OnConnected == 1`, `OnDisconnected == 1`, `ctx.Tag` intact in `OnDisconnected`, and deferred `FrameLease`s remain readable even after `ConnectionSlot` recycles.
   - **`DisconnectAfterFlush` Verification:** Queue `64 KiB` of frames inside `OnFrame` and call `DisconnectAfterFlush()`; assert peer receives 100% of `64 KiB` + clean TCP FIN (`0`-byte read) with zero `Task.Delay` hacks.
   - **`PinnedSlabPoolOomTests.cs`:** Deterministic super-block OOM tests proving clean `TryRent` recovery, `RecvPool`/`SendPool` activation rollback with `0` leaks, and receive-rotation pause/resume with no infinite spin.
   - **Backpressure Pause/Resume Test:** Set `MaxInFlightReceiveSlabs = 2` (and also test `= 1`), hold `FrameLease`s without disposing until `ReceiveLoop` pauses, verify TCP pauses without dropping frames or killing via Slowloris, then dispose `FrameLease`s and verify automatic resume & 100% frame delivery; also test `Disconnect()` while paused releases cleanly with `0` leaked slabs.

---

### Phase 4 — `Endpoints`, `TimeoutReaper` & `NetworkHost` Facade

**Goal:** Assemble the complete `NetworkHost` with pre-bound `TcpServerListener`, `SocketGate`-backed `TcpClientDialer`, generation-verified `TimeoutReaper`, and deterministic `ShutdownAsync` / `DisposeAsync`.

1. **`TcpServerListener`:**
   - Pre-bound construction (`Listening → Stopping → Stopped`), `Backlog = 2048` default, cross-OS bind options (`ExclusiveAddressUse` on Windows, `SO_REUSEADDR` on Unix, `DualMode` on `IPv6Any`), `NoDelay`/`ReceiveBufferSize`/`SendBufferSize` configured on listen socket before `Bind()`, `SocketGate`-guarded parallel accept workers, non-blocking backoff timer on transient errors.
2. **`TcpClientDialer`:**
   - `IPEndPoint` / IP-literal fast path (`0` DNS, `0` `try/catch`), isolated `Dns.GetHostAddressesAsync` `SocketException` boundary for hostnames, single-winner `SocketGate` timeout + cancellation race.
3. **`TimeoutReaper` & `NetworkHost`:**
   - Generation-verified lock-free scan (`gen → state/timestamps → re-verify gen → Disconnect(handle, reason)`), skipping idle/partial checks on paused slots and checking flush deadlines strictly on `Flushing` slots.
4. **Phase 4 Exit Gate (`Endpoints/*Tests.cs`, `TimeoutReaperTests.cs`):**
   - Ephemeral port listen + 100 parallel `ConnectAsync` dials + bidirectional echo + `ShutdownAsync` (assert `ActiveConnectionCount == 0` and all slabs returned to `_recvPool` & `_sendPool`).
   - Max-capacity rejection (`MaxConnections = 4`, 8 concurrent clients) and dial timeout/cancellation tests.
   - Reaper precision tests: Slowloris raw socket → `PartialFrameTimeout`; silent socket → `IdleTimeout`; stalled `DisconnectAfterFlush` → `FlushTimeout` (NOT misreported as `LocalDisconnect`!); paused slot → NOT falsely reaped as `PartialFrameTimeout`.

---

### Phase 5 — Zero-Allocation Gate, Chaos Soak, NativeAOT & Benchmarks

**Goal:** Prove headline performance, zero steady-state allocations, NativeAOT compatibility, and stability under adversarial chaos.

1. **Deterministic Zero-Allocation Gate (`ZeroAllocationGateTests.cs`):**
   - Establish loopback connection, warm up 1,000 frames, then send and receive **100,000 frames** utilizing `IFrameWriter` (`ref struct`) and cross-thread `FrameLease` handoff; assert steady-state managed heap allocations equal **`0` bytes**.
2. **Chaos Soak Test (`ChaosSoakTests.cs`):**
   - Mix high-rate full-duplex peers, delayed-consumer `FrameLease` peers (triggering slab rotation & backpressure pause/resume), Slowloris partial-frame peers, malformed-header peers, abrupt `RST` disconnectors, and `DisconnectAfterFlush` peers concurrently; assert zero unhandled exceptions, zero deadlocks, `ActiveConnectionCount == 0`, and `FreeCount == AllocatedCount` on both `_recvPool` and `_sendPool`.
3. **NativeAOT Publish Smoke Gate:**
   - Publish a self-contained NativeAOT loopback smoke test (`dotnet publish -c Release -r linux-x64 /p:PublishAot=true`) verifying zero trim/AOT warnings.
4. **BenchmarkDotNet Baseline (`DuneNetworking.Benchmarks`):**
   - `FramerBenchmarks`: frames/sec & `0 B` alloc across `1`, `2`, and `4`-byte headers.
   - `BipBufferBenchmarks`: reserve/commit/coalesce throughput.
   - `LoopbackThroughputBenchmarks`: single-connection RTT latency (p50/p99) and multi-connection aggregate frames/sec & GiB/sec.
