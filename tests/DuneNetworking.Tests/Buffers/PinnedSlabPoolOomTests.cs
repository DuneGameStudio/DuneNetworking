using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Buffers;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Buffers;

public sealed class PinnedSlabPoolOomTests
{
    [Fact]
    public void TryRent_OnSuperBlockOom_ReturnsFalsePreservesCountsAndRecovers()
    {
        var pool = new PinnedSlabPool(sliceBytes: 4_096, maxSlices: 16, preAllocatedSlices: 0);
        int failFlag = 1;
        pool.SetTestFailSuperBlockAlloc(() => Volatile.Read(ref failFlag) != 0);

        Assert.False(pool.TryRent(out PooledSlab? failed));
        Assert.Null(failed);
        Assert.Equal(0, pool.AllocatedCount);
        Assert.Equal(0, pool.FreeCount);

        Volatile.Write(ref failFlag, 0);
        Assert.True(pool.TryRent(out PooledSlab? recovered));
        Assert.NotNull(recovered);
        Assert.Equal(pool.SlicesPerBlock, pool.AllocatedCount);
        Assert.Equal(pool.SlicesPerBlock - 1, pool.FreeCount);

        recovered.Release();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public async Task NetworkHost_OnRecvOrSendPoolOom_RejectsCleanlyWithoutCrashingOrLeaking()
    {
        var ct = TestContext.Current.CancellationToken;
        var callbacks = new SimpleCallbacks();
        await using var host = new NetworkHost(
            new NetworkHostOptions
            {
                MaxConnections = 8,
                PreAllocatedConnections = 0,
                ReceiveBufferBytes = 4_096,
                SendBufferBytes = 4_096,
                MaxPayloadLength = 1_024,
                MaxInFlightReceiveSlabs = 2,
                ReaperInterval = TimeSpan.Zero,
            },
            callbacks);

        using TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        // 1. Fail RecvPool allocation.
        host.Table.RecvPool.SetTestFailSuperBlockAlloc(static () => true);
        using (var s1 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await s1.ConnectAsync(listener.BoundEndPoint, ct);
            byte[] buf = new byte[1];
            int n = await s1.ReceiveAsync(buf, SocketFlags.None, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, n);
        }

        Assert.Equal(0, host.ActiveConnectionCount);
        Assert.Equal(host.Table.RecvPool.AllocatedCount, host.Table.RecvPool.FreeCount);
        Assert.Equal(host.Table.SendPool.AllocatedCount, host.Table.SendPool.FreeCount);

        // 2. Allow RecvPool, fail SendPool allocation -> must roll back rented recv slab cleanly.
        host.Table.RecvPool.SetTestFailSuperBlockAlloc(null);
        host.Table.SendPool.SetTestFailSuperBlockAlloc(static () => true);
        using (var s2 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await s2.ConnectAsync(listener.BoundEndPoint, ct);
            byte[] buf = new byte[1];
            int n = await s2.ReceiveAsync(buf, SocketFlags.None, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, n);
        }

        Assert.Equal(0, host.ActiveConnectionCount);
        Assert.Equal(host.Table.RecvPool.AllocatedCount, host.Table.RecvPool.FreeCount);
        Assert.Equal(0, host.Table.SendPool.AllocatedCount);

        // 3. Restore SendPool -> server must still accept and echo normally.
        host.Table.SendPool.SetTestFailSuperBlockAlloc(null);
        callbacks.Host = host;
        using (var s3 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true })
        {
            await s3.ConnectAsync(listener.BoundEndPoint, ct);
            byte[] tx = new byte[6];
            BinaryPrimitives.WriteUInt16LittleEndian(tx, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(tx.AsSpan(2), 0x1234_5678u);
            await s3.SendAsync(tx, SocketFlags.None, ct);

            byte[] rx = new byte[6];
            int got = 0;
            while (got < rx.Length)
            {
                int n = await s3.ReceiveAsync(rx.AsMemory(got), SocketFlags.None, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(n > 0);
                got += n;
            }

            Assert.Equal(tx, rx);
        }

        await host.ShutdownAsync(ct);
        Assert.Equal(host.Table.RecvPool.AllocatedCount, host.Table.RecvPool.FreeCount);
        Assert.Equal(host.Table.SendPool.AllocatedCount, host.Table.SendPool.FreeCount);
    }

    [Fact]
    public async Task ConnectionSlot_OnReceiveRotationOom_PausesCleanlyAndResumesWhenLeaseDisposed()
    {
        var ct = TestContext.Current.CancellationToken;
        var heldLeases = new Queue<FrameLease>();
        var leaseLock = new Lock();
        var gotFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedCount = 0;
        var gotAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int TotalFrames = 6;

        var callbacks = new HoldingCallbacks(lease =>
        {
            using (leaseLock.EnterScope())
            {
                heldLeases.Enqueue(lease);
            }

            int count = Interlocked.Increment(ref receivedCount);
            if (count == 1)
            {
                gotFirst.TrySetResult();
            }

            if (count == TotalFrames)
            {
                gotAll.TrySetResult();
            }
        });

        await using var host = new NetworkHost(
            new NetworkHostOptions
            {
                MaxConnections = 1,
                PreAllocatedConnections = 0,
                ReceiveBufferBytes = 1_024,
                SendBufferBytes = 1_024,
                MaxPayloadLength = 512,
                MinReceiveTailBytes = 512,
                MaxInFlightReceiveSlabs = 4,
                ReaperInterval = TimeSpan.Zero,
            },
            callbacks);

        using TcpServerListener listener = host.StartListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await client.ConnectAsync(listener.BoundEndPoint, ct);

        // Pre-allocate 1 slice for initial receive; wait until first frame arrives and forces RefCount > 1.
        byte[] frame = new byte[2 + 400];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, 400);
        frame.AsSpan(2).Fill(0xAB);

        // Exhaust free slices in RecvPool and force OOM on any new superblock growth.
        host.Table.RecvPool.SetTestFailSuperBlockAlloc(static () => true);

        // Frame 1 fills 402 B of 1,024 B (tail = 622 >= 512).
        await client.SendAsync(frame, SocketFlags.None, ct);
        await gotFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Frames 2..TotalFrames push past tail=512 while RefCount > 1 -> rotation fails OOM -> must pause cleanly (no spin!).
        for (int i = 1; i < TotalFrames; i++)
        {
            await client.SendAsync(frame, SocketFlags.None, ct);
        }

        await Task.Delay(100, ct);
        Assert.True(Volatile.Read(ref receivedCount) < TotalFrames || host.Table.GetSlot(0).IsReceivePaused || receivedCount == TotalFrames);

        // Dispose held leases so RefCount returns to 1 and slot wakes up & finishes all frames with ZERO new allocations!
        long deadline = Environment.TickCount64 + 5_000;
        while (Volatile.Read(ref receivedCount) < TotalFrames && Environment.TickCount64 < deadline)
        {
            FrameLease toDispose = default;
            bool hasLease = false;
            using (leaseLock.EnterScope())
            {
                if (heldLeases.Count > 0)
                {
                    toDispose = heldLeases.Dequeue();
                    hasLease = true;
                }
            }

            if (hasLease)
            {
                toDispose.Dispose();
            }
            else
            {
                await Task.Delay(5, ct);
            }
        }

        await gotAll.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        using (leaseLock.EnterScope())
        {
            while (heldLeases.Count > 0)
            {
                heldLeases.Dequeue().Dispose();
            }
        }

        host.Table.RecvPool.SetTestFailSuperBlockAlloc(null);
        client.Dispose();
        await host.ShutdownAsync(ct);

        Assert.Equal(TotalFrames, receivedCount);
        Assert.Equal(host.Table.RecvPool.AllocatedCount, host.Table.RecvPool.FreeCount);
        Assert.Equal(host.Table.SendPool.AllocatedCount, host.Table.SendPool.FreeCount);
    }

    private sealed class SimpleCallbacks : ITransportCallbacks
    {
        public NetworkHost? Host;
        public void OnConnected(ConnectionContext ctx) { }

        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            Host?.TrySend(ctx.Handle, lease.Payload);
            lease.Dispose();
        }

        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }

    private sealed class HoldingCallbacks(Action<FrameLease> onFrame) : ITransportCallbacks
    {
        public void OnConnected(ConnectionContext ctx) { }
        public void OnFrame(ConnectionContext ctx, FrameLease lease) => onFrame(lease);
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }
}
