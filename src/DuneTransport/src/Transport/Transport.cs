using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Threading;
using DuneTransport.BufferManager;
using DuneTransport.Transport.Interface;

namespace DuneTransport.Transport
{
    /// <summary>
    /// Asynchronous socket transport with length-prefixed send and two-phase (header/payload) receive.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Wraps a connected <see cref="Socket"/> behind an event-based API for sending and
    /// receiving framed packets. Every packet is framed with a 2-byte little-endian
    /// length prefix.
    /// </para>
    /// <para>
    /// <b>Receive flow:</b> reads the 2-byte header first, reserves a correctly sized
    /// payload segment, receives the payload, and delivers the complete segment to
    /// the subscriber via <see cref="OnPacketReceived"/>.
    /// </para>
    /// <para>
    /// <b>Send flow:</b> the application reserves a segment via
    /// <see cref="TryReserveSendPacket"/>, writes the payload, then calls
    /// <see cref="SendAsync"/>, which prepends the length header and transmits.
    /// </para>
    /// <para>
    /// At most one send and one receive are in flight at a time; the operation
    /// slots are guarded with <see cref="Interlocked.CompareExchange"/> claims.
    /// </para>
    /// </remarks>
    public class Transport : ITransport
    {
        /// <summary>The size of the length-prefixed header in bytes (2 bytes, little-endian).</summary>
        private const int HeaderSize = 2;

        /// <summary>
        /// The largest payload the 2-byte length prefix can describe. A payload above this has no
        /// length the wire can carry, which is why the ceiling is a decline rather than a cast.
        /// </summary>
        public const int MaxFrameablePayload = ushort.MaxValue;

        private readonly Socket _socket;

        /// <summary>Segment pool that supplies receive operations with storage; a segment is leased per in-flight receive.</summary>
        private SegmentedBuffer _receiveBuffer { get; }

        /// <summary>Segment pool that supplies send operations with storage; a segment is leased per outgoing packet.</summary>
        private SegmentedBuffer _sendBuffer { get; }

        /// <summary>The phase an in-flight receive is in: the 2-byte header, or the payload that header announced.</summary>
        private enum ReceivePhase { Header, Payload }

        /// <summary>What a completed receive left for the thread that owns the read loop.</summary>
        /// <remarks>
        /// <see cref="Continue"/> and <see cref="Stop"/> are the two the loop has always
        /// had: keep receiving into the current segment, or the operation has settled.
        /// <see cref="Rearm"/> is the third, and it exists because the loop used to have
        /// no answer for a subscriber that asked for the next packet from inside the
        /// delivery callback. On a link with data already queued — loopback, a LAN peer,
        /// any sender that batches — the next read completes inline, so that call ran
        /// <c>ReceiveAsync → IssueReceive → ProcessReceive → subscriber → ReceiveAsync</c>
        /// and nested a stack frame per delivered packet: measured at one frame per
        /// packet, and the process aborted between 8,000 and 10,000 back-to-back
        /// deliveries on the default 1 MB stack. <see cref="Rearm"/> says "the packet is
        /// gone, another read is wanted, and the read is started here, on this frame", which
        /// keeps the depth constant however deep the peer's queue is. The want behind it comes
        /// from one of two places — the subscriber's own re-arm, or continuous mode's pump in
        /// <see cref="PumpNextReadIfContinuous"/> — and the loop does not care which: both have
        /// claimed the slot and reserved the header segment before returning this, and both leave
        /// the issue to the frame that has been running the burst.
        /// </remarks>
        private enum ReceiveFlow { Stop, Continue, Rearm }

        /// <summary>The thread running <see cref="OnPacketReceived"/> for this transport, or
        /// 0 when no delivery is in flight (thread ids start at 1, so 0 is unreachable).</summary>
        /// <remarks>
        /// The re-entrancy this exists to handle is same-thread by definition — a callback
        /// that calls <see cref="ReceiveAsync"/> is on the stack the delivery put it on — so
        /// the guard is scoped to that thread and nothing else. A call from another thread
        /// takes the ordinary path and gets the ordinary answer, which also closes the door
        /// on a lost re-arm: there is no window where one thread defers an arm that another
        /// thread was about to honour, because only the delivering thread's own call is ever
        /// deferred, and its own loop is always still there to honour it.
        /// </remarks>
        private int _deliveringThread;

        /// <summary>The thread running this transport's send-completion dispatch, or 0 when
        /// none is running. The send-side twin of <see cref="_deliveringThread"/>: an
        /// application that keeps its connection busy issues the next send from
        /// <see cref="OnPacketSent"/>, and on a link that takes the send immediately that
        /// completes inline — the same nesting, in the other direction.</summary>
        private int _sendingThread;

        /// <summary>A send begun from inside this transport's own send-completion dispatch
        /// and left for that dispatch's loop to issue: slot claimed, header written,
        /// segment held in <see cref="_currentSendingSegment"/>.</summary>
        private int _preArmedSend;

        /// <summary>The prepared frame (length prefix plus payload) of the send above.</summary>
        private Memory<byte> _preArmedSendMemory;

        /// <summary>A read begun by a re-arm from inside the delivery callback and left for
        /// the delivering loop to issue: slot claimed, header segment reserved, phase set.
        /// One flag, not a queue — the loop issues exactly one read, and a second arm
        /// attempt in the same callback is refused as already-pending, as always.</summary>
        private int _preArmed;

        /// <summary>Continuous receive mode: 0 = one arm per packet (the default), 1 = the
        /// transport begins the next read itself after every delivery.</summary>
        /// <remarks>
        /// Read once per delivered packet, at the point where a subscriber's re-arm would have
        /// been, and written only between deliveries — so it needs no more than
        /// <see cref="Volatile"/> to be correct. It is a decision about what happens <i>after</i> a
        /// delivery, which is why turning it on or off never touches the read in flight: the mode
        /// can change mid-burst and the packet being assembled is unaffected.
        /// </remarks>
        private int _continuous;

        /// <summary>The segment an in-flight receive is filling; default when no receive is active.</summary>
        private Segment _currentReceivingSegment;

        /// <summary>The segment an in-flight send is transmitting; default when no send is active.</summary>
        private Segment _currentSendingSegment;

        /// <summary>Phase of the in-flight receive (header or payload).</summary>
        private ReceivePhase _phase;

        /// <summary>Bytes received so far in the current phase.</summary>
        private int _receivedBytes;

        /// <summary>Bytes the current phase must receive in total (2 for the header, the declared length for the payload).</summary>
        private int _expectedBytes;

        /// <summary>Asynchronous I/O event object (<see cref="SocketAsyncEventArgs"/>) for the send direction.</summary>
        private readonly SocketAsyncEventArgs _sendEventArgs;

        /// <summary>Asynchronous I/O event object (<see cref="SocketAsyncEventArgs"/>) for the receive direction.</summary>
        private readonly SocketAsyncEventArgs _receiveEventArgs;

        /// <summary>Dispose mark: 0 = live, 1 = disposed. Set once, never cleared; read with <see cref="Volatile.Read"/>.</summary>
        private int _disposed;

        // Both operation slots below share one small state space. The distinction
        // that matters is which states a socket close may run over and which it may
        // not, and the newest state is the reason it is named rather than implied:
        // a re-arm asked for inside this transport's own completion callback holds
        // its claim across the rest of that callback, which is application code, and
        // application code is allowed to close this very connection.
        private const int OpFree = 0;        // nobody owns this direction
        private const int OpClaimed = 1;     // owner is about to issue: a close holds for it
        private const int OpInKernel = 2;    // issued: a close runs over it, aborting settles it
        private const int OpParked = 3;      // claimed by a re-arm waiting inside the callback:
                                             // a close must NOT hold for it (see CloseSocket)

