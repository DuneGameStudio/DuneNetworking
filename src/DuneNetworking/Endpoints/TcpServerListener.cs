using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Connections;

namespace DuneNetworking.Endpoints;

/// <summary>
/// Pre-bound, parallel-accept TCP server listener backed by <c>SocketGate</c>.
/// </summary>
public sealed class TcpServerListener : IAsyncDisposable, IDisposable
{
    private const int StateListening = 0;
    private const int StateStopping = 1;
    private const int StateStopped = 2;
    private const int AcceptInlineBudget = 16;

    private readonly ConnectionTable _table;
    private readonly Action<TcpServerListener> _onStopped;
    private readonly AcceptWorker[] _workers;
    private readonly Lock _backoffLock = new();
    private readonly TaskCompletionSource _stopTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SocketGate<Socket> _listenGate;
    private int _state;
    private int _activeAcceptWorkers;

    private TcpServerListener(
        Socket listenSocket,
        IPEndPoint boundEndPoint,
        ConnectionTable table,
        int acceptConcurrency,
        Action<TcpServerListener> onStopped)
    {
        BoundEndPoint = boundEndPoint;
        _table = table;
        _onStopped = onStopped;
        _state = StateListening;
        _listenGate.Reset(listenSocket);

        _workers = new AcceptWorker[acceptConcurrency];
        _activeAcceptWorkers = acceptConcurrency;
        for (int i = 0; i < acceptConcurrency; i++)
        {
            _workers[i] = new AcceptWorker(this);
        }

        for (int i = 0; i < acceptConcurrency; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_workers[i], preferLocal: false);
        }
    }

    /// <summary>Gets the local endpoint the listener is bound to (reflects ephemeral port when bound to port 0).</summary>
    public IPEndPoint BoundEndPoint { get; }

    /// <summary>Gets a value indicating whether the listener is actively accepting incoming connections.</summary>
    public bool IsListening => Volatile.Read(ref _state) == StateListening;

    internal static TcpServerListener CreateAndStart(
        IPEndPoint bindEndPoint,
        ResolvedNetworkHostOptions hostOptions,
        ResolvedListenerOptions listenerOptions,
        ConnectionTable table,
        Action<TcpServerListener> onStopped)
    {
        ArgumentNullException.ThrowIfNull(bindEndPoint);

        var listenSocket = new Socket(bindEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        bool transferred = false;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                listenSocket.ExclusiveAddressUse = true;
            }
            else
            {
                listenSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }

            if (bindEndPoint.AddressFamily == AddressFamily.InterNetworkV6 &&
                bindEndPoint.Address.Equals(IPAddress.IPv6Any))
            {
                listenSocket.DualMode = listenerOptions.DualMode;
            }

            listenSocket.NoDelay = hostOptions.TcpNoDelay;
            if (hostOptions.SocketReceiveBufferBytes > 0)
            {
                listenSocket.ReceiveBufferSize = hostOptions.SocketReceiveBufferBytes;
            }

            if (hostOptions.SocketSendBufferBytes > 0)
            {
                listenSocket.SendBufferSize = hostOptions.SocketSendBufferBytes;
            }

            listenSocket.Bind(bindEndPoint);
            listenSocket.Listen(listenerOptions.Backlog);

            var boundEndPoint = (IPEndPoint)listenSocket.LocalEndPoint!;
            var listener = new TcpServerListener(
                listenSocket,
                boundEndPoint,
                table,
                listenerOptions.AcceptConcurrency,
                onStopped);
            transferred = true;
            return listener;
        }
        finally
        {
            if (!transferred)
            {
                listenSocket.Dispose();
            }
        }
    }

    /// <summary>Stops accepting new connections and waits for all accept workers to exit cleanly.</summary>
    public Task StopAsync()
    {
        if (Interlocked.CompareExchange(ref _state, StateStopping, StateListening) == StateListening)
        {
            _listenGate.RequestClose();

            int cancelledBackoffWorkers = 0;
            using (_backoffLock.EnterScope())
            {
                for (int i = 0; i < _workers.Length; i++)
                {
                    if (_workers[i].BackoffArmed)
                    {
                        _workers[i].BackoffArmed = false;
                        _workers[i].BackoffTimer.Change(Timeout.Infinite, Timeout.Infinite);
                        cancelledBackoffWorkers++;
                    }
                }
            }

            for (int i = 0; i < cancelledBackoffWorkers; i++)
            {
                ReleaseAcceptWorker();
            }
        }

        return _stopTcs.Task;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }

    private void RunAcceptLoop(AcceptWorker worker, int inlineBudget)
    {
        while (inlineBudget-- > 0)
        {
            if (Volatile.Read(ref _state) != StateListening)
            {
                ReleaseAcceptWorker();
                return;
            }

            worker.Saea.AcceptSocket = null;

            Interlocked.Increment(ref _activeAcceptWorkers);
            if (!_listenGate.TryBorrow(out Socket? socket))
            {
                ReleaseAcceptWorker();
                ReleaseAcceptWorker();
                return;
            }

            bool pending = false;
            try
            {
                pending = socket!.AcceptAsync(worker.Saea);
            }
            catch (SocketException ex)
            {
                worker.Saea.SocketError = ex.SocketErrorCode;
            }
            catch (ObjectDisposedException)
            {
                worker.Saea.SocketError = SocketError.OperationAborted;
            }
            finally
            {
                _listenGate.Return();
                ReleaseAcceptWorker();
            }

            if (pending)
            {
                return;
            }

            if (!ProcessAcceptCompletion(worker))
            {
                return;
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(worker, preferLocal: false);
    }

    private bool ProcessAcceptCompletion(AcceptWorker worker)
    {
        Socket? accepted = worker.Saea.AcceptSocket;
        worker.Saea.AcceptSocket = null;

        if (worker.Saea.SocketError == SocketError.Success)
        {
            worker.BackoffMs = 10;
            if (accepted is not null)
            {
                if (Volatile.Read(ref _state) != StateListening || !_table.TryActivate(accepted, null, out _))
                {
                    accepted.Dispose();
                }
            }

            return true;
        }

        accepted?.Dispose();

        if (Volatile.Read(ref _state) != StateListening)
        {
            ReleaseAcceptWorker();
            return false;
        }

        // Per-client handshake aborts must retry immediately without parking the accept worker in backoff.
        if (worker.Saea.SocketError is SocketError.ConnectionReset or SocketError.NetworkReset or SocketError.ConnectionAborted)
        {
            worker.BackoffMs = 10;
            return true;
        }

        bool armed = false;
        int delayMs = worker.BackoffMs;
        worker.BackoffMs = Math.Min(1_000, delayMs * 2);

        using (_backoffLock.EnterScope())
        {
            if (Volatile.Read(ref _state) == StateListening)
            {
                worker.BackoffArmed = true;
                worker.BackoffTimer.Change(delayMs, Timeout.Infinite);
                armed = true;
            }
        }

        if (!armed)
        {
            ReleaseAcceptWorker();
        }

        return false;
    }

    private void OnBackoffElapsed(AcceptWorker worker)
    {
        bool shouldResume = false;
        using (_backoffLock.EnterScope())
        {
            if (worker.BackoffArmed)
            {
                worker.BackoffArmed = false;
                shouldResume = Volatile.Read(ref _state) == StateListening;
                if (!shouldResume)
                {
                    // StopAsync did not cancel us because we raced in first; release worker below.
                }
            }
            else
            {
                // StopAsync already cancelled and released this worker.
                return;
            }
        }

        if (shouldResume)
        {
            RunAcceptLoop(worker, AcceptInlineBudget);
        }
        else
        {
            ReleaseAcceptWorker();
        }
    }

    private void ReleaseAcceptWorker()
    {
        int remaining = Interlocked.Decrement(ref _activeAcceptWorkers);
        Debug.Assert(remaining >= 0, "TcpServerListener._activeAcceptWorkers underflow.");

        if (remaining == 0)
        {
            _listenGate.RequestClose();
            for (int i = 0; i < _workers.Length; i++)
            {
                _workers[i].Dispose();
            }

            Volatile.Write(ref _state, StateStopped);
            _onStopped(this);
            _stopTcs.TrySetResult();
        }
    }

    private static void OnAcceptCompletedStatic(object? sender, SocketAsyncEventArgs e)
    {
        var worker = (AcceptWorker)e.UserToken!;
        if (worker.Owner.ProcessAcceptCompletion(worker))
        {
            worker.Owner.RunAcceptLoop(worker, AcceptInlineBudget);
        }
    }

    private sealed class AcceptWorker : IThreadPoolWorkItem, IDisposable
    {
        internal readonly TcpServerListener Owner;
        internal readonly SocketAsyncEventArgs Saea;
        internal readonly Timer BackoffTimer;
        internal int BackoffMs = 10;
        internal bool BackoffArmed;

        internal AcceptWorker(TcpServerListener owner)
        {
            Owner = owner;
            Saea = new SocketAsyncEventArgs { UserToken = this };
            Saea.Completed += OnAcceptCompletedStatic;
            BackoffTimer = new Timer(static state =>
            {
                var w = (AcceptWorker)state!;
                w.Owner.OnBackoffElapsed(w);
            }, this, Timeout.Infinite, Timeout.Infinite);
        }

        public void Execute() => Owner.RunAcceptLoop(this, AcceptInlineBudget);

        public void Dispose()
        {
            BackoffTimer.Dispose();
            Saea.Dispose();
        }
    }
}
