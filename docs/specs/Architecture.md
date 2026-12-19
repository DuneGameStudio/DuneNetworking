# DuneNetworking — Architecture Document

The design-level description of how the `DuneNetworking` library is built and why: its layering
(the C4 model: Context, Container, Component, and Code), its structural and concurrency views (4+1), its cross-cutting concerns, its quality goals and
scenarios, and the rationale behind its key design decisions.

**Companion files:**
- [`Project-Spec.md`](Project-Spec.md) — the *functional* "how the library works" reference, with the end-to-end flows (connect, send, receive, disconnect).
- [`api.md`](api.md) — the signature-level API reference (per type, property, and method).
- [`Decision-Log.md`](Decision-Log.md) — the Phase-3 change history: the issues reviewed, the decisions, and the detailed teardown protocol.

Ground truth is the source on `dev`. Where this document and `api.md` agree, they are both derived
from the same code; `api.md` is the signature-level reference, this document is the design-level one.

***

## 1. Purpose

`DuneNetworking` is a **library** (not an application). Its job is to be a low-latency, zero-copy,
versatile networking backend that the user's future apps and games build on. "Zero-copy" is application-level: a packet serializes directly into a pooled buffer with no intermediate allocation, though the OS (operating system) still performs the user-to-kernel copy on a standard TCP send. It deliberately handles
the "boring" parts — Transmission Control Protocol (TCP) connect/accept, byte framing, packet routing, pooled memory — and leaves
threading, protocol semantics, and application state to the host.

The design goal is a library that is correct, fast, zero-copy, and versatile. The issues raised
during the Phase-3 review and how each was resolved are recorded in
[`Decision-Log.md`](Decision-Log.md); this document describes the resulting architecture.

***

## 2. C4 Model

### 2.1 Level 1 — Context

```
                    ┌──────────────────────────────┐
   Host application /  │      DuneNetworking library     │
   game (consumer) ──▶ │  (in-process, netstandard2.1)   │
                    │                                │
                    │  DunePresentation               │
                    │    └─ DuneSession               │
                    │         └─ DuneTransport  ──────┼──▶ OS TCP sockets
                    └─────────────────────────────────┘
```

The consumer references **only** `DunePresentation`. It creates `PeerClient`/`PeerServer`, gets
`IPeer` handles, and drives send/receive. `DuneSession` and `DuneTransport` are implementation
detail. There is no external runtime dependency beyond the .NET Base Class Library (BCL) and `System.Net.Sockets`.

### 2.2 Level 2 — Containers (assemblies)

| Assembly | Target | Depends on | Responsibility |
| --- | --- | --- | --- |
| `DuneTransport` | netstandard2.1 | (BCL, sockets) | Raw framed byte I/O over a `Socket`; pooled segments; I/O error events. |
| `DuneSession` | netstandard2.1 | `DuneTransport` | Connection lifecycle: connect/accept factories, graceful disconnect, close protocol. |
| `DunePresentation` | netstandard2.1 | `DuneSession` | Packet dispatch, registry, encryption; the public entry point. |
| `DuneApplication` | netstandard2.1 | `DunePresentation` | The layer above, in its own repository: managed peers and the pipeline shape an application runs. |
| `*.Tests` (×3) | net8.0 | matching layer | Unit + race/stress + real-socket integration tests. |

The dependency chain is strictly one-way and each layer references only the one below it. **One
exception worth noting** (see [`Decision-Log.md`](Decision-Log.md), P1): the presentation-layer
`IPacket` interface *extends* the transport-layer `ISegmentManager` — the dependency is still legal
(Presentation→Transport) but the *contract ownership* crosses a layer boundary.

***

## 3. The 4+1 Views

### 3.1 Logical view (types and responsibilities)

- **Transport:** `Transport : ITransport`; `SegmentedBuffer` (pool); `Segment` (struct);
  `ISegmentManager` + `SerializeResult`/`DeserializeResult` (segment lifecycle contract);
  `TransportError`.
- **Session:** `Connection : IConnection`; `ClientConnector : IClientConnector`;
  `ServerConnector : IServerConnector`.
- **Presentation:** `Peer : IPeer`; `PeerClient : IPeerClient`; `PeerServer : IPeerServer`;
  `PacketRegistry`; `IPacket : ISegmentManager`; `PacketError`; `IPacketEncryptor`;
  `PresentationHeader` (internal, the 2-byte packet-ID header).

