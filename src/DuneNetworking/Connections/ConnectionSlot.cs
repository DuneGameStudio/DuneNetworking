using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DuneNetworking.Buffers;
using DuneNetworking.Framing;

namespace DuneNetworking.Connections;

internal sealed class ConnectionSlot : IDisposable
{
    private const int CallerSendInlineBudget = 8;

    private readonly ConnectionTable? _table;
    private readonly int _slotIndex;
    private readonly ITransportCallbacks? _callbacks;
    private readonly ResolvedNetworkHostOptions _options;
    private readonly LengthPrefixFramer _framer;
    private readonly long _flushCloseTimeoutTicks;
    private readonly Lock _sendLock = new();
    private readonly Lock _backpressureLock = new();
    private readonly SocketAsyncEventArgs? _recvSaea;
    private readonly SocketAsyncEventArgs? _sendSaea;
    private readonly RecvContinuationWorkItem? _recvContinuation;
    private readonly SendContinuationWorkItem? _sendContinuation;

    private readonly Action<uint>? _testOnSlabFreed;
    private readonly Action<uint>? _testOnResumeReceive;

    private SocketGate<Socket> _socketGate;
    private ReceiveSlabBuffer _receiveBuffer;
    private OutboundBipBuffer _sendBuffer;
    private EndPoint? _remoteEndPoint;
    private object? _tag;
    private uint _generation;
    private int _closeMode;
    private DisconnectReason _disconnectReason;
    private bool _sendInFlight;
    private bool _wasFlushing;
    private int _activeIoOps;
    private int _outstandingSlabs;
    private int _isRecvPaused;
    private bool _isRecvPausedOnPoolExhaustion;
    private int _requiredReceiveBytes;
    private long _lastRecvTicks;
    private long _partialFrameStartTicks;
    private long _flushDeadlineTicks;
    private Memory<byte> _pendingSendChunk;
#if DEBUG
    private bool _inWriterCallback;
#endif

    internal ConnectionSlot(
        ConnectionTable table,
        int slotIndex,
        ResolvedNetworkHostOptions options,
        ITransportCallbacks callbacks)
    {
        _table = table;
        _slotIndex = slotIndex;
        _options = options;
        _callbacks = callbacks;
        _framer = new LengthPrefixFramer(options.HeaderWidth, options.MaxPayloadLength);
        _flushCloseTimeoutTicks = ToStopwatchTicks(options.FlushCloseTimeout);
        _generation = 1;
        _closeMode = (int)CloseMode.Closed;
        _socketGate.MarkClosed();

        _recvSaea = new SocketAsyncEventArgs();
        _recvSaea.Completed += OnReceiveCompletedStatic;
        _recvSaea.UserToken = this;

        _sendSaea = new SocketAsyncEventArgs();
        _sendSaea.Completed += OnSendCompletedStatic;
        _sendSaea.UserToken = this;

        _recvContinuation = new RecvContinuationWorkItem(this);
        _sendContinuation = new SendContinuationWorkItem(this);
    }

    internal ConnectionSlot(uint generation = 1, Action<uint>? onSlabFreed = null, Action<uint>? onResumeReceive = null)
    {
        _generation = generation;
        _testOnSlabFreed = onSlabFreed;
        _testOnResumeReceive = onResumeReceive;
        _closeMode = (int)CloseMode.Closed;
        _socketGate.MarkClosed();
    }

    internal bool IsReceivePaused
    {
        get => Volatile.Read(ref _isRecvPaused) != 0;
        set => Volatile.Write(ref _isRecvPaused, value ? 1 : 0);
    }

    internal uint Generation => Volatile.Read(ref _generation);

    internal CloseMode CurrentCloseMode => (CloseMode)Volatile.Read(ref _closeMode);

    internal long LastRecvTicks => Volatile.Read(ref _lastRecvTicks);

    internal long PartialFrameStartTicks => Volatile.Read(ref _partialFrameStartTicks);

    internal long FlushDeadlineTicks => Volatile.Read(ref _flushDeadlineTicks);

