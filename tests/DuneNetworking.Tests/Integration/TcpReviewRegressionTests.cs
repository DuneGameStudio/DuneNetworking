using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Connections;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Integration;

public sealed class TcpReviewRegressionTests
{
    private sealed class TagAuditCallbacks : ITransportCallbacks
    {
        public readonly ConcurrentQueue<string> Errors = new();
        public readonly ConcurrentQueue<ConnectionHandle> Connected = new();
        public int FramesReceived;
        public int Disconnects;

        public void OnConnected(ConnectionContext ctx)
        {
            ctx.Tag = $"gen-{ctx.Handle.Generation}";
            Connected.Enqueue(ctx.Handle);
        }

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            if (ctx.Tag is not string s || s != $"gen-{ctx.Handle.Generation}")
            {
                Errors.Enqueue($"Tag mismatch on gen {ctx.Handle.Generation}: got '{ctx.Tag}'");
            }

            Interlocked.Increment(ref FramesReceived);
            lease.Dispose();
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason)
        {
            Interlocked.Increment(ref Disconnects);
        }
    }

    [Fact]
    public async Task TrySetTag_WithStaleHandle_DuringSlotRecycle_NeverCorruptsNewConnectionsTag()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverCb = new TagAuditCallbacks();
        await using var server = new NetworkHost(new NetworkHostOptions { MaxConnections = 1 }, serverCb);
        TcpServerListener listener = server.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        await using var client = new NetworkHost(new NetworkHostOptions { MaxConnections = 2 }, new NullCallbacks());
        var staleHandles = new ConcurrentQueue<ConnectionHandle>();
        using var stopStaleWriter = new CancellationTokenSource();

        // Continuously hammer TrySetTag with closing/stale handles while slot 0 recycles rapidly.
        Task staleHammer = Task.Run(() =>
        {
            while (!stopStaleWriter.IsCancellationRequested)
            {
                foreach (ConnectionHandle h in staleHandles)
                {
                    server.TrySetTag(h, "CORRUPTED-STALE-TAG");
                }
            }
        }, CancellationToken.None);

        for (int iter = 0; iter < 60; iter++)
        {
            int expectedFrames = iter + 1;
            ConnectResult c = await client.ConnectAsync(listener.BoundEndPoint, TimeSpan.FromSeconds(3), cancellationToken: ct);
            Assert.True(c.IsSuccess);

            long deadline = Environment.TickCount64 + 2_000;
            ConnectionHandle serverHandle;
            while (!serverCb.Connected.TryDequeue(out serverHandle))
            {
                Assert.True(Environment.TickCount64 - deadline < 0);
                await Task.Delay(1, ct);
            }

            Assert.Equal(SendStatus.Queued, client.TrySend(c.Handle, "ping"u8));

            deadline = Environment.TickCount64 + 2_000;
            while (Volatile.Read(ref serverCb.FramesReceived) < expectedFrames)
            {
                Assert.True(Environment.TickCount64 - deadline < 0);
                await Task.Delay(1, ct);
            }

            // Trigger server teardown and immediately feed the closing handle into the stale writer
            // so TrySetTag(oldGen) races FinalizeSlot and subsequent slot recycle to newGen.
            server.Disconnect(serverHandle);
            staleHandles.Enqueue(serverHandle);
            client.Disconnect(c.Handle);

            deadline = Environment.TickCount64 + 2_000;
            while (server.ActiveConnectionCount > 0 || client.ActiveConnectionCount > 0)
            {
                Assert.True(Environment.TickCount64 - deadline < 0);
                await Task.Delay(1, ct);
            }
        }

        await stopStaleWriter.CancelAsync();
        await staleHammer;
        Assert.Empty(serverCb.Errors);
    }

    [Fact]
    public async Task StartListener_Racing_ShutdownAsync_NeverDeadlocks()
    {
        var ct = TestContext.Current.CancellationToken;

        for (int iter = 0; iter < 40; iter++)
        {
            var host = new NetworkHost(new NetworkHostOptions
            {
                MaxConnections = 4,
                PreAllocatedConnections = 1,
                ReceiveBufferBytes = 4_096,
                SendBufferBytes = 4_096,
                MaxPayloadLength = 1_024,
                ReaperInterval = TimeSpan.Zero,
            }, new NullCallbacks());

            Task startTask = Task.Run(() =>
            {
                try
                {
                    TcpServerListener l = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
                    _ = l.BoundEndPoint;
                }
                catch (ObjectDisposedException)
                {
                }
            }, CancellationToken.None);

            Task shutdownTask = host.ShutdownAsync(ct);
            await Task.WhenAll(startTask, shutdownTask).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, host.ActiveConnectionCount);
        }
    }

    [Fact]
    public async Task TryActivate_WithDisposedSocket_RollsBackCleanlyWithZeroLeak()
    {
        var options = new NetworkHostOptions
        {
            MaxConnections = 2,
            PreAllocatedConnections = 1,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            ReaperInterval = TimeSpan.Zero,
        }.ValidateAndNormalize();

        var table = new ConnectionTable(options, new NullCallbacks());
        var deadSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        deadSocket.Dispose();

        Assert.False(table.TryActivate(deadSocket, null, out ConnectionHandle handle));
        Assert.False(handle.IsValid);
        Assert.Equal(0, table.ActiveConnectionCount);
        Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
        Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);

        table.MarkShuttingDown();
        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken);
        table.DisposeSlotPrimitives();
    }

    [Fact]
    public async Task ShutdownAsync_WithCancelledWaitToken_DoesNotPoisonSubsequentShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, new NullCallbacks());
        TcpServerListener listener = server.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        await using var client = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, new NullCallbacks());
        Assert.True((await client.ConnectAsync(listener.BoundEndPoint, TimeSpan.FromSeconds(3), cancellationToken: ct)).IsSuccess);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // First ShutdownAsync call cancels its wait token -> must NOT poison the underlying shutdown task!
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.ShutdownAsync(cancelled.Token));

        // Subsequent ShutdownAsync / DisposeAsync MUST complete cleanly and drain all slots.
        await server.ShutdownAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, server.ActiveConnectionCount);
    }

    [Fact]
    public async Task ConnectAsync_WithTimeSpanMaxValue_And_ReaperWithHugeTimeouts_NeverThrowOrOverflow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            FlushCloseTimeout = TimeSpan.MaxValue,
            PartialFrameTimeout = TimeSpan.MaxValue,
            IdleTimeout = TimeSpan.MaxValue,
            ReaperInterval = TimeSpan.FromMilliseconds(25),
        }, new NullCallbacks());
        TcpServerListener listener = server.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        await using var client = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            FlushCloseTimeout = TimeSpan.MaxValue,
            IdleTimeout = TimeSpan.MaxValue,
        }, new NullCallbacks());

        // TimeSpan.MaxValue exceeds Timer's ~49.71-day limit -> must NOT throw ArgumentOutOfRangeException or leak!
        ConnectResult res = await client.ConnectAsync(listener.BoundEndPoint, connectTimeout: TimeSpan.MaxValue, cancellationToken: ct);
        Assert.True(res.IsSuccess);

        // Wait past multiple reaper sweeps -> connection must remain alive (no signed-long wrap killing it!).
        await Task.Delay(80, ct);
        Assert.Equal(1, server.ActiveConnectionCount);
        Assert.Equal(1, client.ActiveConnectionCount);

        await client.ShutdownAsync(ct);
        await server.ShutdownAsync(ct);
    }

    [Fact]
    public async Task SlotActivate_WhenShuttingDown_ReturnsFalse_SkipsCallbacks_AndLeavesZeroLeaks()
    {
        var options = new NetworkHostOptions
        {
            MaxConnections = 2,
            PreAllocatedConnections = 1,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            ReaperInterval = TimeSpan.Zero,
        }.ValidateAndNormalize();

        int connected = 0;
        int disconnected = 0;
        var callbacks = new CountingCallbacks(
            () => Interlocked.Increment(ref connected),
            () => Interlocked.Increment(ref disconnected));

        var table = new ConnectionTable(options, callbacks);
        (Socket serverSock, Socket clientSock) = Connections.ConnectionLifecycleTests.CreateLoopbackPair();

        using (serverSock)
        using (clientSock)
        {
            // Simulate ConnectionTable.TryActivate having popped slot 0 and incremented _activeSlotCount
            // immediately before ShutdownAsync flips IsShuttingDown.
            var freeSlotsField = typeof(ConnectionTable).GetField("_freeSlots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var activeCountField = typeof(ConnectionTable).GetField("_activeSlotCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var freeSlots = (FreeSlotStack)freeSlotsField.GetValue(table)!;
            Assert.True(freeSlots.TryPop(out int slotIndex));
            activeCountField.SetValue(table, 1);

            ConnectionSlot slot = table.GetSlot(slotIndex);
            uint genBefore = slot.Generation;

            Assert.True(table.RecvPool.TryRent(out DuneNetworking.Buffers.PooledSlab? recvSlab));
            Assert.True(table.SendPool.TryRent(out DuneNetworking.Buffers.PooledSlab? sendSlab));

            table.MarkShuttingDown();

            bool activated = slot.Activate(serverSock, serverSock.RemoteEndPoint, recvSlab!, sendSlab!, null, out ConnectionHandle handle);

            Assert.False(activated);
            Assert.False(handle.IsValid);
            Assert.Equal(0, connected);
            Assert.Equal(0, disconnected);
            Assert.Equal(CloseMode.Closed, slot.CurrentCloseMode);
            Assert.NotEqual(0u, slot.Generation);
            Assert.NotEqual(genBefore, slot.Generation);
            Assert.Equal(0, table.ActiveConnectionCount);
            Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
            Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);

            // Caller still owns the socket and can dispose it cleanly.
            Assert.NotNull(serverSock.RemoteEndPoint);
        }

        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken);
        table.DisposeSlotPrimitives();
    }

    [Fact]
    public async Task ConnectAsync_Racing_ShutdownAsync_NeverFiresOnDisconnectedWithoutOnConnected()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new NetworkHost(new NetworkHostOptions { MaxConnections = 64, ReaperInterval = TimeSpan.Zero }, new NullCallbacks());
        TcpServerListener listener = server.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        for (int iter = 0; iter < 50; iter++)
        {
            int connected = 0;
            int disconnected = 0;
            var callbacks = new CountingCallbacks(
                () => Interlocked.Increment(ref connected),
                () => Interlocked.Increment(ref disconnected));

            var client = new NetworkHost(new NetworkHostOptions
            {
                MaxConnections = 4,
                PreAllocatedConnections = 1,
                ReceiveBufferBytes = 4_096,
                SendBufferBytes = 4_096,
                MaxPayloadLength = 1_024,
                ReaperInterval = TimeSpan.Zero,
            }, callbacks);

            Task<ConnectResult> connectTask = client.ConnectAsync(listener.BoundEndPoint, TimeSpan.FromSeconds(3), cancellationToken: ct);
            Task shutdownTask = client.ShutdownAsync(ct);

            await Task.WhenAll(connectTask, shutdownTask).WaitAsync(TimeSpan.FromSeconds(5), ct);
            ConnectResult res = await connectTask;

            Assert.Equal(connected, disconnected);
            if (res.IsSuccess)
            {
                Assert.True(connected >= 1);
            }
            else
            {
                Assert.False(res.IsSuccess);
            }

            Assert.Equal(0, client.ActiveConnectionCount);
        }
    }

    private sealed class CountingCallbacks(Action onConnected, Action onDisconnected) : ITransportCallbacks
    {
        public void OnConnected(ConnectionContext ctx) => onConnected();
        public void OnFrame(ConnectionContext ctx, FrameLease lease) => lease.Dispose();
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) => onDisconnected();
    }

    private sealed class NullCallbacks : ITransportCallbacks
    {
        public void OnConnected(ConnectionContext ctx) { }
        public void OnFrame(ConnectionContext ctx, FrameLease lease) => lease.Dispose();
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }
}
