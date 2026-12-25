using System.Diagnostics;
using DuneNetworking.Connections;

namespace DuneNetworking.Buffers;

internal struct ReceiveSlabBuffer
{
    private PooledSlab? _currentSlab;
    private int _readOffset;
    private int _writeOffset;
    private int _minReceiveTailBytes;

    internal readonly int Capacity => _currentSlab?.Capacity ?? 0;

    internal readonly int UnreadBytes => _writeOffset - _readOffset;

    internal readonly int ReadOffset => _readOffset;

    internal readonly int WriteOffset => _writeOffset;

    internal readonly bool HasActiveSlab => _currentSlab is not null;

    internal readonly PooledSlab? CurrentSlab => _currentSlab;

    internal readonly Span<byte> ReadableSpan =>
        _currentSlab is not null ? _currentSlab.GetSpan(_readOffset, _writeOffset - _readOffset) : Span<byte>.Empty;

    internal void Initialize(PooledSlab initialSlab, int minReceiveTailBytes)
    {
        Debug.Assert(initialSlab.Capacity > 0);
        Debug.Assert(minReceiveTailBytes > 0);
        _currentSlab = initialSlab;
        _readOffset = 0;
        _writeOffset = 0;
        _minReceiveTailBytes = minReceiveTailBytes;
    }

    internal void AdvanceWrite(int bytesReceived)
    {
        Debug.Assert(_currentSlab is not null);
        Debug.Assert(bytesReceived > 0 && _writeOffset + bytesReceived <= _currentSlab.Capacity);
        _writeOffset += bytesReceived;
    }

    internal FrameLease LeaseFrame(int headerBytes, int payloadBytes)
    {
        Debug.Assert(_currentSlab is not null);
        Debug.Assert(headerBytes > 0 && payloadBytes > 0 && headerBytes + payloadBytes <= UnreadBytes);

        int payloadOffset = _readOffset + headerBytes;
        _currentSlab.AddRef();
        _readOffset = payloadOffset + payloadBytes;
        return new FrameLease(_currentSlab, payloadOffset, payloadBytes);
    }

    internal bool TryPrepareWriteMemory(
        int requiredFrameBytes,
        PinnedSlabPool recvPool,
        ConnectionSlot? ownerSlot,
        uint ownerGeneration,
        int maxInFlightReceiveSlabs,
        ref int outstandingSlabs,
        out Memory<byte> writeMemory) =>
        TryPrepareWriteMemory(
            requiredFrameBytes,
            recvPool,
            ownerSlot,
            ownerGeneration,
            maxInFlightReceiveSlabs,
            ref outstandingSlabs,
            out writeMemory,
            out _);

    internal bool TryPrepareWriteMemory(
        int requiredFrameBytes,
        PinnedSlabPool recvPool,
        ConnectionSlot? ownerSlot,
        uint ownerGeneration,
        int maxInFlightReceiveSlabs,
        ref int outstandingSlabs,
        out Memory<byte> writeMemory,
        out bool poolExhausted)
    {
        Debug.Assert(_currentSlab is not null);
        Debug.Assert(requiredFrameBytes > 0 && requiredFrameBytes <= _currentSlab.Capacity);

        poolExhausted = false;
        PooledSlab slab = _currentSlab;
        int capacity = slab.Capacity;
        int unread = _writeOffset - _readOffset;

        if (unread == 0 && slab.RefCount == 1)
        {
            _readOffset = 0;
            _writeOffset = 0;
            writeMemory = slab.AsPinnedMemory(0, capacity);
            return true;
        }

        if (capacity - _readOffset >= requiredFrameBytes &&
            (capacity - _writeOffset >= _minReceiveTailBytes || _readOffset == 0))
        {
            writeMemory = slab.AsPinnedMemory(_writeOffset, capacity - _writeOffset);
            return true;
        }

        if (slab.RefCount == 1)
        {
            if (unread > 0 && _readOffset > 0)
            {
                slab.GetSpan(_readOffset, unread).CopyTo(slab.GetSpan(0, unread));
            }

            _readOffset = 0;
            _writeOffset = unread;
            writeMemory = slab.AsPinnedMemory(_writeOffset, capacity - _writeOffset);
            return true;
        }

        if (Volatile.Read(ref outstandingSlabs) >= maxInFlightReceiveSlabs)
        {
            writeMemory = Memory<byte>.Empty;
            return false;
        }

        if (!recvPool.TryRent(out PooledSlab? nextSlab, ownerSlot, ownerGeneration))
        {
            poolExhausted = true;
            writeMemory = Memory<byte>.Empty;
            return false;
        }

        Interlocked.Increment(ref outstandingSlabs);
        if (unread > 0)
        {
            slab.GetSpan(_readOffset, unread).CopyTo(nextSlab!.GetSpan(0, unread));
        }

        _currentSlab = nextSlab;
        _readOffset = 0;
        _writeOffset = unread;
        slab.Release();

        writeMemory = nextSlab!.AsPinnedMemory(_writeOffset, nextSlab.Capacity - _writeOffset);
        return true;
    }

    internal void ReleaseCurrentSlab()
    {
        PooledSlab? slab = _currentSlab;
        _currentSlab = null;
        _readOffset = 0;
        _writeOffset = 0;
        slab?.Release();
    }
}
