using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DunePresentation.Packet;
using DunePresentation.Peer;
using DuneSession.SocketConnectors;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DunePresentation.Tests
{
    /// <summary>
    /// Pin test for the malformed-frame contract: a remote peer sending a frame
    /// shorter than the 2-byte presentation header must produce
    /// PacketError.ProtocolViolation with the segment released — never an
    /// exception escaping the receive handler, which would crash the host from
    /// the socket-completion callback (remote denial of service).
    /// </summary>
    public class MalformedFrameValidationTests
    {
        [Fact]
        public void ShortRemoteFrame_ReturnsProtocolViolation_AndPipelineSurvives()
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint!);
            var serverSocket = listener.Accept();
            listener.Dispose();

            var outcomes = new ConcurrentQueue<(PacketError Error, Exception? Threw)>();
            var firstArrived = new ManualResetEventSlim(false);
            var secondArrived = new ManualResetEventSlim(false);

            using var connection = new Connection(serverSocket);
            using var peer = new global::DunePresentation.Peer.Peer(connection, new PacketRegistry(), null);
            var transport = connection.Transport;

            transport.OnPacketReceived += (ITransport t, Segment segment) =>
            {
                PacketError error = default;
                Exception? threw = null;
                try
                {
                    var result = peer.DecryptAndDeserialize(segment);
                    error = result.Error;
                }
                catch (Exception ex)
                {
                    threw = ex;
                }

                outcomes.Enqueue((error, threw));
                if (!firstArrived.IsSet) firstArrived.Set();
                else secondArrived.Set();

                // Keep the receive pipeline running after each frame.
                t.ReceiveAsync();
            };

            transport.ReceiveAsync();

            // Malformed: length header declares 1 — shorter than the header.
            client.Send(new byte[] { 0x01, 0x00, 0xFF });
            Assert.True(firstArrived.Wait(2000), "1-byte frame was not delivered");
            var (firstError, firstThrow) = Dequeue(outcomes);
            Assert.Null(firstThrow);
            Assert.Equal(PacketError.ProtocolViolation, firstError);

            // Well-formed frame with an unknown packet ID: proves the pipeline
            // survived the malformed frame. A leaked segment would surface here
            // as PoolExhausted-style failure or a hang.
            client.Send(new byte[] { 0x02, 0x00, 0x3F, 0x3F });
            Assert.True(secondArrived.Wait(2000), "second frame was not delivered");
            var (secondError, secondThrow) = Dequeue(outcomes);
            Assert.Null(secondThrow);
            Assert.Equal(PacketError.RegistryError, secondError);

            client.Dispose();
        }

        private static (PacketError, Exception?) Dequeue(ConcurrentQueue<(PacketError, Exception?)> queue)
        {
            Assert.True(queue.TryDequeue(out var item));
            return item;
        }
    }
}