        /// <summary>Send operation slot, one of <see cref="OpFree"/>,
        /// <see cref="OpClaimed"/>, <see cref="OpInKernel"/>, <see cref="OpParked"/>.
        /// The slot is cleared only by the operation's own completion (or the bail
        /// that settles instead of issuing), never by <see cref="Dispose"/>. Which
        /// state a close may run over is what the difference is for: a close may
        /// never outrun a <c>Claimed</c> starter (its issue would throw on the
        /// closed socket), may safely run over an <c>InKernel</c> operation — for a
        /// receive against a live peer the close is what settles it, so a close must
        /// not wait for that either — and must never wait on a <c>Parked</c> claim,
        /// whose holder is application code that may itself be closing this
        /// connection. See <see cref="CloseSocket"/>.</summary>
        private int _sendOpState;

        /// <summary>Receive operation slot, with the same four states, the same
        /// clearing rule and the same reason the states exist as
        /// <see cref="_sendOpState"/>.</summary>
        private int _receiveOpState;

        /// <summary>Connection mark: true while the socket is believed connected. Cleared by this transport's own error and FIN branches, and by <see cref="MarkDisconnected"/>.</summary>
        private volatile bool _isConnected = true;

        /// <inheritdoc />
        public bool IsConnected => _isConnected;

        /// <inheritdoc />
        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        /// <summary>
        /// Marks the transport dead on behalf of the socket's owner, which
        /// must call this before closing the socket — on a clean
        /// disconnect's completion, or when a disconnect start bails out
        /// because a dispose already claimed the connection. The entry
        /// checks and re-reads then reject any operation start with a
        /// disconnect report instead of throwing on the closed socket — a
        /// closed socket cannot be detected after the fact, so the mark is
        /// the only way a start can know the socket is gone.
        /// </summary>
        internal void MarkDisconnected()
        {
            _isConnected = false;
        }

        /// <inheritdoc />
        public bool ReceiveArmed => Volatile.Read(ref _receiveOpState) != OpFree;

        /// <inheritdoc />
        public bool SendArmed => Volatile.Read(ref _sendOpState) != OpFree;

        /// <inheritdoc />
        public int MaxPacketSize { get; }

        // All transport events run on socket-completion threads. Subscribers must not
        // throw: a throw escapes the completion callback and crashes the process.

        /// <summary>Raised when a packet send completes; the segment is already released back to the pool.</summary>
        public event Action<ITransport>? OnPacketSent;

        /// <summary>Raised when a send fails; segment ownership transfers to the subscriber, which retries or releases.</summary>
        public event Action<ITransport, Segment, TransportError>? OnPacketSendFailed;

        /// <summary>Raised when a complete packet arrives; segment ownership transfers to the subscriber, which must release it.</summary>
        public event Action<ITransport, Segment>? OnPacketReceived;

        /// <summary>Raised when a receive fails; any leased segment has already been released.</summary>
        public event Action<ITransport, TransportError>? OnPacketReceiveFailed;

        /// <summary>
        /// Creates a transport for an already-connected socket, with default pool sizing.
        /// </summary>
        /// <param name="socket">An already-connected socket to wrap.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="socket"/> is null.</exception>
        /// <remarks>
        /// <para>
        /// Creates one segment pool each for sending and receiving, and registers the
        /// asynchronous I/O completion handlers on per-direction
        /// <see cref="SocketAsyncEventArgs"/> instances.
        /// </para>
        /// <para>
        /// The socket must already be connected. Call <see cref="Dispose"/> when the
        /// transport is no longer needed.
        /// </para>
        /// </remarks>
        public Transport(Socket socket) : this(socket, new TransportOptions())
        {
        }

        /// <summary>
        /// Creates a transport for an already-connected socket with custom segment pool sizing.
        /// </summary>
        /// <param name="socket">An already-connected socket to wrap. Must not be null.</param>
        /// <param name="options">Segment pool sizing for the send and receive pools. Must not be null.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="socket"/> or <paramref name="options"/> is null.</exception>
        public Transport(Socket socket, TransportOptions options)
        {
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
            TransportOptions resolvedOptions = options ?? throw new ArgumentNullException(nameof(options));
            ValidateOptions(resolvedOptions);
            _sendBuffer = resolvedOptions.CreatePool();
            _receiveBuffer = resolvedOptions.CreatePool();

            // The ceiling a caller can actually use: whichever binds first, the slot once the length
            // prefix has taken its bytes, or the 2 bytes of length the wire offers at all.
            MaxPacketSize = Math.Min(MaxFrameablePayload, _sendBuffer.SegmentSize - HeaderSize);

            _sendEventArgs = new SocketAsyncEventArgs();
            _receiveEventArgs = new SocketAsyncEventArgs();

            _sendEventArgs.Completed += OnPacketSentEventHandler;
            _receiveEventArgs.Completed += OnPacketReceivedEventHandler;

            ApplyLatencyOption(resolvedOptions.NoDelay);
        }

        /// <summary>
        /// Rejects options that cannot describe a working connection.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A slot has to hold the 2-byte length prefix plus at least one payload byte, or the
        /// connection can never carry a frame. At the other end it must not be large enough to hold
        /// a payload the prefix cannot name: a slot of 65,538 bytes or more is, and until this check
        /// existed such a packet was accepted, its length cast down to 16 bits, and delivered to the
        /// peer as a short frame full of a long packet's bytes with nothing reported on either side.
        /// </para>
        /// <para>
        /// The pool sizing is checked here as well, because size × count is what allocates: that
        /// multiplication used to be able to wrap into a small positive number and hand back a tiny
        /// pool behind options that promised a large one.
        /// </para>
        /// <para>
        /// Construction is where this belongs rather than the data path: a caller that configured an
        /// impossible connection hears about it on the object it configured, once, instead of
        /// discovering it as a decline on every send — or, in the case that prompted this, not
        /// discovering it at all.
        /// </para>
        /// </remarks>
        private static void ValidateOptions(TransportOptions options)
        {
            if (options.SegmentCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(options),
                    $"SegmentCount must be positive; {options.SegmentCount} was configured.");

            if (options.SegmentSize < HeaderSize + 1)
                throw new ArgumentOutOfRangeException(nameof(options),
                    $"SegmentSize must hold a frame — {HeaderSize} length-prefix bytes plus at least one payload "
                    + $"byte — and {options.SegmentSize} cannot.");

            if (options.SegmentSize > MaxFrameablePayload + HeaderSize)
                throw new ArgumentOutOfRangeException(nameof(options),
                    $"SegmentSize must not exceed {MaxFrameablePayload + HeaderSize}: a larger slot holds payloads "
                    + $"whose length the {HeaderSize}-byte prefix cannot describe ({options.SegmentSize} configured).");

            long poolBytes = (long)options.SegmentSize * options.SegmentCount;
            if (poolBytes > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(options),
                    $"SegmentSize × SegmentCount must fit in one buffer; {poolBytes} bytes were configured.");
        }

