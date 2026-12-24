namespace DuneNetworking;

/// <summary>
/// Zero-copy outbound frame serializer compatible with stack-only <see langword="ref struct"/> implementations.
/// Executes inside the connection's send lock and must perform pure in-memory serialization only.
/// </summary>
public interface IFrameWriter
{
    /// <summary>
    /// Writes payload bytes directly into the reserved pinned send buffer slice.
    /// </summary>
    /// <param name="destination">Contiguous buffer slice of length equal to the requested maximum payload length.</param>
    /// <returns>Actual payload bytes written in [1 .. destination.Length], or a value &lt;= 0 to abort and roll back.</returns>
    int Write(scoped Span<byte> destination);
}