Two independent segment pools exist **per connection** (one send, one receive), created inside
`Transport`. Ownership of a `Segment` moves by **claim**, never by whoever happens to be listening:
across the transport's `OnPacketReceived` / `OnPacketSendFailed` events (an accepted attempt's
outcome), across the peer's tuple returns, and — for a **declined** `SendAsync`/`ReceiveAsync` —
nowhere at all, because the attempt never took the buffer. A delivery with no subscriber is released
by the transport instead of dropped, so no path loses a segment.

### 3.2 Process / concurrency view

- **No app-facing async/await or tasks.** All I/O is `SocketAsyncEventArgs` (SAEA) callback-driven.
  Completions arrive on thread-pool threads; the application owns all scheduling and must provide
  its own thread-safety for cross-thread hand-off.
- **Single-flight per direction** per connection: one send and one receive in flight. Reentrant
  starts are **declined** with `SendAlreadyPending` / `ReceiveAlreadyPending` — returned to the caller
  that asked, not announced on an event (see *Answers and announcements* in `Project-Spec.md`).
- **In-flight state machine (0/1/2):** each of `_sendOpState` / `_receiveOpState` (and the
  connectors' `connectingState` / `acceptingState` / `startingState`) uses a three-state protocol:
  `0` idle, `1` claimed (a start is between claiming and issuing), `2` in-flight. Teardown
  (close/dispose/disconnect) **holds** (a `SpinWait` read-spin) for any `1`-state starter but runs
  **over** `2`-state operations. This "a close must never outrun a claimed-not-issued starter, but
  may run over an in-flight op" rule is the core invariant of the lock-free teardown; the full
  protocol and invariants are in [`Decision-Log.md`](Decision-Log.md). That hold has no bound and
  no timeout, so the matching obligation falls on the **start**: a claim is settled on every exit
  path, including an unexpected throw. A start that escaped with its slot still `1` leaves every
  close spinning on a claim nobody owns, which is indistinguishable from a hang — so the claimed
  regions in `AcceptConnection` and `TryStartListening` release the claim before rethrowing,
  rather than relying on the socket call throwing only `SocketException`.
- **The receive re-arm** is the only self-driving behavior: after each SAEA completion, the internal
  handler re-issues the operation (header→payload). The *application* decides when to start the
  next top-level `ReceiveAsync()` (i.e. after it has consumed the delivered packet) — unless it has
  asked for **continuous mode** (`ReceiveContinuousAsync`), in which case the transport makes that
  decision after the callback returns: the same begin/issue split the callback's own re-arm uses, so
  the burst still runs on one frame, with the pump withdrawing when a hand-armed read takes the slot
  and stopping — once, reported — where the receive pool runs dry.
- **A re-arm claimed inside a callback is a fourth slot state, and closes do not hold for it.** The
  slot space is `0 free / 1 claimed / 2 in the kernel / 3 parked`: a re-arm asked for from inside
  `OnPacketReceived` or `OnPacketSent` begins its operation synchronously so that it can still answer
  its own call, and then waits for the callback to return before the socket call, because issuing
  there would re-enter the completion already running. While it waits, application code holds the
  claim — and application code is allowed to close this very connection, or to block on anything at
  all. So the closer runs over a parked claim instead of holding for it, and the parked issue that
  follows meets a dead socket: the resume re-reads the marks first, and the socket call's
  `ObjectDisposedException` is caught as the socket failure it is, in both directions, rather than
  thrown on a completion thread where the process dies with it. A frame parked on the send side is
  refused with its segment on `OnPacketSendFailed`, since that is the only channel that can give the
  buffer back.

### 3.3 Development view

Three source projects + three test projects; two demo/infra projects. Source is `netstandard2.1`,
tests are `net8.0`. (Local runs need `DOTNET_ROLL_FORWARD=LatestMajor` because only the .NET 10
runtime is installed.)

### 3.4 Physical view

In-process library. "Deployment" is a NuGet/assembly reference. The only external resources are the
OS socket and the in-process pool arrays (one contiguous `byte[]` per pool). There is no network
topology, no persistence, and no configuration surface.

### 3.5 Scenarios

1. **Happy path:** `PeerClient.TryConnect` → `OnPeerConnected(peer)` → app wires
   `peer.Connection.Transport` events → `SerializeAndEncrypt` + `Send` out; `OnPacketReceived` in →
   `DecryptAndDeserialize` → handler.
2! **Server:** `PeerServer.TryStartListening` + `AcceptConnection` (one-shot) → a `Peer` per client.
3! **Graceful close:** `peer.DisconnectAsync()` (or the peer's `DisconnectAsync`) → FIN (the 'finish' flag) →
   `Connection.Disconnected` fires exactly once.
4! **Error handling:** pool exhausted, malformed frame, socket reset — surfaced as
   `TransportError` events (transport) and `PacketError` tuple returns (presentation). A socket
   failure is coded by what it says, not merely by having happened: a code that names a dead
   connection is reported as `SocketDisconnected` beside a graceful FIN, and only the codes that
   describe a local socket problem stay `SocketError`.

***

## 4. Fitness Functions (what "good" is measurable as)

| Fitness | Target | How to measure |
| --- | --- | --- |
| **Zero-copy** | Zero heap allocations on the serialize/receive hot path | Measured stage by stage against a duration-matched idle control in the same process: segment rental **0.000 bytes**, a frame issued on the send path **0.0285 bytes** against **0.0038** for the same frame over a raw `Socket` with no library in sight, and **104 bytes on the issuing thread across 300,000 sends** — the same 104 the raw loop costs, i.e. nothing per frame. `SegmentedBufferTests.ReservingAndReleasing_AllocatesNothing` pins the rental path. To re-measure: one process, a duration-matched idle control alongside the loaded run, `GC.GetAllocatedBytesForCurrentThread()` on the issuing thread, and a peer that keeps the queue full so the inline-completion path is the one being sampled. (A measurement pass is also what found the reservation path allocating a 64-byte delegate per rental — the harness has to be doubted before the number is believed: a warm-up that is not warm, a control that is not idle, a counter that counts another thread, and a peer slower than the reader all produce a clean-looking zero.) |
| **Per-connection footprint** | Measured and published, not assumed: ~20 KB managed at the default 256 × 32 pool | Measure one connection per configuration (`GC.GetTotalAllocatedBytes` across a connect/accept pair, minus the socket pair's own cost): the two segment pools dominate, and their per-slot bookkeeping — the free queue's nodes and the allocation flags array — grows with slot **count**, not with slot size. So `SegmentCount` is the lever at scale (256 × 32 defaults to roughly 20 KB per connection managed), and a connection that needs big packets wants a bigger `SegmentSize` and fewer slots, not more of both. |
| **No pool leak, no shared slot** | The free list holds every slot **exactly once**: none missing (a leak), none doubled | The free-list *contents*, not just `FreeCount`: a slot released while a second owner still holds it returns to the list once and the count still reads full, while two connections write into one buffer. Asserted at teardown by the close chaos soaks (`CloseChaosSoakTests`, `CloseRaceSoakTests`), which also check that a delivered payload still holds the bytes that were sent. |
| **Flat stack under a saturated peer** | Back-to-back inline completions must not grow the stack: depth stays constant however deep the peer's queue is, in both directions | `InlineCompletionSoakTests`: 200,000 frames with a peer writing as fast as it can, re-arming from the delivery callback and pumping from `OnPacketSent`, with nesting sampled on every completion. Measured depth 1, ceiling 4. Before the fix this aborted the process with a stack overflow between roughly 8,000 and 10,000 back-to-back deliveries — about a megabyte of buffered bytes, an ordinary burst — so the test is checked by removing the guard and watching it die of the stack overflow rather than fail an assertion. The re-entrant call still answers synchronously (a drained pool refuses the thread that asked, not an event), which the third test in that file pins. |
| **Continuous receive costs nothing per packet, and hides nothing** | One `ReceiveContinuousAsync()` delivers a whole saturated burst with the delivery callback never re-arming, at the same flat depth as the manual loop; a pool the subscriber filled stops the pump and says so **once**; a close from inside the delivery still returns with every slot back | `ContinuousReceiveSoakTests`: 50,000 frames on one arm (measured depth 1, ceiling 4, and the depth assertion is live — it fails when the ceiling is set to 0), the same mode driven with a handler that re-arms by hand, a 4-slot pool with a subscriber that keeps everything (stall at the fourth delivery, one report, one freed slot buys exactly one more packet and the pumping resumes, two stalls two reports), `Dispose` from the delivery callback on a measured thread with the receive pool compared against its pre-arm baseline, and `StopContinuousReceive` mid-packet (the packet in hand is delivered, nothing after it is read, and the next read is the application's). |
| **Close from inside a callback** | Ending the connection while a re-arm from that same callback is still parked must return, not hold: a handler closing the connection it is reporting on is the normal disconnect path, and the packet or frame the callback asked for is refused with a report rather than vanishing | `InlineCompletionSoakTests`: close, `Dispose` and `MarkDisconnected` each driven from the delivery callback and from `OnPacketSent`, with the scenario on a background thread so a hang fails by name. Checked by mutation: make a parked claim look like a plain claim and both close tests stop inside the close instead of failing an assertion. |
| **Latency** | No task/await/allocation on the I/O completion path, and no hold the platform sneaks in: Nagle is off on every socket the transport carries | Code inspection (SAEA only); microbenchmark send/recv round trip. The Nagle half is asserted (`PacketSizingTests`, `SocketLatencyOptionTests`) because loopback acknowledges instantly and cannot show the stall — an option query on the socket the library actually configured is the only honest check available here. |
| **No silently truncated frame** | A payload this connection cannot frame is declined before anything is claimed, and no legal pool sizing can hold one | `PacketSizingTests`: the ceiling checked at both limits and inclusive at the boundary, a refusal that leaves the segment, the send slot and the wire untouched, `PacketTooLarge` distinguished from `InvalidSegment`, and the invariant restated for every allowed slot size (ceiling + prefix fits the slot, ceiling fits the prefix). |
| **Correctness** | 100% test pass; idempotent release; no double-release; exactly-once `Disconnected`; a stranger's bytes never reach an exception on a completion thread | `dotnet test` baseline + the race/close-protocol tests + model-based fuzzers on both remote-facing parsers (`FrameFuzzTests`, `PayloadFuzzTests`): every byte stream is also read by an independent reference parser, and the two must agree on what was delivered and how the stream ended. Validated by mutation — removing a guard is caught, and an oversized-frame guard removed turns one peer's header into a process abort. |
| **Teardown safety** | No deadlock or throw when dispose/disconnect race an in-flight op; every connection reports its close exactly once; no close outlives its budget | The close chaos soaks: mixed FIN/RST/dispose-vs-disconnect fates over real sockets, a listener and a connector disposed mid-storm, `DisconnectAsync` against `Dispose` (overlap measured, not assumed), and a 240-connection mass teardown with the slowest single close bounded. Each run asserts its own premise, so a soak that stopped racing fails instead of passing quietly. |
| **Encryption under churn** | One encryptor instance per connection, every frame decrypted to the exact bytes that were sent, no slot left held by a connection that died mid-flight | `EncryptionChurnSoakTests`: real `PeerServer`↔`PeerClient` traffic over loopback, payloads tagged by the connection that sent them and cipher instances logging the tags they touch (so a per-connection object that became shared names itself), a chained cipher that corrupts itself if the overlapping spans are read in the wrong order, mixed teardown fates, and a measured premise that a close actually landed on frames still inbound. Fails if the churn stops happening. |
| **Reason codes worth reading** | A socket failure is reported as the thing it says: a code naming a dead connection is a disconnect, not a catch-all | `SocketFailureClassificationTests`: the mapping table, plus a real RST over a real socket demanding the disconnect answer (the transport used to report a peer's reset as an unclassified socket error, which its own consumers had already stopped being able to tell apart). |
| **Versatility** | Configurable pool size & max packet size; optional encryption; dependency-injection (DI)-resolvable handlers | API surface — pool sizing is now met via `TransportOptions` (see [`Decision-Log.md`](Decision-Log.md), P4). |

***

## 5. Quality Attribute Scenarios (ATAM-style, where ATAM = Architecture Tradeoff Analysis Method)

| # | QA | Stimulus | Scenario | Target |
| --- | --- | --- | --- | --- |
| 1 | Performance | A client sends a 64-byte packet | Single round trip over loopback | No task creation, no GC on the path; completion via SAEA callback. |
| 2 | Scalability | hundreds of thousands of concurrent peers | Each peer has its own socket + 2 pools | Per-connection isolation; no shared mutable state across peers. |
| 3 | Availability | A peer's connection resets mid-transfer | App observes `SocketError` + `IsConnected=false` | No hang; app can reconnect; exactly-once `Disconnected` on the next teardown. |
| 4 | Modifiability | Add a new packet type | Implement `IPacket`, `RegisterHandler<T>` | No change to transport/session; one registry line. |
| 5 | Modifiability | Swap the encryption scheme | Provide a new `IPacketEncryptor` | No change outside the presentation layer. |
| 6 | Security | Enable encryption | Supply an encryptor factory per connection | In-place encrypt/decrypt; app owns key/IV lifecycle. |
| 7 | Modifiability | Need packets larger than the default segment | Configurable via `TransportOptions` (see [`Decision-Log.md`](Decision-Log.md), P4) | Larger pool → larger max packet. |

***

## 6. Cross-Cutting Architectural Concerns

- **Segment ownership transfer.** The single most important invariant: exactly one owner at a time,
  release is idempotent, and every library exit path (success, failure, dispose race) returns the
  segment to its pool. User callbacks (handlers, factories, subscribers) are contracted not to
  throw; a throw is a documented foot gun that propagates — on a socket-completion thread it
  crashes the process — rather than being contained. This is why `Release()`/`ReleaseMemory` are
  idempotent and why the transport's dispose "sweeps" in-flight fields.
- **The close protocol.** The lock-free teardown (see §3.2 and [`Decision-Log.md`](Decision-Log.md))
  is the highest-complexity area and the main maintenance risk. Its guarantee is that teardown is
  exactly-once, cannot deadlock, and never leaves an awaiter hanging.
- **Two independent 2-byte headers.** The transport length prefix (in `Transport`) and the
  presentation packet-ID header (in `PresentationHeader`, written after the transport one) are
  separate by design. The transport is deliberately ignorant of the presentation header.
- **Asymmetric error model.** The *transport* reports both success and failure via **events**; the
  *presentation* layer reports outcomes via **return tuples** and has **no events**. The app stitches
  the two idioms together (see [`Decision-Log.md`](Decision-Log.md), P6).

***

## 7. Design decisions & rationale

The library makes a small number of deliberate choices that trade one quality for another. Each is
stated here as *why*; the full evidence and change history is in [`Decision-Log.md`](Decision-Log.md).

- **Segment ownership is a first-class invariant.** Every `Segment` has exactly one owner at a
  time; `Release()` is idempotent; every library exit path — success, failure, dispose race —
  returns the segment to its pool. User callbacks must not throw (a documented foot gun, not a
  contained failure). This is what makes the pooling leak-free and is the single most important
  rule to preserve in any change.
- **A packet *is* a segment owner (`IPacket : ISegmentManager`).** The coupling is deliberate, not
  accidental: the segment/pool are genuinely a transport concern, and serialization is zero-copy
  precisely because a packet writes into the destination transport's own pooled buffer. The cost — a
  packet can only be serialized via a live transport, and app packet types carry `Segment` /
  `PacketSize` machinery — is accepted as the price of zero-copy. (Decision-Log, P1 and P7.)
- **Two-tier error reporting.** The *transport* reports both success and failure via **events** (I/O
  completion is inherently asynchronous — a packet arriving is not the result of a call you made);
  the *presentation* layer reports outcomes via **return tuples** (serialize/deserialize are pure,
  synchronous operations). The app stitches the two idioms. (Decision-Log, P6.)
- **Single-flight, pool-buffered I/O; no application-level queue.** One send and one receive in
  flight per direction; a concurrent call is rejected, not queued. The segment pools are the
  buffering, and the OS socket buffer + TCP window are the real backpressure. A deliberate trade-off
  favoring simplicity, steady-state latency, and zero-allocation over throughput buffering, paying
  in burst latency (a per-packet re-arm between delivered packets), and that cost is now optional:
  `ReceiveContinuousAsync` lets the transport re-arm itself between packets while the pools stay the
  only buffer and backpressure stays the subscriber's — a full pool stops the pump and is reported
  once, so nothing queues and nothing is dropped. (Decision-Log, P8.)
- **Configurable pools.** `TransportOptions` (segment size × count, threaded through every factory)
  makes the pool — and thus the maximum packet size — configurable, with the original 256×32 as the
  default. (Decision-Log, P4.)
- **A named success value.** `PacketError.None` (== 0) makes "success" explicit rather than a magic
  `0` / `default`. (Decision-Log, P3.)
- **A lock-free, exactly-once teardown protocol.** A connection tears down safely even when
  disconnect and dispose race an in-flight operation: a close never outruns a starter that has
  claimed but not yet issued, and runs over operations already in flight. The `Disconnected` report
  fires exactly once and teardown cannot deadlock. The full state machine and invariants live in
  [`Decision-Log.md`](Decision-Log.md). (Decision-Log, P2.)
- **The server's dispose protocol.** `ServerConnector` is one-shot; the narrow window where a
  completed-but-undelivered accept could leak one socket is documented, and the safe shutdown
  (`StopListening` → bounded `IsAcceptPending` wait → `Dispose`) is the contract. (Decision-Log, P5.)
