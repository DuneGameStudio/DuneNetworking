using System.Net;
using System.Net.Sockets;
using DuneNetworking.Buffers;

namespace DuneNetworking.Connections;

internal sealed class ConnectionTable
{
    private readonly ResolvedNetworkHostOptions _options;
    private readonly ConnectionSlot[] _slots;
    private readonly FreeSlotStack _freeSlots;
    private readonly TaskCompletionSource _shutdownDrainTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _highWaterSlotIndex = -1;
    private int _activeSlotCount;
    private int _activeFlushingCount;
    private int _isShuttingDown;

    internal ConnectionTable(ResolvedNetworkHostOptions options, ITransportCallbacks callbacks)
    {
        _options = options;

        long maxRecvSlicesLong = (long)options.MaxConnections * options.MaxInFlightReceiveSlabs;
        int maxRecvSlices = (int)Math.Min(int.MaxValue, maxRecvSlicesLong);
        RecvPool = new PinnedSlabPool(options.ReceiveBufferBytes, maxRecvSlices, options.PreAllocatedConnections);
        SendPool = new PinnedSlabPool(options.SendBufferBytes, options.MaxConnections, options.PreAllocatedConnections);

        _freeSlots = new FreeSlotStack(options.MaxConnections);
        _slots = new ConnectionSlot[options.MaxConnections];
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i] = new ConnectionSlot(this, i, options, callbacks);
        }
    }

    internal PinnedSlabPool RecvPool { get; }

    internal PinnedSlabPool SendPool { get; }

    internal int HighWaterSlotIndex => Volatile.Read(ref _highWaterSlotIndex);

    internal int ActiveConnectionCount => Volatile.Read(ref _activeSlotCount);

    internal int ActiveFlushingCount => Volatile.Read(ref _activeFlushingCount);

    internal bool IsShuttingDown => Volatile.Read(ref _isShuttingDown) != 0;

    internal ConnectionSlot GetSlot(int index) => _slots[index];

    internal bool TryActivate(Socket socket, object? initialTag, out ConnectionHandle handle)
    {
        if (IsShuttingDown || !TryGetRemoteEndPoint(socket, out EndPoint? remoteEndPoint))
        {
            handle = ConnectionHandle.Invalid;
            return false;
        }

        if (!_freeSlots.TryPop(out int slotIndex))
        {
            handle = ConnectionHandle.Invalid;
            return false;
        }

        Interlocked.Increment(ref _activeSlotCount);
        if (IsShuttingDown)
        {
            _freeSlots.Push(slotIndex);
            DecrementActiveSlotCount();
            handle = ConnectionHandle.Invalid;
            return false;
        }

        ConnectionSlot slot = _slots[slotIndex];

        if (!RecvPool.TryRent(out PooledSlab? recvSlab))
        {
            _freeSlots.Push(slotIndex);
            DecrementActiveSlotCount();
            handle = ConnectionHandle.Invalid;
            return false;
        }

        if (!SendPool.TryRent(out PooledSlab? sendSlab))
        {
            recvSlab!.Release();
            _freeSlots.Push(slotIndex);
            DecrementActiveSlotCount();
            handle = ConnectionHandle.Invalid;
            return false;
        }

        UpdateHighWater(slotIndex);
        if (!slot.Activate(socket, remoteEndPoint, recvSlab!, sendSlab!, initialTag, out handle))
        {
            handle = ConnectionHandle.Invalid;
            return false;
        }

        return true;
    }

    private static bool TryGetRemoteEndPoint(Socket socket, out EndPoint? remoteEndPoint)
    {
        // Cold-path BCL boundary: getpeername throws if peer sent immediate RST prior to activation.
        try
        {
            remoteEndPoint = socket.RemoteEndPoint;
            return true;
        }
        catch (SocketException)
        {
            remoteEndPoint = null;
            return false;
        }
        catch (ObjectDisposedException)
        {
            remoteEndPoint = null;
            return false;
        }
    }

    internal SendStatus TrySend<TWriter>(ConnectionHandle handle, int maxPayloadLength, ref TWriter writer)
        where TWriter : IFrameWriter, allows ref struct
    {
        if (maxPayloadLength <= 0)
        {
            return SendStatus.InvalidLength;
        }

        if (maxPayloadLength > _options.MaxPayloadLength)
        {
            return SendStatus.TooLarge;
        }

        if (!handle.IsValid || (uint)handle.SlotIndex >= (uint)_slots.Length)
        {
            return SendStatus.Closed;
        }

        return _slots[handle.SlotIndex].TrySend(handle.Generation, maxPayloadLength, ref writer);
    }

    internal SendStatus TrySend(ConnectionHandle handle, ReadOnlySpan<byte> payload)
    {
        var writer = new SpanFrameWriter(payload);
        return TrySend(handle, payload.Length, ref writer);
    }

    internal bool TryGetTag(ConnectionHandle handle, out object? tag)
    {
        if (!handle.IsValid || (uint)handle.SlotIndex >= (uint)_slots.Length)
        {
            tag = null;
            return false;
        }

        return _slots[handle.SlotIndex].TryGetTag(handle.Generation, out tag);
    }

    internal bool TrySetTag(ConnectionHandle handle, object? tag)
    {
        if (!handle.IsValid || (uint)handle.SlotIndex >= (uint)_slots.Length)
        {
            return false;
        }

        return _slots[handle.SlotIndex].TrySetTag(handle.Generation, tag);
    }

    internal bool Disconnect(ConnectionHandle handle, DisconnectReason reason)
    {
        if (!handle.IsValid || (uint)handle.SlotIndex >= (uint)_slots.Length)
        {
            return false;
        }

        return _slots[handle.SlotIndex].Disconnect(handle.Generation, reason);
    }

    internal bool DisconnectAfterFlush(ConnectionHandle handle, DisconnectReason reason)
    {
        if (!handle.IsValid || (uint)handle.SlotIndex >= (uint)_slots.Length)
        {
            return false;
        }

        return _slots[handle.SlotIndex].DisconnectAfterFlush(handle.Generation, reason);
    }

    internal void MarkShuttingDown()
    {
        Volatile.Write(ref _isShuttingDown, 1);
    }

    internal void AbortAllActive(DisconnectReason reason)
    {
        int highWater = HighWaterSlotIndex;
        for (int i = 0; i <= highWater; i++)
        {
            ConnectionSlot slot = _slots[i];
            uint gen = slot.Generation;
            CloseMode mode = slot.CurrentCloseMode;
            if (mode is CloseMode.Open or CloseMode.Flushing)
            {
                slot.Disconnect(gen, reason);
            }
        }
    }

    internal Task WaitForAllSlotsDrainedAsync(CancellationToken cancellationToken)
    {
        if (ActiveConnectionCount == 0)
        {
            _shutdownDrainTcs.TrySetResult();
            return Task.CompletedTask;
        }

        return cancellationToken.CanBeCanceled
            ? _shutdownDrainTcs.Task.WaitAsync(cancellationToken)
            : _shutdownDrainTcs.Task;
    }

    internal void DisposeSlotPrimitives()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Dispose();
        }
    }

    internal void IncrementFlushingCount() => Interlocked.Increment(ref _activeFlushingCount);

    internal void DecrementFlushingCount() => Interlocked.Decrement(ref _activeFlushingCount);

    internal void OnSlotFinalized(int slotIndex)
    {
        _freeSlots.Push(slotIndex);
        DecrementActiveSlotCount();
    }

    private void DecrementActiveSlotCount()
    {
        if (Interlocked.Decrement(ref _activeSlotCount) == 0 && IsShuttingDown)
        {
            _shutdownDrainTcs.TrySetResult();
        }
    }

    private void UpdateHighWater(int slotIndex)
    {
        int current = Volatile.Read(ref _highWaterSlotIndex);
        while (slotIndex > current)
        {
            int prev = Interlocked.CompareExchange(ref _highWaterSlotIndex, slotIndex, current);
            if (prev == current)
            {
                return;
            }

            current = prev;
        }
    }
}
