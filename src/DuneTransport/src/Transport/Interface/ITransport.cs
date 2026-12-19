using System;
using DuneTransport.BufferManager;

namespace DuneTransport.Transport.Interface
{
    /// <summary>
    /// Asynchronous socket transport with length-prefixed framing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Manages the raw socket I/O for sending and receiving packets, framing every
    /// packet with a 2-byte little-endian length prefix. At most one send and one
    /// receive are in flight at a time; a second operation of the same kind started
    /// while one is pending is declined by the call that asked for it.
    /// </para>
    /// <para>
    /// <b>One channel per kind of answer.</b> A synchronous answer comes back from the
    /// call itself; the completion events carry only what could not be known synchronously.
    /// <see cref="SendAsync(Segment, int)"/> and <see cref="ReceiveAsync"/> return
    /// <see cref="TransportError.None"/> when the attempt was accepted and a specific error
    /// when it was declined — a decline fires no event, exactly as the connectors'
    /// <c>TryStartListening</c>/<c>TryConnect</c> already behave.
    /// </para>
    /// <para>
    /// <b>Segment ownership follows that line and never crosses it silently:</b>
    /// <list type="bullet">
    ///   <item>A declined attempt never left the caller — the caller still owns the segment
    ///         and releases it itself.</item>
    ///   <item><see cref="OnPacketReceived"/> — ownership transfers to the subscriber, which
    ///         must release the segment.</item>
    ///   <item><see cref="OnPacketSendFailed"/> — the segment comes back to the subscriber,
    ///         which decides between retry and release.</item>
    ///   <item>Where the transport still owns the buffer (a receive lease, an untaken
    ///         delivery) the transport releases it. No path loses a segment.</item>
    /// </list>
    /// </para>
    /// </remarks>
    public interface ITransport : IDisposable
    {
        /// <summary>Gets whether the underlying socket is currently connected.</summary>
        bool IsConnected { get; }

        /// <summary>Gets whether this transport has been disposed.</summary>
        bool IsDisposed { get; }

        /// <summary>
        /// Gets whether a receive operation is currently in-flight on this transport.
        /// </summary>
        /// <remarks>
        /// True while <see cref="ReceiveAsync"/> has been called but the operation has not
        /// yet completed (via <see cref="OnPacketReceived"/> or <see cref="OnPacketReceiveFailed"/>).
        /// Use this instead of maintaining a separate "receive armed" flag at the application layer.
        /// </remarks>
        bool ReceiveArmed { get; }

        /// <summary>
        /// Gets whether a send operation is currently in-flight on this transport.
        /// </summary>
        /// <remarks>
        /// True while <see cref="SendAsync"/> has been called but the operation has not
        /// yet completed (via <see cref="OnPacketSent"/> or <see cref="OnPacketSendFailed"/>).
        /// Use this instead of maintaining a separate "send armed" flag at the application layer.
        /// </remarks>
        bool SendArmed { get; }

        /// <summary>
        /// The largest payload <see cref="SendAsync"/> will accept on this connection.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Two limits apply and the smaller wins: the space one slot has left once the 2-byte length
        /// prefix has taken its bytes, and the largest length those 2 bytes can describe (65,535).
        /// Anything above the value returned here is declined with
        /// <see cref="TransportError.PacketTooLarge"/> — never truncated, never half-sent, because
        /// there is no length on the wire that could describe it.
        /// </para>
        /// <para>
        /// A caller that sizes its own packets reads this rather than guessing from
        /// <see cref="TransportOptions"/>, which it may not have chosen: the transport was configured
        /// by whatever created it.
        /// </para>
        /// </remarks>
        int MaxPacketSize { get; }

        /// <summary>
        /// Raised when a packet send completes successfully.
        /// </summary>
        /// <remarks>
        /// The segment has already been released back to the pool. No segment is
        /// passed to the subscriber — the event signals send completion only.
        /// </remarks>
        event Action<ITransport>? OnPacketSent;

        /// <summary>
        /// Raised when a send attempt fails. Segment ownership transfers to the
        /// subscriber — the segment is NOT released by the transport. The
        /// subscriber owns the segment and must either:
        /// <list type="bullet">
        ///   <item>Call <c>SendAsync()</c> again to retry (same segment, same data).</item>
        ///   <item>Call <c>Release()</c> to give up and return it to the pool.</item>
        /// </list>
        /// The <see cref="TransportError"/> argument indicates why the send failed.
        /// All error types — transient and terminal — follow this same ownership
        /// contract; the application decides what to do based on the error code.
        /// </summary>
        event Action<ITransport, Segment, TransportError>? OnPacketSendFailed;

