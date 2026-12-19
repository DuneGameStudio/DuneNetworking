namespace DuneTransport.Transport
{
    /// <summary>
    /// Reason code surfaced with the transport's failure events.
    /// </summary>
    public enum TransportError
    {
        /// <summary>No error. As the return value of <c>SendAsync</c>/<c>ReceiveAsync</c> it
        /// means the attempt was accepted: the operation is in flight and its outcome will
        /// arrive on the completion events.</summary>
        None,

        /// <summary>
        /// Socket I/O failed for a reason that does not, by itself, say the connection is gone:
        /// a local resource or permission problem, an operation the local stack interrupted, or a
        /// code this transport does not recognise. The transport still marks the connection dead —
        /// a stream it cannot trust is not a stream — but it will not claim the peer went away
        /// when the operating system did not say so.
        /// </summary>
        /// <remarks>
        /// A socket error whose code names a dead connection is reported as
        /// <see cref="SocketDisconnected"/> instead, because reconnecting is a different decision
        /// from debugging a local socket, and this is the code an application should only see for
        /// the second kind.
        /// </remarks>
        SocketError,

        /// <summary>A segment pool had no free segment when one was needed.</summary>
        PoolExhausted,

        /// <summary>The peer sent a malformed frame (the header declares a payload length of 0, or one greater than the receive segment size).</summary>
        ProtocolError,

        /// <summary>The caller passed a segment this transport's send pool cannot resolve: it is
        /// not a slot of that pool (a foreign segment, or one already returned). The payload length
        /// is not what this code is for — see <see cref="PacketTooLarge"/>.</summary>
        InvalidSegment,

        /// <summary>
        /// The payload cannot be put on this connection: it is longer than what one slot can hold
        /// once the 2-byte length prefix is written, or longer than the length prefix can describe.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A decline, not a failure: no attempt was made, no event fires, and the segment is still
        /// the caller's to release. The ceiling is
        /// <see cref="DuneTransport.Transport.Interface.ITransport.MaxPacketSize"/>, which is
        /// why an application never has to guess it.
        /// </para>
        /// <para>
        /// This code exists because the alternative was worse than a silent failure: the length
        /// prefix is 2 bytes, and a payload above it used to be written with the length cast down to
        /// 16 bits, so the peer was handed a short frame containing a long packet's bytes. Nothing on
        /// either side reported anything. 66,000 bytes asked for became 464 bytes delivered.
        /// </para>
        /// </remarks>
        PacketTooLarge,

        /// <summary>The transport was disposed; the operation was rejected, or a completion settled against the dispose mark.</summary>
        ObjectDisposed,

        /// <summary>
        /// The connection is over: a graceful close (FIN), or a socket error whose code says the
        /// connection died (a reset, an aborted connection, a host or network that stopped
        /// answering, a socket shut down from under the operation).
        /// </summary>
        /// <remarks>
        /// This is the code for the ordinary death of a peer, so it is the one a reconnect policy
        /// should be written against. See <see cref="SocketError"/> for the failures that are not
        /// the peer's doing.
        /// </remarks>
        SocketDisconnected,

        /// <summary>
        /// <c>ReceiveAsync</c> was called while this transport already holds a receive: claimed and
        /// about to be issued, in the kernel, or parked inside the delivery callback. All three mean
        /// the same thing to the caller — one read is already this transport's to finish — so they
        /// share one code rather than three, and a caller that has to retry does the same thing
        /// whichever it got.
        /// </summary>
        ReceiveAlreadyPending,

        /// <summary>
        /// <c>SendAsync</c> was called while this transport already holds a send, in any of the same
        /// three states as <see cref="ReceiveAlreadyPending"/>. A sender that pumps from
        /// <see cref="DuneTransport.Transport.Interface.ITransport.OnPacketSent"/> is in the parked
        /// state by definition and never sees
        /// this code; one that sends from anywhere else has two sends outstanding and is the only
        /// caller it can arrive from.
        /// </summary>
        SendAlreadyPending
    }
}
