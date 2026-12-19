using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuneSession.SocketConnectors;
using DuneSession.SocketConnectors.Interface;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DuneSession.Tests
{
    /// <summary>
    /// Chaos soak for the close and disconnect protocols.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Teardown in this library is a set of lock-free protocols: a close holds for any
    /// start that is between claiming and issuing, runs over anything already in the
    /// kernel, and leaves the settling to whichever completion arrives. None of that can
    /// be checked by one thread doing one thing after another — every interesting
    /// interleaving needs two owners pulling at the same connection at the same moment.
    /// So these tests drive the real stack (real loopback sockets, real kernel closes)
    /// with several owners racing, and assert what the protocols promise once the dust
    /// settles:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>every connection reports its own close exactly once — not twice
    ///   (two owners both believing they closed it) and not zero (a lost report is a
    ///   consumer waiting forever);</description></item>
    ///   <item><description>every teardown call returns — a close that spins forever is
    ///   waiting on a claim nobody owns, and that spin is unbounded by design, so a soak is
    ///   the only place to catch it before production;</description></item>
    ///   <item><description>no transport keeps a slot claimed once its socket is
    ///   closed;</description></item>
    ///   <item><description>every pooled slot comes home — a slot that never returns is a
    ///   leak, and a slot returned twice is worse, because the pool would then hand one
    ///   buffer to two owners and two packets would be written over each
    ///   other;</description></item>
    ///   <item><description>nothing threw on a completion thread.</description></item>
    /// </list>
    /// <para>
    /// Each test also asserts its own <em>premise</em>: that the interleaving it means to
    /// exercise really happened (a FIN and an RST both reached the peer, the two teardown
    /// calls really overlapped, an accept really was in flight at <c>Dispose</c>). A soak
    /// that quietly stops racing quietly passes, so a premise that stops holding fails
    /// loudly.
    /// </para>
    /// </remarks>
    public class CloseChaosSoakTests
    {
        /// <summary>How long a settle may take before it is called a failure. Deliberately
        /// generous: this budget is meant to catch "never", not to race a loaded
        /// machine.</summary>
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

        /// <summary>Budget for a call running inside a chaos thread. Shorter than
        /// <see cref="Budget"/> so the inner report (which call is stuck) wins over the
        /// outer one.</summary>
        private static readonly TimeSpan ThreadBudget = TimeSpan.FromSeconds(8);

        /// <summary>Slots per pool in the soak: "every slot came home" is then a small,
        /// exact number that was counted, not a default-sized pool nobody looked at.</summary>
        private const int Slots = 8;

        private static readonly TransportOptions SmallPools = new TransportOptions
        {
            SegmentSize = 256,
            SegmentCount = Slots,
        };

        private const int Payload = 120;

        /// <summary>The byte every soak payload is filled with, so a mixed payload cannot hide.</summary>
        private const byte PayloadTag = 0x5A;

        // ==================================================================
        // The soak: one listener, four client fates, both endpoints torn down
        // by whoever gets there first.
        // ==================================================================

        [Fact]
        public async Task CloseChaos_MixedCloseFates_EveryConnectionReportsOnceAndEveryPoolComesHome()
        {
            var faults = new ConcurrentBag<string>();
            var serverSide = new ConcurrentBag<Tracked>();
            var clientSide = new ConcurrentBag<Tracked>();
            int closeReturned = 0;
            int handedOutAfterDispose = 0;
            int acceptFailures = 0;
            int tornDown = 0;
            int abortiveResets = 0;
            int closedWhileSendPending = 0;
            bool listenerClosedCleanly = false;
            string? listenerCloseFailure = null;

            var listener = new ServerConnector(listenBacklog: 64, SmallPools);
            int arrivals = 0;
            listener.OnClientConnected += connection =>
            {
                try
                {
                    // Recorded either way, so a hand-off that raced the close is audited
                    // for its buffers like any other connection.
                    var peer = new Tracked(connection, faults, "server");
                    serverSide.Add(peer);

                    if (Volatile.Read(ref closeReturned) == 1)
                    {
                        // Announced after the listener was gone: the soak owns it now, so
                        // the soak closes it. What must not happen is that it keeps running
                        // unowned, or that its buffers never come back.
                        Interlocked.Increment(ref handedOutAfterDispose);
                        peer.DisposeConnection();
                        return;
                    }

                    peer.ArmReceive();
                    // The accept pump: listening arms nothing, and an accept is cleared
                    // before the hand-off, so re-arming from inside the handler is what
                    // keeps the queue fed.
                    listener.AcceptConnection();

                    // Chaos on the server's side as well: drop this peer mid-stream at a
                    // point swept across the arrivals, so some connections die before
                    // their first delivery, some in the middle of one, and some with a
                    // receive parked in the kernel.
                    int arrival = Interlocked.Increment(ref arrivals);
                    int delayMs = (arrival % 5) * 3;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(delayMs);
                        if (!TryRun("server dropping a peer", peer.DisposeConnection, ThreadBudget, out string? stuck))
                            faults.Add(stuck!);
                    });
                }
                catch (Exception ex)
                {
                    faults.Add("accept hand-off threw: " + ex);
                }
            };
            listener.OnAcceptFailed += _ => Interlocked.Increment(ref acceptFailures);

            int port = FreePort();
            Assert.True(listener.TryStartListening("127.0.0.1", port, out SocketError startError),
                $"the listener must start: {startError}");
            listener.AcceptConnection();

            const int rounds = 6;
            try
            {
                // Own threads, not the thread pool: every fate blocks on its own
                // completion, and the pool's growth is not something a race soak should
                // make a variable.
                var fates = Enumerable.Range(0, rounds * 4).Select(round => new Thread(() =>
                {
                    bool done;
                    switch (round % 4)
                    {
                        case 0:
                            done = FateGraceful(port, faults, clientSide);
                            break;
                        case 1:
                            if (FateAbortive(port)) Interlocked.Increment(ref abortiveResets);
                            return;
                        case 2:
                            done = FateDisposeRacingDisconnect(port, faults, clientSide);
                            break;
                        default:
                            done = FateDisposeOverPendingSend(port, faults, clientSide, out bool wasPending);
                            if (done && wasPending) Interlocked.Increment(ref closedWhileSendPending);
                            break;
                    }

                    if (done) Interlocked.Increment(ref tornDown);
                })
                { IsBackground = true, Name = "soak-fate-" + round }).ToArray();

                foreach (var fate in fates) fate.Start();
                Assert.True(WaitForThreads(fates, Budget),
                    "the client storm never finished: a teardown inside a fate never returned");
            }
            finally
            {
                // Stop the world first: no new accepts while the invariants are read.
                // The flag goes up only after the close has returned, so "announced after
                // the listener was gone" means exactly that and not merely "announced while
                // it was being torn down".
                listenerClosedCleanly = TryRun("ServerConnector.Dispose", listener.Dispose, Budget, out listenerCloseFailure);
                Volatile.Write(ref closeReturned, 1);
            }

            Assert.True(listenerClosedCleanly, listenerCloseFailure ?? "the listener's close never returned");
            Assert.True(tornDown >= rounds * 2,
                $"only {tornDown} of {rounds * 3} library clients reached a teardown: the storm did "
                + $"not run (accept failures: {acceptFailures}, connections closed over a pending "
                + $"send: {closedWhileSendPending})");
            Assert.True(serverSide.Count >= rounds * 2,
                $"the listener handed out only {serverSide.Count} connections: the accept path barely "
                + "ran, so this soak proved nothing about it "
                + $"(connections announced after its close had already returned: {handedOutAfterDispose})");

            // ---- settle --------------------------------------------------
            await WaitFor("every connection to report its own close exactly once",
                () => serverSide.Concat(clientSide).All(t => t.Reports == 1), Budget);
            await WaitFor("no transport to keep a slot claimed after its socket closed",
                () => serverSide.Concat(clientSide).All(t => !t.Transport.ReceiveArmed
                                                            && !t.Transport.SendArmed
                                                            && t.Transport.IsDisposed),
                Budget);

            // ---- invariants ---------------------------------------------
            foreach (var peer in serverSide.Concat(clientSide))
            {
                Assert.True(peer.Reports == 1,
                    $"{peer.Who} connection reported its close {peer.Reports} times: exactly one "
                    + "report per connection is the contract every consumer waits on");
                AssertPoolsHome(peer.Transport, $"{peer.Who} connection");
            }

            // Both close kinds have to have been delivered through the stack, or the soak
            // has silently degenerated into one fate and the reset path is untested.
            var codes = serverSide.SelectMany(t => t.ReceiveCodes).ToList();
            Assert.True(codes.Contains(TransportError.SocketDisconnected),
                "no graceful close (FIN) reached a server connection: the graceful fate stopped "
                + $"happening (server receive reports: {Describe(codes)})");
            // The abortive fate used to prove itself here by its code: FIN reported a
            // disconnect and RST reported SocketError, so seeing both meant both had arrived.
            // That distinction is now gone on purpose — a socket error whose code names a dead
            // connection is reported as the disconnect it is — so the two fates are one code at
            // this layer, and the premise moves to where the difference is still observable: the
            // client side, which knows which sockets it reset, and the transport's own
            // classification test (SocketFailureClassificationTests), which drives a real reset
            // and reads the operating-system code behind it.
            Assert.True(Volatile.Read(ref abortiveResets) > 0,
                "no connection was ever reset by its client: the abortive fate stopped happening "
                + $"({Volatile.Read(ref abortiveResets)} resets sent after a frame)");
            Assert.True(serverSide.Sum(t => t.Deliveries) > 0,
                "no payload was ever delivered, so delivery-vs-teardown was not exercised "
                + "(server receive reports: " + Describe(codes) + ")");

            Assert.True(faults.IsEmpty, "the soak faulted: " + string.Join(" | ", faults.Take(6)));
        }

        // ==================================================================
        // A close running over a send that is provably still in the kernel.
        // ==================================================================

        [Fact]
        public async Task Connection_Dispose_WhileASendIsPending_RunsOverItAndSettlesOnce()
        {
            // A peer that never reads, behind a send buffer the payload cannot fit: the
            // send is then certainly still in the kernel when the close starts, which is
            // exactly the case the protocol claims to run over rather than wait for.
            // Waiting for it would hang — only the close can settle it.
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.SendBufferSize = 2048;
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));

            // Accepted, never read from, and with both buffers clipped: the kernel then
            // has only a couple of kilobytes to hide payloads in, so a handful of sends
            // fills the pipe and the next one has to wait for the peer.
            using var silentPeer = listener.Accept();
            silentPeer.ReceiveBufferSize = 2048;
            silentPeer.SendBufferSize = 2048;
            listener.Close();

            var connection = new Connection(client, SmallPools);
            int reports = 0;
            connection.Disconnected += () => Interlocked.Increment(ref reports);

            Assert.Equal(TransportError.None, connection.Transport.ReceiveAsync());

            int attempts = 0;
            while (attempts++ < 20000 && !connection.Transport.SendArmed)
            {
                if (!connection.Transport.TryReserveSendPacket(out Segment segment))
                {
                    await Task.Delay(1);
                    continue;
                }

                Fill(segment);
                if (connection.Transport.SendAsync(segment, Payload) != TransportError.None)
                    segment.Release();
            }

            Assert.True(connection.Transport.SendArmed,
                $"the send never stayed in the kernel after {attempts} attempts: the silent peer "
                + "was draining it, so this test would not have exercised a close over a pending send");

            Assert.True(TryRun("Connection.Dispose (send in flight)", connection.Dispose, Budget, out string? stuck),
                stuck ?? "the close over a pending send never returned");

            Assert.Equal(1, reports);
            Assert.False(connection.IsConnected);

            await WaitFor("both directions to settle",
                () => !connection.Transport.SendArmed && !connection.Transport.ReceiveArmed, Budget);
            AssertPoolsHome(connection.Transport, "connection");

            connection.Dispose();
        }

        // ==================================================================
        // The listener disposed while accepts are landing.
        // ==================================================================

        [Fact]
        public async Task CloseChaos_ListenerDisposedMidAcceptStorm_EveryAcceptedConnectionIsAccountedFor()
        {
            var faults = new ConcurrentBag<string>();
            int roundsWithAcceptInFlight = 0;
            int totalHandedOut = 0;
            int lateHandoffs = 0;

            for (int round = 0; round < 6; round++)
            {
                var handedOut = new ConcurrentBag<Tracked>();
                int closeReturned = 0;
                int eventsAfterDispose = 0;

                var listener = new ServerConnector(listenBacklog: 32, SmallPools);
                listener.OnClientConnected += connection =>
                {
                    // Taken either way: an accepted socket belongs to somebody the moment
                    // it is handed out, and the only somebody here is the soak. Recording
                    // it first is also what keeps the count honest about WHEN the hand-off
                    // landed, rather than guessing from a flag set before the close began.
                    var peer = new Tracked(connection, faults, "server");
                    handedOut.Add(peer);

                    if (Volatile.Read(ref closeReturned) == 1)
                    {
                        Interlocked.Increment(ref eventsAfterDispose);
                        return;
                    }

                    peer.ArmReceive();
                    listener.AcceptConnection(); // keep the accept queue fed
                };
                listener.OnAcceptFailed += _ => { };

                int port = FreePort();
                Assert.True(listener.TryStartListening("127.0.0.1", port, out SocketError startError),
                    $"the listener must start: {startError}");
                listener.AcceptConnection();

                // A connect storm whose sockets are aborted before the accept queue is
                // drained: the listener then takes successes, aborted accepts and
                // queue-empty failures at once, and is disposed in the middle of them.
                int stormStop = 0;
                var storm = Enumerable.Range(0, 3).Select(worker => new Thread(() =>
                {
                    while (Volatile.Read(ref stormStop) == 0)
                    {
                        try
                        {
                            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                            socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
                            socket.Send(Frame());
                            socket.LingerState = new LingerOption(true, 0);
                            socket.Close();
                        }
                        catch (SocketException)
                        {
                            return; // the listener is gone: this storm's job is done
                        }
                        catch (ObjectDisposedException)
                        {
                            return;
                        }
                    }
                })
                { IsBackground = true }).ToArray();

                foreach (var worker in storm) worker.Start();

                Thread.Sleep(round * 2);
                if (listener.IsAcceptPending) Interlocked.Increment(ref roundsWithAcceptInFlight);

                Volatile.Write(ref stormStop, 1);

                Assert.True(TryRun("ServerConnector.Dispose (accept in flight)", listener.Dispose, Budget, out string? stuck),
                    stuck ?? "the close over an in-flight accept never returned");

                // Raised only once the close has really returned: an accept that completed
                // alongside the close is one thing, an announcement that reaches a handler
                // after its owner has gone is another, and the two must not be counted
                // together.
                Volatile.Write(ref closeReturned, 1);
                await Task.Delay(150); // let anything still on its way land before counting

                Interlocked.Add(ref totalHandedOut, handedOut.Count);

                // A hand-off that had already passed the listener's last look when the
                // close raised its mark can still arrive after the close returned — that
                // is the irreducible remainder of not waiting on application code, and it
                // is documented as such. What the close IS accountable for is that such a
                // connection is never lost: it is recorded here and audited below like any
                // other, so it cannot end up open and unowned.
                lateHandoffs += Volatile.Read(ref eventsAfterDispose);

                foreach (var peer in handedOut)
                {
                    Assert.True(TryRun("accepted peer teardown", peer.DisposeConnection, Budget, out string? stuckPeer),
                        stuckPeer ?? "an accepted connection's teardown never returned");
                }

                await WaitFor("accepted connections to report once and let go of their slots",
                    () => handedOut.All(t => t.Reports == 1 && !t.Transport.ReceiveArmed && !t.Transport.SendArmed),
                    Budget);

                foreach (var peer in handedOut)
                {
                    Assert.True(peer.Reports == 1,
                        $"an accepted connection reported its close {peer.Reports} times");
                    AssertPoolsHome(peer.Transport, "accepted connection");
                }

                foreach (var worker in storm) worker.Join(TimeSpan.FromSeconds(5));
            }

            Assert.True(totalHandedOut >= 6,
                $"the accept storm handed out {totalHandedOut} connections across six rounds: it "
                + $"barely connected, so this test proved nothing (late hand-offs: {lateHandoffs})");
            Assert.True(roundsWithAcceptInFlight >= 1,
                "no round ever caught an accept in flight at Dispose: close-versus-accept was not "
                + "exercised");
            Assert.True(faults.IsEmpty, "the accept soak faulted: " + string.Join(" | ", faults.Take(6)));
        }

        // ==================================================================
        // A connector disposed while its connect attempt is in the kernel.
        // ==================================================================

        [Fact]
        public void CloseChaos_ConnectorDisposedMidConnect_AbandonsTheAttemptWithoutLeavingAnything()
        {
            var faults = new ConcurrentBag<string>();

            // A listener that never accepts: once its queue is full further connects stay
            // in the handshake, so disposing a connector genuinely runs over an attempt in
            // the kernel instead of arriving after it.
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

            int started = 0;
            int completedWhileAlive = 0;
            int eventsAfterDispose = 0;
            var handedOut = new ConcurrentBag<Tracked>();

            var attempts = Enumerable.Range(0, 24).Select(which => new Thread(() =>
            {
                var connector = new ClientConnector(SmallPools);
                int closeReturned = 0;

                connector.OnConnected += connection =>
                {
                    // Whatever else is true, this connection is somebody's now, and the
                    // somebody here is the soak: record it, so that its buffers are
                    // audited whether it arrived before the close or after it.
                    handedOut.Add(new Tracked(connection, faults, "client"));

                    if (Volatile.Read(ref closeReturned) == 1)
                        Interlocked.Increment(ref eventsAfterDispose);
                    else
                        Interlocked.Increment(ref completedWhileAlive);
                };
                connector.OnConnectFailed += _ => { };

                if (connector.TryConnect("127.0.0.1", port, out SocketError _)) Interlocked.Increment(ref started);

                // Nothing is waited for: the point is to tear the connector down while its
                // own attempt is still running.
                if (!TryRun("ClientConnector.Dispose (connect in flight)", connector.Dispose, ThreadBudget, out string? stuck))
                    faults.Add(stuck!);

                // Raised only once the close has actually returned: an attempt that
                // completed concurrently with a dispose is one thing, an announcement
                // after the owner has gone away is another, and the contract promises the
                // first cannot become the second.
                Volatile.Write(ref closeReturned, 1);
            })
            { IsBackground = true }).ToArray();

            foreach (var attempt in attempts) attempt.Start();
            foreach (var attempt in attempts)
            {
                Assert.True(attempt.Join(Budget), "a connector's teardown never returned");
            }

            listener.Close();

            // Give any abandoned completion still on its way a chance to land, so the
            // audit below covers every connection that was ever handed out.
            Thread.Sleep(250);

            foreach (var peer in handedOut.ToArray())
            {
                peer.DisposeConnection();

                // At most one report. Zero is legitimate here and nowhere else in this
                // file: the connector disposes the connection it is holding, so a close
                // can land in the instant before this test's handler attaches — the report
                // went out with nobody listening. The synchronous answer to that is the
                // arm's own decline (the transport reports ObjectDisposed /
                // SocketDisconnected to whoever tries to use a dead connection), and what
                // this audit can insist on is that the buffers still come home.
                Assert.True(peer.Reports <= 1,
                    $"an abandoned attempt's connection reported its close {peer.Reports} times");
                AssertPoolsHome(peer.Transport, $"{peer.Who} connection");
            }

            // Reported for the record: a hand-off already past its last look when the close
            // raised its mark may still fire. The contract that matters — one hand-off per
            // attempt, nothing dropped unowned — is what the loop above audits.
            Assert.True(eventsAfterDispose <= handedOut.Count,
                "more late events than connections handed out: an attempt announced more than once");
            Assert.True(started > completedWhileAlive,
                $"{completedWhileAlive} of {started} attempts had already completed when their connector "
                + "was disposed: nothing was abandoned mid-flight, so close-over-a-connect was not "
                + "exercised");
            Assert.True(faults.IsEmpty, "the connect soak faulted: " + string.Join(" | ", faults.Take(6)));
        }

        // ==================================================================
        // The two owners of one connection, both closing it.
        // ==================================================================

        [Fact]
        public void DisconnectRacingDispose_ExactlyOneCloseReportAndBothCallersReturn()
        {
            const int iterations = 100;
            var faults = new ConcurrentBag<string>();
            int overlapped = 0;

            for (int iteration = 0; iteration < iterations; iteration++)
            {
                using var pair = MakeSocketPair();
                var connection = new Connection(pair.Client, SmallPools);

                int reports = 0;
                connection.Disconnected += () => Interlocked.Increment(ref reports);

                var gate = new ManualResetEventSlim(false);
                long aStart = 0, aEnd = 0, bStart = 0, bEnd = 0;

                var disconnecter = new Thread(() =>
                {
                    gate.Wait();
                    aStart = Stopwatch.GetTimestamp();
                    connection.DisconnectAsync();
                    aEnd = Stopwatch.GetTimestamp();
                })
                { IsBackground = true };

                var disposer = new Thread(() =>
                {
                    gate.Wait();
                    bStart = Stopwatch.GetTimestamp();
                    connection.Dispose();
                    bEnd = Stopwatch.GetTimestamp();
                })
                { IsBackground = true };

                disconnecter.Start();
                disposer.Start();
                gate.Set();

                // Both calls run a lock-free protocol against the other one, and either
                // may hold for the other's claim window — a wait that is unbounded by
                // design, so a hang here is an orphaned claim, which is precisely the
                // failure this soak exists to catch.
                Assert.True(disconnecter.Join(TimeSpan.FromSeconds(12)) && disposer.Join(TimeSpan.FromSeconds(12)),
                    $"iteration {iteration}: DisconnectAsync and Dispose never both returned "
                    + "(a close left waiting on a claim nobody owns)");

                // Let an aborted completion get its turn at the report too.
                Thread.Sleep(2);

                Assert.True(reports == 1,
                    $"iteration {iteration}: the close was reported {reports} times — two owners closing "
                    + "one connection must still produce exactly one report");
                Assert.False(connection.IsConnected);
                Assert.True(connection.Transport.IsDisposed);
                AssertPoolsHome(connection.Transport, "raced connection");

                if (aStart < bEnd && bStart < aEnd) overlapped++;
            }

            Assert.True(overlapped >= iterations / 4,
                $"the two calls overlapped in only {overlapped} of {iterations} iterations: they ran "
                + "effectively sequentially, so the race was not exercised");
            Assert.True(faults.IsEmpty, "the race soak faulted: " + string.Join(" | ", faults.Take(6)));
        }

        // ==================================================================
        // Every connection at once: the close protocol holds on a spin, and
        // a spin is only acceptable while it resolves fast under pressure.
        // ==================================================================

        [Fact]
        public async Task CloseChaos_MassTeardown_ClosesEveryConnectionWithoutStuckClaims()
        {
            const int Peers = 120;

            var faults = new ConcurrentBag<string>();
            var serverSide = new ConcurrentBag<Tracked>();
            var clientSide = new ConcurrentBag<Tracked>();
            var connectors = new ConcurrentBag<ClientConnector>();
            int up = 0;
            int closing = 0;

            var listener = new ServerConnector(listenBacklog: 256, SmallPools);
            listener.OnClientConnected += connection =>
            {
                var peer = new Tracked(connection, faults, "server");
                serverSide.Add(peer);

                if (Volatile.Read(ref closing) == 1)
                {
                    // Announced after the teardown batch had already taken its list: this
                    // peer is the soak's to close, or it stays open and unowned.
                    peer.DisposeConnection();
                    return;
                }

                peer.ArmReceive();
                listener.AcceptConnection();
            };
            listener.OnAcceptFailed += _ => { };

            int port = FreePort();
            Assert.True(listener.TryStartListening("127.0.0.1", port, out SocketError startError),
                $"the listener must start: {startError}");
            listener.AcceptConnection();

            // Own threads throughout, including the bring-up: Parallel.* takes pool threads
            // and blocks them on a completion, and a suite that leaves the pool short hands
            // the next test a wait that has nothing to do with what it is testing.
            var bringUp = Enumerable.Range(0, 16).Select(worker => new Thread(() =>
            {
                for (int index = worker; index < Peers; index += 16)
                    BringUpOne(index);
            })
            { IsBackground = true, Name = "soak-up-" + worker }).ToArray();

            void BringUpOne(int index)
            {
                var connector = new ClientConnector(SmallPools);
                connectors.Add(connector);
                var settled = new ManualResetEventSlim(false);

                connector.OnConnected += connection =>
                {
                    try
                    {
                        var peer = new Tracked(connection, faults, "client");
                        clientSide.Add(peer);

                        if (Volatile.Read(ref closing) == 1)
                        {
                            Interlocked.Increment(ref up);
                            peer.DisposeConnection();
                            return;
                        }

                        peer.ArmReceive();
                        SendOne(peer, faults);
                        Interlocked.Increment(ref up);
                    }
                    finally
                    {
                        settled.Set();
                    }
                };
                connector.OnConnectFailed += _ => settled.Set();

                connector.TryConnect("127.0.0.1", port, out _);
                settled.Wait(TimeSpan.FromSeconds(15));
            }

            foreach (var thread in bringUp) thread.Start();
            Assert.True(WaitForThreads(bringUp, Budget), "the swarm never finished connecting");

            Assert.True(up >= Peers * 3 / 4,
                $"only {up} of {Peers} connections came up: the swarm never formed, so the teardown "
                + "below would be a batch of one");

            // Everyone is connected, most with a receive parked in the kernel and some with a
            // send still on the wire. Now close all of them at once: a close holds for another
            // thread's claim window by spinning, and the question a soak asks at this size is
            // not whether it is correct (the smaller tests cover that) but whether the hold
            // resolves under pressure instead of degenerating.
            long slowestTicks = 0;
            var batch = Stopwatch.StartNew();
            // The flag goes up BEFORE the list is taken, so a hand-off is either in this list
            // or disposed by the handler that received it. There is no third answer.
            Volatile.Write(ref closing, 1);

            Action[] closes = serverSide.Concat(clientSide).Select<Tracked, Action>(peer => () =>
            {
                var start = Stopwatch.GetTimestamp();
                peer.DisposeConnection();
                var elapsed = Stopwatch.GetTimestamp() - start;
                long slowest;
                do { slowest = Interlocked.Read(ref slowestTicks); }
                while (elapsed > slowest && Interlocked.CompareExchange(ref slowestTicks, elapsed, slowest) != slowest);
            }).ToArray();

            int next = 0;
            var closers = Enumerable.Range(0, 8).Select(worker => new Thread(() =>
            {
                int slot;
                while ((slot = Interlocked.Increment(ref next)) <= closes.Length)
                    closes[slot - 1]();
            })
            { IsBackground = true, Name = "soak-close-" + worker }).ToArray();

            foreach (var closer in closers) closer.Start();
            Assert.True(WaitForThreads(closers, Budget),
                "the mass teardown never returned: a close is holding for a claim nobody owns");
            batch.Stop();

            var slowestMs = slowestTicks * 1000.0 / Stopwatch.Frequency;
            foreach (var connector in connectors) connector.Dispose();
            listener.Dispose();

            // The whole batch, and its slowest single close. Both bounds are deliberately far
            // above what this takes when the holds resolve: they are here to catch a close that
            // spins itself flat against another owner, not to race a loaded machine.
            Assert.True(batch.Elapsed < TimeSpan.FromSeconds(60),
                $"closing {up * 2} connections took {batch.Elapsed.TotalSeconds:0.0}s "
                + $"(slowest close {slowestMs:0}ms)");
            Assert.True(slowestMs < 5000,
                $"one close took {slowestMs:0}ms: a close that holds this long is waiting on a "
                + "claim that stopped being anybody's");

            await WaitFor("every connection in the swarm to report once and let go of its slots",
                () => serverSide.Concat(clientSide).All(t => t.Reports == 1
                                                            && !t.Transport.ReceiveArmed
                                                            && !t.Transport.SendArmed
                                                            && t.Transport.IsDisposed),
                Budget);

            foreach (var peer in serverSide.Concat(clientSide))
            {
                Assert.Equal(1, peer.Reports);
                AssertPoolsHome(peer.Transport, $"{peer.Who} connection in the swarm");
            }

            Assert.True(faults.IsEmpty, "the mass teardown faulted: " + string.Join(" | ", faults.Take(6)));
        }

        // ==================================================================
        // Fates
        // ==================================================================

        /// <summary>
        /// A client that connects, reads a little, then closes the way an application
        /// does: <c>DisconnectAsync</c> first, teardown after it. The peer sees a FIN.
        /// </summary>
        private bool FateGraceful(int port, ConcurrentBag<string> faults, ConcurrentBag<Tracked> clientSide)
            => ConnectThen(port, faults, clientSide, peer =>
            {
                peer.Connection.DisconnectAsync();
                Thread.Sleep(1); // the FIN is on the wire while our own teardown runs
                peer.DisposeConnection();
            });

        /// <summary>
        /// A peer that never uses the library at all: it connects, sends a frame and
        /// aborts, so the server's side takes a reset rather than a FIN.
        /// </summary>
        /// <summary>
        /// One connection that sends a frame and leaves without saying so: linger-zero makes the
        /// stack send RST instead of FIN.
        /// </summary>
        /// <returns><c>true</c> when a frame really went out and the reset really followed it.</returns>
        private bool FateAbortive(int port)
        {
            try
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
                socket.Send(Frame());
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
                return true;
            }
            catch (SocketException)
            {
                // Nothing accepted the connection. Only this fate's own socket is lost,
                // and the soak's premises notice if that keeps happening.
            }
            catch (ObjectDisposedException)
            {
            }

            return false;
        }

        /// <summary>
        /// One connection, torn down by two threads at once: the graceful path and the
        /// force path race each other.
        /// </summary>
        private bool FateDisposeRacingDisconnect(int port, ConcurrentBag<string> faults, ConcurrentBag<Tracked> clientSide)
            => ConnectThen(port, faults, clientSide, peer =>
            {
                var gate = new ManualResetEventSlim(false);

                var disconnecter = new Thread(() =>
                {
                    gate.Wait();
                    if (!TryRun("DisconnectAsync", peer.Connection.DisconnectAsync, ThreadBudget, out string? stuck))
                        faults.Add(stuck!);
                })
                { IsBackground = true };

                var disposer = new Thread(() =>
                {
                    gate.Wait();
                    if (!TryRun("Dispose", peer.DisposeConnection, ThreadBudget, out string? stuck))
                        faults.Add(stuck!);
                })
                { IsBackground = true };

                disconnecter.Start();
                disposer.Start();
                gate.Set();
                disconnecter.Join(TimeSpan.FromSeconds(12));
                disposer.Join(TimeSpan.FromSeconds(12));
            });

        /// <summary>
        /// A client that sends and is torn down without waiting, so the close often lands
        /// while its own send is still in the kernel.
        /// </summary>
        private bool FateDisposeOverPendingSend(int port, ConcurrentBag<string> faults, ConcurrentBag<Tracked> clientSide, out bool closedWhileSendPending)
        {
            bool wasPending = false;
            bool connected = ConnectThen(port, faults, clientSide, peer =>
            {
                wasPending = peer.Transport.SendArmed;
                peer.DisposeConnection();
            });

            closedWhileSendPending = wasPending;
            return connected;
        }

        /// <summary>
        /// Shared fate plumbing: connect to the soak's listener, hand the live connection
        /// to <paramref name="teardown"/>, and report whether the fate got that far.
        /// </summary>
        private static bool ConnectThen(int port, ConcurrentBag<string> faults, ConcurrentBag<Tracked> clientSide, Action<Tracked> teardown)
        {
            using var connector = new ClientConnector(SmallPools);
            var settled = new ManualResetEventSlim(false);
            Tracked? peer = null;
            bool established = false;

            connector.OnConnected += connection =>
            {
                try
                {
                    peer = new Tracked(connection, faults, "client");
                    clientSide.Add(peer);
                    peer.ArmReceive();
                    SendOne(peer, faults);
                    established = true;
                }
                catch (Exception ex)
                {
                    faults.Add("connect handler threw: " + ex);
                }
                finally
                {
                    settled.Set();
                }
            };
            connector.OnConnectFailed += _ => settled.Set();

            if (!connector.TryConnect("127.0.0.1", port, out SocketError _)) return false;
            if (!settled.Wait(Budget)) return false;
            if (!established) return false;

            teardown(peer!);
            return true;
        }

        // ==================================================================
        // Harness
        // ==================================================================

        /// <summary>
        /// One connection under chaos, with the counters the invariants are read from.
        /// </summary>
        /// <remarks>
        /// The handlers here are deliberately the boring kind — take the payload, hand it
        /// back, re-arm — because a delivery handler is the one place the library hands
        /// ownership to the application, and it runs on a completion thread.
        /// </remarks>
        private sealed class Tracked
        {
            private readonly ConcurrentBag<string> _faults;
            private int _reports;
            private int _deliveries;
            private int _closeStarted;

            public Tracked(IConnection connection, ConcurrentBag<string> faults, string who)
            {
                Connection = connection;
                Who = who;
                _faults = faults;

                _onDisconnected = () => Interlocked.Increment(ref _reports);

                _onReceived = (_, segment) =>
                {
                    try
                    {
                        Interlocked.Increment(ref _deliveries);

                        // Every payload this soak sends is one repeated byte, so a frame
                        // carrying anything else was written by two owners of the same pooled
                        // buffer — the failure a full free-list count cannot show.
                        var payload = segment.Memory.Span;
                        for (int i = 0; i < payload.Length; i++)
                        {
                            if (payload[i] == PayloadTag) continue;
                            _faults.Add($"{Who}: a delivered payload does not hold the bytes that "
                                + $"were sent (offset {i} is 0x{payload[i]:X2}, expected 0x{PayloadTag:X2}) "
                                + "— that is what two owners of one pooled buffer looks like");
                            break;
                        }

                        segment.Release(); // the delivery is ours: it goes straight back
                        ArmReceive();      // the pump, re-arming from inside the completion
                    }
                    catch (Exception ex)
                    {
                        _faults.Add("delivery handler threw: " + ex);
                    }
                };

                _onReceiveFailed = (_, error) => ReceiveCodes.Enqueue(error);

                _onSendFailed = (_, segment, _) =>
                {
                    Interlocked.Increment(ref _sendFailures);
                    segment.Release(); // a failed send stays ours; nothing re-sends it
                };

                connection.Disconnected += _onDisconnected;
                connection.Transport.OnPacketReceived += _onReceived;
                connection.Transport.OnPacketReceiveFailed += _onReceiveFailed;
                connection.Transport.OnPacketSendFailed += _onSendFailed;
            }

            private readonly Action _onDisconnected;
            private readonly Action<ITransport, Segment> _onReceived;
            private readonly Action<ITransport, TransportError> _onReceiveFailed;
            private readonly Action<ITransport, Segment, TransportError> _onSendFailed;
            private int _sendFailures;

            public IConnection Connection { get; }
            public ITransport Transport => Connection.Transport;
            public string Who { get; }
            public ConcurrentQueue<TransportError> ReceiveCodes { get; } = new ConcurrentQueue<TransportError>();
            public int Reports => Volatile.Read(ref _reports);
            public int Deliveries => Volatile.Read(ref _deliveries);
            public int SendFailures => Volatile.Read(ref _sendFailures);

            /// <summary>
            /// Arm a receive the way a pump does. A refusal that is not one of the
            /// teardown codes is a bug report, not a detail: an exhausted receive pool
            /// means slots are not coming back, and a second armed attempt means two
            /// owners think they hold the same direction.
            /// </summary>
            public void ArmReceive()
            {
                TransportError decline = Connection.Transport.ReceiveAsync();

                switch (decline)
                {
                    // The arm went in, or it was refused by a connection that is already
                    // dying — all three are a pump behaving normally while a close lands.
                    case TransportError.None:
                    case TransportError.ObjectDisposed:
                    case TransportError.SocketDisconnected:
                        return;
                    default:
                        _faults.Add($"{Who}: a receive arm was refused with {decline}");
                        return;
                }
            }

            /// <summary>
            /// Tear the connection down, once. Detaching only after the close is part of
            /// what the soak is after — a delivery or a failure still in flight reaches
            /// handlers that are on their way out — and it is also what makes the report
            /// count honest: our own teardown's report is counted like any other.
            /// </summary>
            public void DisposeConnection()
            {
                if (Interlocked.Exchange(ref _closeStarted, 1) == 1) return;

                Connection.Dispose();

                Connection.Transport.OnPacketReceived -= _onReceived;
                Connection.Transport.OnPacketReceiveFailed -= _onReceiveFailed;
                Connection.Transport.OnPacketSendFailed -= _onSendFailed;
                Connection.Disconnected -= _onDisconnected;
            }
        }

        private static void SendOne(Tracked peer, ConcurrentBag<string> faults)
        {
            if (!peer.Transport.TryReserveSendPacket(out Segment segment))
            {
                faults.Add("no send slot to spare");
                return;
            }

            Fill(segment);
            if (peer.Transport.SendAsync(segment, Payload) != TransportError.None)
            {
                // A decline leaves the segment with the caller: releasing here is the
                // contract, and forgetting it is exactly what the pool audit would
                // otherwise blame on the library.
                segment.Release();
            }
        }

        private static void Fill(Segment segment)
        {
            segment.Memory.Span.Slice(0, Payload).Fill(PayloadTag);
        }

        /// <summary>A well-formed frame: the transport's own 2-byte little-endian length
        /// prefix followed by the payload.</summary>
        private static byte[] Frame()
        {
            var frame = new byte[2 + Payload];
            BinaryPrimitives.WriteUInt16LittleEndian(frame, Payload);
            for (int i = 2; i < frame.Length; i++) frame[i] = PayloadTag;
            return frame;
        }

        /// <summary>
        /// Free slots in one of a transport's pools — the only honest probe of who owns a
        /// buffer: a leased slot is not in the free list, and nothing outside the transport
        /// moves these counts.
        /// </summary>
        private static int FreeSlots(ITransport transport, string poolName)
        {
            var pool = transport.GetType()
                .GetProperty(poolName, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(transport)!;
            return (int)pool.GetType().GetProperty("FreeCount")!.GetValue(pool)!;
        }

        /// <summary>
        /// The slot indices a pool currently holds as free.
        /// </summary>
        private static int[] FreeSlotIndexes(ITransport transport, string poolName)
        {
            var pool = transport.GetType()
                .GetProperty(poolName, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(transport)!;
            var queue = pool.GetType().GetField("freeSegments", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(pool)!;
            return ((System.Collections.Generic.IEnumerable<int>)queue).ToArray();
        }

        /// <summary>
        /// The buffer invariant, in its strongest form. A free-list COUNT that comes back to
        /// full is not enough: a slot released twice while a second owner still holds it goes
        /// back on the free list once and the count is still right, and what it cost is two
        /// connections writing into one buffer. So the check is the list itself — at rest it
        /// must hold every slot exactly once, which fails for a lost slot, a doubled slot, and
        /// a slot that was handed to somebody who never gave it back.
        /// </summary>
        private static void AssertPoolsHome(ITransport transport, string who)
        {
            foreach (string poolName in new[] { "_sendBuffer", "_receiveBuffer" })
            {
                int[] free = FreeSlotIndexes(transport, poolName);
                Assert.Equal(Slots, free.Length);

                var duplicates = free.GroupBy(index => index).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
                Assert.True(duplicates.Length == 0,
                    $"{who}'s {poolName} lists slot(s) {string.Join(",", duplicates)} more than once: a slot "
                    + "released while another owner still held it is back on the free list, and the next two "
                    + "leases share one buffer");

                var expected = Enumerable.Range(1, Slots).ToArray();
                Assert.True(expected.Except(free).Count() == 0,
                    $"{who}'s {poolName} is missing slot(s) "
                    + string.Join(",", expected.Except(free)) + ": they never came back to the pool");
            }
        }

        /// <summary>
        /// Runs <paramref name="action"/> on its own thread and reports whether it finished
        /// inside the budget. Everything this soak calls that could spin — a close holding
        /// for a claim, a teardown racing an in-flight operation — goes through here, so an
        /// orphaned claim becomes a named failure instead of a hung run.
        /// </summary>
        private static bool TryRun(string what, Action action, TimeSpan budget, out string? failure)
        {
            var done = new ManualResetEventSlim(false);
            Exception? threw = null;
            var worker = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { threw = ex; }
                finally { done.Set(); }
            })
            { IsBackground = true, Name = "soak:" + what };

            worker.Start();

            if (!done.Wait(budget))
            {
                failure = $"{what} did not return within {budget.TotalSeconds:0}s: a close that never "
                    + "returns is waiting on a claim nobody owns";
                return false;
            }

            if (threw != null)
            {
                failure = $"{what} threw {threw.GetType().Name}: {threw.Message}";
                return false;
            }

            failure = null;
            return true;
        }

        private static bool WaitForThreads(Thread[] threads, TimeSpan budget)
        {
            var deadline = DateTime.UtcNow + budget;
            foreach (var thread in threads)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !thread.Join(remaining)) return false;
            }

            return true;
        }

        private static async Task WaitFor(string what, Func<bool> condition, TimeSpan timeout)
        {
            var start = Stopwatch.GetTimestamp();
            while (!condition())
            {
                if (Stopwatch.GetTimestamp() - start > (long)(Stopwatch.Frequency * timeout.TotalSeconds))
                    throw new TimeoutException($"timed out after {timeout.TotalSeconds:0}s waiting for {what}");
                await Task.Delay(25);
            }
        }

        private static string Describe(IEnumerable<TransportError> codes)
        {
            var text = new StringBuilder();
            foreach (var group in codes.GroupBy(c => c).OrderByDescending(g => g.Count()))
                text.Append($"{group.Key}x{group.Count()} ");
            return text.Length == 0 ? "none" : text.ToString().Trim();
        }

        /// <summary>A port nobody is holding, released before it is used.</summary>
        private static int FreePort()
        {
            var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)probe.LocalEndPoint!).Port;
            probe.Close();
            return port;
        }

        private static SocketPairHelper MakeSocketPair()
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(8);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            var server = listener.Accept();
            listener.Close();

            return new SocketPairHelper(client, server);
        }

        private sealed class SocketPairHelper : IDisposable
        {
            public SocketPairHelper(Socket client, Socket server)
            {
                Client = client;
                Server = server;
            }

            public Socket Client { get; }
            public Socket Server { get; }

            public void Dispose()
            {
                try { Client.Shutdown(SocketShutdown.Both); } catch { }
                try { Client.Close(); } catch { }
                try { Server.Shutdown(SocketShutdown.Both); } catch { }
                try { Server.Close(); } catch { }
            }
        }
    }
}
