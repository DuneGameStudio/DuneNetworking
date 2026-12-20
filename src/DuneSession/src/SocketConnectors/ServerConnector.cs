using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DuneSession.SocketConnectors.Interface;
using DuneTransport.Transport;

namespace DuneSession.SocketConnectors
{
    /// <summary>
    /// Asynchronous TCP server connector implementation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Manages the listening socket lifecycle. Supports one-shot accept: after each
    /// accepted connection, the application must call <see cref="AcceptConnection"/> again.
    /// </para>
    /// <para>
    /// Closing the socket is idempotent, so every exit point closes unconditionally
    /// instead of tracking which path already closed — the invariant is "the socket
    /// ends up closed and nothing live is left behind", not "closed exactly once by
    /// exactly one line".
    /// </para>
    /// <para>
    /// Dispose protocol: before <see cref="Dispose"/>, call <see cref="StopListening"/>
    /// and wait (bounded) for <see cref="IsAcceptPending"/> to become false. An accept
    /// that completed but has not been delivered when <see cref="Dispose"/> runs leaves
    /// its accepted socket open until finalization — the connector reports the state,
    /// it does not drain for the caller.
    /// </para>
    /// <para>
    /// StopListening and Dispose follow the close protocol: they hold for any accept
    /// start that is between claiming and issuing, and for any start (bind/listen)
    /// that holds its claim — a close must never outrun either window, or the socket
    /// call that follows it would run on a socket about to die — then close, running
    /// over an in-flight accept. A start proceeds only from state 0 (never started)
    /// and bails on 1 (listening) or 2 (dead — a stop, a dispose, or a failed start
    /// closed the socket, and 2 is terminal), so a socket call can never observe a
    /// closed socket.
    /// Dispose writes its disposed mark and the dead state before the hold;
    /// StopListening holds before writing the state, because the state is its
    /// delivery mark and a racing start reads it under its own claim — writing
    /// dead first would let that start bind on the socket about to die and write
    /// listening over it, leaving the state saying listening on a closed socket.
    /// </para>
    /// </remarks>
    public class ServerConnector : IServerConnector
    {
        private readonly Socket _socket;
        private readonly SocketAsyncEventArgs _acceptEventArgs;
        private readonly int _listenBacklog;
        private readonly TransportOptions _options;

        /// <summary>Socket lifecycle state: 0 = never started (socket fresh),
        /// 1 = listening, 2 = dead (the socket was closed — by a stop, a
        /// dispose, or a failed start — and, being a single readonly instance,
        /// can never be used again). 2 is terminal: written only by the paths
        /// that close the socket, and never reset, so a start that proceeds
        /// only from 0 can never drive a call into a closed socket. Writers:
        /// start success (0→1 under its claim), stop (1→2 after its hold),
        /// dispose (→2 before its hold), failed start (→2 after its close).
        /// Readers: the IsListening property (== 1), the start (proceeds only
        /// from 0), the stop (enters only from 1), accept/ProcessAccept (gated
        /// on 1).</summary>
        private volatile int _isListening;
        /// <summary>Dispose guard: 0 = active, 1 = disposed.</summary>
        private int _disposed;

        /// <summary>Accept state: 0 = idle, 1 = claimed (an accept start is running:
        /// between claiming and issuing — a transient with no blocking call inside),
        /// 2 = armed in the kernel, or completed and awaiting delivery.
        /// The claim is a compare-and-set from idle, so a state-1 slot always has a
        /// live owning thread inside its window — the closes below hold for it, and
        /// the hold always resolves because that window holds no blocking call. A
        /// close (StopListening or Dispose) may never outrun a state-1 start, but
        /// may safely run over a state-2 accept, whose aborted completion settles
        /// through ProcessAccept's dead-listener path. Accessed only through
        /// Interlocked and Volatile.</summary>
        private int _acceptingState;

