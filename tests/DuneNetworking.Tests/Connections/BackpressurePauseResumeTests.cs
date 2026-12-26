using System.Collections.Concurrent;
using System.Net.Sockets;
using DuneNetworking.Connections;

namespace DuneNetworking.Tests.Connections;

public sealed class BackpressurePauseResumeTests
{
    private sealed class CapturingCallbacks(Action<ConnectionContext, FrameLease> onFrame, Action<DisconnectReason> onDisconnected)
        : ITransportCallbacks
    {
        public void OnConnected(ConnectionContext ctx) { }
        public void OnFrame(ConnectionContext ctx, FrameLease lease) => onFrame(ctx, lease);
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) => onDisconnected(reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReceiveBackpressure_PausesAtSlabCap_AndResumesWhenLeasesDisposed(int maxInFlightSlabs)
    {
        const int TotalFrames = 64;
        const int PayloadSize = 1_000;

        var options = new NetworkHostOptions
        {
            MaxConnections = 2,
            PreAllocatedConnections = 1,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            MinReceiveTailBytes = 512,
            MaxInFlightReceiveSlabs = maxInFlightSlabs,
        }.ValidateAndNormalize();

        var heldLeases = new ConcurrentQueue<FrameLease>();
        var pausedHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        int receivedCount = 0;

        ConnectionTable? table = null;
        var callbacks = new CapturingCallbacks(
            (_, lease) =>
            {
                heldLeases.Enqueue(lease);
                int count = Interlocked.Increment(ref receivedCount);
                if (count >= TotalFrames)
                {
                    allReceived.TrySetResult();
                }
            },
            reason => disconnected.TrySetResult(reason));

        table = new ConnectionTable(options, callbacks);
        (Socket serverSock, Socket clientSock) = ConnectionLifecycleTests.CreateLoopbackPair();

        using (clientSock)
        {
            Assert.True(table.TryActivate(serverSock, null, out ConnectionHandle handle));
            ConnectionSlot slot = table.GetSlot(handle.SlotIndex);

            // Push frames continuously from a background task while server holds all FrameLeases.
            Task sender = Task.Run(async () =>
            {
                byte[] frame = new byte[2 + PayloadSize];
                frame[0] = (byte)(PayloadSize & 0xFF);
                frame[1] = (byte)(PayloadSize >> 8);
                for (int i = 0; i < TotalFrames; i++)
                {
                    Array.Fill(frame, (byte)(i + 1), 2, PayloadSize);
                    await clientSock.SendAsync(frame, SocketFlags.None, TestContext.Current.CancellationToken);
                }
            }, TestContext.Current.CancellationToken);

            // Wait until the slot enters ReceivePaused (proving backpressure activated).
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!slot.IsReceivePaused && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }

            Assert.True(slot.IsReceivePaused, "Expected receive loop to pause at MaxInFlightReceiveSlabs.");
            pausedHit.TrySetResult();

            // Drain held leases gradually and verify every frame arrives intact in order.
            int verified = 0;
            while (verified < TotalFrames)
            {
                if (heldLeases.TryDequeue(out FrameLease lease))
                {
                    byte expectedByte = (byte)(verified + 1);
                    Assert.Equal(PayloadSize, lease.Length);
                    Assert.Equal(expectedByte, lease.Payload[0]);
                    Assert.Equal(expectedByte, lease.Payload[PayloadSize - 1]);
                    lease.Dispose();
                    verified++;
                }
                else
                {
                    await Task.Delay(2, TestContext.Current.CancellationToken);
                }
            }

            await sender;
            await allReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            table.Disconnect(handle, DisconnectReason.LocalDisconnect);
        }

        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        table.MarkShuttingDown();
        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, table.ActiveConnectionCount);
        Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
        Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
        table.DisposeSlotPrimitives();
    }

    [Fact]
    public async Task DisconnectWhileReceivePaused_ReleasesCleanlyWithZeroLeaks()
    {
        var options = new NetworkHostOptions
        {
            MaxConnections = 2,
            PreAllocatedConnections = 1,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            MinReceiveTailBytes = 512,
            MaxInFlightReceiveSlabs = 1,
        }.ValidateAndNormalize();

        var held = new ConcurrentQueue<FrameLease>();
        var disconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);

        var callbacks = new CapturingCallbacks(
            (_, lease) => held.Enqueue(lease),
            reason => disconnected.TrySetResult(reason));

        var table = new ConnectionTable(options, callbacks);
        (Socket serverSock, Socket clientSock) = ConnectionLifecycleTests.CreateLoopbackPair();

        using (clientSock)
        {
            Assert.True(table.TryActivate(serverSock, null, out ConnectionHandle handle));
            ConnectionSlot slot = table.GetSlot(handle.SlotIndex);

            byte[] frame = new byte[2 + 1_000];
            frame[0] = 0xE8;
            frame[1] = 0x03;
            for (int i = 0; i < 6; i++)
            {
                await clientSock.SendAsync(frame, SocketFlags.None, TestContext.Current.CancellationToken);
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!slot.IsReceivePaused && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }

            Assert.True(slot.IsReceivePaused);

            // Disconnect WHILE paused — must complete OnDisconnected immediately even before user disposes leases!
            Assert.True(table.Disconnect(handle, DisconnectReason.LocalDisconnect));
            DisconnectReason reason = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(DisconnectReason.LocalDisconnect, reason);
        }

        // Now dispose user's held leases after disconnect -> all slabs must return cleanly.
        while (held.TryDequeue(out FrameLease lease))
        {
            lease.Dispose();
        }

        table.MarkShuttingDown();
        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, table.ActiveConnectionCount);
        Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
        Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
        table.DisposeSlotPrimitives();
    }

    [Fact]
    public async Task Disconnect_Racing_ReceivePause_Across50Iterations_NeverDeadlocksOrLeaks()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new NetworkHostOptions
        {
            MaxConnections = 2,
            PreAllocatedConnections = 1,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            MinReceiveTailBytes = 512,
            MaxInFlightReceiveSlabs = 1,
        }.ValidateAndNormalize();

        byte[] burst = new byte[6 * (2 + 1_000)];
        for (int i = 0; i < 6; i++)
        {
            burst[i * 1_002] = 0xE8;
            burst[(i * 1_002) + 1] = 0x03;
        }

        for (int iter = 0; iter < 50; iter++)
        {
            var held = new ConcurrentQueue<FrameLease>();
            var disconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            var table = new ConnectionTable(options, new CapturingCallbacks((_, l) => held.Enqueue(l), r => disconnected.TrySetResult(r)));
            (Socket serverSock, Socket clientSock) = ConnectionLifecycleTests.CreateLoopbackPair();

            using (clientSock)
            {
                Assert.True(table.TryActivate(serverSock, null, out ConnectionHandle handle));
                Task sendTask = Task.Run(async () =>
                {
                    try { await clientSock.SendAsync(burst, SocketFlags.None, ct); } catch (SocketException) { }
                }, CancellationToken.None);

                // Race Disconnect directly against the receive loop transitioning into pause.
                if ((iter & 1) == 0)
                {
                    Thread.SpinWait((iter % 8) * 100);
                }

                table.Disconnect(handle, DisconnectReason.LocalDisconnect);
                await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await sendTask;
            }

            while (held.TryDequeue(out FrameLease lease))
            {
                lease.Dispose();
            }

            table.MarkShuttingDown();
            await table.WaitForAllSlotsDrainedAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, table.ActiveConnectionCount);
            Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
            Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
            table.DisposeSlotPrimitives();
        }
    }

    [Fact]
    public async Task SlabRelease_Racing_ReceivePause_WithMaxInFlight1_NeverDeadlocksOrDropsFrames()
    {
        var ct = TestContext.Current.CancellationToken;
        const int PayloadSize = 1_000;
        const int FramesPerIter = 24;

        var options = new NetworkHostOptions
        {
            MaxConnections = 2,
            PreAllocatedConnections = 1,
            ReceiveBufferBytes = 4_096,
            SendBufferBytes = 4_096,
            MaxPayloadLength = 1_024,
            MinReceiveTailBytes = 512,
            MaxInFlightReceiveSlabs = 1,
        }.ValidateAndNormalize();

        byte[] batch = new byte[FramesPerIter * (2 + PayloadSize)];
        for (int i = 0; i < FramesPerIter; i++)
        {
            int offset = i * (2 + PayloadSize);
            batch[offset] = (byte)(PayloadSize & 0xFF);
            batch[offset + 1] = (byte)(PayloadSize >> 8);
            Array.Fill(batch, (byte)(i + 1), offset + 2, PayloadSize);
        }

        for (int iter = 0; iter < 50; iter++)
        {
            var queue = new ConcurrentQueue<FrameLease>();
            using var signal = new SemaphoreSlim(0);
            var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            int received = 0;

            var table = new ConnectionTable(options, new CapturingCallbacks(
                (_, lease) =>
                {
                    queue.Enqueue(lease);
                    signal.Release();
                },
                r => disconnected.TrySetResult(r)));

            (Socket serverSock, Socket clientSock) = ConnectionLifecycleTests.CreateLoopbackPair();
            using var consumerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            using (clientSock)
            {
                Assert.True(table.TryActivate(serverSock, null, out ConnectionHandle handle));

                // Aggressive consumer thread disposes leases immediately on arrival to race PooledSlab.Release against pause.
                Task consumer = Task.Run(async () =>
                {
                    while (!consumerCts.IsCancellationRequested)
                    {
                        if (!await signal.WaitAsync(10, consumerCts.Token).ConfigureAwait(false))
                        {
                            continue;
                        }

                        while (queue.TryDequeue(out FrameLease lease))
                        {
                            int idx = Interlocked.Increment(ref received);
                            byte expected = (byte)idx;
                            Assert.Equal(PayloadSize, lease.Length);
                            Assert.Equal(expected, lease.Payload[0]);
                            lease.Dispose();

                            if (idx >= FramesPerIter)
                            {
                                allReceived.TrySetResult();
                                return;
                            }
                        }
                    }
                }, CancellationToken.None);

                await clientSock.SendAsync(batch, SocketFlags.None, ct);
                await allReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await consumerCts.CancelAsync();
                try { await consumer; } catch (OperationCanceledException) { }

                table.Disconnect(handle, DisconnectReason.LocalDisconnect);
            }

            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            table.MarkShuttingDown();
            await table.WaitForAllSlotsDrainedAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(0, table.ActiveConnectionCount);
            Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
            Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
            table.DisposeSlotPrimitives();
        }
    }
}
