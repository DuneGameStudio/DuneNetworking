using System;
using System.Text;
using DunePresentation.Encryption.Interface;
using DunePresentation.Packet.Interfaces;
using DuneTransport.BufferManager;

// Local test fixtures replacing the former cross-repo ProjectReference to the
// demo solution's DemoPackets project. Only the types these tests actually use
// are mirrored here (the rest of DemoPackets belongs to the demo app and was
// either correlation-based or test-irrelevant). The namespace is kept so the
// existing `using DemoPackets;` imports in the test files resolve unchanged.
namespace DemoPackets
{
    /// <summary>No-op encryptor that passes data through unchanged.</summary>
    public class PassThroughEncryptor : IPacketEncryptor
    {
        public bool Encrypt(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            source.CopyTo(destination);
            return true;
        }

        public bool Decrypt(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            source.CopyTo(destination);
            return true;
        }
    }

    /// <summary>Simple XOR cipher. NOT SECURE — a deterministic stand-in for testing the pipeline.</summary>
    public class XorEncryptor : IPacketEncryptor
    {
        private readonly byte _key;

        public XorEncryptor(byte key) => _key = key;

        public bool Encrypt(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            for (int i = 0; i < source.Length; i++)
                destination[i] = (byte)(source[i] ^ _key);
            return true;
        }

        public bool Decrypt(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            for (int i = 0; i < source.Length; i++)
                destination[i] = (byte)(source[i] ^ _key);
            return true;
        }
    }

    /// <summary>Simple fire-and-forget packet carrying a UTF-8 text field.</summary>
    public class EchoPacket : IPacket
    {
        public Segment Segment { get; set; }
        public int PacketSize { get; set; }
        public ushort PacketId => 0x0003;
        public string Text { get; set; } = "";

        public void WriteFieldsToBuffer(Span<byte> buffer, out int bytesWritten)
        {
            var bytes = Encoding.UTF8.GetBytes(Text);
            if (bytes.Length > buffer.Length)
            {
                bytesWritten = 0;
                return;
            }
            bytes.CopyTo(buffer);
            bytesWritten = bytes.Length;
        }

        public bool ReadFieldsFromBuffer(ReadOnlySpan<byte> buffer, int length)
        {
            Text = Encoding.UTF8.GetString(buffer.Slice(0, length));
            return true;
        }
    }

    /// <summary>
    /// A packet whose WriteFieldsToBuffer always throws — drives the serialization-failure
    /// path of SerializeAndEncrypt. (Its demo counterpart also carried a correlation ID;
    /// the tested behavior is the throw itself.)
    /// </summary>
    public class BadSerializePacket : IPacket
    {
        public Segment Segment { get; set; }
        public int PacketSize { get; set; }
        public ushort PacketId => 0x0010;
        public string Text { get; set; } = "";

        public void WriteFieldsToBuffer(Span<byte> buffer, out int bytesWritten)
        {
            throw new InvalidOperationException("Deliberate serialization failure for testing");
        }

        public bool ReadFieldsFromBuffer(ReadOnlySpan<byte> buffer, int length) => false;
    }
}
