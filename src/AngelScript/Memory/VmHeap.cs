using System.Runtime.InteropServices;
using AngelScript.Compilation;

namespace AngelScript.Memory;

// The prefix belongs to the runtime; the pointer exposed to bytecode starts at
// the unmodified value payload. Capacity is rounded to DWORD copy granularity.
internal sealed unsafe class VmHeap : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private struct Allocation
    {
        internal Allocation* Previous;
        internal Allocation* Next;
        internal nuint LogicalSize;
        internal int TypeId;
        internal int RefCount;
        internal bool CollectorOwned;
        internal bool DestructorCalled;
        internal bool GcFlag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DelegateCell
    {
        internal int FunctionId;
        internal int RefCount;
        internal nint Receiver;
        internal bool GcFlag;
    }

    internal readonly record struct GcNode(byte Kind, nint Value, ulong Sequence);
    // The map owns one reference to each candidate until the VM removes it
    // and completes the corresponding release continuation. It persists across
    // allocations and across VM instances that share this heap.
    internal enum GcDetectorStage { Clear, Build, Count, FindLive, PropagateLive, Verify, Break }
    internal struct GcCandidate(GcNode node, int count)
    {
        internal GcNode Node = node;
        internal int Count = count;
    }

    internal sealed class GcDetectorState
    {
        internal GcDetectorStage Stage;
        internal readonly Dictionary<nint, GcCandidate> Candidates = [];
        internal readonly List<GcNode> Order = [];
        internal readonly List<GcNode> Live = [];
        internal int Cursor;
        internal bool HadGarbage;
    }

    internal GcDetectorState Detector { get; } = new();
    internal bool HasDetectorCandidates => Detector.Candidates.Count != 0;

    // Retained candidates must be released by the VM before a full collection
    // can discard an in-progress incremental pass.
    internal void ResetDetector()
    {
        if (Detector.Candidates.Count != 0)
            throw new InvalidOperationException("Cannot reset a detector with retained candidates.");
        Detector.Order.Clear();
        Detector.Live.Clear();
        Detector.Cursor = 0;
        Detector.HadGarbage = false;
        Detector.Stage = GcDetectorStage.Clear;
    }

    internal bool GetGcFlag(GcNode node) => node.Kind switch
    {
        0 => ((Allocation*)node.Value - 1)->GcFlag,
        1 => ((DelegateCell*)node.Value)->GcFlag,
        _ => throw new InvalidOperationException("Array GC flags belong to array storage.")
    };

    internal void SetGcFlag(GcNode node)
    {
        if (node.Kind == 0) ((Allocation*)node.Value - 1)->GcFlag = true;
        else if (node.Kind == 1) ((DelegateCell*)node.Value)->GcFlag = true;
        else throw new InvalidOperationException("Array GC flags belong to array storage.");
    }

    private readonly List<GcNode> gcNew = [];
    private readonly List<GcNode> gcOld = [];
    internal IReadOnlyList<GcNode> NewGcNodes => gcNew;
    internal IReadOnlyList<GcNode> OldGcNodes => gcOld;

    private readonly Dictionary<nint, (bool Old, int Index)> gcIndexes = [];
    private bool collecting;
    private ulong gcSequence;
    private ulong sweepStart0, sweepStart1, sweepStart2;
    private int sweepIndex;
    private int automaticSweepBudget;
    private bool sweepActive, sweepHaveMore, automaticSweep, sweepNodePending;
    private int oldSweepIndex;
    private bool oldSweepActive, oldSweepHaveMore, automaticOldStep, pendingSweepOld;
    private GcNode pendingSweepNode;

    internal bool IsGcNodeRegistered(GcNode node) =>
        gcIndexes.TryGetValue(node.Value, out var location) &&
        (location.Old ? gcOld : gcNew)[location.Index] == node;

    // One allocation event runs at most ten native DestroyNewGarbage steps.
    // Call before registering the allocation that triggered the event.
    internal bool BeginAutomaticSweep()
    {
        if (collecting || gcNew.Count == 0) return false;
        collecting = automaticSweep = true;
        // Native computes the new-object budget after the old step, which may
        // itself run destructors that register additional new objects.
        automaticSweepBudget = -1;
        automaticOldStep = gcOld.Count != 0;
        return true;
    }

    internal bool TryGetAutomaticSweepNode(out GcNode node)
    {
        if (!automaticSweep || sweepNodePending)
            throw new InvalidOperationException("Invalid automatic sweep state.");
        if (automaticOldStep)
        {
            automaticOldStep = false;
            for (;;)
            {
                if (!oldSweepActive)
                {
                    if (gcOld.Count == 0) break;
                    oldSweepIndex = 0;
                    oldSweepHaveMore = false;
                    oldSweepActive = true;
                }
                if (oldSweepIndex < gcOld.Count)
                {
                    node = gcOld[oldSweepIndex++];
                    pendingSweepNode = node;
                    pendingSweepOld = sweepNodePending = true;
                    return true;
                }
                bool restart = oldSweepHaveMore;
                oldSweepActive = false;
                if (!restart) break;
            }
        }
        if (automaticSweepBudget < 0) automaticSweepBudget = Math.Min(gcNew.Count, 10);
        while (automaticSweepBudget > 0)
        {
            --automaticSweepBudget;
            for (;;)
            {
                if (!sweepActive)
                {
                    if (gcNew.Count == 0) break;
                    sweepStart0 = sweepStart1;
                    sweepStart1 = sweepStart2;
                    sweepStart2 = gcSequence;
                    sweepIndex = 0;
                    sweepHaveMore = false;
                    sweepActive = true;
                }
                if (sweepIndex < gcNew.Count)
                {
                    node = gcNew[sweepIndex++];
                    pendingSweepNode = node;
                    pendingSweepOld = false;
                    sweepNodePending = true;
                    return true;
                }
                bool restart = sweepHaveMore;
                sweepActive = false;
                if (!restart) break;
            }
        }
        node = default;
        return false;
    }

    internal void CompleteAutomaticSweepNode(GcNode node, bool stillRegistered, bool collectorOnly)
    {
        if (!automaticSweep || !sweepNodePending || node != pendingSweepNode)
            throw new InvalidOperationException("Invalid automatic sweep node state.");
        sweepNodePending = false;
        if (pendingSweepOld)
        {
            bool oldPresent = gcIndexes.TryGetValue(node.Value, out var oldLocation) &&
                oldLocation.Old && gcOld[oldLocation.Index] == node;
            if (stillRegistered != oldPresent)
                throw new InvalidOperationException("Inconsistent automatic old sweep node state.");
            if (collectorOnly) oldSweepHaveMore = true;
            pendingSweepOld = false;
            return;
        }
        bool present = gcIndexes.TryGetValue(node.Value, out var location) &&
            !location.Old && gcNew[location.Index] == node;
        if (stillRegistered != present)
            throw new InvalidOperationException("Inconsistent automatic sweep node state.");
        if (collectorOnly)
            sweepHaveMore = true;
        else if (present && node.Sequence < sweepStart0)
        {
            gcOld.Add(node);
            RemoveNewAt(location.Index);
            gcIndexes[node.Value] = (true, gcOld.Count - 1);
        }
    }

    internal void EndAutomaticSweep()
    {
        if (!automaticSweep) return;
        // An interrupted destructor can leave the node registered; inspect it again.
        if (sweepNodePending && gcIndexes.TryGetValue(pendingSweepNode.Value, out var location) &&
            (location.Old ? gcOld : gcNew)[location.Index] == pendingSweepNode)
        {
            if (pendingSweepOld && location.Old) oldSweepIndex = Math.Min(oldSweepIndex, location.Index);
            else if (!pendingSweepOld && !location.Old) sweepIndex = Math.Min(sweepIndex, location.Index);
        }
        sweepNodePending = false;
        pendingSweepOld = automaticOldStep = false;
        automaticSweep = false;
        collecting = false;
    }
    internal bool BeginCollection()
    {
        if (collecting) return false;
        collecting = true;
        return true;
    }
    internal void EndCollection() => collecting = false;
    internal void RegisterGcNode(byte kind, nint value)
    {
        gcIndexes.Add(value, (false, gcNew.Count));
        try { gcNew.Add(new GcNode(kind, value, gcSequence++)); }
        catch { gcIndexes.Remove(value); throw; }
    }
    internal void PromoteGcNodes()
    {
        gcOld.EnsureCapacity(checked(gcOld.Count + gcNew.Count));
        foreach (var node in gcNew)
        {
            gcIndexes[node.Value] = (true, gcOld.Count);
            gcOld.Add(node);
        }
        gcNew.Clear();
        sweepActive = false;
        sweepIndex = 0;
        oldSweepActive = oldSweepHaveMore = false;
        oldSweepIndex = 0;
    }
    internal void ForgetGcNode(nint value)
    {
        if (!gcIndexes.Remove(value, out var location))
            throw new InvalidOperationException("Invalid collector node state.");
        if (!location.Old)
        {
            RemoveNewAt(location.Index);
            return;
        }
        int last = gcOld.Count - 1;
        if (location.Index != last)
        {
            var moved = gcOld[last];
            gcOld[location.Index] = moved;
            gcIndexes[moved.Value] = (true, location.Index);
        }
        gcOld.RemoveAt(last);
        if (oldSweepActive && location.Index < oldSweepIndex) oldSweepIndex = location.Index;
    }

    private void RemoveNewAt(int index)
    {
        int last = gcNew.Count - 1;
        if (index != last)
        {
            var moved = gcNew[last];
            gcNew[index] = moved;
            gcIndexes[moved.Value] = (false, index);
        }
        gcNew.RemoveAt(last);
        // Mutations may occur while a script destructor is suspended. Revisit the
        // swapped-in slot rather than retaining an index into an older list.
        if (sweepActive && index < sweepIndex)
            sweepIndex = index;
    }
    private readonly HashSet<nint> delegates = [];
    // Classes are complete aligned block sizes, including the prefix.
    private const int ClassAlignment = 16;
    private const int MaxCachedSize = 1024;
    private const int MaxCachedPerClass = 8;
    private readonly nint[] freeLists = new nint[MaxCachedSize / ClassAlignment];
    private readonly byte[] freeCounts = new byte[MaxCachedSize / ClassAlignment];


    private Allocation* first;
    private bool disposed;
    internal int ActiveAllocations { get; private set; }
    internal readonly NativeAllocationTracker Allocations = new();


    internal nint AllocatePod(LinkedType type)
    {
        if ((type.Image.Flags & 0xau) != 0xau || type.Image.Size <= 0)
            throw new InvalidDataException($"{type.Image.Name} is not a POD value type.");
        return Allocate(type, 0);
    }

    internal nint AllocateValue(LinkedType type)
    {
        if ((type.Image.Flags & 0x2u) == 0 || type.Image.Size <= 0)
            throw new InvalidDataException($"{type.Image.Name} is not a valid value type.");
        return Allocate(type, 0);
    }

    internal nint AllocateScriptObject(LinkedType type, uint headerSize)
    {
        if ((type.Image.Flags & 0x200001u) != 0x200001u || type.Image.Size < headerSize)
            throw new InvalidDataException($"{type.Image.Name} is not a valid script object type.");
        nint value = Allocate(type, (type.Image.Flags & 4u) != 0 ? 2 : 1);
        var allocation = (Allocation*)value - 1;
        allocation->CollectorOwned = (type.Image.Flags & 4u) != 0;
        if (allocation->CollectorOwned)
        {
            try { RegisterGcNode(0, value); }
            catch { FreePod(value); throw; }
        }
        return value;
    }

    internal nint AllocateDelegate(int functionId, nint receiver)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var cell = (DelegateCell*)NativeMemory.AllocZeroed((nuint)sizeof(DelegateCell));
        if (cell == null) throw new OutOfMemoryException();
        Allocations.Allocated((nuint)sizeof(DelegateCell));
        cell->FunctionId = functionId;
        // One script reference and one collector reference, as for native delegates.
        cell->RefCount = 2;
        cell->Receiver = receiver;
        try
        {
            delegates.Add((nint)cell);
            try { RegisterGcNode(1, (nint)cell); }
            catch { delegates.Remove((nint)cell); throw; }
        }
        catch
        {
            Allocations.Freed((nuint)sizeof(DelegateCell));
            NativeMemory.Free(cell);
            throw;
        }
        AddReference(receiver);
        ++ActiveAllocations;
        return (nint)cell;
    }

    internal bool TryGetDelegate(nint value, out int functionId, out nint receiver)
    {
        if (delegates.Contains(value))
        {
            var cell = (DelegateCell*)value;
            functionId = cell->FunctionId;
            receiver = cell->Receiver;
            return true;
        }
        functionId = 0;
        receiver = 0;
        return false;
    }

    internal int DelegateReferenceCount(nint value) => ((DelegateCell*)value)->RefCount;
    internal void AddDelegateReference(nint value)
    {
        var cell = (DelegateCell*)value;
        cell->GcFlag = false;
        ++cell->RefCount;
    }

    // Returns the owned receiver only when the final function reference is gone.
    internal nint DropDelegateReference(nint value)
    {
        var cell = (DelegateCell*)value;
        cell->GcFlag = false;
        if (--cell->RefCount != 0) return 0;
        nint receiver = cell->Receiver;
        ForgetGcNode(value);
        delegates.Remove(value);
        Allocations.Freed((nuint)sizeof(DelegateCell));
        NativeMemory.Free(cell);
        --ActiveAllocations;
        return receiver;
    }

    internal nint DetachDelegateReceiver(nint value)
    {
        var cell = (DelegateCell*)value;
        nint receiver = cell->Receiver;
        cell->Receiver = 0;
        return receiver;
    }

    private nint Allocate(LinkedType type, int refCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        nuint capacity = checked(((nuint)type.Image.Size + 3) & ~(nuint)3);
        nuint size = checked(((nuint)sizeof(Allocation) + capacity + 15) & ~(nuint)15);
        Allocation* allocation;
        int index = size <= MaxCachedSize ? (int)(size / ClassAlignment) - 1 : -1;
        if (index >= 0 && freeLists[index] != 0)
        {
            allocation = (Allocation*)freeLists[index];
            freeLists[index] = (nint)allocation->Next;
            --freeCounts[index];
        }
        else
        {
            allocation = (Allocation*)NativeMemory.AlignedAlloc(size, 16);
            if (allocation == null) throw new OutOfMemoryException();
            Allocations.Allocated(size);
        }
        NativeMemory.Clear(allocation, size);
        allocation->LogicalSize = (nuint)type.Image.Size;
        allocation->TypeId = type.DenseId;
        allocation->RefCount = refCount;
        allocation->Next = first;
        if (first != null) first->Previous = allocation;
        first = allocation;
        ++ActiveAllocations;
        return (nint)(allocation + 1);
    }

    internal void FreePod(nint value)
    {
        if (value == 0) return;
        var allocation = (Allocation*)value - 1;
        if (allocation->Previous != null) allocation->Previous->Next = allocation->Next;
        else first = allocation->Next;
        if (allocation->Next != null) allocation->Next->Previous = allocation->Previous;
        nuint size = AllocationSize(allocation);
        --ActiveAllocations;
        int index = size <= MaxCachedSize ? (int)(size / ClassAlignment) - 1 : -1;
        if (!disposed && index >= 0 && freeCounts[index] < MaxCachedPerClass)
        {
            allocation->Next = (Allocation*)freeLists[index];
            freeLists[index] = (nint)allocation;
            ++freeCounts[index];
        }
        else
        {
            Allocations.Freed(size);
            NativeMemory.AlignedFree(allocation);
        }
    }
    internal List<nint> ScriptObjects()
    {
        var result = new List<nint>();
        for (var allocation = first; allocation != null; allocation = allocation->Next)
            if (allocation->RefCount > 0)
                result.Add((nint)(allocation + 1));
        return result;
    }


    internal int ScriptType(nint value) => ((Allocation*)value - 1)->TypeId;
    internal int ReferenceCount(nint value) => ((Allocation*)value - 1)->RefCount;
    internal bool BeginDestructor(nint value)
    {
        var allocation = (Allocation*)value - 1;
        if (allocation->DestructorCalled) return false;
        allocation->DestructorCalled = true;
        return true;
    }
    internal void ForgetCollectorReference(nint value)
    {
        var allocation = (Allocation*)value - 1;
        if (!allocation->CollectorOwned)
            throw new InvalidOperationException("Invalid collector reference state.");
        ForgetGcNode(value);
        allocation->CollectorOwned = false;
    }
    internal void AddReference(nint value)
    {
        var allocation = (Allocation*)value - 1;
        allocation->GcFlag = false;
        ++allocation->RefCount;
    }
    internal void DropReference(nint value)
    {
        var allocation = (Allocation*)value - 1;
        allocation->GcFlag = false;
        if (--allocation->RefCount == 0) FreePod(value);
    }

    internal bool Contains(nuint address, nuint bytes)
    {
        for (var allocation = first; allocation != null; allocation = allocation->Next)
        {
            nuint start = (nuint)(allocation + 1);
            if (address >= start && bytes <= allocation->LogicalSize && address - start <= allocation->LogicalSize - bytes)
                return true;
        }
        return false;
    }

    private static nuint AllocationSize(Allocation* allocation) =>
        ((nuint)sizeof(Allocation) + ((allocation->LogicalSize + 3) & ~(nuint)3) + 15) & ~(nuint)15;

    public void Dispose()
    {
        if (disposed) return;
        EndAutomaticSweep();
        disposed = true;
        foreach (nint cell in delegates)
        {
            Allocations.Freed((nuint)sizeof(DelegateCell));
            NativeMemory.Free((void*)cell);
        }
        delegates.Clear();
        gcNew.Clear();
        gcOld.Clear();
        gcIndexes.Clear();
        // Disposal tears down all storage, including references retained by the
        // detector; there is no interpreter left to run release continuations.
        Detector.Candidates.Clear();
        ResetDetector();
        while (first != null)
        {
            var allocation = first;
            first = allocation->Next;
            Allocations.Freed(AllocationSize(allocation));
            NativeMemory.AlignedFree(allocation);
        }
        for (int i = 0; i < freeLists.Length; ++i)
        {
            var allocation = (Allocation*)freeLists[i];
            while (allocation != null)
            {
                var next = allocation->Next;
                Allocations.Freed((nuint)((i + 1) * ClassAlignment));
                NativeMemory.AlignedFree(allocation);
                allocation = next;
            }
            freeLists[i] = 0;
            freeCounts[i] = 0;
        }
        ActiveAllocations = 0;
    }
}
