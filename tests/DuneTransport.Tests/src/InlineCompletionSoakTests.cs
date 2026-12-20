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
        private const int WireBytes = Payload + 2;
        private const int BurstFrames = 200_000;
        private const int StackDepthCeiling = 4;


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
                    writer.Send(frame, SocketFlags.None);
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

            Assert.True(maxDepth <= StackDepthCeiling,
                $"delivery nested {maxDepth} frames deep; a saturated peer must not grow the stack");

            Assert.True(WaitUntil(() => { lock (reportGate) return reports.Count > 0; }, 15_000),
                "the FIN never arrived as a report after the whole burst was delivered");
            lock (reportGate)
            {
                Assert.Single(reports);
                Assert.Equal(TransportError.SocketDisconnected, reports[0]);
            }
        }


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
                        sender.SendAsync(segment, Payload);
                    }
                }
                finally
                {
                    depth = level - 1;
                }
            };

            Assert.True(sender.TryReserveSendPacket(out var first));
            Interlocked.Increment(ref sent);
            Assert.Equal(TransportError.None, sender.SendAsync(first, Payload));

            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (Interlocked.Read(ref sent) < BurstFrames && DateTime.UtcNow < deadline)
                Thread.Sleep(5);

            Assert.True(Interlocked.Read(ref sent) == BurstFrames,
                $"the pump stopped at {Interlocked.Read(ref sent)} of {BurstFrames} sends");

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


        [Fact]
        public void ARearmFromTheCallback_StillAnswersItsOwnCallWhenThePoolIsDrained()
        {
            var (writer, readerSocket) = Pair();
            using var reader = new TransportLib(readerSocket,
                new TransportOptions { SegmentSize = 64, SegmentCount = 4 });

            var held = new List<Segment>();
            int rearmAnswer = (int)TransportError.None;
            var events = new List<TransportError>();
            var gate = new object();

            reader.OnPacketReceived += (_, segment) =>
            {
                lock (held) held.Add(segment);
                var answer = reader.ReceiveAsync();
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

            Assert.Equal(TransportError.PoolExhausted, (TransportError)Volatile.Read(ref rearmAnswer));

            lock (gate)
                Assert.DoesNotContain(TransportError.PoolExhausted, events);

            Assert.True(held.Count >= 2, $"only {held.Count} payloads arrived; the pool never drained");

            lock (held) foreach (var segment in held) segment.Release();
            writer.Shutdown(SocketShutdown.Send);
        }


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
                reader.ReceiveAsync();

                reader.CloseSocket();
                Volatile.Write(ref closedAt, 1);
            };
            reader.OnPacketReceiveFailed += (_, error) => { lock (gate) reports.Add(error); };

            Assert.Equal(TransportError.None, reader.ReceiveAsync());

            var frame = new byte[WireBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), Payload);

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
                if (Interlocked.Increment(ref completions) > 1) return;

                if (sender.TryReserveSendPacket(out var next))
                {
                    sender.SendAsync(next, Payload);
                }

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

                stranded[0].Release();
                stranded.Clear();
            }

            drain.Join(TimeSpan.FromSeconds(10));
            sender.Dispose();
            peerSocket.Dispose();
        }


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
