using System;
using System.Net;
using System.Net.Sockets;
using DuneSession.SocketConnectors;
using DuneTransport.Transport;
using Xunit;

namespace DuneSession.Tests
{
    /// <summary>
    /// The latency option reaches the sockets this layer actually creates.
    /// </summary>
    /// <remarks>
    /// Nagle's algorithm holds a small write until the previous one has been acknowledged, and
    /// nothing in the transport's own tests can show whether the connections the connectors produce
    /// get it switched off: they build their sockets internally and hand out a connection, not a
    /// socket. This file closes that gap from the outside — a socket built here, wrapped by the
    /// layer under test, and read back.
    /// </remarks>
    public class SocketLatencyOptionTests
    {
        [Fact]
        public void AConnectionCarriesTheLatencyOption_WhetherTheSocketWasAcceptedOrConnected()
        {
            // An accepted socket is what a listener hands out; both halves of the pair are checked
            // because the same constructor serves both and a difference between them would be a
            // connection whose latency depends on which end dialled.
            var (client, accepted) = SocketPair();
            try
            {
                using var asServerSide = new Connection(accepted);
                Assert.Equal(1, NagleState(accepted));

                using var asClientSide = new Connection(client);
                Assert.Equal(1, NagleState(client));
            }
            finally
            {
                try { client.Close(); } catch { }
                try { accepted.Close(); } catch { }
            }
        }

        [Fact]
        public void AConnectionBuiltFromOptionsThatAskForNagle_KeepsIt()
        {
            var (client, accepted) = SocketPair();
            try
            {
                using var connection = new Connection(accepted,
                    new TransportOptions { NoDelay = false });
                Assert.Equal(0, NagleState(accepted));
            }
            finally
            {
                try { client.Close(); } catch { }
                try { accepted.Close(); } catch { }
            }
        }

        [Fact]
        public void ASocketThatRefusesTheOption_StillBuildsAConnection()
        {
            // The option is set inside the accept path, on a socket-completion thread, where a throw
            // from a per-connection object has nothing above it that can catch. A socket too far gone
            // to accept a tuning knob must not take the process down with it — and it is not a
            // construction failure either, because that socket will report its real trouble on its
            // first operation.
            var (client, accepted) = SocketPair();
            try
            {
                accepted.Close();
                using var connection = new Connection(accepted);
                Assert.NotNull(connection.Transport);
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static int NagleState(Socket socket)
            => (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.NoDelay)!;

        private static (Socket Client, Socket Accepted) SocketPair()
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect((IPEndPoint)listener.LocalEndPoint!);
            var accepted = listener.Accept();
            listener.Close();
            return (client, accepted);
        }
    }
}
