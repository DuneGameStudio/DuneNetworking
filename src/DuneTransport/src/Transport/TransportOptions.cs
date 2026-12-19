using DuneTransport.BufferManager;

namespace DuneTransport.Transport
{
    /// <summary>
    /// Segment pool sizing options for a <see cref="Transport"/>. Controls the size of
    /// each segment (which caps the maximum packet size) and the number of segments
    /// per pool. Defaults: 256-byte segments, 32 per pool.
    /// </summary>
    public sealed class TransportOptions
    {
        /// <summary>Size of each segment in bytes. Larger values allow larger packets.</summary>
        public int SegmentSize { get; set; } = 256;

        /// <summary>Number of segments in each send and receive pool.</summary>
        public int SegmentCount { get; set; } = 32;

        /// <summary>
        /// Turns Nagle's algorithm off on every socket this transport carries (the default).
        /// </summary>
        /// <remarks>
        /// <para>
        /// Nagle holds a small write until the previous one has been acknowledged, which is exactly
        /// what a library built around small frames must not do: the hold is bounded only by the
        /// peer's delayed acknowledgement, so a single packet on an otherwise idle connection can
        /// wait tens of milliseconds before it leaves the NIC. The library batches nothing of its
        /// own and hands every packet straight to the socket, so leaving the default in place would
        /// put that hold underneath an ultra-low-latency promise it was never reconciled with.
        /// </para>
        /// <para>
        /// Setting it to <c>false</c> re-enables Nagle, which is the right trade for a connection
        /// that streams one large message after another and would rather spend fewer packets than
        /// less time. Expect more packets, not fewer bytes, when it stays on: the option trades
        /// wire efficiency for time, and on a busy link that trade has a price.
        /// </para>
        /// <para>
        /// The transport applies the option in both directions, so a socket handed in with the
        /// caller's own setting ends up with the transport's: this option is the transport's to own.
        /// </para>
        /// </remarks>
        public bool NoDelay { get; set; } = true;

        /// <summary>Creates a segment pool configured with these options (total array size = segment size × segment count).</summary>
        internal SegmentedBuffer CreatePool() => new SegmentedBuffer(SegmentSize * SegmentCount, SegmentCount);
    }
}
