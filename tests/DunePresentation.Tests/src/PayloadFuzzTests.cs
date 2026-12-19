using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using DunePresentation.Packet;
using DunePresentation.Peer;
using DuneSession.SocketConnectors;
using DuneTransport.BufferManager;
using Xunit;

namespace DunePresentation.Tests
{
    /// <summary>
    /// Model-based fuzzing of the second remote-facing parser: the presentation header and the
    /// hand-off to a packet's field reader.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transport framer decides how many bytes a frame holds; this layer decides which
    /// packet those bytes belong to and where its fields start. Both run on a socket-completion
    /// thread, where a throw takes the process with it, and both consume a pooled segment whose
    /// release is easy to lose on an early return.
    /// </para>
    /// <para>
    /// As in <c>FrameFuzzTests</c>, "it did not crash" is not the bar. Each payload is also run
    /// through <see cref="Model"/>, two lines written from the format, and the two must agree on
    /// the exact <see cref="PacketError"/>. The pool is checked after every case, because a
    /// missed release here is invisible until the connection runs out of buffers.
    /// </para>
    /// </remarks>
    public class PayloadFuzzTests : IDisposable
    {
        private const ushort KnownId = 0x0100;
        private const ushort UnknownId = 0x7FFF;
        private const int FieldCount = 8;
        private const int Slots = 4;

        private readonly Socket _peerSocket;
        private readonly Connection _connection;
        private readonly global::DunePresentation.Peer.Peer _peer;

        public PayloadFuzzTests()
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint!);
            _peerSocket = listener.Accept();
            listener.Dispose();