        /// <summary>
        /// Raised when a complete framed packet has been received. Segment
        /// ownership transfers to the subscriber — the subscriber is
        /// responsible for calling <c>Release()</c> when done. With no
        /// subscriber the transport releases the segment itself: a packet that
        /// nobody will read goes straight back to the pool.
        /// </summary>
        event Action<ITransport, Segment>? OnPacketReceived;

        /// <summary>
        /// Raised when an ARMED receive attempt ends in failure — this event only
        /// ever reports an asynchronous outcome, never a decline (see
        /// <see cref="ReceiveAsync"/>). Any segment the transport had leased has
        /// already been released; no segment is passed to the subscriber. The
        /// <see cref="TransportError"/> argument indicates which branch fired.
        /// </summary>
        event Action<ITransport, TransportError>? OnPacketReceiveFailed;

        /// <summary>
        /// Begins an asynchronous send of the given segment.
        /// </summary>
        /// <remarks>
        /// <para>
        /// At most one send is in flight at a time. If a previous send has not
        /// yet completed (via <see cref="OnPacketSent"/> or
        /// <see cref="OnPacketSendFailed"/>), this call is declined with
        /// <c>TransportError.SendAlreadyPending</c> and no event fires.
        /// </para>
        /// <para>
        /// A payload above <see cref="MaxPacketSize"/> is refused before the operation slot is
        /// claimed, with <see cref="TransportError.PacketTooLarge"/>. The ceiling is checked first
        /// precisely because the answer does not depend on the socket: a packet this connection
        /// cannot frame is not waiting for anything, and claiming a slot to discover that would
        /// hold up the caller's next legal send behind a send that was never going to happen.
        /// </para>
        /// <para>
        /// <b>Return value:</b> <see cref="TransportError.None"/> means the attempt was
        /// accepted — the transport took the segment and its outcome arrives on
        /// <see cref="OnPacketSent"/> or <see cref="OnPacketSendFailed"/>, which may run on
        /// the calling thread when the socket completes synchronously. Any other value is a
        /// decline (disposed, disconnected, already pending, too large for this connection,
        /// a segment that came from somewhere else, or a socket error observed while issuing): no
        /// event fires and the segment is still the caller's to release.
        /// </para>
        /// <para>
        /// <b>Retry contract:</b> when <see cref="OnPacketSendFailed"/>
        /// fires, the send operation slot is cleared and the transport is
        /// technically capable of accepting a new send. The application MUST
        /// NOT call <c>SendAsync()</c> with a different packet until it has
        /// resolved the failed one — either by retrying the same segment or
        /// releasing it. Sending a new packet while a previous failure is
        /// unresolved is an application-level error: the library provides no
        /// ordering or queuing guarantees, and packets may arrive out of their
        /// intended sequence.
        /// </para>
        /// </remarks>
        /// <remarks>
        /// <para>
        /// <b>Issuing the next packet from <see cref="OnPacketSent"/> does not nest the
        /// stack</b>, which is how a sender keeps a connection busy. A send that completes
        /// inline runs its completion on the frame that issued it, so a pump that issued the
        /// next packet from that completion re-entered it once per packet until the process
        /// aborted. Such a call still claims its slot and gets its answer synchronously; only
        /// the socket call moves to the frame that is already completing.
        /// </para>
        /// <para>
        /// <b>A frame that is waiting in the callback is refused, not lost, if the connection
        /// is closed under it.</b> That claim is held while application code still runs, so a
        /// close from <see cref="OnPacketSent"/> runs over it rather than waiting for it. The
        /// packet whose <c>None</c> the callback already had cannot go out, so it comes back
        /// through <see cref="OnPacketSendFailed"/> with its segment and the reason — the same
        /// channel every accepted send's failure uses, which is the only one that can return
        /// the buffer.
        /// </para>
        /// </remarks>
        TransportError SendAsync(Segment packet, int packetSize);

