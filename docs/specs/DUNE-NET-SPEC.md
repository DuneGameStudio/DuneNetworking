# `DuneNetworking` — Architectural & Functional Specification

**Document ID:** `DUNE-NET-SPEC`  
**Version:** `1.0.0` (Lock-Free `SocketGate` + Zero-Copy `FrameLease` Architecture)  
**Target Framework:** `net11.0` (C# 15, 64-bit only, NativeAOT-compatible)  
**Scope:** Standalone Zero-Copy Length-Prefix Framing TCP Transport

---

## 1. Purpose, Core Principles & Scope Boundary

`DuneNetworking` is an ultra-low-latency, zero-steady-state-allocation, zero-copy length-prefix framing TCP transport library for 64-bit `.NET 11`. It handles raw TCP connection lifecycle, pinned slab buffering, `{1, 2, 4}`-byte little-endian length-prefix framing, zero-copy cross-thread frame handoff (`FrameLease`), outbound burst coalescing, graceful flush-close, and connection timeouts.

### 1.1 Non-Negotiable Engineering Invariants

1. **64-Bit Process Only & `.NET 11` / C# 15 Baseline:** Targets `net11.0` (`LangVersion` default C# 15, `IsAotCompatible = true`, `TreatWarningsAsErrors = true`, no Unity compatibility constraints). `NetworkHost` fails fast in its constructor with `PlatformNotSupportedException` if `!Environment.Is64BitProcess`, guaranteeing native 64-bit atomic timestamp reads/writes (`Volatile.Read(ref long)`).
2. **100% Pure Managed C# (Zero OS Virtual-Memory P/Invoke):** Uses Pin-On-Heap (POH) super-block slabs (`GC.AllocateUninitializedArray<byte>(..., pinned: true)`) and pre-pinned `Memory<byte>` views (`MemoryMarshal.CreateFromPinnedArray`). Works identically on Linux, Windows, macOS, and containers with zero platform-specific `VirtualAlloc2` / `memfd_create` / `mach_vm_remap` code and zero `GCHandle` table churn.
3. **Zero Steady-State Heap Allocations (`0 B / frame`):** Every `ConnectionSlot`, `SocketAsyncEventArgs` (`_recvSaea`, `_sendSaea`), `IThreadPoolWorkItem` (`_recvContinuation`, `_sendContinuation`), and `PooledSlab` header is pre-allocated. Outbound serialization uses a generic `allows ref struct` `IFrameWriter` seam with zero boxing and zero delegates.
4. **Zero User-Space Frame Copies & Full-Duplex Concurrency:**
   - **Outbound (`0` copies):** Callers serialize directly into the connection's pinned `OutboundBipBuffer` under `_sendLock`; concurrent/burst writes coalesce automatically into single `SendAsync` syscalls.
   - **Inbound (`0` copies, safe cross-thread handoff):** `LengthPrefixFramer` slices complete frames directly out of the pinned `PooledSlab` and delivers a ref-counted mutable `FrameLease` (`16 B` struct). Consumers may process frames inline or hand `FrameLease` to another execution thread with **0 payload copies**; `ReceiveLoop` writes strictly ahead into unused slab space or rotates to a fresh slab on demand.
   - **Full-duplex I/O:** Receive and send syscalls never share a lock (`SocketGate` is lock-free atomic).
5. **The Dune Exception Standard:**
   - **Zero `try/catch` for internal state, concurrency, or control flow.** Every lifecycle race (`Socket` close vs I/O, slot recycling, timeout reaping, backpressure) is eliminated structurally via atomic ownership (`SocketGate`, `_activeIoOps`, generation checks, `Try*` returns). Isolated cold-path BCL boundary `catch` blocks are restricted strictly to non-`Try*` BCL APIs (`GC.AllocateUninitializedArray`, `Dns.GetHostAddressesAsync`, and synchronous `Socket` boundary calls).
   - **Narrow boundary adapters ONLY for `.NET` BCL APIs with no `Try*` variant:** `IPEndPoint` and IP literals bypass DNS completely (`0` `try/catch`). Only `Dns.GetHostAddressesAsync` (for DNS hostnames in `TcpClientDialer`), `Socket.Shutdown(SocketShutdown.Send)` (graceful flush close in `SocketGate` before `Dispose()`, required on Linux because `Socket.Dispose()` with a parked `ReceiveAsync` forces `SO_LINGER(1,0)` RST), and cold-path `PinnedSlabPool.TryAllocateNextSuperBlockLocked` (`catch (OutOfMemoryException)` around `GC.AllocateUninitializedArray` so pool exhaustion rejects/pauses cleanly instead of crashing the host) isolate a single-call `catch`.
   - **Startup errors fail fast:** Invalid options or `Bind`/`Listen` errors (`SocketException`) propagate directly to the caller while cleaning up any local unbound `Socket` deterministically (`using`/ownership transfer, no `catch`).
   - **`ITransportCallbacks` contract:** `DuneNetworking` invokes transport callbacks without `try/catch`; implementations must not throw and should hand `FrameLease` off to their own execution model if running untrusted application logic.

### 1.2 Scope Boundary (Bring Your Own Execution Model & Protocol)

| Owned by `DuneNetworking` | Out of Scope (Owned by Your Application / Runtime) |
| :--- | :--- |
| TCP listen/accept & async client dial | Packet types, IDs, and message schemas |
| Dual POH `PinnedSlabPool` (`_recvPool`, `_sendPool`), `ReceiveSlabBuffer`, `OutboundBipBuffer` | Field serialization format |
| `{1, 2, 4}`-byte LE plaintext length-prefix framing & ref-counted `FrameLease` | Threading model, worker pools, dispatchers, or game-loop queues |
| Lock-free `SocketGate`, ABA-safe `ConnectionHandle`, & `Slot.Tag` | Payload encryption, authentication, and handshakes |
| `Disconnect` (abortive), `DisconnectAfterFlush` (graceful drain), & cold-path TCP backpressure | Groups/rooms, broadcast policies, and request/response correlation |
| Shared `TimeoutReaper` (Slowloris, inbound idle, flush-close) | Automatic reconnection policies and application heartbeats |

---

## 2. Architecture & Internal Modules

`DuneNetworking` is organized into **five small, isolated internal modules** behind a single public facade (`NetworkHost`):

```mermaid
flowchart TD
    Host["NetworkHost (Public Facade)"]
    Endpoints["Endpoints Module\nTcpServerListener & TcpClientDialer"]
    Timeouts["Timeouts Module\nTimeoutReaper"]
    Conn["Connections Module\nSocketGate, ConnectionTable & ConnectionSlot"]
    Framing["Framing Module\nLengthPrefixFramer (1 / 2 / 4 B LE)"]
    Buffers["Buffers Module\nPinnedSlabPool, PooledSlab, ReceiveSlabBuffer, OutboundBipBuffer"]

    Host --> Endpoints
    Host --> Timeouts
    Host --> Conn
    Endpoints --> Conn
    Timeouts --> Conn
    Conn --> Framing
    Conn --> Buffers
```

| Module / Namespace | Responsibility | Dependencies |
| :--- | :--- | :--- |
| `DuneNetworking` | Public contracts (`NetworkHost`, `ConnectionHandle`, `ConnectionContext`, `FrameLease`, `IFrameWriter`, `ITransportCallbacks`, options & status enums). | All internal modules |
| `DuneNetworking.Buffers` | Multi-slot POH super-block allocator (`PinnedSlabPool`, ref-counted `PooledSlab`), rotating/compacting `ReceiveSlabBuffer`, and 2-region coalescing `OutboundBipBuffer`. | BCL only (`0` socket dependencies) |
| `DuneNetworking.Framing` | Socket-free `LengthPrefixFramer` supporting `{1, 2, 4}`-byte LE headers, bounds validation, and single-clock Slowloris tracking. | BCL only (`0` socket dependencies) |
| `DuneNetworking.Connections` | Lock-free `SocketGate`, pre-allocated `ConnectionTable`, `FreeSlotStack`, and `ConnectionSlot` owning iterative SAEA receive/send loops, `_activeIoOps` lifecycle, and cold-path backpressure. | `Buffers`, `Framing` |
| `DuneNetworking.Endpoints` | Cross-OS pre-bound `TcpServerListener` (parallel iterative accepts + timer backoff) and `TcpClientDialer` (IP-literal fast path + async DNS + timeout), both backed by `SocketGate`. | `Connections` |
| `DuneNetworking.Timeouts` | Single-timer `TimeoutReaper` scanning up to `HighWaterSlotIndex` with generation-verified lock-free reads for Slowloris, inbound idle, and flush-close deadlines. | `Connections` |

---

## 3. Public API Surface & Contracts

### 3.1 Core Value Types & Enums

```csharp
namespace DuneNetworking;

/// <summary>Width in bytes of the little-endian plaintext length-prefix header.</summary>
public enum LengthPrefixWidth : byte
{
    OneByte   = 1, // MaxPayloadLength: 1 .. 255
    TwoBytes  = 2, // MaxPayloadLength: 1 .. 65,535 (Default)
    FourBytes = 4, // MaxPayloadLength: 1 .. ReceiveBufferBytes - 4
}

/// <summary>
/// 8-byte ABA-safe connection identifier. Generation == 0 is always invalid.
/// </summary>
public readonly record struct ConnectionHandle(int SlotIndex, uint Generation)
{
    public static ConnectionHandle Invalid => default;
    public bool IsValid => Generation != 0;
}

/// <summary>
/// Zero-allocation context passed synchronously to ITransportCallbacks.
/// Holds a reference to the backing ConnectionSlot so Tag reads/writes directly in O(1)
/// with generation safety (valid during OnConnected, OnFrame, and OnDisconnected).
/// </summary>
public readonly struct ConnectionContext
{
    private readonly ConnectionSlot _slot;

    public ConnectionHandle Handle { get; }
    public EndPoint? RemoteEndPoint { get; }

    public object? Tag
    {
        get => _slot.GetTag(Handle.Generation);
        set => _slot.SetTag(Handle.Generation, value);
    }
}

/// <summary>
/// Zero-allocation, ref-counted view of a complete framed payload inside a pinned POH slab.
/// Safe to mutate in-place (e.g., AEAD decryption) and safe to pass across threads.
/// Caller MUST invoke Dispose() exactly once when finished so the slab returns to PinnedSlabPool.
/// </summary>
public struct FrameLease : IDisposable
{
    private PooledSlab? _slab;
    private readonly int _offset;
    private readonly int _length;

    public readonly int Length => _length;
    public readonly bool IsEmpty => _slab is null || _length == 0;
    public readonly Span<byte> Payload => _slab is not null ? _slab.GetSpan(_offset, _length) : Span<byte>.Empty;

    /// <summary>Idempotent release: clears local slab reference and decrements PooledSlab ref-count.</summary>
    public void Dispose()
    {
        PooledSlab? slab = _slab;
        _slab = null;
        slab?.Release();
    }
}

public enum SendStatus : byte
{
    Queued              = 0, // Serialized into OutboundBipBuffer and scheduled/coalesced for SendAsync
    Closed              = 1, // Stale handle, closed connection, or DisconnectAfterFlush already initiated
    BufferFull          = 2, // OutboundBipBuffer lacks contiguous space for headerSize + maxPayloadLength
    InvalidLength       = 3, // maxPayloadLength <= 0
    TooLarge            = 4, // maxPayloadLength > Options.MaxPayloadLength
    InvalidWriterLength = 5, // IFrameWriter.Write returned < 1 or > maxPayloadLength (rolled back)
}

public enum DisconnectReason : byte
{
    None             = 0,
    RemoteClosed     = 1, // Peer sent TCP FIN (0-byte read)
    LocalDisconnect  = 2, // Application called Disconnect or DisconnectAfterFlush
    TransportError   = 3, // OS SocketError on ReceiveAsync or SendAsync (or 0-byte SendAsync)
    ProtocolError    = 4, // Frame length == 0, length > MaxPayloadLength, truncated frame at EOF, or application protocol violation
    PartialFrameTimeout = 5, // Slowloris defense triggered by TimeoutReaper
    IdleTimeout      = 6, // Inbound idle deadline exceeded
    FlushTimeout     = 7, // DisconnectAfterFlush failed to drain before FlushCloseTimeout
    SendBackpressure = 8, // Reserved for application-level slow-peer backpressure disconnects
    HostShutdown     = 9, // NetworkHost.DisposeAsync / ShutdownAsync aborted remaining connections
}

public readonly record struct ConnectResult(
    ConnectionHandle Handle,
    SocketError SocketError,
    bool TimedOut = false,
    bool CapacityExceeded = false)
{
    public bool IsSuccess => Handle.IsValid;
}
```

### 3.2 Zero-Copy Send & Receive Interfaces

```csharp
namespace DuneNetworking;

/// <summary>
/// Zero-copy outbound frame serializer. Compatible with stack-only ref structs.
/// Executes inside ConnectionSlot._sendLock: MUST perform pure in-memory serialization/encryption
/// only (no blocking I/O, no awaits, and no re-entrant calls to TrySend/Disconnect on the same slot).
/// </summary>
public interface IFrameWriter
{
    /// <summary>
    /// Writes payload bytes directly into the pinned send buffer slice (length == maxPayloadLength).
    /// Returns actual bytes written in [1 .. maxPayloadLength], or <= 0 to abort and roll back.
    /// </summary>
    int Write(scoped Span<byte> destination);
}

/// <summary>
/// Synchronous, zero-allocation transport event sink.
/// Per-connection ordering guarantee on the I/O thread: OnConnected -> OnFrame (0..N) -> OnDisconnected,
/// strictly sequential and non-overlapping for any single ConnectionHandle.
/// Implementations MUST NOT throw.
/// </summary>
public interface ITransportCallbacks
{
    /// <summary>
    /// Invoked synchronously after slot activation and BEFORE the first ReceiveAsync is armed.
    /// Safe to set ctx.Tag, call TrySend, or call Disconnect/DisconnectAfterFlush.
    /// </summary>
    void OnConnected(ConnectionContext ctx);

    /// <summary>
    /// Invoked synchronously on the I/O completion thread for each complete frame.
    /// Ownership of lease transfers to the callee: callee may process inline and Dispose() immediately,
    /// OR decrypt in-place and transfer lease to a user execution queue to Dispose() on another thread.
    /// </summary>
    void OnFrame(ConnectionContext ctx, FrameLease lease);

    /// <summary>
    /// Invoked exactly once per activated connection after both ReceiveLoop and SendLoop have exited.
    /// ctx.Tag and TryGetTag(ctx.Handle) remain valid throughout OnDisconnected; Tag is cleared and
    /// slot Generation advances immediately after OnDisconnected returns.
    /// </summary>
    void OnDisconnected(ConnectionContext ctx, DisconnectReason reason);
}
```

### 3.3 Options & `NetworkHost` Facade

```csharp
namespace DuneNetworking;

public sealed class NetworkHostOptions
{
    public int MaxConnections { get; init; } = 4_096;
    public int? PreAllocatedConnections { get; init; } // Defaults to Math.Min(256, MaxConnections)

    public LengthPrefixWidth HeaderWidth { get; init; } = LengthPrefixWidth.TwoBytes;
    public int? MaxPayloadLength { get; init; }        // Defaults to 65_535 (or 255 for OneByte), clamped to ReceiveBufferBytes - (int)HeaderWidth

    public int ReceiveBufferBytes { get; init; } = 131_072; // 128 KiB per slab
    public int SendBufferBytes { get; init; } = 131_072;    // 128 KiB per active connection
    public int? MinReceiveTailBytes { get; init; }          // Defaults to Math.Min(4_096, ReceiveBufferBytes / 4)
    public int MaxInFlightReceiveSlabs { get; init; } = 16; // 2 MiB buffered/conn before TCP backpressure pause

    public int InlineCompletionsBudget { get; init; } = 16;
    public bool TcpNoDelay { get; init; } = true;
    public int SocketReceiveBufferBytes { get; init; } = 0; // 0 = OS default
    public int SocketSendBufferBytes { get; init; } = 0;    // 0 = OS default

    public TimeSpan ReaperInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan PartialFrameTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.Zero; // Inbound-only; 0 = disabled
    public TimeSpan FlushCloseTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

public sealed class ListenerOptions
{
    public int Backlog { get; init; } = 2_048; // Measured elimination of SYN drops / retransmits under 20k-100k bursts
    public int? AcceptConcurrency { get; init; } // Defaults to Math.Clamp(Environment.ProcessorCount / 2, 2, 8)
    public bool DualMode { get; init; } = true;  // Applied when binding IPAddress.IPv6Any
}

public sealed class NetworkHost : IAsyncDisposable, IDisposable
{
    public NetworkHost(NetworkHostOptions options, ITransportCallbacks callbacks);

    public NetworkHostOptions Options { get; }
    public int ActiveConnectionCount { get; }

    public TcpServerListener StartListener(IPEndPoint bindEndPoint, ListenerOptions? options = null);

    public Task<ConnectResult> ConnectAsync(
        EndPoint remoteEndPoint,
        TimeSpan connectTimeout = default,
        object? initialTag = null,
        CancellationToken cancellationToken = default);

    public SendStatus TrySend<TWriter>(
        ConnectionHandle handle,
        int maxPayloadLength,
        ref TWriter writer)
        where TWriter : IFrameWriter, allows ref struct;

    public SendStatus TrySend(ConnectionHandle handle, ReadOnlySpan<byte> payload);

    public bool TryGetTag(ConnectionHandle handle, out object? tag);
    public bool TrySetTag(ConnectionHandle handle, object? tag);

    public bool Disconnect(
        ConnectionHandle handle,
        DisconnectReason reason = DisconnectReason.LocalDisconnect);

    public bool DisconnectAfterFlush(
        ConnectionHandle handle,
        DisconnectReason reason = DisconnectReason.LocalDisconnect);

    public Task ShutdownAsync(CancellationToken cancellationToken = default);
    public ValueTask DisposeAsync();
    public void Dispose();
}
```

---

## 4. Module-by-Module Internal Circuits & Invariants

### 4.1 `Buffers` Module

#### 4.1.1 Dual `PinnedSlabPool` & Ref-Counted `PooledSlab`
- **Two Dedicated Pools:** `ConnectionTable` owns two independent `PinnedSlabPool` instances:
  - `_recvPool` (slice size = `ReceiveBufferBytes`, max capacity = `checked((long)MaxConnections * MaxInFlightReceiveSlabs)` capped to `int.MaxValue`, lazily growing on demand in ~`8 MiB` POH super-blocks so a connection below `MaxInFlightReceiveSlabs` never stalls on global exhaustion).
  - `_sendPool` (slice size = `SendBufferBytes`, max capacity = `MaxConnections`).
- **Super-Block Allocation:** `slicesPerBlock = Math.Max(1, TargetSuperBlockBytes / sliceBytes)` (`TargetSuperBlockBytes = 8 * 1024 * 1024`), clamped to remaining pool capacity. Allocates `GC.AllocateUninitializedArray<byte>(slicesPerBlock * sliceBytes, pinned: true)` and pre-allocates the `slicesPerBlock` `PooledSlab` headers once when the block is created (`0` steady-state allocations).
- **`PooledSlab`:**
  - Holds `byte[] Array`, `int BaseOffset`, `int Capacity`, `PinnedSlabPool _pool`, `int _refCount`, and optional receive-owner binding (`ConnectionSlot? _ownerSlot`, `uint _ownerGeneration`).
  - `Memory<byte> AsPinnedMemory(int subOffset, int count) => MemoryMarshal.CreateFromPinnedArray(Array, BaseOffset + subOffset, count);` (**0 `GCHandle` allocations** when passed to `SocketAsyncEventArgs.SetBuffer`).
  - `Span<byte> GetSpan(int subOffset, int count) => Array.AsSpan(BaseOffset + subOffset, count);`
  - **`AddRef()` / `Release()`:**
    - `Acquire(ConnectionSlot? ownerSlot, uint ownerGen)` sets `_ownerSlot`, `_ownerGeneration`, and `Volatile.Write(ref _refCount, 1)`.
    - `AddRef()` increments `_refCount` atomically (`Interlocked.Increment`) when minting a `FrameLease`.
    - `Release()` decrements `_refCount`:
      - If `remaining == 0`: captures `(ownerSlot, ownerGen)`, clears `_ownerSlot = null`, returns `this` to `_pool`, and calls `ownerSlot?.OnSlabFreed(ownerGen)`.
      - If `remaining == 1`: fast-path checks `ownerSlot != null && Volatile.Read(ref ownerSlot._isRecvPaused) != 0`; if paused (e.g., `MaxInFlightReceiveSlabs == 1`), calls `ownerSlot.TryResumeReceive(ownerGen)`.
- **Thread-Safe O(1) Rent/Return:** Guarded by `System.Threading.Lock`, backed by a `PooledSlab[]` free stack and a `DEBUG` double-return guard. `TryAllocateNextSuperBlockLocked()` wraps cold-path `GC.AllocateUninitializedArray` in an isolated `catch (OutOfMemoryException)` (rolling back `_freeTop` and `_allocatedCount` and returning `false`) so pool growth exhaustion rejects new connections or pauses receive rotation cleanly instead of crashing the process. Partial-rent failure in `TryActivate` rolls back cleanly (`_recvPool` slab released if `_sendPool` rent fails).

#### 4.1.2 `ReceiveSlabBuffer` (Zero-Copy Rotating & Compacting Receiver)
- **State:** `PooledSlab? _currentSlab`, `int _readOffset`, `int _writeOffset` (`0 <= _readOffset <= _writeOffset <= Capacity`). Mutated exclusively by the single active `RunReceiveLoop` of the owning `ConnectionSlot`.
- **Frame Leasing:** When `LengthPrefixFramer` locates a complete frame at `[payloadOffset .. payloadOffset + payloadLen)`, `ReceiveSlabBuffer` calls `_currentSlab.AddRef()`, advances `_readOffset += totalFrameBytes`, and returns `new FrameLease(_currentSlab, payloadOffset, payloadLen)`.
- **Next-Write Preparation (`TryPrepareWriteMemory(int requiredFrameBytes, out Memory<byte> writeMemory)`):**
  1. **Fast Reset (`_readOffset == _writeOffset && Volatile.Read(ref _currentSlab._refCount) == 1`):**
     Reset `_readOffset = 0; _writeOffset = 0;` → returns `[0 .. Capacity)` (**0 copies, 0 pool hits**).
  2. **Write-Ahead (`Capacity - _readOffset >= requiredFrameBytes && Capacity - _writeOffset >= _minReceiveTailBytes`):**
     Returns `[_writeOffset .. Capacity)` directly inside `_currentSlab` (**0 copies, 0 pool hits — completely safe even while user threads hold active `FrameLease`s in `[0 .. _readOffset)`!**).
  3. **In-Place Tail Compaction (`Volatile.Read(ref _currentSlab._refCount) == 1`):**
     No external `FrameLease`s remain in `_currentSlab`. Copies only trailing partial bytes `[_readOffset .. _writeOffset)` to `[0 .. unread)` and resets `_readOffset = 0; _writeOffset = unread;` (**0 pool hits**).
  4. **Slab Rotation (`Volatile.Read(ref _currentSlab._refCount) > 1`):**
     User threads are still reading earlier frames in `_currentSlab`. Attempts to rent a fresh `PooledSlab` from `_recvPool` (bounded by `MaxInFlightReceiveSlabs`):
     - On success: increments `_outstandingSlabs`, copies only trailing unread partial bytes (usually `0` bytes) to `[0 .. unread)` of the new slab, swaps `_currentSlab = nextSlab` (`_readOffset = 0; _writeOffset = unread`), and calls `oldSlab.Release()` (handing sole remaining ownership of `oldSlab` to the outstanding `FrameLease`s).
     - On cap reached (`_outstandingSlabs >= MaxInFlightReceiveSlabs`) **or** pool exhaustion/OOM (`TryRent == false`, returning `out bool poolExhausted = true`): returns `false`, signaling `ConnectionSlot` to enter cold-path TCP backpressure pause (never spinning when `poolExhausted == true`) until a slab drains and `RefCount` drops back to `1`.
- **Zero-Byte False-FIN Impossibility:** Because `Capacity >= headerSize + MaxPayloadLength`, whenever `TryPrepareWriteMemory` returns `true`, `writeMemory.Length > 0` is guaranteed for every valid incomplete frame.

#### 4.1.3 `OutboundBipBuffer`
- **State:** `PooledSlab _slab`, `int _aStart`, `int _aEnd`, `int _bEnd`, `int _inFlightEnd`. All cursor reads/writes occur inside `ConnectionSlot._sendLock` (independent of `ReceiveAsync`!).
- **Two-Region Layout:**
  - **Region A `[_aStart .. _aEnd)`:** Oldest queued bytes. While `_sendInFlight` is true, the kernel reads strictly `[_aStart .. _inFlightEnd)` (`_aStart <= _inFlightEnd <= _aEnd`).
  - **Region B `[0 .. _bEnd)`:** Optional wrapped region (`0 <= _bEnd <= _aStart`), opened only when Region A's tail `Capacity - _aEnd` cannot fit a reservation and `[0 .. _aStart)` can.
- **Reservation (`TryReserve(int maxTotalBytes, out Span<byte> span, out bool useRegionB)`):**
  1. If `_bEnd == 0` and `Capacity - _aEnd >= maxTotalBytes`: returns slice at `_aEnd` (`useRegionB = false`).
  2. Else if `_bEnd == 0` and `_aStart >= maxTotalBytes`: returns slice at `0` (`useRegionB = true`).
  3. Else if `_bEnd > 0` and `_aStart - _bEnd >= maxTotalBytes`: returns slice at `_bEnd` (`useRegionB = true`).
  4. Else: returns `false` (`SendStatus.BufferFull`).
  - *Zero-work rollback:* `TryReserve` does **not** mutate `_aEnd` or `_bEnd`. If `IFrameWriter.Write` returns out-of-range or throws, `using (_sendLock.EnterScope())` unlocks automatically with zero cursor restoration needed.
- **Commit (`CommitWrite(int actualTotalBytes, bool useRegionB)`):**
  - Advances `_bEnd += actualTotalBytes` (if `useRegionB`) or `_aEnd += actualTotalBytes` (if `!useRegionB`). Unused `maxTotalBytes - actualTotalBytes` slack is reclaimed immediately for subsequent writes.
- **Coalesced Send & Partial-Write Drain (`AcquireSendChunk` & `CompleteSend(int bytesSent)`):**
  - `AcquireSendChunk()`: sets `_inFlightEnd = _aEnd` and returns `_slab.AsPinnedMemory(_aStart, _aEnd - _aStart)`. All frames written into Region A while the previous `SendAsync` was in flight coalesce into **1 syscall**.
  - `CompleteSend(bytesSent)` (`0 < bytesSent <= _inFlightEnd - _aStart`): advances `_aStart += bytesSent`. When `_aStart == _aEnd`, promotes Region B (`_aStart = 0; _aEnd = _bEnd; _bEnd = 0; _inFlightEnd = 0`) or resets all cursors to `0` if `_bEnd == 0`.

---

### 4.2 `Framing` Module (`LengthPrefixFramer`)

- **Header Widths (`{1, 2, 4}` Bytes, Little-Endian):**
  - `OneByte`: `int payloadLen = readable[0];`
  - `TwoBytes`: `int payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(readable);`
  - `FourBytes`: `int payloadLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(readable);`
  - Dispatched via an `[AggressiveInlining]` switch on the immutable `LengthPrefixWidth` field (100% branch-predicted, zero L1i generic duplication).
- **Single-Instruction Bounds Guard:**
  - `if ((uint)(payloadLen - 1) >= (uint)_maxPayloadLength)` returns `FrameParseStatus.ProtocolError`.
  - Rejects `payloadLen == 0`, negative 32-bit signed values (`>= 2 GiB` in `FourBytes` mode), and `payloadLen > _maxPayloadLength` in one unsigned comparison.
- **Frame Extraction (`TryReadFrame`):**
  - If `readable.Length < headerSize`: sets `requiredBytes = headerSize`, returns `FrameParseStatus.NeedMoreData`.
  - Reads and validates `payloadLen`. Let `totalFrameBytes = headerSize + payloadLen`.
  - If `readable.Length < totalFrameBytes`: sets `requiredBytes = totalFrameBytes`, returns `FrameParseStatus.NeedMoreData`.
  - Otherwise: mints `FrameLease` via `buffer.LeaseFrame(headerSize, payloadLen)` (which calls `AddRef()` and advances `_readOffset += totalFrameBytes`) and returns `FrameParseStatus.FrameReady`.
- **Single-Clock Slowloris Tracking:**
  - Evaluated once per `ReceiveAsync` completion after the `TryReadFrame` loop exits:
    - If `UnreadBytes == 0`: `Volatile.Write(ref _partialFrameStartTicks, 0L)`.
    - If `UnreadBytes > 0`:
      - If `framesDeliveredInThisRead > 0 || Volatile.Read(ref _partialFrameStartTicks) == 0L`:
        `Volatile.Write(ref _partialFrameStartTicks, nowTicks)`.
      - Trickling partial bytes across multiple `ReceiveAsync` completions (`framesDeliveredInThisRead == 0`) **never** resets `_partialFrameStartTicks` across header-to-body transitions.

---

### 4.3 `Connections` Module (`SocketGate`, `ConnectionTable` & `ConnectionSlot`)

#### 4.3.1 Lock-Free `SocketGate` (Zero-`try/catch`, Full-Duplex Socket Ownership)
- Reusable ~35-line internal struct used by `ConnectionSlot`, `TcpServerListener`, and `TcpClientDialer`.
- **Single 32-bit atomic `int _state`:**
  - Bit 31 (`CloseRequestedBit = int.MinValue`): close requested — no new borrows allowed.
  - Bit 30 (`GracefulCloseBit = 1 << 30`): triggers `Socket.Shutdown(SocketShutdown.Send)` prior to `Dispose()` on graceful flush close.
  - Bits `0..29` (`BorrowerMask = 0x3FFF_FFFF`): `ActiveBorrowers` — number of threads currently inside the synchronous `ReceiveAsync` / `SendAsync` / `AcceptAsync` / `ConnectAsync` entry frame.
- **Operations:**
  - `Reset(Socket socket)`: stores `_resource = socket; Volatile.Write(ref _state, 0);`.
  - `TryBorrow(out Socket? socket)`: CAS loop `s → s + 1` while `(s & CloseRequestedBit) == 0`; returns `false` if closing. Receive and Send borrow concurrently with **zero locks**.
  - `Return()`: `int after = Interlocked.Decrement(ref _state); if ((after & CloseRequestedBit) != 0 && (after & BorrowerMask) == 0) DisposeResource((after & GracefulCloseBit) != 0);`.
  - `RequestClose(bool graceful = false)`: sets `CloseRequestedBit` (and optional `GracefulCloseBit`); only the single thread flipping `CloseRequestedBit` when `(prev & BorrowerMask) == 0`, or the last borrower reaching `0` in `Return()`, calls `DisposeResource(...)`.
  - `DisposeSocket()`: claims `Socket? s = _socket; _socket = null; s?.Dispose();` (never throws; cancels parked kernel ops with `SocketError.OperationAborted`).
- **Call-Frame Lifetime Guard:** Every caller of `TryBorrow()` holds an extra `+1` on its owner's op counter (`_activeIoOps` on `ConnectionSlot`, `_activeAcceptWorkers` on `TcpServerListener`) across `[TryBorrow .. Return]`, guaranteeing the owner cannot finalize/recycle even if an async I/O callback completes on another thread *before* `ReceiveAsync`/`SendAsync`/`AcceptAsync` returns `true`.

#### 4.3.2 Slot Table & ABA Immunity
- `ConnectionTable` pre-allocates `ConnectionSlot[MaxConnections]` and a `FreeSlotStack` (`int[]` guarded by `System.Threading.Lock`, initialized so slot `0` is popped first, keeping `HighWaterSlotIndex` compact).
- Each `ConnectionSlot` owns `uint _generation` initialized to `1`. On recycle (after `OnDisconnected` returns), `_generation` increments (`if (++nextGen == 0) nextGen = 1;`), guaranteeing `Generation == 0` never occurs on a live slot.

#### 4.3.3 Per-Connection Lifecycle State Machine (`_activeIoOps` + `_sendLock` + `SocketGate`)

```mermaid
stateDiagram-v2
    [*] --> Free
    Free --> Active : TryActivate() (_activeIoOps = 1, _closeMode = Open)\n1. OnConnected(ctx)\n2. Start RunReceiveLoop
    Active --> Paused : MaxInFlightReceiveSlabs reached\n(_isRecvPaused = 1, holds Receive +1)
    Paused --> Active : Slab drained -> TryResumeReceive()\n(queues RecvContinuationWorkItem)
    Active --> Flushing : DisconnectAfterFlush() or Remote FIN\n(_closeMode = Flushing, _sendInFlight == true)
    Active --> Aborted : Disconnect() / Error / Remote FIN (idle send)\n(_closeMode = Aborted, _socketGate.RequestClose())
    Paused --> Aborted : Disconnect() / HostShutdown\n(_isRecvPaused 1->0 releases Receive +1)
    Flushing --> Aborted : OutboundBipBuffer drained, FlushTimeout, or Error\n(_socketGate.RequestClose())
    Aborted --> Finalizing : Last I/O op decrements _activeIoOps -> 0
    Finalizing --> Free : 1. Clear SAEA buffers & release remaining slabs\n2. OnDisconnected(ctx, reason) (Tag valid!)\n3. Clear Tag & advance _generation\n4. Push FreeSlotStack
```

- **Owned Reusable I/O Primitives per `ConnectionSlot`:**
  - `SocketAsyncEventArgs _recvSaea` & `SocketAsyncEventArgs _sendSaea` (wired once in constructor; `SetBuffer(Memory<byte>.Empty)` on finalize).
  - `RecvContinuationWorkItem` & `SendContinuationWorkItem` implementing `IThreadPoolWorkItem` (`ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false)` when `inlineBudget` reaches `0` or when resuming from backpressure).
- **Activation Sequence (`TryActivate`):**
  1. Pop `slotIndex` from `FreeSlotStack`; update `HighWaterSlotIndex` monotonically; increment `_activeSlotCount`.
  2. Rent 1 receive `PooledSlab` from `_recvPool` and 1 send `PooledSlab` from `_sendPool` (if send rent fails, release receive slab, push slot back, decrement count, return `false`).
  3. Under `_sendLock`, first check `IsShuttingDown`: if shutting down, reset the slot to `Closed` (`_activeIoOps = 0`, `_socketGate.MarkClosed()`), advance `_generation`, release both slabs, return the slot to `FreeSlotStack`, decrement `_activeSlotCount`, skip both `OnConnected` and `OnDisconnected`, and return `false` (leaving the caller to dispose `socket`). Otherwise initialize `_socketGate.Reset(socket)`, buffers, framer, `_outstandingSlabs = 1`, `_isRecvPaused = 0`, `_tag = initialTag`, `_remoteEndPoint = socket.RemoteEndPoint`, `_disconnectReason = DisconnectReason.None`, `_lastRecvTicks = Stopwatch.GetTimestamp()`, `_partialFrameStartTicks = 0`, `_flushDeadlineTicks = 0`, `_sendInFlight = false`, `_activeIoOps = 1`, and publish `Volatile.Write(ref _closeMode, (int)CloseMode.Open)` last (so `TimeoutReaper` never observes an uninitialized `Open` slot).
  4. Invoke `callbacks.OnConnected(ctx)` synchronously.
  5. If `(CloseMode)Volatile.Read(ref _closeMode) == CloseMode.Open`, enter `RunReceiveLoop(inlineBudget: Options.InlineCompletionsBudget)`; otherwise call `ReleaseIoOp()`, firing `OnDisconnected` *after* `OnConnected` has returned (and after any pending `DisconnectAfterFlush` send finishes!).
- **Inbound `RunReceiveLoop(int inlineBudget)`:**
  1. Loop while `inlineBudget-- > 0`:
     - If `(CloseMode)Volatile.Read(ref _closeMode) != CloseMode.Open`: exit via `ReleaseIoOp()`.
     - Call `_receiveBuffer.TryPrepareWriteMemory(requiredBytes, out Memory<byte> mem)`:
       - If `false`: enter cold-path `_backpressureLock` pause (re-checking `!IsOpen`, `_currentSlab._refCount == 1`, and `_outstandingSlabs < MaxInFlightReceiveSlabs`; if still at cap, clear `_partialFrameStartTicks = 0`, set `Volatile.Write(ref _isRecvPaused, 1)`, and return **without** calling `ReleaseIoOp()`).
     - `_recvSaea.SetBuffer(mem)`.
     - Call-frame borrow: `Interlocked.Increment(ref _activeIoOps)`. If `!_socketGate.TryBorrow(out Socket? sock)`: call `ReleaseIoOp()` (call frame) + `ReleaseIoOp()` (Receive op) and return.
     - `bool pending = sock!.ReceiveAsync(_recvSaea);`
     - `_socketGate.Return();`
     - `ReleaseIoOp();` (call frame; if async completion already ran & closed, this hits `0` and runs `FinalizeSlot()`).
     - If `pending`: return (async callback owns Receive's `+1`).
     - Else: invoke `ProcessReceiveCompletion(out requiredBytes)` — if returns `false`, exit via `ReleaseIoOp()`.
  2. When `inlineBudget == 0`: queue `_recvContinuation` to ThreadPool and return.
- **`ProcessReceiveCompletion(out int requiredBytes)`:**
  1. **Immediate Open Guard:** If `(CloseMode)Volatile.Read(ref _closeMode) != CloseMode.Open`: return `false` (ignores any data arriving after `Disconnect` or `DisconnectAfterFlush` — never invokes `OnFrame`).
  2. If `_recvSaea.SocketError != SocketError.Success`: initiate abort with `DisconnectReason.TransportError`, return `false`.
  3. If `_recvSaea.BytesTransferred == 0`:
     - If `_receiveBuffer.UnreadBytes > 0`: initiate abort with `DisconnectReason.ProtocolError` (truncated frame at EOF).
     - Else: call `InitiateFlushOrCloseOnRemoteFin()` (`DisconnectReason.RemoteClosed`), flushing any already-queued outbound replies before closing `_socket`.
     - Return `false`.
  4. Stamp `Volatile.Write(ref _lastRecvTicks, nowTicks)` and advance `_receiveBuffer.AdvanceWrite(_recvSaea.BytesTransferred)`.
  5. Drain frames via `LengthPrefixFramer.TryReadFrame`:
     - On `FrameReady`: invoke `callbacks.OnFrame(ctx, lease)`. Immediately check `if ((CloseMode)Volatile.Read(ref _closeMode) != CloseMode.Open) return false;`.
     - On `ProtocolError`: initiate abort with `DisconnectReason.ProtocolError`, return `false`.
     - On `NeedMoreData`: update `_partialFrameStartTicks` via single-clock Slowloris rule and return `true`.
- **Outbound `TrySend` Under `_sendLock`:**
  1. Fast pre-checks outside lock: validate `handle.IsValid`, `(uint)handle.SlotIndex < (uint)_slots.Length`, `maxPayloadLength >= 1` (`InvalidLength`), `maxPayloadLength <= _maxPayloadLength` (`TooLarge`).
  2. Acquire `_sendLock` (`using (_sendLock.EnterScope())`):
     - Verify `_generation == handle.Generation && _closeMode == CloseMode.Open`. If false → return `SendStatus.Closed`.
     - Assert `!_inWriterCallback` (`DEBUG` re-entrancy guard).
     - `if (!_sendBuffer.TryReserve(headerSize + maxPayloadLength, out Span<byte> frameSpan, out bool useB))` → return `SendStatus.BufferFull`.
     - Invoke `int written = writer.Write(frameSpan.Slice(headerSize, maxPayloadLength))`.
     - If `(uint)(written - 1) >= (uint)maxPayloadLength` → return `SendStatus.InvalidWriterLength`.
     - Write `{1, 2, 4}`-byte LE header = `written` into `frameSpan[0..headerSize]` and `_sendBuffer.CommitWrite(headerSize + written, useB)`.
     - If `_sendInFlight`: return `SendStatus.Queued` (coalesces into next `SendAsync`).
     - Else: set `_sendInFlight = true`, `Interlocked.Increment(ref _activeIoOps)`, `Memory<byte> chunk = _sendBuffer.AcquireSendChunk()`.
  3. **Outside `_sendLock`:** enter `IssueSendLoop(chunk, inlineBudget: 8)` using `_socketGate.TryBorrow` + call-frame `+1` `_activeIoOps` (zero locks held during `SendAsync` syscall!).
- **Outbound `RunSendLoop`:**
  - On `_sendSaea.SocketError != SocketError.Success || _sendSaea.BytesTransferred <= 0`: initiate abort with `DisconnectReason.TransportError`, clear `_sendInFlight = false` under `_sendLock`, exit via `ReleaseIoOp()`.
  - Otherwise, under `_sendLock`: `_sendBuffer.CompleteSend(_sendSaea.BytesTransferred)`.
    - If more bytes remain (and `_closeMode != CloseMode.Aborted`): acquire next coalesced chunk and continue loop (up to `inlineBudget`, else queue `_sendContinuation`).
    - If buffer is now empty: set `_sendInFlight = false`. If `_closeMode == CloseMode.Flushing`: transition `_closeMode = CloseMode.Aborted`, release `_sendLock`, call `_socketGate.RequestClose(graceful: true)` (`Shutdown(Send)` + `_socket.Dispose()`, delivering all kernel-buffered bytes + clean TCP FIN even when `ReceiveAsync` is parked on Linux, then waking parked `ReceiveAsync` with `OperationAborted`), and exit via `ReleaseIoOp()`.
- **Graceful `DisconnectAfterFlush` vs Immediate `Disconnect`:**
  - `Disconnect(handle, reason)`: under `_sendLock`, verify `_generation == handle.Generation`. If `_closeMode == CloseMode.Aborted || _closeMode == CloseMode.Closed`, return `false`.
    - Record `_disconnectReason`: if transitioning `Open → Aborted`, set first non-`None` reason; if transitioning **`Flushing → Aborted`** due to `FlushTimeout`, `TransportError`, or `HostShutdown`, **overwrite** `_disconnectReason` with the abort reason!
    - Transition `_closeMode = CloseMode.Aborted`, release `_sendLock`, call `_socketGate.RequestClose()`.
    - If `Volatile.Read(ref _isRecvPaused) != 0`: under `_backpressureLock`, if `_isRecvPaused == 1`, clear `_isRecvPaused = 0` and call `ReleaseIoOp()` (releasing the paused Receive op!).
  - `DisconnectAfterFlush(handle, reason)`: under `_sendLock`, verify `_generation == handle.Generation && _closeMode == CloseMode.Open`. Record `_disconnectReason = reason`.
    - If `_sendInFlight`: set `_closeMode = CloseMode.Flushing`, stamp `_flushDeadlineTicks = now + FlushCloseTimeoutTicks`, increment `_host._activeFlushingCount`, release `_sendLock`, and if `_isRecvPaused == 1` release the paused Receive op via `_backpressureLock` (no more inbound frames will be processed while flushing!).
    - If `!_sendInFlight`: set `_closeMode = CloseMode.Aborted`, release `_sendLock`, call `_socketGate.RequestClose()` (and release paused Receive op if paused).
- **Cold-Path Backpressure Resume (`OnSlabFreed(uint ownerGen)` / `TryResumeReceive(uint ownerGen)`):**
  - Acquires `_backpressureLock`: if `ownerGen != _generation`, returns immediately (ABA-safe!).
  - `OnSlabFreed`: decrements `_outstandingSlabs`.
  - If `_isRecvPaused == 1 && _outstandingSlabs < _maxInFlightReceiveSlabs && (CloseMode)Volatile.Read(ref _closeMode) == CloseMode.Open`: clears `_isRecvPaused = 0`, re-stamps `_partialFrameStartTicks` if unread partial bytes exist, and queues `_recvContinuation` on ThreadPool!
- **Finalization Proof (`ReleaseIoOp` → `FinalizeSlot`):**
  - Only the thread where `Interlocked.Decrement(ref _activeIoOps) == 0` runs `FinalizeSlot()`.
  - Because `ReceiveLoop` holds `+1` across `OnConnected`/`OnFrame` (and across pause), `SendLoop` holds `+1` while `_sendInFlight`, and every `SocketGate.TryBorrow` holds a call-frame `+1` across `ReceiveAsync`/`SendAsync`, `FinalizeSlot()` **cannot** overlap any callback, syscall, or `SocketGate.Return()`.
  - `FinalizeSlot()` order:
    1. Ensure `_socketGate.RequestClose()` has been called; if `_wasFlushing`, decrement `_host._activeFlushingCount` and clear `_flushDeadlineTicks`.
    2. Clear `_recvSaea.SetBuffer(Memory<byte>.Empty)` and `_sendSaea.SetBuffer(Memory<byte>.Empty)`.
    3. Release `_receiveBuffer`'s `_currentSlab` (any older slabs still owned by user `FrameLease`s stay alive independently!) and return `_sendBuffer`'s `PooledSlab` to `_sendPool`.
    4. Capture `ConnectionContext oldContext` & `DisconnectReason reason` and invoke `callbacks.OnDisconnected(oldContext, reason)` (`ctx.Tag` and `TryGetTag(ctx.Handle)` remain valid here; `_closeMode` is `Aborted`, so `TrySend`/`Disconnect` return closed!).
    5. Under `_sendLock` + `_backpressureLock`: clear `_tag = null`, `_remoteEndPoint = null`, set `_closeMode = CloseMode.Closed`, and **advance `_generation`** (`if (++nextGen == 0) nextGen = 1;`).
    6. Push `_slotIndex` back onto `FreeSlotStack`.
    7. If `Interlocked.Decrement(ref _activeSlotCount) == 0 && _host.IsShuttingDown`, complete `_host._shutdownDrainTcs`.

---

### 4.4 `Endpoints` Module (`TcpServerListener` & `TcpClientDialer`)

#### 4.4.1 `TcpServerListener`
- **3-State Lifecycle:** `Listening (0) → Stopping (1) → Stopped (2)`.
  - `NetworkHost.StartListener` creates the `Socket`, configures OS options (`ExclusiveAddressUse` on Windows; `SO_REUSEADDR` on Unix; `DualMode` on `IPv6Any`; plus **`NoDelay`, `ReceiveBufferSize`, `SendBufferSize` inherited by accepted sockets — 0 per-accept option syscalls and proper Linux TCP SYN-ACK window scaling!**), calls `Bind(bindEndPoint)` and `Listen(options.Backlog)` (default **`2,048`**), and **only then** constructs & registers `TcpServerListener` with `BoundEndPoint` already captured. If `Bind` or `Listen` throws, the local `Socket` is disposed via deterministic ownership cleanup (`0` `catch` blocks, `0` broken listeners registered).
- **Parallel Iterative Accept Workers (`SocketGate`-Backed):**
  - Pre-allocates `_stopTcs` and `AcceptConcurrency` `SocketAsyncEventArgs` objects.
  - Each worker uses `_listenGate.TryBorrow` + call-frame `+1` on `_activeAcceptWorkers` (with isolated BCL boundary guards around synchronous `AcceptAsync` throws).
  - When `ConnectionTable.TryActivate` returns `false` (at `MaxConnections` or shutting down), the accepted `Socket` is immediately disposed (`acceptedSocket.Dispose()`) without invoking `OnConnected`.
  - On transient `SocketError` while `Listening` (e.g., `TooManyOpenSockets` / `NoBufferSpaceAvailable`), backs off non-blockingly via a pre-allocated `Timer` (`10 ms → 1000 ms` exponential); on `Stopping`, exits cleanly and completes `_stopTcs` when `_activeAcceptWorkers == 0`.

#### 4.4.2 `TcpClientDialer`
- **Zero-DNS Fast Path:** `IPEndPoint` targets and IP-literal `DnsEndPoint`s (`IPAddress.TryParse`) skip DNS completely (`0` `try/catch`). Only true hostnames call `Dns.GetHostAddressesAsync(host, ct)` through a single isolated `catch (SocketException)` adapter returning `ConnectResult(Invalid, ex.SocketError)`.
- **Single-Winner `SocketGate` Timeout & Cancellation Race:**
  - Pre-configures `NoDelay` / buffer sizes on the fresh dial `Socket` before `ConnectAsync`.
  - Timeout timer, `CancellationTokenRegistration`, and `ConnectAsync` completion race via `Interlocked.CompareExchange(ref _winner, 1, 0)`:
    - If timeout or cancellation wins, it calls `dialGate.RequestClose()` (disposing the socket once `ConnectAsync` entry exits, waking the pending connect with `OperationAborted`).
    - If `ConnectAsync` succeeds and wins, timeout/cancel cannot close the socket — `dialSocket` is handed directly to `ConnectionTable.TryActivate` (or closed via `dialGate.RequestClose()` if capacity exceeded / host shutting down).
  - Always awaits the `ConnectAsync` SAEA settlement before completing `Task<ConnectResult>`, guaranteeing zero orphaned sockets or callbacks on `ShutdownAsync()`.

---

### 4.5 `Timeouts` Module (`TimeoutReaper`)

- Single background `System.Threading.Timer` firing every `Options.ReaperInterval` (disabled if `ReaperInterval <= TimeSpan.Zero`), guarded against overlapping ticks by `Interlocked.CompareExchange(ref _isScanning, 1, 0)`.
- Scans indices `0 .. Volatile.Read(ref _table.HighWaterSlotIndex)` lock-free using monotonic `long now = Stopwatch.GetTimestamp()` and wrap-safe signed subtraction (`now - deadline >= 0`):
  1. Snapshot `uint gen = Volatile.Read(ref slot._generation);` and `CloseMode mode = (CloseMode)Volatile.Read(ref slot._closeMode);`. If `mode is CloseMode.Closed or CloseMode.Aborted`, skip.
  2. Read timestamps (`_flushDeadlineTicks`, `_partialFrameStartTicks`, `_lastRecvTicks`) and `isPaused = Volatile.Read(ref slot._isRecvPaused) != 0`.
  3. **Re-verify `Volatile.Read(ref slot._generation) == gen`** (eliminates torn reads across slot recycling!).
  4. Evaluate by state and call `slot.Disconnect(new ConnectionHandle(i, gen), reason)`:
     - **`mode == CloseMode.Flushing`** (only when `_host.ActiveFlushingCount > 0`): if `flushDeadline != 0 && now - flushDeadline >= 0` → `DisconnectReason.FlushTimeout`.
     - **`mode == CloseMode.Open && !isPaused`**:
       - If `PartialFrameTimeout > Zero && partialStart != 0 && now - (partialStart + partialTimeoutTicks) >= 0` → `DisconnectReason.PartialFrameTimeout`.
       - Else if `IdleTimeout > Zero && now - (lastRecv + idleTimeoutTicks) >= 0` → `DisconnectReason.IdleTimeout`.

---

## 5. Shutdown Determinism

`NetworkHost.ShutdownAsync()` / `DisposeAsync()` is idempotent and follows a strict 4-step sequence:
1. Flip `_isShuttingDown = 1` atomically (rejecting new `StartListener`, `ConnectAsync`, and `TryActivate` calls).
2. Stop and await all registered `TcpServerListener` instances (`StopAsync()`), cancel in-flight `TcpClientDialer` attempts, and dispose `TimeoutReaper` (`DisposeAsync()`).
3. Iterate `0 .. HighWaterSlotIndex` and abort all active slots (`mode is Open or Flushing`) with `DisconnectReason.HostShutdown` (passing each slot's snapshotted `ConnectionHandle`).
4. If `ActiveConnectionCount > 0`, await `_shutdownDrainTcs.Task` (with optional `CancellationToken`). Any `FrameLease` still held in external user queues keeps its `PooledSlab` safely pinned and valid until disposed, independent of slot teardown.

---

## 6. Configuration Defaults & Validation Rules

| Option | Default | Validation Constraint |
| :--- | :--- | :--- |
| `MaxConnections` | `4,096` | `>= 1` |
| `PreAllocatedConnections` | `min(256, MaxConnections)` | `0 .. MaxConnections` |
| `HeaderWidth` | `TwoBytes` (`2`) | `OneByte (1)`, `TwoBytes (2)`, or `FourBytes (4)` |
| `MaxPayloadLength` | `65,535` (`255` if `OneByte`), clamped to `ReceiveBufferBytes - (int)HeaderWidth` | `OneByte`: `1..255`; `TwoBytes`: `1..65,535`; `FourBytes`: `1..(ReceiveBufferBytes - 4)` |
| `ReceiveBufferBytes` | `131,072` (`128 KiB`) | `>= (int)HeaderWidth + MaxPayloadLength`, `<= 16,777,216` (`16 MiB`) |
| `SendBufferBytes` | `131,072` (`128 KiB`) | `>= (int)HeaderWidth + MaxPayloadLength`, `<= 16,777,216` (`16 MiB`) (recommended `>= 2 * (HeaderWidth + MaxPayloadLength)`) |
| `MinReceiveTailBytes` | `min(4,096, ReceiveBufferBytes / 4)` | `>= (int)HeaderWidth` and `<= ReceiveBufferBytes / 2` |
| `MaxInFlightReceiveSlabs` | `16` (`2 MiB` / conn) | `>= 1` |
| `InlineCompletionsBudget` | `16` | `1 .. 256` |
| `ListenerOptions.Backlog` | `2,048` | `>= 1` |
| `ReaperInterval` | `250 ms` | `>= TimeSpan.Zero` and `<= uint.MaxValue - 1 ms` (`4,294,967,294 ms`) (`Zero` disables `TimeoutReaper`) |
| `PartialFrameTimeout` | `5 s` | `>= TimeSpan.Zero` (`Zero` disables Slowloris reaper) |
| `IdleTimeout` | `TimeSpan.Zero` (disabled) | `>= TimeSpan.Zero` (inbound-only dead-peer check) |
| `FlushCloseTimeout` | `5 s` | `> TimeSpan.Zero` |
