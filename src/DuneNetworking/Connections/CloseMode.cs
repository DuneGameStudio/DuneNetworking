namespace DuneNetworking.Connections;

internal enum CloseMode : int
{
    Closed = 0,
    Open = 1,
    Flushing = 2,
    Aborted = 3,
}