        /// <summary>
        /// Begins an asynchronous receive operation.
        /// </summary>
        /// <remarks>
        /// <para>
        /// At most one receive is in flight at a time. If a previous receive has
        /// not yet completed (via <see cref="OnPacketReceived"/> or
        /// <see cref="OnPacketReceiveFailed"/>), this call is declined with
        /// <c>TransportError.ReceiveAlreadyPending</c> and no event fires. A send
        /// or receive pool with nothing free declines with <c>PoolExhausted</c> —
        /// the retry-with-backoff decision belongs to the caller, which is the only
        /// party that knows what it was waiting for.
        /// </para>
        /// <para>
        /// <b>One arm carries one packet, unless the continuous mode is on.</b> Delivering a
        /// packet settles the operation: by default the transport does not quietly start the next
        /// read, because the subscriber owns the segment it was just handed and a second slot is
        /// not the transport's to spend on its behalf. A continuous receiver therefore re-arms
        /// from the delivery callback, which is the intended pattern and what the presentation
        /// layer does. <see cref="ReceiveContinuousAsync"/> hands that re-arm to the transport
        /// instead, and it changes nothing about this call.
        /// </para>
        /// <para>
        /// <b>Return value:</b> <see cref="TransportError.None"/> means this call armed a
        /// receive: the slot is claimed and the buffer reserved before it returns.
        /// <see cref="OnPacketReceived"/> then delivers one complete packet, and
        /// <see cref="OnPacketReceiveFailed"/> reports why an armed attempt ended without one
        /// (socket error, FIN, protocol violation, mid-flight pool exhaustion). Declines are
        /// silent by design: the caller asked synchronously and gets the answer synchronously
        /// — including a re-arm made from the delivery callback, which is answered the same
        /// way (a drained pool says so to the thread that asked, not later as an event).
        /// </para>
        /// <para>
        /// <b>Re-arming does not nest the stack.</b> A completion whose data is already
        /// available is processed on the frame that issued it, so a callback that called
        /// straight back into the socket would re-enter the delivery already in progress: one
        /// stack frame per delivered packet, which aborted the process after roughly 8,000
        /// back-to-back deliveries. A re-arm from the callback therefore begins the read here
        /// and lets the delivering loop issue it. Same answers, flat stack. See
        /// <c>InlineCompletionSoakTests</c>.
        /// </para>
        /// <para>
        /// <b>A re-arm is a claim, so a close may come behind it.</b> Between the re-arm and
        /// the issue that follows it, the read holds this direction's slot with the
        /// application still running in the callback. That is the one moment in the library
        /// where a claimed slot is held by application code, and closing a connection from
        /// inside a handler is ordinary — a packet that says "go away" ends the connection.
        /// So a close does not wait for that claim (waiting would be a handler waiting for
        /// itself); it runs over it, and the read the callback asked for is dropped instead
        /// of issued onto the closed socket. It is then reported once, as
        /// <see cref="TransportError.ObjectDisposed"/> or
        /// <see cref="TransportError.SocketDisconnected"/> depending on how the connection
        /// was ended, so the application is never left wondering which arm its last packet
        /// was answered by. Nothing the callback was promised is lost: the packet it holds
        /// was already delivered.
        /// </para>
        /// </remarks>
        TransportError ReceiveAsync();

        /// <summary>
        /// Gets whether this transport is in continuous receive mode — see
        /// <see cref="ReceiveContinuousAsync"/>.
        /// </summary>
        /// <remarks>
        /// A diagnostics read like <see cref="ReceiveArmed"/>, so that a caller that shares one
        /// transport across several of its own components does not have to remember the mode it
        /// asked for. It reports the mode, not the state of the pump: it is <c>true</c> while the
        /// transport is still reading and while it is stopped because the pool ran dry, because
        /// the mode is still the one on record either way.
        /// </remarks>
        bool IsContinuousReceive { get; }

