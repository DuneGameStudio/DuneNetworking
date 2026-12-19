using System;
using System.Net.Sockets;
using System.Threading;
using DunePresentation.Encryption.Interface;
using DunePresentation.Packet;
using DunePresentation.Packet.Interfaces;
using DunePresentation.Peer.Interfaces;
using DuneSession.SocketConnectors;
using DuneSession.SocketConnectors.Interface;
using DuneTransport.BufferManager;
using DuneTransport.Transport;
using DuneTransport.Transport.Interface;

namespace DunePresentation.Tests
{
    // --- MockTransport ---
    public class MockTransport : ITransport
    {
        public bool IsConnected { get; set; } = true;
        public bool IsDisposed { get; private set; }
        public bool ReceiveArmed => false;
        public bool IsContinuousReceive { get; private set; }
        public int ContinuousArmCount { get; private set; }
        public bool SendArmed => false;
        public int MaxPacketSize { get; set; } = ushort.MaxValue;
        public bool ReceiveCalled { get; private set; }
        public int ReceiveCallCount { get; private set; }
        public bool SendCalled { get; private set; }
        public Segment? LastSentSegment { get; private set; }
        public int LastSentSize { get; private set; }
        public bool TryReserveSendCalled { get; private set; }
        public bool ReserveSendResult { get; set; } = true;

        public event Action<ITransport>? OnPacketSent;
        public event Action<ITransport, Segment, TransportError>? OnPacketSendFailed;
        public event Action<ITransport, Segment>? OnPacketReceived;
        public event Action<ITransport, TransportError>? OnPacketReceiveFailed;

        public TransportError ReceiveAsync()
        {
            ReceiveCalled = true;
            ReceiveCallCount++;
            return TransportError.None; // accepted: this stand-in always takes the attempt
        }

        public TransportError ReceiveContinuousAsync()
        {
            ContinuousArmCount++;
            IsContinuousReceive = true;
            return ReceiveAsync();
        }

        public bool StopContinuousReceive()
        {
            bool wasOn = IsContinuousReceive;
            IsContinuousReceive = false;
            return wasOn;
        }

        public TransportError SendAsync(Segment packet, int packetSize)
        {
            SendCalled = true;
            LastSentSegment = packet;
            LastSentSize = packetSize;
            return TransportError.None;
        }

        public bool TryReserveSendPacket(out Segment segment)
        {
            TryReserveSendCalled = true;
            if (ReserveSendResult)
            {
                segment = new Segment(1, new byte[DefaultSegmentSize], _ => { });
                return true;
            }
            segment = default;
            return false;
        }

        private const int DefaultSegmentSize = 256;

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    // --- MockConnection ---
    public class MockConnection : IConnection
    {
        public bool IsConnected { get; private set; } = true;
        public ITransport Transport { get; }
        public bool DisconnectCalled { get; private set; }
        public bool Disposed { get; private set; }
        public bool DisconnectedRaised { get; private set; }

        public event Action? Disconnected;

        /// <summary>Report guard: 0 = not yet reported, 1 = reported. The mock
        /// mirrors the real connection's exactly-once Disconnected contract: the
        /// exchange makes the disconnect path and the dispose path mutually
        /// exclusive, so whichever runs first owns the single report.</summary>
        private int _disconnectedReported;

        public MockConnection() : this(new MockTransport()) { }
        public MockConnection(ITransport transport)
        {
            Transport = transport;
        }

        public void DisconnectAsync()
        {
            DisconnectCalled = true;
            IsConnected = false;
            ReportDisconnected();
        }

        public void Dispose()
        {
            Disposed = true;
            IsConnected = false;
            ReportDisconnected();
        }

        /// <summary>
        /// Fires <see cref="Disconnected"/> for tests that want the report without
        /// going through disconnect or dispose.
        /// </summary>
        public void RaiseDisconnected() => ReportDisconnected();

        private void ReportDisconnected()
        {
            if (Interlocked.Exchange(ref _disconnectedReported, 1) != 0)
                return;
            DisconnectedRaised = true;
            Disconnected?.Invoke();
        }
    }