        /// <summary>
        /// Puts <see cref="TransportOptions.NoDelay"/> on the socket this transport carries.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Applied here rather than in each connector because this is the one place every data socket
        /// passes through: <c>DuneSession.SocketConnectors.Connection</c> builds the transport for an accepted socket and
        /// for a connected one alike, so the listener's children, a client's socket, and a socket a
        /// caller wraps by hand all get the same setting.
        /// </para>
        /// <para>
        /// Applied in both directions, not only when turning Nagle off, so the socket ends up where
        /// the options say rather than where the caller happened to leave it.
        /// </para>
        /// <para>
        /// A socket that refuses the option is not turned into a construction failure. This runs
        /// inside the accept path on a socket-completion thread, where a throw from a per-connection
        /// object has nothing above it that can catch: one socket refusing a tuning knob must not
        /// take the process down. And the refusal has nowhere worth reporting to — a socket too far
        /// gone to set an option will say so on its first operation, through a failure channel that
        /// already exists.
        /// </para>
        /// </remarks>
        private void ApplyLatencyOption(bool noDelay)
        {
            try
            {
                _socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.NoDelay, noDelay ? 1 : 0);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <inheritdoc cref="ITransport.ReceiveAsync"/>
        public TransportError ReceiveAsync()
        {
            // Asked from inside this transport's own delivery callback, on the thread
            // running it. Beginning the read here is safe and worth doing — nothing in it
            // touches the socket — so every refusal it produces still comes back from this
            // call like any other: an exhausted pool, a dead connection, an arm already in
            // flight. What must not happen here is the ISSUE: issuing on this frame
            // re-enters the delivery already running, and a peer with data queued completes
            // those reads inline — one stack frame per delivered packet, until the process
            // aborted. So the begun read is handed to the delivering loop, which issues it
            // on its own frame.
            //
            // None then means what it always meant: this call armed the receive. The slot is
            // claimed and the header slot reserved by the time it returns; only the socket
            // call comes a few instructions later, on a frame that is not this one.
            if (Volatile.Read(ref _deliveringThread) == Environment.CurrentManagedThreadId)
            {
                if (!TryBeginReceive(parked: true, out TransportError nestedDecline))
                    return nestedDecline;

                Volatile.Write(ref _preArmed, 1);
                return TransportError.None;
            }

            if (!TryBeginReceive(parked: false, out TransportError decline))
                return decline;

            IssueReceive();
            return TransportError.None;
        }

        /// <inheritdoc cref="ITransport.IsContinuousReceive"/>
        public bool IsContinuousReceive => Volatile.Read(ref _continuous) == 1;

        /// <inheritdoc cref="ITransport.ReceiveContinuousAsync"/>
        public TransportError ReceiveContinuousAsync()
        {
            // The mode is up before the arm is made, not after: setting it once the arm had been
            // accepted would leave a window in which the read this call armed could deliver its
            // packet — on this thread, inline, before the next line ran — and be answered by a
            // pump that had not been told to exist yet. A declined arm restores what this call
            // found, so a caller that was told "no" is looking at exactly the transport it asked.
            int modeBefore = Interlocked.Exchange(ref _continuous, 1);

            TransportError decline = ReceiveAsync();
            if (decline != TransportError.None && modeBefore == 0)
                Volatile.Write(ref _continuous, 0);

            return decline;
        }

        /// <inheritdoc cref="ITransport.StopContinuousReceive"/>
        public bool StopContinuousReceive()
        {
            // One exchange and it is done. Nothing here touches the read in flight: withdrawing a
            // socket operation the kernel already owns would mean waiting for it or aborting the
            // connection, and "stop queueing me more packets" is neither of those. The pump looks
            // at this flag once per delivered packet, after the callback has returned, which is
            // also what lets a handler stop the pump mid-packet and keep the packet it holds.
            return Interlocked.Exchange(ref _continuous, 0) == 1;
        }

        /// <summary>
        /// Claims the receive slot and gets the transport ready to read one packet:
        /// reserves the header segment and sets the phase, or settles the claim and
        /// returns the reason it could not. Does not touch the socket — the caller
        /// issues, which is what lets the read loop begin the next operation from its
        /// own frame instead of calling back into itself.
        /// </summary>
        /// <param name="decline">Why the start was refused, when this returns false.</param>
        /// <param name="parked">
        /// True when this begin is the re-arm made from inside this transport's own
        /// delivery callback and the issue will therefore wait for that callback to
        /// return. The claim is then taken in <see cref="OpParked"/> rather than
        /// <see cref="OpClaimed"/>, which is what tells a close landing in that
        /// window not to wait for a holder it would be deadlocking on.
        /// </param>
        /// <returns><c>true</c> when the slot is claimed and a read may be issued.</returns>
        /// <remarks>
        /// Declines are returned, never announced (see SendAsync for why): the
        /// caller is the one who asked, on the thread that has to decide what to
        /// do next. The reserved segment on the pool-exhausted and re-read paths
        /// is this transport's own, so those branches still release it here.
        /// </remarks>
        private bool TryBeginReceive(bool parked, out TransportError decline)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                decline = TransportError.ObjectDisposed;
                return false;
            }
            if (!IsConnected)
            {
                decline = TransportError.SocketDisconnected;
                return false;
            }
            // A parked claim is taken straight into its own state: there is no
            // instant in which a closer could see it as a plain claim and hold for
            // it, because from here on the holder is the callback, not this method.
            if (Interlocked.CompareExchange(ref _receiveOpState, parked ? OpParked : OpClaimed, OpFree) != 0)
            {
                decline = TransportError.ReceiveAlreadyPending;
                return false;
            }

            if (!_receiveBuffer.TryReserveSegment(out Segment newSegment))
            {
                Interlocked.Exchange(ref _receiveOpState, OpFree);
                decline = TransportError.PoolExhausted;
                return false;
            }

            _currentReceivingSegment = newSegment;
            _phase = ReceivePhase.Header;
            _expectedBytes = HeaderSize;
            _receivedBytes = 0;

            // Mutual confirmation, re-read side. A dispose or a disconnect that
            // ran in the gap between the entry checks above and here has marked
            // this transport dead; the re-read sees the mark and bails: release
            // the segment, settle the claim, close the socket (the wait inside
            // holds for a starter on the other side, so no starter is outrun),
            // dispose the event object (the Dispose sweep may have skipped it,
            // seeing this claim; no later operation will ever use it — every
            // future start is rejected by the entry checks), and report.
            // Issuing instead would throw in the socket call; the re-read makes
            // that state unreachable.
            if (Volatile.Read(ref _disposed) == 1)
            {
                _currentReceivingSegment.Release();
                Interlocked.Exchange(ref _receiveOpState, OpFree);
                CloseSocket();
                _receiveEventArgs.Dispose();
                decline = TransportError.ObjectDisposed;
                return false;
            }
            if (!IsConnected)
            {
                // Settle without closing. The mark may be this transport's own
                // (a socket error or a FIN settled the connection) while the
                // socket is still open; its owner closes it later through its
                // own protocol, and a close here is what would make the
                // owner's next socket call throw. If the mark is the owner's
                // (a disconnect in progress), the owner's close is already on
                // its way. Either way, the close belongs to the owner.
                _currentReceivingSegment.Release();
                Interlocked.Exchange(ref _receiveOpState, OpFree);
                decline = TransportError.SocketDisconnected;
                return false;
            }

            // The re-reads passed: no mark is set and the socket is live, and the claim
            // is still held — a close waits for the claimed state, so no close can land
            // between here and the issue the caller is about to make.
            decline = TransportError.None;
            return true;
        }