    internal void AdvanceGeneration()
    {
        uint next = _generation + 1;
        if (next == 0)
        {
            next = 1;
        }

        _tag = null;
        Volatile.Write(ref _generation, next);
    }

    internal object? GetTag(uint generation)
    {
        return Volatile.Read(ref _generation) == generation ? Volatile.Read(ref _tag) : null;
    }

    internal void SetTag(uint generation, object? tag)
    {
        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) == generation)
            {
                Volatile.Write(ref _tag, tag);
            }
        }
    }

    internal bool TryGetTag(uint generation, out object? tag)
    {
        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) == generation && (CloseMode)_closeMode != CloseMode.Closed)
            {
                tag = Volatile.Read(ref _tag);
                return true;
            }
        }

        tag = null;
        return false;
    }

    internal bool TrySetTag(uint generation, object? tag)
    {
        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) == generation && (CloseMode)_closeMode != CloseMode.Closed)
            {
                Volatile.Write(ref _tag, tag);
                return true;
            }
        }

        return false;
    }

    internal bool Activate(Socket socket, EndPoint? remoteEndPoint, PooledSlab recvSlab, PooledSlab sendSlab, object? initialTag, out ConnectionHandle handle)
    {
        uint gen = _generation;
        long now = Stopwatch.GetTimestamp();
        bool abortedOnShutdown = false;

        using (_sendLock.EnterScope())
        {
            if (_table!.IsShuttingDown)
            {
                _disconnectReason = DisconnectReason.None;
                Volatile.Write(ref _tag, null);
                _remoteEndPoint = null;
                Volatile.Write(ref _activeIoOps, 0);
                Volatile.Write(ref _closeMode, (int)CloseMode.Closed);
                _socketGate.MarkClosed();
                abortedOnShutdown = true;
            }
            else
            {
                recvSlab.BindOwner(this, gen);
                _socketGate.Reset(socket);
                _receiveBuffer.Initialize(recvSlab, _options.MinReceiveTailBytes);
                _sendBuffer.Initialize(sendSlab);
                _remoteEndPoint = remoteEndPoint;
                Volatile.Write(ref _tag, initialTag);
                _sendInFlight = false;
                _wasFlushing = false;
                _pendingSendChunk = Memory<byte>.Empty;
                _requiredReceiveBytes = _framer.HeaderSize;
                Volatile.Write(ref _outstandingSlabs, 1);
                Volatile.Write(ref _isRecvPaused, 0);
                _isRecvPausedOnPoolExhaustion = false;
                Volatile.Write(ref _lastRecvTicks, now);
                Volatile.Write(ref _partialFrameStartTicks, 0L);
                Volatile.Write(ref _flushDeadlineTicks, 0L);
                Volatile.Write(ref _activeIoOps, 1);
                _disconnectReason = DisconnectReason.None;
                Volatile.Write(ref _closeMode, (int)CloseMode.Open);
            }
        }

        if (abortedOnShutdown)
        {
            using (_backpressureLock.EnterScope())
            {
                uint next = _generation + 1;
                if (next == 0)
                {
                    next = 1;
                }

                Volatile.Write(ref _generation, next);
                Volatile.Write(ref _isRecvPaused, 0);
                _isRecvPausedOnPoolExhaustion = false;
                Volatile.Write(ref _outstandingSlabs, 0);
            }

            recvSlab.Release();
            sendSlab.Release();
            _table!.OnSlotFinalized(_slotIndex);
            handle = ConnectionHandle.Invalid;
            return false;
        }

        handle = new ConnectionHandle(_slotIndex, gen);
        var ctx = new ConnectionContext(this, handle, remoteEndPoint);
        bool connectedOk = false;
        try
        {
            _callbacks!.OnConnected(ctx);
            connectedOk = true;
        }
        finally
        {
            if (!connectedOk)
            {
                Disconnect(gen, DisconnectReason.LocalDisconnect);
                ReleaseIoOp();
            }
        }

        if (CurrentCloseMode == CloseMode.Open)
        {
            RunReceiveLoop(_options.InlineCompletionsBudget);
        }
        else
        {
            ReleaseIoOp();
        }

        return true;
    }

    internal SendStatus TrySend<TWriter>(uint generation, int maxPayloadLength, ref TWriter writer)
        where TWriter : IFrameWriter, allows ref struct
    {
        Memory<byte> chunkToSend = Memory<byte>.Empty;
        bool startSendLoop = false;

        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) != generation || (CloseMode)_closeMode != CloseMode.Open)
            {
                return SendStatus.Closed;
            }

