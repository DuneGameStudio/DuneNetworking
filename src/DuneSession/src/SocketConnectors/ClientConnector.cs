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

        // Subscribers run on socket-completion threads and must not throw:
        // a throw escapes the completion callback and crashes the process.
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
            // Synchronous rejections report through `error`, never through the event
            // and never with a throw: the return value is the channel for a call the
            // connector declined; the event carries asynchronous network outcomes.
            //
            // Guard against calls after Dispose — prevents ObjectDisposedException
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

            // Validate the endpoint BEFORE the claim: a caller error (an unparseable
            // address, an out-of-range port, or an IPv6 literal) must never enter the
            // in-flight region. An exception escaping from inside the claim would leave
            // the slot claimed with no owner, and Dispose holds for a claimed start —
            // so a bad argument would hang the connector's dispose. TryParse plus an
            // explicit port range and address-family check (the connect socket is
            // InterNetwork — IPv4) makes the validation exception-free: on failure the
            // call reports InvalidArgument and returns without touching any state (the
            // slot is idle, the socket is null) and without firing the event.
            if (!IPAddress.TryParse(address, out IPAddress? parsed)
                || port < 0 || port > 65535
                || parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                error = SocketError.InvalidArgument;
                return false;
            }

            IPEndPoint endPoint = new IPEndPoint(parsed, port);

            // Claim with a compare-and-set from idle only: a losing caller must not
            // write the slot — a plain exchange would clobber a state-2 (in-flight)
            // slot with its own 1 and leave a claim with no owner for Dispose's
            // hold to wait on forever.
            if (Interlocked.CompareExchange(ref _connectingState, 1, 0) != 0)
            {
                error = SocketError.SocketError;
                return false;
            }

            // A fresh SocketAsyncEventArgs per attempt: reusing one across overlapping
            // operations collides the callbacks (both share the object, and the first
            // to run clears the guard, so the other exits silently).
            var connectEventArgs = new SocketAsyncEventArgs();
            connectEventArgs.Completed += OnConnectCompleted;

            try
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                var s = _socket;
                connectEventArgs.RemoteEndPoint = endPoint;

                // Mutual confirmation with Dispose: Dispose holds for this claim
                // before it disposes the socket, and the start re-reads the
                // disposed flag after claiming. At least one side always sees the
                // other, so a start that proceeds is guaranteed to find the
                // socket alive — the dispose cannot land between this re-read and
                // the issue. (The local read above is non-null for the same
                // reason: it happens inside this claim, and Dispose cannot dispose
                // and null the field until its hold sees the claim released.) If
                // Dispose already ran, nothing is started: clean up locally and
                // bail.
                if (Volatile.Read(ref _disposed) == 1)
                {
                    connectEventArgs.Dispose();
                    // Clear the slot before the socket dispose: this is what
                    // releases a Dispose that is holding for this claim.
                    Interlocked.Exchange(ref _connectingState, 0);
                    _socket?.Dispose();
                    _socket = null;
                    error = SocketError.SocketError;
                    return false;
                }

                bool pending = s.ConnectAsync(connectEventArgs);
                if (pending)
                {
                    // The operation is now in the kernel: truly in flight, and a
                    // dispose may safely run over it (it aborts and the late
                    // completion exits at the guard). This transition is what
                    // releases any dispose that was holding for this claim.
                    // CAS, not Exchange: ProcessConnect can clear the slot before
                    // this line runs (instant connection); stamping 2 over the
                    // cleared slot would refuse every later connect forever.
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
                // Clear the slot first: this is what releases a Dispose that is
                // holding for this claim. The OS error rides out in `error` —
                // reported, never thrown.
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
            // Single winner per attempt. A late completion after Dispose exits
            // here — the socket (if any) already belongs to Dispose. A state of
            // 0 means Dispose cleared the slot first; both 1 (a synchronous
            // completion) and 2 (an in-flight one) are legitimate completions.
            if (Interlocked.Exchange(ref _connectingState, 0) == 0)
            {
                e.Dispose();
                return;
            }

            // Read the attempt's outcome BEFORE disposing the event object, and keep reading
            // only the locals afterwards. This is a per-attempt SocketAsyncEventArgs, and
            // Dispose returns it to the runtime's internal cache — where the next
            // TryConnect, which this method has already unblocked by clearing the slot above,
            // can take the very same instance and start writing its own operation into it.
            // Reading e.SocketError or e.ConnectSocket after Dispose therefore risks reading
            // another attempt's state: at best a wrong error code, at worst a null
            // ConnectSocket handed to new Connection(...), whose first move is socket.Connected
            // — a NullReferenceException on the completion thread, where nothing catches it.
            SocketError outcome = e.SocketError;
            Socket? connected = e.ConnectSocket;
            e.Dispose();

            if (outcome != SocketError.Success)
            {
                FailAttempt(outcome);
                return;
            }

            // A successful connect replaces whatever connection the field held,
            // and the replaced connection must be settled, not dropped: after a
            // remote FIN (the TCP end-of-file the peer sends when it closes its
            // side) the transport is marked dead and IsConnected reads false,
            // but nothing closes the socket — closing is the owner's (the
            // application's) job. An application that reconnects without
            // disposing its own reference would otherwise lose the connector's
            // only reference to a dead-but-undisposed connection: two segment
            // pools, two event objects, and a still-open half-closed socket,
            // all waiting on the application's reference or the finalizer. The
            // reference is captured before the overwrite, so no interleaving
            // can lose it, and it is disposed here — on the success path only.
            // A failed attempt must not dispose the previous connection: it may
            // be dead-but-undisposed, and disposing it would fire its
            // exactly-once Disconnected report as a side effect of a failed
            // reconnect. The application keeps ownership of a connection its
            // reconnect failed to replace.
            //
            // Safe against the dispose protocol: the replaced connection's
            // Dispose runs that connection's own protocol on its own socket and
            // transport — every flag it touches is internal to the old
            // connection (its own disposed guard, its own disconnect claim, its
            // own transport state). The only state shared with this connector is
            // the `connection` field, captured before the overwrite, so no
            // reference is lost. Dispose is idempotent on both objects, so if
            // the connector's own Dispose races this path the orderings are:
            // (a) Dispose reads the field before the overwrite — it disposes
            // the previous connection, and this path's previous?.Dispose() is
            // then a no-op; (b) Dispose reads it after — it disposes the new
            // connection, and this path's disposed re-read disposes the new one
            // too (a no-op) and hands nothing out, while the previous was
            // already disposed by the path. Every interleaving disposes the
            // previous connection effectively once and never leaks it.
            IConnection? previous = _connection;
            var conn = new Connection(connected!, _options);
            _connection = conn;
            _socket = null; // the connection owns the socket now

            previous?.Dispose();

            // Dispose may have run between operation completion and this callback:
            // hand nothing out in that case.
            if (Volatile.Read(ref _disposed) == 1)
            {
                _connection = null;
                conn.Dispose();
                return;
            }

            // Contract: the subscriber must not throw; a throw escapes the completion
            // callback and crashes the process.
            OnConnected?.Invoke(conn);
        }

        /// <summary>
        /// Single cleanup for the asynchronous failure path: disposes the attempt
        /// socket, clears the in-flight guard, and fires <see cref="OnConnectFailed"/>
        /// — subscriber-guarded against the disposal mark, and silent once it is set.
        /// </summary>
        private void FailAttempt(SocketError error)
        {
            // Clear the slot first: on the bail path this is what releases a
            // Dispose that is holding for this claim, before the socket dispose
            // below runs (racing disposes are harmless — disposing an
            // already-disposed socket is a no-op).
            Interlocked.Exchange(ref _connectingState, 0);

            _socket?.Dispose();
            _socket = null;

            if (Volatile.Read(ref _disposed) == 1)
                return;

            // Contract: the subscriber must not throw (a throw crashes the process).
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

            // Close protocol: hold for any start that is between claiming and
            // issuing — a close must never outrun that window, or the issue that
            // follows it would throw on the dead socket — and then proceed,
            // running over an in-flight connect. The held window contains no
            // blocking call, so the hold always resolves; an in-flight connect
            // is never waited for, because aborting it is safe (its late
            // completion exits at the guard).
            var spin = new SpinWait();
            while (Volatile.Read(ref _connectingState) == 1)
                spin.SpinOnce();

            _connection?.Dispose();
            _connection = null;

            // Abandon any in-flight connect: the socket dispose below aborts the
            // pending operation, and the cleared slot makes the late completion
            // exit silently in ProcessConnect.
            Interlocked.Exchange(ref _connectingState, 0);
            _socket?.Dispose();
            _socket = null;
        }
    }
}
