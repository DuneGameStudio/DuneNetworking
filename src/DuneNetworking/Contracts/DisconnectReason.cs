namespace DuneNetworking;

/// <summary>Reason why a connection transitioned to disconnected.</summary>
public enum DisconnectReason : byte
{
    /// <summary>No disconnect reason has been recorded.</summary>
    None = 0,

    /// <summary>Remote peer sent a clean TCP FIN (0-byte read with no partial trailing frame).</summary>
    RemoteClosed = 1,

    /// <summary>Application invoked Disconnect or DisconnectAfterFlush.</summary>
    LocalDisconnect = 2,

    /// <summary>OS socket reported an error on receive/send or a 0-byte send completion.</summary>
    TransportError = 3,

    /// <summary>Inbound framing or higher-layer protocol validation failed.</summary>
    ProtocolError = 4,

    /// <summary>Slowloris defense expired an incomplete frame before completion.</summary>
    PartialFrameTimeout = 5,

    /// <summary>Inbound idle deadline expired without receiving bytes.</summary>
    IdleTimeout = 6,

    /// <summary>DisconnectAfterFlush failed to drain queued outbound bytes before FlushCloseTimeout.</summary>
    FlushTimeout = 7,

    /// <summary>Slow peer exceeded consecutive outbound buffer-full drops.</summary>
    SendBackpressure = 8,

    /// <summary>Host shutdown aborted remaining active connections.</summary>
    HostShutdown = 9,
}
