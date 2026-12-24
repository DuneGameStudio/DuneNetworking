using DuneNetworking.Buffers;
using DuneNetworking.Connections;

namespace DuneNetworking.Tests.Buffers;

public sealed class ReceiveSlabBufferTests
{
    [Fact]
    public void FastReset_WhenDrainedAndNoExternalLeases_ReusesSameSlabZeroPoolHits()
    {
        var pool = new PinnedSlabPool(sliceBytes: 256, maxSlices: 4, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? initial));
        int outstanding = 1;

        var buf = default(ReceiveSlabBuffer);
        buf.Initialize(initial!, minReceiveTailBytes: 32);

        buf.CurrentSlab!.GetSpan(0, 20).Fill(0x42);
        buf.AdvanceWrite(20);
        FrameLease lease = buf.LeaseFrame(headerBytes: 2, payloadBytes: 18);
        lease.Dispose();

        Assert.True(buf.TryPrepareWriteMemory(32, pool, null, 1, 4, ref outstanding, out Memory<byte> mem));
        Assert.Same(initial, buf.CurrentSlab);
        Assert.Equal(0, buf.ReadOffset);
        Assert.Equal(0, buf.WriteOffset);
        Assert.Equal(256, mem.Length);
        Assert.Equal(1, outstanding);

        buf.ReleaseCurrentSlab();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void WriteAheadAndRotation_PreservesHeldFrameLeases_AndReturnsOldSlabOnLastDispose()
    {
        int outstanding = 1;
        var slot = new ConnectionSlot(generation: 1, onSlabFreed: _ => Interlocked.Decrement(ref outstanding));
        var pool = new PinnedSlabPool(sliceBytes: 128, maxSlices: 8, preAllocatedSlices: 4);
        Assert.True(pool.TryRent(out PooledSlab? slab1, slot, 1));

        var buf = default(ReceiveSlabBuffer);
        buf.Initialize(slab1!, minReceiveTailBytes: 32);

        // Lease Frame 1 (2B header + 40B payload) and hold it across subsequent writes & rotation.
        for (int i = 0; i < 40; i++)
        {
            buf.CurrentSlab!.GetSpan(2 + i, 1)[0] = (byte)(i + 10);
        }

        buf.AdvanceWrite(42);
        FrameLease held1 = buf.LeaseFrame(2, 40);

        // Remaining space (86B >= 32B min tail) writes ahead in the same slab.
        Assert.True(buf.TryPrepareWriteMemory(42, pool, slot, 1, 4, ref outstanding, out Memory<byte> mem2));
        Assert.Same(slab1, buf.CurrentSlab);
        Assert.Equal(42, buf.WriteOffset);
        Assert.Equal(86, mem2.Length);

        // Write Frame 2 (60B) + 10B partial tail of Frame 3 -> writeOffset = 112 (tail = 16 < 32).
        for (int i = 0; i < 58; i++)
        {
            mem2.Span[2 + i] = (byte)(i + 100);
        }

        for (int i = 0; i < 10; i++)
        {
            mem2.Span[60 + i] = (byte)(0xE0 + i);
        }

        buf.AdvanceWrite(70);
        FrameLease held2 = buf.LeaseFrame(2, 58);
        Assert.Equal(10, buf.UnreadBytes);

        // Because held1 & held2 still reference slab1, preparing next write rotates to a fresh slab
        // and copies only the 10-byte partial tail.
        Assert.True(buf.TryPrepareWriteMemory(40, pool, slot, 1, 4, ref outstanding, out Memory<byte> mem3));
        Assert.NotSame(slab1, buf.CurrentSlab);
        Assert.Equal(2, outstanding);
        Assert.Equal(0, buf.ReadOffset);
        Assert.Equal(10, buf.WriteOffset);
        Assert.Equal(118, mem3.Length);

        // Verify partial tail bytes arrived intact at offset 0 of the new slab.
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal((byte)(0xE0 + i), buf.ReadableSpan[i]);
        }

        // Verify both held leases in slab1 are completely untouched.
        for (int i = 0; i < 40; i++)
        {
            Assert.Equal((byte)(i + 10), held1.Payload[i]);
        }

        for (int i = 0; i < 58; i++)
        {
            Assert.Equal((byte)(i + 100), held2.Payload[i]);
        }

        // Disposing held1 leaves held2 keeping slab1 alive; disposing held2 returns slab1 to pool.
        held1.Dispose();
        Assert.Equal(2, outstanding);
        held2.Dispose();
        Assert.Equal(1, outstanding);

