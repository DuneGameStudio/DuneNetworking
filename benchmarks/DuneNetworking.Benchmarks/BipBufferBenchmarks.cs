using BenchmarkDotNet.Attributes;
using DuneNetworking.Buffers;

namespace DuneNetworking.Benchmarks;

[MemoryDiagnoser]
public class BipBufferBenchmarks
{
    private const int BatchFrames = 1_000;
    private PinnedSlabPool _pool = null!;
    private PooledSlab _slab = null!;

    [GlobalSetup]
    public void Setup()
    {
        _pool = new PinnedSlabPool(131_072, maxSlices: 2, preAllocatedSlices: 1);
        _pool.TryRent(out _slab!);
    }

    [GlobalCleanup]
    public void Cleanup() => _slab.Release();

    [Benchmark(OperationsPerInvoke = BatchFrames)]
    public int ReserveCommitCoalesceDrain()
    {
        var bip = default(OutboundBipBuffer);
        bip.Initialize(_slab);

        int drained = 0;
        for (int i = 0; i < BatchFrames; i++)
        {
            if (!bip.TryReserve(64, out Span<byte> dest, out bool useB))
            {
                Memory<byte> chunk = bip.AcquireSendChunk();
                drained += chunk.Length;
                bip.CompleteSend(chunk.Length);
                bip.TryReserve(64, out dest, out useB);
            }

            dest[0] = (byte)i;
            bip.CommitWrite(34, useB);

            if ((i & 31) == 31 && bip.HasBufferedData)
            {
                Memory<byte> chunk = bip.AcquireSendChunk();
                drained += chunk.Length;
                bip.CompleteSend(chunk.Length);
            }
        }

        while (bip.HasBufferedData)
        {
            Memory<byte> chunk = bip.AcquireSendChunk();
            drained += chunk.Length;
            bip.CompleteSend(chunk.Length);
        }

        return drained;
    }
}
