# DuneNetworking — API Reference

A layered networking library for games and real-time applications. Three stacked layers, each referencing only the one below it:

```
DunePresentation → DuneSession → DuneTransport
```

Consumers depend on `DunePresentation`. Lower layers are implementation detail.

> This reference is generated from the current source on `dev`. If a signature here disagrees
> with your checkout, the source is the source of truth.

***

## Contents

### DuneTransport

* [`ITransport`](#itransport) / [`Transport`](#transport)
* [`TransportOptions`](#transportoptions)
* [`TransportError`](#transporterror)
* [`ISegmentManager`](#isegmentmanager)
* [`SerializeResult`](#serializeresult) / [`DeserializeResult`](#deserializeresult)
* [`Segment`](#segment)
* [`SegmentedBuffer`](#segmentedbuffer)

### DuneSession

* [`IConnection`](#iconnection) / [`Connection`](#connection)
* [`IClientConnector`](#iconnectclient) / [`ClientConnector`](#clientconnector)
* [`IServerConnector`](#iconnectserver) / [`ServerConnector`](#serverconnector)

### DunePresentation

* [`IPeer`](#ipeer) / [`Peer`](#peer)
* [`IPeerClient`](#ipeerclient) / [`PeerClient`](#peerclient)
* [`IPeerServer`](#ipeerserver) / [`PeerServer`](#peerserver)
* [`PacketError`](#packeterror)
* [`IPacket`](#ipacket)
* [`PacketRegistry`](#packetregistry)
* [`IPacketEncryptor`](#ipacketencryptor)

### Data Flow

* [Send path](#send-path)
* [Receive path](#receive-path)

***

## DuneTransport

Raw byte send and receive with I/O error notification. Length-prefixed framing (2-byte
little-endian). Pooled segment memory. No socket lifecycle management — the owning layer
provides the `Socket` and owns it.

The library is entirely callback-driven via `SocketAsyncEventArgs`. There are no
task/async-await APIs at this layer; the application owns all scheduling.

***

### `ITransport` / `Transport`

Asynchronous socket transport with two-phase (header → payload) receive and length-prefixed send.

**Namespace:** `DuneTransport.Transport.Interface` (interface), `DuneTransport.Transport` (class)

```C#
interface ITransport : IDisposable
class Transport : ITransport
```

#### Constructor

```C#
new Transport(Socket socket)
new Transport(Socket socket, TransportOptions options)
```

| Parameter | Type     | Description                                      |
| --------- | -------- | ------------------------------------------------ |
| `socket`  | `Socket` | An already-connected TCP socket. Must not be null. |

**Throws:** `ArgumentNullException` if `socket` is null.

Two independent segment pools are created internally (one for sending, one for receiving),
a default [`SegmentedBuffer`](#segmentedbuffer) each (256 bytes × 32 segments), or a differently-sized pool when the overload with [`TransportOptions`](#transportoptions) is used.

#### Properties

| Property        | Type   | Description                                                                                                                  |
| --------------- | ------ | ---------------------------------------------------------------------------------------------------------------------------- |
| `IsConnected`   | `bool` | `true` while the socket is alive. Set to `false` on FIN (peer closed) or on a hard socket error. `Dispose()` also clears it. |
| `IsDisposed`    | `bool` | `true` after `Dispose()` is called.                                                                                          |
| `ReceiveArmed`  | `bool` | `true` while a `ReceiveAsync()` operation is in flight. Use this instead of tracking your own "receive armed" flag.          |
| `SendArmed`     | `bool` | `true` while a `SendAsync()` operation is in flight. Use this instead of tracking your own "send armed" flag.                |
| `IsContinuousReceive` | `bool` | `true` while this connection is in continuous receive mode (see `ReceiveContinuousAsync`). Reports the mode on record, not whether a read is armed: it is still `true` when the pump has stopped because the receive pool ran dry. |
| `MaxPacketSize` | `int`  | The largest payload `SendAsync()` accepts on this connection: the smaller of the space one slot has left after the 2-byte length prefix, and the longest length those 2 bytes can describe (65,535). Above it `SendAsync()` declines with `PacketTooLarge`. Read this rather than deriving it from `TransportOptions`, which the code sizing a packet may not have chosen. |

#### Methods

***

#### `TryReserveSendPacket`

Rents a segment from the send pool for serializing a packet.

```C#
bool TryReserveSendPacket(out Segment segment)
```

| Parameter | Type          | Description                                                                                                                                                                     |
| --------- | ------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `segment` | `out Segment` | On success, the rented segment. `segment.Memory` is pre-sliced from byte 2 (after the 2-byte length header). Write payload starting at offset 0 of the span. On failure, `default`. |

**Returns:** `true` if a segment was rented; `false` if disposed or the pool is exhausted.

> Note: the presentation-layer [`Peer`](#peer) calls this for you through
> [`ISegmentManager.Serialize`](#isegmentmanager). You only call it directly if you drive
> a [`Transport`](#transport) without the presentation layer.

***

#### `SendAsync`

Attempts a send. Prepends a 2-byte little-endian length header and initiates the socket send. **The
attempt's synchronous answer comes back from the call**; the completion events carry only what could
not be known on this thread.

```C#
TransportError SendAsync(Segment packet, int packetSize)
```

| Parameter    | Type      | Description                                                   |
| ------------ | --------- | ------------------------------------------------------------- |
| `packet`     | `Segment` | A segment obtained from `TryReserveSendPacket`.               |
| `packetSize` | `int`     | The number of payload bytes to send (excluding the 2-byte header). |

**Return value:** `TransportError.None` means the attempt was **accepted** — the transport took the
segment, and the outcome arrives on `OnPacketSent` or `OnPacketSendFailed`. Any other value is a
**decline**: nothing was sent, no event fires, and the segment is still yours to release.

**Behavior:**

* One send in flight at a time. A concurrent call is declined with `SendAlreadyPending` — it is not queued.
* Declines (no event, caller keeps the segment): `ObjectDisposed`, `SocketDisconnected`,
  `SendAlreadyPending`, `PacketTooLarge` (a payload above `MaxPacketSize`, checked before the
  operation slot is claimed because the answer does not depend on the socket), `InvalidSegment`
  (a segment from another pool), and `SocketError` observed while issuing.
* Accepted then successful: the transport releases the segment and fires `OnPacketSent`.
* Accepted then failed: the segment **returns to you** on `OnPacketSendFailed`, and you decide —
  retry with the same segment or `Release()`.
* A completion may run **on the calling thread** when the socket completes synchronously; the report
  is the same either way.

> **Why declines are not events.** A decline is an answer to a call, on the thread that has to act on
> it. Routing it through `OnPacketSendFailed` re-entered the caller's own failure handler from inside
> the caller's own call, and lost the segment whenever nobody happened to be subscribed. This is the
> same rule the connectors already follow ("no event fires for a declined start").

> **Retry contract:** while a failure is unresolved the send slot is free, but you must not start a
> *different* packet until the failed one is retried or released. The library provides no ordering or
> queuing guarantees.

**Example:**

```C#
transport.OnPacketSendFailed += (t, seg, error) =>
{
    // The attempt was accepted and then failed: the segment is ours again here.
    if (wantToRetry(error)) t.SendAsync(seg, segSize);
    else                    seg.Release();
};

var decline = transport.SendAsync(segment, size);
if (decline != TransportError.None)
    seg.Release();   // never left our hands; nobody else can free it
```

***

#### `ReceiveAsync`

Begins an asynchronous receive. Arms the receive pipeline (header phase → payload phase → deliver).

```C#
TransportError ReceiveAsync()
```

**Return value:** `TransportError.None` means the receive is **armed**. Any other value is a
**decline** — nothing was armed and no event fires: `ObjectDisposed`, `SocketDisconnected`,
`ReceiveAlreadyPending`, or `PoolExhausted`. A decline is the caller's "wait and try again" or
"this peer is gone" signal, and it is the only way those two arrive.

**Behavior:**

* One receive in flight at a time; a concurrent arm is declined with `ReceiveAlreadyPending`.
* On delivery: fires `OnPacketReceived` with segment ownership transferred to the subscriber. With **no
  subscriber** the transport releases the segment itself — a packet nobody will read goes back to the pool
  instead of leaking a slot forever.
* When an **armed** receive ends in failure: fires `OnPacketReceiveFailed`. No segment is passed — any
  rented segment was already released by the transport, which owned it.
* Does **not** re-arm after completion. The application must call `ReceiveAsync()` again — and
  re-arming from inside `OnPacketReceived` is the intended pattern. It answers synchronously, exactly
  as an arm made anywhere else does (an exhausted pool refuses *this* call, it does not arrive later as
  an event), while the socket call itself is carried by the loop that is already delivering. That split
  is what keeps the stack flat: a completion whose data is already available runs on the frame that
  issued it, so a callback that re-entered the socket directly nested a frame per delivered packet and
  a peer with a full queue aborted the process after roughly 8,000 back-to-back deliveries.
  `InlineCompletionSoakTests` holds the line; `SendAsync` has the same guarantee for a sender that
  issues the next packet from `OnPacketSent`.
* A re-arm is therefore a **claim held across application code**, and that is the only claim a close
  is allowed to run over: closing or disposing the connection from inside `OnPacketReceived` (or
  `OnPacketSent`) is normal — a packet that ends the connection ends it — and a close that held for
  this claim would be that handler waiting for itself, forever. The read or packet the callback asked
  for is then **refused rather than lost**: it is reported once, on the channel that owns it, with the
  segment returned where there is a segment to return (`OnPacketSendFailed`), so nothing the callback
  was promised has to be taken back.

**Example:**

```C#
transport.OnPacketReceived += (t, seg) =>
{
    // process seg.Memory.Span
    seg.Release();
    var decline = t.ReceiveAsync();          // re-arm
    if (decline == TransportError.PoolExhausted || decline == TransportError.ReceiveAlreadyPending)
        ScheduleRetry();                     // nothing is in flight; nobody else will re-arm us
};
```

**Example:**

```C#
transport.OnPacketReceived += (t, seg) =>
{
    // process seg.Memory.Span
    seg.Release();
    t.ReceiveAsync();  // re-arm
};

transport.ReceiveAsync();  // initial arm
```

#### `ReceiveContinuousAsync` / `StopContinuousReceive`

Puts the connection in **continuous receive mode**: the transport re-arms itself after each delivery,
so one call keeps packets coming instead of one call per packet.

```C#
TransportError ReceiveContinuousAsync()
bool StopContinuousReceive()
```

**Return values:** `ReceiveContinuousAsync` answers exactly like `ReceiveAsync` — `None` means the
mode is on and a read is armed; anything else is a decline that armed nothing, fired no event, and
left the mode as it found it (off if this call is what would have turned it on, still on if it was on
already and this was only an extra arm that could not be honoured). `StopContinuousReceive` returns
`true` if the mode was on and is now off, `false` if it was already off.

**What the mode does not change** — all four of these have their own test, because a pump that broke
any one of them would still deliver packets and look healthy:

* **The stack stays flat.** The pump runs on the frame that has been delivering since the burst
  started, exactly like a callback that re-arms itself: 50,000 back-to-back frames on one arm are
  delivered at depth 1. A pump written as a call to itself would walk the stack down the way the
  naive re-arm used to.
* **Backpressure is still the subscriber's.** Every delivered packet holds a pool slot until the
  subscriber releases it, so a subscriber that falls behind fills the receive pool and the pump stops
  there — with **one** `OnPacketReceiveFailed(PoolExhausted)`, then silence. It does not poll, retry
  or spin for a slot. Release what you hold and call `ReceiveAsync()` (or this again) to resume; the
  mode stays in force, so that one read restarts the pumping.
* **A close still ends everything.** The pump owns no state a close waits on that only the pump can
  clear: from the outside it is the same claim / in-kernel / settled sequence a re-arming subscriber
  produces, so `Dispose` from inside `OnPacketReceived` returns and every slot the transport still
  leased goes back to its pool.
* **An explicit arm and the pump cannot both own the next read, and neither one blocks the other.**
  A re-arm made from inside the delivery callback is honoured first and the pump stands down for that
  packet (so a handler written before this mode existed keeps working on top of it). An arm made from
  anywhere else competes for the one slot: whichever wins gets the packet, the other is declined with
  `ReceiveAlreadyPending`, and the pump — having lost its claim — withdraws the mode, because a
  reader that asks for the next packet by hand has taken the connection back. `StopContinuousReceive`
  is the deliberate way to end it, and it takes effect after the packet in hand: a handler that
  decides mid-packet that this peer has had enough keeps the packet it holds and reads nothing after.

**Example:**

```C#
transport.OnPacketReceived += (t, seg) =>
{
    Handle(seg.Memory.Span);
    seg.Release();                       // no re-arm here; the transport does it
};

var decline = transport.ReceiveContinuousAsync();
if (decline != TransportError.None) HandleDecline(decline);

transport.OnPacketReceiveFailed += (t, error) =>
{
    if (error == TransportError.PoolExhausted) _needToCatchUp = true;  // pump stopped; resume when drained
    else if (IsFatal(error)) t.Dispose();
};
```

#### Flow control (no application-level queue)

There is no application-level queue or internal packet buffer — the **segment pools** are the buffering:

* **The pools are a bounded buffer.** Each direction owns a pool (32 segments by default, configurable via `TransportOptions`). You can therefore stage multiple serialized packets ready to send, and multiple raw received `Segment`s ready to deserialize — up to one per free pool slot. This is not an app-level queue; it is the pre-allocated, zero-allocation buffer the whole design is built on.
* **Send is single-flight and reject-not-queue.** Only one `SendAsync` can be in flight; a concurrent second call is *declined* with `SendAlreadyPending` (returned, not announced) rather than being queued. The app drains its staged packets one at a time, gated on `OnPacketSent` / `SendArmed`. The library provides no ordering or queuing.
* **Receive is single-flight, app-driven.** One `ReceiveAsync` delivers one complete packet; you re-arm per packet, and the raw `Segment`s can be staged in the pool before you deserialize them. `ReceiveContinuousAsync` moves that re-arm inside the transport — the same one packet at a time, the same pool-bounded buffering, one less call per packet.
* **Where the backpressure actually is.** The OS socket buffer + the TCP window are the real backpressure, not the library. Re-arming per packet doubles as a natural, app-side throttle (the socket is only read as fast as you process). The pool size is the coarse upper bound — once exhausted you get `PoolExhausted` (reserve) / `SendAlreadyPending` (send), i.e. a "slow down or drop" signal rather than a smooth throttle.
* **Zero-copy scope.** The packet serializes directly into the send segment (a pre-registered region), so there is no application-level copy between serialization and the socket call. The OS still performs the user→kernel copy into the socket buffer on a standard TCP send; true cross-socket zero-copy would require shared-memory / mmap, which this library does not use.
* **The per-packet re-arm is optional; the backpressure is not.** [`ReceiveContinuousAsync`](#receivecontinuousasync--stopcontinuousreceive) removes the round-trip by letting the transport re-arm between packets. It deliberately does not drain the socket into every free slot or keep a read permanently armed: the pool stays the only buffer, a full pool still stops the reading and says so once, and the teardown protocol is untouched because the pump is the same claim sequence an application-driven loop produces. What it buys is the burst cost of one call per packet — nothing else changes.

***

#### `Dispose`

Cleans up Transport resources.

```C#
void Dispose()
```

**Behavior:**

* Idempotent — safe to call multiple times.
* Releases whatever segment the in-flight fields still hold (release is idempotent).
* Unwires and disposes each direction's `SocketAsyncEventArgs` only when that direction has no pending operation.
* Sets `IsConnected` to `false` and `IsDisposed` to `true`.
* Does **not** close the socket — the owning layer does that.
* No events fire after `Dispose()` completes.

***

#### Events

| Event                   | Signature                                                 | Description                                                                                                                                     |
| ----------------------- | --------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------- |
| `OnPacketReceived`      | `Action<ITransport, Segment>?`                           | Fired when a complete framed packet is received. Segment ownership **transfers** to the subscriber. Subscriber must call `Release()` when done. |
| `OnPacketSent`          | `Action<ITransport>?`                                    | Fired when a send completes successfully. Segment already released.                                                                             |
| `OnPacketSendFailed`    | `Action<ITransport, Segment, TransportError>?`           | Fired when a send fails. Segment ownership **transfers** to the subscriber. Subscriber must retry or release.                                   |
| `OnPacketReceiveFailed` | `Action<ITransport, TransportError>?`                    | Fired when a receive fails. No segment passed.                                                                                                  |

**See also:** [`TransportError`](#transporterror) for error codes.

***

### `TransportError`

Reason codes surfaced with Transport failure events.

**Namespace:** `DuneTransport.Transport`

```C#
enum TransportError
```

| Value                   | Meaning                                                                             |
| ----------------------- | ----------------------------------------------------------------------------------- |
| `SocketError`           | Socket failure that does **not** say the connection is gone: a local resource or permission problem, an operation the local stack interrupted, or a code the transport does not recognise. |
| `PoolExhausted`         | Segment pool had no free segment.                                                   |
| `ProtocolError`         | Peer sent a malformed frame (zero-length or oversized payload).                     |
| `InvalidSegment`        | The segment is not a slot of this transport's send pool.                          |
| `PacketTooLarge`        | Payload longer than `MaxPacketSize` — declined, never truncated.                   |
| `ObjectDisposed`        | Operation called on a disposed Transport.                                           |
| `SocketDisconnected`    | The connection is over: FIN received, or a socket error whose code says the connection died. |
| `ReceiveAlreadyPending` | Reentrant `ReceiveAsync()` call.                                                    |
| `SendAlreadyPending`    | Reentrant `SendAsync()` call.                                                        |

**A socket error is reported as the thing it says.** One question decides which of the two socket
codes an application gets: *does this operating-system code say the connection is gone?* A reset, an
aborted connection, a host or network that stopped answering, a socket shut down from under the
operation — each answers yes, and each is reported as `SocketDisconnected`, beside a graceful FIN.
Everything else is `SocketError`.

The transport marks the connection dead either way — a stream it cannot trust is not a stream — but
it will not claim the peer went away when the operating system did not say so. The split matters
because a reconnect policy is written against the first group and a bug report against the second:
every socket failure used to arrive as `SocketError`, the peer's reset included, so the code for the
ordinary death of a connection came from the one bucket that does not mention the connection dying.

Note that `SocketException.SocketErrorCode` is a .NET error number, not the platform's (`10054` for
a reset, where `NativeErrorCode` is the raw `104`); classifying on the wrong one silently classifies
nothing.

***

### `ISegmentManager`

The segment lifecycle contract: reserve → serialize → release, or deserialize → release.
Implemented by [`IPacket`](#ipacket). This is a **default interface method (DIM)** interface —
`Serialize` and `Deserialize` are provided by the interface and orchestrate the abstract hooks
`OnSerialize` / `OnDeserialize`.

**Namespace:** `DuneTransport.BufferManager.Interface`

```C#
interface ISegmentManager
```

#### Properties

| Property     | Type      | Description                                                            |
| ------------ | --------- | ---------------------------------------------------------------------- |
| `Segment`    | `Segment` | The rented segment. Set by `Serialize()`, released by `Deserialize()`. |
| `PacketSize` | `int`     | Total packet size in bytes (including the framing the implementor owns). |

#### Abstract methods (implement in your packet)

| Method          | Returns | Description |
| --------------- | ------- | ----------- |
| `OnSerialize()` | `bool`  | Writes the packet's own fields into `Segment` and sets `PacketSize`. **Must not throw** — report failure by returning `false`. |
| `OnDeserialize()` | `bool` | Reads the packet's own fields from `Segment`. **Must not throw** — report failure by returning `false`. |

#### Default methods (provided by the interface)

| Method                                                                          | Returns           | Description                                                                                                                       |
| ------------------------------------------------------------------------------- | ----------------- | --------------------------------------------------------------------------------------------------------------------------------- |
| `Serialize(ITransport transport)`                                              | `SerializeResult` | Reserves a segment from `transport`, calls `OnSerialize()`, and returns `Ok` (segment now owned by caller), `PoolExhausted`, or `SerializeFailed`. |
| `Deserialize(Action<Segment, int>? beforeDeserialize = null)`                   | `DeserializeResult` | Invokes the optional `beforeDeserialize` callback, calls `OnDeserialize()`, releases the segment, and returns `Ok` or `DeserializeFailed`. |

> Framing headers and encryption are **not** part of this contract — they are the caller's
> concern (handled by the presentation layer after `Serialize` returns `SerializeResult.Ok`).

> **Why `Serialize` takes an `ITransport`:** this is the zero-copy design, not an oversight.
> `Serialize` rents the send buffer *from the destination transport's pool*
> (`TryReserveSendPacket`) and the packet writes its fields directly into it, so the transmitted
> bytes are never copied. It follows that you cannot serialize a packet "offline" into an
> arbitrary buffer — there is no buffer to write into until a transport's pool provides one. To
> unit-test a packet's field serialization without a transport, drive `OnSerialize()` directly
> against a mock `Segment`.

**See also:** [`SerializeResult`](#serializeresult), [`DeserializeResult`](#deserializeresult), [`Segment`](#segment)

***

### `SerializeResult` / `DeserializeResult`

Outcome codes returned by the [`ISegmentManager`](#isegmentmanager) lifecycle methods. They let the
caller report the correct [`PacketError`](#packeterror) instead of a bare `bool`.

**Namespace:** `DuneTransport.BufferManager.Interface`

```C#
enum SerializeResult
{
    Ok,             // segment reserved + serialized; ownership transfers to caller
    PoolExhausted,  // no segment available; OnSerialize not called
    SerializeFailed // segment reserved but OnSerialize returned false; segment released
}

enum DeserializeResult
{
    Ok,             // OnDeserialize returned true; segment released
    DeserializeFailed // OnDeserialize returned false; segment released
}
```

***

### `Segment`

A rented slice of the pooled buffer. Value type — copies cheaply, but `Memory` always points to the same backing array.

**Namespace:** `DuneTransport.BufferManager`

```C#
struct Segment
```

#### Properties

| Property                | Type                | Description                                |
| ----------------------- | ------------------- | ------------------------------------------ |
| `SegmentIndex`          | `int`               | 1-based index into the pool (readable; set internally). |
| `Memory`                | `Memory<byte>`      | The rented slice.                          |
| `ReleaseMemoryCallback` | `Action<int>`       | Points to `SegmentedBuffer.ReleaseMemory`. |

#### Methods

| Method      | Description                                                                |
| ----------- | -------------------------------------------------------------------------- |
| `Release()` | Returns the segment to the pool. Idempotent — safe to call multiple times. |

> On a failed [`Peer`](#peer) call, the returned segment is `null` (a `Segment?`), **not**
> `default(Segment)`.

***

### `SegmentedBuffer`

Fixed-size memory pool carved from a single contiguous array. Thread-safe.

Rental is allocation-free and stays that way by test, not by inspection:
`SegmentedBufferTests.ReservingAndReleasing_AllocatesNothing` measures 200,000 rentals against
`GC.GetAllocatedBytesForCurrentThread`, and `EveryRental_CarriesThePoolsOneCallback` pins why — one
release callback per pool, handed to every segment, rather than a fresh closed delegate per rental.
What a pool costs is worth measuring rather than assuming, because the surprising half is that its
per-slot bookkeeping (the free queue's nodes, the allocation-flag array) grows with slot **count**
while the data array grows with slot **size**: at the default 256 × 32 a connection carries roughly
20 KB managed, and a connection that needs large packets wants a larger `SegmentSize` and fewer
slots, not more of both. Measure it on one connection per configuration —
`GC.GetTotalAllocatedBytes` across a connect/accept pair, less the socket pair's own cost, in the
same process as an idle control of the same duration.

**Namespace:** `DuneTransport.BufferManager`

```C#
new SegmentedBuffer(int arrayLength = 8192, int segmentCount = 32)
```

**Throws:** `ArgumentOutOfRangeException` if `segmentCount <= 0`; `ArgumentException` if `arrayLength <= 0` or `arrayLength < segmentCount`.

#### Properties

| Property       | Type  | Description                                                   |
| -------------- | ----- | ------------------------------------------------------------- |
| `SegmentSize`  | `int` | Size of each segment in bytes (`arrayLength / segmentCount`). |
| `SegmentCount` | `int` | Total number of segments.                                     |
| `FreeCount`    | `int` | Number of free segments.                                      |

#### Methods

| Method                                                                       | Returns | Description                                                                                             |
| ---------------------------------------------------------------------------- | ------- | ------------------------------------------------------------------------------------------------------- |
| `TryReserveSegment(out Segment)`                                             | `bool`  | Rents a segment. Returns `false` if the pool is exhausted.                                              |
| `ReleaseMemory(int segmentNumber)`                                           | `void`  | Returns a segment to the pool. Idempotent. `ArgumentOutOfRangeException` if out of range.               |

***

### `TransportOptions`

Segment pool sizing. Controls the size of each segment (which caps the maximum packet size) and
the number of segments in each send and receive pool. Thread it through the connectors and peer
factories to override the default pool (256-byte × 32 segments).

**Namespace:** `DuneTransport.Transport`

```C#
sealed class TransportOptions
```

#### Properties

| Property       | Type   | Default | Description                                                                       |
| -------------- | ------ | ------- | ---------------------------------------------------------------------------------- |
| `SegmentSize`  | `int`  | `256`   | Bytes per segment. Caps the packet the connection can carry, and must sit between 3 (length prefix plus one byte) and 65,537 (the longest length the prefix can name, plus the prefix). |
| `SegmentCount` | `int`  | `32`    | Number of segments in each send and receive pool.                                  |
| `NoDelay`      | `bool` | `true`  | Turns Nagle's algorithm off on every socket the transport carries. See below.       |

**`NoDelay` is a latency decision, and the library makes it.** Nagle holds a small write until the
previous one has been acknowledged, so a lone packet on an otherwise idle connection can wait for the
peer's delayed acknowledgement — tens of milliseconds — before it leaves the NIC. This library batches
nothing of its own and hands every packet straight to the socket, so leaving the platform default in
place would have set that hold underneath an ultra-low-latency promise it was never reconciled with.
The option is applied in both directions, on accepted and connected sockets alike, so a socket ends up
where the options say rather than where its caller left it. Set it to `false` for a connection that
streams one large message after another and would rather spend fewer packets than less time; the trade
runs both ways, and switching Nagle off costs wire efficiency, not bytes.

**Sizing is checked where it is configured.** Options that cannot describe a working connection — a
slot too small to hold a frame, one large enough to hold a payload the 2-byte prefix cannot name, a
non-positive count, or a `SegmentSize × SegmentCount` that will not fit one buffer — throw
`ArgumentOutOfRangeException` from the `Transport` constructor instead of turning into a decline on
every send. The upper bound is not tidiness: a bigger slot is big enough to hold a payload whose
length has nowhere to go, and before the check existed such a packet was accepted, its length cast
down to 16 bits, and delivered as a short frame full of a long packet's bytes with nothing reported on
either side.

> `TransportOptions` is how you enlarge the default pool. It is threaded through
> `ClientConnector` / `ServerConnector` / `PeerClient` / `PeerServer` (and, for the lower layers,
> `Transport` / `Connection`). Omitting it (or passing `null`) keeps the 256 × 32 default, whose
> ~252-byte field cap is the default maximum packet payload. A connector you supply yourself
> (`client` / `server` param) governs its own pool and ignores `options`.

***

## DuneSession

Connection lifecycle management. Wraps a socket with a [`Transport`](#transport), exposes
connection state, and runs the disconnect/close protocol.

***

### `IConnection` / `Connection`

Core connection handle. Owns a socket and an embedded transport, and manages graceful disconnect.

**Namespace:** `DuneSession.SocketConnectors.Interface` (interface), `DuneSession.SocketConnectors` (class)

```C#
interface IConnection : IDisposable
class Connection : IConnection
```

#### Constructor

```C#
new Connection(Socket socket)
new Connection(Socket socket, TransportOptions options)
```

| Parameter | Type     | Description                       |
| --------- | -------- | --------------------------------- |
| `socket`  | `Socket` | An already-connected socket. Must not be null. |

**Throws:** `ArgumentNullException` if `socket` is null.

#### Properties

| Property      | Type         | Description                                     |
| ------------- | ------------ | ----------------------------------------------- |
| `IsConnected` | `bool`       | `true` while the connection and its transport are both connected. |
| `Transport`   | `ITransport` | The underlying transport. Use this for all I/O. |

#### Methods

| Method              | Description                                                                                         |
| ------------------- | --------------------------------------------------------------------------------------------------- |
| `DisconnectAsync()` | Graceful socket disconnect (TCP FIN). Single-shot — guarded against disposed and already-disconnected states. |
| `Dispose()`         | Force-completes the connection, disposes the transport, closes the socket. Idempotent. Always raises `Disconnected` exactly once. |

#### Events

| Event            | Signature | Description                                                                                 |
| ---------------- | --------- | ------------------------------------------------------------------------------------------- |
| `Disconnected`   | `Action?` | Raised **exactly once** when the connection is definitively over: graceful disconnect completed, or the connection was disposed (a force completion so an awaiter can never hang). It is a report, not a wait — the connection owns no threads, timers, or tasks. |

**Example:**

```C#
connection.Disconnected += () => { /* cleanup */ };
connection.Transport.SendAsync(segment, size);
// ...
connection.DisconnectAsync();
```

**See also:** [`Transport`](#transport)

***

### `IClientConnector` / `ClientConnector` {#iconnectclient}

Factory for client connections. Handles the TCP handshake and produces an `IConnection` on success.

**Namespace:** `DuneSession.SocketConnectors.Interface` (interface), `DuneSession.SocketConnectors` (class)

```C#
interface IClientConnector : IDisposable
class ClientConnector : IClientConnector
```

#### Constructor

```C#
new ClientConnector()
new ClientConnector(TransportOptions options)
```

#### Properties

| Property      | Type     | Description                                                |
| ------------- | -------- | ---------------------------------------------------------- |
| `IsConnected` | `bool`   | `true` if a connection is currently active.               |

#### Methods

| Method                                   | Returns | Description                                                                                 |
| ---------------------------------------- | ------- | ------------------------------------------------------------------------------------------- |
| `TryConnect(string address, int port, out SocketError error)` | `bool`  | Begins an async TCP connect. `true` = attempt in flight (outcome via `OnConnected`/`OnConnectFailed`); `false` = rejected — `error` says why: `InvalidArgument` (bad address or port), the OS error of a synchronous socket failure, or the catch-all `SocketError` for a state rejection (already connected, a connect in progress, or disposed). A synchronous rejection fires no event. |

#### Events

| Event             | Signature                   | Description                                               |
| ----------------- | --------------------------- | --------------------------------------------------------- |
| `OnConnected`     | `Action<IConnection>?`     | Fires when connect succeeds. Produces a new `Connection`. A successful reconnect disposes the connection it replaces. |
| `OnConnectFailed` | `Action<SocketError>?`     | Fires when a connection attempt fails (asynchronous network outcomes only — synchronous rejections ride `TryConnect`'s return value). Socket disposed. |

**Example:**

```C#
var connector = new ClientConnector();
connector.OnConnected += conn => { /* use conn.Transport */ };
connector.OnConnectFailed += err => { /* handle */ };
connector.TryConnect("127.0.0.1", 5000, out var err); // false => err says why (no event)
```

***

### `IServerConnector` / `ServerConnector` {#iconnectserver}

Factory for server connections. Binds a listening socket and produces an `IConnection` per accepted client. One-shot accept model.

**Namespace:** `DuneSession.SocketConnectors.Interface` (interface), `DuneSession.SocketConnectors` (class)

```C#
interface IServerConnector : IDisposable
class ServerConnector : IServerConnector
```

#### Constructor

```C#
new ServerConnector()            // listen backlog 128
new ServerConnector(int backlog) // custom listen backlog (must be > 0)
new ServerConnector(int backlog, TransportOptions options) // custom pool
```

**Throws:** `ArgumentOutOfRangeException` if `backlog < 1` (parameterized constructor only).

#### Properties

| Property           | Type  | Description                                                   |
| ------------------ | ----- | ------------------------------------------------------------- |
| `IsListening`      | `bool`| `true` if the server is currently listening.                 |
| `IsAcceptPending`  | `bool`| `true` while an accept is armed, or has completed but not yet been delivered. See the dispose note below. |

#### Methods

| Method                                     | Description                                                                                   |
| ------------------------------------------ | --------------------------------------------------------------------------------------------- |
| `TryStartListening(string address, int port, out SocketError error)` | Binds the socket and starts listening. Returns `true` when listening, `false` when the start was declined or the bind failed — `error` says why (`InvalidArgument`, the catch-all `SocketError` for a state rejection such as already listening, or the OS bind error). Single-shot (a second call returns `false`). Never throws; no event fires for a declined start. |
| `AcceptConnection()`                       | Begins an async accept. One-shot — call again after each accept to continue.                   |
| `StopListening()`                          | Closes the listening socket. Existing accepted connections are unaffected.                     |

#### Events

| Event               | Signature                   | Description                                              |
| ------------------- | --------------------------- | -------------------------------------------------------- |
| `OnClientConnected` | `Action<IConnection>?`     | Fires when accept succeeds. Produces a new `Connection`. If no subscriber is attached, the accepted socket is closed. |
| `OnAcceptFailed`    | `Action<SocketError>?`     | Fires when accept fails.                                 |

**Example:**

```C#
var server = new ServerConnector();
server.OnClientConnected += conn => { /* handle client */ };
server.TryStartListening("0.0.0.0", 5000, out var err); // false => err says why (never throws)
server.AcceptConnection();
```

#### Dispose protocol (shutdown)

`Dispose()` never waits on or drains an in-flight accept — it reports accept state via `IsAcceptPending` and leaves the shutdown decision to the caller. If it runs while an accept is armed, an accepted socket that completed but was not yet delivered can stay open until finalization: the connector unwires the accept's completion callback and disposes its `SocketAsyncEventArgs` (which does not close `AcceptSocket`), and closing the *listener* socket does not close an already-accepted socket.

The window is narrow — it requires `Dispose()` to land between the kernel accepting a connection and the completion callback running — and it only opens if the caller skips this protocol. Intended shutdown:

```C#
server.StopListening();              // stop accepting; closes the listener
while (server.IsAcceptPending) { /* bounded wait — spin or await, time it out */ }
server.Dispose();                    // safe: no armed or undelivered accept
```

Once `StopListening()` has run and `IsAcceptPending` has been driven to false (bounded wait), every inbound connection is either already delivered to `OnClientConnected` or closed by the connector, so `Dispose()` cannot leak.

***

## DunePresentation

Packet dispatch, registration, and encryption. The application's primary entry point — it exposes the lower layers in the way the presentation layer sees fit.

***

### `IPeer` / `Peer`

Main handle for a single connection. Provides pure methods for serialization and deserialization — **no internal event subscriptions and no events of its own**. Failure is reported synchronously through the returned `PacketError`, not through events. The application wires `peer.Connection.Transport` events and calls Peer methods on its own threads.

**Namespace:** `DunePresentation.Peer.Interfaces` (interface), `DunePresentation.Peer` (class)

```C#
interface IPeer : IDisposable
class Peer : IPeer
```

#### Constructor

```C#
new Peer(IConnection connection, PacketRegistry packetRegistry, IPacketEncryptor? encryptor = null)
```

| Parameter        | Type                | Description                                             |
| ---------------- | ------------------- | ------------------------------------------------------- |
| `connection`     | `IConnection`       | An active connection to wrap. Must not be null.         |
| `packetRegistry` | `PacketRegistry`    | Registry for incoming packet handler lookup. Must not be null. |
| `encryptor`      | `IPacketEncryptor?` | Optional encryptor for bidirectional encryption. `null` disables encryption. |

**Throws:** `ArgumentNullException` if `connection` or `packetRegistry` is null.

#### Properties

| Property      | Type         | Description                                                        |
| ------------- | ------------ | ------------------------------------------------------------------ |
| `Connection`  | `IConnection` | The underlying connection. Access `Transport` for events and I/O. |
| `IsConnected` | `bool`       | `true` while the underlying connection is active.                  |

#### Methods

| Method                                                  | Returns                                        | Description                                                                                                                           |
| ------------------------------------------------------- | ---------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------- |
| `SerializeAndEncrypt<T>(T packet)` where `T : IPacket` | `(Segment? Segment, PacketError Error)`       | Reserves a segment, serializes the packet's fields, writes the presentation header, and encrypts (if configured). On success returns the framed segment with `Error == 0`; on failure returns a `null` segment and the `PacketError` naming the step that failed (`PoolExhausted`, `SerializationError`, `EncryptionFailed`). The segment is released internally on failure and nothing reaches the wire. |
| `DecryptAndDeserialize(Segment segment)`                | `((IPacket Packet, Action<IPacket> Handler)? Result, PacketError Error)` | Refuses a frame too short to hold a header, then decrypts (if configured), reads the packet ID, looks up the registry, deserializes, and releases the segment. On success returns the packet with its handler; on failure returns a `null` result and the `PacketError` (`ProtocolViolation`, `DecryptError`, `RegistryError`, `DeserializeError`). The segment is released in all cases. |
| `Send(Segment segment, int packetSize)`                 | `TransportError`                               | Begins an asynchronous send: `TransportError.None` when the attempt was accepted (its outcome arrives on the transport's completion events), or the reason it was declined, in which case no event fires and the segment is still the caller's to release. |
| `DisconnectAsync()`                                     | `void`                                         | Graceful disconnect. Delegates to `Connection.DisconnectAsync()`. |
| `Dispose()`                                             | `void`                                         | Disposes the connection. Idempotent. No event unsubscribes — the Peer subscribes to nothing. |

> **No events.** Unlike the transport (which reports I/O through events), the Peer reports
> serialization/deserialization outcomes **synchronously** via the `PacketError` in each return
> tuple. Check the `Error` member (or the null segment / null result) to detect failure.

**Example — threading model:**

```C#
// Wire up once per peer (transport events, not peer events)
peer.Connection.Transport.OnPacketReceived += (t, seg) =>
{
    serializationQueue.Enqueue((peer, seg));
    t.ReceiveAsync();  // re-arm
};
peer.Connection.Transport.ReceiveAsync();  // initial arm

// Serialization thread (receive side)
var (result, error) = peer.DecryptAndDeserialize(segment);
if (result != null)
    processingQueue.Enqueue((result.Value.Packet, result.Value.Handler));

// Serialization thread (send side)
var (seg, sendError) = peer.SerializeAndEncrypt(new ChatMessage { Text = "hello" });
if (seg != null)
    sendQueue.Enqueue((peer, seg.Value, packet.PacketSize));

// Send thread
peer.Send(segment, packetSize);
```

> **Segment ownership note:** `SerializeAndEncrypt<T>` returns a `null` segment on failure —
> do not enqueue it. Check the `Segment` (or `Error`) before calling `Send`. Sending a
> `default(Segment)` will surface as `TransportError.InvalidSegment` on the send side with no
> traceable cause.

**See also:** [`IPacket`](#ipacket), [`PacketError`](#packeterror), [`IConnection`](#iconnection)

***

### `PacketError`

Reason codes returned synchronously by [`Peer`](#peer) serialize/deserialize calls. Each layer
handles its own domain of errors — Transport handles I/O, Presentation handles serialization.

**Namespace:** `DunePresentation.Packet`

```C#
enum PacketError
```

| Value                   | Meaning                                                                             |
| ----------------------- | ----------------------------------------------------------------------------------- |
| `PoolExhausted`         | Underlying segment pool had no free segment when one was needed during serialization. |
| `SerializationError`    | Serialization failed — a field writer returned false during `SerializeAndEncrypt`. |
| `EncryptionFailed`      | The encryptor reported it could not encrypt this packet (`Encrypt` returned false). The rented segment was released and nothing was sent. |
| `DecryptError`          | The encryptor reported it could not decrypt the received frame (`Decrypt` returned false). The frame is released and is never read as a packet. For a stateful transform this means the two sides' streams are no longer aligned, so the frames that follow fail the same way — closing that peer is the application's call. |
| `DeserializeError`      | Deserialize failed (`ReadFieldsFromBuffer` returned false during `DecryptAndDeserialize`). |
| `RegistryError`         | The packet registry failed to resolve the received packet ID.                        |
| `ProtocolViolation`     | The received segment is too small for the 2-byte presentation header — malformed remote input; the segment is released before this code returns. |

> `Error == 0` (the enum default) on a returned tuple means **success**.

***

### `IPeerClient` / `PeerClient`

Factory for client peers. Wraps `IClientConnector` with the packet registry and optional encryption.

**Namespace:** `DunePresentation.Peer.Interfaces` (interface), `DunePresentation.Peer` (class)

```C#
interface IPeerClient : IDisposable
sealed class PeerClient : IPeerClient
```

#### Constructor

```C#
new PeerClient(PacketRegistry registry, Func<IPacketEncryptor>? encryptorFactory = null, IClientConnector? client = null, TransportOptions? options = null)
```

| Parameter        | Type                       | Description                                                             |
| ---------------- | -------------------------- | ----------------------------------------------------------------------- |
| `registry`       | `PacketRegistry`           | Shared packet registry. Must not be null.                               |
| `encryptorFactory` | `Func<IPacketEncryptor>?` | Optional factory invoked per-connection to create encryptors. `null` disables encryption. |
| `client`         | `IClientConnector?`        | Optional connector. A new `ClientConnector` is created if not provided. |
| `options`        | `TransportOptions?`        | Optional pool sizing for the internally-created connector. Ignored when `client` is supplied. |

**Throws:** `ArgumentNullException` if `registry` is null.

#### Properties

| Property      | Type     | Description                                            |
| ------------- | -------- | ------------------------------------------------------ |
| `IsConnected` | `bool`   | `true` if a peer connection is currently active.      |

#### Methods

| Method                                   | Returns | Description               |
| ---------------------------------------- | ------- | ------------------------- |
| `TryConnect(string address, int port, out SocketError error)` | `bool`  | Begins an async TCP connect. `false` + `error` for a synchronous rejection (bad address or port, already connected, an attempt in progress, or disposed — no event). |

#### Events

| Event             | Signature                   | Description                                     |
| ----------------- | --------------------------- | ----------------------------------------------- |
| `OnPeerConnected` | `Action<IPeer>?`           | Fires when connect succeeds. Produces a `Peer`. |
| `OnConnectFailed` | `Action<SocketError>?`     | Fires when a connection attempt fails (asynchronous outcomes only). |

**Example:**

```C#
var registry = new PacketRegistry();
registry.RegisterHandler<ChatMessage>(0x0001, sp => (ChatMessage msg) =>
{
    Console.WriteLine($"[{msg.PacketId}] {msg.Text}");
});

var client = new PeerClient(registry);
client.OnPeerConnected += peer =>
{
    // Wire up transport events
    peer.Connection.Transport.OnPacketReceived += (t, seg) =>
    {
        var (result, error) = peer.DecryptAndDeserialize(seg);
        if (result != null)
        {
            var (packet, handler) = result.Value;
            handler(packet);  // or enqueue for a processing thread
        }
        t.ReceiveAsync();  // re-arm
    };
    peer.Connection.Transport.ReceiveAsync();  // initial arm
};
client.TryConnect("127.0.0.1", 5000, out var err); // false => err says why (no event)
```

***

### `IPeerServer` / `PeerServer`

Factory for server peers. Wraps `IServerConnector` with the packet registry and optional encryption.

**Namespace:** `DunePresentation.Peer.Interfaces` (interface), `DunePresentation.Peer` (class)

```C#
interface IPeerServer : IDisposable
sealed class PeerServer : IPeerServer
```

#### Constructor

```C#
new PeerServer(PacketRegistry registry, Func<IPacketEncryptor>? encryptorFactory = null, IServerConnector? server = null, TransportOptions? options = null)
```

| Parameter        | Type                       | Description                                                             |
| ---------------- | -------------------------- | ----------------------------------------------------------------------- |
| `registry`       | `PacketRegistry`           | Shared packet registry. Must not be null.                               |
| `encryptorFactory` | `Func<IPacketEncryptor>?` | Optional factory invoked per-connection to create encryptors. `null` disables encryption. |
| `server`         | `IServerConnector?`        | Optional connector. A new `ServerConnector` is created if not provided. |
| `options`        | `TransportOptions?`        | Optional pool sizing for the internally-created connector. Ignored when `server` is supplied. |

**Throws:** `ArgumentNullException` if `registry` is null.

#### Properties

| Property      | Type     | Description                                            |
| ------------- | -------- | ------------------------------------------------------ |
| `IsListening` | `bool`   | `true` if the server is currently listening.          |

#### Methods

| Method                                     | Description                  |
| ------------------------------------------ | ---------------------------- |
| `TryStartListening(string address, int port, out SocketError error)` | Binds and starts listening. `false` + `error` for a declined start or bind failure (never throws, no event). |
| `AcceptConnection()`                       | Begins an async accept.      |
| `StopListening()`                          | Closes the listening socket. |

#### Events

| Event             | Signature                   | Description                                      |
| ----------------- | --------------------------- | ------------------------------------------------ |
| `OnPeerConnected` | `Action<IPeer>?`           | Fires when a client connects. Produces a `Peer`. |
| `OnAcceptFailed`  | `Action<SocketError>?`     | Fires when accept fails.                         |

***

### `IPacket`

Application packet abstraction. The application implements field-level serialization; the library
handles the presentation header and buffer slicing.

**Namespace:** `DunePresentation.Packet.Interfaces`

```C#
interface IPacket : ISegmentManager
```

#### Properties to implement

| Property   | Type     | Description                                                                    |
| ---------- | -------- | ------------------------------------------------------------------------------ |
| `PacketId` | `ushort` | Unique identifier for this packet type. Used by [`PacketRegistry`](#packetregistry) for dispatch. |
| `Segment`  | `Segment` | Inherited from [`ISegmentManager`](#isegmentmanager). Rented segment.          |
| `PacketSize` | `int`   | Inherited from [`ISegmentManager`](#isegmentmanager). Total packet size.       |

#### Methods to implement

| Method                                                               | Description                                                 |
| -------------------------------------------------------------------- | ----------------------------------------------------------- |
| `WriteFieldsToBuffer(Span<byte> buffer, out int bytesWritten)`       | Write packet fields into the span (positioned after the presentation header). Report bytes written. |
| `ReadFieldsFromBuffer(ReadOnlySpan<byte> buffer, int length)`        | Read packet fields from the span. Return `true` on success.  |

`OnSerialize()` / `OnDeserialize()` (from [`ISegmentManager`](#isegmentmanager)) are provided by
`IPacket`'s default explicit implementations — you only write the two field methods above.

**Example:**

```C#
public class ChatMessage : IPacket
{
    public ushort PacketId => 0x0001;
    public Segment Segment { get; set; }
    public int PacketSize { get; set; }
    public string Text { get; set; }

    public void WriteFieldsToBuffer(Span<byte> buffer, out int bytesWritten)
    {
        var bytes = Encoding.UTF8.GetBytes(Text);
        bytesWritten = bytes.Length;
        bytes.CopyTo(buffer);
    }

    public bool ReadFieldsFromBuffer(ReadOnlySpan<byte> buffer, int length)
    {
        Text = Encoding.UTF8.GetString(buffer.Slice(0, length));
        return true;
    }
}
```

**Inherited from** **[`ISegmentManager`](#isegmentmanager):** `Serialize`, `Deserialize`, `Segment`, `PacketSize`.

***

### `PacketRegistry`

Thread-safe map from packet IDs to (factory, handler) pairs. Used by the Peer to dispatch received packets.

**Namespace:** `DunePresentation.Packet`

```C#
sealed class PacketRegistry
```

#### Methods

| Method                                                                                                    | Returns | Description                                                                                                                     |
| --------------------------------------------------------------------------------------------------------- | ------- | ------------------------------------------------------------------------------------------------------------------------------- |
| `RegisterHandler<T>(ushort packetId, IServiceProvider serviceProvider, Func<IServiceProvider, Action<T>> handlerFactory)` where `T : IPacket, new()` | `void`  | Registers a handler. `handlerFactory` is invoked immediately with `serviceProvider` to produce the `Action<T>` handler. `T` must have a parameterless constructor. |
| `UnregisterHandler(ushort packetId)`                                                                      | `bool`  | Removes a previously registered handler. Returns `true` if it was found and removed.                                          |

**Throws:**

* `ArgumentNullException` if `handlerFactory` is null.
* `InvalidOperationException` if `packetId` is already registered.

> The `serviceProvider` / `handlerFactory` indirection lets a handler close over resolved
> services (e.g. an injected dependency) at registration time. If you don't need a service
> provider, pass `null` and ignore the parameter:
> `registry.RegisterHandler<ChatMessage>(0x0001, null, _ => msg => { ... });`

**Example:**

```C#
var registry = new PacketRegistry();
registry.RegisterHandler<ChatMessage>(0x0001, serviceProvider, sp =>
{
    var logger = sp.GetRequiredService<ILogger>();
    return (ChatMessage msg) => logger.Log($"[{msg.PacketId}] {msg.Text}");
});
```

***

### `IPacketEncryptor`

Optional symmetric encryption hook. Applied in-place to the framed payload (presentation header +
fields) on both send and receive. The application supplies the implementation.

**Namespace:** `DunePresentation.Encryption.Interface`

```C#
interface IPacketEncryptor
```

#### Methods

| Method                                                                  | Returns | Description                                                     |
| ----------------------------------------------------------------------- | ------- | --------------------------------------------------------------- |
| `Encrypt(ReadOnlySpan<byte> source, Span<byte> destination)`            | `bool`  | Encrypts in place. Source and destination may be the same span. `false` = this packet could not be encrypted. |
| `Decrypt(ReadOnlySpan<byte> source, Span<byte> destination)`            | `bool`  | Decrypts in place. Source and destination are the same span. `false` = this frame is not this transform's plaintext. |

**The two calls are not handed the same shapes**, and an implementation has to be written for both:

* **Out** — `source` is exactly the frame (presentation header + fields); `destination` is the whole
  send slot, so it can be **longer** than `source`. Walk `source`, never `destination`, or you
  encrypt bytes the sender never meant to send.
* **In** — `source` and `destination` are the same span, sliced to the frame, so both are exactly as
  long as the frame. In place is exact here, which is what lets a cipher decrypt without a scratch
  buffer.
* **A failure is a `false` return, never a throw.** `false` means "no usable bytes": the caller
  releases its buffer and answers with `PacketError.EncryptionFailed` on the send path or
  `PacketError.DecryptError` on the receive path, so the pool stays whole and the application sees a
  code. The library will not catch an exception for you: a throw escapes the socket-completion
  callback and takes the process with it, and it loses the segment it was holding — permanently, one
  slot per throw, until that connection's pool cannot carry a packet.

One instance is created **per connection** (the factory is invoked once per connection, on both
`PeerServer` and `PeerClient`), so encryption state is per-connection by construction. That is the
guarantee an application leans on when it puts a chain, a counter, or a per-session key in here.

These shapes and that per-connection isolation are asserted, not just documented:
`EncryptionChurnSoakTests` pins the spans handed to an encryptor and proves no instance ever carried
traffic for two connections, under connection churn over real sockets.

***

## Data Flow

### Send Path

```
Serialization thread
  var (seg, err) = peer.SerializeAndEncrypt<T>(packet)
    → packet.Serialize(transport)         // ISegmentManager: reserve segment, call OnSerialize
      → TryReserveSendPacket(out seg)     // rent segment (Slice past the 2-byte length header)
      → OnSerialize() → WriteFieldsToBuffer()
      → returns SerializeResult.Ok / PoolExhausted / SerializeFailed
    → PresentationHeader.Write(span, packetId)   // write the 2-byte presentation header
    → encryptor?.Encrypt(span[0..PacketSize], span)  // optional, in place
    → a throwing encryptor propagates to the caller (must not throw); segment lost
  → app enqueues (peer, seg.Value, packet.PacketSize)   // only if seg != null

Send thread
  peer.Send(segment, packetSize)
    → Transport.SendAsync(seg, size)
      → prepend 2-byte length header
      → socket.SendAsync()
        → success: Release(), OnPacketSent
        → failure: OnPacketSendFailed(segment ownership → app)

> On failure, SerializeAndEncrypt returns (null, PacketError). Check the result before enqueueing.
```

### Receive Path

```
Socket data arrives
  → Transport.ReceiveAsync
    → rent header segment
    → read 2-byte header (payload length) → release header segment
    → rent payload segment
    → read payload bytes
    → OnPacketReceived(transport, segment)   // segment ownership → app
  → app enqueues (peer, segment)

Serialization thread
  var (result, err) = peer.DecryptAndDeserialize(segment)
    → step 0: span.Length < 2               // remote protocol violation: (null, ProtocolViolation), segment released
    → encryptor?.Decrypt(span, span)         // must not throw; a throw propagates, segment lost
    → PresentationHeader.Read(span, out id)  // cannot throw: step 0 guaranteed the size
    → registry.TryGetEntry(id, out entry)    // on miss: (null, RegistryError), segment released
    → packet = entry.Factory()                 // must not throw; a throw propagates, segment lost
    → packet.Deserialize()                   // on false: (null, DeserializeError); segment released
    → on success: ((packet, entry.Invoke), 0)  // segment already released by Deserialize
  → app enqueues (packet, handler)

Processing thread
  handler(packet)  // invoke the registered handler
```
