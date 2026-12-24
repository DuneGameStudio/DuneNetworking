namespace DuneNetworking;

/// <summary>Result of attempting to serialize and enqueue an outbound frame.</summary>
public enum SendStatus : byte
{
    /// <summary>Frame was serialized into the outbound buffer and scheduled or coalesced for sending.</summary>
    Queued = 0,

    /// <summary>Handle is invalid/stale, or the connection is closed or flushing.</summary>
    Closed = 1,

    /// <summary>Outbound buffer lacked contiguous space for the reserved frame size.</summary>
    BufferFull = 2,

    /// <summary>Requested maximum payload length was less than or equal to zero.</summary>
    InvalidLength = 3,

    /// <summary>Requested maximum payload length exceeded <see cref="NetworkHostOptions.MaxPayloadLength"/>.</summary>
    TooLarge = 4,

    /// <summary><see cref="IFrameWriter.Write"/> returned a value outside [1 .. maxPayloadLength]; write rolled back.</summary>
    InvalidWriterLength = 5,
}