        /// <summary>
        /// Issues the next socket receive, processing synchronous completions inline,
        /// and owning every re-arm made from inside a delivery callback.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Loops while completions arrive synchronously, processing each without
        /// returning to the caller — a fast connection pays no thread-pool round trip.
        /// </para>
        /// <para>
        /// That loop is also what keeps the stack flat. A subscriber that re-arms from
        /// the delivery callback is asking for another pass of exactly this loop, so the
        /// request is turned into one more turn of it (see <see cref="ReceiveFlow.Rearm"/>)
        /// rather than a nested call: however much the peer has queued, this frame runs
        /// the whole burst. It is entered with the slot claimed, and each turn either
        /// leaves it claimed (about to issue), in flight, or settled.
        /// </para>
        /// <para>
        /// A socket error releases the current segment and clears the operation slot
        /// before returning. The socket call itself can no longer throw: the caller
        /// re-reads the dispose and disconnect marks after claiming, and a close holds
        /// for the claimed state across the re-read and the issue, so this runs only
        /// on a live socket.
        /// </para>
        /// </remarks>
        private void IssueReceive()
        {
            _receiveEventArgs.SetBuffer(
                _currentReceivingSegment.Memory.Slice(_receivedBytes, _expectedBytes - _receivedBytes));

            // Nothing is caught but the two ways the socket itself can be gone
            // (below). The socket call throws SocketException for a dead
            // connection and ObjectDisposedException for a closed socket object,
            // SetBuffer cannot throw for a valid slice, and ProcessReceive either
            // returns or fires its reports with the slot and segment already
            // settled. A throw escaping this loop can therefore only come from a
            // failure-report subscriber — a bug that must propagate, not be
            // masked.
            while (true)
            {
                bool pending;
                try
                {
                    pending = _socket.ReceiveAsync(_receiveEventArgs);
                }
                catch (SocketException ex)
                {
                    // The same socket error as the completion branch, observed
                    // synchronously: the connection is dead, so mark it (the
                    // completion branch does the same), settle, and report.
                    _currentReceivingSegment.Release();
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    _isConnected = false;
                    OnPacketReceiveFailed?.Invoke(this, ClassifySocketFailure(ex.SocketErrorCode));
                    return;
                }
                catch (ObjectDisposedException)
                {
                    // The socket object is gone. Its owner is meant to mark this
                    // transport dead before closing it — the marks above make the dead
                    // state unreachable from a normal start — so reaching this branch
                    // means a close landed inside the one window where a claim is held
                    // across application code: a re-arm parked in the delivery callback.
                    // It is caught because an unhandled throw here is on a
                    // socket-completion thread, where the process dies with it, and it
                    // reports because a connection that stopped existing is news the
                    // application has to hear even when it was the one that closed it.
                    _currentReceivingSegment.Release();
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    _isConnected = false;
                    OnPacketReceiveFailed?.Invoke(this, TransportError.ObjectDisposed);
                    return;
                }

                if (pending)
                {
                    // The operation is now in the kernel: truly in flight,
                    // and a close may safely run over it (it aborts and
                    // settles through a branch). This transition is what
                    // releases any close that was waiting on this claim.
                    Interlocked.Exchange(ref _receiveOpState, OpInKernel);
                    return;
                }

                switch (ProcessReceive(_receiveEventArgs))
                {
                    case ReceiveFlow.Stop:
                        return;

                    case ReceiveFlow.Rearm:
                        // Somebody wants the next packet — the subscriber re-armed from inside
                        // the callback, or continuous mode's pump decided to — and either way the
                        // slot was already claimed and the header segment reserved before that
                        // answer came back. The one thing it could not do was issue. So there is
                        // nothing to decide here: point the buffer at the header and go round
                        // again. This one frame runs the whole burst, however long the peer's
                        // queue is.
                        Volatile.Write(ref _preArmed, 0);

                        // Nothing above this line ran application code, but a claim made by a
                        // re-arm inside the callback was held across the whole rest of that
                        // callback — which does, and which may have marked this transport dead or
                        // closed the socket outright. So the marks are re-read before the issue,
                        // exactly as a fresh start re-reads them, and the claim is put into the
                        // claimed state here so that a close starting from now holds for the
                        // issue (see CloseSocket). A claim that comes from the pump is already in
                        // that state — nothing of ours is on the stack above it — and writing it
                        // again is simply the same guarantee for both.
                        if (Volatile.Read(ref _disposed) == 1)
                        {
                            _currentReceivingSegment.Release();
                            Interlocked.Exchange(ref _receiveOpState, OpFree);
                            CloseSocket();
                            _receiveEventArgs.Dispose();
                            OnPacketReceiveFailed?.Invoke(this, TransportError.ObjectDisposed);
                            return;
                        }

                        if (!IsConnected)
                        {
                            // Settle without closing: the mark may be this transport's
                            // own, in which case the socket is still open and its owner
                            // closes it later through its own protocol.
                            _currentReceivingSegment.Release();
                            Interlocked.Exchange(ref _receiveOpState, OpFree);
                            OnPacketReceiveFailed?.Invoke(this, TransportError.SocketDisconnected);
                            return;
                        }

                        Interlocked.Exchange(ref _receiveOpState, OpClaimed);
                        break;

                    default:
                        // Partial phase, or header read and payload segment reserved:
                        // same segment, same operation, point the buffer at what is left.
                        break;
                }

                _receiveEventArgs.SetBuffer(
                    _currentReceivingSegment.Memory.Slice(_receivedBytes, _expectedBytes - _receivedBytes));
            }
        }

        private void OnPacketReceivedEventHandler(object? sender, SocketAsyncEventArgs e)
        {
            // The completed operation is no longer in the kernel. If it
            // settles, ProcessReceive has cleared the slot by the time it
            // returns; if it returns true, the slot is still set and this
            // re-issue must hold a claim for its whole duration.
            var flow = ProcessReceive(e);

            if (flow == ReceiveFlow.Rearm)
            {
                // The delivery has unwound back to this frame, and the re-arm the callback
                // made is already begun, so this only has to issue it; the loop inside then
                // owns every delivery after that. Any refusal the re-arm met went back to
                // the thread that asked, so there is nothing to report here.
                Volatile.Write(ref _preArmed, 0);
                IssueReceive();
                return;
            }

            if (flow == ReceiveFlow.Continue)
            {
                // Re-issue with the same shape as a fresh start: claim,
                // re-read, issue. The claim is what holds any close off
                // while the issue is being set up — a close waiting on it
                // cannot close the socket between this re-read and the
                // issue. The re-read bails instead of issuing if a close
                // already marked the transport dead while this completion
                // was being processed.
                Interlocked.Exchange(ref _receiveOpState, OpClaimed);
                if (Volatile.Read(ref _disposed) == 1)
                {
                    _currentReceivingSegment.Release();
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    CloseSocket();
                    _receiveEventArgs.Dispose();
                    OnPacketReceiveFailed?.Invoke(this, TransportError.ObjectDisposed);
                    return;
                }
                if (!IsConnected)
                {
                    // Settle without closing — same reasoning as the fresh
                    // start: the mark may be this transport's own (either
                    // direction's error or FIN branch), in which case the
                    // socket is still open and its owner closes it later
                    // through its own protocol. If the mark is the
                    // owner's, the owner's close is already on its way.
                    _currentReceivingSegment.Release();
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    OnPacketReceiveFailed?.Invoke(this, TransportError.SocketDisconnected);
                    return;
                }
                IssueReceive();
            }
        }

