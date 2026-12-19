using System.Runtime.CompilerServices;
using System.Threading;

namespace DunePresentationTests.Internal;

/// <summary>
/// These suites run real-socket races and park threads on purpose. The thread pool
/// starts with roughly one worker per core and grows on a slow heuristic, which can
/// delay socket async completions by tens of seconds under that load — a test budget
/// gets eaten by the pool, not by the code under test. Same lesson the infrastructure
/// suites learned the hard way.
/// </summary>
internal static class TestBootstrap
{
    [ModuleInitializer]
    internal static void ConfigureThreadPool()
    {
        ThreadPool.GetMinThreads(out int workers, out int ioPorts);
        if (workers < 64 || ioPorts < 64)
            ThreadPool.SetMinThreads(System.Math.Max(workers, 64), System.Math.Max(ioPorts, 64));
    }
}
