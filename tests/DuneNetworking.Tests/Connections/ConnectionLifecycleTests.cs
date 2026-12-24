using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Connections;

namespace DuneNetworking.Tests.Connections;

public sealed class ConnectionLifecycleTests
{
    private ref struct InvalidLengthWriter : IFrameWriter
    {
        public int ReturnValue;
        public int Write(scoped Span<byte> destination) => ReturnValue;
    }

    private ref struct ThrowingWriter : IFrameWriter
    {
        public int Write(scoped Span<byte> destination) => throw new InvalidOperationException("writer-boom");
    }

    private sealed class RecordingCallbacks : ITransportCallbacks
    {
        public Action<ConnectionContext>? OnConnectedAction;
        public Action<ConnectionContext, FrameLease>? OnFrameAction;
        public Action<ConnectionContext, DisconnectReason>? OnDisconnectedAction;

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
            OnDisconnectedAction?.Invoke(ctx, reason);
    }

    internal static (Socket Server, Socket Client) CreateLoopbackPair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.NoDelay = true;
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(8);

        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        client.Connect(listener.LocalEndPoint!);
        Socket server = listener.Accept();
        server.NoDelay = true;
        return (server, client);
    }

    [Fact]
    public async Task OrderingAndTeardownRaceStress_200Connections_ZeroViolationsOrLeaks()
    {
        const int ConnectionCount = 200;
        var options = new NetworkHostOptions
        {
            MaxConnections = 64,
            PreAllocatedConnections = 16,
            ReceiveBufferBytes = 16_384,
            SendBufferBytes = 16_384,
            MaxPayloadLength = 1_024,
        }.ValidateAndNormalize();

        var connectedCounts = new ConcurrentDictionary<ConnectionHandle, int>();
        var disconnectedCounts = new ConcurrentDictionary<ConnectionHandle, int>();
        var orderingViolations = 0;
        var deferredLeases = new ConcurrentBag<(FrameLease Lease, byte ExpectedFill)>();

        var callbacks = new RecordingCallbacks
        {
            OnConnectedAction = ctx =>
            {
                ctx.Tag = ctx.Handle;
                connectedCounts.AddOrUpdate(ctx.Handle, 1, (_, c) => c + 1);
            },
            OnFrameAction = (ctx, lease) =>
            {
                if (!connectedCounts.ContainsKey(ctx.Handle) || disconnectedCounts.ContainsKey(ctx.Handle))
                {
                    Interlocked.Increment(ref orderingViolations);
                }

                // Retain a subset of leases past slot teardown to verify cross-slot memory safety.
                if ((lease.Length & 3) == 0 && lease.Length > 0)
                {
                    deferredLeases.Add((lease, lease.Payload[0]));
                }
                else
                {
                    lease.Dispose();
                }
            },
            OnDisconnectedAction = (ctx, _) =>
            {
                if (!Equals(ctx.Tag, ctx.Handle))
                {
                    Interlocked.Increment(ref orderingViolations);
                }

                disconnectedCounts.AddOrUpdate(ctx.Handle, 1, (_, c) => c + 1);
            },
        };

        var table = new ConnectionTable(options, callbacks);
        var tasks = new Task[ConnectionCount];
        var sem = new SemaphoreSlim(32);

        for (int i = 0; i < ConnectionCount; i++)
        {
            int idx = i;
            tasks[i] = Task.Run(async () =>
            {
                await sem.WaitAsync(TestContext.Current.CancellationToken);
                try
                {
                    (Socket serverSock, Socket clientSock) = CreateLoopbackPair();
                    using (clientSock)
                    {
                        ConnectionHandle handle;
                        while (!table.TryActivate(serverSock, null, out handle))
                        {
                            await Task.Delay(1, TestContext.Current.CancellationToken);
                        }

                        byte fill = (byte)((idx % 200) + 1);
                        byte[] payload = new byte[12];
                        Array.Fill(payload, fill);

                        // Send 4 frames from raw client socket to server slot.
                        byte[] frame = new byte[2 + payload.Length];
                        frame[0] = (byte)payload.Length;
                        frame[1] = 0;
                        payload.CopyTo(frame, 2);

                        for (int m = 0; m < 4; m++)
                        {
                            await clientSock.SendAsync(frame, SocketFlags.None, TestContext.Current.CancellationToken);
                        }

                        // Hammer TrySend and close concurrently from the test side.
                        Task sendHammer = Task.Run(() =>
                        {
                            byte[] reply = [1, 2, 3, 4];
                            for (int s = 0; s < 16; s++)
                            {
                                table.TrySend(handle, reply);
                            }
                        }, TestContext.Current.CancellationToken);

                        if ((idx & 1) == 0)
                        {
                            table.Disconnect(handle, DisconnectReason.LocalDisconnect);
                        }
                        else
                        {
                            table.DisconnectAfterFlush(handle, DisconnectReason.LocalDisconnect);
                        }

                        await sendHammer;
                    }
                }
                finally
                {
                    sem.Release();
                }
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(tasks);

        table.MarkShuttingDown();
        table.AbortAllActive(DisconnectReason.HostShutdown);
        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(0, orderingViolations);
        Assert.Equal(ConnectionCount, connectedCounts.Count);
        Assert.Equal(ConnectionCount, disconnectedCounts.Count);
        foreach (KeyValuePair<ConnectionHandle, int> kv in connectedCounts)
        {
            Assert.Equal(1, kv.Value);
            Assert.Equal(1, disconnectedCounts[kv.Key]);
        }

        // Verify deferred leases held across slot recycles are intact, then release them.
        foreach ((FrameLease lease, byte expectedFill) in deferredLeases)
        {
            for (int b = 0; b < lease.Length; b++)
            {
                Assert.Equal(expectedFill, lease.Payload[b]);
            }

            lease.Dispose();
        }

        Assert.Equal(0, table.ActiveConnectionCount);
        Assert.Equal(0, table.ActiveFlushingCount);
        Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
        Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
        table.DisposeSlotPrimitives();
    }

    [Fact]
    public async Task DisconnectAfterFlush_DeliversAll64KiBAndCleanFinWithoutDelays()
    {
        var options = new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 2,
            ReceiveBufferBytes = 131_072,
            SendBufferBytes = 131_072,
            MaxPayloadLength = 65_535,
        }.ValidateAndNormalize();

        ConnectionTable? table = null;
        var disconnectedTcs = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] responseChunk = new byte[4_096];
        for (int i = 0; i < responseChunk.Length; i++)
        {
            responseChunk[i] = (byte)(i & 0xFF);
        }

        var callbacks = new RecordingCallbacks
        {
            OnFrameAction = (ctx, lease) =>
            {
                lease.Dispose();
                for (int i = 0; i < 16; i++)
                {
                    Assert.Equal(SendStatus.Queued, table!.TrySend(ctx.Handle, responseChunk));
                }

                Assert.True(table!.DisconnectAfterFlush(ctx.Handle, DisconnectReason.LocalDisconnect));
            },
            OnDisconnectedAction = (_, reason) => disconnectedTcs.TrySetResult(reason),
        };

        table = new ConnectionTable(options, callbacks);
        (Socket serverSock, Socket clientSock) = CreateLoopbackPair();

        using (clientSock)
        {
            Assert.True(table.TryActivate(serverSock, null, out _));

            // Send 1-byte trigger frame ([1, 0, 0x77]).
            await clientSock.SendAsync(new byte[] { 1, 0, 0x77 }, SocketFlags.None, TestContext.Current.CancellationToken);

            // Read until clean TCP FIN (0 bytes).
            int expectedTotal = 16 * (2 + responseChunk.Length);
            byte[] received = new byte[expectedTotal + 64];
            int totalRead = 0;

            while (true)
            {
                int n = await clientSock.ReceiveAsync(received.AsMemory(totalRead), SocketFlags.None, TestContext.Current.CancellationToken);
                if (n == 0)
                {
                    break;
                }

                totalRead += n;
            }

            Assert.Equal(expectedTotal, totalRead);
            for (int f = 0; f < 16; f++)
            {
                int offset = f * (2 + responseChunk.Length);
                int len = received[offset] | (received[offset + 1] << 8);
                Assert.Equal(responseChunk.Length, len);
                Assert.True(received.AsSpan(offset + 2, responseChunk.Length).SequenceEqual(responseChunk));
            }
        }

        DisconnectReason reason = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(DisconnectReason.LocalDisconnect, reason);

        table.MarkShuttingDown();
        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken);
        Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
        Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
        table.DisposeSlotPrimitives();
    }

    [Fact]
    public async Task WriterInvalidLengthAndException_RollBackCleanly_AndSubsequentValidSendSucceeds()
    {
        var options = new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 2,
        }.ValidateAndNormalize();

        var disconnectedTcs = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new RecordingCallbacks
        {
            OnDisconnectedAction = (_, reason) => disconnectedTcs.TrySetResult(reason),
        };

        var table = new ConnectionTable(options, callbacks);
        (Socket serverSock, Socket clientSock) = CreateLoopbackPair();

        using (clientSock)
        {
            Assert.True(table.TryActivate(serverSock, null, out ConnectionHandle handle));

            var zeroWriter = new InvalidLengthWriter { ReturnValue = 0 };
            Assert.Equal(SendStatus.InvalidWriterLength, table.TrySend(handle, 16, ref zeroWriter));

            var overflowWriter = new InvalidLengthWriter { ReturnValue = 17 };
            Assert.Equal(SendStatus.InvalidWriterLength, table.TrySend(handle, 16, ref overflowWriter));

            Assert.Throws<InvalidOperationException>(() =>
            {
                var throwingWriter = new ThrowingWriter();
                table.TrySend(handle, 16, ref throwingWriter);
            });

            byte[] validPayload = [0x11, 0x22, 0x33, 0x44];
            Assert.Equal(SendStatus.Queued, table.TrySend(handle, validPayload));
            Assert.True(table.DisconnectAfterFlush(handle, DisconnectReason.LocalDisconnect));

            byte[] rx = new byte[16];
            int total = 0;
            while (true)
            {
                int n = await clientSock.ReceiveAsync(rx.AsMemory(total), SocketFlags.None, TestContext.Current.CancellationToken);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }

            Assert.Equal(6, total);
            Assert.Equal(4, rx[0] | (rx[1] << 8));
            Assert.True(rx.AsSpan(2, 4).SequenceEqual(validPayload));
        }

        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        table.MarkShuttingDown();
        await table.WaitForAllSlotsDrainedAsync(TestContext.Current.CancellationToken);
        Assert.Equal(table.RecvPool.AllocatedCount, table.RecvPool.FreeCount);
        Assert.Equal(table.SendPool.AllocatedCount, table.SendPool.FreeCount);
        table.DisposeSlotPrimitives();
    }
}
