using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Integration;

public sealed class ZeroAllocationGateTests
{
    private ref struct CounterFrameWriter : IFrameWriter
    {
        public long Value;

        public int Write(scoped Span<byte> destination)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination, Value);
            return 8;
        }
    }

    private sealed class PingPongServerCallbacks : ITransportCallbacks, IDisposable
    {
        private readonly FrameLease[] _ring = new FrameLease[1024];
        private readonly ConnectionHandle[] _handles = new ConnectionHandle[1024];
        private readonly AutoResetEvent _signal = new(false);
        private int _writeIdx;
        private int _readIdx;
        private int _stopped;
        private Thread? _worker;

        public NetworkHost? Host;
        public long ConsumerAllocatedBytes;

        public void StartConsumer(int warmupFrames, int measuredFrames)
        {
            _worker = new Thread(() =>
            {
                int processed = 0;
                int total = warmupFrames + measuredFrames;
                long before = 0;

                while (processed < total && Volatile.Read(ref _stopped) == 0)
                {
                    while (Volatile.Read(ref _writeIdx) == Volatile.Read(ref _readIdx))
                    {
                        if (Volatile.Read(ref _stopped) != 0)
                        {
                            return;
                        }

                        _signal.WaitOne(1);
                    }

                    int slot = _readIdx & 1023;
                    FrameLease lease = _ring[slot];
                    ConnectionHandle handle = _handles[slot];
                    Volatile.Write(ref _readIdx, _readIdx + 1);

                    if (processed == warmupFrames)
                    {
                        before = GC.GetAllocatedBytesForCurrentThread();
                    }

                    long seq = BinaryPrimitives.ReadInt64LittleEndian(lease.Payload);
                    lease.Dispose();

                    var writer = new CounterFrameWriter { Value = seq };
                    Host!.TrySend(handle, 8, ref writer);
                    processed++;
                }

                ConsumerAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            })
            { IsBackground = true };
            _worker.Start();
        }

        public void Dispose()
        {
            Volatile.Write(ref _stopped, 1);
            _signal.Set();
            _worker?.Join(TimeSpan.FromSeconds(5));
            _signal.Dispose();
        }

        public void OnConnected(ConnectionContext ctx) { }

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            int idx = _writeIdx;
            _ring[idx & 1023] = lease;
            _handles[idx & 1023] = ctx.Handle;
            Volatile.Write(ref _writeIdx, idx + 1);
            _signal.Set();
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }

    private sealed class PingPongClientCallbacks : ITransportCallbacks, IDisposable
    {
        private readonly AutoResetEvent _replyEvent = new(false);
        private long _lastSeq = -1;

        public long WaitForNextReply()
        {
            _replyEvent.WaitOne(TimeSpan.FromSeconds(5));
            return Volatile.Read(ref _lastSeq);
        }

        public void OnConnected(ConnectionContext ctx) { }

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            long seq = BinaryPrimitives.ReadInt64LittleEndian(lease.Payload);
            lease.Dispose();
            Volatile.Write(ref _lastSeq, seq);
            _replyEvent.Set();
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) => _replyEvent.Set();

        public void Dispose() => _replyEvent.Dispose();
    }

    [Fact]
    public async Task Loopback100KFrames_CrossThreadFrameLeaseHandoff_AllocatesZeroBytes()
    {
        const int WarmupFrames = 1_000;
        const int MeasuredFrames = 100_000;

        using var serverCallbacks = new PingPongServerCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 2,
            ReceiveBufferBytes = 65_536,
            SendBufferBytes = 65_536,
            MaxPayloadLength = 1_024,
            ReaperInterval = TimeSpan.Zero,
        }, serverCallbacks);
        serverCallbacks.Host = serverHost;
        serverCallbacks.StartConsumer(WarmupFrames, MeasuredFrames);

        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        using var clientCallbacks = new PingPongClientCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 2,
            ReceiveBufferBytes = 65_536,
            SendBufferBytes = 65_536,
            MaxPayloadLength = 1_024,
            ReaperInterval = TimeSpan.Zero,
        }, clientCallbacks);

        ConnectResult conn = await clientHost.ConnectAsync(
            listener.BoundEndPoint,
            TimeSpan.FromSeconds(5),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(conn.IsSuccess);

        long senderAllocated = -1;
        var senderThread = new Thread(() =>
        {
            for (int i = 0; i < WarmupFrames; i++)
            {
                var w = new CounterFrameWriter { Value = i };
                Assert.Equal(SendStatus.Queued, clientHost.TrySend(conn.Handle, 8, ref w));
                Assert.Equal(i, clientCallbacks.WaitForNextReply());
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < MeasuredFrames; i++)
            {
                var w = new CounterFrameWriter { Value = i };
                SendStatus status = clientHost.TrySend(conn.Handle, 8, ref w);
                if (status != SendStatus.Queued)
                {
                    throw new InvalidOperationException($"Unexpected SendStatus: {status}");
                }

                long echoed = clientCallbacks.WaitForNextReply();
                if (echoed != i)
                {
                    throw new InvalidOperationException($"Expected {i}, got {echoed}");
                }
            }

            senderAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        });

        senderThread.Start();
        senderThread.Join(TimeSpan.FromSeconds(30));
        Assert.False(senderThread.IsAlive, "Ping-pong sender thread timed out.");

        await clientHost.ShutdownAsync(TestContext.Current.CancellationToken);
        await serverHost.ShutdownAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, senderAllocated);
        Assert.Equal(0, serverCallbacks.ConsumerAllocatedBytes);
        Assert.Equal(serverHost.Table.RecvPool.AllocatedCount, serverHost.Table.RecvPool.FreeCount);
        Assert.Equal(serverHost.Table.SendPool.AllocatedCount, serverHost.Table.SendPool.FreeCount);
        Assert.Equal(clientHost.Table.RecvPool.AllocatedCount, clientHost.Table.RecvPool.FreeCount);
        Assert.Equal(clientHost.Table.SendPool.AllocatedCount, clientHost.Table.SendPool.FreeCount);
    }
}
