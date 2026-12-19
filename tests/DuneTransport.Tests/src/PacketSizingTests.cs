using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using DuneTransport.BufferManager;
using TransportLib = global::DuneTransport.Transport.Transport;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DuneTransport.Tests
{
    /// <summary>
    /// What a transport accepts as a packet, and what it refuses to put on the wire.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The length prefix is 2 bytes, so there are payloads this connection has no length for. That
    /// used to be handled by casting: <c>(ushort)packetSize</c> wrote whatever fit, and the peer was
    /// handed a short frame full of a long packet's bytes. Neither side reported anything — 66,000
    /// bytes asked for, 464 delivered. A payload that cannot be framed is a decline now, and the
    /// ceiling that decides it is published, so a caller never has to guess it.
    /// </para>
    /// <para>
    /// The same reasoning covers configuration: a slot big enough to hold an unframeable payload is
    /// an option that cannot describe a working connection, so it is refused where it is set rather
    /// than on every send that runs into it.
    /// </para>
    /// </remarks>
    public class PacketSizingTests : IDisposable
    {
        private readonly SocketPairFixture _pair = new();

        // ------------------------------------------------------------------
        // The ceiling
        // ------------------------------------------------------------------

        [Fact]
        public void MaxPacketSize_IsTheSmallerOfTheSlotAndThePrefix()
        {
            using var small = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = 64, SegmentCount = 4 });
            // 64-byte slot, 2 of them for the length prefix.
            Assert.Equal(62, small.MaxPacketSize);

            // The largest slot the framing can still describe: here the prefix binds, not the slot.
            using var huge = new TransportLib(_pair.ServerConn,
                new TransportOptions { SegmentSize = TransportLib.MaxFrameablePayload + 2, SegmentCount = 2 });
            Assert.Equal(TransportLib.MaxFrameablePayload, huge.MaxPacketSize);
        }

        [Fact]
        public void ALastFrameThatFits_GoesOutWhole()
        {
            using var sender = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = 64, SegmentCount = 4 });
            using var receiver = new TransportLib(_pair.ServerConn,
                new TransportOptions { SegmentSize = 64, SegmentCount = 4 });

            int delivered = 0;
            var arrived = new ManualResetEventSlim(false);
            receiver.OnPacketReceived += (_, segment) =>
            {
                delivered = segment.Memory.Length;
                segment.Release();
                arrived.Set();
            };
            Assert.Equal(TransportError.None, receiver.ReceiveAsync());

            Assert.True(sender.TryReserveSendPacket(out Segment segment));
            // Exactly the ceiling, not one below it: the bound is a limit, not a safety margin.
            Assert.Equal(TransportError.None, sender.SendAsync(segment, sender.MaxPacketSize));
            Assert.True(arrived.Wait(TimeSpan.FromSeconds(5)), "the boundary frame never arrived");
            Assert.Equal(sender.MaxPacketSize, delivered);
        }

        // ------------------------------------------------------------------
        // The refusal, and what it must leave untouched
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(63)]    // one byte over a 62-byte ceiling
        [InlineData(6200)]  // a payload the slot could never hold
        [InlineData(-1)]    // a length that is not a length
        public void OversizedPayload_IsDeclinedAndNothingIsClaimed(int packetSize)
        {
            using var sender = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = 64, SegmentCount = 4 });

            Assert.True(sender.TryReserveSendPacket(out Segment segment));
            int[] before = FreeSlotIndexes(sender, "_sendBuffer");

            Assert.Equal(TransportError.PacketTooLarge, sender.SendAsync(segment, packetSize));

            // A decline is a synchronous answer to a synchronous call: the segment never left, so
            // nobody else may release it, and no operation may be sitting in the slot.
            Assert.False(sender.SendArmed);
            Assert.Equal(before, FreeSlotIndexes(sender, "_sendBuffer"));

            // And the caller keeps working: the next legal send is not queued behind the one that
            // was never going to happen.
            Assert.Equal(TransportError.None, sender.SendAsync(segment, sender.MaxPacketSize));
            segment.Release();
        }

        [Fact]
        public void TooLarge_AndNotMySegment_AnswerDifferently()
        {
            using var sender = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = 1024, SegmentCount = 4 });

            // A slot from somewhere smaller: the length is fine for this connection, the buffer is
            // not one of this pool's.
            var foreign = new Segment(1, new byte[64], _ => { });
            Assert.Equal(TransportError.InvalidSegment, sender.SendAsync(foreign, 1000));

            // Same segment, a length this connection could never frame either: the size answer is
            // the useful one, and it comes first. An application told "bad segment" would go looking
            // for a bug in its buffer handling; what it did was ask for a packet that is too big.
            Assert.Equal(TransportError.PacketTooLarge, sender.SendAsync(foreign, 100_000));
        }

        [Fact]
        public void TheConfigurationThatTruncated_IsNoLongerConstructible()
        {
            // The historical corruption needed a slot big enough to hold a payload the 2-byte prefix
            // cannot name: 66,000 bytes through a 70,000-byte slot left the peer holding 464. That is
            // the half the option check closes — such a pool cannot be built at all now.
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new TransportLib(_pair.Client, new TransportOptions { SegmentSize = 70_000, SegmentCount = 4 }));

            // At the largest slot that is legal, the prefix is the binding limit, so a longer payload
            // is refused rather than encoded short — and a refusal keeps the bytes off the wire.
            using var sender = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = TransportLib.MaxFrameablePayload + 2, SegmentCount = 2 });
            using var receiver = new TransportLib(_pair.ServerConn,
                new TransportOptions { SegmentSize = TransportLib.MaxFrameablePayload + 2, SegmentCount = 2 });

            var deliveries = new List<int>();
            receiver.OnPacketReceived += (_, segment) =>
            {
                lock (deliveries) deliveries.Add(segment.Memory.Length);
                segment.Release();
            };
            receiver.ReceiveAsync();

            Assert.Equal(TransportLib.MaxFrameablePayload, sender.MaxPacketSize);
            Assert.True(sender.TryReserveSendPacket(out Segment segment));
            Assert.Equal(TransportError.PacketTooLarge,
                sender.SendAsync(segment, TransportLib.MaxFrameablePayload + 1));
            segment.Release();

            Thread.Sleep(200);
            lock (deliveries)
                Assert.True(deliveries.Count == 0,
                    "the peer was handed " + string.Join(", ", deliveries)
                    + " bytes after the send was declined: a refused packet must not reach the wire");
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(64)]
        [InlineData(256)]
        [InlineData(1024)]
        [InlineData(65_536)]
        [InlineData(65_537)]
        public void NoLegalSlot_CanFrameALengthTheWireCannotSay(int segmentSize)
        {
            // The invariant the corruption broke, stated once for every configuration a caller is
            // allowed to build: whatever the slot, the largest accepted payload has to fit the slot
            // alongside its prefix AND fit the prefix's own range. If both hold, no accepted send can
            // lose a bit on its way to the wire, and there is nothing left for a guard to catch.
            using var transport = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = segmentSize, SegmentCount = 2 });

            Assert.InRange(transport.MaxPacketSize, 1, TransportLib.MaxFrameablePayload);
            Assert.True(transport.MaxPacketSize + 2 <= segmentSize,
                $"a {segmentSize}-byte slot publishes a ceiling of {transport.MaxPacketSize}, which does not fit it");
        }

        // ------------------------------------------------------------------
        // Options that cannot describe a connection
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(0, 4)]
        [InlineData(-5, 4)]
        [InlineData(1, 4)]
        [InlineData(2, 4)]     // room for the prefix and nothing else
        [InlineData(65_538, 4)] // big enough to hold a payload the prefix cannot describe
        [InlineData(256, 0)]
        [InlineData(-1, 0)]
        [InlineData(256, 20_000_000)]  // sizes that pass alone and overflow when multiplied
        public void ImpossibleSizing_IsRefusedWhereItIsConfigured(int segmentSize, int segmentCount)
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
                new TransportLib(_pair.Client,
                    new TransportOptions { SegmentSize = segmentSize, SegmentCount = segmentCount }));
            Assert.Equal("options", error.ParamName);
            // The message has to say which of the four rules was broken; a bare "out of range" on a
            // configuration typo at startup is a bad trade for whoever reads the log.
            Assert.False(string.IsNullOrWhiteSpace(error.Message));
        }

        [Theory]
        [InlineData(3, 1)]
        [InlineData(65_537, 2)]
        public void TheEdgesThatDoWork_AreNotRefused(int segmentSize, int segmentCount)
        {
            using var transport = new TransportLib(_pair.Client,
                new TransportOptions { SegmentSize = segmentSize, SegmentCount = segmentCount });
            Assert.True(transport.MaxPacketSize >= 1);
        }

        // ------------------------------------------------------------------
        // Nagle
        // ------------------------------------------------------------------

        [Fact]
        public void ATransportTurnsNagleOffOnTheSocketItCarries()
        {
            using var transport = new TransportLib(_pair.Client);

            // A plain socket on this platform reports 0 here — Nagle holding small writes until the
            // previous one is acknowledged. A library that hands every packet straight to the socket
            // and promises low latency cannot leave that decision to the operating system.
            Assert.Equal(1, NagleState(_pair.Client));

            // The other direction is applied too, not left to whatever the caller had set: the
            // option belongs to the transport.
            using var delayed = new TransportLib(_pair.ServerConn,
                new TransportOptions { NoDelay = false });
            Assert.Equal(0, NagleState(_pair.ServerConn));
        }

        [Fact]
        public void NagleIsAnOption_NotAPlatformDefault()
        {
            Assert.True(new TransportOptions().NoDelay,
                "a transport that does not choose must choose latency: that is what this library is for");
        }

        private static int NagleState(Socket socket)
            => (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.NoDelay)!;

        // ------------------------------------------------------------------
        // Plumbing
        // ------------------------------------------------------------------

        private static int[] FreeSlotIndexes(TransportLib transport, string poolName)
        {
            var pool = typeof(global::DuneTransport.Transport.Transport)
                .GetProperty(poolName, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(transport)!;
            var queue = pool.GetType()
                .GetField("freeSegments", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pool)!;
            return ((IEnumerable<int>)queue).ToArray();
        }

        public void Dispose() => _pair.Dispose();
    }
}
