using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;
using TransportLib = global::DuneTransport.Transport.Transport;

namespace DuneTransport.Tests
{
    /// <summary>
    /// Continuous receive: one arm call keeps the reads coming, and everything that made the
    /// manual loop correct still holds while the transport runs it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="TransportLib.ReceiveContinuousAsync"/> moves a subscriber's re-arm inside the
    /// transport, which removes the last per-packet call from the receive path. It is a mode on top
    /// of the existing machine rather than a new machine: the same single slot, the same claim and
    /// park states, the same two-phase framing, the same release discipline. That is the thing worth
    /// pinning — a mode that quietly changed backpressure, or that a close could no longer end, or
    /// that walked the stack the way the naive re-arm used to, would still deliver packets and would
    /// look healthy in any test that only counted packets.
    /// </para>
    /// <para>
    /// So each test here pins one of the four things the mode must not break: the flat stack (it is
    /// the latency promise), the pool's books (every slot back, and a stall that says so once), the
    /// close from inside a handler (ordinary, and it must return), and the answer channel (a decline
    /// still comes back from the call that got the decline).
    /// </para>
    /// </remarks>
    public class ContinuousReceiveSoakTests
    {
        private const int Payload = 32;
        private const int WireBytes = Payload + 2;
        private const int BurstFrames = 50_000;
        private const int StackDepthCeiling = 4;


        [Fact]
        public void OneArmCallDeliversTheWholeBurst_OnOneFrame()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            int depth = 0, maxDepth = 0, delivered = 0, outOfOrder = 0, shortPayloads = 0;
            long nextExpected = 0;
            var reports = new List<TransportError>();
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                int level = ++depth;
                if (level > maxDepth) maxDepth = level;
                try
                {
                    var payload = segment.Memory;
                    if (payload.Length != Payload) Interlocked.Increment(ref shortPayloads);
                    else
                    {
                        long seq = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
                        if (seq != Interlocked.Read(ref nextExpected)) Interlocked.Increment(ref outOfOrder);
                        Interlocked.Exchange(ref nextExpected, seq + 1);
                    }
                    Interlocked.Increment(ref delivered);
                    segment.Release();
                }
                finally
                {
                    depth = level - 1;
                }
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            Assert.Equal(TransportError.None, reader.ReceiveContinuousAsync());
            Assert.True(reader.IsContinuousReceive);

