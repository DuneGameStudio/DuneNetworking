using System.Diagnostics;
using DuneNetworking.Connections;

namespace DuneNetworking.Buffers;

internal sealed class PinnedSlabPool
{
    internal const int TargetSuperBlockBytes = 8 * 1024 * 1024;

    private readonly Lock _lock = new();
    private PooledSlab[] _freeStack;
#if DEBUG
    private bool[] _inPool;
#endif
    private int _freeTop;
    private int _allocatedCount;

    internal PinnedSlabPool(int sliceBytes, int maxSlices, int preAllocatedSlices = 0)
    {
        if (sliceBytes < 1 || sliceBytes > NetworkHostOptions.MaxBufferBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(sliceBytes), sliceBytes, $"sliceBytes must be between 1 and {NetworkHostOptions.MaxBufferBytes}.");
        }

        if (maxSlices < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSlices), maxSlices, "maxSlices must be at least 1.");
        }

        if (preAllocatedSlices < 0 || preAllocatedSlices > maxSlices)
        {
            throw new ArgumentOutOfRangeException(nameof(preAllocatedSlices), preAllocatedSlices, $"preAllocatedSlices must be between 0 and {maxSlices}.");
        }

        SliceBytes = sliceBytes;
        MaxSlices = maxSlices;
        SlicesPerBlock = Math.Min(maxSlices, Math.Max(1, TargetSuperBlockBytes / sliceBytes));

        int initialCapacity = Math.Min(maxSlices, Math.Max(SlicesPerBlock, preAllocatedSlices));
        _freeStack = new PooledSlab[initialCapacity];
#if DEBUG
        _inPool = new bool[initialCapacity];
#endif

        while (_allocatedCount < preAllocatedSlices)
        {
            AllocateNextSuperBlockLocked();
        }
    }

    internal int SliceBytes { get; }

    internal int MaxSlices { get; }

    internal int SlicesPerBlock { get; }

    internal int AllocatedCount
    {
        get
        {
            using (_lock.EnterScope())
            {
                return _allocatedCount;
            }
        }
    }

    internal int FreeCount
    {
        get
        {
            using (_lock.EnterScope())
            {
                return _freeTop;
            }
        }
    }

    internal bool TryRent(out PooledSlab? slab, ConnectionSlot? ownerSlot = null, uint ownerGeneration = 0)
    {
        using (_lock.EnterScope())
        {
            if (_freeTop == 0)
            {
                if (_allocatedCount >= MaxSlices)
                {
                    slab = null;
                    return false;
                }

                AllocateNextSuperBlockLocked();
            }

            slab = _freeStack[--_freeTop];
            _freeStack[_freeTop] = null!;
#if DEBUG
            Debug.Assert(_inPool[slab.SliceIndex], "Rented slab was not marked in-pool.");
            _inPool[slab.SliceIndex] = false;
#endif
        }

        slab.Acquire(ownerSlot, ownerGeneration);
        return true;
    }

    internal void Return(PooledSlab slab)
    {
        using (_lock.EnterScope())
        {
#if DEBUG
            Debug.Assert((uint)slab.SliceIndex < (uint)_allocatedCount, "Returned slab has invalid SliceIndex.");
            Debug.Assert(!_inPool[slab.SliceIndex], "Double-return detected for PooledSlab.");
            _inPool[slab.SliceIndex] = true;
#endif
            _freeStack[_freeTop++] = slab;
        }
    }

    private void AllocateNextSuperBlockLocked()
    {
        int remaining = MaxSlices - _allocatedCount;
        int count = Math.Min(SlicesPerBlock, remaining);
        int neededCapacity = _allocatedCount + count;

        if (neededCapacity > _freeStack.Length)
        {
            int newCapacity = (int)Math.Min(MaxSlices, Math.Max((long)neededCapacity, (long)_freeStack.Length * 2));
            Array.Resize(ref _freeStack, newCapacity);
#if DEBUG
            Array.Resize(ref _inPool, newCapacity);
#endif
        }

        byte[] superBlock = GC.AllocateUninitializedArray<byte>(count * SliceBytes, pinned: true);
        int baseSliceIndex = _allocatedCount;
        _allocatedCount += count;

        for (int i = count - 1; i >= 0; i--)
        {
            int sliceIndex = baseSliceIndex + i;
            var slab = new PooledSlab(superBlock, i * SliceBytes, SliceBytes, sliceIndex, this);
            _freeStack[_freeTop++] = slab;
#if DEBUG
            _inPool[sliceIndex] = true;
#endif
        }
    }
}