        /// <summary>
        /// Processes a completed receive operation, advancing the two-phase (header/payload) pipeline.
        /// </summary>
        /// <param name="onReceived">The asynchronous event arguments of the completed receive operation.</param>
        /// <returns>
        /// <see cref="ReceiveFlow.Continue"/> when the same operation must keep receiving
        /// (partial phase, or a header that just reserved its payload segment),
        /// <see cref="ReceiveFlow.Stop"/> when the operation has settled, and
        /// <see cref="ReceiveFlow.Rearm"/> when the packet was delivered and the
        /// subscriber asked for the next one from inside the callback.
        /// </returns>
        /// <remarks>
        /// <para>
        /// Two-phase receive:
        /// <list type="number">
        ///   <item><b>Header phase:</b> Reads 2 bytes (little-endian payload length). Validates length, reserves payload segment.</item>
        ///   <item><b>Payload phase:</b> Reads the declared payload length. On completion, slices segment and fires <see cref="OnPacketReceived"/>.</item>
        /// </list>
        /// </para>
        /// <para>
        /// Early exits: dispose race (silent release), socket error, graceful close (FIN).
        /// </para>
        /// </remarks>
        private ReceiveFlow ProcessReceive(SocketAsyncEventArgs onReceived)
        {
            // Dispose raced with this callback. Release is idempotent, so a sweep
            // that already released this segment is a no-op. Close the socket
            // (the close protocol holds for any claimed starter, then closes)
            // and dispose the event object: the teardown side marked the
            // transport dead and its close is settled by the completions, so
            // this one settles it. The event object is this transport's own;
            // disposing it is idempotent, so a sweep that ran first is safe.
            if (Volatile.Read(ref _disposed) == 1)
            {
                Interlocked.Exchange(ref _receiveOpState, OpFree);
                _currentReceivingSegment.Release();
                CloseSocket();
                _receiveEventArgs.Dispose();
                return ReceiveFlow.Stop;
            }

            // Socket-level error → release, bubble, stop. The connection is
            // dead (a hard error tears it down), so mark it; the socket
            // itself is left to its owner to close.
            if (onReceived.SocketError != SocketError.Success)
            {
                Interlocked.Exchange(ref _receiveOpState, OpFree);
                _currentReceivingSegment.Release();
                _isConnected = false;
                OnPacketReceiveFailed?.Invoke(this, ClassifySocketFailure(onReceived.SocketError));
                return ReceiveFlow.Stop;
            }

            // Graceful close (FIN) — regardless of current phase. The
            // connection is dead; the socket is left open for its owner to
            // close (the owner's close follows the close protocol, so it
            // cannot outrun a starter).
            if (onReceived.BytesTransferred == 0)
            {
                Interlocked.Exchange(ref _receiveOpState, OpFree);
                _currentReceivingSegment.Release();
                _isConnected = false;
                OnPacketReceiveFailed?.Invoke(this, TransportError.SocketDisconnected);
                return ReceiveFlow.Stop;
            }

            _receivedBytes += onReceived.BytesTransferred;

            // Partial phase — keep reassembling with the same segment.
            if (_receivedBytes < _expectedBytes)
            {
                return ReceiveFlow.Continue;
            }

            if (_phase == ReceivePhase.Header)
            {
                ushort payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(_currentReceivingSegment.Memory.Span);

                // Done with the header segment regardless of the next branch.
                _currentReceivingSegment.Release();

                // Protocol violation: zero-length payload.
                if (payloadLength == 0)
                {
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    OnPacketReceiveFailed?.Invoke(this, TransportError.ProtocolError);
                    return ReceiveFlow.Stop;
                }

                // Protocol violation: payload larger than a segment.
                if (payloadLength > _receiveBuffer.SegmentSize)
                {
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    OnPacketReceiveFailed?.Invoke(this, TransportError.ProtocolError);
                    return ReceiveFlow.Stop;
                }

                // Reserve payload segment.
                if (!_receiveBuffer.TryReserveSegment(out Segment payloadSegment))
                {
                    Interlocked.Exchange(ref _receiveOpState, OpFree);
                    OnPacketReceiveFailed?.Invoke(this, TransportError.PoolExhausted);
                    return ReceiveFlow.Stop;
                }

                _currentReceivingSegment = payloadSegment;
                _phase = ReceivePhase.Payload;
                _expectedBytes = payloadLength;
                _receivedBytes = 0;
                return ReceiveFlow.Continue;
            }

            // Payload complete. Slice to actual payload length.
            _currentReceivingSegment.Memory = _currentReceivingSegment.Memory.Slice(0, _expectedBytes);

            // Hand off ownership: capture locally and clear the field, then clear
            // the in-flight flag before the subscriber runs so a handler that
            // re-arms via ReceiveAsync finds the slot free. A racing Dispose
            // releases whatever the field holds without clearing it (release is
            // idempotent), so it either releases this segment — harmless, the
            // pool is frozen once disposed, nothing can re-lease it — or a
            // default.
            var segmentToDeliver = _currentReceivingSegment;
            _currentReceivingSegment = default;
            Interlocked.Exchange(ref _receiveOpState, OpFree);

            // One read of the slot (the send-failure report above says why). With no
            // taker the payload has nowhere to go, and dropping it would leak a
            // segment out of this transport's receive pool for good, so it goes back.
            //
            // Contract: the subscriber must not throw. A throw escapes the
            // socket-completion callback and crashes the process by design.
            var received = OnPacketReceived;
            if (received != null)
            {
                // The mark has to be up before the call and down after it, whatever the
                // subscriber does: it may re-arm here (the normal receive loop), it may
                // throw (a bug it must not be able to hide), or it may hand the packet
                // to another thread that re-arms later (which is not a re-arm from here).
                // The mark is up before the call and down after it, whatever the subscriber
                // does: it may re-arm from here (the ordinary receive loop, and the case
                // this exists for), it may hand the packet to another thread that re-arms
                // later (not a re-entrant call, so not deferred), or it may throw — a bug
                // this library documents as taking the process down rather than being
                // swallowed here.
                Volatile.Write(ref _preArmed, 0);
                Volatile.Write(ref _deliveringThread, Environment.CurrentManagedThreadId);
                try
                {
                    received(this, segmentToDeliver);
                }
                finally
                {
                    Volatile.Write(ref _deliveringThread, 0);
                }

                return Volatile.Read(ref _preArmed) == 1
                    ? ReceiveFlow.Rearm
                    : PumpNextReadIfContinuous();
            }

            segmentToDeliver.Release();
            return ReceiveFlow.Stop;
        }

