using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DuneTransport.Tests
{
    /// <summary>
    /// Model-based fuzzing of the two-phase frame reader.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The framing reader is the one place this library parses bytes a stranger chose. Its
    /// header is a 2-byte little-endian payload length, and that length decides how much of a
    /// pooled slot the next read writes into — so a wrong comparison here is not merely a crash,
    /// it is a write past a frame or a slot that never comes home. The hand-written
    /// malformed-frame tests cover the cases somebody thought of; this covers the ones they did
    /// not.
    /// </para>
    /// <para>
    /// A fuzz that only asserts "it did not crash" is weak, so every stream is also run through
    /// <see cref="Model"/>, an independent reference parser written straight from the format and
    /// sharing no code with the transport. The two must agree on what came out of the stream:
    /// how many frames, and for each one its exact payload bytes. A disagreement means one of
    /// the two is wrong, which is the whole point of comparing them.
    /// </para>
    /// <para>
    /// Every case ends with the peer half-closing, so the reader always reaches a terminal
    /// state: a frame cut in half by the end of the stream becomes a settled
    /// <c>SocketDisconnected</c> rather than a slot leased forever, and the buffer audit below
    /// therefore reads a settled pool instead of a read in progress.
    /// </para>
    /// </remarks>
    public class FrameFuzzTests
    {
        private const int SegmentSize = 64;
        private const int Slots = 8;

        // ------------------------------------------------------------------
        // The reference model: the format, written down independently.
        // ------------------------------------------------------------------

        /// <summary>What a stream must produce: these frames, in order, ending this way —
        /// and whether it stopped with bytes left over, which means mid-frame.</summary>
        private sealed record ModelOutcome(List<byte[]> Frames, string Terminal, bool Truncated);

        /// <summary>
        /// Reads a byte stream the way the format says to read it: a 2-byte little-endian
        /// length, then that many payload bytes, repeatedly. A length of zero, or one above the
        /// segment size, is a protocol violation and stops the reader. Running out of bytes
        /// mid-frame leaves the reader waiting, which the peer's close turns into the end.
        /// </summary>
        private static ModelOutcome Model(byte[] stream, int segmentSize)
        {
            var frames = new List<byte[]>();
            int at = 0;

            while (true)
            {
                if (stream.Length - at < 2) return new ModelOutcome(frames, "fin", stream.Length > at);

                int length = stream[at] | (stream[at + 1] << 8);
                if (length == 0 || length > segmentSize) return new ModelOutcome(frames, "protocol", false);

                at += 2;
                if (stream.Length - at < length) return new ModelOutcome(frames, "fin", stream.Length > at);

                frames.Add(stream.Skip(at).Take(length).ToArray());
                at += length;
            }
        }

        // ------------------------------------------------------------------
        // Directed cases: the boundaries, whatever the random draws do. The
        // expectations here are hand-written, so they check the model too.
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(new byte[] { 0x00, 0x00 }, 0, "protocol")]        // zero-length payload
        [InlineData(new byte[] { 0xFF, 0xFF }, 0, "protocol")]        // 65535: far above a segment
        [InlineData(new byte[] { 0x41, 0x00 }, 0, "protocol")]        // 65: one above the segment size
        [InlineData(new byte[] { 0x40, 0x00 }, 0, "fin")]             // exactly a segment declared, never sent
        [InlineData(new byte[] { 0x01 }, 0, "fin")]                   // half a header
        [InlineData(new byte[] { }, 0, "fin")]                        // nothing at all
        [InlineData(new byte[] { 0x04, 0x00, 0x01, 0x02 }, 0, "fin")] // declares 4, carries 2
        [InlineData(new byte[] { 0x02, 0x00, 0xAA, 0xBB, 0x00 }, 1, "fin")]            // one frame, then half a header
        [InlineData(new byte[] { 0x02, 0x00, 0xAA, 0xBB, 0x00, 0x00 }, 1, "protocol")] // one frame, then a violation
        public async Task MalformedStream_EndsWhereTheFormatSays(byte[] stream, int expectedFrames, string expectedTerminal)
        {
            var outcome = await RunOne(stream);

            Assert.Equal(expectedFrames, outcome.Delivered.Count);
            Assert.Equal(expectedTerminal, outcome.Terminal);
            Assert.Empty(outcome.Faults);
        }

        [Fact]
        public async Task ExactSegmentPayload_IsDeliveredWhole()
        {
            // The legal maximum is a whole segment of payload; one byte more is the violation
            // case above. This is the boundary from the safe side, with distinct bytes so a
            // wrong offset inside the slot cannot pass.
            var frame = new byte[2 + SegmentSize];
            frame[0] = (byte)SegmentSize;
            for (int i = 0; i < SegmentSize; i++) frame[2 + i] = (byte)(i + 1);

            var outcome = await RunOne(frame);

            Assert.Equal("fin", outcome.Terminal);
            Assert.Single(outcome.Delivered);
            Assert.Equal(frame.Skip(2).ToArray(), outcome.Delivered[0]);
        }

        // ------------------------------------------------------------------
        // The fuzz: random streams, judged against the model.
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(8)]
        public async Task FuzzStreams_MatchTheReferenceParser(int seedIndex)
        {
            int seed = ReadSeed("DUNE_FUZZ_SEED", 20261217) * 31 + seedIndex;
            var random = new Random(seed);
            var failures = new List<string>();
            int cases = 0;
            int protocolEndings = 0;
            int multiFrameCases = 0;
            int truncatedCases = 0;
            int emptyDeliveries = 0;

            for (int iteration = 0; iteration < 20; iteration++)
            {
                byte[] stream = NextStream(random, iteration);
                var model = Model(stream, SegmentSize);
                var outcome = await RunOne(stream);
                cases++;

                if (model.Terminal == "protocol") protocolEndings++;
                if (model.Frames.Count > 1) multiFrameCases++;
                if (model.Truncated) truncatedCases++;
                if (model.Frames.Count == 0) emptyDeliveries++;

                string context = $"seed {seed} iteration {iteration}: {Describe(stream)}";

                if (outcome.Delivered.Count != model.Frames.Count)
                {
                    failures.Add($"{context}: the transport delivered {outcome.Delivered.Count} frame(s), "
                        + $"the format says {model.Frames.Count} (transport: {DescribeDelivered(outcome)})");
                }
                else
                {
                    for (int i = 0; i < model.Frames.Count; i++)
                    {
                        if (!outcome.Delivered[i].SequenceEqual(model.Frames[i]))
                            failures.Add($"{context}: frame {i} arrived [{Convert.ToHexString(outcome.Delivered[i])}] "
                                + $"but the stream declares [{Convert.ToHexString(model.Frames[i])}] — the reader "
                                + "delivered a different window than the header pointed at");
                    }
                }

                if (outcome.Terminal != model.Terminal)
                    failures.Add($"{context}: the stream ended '{outcome.Terminal}', the format says "
                        + $"'{model.Terminal}' (reports: {string.Join(",", outcome.Codes)})");

                failures.AddRange(outcome.Faults.Select(fault => $"{context}: {fault}"));
            }

            // The fuzz must actually have produced the shapes it claims to have covered.
            Assert.True(protocolEndings > 0,
                $"seed {seed}: {cases} streams and none was a protocol violation — that path went unfuzzled");
            Assert.True(multiFrameCases > 0,
                $"seed {seed}: no stream carried more than one frame, so back-to-back framing went unfuzzled");
            Assert.True(truncatedCases > 0,
                $"seed {seed}: no stream was ever cut off mid-frame, so the partial-read path went unfuzzled");
            Assert.True(emptyDeliveries > 0,
                $"seed {seed}: every stream delivered at least one frame, so the never-delivered-any frame "
                + "path went unfuzzled");
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(6)));
        }

        // ------------------------------------------------------------------
        // Running one stream through the real reader
        // ------------------------------------------------------------------

        private sealed class Outcome
        {
            /// <summary>Each delivered payload, copied out of the slot before it went back.</summary>
            public List<byte[]> Delivered { get; } = new();

            public List<string> Codes { get; } = new();
            public List<string> Faults { get; } = new();
            public string? Terminal { get; set; }
            public int Rearms;
        }

        private static async Task<Outcome> RunOne(byte[] stream)
        {
            var result = new Outcome();

            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(
                pair.Client, new TransportOptions { SegmentSize = SegmentSize, SegmentCount = Slots });

            void OnReceived(ITransport sender, DuneTransport.BufferManager.Segment segment)
            {
                try
                {
                    var payload = segment.Memory;

                    // Copy before releasing: the slot belongs to the pool the moment it goes
                    // back, and reading it afterwards would be reading somebody else's frame.
                    var copy = payload.ToArray();

                    lock (result)
                    {
                        result.Delivered.Add(copy);
                        if (copy.Length == 0) result.Faults.Add("a zero-length payload was delivered");
                        else if (copy.Length > SegmentSize)
                            result.Faults.Add($"a payload longer than a segment arrived ({copy.Length} > {SegmentSize})");
                    }

                    segment.Release();
                    sender.ReceiveAsync(); // the pump, re-arming from inside the completion
                    Interlocked.Increment(ref result.Rearms);
                }
                catch (Exception ex)
                {
                    lock (result) { result.Faults.Add("delivery handler threw: " + ex); }
                }
            }

            void OnFailed(ITransport sender, TransportError error)
            {
                lock (result)
                {
                    result.Codes.Add(error.ToString());
                    result.Terminal = error switch
                    {
                        TransportError.ProtocolError => "protocol",
                        TransportError.SocketDisconnected => "fin",
                        TransportError.SocketError => "reset",
                        _ => error.ToString().ToLowerInvariant(),
                    };
                }
                // Terminal by contract: the reader stopped, and restarting it is the application's
                // decision, not the library's.
            }

            transport.OnPacketReceived += OnReceived;
            transport.OnPacketReceiveFailed += OnFailed;

            Assert.Equal(TransportError.None, transport.ReceiveAsync());

            if (stream.Length > 0) pair.ServerConn.Send(stream);
            pair.ServerConn.Shutdown(SocketShutdown.Send); // the end of the stream

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (result) { if (result.Terminal != null) break; }
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"stream {Describe(stream)} never reached a terminal report");
                await Task.Delay(5);
            }

            // Let a stray second report show up before asserting there was not one.
            await Task.Delay(20);

            lock (result)
            {
                Assert.True(result.Codes.Count == 1,
                    $"stream {Describe(stream)} reported {result.Codes.Count} end(s): {string.Join(",", result.Codes)} "
                    + "— one reader gets exactly one terminal report");
                Assert.Equal(result.Delivered.Count, result.Rearms);
            }

            transport.OnPacketReceived -= OnReceived;
            transport.OnPacketReceiveFailed -= OnFailed;

            // Nothing may still hold a buffer or a claim once the stream has ended.
            Assert.False(transport.ReceiveArmed,
                $"stream {Describe(stream)} left a receive armed after its terminal report");
            Assert.False(transport.SendArmed, $"stream {Describe(stream)} left a send armed");
            foreach (string poolName in new[] { "_sendBuffer", "_receiveBuffer" })
            {
                int[] free = FreeSlotIndexes(transport, poolName);
                Assert.True(free.Distinct().Count() == free.Length && free.Length == Slots,
                    $"stream {Describe(stream)}: {poolName} holds {free.Length} entries "
                    + $"({free.Distinct().Count()} distinct) after a settled stream — "
                    + (free.Distinct().Count() != free.Length
                        ? "a slot was returned while still leased"
                        : string.Join(",", Enumerable.Range(1, Slots).Except(free)) + " never came back"));
            }

            transport.Dispose();
            return result;
        }

        // ------------------------------------------------------------------
        // Stream generation: legal framing, boundary lengths, truncated
        // frames, and unframed noise.
        // ------------------------------------------------------------------

        /// <summary>
        /// One stream: a guaranteed shape first, then whatever the generator wants. The shape
        /// leads because a stream that terminates early makes everything behind it invisible to
        /// the reader, and the coverage premises below are only worth asserting if the shape
        /// they name actually reaches the reader. The tail stays random, so the corpus is still
        /// a fuzz and not a list of five cases.
        /// </summary>
        private static byte[] NextStream(Random random, int iteration)
        {
            var bytes = new List<byte>();

            // A shape that ends the parse (a violation) has to lead, so what follows cannot
            // hide it. A shape that is about the END of the stream (a truncation) has to
            // trail, because anything appended after it would simply complete the frame and
            // quietly undo the case.
            int shape = iteration % 5;
            bool shapeTrailsEnd = shape is 2 or 3;

            void ApplyShape()
            {
                switch (shape)
                {
                    case 0: // at least two whole frames, so back-to-back framing is always read
                        AppendFrame(bytes, random.Next(1, SegmentSize + 1), random);
                        AppendFrame(bytes, random.Next(1, SegmentSize + 1), random);
                        break;
                    case 1: // a frame, then a length that is not allowed
                        AppendFrame(bytes, random.Next(1, SegmentSize + 1), random);
                        AppendHeader(bytes, 0);
                        break;
                    case 2: // a payload that stops short of its own header
                        int declared = random.Next(2, SegmentSize + 1);
                        AppendHeader(bytes, declared);
                        for (int i = 0; i < random.Next(1, declared); i++) bytes.Add((byte)random.Next(0, 256));
                        break;
                    case 3: // half a header, and the stream ends there
                        bytes.Add((byte)random.Next(0, 256));
                        break;
                }
            }

            if (!shapeTrailsEnd) ApplyShape();

            int pieces = random.Next(0, 7);
            for (int piece = 0; piece < pieces; piece++)
            {
                // Weighted towards ordinary framing: the violations, truncations and noise
                // have to arrive inside a stream that mostly works, because that is where a
                // reader goes wrong, and a stream that dies on its first byte exercises
                // almost nothing.
                switch (random.Next(0, 10))
                {
                    case < 5: // a legal frame, any payload size
                        AppendFrame(bytes, random.Next(1, SegmentSize + 1), random);
                        break;
                    case 5: // the two classic violations
                        AppendHeader(bytes, random.Next(0, 2) == 0 ? 0 : SegmentSize + 1);
                        break;
                    case 6: // above the segment size by a variable margin
                        AppendHeader(bytes, SegmentSize + 1 + random.Next(0, 300));
                        break;
                    case 7: // a header cut in half
                        bytes.Add((byte)random.Next(0, 256));
                        break;
                    case 8: // a frame whose payload never arrives in full
                        int declared = random.Next(1, SegmentSize + 1);
                        AppendHeader(bytes, declared);
                        for (int i = 0; i < random.Next(0, declared); i++) bytes.Add((byte)random.Next(0, 256));
                        break;
                    default: // unframed noise
                        for (int i = 0; i < random.Next(1, 5); i++) bytes.Add((byte)random.Next(0, 256));
                        break;
                }
            }

            if (shapeTrailsEnd) ApplyShape();

            return bytes.ToArray();
        }

        private static void AppendHeader(List<byte> bytes, int declaredLength)
        {
            bytes.Add((byte)(declaredLength & 0xFF));
            bytes.Add((byte)(declaredLength >> 8));
        }

        private static void AppendFrame(List<byte> bytes, int length, Random random)
        {
            AppendHeader(bytes, length);

            // Distinct-ish bytes, so a frame delivered from the wrong window inside the slot
            // cannot accidentally compare equal to the one that was sent.
            for (int i = 0; i < length; i++) bytes.Add((byte)random.Next(0, 256));
        }

        private static string DescribeDelivered(Outcome outcome)
            => string.Join(" | ", outcome.Delivered.Select(frame => frame.Length + "B"));

        private static string Describe(byte[] stream)
            => stream.Length switch
            {
                0 => "<empty>",
                <= 12 => "[" + string.Join(" ", stream.Select(b => b.ToString("X2"))) + "]",
                _ => $"[{stream.Length} bytes: {Convert.ToHexString(stream.Take(4).ToArray())}...]",
            };

        private static int ReadSeed(string variable, int fallback)
        {
            var raw = Environment.GetEnvironmentVariable(variable);
            return int.TryParse(raw, out int parsed) && parsed != 0 ? Math.Abs(parsed) : fallback;
        }

        /// <summary>
        /// The slot indices a pool holds as free. A full count is not enough: a slot released
        /// while another owner still holds it lands on the list twice, and the count still reads
        /// correct while two frames share one buffer.
        /// </summary>
        private static int[] FreeSlotIndexes(ITransport transport, string poolName)
        {
            var pool = typeof(global::DuneTransport.Transport.Transport)
                .GetProperty(poolName, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(transport)!;
            var queue = pool.GetType()
                .GetField("freeSegments", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pool)!;
            return ((IEnumerable<int>)queue).ToArray();
        }
    }
}
