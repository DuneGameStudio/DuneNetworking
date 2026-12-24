using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DuneNetworking.Buffers;

namespace DuneNetworking.Framing;

internal readonly struct LengthPrefixFramer
{
    private readonly LengthPrefixWidth _headerWidth;
    private readonly int _maxPayloadLength;

    internal LengthPrefixFramer(LengthPrefixWidth headerWidth, int maxPayloadLength)
    {
        Debug.Assert(headerWidth is LengthPrefixWidth.OneByte or LengthPrefixWidth.TwoBytes or LengthPrefixWidth.FourBytes);
        Debug.Assert(maxPayloadLength >= 1);
        _headerWidth = headerWidth;
        _maxPayloadLength = maxPayloadLength;
    }

    internal int HeaderSize => (int)_headerWidth;

    internal int MaxPayloadLength => _maxPayloadLength;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteHeader(Span<byte> destination, int payloadLength)
    {
        switch (_headerWidth)
        {
            case LengthPrefixWidth.OneByte:
                destination[0] = (byte)payloadLength;
                break;
            case LengthPrefixWidth.TwoBytes:
                BinaryPrimitives.WriteUInt16LittleEndian(destination, (ushort)payloadLength);
                break;
            default:
                BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)payloadLength);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal FrameParseStatus TryReadFrame(
        ref ReceiveSlabBuffer buffer,
        out FrameLease lease,
        out int requiredBytes)
    {
        int headerSize = HeaderSize;
        Span<byte> readable = buffer.ReadableSpan;

        if (readable.Length < headerSize)
        {
            lease = default;
            requiredBytes = headerSize;
            return FrameParseStatus.NeedMoreData;
        }

        int payloadLength = ReadHeader(readable);
        if ((uint)(payloadLength - 1) >= (uint)_maxPayloadLength)
        {
            lease = default;
            requiredBytes = 0;
            return FrameParseStatus.ProtocolError;
        }

        int totalFrameBytes = headerSize + payloadLength;
        if (readable.Length < totalFrameBytes)
        {
            lease = default;
            requiredBytes = totalFrameBytes;
            return FrameParseStatus.NeedMoreData;
        }

        lease = buffer.LeaseFrame(headerSize, payloadLength);
        requiredBytes = 0;
        return FrameParseStatus.FrameReady;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdatePartialFrameClock(
        int unreadBytes,
        int framesDeliveredInBatch,
        long nowTicks,
        ref long partialFrameStartTicks)
    {
        if (unreadBytes == 0)
        {
            if (Volatile.Read(ref partialFrameStartTicks) != 0L)
            {
                Volatile.Write(ref partialFrameStartTicks, 0L);
            }
        }
        else if (framesDeliveredInBatch > 0 || Volatile.Read(ref partialFrameStartTicks) == 0L)
        {
            Volatile.Write(ref partialFrameStartTicks, nowTicks);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadHeader(ReadOnlySpan<byte> readable)
    {
        return _headerWidth switch
        {
            LengthPrefixWidth.OneByte => readable[0],
            LengthPrefixWidth.TwoBytes => BinaryPrimitives.ReadUInt16LittleEndian(readable),
            _ => (int)BinaryPrimitives.ReadUInt32LittleEndian(readable),
        };
    }
}