            var feeder = new Thread(() =>
            {
                var frame = new byte[WireBytes];
                for (long seq = 0; seq < BurstFrames; seq++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);
                    BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(2, 8), seq);
                    writer.Send(frame, SocketFlags.None);
                }
                writer.Shutdown(SocketShutdown.Send);
            });
            feeder.IsBackground = true;
            feeder.Start();

            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= BurstFrames, 120_000),
                $"the pump stopped at {Volatile.Read(ref delivered)} of {BurstFrames} frames");
            feeder.Join(TimeSpan.FromSeconds(10));

            Assert.Equal(0, Volatile.Read(ref shortPayloads));
            Assert.True(Volatile.Read(ref outOfOrder) == 0,
                "the pump reordered or lost a packet: two reads were live at once");

            Assert.True(maxDepth <= StackDepthCeiling,
                $"delivery nested {maxDepth} frames deep; one arm must deliver a burst on one frame "
                + "(measured 1 here, the same as the re-arm loop in InlineCompletionSoakTests)");

            Assert.True(WaitUntil(() => { lock (gate) return reports.Count > 0; }, 15_000),
                "the FIN never arrived as a report after the whole burst was delivered");
            lock (gate)
            {
                Assert.Single(reports);
                Assert.Equal(TransportError.SocketDisconnected, reports[0]);
            }
            writer.Dispose();
        }

        [Fact]
        public void ContinuousModeWithAReArmingHandler_DeliversEveryPacket_AndReportsNothing()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            int delivered = 0, reArmDeclines = 0, maxDepth = 0, depth = 0;
            var reports = new List<TransportError>();
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                int level = ++depth;
                if (level > maxDepth) maxDepth = level;
                try
                {
                    Interlocked.Increment(ref delivered);
                    segment.Release();
                    if (reader.ReceiveAsync() != TransportError.None)
                        Interlocked.Increment(ref reArmDeclines);
                }
                finally
                {
                    depth = level - 1;
                }
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            Assert.Equal(TransportError.None, reader.ReceiveContinuousAsync());

            const int frames = 2_000;
            var feeder = new Thread(() =>
            {
                var frame = new byte[WireBytes];
                for (long seq = 0; seq < frames; seq++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);
                    BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(2, 8), seq);
                    writer.Send(frame, SocketFlags.None);
                }
                writer.Shutdown(SocketShutdown.Send);
            });
            feeder.IsBackground = true;
            feeder.Start();

            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= frames, 60_000),
                $"stopped at {Volatile.Read(ref delivered)} of {frames}");
            feeder.Join(TimeSpan.FromSeconds(10));

            Assert.True(Volatile.Read(ref reArmDeclines) == 0,
                "the handler's own re-arm was refused: the pump and the handler both claimed one slot");
            Assert.True(maxDepth <= StackDepthCeiling, $"nested {maxDepth} frames deep");
            Assert.True(WaitUntil(() => { lock (gate) return reports.Count > 0; }, 15_000),
                "the FIN never arrived");
            lock (gate)
            {
                Assert.Single(reports);
                Assert.Equal(TransportError.SocketDisconnected, reports[0]);
            }
            Assert.True(reader.IsContinuousReceive, "the mode must survive a handler that arms by hand");
            writer.Dispose();
        }


        [Fact]
        public void PoolExhaustionStopsThePump_ReportsOnce_AndOneArmResumesThePumping()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 4 });

            var held = new List<Segment>();
            var gate = new object();
            var reports = new List<TransportError>();
            int delivered = 0;

            reader.OnPacketReceived += (_, segment) =>
            {
                lock (gate) held.Add(segment);
                Interlocked.Increment(ref delivered);
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            var frames = new List<byte[]>();
            for (int seq = 0; seq < 6; seq++)
            {
                var frame = new byte[WireBytes];
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(2, 8), seq);
                frames.Add(frame);
            }
            foreach (var frame in frames) writer.Send(frame, SocketFlags.None);

            Assert.Equal(TransportError.None, reader.ReceiveContinuousAsync());

            Assert.True(WaitUntil(() => CountReports(gate, reports, TransportError.PoolExhausted) >= 1, 15_000),
                $"the pump ran dry without saying so (delivered={Volatile.Read(ref delivered)}, "
                + $"free={FreeSlots(reader, "_receiveBuffer")})");
            int stalledAt = Volatile.Read(ref delivered);
            Assert.Equal(4, stalledAt);

            Thread.Sleep(200);
            Assert.Equal(1, CountReports(gate, reports, TransportError.PoolExhausted));
            Assert.Equal(stalledAt, Volatile.Read(ref delivered));
            Assert.True(reader.IsContinuousReceive,
                "backpressure is not the end of the mode: the application is expected to resume it");

            Segment toFree;
            lock (gate) toFree = held[0];
            toFree.Release();
            Assert.Equal(TransportError.None, reader.ReceiveAsync());

            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= stalledAt + 1, 15_000),
                $"arming one read did not restart the pump (delivered={Volatile.Read(ref delivered)})");

            Assert.True(WaitUntil(() => CountReports(gate, reports, TransportError.PoolExhausted) == 2, 15_000),
                "the resumed pump did not report its second stall");
            Assert.Equal(5, Volatile.Read(ref delivered));
            Thread.Sleep(200);
            Assert.Equal(2, CountReports(gate, reports, TransportError.PoolExhausted));

            lock (gate)
            {
                foreach (var segment in held) segment.Release();
            }
            writer.Dispose();
        }


        [Fact]
        public void DisposingFromTheDeliveryCallback_Returns_AndEveryReceiveSlotIsBack()
        {
            var (writer, readerSocket) = Pair();
            var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 8 });

            int baseline = FreeSlots(reader, "_receiveBuffer");
            int delivered = 0;
            bool closeReturned = false;
            int closeMilliseconds = -1;
            var closed = new ManualResetEventSlim(false);

            reader.OnPacketReceived += (t, segment) =>
            {
                Interlocked.Increment(ref delivered);
                segment.Release();

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var closer = new Thread(() =>
                {
                    reader.Dispose();
                    Volatile.Write(ref closeReturned, true);
                    closed.Set();
                });
                closer.IsBackground = true;
                closer.Start();
                closer.Join(TimeSpan.FromSeconds(10));
                closeMilliseconds = (int)stopwatch.ElapsedMilliseconds;
            };

            var frame = new byte[WireBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);
            writer.Send(frame, SocketFlags.None);

            Assert.Equal(TransportError.None, reader.ReceiveContinuousAsync());

            Assert.True(closed.Wait(TimeSpan.FromSeconds(15)), "closing from inside the delivery never returned");
            Assert.True(Volatile.Read(ref closeReturned));
            Assert.True(closeMilliseconds < 5_000,
                $"Dispose from inside a delivery took {closeMilliseconds} ms (a spin, not a close)");

            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.False(reader.IsConnected);
            Assert.False(reader.ReceiveArmed, "the pump left a slot claimed after the connection ended");

            Assert.True(WaitUntil(() => FreeSlots(reader, "_receiveBuffer") == baseline, 5_000),
                $"slots outstanding after close: free={FreeSlots(reader, "_receiveBuffer")} baseline={baseline}");

            Assert.Equal(TransportError.ObjectDisposed, reader.ReceiveAsync());
            Assert.Equal(baseline, FreeSlots(reader, "_receiveBuffer"));
            writer.Dispose();
        }


        [Fact]
        public void StoppingThePumpMidPacket_KeepsThePacket_AndTheNextReadIsTheApplications()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 8 });

            int delivered = 0;
            int firstStopSaid = -1;
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                int n = Interlocked.Increment(ref delivered);
                if (n == 1)
                    Volatile.Write(ref firstStopSaid, reader.StopContinuousReceive() ? 1 : 0);
                segment.Release();
            };

            for (int seq = 0; seq < 3; seq++)
            {
                var frame = new byte[WireBytes];
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(2, 8), seq);
                writer.Send(frame, SocketFlags.None);
            }

            Assert.Equal(TransportError.None, reader.ReceiveContinuousAsync());

            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= 1, 15_000), "no delivery");
            Thread.Sleep(300);
            Assert.True(Volatile.Read(ref firstStopSaid) == 1,
                "StopContinuousReceive reported nothing although the mode was on");
            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.False(reader.IsContinuousReceive);
            Assert.False(reader.StopContinuousReceive(), "the mode was already off, and that must be said");

            Assert.Equal(TransportError.None, reader.ReceiveAsync());
            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= 2, 15_000),
                "the explicit arm did not deliver the next packet");
            Thread.Sleep(300);
            Assert.Equal(2, Volatile.Read(ref delivered));

            reader.StopContinuousReceive();
            writer.Dispose();
        }

        [Fact]
        public void ADeclinedStart_LeavesTheModeExactlyAsItFoundIt()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 4 });

            Assert.Equal(TransportError.None, reader.ReceiveAsync());
            Assert.False(reader.IsContinuousReceive);
            Assert.Equal(TransportError.ReceiveAlreadyPending, reader.ReceiveContinuousAsync());
            Assert.False(reader.IsContinuousReceive,
                "a declined start turned the mode on anyway: a hand-armed reader would then find the "
                + "pump withdrawn and no mode to restart");

            var (writerOn, onSocket) = Pair();
            using var onReader = new TransportLib(onSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 4 });
            Assert.Equal(TransportError.None, onReader.ReceiveContinuousAsync());
            Assert.True(onReader.IsContinuousReceive);
            Assert.Equal(TransportError.ReceiveAlreadyPending, onReader.ReceiveContinuousAsync());
            Assert.True(onReader.IsContinuousReceive,
                "a refused extra arm withdrew a mode that had a read in flight behind it");

            var (writer2, deadSocket) = Pair();
            var dead = new TransportLib(deadSocket, new TransportOptions { SegmentSize = 128, SegmentCount = 4 });
            dead.Dispose();
            Assert.Equal(TransportError.ObjectDisposed, dead.ReceiveContinuousAsync());
            Assert.False(dead.IsContinuousReceive);

            writer.Dispose();
            writer2.Dispose();
        }


        private static int CountReports(object gate, List<TransportError> reports, TransportError wanted)
        {
            lock (gate) return reports.Count(error => error == wanted);
        }

        private static int FreeSlots(TransportLib transport, string poolName)
        {
            var pool = typeof(TransportLib)
                .GetProperty(poolName, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(transport)!;
            return (int)pool.GetType().GetProperty("FreeCount")!.GetValue(pool)!;
        }

        private static bool WaitUntil(Func<bool> condition, int milliseconds)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(5);
            }
            return condition();
        }

        private static (Socket, Socket) Pair()
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect((IPEndPoint)listener.LocalEndPoint!);
            var accepted = listener.Accept();
            listener.Dispose();

            client.NoDelay = true;
            accepted.NoDelay = true;
            return (client, accepted);
        }
    }
}
