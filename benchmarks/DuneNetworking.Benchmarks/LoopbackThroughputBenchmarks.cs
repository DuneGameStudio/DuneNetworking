using System.Buffers.Binary;
using System.Net;
using BenchmarkDotNet.Attributes;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Benchmarks;

[MemoryDiagnoser]
public class LoopbackThroughputBenchmarks : IDisposable
{
    private const int RoundTrips = 1_000;

    private NetworkHost _serverHost = null!;
    private NetworkHost _clientHost = null!;
    private ConnectionHandle _clientHandle;
    private ClientCallbacks _clientCallbacks = null!;

    private ref struct PingWriter : IFrameWriter
    {
        public long Value;

        public int Write(scoped Span<byte> destination)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination, Value);
            return 8;
        }
    }

    private sealed class EchoCallbacks : ITransportCallbacks
    {
        public NetworkHost? Host;
        public void OnConnected(ConnectionContext ctx) { }
        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            Host!.TrySend(ctx.Handle, lease.Payload);
            lease.Dispose();
        }
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }

    private sealed class ClientCallbacks : ITransportCallbacks, IDisposable
    {
        private readonly AutoResetEvent _signal = new(false);

        public void WaitOne() => _signal.WaitOne();
        public void OnConnected(ConnectionContext ctx) { }
        public void OnFrame(ConnectionContext ctx, FrameLease lease)
        {
            lease.Dispose();
            _signal.Set();
        }
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) => _signal.Set();
        public void Dispose() => _signal.Dispose();
    }

    [GlobalSetup]
    public void Setup()
    {
        var serverCallbacks = new EchoCallbacks();
        _serverHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 2,
            ReaperInterval = TimeSpan.Zero,
        }, serverCallbacks);
        serverCallbacks.Host = _serverHost;

        TcpServerListener listener = _serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        _clientCallbacks = new ClientCallbacks();
        _clientHost = new NetworkHost(new NetworkHostOptions
        {
            MaxConnections = 4,
            PreAllocatedConnections = 2,
            ReaperInterval = TimeSpan.Zero,
        }, _clientCallbacks);

        ConnectResult res = _clientHost.ConnectAsync(listener.BoundEndPoint, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        if (!res.IsSuccess)
        {
            throw new InvalidOperationException($"Connect failed: {res.SocketError}");
        }

        _clientHandle = res.Handle;
    }

    [GlobalCleanup]
    public void Cleanup() => Dispose();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clientHost?.Dispose();
            _serverHost?.Dispose();
            _clientCallbacks?.Dispose();
        }
    }

    [Benchmark(OperationsPerInvoke = RoundTrips)]
    public void LoopbackPingPong8Bytes()
    {
        for (int i = 0; i < RoundTrips; i++)
        {
            var writer = new PingWriter { Value = i };
            _clientHost.TrySend(_clientHandle, 8, ref writer);
            _clientCallbacks.WaitOne();
        }
    }
}
