namespace DuneNetworking;

/// <summary>Configuration options for <c>NetworkHost</c>.</summary>
public sealed class NetworkHostOptions
{
    /// <summary>Maximum permitted slab buffer size (16 MiB).</summary>
    public const int MaxBufferBytes = 16 * 1024 * 1024;

    /// <summary>Gets or initializes the maximum number of concurrent connections. Defaults to 4,096.</summary>
    public int MaxConnections { get; init; } = 4_096;

    /// <summary>
    /// Gets or initializes the number of pre-allocated connection slabs at startup.
    /// Defaults to <c>Math.Min(256, MaxConnections)</c>.
    /// </summary>
    public int? PreAllocatedConnections { get; init; }

    /// <summary>Gets or initializes the little-endian plaintext length-prefix width. Defaults to <see cref="LengthPrefixWidth.TwoBytes"/>.</summary>
    public LengthPrefixWidth HeaderWidth { get; init; } = LengthPrefixWidth.TwoBytes;

    /// <summary>
    /// Gets or initializes the maximum allowed frame payload length in bytes.
    /// Defaults to 255 for <see cref="LengthPrefixWidth.OneByte"/> or 65,535 for wider headers,
    /// clamped to <c>ReceiveBufferBytes - (int)HeaderWidth</c> when omitted.
    /// </summary>
    public int? MaxPayloadLength { get; init; }

    /// <summary>Gets or initializes the size in bytes of each pinned receive slab. Defaults to 131,072 (128 KiB).</summary>
    public int ReceiveBufferBytes { get; init; } = 131_072;

    /// <summary>Gets or initializes the size in bytes of each connection's pinned outbound buffer. Defaults to 131,072 (128 KiB).</summary>
    public int SendBufferBytes { get; init; } = 131_072;

    /// <summary>
    /// Gets or initializes the minimum remaining writable tail before compacting or rotating a receive slab.
    /// Defaults to <c>Math.Min(4_096, ReceiveBufferBytes / 4)</c> clamped to at least the header width.
    /// </summary>
    public int? MinReceiveTailBytes { get; init; }

    /// <summary>Gets or initializes the maximum in-flight receive slabs per connection before pausing TCP reads. Defaults to 16.</summary>
    public int MaxInFlightReceiveSlabs { get; init; } = 16;

    /// <summary>Gets or initializes the maximum synchronous I/O loop iterations before yielding to the ThreadPool. Defaults to 16.</summary>
    public int InlineCompletionsBudget { get; init; } = 16;

    /// <summary>Gets or initializes whether TCP_NODELAY is enabled on sockets. Defaults to <see langword="true"/>.</summary>
    public bool TcpNoDelay { get; init; } = true;

    /// <summary>Gets or initializes the OS socket receive buffer size in bytes (0 keeps the OS default).</summary>
    public int SocketReceiveBufferBytes { get; init; }

    /// <summary>Gets or initializes the OS socket send buffer size in bytes (0 keeps the OS default).</summary>
    public int SocketSendBufferBytes { get; init; }

    /// <summary>Gets or initializes the timeout reaper sweep cadence (<see cref="TimeSpan.Zero"/> disables the reaper). Defaults to 250 ms.</summary>
    public TimeSpan ReaperInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Gets or initializes the Slowloris incomplete-frame deadline (<see cref="TimeSpan.Zero"/> disables). Defaults to 5 seconds.</summary>
    public TimeSpan PartialFrameTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or initializes the inbound-only idle timeout (<see cref="TimeSpan.Zero"/> disables). Defaults to <see cref="TimeSpan.Zero"/>.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.Zero;

    /// <summary>Gets or initializes the maximum time allowed for DisconnectAfterFlush to drain outbound data. Defaults to 5 seconds.</summary>
    public TimeSpan FlushCloseTimeout { get; init; } = TimeSpan.FromSeconds(5);

    internal ResolvedNetworkHostOptions ValidateAndNormalize()
    {
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("DuneNetworking requires a 64-bit process.");
        }

