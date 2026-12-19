using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// Back-to-back inline completions must not walk the stack down.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transport processes a completion that arrives synchronously on the frame that
    /// issued the operation — that is the latency decision, and it is deliberate. It has a
    /// consequence that only shows up when a peer keeps data queued: the ordinary way to keep
    /// receiving is to call <see cref="TransportLib.ReceiveAsync"/> from the delivery callback,
    /// and the ordinary way to keep sending is to issue the next packet from
    /// <see cref="TransportLib.OnPacketSent"/>. Both of those calls re-enter the completion that
    /// is already running, so each delivered packet cost a stack frame. Measured on loopback
    /// with a peer writing as fast as it could: depth grew one frame per packet, and the
    /// process aborted with a stack overflow between 8,000 and 10,000 back-to-back deliveries
    /// (the send side reached 4,000 before the run was stopped).
    /// </para>
    /// <para>
    /// What the transport does now: a re-arm from the callback still <em>begins</em> the read
    /// synchronously — claims the slot, reserves the buffer, and returns any refusal to the
    /// thread that asked — and only the socket call is carried by the loop that is already
    /// delivering. The depth being flat is therefore not the whole contract, and the third
    /// test here pins the other half: a refusal met while re-arming must still come back from
    /// the call, not arrive later as an event. A fix that quietly moved declines to the
    /// failure channel would keep the stack flat and break the answer contract, and this file
    /// would go green without noticing.
    /// </para>
    /// <para>
    /// The depth ceilings are deliberately generous (4 frames against a measured 1) and the
    /// frame counts deliberately far past the old failure point: the point of these tests is
    /// that a burst no longer grows anything, not that a particular frame count is sacred.
    /// </para>
    /// </remarks>
    public class InlineCompletionSoakTests
    {
        private const int Payload = 32;
        private const int WireBytes = Payload + 2;      // 2-byte little-endian length prefix
        private const int BurstFrames = 200_000;
        private const int StackDepthCeiling = 4;

        // ------------------------------------------------------------------
        // Receiving: a peer with a full queue, re-arming from the callback.
        // ------------------------------------------------------------------

        [Fact]
        public void ReArmingFromTheDeliveryCallback_DeliversABurstOnOneFrame()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            int depth = 0, maxDepth = 0, delivered = 0, outOfOrder = 0, shortPayloads = 0;
            long nextExpected = 0;
            var reports = new List<TransportError>();
            var reportGate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                int level = ++depth;
                if (level > maxDepth) maxDepth = level;
                try
                {
                    var payload = segment.Memory;
                    if (payload.Length != Payload) { Interlocked.Increment(ref shortPayloads); }
                    else
                    {
                        long seq = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
                        if (seq != Interlocked.Read(ref nextExpected)) Interlocked.Increment(ref outOfOrder);
                        Interlocked.Exchange(ref nextExpected, seq + 1);
                    }
                    Interlocked.Increment(ref delivered);

                    // Release first, then re-arm: the transport owns nothing of this slot
                    // once the handler says so, and the next read needs a slot back.
                    segment.Release();
                    reader.ReceiveAsync();
                }
                finally
                {
                    depth = level - 1;
                }
            };
            reader.OnPacketReceiveFailed += (_, error) =>
            {
                lock (reportGate) reports.Add(error);
            };

            Assert.Equal(TransportError.None, reader.ReceiveAsync());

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

            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (Volatile.Read(ref delivered) < BurstFrames && DateTime.UtcNow < deadline)
                Thread.Sleep(5);
            feeder.Join(TimeSpan.FromSeconds(10));

            Assert.Equal(0, Volatile.Read(ref shortPayloads));
            Assert.Equal(0, Volatile.Read(ref outOfOrder));
            Assert.True(Volatile.Read(ref delivered) == BurstFrames,
                $"the burst stopped at {Volatile.Read(ref delivered)} of {BurstFrames} frames");

            // The regression: this used to be unbounded (one frame per packet, abort between
            // 8,000 and 10,000). Measured with the fix: 1.
            Assert.True(maxDepth <= StackDepthCeiling,
                $"delivery nested {maxDepth} frames deep; a saturated peer must not grow the stack");

            // The close has to still look like one close: the deferred re-arm must not add
            // a second report of the same FIN. The FIN report is one event BEHIND the last
            // delivery — the writer's Shutdown has to reach the peer and be read before the
            // transport calls the connection dead — so this waits for the report instead of
            // sampling it: asserting on the list the moment the 200,000th packet was handed
            // over raced its own tail and came out empty about once in ten runs.
            Assert.True(WaitUntil(() => { lock (reportGate) return reports.Count > 0; }, 15_000),
                "the FIN never arrived as a report after the whole burst was delivered");
            lock (reportGate)
            {
                Assert.Single(reports);
                Assert.Equal(TransportError.SocketDisconnected, reports[0]);
            }
        }

        // ------------------------------------------------------------------
        // Sending: a pump driven by the send completion.
        // ------------------------------------------------------------------

        [Fact]
        public void IssuingTheNextSendFromTheSendCompletion_KeepsTheStackFlat()
        {
            var (senderSocket, peerSocket) = Pair();
            using var sender = new TransportLib(senderSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            long receivedBytes = 0;
            var drain = new Thread(() =>
            {
                var buffer = new byte[64 * 1024];
                int n;
                while ((n = peerSocket.Receive(buffer, SocketFlags.None)) > 0)
                    Interlocked.Add(ref receivedBytes, n);
            });
            drain.IsBackground = true;
            drain.Start();

            int depth = 0, maxDepth = 0;
            long sent = 0;

            sender.OnPacketSent += _ =>
            {
                int level = ++depth;
                if (level > maxDepth) maxDepth = level;
                try
                {
                    if (Interlocked.Read(ref sent) >= BurstFrames) return;
                    if (sender.TryReserveSendPacket(out var segment))
                    {
                        Interlocked.Increment(ref sent);
                        // One send in flight, issued from the previous one's completion — the
                        // documented way to keep a connection busy, and the shape that nested
                        // a frame per send.
                        sender.SendAsync(segment, Payload);
                    }
                }
                finally
                {
                    depth = level - 1;
                }
            };

            // The first send is counted, so the pump tops up to exactly BurstFrames in
            // total: the handler stops arming once the count reaches it. Getting this
            // arithmetic wrong does not fail fast, it waits the whole budget for a send
            // that was never asked for.
            Assert.True(sender.TryReserveSendPacket(out var first));
            Interlocked.Increment(ref sent);
            Assert.Equal(TransportError.None, sender.SendAsync(first, Payload));

            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (Interlocked.Read(ref sent) < BurstFrames && DateTime.UtcNow < deadline)
                Thread.Sleep(5);

            Assert.True(Interlocked.Read(ref sent) == BurstFrames,
                $"the pump stopped at {Interlocked.Read(ref sent)} of {BurstFrames} sends");

            // The pump is done when the last frame was ISSUED; the drain still has to read
            // it off the kernel. Asserting a byte total without waiting for that raced the
            // last few frames out of the socket and read as a lost frame.
            long needed = BurstFrames * (long)WireBytes;
            Assert.True(WaitUntil(() => Interlocked.Read(ref receivedBytes) >= needed, 30_000),
                $"the drain stopped at {Interlocked.Read(ref receivedBytes)} of {needed} bytes");

            long bytes = Interlocked.Read(ref receivedBytes);
            Assert.True(bytes >= BurstFrames * (long)WireBytes,
                $"the peer saw {bytes} bytes, short of {BurstFrames * (long)WireBytes}: a frame was lost");

            Assert.True(maxDepth <= StackDepthCeiling,
                $"the send pump nested {maxDepth} frames deep; it must stay on one frame");

            senderSocket.Shutdown(SocketShutdown.Send);
            drain.Join(TimeSpan.FromSeconds(10));
        }

        // ------------------------------------------------------------------
        // The other half of the contract: a refusal still answers its own call.
        // ------------------------------------------------------------------

        [Fact]
        public void ARearmFromTheCallback_StillAnswersItsOwnCallWhenThePoolIsDrained()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 64, SegmentCount = 4 });

            var held = new List<Segment>();
            int rearmAnswer = (int)TransportError.None;   // Volatile needs an int-sized field
            var events = new List<TransportError>();
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                lock (held) held.Add(segment);                       // every slot this transport has
                var answer = reader.ReceiveAsync();                  // ... and now ask for the next
                if (answer != TransportError.None) Volatile.Write(ref rearmAnswer, (int)answer);
            };
            reader.OnPacketReceiveFailed += (_, error) =>
            {
                lock (gate) events.Add(error);
            };

            Assert.Equal(TransportError.None, reader.ReceiveAsync());

            var frame = new byte[2 + 1];
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), 1);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while ((TransportError)Volatile.Read(ref rearmAnswer) == TransportError.None && DateTime.UtcNow < deadline)
            {
                frame[2] = 0xAA;
                writer.Send(frame, SocketFlags.None);
                Thread.Sleep(2);
            }

            // The refusal comes back from the call that asked, exactly as it did before the
            // transport started carrying re-arms across deliveries.
            Assert.Equal(TransportError.PoolExhausted, (TransportError)Volatile.Read(ref rearmAnswer));

            // And it does not ALSO arrive as an event: a caller that was answered
            // synchronously must not be told about the same refusal a second time.
            lock (gate)
                Assert.DoesNotContain(TransportError.PoolExhausted, events);

            Assert.True(held.Count >= 2, $"only {held.Count} payloads arrived; the pool never drained");

            lock (held) foreach (var segment in held) segment.Release();
            writer.Shutdown(SocketShutdown.Send);
        }

        // ------------------------------------------------------------------
        // Closing from inside the callback, with a re-arm still parked there.
        // ------------------------------------------------------------------

        [Fact]
        public void ClosingTheSocketFromTheDeliveryCallback_DoesNotWaitForItsOwnRearm()
        {
            var (writer, readerSocket) = Pair();
            var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            int delivered = 0, closedAt = 0;
            var reports = new List<TransportError>();
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                Volatile.Write(ref delivered, 1);
                segment.Release();
                reader.ReceiveAsync();          // parks its claim in this callback

                // And now the handler closes the connection it is reporting on — what an
                // application does with a packet that says "go away", which is the whole
                // reason DunePresentation calls a disconnect from a receive handler. The
                // re-arm above still holds the receive slot and its read has not been
                // issued: this is the one moment in the library where a claimed slot is
                // held by application code, so a close that held for a claimed slot would
                // be holding for this line, on this thread, forever.
                reader.CloseSocket();
                Volatile.Write(ref closedAt, 1);
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            Assert.Equal(TransportError.None, reader.ReceiveAsync());

            var frame = new byte[WireBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);

            // The body runs on its own background thread so that a close which does spin
            // fails this test with a name instead of hanging the whole suite.
            var scenario = new Thread(() =>
            {
                writer.Send(frame, SocketFlags.None);
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref closedAt) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
            });
            scenario.IsBackground = true;
            scenario.Start();
            scenario.Join(TimeSpan.FromSeconds(30));

            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.Equal(1, Volatile.Read(ref closedAt));

            // The parked re-arm is dropped instead of issued, and the application is told
            // once: the read it asked for met the socket that was closed under it.
            Assert.True(WaitUntil(() => { lock (gate) return reports.Count > 0; }, 15_000),
                "the parked re-arm met the closed socket and reported nothing");
            lock (gate)
            {
                Assert.Single(reports);
                Assert.Equal(TransportError.ObjectDisposed, reports[0]);
            }

            reader.Dispose();
            writer.Dispose();
        }

        [Fact]
        public void ClosingTheSocketFromTheSendCompletion_DoesNotWaitForItsOwnNextSend()
        {
            var (senderSocket, peerSocket) = Pair();
            var sender = new TransportLib(senderSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            var drain = new Thread(() =>
            {
                var buffer = new byte[4096];
                while (peerSocket.Receive(buffer, SocketFlags.None) > 0) { }
            });
            drain.IsBackground = true;
            drain.Start();

            int completions = 0, closedAt = 0;
            var failures = new List<TransportError>();
            var stranded = new List<Segment>();
            var gate = new object();

            sender.OnPacketSent += _ =>
            {
                // Only the first completion pumps: the point is the frame that is claimed
                // and then never issued, not the throughput.
                if (Interlocked.Increment(ref completions) > 1) return;

                if (sender.TryReserveSendPacket(out var next))
                {
                    sender.SendAsync(next, Payload);   // parks its claim in this callback
                }

                // The same moment as the receive test: the next frame's claim is held by
                // this callback, and this callback closes the socket.
                sender.CloseSocket();
                Volatile.Write(ref closedAt, 1);
            };
            sender.OnPacketSendFailed += (_, segment, error) =>
            {
                lock (gate)
                {
                    failures.Add(error);
                    stranded.Add(segment);
                }
            };

            Assert.True(sender.TryReserveSendPacket(out var first));
            int firstAnswer = (int)TransportError.None;

            // The first send goes out from the scenario's own background thread, so the
            // completion that usually arrives inline runs its handler — and the close
            // inside it — there too. Were a close ever to hold for the claim its own
            // callback made, that thread is the one that hangs, and it is a background
            // thread: the test fails with a name instead of hanging the suite without one.
            var scenario = new Thread(() =>
            {
                Volatile.Write(ref firstAnswer, (int)sender.SendAsync(first, Payload));
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref closedAt) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
            });
            scenario.IsBackground = true;
            scenario.Start();
            scenario.Join(TimeSpan.FromSeconds(30));

            Assert.Equal((int)TransportError.None, Volatile.Read(ref firstAnswer));
            Assert.Equal(1, Volatile.Read(ref completions));
            Assert.Equal(1, Volatile.Read(ref closedAt));

            // The frame the completion had already asked for cannot go anywhere: the
            // connection was closed under it. It comes back as a failure with its segment,
            // which is how every send that was already answered gets told it failed — the
            // alternative is a segment that leaves the pool and is never seen again.
            Assert.True(WaitUntil(() => { lock (gate) return failures.Count > 0; }, 15_000),
                "the parked send was dropped without a report");
            lock (gate)
            {
                Assert.Single(failures);
                Assert.Equal(TransportError.ObjectDisposed, failures[0]);
                Assert.Single(stranded);
                stranded[0].Release();
                stranded.Clear();
            }

            // No Shutdown here: closing the sender's socket is what this test does, and
            // that is precisely what ends the drain (the peer reads the FIN). Asking the
            // closed socket to shut down afterwards is the test tripping over its own
            // teardown, not a fact about the transport.
            drain.Join(TimeSpan.FromSeconds(10));
            sender.Dispose();
            peerSocket.Dispose();
        }

        [Fact]
        public void DisposingTheTransportFromTheDeliveryCallback_DropsItsOwnRearm()
        {
            var (writer, readerSocket) = Pair();
            var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            int delivered = 0, done = 0;
            var reports = new List<TransportError>();
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                Volatile.Write(ref delivered, 1);
                segment.Release();
                reader.ReceiveAsync();

                // Tearing the transport down from the callback that re-armed inside it:
                // Dispose must not hold for the parked claim, and the read that claim
                // stands for has to be dropped rather than issued on the way out.
                reader.Dispose();
                Volatile.Write(ref done, 1);
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            Assert.Equal(TransportError.None, reader.ReceiveAsync());

            var frame = new byte[WireBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);

            var scenario = new Thread(() =>
            {
                writer.Send(frame, SocketFlags.None);
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref done) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
            });
            scenario.IsBackground = true;
            scenario.Start();
            scenario.Join(TimeSpan.FromSeconds(30));

            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.Equal(1, Volatile.Read(ref done));
            Assert.True(WaitUntil(() => { lock (gate) return reports.Count > 0; }, 15_000),
                "the re-arm dropped by Dispose was never reported");
            lock (gate)
            {
                Assert.Single(reports);
                Assert.Equal(TransportError.ObjectDisposed, reports[0]);
            }

            writer.Dispose();
        }

        [Fact]
        public void MarkingTheConnectionDeadFromTheSendCompletion_SettlesTheParkedFrame()
        {
            var (senderSocket, peerSocket) = Pair();
            var sender = new TransportLib(senderSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            var drain = new Thread(() =>
            {
                var buffer = new byte[4096];
                while (peerSocket.Receive(buffer, SocketFlags.None) > 0) { }
            });
            drain.IsBackground = true;
            drain.Start();

            int completions = 0, done = 0;
            var failures = new List<TransportError>();
            var stranded = new List<Segment>();
            var gate = new object();

            sender.OnPacketSent += _ =>
            {
                if (Interlocked.Increment(ref completions) > 1) return;
                if (sender.TryReserveSendPacket(out var next)) sender.SendAsync(next, Payload);

                // A disconnect in progress marks the transport dead and leaves the live
                // socket to its owner. The frame parked in this callback is refused by that
                // mark, and it is refused with its segment: an accepted send that never
                // goes out still owes its caller the buffer back.
                sender.MarkDisconnected();
                Volatile.Write(ref done, 1);
            };
            sender.OnPacketSendFailed += (_, segment, error) =>
            {
                lock (gate)
                {
                    failures.Add(error);
                    stranded.Add(segment);
                }
            };

            Assert.True(sender.TryReserveSendPacket(out var first));

            var scenario = new Thread(() =>
            {
                sender.SendAsync(first, Payload);
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref done) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
            });
            scenario.IsBackground = true;
            scenario.Start();
            scenario.Join(TimeSpan.FromSeconds(30));

            Assert.Equal(1, Volatile.Read(ref done));
            Assert.True(WaitUntil(() => { lock (gate) return failures.Count > 0; }, 15_000),
                "the refused frame was dropped without a report");
            lock (gate)
            {
                Assert.Single(failures);
                Assert.Equal(TransportError.SocketDisconnected, failures[0]);
                Assert.Single(stranded);
                stranded[0].Release();
                stranded.Clear();
            }

            senderSocket.Shutdown(SocketShutdown.Send);
            drain.Join(TimeSpan.FromSeconds(10));
            sender.Dispose();
            peerSocket.Dispose();
        }

        [Fact]
        public void DisposingTheTransportFromTheSendCompletion_DropsTheParkedFrame()
        {
            var (senderSocket, peerSocket) = Pair();
            var sender = new TransportLib(senderSocket,
                new TransportOptions { SegmentSize = 128, SegmentCount = 16 });

            var drain = new Thread(() =>
            {
                var buffer = new byte[4096];
                while (peerSocket.Receive(buffer, SocketFlags.None) > 0) { }
            });
            drain.IsBackground = true;
            drain.Start();

            int completions = 0, done = 0;
            var failures = new List<TransportError>();
            var stranded = new List<Segment>();
            var gate = new object();

            sender.OnPacketSent += _ =>
            {
                if (Interlocked.Increment(ref completions) > 1) return;
                if (sender.TryReserveSendPacket(out var next)) sender.SendAsync(next, Payload);
                sender.Dispose();
                Volatile.Write(ref done, 1);
            };
            sender.OnPacketSendFailed += (_, segment, error) =>
            {
                lock (gate)
                {
                    failures.Add(error);
                    stranded.Add(segment);
                }
            };

            Assert.True(sender.TryReserveSendPacket(out var first));

            var scenario = new Thread(() =>
            {
                sender.SendAsync(first, Payload);
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref done) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
            });
            scenario.IsBackground = true;
            scenario.Start();
            scenario.Join(TimeSpan.FromSeconds(30));

            Assert.Equal(1, Volatile.Read(ref done));
            Assert.True(WaitUntil(() => { lock (gate) return failures.Count > 0; }, 15_000),
                "the frame dropped by Dispose was never reported");
            lock (gate)
            {
                Assert.Single(failures);
                Assert.Equal(TransportError.ObjectDisposed, failures[0]);
                Assert.Single(stranded);

                // Dispose already swept this slot, so this release is the second one —
                // release is idempotent by design, which is what lets a completion and a
                // teardown both hand the same segment back without coordinating.
                stranded[0].Release();
                stranded.Clear();
            }

            drain.Join(TimeSpan.FromSeconds(10));
            sender.Dispose();
            peerSocket.Dispose();
        }

        // ------------------------------------------------------------------

        /// <summary>
        /// Waits for a condition another thread is expected to make true, and decides
        /// nothing about it. Every assert in this file that reads a count kept by another
        /// thread waits for that count first: an async tail that is only sampled makes a
        /// test fail on a quick machine and pass on a slow one, which is the wrong way
        /// round for a soak.
        /// </summary>
        private static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline) return false;
                Thread.Sleep(5);
            }
            return true;
        }

        // ------------------------------------------------------------------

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
