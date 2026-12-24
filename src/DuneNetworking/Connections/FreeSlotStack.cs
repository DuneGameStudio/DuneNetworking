using System.Diagnostics;

namespace DuneNetworking.Connections;

internal sealed class FreeSlotStack
{
    private readonly Lock _lock = new();
    private readonly int[] _stack;
#if DEBUG
    private readonly bool[] _inStack;
#endif
    private int _top;

    internal FreeSlotStack(int capacity)
    {
        Debug.Assert(capacity >= 1);
        _stack = new int[capacity];
#if DEBUG
        _inStack = new bool[capacity];
#endif
        for (int i = 0; i < capacity; i++)
        {
            _stack[i] = capacity - 1 - i;
#if DEBUG
            _inStack[i] = true;
#endif
        }

        _top = capacity;
    }

    internal int FreeCount
    {
        get
        {
            using (_lock.EnterScope())
            {
                return _top;
            }
        }
    }

    internal bool TryPop(out int slotIndex)
    {
        using (_lock.EnterScope())
        {
            if (_top == 0)
            {
                slotIndex = -1;
                return false;
            }

            slotIndex = _stack[--_top];
#if DEBUG
            Debug.Assert(_inStack[slotIndex], "Slot popped from FreeSlotStack was not marked free.");
            _inStack[slotIndex] = false;
#endif
            return true;
        }
    }

    internal void Push(int slotIndex)
    {
        using (_lock.EnterScope())
        {
#if DEBUG
            Debug.Assert((uint)slotIndex < (uint)_stack.Length, "Invalid slotIndex pushed to FreeSlotStack.");
            Debug.Assert(!_inStack[slotIndex], "Double-push detected on FreeSlotStack.");
            _inStack[slotIndex] = true;
#endif
            _stack[_top++] = slotIndex;
        }
    }
}
