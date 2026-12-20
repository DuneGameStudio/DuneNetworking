using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DuneSession.SocketConnectors.Interface;
using DuneTransport.Transport;

namespace DuneSession.SocketConnectors
{
    /// <summary>
    /// Asynchronous TCP client connector implementation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Manages the socket lifecycle for outbound connections. Uses an in-flight guard
    /// to prevent simultaneous connection attempts.
    /// </para>
    /// <para>
    /// A caller error in the address or port never enters the in-flight region: the
    /// endpoint is validated before the claim is taken, so a bad argument reports
    /// through <see cref="TryConnect"/>'s return value (no event) and can never hang
    /// the connector's dispose.
    /// </para>
    /// <para>
    /// A successful reconnect disposes the connection it replaces — captured before
    /// the field is overwritten, so no interleaving loses it — and a failed attempt
    /// never touches the previous one (its Disconnected report is exactly once and
    /// must not fire as a side effect of a failed reconnect). The dispose is
    /// idempotent, so an application holding its own reference to the replaced
    /// connection is unaffected by the double dispose.
    /// </para>
    /// <para>
    /// An in-flight connect is abandoned by <see cref="Dispose"/>: its socket is disposed
    /// (which aborts the operation), and the late completion exits at the in-flight guard
    /// without raising anything. A completion that had already passed its own disposal
    /// check when the dispose raised its mark can still reach its subscriber after the
    /// dispose returned — a dispose does not wait on application code — so what the close
    /// guarantees is the part it owns: one hand-off per attempt, and the connection disposed
    /// by whoever does not take it, never dropped unowned. A subscriber that has begun its
    /// own teardown re-validates that fact before acting.
    /// </para>
    /// <para>
    /// Dispose follows the close protocol: it holds for a connect start that is
    /// between claiming and issuing (a close must never outrun that window), then
    /// disposes the socket, running over an in-flight connect. A start whose
    /// re-read sees the disposed flag bails instead of issuing, so the socket
    /// call can never observe a disposed socket.
    /// </para>
    /// </remarks>
    public class ClientConnector : IClientConnector
    {
        private volatile Socket? _socket;
        private volatile IConnection? _connection;
        private readonly TransportOptions _options;
        /// <summary>Connection attempt state: 0 = idle, 1 = claimed (a start is
        /// running: between claiming and issuing — a transient with no blocking call
        /// inside), 2 = in flight (the connect is in the kernel, or its completion is
        /// being processed). The claim is a compare-and-set from idle, so a state-1
        /// slot always has a live owning thread inside its window — the dispose below
        /// holds for it, and the hold always resolves because that window holds no
        /// blocking call. A dispose may never outrun a state-1 start, but may safely
        /// run over a state-2 operation, whose aborted completion exits silently at
        /// the guard. Accessed only through Interlocked and Volatile.</summary>
        private int _connectingState;
        /// <summary>Dispose guard: 0 = active, 1 = disposed.</summary>
        private int _disposed;

        /// <inheritdoc />
        public bool IsConnected => _connection?.IsConnected ?? false;

        /// <inheritdoc />
        public event Action<IConnection>? OnConnected;

        /// <inheritdoc />
        public event Action<SocketError>? OnConnectFailed;

        /// <summary>
        /// Creates a new client connector.
        /// </summary>
        /// <remarks>
        /// Call <see cref="Dispose"/> when no longer needed.
        /// </remarks>
        public ClientConnector() : this(new TransportOptions())
        {
        }

        /// <summary>
        /// Creates a new client connector with custom segment pool sizing for its connections.
        /// </summary>
        /// <param name="options">Segment pool sizing applied to each <see cref="Connection"/> this connector produces. Must not be null.</param>
        public ClientConnector(TransportOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        /// <inheritdoc />
        public bool TryConnect(string address, int port, out SocketError error)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                error = SocketError.SocketError;
                return false;
            }

            if (IsConnected)
            {
                error = SocketError.SocketError;
                return false;
            }

            if (!IPAddress.TryParse(address, out IPAddress? parsed)
                || port < 0 || port > 65535
                || parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                error = SocketError.InvalidArgument;
                return false;
            }

