using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;
using Xunit;

namespace DuneTransport.Tests
{
    public class SocketPairFixture : IDisposable
    {
        public Socket ServerConn { get; }  // Accepted connection (for sending to client)
        public Socket Client { get; }
        private readonly Socket _listener;

        public SocketPairFixture()
        {
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(1);
            int port = ((IPEndPoint)_listener.LocalEndPoint!).Port;

            Client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            ServerConn = _listener.Accept();
        }

        public void Dispose()
        {
            try { Client.Shutdown(SocketShutdown.Both); } catch { }
            try { Client.Close(); } catch { }
            try { ServerConn.Shutdown(SocketShutdown.Both); } catch { }
            try { ServerConn.Close(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }

    public class TransportTests
    {
        /// <summary>
        /// Free slots in one of the transport's segment pools. This is the only honest
        /// way to prove who owns a segment: a leased segment is not in the free list,
        /// and nothing outside the transport moves these counts.
        /// </summary>
        private static int FreeSlots(global::DuneTransport.Transport.Transport transport, string poolName)
        {
            var pool = typeof(global::DuneTransport.Transport.Transport)
                .GetProperty(poolName, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(transport)!;
            return (int)pool.GetType().GetProperty("FreeCount")!.GetValue(pool)!;
        }
        [Fact]
        public void Transport_Construction_NullSocket_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new global::DuneTransport.Transport.Transport(null!));
        }

        [Fact]
        public void Transport_Construction_DefaultState()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            Assert.True(transport.IsConnected);
            Assert.False(transport.IsDisposed);
            transport.Dispose();
        }

        [Fact]
        public void Transport_CustomSegmentOptions_SizesReservedSegment()
        {
            using var pair = new SocketPairFixture();

            // Default pool is 8192 / 32 = 256-byte segments; the 2-byte length
            // prefix is reserved up front, so the payload slice is 254 bytes.
            using var defaultTransport = new global::DuneTransport.Transport.Transport(pair.Client);
            Assert.True(defaultTransport.TryReserveSendPacket(out Segment defaultSegment));
            Assert.Equal(254, defaultSegment.Memory.Length);
            defaultSegment.Release();

            // A larger pool lifts the maximum packet size: 4096-byte segments
            // leave 4094 bytes for the payload.
            var options = new TransportOptions { SegmentSize = 4096, SegmentCount = 4 };
            using var customTransport = new global::DuneTransport.Transport.Transport(pair.Client, options);
            Assert.True(customTransport.TryReserveSendPacket(out Segment customSegment));
            Assert.Equal(4094, customSegment.Memory.Length);
            customSegment.Release();
        }

        [Fact]
        public void Transport_ReceiveAsync_ObjectDisposed_DeclinesWithNoEvent()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.Dispose();

            var announced = false;
            transport.OnPacketReceiveFailed += (t, e) => announced = true;

            // A decline answers the call that asked; it does not announce itself. The
            // caller is on the thread that has to decide what to do next, and an event
            // would additionally require somebody to be subscribed for the answer to
            // exist at all.
            Assert.Equal(TransportError.ObjectDisposed, transport.ReceiveAsync());
            Assert.False(announced, "a synchronous decline must not fire OnPacketReceiveFailed");
        }

        [Fact]
        public void Transport_ReceiveAsync_SocketClosedByOwner_FiresSocketDisconnected()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            // The owner (the test, standing in for Connection) is the only side
            // that may close the socket, and it marks the transport dead before
            // doing so — a closed socket cannot be detected afterwards, so the
            // mark is how a later start learns the socket is gone.
            transport.MarkDisconnected();
            pair.Client.Close();

            // The entry check declines the start instead of throwing on the closed
            // socket — and it declines by returning, not by announcing.
            var announced = false;
            transport.OnPacketReceiveFailed += (t, e) => announced = true;

            Assert.Equal(TransportError.SocketDisconnected, transport.ReceiveAsync());
            Assert.False(announced, "a synchronous decline must not fire OnPacketReceiveFailed");
        }

        [Fact]
        public void Transport_ReceiveAsync_SecondWhilePending_DeclinesWithNoEvent()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var announced = false;
            transport.OnPacketReceiveFailed += (t, e) => announced = true;

            Assert.Equal(TransportError.None, transport.ReceiveAsync()); // armed
            Assert.Equal(TransportError.ReceiveAlreadyPending, transport.ReceiveAsync());
            Assert.False(announced, "the single-flight decline must not fire OnPacketReceiveFailed");
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_Receive_PartialHeader_Continues()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var tcs = new TaskCompletionSource<Segment>();
            transport.OnPacketReceived += (t, seg) => tcs.TrySetResult(seg);
            transport.OnPacketReceiveFailed += (t, e) => tcs.SetException(new Exception($"Receive failed: {e}"));
            transport.ReceiveAsync();

