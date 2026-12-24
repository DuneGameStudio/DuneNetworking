using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Integration;

public sealed class ChaosSoakTests
{
    private sealed class ChaosServerCallbacks : ITransportCallbacks
    {
        public NetworkHost? Host;
        public readonly ConcurrentQueue<(ConnectionHandle Handle, FrameLease Lease)> DelayedQueue = new();
        public int ConnectedCount;
        public int DisconnectedCount;
        public int ProtocolErrors;
        public int PartialTimeouts;

        public void OnConnected(ConnectionContext ctx) => Interlocked.Increment(ref ConnectedCount);

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            byte kind = lease.Payload[0];
            if (kind == 0x01)
            {
                // Immediate echo.
                Host!.TrySend(ctx.Handle, lease.Payload);
                lease.Dispose();
            }
            else if (kind == 0x02)
            {
                // Deferred cross-thread echo (exercises slab rotation & backpressure).
                DelayedQueue.Enqueue((ctx.Handle, lease));
            }
            else if (kind == 0x03)
            {
                // Echo then DisconnectAfterFlush.
                Host!.TrySend(ctx.Handle, lease.Payload);
                lease.Dispose();
                Host!.DisconnectAfterFlush(ctx.Handle, DisconnectReason.LocalDisconnect);
            }
            else
            {
                lease.Dispose();
            }
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason)
        {
            Interlocked.Increment(ref DisconnectedCount);
            if (reason == DisconnectReason.ProtocolError)
            {
                Interlocked.Increment(ref ProtocolErrors);
            }
            else if (reason == DisconnectReason.PartialFrameTimeout)
            {
                Interlocked.Increment(ref PartialTimeouts);
            }
        }
    }

    private sealed class SimpleClientCallbacks : ITransportCallbacks
    {
        public readonly ConcurrentDictionary<ConnectionHandle, int> Received = new();

        public void OnConnected(ConnectionContext ctx) { }

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            lease.Dispose();
            Received.AddOrUpdate(ctx.Handle, 1, (_, c) => c + 1);
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }

    [Fact]
    public async Task MixedAdversarialChaosSoak_DrainsZeroLeaksZeroDeadlocks()
    {
        var serverCallbacks = new ChaosServerCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 128,
            PreAllocatedConnections = 32,
            ReceiveBufferBytes = 8_192,
            SendBufferBytes = 8_192,
            MaxPayloadLength = 1_024,
            MinReceiveTailBytes = 512,
            MaxInFlightReceiveSlabs = 2,
            ReaperInterval = TimeSpan.FromMilliseconds(25),
            PartialFrameTimeout = TimeSpan.FromMilliseconds(150),
            FlushCloseTimeout = TimeSpan.FromSeconds(2),
        }, serverCallbacks);
        serverCallbacks.Host = serverHost;

        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        using var consumerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task delayedConsumer = Task.Run(async () =>
        {
            while (!consumerCts.IsCancellationRequested || !serverCallbacks.DelayedQueue.IsEmpty)
            {
                if (serverCallbacks.DelayedQueue.TryDequeue(out (ConnectionHandle Handle, FrameLease Lease) item))
                {
                    serverHost.TrySend(item.Handle, item.Lease.Payload);
                    item.Lease.Dispose();
                }
                else
                {
                    await Task.Delay(1, CancellationToken.None);
                }
            }
        }, CancellationToken.None);

        var clientCallbacks = new SimpleClientCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 128,
            PreAllocatedConnections = 32,
            ReceiveBufferBytes = 8_192,
            SendBufferBytes = 8_192,
            MaxPayloadLength = 1_024,
        }, clientCallbacks);

        var tasks = new List<Task>();

        // 1. 20 high-rate full-duplex echo clients (100 frames each).
        for (int i = 0; i < 20; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                ConnectResult res = await clientHost.ConnectAsync(listener.BoundEndPoint, TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(res.IsSuccess);
                byte[] payload = new byte[128];
                payload[0] = 0x01;
                for (int f = 0; f < 100; f++)
                {
                    while (clientHost.TrySend(res.Handle, payload) == SendStatus.BufferFull)
                    {
                        await Task.Delay(1, TestContext.Current.CancellationToken);
                    }
                }

                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (clientCallbacks.Received.GetValueOrDefault(res.Handle) < 100 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(5, TestContext.Current.CancellationToken);
                }

                Assert.Equal(100, clientCallbacks.Received.GetValueOrDefault(res.Handle));
                clientHost.Disconnect(res.Handle);
            }, TestContext.Current.CancellationToken));
        }

        // 2. 10 delayed-consumer backpressure clients (40 × 512B frames each).
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                ConnectResult res = await clientHost.ConnectAsync(listener.BoundEndPoint, TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(res.IsSuccess);
                byte[] payload = new byte[512];
                payload[0] = 0x02;
                for (int f = 0; f < 40; f++)
                {
                    while (clientHost.TrySend(res.Handle, payload) == SendStatus.BufferFull)
                    {
                        await Task.Delay(1, TestContext.Current.CancellationToken);
                    }
                }

                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (clientCallbacks.Received.GetValueOrDefault(res.Handle) < 40 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(5, TestContext.Current.CancellationToken);
                }

                Assert.Equal(40, clientCallbacks.Received.GetValueOrDefault(res.Handle));
                clientHost.Disconnect(res.Handle);
            }, TestContext.Current.CancellationToken));
        }

        // 3. 10 DisconnectAfterFlush clients.
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await sock.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);
                await sock.SendAsync(new byte[] { 4, 0, 0x03, 1, 2, 3 }, SocketFlags.None, TestContext.Current.CancellationToken);
                byte[] rx = new byte[16];
                int total = 0;
                while (true)
                {
                    int n = await sock.ReceiveAsync(rx.AsMemory(total), SocketFlags.None, TestContext.Current.CancellationToken);
                    if (n == 0)
                    {
                        break;
                    }

                    total += n;
                }

                Assert.Equal(6, total);
            }, TestContext.Current.CancellationToken));
        }

        // 4. 5 Slowloris partial-frame attackers.
        for (int i = 0; i < 5; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await sock.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);
                await sock.SendAsync(new byte[] { 200, 0, 0xAA }, SocketFlags.None, TestContext.Current.CancellationToken);
                byte[] rx = new byte[8];
                try
                {
                    await sock.ReceiveAsync(rx, SocketFlags.None, TestContext.Current.CancellationToken);
                }
                catch (SocketException)
                {
                }
            }, TestContext.Current.CancellationToken));
        }

        // 5. 10 malformed-header attackers (length == 0 and length == 65535 > MaxPayloadLength).
        for (int i = 0; i < 10; i++)
        {
            bool zeroLen = (i & 1) == 0;
            tasks.Add(Task.Run(async () =>
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await sock.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);
                byte[] bad = zeroLen ? [0, 0] : [0xFF, 0xFF];
                await sock.SendAsync(bad, SocketFlags.None, TestContext.Current.CancellationToken);
                byte[] rx = new byte[8];
                try
                {
                    await sock.ReceiveAsync(rx, SocketFlags.None, TestContext.Current.CancellationToken);
                }
                catch (SocketException)
                {
                }
            }, TestContext.Current.CancellationToken));
        }

        // 6. 10 abrupt RST disconnectors.
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                    LingerState = new LingerOption(true, 0),
                };
                await sock.ConnectAsync(listener.BoundEndPoint, TestContext.Current.CancellationToken);
                await sock.SendAsync(new byte[] { 4, 0, 0x01, 7, 8, 9 }, SocketFlags.None, TestContext.Current.CancellationToken);
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }, TestContext.Current.CancellationToken));
        }

        await Task.WhenAll(tasks);

        await clientHost.ShutdownAsync(TestContext.Current.CancellationToken);
        await serverHost.ShutdownAsync(TestContext.Current.CancellationToken);

        consumerCts.Cancel();
        await delayedConsumer;

        Assert.Equal(Volatile.Read(ref serverCallbacks.ConnectedCount), Volatile.Read(ref serverCallbacks.DisconnectedCount));
        Assert.Equal(10, Volatile.Read(ref serverCallbacks.ProtocolErrors));
        Assert.Equal(5, Volatile.Read(ref serverCallbacks.PartialTimeouts));
        Assert.Equal(0, serverHost.ActiveConnectionCount);
        Assert.Equal(0, serverHost.Table.ActiveFlushingCount);
        Assert.Equal(serverHost.Table.RecvPool.AllocatedCount, serverHost.Table.RecvPool.FreeCount);
        Assert.Equal(serverHost.Table.SendPool.AllocatedCount, serverHost.Table.SendPool.FreeCount);
        Assert.Equal(clientHost.Table.RecvPool.AllocatedCount, clientHost.Table.RecvPool.FreeCount);
        Assert.Equal(clientHost.Table.SendPool.AllocatedCount, clientHost.Table.SendPool.FreeCount);
    }
}