        /// <summary>Start-in-progress claim: 0 = idle, 1 = a start (bind/listen) is
        /// running. Starting is a check-then-act on a non-idempotent bind: two racing
        /// callers can both see "never started", both drive the bind, and a failure on
        /// the loser's side closes the socket the winner is using. The claim lets
        /// exactly one start run at a time, and its reads of the lifecycle state and
        /// the disposed mark run under the claim, so they see the truth. The closes
        /// (StopListening and Dispose) hold for a claimed start — a close must never
        /// outrun that window — and the hold always resolves because the window holds
        /// no blocking call. Accessed only through Interlocked and Volatile.</summary>
        private int _startingState;

        /// <inheritdoc />
        public bool IsListening => _isListening == 1;

        /// <inheritdoc />
        public bool IsAcceptPending => Volatile.Read(ref _acceptingState) != 0;

        /// <inheritdoc />
        public event Action<IConnection>? OnClientConnected;
        /// <inheritdoc />
        public event Action<SocketError>? OnAcceptFailed;

        /// <summary>
        /// Creates a new server connector with a custom listen backlog and optional segment pool sizing.
        /// </summary>
        /// <param name="listenBacklog">Maximum length of the pending connections queue. Must be > 0. Defaults to 128.</param>
        /// <param name="options">Optional segment pool sizing for the <see cref="Connection"/>s this connector produces. Null uses the default pool.</param>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="listenBacklog"/> is less than 1.</exception>
        public ServerConnector(int listenBacklog = 128, TransportOptions? options = null)
        {
            if (listenBacklog < 1) throw new ArgumentOutOfRangeException(nameof(listenBacklog));
            _listenBacklog = listenBacklog;
            _options = options ?? new TransportOptions();

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            _acceptEventArgs = new SocketAsyncEventArgs();
            _acceptEventArgs.Completed += OnAcceptCompleted;
        }

        /// <inheritdoc />
        public bool TryStartListening(string address, int port, out SocketError error)
        {
            if (Interlocked.Exchange(ref _startingState, 1) != 0)
            {
                error = SocketError.SocketError;
                return false;
            }

            if (Volatile.Read(ref _disposed) == 1)
            {
                Interlocked.Exchange(ref _startingState, 0);
                error = SocketError.SocketError;
                return false;
            }

            if (_isListening != 0)
            {
                Interlocked.Exchange(ref _startingState, 0);
                error = SocketError.SocketError;
                return false;
            }

            if (!IPAddress.TryParse(address, out IPAddress? parsed)
                || port < 0 || port > 65535
                || parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                Interlocked.Exchange(ref _startingState, 0);
                error = SocketError.InvalidArgument;
                return false;
            }

            IPEndPoint endPoint = new IPEndPoint(parsed, port);

            try
            {
                _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
                _socket.Bind(endPoint);
                _socket.Listen(_listenBacklog);
            }
            catch (SocketException ex)
            {
                try { _socket.Close(); } catch { }
                _isListening = 2;
                Interlocked.Exchange(ref _startingState, 0);
                error = ex.SocketErrorCode;
                return false;
            }
            catch
            {
                try { _socket.Close(); } catch { }
                _isListening = 2;
                Interlocked.Exchange(ref _startingState, 0);
                throw;
            }

            _isListening = 1;
            if (Volatile.Read(ref _disposed) == 1)
            {
                _isListening = 2;
                Interlocked.Exchange(ref _startingState, 0);
                error = SocketError.SocketError;
                return false;
            }
            Interlocked.Exchange(ref _startingState, 0);
            error = SocketError.Success;
            return true;
        }

        /// <inheritdoc />
        public void StopListening()
        {
            if (_isListening != 1)
                return;

            var spin = new SpinWait();
            while (Volatile.Read(ref _acceptingState) == 1 || Volatile.Read(ref _startingState) == 1)
                spin.SpinOnce();
            _isListening = 2;
            try { _socket.Close(); } catch { }
        }

        /// <inheritdoc />
        public void AcceptConnection()
        {
            if (Volatile.Read(ref _disposed) == 1)
                return;

            if (_isListening != 1)
                return;

            if (Interlocked.CompareExchange(ref _acceptingState, 1, 0) != 0)
                return;

            if (Volatile.Read(ref _disposed) == 1 || _isListening != 1)
            {
                Interlocked.Exchange(ref _acceptingState, 0);
                return;
            }

            bool pending;
            try
            {
                _acceptEventArgs.AcceptSocket = null;
                pending = _socket.AcceptAsync(_acceptEventArgs);
            }
            catch (SocketException ex)
            {
                Interlocked.Exchange(ref _acceptingState, 0);
                FireAcceptFailedIfAlive(ex.SocketErrorCode);
                return;
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) == 1 || _isListening != 1)
            {
                Interlocked.Exchange(ref _acceptingState, 0);
                return;
            }
            catch
            {
                Interlocked.Exchange(ref _acceptingState, 0);
                throw;
            }

