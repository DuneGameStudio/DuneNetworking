using System.Net;
using System.Net.Sockets;
using DuneNetworking.Connections;

namespace DuneNetworking.Endpoints;

internal sealed class TcpClientDialer : IDisposable
{
    private readonly ResolvedNetworkHostOptions _options;
    private readonly ConnectionTable _table;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Lock _dialsLock = new();
    private readonly HashSet<DialAttempt> _activeDials = [];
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

        if (_table.IsShuttingDown || _shutdownCts.IsCancellationRequested)
        {
            return Task.FromResult(new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted));
        }

        if (remoteEndPoint is IPEndPoint ipEndPoint)
        {
            return DialIpEndPointAsync(ipEndPoint, connectTimeout, initialTag, cancellationToken);
        }

        if (remoteEndPoint is DnsEndPoint dnsEndPoint)
        {
            if (IPAddress.TryParse(dnsEndPoint.Host, out IPAddress? parsedIp))
            {
                return DialIpEndPointAsync(new IPEndPoint(parsedIp, dnsEndPoint.Port), connectTimeout, initialTag, cancellationToken);
            }

            return DialDnsEndPointAsync(dnsEndPoint, connectTimeout, initialTag, cancellationToken);
        }

        throw new ArgumentException("remoteEndPoint must be an IPEndPoint or DnsEndPoint.", nameof(remoteEndPoint));
    }

    internal Task CancelAllAndWaitAsync()
    {
        _shutdownCts.Cancel();

        using (_dialsLock.EnterScope())
        {
            if (_activeDials.Count == 0)
            {
                return Task.CompletedTask;
            }

            _drainTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drainTcs.Task;
        }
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
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cancellationToken);
        (IPAddress[]? addresses, SocketError dnsError) = await TryResolveHostAsync(dnsEndPoint.Host, linkedCts.Token).ConfigureAwait(false);
        if (addresses is null || addresses.Length == 0)
        {
            return new ConnectResult(ConnectionHandle.Invalid, dnsError);
        }

        return await DialIpEndPointAsync(new IPEndPoint(addresses[0], dnsEndPoint.Port), connectTimeout, initialTag, cancellationToken).ConfigureAwait(false);
    }

    private Task<ConnectResult> DialIpEndPointAsync(
        IPEndPoint target,
        TimeSpan connectTimeout,
        object? initialTag,
        CancellationToken cancellationToken)
    {
        var attempt = new DialAttempt(this, target, connectTimeout, initialTag, cancellationToken);
        if (!TryRegister(attempt))
        {
            attempt.Dispose();
            return Task.FromResult(new ConnectResult(ConnectionHandle.Invalid, SocketError.OperationAborted));
        }

        attempt.Start();
        return attempt.Task;
    }

    private bool TryRegister(DialAttempt attempt)
    {
        using (_dialsLock.EnterScope())
        {
            if (_shutdownCts.IsCancellationRequested || _table.IsShuttingDown)
            {
                return false;
            }

            _activeDials.Add(attempt);
            return true;
        }
    }

    private void Unregister(DialAttempt attempt)
    {
        TaskCompletionSource? drainToComplete = null;
        using (_dialsLock.EnterScope())
        {
            _activeDials.Remove(attempt);
            if (_activeDials.Count == 0 && _drainTcs is not null)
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

            _socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = dialer._options.TcpNoDelay,
            };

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

        internal void Start()
        {
            _shutdownReg = _dialer._shutdownCts.Token.Register(static state => ((DialAttempt)state!).FailEarly(WinnerCancelled), this);
            if (_callerToken.CanBeCanceled)
            {
                _callerReg = _callerToken.Register(static state => ((DialAttempt)state!).FailEarly(WinnerCancelled), this);
            }

            if (_connectTimeout > TimeSpan.Zero)
            {
                _timeoutTimer = new Timer(static state => ((DialAttempt)state!).FailEarly(WinnerTimedOut), this, _connectTimeout, Timeout.InfiniteTimeSpan);
            }

            if (!_dialGate.TryBorrow(out Socket? socket))
            {
                OnConnectSettled(SocketError.OperationAborted);
                return;
            }

            bool pending = socket!.ConnectAsync(_saea);
            _dialGate.Return();

            if (!pending)
            {
                OnConnectSettled(_saea.SocketError);
            }
        }

        private void FailEarly(int winnerCode)
        {
            if (Interlocked.CompareExchange(ref _winner, winnerCode, WinnerNone) == WinnerNone)
            {
                _dialGate.RequestClose();
            }
        }

        private void OnConnectSettled(SocketError socketError)
        {
            _timeoutTimer?.Dispose();
            _shutdownReg.Unregister();
            _callerReg.Unregister();
            _saea.Dispose();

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