            IPEndPoint endPoint = new IPEndPoint(parsed, port);

            if (Interlocked.CompareExchange(ref _connectingState, 1, 0) != 0)
            {
                error = SocketError.SocketError;
                return false;
            }

            var connectEventArgs = new SocketAsyncEventArgs();
            connectEventArgs.Completed += OnConnectCompleted;

            try
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                var s = _socket;
                connectEventArgs.RemoteEndPoint = endPoint;

                if (Volatile.Read(ref _disposed) == 1)
                {
                    connectEventArgs.Dispose();
                    Interlocked.Exchange(ref _connectingState, 0);
                    _socket?.Dispose();
                    _socket = null;
                    error = SocketError.SocketError;
                    return false;
                }

                bool pending = s.ConnectAsync(connectEventArgs);
                if (pending)
                {
                    Interlocked.CompareExchange(ref _connectingState, 2, 1);
                    error = SocketError.Success;
                    return true;
                }

                ProcessConnect(connectEventArgs);
                error = SocketError.Success;
                return true;
            }
            catch (SocketException ex)
            {
                connectEventArgs.Dispose();
                Interlocked.Exchange(ref _connectingState, 0);
                _socket?.Dispose();
                _socket = null;
                error = ex.SocketErrorCode;
                return false;
            }
        }

        private void OnConnectCompleted(object? sender, SocketAsyncEventArgs e)
        {
            ProcessConnect(e);
        }

        /// <summary>
        /// Processes a completed connection attempt.
        /// </summary>
        /// <remarks>
        /// <para>
        /// On success: disposes the connection the field held (if any), wraps the
        /// socket in a <see cref="Connection"/>, and fires <see cref="OnConnected"/> —
        /// unless the connector was disposed in the meantime, in which case the
        /// connection is handed back to nothing.
        /// On failure: <see cref="FailAttempt"/> — which deliberately does not
        /// dispose the previous connection (see the success path below).
        /// </para>
        /// </remarks>
        private void ProcessConnect(SocketAsyncEventArgs e)
        {
            if (Interlocked.Exchange(ref _connectingState, 0) == 0)
            {
                e.Dispose();
                return;
            }

            SocketError outcome = e.SocketError;
            Socket? connected = e.ConnectSocket;
            e.Dispose();

            if (outcome != SocketError.Success)
            {
                FailAttempt(outcome);
                return;
            }

            IConnection? previous = _connection;
            var conn = new Connection(connected!, _options);
            _connection = conn;
            _socket = null;

            previous?.Dispose();

            if (Volatile.Read(ref _disposed) == 1)
            {
                _connection = null;
                conn.Dispose();
                return;
            }

            OnConnected?.Invoke(conn);
        }

        /// <summary>
        /// Single cleanup for the asynchronous failure path: disposes the attempt
        /// socket, clears the in-flight guard, and fires <see cref="OnConnectFailed"/>
        /// — subscriber-guarded against the disposal mark, and silent once it is set.
        /// </summary>
        private void FailAttempt(SocketError error)
        {
            Interlocked.Exchange(ref _connectingState, 0);

            _socket?.Dispose();
            _socket = null;

            if (Volatile.Read(ref _disposed) == 1)
                return;

            OnConnectFailed?.Invoke(error);
        }

        /// <summary>
        /// Stops the connector: no further attempt may start, an in-flight connect is
        /// abandoned (its socket is disposed, which aborts it, and the late completion exits
        /// at the guard without raising anything), and the connection this connector last
        /// produced is disposed. Idempotent.
        /// </summary>
        /// <remarks>
        /// Holds for an attempt that is between claiming and issuing before closing, per the
        /// close protocol, so a start cannot be left driving a socket call into a socket that
        /// is going away. An in-flight connect is never waited for: aborting it is safe, and
        /// waiting would make Dispose's duration the network's, not this object's.
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            var spin = new SpinWait();
            while (Volatile.Read(ref _connectingState) == 1)
                spin.SpinOnce();

            _connection?.Dispose();
            _connection = null;

            Interlocked.Exchange(ref _connectingState, 0);
            _socket?.Dispose();
            _socket = null;
        }
    }
}
