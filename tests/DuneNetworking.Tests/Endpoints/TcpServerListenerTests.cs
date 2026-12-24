using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Endpoints;

public sealed class TcpServerListenerTests
{
    private sealed class EchoServerCallbacks : ITransportCallbacks
    {
        public NetworkHost? Host;
        public int ConnectedCount;
        public int DisconnectedCount;

        public void OnConnected(ConnectionContext ctx) => Interlocked.Increment(ref ConnectedCount);

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            Host!.TrySend(ctx.Handle, lease.Payload);
            lease.Dispose();
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) =>
            Interlocked.Increment(ref DisconnectedCount);
    }

    private sealed class ClientEchoCallbacks : ITransportCallbacks
    {
        public readonly ConcurrentDictionary<ConnectionHandle, TaskCompletionSource<byte[]>> Replies = new();

        public void OnConnected(ConnectionContext ctx) { }

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            byte[] copy = lease.Payload.ToArray();
            lease.Dispose();
            if (Replies.TryGetValue(ctx.Handle, out TaskCompletionSource<byte[]>? tcs))
            {
                tcs.TrySetResult(copy);
            }
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason)
        {
            if (Replies.TryGetValue(ctx.Handle, out TaskCompletionSource<byte[]>? tcs))
            {
                tcs.TrySetException(new InvalidOperationException($"Unexpected disconnect: {reason}"));
            }
        }
    }

    [Fact]
    public async Task Parallel100Clients_ConnectEchoAndShutdown_DrainsCleanlyWithZeroLeaks()
    {
        const int ClientCount = 100;
        var serverCallbacks = new EchoServerCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 128,
            PreAllocatedConnections = 32,
            ReceiveBufferBytes = 16_384,
            SendBufferBytes = 16_384,
            MaxPayloadLength = 1_024,
        }, serverCallbacks);
        serverCallbacks.Host = serverHost;

        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.True(listener.IsListening);
        Assert.NotEqual(0, listener.BoundEndPoint.Port);

        var clientCallbacks = new ClientEchoCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 128,
            PreAllocatedConnections = 32,
            ReceiveBufferBytes = 16_384,
            SendBufferBytes = 16_384,
            MaxPayloadLength = 1_024,
        }, clientCallbacks);

        Task[] tasks = new Task[ClientCount];
        for (int i = 0; i < ClientCount; i++)
        {
            int id = i;
            tasks[i] = Task.Run(async () =>
            {
                ConnectResult res = await clientHost.ConnectAsync(
                    listener.BoundEndPoint,
                    TimeSpan.FromSeconds(5),
                    cancellationToken: TestContext.Current.CancellationToken);

                Assert.True(res.IsSuccess, $"Client {id} failed: {res.SocketError}");

                var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                clientCallbacks.Replies[res.Handle] = tcs;

                byte[] payload = [(byte)id, 0xAA, 0xBB, 0xCC];
                Assert.Equal(SendStatus.Queued, clientHost.TrySend(res.Handle, payload));

                byte[] echoed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Equal(payload, echoed);
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(tasks);

        await clientHost.ShutdownAsync(TestContext.Current.CancellationToken);
        await serverHost.ShutdownAsync(TestContext.Current.CancellationToken);

        Assert.False(listener.IsListening);
        Assert.Equal(ClientCount, serverCallbacks.ConnectedCount);
        Assert.Equal(ClientCount, serverCallbacks.DisconnectedCount);
        Assert.Equal(0, serverHost.ActiveConnectionCount);
        Assert.Equal(0, clientHost.ActiveConnectionCount);
        Assert.Equal(serverHost.Table.RecvPool.AllocatedCount, serverHost.Table.RecvPool.FreeCount);
        Assert.Equal(serverHost.Table.SendPool.AllocatedCount, serverHost.Table.SendPool.FreeCount);
        Assert.Equal(clientHost.Table.RecvPool.AllocatedCount, clientHost.Table.RecvPool.FreeCount);
        Assert.Equal(clientHost.Table.SendPool.AllocatedCount, clientHost.Table.SendPool.FreeCount);
    }

    [Fact]
    public async Task MaxConnectionsExceeded_RejectsOverflowSocketsWithoutSpuriousCallbacks()
    {
        var callbacks = new EchoServerCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 4,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
        }, callbacks);
        callbacks.Host = serverHost;

        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        var rawClients = new List<Socket>();
        try
        {
            // First 4 clients fill capacity cleanly.
            for (int i = 0; i < 4; i++)
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await sock.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);
                rawClients.Add(sock);
            }

            DateTime waitDeadline = DateTime.UtcNow.AddSeconds(5);
            while (serverHost.ActiveConnectionCount < 4 && DateTime.UtcNow < waitDeadline)
            {
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }

            Assert.Equal(4, serverHost.ActiveConnectionCount);

            // Next 4 clients must be closed immediately by the server without activating slots.
            for (int i = 0; i < 4; i++)
            {
                using var overflow = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await overflow.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);
                byte[] probe = new byte[16];
                int n = await overflow.ReceiveAsync(probe, SocketFlags.None, TestContext.Current.CancellationToken)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Equal(0, n);
            }

            Assert.Equal(4, Volatile.Read(ref callbacks.ConnectedCount));
            Assert.Equal(0, Volatile.Read(ref callbacks.DisconnectedCount));
        }
        finally
        {
            foreach (Socket s in rawClients)
            {
                s.Dispose();
            }
        }

        await serverHost.ShutdownAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, Volatile.Read(ref callbacks.DisconnectedCount));
        Assert.Equal(0, serverHost.ActiveConnectionCount);
    }

    [Fact]
    public async Task StartListener_WhenPortAlreadyBound_ThrowsWithoutHangingShutdown()
    {
        var callbacks = new EchoServerCallbacks();
        await using var host = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, callbacks);

        using var occupying = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        occupying.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        occupying.Listen(4);
        var ep = (IPEndPoint)occupying.LocalEndPoint!;

        // On Linux SO_REUSEADDR allows bind if previous didn't listen on same address,
        // but Listen() fails with AddressAlreadyInUse. Either Bind or Listen throws SocketException.
        Assert.Throws<SocketException>(() => host.StartListener(ep));

        await host.ShutdownAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
