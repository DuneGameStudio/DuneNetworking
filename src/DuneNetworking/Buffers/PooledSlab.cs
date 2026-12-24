using System.Diagnostics;
using System.Runtime.InteropServices;
using DuneNetworking.Connections;

namespace DuneNetworking.Buffers;

internal sealed class PooledSlab
{
    private readonly byte[] _array;
    private readonly int _baseOffset;
    private readonly PinnedSlabPool? _pool;
    private readonly Action? _onReleased;
    private ConnectionSlot? _ownerSlot;
    private uint _ownerGeneration;
    private int _refCount;

    internal PooledSlab(byte[] array, int baseOffset, int capacity, int sliceIndex, PinnedSlabPool pool)
    {
        _array = array;
        _baseOffset = baseOffset;
        Capacity = capacity;
        SliceIndex = sliceIndex;
        _pool = pool;
    }

    internal PooledSlab(byte[] array, int baseOffset, int capacity, Action? onReleased = null)
    {
        _array = array;
        _baseOffset = baseOffset;
        Capacity = capacity;
        SliceIndex = -1;
        _onReleased = onReleased;
        _refCount = 1;
    }

    internal int Capacity { get; }

    internal int SliceIndex { get; }

    internal int RefCount => Volatile.Read(ref _refCount);

    internal Span<byte> GetSpan(int subOffset, int count) => _array.AsSpan(_baseOffset + subOffset, count);

    internal Memory<byte> AsPinnedMemory(int subOffset, int count) =>
        MemoryMarshal.CreateFromPinnedArray(_array, _baseOffset + subOffset, count);

    internal void Acquire(ConnectionSlot? ownerSlot = null, uint ownerGeneration = 0)
    {
        Debug.Assert(Volatile.Read(ref _refCount) == 0, "Cannot acquire a slab with active references.");
        _ownerSlot = ownerSlot;
        _ownerGeneration = ownerGeneration;
        Volatile.Write(ref _refCount, 1);
    }

    internal void BindOwner(ConnectionSlot ownerSlot, uint ownerGeneration)
    {
        Debug.Assert(Volatile.Read(ref _refCount) == 1, "BindOwner must occur before leasing references.");
        _ownerSlot = ownerSlot;
        _ownerGeneration = ownerGeneration;
    }

    internal void AddRef()
    {
        int updated = Interlocked.Increment(ref _refCount);
        Debug.Assert(updated > 1, "AddRef called on an unowned or released slab.");
    }

    internal void Release()
    {
        ConnectionSlot? ownerSlot = _ownerSlot;
        uint ownerGen = _ownerGeneration;
        int remaining = Interlocked.Decrement(ref _refCount);
        Debug.Assert(remaining >= 0, "PooledSlab reference count underflow.");

        if (remaining == 0)
        {
            _ownerSlot = null;
            _ownerGeneration = 0;

            if (_pool is not null)
            {
                _pool.Return(this);
            }
            else
            {
                _onReleased?.Invoke();
            }

            ownerSlot?.OnSlabFreed(ownerGen);
        }
        else if (remaining == 1 && ownerSlot is not null && ownerSlot.IsReceivePaused)
        {
            ownerSlot.TryResumeReceive(ownerGen);
        }
    }
}