    // --- MockClientConnector ---
    public class MockClientConnector : IClientConnector
    {
        public bool IsConnected { get; private set; }
        public bool ConnectCalled { get; private set; }
        public string? LastAddress { get; private set; }
        public int LastPort { get; private set; }
        public bool Disposed { get; private set; }
        public bool RejectConnect { get; set; }
        /// <summary>Connection handed out by <see cref="SimulateConnected"/>; lets a test assert on it.</summary>
        public IConnection? LastConnection { get; private set; }

        public event Action<IConnection>? OnConnected;
        public event Action<SocketError>? OnConnectFailed;

        public bool TryConnect(string address, int port, out SocketError error)
        {
            ConnectCalled = true;
            LastAddress = address;
            LastPort = port;
            if (RejectConnect)
            {
                error = SocketError.SocketError;
                return false;
            }
            error = SocketError.Success;
            return true;
        }

        public void SimulateConnected()
        {
            var conn = new MockConnection();
            IsConnected = true;
            LastConnection = conn;
            OnConnected?.Invoke(conn);
        }

        public void SimulateFailed()
        {
            OnConnectFailed?.Invoke(SocketError.ConnectionRefused);
        }

        public void Dispose()
        {
            Disposed = true;
            IsConnected = false;
        }
    }

    // --- MockServerConnector ---
    public class MockServerConnector : IServerConnector
    {
        public bool IsListening { get; private set; }
        public bool IsAcceptPending { get; set; }
        public bool Disposed { get; private set; }
        public bool AcceptCalled { get; private set; }
        public string? LastAddress { get; private set; }
        public int LastPort { get; private set; }
        /// <summary>Connection handed out by <see cref="SimulateClientConnected"/>; lets a test assert on it.</summary>
        public IConnection? LastConnection { get; private set; }

        public event Action<IConnection>? OnClientConnected;
        public event Action<SocketError>? OnAcceptFailed;

        public bool TryStartListening(string address, int port, out SocketError error)
        {
            LastAddress = address;
            LastPort = port;
            IsListening = true;
            error = SocketError.Success;
            return true;
        }

        public void StopListening() => IsListening = false;

        public void AcceptConnection()
        {
            AcceptCalled = true;
            IsAcceptPending = true;
        }

        public void SimulateClientConnected()
        {
            // The real connector clears the flag just before firing the delivery.
            IsAcceptPending = false;
            var conn = new MockConnection(new MockTransport { IsConnected = true });
            LastConnection = conn;

            // And it mirrors the real connector's ownership rule: one read of the slot,
            // and with no owner the accepted socket is closed instead of handed to
            // nobody (ServerConnector.CloseOrphanedAccept). A mock that skipped this
            // would report an owned-but-unclosed connection that the product cannot
            // produce, which is how a test ends up asserting a fiction.
            var taker = OnClientConnected;
            if (taker == null)
            {
                conn.Dispose();
                return;
            }
            taker(conn);
        }

        public void SimulateAcceptFailed()
        {
            IsAcceptPending = false;
            OnAcceptFailed?.Invoke(SocketError.ConnectionRefused);
        }

        public void Dispose()
        {
            Disposed = true;
            IsListening = false;
        }
    }

    // --- MockPacketEncryptor ---
    public class MockEncryptor : IPacketEncryptor
    {
        public bool EncryptCalled { get; private set; }
        public bool DecryptCalled { get; private set; }
        public bool SimulateDecryptThrow { get; set; }
        public bool SimulateEncryptThrow { get; set; }

        /// <summary>Report the failure the way <see cref="IPacketEncryptor"/> asks for it: return
        /// <c>false</c> and keep the buffer, instead of throwing.</summary>
        public bool SimulateEncryptFailure { get; set; }
        /// <summary>Inbound counterpart of <see cref="SimulateEncryptFailure"/>.</summary>
        public bool SimulateDecryptFailure { get; set; }

        public bool Encrypt(ReadOnlySpan<byte> data, Span<byte> encrypted)
        {
            EncryptCalled = true;
            if (SimulateEncryptThrow)
                throw new InvalidOperationException("Encrypt failed");
            if (SimulateEncryptFailure)
                return false;
            data.CopyTo(encrypted);
            return true;
        }

        public bool Decrypt(ReadOnlySpan<byte> encrypted, Span<byte> data)
        {
            DecryptCalled = true;
            if (SimulateDecryptThrow)
                throw new InvalidOperationException("Decrypt failed");
            if (SimulateDecryptFailure)
                return false;
            encrypted.CopyTo(data);
            return true;
        }
    }
}