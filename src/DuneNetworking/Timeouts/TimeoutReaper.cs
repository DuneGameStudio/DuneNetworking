using System.Diagnostics;
using DuneNetworking.Connections;

namespace DuneNetworking.Timeouts;

internal sealed class TimeoutReaper : IAsyncDisposable, IDisposable
{
    private readonly ConnectionTable _table;
    private readonly long _partialTimeoutTicks;
    private readonly long _idleTimeoutTicks;
    private readonly Timer? _timer;
    private int _isScanning;
    private int _disposed;

    internal TimeoutReaper(ConnectionTable table, ResolvedNetworkHostOptions options)
    {
        _table = table;
        _partialTimeoutTicks = ToStopwatchTicks(options.PartialFrameTimeout);
        _idleTimeoutTicks = ToStopwatchTicks(options.IdleTimeout);

        if (options.ReaperInterval > TimeSpan.Zero)
        {
            _timer = new Timer(
                static state => ((TimeoutReaper)state!).Sweep(),
                this,
                options.ReaperInterval,
                options.ReaperInterval);
        }
    }

    internal void Sweep()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            int highWater = _table.HighWaterSlotIndex;
            if (highWater < 0)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            bool checkFlushing = _table.ActiveFlushingCount > 0;
            bool checkOpenTimeouts = _partialTimeoutTicks > 0 || _idleTimeoutTicks > 0;

            if (!checkFlushing && !checkOpenTimeouts)
            {
                return;
            }

            for (int i = 0; i <= highWater; i++)
            {
                ConnectionSlot slot = _table.GetSlot(i);
                uint gen = slot.Generation;
                CloseMode mode = slot.CurrentCloseMode;
                if (mode is CloseMode.Closed or CloseMode.Aborted)
                {
                    continue;
                }

                long flushDeadline = slot.FlushDeadlineTicks;
                long partialStart = slot.PartialFrameStartTicks;
                long lastRecv = slot.LastRecvTicks;
                bool isPaused = slot.IsReceivePaused;

                if (slot.Generation != gen)
                {
                    continue;
                }

                if (mode == CloseMode.Flushing)
                {
                    if (checkFlushing && flushDeadline != 0 && now - flushDeadline >= 0)
                    {
                        slot.Disconnect(gen, DisconnectReason.FlushTimeout);
                    }
                }
                else if (mode == CloseMode.Open && !isPaused)
                {
                    if (_partialTimeoutTicks > 0 && partialStart != 0 && now - (partialStart + _partialTimeoutTicks) >= 0)
                    {
                        slot.Disconnect(gen, DisconnectReason.PartialFrameTimeout);
                    }
                    else if (_idleTimeoutTicks > 0 && lastRecv != 0 && now - (lastRecv + _idleTimeoutTicks) >= 0)
                    {
                        slot.Disconnect(gen, DisconnectReason.IdleTimeout);
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _isScanning, 0);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _timer is null)
        {
            return ValueTask.CompletedTask;
        }

        return _timer.DisposeAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _timer?.Dispose();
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
}
