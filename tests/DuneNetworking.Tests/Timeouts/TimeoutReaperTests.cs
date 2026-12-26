using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Connections;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Timeouts;

public sealed class TimeoutReaperTests
{
    private sealed class ReaperTestCallbacks : ITransportCallbacks
    {
        public Action<ConnectionContext>? OnConnectedAction;
        public Action<ConnectionContext, FrameLease>? OnFrameAction;
        public readonly TaskCompletionSource<DisconnectReason> Disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnConnected(ConnectionContext ctx) => OnConnectedAction?.Invoke(ctx);

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            if (OnFrameAction is not null)
            {
                OnFrameAction(ctx, lease);
            }
            else
            {
                lease.Dispose();
            }
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) =>
            Disconnected.TrySetResult(reason);
    }

    [Fact]
    public async Task SlowlorisPartialFrame_TriggersPartialFrameTimeout()
    {
        var callbacks = new ReaperTestCallbacks();
        await using var host = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            ReaperInterval = TimeSpan.FromMilliseconds(25),
            PartialFrameTimeout = TimeSpan.FromMilliseconds(300),
            IdleTimeout = TimeSpan.Zero,
        }, callbacks);

        TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await client.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);

        // Trickle 1 byte of a 2-byte header, then trickle 1 more byte + 1 body byte (claiming 100B payload).
        // Must NOT reset Slowloris clock and must reap with PartialFrameTimeout.
        await client.SendAsync(new byte[] { 100 }, SocketFlags.None, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await client.SendAsync(new byte[] { 0, 0xAA }, SocketFlags.None, TestContext.Current.CancellationToken);

        DisconnectReason reason = await callbacks.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(DisconnectReason.PartialFrameTimeout, reason);
    }

    [Fact]
    public async Task SilentPeer_TriggersIdleTimeout()
    {
        var callbacks = new ReaperTestCallbacks();
        await using var host = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            ReaperInterval = TimeSpan.FromMilliseconds(25),
            PartialFrameTimeout = TimeSpan.Zero,
            IdleTimeout = TimeSpan.FromMilliseconds(120),
        }, callbacks);

        TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);

        DisconnectReason reason = await callbacks.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(DisconnectReason.IdleTimeout, reason);
    }

    [Fact]
    public async Task StalledDisconnectAfterFlush_TriggersFlushTimeoutAndOverwritesLocalDisconnect()
    {
        var connectedTcs = new TaskCompletionSource<ConnectionHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new ReaperTestCallbacks
        {
            OnConnectedAction = ctx => connectedTcs.TrySetResult(ctx.Handle),
        };

        await using var host = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            ReaperInterval = TimeSpan.FromMilliseconds(25),
            PartialFrameTimeout = TimeSpan.Zero,
            IdleTimeout = TimeSpan.Zero,
            FlushCloseTimeout = TimeSpan.FromMilliseconds(150),
            ReceiveBufferBytes = 65_536,
            SendBufferBytes = 4 * 1024 * 1024,
            MaxPayloadLength = 60_000,
            SocketSendBufferBytes = 4_096,
        }, callbacks);

        TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var stalledClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveBufferSize = 4_096,
        };
        await stalledClient.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);

        ConnectionHandle handle = await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Fill kernel send + receive windows so SendAsync stalls in-flight, then request DisconnectAfterFlush.
        byte[] chunk = new byte[50_000];
        for (int i = 0; i < 64; i++)
        {
            if (host.TrySend(handle, chunk) != SendStatus.Queued)
            {
                break;
            }
        }

        Assert.True(host.DisconnectAfterFlush(handle, DisconnectReason.LocalDisconnect));

        DisconnectReason reason = await callbacks.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(DisconnectReason.FlushTimeout, reason);
        Assert.Equal(0, host.Table.ActiveFlushingCount);
    }

    [Fact]
    public async Task ReceivePausedSlot_IsNotFalselyReapedAsPartialOrIdleTimeout()
    {
        var held = new ConcurrentQueue<FrameLease>();
        var connectedTcs = new TaskCompletionSource<ConnectionHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new ReaperTestCallbacks
        {
            OnConnectedAction = ctx => connectedTcs.TrySetResult(ctx.Handle),
            OnFrameAction = (_, lease) => held.Enqueue(lease),
        };

        await using var host = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 2,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            MinReceiveTailBytes = 512,
            MaxInFlightReceiveSlabs = 1,
            ReaperInterval = TimeSpan.FromMilliseconds(25),
            PartialFrameTimeout = TimeSpan.FromMilliseconds(250),
            IdleTimeout = TimeSpan.FromMilliseconds(250),
        }, callbacks);

        TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await client.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);

        ConnectionHandle handle = await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        ConnectionSlot slot = host.Table.GetSlot(handle.SlotIndex);

        byte[] batch = new byte[5 * (2 + 1_000)];
        for (int i = 0; i < 5; i++)
        {
            int offset = i * 1_002;
            batch[offset] = 0xE8;
            batch[offset + 1] = 0x03;
        }

        await client.SendAsync(batch, SocketFlags.None, TestContext.Current.CancellationToken);

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!slot.IsReceivePaused && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.True(slot.IsReceivePaused);

        // Sleep well past both PartialFrameTimeout (250ms) and IdleTimeout (250ms).
        await Task.Delay(550, TestContext.Current.CancellationToken);
        Assert.False(callbacks.Disconnected.Task.IsCompleted);

        while (held.TryDequeue(out FrameLease lease))
        {
            lease.Dispose();
        }

        await host.ShutdownAsync(TestContext.Current.CancellationToken);
        Assert.Equal(host.Table.RecvPool.AllocatedCount, host.Table.RecvPool.FreeCount);
    }

    [Fact]
    public async Task FlushingSlot_RejectsIdleAndPartialFrameTimeouts_UntilFlushCompletesOrFlushTimeoutFires()
    {
        var connectedTcs = new TaskCompletionSource<ConnectionHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new ReaperTestCallbacks
        {
            OnConnectedAction = ctx => connectedTcs.TrySetResult(ctx.Handle),
        };

        await using var host = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            ReaperInterval = TimeSpan.Zero,
            PartialFrameTimeout = TimeSpan.FromMilliseconds(50),
            IdleTimeout = TimeSpan.FromMilliseconds(50),
            FlushCloseTimeout = TimeSpan.FromSeconds(5),
            ReceiveBufferBytes = 65_536,
            SendBufferBytes = 4 * 1024 * 1024,
            MaxPayloadLength = 60_000,
            SocketSendBufferBytes = 4_096,
        }, callbacks);

        TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var stalledClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveBufferSize = 4_096,
        };
        await stalledClient.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);

        ConnectionHandle handle = await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        ConnectionSlot slot = host.Table.GetSlot(handle.SlotIndex);

        byte[] chunk = new byte[50_000];
        for (int i = 0; i < 64; i++)
        {
            if (host.TrySend(handle, chunk) != SendStatus.Queued)
            {
                break;
            }
        }

        Assert.True(host.DisconnectAfterFlush(handle, DisconnectReason.LocalDisconnect));
        Assert.Equal(CloseMode.Flushing, slot.CurrentCloseMode);

        // Open-state timeouts racing into Disconnect while Flushing must be rejected.
        Assert.False(slot.Disconnect(handle.Generation, DisconnectReason.IdleTimeout));
        Assert.False(slot.Disconnect(handle.Generation, DisconnectReason.PartialFrameTimeout));
        Assert.Equal(CloseMode.Flushing, slot.CurrentCloseMode);
        Assert.False(callbacks.Disconnected.Task.IsCompleted);

        // FlushTimeout IS permitted to abort Flushing.
        Assert.True(slot.Disconnect(handle.Generation, DisconnectReason.FlushTimeout));
        DisconnectReason reason = await callbacks.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(DisconnectReason.FlushTimeout, reason);
    }
}
