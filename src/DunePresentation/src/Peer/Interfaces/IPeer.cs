using System;
using DunePresentation.Packet;
using DunePresentation.Packet.Interfaces;
using DuneSession.SocketConnectors.Interface;
using DuneTransport.BufferManager;
using DuneTransport.Transport;

namespace DunePresentation.Peer.Interfaces
{
    /// <summary>
    /// A connected peer that can serialize, encrypt, send, decrypt, and deserialize packets.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The app-facing handle to one connection: it wraps an <see cref="IConnection"/> with
    /// packet registry lookup and optional encryption, and is the main send/receive path
    /// for application packets.
    /// </para>
    /// <para>
    /// <b>Send path:</b> <see cref="SerializeAndEncrypt{T}"/> reserves a segment, serializes
    /// the fields, writes the presentation header, and encrypts (when configured);
    /// <see cref="Send"/> then transmits the prepared segment.
    /// </para>
    /// <para>
    /// <b>Receive path:</b> the application receives a raw segment from the connection's
    /// transport, calls <see cref="DecryptAndDeserialize"/> to decrypt, look up the handler,
    /// and deserialize, then invokes the returned handler with the packet.
    /// </para>
    /// <para>
    /// User-supplied code (field serialization, the encryptor) reports failure by return value:
    /// <see cref="DuneTransport.BufferManager.Interface.ISegmentManager.OnSerialize"/>,
    /// <see cref="DuneTransport.BufferManager.Interface.ISegmentManager.OnDeserialize"/> and
    /// <see cref="Encryption.Interface.IPacketEncryptor.Encrypt"/> /
    /// <see cref="Encryption.Interface.IPacketEncryptor.Decrypt"/> all answer a failure with
    /// <c>false</c>, which this class turns into a <see cref="PacketError"/> code and a released
    /// buffer. It is contracted never to throw. The pipeline contains no try/catch around it: a
    /// throw propagates to the caller in the ordinary C# way and leaks the segment being processed.
    /// </para>
    /// </remarks>
    public interface IPeer : IDisposable
    {
        /// <summary>Gets the underlying connection this peer operates on.</summary>
        IConnection Connection { get; }

        /// <summary>Gets whether the underlying connection is currently active.</summary>
        bool IsConnected { get; }

        /// <summary>
        /// Serializes and optionally encrypts a packet, returning the prepared segment.
        /// </summary>
        /// <typeparam name="T">The packet type to serialize.</typeparam>
        /// <param name="packet">The packet instance to serialize.</param>
        /// <returns>
        /// A tuple of (segment, error). On success the segment is ready to transmit and the error
        /// member is <see cref="PacketError.None"/>. On failure the segment is null and the error
        /// names the step that failed: <see cref="PacketError.PoolExhausted"/> (no send segment was
        /// available), <see cref="PacketError.SerializationError"/> (the fields could not be written)
        /// or <see cref="PacketError.EncryptionFailed"/> (the encryptor declined the packet). Nothing
        /// reaches the wire on any of those, and no segment is left rented.
        /// </returns>
        /// <remarks>
        /// <para>
        /// Pipeline: reserve a send segment, serialize the fields, write the presentation
        /// header, then encrypt in place (when an encryptor is configured). On a returned
        /// failure any reserved segment has already been released, so a caller that treats
        /// <see cref="PacketError.None"/> as the only acceptable answer cannot leak.
        /// </para>
        /// <para>
        /// The caller sends nothing here: the returned segment is prepared, not transmitted.
        /// Handing it to <see cref="Send"/> is the next call, and a caller that abandons it must
        /// release it.
        /// </para>
        /// </remarks>
        (Segment? Segment, PacketError Error) SerializeAndEncrypt<T>(T packet) where T : IPacket;

        /// <summary>
        /// Decrypts, deserializes, and looks up the handler for an incoming packet.
        /// </summary>
        /// <param name="segment">A segment received from the transport.</param>
        /// <returns>
        /// A tuple of (result, error). On success the result is a (packet, handler) pair and the
        /// error member is <see cref="PacketError.None"/>. On failure the result is null and the
        /// error names the step that failed: <see cref="PacketError.ProtocolViolation"/> (the frame
        /// is too short to carry a presentation header), <see cref="PacketError.DecryptError"/> (the
        /// encryptor could not decrypt it), <see cref="PacketError.RegistryError"/> (the packet ID
        /// has no registered handler) or <see cref="PacketError.DeserializeError"/> (the fields could
        /// not be read). On every path the segment is released, once.
        /// </returns>
        /// <remarks>
        /// <para>
        /// Pipeline, in the order the checks run:
        /// <list type="number">
        ///   <item>Refuse a frame shorter than the presentation header</item>
        ///   <item>Decrypt in place (when an encryptor is configured)</item>
        ///   <item>Read the presentation header</item>
        ///   <item>Look up the packet ID in the registry</item>
        ///   <item>Create the packet and deserialize its fields</item>
        /// </list>
        /// </para>
        /// <para>
        /// The length check comes before the decryptor on purpose: a frame too short to name a
        /// packet cannot have come out of the peer's encryptor, and running it anyway would advance
        /// a stateful transform for bytes no one encrypted and corrupt every packet after it.
        /// </para>
        /// <para>
        /// Every one of these is a code, never an exception: this runs on the socket-completion
        /// thread inside the caller's receive handler, where a throw takes the process with it. Only
        /// user code that breaks its own never-throw contract (a throwing packet constructor, field
        /// reader, or encryptor) escapes, and it escapes with the segment unreleased.
        /// </para>
        /// </remarks>
        ((IPacket Packet, Action<IPacket> Handler)? Result, PacketError Error) DecryptAndDeserialize(Segment segment);

        /// <summary>
        /// Begins an asynchronous send of a prepared segment.
        /// </summary>
        /// <param name="segment">The segment prepared by <see cref="SerializeAndEncrypt{T}"/>.</param>
        /// <param name="packetSize">The packet size in bytes, including the 2-byte presentation header. The transport prepends its own length prefix when transmitting.</param>
        /// <returns>
        /// <see cref="TransportError.None"/> when the attempt was accepted (its outcome
        /// arrives on the transport's completion events), or the reason it was declined —
        /// in which case no event fires and the segment is still the caller's to release.
        /// </returns>
        TransportError Send(Segment segment, int packetSize);

        /// <summary>
        /// Initiates a graceful disconnect of the underlying connection.
        /// </summary>
        void DisconnectAsync();
    }
}