        buf.ReleaseCurrentSlab();
        Assert.Equal(0, outstanding);
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void MaxInFlightReceiveSlabsCap_PausesRotationUntilLeaseDisposed()
    {
        int outstanding = 1;
        var slot = new ConnectionSlot(generation: 1, onSlabFreed: _ => Interlocked.Decrement(ref outstanding));
        var pool = new PinnedSlabPool(sliceBytes: 64, maxSlices: 8, preAllocatedSlices: 4);
        Assert.True(pool.TryRent(out PooledSlab? initial, slot, 1));

        var buf = default(ReceiveSlabBuffer);
        buf.Initialize(initial!, minReceiveTailBytes: 16);

        buf.AdvanceWrite(56);
        FrameLease lease1 = buf.LeaseFrame(2, 54);

        // Cap = 2: first rotation succeeds (outstanding 1 -> 2).
        Assert.True(buf.TryPrepareWriteMemory(32, pool, slot, 1, maxInFlightReceiveSlabs: 2, ref outstanding, out _));
        Assert.Equal(2, outstanding);

        buf.AdvanceWrite(56);
        FrameLease lease2 = buf.LeaseFrame(2, 54);

        // Cap = 2: second rotation hits cap -> returns false cleanly.
        Assert.False(buf.TryPrepareWriteMemory(32, pool, slot, 1, maxInFlightReceiveSlabs: 2, ref outstanding, out Memory<byte> blocked));
        Assert.True(blocked.IsEmpty);
        Assert.Equal(2, outstanding);

        // Disposing lease1 frees slab 1 -> outstanding drops to 1 -> rotation now succeeds!
        lease1.Dispose();
        Assert.Equal(1, outstanding);

        Assert.True(buf.TryPrepareWriteMemory(32, pool, slot, 1, maxInFlightReceiveSlabs: 2, ref outstanding, out Memory<byte> resumed));
        Assert.True(resumed.Length > 0);
        Assert.Equal(2, outstanding);

        lease2.Dispose();
        buf.ReleaseCurrentSlab();
        Assert.Equal(0, outstanding);
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void RandomizedLeaseCompactionAndRotation_100KIterations_NeverCorruptsOrLeaks()
    {
        const int SlabSize = 512;
        const int HeaderSize = 2;
        const int MaxPayload = 200;
        const int MaxInFlight = 8;

        int outstanding = 1;
        var slot = new ConnectionSlot(generation: 1, onSlabFreed: _ => Interlocked.Decrement(ref outstanding));
        var pool = new PinnedSlabPool(sliceBytes: SlabSize, maxSlices: 32, preAllocatedSlices: 8);
        Assert.True(pool.TryRent(out PooledSlab? initial, slot, 1));

        var buf = default(ReceiveSlabBuffer);
        buf.Initialize(initial!, minReceiveTailBytes: 32);

        var rng = new Random(1337);
        var held = new Queue<(FrameLease Lease, byte[] Expected)>();
        var pendingStream = new List<byte>();
        var expectedFrameSizes = new Queue<(int PayloadLen, byte[] Expected)>();

        for (int step = 0; step < 100_000; step++)
        {
            if (pendingStream.Count < 400)
            {
                int payloadLen = rng.Next(1, MaxPayload + 1);
                var payload = new byte[payloadLen];
                for (int i = 0; i < payloadLen; i++)
                {
                    payload[i] = (byte)((step + i * 31) & 0xFF);
                }

                pendingStream.Add((byte)(payloadLen & 0xFF));
                pendingStream.Add((byte)(payloadLen >> 8));
                pendingStream.AddRange(payload);
                expectedFrameSizes.Enqueue((payloadLen, payload));
            }

            // Prepare write memory for the current frame's requirement.
            int reqBytes = HeaderSize;
            if (buf.UnreadBytes >= HeaderSize)
            {
                Span<byte> r = buf.ReadableSpan;
                reqBytes = HeaderSize + (r[0] | (r[1] << 8));
            }

            Memory<byte> writeMem;
            while (!buf.TryPrepareWriteMemory(reqBytes, pool, slot, 1, MaxInFlight, ref outstanding, out writeMem))
            {
                Assert.True(held.Count > 0);
                DrainOneHeld(held);
            }

            Assert.True(writeMem.Length > 0);

            int toCopy = Math.Min(writeMem.Length, rng.Next(1, Math.Min(pendingStream.Count, 128) + 1));
            for (int i = 0; i < toCopy; i++)
            {
                writeMem.Span[i] = pendingStream[i];
            }

            pendingStream.RemoveRange(0, toCopy);
            buf.AdvanceWrite(toCopy);

            // Extract all complete frames.
            while (buf.UnreadBytes >= HeaderSize)
            {
                Span<byte> r = buf.ReadableSpan;
                int len = r[0] | (r[1] << 8);
                if (buf.UnreadBytes < HeaderSize + len)
                {
                    break;
                }

                (int expectedLen, byte[] expectedBytes) = expectedFrameSizes.Dequeue();
                Assert.Equal(expectedLen, len);

                FrameLease lease = buf.LeaseFrame(HeaderSize, len);
                held.Enqueue((lease, expectedBytes));
            }

            // Randomly release some held leases to exercise mixed fast-reset, compaction, and rotation.
            int releaseBudget = rng.Next(0, held.Count + 1);
            for (int i = 0; i < releaseBudget && held.Count > 0; i++)
            {
                DrainOneHeld(held);
            }
        }

        while (held.Count > 0)
        {
            DrainOneHeld(held);
        }

        buf.ReleaseCurrentSlab();
        Assert.Equal(0, outstanding);
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    private static void DrainOneHeld(Queue<(FrameLease Lease, byte[] Expected)> held)
    {
        (FrameLease lease, byte[] expected) = held.Dequeue();
        Assert.True(lease.Payload.SequenceEqual(expected));
        lease.Dispose();
    }
}
