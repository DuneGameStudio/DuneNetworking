using System.Net;
using DuneNetworking.Connections;
using DuneNetworking.Endpoints;
using DuneNetworking.Timeouts;

namespace DuneNetworking;

/// <summary>
/// Public facade for the zero-copy length-prefix framing TCP transport engine.
/// </summary>
public sealed class NetworkHost : IAsyncDisposable, IDisposable
{
    private readonly ResolvedNetworkHostOptions _resolvedOptions;
    private readonly ConnectionTable _table;
    private readonly TcpClientDialer _dialer;
    private readonly TimeoutReaper _reaper;
    private readonly Lock _listenersLock = new();
    private readonly List<TcpServerListener> _listeners = [];
    private int _inFlightListenerStarts;
    private TaskCompletionSource? _listenerStartsDrainedTcs;
    private Task? _shutdownCoreTask;

    /// <summary>
    /// Initializes a new <see cref="NetworkHost"/> instance and pre-allocates connection slots and POH slab pools.
    /// </summary>
    /// <param name="options">Transport configuration options.</param>
    /// <param name="callbacks">Zero-allocation synchronous transport callback sink.</param>
    public NetworkHost(NetworkHostOptions options, ITransportCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(callbacks);

        Options = options;
        _resolvedOptions = options.ValidateAndNormalize();
        _table = new ConnectionTable(_resolvedOptions, callbacks);
        _dialer = new TcpClientDialer(_resolvedOptions, _table);
        _reaper = new TimeoutReaper(_table, _resolvedOptions);
    }

    /// <summary>Gets the options passed when constructing this host.</summary>
    public NetworkHostOptions Options { get; }

    /// <summary>Gets the number of currently active connections.</summary>
    public int ActiveConnectionCount => _table.ActiveConnectionCount;

    internal ConnectionTable Table => _table;

    /// <summary>
    /// Binds and starts a TCP server listener on <paramref name="bindEndPoint"/>.
    /// </summary>
    /// <param name="bindEndPoint">Local IP endpoint to bind (port 0 selects an ephemeral port).</param>
    /// <param name="options">Optional listener configuration.</param>
    /// <returns>The running <see cref="TcpServerListener"/> exposing its bound endpoint.</returns>
    public TcpServerListener StartListener(IPEndPoint bindEndPoint, ListenerOptions? options = null)
    {
        ResolvedListenerOptions resolved = (options ?? new ListenerOptions()).ValidateAndNormalize();

        using (_listenersLock.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_table.IsShuttingDown, this);
            _inFlightListenerStarts++;
        }

        TcpServerListener? listener = null;
        bool registered = false;
        TaskCompletionSource? drainToComplete = null;

        try
        {
            listener = TcpServerListener.CreateAndStart(
                bindEndPoint,
                _resolvedOptions,
                resolved,
                _table,
                RemoveListener);
        }
        finally
        {
            using (_listenersLock.EnterScope())
            {
                if (listener is not null && !_table.IsShuttingDown)
                {
                    _listeners.Add(listener);
                    registered = true;
                }

                if (--_inFlightListenerStarts == 0 && _listenerStartsDrainedTcs is not null)
                {
                    drainToComplete = _listenerStartsDrainedTcs;
                    _listenerStartsDrainedTcs = null;
                }
            }

            if (listener is not null && !registered)
            {
                listener.Dispose();
            }

            drainToComplete?.TrySetResult();
        }

        ObjectDisposedException.ThrowIf(!registered, this);

