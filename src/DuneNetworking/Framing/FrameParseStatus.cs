namespace DuneNetworking.Framing;

internal enum FrameParseStatus : byte
{
    NeedMoreData = 0,
    FrameReady = 1,
    ProtocolError = 2,
}
