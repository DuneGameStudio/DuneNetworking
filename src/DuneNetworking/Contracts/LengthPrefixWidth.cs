namespace DuneNetworking;

/// <summary>Width in bytes of the little-endian plaintext length-prefix header.</summary>
public enum LengthPrefixWidth : byte
{
    /// <summary>1-byte length prefix supporting payloads in [1 .. 255] bytes.</summary>
    OneByte = 1,

    /// <summary>2-byte little-endian length prefix supporting payloads in [1 .. 65,535] bytes.</summary>
    TwoBytes = 2,

    /// <summary>4-byte little-endian length prefix supporting payloads up to ReceiveBufferBytes - 4 bytes.</summary>
    FourBytes = 4,
}
