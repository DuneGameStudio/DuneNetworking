using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DuneTransport.Tests
{
    /// <summary>
    /// What a socket-level failure is reported AS, not merely that one was reported.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transport's error list offers the application a choice — a connection that died is a
    /// reconnect decision, a socket that misbehaved locally is not — and the choice only exists
    /// if the code the transport hands back keeps the distinction. Everything used to come back
    /// as <see cref="TransportError.SocketError"/>, the peer's reset included: the ordinary death
    /// of a connection arrived wearing the one code whose definition does not mention the
    /// connection dying.
    /// </para>
    /// <para>
    /// The interesting hazard in this file is not the assertion but the mapping table's raw
    /// material. <see cref="SocketException.SocketErrorCode"/> is a .NET error number, not the
    /// platform's: on Linux a reset is 10054 through that property and 104 through
    /// <c>SocketException.NativeErrorCode</c>. Matching on the wrong one would leave every
    /// code unclassified and every test here still green, because the unclassified answer is the
    /// answer this transport used to give for everything. The end-to-end test is what closes that
    /// hole: it drives a real reset through a real socket and demands the disconnect answer, so a
    /// mapping that never matches anything fails here rather than quietly in production.
    /// </para>
    /// </remarks>
    public class SocketFailureClassificationTests
    {
        private static TransportError Classify(SocketError code)
        {
            var method = typeof(global::DuneTransport.Transport.Transport)
                .GetMethod("ClassifySocketFailure", BindingFlags.NonPublic | BindingFlags.Static)!;
            return (TransportError)method.Invoke(null, new object[] { code })!;
        }

        [Theory]
        // The codes that say the stream is over.
        [InlineData(SocketError.ConnectionReset, TransportError.SocketDisconnected)]
        [InlineData(SocketError.ConnectionAborted, TransportError.SocketDisconnected)]
        [InlineData(SocketError.ConnectionRefused, TransportError.SocketDisconnected)]
        [InlineData(SocketError.NotConnected, TransportError.SocketDisconnected)]
        [InlineData(SocketError.Shutdown, TransportError.SocketDisconnected)]
        [InlineData(SocketError.HostDown, TransportError.SocketDisconnected)]
        [InlineData(SocketError.HostUnreachable, TransportError.SocketDisconnected)]
        [InlineData(SocketError.NetworkDown, TransportError.SocketDisconnected)]
        [InlineData(SocketError.NetworkReset, TransportError.SocketDisconnected)]
        [InlineData(SocketError.NetworkUnreachable, TransportError.SocketDisconnected)]
        [InlineData(SocketError.TimedOut, TransportError.SocketDisconnected)]
        // The codes that describe a local problem, where "disconnected" would be a claim the
        // operating system never made.
        [InlineData(SocketError.NoBufferSpaceAvailable, TransportError.SocketError)]
        [InlineData(SocketError.TooManyOpenSockets, TransportError.SocketError)]
        [InlineData(SocketError.InvalidArgument, TransportError.SocketError)]
        [InlineData(SocketError.AccessDenied, TransportError.SocketError)]
        [InlineData(SocketError.Fault, TransportError.SocketError)]
        [InlineData(SocketError.Interrupted, TransportError.SocketError)]
        [InlineData(SocketError.OperationAborted, TransportError.SocketError)]
        [InlineData(SocketError.AlreadyInProgress, TransportError.SocketError)]
        [InlineData((SocketError)4242, TransportError.SocketError)]
        public void Classifies(SocketError code, TransportError expected) => Assert.Equal(expected, Classify(code));

        [Fact]
        public void PeerReset_IsReportedAsTheConnectionDying_NotAsAnUnknownSocketError()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.ServerConn);

            var reports = new List<TransportError>();
            var gate = new object();
            var arrived = new ManualResetEventSlim(false);
            transport.OnPacketReceiveFailed += (_, error) =>
            {
                lock (gate) reports.Add(error);
                arrived.Set();
            };

            Assert.Equal(TransportError.None, transport.ReceiveAsync());

            // A graceful close would report a 0-byte read; a reset is the other way a peer can
            // leave, and it is the one that used to arrive unclassified. Linger-zero makes the
            // stack send RST instead of FIN.
            pair.Client.LingerState = new LingerOption(true, 0);
            pair.Client.Close();

            Assert.True(arrived.Wait(TimeSpan.FromSeconds(5)),
                "a reset peer did not settle the armed receive: nothing was reported, so this proves nothing");

            // The answer is allowed to be the FIN path's disconnect or the reset path's
            // disconnect — both say the connection is gone, and which one Linux delivers for a
            // reset is the kernel's business. What is not allowed is the catch-all, because the
            // catch-all is the code that does not say the connection died.
            Assert.All(reports, error =>
                Assert.True(error == TransportError.SocketDisconnected,
                    $"a peer's reset was reported as {error}: an application reading that code "
                    + "cannot tell the normal death of a connection from a local socket problem"));

            // And a send into the same dead connection: on this platform the stack answers
            // "socket was shut down", which is a way of saying the connection is gone.
            Assert.True(transport.TryReserveSendPacket(out var segment), "no send slot to send with");
            var decline = transport.SendAsync(segment, 8);
            if (decline == TransportError.None)
            {
                var sendReport = new ManualResetEventSlim(false);
                transport.OnPacketSendFailed += (_, failed, sendError) =>
                {
                    lock (gate) reports.Add(sendError);
                    failed.Release();
                    sendReport.Set();
                };
                transport.OnPacketSent += _ => sendReport.Set();
                sendReport.Wait(TimeSpan.FromSeconds(5));
            }
            else
            {
                segment.Release();
            }

            lock (gate)
            {
                Assert.DoesNotContain(TransportError.SocketError, reports);
            }
        }

    }
}
