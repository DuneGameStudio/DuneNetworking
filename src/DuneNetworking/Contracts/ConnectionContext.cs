using System.Net;
using DuneNetworking.Connections;

namespace DuneNetworking;

/// <summary>
/// Zero-allocation context passed synchronously to <see cref="ITransportCallbacks"/>.
/// Provides O(1) generation-checked access to the backing slot's user tag.
/// </summary>
public readonly struct ConnectionContext
{
    private readonly ConnectionSlot? _slot;

    internal ConnectionContext(ConnectionSlot slot, ConnectionHandle handle, EndPoint? remoteEndPoint)
    {
        _slot = slot;
        Handle = handle;
        RemoteEndPoint = remoteEndPoint;
    }

    /// <summary>Gets the ABA-safe handle identifying this connection.</summary>
    public ConnectionHandle Handle { get; }

    /// <summary>Gets the remote network endpoint of the connection, if available.</summary>
    public EndPoint? RemoteEndPoint { get; }

    /// <summary>
    /// Gets or sets the user tag stored directly on the connection slot.
    /// Remains valid throughout <see cref="ITransportCallbacks.OnConnected"/>,
    /// <see cref="ITransportCallbacks.OnFrame"/>, and <see cref="ITransportCallbacks.OnDisconnected"/>.
    /// </summary>
    public object? Tag
    {
        get => _slot?.GetTag(Handle.Generation);
        set => _slot?.SetTag(Handle.Generation, value);
    }
}