            if (pending)
            {
                Interlocked.Exchange(ref _acceptingState, 2);
                return;
            }

            ProcessAccept(_acceptEventArgs);
        }

        private void OnAcceptCompleted(object? sender, SocketAsyncEventArgs e)
        {
            ProcessAccept(e);
        }

        /// <summary>
        /// Fires <see cref="OnAcceptFailed"/> unless the disposal mark is already up: an accept
        /// that failed because the listener was closed is not an error worth announcing to an
        /// owner that has gone. A report already in the act of firing when the mark went up can
        /// still reach its subscriber. The subscriber must not throw.
        /// </summary>
        private void FireAcceptFailedIfAlive(SocketError error)
        {
            if (Volatile.Read(ref _disposed) == 1)
                return;

            OnAcceptFailed?.Invoke(error);
        }

        /// <summary>
        /// Processes a completed accept operation.
        /// </summary>
        /// <remarks>
        /// <para>
        /// On success: wraps the accepted socket in a <see cref="Connection"/> and fires
        /// <see cref="OnClientConnected"/>. On failure: fires <see cref="OnAcceptFailed"/>.
        /// If nobody takes the accepted socket (listener gone, or no subscriber), it is
        /// closed here — disposing the event object (the <see cref="SocketAsyncEventArgs"/>)
        /// does not close it.
        /// </para>
        /// </remarks>
        private void ProcessAccept(SocketAsyncEventArgs e)
        {
            if (Volatile.Read(ref _disposed) == 1 || _isListening != 1)
            {
                Interlocked.Exchange(ref _acceptingState, 0);
                CloseOrphanedAccept(e);
                return;
            }

            if (e.SocketError != SocketError.Success || e.AcceptSocket == null)
            {
                Interlocked.Exchange(ref _acceptingState, 0);
                FireAcceptFailedIfAlive(e.SocketError);
                return;
            }

            var taker = OnClientConnected;

            Interlocked.Exchange(ref _acceptingState, 0);

            if (taker == null)
            {
                CloseOrphanedAccept(e);
                return;
            }

            IConnection connection = new Connection(e.AcceptSocket, _options);

            if (Volatile.Read(ref _disposed) == 1 || _isListening != 1)
            {
                connection.Dispose();
                return;
            }

            taker(connection);
        }

        /// <summary>Closes an accepted socket that nobody owns, and detaches it from the event object.</summary>
        private static void CloseOrphanedAccept(SocketAsyncEventArgs e)
        {
            Socket? accepted = e.AcceptSocket;
            e.AcceptSocket = null;
            accepted?.Dispose();
        }

        /// <summary>
        /// Ends the listener for good: this connector's socket is a single instance, so a
        /// listener that stops can never listen again and the state says so (2, dead) rather
        /// than "never started" — which is what stops a later start driving a bind into a
        /// closed socket. An accepted socket that completed but was never delivered is left
        /// to the caller: this reports the state, it does not drain on someone else's behalf.
        /// </summary>
        /// <remarks>
        /// Follows the close protocol — mark dead, then hold for any start or accept that is
        /// between claiming and issuing, then close, running over an in-flight accept whose
        /// aborted completion settles through the dead-listener path. Idempotent.
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            _isListening = 2;
            var spin = new SpinWait();
            while (Volatile.Read(ref _acceptingState) == 1 || Volatile.Read(ref _startingState) == 1)
                spin.SpinOnce();
            Interlocked.Exchange(ref _acceptingState, 0);
            _acceptEventArgs.Completed -= OnAcceptCompleted;
            _acceptEventArgs.Dispose();

            try { _socket.Close(); } catch { }
        }
    }
}