            _connection = new Connection(_peerSocket);
            _peer = new global::DunePresentation.Peer.Peer(_connection, Registry(), null);
        }

        public void Dispose()
        {
            _peer.Dispose();
            _connection.Dispose();
            try { _peerSocket.Close(); } catch { }
        }

        private static PacketRegistry Registry()
        {
            var registry = new PacketRegistry();
            registry.RegisterHandler<FixedFieldsPacket>(FixedFieldsPacket.Id, null!, _ => _ => { });
            return registry;
        }

        /// <summary>A packet that accepts its fields only at exactly the right length, so a
        /// frame that is short or long by one byte must come back as an error rather than
        /// reading whatever sits next to it in the slot.</summary>
        private sealed class FixedFieldsPacket : DunePresentation.Packet.Interfaces.IPacket
        {
            public const ushort Id = KnownId;

            public Segment Segment { get; set; }
            public int PacketSize { get; set; }
            public ushort PacketId => Id;
            public byte[] Fields { get; private set; } = Array.Empty<byte>();

            public void WriteFieldsToBuffer(Span<byte> buffer, out int bytesWritten)
            {
                Fields.CopyTo(buffer);
                bytesWritten = Fields.Length;
            }

            public bool ReadFieldsFromBuffer(ReadOnlySpan<byte> buffer, int length)
            {
                if (length != FieldCount) return false;
                Fields = buffer.ToArray();
                return true;
            }
        }

        // ------------------------------------------------------------------
        // The model
        // ------------------------------------------------------------------

        /// <summary>What the format says a payload of these bytes is worth.</summary>
        private static PacketError Model(byte[] payload)
        {
            if (payload.Length < 2) return PacketError.ProtocolViolation;

            ushort id = (ushort)(payload[0] | (payload[1] << 8));
            if (id != KnownId) return PacketError.RegistryError;

            return payload.Length - 2 == FieldCount ? PacketError.None : PacketError.DeserializeError;
        }

        // ------------------------------------------------------------------
        // Directed cases, then the fuzz
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(new byte[] { }, PacketError.ProtocolViolation)]                    // names nothing
        [InlineData(new byte[] { 0x01 }, PacketError.ProtocolViolation)]               // half a header
        [InlineData(new byte[] { 0x00, 0x01 }, PacketError.DeserializeError)]          // header, no fields
        [InlineData(new byte[] { 0x01, 0x00 }, PacketError.RegistryError)]             // an unregistered id
        [InlineData(new byte[] { 0xFF, 0xFF }, PacketError.RegistryError)]             // another unregistered id
        public void Payload_EndsWithTheCodeTheFormatSays(byte[] payload, PacketError expected)
        {
            var (error, threw, leaked) = Run(payload);

            Assert.Null(threw);
            Assert.Equal(expected, error);
            Assert.False(leaked, $"{expected} left the segment unreleased");
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        public void FuzzPayloads_MatchTheReferenceParser(int seedIndex)
        {
            int seed = ReadSeed("DUNE_PAYLOAD_FUZZ_SEED", 20261217) * 31 + seedIndex;
            var random = new Random(seed);
            var failures = new List<string>();
            var seen = new HashSet<PacketError>();
            int correctFields = 0;

            for (int iteration = 0; iteration < 40; iteration++)
            {
                byte[] payload = NextPayload(random, iteration);
                var (error, threw, leaked) = Run(payload);
                var expected = Model(payload);

                seen.Add(error);
                string context = $"seed {seed} iteration {iteration}: {Describe(payload)}";

                if (threw != null) failures.Add($"{context}: threw {threw.GetType().Name}: {threw.Message} "
                    + "— this runs on a socket-completion thread, so a throw is the process");
                if (error != expected)
                    failures.Add($"{context}: the parser answered {error}, the format says {expected}");
                if (leaked) failures.Add($"{context}: the segment was never released ({error})");
                if (error == PacketError.None)
                {
                    var expectedBytes = payload.Skip(2).ToArray();
                    var delivered = LastFields;
                    if (!delivered.SequenceEqual(expectedBytes))
                        failures.Add($"{context}: the packet was handed [{Convert.ToHexString(delivered)}] "
                            + $"instead of [{Convert.ToHexString(expectedBytes)}] — wrong offset or length");
                    else correctFields++;
                }
            }

            // Coverage the fuzz has to have actually produced.
            Assert.True(seen.Contains(PacketError.None),
                $"seed {seed}: no well-formed payload ever arrived, so the success path went unfuzzled");
            Assert.True(seen.Contains(PacketError.RegistryError),
                $"seed {seed}: no unknown packet id arrived, so the registry miss went unfuzzled");
            Assert.True(seen.Contains(PacketError.DeserializeError),
                $"seed {seed}: no wrong-length known frame arrived, so the field-length check went unfuzzled");
            Assert.True(seen.Contains(PacketError.ProtocolViolation),
                $"seed {seed}: no sub-header payload arrived, so the short-frame guard went unfuzzled");
            Assert.True(correctFields > 0, $"seed {seed}: no accepted packet had its bytes checked");
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(6)));
        }

        // ------------------------------------------------------------------
        // Running one payload through the parser
        // ------------------------------------------------------------------

        private byte[] LastFields = Array.Empty<byte>();

        private (PacketError Error, Exception? Threw, bool Leaked) Run(byte[] payload)
        {
            var pool = new SegmentedBuffer(arrayLength: 256, segmentCount: Slots);
            Assert.True(pool.TryReserveSegment(out Segment leased));

            // The segment is the frame as the transport would hand it over: the leased slot,
            // sliced to the payload length the peer declared and no further. Built the same way
            // the reader builds it, so a parser that trusts the slot instead of the slice would
            // still be tested against the shorter window.
            int length = Math.Min(payload.Length, leased.Memory.Length);
            var segment = new Segment(leased.SegmentIndex, leased.Memory.Slice(0, length), pool.ReleaseMemory);
            payload.AsSpan(0, length).CopyTo(segment.Memory.Span);

            PacketError error = PacketError.None;
            Exception? threw = null;
            LastFields = Array.Empty<byte>();

            try
            {
                var result = _peer.DecryptAndDeserialize(segment);
                error = result.Error;
                if (result.Result is { } delivered && delivered.Packet is FixedFieldsPacket fixedFields)
                    LastFields = fixedFields.Fields;
            }
            catch (Exception ex)
            {
                threw = ex;
            }

            // Every outcome — accepted, refused, or thrown — must have handed the buffer back,
            // exactly once: a slot released twice looks identical to one released correctly at
            // this count, but the transport-level soaks are where that variant is pinned.
            bool leaked = pool.FreeCount != Slots;

            return (error, threw, leaked);
        }

        // ------------------------------------------------------------------
        // Payload generation
        // ------------------------------------------------------------------

        private static byte[] NextPayload(Random random, int iteration)
        {
            switch (iteration % 5)
            {
                case 0: // a well-formed frame
                    return Frame(random.Next(0, 4) == 0 ? UnknownId : KnownId, FieldCount, random);
                case 1: // known id, field block one byte short or one byte long
                    return Frame(KnownId, FieldCount + random.Next(-2, 3), random);
                case 2: // an id nobody registered, with a valid field block
                    return Frame((ushort)random.Next(0, 65535), FieldCount, random);
                case 3: // shorter than the header itself
                        // (also covers the empty payload, which the transport itself refuses)
                    return RandomBytes(random, random.Next(0, 2));
                default: // unstructured noise of a random length
                    return RandomBytes(random, random.Next(0, 40));
            }
        }

        private static byte[] Frame(ushort id, int fieldCount, Random random)
        {
            int length = Math.Max(0, fieldCount);
            var bytes = new byte[2 + length];
            bytes[0] = (byte)(id & 0xFF);
            bytes[1] = (byte)(id >> 8);
            for (int i = 0; i < length; i++) bytes[2 + i] = (byte)random.Next(0, 256);
            return bytes;
        }

        private static byte[] RandomBytes(Random random, int length)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        private static string Describe(byte[] payload)
            => payload.Length == 0 ? "<empty>" : $"[{Convert.ToHexString(payload)}]";

        private static int ReadSeed(string variable, int fallback)
        {
            var raw = Environment.GetEnvironmentVariable(variable);
            return int.TryParse(raw, out int parsed) && parsed != 0 ? Math.Abs(parsed) : fallback;
        }
    }
}
