using System.Net.Sockets;

namespace DuneNetworking;

/// <summary>Outcome of an asynchronous outbound connection attempt.</summary>
/// <param name="Handle">Activated connection handle on success; <see cref="ConnectionHandle.Invalid"/> on failure.</param>
/// <param name="SocketError">Socket error code reported by the OS or dialer.</param>
/// <param name="TimedOut"><see langword="true"/> if the connect attempt expired before establishing.</param>
/// <param name="CapacityExceeded"><see langword="true"/> if the connection succeeded at TCP level but host capacity was full.</param>
public readonly record struct ConnectResult(
    ConnectionHandle Handle,
    SocketError SocketError,
    bool TimedOut = false,
    bool CapacityExceeded = false)
{
    /// <summary>Gets a value indicating whether the connection was established and activated.</summary>
    public bool IsSuccess => Handle.IsValid;
}