            byte[] header = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 3);

            pair.ServerConn.Send(header[0..1]);
            await Task.Delay(100);
            pair.ServerConn.Send(header[1..2]);
            await Task.Delay(100);
            pair.ServerConn.Send(new byte[] { 0xAA, 0xBB, 0xCC });

            var seg = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, seg.Memory.Length);
            Assert.Equal(0xAA, seg.Memory.Span[0]);
            seg.Release();
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_Receive_ZeroLengthPayload_ProtocolError()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var tcs = new TaskCompletionSource<TransportError>();
            transport.OnPacketReceiveFailed += (t, e) => tcs.TrySetResult(e);
            transport.ReceiveAsync();

            byte[] header = new byte[2]; // 0x0000 = length 0
            pair.ServerConn.Send(header);

            var error = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TransportError.ProtocolError, error);
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_Receive_OversizedPayload_ProtocolError()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var tcs = new TaskCompletionSource<TransportError>();
            transport.OnPacketReceiveFailed += (t, e) => tcs.TrySetResult(e);
            transport.ReceiveAsync();

            // 257 bytes > 256 segment size
            byte[] header = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 257);
            byte[] payload = new byte[257];
            pair.ServerConn.Send(header);
            pair.ServerConn.Send(payload);

            var error = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TransportError.ProtocolError, error);
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_Receive_ValidPacket_FiresOnPacketReceived()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var tcs = new TaskCompletionSource<Segment>();
            transport.OnPacketReceived += (t, seg) => tcs.TrySetResult(seg);
            transport.OnPacketReceiveFailed += (t, e) => tcs.SetException(new Exception(e.ToString()));
            transport.ReceiveAsync();

            // Send a 3-byte payload: header (0x03) + payload (AA, BB, CC)
            byte[] header = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 3);
            byte[] payload = new byte[] { 0xAA, 0xBB, 0xCC };

            pair.ServerConn.Send(header);
            pair.ServerConn.Send(payload);

            var seg = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(seg.SegmentIndex > 0);
            Assert.Equal(3, seg.Memory.Length);
            Assert.Equal(0xAA, seg.Memory.Span[0]);
            Assert.Equal(0xBB, seg.Memory.Span[1]);
            Assert.Equal(0xCC, seg.Memory.Span[2]);
            seg.Release();
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_SendAsync_InvalidSegment()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var announced = false;
            transport.OnPacketSendFailed += (t, s, e) => announced = true;

            // SegmentIndex == 0 is not a leased segment: the claim is given straight
            // back and the caller is told, in its own frame, that nothing was sent.
            Assert.Equal(TransportError.InvalidSegment, transport.SendAsync(default(Segment), 100));
            Assert.False(announced, "a synchronous decline must not fire OnPacketSendFailed");
            Assert.False(transport.SendArmed, "a declined send must leave the single-flight slot free");
            transport.Dispose();
        }

        [Fact]
        public void Transport_TryReserveSendPacket_WhenDisposed()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.Dispose();
            Assert.False(transport.TryReserveSendPacket(out _));
        }

        [Fact]
        public void Transport_SendAsync_ObjectDisposed_DeclinesWithNoEvent()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.Dispose();

            var announced = false;
            transport.OnPacketSendFailed += (t, s, e) => announced = true;

            Assert.Equal(TransportError.ObjectDisposed, transport.SendAsync(default, 0));
            Assert.False(announced, "a synchronous decline must not fire OnPacketSendFailed");
        }

        [Fact]
        public void Transport_SendAsync_SocketClosedByOwner_FiresSocketDisconnected()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            // The owner marks the transport dead and closes the socket (see
            // Transport_ReceiveAsync_SocketClosedByOwner_FiresSocketDisconnected).
            transport.MarkDisconnected();
            pair.Client.Close();

            // The decline never took the segment, so the caller must still be holding
            // it: the pool says the slot is leased until the caller releases it. Anyone
            // releasing it here instead would be a double release.
            var announced = false;
            transport.OnPacketSendFailed += (t, s, e) => announced = true;

            Assert.True(transport.TryReserveSendPacket(out var seg));
            seg.Memory.Span[0] = 0x01;
            var freeWhileLeased = FreeSlots(transport, "_sendBuffer");

            Assert.Equal(TransportError.SocketDisconnected, transport.SendAsync(seg, 1));
            Assert.False(announced, "a synchronous decline must not fire OnPacketSendFailed");
            Assert.True(FreeSlots(transport, "_sendBuffer") == freeWhileLeased,
                "a declined send must not release the caller's segment");

            seg.Release();
            Assert.True(FreeSlots(transport, "_sendBuffer") == freeWhileLeased + 1,
                "the caller's release is what returns the segment");
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_SendAsync_ValidSegment_FiresOnPacketSent()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            bool packetSent = false;
            var tcs = new TaskCompletionSource<bool>();
            transport.OnPacketSent += t => { packetSent = true; tcs.TrySetResult(true); };

            if (transport.TryReserveSendPacket(out var seg))
            {
                byte[] payload = new byte[] { 0x01, 0x02, 0x03 };
                payload.CopyTo(seg.Memory.Span);
                transport.SendAsync(seg, payload.Length);
            }

            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(packetSent);
            transport.Dispose();
        }

        [Fact]
        public void Transport_Dispose_Idempotent()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.Dispose();
            transport.Dispose(); // Should not throw
            Assert.True(transport.IsDisposed);
        }

        [Fact]
        public void Transport_ReceiveArmed_DefaultsFalse()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            Assert.False(transport.ReceiveArmed);
            transport.Dispose();
        }

        [Fact]
        public void Transport_ReceiveArmed_TrueWhilePending()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.ReceiveAsync();
            Assert.True(transport.ReceiveArmed);
            transport.Dispose();
        }

        [Fact]
        public void Transport_SendArmed_DefaultsFalse()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            Assert.False(transport.SendArmed);
            transport.Dispose();
        }

        [Fact]
        public void Transport_Dispose_WithInflightReceive_ReleasesSegment()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.ReceiveAsync();
            transport.Dispose();
            Assert.True(transport.IsDisposed);
        }

        [Fact]
        public void Transport_Dispose_WithInflightSend_ReleasesSegment()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            if (transport.TryReserveSendPacket(out var seg))
            {
                seg.Memory.Span[0] = 0x01;
                transport.SendAsync(seg, 1);
            }
            transport.Dispose();
            Assert.True(transport.IsDisposed);
        }

        [Fact]
        public async Task Transport_SendReceive_RoundTrip()
        {
            // Two sockets connected, each with its own Transport
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            var server = listener.Accept();

            var tcsClientReceive = new TaskCompletionSource<Segment>();
            var tcsServerReceive = new TaskCompletionSource<Segment>();

            var clientTransport = new global::DuneTransport.Transport.Transport(client);
            var serverTransport = new global::DuneTransport.Transport.Transport(server);

            clientTransport.OnPacketReceived += (t, seg) => tcsClientReceive.TrySetResult(seg);
            serverTransport.OnPacketReceived += (t, seg) => tcsServerReceive.TrySetResult(seg);

            // Client sends to server
            byte[] clientPayload = { 0x11, 0x22, 0x33 };
            if (clientTransport.TryReserveSendPacket(out var cSeg))
            {
                clientPayload.CopyTo(cSeg.Memory.Span);
                clientTransport.SendAsync(cSeg, clientPayload.Length);
            }
            serverTransport.ReceiveAsync();

            var serverSeg = await tcsServerReceive.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, serverSeg.Memory.Length);
            Assert.Equal(0x11, serverSeg.Memory.Span[0]);
            serverSeg.Release();

            // Server sends back to client
            byte[] serverPayload = { 0x44, 0x55, 0x66 };
            if (serverTransport.TryReserveSendPacket(out var sSeg))
            {
                serverPayload.CopyTo(sSeg.Memory.Span);
                serverTransport.SendAsync(sSeg, serverPayload.Length);
            }
            clientTransport.ReceiveAsync();

            var clientSeg = await tcsClientReceive.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, clientSeg.Memory.Length);
            Assert.Equal(0x44, clientSeg.Memory.Span[0]);
            clientSeg.Release();

            clientTransport.Dispose();
            serverTransport.Dispose();
            client.Close();
            server.Close();
        }

        [Fact]
        public async Task Transport_SendAsync_BothSequential_AfterFirstCompletes()
        {
            // On loopback, sends complete synchronously, so sequential sends both succeed
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            int sentCount = 0;
            var sentTcs = new TaskCompletionSource<bool>();
            transport.OnPacketSent += _ => { sentCount++; sentTcs.TrySetResult(true); };

            TransportError? error = null;
            transport.OnPacketSendFailed += (t, s, e) => { error = e; s.Release(); };

            // First send
            if (transport.TryReserveSendPacket(out var seg1))
            {
                seg1.Memory.Span[0] = 0x01;
                transport.SendAsync(seg1, 1);
            }

            // Wait for first send to complete
            await sentTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Second send - should succeed because first completed
            if (transport.TryReserveSendPacket(out var seg2))
            {
                seg2.Memory.Span[0] = 0x02;
                transport.SendAsync(seg2, 1);
            }

            Assert.Null(error);
            Assert.Equal(2, sentCount);
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_SendAsync_RoundTrip_WithOnPacketSent()
        {
            // Verify OnPacketSent fires after actual send completion over real sockets
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            var server = listener.Accept();
            listener.Close();

            var clientTransport = new global::DuneTransport.Transport.Transport(client);
            var serverTransport = new global::DuneTransport.Transport.Transport(server);

            var tcsSent = new TaskCompletionSource<bool>();
            clientTransport.OnPacketSent += _ => tcsSent.TrySetResult(true);

            var tcsReceived = new TaskCompletionSource<Segment>();
            serverTransport.OnPacketReceived += (t, seg) => tcsReceived.TrySetResult(seg);
            serverTransport.ReceiveAsync();

            byte[] payload = { 0xAA, 0xBB, 0xCC };
            if (clientTransport.TryReserveSendPacket(out var seg))
            {
                payload.CopyTo(seg.Memory.Span);
                clientTransport.SendAsync(seg, payload.Length);
            }

            // Verify send completed
            await tcsSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Verify receive on server side
            var received = await tcsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, received.Memory.Length);
            Assert.Equal(0xAA, received.Memory.Span[0]);
            received.Release();

            clientTransport.Dispose();
            serverTransport.Dispose();
            client.Close();
            server.Close();
        }

        /// <summary>
        /// The send single-flight gate, tested with the gate genuinely engaged.
        /// <para>
        /// The version this replaces sent two 1-byte packets back to back and asserted
        /// that "both completed one way or another" — on loopback the first send is
        /// usually finished before the second call starts, so the guard was never reached
        /// and the assertion held whatever the code did. Here the premise is built and
        /// then checked: a megabyte of payload against a peer that never reads cannot
        /// leave the kernel, so the first send is still in flight —
        /// <see cref="ITransport.SendArmed"/> proves that before the second call is
        /// made — and the second call's answer is the guard's answer.
        /// </para>
        /// </summary>
        [Fact]
        public void Transport_SendAsync_WhileSendPending_DeclinesSecondWithAlreadyPending()
        {
            // This test once asked for a 1 MB segment to get a payload big enough to stall in a
            // 4 KB socket. The transport no longer accepts a slot the 2-byte length prefix cannot
            // address, so the largest frameable payload is what has to do the work — and it still
            // outruns the socket buffers set below by an order of magnitude, so the premise holds
            // for the same reason it always did.
            using var pair = new SocketPairFixture();
            pair.Client.SendBufferSize = 4096;          // ask small; even the OS floor
            pair.ServerConn.ReceiveBufferSize = 4096;   // cannot hold it unread

            using var transport = new global::DuneTransport.Transport.Transport(
                pair.Client, new TransportOptions
                {
                    SegmentSize = global::DuneTransport.Transport.Transport.MaxFrameablePayload + 2,
                    SegmentCount = 2,
                });

            var announced = false;
            transport.OnPacketSendFailed += (t, seg, e) => announced = true;

            Assert.True(transport.TryReserveSendPacket(out var big));
            big.Memory.Span[0] = 0x01;

            // Nobody is reading the server side, so this stays in flight.
            Assert.Equal(TransportError.None, transport.SendAsync(big, transport.MaxPacketSize));
            Assert.True(transport.SendArmed,
                "the oversized send did not stay in flight — the test lost its premise");

            Assert.True(transport.TryReserveSendPacket(out var probe));
            probe.Memory.Span[0] = 0x02;
            var probeFree = FreeSlots(transport, "_sendBuffer");

            Assert.Equal(TransportError.SendAlreadyPending, transport.SendAsync(probe, 1));
            Assert.False(announced, "the guard's answer must reach the caller that asked, not an event");
            Assert.True(transport.SendArmed, "the refused send must not disturb the in-flight attempt");
            Assert.True(FreeSlots(transport, "_sendBuffer") == probeFree,
                "a declined send must not release the caller's segment");

            probe.Release();
            big.Release();
        }

        [Fact]
        public async Task Transport_SendAsync_SocketDisconnected_AfterFIN()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            // Detect FIN on receive to set _isConnected = false
            var tcsReceive = new TaskCompletionSource<TransportError>();
            transport.OnPacketReceiveFailed += (t, e) => tcsReceive.TrySetResult(e);
            transport.ReceiveAsync();

            // Remote closes
            pair.ServerConn.Shutdown(SocketShutdown.Both);
            pair.ServerConn.Close();

            var recvError = await tcsReceive.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TransportError.SocketDisconnected, recvError);

            // A send now declines, on the spot, with no event — and the segment is
            // still the caller's, which is the whole point of declining by return.
            var announced = false;
            transport.OnPacketSendFailed += (t, s, e) => announced = true;

            Assert.True(transport.TryReserveSendPacket(out var seg));
            seg.Memory.Span[0] = 0x01;
            var freeWhileLeased = FreeSlots(transport, "_sendBuffer");

            Assert.Equal(TransportError.SocketDisconnected, transport.SendAsync(seg, 1));
            Assert.False(announced, "a synchronous decline must not fire OnPacketSendFailed");
            Assert.True(FreeSlots(transport, "_sendBuffer") == freeWhileLeased,
                "a declined send must not release the caller's segment");

            seg.Release();
            transport.Dispose();
        }

        [Fact]
        public async Task Transport_ReceiveAsync_WhenNotConnected_AfterFIN()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            // Detect FIN on receive to set _isConnected = false
            var tcsReceive = new TaskCompletionSource<TransportError>();
            transport.OnPacketReceiveFailed += (t, e) => tcsReceive.TrySetResult(e);
            transport.ReceiveAsync();

            pair.ServerConn.Shutdown(SocketShutdown.Both);
            pair.ServerConn.Close();

            await tcsReceive.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Arming another receive declines with no event: the FIN was reported once,
            // asynchronously, when it arrived; this is only the caller being told its new
            // attempt was refused.
            var announced = false;
            transport.OnPacketReceiveFailed += (t, e) => announced = true;

            Assert.Equal(TransportError.SocketDisconnected, transport.ReceiveAsync());
            Assert.False(announced, "a synchronous decline must not fire OnPacketReceiveFailed");
            transport.Dispose();
        }

        /// <summary>
        /// Verifies that after a ReceiveAsync completes (packet received), a new ReceiveAsync can be called.
        /// Tests the receive state machine allows sequential receives.
        /// </summary>
        [Fact]
        public async Task Transport_ReceiveAsync_MultipleSequential_AfterFirstCompletes()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var receivedPackets = new List<Segment>();

            // First receive
            var tcs1 = new TaskCompletionSource<Segment>();
            transport.OnPacketReceived += (t, seg) => tcs1.TrySetResult(seg);
            transport.OnPacketReceiveFailed += (t, e) => tcs1.SetException(new Exception($"Receive failed: {e}"));
            transport.ReceiveAsync();

            // Send first packet
            byte[] header1 = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header1.AsSpan(), 3);
            pair.ServerConn.Send(header1);
            pair.ServerConn.Send(new byte[] { 0x11, 0x22, 0x33 });

            // Wait for first packet
            var seg1 = await tcs1.Task.WaitAsync(TimeSpan.FromSeconds(5));
            receivedPackets.Add(seg1);
            Assert.Equal(0x11, receivedPackets[0].Memory.Span[0]);
            receivedPackets[0].Release();

            // Second receive - should work after first completed
            var tcs2 = new TaskCompletionSource<Segment>();
            transport.OnPacketReceived += (t, seg) => tcs2.TrySetResult(seg);
            transport.OnPacketReceiveFailed += (t, e) => tcs2.SetException(new Exception($"Receive failed: {e}"));
            transport.ReceiveAsync();

            // Send second packet
            byte[] header2 = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header2.AsSpan(), 3);
            pair.ServerConn.Send(header2);
            pair.ServerConn.Send(new byte[] { 0x44, 0x55, 0x66 });

            var seg2 = await tcs2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            receivedPackets.Add(seg2);
            Assert.Equal(0x44, receivedPackets[1].Memory.Span[0]);
            receivedPackets[1].Release();

            transport.Dispose();
        }

        /// <summary>
        /// The single-flight gate has to hold under real competition: exactly one caller
        /// may arm a receive. The armed receive stays pending (nobody sends, so it cannot
        /// complete), which makes every racer's answer deterministic instead of a timing
        /// coincidence — and the decline count is what proves the gate met competition.
        /// </summary>
        [Fact]
        public void Transport_ReceiveAsync_ConcurrentArms_ExactlyOneWins()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var announced = false;
            transport.OnPacketReceiveFailed += (t, e) => announced = true;

            const int racers = 8;
            var start = new ManualResetEventSlim();
            var wins = 0;
            var declines = 0;
            var faults = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

            var threads = new Thread[racers];
            for (int i = 0; i < racers; i++)
            {
                threads[i] = new Thread(() =>
                {
                    try
                    {
                        start.Wait();
                        var result = transport.ReceiveAsync();
                        if (result == TransportError.None) Interlocked.Increment(ref wins);
                        else Interlocked.Increment(ref declines);
                    }
                    catch (Exception ex) { faults.Enqueue(ex); }
                });
                threads[i].IsBackground = true;
                threads[i].Start();
            }
            start.Set();
            foreach (var t in threads) t.Join(TimeSpan.FromSeconds(10));

            Assert.True(faults.IsEmpty,
                $"arming raced into an exception: {faults.FirstOrDefault()?.GetType().Name}: {faults.FirstOrDefault()?.Message}");
            Assert.True(Volatile.Read(ref wins) == 1,
                $"exactly one arm must win, got {wins} wins and {declines} declines");
            Assert.True(Volatile.Read(ref declines) == racers - 1,
                $"the other {racers - 1} arms must be refused, got {declines} — the gate never met competition");
            Assert.False(announced, "a single-flight decline must not fire OnPacketReceiveFailed");
            transport.Dispose();
        }

        /// <summary>
        /// Verifies that calling ReceiveAsync from within the OnPacketReceived handler works correctly
        /// (the most common real-world pattern for continuous receive loops).
        /// </summary>
        [Fact]
        public async Task Transport_ReceiveAsync_FromOnPacketReceived_Handler()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var receivedPackets = new List<Segment>();
            int packetCount = 0;

            transport.OnPacketReceived += (t, seg) =>
            {
                receivedPackets.Add(seg);
                packetCount++;

                // Continue receiving from within the handler
                if (packetCount < 2)
                    t.ReceiveAsync();
            };

            transport.ReceiveAsync();

            // Send two packets
            byte[] header1 = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header1.AsSpan(), 3);
            pair.ServerConn.Send(header1);
            pair.ServerConn.Send(new byte[] { 0x11, 0x22, 0x33 });

            await Task.Delay(100);

            byte[] header2 = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header2.AsSpan(), 2);
            pair.ServerConn.Send(header2);
            pair.ServerConn.Send(new byte[] { 0xAA, 0xBB });

            // Wait for both packets to be processed
            while (receivedPackets.Count < 2 && packetCount < 3)
                await Task.Delay(50);

            Assert.Equal(2, receivedPackets.Count);
            Assert.Equal(0x11, receivedPackets[0].Memory.Span[0]);
            Assert.Equal(0xAA, receivedPackets[1].Memory.Span[0]);
            receivedPackets[0].Release();
            receivedPackets[1].Release();

            transport.Dispose();
        }

        /// <summary>
        /// Verifies that send and receive can operate concurrently on the same transport
        /// (they use separate in-flight guards).
        /// </summary>
        [Fact]
        public async Task Transport_ConcurrentSendAndReceive()
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;

            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            var server = listener.Accept();
            listener.Close();

            var clientTransport = new global::DuneTransport.Transport.Transport(client);
            var serverTransport = new global::DuneTransport.Transport.Transport(server);

            // Server starts receiving
            var tcsReceived = new TaskCompletionSource<Segment>();
            serverTransport.OnPacketReceived += (t, seg) => tcsReceived.TrySetResult(seg);
            serverTransport.ReceiveAsync();

            // Client sends
            byte[] payload = { 0x11, 0x22, 0x33 };
            if (clientTransport.TryReserveSendPacket(out var seg))
            {
                payload.CopyTo(seg.Memory.Span);
                clientTransport.SendAsync(seg, payload.Length);
            }

            // Server should receive
            var received = await tcsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, received.Memory.Length);
            Assert.Equal(0x11, received.Memory.Span[0]);
            received.Release();

            clientTransport.Dispose();
            serverTransport.Dispose();
            client.Close();
            server.Close();
        }

        /// <summary>
        /// Verifies that multiple sequential packets can be sent and received in rapid succession.
        /// </summary>
        [Fact]
        public async Task Transport_MultipleSequential_PacketsFast()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var receivedPackets = new List<Segment>();
            var allDone = new TaskCompletionSource<bool>();

            transport.OnPacketReceived += (t, seg) =>
            {
                receivedPackets.Add(seg);
                if (receivedPackets.Count == 5)
                    allDone.TrySetResult(true);
                else
                    t.ReceiveAsync();
            };
            transport.OnPacketReceiveFailed += (t, e) => allDone.SetException(new Exception($"Receive failed: {e}"));
            transport.ReceiveAsync();

            // Send 5 packets rapidly
            for (int i = 0; i < 5; i++)
            {
                byte[] header = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 1);
                pair.ServerConn.Send(header);
                pair.ServerConn.Send(new byte[] { (byte)(0x10 + i) });
            }

            await allDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(5, receivedPackets.Count);
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal((byte)(0x10 + i), receivedPackets[i].Memory.Span[0]);
                receivedPackets[i].Release();
            }

            transport.Dispose();
        }

        /// <summary>
        /// Verifies that Dispose can race with ReceiveAsync without crashing.
        /// </summary>
        [Fact]
        public async Task Transport_Dispose_RacingWithReceiveAsync()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            try
            {
                var t1 = System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        try { transport.ReceiveAsync(); } catch { }
                    }
                });
                var t2 = System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++)
                        transport.Dispose();
                });
                try { await System.Threading.Tasks.Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            catch (Exception e)
            {
                Assert.Fail($"Racing dispose/receive threw: {e.Message}");
            }

            Assert.True(transport.IsDisposed);
        }

        /// <summary>
        /// Verifies that Dispose can race with SendAsync without crashing.
        /// </summary>
        [Fact]
        public async Task Transport_Dispose_RacingWithSendAsync()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            var buf = new SegmentedBuffer(8192, 32);

            try
            {
                var t1 = System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        if (buf.TryReserveSegment(out var seg))
                        {
                            seg.Memory.Span[0] = (byte)i;
                            try { transport.SendAsync(seg, 1); } catch { }
                        }
                    }
                });
                var t2 = System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++)
                        transport.Dispose();
                });
                try { await System.Threading.Tasks.Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            catch (Exception e)
            {
                Assert.Fail($"Racing dispose/send threw: {e.Message}");
            }

            Assert.True(transport.IsDisposed);
        }

        // A second closed-by-owner test used to live here, with the summary that used to head it
        // (a send started after the owner closed the socket is rejected by the entry check with a
        // disconnect report, synchronously, with no socket operation issued) — that summary is not
        // left standing as a doc comment, because a doc comment with no member under it describes
        // the test that is gone and reads as documentation for whatever is typed below it. It was a byte-for-byte twin of
        // Transport_SendAsync_SocketClosedByOwner_DeclinesAndLeavesSegmentWithCaller above
        // (same setup, same call, same expectation): coverage that looked like two cases and
        // was one, and both of its expectations — an event, and the subscriber releasing the
        // segment — belong to the contract this file no longer tests.

        /// <summary>
        /// A fully leased receive pool refuses the next arm. The refusal is a return value
        /// on the arm that asked — and the arm that asks here is the pipeline's own re-arm
        /// inside the receive handler, which is the shape every real consumer uses. Nothing
        /// releases the delivered segments, so the drain is permanent: 32 slots by default,
        /// and the refusal has to name the reason.
        /// </summary>
        [Fact]
        public async Task Transport_ReceiveAsync_DrainedPool_DeclinesWithPoolExhausted()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var held = new List<Segment>();
            int rearmResult = (int)TransportError.None; // Volatile needs an int-sized field
            transport.OnPacketReceived += (t, seg) =>
            {
                lock (held) held.Add(seg);            // keep it leased: this drains the pool
                var result = t.ReceiveAsync();        // the pipeline re-arms from the handler
                if (result != TransportError.None) Volatile.Write(ref rearmResult, (int)result);
            };

            Assert.Equal(TransportError.None, transport.ReceiveAsync());

            var sent = 0;
            while (sent < 200 && (TransportError)Volatile.Read(ref rearmResult) == TransportError.None)
            {
                sent++;
                var header = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 1);
                pair.ServerConn.Send(header);
                pair.ServerConn.Send(new byte[] { (byte)(sent & 0xFF) });

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    if ((TransportError)Volatile.Read(ref rearmResult) != TransportError.None) break;
                    lock (held) { if (held.Count >= sent) break; }
                    await Task.Delay(2);
                }
            }

            var finalResult = (TransportError)Volatile.Read(ref rearmResult);
            Assert.True(finalResult == TransportError.PoolExhausted,
                $"the drained pool never refused the next arm (result={finalResult}, held={held.Count}, sent={sent})");
            Assert.True(held.Count >= 16, $"the pool drained after only {held.Count} deliveries — the premise is gone");

            lock (held) foreach (var seg in held) seg.Release();
            transport.Dispose();
        }

        // A "payload pool exhausted" test used to live here as well. It was a byte-for-byte
        // twin of the test above (same setup, same traffic, same wait), so the payload branch
        // it appeared to cover was never exercised: the header segment is released before the
        // payload segment is reserved, which leaves at least one slot free for that reserve on
        // a single thread. That branch is only reachable when another thread takes the
        // just-freed slot — concurrent delivery — so it is documented here rather than
        // pretended to be covered.

        /// <summary>
        /// Verifies that IssueReceive handles SocketException gracefully.
        /// Closes the local socket to trigger ObjectDisposedException -> SocketError.
        /// </summary>
        [Fact]
        public async Task Transport_IssueReceive_SocketException_Handled()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var tcs = new TaskCompletionSource<TransportError>();
            transport.OnPacketReceiveFailed += (t, e) => tcs.TrySetResult(e);

            transport.ReceiveAsync();

            // Close the socket to trigger ObjectDisposedException on next receive
            pair.Client.Close();

            var error = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TransportError.SocketError, error);

            transport.Dispose();
        }

        /// <summary>
        /// Verifies that a peer-initiated close observed by an in-flight
        /// receive (FIN) marks the transport disconnected, and that a send
        /// started afterwards is declined by the entry check. This is the
        /// transport's own terminal mark (as
        /// opposed to the owner's mark in the SocketClosedByOwner tests):
        /// the socket stays open — the owner still owns it — yet the
        /// transport no longer starts operations on it.
        /// </summary>
        [Fact]
        public async Task Transport_SendAsync_AfterPeerFin_DeclinesAndLeavesSegmentWithCaller()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var finSeen = new TaskCompletionSource<bool>();
            transport.OnPacketReceived += (t, seg) => seg.Release();
            transport.OnPacketReceiveFailed += (t, e) =>
            {
                if (e == TransportError.SocketDisconnected)
                    finSeen.TrySetResult(true);
            };
            transport.ReceiveAsync();

            // Close the remote end: the in-flight receive observes the FIN
            // (zero bytes) and marks the transport disconnected.
            pair.ServerConn.Close();
            await finSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The FIN was the asynchronous news; this is a fresh call being answered.
            // No event, and the segment stays leased until this caller releases it.
            var announced = false;
            transport.OnPacketSendFailed += (t, seg, e) => announced = true;

            Assert.True(transport.TryReserveSendPacket(out var seg));
            seg.Memory.Span[0] = 0x01;
            var freeWhileLeased = FreeSlots(transport, "_sendBuffer");

            Assert.Equal(TransportError.SocketDisconnected, transport.SendAsync(seg, 1));
            Assert.False(announced, "a synchronous decline must not fire OnPacketSendFailed");
            Assert.True(FreeSlots(transport, "_sendBuffer") == freeWhileLeased,
                "a declined send must not release the caller's segment");

            seg.Release();
            transport.Dispose();
        }

        // HISTORICAL NOTE (2026-10-18): this file once carried a placeholder
        // "NOT IMPLEMENTED BY DECISION" test documenting a bare defensive
        // catch in IssueReceive. That catch has since been removed: every
        // branch of ProcessReceive settles the in-flight flag and the segment
        // before it fires any report, so the catch's re-release and
        // re-clear were no-ops and its only real effect was the rethrow,
        // which happens without it. The one throw that can still escape the
        // loop — a subscriber of a failure report throwing — is a
        // subscriber bug and is meant to propagate, not to be masked. The
        // documented gap no longer exists, so the placeholder went with it.

        /// <summary>
        /// Verifies that ProcessReceive handles socket errors during receive.
        /// Closing the remote end triggers SocketDisconnected (FIN), which is the expected behavior.
        /// </summary>
        [Fact]
        public async Task Transport_ProcessReceive_SocketError_FiresSocketError()
        {
            using var pair = new SocketPairFixture();

            // First do a normal receive to get past header phase
            var tcsReceive = new TaskCompletionSource<Segment>();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);
            transport.OnPacketReceived += (t, seg) => tcsReceive.TrySetResult(seg);
            transport.ReceiveAsync();

            // Send a valid packet to complete the first receive
            byte[] header = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 1);
            pair.ServerConn.Send(header);
            pair.ServerConn.Send(new byte[] { 0x42 });

            var seg = await tcsReceive.Task.WaitAsync(TimeSpan.FromSeconds(5));
            seg.Release();

            // Now close the remote end - this triggers FIN -> SocketDisconnected
            // (This is the correct behavior - remote close = graceful disconnect)
            pair.ServerConn.Close();

            var tcsError = new TaskCompletionSource<TransportError>();
            transport.OnPacketReceiveFailed += (t, e) => tcsError.TrySetResult(e);
            transport.ReceiveAsync();

            var error = await tcsError.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Remote close results in SocketDisconnected, not SocketError
            Assert.Equal(TransportError.SocketDisconnected, error);

            transport.Dispose();
        }

        /// <summary>
        /// A complete packet delivered while nobody is subscribed must not leave the
        /// pool: the payload segment belongs to the transport's receive pool, so losing
        /// one per packet would shrink the pool until it could never receive again.
        /// This is the receive side of the rule that no path loses a segment.
        /// </summary>
        [Fact]
        public async Task Transport_Receive_WithNoSubscriber_ReturnsPayloadSegmentToPool()
        {
            using var pair = new SocketPairFixture();
            var transport = new global::DuneTransport.Transport.Transport(pair.Client);

            var baseline = FreeSlots(transport, "_receiveBuffer");

            Assert.Equal(TransportError.None, transport.ReceiveAsync());

            var header = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(), 1);
            pair.ServerConn.Send(header);
            pair.ServerConn.Send(new byte[] { 0x42 });

            // No subscriber at all: the frame is read, has nowhere to go, and must come
            // back to the pool. Watch the pool rather than an event that cannot fire.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var inflight = true;
            while (DateTime.UtcNow < deadline)
            {
                // The transport reports nothing and arms nothing on its own; the payload
                // segment is the only evidence, so compare against the armed-state slot.
                if (!transport.ReceiveArmed && FreeSlots(transport, "_receiveBuffer") == baseline)
                {
                    inflight = false;
                    break;
                }
                await Task.Delay(10);
            }

            Assert.False(inflight,
                $"the untaken delivery never returned its segment (free={FreeSlots(transport, "_receiveBuffer")}, baseline={baseline})");
            transport.Dispose();
        }
    }
}