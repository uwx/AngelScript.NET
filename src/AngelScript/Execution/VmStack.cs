using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.Memory;

namespace AngelScript.Execution;

// A frame and its arguments always reside in one segment. Ancestor segments
// remain allocated while callees run, so addresses into caller frames stay valid.
internal sealed unsafe class VmStack : IDisposable
{
    private const nuint InitialBytes = 64 * 1024;
    private const nuint Alignment = 16;
    private const nuint ReservedWords = 4;
    private readonly nuint maximumBytes;
    private readonly NativeAllocationTracker? allocations;
    private readonly List<Segment> segments = [];
    private nuint allocatedBytes;
    private bool disposed;

    private readonly struct Segment(byte* address, nuint bytes)
    {
        internal readonly byte* Address = address;
        internal readonly nuint Bytes = bytes;
    }

    internal VmStack(nuint maximumBytes, NativeAllocationTracker? allocations = null)
    {
        if (maximumBytes == 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        this.maximumBytes = maximumBytes;
        this.allocations = allocations;
    }

    // argumentStart points to the first argument in the current segment. A
    // top-level call uses currentSegment=-1 and fills the returned argument
    // area itself. neededWords is the native function's stackNeeded value.
    //
    // The overwhelmingly common case is a callee that fits in the current
    // segment, so that path is kept small and inlinable. Everything else
    // (validation, segment reuse, growth, allocation) stays out of line.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal bool TryReserve(int currentSegment, uint* argumentStart, uint argumentWords, uint neededWords,
        out int segmentIndex, out uint* framePointer)
    {
        if ((uint)currentSegment < (uint)segments.Count)
        {
            Segment current = segments[currentSegment];
            nuint start = (nuint)argumentStart;
            ulong required = ((ulong)neededWords + ReservedWords) * sizeof(uint);
            if (start >= (nuint)current.Address &&
                start - (nuint)current.Address <= current.Bytes &&
                start - (nuint)current.Address >= required)
            {
                segmentIndex = currentSegment;
                framePointer = argumentStart;
                return true;
            }
        }
        return TryReserveSlow(currentSegment, argumentStart, argumentWords, neededWords, out segmentIndex, out framePointer);
    }

    private bool TryReserveSlow(int currentSegment, uint* argumentStart, uint argumentWords, uint neededWords,
        out int segmentIndex, out uint* framePointer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        segmentIndex = -1;
        framePointer = null;
        if (currentSegment < -1 || currentSegment >= segments.Count || (currentSegment < 0 && argumentStart != null))
            throw new ArgumentOutOfRangeException(nameof(currentSegment));
        ulong required = ((ulong)neededWords + ReservedWords) * sizeof(uint);
        ulong arguments = (ulong)argumentWords * sizeof(uint);
        if (required + arguments > maximumBytes) return false;

        if (currentSegment >= 0)
        {
            Segment current = segments[currentSegment];
            nuint start = (nuint)argumentStart, first = (nuint)current.Address;
            if (start < first || start - first > current.Bytes || arguments > current.Bytes - (start - first))
                throw new InvalidOperationException("Argument area is outside the current VM stack segment.");
            if (start - first >= required)
            {
                segmentIndex = currentSegment;
                framePointer = argumentStart;
                return true;
            }
        }

        ulong total = required + arguments;
        for (int i = currentSegment + 1; i < segments.Count; ++i)
        {
            if ((ulong)segments[i].Bytes >= total)
            {
                segmentIndex = i;
                framePointer = (uint*)(segments[i].Address + segments[i].Bytes - (nuint)arguments);
                if (argumentStart != null && arguments != 0)
                    Buffer.MemoryCopy(argumentStart, framePointer, (long)arguments, (long)arguments);
                return true;
            }
        }

        // Segments past the current frame are inactive and may be replaced if
        // their retained capacities cannot accommodate the next frame.
        for (int i = segments.Count - 1; i > currentSegment; --i)
        {
            Segment unused = segments[i];
            NativeMemory.AlignedFree(unused.Address);
            allocations?.Freed(unused.Bytes);
            allocatedBytes -= unused.Bytes;
            segments.RemoveAt(i);
        }
        nuint remaining = maximumBytes - allocatedBytes;
        nuint previous = currentSegment >= 0 ? segments[currentSegment].Bytes : 0;
        nuint desired = previous == 0 ? InitialBytes : previous > nuint.MaxValue / 2 ? nuint.MaxValue : previous * 2;
        if (total > (ulong)(nuint.MaxValue - (Alignment - 1))) return false;
        nuint alignedTotal = ((nuint)total + Alignment - 1) & ~(Alignment - 1);
        if (desired < alignedTotal) desired = alignedTotal;
        if (desired > remaining) desired = remaining;
        desired &= ~(Alignment - 1);
        if ((ulong)desired < total) return false;

        byte* storage;
        try { storage = (byte*)NativeMemory.AlignedAlloc(desired, Alignment); }
        catch (OutOfMemoryException) { return false; }
        if (storage == null) return false;
        allocations?.Allocated(desired);
        try { segments.Add(new Segment(storage, desired)); }
        catch (OutOfMemoryException) { NativeMemory.AlignedFree(storage); allocations?.Freed(desired); return false; }
        catch { NativeMemory.AlignedFree(storage); allocations?.Freed(desired); throw; }
        allocatedBytes += desired;
        segmentIndex = segments.Count - 1;
        framePointer = (uint*)(storage + desired - (nuint)arguments);
        if (argumentStart != null && arguments != 0)
            Buffer.MemoryCopy(argumentStart, framePointer, (long)arguments, (long)arguments);
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var segment in segments) { NativeMemory.AlignedFree(segment.Address); allocations?.Freed(segment.Bytes); }
        segments.Clear();
        allocatedBytes = 0;
    }
}
