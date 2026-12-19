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
        private const int WireBytes = Payload + 2;      // 2-byte little-endian length prefix
        private const int BurstFrames = 50_000;
        private const int StackDepthCeiling = 4;

        // ------------------------------------------------------------------
        // The mode doing its job: one arm, the whole burst, nothing growing.
        // ------------------------------------------------------------------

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

            // Note what the handler does NOT do: it never calls ReceiveAsync. Every read after the
            // first one was armed by the transport's own pump, so a mode that quietly stopped
            // pumping delivers one packet and then goes silent — which is what this asserts on.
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
                    writer.Send(frame, SocketFlags.None);   // blocking: keeps the reader's queue full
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

            // The stack: the pump runs on the frame that has been delivering since the first
            // packet, so a saturated peer costs nothing per packet. This is the same hazard that
            // aborted the process at roughly 8,000 packets before the re-arm was carried by the
            // loop; a pump written as a call to itself would fail here rather than in production.
            Assert.True(maxDepth <= StackDepthCeiling,
                $"delivery nested {maxDepth} frames deep; one arm must deliver a burst on one frame "
                + "(measured 1 here, the same as the re-arm loop in InlineCompletionSoakTests)");

            // The burst ends in exactly one report — the FIN. Anything else in here (a spurious
            // PoolExhausted, a ReceiveAlreadyPending from the pump fighting itself) would be a
            // second owner of the same slot, and the packet ordering above would already have
            // noticed. Waited for, for the reason spelled out in InlineCompletionSoakTests: the
            // FIN is one event behind the last delivery.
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
            // The two ways to keep reading, on at once: a handler written before this mode existed
            // still re-arms from the callback, and the re-arm is honoured first, so the pump stands
            // down for that packet instead of declining against a slot the handler just took. If
            // that handshake were wrong this either reports ReceiveAlreadyPending or stalls.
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

        // ------------------------------------------------------------------
        // Backpressure: a subscriber that falls behind stops the pump, once, visibly.
        // ------------------------------------------------------------------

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

            // A subscriber that never releases: it fills the pool with its own payloads, which is
            // the only way backpressure shows up here, and the pump must stop rather than spin,
            // drop, or wait.
            reader.OnPacketReceived += (_, segment) =>
            {
                lock (gate) held.Add(segment);
                Interlocked.Increment(ref delivered);
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            // Enough frames to outrun four slots and still have some queued for the resume.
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

            // Steady state in this mode: every delivered payload the subscriber keeps, plus one
            // slot in flight for the read the pump just armed. A pool of 4 therefore carries the
            // fourth delivery and no fifth — the header slot is handed to the payload slot inside
            // one packet, so the pool is exactly full at the fourth delivery, and the pump's next
            // begin is what cannot be honoured.
            Assert.True(WaitUntil(() => CountReports(gate, reports, TransportError.PoolExhausted) >= 1, 15_000),
                $"the pump ran dry without saying so (delivered={Volatile.Read(ref delivered)}, "
                + $"free={FreeSlots(reader, "_receiveBuffer")})");
            int stalledAt = Volatile.Read(ref delivered);
            Assert.Equal(4, stalledAt);

            // Once — not per attempt. A pump that retried and re-reported would turn a full pool
            // into an event storm on a connection that is merely slow.
            Thread.Sleep(200);
            Assert.Equal(1, CountReports(gate, reports, TransportError.PoolExhausted));
            Assert.Equal(stalledAt, Volatile.Read(ref delivered));
            Assert.True(reader.IsContinuousReceive,
                "backpressure is not the end of the mode: the application is expected to resume it");

            // Resume: free one slot and arm one read by hand. The mode stayed on record, so that
            // one read is enough to put the pump back in charge of everything after it.
            Segment toFree;
            lock (gate) toFree = held[0];
            toFree.Release();
            Assert.Equal(TransportError.None, reader.ReceiveAsync());

            // One freed slot buys exactly one more delivery before the pump is dry again, which is
            // the arithmetic that says it resumed rather than merely completing the read this call
            // armed: the sixth packet arrives because the pump is pumping, not because anyone asked.
            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= stalledAt + 1, 15_000),
                $"arming one read did not restart the pump (delivered={Volatile.Read(ref delivered)})");

            // And it dries again the same way, once: two stalls, two reports, no more.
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

        // ------------------------------------------------------------------
        // Teardown: closing from inside the handler still ends everything.
        // ------------------------------------------------------------------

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

                // A handler that ends its own connection is ordinary — "go away" is a packet — and
                // the pump has to be closeable in the middle of it. The wait is bounded so a
                // deadlock fails with a message instead of hanging the run: CloseSocket holds for
                // a claim, and the mode's claim is taken after this callback returns, so the one
                // thing this must never do is wait for a pump that cannot run until this returns.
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

            // The whole point of the parked-claim machinery, in bookkeeping form: nothing is left
            // leased out of the receive pool once the connection is closed, pump and all.
            Assert.True(WaitUntil(() => FreeSlots(reader, "_receiveBuffer") == baseline, 5_000),
                $"slots outstanding after close: free={FreeSlots(reader, "_receiveBuffer")} baseline={baseline}");

            // And after the close the mode is inert rather than dangerous: no read, no lease, and
            // the answer is the one the answer channel promises.
            Assert.Equal(TransportError.ObjectDisposed, reader.ReceiveAsync());
            Assert.Equal(baseline, FreeSlots(reader, "_receiveBuffer"));
            writer.Dispose();
        }

        // ------------------------------------------------------------------
        // Withdrawing the mode, and the answer channel.
        // ------------------------------------------------------------------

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

            // The withdrawal takes effect after the packet in hand: the pump reads the flag when
            // the callback has returned, so the delivery that stopped it is still delivered in
            // full, and nothing after it is read at all.
            Assert.True(WaitUntil(() => Volatile.Read(ref delivered) >= 1, 15_000), "no delivery");
            Thread.Sleep(300);
            Assert.True(Volatile.Read(ref firstStopSaid) == 1,
                "StopContinuousReceive reported nothing although the mode was on");
            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.False(reader.IsContinuousReceive);
            Assert.False(reader.StopContinuousReceive(), "the mode was already off, and that must be said");

            // Off means off: an explicit arm now delivers exactly one more packet and stops again,
            // because the pump is no longer in charge.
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
            // The answer channel applies to this mode the way it applies to every other start: a
            // caller told "no" fired no event, armed no read, and — because this mode is state —
            // is not left holding a mode it never asked for either.
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 4 });

            // Half one — declined, and the mode was off when this call arrived: it goes back off.
            // Leaving it on would be the worst of both: no read armed by this call, and a mode on
            // record that the caller believes it asked for, so the caller waits for packets the
            // transport will never queue for it.
            Assert.Equal(TransportError.None, reader.ReceiveAsync());
            Assert.False(reader.IsContinuousReceive);
            Assert.Equal(TransportError.ReceiveAlreadyPending, reader.ReceiveContinuousAsync());
            Assert.False(reader.IsContinuousReceive,
                "a declined start turned the mode on anyway: a hand-armed reader would then find the "
                + "pump withdrawn and no mode to restart");

            // Half two — declined, and the mode was already on: it stays on, because the pump has a
            // read in flight to pump and this call was only ever an extra arm.
            var (writerOn, onSocket) = Pair();
            using var onReader = new TransportLib(onSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 4 });
            Assert.Equal(TransportError.None, onReader.ReceiveContinuousAsync());
            Assert.True(onReader.IsContinuousReceive);
            Assert.Equal(TransportError.ReceiveAlreadyPending, onReader.ReceiveContinuousAsync());
            Assert.True(onReader.IsContinuousReceive,
                "a refused extra arm withdrew a mode that had a read in flight behind it");

            // Declined because the transport is gone: no mode is left set on a dead transport, so a
            // caller that inspects the transport it was refused on sees the truth.
            var (writer2, deadSocket) = Pair();
            var dead = new TransportLib(deadSocket, new TransportOptions { SegmentSize = 128, SegmentCount = 4 });
            dead.Dispose();
            Assert.Equal(TransportError.ObjectDisposed, dead.ReceiveContinuousAsync());
            Assert.False(dead.IsContinuousReceive);

            writer.Dispose();
            writer2.Dispose();
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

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
