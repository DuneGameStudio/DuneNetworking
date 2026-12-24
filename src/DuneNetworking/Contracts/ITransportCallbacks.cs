namespace DuneNetworking;

/// <summary>
/// Synchronous, zero-allocation transport event sink.
/// Guarantees strictly sequential, non-overlapping delivery per connection:
/// <see cref="OnConnected"/> followed by zero or more <see cref="OnFrame"/> calls, then <see cref="OnDisconnected"/>.
/// Implementations must not throw.
/// </summary>
public interface ITransportCallbacks
{
    /// <summary>
    /// Invoked synchronously after slot activation and before the first receive operation is armed.
    /// </summary>
    /// <param name="ctx">Connection context for the newly activated connection.</param>
    void OnConnected(ConnectionContext ctx);

    /// <summary>
    /// Invoked synchronously on the I/O completion thread for each complete frame.
    /// Ownership of <paramref name="lease"/> transfers to the callee, which must dispose it once finished.
    /// </summary>
    /// <param name="ctx">Connection context for the receiving connection.</param>
    /// <param name="lease">Ref-counted mutable payload lease backed by a pinned receive slab.</param>
    void OnFrame(ConnectionContext ctx, FrameLease lease);

    /// <summary>
    /// Invoked exactly once per activated connection after all receive and send loops have exited.
    /// <see cref="ConnectionContext.Tag"/> remains readable throughout this callback.
    /// </summary>
    /// <param name="ctx">Connection context for the disconnected connection.</param>
    /// <param name="reason">Terminal reason for the disconnect.</param>
    void OnDisconnected(ConnectionContext ctx, DisconnectReason reason);
}
