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

            SerializeResult result = packet.Serialize(_connection.Transport);
            if (result != SerializeResult.Ok)
            {
                return (null, result == SerializeResult.PoolExhausted
                    ? PacketError.PoolExhausted
                    : PacketError.SerializationError);
            }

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

            if (span.Length < PresentationHeader.Size)
            {
                segment.Release();
                return (null, PacketError.ProtocolViolation);
            }

            if (_encryptor != null && !_encryptor.Decrypt(span, span))
            {
                segment.Release();
                return (null, PacketError.DecryptError);
            }

            PresentationHeader.Read(span, out ushort packetId);

            if (!_packetRegistry.TryGetEntry(packetId, out Entry entry))
            {
                segment.Release();
                return (null, PacketError.RegistryError);
            }

            IPacket packet = entry.Factory();
            packet.Segment = segment;
            packet.PacketSize = span.Length;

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
