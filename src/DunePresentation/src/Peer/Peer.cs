using System;
using System.Threading;
using DunePresentation.Encryption.Interface;
using DunePresentation.Packet;
using DunePresentation.Packet.Interfaces;
using DunePresentation.Peer.Interfaces;
using DuneSession.SocketConnectors.Interface;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.BufferManager.Interface;

namespace DunePresentation.Peer
{
    /// <summary>
    /// Connected peer that can serialize, encrypt, send, decrypt, and deserialize packets.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Wraps an <see cref="IConnection"/> with packet registry lookup and optional
    /// encryption; it is the main send/receive path for application packets.
    /// </para>
    /// <para>
    /// User-supplied code (field serialization, the encryptor) reports a failure by returning
    /// <c>false</c>, which this class converts into a <see cref="PacketError"/> code and a
    /// released segment. It is contracted never to throw. The pipeline deliberately contains no
    /// try/catch around it: a throw from that code propagates to the caller in the ordinary C#
    /// way and leaks the segment being processed, because nothing in this class releases it on
    /// the throw path.
    /// </para>
    /// </remarks>
    public class Peer : IPeer
    {
        private readonly IConnection _connection;
        private readonly PacketRegistry _packetRegistry;
        private readonly IPacketEncryptor? _encryptor;

        /// <summary>Dispose guard: 0 = active, 1 = disposed.</summary>
        private int _disposed;

        /// <inheritdoc />
        public IConnection Connection => _connection;

        /// <inheritdoc />
        public bool IsConnected => _connection.IsConnected;

        /// <summary>
        /// Creates a new peer for the given connection.
        /// </summary>
        /// <param name="connection">The connection to wrap. Must not be null.</param>
        /// <param name="packetRegistry">The registry used to look up the factory and handler for each incoming packet ID. Must not be null.</param>
        /// <param name="encryptor">Optional encryptor used in both directions. Pass null to disable encryption.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="connection"/> or <paramref name="packetRegistry"/> is null.</exception>
        public Peer(IConnection connection, PacketRegistry packetRegistry, IPacketEncryptor? encryptor = null)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _packetRegistry = packetRegistry ?? throw new ArgumentNullException(nameof(packetRegistry));
            _encryptor = encryptor;
        }

        /// <inheritdoc />
        public (Segment? Segment, PacketError Error) SerializeAndEncrypt<T>(T packet) where T : IPacket
        {
            ushort packetId = packet.PacketId;
            IPacketEncryptor? encryptor = _encryptor;

            // Step 1: reserve a send segment from the transport, then serialize the
            // packet's fields into it. The field code is contracted never to throw, and
            // the result enum distinguishes pool exhaustion from a field-write failure,
            // so the return tuple can carry the matching reason (null segment + error).
            SerializeResult result = packet.Serialize(_connection.Transport);
            if (result != SerializeResult.Ok)
            {
                return (null, result == SerializeResult.PoolExhausted
                    ? PacketError.PoolExhausted
                    : PacketError.SerializationError);
            }

            // Step 2: write the 2-byte presentation header, then encrypt in place (the
            // encrypted region is a prefix of the same segment, so no second buffer is
            // needed). A transform that cannot do the work reports it by returning false —
            // the buffer goes straight back to the pool here, so a failing encryptor costs
            // one abandoned send and nothing else. A throw instead escapes to the caller
            // with the segment unreleased: the contract on IPacketEncryptor is what keeps
            // that from happening, not anything this method can do about it.
            Segment seg = packet.Segment;
            Span<byte> span = seg.Memory.Span;
            PresentationHeader.Write(span, packetId);
            if (encryptor != null && !encryptor.Encrypt(span.Slice(0, packet.PacketSize), span))
            {
                seg.Release();
                return (null, PacketError.EncryptionFailed);
            }

            return (seg, PacketError.None);
        }

        /// <inheritdoc />
        public ((IPacket Packet, Action<IPacket> Handler)? Result, PacketError Error) DecryptAndDeserialize(Segment segment)
        {
            var span = segment.Memory.Span;

            // Step 1: the frame must be long enough to name a packet at all. A frame
            // shorter than the presentation header is the remote's malformed frame, so it
            // is answered with a code and never with a throw: this runs inside the
            // receive subscriber, on the socket-completion thread, and an exception there
            // takes the process with it — which any peer could do by declaring a 1-byte
            // payload in an otherwise well-formed frame.
            //
            // This is checked before the decryptor is consulted, and the order matters to
            // any encryptor that carries state. A nonce-counting or chain-ciphered
            // encryptor advances once per Decrypt call, so decrypting a frame that could
            // never have been valid would move the stream forward for a frame the sender
            // never encrypted — and every packet after it would then decrypt to noise. A
            // frame too short to hold a header cannot have come from the peer's own
            // encryptor, so refusing it without touching crypto keeps both streams in
            // step. The cost of the order is that such a frame is no longer visible to the
            // encryptor at all; it is still reported, as ProtocolViolation.
            if (span.Length < PresentationHeader.Size)
            {
                segment.Release();
                return (null, PacketError.ProtocolViolation);
            }

            // Step 2: decrypt in place. A decryptor that cannot do its work returns false,
            // which is answered the same way as any other unusable frame — release, report a
            // code — because there is nothing to read: the bytes in the segment are not this
            // side's plaintext, and reading a packet ID out of them would hand an attacker's
            // noise to the registry. A throw escapes to the caller with the segment
            // unreleased (see IPacketEncryptor's contract).
            if (_encryptor != null && !_encryptor.Decrypt(span, span))
            {
                segment.Release();
                return (null, PacketError.DecryptError);
            }

            PresentationHeader.Read(span, out ushort packetId);

            // Step 3: look up the packet ID in the registry. On a miss no later step will
            // consume the segment, so release it here before returning.
            if (!_packetRegistry.TryGetEntry(packetId, out Entry entry))
            {
                segment.Release();
                return (null, PacketError.RegistryError);
            }

            // Step 4: create the packet via the registry's factory, then deserialize its
            // fields. The constructor and the field code are contracted never to throw; a
            // throw escapes to the caller and leaks the segment, because the release inside
            // Deserialize only runs after the user code returns. PacketSize is set to the
            // full segment length (header included); the packet's OnDeserialize subtracts
            // the header size when it slices out the field span.
            IPacket packet = entry.Factory();
            packet.Segment = segment;
            packet.PacketSize = span.Length;

            // Deserialize releases the segment after OnDeserialize returns, whether the
            // read succeeded or failed — so on both return paths below the segment is
            // already back in the pool.
            var deserializeResult = packet.Deserialize();
            if (deserializeResult != DeserializeResult.Ok)
            {
                return (null, PacketError.DeserializeError);
            }

            return ((packet, entry.Invoke), PacketError.None);
        }

        /// <inheritdoc />
        public TransportError Send(Segment segment, int packetSize)
            => _connection.Transport.SendAsync(segment, packetSize);

        /// <inheritdoc />
        public void DisconnectAsync()
        {
            _connection.DisconnectAsync();
        }

        /// <summary>Releases the underlying connection. Idempotent.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            _connection.Dispose();
        }
    }
}
