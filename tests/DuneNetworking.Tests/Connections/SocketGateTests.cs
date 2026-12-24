using DuneNetworking.Connections;

namespace DuneNetworking.Tests.Connections;

public sealed class SocketGateTests
{
    private sealed class TrackingResource : IDisposable
    {
        private int _disposeCount;
        private int _activeBorrows;
        private int _overlapViolations;
        private int _borrowAfterDisposeViolations;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int OverlapViolations => Volatile.Read(ref _overlapViolations);
        public int BorrowAfterDisposeViolations => Volatile.Read(ref _borrowAfterDisposeViolations);

        public void EnterBorrow()
        {
            if (Volatile.Read(ref _disposeCount) != 0)
            {
                Interlocked.Increment(ref _borrowAfterDisposeViolations);
            }

            Interlocked.Increment(ref _activeBorrows);
        }

        public void ExitBorrow()
        {
            Interlocked.Decrement(ref _activeBorrows);
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _activeBorrows) != 0)
            {
                Interlocked.Increment(ref _overlapViolations);
            }

            Interlocked.Increment(ref _disposeCount);
        }
    }

    private sealed class GateBox
    {
        public SocketGate<TrackingResource> Gate;
    }

    [Fact]
    public async Task ConcurrentBorrowReturnAndClose_16Threads_DisposesExactlyOnceWithZeroOverlap()
    {
        const int Iterations = 60_000;
        const int Threads = 16;

        var box = new GateBox();
        var barrier = new Barrier(Threads);
        TrackingResource current = null!;
        int totalOverlapViolations = 0;
        int totalBorrowAfterDispose = 0;
        int totalDisposeMismatches = 0;

        var tasks = new Task[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int workerId = t;
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < Iterations; i++)
                {
                    if (workerId == 0)
                    {
                        current = new TrackingResource();
                        box.Gate.Reset(current);
                    }

                    barrier.SignalAndWait();

                    if ((workerId & 3) == 0)
                    {
                        box.Gate.RequestClose();
                    }
                    else
                    {
                        if (box.Gate.TryBorrow(out TrackingResource? res))
                        {
                            res!.EnterBorrow();
                            Thread.SpinWait(workerId & 7);
                            res.ExitBorrow();
                            box.Gate.Return();
                        }
                    }

                    barrier.SignalAndWait();

                    if (workerId == 0)
                    {
                        if (current.DisposeCount != 1)
                        {
                            Interlocked.Increment(ref totalDisposeMismatches);
                        }

                        Interlocked.Add(ref totalOverlapViolations, current.OverlapViolations);
                        Interlocked.Add(ref totalBorrowAfterDispose, current.BorrowAfterDisposeViolations);
                    }

                    barrier.SignalAndWait();
                }
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(tasks);

        Assert.Equal(0, totalDisposeMismatches);
        Assert.Equal(0, totalOverlapViolations);
        Assert.Equal(0, totalBorrowAfterDispose);
    }
}
