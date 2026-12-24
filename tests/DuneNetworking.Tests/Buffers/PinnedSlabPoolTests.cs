using System.Net.Sockets;
using DuneNetworking.Buffers;
using DuneNetworking.Connections;

namespace DuneNetworking.Tests.Buffers;

public sealed class PinnedSlabPoolTests
{
    [Fact]
    public void Constructor_ValidatesArguments_AndComputesSuperBlockSizing()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PinnedSlabPool(0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PinnedSlabPool(NetworkHostOptions.MaxBufferBytes + 1, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PinnedSlabPool(1024, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PinnedSlabPool(1024, 4, preAllocatedSlices: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PinnedSlabPool(1024, 4, preAllocatedSlices: 5));

        var pool128K = new PinnedSlabPool(131_072, maxSlices: 256, preAllocatedSlices: 64);
        Assert.Equal(64, pool128K.SlicesPerBlock);
        Assert.Equal(64, pool128K.AllocatedCount);
        Assert.Equal(64, pool128K.FreeCount);

        var largeSlicePool = new PinnedSlabPool(10 * 1024 * 1024, maxSlices: 2, preAllocatedSlices: 0);
        Assert.Equal(1, largeSlicePool.SlicesPerBlock);
        Assert.Equal(0, largeSlicePool.AllocatedCount);
    }

    [Fact]
    public void RentAndReturn_RespectsMaxSlices_AndProvidesNonOverlappingMemory()
    {
        var pool = new PinnedSlabPool(sliceBytes: 64, maxSlices: 4, preAllocatedSlices: 2);
        var rented = new PooledSlab[4];

        for (int i = 0; i < 4; i++)
        {
            Assert.True(pool.TryRent(out PooledSlab? slab));
            Assert.NotNull(slab);
            Assert.Equal(1, slab.RefCount);
            slab.GetSpan(0, 64).Fill((byte)(i + 1));
            rented[i] = slab;
        }

        Assert.False(pool.TryRent(out PooledSlab? exhausted));
        Assert.Null(exhausted);
        Assert.Equal(4, pool.AllocatedCount);
        Assert.Equal(0, pool.FreeCount);

        for (int i = 0; i < 4; i++)
        {
            Span<byte> span = rented[i].GetSpan(0, 64);
            for (int j = 0; j < span.Length; j++)
            {
                Assert.Equal((byte)(i + 1), span[j]);
            }

            rented[i].Release();
        }

        Assert.Equal(4, pool.FreeCount);
    }

    [Fact]
    public void AsPinnedMemory_PinAndSetBuffer_AllocateZeroBytes()
    {
        var pool = new PinnedSlabPool(sliceBytes: 4_096, maxSlices: 4, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? slab));
        Assert.NotNull(slab);

        using var saea = new SocketAsyncEventArgs();

        // Warm up JIT and SAEA internal state before measuring allocations.
        for (int i = 0; i < 16; i++)
        {
            Memory<byte> warm = slab.AsPinnedMemory(0, 1_024);
            using var handle = warm.Pin();
            saea.SetBuffer(warm);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            Memory<byte> mem = slab.AsPinnedMemory((i & 1) * 1_024, 1_024);
            using var handle = mem.Pin();
            saea.SetBuffer(mem);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();
        saea.SetBuffer(Memory<byte>.Empty);
        slab.Release();

        Assert.Equal(0, after - before);
    }

    [Fact]
    public void PooledSlab_InvokesOwnerWakeupOnZeroAndPausedOne()
    {
        uint freedGen = 0;
        uint resumedGen = 0;
        int freedCount = 0;
        int resumedCount = 0;

        var slot = new ConnectionSlot(
            generation: 7,
            onSlabFreed: g =>
            {
                freedGen = g;
                freedCount++;
            },
            onResumeReceive: g =>
            {
                resumedGen = g;
                resumedCount++;
            });

        var pool = new PinnedSlabPool(sliceBytes: 256, maxSlices: 2, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? slab, ownerSlot: slot, ownerGeneration: 7));
        Assert.NotNull(slab);

        slab.AddRef();
        slot.IsReceivePaused = false;
        slab.Release();
        Assert.Equal(0, resumedCount);
        Assert.Equal(0, freedCount);

        slab.AddRef();
        slot.IsReceivePaused = true;
        slab.Release();
        Assert.Equal(1, resumedCount);
        Assert.Equal(7u, resumedGen);
        Assert.Equal(0, freedCount);

        slab.Release();
        Assert.Equal(1, freedCount);
        Assert.Equal(7u, freedGen);
        Assert.Equal(2, pool.AllocatedCount);
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public async Task ConcurrentRentAndRelease_ReturnsAllSlabsWithoutLoss()
    {
        var pool = new PinnedSlabPool(sliceBytes: 1_024, maxSlices: 64, preAllocatedSlices: 16);

        var tasks = new Task[8];
        for (int t = 0; t < tasks.Length; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 25_000; i++)
                {
                    if (pool.TryRent(out PooledSlab? slab))
                    {
                        slab!.AddRef();
                        slab.GetSpan(0, 16)[0] = (byte)i;
                        slab.Release();
                        slab.Release();
                    }
                }
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(tasks);

        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
        Assert.InRange(pool.AllocatedCount, 16, 64);
    }
}
