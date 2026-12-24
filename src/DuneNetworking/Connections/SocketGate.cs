using System.Diagnostics;
using System.Net.Sockets;

namespace DuneNetworking.Connections;

internal struct SocketGate<T>
    where T : class, IDisposable
{
    private const int CloseRequestedBit = int.MinValue;
    private const int GracefulCloseBit = 1 << 30;
    private const int BorrowerMask = 0x3FFF_FFFF;

    private int _state;
    private T? _resource;

    internal bool IsCloseRequested => (Volatile.Read(ref _state) & CloseRequestedBit) != 0;

    internal void MarkClosed()
    {
        _resource = null;
        Volatile.Write(ref _state, CloseRequestedBit);
    }

    internal void Reset(T resource)
    {
        Debug.Assert(resource is not null);
        _resource = resource;
        Volatile.Write(ref _state, 0);
    }

    internal bool TryBorrow(out T? resource)
    {
        int state = Volatile.Read(ref _state);
        while ((state & CloseRequestedBit) == 0)
        {
            int prev = Interlocked.CompareExchange(ref _state, state + 1, state);
            if (prev == state)
            {
                resource = _resource;
                Debug.Assert(resource is not null, "SocketGate borrowed while resource is null.");
                return true;
            }

            state = prev;
        }

        resource = null;
        return false;
    }

    internal void Return()
    {
        int after = Interlocked.Decrement(ref _state);
        if ((after & CloseRequestedBit) != 0 && (after & BorrowerMask) == 0)
        {
            DisposeResource((after & GracefulCloseBit) != 0);
        }
    }

    internal void RequestClose(bool graceful = false)
    {
        int flags = graceful ? (CloseRequestedBit | GracefulCloseBit) : CloseRequestedBit;
        int prev = Interlocked.Or(ref _state, flags);
        if ((prev & CloseRequestedBit) != 0)
        {
            return;
        }

        if ((prev & BorrowerMask) == 0)
        {
            DisposeResource(graceful);
        }
    }

    private void DisposeResource(bool graceful)
    {
        T? res = _resource;
        _resource = null;
        if (res is null)
        {
            return;
        }

        if (graceful && res is Socket socket)
        {
            TryShutdownSend(socket);
        }

        res.Dispose();
    }

    private static void TryShutdownSend(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
        }
    }
}
