# `DuneNetworking` Tuning Guide

A quick reference for choosing `NetworkHostOptions` and `ListenerOptions` settings based on your workload. There is no single "best" config — every app trades off **latency**, **RAM per connection**, **burst capacity**, and **timeout strictness**.

## Scenario Matrix

| Option | Fast Action / Arena *(TCP)* | MMO / Open World | Chat / Lobby / Turn-Based | High-Throughput RPC / Backend |
| :--- | :--- | :--- | :--- | :--- |
| `HeaderWidth` | `OneByte` (`≤ 255 B`) or `TwoBytes` | `TwoBytes` | `TwoBytes` | `TwoBytes` or `FourBytes` |
| `ReceiveBufferBytes` | `8,192`–`16,384` | `16,384`–`32,768` | `4,096`–`8,192` | `65,536`–`131,072` |
| `SendBufferBytes` | `8,192`–`16,384` | `16,384`–`32,768` | `4,096`–`8,192` | `65,536`–`131,072` |
| `MaxPayloadLength` | `≤ 1,200` *(fits 1 MTU)* | `≤ 4,096` *(keep typical frames ≤ 1,200)* | `≤ 4,096` | Up to `ReceiveBufferBytes - header` |
| `MaxInFlightReceiveSlabs` | `2`–`4` | `4`–`8` | `2` | `8`–`16` |
| `TcpNoDelay` | `true` | `true` | `true` *(or `false` if coalescing tiny bursts matters more than delay)* | `true` |
| `PartialFrameTimeout` | `3–5 s` | `5–10 s` | `10 s` | `5–15 s` |
| `IdleTimeout` *(inbound-only)* | `10–20 s` *(with heartbeats)* | `30–60 s` *(with heartbeats)* | `2–5 min` or `TimeSpan.Zero` | App-specific or `TimeSpan.Zero` |
| `ReaperInterval` | `250 ms` | `250–500 ms` | `500 ms–1 s` | `250–500 ms` |
| `SocketReceiveBufferBytes` / `SocketSendBufferBytes` | `0` *(OS auto-tune)* | `0` *(OS auto-tune)* | `0` *(or smaller for extreme density)* | `0` *(OS auto-tune)* |

## Why These Numbers Matter

- **Keep typical frames ≤ `1,200` bytes (MTU / MSS):** Standard Ethernet carries `1,460 B` TCP payload per packet (`1,500` MTU); IPv6/VPN/mobile safely carries `1,220 B` (`1,280` MTU). In real-world tests, frames split across multiple TCP segments hit up to **`5×` more loss-stall events** on lossy links because losing any single segment stalls the entire TCP stream behind it.
- **Size slabs for your real burst size, not the default `128 KiB`:** For `256 B` messages on regional fiber (`25 ms` RTT), `4K/4K` and `16K/16K` delivered **identical latency** to `128K/128K` while using **`8×–32×` less RAM** per connection.
- **Header width overhead:** On a `24 B` message, `OneByte` cuts framing overhead significantly compared to `TwoBytes` / `FourBytes`. Only pick `OneByte` if every frame payload is guaranteed `≤ 255 B`. Note that `FourBytes` still defaults `MaxPayloadLength` to `65,535` bytes unless you set `MaxPayloadLength` explicitly (up to `ReceiveBufferBytes - 4`).
- **Keep `TcpNoDelay = true` for interactive apps:** Disabling it enables Nagle's algorithm, which can stall small back-to-back writes waiting on delayed ACKs (`~40 ms` spikes).
- **Graceful OOM behavior:** `PinnedSlabPool` catches `OutOfMemoryException` during `8 MiB` super-block growth — rejecting new connections cleanly or pausing receive rotation until an in-flight `FrameLease` is disposed, without crashing existing peers.
- **Note on competitive twitch FPS over lossy WAN:** No TCP tuning eliminates Head-of-Line blocking on dropped packets. If players sit on high-loss mobile/intercontinental links and dropped old snapshots must never stall newer ones, you need a UDP-based transport instead of TCP.

## High-Scale Linux Deployment Checklist

When running tens or hundreds of thousands of concurrent connections on Linux:

1. **File descriptors:** Ensure `ulimit -n` and `fs.file-max` comfortably exceed your target connection count (remember local load generators consume 2 FDs per TCP pair).
2. **Firewall tracking (`nf_conntrack_max`):** Default `262,144` silently drops new SYNs once reached — raise it (or exclude your loopback test port) if targeting > `250k` concurrent sockets.
3. **`.NET` heap cap for large POH pools:** `.NET` defaults to limiting the GC heap (including POH slabs) to ~`70–75%` of RAM. Set `DOTNET_GCHeapHardLimit` (hex bytes) or `DOTNET_GCHeapHardLimitPercent` (**hex** — e.g. `60` = `96%`, not decimal `96`).
4. **Listen backlog:** `ListenerOptions.Backlog` defaults to `2,048`; check `net.core.somaxconn` on Linux so the kernel does not clamp it lower during connect bursts.
5. **Load-testing from one host:** Spread client source IPs across `127.x.y.z` (`~4,000` ports per IP) to avoid both ephemeral port exhaustion and `__inet_hash_connect` linear scan slowdowns.
