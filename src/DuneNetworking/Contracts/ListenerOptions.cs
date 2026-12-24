namespace DuneNetworking;

/// <summary>Configuration options for a TCP server listener.</summary>
public sealed class ListenerOptions
{
    /// <summary>Gets or initializes the pending TCP listen backlog. Defaults to 2,048.</summary>
    public int Backlog { get; init; } = 2_048;

    /// <summary>
    /// Gets or initializes the number of parallel accept loops.
    /// Defaults to <c>Math.Clamp(Environment.ProcessorCount / 2, 2, 8)</c>.
    /// </summary>
    public int? AcceptConcurrency { get; init; }

    /// <summary>Gets or initializes whether dual-mode IPv4/IPv6 is enabled when binding <see cref="System.Net.IPAddress.IPv6Any"/>. Defaults to <see langword="true"/>.</summary>
    public bool DualMode { get; init; } = true;

    internal ResolvedListenerOptions ValidateAndNormalize()
    {
        if (Backlog < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Backlog), Backlog, "Backlog must be at least 1.");
        }

        int acceptConcurrency = AcceptConcurrency ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        if (acceptConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(AcceptConcurrency), acceptConcurrency, "AcceptConcurrency must be at least 1.");
        }

        return new ResolvedListenerOptions(Backlog, acceptConcurrency, DualMode);
    }
}

internal readonly record struct ResolvedListenerOptions(
    int Backlog,
    int AcceptConcurrency,
    bool DualMode);
