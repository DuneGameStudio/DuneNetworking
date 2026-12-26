using System.Net;
using System.Net.Sockets;
using DuneNetworking.Connections;

namespace DuneNetworking.Endpoints;

internal sealed class TcpClientDialer : IDisposable
{
    private const long MaxTimerMilliseconds = uint.MaxValue - 1L;

    private readonly ResolvedNetworkHostOptions _options;
    private readonly ConnectionTable _table;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Lock _dialsLock = new();
    private readonly HashSet<DialAttempt> _activeDials = [];
    private int _inFlightDnsDials;
    private bool _shuttingDown;
    private TaskCompletionSource? _drainTcs;

    internal TcpClientDialer(ResolvedNetworkHostOptions options, ConnectionTable table)
    {
        _options = options;
        _table = table;
    }

    internal Task<ConnectResult> ConnectAsync(
        EndPoint remoteEndPoint,
        TimeSpan connectTimeout,
        object? initialTag,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);

        if (connectTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeout), connectTimeout, "connectTimeout cannot be negative.");
        }

        if (_table.IsShuttingDown)
        {
            return Task.FromResult(new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted));
        }

        if (remoteEndPoint is IPEndPoint ipEndPoint)
        {
            return DialIpEndPointAsync(ipEndPoint, connectTimeout, initialTag, cancellationToken);
        }

        if (remoteEndPoint is DnsEndPoint dnsEndPoint)
        {
            if (string.IsNullOrWhiteSpace(dnsEndPoint.Host))
            {
                throw new ArgumentException("DnsEndPoint.Host cannot be null or whitespace.", nameof(remoteEndPoint));
            }

            if (dnsEndPoint.Port is < 1 or > 65_535)
            {
                throw new ArgumentOutOfRangeException(nameof(remoteEndPoint), dnsEndPoint.Port, "Port must be between 1 and 65535.");
            }

            if (IPAddress.TryParse(dnsEndPoint.Host, out IPAddress? parsedIp))
            {
                if (dnsEndPoint.AddressFamily != AddressFamily.Unspecified &&
                    parsedIp.AddressFamily != dnsEndPoint.AddressFamily)
                {
                    return Task.FromResult(new ConnectResult(ConnectionHandle.Invalid, SocketError.AddressFamilyNotSupported));
                }

                return DialIpEndPointAsync(new IPEndPoint(parsedIp, dnsEndPoint.Port), connectTimeout, initialTag, cancellationToken);
            }

            return DialDnsEndPointAsync(dnsEndPoint, connectTimeout, initialTag, cancellationToken);
        }

        throw new ArgumentException("remoteEndPoint must be an IPEndPoint or DnsEndPoint.", nameof(remoteEndPoint));
    }

    internal Task CancelAllAndWaitAsync()
    {
        Task waitTask;
        bool shouldCancel = false;
        using (_dialsLock.EnterScope())
        {
            if (!_shuttingDown)
            {
                _shuttingDown = true;
                shouldCancel = true;
            }

            if (_activeDials.Count == 0 && _inFlightDnsDials == 0)
            {
                waitTask = Task.CompletedTask;
            }
            else
            {
                _drainTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _drainTcs.Task;
            }
        }

        if (shouldCancel)
        {
            _shutdownCts.Cancel();
        }

        return waitTask;
    }

    public void Dispose()
    {
        _shutdownCts.Dispose();
    }

    private async Task<ConnectResult> DialDnsEndPointAsync(
        DnsEndPoint dnsEndPoint,
        TimeSpan connectTimeout,
        object? initialTag,
        CancellationToken cancellationToken)
    {
        if (!TryEnterDnsDial(out CancellationToken shutdownToken))
        {
            return new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted);
        }

        bool hasBoundedTimeout = connectTimeout > TimeSpan.Zero && connectTimeout.TotalMilliseconds < MaxTimerMilliseconds;
        long overallDeadlineTicks = hasBoundedTimeout
            ? Environment.TickCount64 + Math.Max(1L, (long)connectTimeout.TotalMilliseconds)
            : 0L;

        IPAddress[]? addresses;
        SocketError dnsError;
        bool dnsTimedOut = false;

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, cancellationToken);
            if (hasBoundedTimeout)
            {
                long dnsDelayMs = Math.Min(MaxTimerMilliseconds, Math.Max(1L, (long)connectTimeout.TotalMilliseconds));
                linkedCts.CancelAfter(TimeSpan.FromMilliseconds(dnsDelayMs));
            }

            (addresses, dnsError) = await TryResolveHostAsync(dnsEndPoint.Host, linkedCts.Token).ConfigureAwait(false);
            if (addresses is null &&
                dnsError == SocketError.OperationAborted &&
                hasBoundedTimeout &&
                !cancellationToken.IsCancellationRequested &&
                !shutdownToken.IsCancellationRequested)
            {
                dnsTimedOut = true;
            }
            else if (addresses is not null && dnsEndPoint.AddressFamily != AddressFamily.Unspecified)
            {
                addresses = Array.FindAll(addresses, ip => ip.AddressFamily == dnsEndPoint.AddressFamily);
                if (addresses.Length == 0)
                {
                    dnsError = SocketError.HostNotFound;
                }
            }
        }
        finally
        {
            ExitDnsDial();
        }

        if (dnsTimedOut)
        {
            return new ConnectResult(ConnectionHandle.Invalid, SocketError.TimedOut, TimedOut: true);
        }

        if (addresses is null || addresses.Length == 0)
        {
            return new ConnectResult(ConnectionHandle.Invalid, dnsError);
        }

        if (addresses.Length == 1)
        {
            TimeSpan singleTimeout = TimeSpan.Zero;
            if (hasBoundedTimeout)
            {
                long rem = overallDeadlineTicks - Environment.TickCount64;
                if (rem <= 0)
                {
                    return new ConnectResult(ConnectionHandle.Invalid, SocketError.TimedOut, TimedOut: true);
                }

                singleTimeout = TimeSpan.FromMilliseconds(rem);
            }

            return await DialIpEndPointAsync(new IPEndPoint(addresses[0], dnsEndPoint.Port), singleTimeout, initialTag, cancellationToken).ConfigureAwait(false);
        }

        var lastResult = new ConnectResult(ConnectionHandle.Invalid, SocketError.TimedOut, TimedOut: hasBoundedTimeout);

        for (int i = 0; i < addresses.Length; i++)
        {
            if (cancellationToken.IsCancellationRequested || _table.IsShuttingDown)
            {
                return new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted);
            }

            TimeSpan attemptTimeout = TimeSpan.Zero;
            if (hasBoundedTimeout)
            {
                long remainingMs = overallDeadlineTicks - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    return new ConnectResult(ConnectionHandle.Invalid, SocketError.TimedOut, TimedOut: true);
                }

                long sliceMs = Math.Max(1L, remainingMs / (addresses.Length - i));
                attemptTimeout = TimeSpan.FromMilliseconds(sliceMs);
            }

            ConnectResult attempt = await DialIpEndPointAsync(
                new IPEndPoint(addresses[i], dnsEndPoint.Port),
                attemptTimeout,
                initialTag,
                cancellationToken).ConfigureAwait(false);

            if (attempt.IsSuccess || attempt.CapacityExceeded || cancellationToken.IsCancellationRequested || _table.IsShuttingDown)
            {
                return attempt;
            }

            lastResult = attempt;
        }

        return lastResult;
    }

    private Task<ConnectResult> DialIpEndPointAsync(
        IPEndPoint target,
        TimeSpan connectTimeout,
        object? initialTag,
        CancellationToken cancellationToken)
    {
        var attempt = new DialAttempt(this, target, connectTimeout, initialTag, cancellationToken);
        if (!TryRegister(attempt, out CancellationToken shutdownToken))
        {
            attempt.Dispose();
            return Task.FromResult(new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted));
        }

        try
        {
            attempt.Start(shutdownToken);
        }
        catch
        {
            attempt.Dispose();
            Unregister(attempt);
            throw;
        }

        return attempt.Task;
    }

    private bool TryEnterDnsDial(out CancellationToken shutdownToken)
    {
        using (_dialsLock.EnterScope())
        {
            if (_shuttingDown || _table.IsShuttingDown)
            {
                shutdownToken = default;
                return false;
            }

            _inFlightDnsDials++;
            shutdownToken = _shutdownCts.Token;
            return true;
        }
    }

    private void ExitDnsDial()
    {
        TaskCompletionSource? drainToComplete = null;
        using (_dialsLock.EnterScope())
        {
            _inFlightDnsDials--;
            if (_activeDials.Count == 0 && _inFlightDnsDials == 0 && _drainTcs is not null)
            {
                drainToComplete = _drainTcs;
            }
        }

        drainToComplete?.TrySetResult();
    }

    private bool TryRegister(DialAttempt attempt, out CancellationToken shutdownToken)
    {
        using (_dialsLock.EnterScope())
        {
            if (_shuttingDown || _table.IsShuttingDown)
            {
                shutdownToken = default;
                return false;
            }

            _activeDials.Add(attempt);
            shutdownToken = _shutdownCts.Token;
            return true;
        }
    }

    private void Unregister(DialAttempt attempt)
    {
        TaskCompletionSource? drainToComplete = null;
        using (_dialsLock.EnterScope())
        {
            _activeDials.Remove(attempt);
            if (_activeDials.Count == 0 && _inFlightDnsDials == 0 && _drainTcs is not null)
            {
                drainToComplete = _drainTcs;
            }
        }

        drainToComplete?.TrySetResult();
    }

    private static async Task<(IPAddress[]? Addresses, SocketError Error)> TryResolveHostAsync(
        string host,
        CancellationToken cancellationToken)
    {
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            return (addresses, addresses.Length > 0 ? SocketError.Success : SocketError.HostNotFound);
        }
        catch (SocketException ex)
        {
            return (null, ex.SocketErrorCode);
        }
        catch (OperationCanceledException)
        {
            return (null, SocketError.OperationAborted);
        }
    }

    private sealed class DialAttempt : IDisposable
    {
        private const int WinnerNone = 0;
        private const int WinnerConnected = 1;
        private const int WinnerTimedOut = 2;
        private const int WinnerCancelled = 3;

        private readonly TcpClientDialer _dialer;
        private readonly IPEndPoint _target;
        private readonly TimeSpan _connectTimeout;
        private readonly object? _initialTag;
        private readonly CancellationToken _callerToken;
        private readonly TaskCompletionSource<ConnectResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Socket _socket;
        private readonly SocketAsyncEventArgs _saea;

        private SocketGate<Socket> _dialGate;
        private Timer? _timeoutTimer;
        private CancellationTokenRegistration _shutdownReg;
        private CancellationTokenRegistration _callerReg;
        private int _winner;
        private int _saeaRefs = 2; // 1 for Start() call frame + 1 for OnConnectSettled()

        internal DialAttempt(
            TcpClientDialer dialer,
            IPEndPoint target,
            TimeSpan connectTimeout,
            object? initialTag,
            CancellationToken callerToken)
        {
            _dialer = dialer;
            _target = target;
            _connectTimeout = connectTimeout;
            _initialTag = initialTag;
            _callerToken = callerToken;

            _socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            bool constructed = false;
            try
            {
                _socket.NoDelay = dialer._options.TcpNoDelay;

                if (dialer._options.SocketReceiveBufferBytes > 0)
                {
                    _socket.ReceiveBufferSize = dialer._options.SocketReceiveBufferBytes;
                }

                if (dialer._options.SocketSendBufferBytes > 0)
                {
                    _socket.SendBufferSize = dialer._options.SocketSendBufferBytes;
                }

                _dialGate.Reset(_socket);

                _saea = new SocketAsyncEventArgs
                {
                    RemoteEndPoint = _target,
                    UserToken = this,
                };
                _saea.Completed += static (_, e) => ((DialAttempt)e.UserToken!).OnConnectSettled(e.SocketError);
                constructed = true;
            }
            finally
            {
                if (!constructed)
                {
                    _socket.Dispose();
                }
            }
        }

        internal Task<ConnectResult> Task => _tcs.Task;

        public void Dispose()
        {
            _timeoutTimer?.Dispose();
            _shutdownReg.Unregister();
            _callerReg.Unregister();
            _dialGate.RequestClose();
            _saea.Dispose();
        }

        internal void Start(CancellationToken shutdownToken)
        {
            _shutdownReg = shutdownToken.Register(static state => ((DialAttempt)state!).FailEarly(WinnerCancelled), this);
            if (_callerToken.CanBeCanceled)
            {
                _callerReg = _callerToken.Register(static state => ((DialAttempt)state!).FailEarly(WinnerCancelled), this);
            }

            if (_connectTimeout > TimeSpan.Zero && _connectTimeout.TotalMilliseconds < MaxTimerMilliseconds)
            {
                long dueMs = Math.Max(1L, (long)_connectTimeout.TotalMilliseconds);
                _timeoutTimer = new Timer(static state => ((DialAttempt)state!).FailEarly(WinnerTimedOut), this, dueMs, Timeout.Infinite);
            }

            if (!_dialGate.TryBorrow(out Socket? socket))
            {
                ReleaseSaeaRef();
                OnConnectSettled(SocketError.OperationAborted);
                return;
            }

            bool pending = false;
            SocketError syncError = SocketError.Success;
            // Cold-path BCL boundary: Socket.ConnectAsync can throw synchronously on unsupported/unroutable families.
            try
            {
                pending = socket!.ConnectAsync(_saea);
            }
            catch (SocketException ex)
            {
                syncError = ex.SocketErrorCode;
            }
            catch (ObjectDisposedException)
            {
                syncError = SocketError.OperationAborted;
            }
            finally
            {
                _dialGate.Return();
                ReleaseSaeaRef();
            }

            if (!pending)
            {
                OnConnectSettled(syncError != SocketError.Success ? syncError : _saea.SocketError);
            }
        }

        private void FailEarly(int winnerCode)
        {
            if (Interlocked.CompareExchange(ref _winner, winnerCode, WinnerNone) == WinnerNone)
            {
                _dialGate.RequestClose();
            }
        }

        private void ReleaseSaeaRef()
        {
            if (Interlocked.Decrement(ref _saeaRefs) == 0)
            {
                _saea.Dispose();
            }
        }

        private void OnConnectSettled(SocketError socketError)
        {
            _timeoutTimer?.Dispose();
            _shutdownReg.Unregister();
            _callerReg.Unregister();
            ReleaseSaeaRef();

            ConnectResult result;
            if (socketError == SocketError.Success &&
                Interlocked.CompareExchange(ref _winner, WinnerConnected, WinnerNone) == WinnerNone)
            {
                if (_dialer._table.TryActivate(_socket, _initialTag, out ConnectionHandle handle))
                {
                    result = new ConnectResult(handle, SocketError.Success);
                }
                else
                {
                    bool shuttingDown = _dialer._table.IsShuttingDown;
                    _dialGate.RequestClose();
                    result = new ConnectResult(
                        ConnectionHandle.Invalid,
                        shuttingDown ? SocketError.OperationAborted : SocketError.Success,
                        CapacityExceeded: !shuttingDown);
                }
            }
            else
            {
                _dialGate.RequestClose();
                int winner = Volatile.Read(ref _winner);
                result = winner switch
                {
                    WinnerTimedOut => new ConnectResult(ConnectionHandle.Invalid, SocketError.TimedOut, TimedOut: true),
                    WinnerCancelled => new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted),
                    _ => new ConnectResult(
                        ConnectionHandle.Invalid,
                        socketError == SocketError.Success ? SocketError.OperationAborted : socketError),
                };
            }

            _dialer.Unregister(this);
            _tcs.TrySetResult(result);
        }
    }
}