#if DEBUG
            Debug.Assert(!_inWriterCallback, "Re-entrant TrySend on the same ConnectionSlot inside IFrameWriter.Write is prohibited.");
#endif

            int headerSize = _framer.HeaderSize;
            if (!_sendBuffer.TryReserve(headerSize + maxPayloadLength, out Span<byte> frameSpan, out bool useRegionB))
            {
                return SendStatus.BufferFull;
            }

            int written;
#if DEBUG
            _inWriterCallback = true;
            try
            {
                written = writer.Write(frameSpan.Slice(headerSize, maxPayloadLength));
            }
            finally
            {
                _inWriterCallback = false;
            }
#else
            written = writer.Write(frameSpan.Slice(headerSize, maxPayloadLength));
#endif

            if ((uint)(written - 1) >= (uint)maxPayloadLength)
            {
                return SendStatus.InvalidWriterLength;
            }

            _framer.WriteHeader(frameSpan, written);
            _sendBuffer.CommitWrite(headerSize + written, useRegionB);

            if (!_sendInFlight)
            {
                _sendInFlight = true;
                Interlocked.Increment(ref _activeIoOps);
                chunkToSend = _sendBuffer.AcquireSendChunk();
                startSendLoop = true;
            }
        }

        if (startSendLoop)
        {
            IssueSendLoop(chunkToSend, CallerSendInlineBudget);
        }

        return SendStatus.Queued;
    }

    internal bool Disconnect(uint generation, DisconnectReason reason)
    {
        bool shouldCloseSocket = false;

        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) != generation)
            {
                return false;
            }

            CloseMode mode = (CloseMode)_closeMode;
            if (mode is CloseMode.Closed or CloseMode.Aborted)
            {
                return false;
            }

            if (mode == CloseMode.Flushing &&
                reason is DisconnectReason.PartialFrameTimeout or DisconnectReason.IdleTimeout)
            {
                return false;
            }

            if (mode == CloseMode.Open)
            {
                if (_disconnectReason == DisconnectReason.None)
                {
                    _disconnectReason = reason;
                }
            }
            else if (mode == CloseMode.Flushing &&
                reason is DisconnectReason.FlushTimeout or DisconnectReason.TransportError or DisconnectReason.HostShutdown)
            {
                _disconnectReason = reason;
            }

            Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
            shouldCloseSocket = true;
        }

        if (shouldCloseSocket)
        {
            _socketGate.RequestClose();
            TryReleasePausedReceive();
        }

        return true;
    }

    internal bool DisconnectAfterFlush(uint generation, DisconnectReason reason)
    {
        bool abortImmediately = false;
        bool releasePausedReceive = false;

        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) != generation || (CloseMode)_closeMode != CloseMode.Open)
            {
                return false;
            }

            if (_disconnectReason == DisconnectReason.None)
            {
                _disconnectReason = reason;
            }

            if (_sendInFlight)
            {
                Volatile.Write(ref _closeMode, (int)CloseMode.Flushing);
                if (!_wasFlushing)
                {
                    _wasFlushing = true;
                    Volatile.Write(ref _flushDeadlineTicks, Stopwatch.GetTimestamp() + _flushCloseTimeoutTicks);
                    _table!.IncrementFlushingCount();
                }

                releasePausedReceive = true;
            }
            else
            {
                Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
                abortImmediately = true;
                releasePausedReceive = true;
            }
        }

        if (abortImmediately)
        {
            _socketGate.RequestClose(graceful: true);
        }

        if (releasePausedReceive)
        {
            TryReleasePausedReceive();
        }

        return true;
    }

    internal void OnSlabFreed(uint ownerGeneration)
    {
        if (_testOnSlabFreed is not null)
        {
            _testOnSlabFreed(ownerGeneration);
            return;
        }

        if (_table is null)
        {
            return;
        }

        bool shouldResume = false;
        using (_backpressureLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) != ownerGeneration)
            {
                return;
            }

            int remaining = Interlocked.Decrement(ref _outstandingSlabs);
            Debug.Assert(remaining >= 0);

            if (Volatile.Read(ref _isRecvPaused) != 0 &&
                remaining < _options.MaxInFlightReceiveSlabs &&
                CurrentCloseMode == CloseMode.Open)
            {
                Volatile.Write(ref _isRecvPaused, 0);
                _isRecvPausedOnPoolExhaustion = false;
                shouldResume = true;
            }
        }

        if (shouldResume)
        {
            QueueReceiveResume();
        }
    }

    internal void TryResumeReceive(uint ownerGeneration)
    {
        if (_testOnResumeReceive is not null)
        {
            _testOnResumeReceive(ownerGeneration);
            return;
        }

        if (_table is null)
        {
            return;
        }

        bool shouldResume = false;
        using (_backpressureLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) != ownerGeneration)
            {
                return;
            }

            if (Volatile.Read(ref _isRecvPaused) != 0 &&
                CurrentCloseMode == CloseMode.Open &&
                (_receiveBuffer.CurrentSlab?.RefCount == 1 ||
                    (!_isRecvPausedOnPoolExhaustion && Volatile.Read(ref _outstandingSlabs) < _options.MaxInFlightReceiveSlabs)))
            {
                Volatile.Write(ref _isRecvPaused, 0);
                _isRecvPausedOnPoolExhaustion = false;
                shouldResume = true;
            }
        }

        if (shouldResume)
        {
            QueueReceiveResume();
        }
    }

    public void Dispose()
    {
        _recvSaea?.Dispose();
        _sendSaea?.Dispose();
    }

    private void QueueReceiveResume()
    {
        if (_receiveBuffer.UnreadBytes > 0)
        {
            Volatile.Write(ref _partialFrameStartTicks, Stopwatch.GetTimestamp());
        }

        ThreadPool.UnsafeQueueUserWorkItem(_recvContinuation!, preferLocal: false);
    }

    private void TryReleasePausedReceive()
    {
        // Always synchronize under _backpressureLock to prevent a lost wakeup against TryPrepareReceiveMemoryOrPause.
        bool released = false;
        using (_backpressureLock.EnterScope())
        {
            if (Volatile.Read(ref _isRecvPaused) != 0)
            {
                Volatile.Write(ref _isRecvPaused, 0);
                _isRecvPausedOnPoolExhaustion = false;
                released = true;
            }
        }

        if (released)
        {
            ReleaseIoOp();
        }
    }

    private void RunReceiveLoop(int inlineBudget)
    {
        uint gen = _generation;

        while (inlineBudget-- > 0)
        {
            if (CurrentCloseMode != CloseMode.Open)
            {
                ReleaseIoOp();
                return;
            }

            if (!TryPrepareReceiveMemoryOrPause(gen, out Memory<byte> writeMemory))
            {
                return;
            }

            _recvSaea!.SetBuffer(writeMemory);

            Interlocked.Increment(ref _activeIoOps);
            if (!_socketGate.TryBorrow(out Socket? socket))
            {
                ReleaseIoOp();
                ReleaseIoOp();
                return;
            }

            bool pending = false;
            bool syncFailed = false;
            try
            {
                pending = socket!.ReceiveAsync(_recvSaea);
            }
            catch (SocketException)
            {
                syncFailed = true;
            }
            catch (ObjectDisposedException)
            {
                syncFailed = true;
            }
            finally
            {
                _socketGate.Return();
                ReleaseIoOp();
            }

            if (syncFailed)
            {
                Disconnect(gen, DisconnectReason.TransportError);
                ReleaseIoOp();
                return;
            }

            if (pending)
            {
                return;
            }

            if (!ProcessReceiveCompletion(gen))
            {
                ReleaseIoOp();
                return;
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(_recvContinuation!, preferLocal: false);
    }

    private bool TryPrepareReceiveMemoryOrPause(uint generation, out Memory<byte> writeMemory)
    {
        while (true)
        {
            if (_receiveBuffer.TryPrepareWriteMemory(
                _requiredReceiveBytes,
                _table!.RecvPool,
                this,
                generation,
                _options.MaxInFlightReceiveSlabs,
                ref _outstandingSlabs,
                out writeMemory,
                out bool poolExhausted))
            {
                return true;
            }

            bool shouldRetry = false;
            bool shouldAbortExit = false;

            using (_backpressureLock.EnterScope())
            {
                // Publish paused BEFORE inspecting close mode, ref-count, or slab counts (store-load fence against PooledSlab.Release).
                Interlocked.Exchange(ref _isRecvPaused, 1);

                if (CurrentCloseMode != CloseMode.Open)
                {
                    Volatile.Write(ref _isRecvPaused, 0);
                    _isRecvPausedOnPoolExhaustion = false;
                    shouldAbortExit = true;
                }
                else if (_receiveBuffer.CurrentSlab?.RefCount == 1 ||
                    (Volatile.Read(ref _outstandingSlabs) < _options.MaxInFlightReceiveSlabs &&
                        (!poolExhausted || _table!.RecvPool.FreeCount > 0)))
                {
                    Volatile.Write(ref _isRecvPaused, 0);
                    _isRecvPausedOnPoolExhaustion = false;
                    shouldRetry = true;
                }
                else
                {
                    _isRecvPausedOnPoolExhaustion = poolExhausted;
                    Volatile.Write(ref _partialFrameStartTicks, 0L);
                }
            }

            if (shouldAbortExit)
            {
                ReleaseIoOp();
                writeMemory = Memory<byte>.Empty;
                return false;
            }

            if (!shouldRetry)
            {
                writeMemory = Memory<byte>.Empty;
                return false;
            }
        }
    }

    private bool ProcessReceiveCompletion(uint generation)
    {
        if (CurrentCloseMode != CloseMode.Open)
        {
            return false;
        }

        SocketAsyncEventArgs saea = _recvSaea!;
        if (saea.SocketError != SocketError.Success)
        {
            Disconnect(generation, DisconnectReason.TransportError);
            return false;
        }

        int bytesTransferred = saea.BytesTransferred;
        if (bytesTransferred == 0)
        {
            if (_receiveBuffer.UnreadBytes > 0)
            {
                Disconnect(generation, DisconnectReason.ProtocolError);
            }
            else
            {
                InitiateFlushOrCloseOnRemoteFin(generation);
            }

            return false;
        }

        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastRecvTicks, now);
        _receiveBuffer.AdvanceWrite(bytesTransferred);

        int framesDelivered = 0;
        var ctx = new ConnectionContext(this, new ConnectionHandle(_slotIndex, generation), _remoteEndPoint);

        while (true)
        {
            FrameParseStatus status = _framer.TryReadFrame(ref _receiveBuffer, out FrameLease lease, out int requiredBytes);
            if (status == FrameParseStatus.FrameReady)
            {
                framesDelivered++;
                _callbacks!.OnFrame(ctx, lease);

                if (CurrentCloseMode != CloseMode.Open)
                {
                    return false;
                }

                continue;
            }

            if (status == FrameParseStatus.ProtocolError)
            {
                Disconnect(generation, DisconnectReason.ProtocolError);
                return false;
            }

            _requiredReceiveBytes = requiredBytes;
            LengthPrefixFramer.UpdatePartialFrameClock(
                _receiveBuffer.UnreadBytes,
                framesDelivered,
                now,
                ref _partialFrameStartTicks);
            return true;
        }
    }

    private void InitiateFlushOrCloseOnRemoteFin(uint generation)
    {
        bool abortImmediately = false;

        using (_sendLock.EnterScope())
        {
            if (Volatile.Read(ref _generation) != generation || (CloseMode)_closeMode != CloseMode.Open)
            {
                return;
            }

            if (_disconnectReason == DisconnectReason.None)
            {
                _disconnectReason = DisconnectReason.RemoteClosed;
            }

            if (_sendInFlight)
            {
                Volatile.Write(ref _closeMode, (int)CloseMode.Flushing);
                if (!_wasFlushing)
                {
                    _wasFlushing = true;
                    Volatile.Write(ref _flushDeadlineTicks, Stopwatch.GetTimestamp() + _flushCloseTimeoutTicks);
                    _table!.IncrementFlushingCount();
                }
            }
            else
            {
                Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
                abortImmediately = true;
            }
        }

        if (abortImmediately)
        {
            _socketGate.RequestClose(graceful: true);
        }
    }

    private void IssueSendLoop(Memory<byte> chunk, int inlineBudget)
    {
        while (true)
        {
            _sendSaea!.SetBuffer(chunk);

            Interlocked.Increment(ref _activeIoOps);
            if (!_socketGate.TryBorrow(out Socket? socket))
            {
                ReleaseIoOp();
                using (_sendLock.EnterScope())
                {
                    _sendInFlight = false;
                }

                ReleaseIoOp();
                return;
            }

            bool pending = false;
            bool syncFailed = false;
            try
            {
                pending = socket!.SendAsync(_sendSaea);
            }
            catch (SocketException)
            {
                syncFailed = true;
            }
            catch (ObjectDisposedException)
            {
                syncFailed = true;
            }
            finally
            {
                _socketGate.Return();
                ReleaseIoOp();
            }

            if (syncFailed)
            {
                using (_sendLock.EnterScope())
                {
                    _sendInFlight = false;
                    CloseMode mode = (CloseMode)_closeMode;
                    if (mode == CloseMode.Open && _disconnectReason == DisconnectReason.None)
                    {
                        _disconnectReason = DisconnectReason.TransportError;
                    }
                    else if (mode == CloseMode.Flushing)
                    {
                        _disconnectReason = DisconnectReason.TransportError;
                    }

                    if (mode != CloseMode.Closed)
                    {
                        Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
                    }
                }

                _socketGate.RequestClose();
                TryReleasePausedReceive();
                ReleaseIoOp();
                return;
            }

            if (pending)
            {
                return;
            }

            if (!ProcessSendCompletion(out chunk, out bool continueSending) || !continueSending)
            {
                return;
            }

            if (--inlineBudget <= 0)
            {
                _pendingSendChunk = chunk;
                ThreadPool.UnsafeQueueUserWorkItem(_sendContinuation!, preferLocal: false);
                return;
            }
        }
    }

    private bool ProcessSendCompletion(out Memory<byte> nextChunk, out bool continueSending)
    {
        SocketAsyncEventArgs saea = _sendSaea!;
        if (saea.SocketError != SocketError.Success || saea.BytesTransferred <= 0)
        {
            using (_sendLock.EnterScope())
            {
                _sendInFlight = false;
                CloseMode mode = (CloseMode)_closeMode;
                if (mode == CloseMode.Open && _disconnectReason == DisconnectReason.None)
                {
                    _disconnectReason = DisconnectReason.TransportError;
                }
                else if (mode == CloseMode.Flushing)
                {
                    _disconnectReason = DisconnectReason.TransportError;
                }

                if (mode != CloseMode.Closed)
                {
                    Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
                }
            }

            _socketGate.RequestClose();
            TryReleasePausedReceive();
            ReleaseIoOp();
            nextChunk = Memory<byte>.Empty;
            continueSending = false;
            return false;
        }

        bool finishedFlush = false;
        using (_sendLock.EnterScope())
        {
            _sendBuffer.CompleteSend(saea.BytesTransferred);

            CloseMode mode = (CloseMode)_closeMode;
            if (mode == CloseMode.Aborted)
            {
                _sendInFlight = false;
                nextChunk = Memory<byte>.Empty;
                continueSending = false;
            }
            else if (_sendBuffer.HasBufferedData)
            {
                nextChunk = _sendBuffer.AcquireSendChunk();
                continueSending = true;
                return true;
            }
            else
            {
                _sendInFlight = false;
                if (mode == CloseMode.Flushing)
                {
                    Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
                    finishedFlush = true;
                }

                nextChunk = Memory<byte>.Empty;
                continueSending = false;
            }
        }

        if (finishedFlush)
        {
            _socketGate.RequestClose(graceful: true);
            TryReleasePausedReceive();
        }

        ReleaseIoOp();
        return true;
    }

    private void ReleaseIoOp()
    {
        int remaining = Interlocked.Decrement(ref _activeIoOps);
        Debug.Assert(remaining >= 0, "ConnectionSlot._activeIoOps underflow.");

        if (remaining == 0)
        {
            FinalizeSlot();
        }
    }

    private void FinalizeSlot()
    {
        _socketGate.RequestClose();

        DisconnectReason reason;
        bool wasFlushing;
        using (_sendLock.EnterScope())
        {
            reason = _disconnectReason == DisconnectReason.None ? DisconnectReason.LocalDisconnect : _disconnectReason;
            wasFlushing = _wasFlushing;
            _wasFlushing = false;
            Volatile.Write(ref _flushDeadlineTicks, 0L);
            Volatile.Write(ref _partialFrameStartTicks, 0L);
            Volatile.Write(ref _closeMode, (int)CloseMode.Aborted);
        }

        if (wasFlushing)
        {
            _table!.DecrementFlushingCount();
        }

        _recvSaea!.SetBuffer(Memory<byte>.Empty);
        _sendSaea!.SetBuffer(Memory<byte>.Empty);

        _receiveBuffer.ReleaseCurrentSlab();
        _sendBuffer.ReleaseSlab();

        var oldContext = new ConnectionContext(this, new ConnectionHandle(_slotIndex, _generation), _remoteEndPoint);
        try
        {
            _callbacks!.OnDisconnected(oldContext, reason);
        }
        finally
        {
            using (_sendLock.EnterScope())
            {
                Volatile.Write(ref _tag, null);
                _remoteEndPoint = null;
                Volatile.Write(ref _closeMode, (int)CloseMode.Closed);
            }

            using (_backpressureLock.EnterScope())
            {
                uint next = _generation + 1;
                if (next == 0)
                {
                    next = 1;
                }

                Volatile.Write(ref _generation, next);
                Volatile.Write(ref _isRecvPaused, 0);
                _isRecvPausedOnPoolExhaustion = false;
                Volatile.Write(ref _outstandingSlabs, 0);
            }

            _table!.OnSlotFinalized(_slotIndex);
        }
    }

    private static void OnReceiveCompletedStatic(object? sender, SocketAsyncEventArgs e)
    {
        var slot = (ConnectionSlot)e.UserToken!;
        uint gen = slot._generation;
        if (slot.ProcessReceiveCompletion(gen))
        {
            slot.RunReceiveLoop(slot._options.InlineCompletionsBudget);
        }
        else
        {
            slot.ReleaseIoOp();
        }
    }

    private static void OnSendCompletedStatic(object? sender, SocketAsyncEventArgs e)
    {
        var slot = (ConnectionSlot)e.UserToken!;
        if (slot.ProcessSendCompletion(out Memory<byte> nextChunk, out bool continueSending) && continueSending)
        {
            slot.IssueSendLoop(nextChunk, slot._options.InlineCompletionsBudget);
        }
    }

    private static long ToStopwatchTicks(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return 0L;
        }

        double ticks = duration.TotalSeconds * Stopwatch.Frequency;
        return ticks >= long.MaxValue / 2.0 ? long.MaxValue / 2 : (long)ticks;
    }

    private sealed class RecvContinuationWorkItem(ConnectionSlot slot) : IThreadPoolWorkItem
    {
        public void Execute() => slot.RunReceiveLoop(slot._options.InlineCompletionsBudget);
    }

    private sealed class SendContinuationWorkItem(ConnectionSlot slot) : IThreadPoolWorkItem
    {
        public void Execute()
        {
            Memory<byte> chunk = slot._pendingSendChunk;
            slot._pendingSendChunk = Memory<byte>.Empty;
            slot.IssueSendLoop(chunk, slot._options.InlineCompletionsBudget);
        }
    }
}
