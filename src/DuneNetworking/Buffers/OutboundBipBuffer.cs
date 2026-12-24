using System.Diagnostics;

namespace DuneNetworking.Buffers;

internal struct OutboundBipBuffer
{
    private PooledSlab? _slab;
    private int _aStart;
    private int _aEnd;
    private int _bEnd;
    private int _inFlightEnd;

    internal readonly int Capacity => _slab?.Capacity ?? 0;

    internal readonly int BufferedBytes => (_aEnd - _aStart) + _bEnd;

    internal readonly bool HasBufferedData => _aEnd > _aStart || _bEnd > 0;

    internal readonly bool IsSendInFlight => _inFlightEnd > _aStart;

    internal void Initialize(PooledSlab slab)
    {
        Debug.Assert(slab.Capacity > 0);
        _slab = slab;
        _aStart = 0;
        _aEnd = 0;
        _bEnd = 0;
        _inFlightEnd = 0;
    }

    internal readonly bool TryReserve(int maxTotalBytes, out Span<byte> destination, out bool useRegionB)
    {
        Debug.Assert(_slab is not null);
        Debug.Assert(maxTotalBytes > 0);

        int capacity = _slab.Capacity;
        if (_bEnd == 0)
        {
            if (capacity - _aEnd >= maxTotalBytes)
            {
                destination = _slab.GetSpan(_aEnd, maxTotalBytes);
                useRegionB = false;
                return true;
            }

            if (_aStart >= maxTotalBytes)
            {
                destination = _slab.GetSpan(0, maxTotalBytes);
                useRegionB = true;
                return true;
            }
        }
        else if (_aStart - _bEnd >= maxTotalBytes)
        {
            destination = _slab.GetSpan(_bEnd, maxTotalBytes);
            useRegionB = true;
            return true;
        }

        destination = Span<byte>.Empty;
        useRegionB = false;
        return false;
    }

    internal void CommitWrite(int actualTotalBytes, bool useRegionB)
    {
        Debug.Assert(_slab is not null);
        Debug.Assert(actualTotalBytes > 0);

        if (useRegionB)
        {
            Debug.Assert(_bEnd + actualTotalBytes <= _aStart);
            _bEnd += actualTotalBytes;
        }
        else
        {
            Debug.Assert(_bEnd == 0 && _aEnd + actualTotalBytes <= _slab.Capacity);
            _aEnd += actualTotalBytes;
        }
    }

    internal Memory<byte> AcquireSendChunk()
    {
        Debug.Assert(_slab is not null);
        Debug.Assert(_aEnd > _aStart);
        Debug.Assert(_inFlightEnd == 0);

        _inFlightEnd = _aEnd;
        return _slab.AsPinnedMemory(_aStart, _aEnd - _aStart);
    }

    internal void CompleteSend(int bytesSent)
    {
        Debug.Assert(bytesSent > 0);
        Debug.Assert(_inFlightEnd > _aStart);
        Debug.Assert(bytesSent <= _inFlightEnd - _aStart);

        _aStart += bytesSent;
        _inFlightEnd = 0;

        if (_aStart == _aEnd)
        {
            if (_bEnd > 0)
            {
                _aStart = 0;
                _aEnd = _bEnd;
                _bEnd = 0;
            }
            else
            {
                _aStart = 0;
                _aEnd = 0;
            }
        }
    }

    internal void ReleaseSlab()
    {
        PooledSlab? slab = _slab;
        _slab = null;
        _aStart = 0;
        _aEnd = 0;
        _bEnd = 0;
        _inFlightEnd = 0;
        slab?.Release();
    }
}