        if (MaxConnections < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxConnections), MaxConnections, "MaxConnections must be at least 1.");
        }

        int preAllocated = PreAllocatedConnections ?? Math.Min(256, MaxConnections);
        if (preAllocated < 0 || preAllocated > MaxConnections)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PreAllocatedConnections),
                preAllocated,
                $"PreAllocatedConnections must be between 0 and MaxConnections ({MaxConnections}).");
        }

        int headerSize = HeaderWidth switch
        {
            LengthPrefixWidth.OneByte => 1,
            LengthPrefixWidth.TwoBytes => 2,
            LengthPrefixWidth.FourBytes => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(HeaderWidth), HeaderWidth, "HeaderWidth must be OneByte, TwoBytes, or FourBytes."),
        };

        if (ReceiveBufferBytes <= headerSize || ReceiveBufferBytes > MaxBufferBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReceiveBufferBytes),
                ReceiveBufferBytes,
                $"ReceiveBufferBytes must be between {headerSize + 1} and {MaxBufferBytes}.");
        }

        if (SendBufferBytes <= headerSize || SendBufferBytes > MaxBufferBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SendBufferBytes),
                SendBufferBytes,
                $"SendBufferBytes must be between {headerSize + 1} and {MaxBufferBytes}.");
        }

        int headerMaxPayload = HeaderWidth switch
        {
            LengthPrefixWidth.OneByte => byte.MaxValue,
            LengthPrefixWidth.TwoBytes => ushort.MaxValue,
            LengthPrefixWidth.FourBytes => ReceiveBufferBytes - 4,
            _ => throw new ArgumentOutOfRangeException(nameof(HeaderWidth), HeaderWidth, "Invalid HeaderWidth."),
        };

        int maxPayloadLength = MaxPayloadLength ?? Math.Min(
            HeaderWidth == LengthPrefixWidth.OneByte ? byte.MaxValue : ushort.MaxValue,
            ReceiveBufferBytes - headerSize);

        if (maxPayloadLength < 1 || maxPayloadLength > headerMaxPayload)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxPayloadLength),
                maxPayloadLength,
                $"MaxPayloadLength must be between 1 and {headerMaxPayload} for HeaderWidth {HeaderWidth}.");
        }

        int minFrameBuffer = headerSize + maxPayloadLength;
        if (ReceiveBufferBytes < minFrameBuffer)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReceiveBufferBytes),
                ReceiveBufferBytes,
                $"ReceiveBufferBytes must be at least HeaderWidth + MaxPayloadLength ({minFrameBuffer}).");
        }

        if (SendBufferBytes < minFrameBuffer)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SendBufferBytes),
                SendBufferBytes,
                $"SendBufferBytes must be at least HeaderWidth + MaxPayloadLength ({minFrameBuffer}).");
        }

        int maxMinTail = Math.Max(headerSize, ReceiveBufferBytes / 2);
        int minReceiveTail = MinReceiveTailBytes ?? Math.Clamp(ReceiveBufferBytes / 4, headerSize, Math.Min(4_096, maxMinTail));
        if (minReceiveTail < headerSize || minReceiveTail > maxMinTail)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MinReceiveTailBytes),
                minReceiveTail,
                $"MinReceiveTailBytes must be between {headerSize} and {maxMinTail}.");
        }

        if (MaxInFlightReceiveSlabs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxInFlightReceiveSlabs), MaxInFlightReceiveSlabs, "MaxInFlightReceiveSlabs must be at least 1.");
        }

        if (InlineCompletionsBudget < 1 || InlineCompletionsBudget > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(InlineCompletionsBudget), InlineCompletionsBudget, "InlineCompletionsBudget must be between 1 and 256.");
        }

        if (SocketReceiveBufferBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SocketReceiveBufferBytes), SocketReceiveBufferBytes, "SocketReceiveBufferBytes cannot be negative.");
        }

        if (SocketSendBufferBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SocketSendBufferBytes), SocketSendBufferBytes, "SocketSendBufferBytes cannot be negative.");
        }

        if (ReaperInterval < TimeSpan.Zero || ReaperInterval.TotalMilliseconds > uint.MaxValue - 1L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReaperInterval),
                ReaperInterval,
                $"ReaperInterval must be between TimeSpan.Zero and {uint.MaxValue - 1L} ms.");
        }

        if (PartialFrameTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(PartialFrameTimeout), PartialFrameTimeout, "PartialFrameTimeout cannot be negative.");
        }

        if (IdleTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout), IdleTimeout, "IdleTimeout cannot be negative.");
        }

        if (FlushCloseTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(FlushCloseTimeout), FlushCloseTimeout, "FlushCloseTimeout must be greater than TimeSpan.Zero.");
        }

        return new ResolvedNetworkHostOptions(
            MaxConnections,
            preAllocated,
            HeaderWidth,
            headerSize,
            maxPayloadLength,
            ReceiveBufferBytes,
            SendBufferBytes,
            minReceiveTail,
            MaxInFlightReceiveSlabs,
            InlineCompletionsBudget,
            TcpNoDelay,
            SocketReceiveBufferBytes,
            SocketSendBufferBytes,
            ReaperInterval,
            PartialFrameTimeout,
            IdleTimeout,
            FlushCloseTimeout);
    }
}

internal readonly record struct ResolvedNetworkHostOptions(
    int MaxConnections,
    int PreAllocatedConnections,
    LengthPrefixWidth HeaderWidth,
    int HeaderSize,
    int MaxPayloadLength,
    int ReceiveBufferBytes,
    int SendBufferBytes,
    int MinReceiveTailBytes,
    int MaxInFlightReceiveSlabs,
    int InlineCompletionsBudget,
    bool TcpNoDelay,
    int SocketReceiveBufferBytes,
    int SocketSendBufferBytes,
    TimeSpan ReaperInterval,
    TimeSpan PartialFrameTimeout,
    TimeSpan IdleTimeout,
    TimeSpan FlushCloseTimeout);