        /// <summary>
        /// The continuous-mode counterpart of a subscriber's re-arm: begins the next read from
        /// the delivering frame and asks the loop to issue it.
        /// </summary>
        /// <returns>
        /// <see cref="ReceiveFlow.Rearm"/> when this transport is in continuous mode and the next
        /// read is begun, <see cref="ReceiveFlow.Stop"/> otherwise — which includes the mode being
        /// on and the begin failing, since a read that could not be begun has nothing for the loop
        /// to issue.
        /// </returns>
        /// <remarks>
        /// <para>
        /// This is the whole of continuous mode: the decision that a subscriber's
        /// <see cref="ReceiveAsync"/> used to make, made here instead, on the frame that has been
        /// running the burst since its first packet. Everything the re-arm path already guaranteed
        /// about the stack, the slot and the pool is therefore inherited rather than reinvented.
        /// </para>
        /// <para>
        /// The claim is taken in the open (<see cref="OpClaimed"/>), not parked: the delivery
        /// callback has returned by this point, so no application frame of ours is still running
        /// underneath the claim, and an ordinary close may hold for it exactly as it holds for a
        /// fresh start.
        /// </para>
        /// <para>
        /// What a decline means depends on which decline it was, because they say different things
        /// about who owns this connection now:
        /// <list type="bullet">
        ///   <item><see cref="TransportError.ReceiveAlreadyPending"/> — another thread asked for
        ///   this packet and got it. The mode ends there: an application that arms the next read by
        ///   hand has taken the pump's job, and a pump that stayed on would be a second owner of a
        ///   slot that has one.</item>
        ///   <item><see cref="TransportError.PoolExhausted"/> — backpressure, not a decision. The
        ///   mode stays on record and the reading stops where the pool ran dry; the subscriber that
        ///   holds the segments releases some and arms one read, and the pump carries on from
        ///   there. This pump never waits, polls or retries for a slot.</item>
        ///   <item>Disposed or disconnected — the connection is over and whatever ends it reports
        ///   why. There is nothing to resume, so the mode is simply left as the application set
        ///   it.</item>
        /// </list>
        /// </para>
        /// </remarks>
        private ReceiveFlow PumpNextReadIfContinuous()
        {
            if (Volatile.Read(ref _continuous) == 0)
                return ReceiveFlow.Stop;

            if (TryBeginReceive(parked: false, out TransportError decline))
            {
                Volatile.Write(ref _preArmed, 1);
                return ReceiveFlow.Rearm;
            }

            if (decline == TransportError.ReceiveAlreadyPending)
            {
                // The pump lost the slot to a hand-armed read, which is that reader taking the
                // connection back. Nothing to report: the thread that armed the read got its own
                // answer, and this connection has an owner for the next packet.
                Volatile.Write(ref _continuous, 0);
                return ReceiveFlow.Stop;
            }

            if (decline == TransportError.PoolExhausted)
            {
                // Backpressure the subscriber caused and can alone cure. Silence here is the one
                // failure mode of this mode that would be invisible from outside: the pump has
                // stopped reading, no packet is coming, and an application watching only its own
                // delivery callback cannot tell a quiet peer from a stalled pump. So it is said
                // once — no timer, no retry, no second report until someone arms again — and the
                // mode stays on record so the arm that resumes reading resumes pumping.
                OnPacketReceiveFailed?.Invoke(this, TransportError.PoolExhausted);
            }

            // Disposed or disconnected: whatever ended the connection has reported it its own way,
            // and the mode is left exactly as the application set it.
            return ReceiveFlow.Stop;
        }

