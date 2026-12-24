using DuneNetworking.Buffers;

namespace DuneNetworking.Tests.Buffers;

public sealed class OutboundBipBufferTests
{
    [Fact]
    public void ReserveCommitRollbackAndSlackReclamation_WorkDeterministically()
    {
        var pool = new PinnedSlabPool(sliceBytes: 128, maxSlices: 2, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? slab));

        var bip = default(OutboundBipBuffer);
        bip.Initialize(slab!);

        // Reserve 100B, do NOT commit (rollback) -> zero state mutation.
        Assert.True(bip.TryReserve(100, out Span<byte> aborted, out bool useB1));
        Assert.False(useB1);
        Assert.Equal(100, aborted.Length);
        Assert.False(bip.HasBufferedData);
        Assert.Equal(0, bip.BufferedBytes);

        // Reserve 100B, commit only 12B -> remaining 88B slack reclaimed immediately.
        Assert.True(bip.TryReserve(100, out Span<byte> first, out bool useB2));
        Assert.False(useB2);
        for (int i = 0; i < 12; i++)
        {
            first[i] = (byte)(i + 1);
        }

        bip.CommitWrite(12, useB2);
        Assert.Equal(12, bip.BufferedBytes);

        // Second reserve of 116B fits right after offset 12 (12 + 116 == 128).
        Assert.True(bip.TryReserve(116, out Span<byte> second, out bool useB3));
        Assert.False(useB3);
        second[0] = 0xAA;
        second[1] = 0xBB;
        bip.CommitWrite(2, useB3);

        // Single coalesced chunk contains all 14 bytes.
        Memory<byte> chunk = bip.AcquireSendChunk();
        Assert.Equal(14, chunk.Length);
        Assert.Equal(1, chunk.Span[0]);
        Assert.Equal(12, chunk.Span[11]);
        Assert.Equal(0xAA, chunk.Span[12]);
        Assert.Equal(0xBB, chunk.Span[13]);

        bip.CompleteSend(14);
        Assert.False(bip.HasBufferedData);
        Assert.Equal(0, bip.BufferedBytes);

        bip.ReleaseSlab();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void RegionBWrapAndPromotion_PreservesExactOrder()
    {
        var pool = new PinnedSlabPool(sliceBytes: 64, maxSlices: 2, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? slab));

        var bip = default(OutboundBipBuffer);
        bip.Initialize(slab!);

        // Write 50B into Region A, partially send 40B -> Region A is [40..50).
        Assert.True(bip.TryReserve(50, out Span<byte> s1, out bool b1));
        Assert.False(b1);
        for (int i = 0; i < 50; i++)
        {
            s1[i] = (byte)i;
        }

        bip.CommitWrite(50, b1);
        Memory<byte> c1 = bip.AcquireSendChunk();
        Assert.Equal(50, c1.Length);
        bip.CompleteSend(40);
        Assert.Equal(10, bip.BufferedBytes);

        // Next write needs 30B: tail is only 14B, head [0..40) has 40B -> opens Region B!
        Assert.True(bip.TryReserve(30, out Span<byte> s2, out bool b2));
        Assert.True(b2);
        for (int i = 0; i < 30; i++)
        {
            s2[i] = (byte)(100 + i);
        }

        bip.CommitWrite(30, b2);
        Assert.Equal(40, bip.BufferedBytes);

        // BufferFull when neither tail (Region B active) nor Region B gap (40 - 30 = 10B) fits 11B.
        Assert.False(bip.TryReserve(11, out _, out _));

        // Drain remaining 10B of Region A -> Region B promotes automatically to Region A.
        Memory<byte> c2 = bip.AcquireSendChunk();
        Assert.Equal(10, c2.Length);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal((byte)(40 + i), c2.Span[i]);
        }

        bip.CompleteSend(10);

        Memory<byte> c3 = bip.AcquireSendChunk();
        Assert.Equal(30, c3.Length);
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal((byte)(100 + i), c3.Span[i]);
        }

        bip.CompleteSend(30);
        Assert.False(bip.HasBufferedData);

        bip.ReleaseSlab();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void RandomizedFuzz_500KOperations_MatchesReferenceQueueAndNeverOverwritesInFlight()
    {
        const int Capacity = 256;
        var pool = new PinnedSlabPool(sliceBytes: Capacity, maxSlices: 2, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? slab));

        var bip = default(OutboundBipBuffer);
        bip.Initialize(slab!);

        var rng = new Random(2026);
        var expected = new Queue<byte>();
        byte nextByte = 0;
        Memory<byte> inFlight = Memory<byte>.Empty;
        byte[]? inFlightSnapshot = null;

        for (int op = 0; op < 500_000; op++)
        {
            int action = rng.Next(100);

            if (action < 55)
            {
                // Attempt reserve + either rollback (15%) or commit partial/full bytes (85%).
                int maxBytes = rng.Next(1, 96);
                if (bip.TryReserve(maxBytes, out Span<byte> dest, out bool useB))
                {
                    if (rng.Next(100) >= 15)
                    {
                        int actual = rng.Next(1, maxBytes + 1);
                        for (int i = 0; i < actual; i++)
                        {
                            byte v = nextByte++;
                            dest[i] = v;
                            expected.Enqueue(v);
                        }

                        bip.CommitWrite(actual, useB);
                    }
                    else
                    {
                        // Scribble into reserved slice without committing to verify rollback safety.
                        dest.Fill(0xFF);
                    }
                }
            }
            else if (action < 80 && !bip.IsSendInFlight && bip.HasBufferedData)
            {
                inFlight = bip.AcquireSendChunk();
                Assert.True(inFlight.Length > 0);
                inFlightSnapshot = inFlight.ToArray();
            }
            else if (bip.IsSendInFlight)
            {
                // Prove bytes currently in flight were NEVER mutated by concurrent Region A/B writes or rollbacks.
                Assert.True(inFlight.Span.SequenceEqual(inFlightSnapshot!));

                int sent = rng.Next(1, inFlight.Length + 1);
                for (int i = 0; i < sent; i++)
                {
                    Assert.Equal(expected.Dequeue(), inFlight.Span[i]);
                }

                bip.CompleteSend(sent);
                inFlight = Memory<byte>.Empty;
                inFlightSnapshot = null;
            }

            Assert.Equal(expected.Count, bip.BufferedBytes);
        }

        // Drain everything remaining cleanly.
        if (bip.IsSendInFlight)
        {
            Assert.True(inFlight.Span.SequenceEqual(inFlightSnapshot!));
            for (int i = 0; i < inFlight.Length; i++)
            {
                Assert.Equal(expected.Dequeue(), inFlight.Span[i]);
            }

            bip.CompleteSend(inFlight.Length);
        }

        while (bip.HasBufferedData)
        {
            Memory<byte> tail = bip.AcquireSendChunk();
            for (int i = 0; i < tail.Length; i++)
            {
                Assert.Equal(expected.Dequeue(), tail.Span[i]);
            }

            bip.CompleteSend(tail.Length);
        }

        Assert.Empty(expected);
        Assert.Equal(0, bip.BufferedBytes);

        bip.ReleaseSlab();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }
}
