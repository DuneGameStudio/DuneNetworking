namespace DuneNetworking.Connections;

internal readonly ref struct SpanFrameWriter : IFrameWriter
{
    private readonly ReadOnlySpan<byte> _payload;

    internal SpanFrameWriter(ReadOnlySpan<byte> payload)
    {
        _payload = payload;
    }

    public int Write(scoped Span<byte> destination)
    {
        _payload.CopyTo(destination);
        return _payload.Length;
    }
}
