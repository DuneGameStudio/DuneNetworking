using System.Buffers.Binary;
using DuneNetworking.Buffers;
using DuneNetworking.Framing;

namespace DuneNetworking.Tests.Framing;

public sealed class LengthPrefixFramerTests
{
    [Theory]
    [InlineData(LengthPrefixWidth.OneByte, 255, 1)]
    [InlineData(LengthPrefixWidth.OneByte, 255, 7)]
    [InlineData(LengthPrefixWidth.OneByte, 255, 4096)]
    [InlineData(LengthPrefixWidth.TwoBytes, 4096, 1)]
    [InlineData(LengthPrefixWidth.TwoBytes, 4096, 7)]
    [InlineData(LengthPrefixWidth.TwoBytes, 4096, 4096)]
    [InlineData(LengthPrefixWidth.FourBytes, 4096, 1)]
    [InlineData(LengthPrefixWidth.FourBytes, 4096, 7)]
    [InlineData(LengthPrefixWidth.FourBytes, 4096, 4096)]
    public void TrickleAndBatchFraming_AcrossAllHeaderWidths_ProducesExactMutablePayloads(
        LengthPrefixWidth width,
        int maxPayload,
        int chunkSize)
    {
        var framer = new LengthPrefixFramer(width, maxPayload);
        var rng = new Random(99);
        var expectedFrames = new List<byte[]>();
        var wire = new List<byte>();
        byte[] headerScratch = new byte[4];

        for (int i = 0; i < 50; i++)
        {
            int len = rng.Next(1, Math.Min(maxPayload, 300) + 1);
            var payload = new byte[len];
            rng.NextBytes(payload);
            expectedFrames.Add(payload);

            framer.WriteHeader(headerScratch, len);
            for (int h = 0; h < framer.HeaderSize; h++)
            {
                wire.Add(headerScratch[h]);
            }

            wire.AddRange(payload);
        }

        var pool = new PinnedSlabPool(sliceBytes: 8_192, maxSlices: 4, preAllocatedSlices: 2);
        Assert.True(pool.TryRent(out PooledSlab? initial));
        int outstanding = 1;

        var buffer = default(ReceiveSlabBuffer);
        buffer.Initialize(initial!, minReceiveTailBytes: 64);

        var received = new List<byte[]>();
        int cursor = 0;
        int requiredBytes = framer.HeaderSize;

        while (cursor < wire.Count)
        {
            Assert.True(buffer.TryPrepareWriteMemory(requiredBytes, pool, null, 1, 4, ref outstanding, out Memory<byte> dest));
            int toWrite = Math.Min(Math.Min(chunkSize, wire.Count - cursor), dest.Length);
            for (int i = 0; i < toWrite; i++)
            {
                dest.Span[i] = wire[cursor++];
            }

            buffer.AdvanceWrite(toWrite);

            while (true)
            {
                FrameParseStatus status = framer.TryReadFrame(ref buffer, out FrameLease lease, out requiredBytes);
                Assert.NotEqual(FrameParseStatus.ProtocolError, status);
                if (status == FrameParseStatus.NeedMoreData)
                {
                    break;
                }

                // Verify in-place mutation works cleanly before copying/releasing.
                byte firstOriginal = lease.Payload[0];
                lease.Payload[0] = (byte)(firstOriginal ^ 0xFF);
                Assert.Equal((byte)(firstOriginal ^ 0xFF), lease.Payload[0]);
                lease.Payload[0] = firstOriginal;

                received.Add(lease.Payload.ToArray());
                lease.Dispose();
            }
        }

        Assert.Equal(expectedFrames.Count, received.Count);
        for (int i = 0; i < expectedFrames.Count; i++)
        {
            Assert.Equal(expectedFrames[i], received[i]);
        }

        buffer.ReleaseCurrentSlab();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void FourByteHeader_HandlesPayloadLargerThan65535Bytes()
    {
        const int PayloadLen = 70_000;
        var framer = new LengthPrefixFramer(LengthPrefixWidth.FourBytes, 100_000);
        var pool = new PinnedSlabPool(sliceBytes: 131_072, maxSlices: 2, preAllocatedSlices: 1);
        Assert.True(pool.TryRent(out PooledSlab? slab));

        var buffer = default(ReceiveSlabBuffer);
        buffer.Initialize(slab!, minReceiveTailBytes: 1_024);

        Span<byte> target = slab!.GetSpan(0, 4 + PayloadLen);
        framer.WriteHeader(target, PayloadLen);
        for (int i = 0; i < PayloadLen; i++)
        {
            target[4 + i] = (byte)(i & 0xFF);
        }

        buffer.AdvanceWrite(4 + PayloadLen);
        FrameParseStatus status = framer.TryReadFrame(ref buffer, out FrameLease lease, out int requiredBytes);

        Assert.Equal(FrameParseStatus.FrameReady, status);
        Assert.Equal(0, requiredBytes);
        Assert.Equal(PayloadLen, lease.Length);
        Assert.Equal(0, lease.Payload[0]);
        Assert.Equal((byte)((PayloadLen - 1) & 0xFF), lease.Payload[PayloadLen - 1]);

        lease.Dispose();
        buffer.ReleaseCurrentSlab();
        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void ProtocolErrors_RejectZeroOverMaxAndNegativeFourByteOverflow()
    {
        var pool = new PinnedSlabPool(sliceBytes: 128, maxSlices: 4, preAllocatedSlices: 1);

        // Zero length on TwoBytes
        Assert.True(pool.TryRent(out PooledSlab? s1));
        var b1 = default(ReceiveSlabBuffer);
        b1.Initialize(s1!, minReceiveTailBytes: 8);
        BinaryPrimitives.WriteUInt16LittleEndian(s1!.GetSpan(0, 2), 0);
        b1.AdvanceWrite(2);
        var f2 = new LengthPrefixFramer(LengthPrefixWidth.TwoBytes, 64);
        Assert.Equal(FrameParseStatus.ProtocolError, f2.TryReadFrame(ref b1, out _, out _));
        b1.ReleaseCurrentSlab();

        // Exceeds MaxPayloadLength on TwoBytes
        Assert.True(pool.TryRent(out PooledSlab? s2));
        var b2 = default(ReceiveSlabBuffer);
        b2.Initialize(s2!, minReceiveTailBytes: 8);
        BinaryPrimitives.WriteUInt16LittleEndian(s2!.GetSpan(0, 2), 65);
        b2.AdvanceWrite(2);
        Assert.Equal(FrameParseStatus.ProtocolError, f2.TryReadFrame(ref b2, out _, out _));
        b2.ReleaseCurrentSlab();

        // 0xFFFF_FFFF (signed -1) on FourBytes must trigger ProtocolError
        Assert.True(pool.TryRent(out PooledSlab? s3));
        var b3 = default(ReceiveSlabBuffer);
        b3.Initialize(s3!, minReceiveTailBytes: 8);
        BinaryPrimitives.WriteUInt32LittleEndian(s3!.GetSpan(0, 4), uint.MaxValue);
        b3.AdvanceWrite(4);
        var f4 = new LengthPrefixFramer(LengthPrefixWidth.FourBytes, 120);
        Assert.Equal(FrameParseStatus.ProtocolError, f4.TryReadFrame(ref b3, out _, out _));
        b3.ReleaseCurrentSlab();

        Assert.Equal(pool.AllocatedCount, pool.FreeCount);
    }

    [Fact]
    public void SlowlorisClock_DoesNotResetDuringPartialTrickle_AndStampsOnNewPartialFrame()
    {
        long clock = 0;

        // First partial header byte arrives at t = 100 -> stamped.
        LengthPrefixFramer.UpdatePartialFrameClock(unreadBytes: 1, framesDeliveredInBatch: 0, nowTicks: 100, ref clock);
        Assert.Equal(100, clock);

        // Second header byte + first body byte arrive at t = 250 with 0 complete frames -> MUST NOT reset!
        LengthPrefixFramer.UpdatePartialFrameClock(unreadBytes: 3, framesDeliveredInBatch: 0, nowTicks: 250, ref clock);
        Assert.Equal(100, clock);

        // Frame 1 completes at t = 400 and leaves 2 partial bytes of Frame 2 -> resets to 400 for Frame 2.
        LengthPrefixFramer.UpdatePartialFrameClock(unreadBytes: 2, framesDeliveredInBatch: 1, nowTicks: 400, ref clock);
        Assert.Equal(400, clock);

        // Frame 2 completes cleanly leaving 0 unread bytes -> clock clears to 0.
        LengthPrefixFramer.UpdatePartialFrameClock(unreadBytes: 0, framesDeliveredInBatch: 1, nowTicks: 500, ref clock);
        Assert.Equal(0, clock);
    }
}
