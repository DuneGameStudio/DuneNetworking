using BenchmarkDotNet.Attributes;
using DuneNetworking.Buffers;
using DuneNetworking.Framing;

namespace DuneNetworking.Benchmarks;

[MemoryDiagnoser]
public class FramerBenchmarks
{
    private const int FramesPerBatch = 1_000;
    private const int PayloadBytes = 32;

    private PinnedSlabPool _pool = null!;
    private PooledSlab _slab = null!;
    private byte[] _wireOne = null!;
    private byte[] _wireTwo = null!;
    private byte[] _wireFour = null!;
    private LengthPrefixFramer _framerOne;
    private LengthPrefixFramer _framerTwo;
    private LengthPrefixFramer _framerFour;

    [GlobalSetup]
    public void Setup()
    {
        _pool = new PinnedSlabPool(65_536, maxSlices: 4, preAllocatedSlices: 1);
        _pool.TryRent(out _slab!);

        _framerOne = new LengthPrefixFramer(LengthPrefixWidth.OneByte, 255);
        _framerTwo = new LengthPrefixFramer(LengthPrefixWidth.TwoBytes, 65_535);
        _framerFour = new LengthPrefixFramer(LengthPrefixWidth.FourBytes, 65_532);

        _wireOne = BuildWire(_framerOne);
        _wireTwo = BuildWire(_framerTwo);
        _wireFour = BuildWire(_framerFour);
    }

    [GlobalCleanup]
    public void Cleanup() => _slab.Release();

    [Benchmark(OperationsPerInvoke = FramesPerBatch)]
    public int ParseOneByteHeader() => RunBatch(_framerOne, _wireOne);

    [Benchmark(Baseline = true, OperationsPerInvoke = FramesPerBatch)]
    public int ParseTwoByteHeader() => RunBatch(_framerTwo, _wireTwo);

    [Benchmark(OperationsPerInvoke = FramesPerBatch)]
    public int ParseFourByteHeader() => RunBatch(_framerFour, _wireFour);

    private int RunBatch(LengthPrefixFramer framer, byte[] wire)
    {
        var buffer = default(ReceiveSlabBuffer);
        buffer.Initialize(_slab, minReceiveTailBytes: 1_024);
        wire.CopyTo(_slab.GetSpan(0, wire.Length));
        buffer.AdvanceWrite(wire.Length);

        int sum = 0;
        while (framer.TryReadFrame(ref buffer, out FrameLease lease, out _) == FrameParseStatus.FrameReady)
        {
            sum += lease.Payload[0];
            lease.Dispose();
        }

        return sum;
    }

    private static byte[] BuildWire(LengthPrefixFramer framer)
    {
        int stride = framer.HeaderSize + PayloadBytes;
        byte[] wire = new byte[FramesPerBatch * stride];
        for (int i = 0; i < FramesPerBatch; i++)
        {
            int offset = i * stride;
            framer.WriteHeader(wire.AsSpan(offset, framer.HeaderSize), PayloadBytes);
            wire[offset + framer.HeaderSize] = (byte)(i & 0xFF);
        }

        return wire;
    }
}
