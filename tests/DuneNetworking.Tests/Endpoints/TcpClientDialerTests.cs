using System.Net;
using System.Net.Sockets;
using DuneNetworking.Endpoints;

namespace DuneNetworking.Tests.Endpoints;

public sealed class TcpClientDialerTests
{
    private sealed class TagCapturingCallbacks : ITransportCallbacks
    {
        public object? TagSeenInOnConnected;
        public readonly TaskCompletionSource ConnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnConnected(ConnectionContext ctx)
        {
            TagSeenInOnConnected = ctx.Tag;
            ConnectedTcs.TrySetResult();
        }

        public void OnFrame(ConnectionContext ctx, FrameLease lease) => lease.Dispose();
        public void OnDisconnected(ConnectionContext ctx, DisconnectReason reason) { }
    }

    [Fact]
    public async Task ConnectAsync_SupportsIpLiteralDnsEndPoint_AndForwardsInitialTag()
    {
        var serverCallbacks = new TagCapturingCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, serverCallbacks);
        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        var clientCallbacks = new TagCapturingCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, clientCallbacks);

        var expectedTag = new object();
        ConnectResult res = await clientHost.ConnectAsync(
            new DnsEndPoint("127.0.0.1", listener.BoundEndPoint.Port),
            connectTimeout: TimeSpan.FromSeconds(5),
            initialTag: expectedTag,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.IsSuccess);
        Assert.Equal(SocketError.Success, res.SocketError);
        await clientCallbacks.ConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Same(expectedTag, clientCallbacks.TagSeenInOnConnected);
        Assert.True(clientHost.TryGetTag(res.Handle, out object? currentTag));
        Assert.Same(expectedTag, currentTag);

        await clientHost.ShutdownAsync(TestContext.Current.CancellationToken);
        await serverHost.ShutdownAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConnectAsync_ToClosedPort_ReturnsFailureWithoutThrowing()
    {
        // Bind and immediately dispose an ephemeral socket to obtain an unused port.
        int unusedPort;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            unusedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        var callbacks = new TagCapturingCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, callbacks);

        ConnectResult res = await clientHost.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, unusedPort),
            connectTimeout: TimeSpan.FromSeconds(5),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.IsSuccess);
        Assert.False(res.TimedOut);
        Assert.NotEqual(SocketError.Success, res.SocketError);
    }

    [Fact]
    public async Task ConnectAsync_RespectsCancellationAndTimeout()
    {
        var callbacks = new TagCapturingCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, callbacks);

        // Pre-cancelled token returns immediately without connecting.
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        ConnectResult cancelled = await clientHost.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, 1),
            connectTimeout: TimeSpan.FromSeconds(5),
            cancellationToken: cancelledCts.Token);

        Assert.False(cancelled.IsSuccess);
        Assert.Equal(SocketError.OperationAborted, cancelled.SocketError);

        // Unroutable TEST-NET-1 address (192.0.2.1) exercises real ConnectTimeout path when blackholed,
        // or returns NetworkUnreachable immediately if no default route exists.
        ConnectResult timed = await clientHost.ConnectAsync(
            new IPEndPoint(IPAddress.Parse("192.0.2.1"), 65_000),
            connectTimeout: TimeSpan.FromMilliseconds(150),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(timed.IsSuccess);
        Assert.True(timed.TimedOut || timed.SocketError != SocketError.Success);
    }

    [Fact]
    public async Task ConnectAsync_InvalidHostname_ReturnsErrorResultWithoutThrowing()
    {
        var callbacks = new TagCapturingCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, callbacks);

        ConnectResult res = await clientHost.ConnectAsync(
            new DnsEndPoint("nonexistent.invalid", 5000),
            connectTimeout: TimeSpan.FromSeconds(5),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.IsSuccess);
        Assert.NotEqual(SocketError.Success, res.SocketError);
    }

    [Fact]
    public async Task ConnectAsync_DnsAndIp_Racing_ShutdownAsync_NeverThrowsObjectDisposed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int unusedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;

        for (int i = 0; i < 60; i++)
        {
            var host = new NetworkHost(new NetworkHostOptions
            {
                MaxConnections = 4,
                PreAllocatedConnections = 1,
                ReceiveBufferBytes = 4_096,
                SendBufferBytes = 4_096,
                MaxPayloadLength = 1_024,
                ReaperInterval = TimeSpan.Zero,
            }, new TagCapturingCallbacks());

            Task<ConnectResult> dialIp = host.ConnectAsync(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 65_000), TimeSpan.FromSeconds(5), cancellationToken: ct);
            Task<ConnectResult> dialDns = host.ConnectAsync(new DnsEndPoint("localhost", unusedPort), TimeSpan.FromSeconds(5), cancellationToken: ct);
            Task shutdown = host.ShutdownAsync(ct);

            await Task.WhenAll(dialIp, dialDns, shutdown);
            Assert.False((await dialIp).IsSuccess);
            Assert.False((await dialDns).IsSuccess);
            Assert.Equal(0, host.ActiveConnectionCount);
        }
    }

    [Fact]
    public async Task ConnectAsync_Localhost_FallsBack_Across_ResolvedAddresses_To_IPv4OnlyServer()
    {
        var serverCallbacks = new TagCapturingCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, serverCallbacks);
        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        var clientCallbacks = new TagCapturingCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, clientCallbacks);

        ConnectResult res = await clientHost.ConnectAsync(
            new DnsEndPoint("localhost", listener.BoundEndPoint.Port),
            connectTimeout: TimeSpan.FromSeconds(3),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.IsSuccess, $"Expected localhost fallback to IPv4 listener to succeed, got {res.SocketError}");
        await clientHost.ShutdownAsync(TestContext.Current.CancellationToken);
        await serverHost.ShutdownAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConnectAsync_DnsEndPoint_FiltersByAddressFamily()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverCallbacks = new TagCapturingCallbacks();
        await using var serverHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, serverCallbacks);
        TcpServerListener listener = serverHost.StartListener(new IPEndPoint(IPAddress.Loopback, 0));

        var clientCallbacks = new TagCapturingCallbacks();
        await using var clientHost = new NetworkHost(new NetworkHostOptions { MaxConnections = 4 }, clientCallbacks);

        // IP-literal family mismatch returns AddressFamilyNotSupported.
        ConnectResult literalMismatch = await clientHost.ConnectAsync(
            new DnsEndPoint("127.0.0.1", listener.BoundEndPoint.Port, AddressFamily.InterNetworkV6),
            connectTimeout: TimeSpan.FromSeconds(3),
            cancellationToken: ct);
        Assert.False(literalMismatch.IsSuccess);
        Assert.Equal(SocketError.AddressFamilyNotSupported, literalMismatch.SocketError);

        // Hostname constrained to IPv6 must NOT connect to the IPv4-only listener via 127.0.0.1.
        ConnectResult ipv6Only = await clientHost.ConnectAsync(
            new DnsEndPoint("localhost", listener.BoundEndPoint.Port, AddressFamily.InterNetworkV6),
            connectTimeout: TimeSpan.FromSeconds(3),
            cancellationToken: ct);
        Assert.False(ipv6Only.IsSuccess);

        // Hostname constrained to IPv4 succeeds against the IPv4-only listener.
        ConnectResult ipv4Only = await clientHost.ConnectAsync(
            new DnsEndPoint("localhost", listener.BoundEndPoint.Port, AddressFamily.InterNetwork),
            connectTimeout: TimeSpan.FromSeconds(3),
            cancellationToken: ct);
        Assert.True(ipv4Only.IsSuccess, $"Expected IPv4-filtered localhost dial to succeed, got {ipv4Only.SocketError}");

        await clientHost.ShutdownAsync(ct);
        await serverHost.ShutdownAsync(ct);
    }
}