        /// <summary>
        /// Arms a receive and asks the transport to keep them coming: after every delivered
        /// packet it begins the next read itself, instead of waiting for the subscriber to call
        /// <see cref="ReceiveAsync"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>What it removes, and what it does not.</b> A continuous receiver's callback ends
        /// with one line that exists only to keep the socket fed. This takes that line over, and
        /// with it the per-packet claim, reservation and slot bookkeeping the callback used to
        /// make on the subscriber's behalf. What it does not change is the shape of a delivery:
        /// one segment per packet, ownership handed to <see cref="OnPacketReceived"/>, at most
        /// one read in flight, no thread and no timer added, and the same decline codes as
        /// <see cref="ReceiveAsync"/> returned from this call.
        /// </para>
        /// <para>
        /// <b>The stack stays flat, which is the whole reason this is the transport's job.</b> A
        /// burst of back-to-back packets is delivered on the one frame that began the first read:
        /// each completion is processed inline and the next read is issued from that same loop,
        /// never from inside the delivery callback that is already running. Growing one frame per
        /// delivered packet is what aborted the process at roughly 8,000 packets, and continuous
        /// mode is the one place where the library, not the application, could get that wrong.
        /// </para>
        /// <para>
        /// <b>Backpressure is unchanged and it still belongs to the subscriber.</b> Every
        /// delivered packet holds a slot until the subscriber releases it, so a subscriber that
        /// falls behind fills the receive pool and the pump stops there: one
        /// <see cref="OnPacketReceiveFailed"/> with <see cref="TransportError.PoolExhausted"/>, and
        /// no further reading. The pump does not poll for a free slot — that would be a timer,
        /// and a guess about how long to wait. Release what you are holding and call
        /// <see cref="ReceiveAsync"/> (or this method again) to resume; the mode stays in force, so
        /// the pump picks up from that read.
        /// </para>
        /// <para>
        /// <b>An explicit arm and the pump cannot both own the next read, and neither one blocks
        /// the other.</b> A re-arm made from inside the delivery callback is honoured first: the
        /// pump sees the read is already begun and stands down for that packet, and the mode stays
        /// on, so a callback written before this mode existed keeps working on top of it. An arm
        /// made from anywhere else competes for the same single slot with the pump's own claim:
        /// whichever wins arms the packet, the other gets
        /// <see cref="TransportError.ReceiveAlreadyPending"/>, and the pump — having lost its
        /// claim — stops, because a reader that asks for the next packet has taken the connection
        /// back. <see cref="StopContinuousReceive"/> is the deliberate way to end the mode.
        /// </para>
        /// <para>
        /// <b>Closing still ends everything.</b> The pump holds no state a close waits on that it
        /// would have to clear: from the outside it is the same claim/in-flight/settled sequence a
        /// re-arming subscriber produces, so <see cref="IDisposable.Dispose"/> and a disconnect
        /// end it the way they end any read, and every slot the transport still leases goes back to
        /// its pool. A handler that closes its own connection from <see cref="OnPacketReceived"/>
        /// works exactly as it does in the default mode.
        /// </para>
        /// </remarks>
        /// <returns>
        /// <see cref="TransportError.None"/> when the mode is on and a read is armed, or the reason
        /// this call was declined: disposed, disconnected, a read already in flight, or a receive
        /// pool with nothing free. A decline fires no event and begins no read, and it leaves the
        /// mode as it found it — off if this call is what would have turned it on, still on if it
        /// was on already and this was only an arm that could not be honoured.
        /// </returns>
        TransportError ReceiveContinuousAsync();

        /// <summary>
        /// Ends continuous receive mode: the packet now in flight is still delivered, and after it
        /// the transport stops reading until <see cref="ReceiveAsync"/> is called again.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is the load-shedding control, and it is deliberately not a close. Nothing is
        /// cancelled and nothing is released: an armed read stays armed and finishes normally,
        /// because withdrawing a read the socket already owns would mean either waiting for it or
        /// aborting the connection, and neither is what "stop queueing work for me" asks for. The
        /// effect begins after that packet: the bytes keep accumulating in the socket buffers,
        /// where the peer's own flow control is the one that notices.
        /// </para>
        /// <para>
        /// Safe from any thread, including from inside <see cref="OnPacketReceived"/> — a handler
        /// that decides mid-packet that this peer has had enough ends the pump with the next
        /// packet, not with the one it is holding.
        /// </para>
        /// </remarks>
        /// <returns>
        /// <c>true</c> if continuous mode was on and is now off; <c>false</c> if it was already
        /// off, in which case nothing happened. Reading and delivery are unaffected either way:
        /// what is in flight completes, and an explicit <see cref="ReceiveAsync"/> always arms
        /// the next packet.
        /// </returns>
        bool StopContinuousReceive();

        /// <summary>
        /// Attempts to reserve a segment from the send buffer for preparing a packet.
        /// </summary>
        /// <param name="segment">
        /// When this method returns, contains the reserved segment if the operation succeeded;
        /// otherwise contains a default <see cref="Segment"/>. The memory slice is pre-sliced
        /// past the header so the caller writes directly into the payload area.
        /// </param>
        /// <returns><c>true</c> if a segment was successfully reserved; otherwise <c>false</c>.</returns>
        /// <remarks>
        /// <para>
        /// The reserved segment memory is sliced to skip the 2-byte length header.
        /// The caller writes packet data directly into <paramref name="segment"/>, sets
        /// the packet size, then calls <see cref="SendAsync"/> to transmit.
        /// </para>
        /// <para>
        /// If the send fails (<see cref="OnPacketSendFailed"/>), segment ownership transfers
        /// to the subscriber. If the send succeeds, the segment is automatically released.
        /// </para>
        /// </remarks>
        bool TryReserveSendPacket(out Segment segment);
    }
}
