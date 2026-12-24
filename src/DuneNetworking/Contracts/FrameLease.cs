using DuneNetworking.Buffers;

namespace DuneNetworking;

/// <summary>
/// Zero-allocation, ref-counted view of a complete framed payload inside a pinned POH slab.
/// Safe to mutate in-place and safe to transfer across threads.
/// Callers must invoke <see cref="Dispose"/> exactly once when finished.
/// </summary>
public struct FrameLease : IDisposable
{
    private PooledSlab? _slab;
    private readonly int _offset;
    private readonly int _length;

    internal FrameLease(PooledSlab slab, int offset, int length)
    {
        _slab = slab;
        _offset = offset;
        _length = length;
    }

    /// <summary>Gets the payload length in bytes.</summary>
    public readonly int Length => _length;

    /// <summary>Gets a value indicating whether this lease holds no payload bytes.</summary>
    public readonly bool IsEmpty => _slab is null || _length == 0;

    /// <summary>Gets a mutable span over the leased payload bytes inside the pinned slab.</summary>
    public readonly Span<byte> Payload => _slab is not null ? _slab.GetSpan(_offset, _length) : Span<byte>.Empty;

    /// <summary>Idempotently releases the lease, returning the backing slab to its pool when the last lease ends.</summary>
    public void Dispose()
    {
        PooledSlab? slab = _slab;
        _slab = null;
        slab?.Release();
    }
}
