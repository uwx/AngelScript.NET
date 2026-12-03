namespace AngelScript.Memory;

// Engine-thread-confined requested sizes of runtime-owned unmanaged blocks,
// including headers, alignment-sized requests, and blocks retained in pools.
// Excludes allocator overhead, CLR-owned memory, compiler/oracle allocations,
// and memory owned by host callbacks. This is not process native memory usage.
internal sealed class NativeAllocationTracker
{
    internal ulong LiveBytes { get; private set; }
    internal ulong TotalAllocatedBytes { get; private set; }
    internal ulong TotalFreedBytes { get; private set; }

    internal void Allocated(nuint bytes)
    {
        LiveBytes += (ulong)bytes;
        TotalAllocatedBytes += (ulong)bytes;
    }

    internal void Freed(nuint bytes)
    {
        LiveBytes -= (ulong)bytes;
        TotalFreedBytes += (ulong)bytes;
    }
}
