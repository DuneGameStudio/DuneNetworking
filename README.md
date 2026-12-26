# DuneNetworking

[![Version](https://img.shields.io/badge/version-1.0.0-blue.svg)](#)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-11.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![C#](https://img.shields.io/badge/C%23-15-239120.svg)](#)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-compatible-brightgreen.svg)](#)
[![Platform](https://img.shields.io/badge/platform-Linux%20%7C%20Windows%20%7C%20macOS-lightgrey.svg)](#)
[![Unsafe](https://img.shields.io/badge/unsafe-none-success.svg)](#)

A standalone, zero-copy, zero-steady-state-allocation **length-prefix framing TCP transport library** for 64-bit `.NET 11`.

## What It Does

`DuneNetworking` handles the low-level TCP networking job and nothing else:

- Accepting incoming connections and dialing outgoing ones (with timeouts and cancellation)
- Framing raw TCP byte streams into complete messages using a configurable **`1`, `2`, or `4`-byte little-endian length prefix**
- Keeping payloads in pinned memory (`PinnedSlabPool` + `FrameLease` on receive, `OutboundBipBuffer` on send) for **zero user-space payload copies** and **`0 B` steady-state allocations**
- Graceful flush-close (`DisconnectAfterFlush`), cold-path receive backpressure (including graceful pause/reject under slab-pool OOM), and shared timeout reaping (Slowloris partial-frame, inbound idle, flush-close)

It intentionally imposes **no threading model, no packet format, no serialization library, and no encryption policy** — bring whatever execution model, dispatcher, protocol, or scheduler fits your app.

## Key Features

- **100% pure managed C#** (`AllowUnsafeBlocks = false`, zero OS P/Invoke, NativeAOT-compatible)
- **Zero-copy inbound handoff:** `FrameLease` is a ref-counted mutable view over a pinned POH slab that can be processed inline or passed to any thread you choose
- **Zero-copy outbound coalescing:** `IFrameWriter` (`allows ref struct`) writes directly into a pinned `OutboundBipBuffer`; concurrent writes coalesce into single `SendAsync` syscalls
- **Full-duplex lock-free socket lifetime:** `SocketGate` + ABA-safe 8-byte `ConnectionHandle`
- **Cross-platform:** Linux, Windows, and macOS (64-bit only)

## Prerequisites

- `.NET 11` SDK (`net11.0`, 64-bit process)

## Build & Test

```bash
dotnet build DuneNetworking.sln -c Release
dotnet test -c Release
```

To reference it directly in your project:

```xml
<ProjectReference Include="path/to/DuneNetworking/src/DuneNetworking/DuneNetworking.csproj" />
```

## How to Use

### 1. Implement `ITransportCallbacks`

`OnConnected`, `OnFrame`, and `OnDisconnected` run sequentially per connection on the transport's I/O completion path. Always call `lease.Dispose()` exactly once — either right away or after handing the `FrameLease` off to your own thread/queue.

```csharp
using System.Net;
using DuneNetworking;

sealed class EchoCallbacks : ITransportCallbacks
{
    public NetworkHost? Host { get; set; }

    public void OnConnected(ConnectionContext ctx)
    {
        // Optionally attach per-connection state directly on the slot (O(1)).
        ctx.Tag = DateTime.UtcNow;
    }

    public void OnFrame(ConnectionContext ctx, FrameLease lease)
    {
        // lease.Payload is mutable and pinned — process inline or enqueue to any thread.
        Host?.TrySend(ctx.Handle, lease.Payload);
        lease.Dispose();
    }

    public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason)
    {
        // ctx.Tag is still valid here.
    }
}
```

### 2. Start a Server

```csharp
var callbacks = new EchoCallbacks();
await using var host = new NetworkHost(new NetworkHostOptions
{
    MaxConnections = 10_000,
    HeaderWidth = LengthPrefixWidth.TwoBytes, // 1, 2, or 4 bytes (little-endian)
    ReceiveBufferBytes = 16_384,              // Size for your workload (default: 128 KiB)
    SendBufferBytes = 16_384,                 // Size for your workload (default: 128 KiB)
    MaxPayloadLength = 4_096,
    PartialFrameTimeout = TimeSpan.FromSeconds(5),
    IdleTimeout = TimeSpan.Zero,              // Disabled by default (inbound-only)
}, callbacks);

callbacks.Host = host;
await using var listener = host.StartListener(new IPEndPoint(IPAddress.IPv6Any, 7777));
Console.WriteLine($"Listening on {listener.BoundEndPoint}");
```

### 3. Connect as a Client

```csharp
ConnectResult result = await host.ConnectAsync(
    new IPEndPoint(IPAddress.Loopback, 7777),
    connectTimeout: TimeSpan.FromSeconds(5));

if (result.IsSuccess)
{
    host.TrySend(result.Handle, "hello"u8);
    host.DisconnectAfterFlush(result.Handle); // Drains queued bytes, then closes cleanly
}
```

### 4. Zero-Copy Outbound Writes (`IFrameWriter`)

For zero allocations and zero intermediate copies, pass a `ref struct` (or `struct`) implementing `IFrameWriter`:

```csharp
readonly ref struct RawWriter(ReadOnlySpan<byte> data) : IFrameWriter
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Write(scoped Span<byte> destination)
    {
        _data.CopyTo(destination);
        return _data.Length; // Return bytes written in [1 .. maxPayloadLength]
    }
}

var writer = new RawWriter("hello"u8);
SendStatus status = host.TrySend(handle, maxPayloadLength: 5, ref writer);
```

> **Rule:** `IFrameWriter.Write` executes inside the connection's send lock — keep it strictly to fast, in-memory writes (no blocking I/O and no re-entrant `TrySend`/`Disconnect` on the same connection).

## Key Configuration (`NetworkHostOptions`)

| Option | Default | Purpose |
| :--- | :--- | :--- |
| `MaxConnections` | `4,096` | Maximum simultaneous connections |
| `PreAllocatedConnections` | `min(256, MaxConnections)` | Slabs pre-warmed at startup |
| `HeaderWidth` | `TwoBytes` | Little-endian length prefix (`OneByte`, `TwoBytes`, `FourBytes`) |
| `MaxPayloadLength` | `65,535` (`255` for `OneByte`), clamped to `ReceiveBufferBytes - (int)HeaderWidth` | Largest allowed frame body |
| `ReceiveBufferBytes` / `SendBufferBytes` | `131,072` (128 KiB) | Per-slab / per-connection pinned buffer size (lower for high density) |
| `MaxInFlightReceiveSlabs` | `16` | Receive slabs buffered before pausing TCP reads |
| `TcpNoDelay` | `true` | Disables Nagle's algorithm for low latency |
| `ReaperInterval` | `250 ms` | Shared timeout sweep interval (`TimeSpan.Zero` disables) |
| `PartialFrameTimeout` | `5 s` | Slowloris incomplete-frame timeout |
| `IdleTimeout` | `TimeSpan.Zero` | Inbound-only idle timeout (disabled by default) |
| `FlushCloseTimeout` | `5 s` | Max drain time for `DisconnectAfterFlush` |

> **Tip for high-scale Linux deployments:** Default `128 KiB` slabs reserve `256 KiB` virtual POH per connection. For small-packet apps, `4 KiB–16 KiB` slabs cut RAM usage dramatically with identical latency. If allocating large POH totals near system RAM, raise `.NET`'s heap cap via `DOTNET_GCHeapHardLimit` (or hex `DOTNET_GCHeapHardLimitPercent`) and verify OS limits (`ulimit -n`, `net.netfilter.nf_conntrack_max`, `fs.file-max`). If an `8 MiB` super-block allocation still hits `OutOfMemoryException`, `PinnedSlabPool` catches and rolls it back cleanly — rejecting new connections or pausing receive rotation without crashing live peers.

## Performance Notes (`.NET 11`, Linux Loopback, Ryzen 5 3600)

- **`0 B`** steady-state heap allocations per frame
- **`~2.74M msg/s`** (`1.37M rt/s`, `32 B` payload) and **`45.2 Gbps`** full-duplex (`4 KiB` payload) across 64 connections
- Tested up to **`262,135`** live concurrent TCP connections (capped by Linux's default `nf_conntrack_max = 262,144`, not the library)

## Documentation

- [Tuning Guide](docs/TUNING-GUIDE.md)
- [Architectural & Functional Specification](docs/specs/DUNE-NET-SPEC.md)
- [Implementation & Verification Plan](docs/plans/DUNE-NET-PLAN.md)

## License

Licensed under the [MIT License](LICENSE) — free to use, modify, and distribute (including commercially) as long as the copyright notice (`Abdulrahman Hashem, Dune Game Studio`) and license text are included.