        return listener;
    }

    /// <summary>
    /// Initiates an asynchronous outbound TCP connection to <paramref name="remoteEndPoint"/>.
    /// </summary>
    /// <param name="remoteEndPoint">Target <see cref="IPEndPoint"/> or <see cref="DnsEndPoint"/>.</param>
    /// <param name="connectTimeout">Optional dial timeout (<see cref="TimeSpan.Zero"/> uses the OS default).</param>
    /// <param name="initialTag">Optional tag pre-populated before <see cref="ITransportCallbacks.OnConnected"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>A task completing with the <see cref="ConnectResult"/>.</returns>
    public Task<ConnectResult> ConnectAsync(
        EndPoint remoteEndPoint,
        TimeSpan connectTimeout = default,
        object? initialTag = null,
        CancellationToken cancellationToken = default)
    {
        return _dialer.ConnectAsync(remoteEndPoint, connectTimeout, initialTag, cancellationToken);
    }

    /// <summary>
    /// Serializes a frame directly into the connection's pinned outbound buffer using a zero-copy writer.
    /// </summary>
    /// <typeparam name="TWriter">Stack or value-type <see cref="IFrameWriter"/> implementation.</typeparam>
    /// <param name="handle">Target connection handle.</param>
    /// <param name="maxPayloadLength">Maximum payload byte reservation in [1 .. MaxPayloadLength].</param>
    /// <param name="writer">Writer invoked inside the connection send lock.</param>
    /// <returns>Status indicating whether the frame was queued or why it was rejected.</returns>
    public SendStatus TrySend<TWriter>(
        ConnectionHandle handle,
        int maxPayloadLength,
        ref TWriter writer)
        where TWriter : IFrameWriter, allows ref struct
    {
        return _table.TrySend(handle, maxPayloadLength, ref writer);
    }

    /// <summary>
    /// Copies <paramref name="payload"/> directly into the connection's pinned outbound buffer with its length prefix.
    /// </summary>
    /// <param name="handle">Target connection handle.</param>
    /// <param name="payload">Payload bytes to transmit.</param>
    /// <returns>Status indicating whether the frame was queued or why it was rejected.</returns>
    public SendStatus TrySend(ConnectionHandle handle, ReadOnlySpan<byte> payload)
    {
        return _table.TrySend(handle, payload);
    }

    /// <summary>Attempts to read the user tag associated with an active connection.</summary>
    public bool TryGetTag(ConnectionHandle handle, out object? tag) => _table.TryGetTag(handle, out tag);

    /// <summary>Attempts to update the user tag associated with an active connection.</summary>
    public bool TrySetTag(ConnectionHandle handle, object? tag) => _table.TrySetTag(handle, tag);

    /// <summary>Aborts a connection immediately.</summary>
    public bool Disconnect(ConnectionHandle handle, DisconnectReason reason = DisconnectReason.LocalDisconnect) =>
        _table.Disconnect(handle, reason);

    /// <summary>Drains all queued outbound bytes before closing the connection gracefully.</summary>
    public bool DisconnectAfterFlush(ConnectionHandle handle, DisconnectReason reason = DisconnectReason.LocalDisconnect) =>
        _table.DisconnectAfterFlush(handle, reason);

    /// <summary>
    /// Deterministically stops all listeners, cancels pending dials, stops the timeout reaper,
    /// aborts active connections, and waits for all slots to drain.
    /// Canceling <paramref name="cancellationToken"/> cancels only the caller's wait without aborting shutdown.
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token for waiting on final slot drain.</param>
    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        Task core;
        using (_listenersLock.EnterScope())
        {
            _shutdownCoreTask ??= ShutdownCoreAsync();
            core = _shutdownCoreTask;
        }

        return cancellationToken.CanBeCanceled ? core.WaitAsync(cancellationToken) : core;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ShutdownAsync().GetAwaiter().GetResult();
    }

    private async Task ShutdownCoreAsync()
    {
        Task? waitForListenerStarts = null;
        using (_listenersLock.EnterScope())
        {
            _table.MarkShuttingDown();
            if (_inFlightListenerStarts > 0)
            {
                _listenerStartsDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitForListenerStarts = _listenerStartsDrainedTcs.Task;
            }
        }

        if (waitForListenerStarts is not null)
        {
            await waitForListenerStarts.ConfigureAwait(false);
        }

        TcpServerListener[] listenersSnapshot;
        using (_listenersLock.EnterScope())
        {
            listenersSnapshot = [.. _listeners];
        }

        if (listenersSnapshot.Length > 0)
        {
            var stopTasks = new Task[listenersSnapshot.Length];
            for (int i = 0; i < listenersSnapshot.Length; i++)
            {
                stopTasks[i] = listenersSnapshot[i].StopAsync();
            }

            await Task.WhenAll(stopTasks).ConfigureAwait(false);
        }

        await _dialer.CancelAllAndWaitAsync().ConfigureAwait(false);
        await _reaper.DisposeAsync().ConfigureAwait(false);

        _table.AbortAllActive(DisconnectReason.HostShutdown);
        await _table.WaitForAllSlotsDrainedAsync(CancellationToken.None).ConfigureAwait(false);

        if (_table.ActiveConnectionCount == 0)
        {
            _table.DisposeSlotPrimitives();
        }

        _dialer.Dispose();
    }

    private void RemoveListener(TcpServerListener listener)
    {
        using (_listenersLock.EnterScope())
        {
            _listeners.Remove(listener);
        }
    }
}
