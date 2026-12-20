using System;
using System.Threading;
using System.Threading.Tasks;
using DuneTransport.BufferManager;
using Xunit;

namespace DuneTransport.Tests
{
    public class SegmentedBufferTests
    {
        [Fact]
        public void SegmentedBuffer_Construction_DefaultValues()
        {
            var buf = new SegmentedBuffer();
            Assert.Equal(8192 / 32, buf.SegmentSize);
            Assert.Equal(32, buf.SegmentCount);
            Assert.Equal(32, buf.FreeCount);
        }

        [Fact]
        public void SegmentedBuffer_Construction_ZeroSegmentCount_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SegmentedBuffer(1024, 0));
        }

        [Fact]
        public void SegmentedBuffer_Construction_NegativeArrayLength_Throws()
        {
            Assert.Throws<ArgumentException>(() => new SegmentedBuffer(-100, 4));
        }

        [Fact]
        public void SegmentedBuffer_Construction_ArrayLengthLessThanCount_Throws()
        {
            Assert.Throws<ArgumentException>(() => new SegmentedBuffer(2, 4));
        }

        [Fact]
        public void SegmentedBuffer_Construction_CustomValues()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.Equal(256, buf.SegmentSize);
            Assert.Equal(4, buf.SegmentCount);
            Assert.Equal(4, buf.FreeCount);
        }

        [Fact]
        public void SegmentedBuffer_TryReserveSegment_Success()
        {
            var buf = new SegmentedBuffer(1024, 4);
            bool result = buf.TryReserveSegment(out var segment);

            Assert.True(result);
            Assert.True(segment.SegmentIndex >= 1);
            Assert.True(segment.SegmentIndex <= 4);
            Assert.Equal(256, segment.Memory.Length);
            Assert.Equal(3, buf.FreeCount);
        }

        [Fact]
        public void SegmentedBuffer_TryReserveSegment_AllSegments()
        {
            var buf = new SegmentedBuffer(1024, 4);
            var segments = new Segment[4];

            for (int i = 0; i < 4; i++)
            {
                Assert.True(buf.TryReserveSegment(out segments[i]));
                Assert.Equal(3 - i, buf.FreeCount);
            }
            Assert.Equal(0, buf.FreeCount);
        }

        [Fact]
        public void SegmentedBuffer_TryReserveSegment_PoolExhausted()
        {
            var buf = new SegmentedBuffer(1024, 4);

            for (int i = 0; i < 4; i++)
                buf.TryReserveSegment(out _);

            Assert.False(buf.TryReserveSegment(out var segment));
            Assert.Equal(0, segment.SegmentIndex);
        }

        [Fact]
        public void SegmentedBuffer_ReleaseMemory_NormalRelease()
        {
            var buf = new SegmentedBuffer(1024, 4);
            buf.TryReserveSegment(out var segment);
            Assert.Equal(3, buf.FreeCount);

            buf.ReleaseMemory(segment.SegmentIndex);
            Assert.Equal(4, buf.FreeCount);
        }

        [Fact]
        public void SegmentedBuffer_ReleaseMemory_Idempotent()
        {
            var buf = new SegmentedBuffer(1024, 4);
            buf.TryReserveSegment(out var segment);
            buf.ReleaseMemory(segment.SegmentIndex);
            Assert.Equal(4, buf.FreeCount);

            buf.ReleaseMemory(segment.SegmentIndex);
            Assert.Equal(4, buf.FreeCount);
        }

        [Fact]
        public void SegmentedBuffer_ReleaseMemory_OutOfRange_Zero()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.Throws<ArgumentOutOfRangeException>(() => buf.ReleaseMemory(0));
        }

        [Fact]
        public void SegmentedBuffer_ReleaseMemory_OutOfRange_NPlus1()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.Throws<ArgumentOutOfRangeException>(() => buf.ReleaseMemory(5));
        }

        [Fact]
        public void SegmentedBuffer_ReleaseMemory_ViaSegmentCallback()
        {
            var buf = new SegmentedBuffer(1024, 4);
            buf.TryReserveSegment(out var segment);
            Assert.Equal(3, buf.FreeCount);

            segment.Release();
            Assert.Equal(4, buf.FreeCount);
        }

        [Fact]
        public void Segment_TryGetMemory_ValidLength_ReturnsViewFromSlotStart()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.True(buf.TryReserveSegment(out var seg));

            Assert.True(seg.TryGetMemory(100, out var mem));
            Assert.Equal(100, mem.Length);

            mem.Span[0] = 0xAB;
            Assert.Equal(0xAB, seg.Memory.Span[0]);
        }

        [Fact]
        public void Segment_TryGetMemory_FullSegmentSize_ReturnsWholeSlot()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.True(buf.TryReserveSegment(out var seg));

            Assert.True(seg.TryGetMemory(256, out var mem));
            Assert.Equal(256, mem.Length);
        }

        [Fact]
        public void Segment_TryGetMemory_ExceedsSegmentSize_False()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.True(buf.TryReserveSegment(out var seg));

            Assert.False(seg.TryGetMemory(257, out _));
        }

        [Fact]
        public void Segment_TryGetMemory_ZeroLength_ReturnsEmpty()
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.True(buf.TryReserveSegment(out var seg));

            Assert.True(seg.TryGetMemory(0, out var mem));
            Assert.Equal(0, mem.Length);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(-100)]
        public void Segment_TryGetMemory_NegativeLength_False(int length)
        {
            var buf = new SegmentedBuffer(1024, 4);
            Assert.True(buf.TryReserveSegment(out var seg));

            Assert.False(seg.TryGetMemory(length, out _));
        }

        [Fact]
        public void SegmentedBuffer_ReleaseAndReserve_Cycle()
        {
            var buf = new SegmentedBuffer(1024, 4);
            buf.TryReserveSegment(out var seg1);
            int idx = seg1.SegmentIndex;
            buf.ReleaseMemory(idx);
            Assert.Equal(4, buf.FreeCount);

            Assert.True(buf.TryReserveSegment(out var seg2));
            Assert.Equal(3, buf.FreeCount);
        }

        /// <summary>
        /// Hammering reserve/release from eight threads must never hand the same
        /// slot to two holders, and must leave the pool whole.
        /// </summary>
        /// <remarks>
        /// Counting free segments at the end cannot see a double-allocation (a slot
        /// leased twice still comes back once), so the threads declare what they
        /// hold: a slot that is already claimed by someone else when it is handed
        /// to a second holder is the violation. The claim is dropped BEFORE the
        /// release so a legitimate recycle never looks like a clash.
        /// </remarks>
        [Fact]
        public void SegmentedBuffer_ConcurrentReserveRelease_NoDoubleAllocate()
        {
            var buf = new SegmentedBuffer(8192, 32);
            int numThreads = 8;
            int opsPerThread = 200;
            var barrier = new Barrier(numThreads);
            var held = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
            int clashes = 0;
            int successfulReserves = 0;

            Parallel.For(0, numThreads, worker =>
            {
                barrier.SignalAndWait();
                for (int i = 0; i < opsPerThread; i++)
                {
                    if (!buf.TryReserveSegment(out var seg)) continue;
                    Interlocked.Increment(ref successfulReserves);

                    if (!held.TryAdd(seg.SegmentIndex, 0))
                        Interlocked.Increment(ref clashes);

                    held.TryRemove(seg.SegmentIndex, out _);
                    buf.ReleaseMemory(seg.SegmentIndex);
                }
            });

            Assert.Equal(0, clashes);
            Assert.True(successfulReserves > 0, "the hammer never got a segment — nothing was tested");
            Assert.Equal(32, buf.FreeCount);
        }

        /// <summary>
        /// Verifies that concurrent release of the same segment from multiple threads
        /// is handled correctly (idempotent release via Interlocked.Exchange).
        /// </summary>
        [Fact]
        public async Task SegmentedBuffer_ConcurrentDoubleRelease_SameSegment()
        {
            var buf = new SegmentedBuffer(1024, 32);
            Assert.True(buf.TryReserveSegment(out var seg));

            int numThreads = 8;
            var tasks = new System.Collections.Generic.List<System.Threading.Tasks.Task>();

            var faults = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            for (int i = 0; i < numThreads; i++)
            {
                tasks.Add(System.Threading.Tasks.Task.Run(() =>
                {
                    try { buf.ReleaseMemory(seg.SegmentIndex); }
                    catch (Exception e) { faults.Enqueue(e); }
                }));
            }

            var all = System.Threading.Tasks.Task.WhenAll(tasks);
            var winner = await System.Threading.Tasks.Task.WhenAny(all, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.True(winner == all, "concurrent releases did not finish — the release path deadlocked");
            Assert.Empty(faults);
            Assert.Equal(32, buf.FreeCount);
        }



        [Fact]
        public void ReservingAndReleasing_AllocatesNothing()
        {
            var pool = new SegmentedBuffer(256 * 32, 32);

            for (int i = 0; i < 20_000; i++) {
                if (pool.TryReserveSegment(out var warm)) warm.Release();
            }

            const int cycles = 200_000;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < cycles; i++) {
                Assert.True(pool.TryReserveSegment(out var segment), "the pool drained: a release did not return its slot");
                segment.Release();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated <= 4096,
                $"reserving and releasing {cycles:N0} segments allocated {allocated:N0} bytes "
                + $"({allocated / (double)cycles:F1} per rental). The reservation path must hand out "
                + "the pool's single shared release callback — a per-rental delegate is a fresh "
                + "object on every packet sent and every frame received.");
        }

        [Fact]
        public void EveryRental_CarriesThePoolsOneCallback()
        {
            var pool = new SegmentedBuffer(64 * 8, 8);

            Assert.True(pool.TryReserveSegment(out var first));
            Assert.True(pool.TryReserveSegment(out var second));
            Assert.NotNull(first.ReleaseMemoryCallback);
            Assert.True(ReferenceEquals(first.ReleaseMemoryCallback, second.ReleaseMemoryCallback),
                "two segments from one pool carry different release callbacks — the callback is "
                + "being built per rental again");

            var other = new SegmentedBuffer(64 * 8, 8);
            Assert.True(other.TryReserveSegment(out var foreign));
            Assert.False(ReferenceEquals(first.ReleaseMemoryCallback, foreign.ReleaseMemoryCallback),
                "two pools share one release callback: a segment would return to the wrong pool");

            first.Release();
            second.Release();
            foreign.Release();
        }

        [Fact]
        public void ARentedSegment_CarriesNoPerRentalStateBeyondItsIndex()
        {
            var pool = new SegmentedBuffer(256 * 32, 32);
            Assert.True(pool.TryReserveSegment(out var segment));

            Assert.Equal(1, segment.SegmentIndex);
            Assert.Equal(256, segment.Memory.Length);
            Assert.NotNull(segment.ReleaseMemoryCallback);
            segment.Release();
        }
    }
}
