namespace DunePresentation.Packet
{
    /// <summary>
    /// Reason codes returned by the peer's serialize and deserialize calls when they fail.
    /// </summary>
    public enum PacketError
    {
        /// <summary>No error — the operation succeeded. The value returned in the error member on
        /// success; a result is successful iff its error member equals this value.</summary>
        None,

        /// <summary>The segment pool had no free segment when one was needed during serialization.</summary>
        PoolExhausted,

        /// <summary>The packet's fields could not be written during serialization.</summary>
        SerializationError,

        /// <summary>
        /// The <see cref="Encryption.Interface.IPacketEncryptor"/> reported that it could not
        /// encrypt this packet. Nothing went to the wire and the rented send segment was released
        /// before this code was returned, so the pool is whole and the packet is simply unsent —
        /// the same shape as <see cref="SerializationError"/>, one step further along.
        /// </summary>
        EncryptionFailed,

        /// <summary>
        /// The <see cref="Encryption.Interface.IPacketEncryptor"/> reported that it could not
        /// decrypt a received frame: wrong key, a frame that is not that transform's output, or
        /// corruption the transport delivered. The frame is released before this code is returned
        /// and is never read as a packet.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="RegistryError"/> this is not one bad packet among good ones: for a
        /// stateful transform a failure means the two sides' streams are no longer aligned, so the
        /// frames that follow fail the same way. The library reports it and leaves the connection
        /// alone — closing is the owner's call — but a peer that produces more than one of these
        /// has nothing left to deliver.
        /// </remarks>
        DecryptError,

        /// <summary>The packet's fields could not be read during deserialization.</summary>
        DeserializeError,

        /// <summary>The packet registry failed to resolve the received packet ID.</summary>
        RegistryError,

        /// <summary>The received segment is too small to hold the 2-byte presentation
        /// header — a protocol violation by the remote peer, not a local fault.
        /// The segment is released before this code is returned.</summary>
        ProtocolViolation
    }
}
