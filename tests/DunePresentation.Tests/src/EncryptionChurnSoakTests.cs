using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using DunePresentation.Encryption.Interface;
using DunePresentation.Packet;
using DunePresentation.Packet.Interfaces;
using DunePresentation.Peer;
using DunePresentation.Peer.Interfaces;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DunePresentation.Tests
{
    /// <summary>
    /// Churn soak over the encryption path: many short-lived connections, each holding its own
    /// encryptor, each carrying traffic that is checked byte for byte on the far side.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Encryption is where a connection-scoped object can quietly turn into a shared one, and a
    /// shared or recycled encryptor is invisible on a single connection: it only misbehaves once
    /// two connections are alive at once, or once a connection is replaced by another. So every
    /// payload here carries the tag of the connection that sent it, and every cipher instance
    /// logs the tags it touched. That makes "did this instance serve two peers?" observable, and
    /// it turns a state or key mix-up into a payload that simply does not come out right — a
    /// foreign chained cipher recovers noise, not a frame.
    /// </para>
    /// <para>
    /// The cipher is deliberately order-dependent, each byte depending on the ciphertext byte
    /// before it, because the library hands it overlapping spans in two different shapes: on the
    /// way out, a prefix of the very buffer it writes into (source shorter than destination), and
    /// on the way in, the same span twice. A cipher that reads ahead of where it writes corrupts
    /// itself under exactly that arrangement.
    /// <see cref="Encryptor_SeesTheSpansTheContractPromises"/> pins both shapes, so a refactor
    /// that changed them would be a deliberate decision rather than a silent break for every
    /// encryptor an application has already written against them.
    /// </para>
    /// <para>
    /// Nothing else in this suite crosses a real socket at this layer — the presentation tests
    /// drive a mock connector — so what encryption does against an actual stream transport
    /// (framing, slot reuse, teardown mid-frame) was untested ground.
    /// </para>
    /// </remarks>
    public class EncryptionChurnSoakTests
    {
        private const int SegmentSize = 128;
        private const int Slots = 8;
        private const byte Key = 0x5B;
        private const int BodyLength = 20;
        /// <summary>Frames in the quiet round, where nothing is torn down until they have all landed.</summary>
        private const int QuietFrames = 5;

        // ------------------------------------------------------------------
        // Traffic
        // ------------------------------------------------------------------

        /// <summary>
        /// A payload tagged with the connection that sent it and numbered per send, so a frame
        /// that arrives on the wrong connection, twice, or with a byte out of place is visible.
        /// </summary>
        private sealed class Blob : IPacket
        {
            public const ushort Id = 0x0200;
            public const int WireLength = 5 + BodyLength;

            public Segment Segment { get; set; }
            public int PacketSize { get; set; }
            public ushort PacketId => Id;

            public byte Tag;
            public uint Sequence;

            /// <summary>The field bytes exactly as they leave the sender, so the far end has
            /// something independent of the round trip to compare against.</summary>
            public static byte[] ExpectedWire(byte tag, uint sequence)
            {
                var wire = new byte[WireLength];
                wire[0] = tag;
                BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(1, 4), sequence);
                for (int i = 0; i < BodyLength; i++) wire[5 + i] = unchecked((byte)(tag + sequence + i));
                return wire;
            }

            public void WriteFieldsToBuffer(Span<byte> buffer, out int bytesWritten)
            {
                ExpectedWire(Tag, Sequence).CopyTo(buffer);
                bytesWritten = WireLength;
            }

            public bool ReadFieldsFromBuffer(ReadOnlySpan<byte> buffer, int length)
            {
                if (length != WireLength) return false;
                Tag = buffer[0];
                Sequence = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(1, 4));
                Received = buffer.Slice(0, length).ToArray();
                return true;
            }

            /// <summary>The field bytes as they arrived, after the far end's decrypt.</summary>
            public byte[] Received { get; private set; } = Array.Empty<byte>();
        }

        // ------------------------------------------------------------------
        // The cipher: chained, instance-scoped, and a witness
        // ------------------------------------------------------------------

        /// <summary>
        /// A chained cipher: every byte depends on the ciphertext byte before it, so it is only
        /// correct when the overlapping spans are read and written in the right order. Each
        /// instance also logs the payload tags it touched, which is how the test proves one
        /// instance never served two connections.
        /// </summary>
        private sealed class ChainedCipher : IPacketEncryptor
        {
            public static int NextId;
            private static readonly ConcurrentDictionary<int, ConcurrentDictionary<byte, int>> SeenTags = new();

            public readonly int Instance;

            public ChainedCipher()
            {
                Instance = Interlocked.Increment(ref NextId);
                SeenTags.TryAdd(Instance, new ConcurrentDictionary<byte, int>());
            }

            /// <summary>instance -&gt; payload tags that instance encrypted or decrypted.</summary>
            public static IReadOnlyDictionary<int, ConcurrentDictionary<byte, int>> Witness => SeenTags;

            public bool Encrypt(ReadOnlySpan<byte> source, Span<byte> destination)
            {
                // Logged before the transform: the source is still plaintext here.
                Record(source);

                byte chain = 0xA7;
                for (int i = 0; i < source.Length; i++)
                {
                    byte value = (byte)(source[i] ^ Key ^ chain);
                    destination[i] = value;
                    chain = value;
                }

                return true;
            }

            public bool Decrypt(ReadOnlySpan<byte> source, Span<byte> destination)
            {
                byte chain = 0xA7;
                for (int i = 0; i < source.Length; i++)
                {
                    byte cipher = source[i];
                    destination[i] = (byte)(cipher ^ Key ^ chain);
                    chain = cipher;
                }

                // Reading the tag back out of the recovered plaintext is what proves this end
                // held the state the sender used: a foreign instance recovers noise here, and
                // the frame then gets attributed to a tag that was never sent on this socket.
                Record(destination);

                return true;
            }

            private void Record(ReadOnlySpan<byte> frame)
            {
                // A frame is the 2-byte presentation header followed by the fields, whose first
                // byte is the connection tag.
                if (frame.Length < 3) return;
                byte tag = frame[2];
                SeenTags.GetOrAdd(Instance, static _ => new ConcurrentDictionary<byte, int>())
                    .AddOrUpdate(tag, 1, static (_, count) => count + 1);
            }
        }

        // ------------------------------------------------------------------
        // The soak
        // ------------------------------------------------------------------

        [Fact]
        public void EncryptedTraffic_SurvivesConnectionChurn_AndNoEncryptorServesTwoPeers()
        {
            var world = new World();

            int port = FreePort();
            Assert.True(world.Server.TryStartListening("127.0.0.1", port, out SocketError listenError),
                $"the listener must start: {listenError}");
            world.Server.AcceptConnection();

            const int clients = 6;
            const int churnRounds = 4;

            // ---- churn: connections born and killed by mixed fates -----------------
            for (int round = 0; round < churnRounds; round++)
            {
                var started = new List<Sender>();
                for (int index = 0; index < clients; index++)
                {
                    byte tag = world.NextTag();
                    // A long pump on purpose. Loopback is fast enough that a handful of frames are
                    // encrypted, sent and completed before the first close is even issued — the
                    // first version of this test "churned" 24 connections that had all fallen
                    // silent minutes before their teardown, which the premise at the end of the
                    // test caught. A pump that outlasts the setup is what puts the close in front
                    // of a live send.
                    // Most connections are given a moment to exist, so that they have a backlog
                    // of encrypted frames still in flight when the close lands. Every fourth one
                    // is closed before its connect comes back, which is the other shape of the
                    // same question: what happens to a per-connection encryptor when the
                    // connection never gets as far as a peer.
                    started.Add(world.StartConnection(tag, port, frames: 2000, waitUp: index % 4 != 3));
                }

                // Kill each generation by a different fate: the client closing, the server
                // closing its half while the client is still live, and the two halves closing at
                // once. Which server peer answers for a server-side fate does not matter to the
                // properties under test; that it is still live does, so a fate always takes the
                // oldest server peer that has not been closed yet.
                // No wait here on purpose: the pump is still running, and a close that lands in
                // the middle of it is the race this soak exists to cover. The measured premise at
                // the end of the test is what proves that happened rather than hoping it did.
                foreach (var sender in started)
                {
                    switch (sender.Tag % 3)
                    {
                        case 0:
                            sender.CloseClient();
                            break;
                        case 1:
                            sender.CloseClient();
                            world.CloseOldestLiveServerPeer();
                            break;
                        default:
                            world.CloseOldestLiveServerPeer();
                            sender.CloseClient();
                            break;
                    }
                }
            }

            // ---- settle: one quiet round, where everything sent must arrive --------
            var quiet = new List<Sender>();
            for (int index = 0; index < 3; index++)
            {
                byte tag = world.NextTag();
                quiet.Add(world.StartConnection(tag, port, frames: QuietFrames, waitUp: true));
            }

            var undelivered = world.WaitFor(
                () => quiet.Where(s => s.DeliveredOnServer < QuietFrames).ToList(),
                TimeSpan.FromSeconds(10),
                list => list.Count == 0);
            Assert.True(undelivered is null,
                "the quiet round never finished delivering: "
                + string.Join(", ", (undelivered ?? new List<Sender>())
                    .Select(s => $"tag {s.Tag} sent {s.Issued}, arrived {s.DeliveredOnServer}")));

            foreach (var sender in quiet) sender.CloseClient();
            Thread.Sleep(100);
            world.BeginClose();
            world.Server.Dispose();

            // ---- assertions --------------------------------------------------------
            Assert.True(world.Delivered.Count > 0,
                "not one frame crossed the wire: the soak proved nothing about encryption");
            Assert.True(world.Faults.IsEmpty, "churn faults: " + string.Join(" | ", world.Faults.Take(8)));

            // Every frame that arrived must be byte-identical to the frame that left. That is
            // what a decrypt with the wrong key, the wrong offset, or another connection's chain
            // breaks — and it is the only assertion that can see a cipher that is merely
            // self-consistent but pointed at the wrong state.
            var corrupted = world.Delivered
                .Where(entry => !entry.Value.SequenceEqual(Blob.ExpectedWire(entry.Key.tag, entry.Key.sequence)))
                .Take(3)
                .Select(entry => $"({entry.Key.tag},{entry.Key.sequence}) arrived as {Convert.ToHexString(entry.Value)}")
                .ToArray();
            Assert.True(corrupted.Length == 0, "frames arrived altered: " + string.Join(" | ", corrupted));

            var sharedInstances = ChainedCipher.Witness
                .Where(entry => entry.Value.Count > 1)
                .Select(entry => $"instance {entry.Key} carried tags {string.Join("+", entry.Value.Keys)}")
                .ToArray();
            Assert.True(sharedInstances.Length == 0,
                "an encryptor instance served more than one connection — a per-connection object has become shared: "
                + string.Join(" | ", sharedInstances));

            // The churn has to have actually closed something, or this passes on a run where
            // every connection simply stayed open and nothing was stressed.
            int reported = world.ReceiveReports.Values.Count(count => count > 0);
            Assert.True(reported > 0,
                "no connection ever reported a failed receive: nothing was torn down, so this is not a churn run");
            Assert.True(world.ClosingsWithFramesInbound > 0,
                $"no close ever landed on a connection with frames still inbound "
                + $"({world.ClosingsWithFramesInbound} closings with traffic outstanding, "
                + $"{world.ClosesOverALiveSend} over an in-flight send, "
                + $"{world.SendsRefusedByAClose} sends refused by a closing connection, "
                + $"{world.LateHandoffs} peers handed over after their own close, "
                + $"{world.SendsIssued} issued / {world.SendsCompleted} completed): the encryption path ran, "
                + "but it never ran under churn, so this run proved less than it claims");
            var doubleReports = world.ReceiveReports
                .Where(entry => entry.Value > 1)
                .Select(entry => entry.Key)
                .ToArray();
            Assert.True(doubleReports.Length == 0,
                $"{doubleReports.Length} transport(s) reported the same close twice");

            // ---- buffers: every slot home, once, on every transport that was attached
            int transportCount;
            lock (world.Transports) transportCount = world.Transports.Count;
            var stragglers = world.WaitFor(
                () => world.Transports.Where(t => !PoolsHome(t)).ToArray(),
                TimeSpan.FromSeconds(5),
                array => array.Length == 0);
            Assert.True(stragglers is null,
                $"a segment pool did not come home after churn: {transportCount} transports, "
                + $"{stragglers?.Length ?? 0} still holding — "
                + string.Join(" | ", (stragglers ?? Array.Empty<ITransport>()).Select(PoolState)));
        }

        // ------------------------------------------------------------------
        // What the library hands the encryptor
        // ------------------------------------------------------------------

        [Fact]
        public void Encryptor_SeesTheSpansTheContractPromises()
        {
            var encrypts = new List<(int Source, int Destination)>();
            var decrypts = new List<(int Source, int Destination)>();
            var faults = new ConcurrentBag<string>();

            var server = new PeerServer(Registry(), () => new RecordingCipher(encrypts, decrypts),
                options: new TransportOptions { SegmentSize = SegmentSize, SegmentCount = Slots });
            int port = FreePort();
            Assert.True(server.TryStartListening("127.0.0.1", port, out SocketError listenError),
                $"the listener must start: {listenError}");
            server.AcceptConnection();
            server.OnPeerConnected += peer => Arm(peer, faults);

            var client = new PeerClient(Registry(), () => new RecordingCipher(encrypts, decrypts),
                options: new TransportOptions { SegmentSize = SegmentSize, SegmentCount = Slots });

            try
            {
                var up = new ManualResetEventSlim(false);
                IPeer? clientPeer = null;
                client.OnPeerConnected += peer => { clientPeer = peer; Arm(peer, faults); up.Set(); };
                client.OnConnectFailed += error => up.Set();
                Assert.True(client.TryConnect("127.0.0.1", port, out SocketError connectError),
                    $"the client could not connect: {connectError}");
                Assert.True(up.Wait(TimeSpan.FromSeconds(10)), "the client never came up");

                var payload = new Blob { Tag = 9, Sequence = 1 };
                var (segment, error) = clientPeer!.SerializeAndEncrypt(payload);
                Assert.Equal(PacketError.None, error);
                // A send that was accepted transferred the segment to the transport, which
                // releases it when the socket is done. Releasing it here would put the same slot
                // in the free list twice.
                Assert.Equal(TransportError.None, clientPeer.Send(segment!.Value, payload.PacketSize));

                Assert.True(WaitForAny(encrypts), "the encryptor was never called on the way out");
                Assert.True(WaitForAny(decrypts), "the encryptor was never called on the way in");
                Assert.True(faults.IsEmpty, string.Join(" | ", faults));

                // Outbound: the source is exactly the frame — header plus fields — and the
                // destination is the slot, which is LONGER. An encryptor that walked the
                // destination would encrypt bytes the sender never meant to send; the interface
                // asks it to walk the source, so the library is entitled to hand over a shorter
                // one. Pinning both lengths keeps a later refactor from quietly invalidating
                // every encryptor written against them.
                Assert.All(encrypts, span =>
                {
                    Assert.Equal(payload.PacketSize, span.Source);
                    Assert.True(span.Destination >= span.Source,
                        $"Encrypt was handed a destination ({span.Destination}) shorter than its source ({span.Source})");
                });

                // Inbound: the frame arrives sliced to its own length, so both spans are the same
                // size and in place is exact. Equal lengths are also what lets an encryptor
                // decrypt without a scratch buffer — the zero-copy promise, measured.
                Assert.All(decrypts, span =>
                    Assert.True(span.Source == span.Destination,
                        $"Decrypt was handed spans of different lengths ({span.Source} then {span.Destination})"));
            }
            finally
            {
                client.Dispose();
                server.Dispose();
            }
        }

        private static bool WaitForAny(List<(int, int)> log)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                lock (log) if (log.Count > 0) return true;
                Thread.Sleep(10);
            }
            return false;
        }

        /// <summary>A cipher that records the shape of every span it is handed.</summary>
        private sealed class RecordingCipher : IPacketEncryptor
        {
            private readonly List<(int, int)> _encrypts;
            private readonly List<(int, int)> _decrypts;

            public RecordingCipher(List<(int, int)> encrypts, List<(int, int)> decrypts)
            {
                _encrypts = encrypts;
                _decrypts = decrypts;
            }

            // Both transforms stop at the shorter span. A cipher written the obvious way —
            // walking the source, as the interface tells it to — would throw on a destination
            // that came back shorter, and a throw from here escapes the socket-completion
            // callback and takes the process with it. The clamp is what lets this test report a
            // broken shape as a failed assertion instead of as a dead host; the shape itself is
            // what the assertions below are for.
            public bool Encrypt(ReadOnlySpan<byte> source, Span<byte> destination)
            {
                lock (_encrypts) { _encrypts.Add((source.Length, destination.Length)); }
                Transform(source, destination);
                return true;
            }

            public bool Decrypt(ReadOnlySpan<byte> source, Span<byte> destination)
            {
                lock (_decrypts) { _decrypts.Add((source.Length, destination.Length)); }
                Transform(source, destination);
                return true;
            }

            private static void Transform(ReadOnlySpan<byte> source, Span<byte> destination)
            {
                int length = Math.Min(source.Length, destination.Length);
                for (int i = 0; i < length; i++) destination[i] = (byte)(source[i] ^ 0x31);
            }
        }

        // ------------------------------------------------------------------
        // The harness
        // ------------------------------------------------------------------

        /// <summary>
        /// One server and the connections made against it, holding the bookkeeping the
        /// assertions read: what arrived, what each transport reported, and which server-side
        /// peers are still live.
        /// </summary>
        private sealed class World
        {
            private readonly List<IPeer> _serverPeers = new();
            private readonly HashSet<IPeer> _closedServerPeers = new();
            private int _nextTag;
            private int _closing;

            /// <summary>Marks the run as tearing down, so an accept failure caused by the close
            /// itself is not read as a fault.</summary>
            public void BeginClose() => Volatile.Write(ref _closing, 1);

            public PeerServer Server { get; }
            public ConcurrentBag<string> Faults { get; } = new();
            public ConcurrentDictionary<(byte tag, uint sequence), byte[]> Delivered { get; } = new();
            public List<ITransport> Transports { get; } = new();
            public ConcurrentDictionary<ITransport, int> ReceiveReports { get; } = new();
            /// <summary>Closes that landed while a send of this connection was still in flight.</summary>
            public int ClosesOverALiveSend;
            /// <summary>Sends the library refused because the connection was already closing.</summary>
            public int SendsRefusedByAClose;
            /// <summary>Every send this run managed to issue, for the diagnostics below.</summary>
            public int SendsIssued;
            /// <summary>Sends that completed while their connection was still open.</summary>
            public int SendsCompleted;

            public World()
            {
                Server = new PeerServer(Registry(), NewCipher,
                    options: new TransportOptions { SegmentSize = SegmentSize, SegmentCount = Slots });
                Server.OnPeerConnected += peer =>
                {
                    // The accept is one-shot: the connector arms exactly one accept per call, so
                    // a server that wants the next connection has to ask for it. This is the
                    // first thing the handler does, because everything after it is bookkeeping
                    // that the next connection should not have to wait for. The connector clears
                    // its accept claim before the hand-off fires precisely so a re-arm from
                    // inside the handler is not gated.
                    Server.AcceptConnection();

                    var transport = peer.Connection.Transport;
                    lock (Transports) Transports.Add(transport);
                    ReceiveReports.TryAdd(transport, 0);
                    lock (_serverPeers) _serverPeers.Add(peer);
                    ArmServerPeer(peer);
                };
                Server.OnAcceptFailed += error =>
                {
                    // A failure while the listener is meant to be up is a finding; one that
                    // lands while the run is tearing the listener down is how a close ends.
                    if (Volatile.Read(ref _closing) == 0) Faults.Add($"accept failed with {error}");
                };
            }

            private static IPacketEncryptor NewCipher() => new ChainedCipher();

            public byte NextTag() => unchecked((byte)Interlocked.Increment(ref _nextTag));

            /// <summary>
            /// Connects one client and starts its send pump.
            /// </summary>
            /// <param name="tag">Identifies this connection's peer id, so a report can be traced to
            /// the socket that produced it.</param>
            /// <param name="port">The listener port to connect to.</param>
            /// <param name="frames">How many frames this connection sends once it is up.</param>
            /// <param name="waitUp">
            /// When true the call does not return until the connection is established and its
            /// first frame is away. Loopback completes a send inline on the calling thread, so a
            /// pump that is waited for has usually finished its whole queue before the caller gets
            /// back — which is what a quiet, measurable round wants, and what makes a teardown
            /// there meaningless as churn. The churn rounds pass false: the close then lands while
            /// the connect and its pump are still running, and sometimes before the peer exists.
            /// </param>
            public Sender StartConnection(byte tag, int port, int frames, bool waitUp)
            {
                var client = new PeerClient(Registry(), NewCipher,
                    options: new TransportOptions { SegmentSize = SegmentSize, SegmentCount = Slots });
                var sender = new Sender(this, client, tag, frames);

                client.OnPeerConnected += peer =>
                {
                    var transport = peer.Connection.Transport;
                    lock (Transports) Transports.Add(transport);
                    ReceiveReports.TryAdd(transport, 0);

                    // A peer can arrive after the run already gave up on its connection: the
                    // connect won the race against the close. The hand-off is still owned here,
                    // and the only honest answer is to close it — taking it would leave a live
                    // connection behind an application that has stopped looking at it.
                    if (sender.IsStopping)
                    {
                        Interlocked.Increment(ref LateHandoffs);
                        sender.Fail();
                        peer.Dispose();
                        return;
                    }

                    // Signalled before the pump starts, not after it ends: the peer existing and
                    // the peer having sent everything are two different facts, and a test that
                    // waits for the second one has already missed the window it wanted to close
                    // into. Loopback completes a send inline, so the whole queue of a connection
                    // can be gone before the caller of a "wait until connected" helper wakes up.
                    sender.Fail();

                    sender.Attach(peer);
                    sender.SendNext();
                };
                client.OnConnectFailed += error =>
                {
                    // A connect that dies because its own side went away first is one of the
                    // fates under test, not a finding.
                    if (sender.IsStopping) { sender.Fail(); return; }
                    Faults.Add($"tag {tag}: connect failed with {error}");
                    sender.Fail();
                };

                Assert.True(client.TryConnect("127.0.0.1", port, out SocketError connectError),
                    $"tag {tag} could not connect: {connectError}");
                if (waitUp) Assert.True(sender.Up.Wait(TimeSpan.FromSeconds(10)), $"tag {tag} never came up");
                return sender;
            }

            /// <summary>Peers handed over after their connection had already been closed.</summary>
            public int LateHandoffs;
            /// <summary>
            /// Connections closed with encrypted frames still on their way in. On loopback a send
            /// completes inline on the sending thread, so "a close landing on a live send" is not
            /// a thing this platform will hand you; a close landing on frames that are still
            /// crossing is, and that is the race the decrypt path actually has to survive.
            /// </summary>
            public int ClosingsWithFramesInbound;

            /// <summary>
            /// Closes the oldest server-side peer that this run has not closed yet, so a fate
            /// meant for the server side always lands on a connection that is still live.
            /// </summary>
            public void CloseOldestLiveServerPeer()
            {
                IPeer? victim;
                lock (_serverPeers)
                {
                    victim = _serverPeers.FirstOrDefault(peer => !_closedServerPeers.Contains(peer));
                    if (victim == null) return;
                    _closedServerPeers.Add(victim);
                }
                victim.DisconnectAsync();
                victim.Dispose();
            }

            /// <summary>
            /// Polls <paramref name="stillBad"/> until it reads clean, and hands back the last
            /// dirty reading so a failure can name what was stuck rather than only that something
            /// was. A teardown that never settles is a named failure, not a test timeout.
            /// </summary>
            public T? WaitFor<T>(Func<T> stillBad, TimeSpan budget, Func<T, bool> isClean) where T : class
            {
                var deadline = DateTime.UtcNow.Add(budget);
                T reading = stillBad();
                while (!isClean(reading) && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(20);
                    reading = stillBad();
                }
                return isClean(reading) ? null : reading;
            }

            public void NoteReceiveReport(ITransport transport)
                => ReceiveReports.AddOrUpdate(transport, 1, static (_, count) => count + 1);

            /// <summary>The server half of a connection: decrypt, verify, re-arm.</summary>
            private void ArmServerPeer(IPeer peer)
            {
                var transport = peer.Connection.Transport;
                transport.OnPacketReceived += (_, segment) =>
                {
                    try
                    {
                        var result = peer.DecryptAndDeserialize(segment);
                        if (result.Error != PacketError.None)
                        {
                            // A frame that will not decrypt is the finding this file exists for:
                            // the two ends no longer hold the same state.
                            Faults.Add($"an inbound frame was refused with {result.Error}");
                        }
                        else if (result.Result is { } frame && frame.Packet is Blob blob)
                        {
                            if (!Delivered.TryAdd((blob.Tag, blob.Sequence), blob.Received))
                                Faults.Add($"frame ({blob.Tag},{blob.Sequence}) arrived twice");
                            else
                                Sender.CountDelivered(blob.Tag);
                        }
                    }
                    catch (Exception ex)
                    {
                        Faults.Add("the receive path threw: " + ex);
                    }
                    finally
                    {
                        transport.ReceiveAsync();
                    }
                };
                transport.OnPacketReceiveFailed += (sender, _) =>
                {
                    NoteReceiveReport(sender);
                    transport.ReceiveAsync();
                };
                transport.ReceiveAsync();
            }
        }

        /// <summary>
        /// One client connection and its send pump. The transport takes one send at a time, so a
        /// connection that wants to send several frames has to issue the next one from the
        /// previous one's completion — which is also what puts a socket-completion thread inside
        /// the encryptor, where the churn matters.
        /// </summary>
        private sealed class Sender
        {
            private static readonly ConcurrentDictionary<byte, int> DeliveredByTag = new();

            private readonly World _world;
            private readonly PeerClient _client;
            private readonly int _frames;
            private uint _next;
            private int _issued;
            private int _stopping;

            public byte Tag { get; }
            public ManualResetEventSlim Up { get; } = new(false);
            public int Issued => Volatile.Read(ref _issued);
            public int DeliveredOnServer => DeliveredByTag.TryGetValue(Tag, out int count) ? count : 0;
            public IPeer? Peer { get; private set; }

            public Sender(World world, PeerClient client, byte tag, int frames)
            {
                _world = world;
                _client = client;
                Tag = tag;
                _frames = frames;
            }

            public static void CountDelivered(byte tag)
                => DeliveredByTag.AddOrUpdate(tag, 1, static (_, count) => count + 1);

            public void Attach(IPeer peer)
            {
                Peer = peer;
                var transport = peer.Connection.Transport;
                transport.OnPacketSent += _ =>
                {
                    Interlocked.Increment(ref _world.SendsCompleted);
                    // The transport already released the segment, so the slot is free for the
                    // next frame. This runs on a completion thread.
                    SendNext();
                };
                transport.OnPacketSendFailed += (_, segment, error) =>
                {
                    // Ownership came back with the failure, and releasing it here is what keeps a
                    // closed connection's pool honest instead of quietly leaking a slot.
                    segment.Release();
                    if (error == TransportError.SocketDisconnected || error == TransportError.ObjectDisposed)
                        Interlocked.Increment(ref _world.SendsRefusedByAClose);
                    else
                        _world.Faults.Add($"tag {Tag}: send failed with {error}");
                };
                transport.OnPacketReceiveFailed += (sender, _) =>
                {
                    _world.NoteReceiveReport(sender);
                    transport.ReceiveAsync();
                };
                transport.ReceiveAsync();
            }

            public void SendNext()
            {
                var peer = Peer;
                if (peer == null || Volatile.Read(ref _stopping) == 1 || Volatile.Read(ref _next) >= _frames) return;

                uint sequence = Interlocked.Increment(ref _next) - 1;
                var payload = new Blob { Tag = Tag, Sequence = sequence };
                var (segment, error) = peer.SerializeAndEncrypt(payload);
                if (error != PacketError.None)
                {
                    // A completion racing the close can reach here with the connection already
                    // gone, and then the refusal is how the connection ended, not a fault. While
                    // the connection is live a refusal is something else entirely — see the
                    // comment on the pool audit — so it is still reported.
                    if (Volatile.Read(ref _stopping) != 1 && peer.IsConnected)
                        _world.Faults.Add($"tag {Tag}: serialize refused with {error} while still connected");
                    return;
                }

                var decline = peer.Send(segment!.Value, payload.PacketSize);
                if (decline != TransportError.None)
                {
                    // Declined: the segment is still ours to release, and so is the decision.
                    segment.Value.Release();
                    if (decline == TransportError.SocketDisconnected || decline == TransportError.ObjectDisposed)
                        Interlocked.Increment(ref _world.SendsRefusedByAClose);
                    else
                        _world.Faults.Add($"tag {Tag}: send declined with {decline}");
                    return;
                }

                Interlocked.Increment(ref _issued);
                Interlocked.Increment(ref _world.SendsIssued);
                Up.Set();
            }

            /// <summary>Releases a caller waiting to know the peer exists.</summary>
            public void Fail() => Up.Set();

            /// <summary>True once the run has decided this connection is finished.</summary>
            public bool IsStopping => Volatile.Read(ref _stopping) == 1;

            public void CloseClient()
            {
                // Stop the pump first: a send completion landing after the close would otherwise
                // start another frame on a connection that is already gone.
                Volatile.Write(ref _stopping, 1);
                // Recorded before the close, because this is the premise the run needs: a close
                // that finds nothing in flight is a clean shutdown, and a churn run made only of
                // those would test the encryption path with no churn in it at all.
                if (Peer?.Connection.Transport.SendArmed == true)
                    Interlocked.Increment(ref _world.ClosesOverALiveSend);
                if (Issued > DeliveredOnServer)
                    Interlocked.Increment(ref _world.ClosingsWithFramesInbound);
                Peer?.DisconnectAsync();
                Peer?.Dispose();
                _client.Dispose();
            }
        }

        /// <summary>Arms a receive loop that only needs the frame to decrypt cleanly.</summary>
        private static void Arm(IPeer peer, ConcurrentBag<string> faults)
        {
            var transport = peer.Connection.Transport;
            transport.OnPacketReceived += (_, segment) =>
            {
                var result = peer.DecryptAndDeserialize(segment);
                if (result.Error != PacketError.None) faults.Add($"frame refused with {result.Error}");
                transport.ReceiveAsync();
            };
            transport.ReceiveAsync();
        }

        private static PacketRegistry Registry()
        {
            var registry = new PacketRegistry();
            registry.RegisterHandler<Blob>(Blob.Id, null!, _ => _ => { });
            return registry;
        }

        private static int FreePort()
        {
            var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)probe.LocalEndPoint!).Port;
            probe.Close();
            return port;
        }

        /// <summary>Every slot present in the pool exactly once. A count cannot show a slot
        /// listed twice while some other owner still holds it, and that is the failure worth
        /// catching after a run where connections were closed mid-flight.</summary>
        private static bool PoolsHome(ITransport transport)
            => new[] { "_sendBuffer", "_receiveBuffer" }.All(pool =>
            {
                int[] free = FreeSlotIndexes(transport, pool);
                return free.Length == Slots && free.Distinct().Count() == free.Length;
            });

        private static string PoolState(ITransport transport)
            => string.Join("/", new[] { "_sendBuffer", "_receiveBuffer" }
                .Select(pool => $"{pool}=[{string.Join(",", FreeSlotIndexes(transport, pool))}]"));

        private static int[] FreeSlotIndexes(ITransport transport, string poolName)
        {
            var pool = transport.GetType().GetProperty(poolName, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(transport)!;
            var queue = pool.GetType().GetField("freeSegments", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(pool)!;
            return ((IEnumerable<int>)queue).ToArray();
        }
    }
}