        /// <inheritdoc cref="ITransport.TryReserveSendPacket(out Segment)"/>
        public bool TryReserveSendPacket(out Segment segment)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                segment = default;
                return false;
            }
            if (!_sendBuffer.TryReserveSegment(out segment))
                return false;

            segment.Memory = segment.Memory.Slice(HeaderSize);
            return true;
        }

        /// <inheritdoc cref="ITransport.SendAsync(Segment, int)"/>
        public TransportError SendAsync(Segment packet, int packetSize)
        {
            // Every decline below is observed before the send slot is claimed (or the
            // claim is given straight back), so the caller still owns the segment and
            // releases it itself. A decline fires no event: it is a synchronous answer
            // to a synchronous call, which is the rule every other entry point in this
            // library follows ("No event fires for a declined start; the out parameter
            // is its only failure channel"). Reporting declines through
            // OnPacketSendFailed re-entered the caller's own failure handler inside its
            // own call, and lost the segment whenever nobody happened to be subscribed.
            if (Volatile.Read(ref _disposed) == 1)
                return TransportError.ObjectDisposed;

            if (!IsConnected)
                return TransportError.SocketDisconnected;

            // Asked before the send slot is claimed, because nothing needs claiming to know the
            // answer: this payload cannot go on this connection whatever the socket is doing.
            //
            // Casting to uint covers a negative length with the same decline, and the ceiling is the
            // smaller of the two limits that exist here — the slot and the length prefix — so the
            // prefix write below is never handed a length it has to shrink. Before this check the
            // prefix was written with (ushort)packetSize and said nothing when it truncated: a
            // 66,000-byte packet left as a 464-byte frame.
            if ((uint)packetSize > (uint)MaxPacketSize)
                return TransportError.PacketTooLarge;

            if (Interlocked.CompareExchange(ref _sendOpState, 1, 0) != 0)
                return TransportError.SendAlreadyPending;

            // A length this transport can frame is by definition within the slot, so a refusal here
            // is no longer about size: it means the segment handed over is not a slot of this pool.
            if (!packet.TryGetMemory(packetSize + HeaderSize, out Memory<byte> memory))
            {
                Interlocked.Exchange(ref _sendOpState, OpFree);
                return TransportError.InvalidSegment;
            }

            // Exact rather than hopeful: the ceiling above has already refused anything the prefix
            // cannot hold, so this cast cannot lose a bit.
            BinaryPrimitives.WriteUInt16LittleEndian(memory.Span.Slice(0, HeaderSize), (ushort)packetSize);

            _currentSendingSegment = packet;

            // Mutual confirmation, re-read side. A dispose or a disconnect that
            // ran in the gap between the entry checks above and here has marked
            // this transport dead; the re-read sees the mark and bails: settle
            // the claim, close the socket (the wait inside holds for a starter
            // on the other side, so no starter is outrun), dispose the event
            // object (the Dispose sweep may have skipped it, seeing this claim;
            // no later operation will ever use it), and hand the segment to the
            // subscriber to release, matching the other send-failure reports.
            // Issuing instead would throw in the socket call; the re-read makes
            // that state unreachable.
            if (Volatile.Read(ref _disposed) == 1)
            {
                _currentSendingSegment = default;
                Interlocked.Exchange(ref _sendOpState, OpFree);
                CloseSocket();
                _sendEventArgs.Dispose();
                return TransportError.ObjectDisposed;
            }
            if (!IsConnected)
            {
                // Settle without closing — same reasoning as the receive
                // side: the mark may be this transport's own (either
                // direction's error or FIN branch), in which case the
                // socket is still open and its owner closes it later
                // through its own protocol. If the mark is the owner's
                // (a disconnect in progress), the owner's close is already
                // on its way. Either way, the close belongs to the owner.
                _currentSendingSegment = default;
                Interlocked.Exchange(ref _sendOpState, OpFree);
                return TransportError.SocketDisconnected;
            }

            // The re-reads passed: no mark is set and the socket is live.
            // Issued from inside this transport's own send-completion dispatch, on the
            // thread running it. Everything above still happened — the size was checked,
            // the prefix was written, the slot was claimed — so every refusal this call
            // could meet has already come back from it, as it always did. What moves to
            // the dispatching frame is the socket call, because that call is the one that
            // would re-enter the completion already running: on loopback (and against any
            // peer that batches) a send completes inline, so pumping from OnPacketSent
            // nested a stack frame per send until the process died.
            if (Volatile.Read(ref _sendingThread) == Environment.CurrentManagedThreadId)
            {
                _preArmedSendMemory = memory;
                Volatile.Write(ref _preArmedSend, 1);

                // The claim taken above was made from inside the send handler, and the
                // frame it holds now waits there for that handler to return. Marking it
                // parked is what keeps a close from holding for it: the holder is
                // application code, which may be the very code closing this connection.
                Interlocked.Exchange(ref _sendOpState, OpParked);
                return TransportError.None;
            }

            return IssueSend(memory, answering: true);
        }

        /// <summary>
        /// Issues a prepared frame and keeps issuing while its inline completions keep
        /// handing this frame another one.
        /// </summary>
        /// <param name="first">The prepared frame (prefix plus payload) to issue.</param>
        /// <param name="answering">
        /// True when a caller is waiting on this frame's return value — the ordinary
        /// <see cref="SendAsync"/> path. False when the frame was reached from a socket
        /// completion, where there is nobody to answer and a failure has to be reported.
        /// </param>
        /// <remarks>
        /// <para>
        /// One frame runs the whole queue. A completion that arrives inline fires
        /// <see cref="OnPacketSent"/>; an application that responds by sending again has its
        /// frame claimed and held here, and it is issued on the next turn of this loop
        /// rather than on a nested call. See <see cref="_sendingThread"/>.
        /// </para>
        /// <para>
        /// No outer catch: the socket call throws only <see cref="SocketException"/>, and a
        /// throw from a completion handler is a subscriber bug that must propagate rather
        /// than be masked.
        /// </para>
        /// </remarks>
        private TransportError IssueSend(Memory<byte> first, bool answering)
        {
            Memory<byte> outgoing = first;
            bool holdsAnswer = answering;

            while (true)
            {
                TransportError failure = TransportError.None;

                // A frame nobody is waiting on was claimed inside this transport's own
                // send handler and has been held there while the application finished
                // with it, so a close may have landed in that window: re-read the marks
                // the way a fresh start does and settle this frame rather than issue it.
                // Then take the slot off the parked state, so that a close starting from
                // here holds for the issue below (see CloseSocket).
                if (!holdsAnswer)
                {
                    if (Volatile.Read(ref _disposed) == 1)
                        return SettleParkedSend(TransportError.ObjectDisposed, closeAndDispose: true);

                    if (!IsConnected)
                        return SettleParkedSend(TransportError.SocketDisconnected, closeAndDispose: false);

                    Interlocked.Exchange(ref _sendOpState, OpClaimed);
                }

                try
                {
                    _sendEventArgs.SetBuffer(outgoing);
                    if (_socket.SendAsync(_sendEventArgs))
                    {
                        // In the kernel: truly in flight, and a close may run over that.
                        Interlocked.Exchange(ref _sendOpState, OpInKernel);
                        return TransportError.None;
                    }

                    ProcessSend(_sendEventArgs);
                }
                catch (SocketException ex)
                {
                    // The same socket error as the completion branch, observed
                    // synchronously: the connection is dead, so mark it and settle. The
                    // attempt never reached the kernel.
                    failure = ClassifySocketFailure(ex.SocketErrorCode);
                }
                catch (ObjectDisposedException)
                {
                    // The socket object is gone under a frame whose caller was already
                    // answered — see the receive loop for why this is caught at all. It
                    // goes out on the failure channel like any other accepted send's
                    // death, so the subscriber gets its segment back either way.
                    failure = TransportError.ObjectDisposed;
                }

                if (failure != TransportError.None)
                {
                    if (holdsAnswer)
                    {
                        // A decline: the caller keeps the segment and the answer comes
                        // back as this return value, exactly as it always did.
                        _currentSendingSegment = default;
                        Interlocked.Exchange(ref _sendOpState, OpFree);
                        _isConnected = false;
                        return failure;
                    }

                    // A send whose caller was already told "accepted" — its frame came
                    // from a completion — so this is an async outcome: it goes out on the
                    // failure channel with the segment, the way any accepted send's
                    // failure does. Dropping the segment here would leak it out of the pool.
                    var stranded = _currentSendingSegment;
                    _currentSendingSegment = default;
                    Interlocked.Exchange(ref _sendOpState, OpFree);
                    _isConnected = false;
                    var sendFailed = OnPacketSendFailed;
                    if (sendFailed != null) sendFailed(this, stranded, failure);
                    else stranded.Release();
                }

                // Whether the marks say this connection is gone is asked once per frame,
                // at the top of the turn below, and it is asked of every frame that was
                // parked in the send handler — which includes a frame a subscriber handed
                // over while reading the failure report just above, on a connection this
                // loop has now marked dead. Asking it here as well would ask it of a slot
                // that may hold no segment at all.
                if (Volatile.Read(ref _preArmedSend) != 1)
                    return TransportError.None;

                Volatile.Write(ref _preArmedSend, 0);
                outgoing = _preArmedSendMemory;
                holdsAnswer = false;   // from here on the frames belong to completions, not to a caller
            }
        }

        /// <summary>
        /// Settles a parked send frame this transport can no longer issue.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The frame's caller was already answered with "accepted" — it came from a send
        /// handler, not from a caller holding a return value — so the segment goes back the
        /// way every accepted send's failure goes back: to the subscriber with the reason,
        /// or to the pool when nobody is listening. Dropping it here would take it out of
        /// this transport's pool for good.
        /// </para>
        /// <para>
        /// The slot is cleared before the socket is closed, because the close holds for a
        /// claimed slot and this frame is that claim. <paramref name="closeAndDispose"/> is
        /// only set for the disposed mark: a mere disconnect mark may be this transport's
        /// own, leaving the live socket to its owner's close protocol.
        /// </para>
        /// </remarks>
        private TransportError SettleParkedSend(TransportError reason, bool closeAndDispose)
        {
            var stranded = _currentSendingSegment;
            _currentSendingSegment = default;
            Interlocked.Exchange(ref _sendOpState, OpFree);

            if (closeAndDispose)
            {
                CloseSocket();
                _sendEventArgs.Dispose();
            }

            var sendFailed = OnPacketSendFailed;
            if (sendFailed != null) sendFailed(this, stranded, reason);
            else stranded.Release();

            return TransportError.None;
        }

        private void OnPacketSentEventHandler(object? sender, SocketAsyncEventArgs e)
        {
            ProcessSend(e);

            // A completion that arrived on the pool can be re-armed from the handler too.
            // That call claimed its slot and left the frame here; this is the frame that
            // issues it, and there is no caller waiting on it.
            if (Volatile.Read(ref _preArmedSend) == 1)
            {
                Volatile.Write(ref _preArmedSend, 0);
                IssueSend(_preArmedSendMemory, answering: false);
            }
        }

        /// <summary>
        /// Processes a completed send operation.
        /// </summary>
        /// <remarks>
        /// <para>
        /// On socket error: fires <see cref="OnPacketSendFailed"/> with the segment
        /// (ownership transfers to the subscriber). On success: releases the
        /// segment and fires <see cref="OnPacketSent"/>. On a dispose race:
        /// releases the segment, and closes the socket and event object the
        /// teardown side left to this completion.
        /// </para>
        /// </remarks>
        private void ProcessSend(SocketAsyncEventArgs onSent)
        {
            // Dispose raced with this callback. Release is idempotent, so a sweep
            // that already released this segment is a no-op. Close the socket
            // (the close protocol holds for any claimed starter, then closes)
            // and dispose the event object: the teardown side marked the
            // transport dead and its close is settled by the completions, so
            // this one settles it. The event object is this transport's own;
            // disposing it is idempotent, so a sweep that ran first is safe.
            if (Volatile.Read(ref _disposed) == 1)
            {
                var seg = _currentSendingSegment;
                _currentSendingSegment = default;
                Interlocked.Exchange(ref _sendOpState, OpFree);
                seg.Release();
                CloseSocket();
                _sendEventArgs.Dispose();
                return;
            }

            // Socket-level error → the connection is dead (a hard error tears
            // it down), so mark it; the segment goes to the subscriber (or
            // back to the pool if nobody listens) and the socket is left to
            // its owner to close.
            if (onSent.SocketError != SocketError.Success)
            {
                var seg = _currentSendingSegment;
                _currentSendingSegment = default;
                Interlocked.Exchange(ref _sendOpState, OpFree);
                _isConnected = false;
                // One read of the subscriber slot: the decision and the call have to
                // be about the same snapshot. Reading the field twice let a concurrent
                // unhook (a peer being torn down while this send completes with an
                // error) null it between the test and the call, and the resulting
                // NullReferenceException is thrown on the socket-completion thread,
                // where nothing can catch it: the process dies.
                var sendFailed = OnPacketSendFailed;
                if (sendFailed != null)
                {
                    Volatile.Write(ref _sendingThread, Environment.CurrentManagedThreadId);
                    try
                    {
                        sendFailed(this, seg, ClassifySocketFailure(onSent.SocketError));
                    }
                    finally
                    {
                        Volatile.Write(ref _sendingThread, 0);
                    }
                }
                else
                    seg.Release(); // no taker: straight back to the pool
                return;
            }

            var sentSeg = _currentSendingSegment;
            _currentSendingSegment = default;
            Interlocked.Exchange(ref _sendOpState, OpFree);
            sentSeg.Release();

            // The mark is what lets SendAsync tell "a new send from outside" (issue it
            // now, as always) from "the next send of a pump" (claim it and hand the frame
            // to the loop that is already here). It is down again the moment the handler
            // returns, so a sender that does not pump sees nothing different.
            Volatile.Write(ref _sendingThread, Environment.CurrentManagedThreadId);
            try
            {
                OnPacketSent?.Invoke(this);
            }
            finally
            {
                Volatile.Write(ref _sendingThread, 0);
            }
        }

        /// <summary>
        /// Names the reason a socket-level failure is being reported, from the code the
        /// operating system gave.
        /// </summary>
        /// <remarks>
        /// <para>
        /// One question decides it: does this code say the connection is gone? A reset, an
        /// aborted connection, a host or network that stopped answering, a socket shut down
        /// from under the operation — each of those means the stream is over, and the
        /// application deciding whether to reconnect has to be told so, because that death is
        /// the ordinary end of a connection and by far the most common failure this method
        /// ever sees.
        /// </para>
        /// <para>
        /// Anything else answers <see cref="TransportError.SocketError"/>: the codes that
        /// describe a local socket problem — buffers, memory, permissions, an operation the
        /// local stack interrupted — where this transport still cannot carry on (it marks the
        /// connection dead whatever the code says, because a stream it cannot trust is not a
        /// stream), but where reporting a disconnect would assert something the operating
        /// system never said.
        /// </para>
        /// <para>
        /// Every socket failure used to be reported as
        /// <see cref="TransportError.SocketError"/>, the peer's reset included, so the code an
        /// application received for the normal death of a connection came from the one bucket
        /// whose definition does not mention the connection dying. Both consumers built on top
        /// of this library had quietly stopped telling the two apart, treating the catch-all as
        /// a disconnect because that is what it nearly always was: the distinction the error
        /// list offers was not a distinction the transport was making.
        /// </para>
        /// </remarks>
        private static TransportError ClassifySocketFailure(SocketError code)
        {
            switch (code)
            {
                case SocketError.ConnectionReset:
                case SocketError.ConnectionAborted:
                case SocketError.ConnectionRefused:
                case SocketError.NotConnected:
                case SocketError.Shutdown:
                case SocketError.HostDown:
                case SocketError.HostUnreachable:
                case SocketError.HostNotFound:
                case SocketError.NetworkDown:
                case SocketError.NetworkReset:
                case SocketError.NetworkUnreachable:
                case SocketError.TimedOut:
                    return TransportError.SocketDisconnected;
                default:
                    return TransportError.SocketError;
            }
        }

        /// <summary>
        /// Closes the socket on behalf of its owner, following the close
        /// protocol. The caller has already marked this transport dead
        /// (disposed, or marked disconnected) and the mark precedes every
        /// close, so a starter whose re-read has already run saw the mark and
        /// bailed, and a starter whose re-read has not yet run is in the
        /// claimed state — which the wait below holds for. A close must never
        /// outrun the claimed (claimed-not-yet-issued) state: the issue that
        /// follows it would throw on the dead socket. That state contains no
        /// blocking call — a claim is followed by an issue or a bail — so the
        /// wait always resolves as soon as its holder runs. The wait is a
        /// plain reading spin: lock-free and unable to deadlock, because an
        /// already-issued (in-flight) operation is never waited for. A close
        /// runs over in-flight operations instead: aborting one is safe — it
        /// settles through a branch — and for a receive against a live peer,
        /// the close is precisely what settles it. Closing an already-closed
        /// socket is a no-op, so racing closers are harmless.
        /// <para>
        /// A claim parked inside this transport's own completion callback
        /// (<see cref="OpParked"/>) is deliberately NOT waited for. It is the one
        /// claimed state that holds application code: the callback re-armed, got
        /// its answer, and still has the rest of the callback to run, so this is no
        /// longer a bounded wait. The holder may block on anything — including on
        /// the thread that is closing — and it is entirely normal for a handler to
        /// close the connection it is reporting on, which would then be waiting for
        /// itself, forever. So a closer runs over a parked claim instead, and the
        /// parked issue that follows meets a dead socket: it re-reads the marks
        /// first, which every close protocol sets before it closes, and otherwise
        /// throws <see cref="ObjectDisposedException"/> in the socket call, which
        /// both issue loops handle as the socket failure it is. The frame a parked
        /// claim was holding goes back to its owner through the failure channel, so
        /// nothing is lost by being refused this late.
        /// </para>
        /// </summary>
        internal void CloseSocket()
        {
            var spin = new SpinWait();
            while (Volatile.Read(ref _receiveOpState) == OpClaimed || Volatile.Read(ref _sendOpState) == OpClaimed)
                spin.SpinOnce();
            _socket.Close();
        }

        /// <summary>
        /// Releases all resources held by this transport.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Idempotent: calling <see cref="Dispose"/> multiple times is safe.
        /// </para>
        /// <para>
        /// Releases whatever the operation fields still hold. Release is
        /// idempotent, so a racing completion that releases the same segment
        /// first is safe, and a field that already holds a default is a no-op.
        /// The operation slots are deliberately NOT cleared here: they are the
        /// claims a concurrent socket teardown holds for, and the settling
        /// completions clear them as they run.
        /// </para>
        /// <para>
        /// Unwires and disposes each direction's event object only when that
        /// direction has no operation claimed or in flight — a live or pending
        /// completion needs its event object and disposes it itself when it
        /// settles (disposal is idempotent, so whichever side disposes first
        /// simply wins).
        /// </para>
        /// <para>
        /// Does NOT close the underlying socket — that is the responsibility
        /// of the caller (typically
        /// <c>DuneSession.SocketConnectors.Connection</c>), which runs
        /// the close protocol after this returns. A completion that settles
        /// after this Dispose runs the same close protocol in turn.
        /// </para>
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            // Sweep whatever the in-flight fields still hold — release without
            // clearing, the error-branch idiom of this file. A racing
            // completion re-releasing is a no-op; a field that holds a
            // default is a no-op.
            _currentReceivingSegment.Release();
            _currentSendingSegment.Release();

            // Unwire and dispose each direction's event object when that
            // direction has no claim: a running or pending completion needs
            // its event object and disposes it itself when it settles. With
            // no claim, no completion will ever come for that direction, so
            // this side disposes — per direction, so an idle direction is
            // not stranded because the other one is still in flight.
            // Disposing an idle event object cannot throw, and double
            // dispose is a no-op, so this needs no guard.
            if (Volatile.Read(ref _receiveOpState) == OpFree)
            {
                _receiveEventArgs.Completed -= OnPacketReceivedEventHandler;
                _receiveEventArgs.Dispose();
            }
            if (Volatile.Read(ref _sendOpState) == OpFree)
            {
                _sendEventArgs.Completed -= OnPacketSentEventHandler;
                _sendEventArgs.Dispose();
            }

            _isConnected = false;
        }
    }
}
