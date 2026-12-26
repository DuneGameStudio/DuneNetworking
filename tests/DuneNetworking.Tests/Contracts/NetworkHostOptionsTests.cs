using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using DuneNetworking.Buffers;
using DuneNetworking.Connections;

namespace DuneNetworking.Tests.Contracts;

public sealed class NetworkHostOptionsTests
{
    private ref struct RefStructTestWriter : IFrameWriter
    {
        public byte FillByte;

        public int Write(scoped Span<byte> destination)
        {
            destination[0] = FillByte;
            return 1;
        }
    }

    private static int InvokeWriter<TWriter>(ref TWriter writer, scoped Span<byte> destination)
        where TWriter : IFrameWriter, allows ref struct
    {
        return writer.Write(destination);
    }

    [Fact]
    public void Defaults_ResolveToExpectedSpecValues()
    {
        var resolved = new NetworkHostOptions().ValidateAndNormalize();

        Assert.Equal(4_096, resolved.MaxConnections);
        Assert.Equal(256, resolved.PreAllocatedConnections);
        Assert.Equal(LengthPrefixWidth.TwoBytes, resolved.HeaderWidth);
        Assert.Equal(2, resolved.HeaderSize);
        Assert.Equal(65_535, resolved.MaxPayloadLength);
        Assert.Equal(131_072, resolved.ReceiveBufferBytes);
        Assert.Equal(131_072, resolved.SendBufferBytes);
        Assert.Equal(4_096, resolved.MinReceiveTailBytes);
        Assert.Equal(16, resolved.MaxInFlightReceiveSlabs);
        Assert.Equal(16, resolved.InlineCompletionsBudget);
        Assert.True(resolved.TcpNoDelay);
        Assert.Equal(0, resolved.SocketReceiveBufferBytes);
        Assert.Equal(0, resolved.SocketSendBufferBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(250), resolved.ReaperInterval);
        Assert.Equal(TimeSpan.FromSeconds(5), resolved.PartialFrameTimeout);
        Assert.Equal(TimeSpan.Zero, resolved.IdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), resolved.FlushCloseTimeout);
    }

    [Fact]
    public void DerivedDefaults_AdjustWhenParentOptionsChange()
    {
        var smallMax = new NetworkHostOptions { MaxConnections = 32 }.ValidateAndNormalize();
        Assert.Equal(32, smallMax.PreAllocatedConnections);

        var oneByte = new NetworkHostOptions { HeaderWidth = LengthPrefixWidth.OneByte }.ValidateAndNormalize();
        Assert.Equal(1, oneByte.HeaderSize);
        Assert.Equal(255, oneByte.MaxPayloadLength);

        var compactBuf = new NetworkHostOptions
        {
            ReceiveBufferBytes = 8_192,
            SendBufferBytes = 8_192,
        }.ValidateAndNormalize();
        Assert.Equal(8_190, compactBuf.MaxPayloadLength);
        Assert.Equal(2_048, compactBuf.MinReceiveTailBytes);

        var largeFourByte = new NetworkHostOptions
        {
            HeaderWidth = LengthPrefixWidth.FourBytes,
            ReceiveBufferBytes = 262_144,
            SendBufferBytes = 262_144,
            MaxPayloadLength = 100_000,
        }.ValidateAndNormalize();
        Assert.Equal(4, largeFourByte.HeaderSize);
        Assert.Equal(100_000, largeFourByte.MaxPayloadLength);
    }

    [Fact]
    public void InvalidOptions_ThrowArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { MaxConnections = 0 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { MaxConnections = 10, PreAllocatedConnections = 11 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { PreAllocatedConnections = -1 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { HeaderWidth = (LengthPrefixWidth)3 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { HeaderWidth = LengthPrefixWidth.OneByte, MaxPayloadLength = 256 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { HeaderWidth = LengthPrefixWidth.TwoBytes, MaxPayloadLength = 65_536 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { MaxPayloadLength = 0 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { ReceiveBufferBytes = 1024, MaxPayloadLength = 1023 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { SendBufferBytes = 1024, MaxPayloadLength = 1023 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { ReceiveBufferBytes = NetworkHostOptions.MaxBufferBytes + 1 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { SendBufferBytes = NetworkHostOptions.MaxBufferBytes + 1 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { MinReceiveTailBytes = 1 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { ReceiveBufferBytes = 131_072, MinReceiveTailBytes = 65_537 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { MaxInFlightReceiveSlabs = 0 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { InlineCompletionsBudget = 0 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { InlineCompletionsBudget = 257 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { SocketReceiveBufferBytes = -1 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { SocketSendBufferBytes = -1 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { ReaperInterval = TimeSpan.FromMilliseconds(-1) }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { ReaperInterval = TimeSpan.FromMilliseconds(uint.MaxValue) }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { ReaperInterval = TimeSpan.MaxValue }.ValidateAndNormalize());
        Assert.Equal(
            TimeSpan.FromMilliseconds(uint.MaxValue - 1L),
            new NetworkHostOptions { ReaperInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1L) }.ValidateAndNormalize().ReaperInterval);
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { PartialFrameTimeout = TimeSpan.FromMilliseconds(-1) }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { IdleTimeout = TimeSpan.FromMilliseconds(-1) }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkHostOptions { FlushCloseTimeout = TimeSpan.Zero }.ValidateAndNormalize());
    }

    [Fact]
    public void ListenerOptions_ValidateDefaultsAndBounds()
    {
        var resolved = new ListenerOptions().ValidateAndNormalize();
        Assert.Equal(2_048, resolved.Backlog);
        Assert.InRange(resolved.AcceptConcurrency, 2, 8);
        Assert.True(resolved.DualMode);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ListenerOptions { Backlog = 0 }.ValidateAndNormalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ListenerOptions { AcceptConcurrency = 0 }.ValidateAndNormalize());
    }

    [Fact]
    public void ConnectionHandle_And_ConnectResult_ContractsHold()
    {
        Assert.Equal(8, Unsafe.SizeOf<ConnectionHandle>());
        Assert.False(ConnectionHandle.Invalid.IsValid);
        Assert.Equal(0u, ConnectionHandle.Invalid.Generation);

        var handle = new ConnectionHandle(7, 42);
        Assert.True(handle.IsValid);

        var ok = new ConnectResult(handle, SocketError.Success);
        Assert.True(ok.IsSuccess);

        var failed = new ConnectResult(ConnectionHandle.Invalid, SocketError.TimedOut, TimedOut: true);
        Assert.False(failed.IsSuccess);
        Assert.True(failed.TimedOut);
    }

    [Fact]
    public void ConnectionContext_TagIsMutableOnReadonlyStruct_AndRespectsGeneration()
    {
        var slot = new ConnectionSlot(generation: 3);
        var handle = new ConnectionHandle(0, 3);
        var endpoint = new IPEndPoint(IPAddress.Loopback, 9000);
        var ctx = new ConnectionContext(slot, handle, endpoint);

        Assert.Equal(handle, ctx.Handle);
        Assert.Equal(endpoint, ctx.RemoteEndPoint);
        Assert.Null(ctx.Tag);

        var payload = new object();
        ctx.Tag = payload;
        Assert.Same(payload, ctx.Tag);

        slot.AdvanceGeneration();
        Assert.Null(ctx.Tag);

        ctx.Tag = new object();
        Assert.Null(ctx.Tag);

        ConnectionContext empty = default;
        Assert.Null(empty.Tag);
    }

    [Fact]
    public void FrameLease_SupportsInPlaceMutation_AndIdempotentDispose()
    {
        Assert.Equal(16, Unsafe.SizeOf<FrameLease>());

        int releaseCount = 0;
        var backing = new byte[64];
        var slab = new PooledSlab(backing, baseOffset: 8, capacity: 32, onReleased: () => releaseCount++);
        var lease = new FrameLease(slab, offset: 4, length: 6);

        Assert.False(lease.IsEmpty);
        Assert.Equal(6, lease.Length);

        lease.Payload[0] = 0xAB;
        lease.Payload[5] = 0xCD;
        Assert.Equal(0xAB, backing[12]);
        Assert.Equal(0xCD, backing[17]);

        lease.Dispose();
        lease.Dispose();
        Assert.Equal(1, releaseCount);
        Assert.True(lease.IsEmpty);
        Assert.True(lease.Payload.IsEmpty);
    }

    [Fact]
    public void IFrameWriter_AcceptsRefStructViaAllowsRefStruct()
    {
        Span<byte> buffer = stackalloc byte[4];
        var writer = new RefStructTestWriter { FillByte = 0x5A };

        int written = InvokeWriter(ref writer, buffer);

        Assert.Equal(1, written);
        Assert.Equal(0x5A, buffer[0]);
    }
}
