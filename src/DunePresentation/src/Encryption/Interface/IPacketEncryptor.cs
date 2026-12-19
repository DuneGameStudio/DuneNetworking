using System;

namespace DunePresentation.Encryption.Interface
{
    /// <summary>
    /// Encrypts and decrypts packet data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implementations must support in-place operations, where the source and
    /// destination spans reference the same memory region. The encryptor owns any
    /// state management (keys, initialization vectors, nonces) required for
    /// correct operation.
    /// </para>
    /// <para>
    /// Used by <see cref="Peer"/> during serialization (encrypt) and deserialization
    /// (decrypt).
    /// </para>
    /// <para>
    /// <b>A failure is reported by returning <c>false</c>, never by throwing.</b> The peer's
    /// pipeline runs this code with no containment — it is on the socket-completion thread on the
    /// way in, and it holds a rented buffer from the connection's pool the whole time — so a throw
    /// escapes to the caller with that buffer unreleased, which is a permanent leak of one slot per
    /// throw until the pool cannot carry the connection any more. Returning <c>false</c> is the
    /// channel that keeps the buffer: the caller releases it and answers with
    /// <see cref="Packet.PacketError.EncryptionFailed"/> on the way out, or
    /// <see cref="Packet.PacketError.DecryptError"/> on the way in.
    /// </para>
    /// <para>
    /// Both methods may be called from any thread, and for one connection they are called
    /// sequentially in each direction; a single instance is never used by two connections at once,
    /// because its state (its nonce, its chain) belongs to exactly one peer.
    /// </para>
    /// </remarks>
    public interface IPacketEncryptor
    {
        /// <summary>
        /// Encrypts data from <paramref name="source"/> and writes to <paramref name="destination"/>.
        /// </summary>
        /// <param name="source">The plaintext data.</param>
        /// <param name="destination">The destination buffer (must be at least as large as <paramref name="source"/>).</param>
        /// <returns>
        /// <c>true</c> if <paramref name="destination"/> now holds the ciphertext, which is what the
        /// caller will put on the wire. <c>false</c> if the packet could not be encrypted: the caller
        /// then abandons the send, returns its buffer to the pool, and reports
        /// <see cref="Packet.PacketError.EncryptionFailed"/> to whoever asked for the packet. The
        /// contents of <paramref name="destination"/> are unspecified after a <c>false</c> return and
        /// are never transmitted.
        /// </returns>
        /// <remarks>
        /// A <c>false</c> return says nothing about the connection: the failure is about this one
        /// packet, and the peer stays open for the next one. A transform that has lost the ability to
        /// encrypt anything at all (a key revoked mid-session, say) should return <c>false</c> on
        /// every call and let the application close the connection on the reports it is receiving.
        /// </remarks>
        bool Encrypt(ReadOnlySpan<byte> source, Span<byte> destination);

        /// <summary>
        /// Decrypts data from <paramref name="source"/> and writes to <paramref name="destination"/>.
        /// </summary>
        /// <param name="source">The ciphertext data.</param>
        /// <param name="destination">The destination buffer (must be at least as large as <paramref name="source"/>).</param>
        /// <returns>
        /// <c>true</c> if <paramref name="destination"/> now holds usable plaintext, which the caller
        /// goes on to read as a packet. <c>false</c> if this frame could not be decrypted: the caller
        /// releases the frame and answers with <see cref="Packet.PacketError.DecryptError"/>, and the
        /// bytes are never interpreted as a packet — no packet ID lookup, no field reader, no handler.
        /// </returns>
        /// <remarks>
        /// <para>
        /// A <c>false</c> return here is a frame the local side cannot turn into bytes: wrong key, a
        /// frame that is not this transform's output, or a transport that delivered corruption. Note
        /// that an authenticated transform cannot tell those apart — a failed check is exactly what a
        /// forged or damaged frame looks like — so this code covers all three.
        /// </para>
        /// <para>
        /// For any stateful transform (a nonce counter, a chain cipher) a failure also means the two
        /// sides are no longer in step, so every later frame on this connection fails the same way.
        /// The library reports and releases and leaves the decision where it always lives: an
        /// application that gets more than one of these for one peer should close that peer.
        /// </para>
        /// </remarks>
        bool Decrypt(ReadOnlySpan<byte> source, Span<byte> destination);
    }
}
