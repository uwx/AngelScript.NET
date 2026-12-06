using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.Memory;

namespace AngelScript.StandardLibrary;

// Object values are separately allocated and array slots contain their pointers.
// Ownership callbacks are used only for operations that complete synchronously.
internal enum VmArrayElementKind { Bool, Int8, UInt8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float, Double, Object, Handle }

internal sealed record VmArrayElementType(
    int TypeId, VmArrayElementKind Kind,
    Func<nint>? Create = null, Action<nint, nint>? Assign = null,
    Action<nint>? AddRef = null, Action<nint>? Release = null,
    Func<nint, nint, int>? Compare = null, int ListElementSize = 0, bool TransferList = false,
    bool TraceReferences = false, bool ScriptValue = false, bool ArrayValue = false,
    VmHeap? CollectorHeap = null, bool HostValue = false)
{
    internal bool RequiresVmAssignment => ScriptValue || ArrayValue || HostValue;
    internal int SlotSize => Kind switch
    {
        VmArrayElementKind.Bool or VmArrayElementKind.Int8 or VmArrayElementKind.UInt8 => 1,
        VmArrayElementKind.Int16 or VmArrayElementKind.UInt16 => 2,
        VmArrayElementKind.Int32 or VmArrayElementKind.UInt32 or VmArrayElementKind.Float => 4,
        VmArrayElementKind.Int64 or VmArrayElementKind.UInt64 or VmArrayElementKind.Double => 8,
        _ => IntPtr.Size
    };
}

internal sealed unsafe class VmArrayStorage : IDisposable
{
    // The header is stable for the entire array lifetime, even when data moves.
    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public byte* Data; public uint Length; public uint Capacity; }
    private Header* header;
    private readonly VmArrayElementType type;
    private readonly NativeAllocationTracker? allocations;
    // Slot size is fixed by the element type; computed once, not per access.
    private readonly int size;
    private int Size => size;
    internal nint Address => (nint)CheckedHeader();
    internal uint Length => CheckedHeader()->Length;
    internal VmArrayElementType ElementType => type;
    internal uint Capacity => CheckedHeader()->Capacity;
    internal bool Releasing { get; private set; }
    internal uint ReleaseEnd { get; private set; }
    internal bool AllowReleaseGrowth { get; private set; }
    internal bool Constructing { get; set; }
    internal readonly record struct ReleaseScope(bool Releasing, uint End, bool AllowGrowth);
    internal ReleaseScope BeginRelease(uint start, uint end, bool allowGrowth = false)
    {
        if (Releasing && (!AllowReleaseGrowth || start < ReleaseEnd))
            throw new InvalidOperationException("Overlapping array element destruction is not supported.");
        var previous = new ReleaseScope(Releasing, ReleaseEnd, AllowReleaseGrowth);
        Releasing = true;
        ReleaseEnd = end;
        AllowReleaseGrowth = allowGrowth;
        return previous;
    }
    internal void EndRelease(ReleaseScope previous)
    {
        Releasing = previous.Releasing;
        ReleaseEnd = previous.End;
        AllowReleaseGrowth = previous.AllowGrowth;
    }

    internal VmArrayStorage(VmArrayElementType type, uint length = 0, NativeAllocationTracker? allocations = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Kind == VmArrayElementKind.Object && (type.Create is null || type.Assign is null || type.Release is null) ||
            type.Kind == VmArrayElementKind.Handle && (type.AddRef is null || type.Release is null))
            throw new ArgumentException("Object array subtype requires ownership callbacks", nameof(type));
        this.type = type;
        size = type.SlotSize;
        this.allocations = allocations;
        header = (Header*)NativeMemory.AllocZeroed((nuint)sizeof(Header));
        if (header == null) throw new OutOfMemoryException("Out of memory");
        allocations?.Allocated((nuint)sizeof(Header));
        try { Resize(length); }
        catch { Dispose(); throw; }
    }

    private Header* CheckedHeader() => header != null ? header : throw new ObjectDisposedException(nameof(VmArrayStorage));
    private void CheckSize(uint count)
    {
        // sizeof(SArrayBuffer)-1 in the native implementation is 11 on x64.
        if (count > (uint.MaxValue - 11u) / (uint)Size)
            throw new InvalidOperationException("Too large array size");
    }
    private byte* Slot(uint index) => header->Data + (nuint)index * (uint)Size;
    internal nint SlotAddress(uint index)
    {
        if (index >= Length) throw new IndexOutOfRangeException("Index out of bounds");
        return (nint)Slot(index);
    }
    internal bool Contains(nuint address, nuint bytes)
    {
        Header* h = CheckedHeader();
        nuint start = (nuint)h->Data, size = (nuint)h->Length * (uint)Size;
        return h->Data != null && address >= start && bytes <= size && address - start <= size - bytes;
    }
    internal void AppendAdopt(nint value)
    {
        Header* h = CheckedHeader();
        if (type.Kind is not (VmArrayElementKind.Object or VmArrayElementKind.Handle))
            throw new InvalidOperationException("Only object slots can adopt ownership.");
        if (h->Length == uint.MaxValue) throw new InvalidOperationException("Too large array size");
        Reserve(h->Length + 1);
        Unsafe.WriteUnaligned(Slot(h->Length), value);
        h->Length++;
    }
    // Reserve empty slots before scheduling VM-side object construction. Zero
    // slots are safe to release if a constructor fails part way through.
    internal void InsertEmpty(uint index, uint count)
    {
        Header* h = CheckedHeader();
        if (index > h->Length) throw new IndexOutOfRangeException("Index out of bounds");
        if (count == 0) return;
        ulong total = (ulong)h->Length + count;
        if (total > uint.MaxValue) throw new InvalidOperationException("Too large array size");
        Reserve((uint)total);
        Move(Slot(index + count), Slot(index), (nuint)(h->Length - index) * (uint)Size);
        NativeMemory.Clear(Slot(index), (nuint)count * (uint)Size);
        h->Length = (uint)total;
    }
    internal void AdoptAt(uint index, nint value)
    {
        byte* slot = (byte*)SlotAddress(index);
        if (Unsafe.ReadUnaligned<nint>(slot) != 0) throw new InvalidOperationException("Array slot is already initialized.");
        Unsafe.WriteUnaligned(slot, value);
    }
    internal nint ReferenceAt(uint index)
    {
        if (type.Kind is not (VmArrayElementKind.Object or VmArrayElementKind.Handle))
            throw new InvalidOperationException("Not an object array.");
        return Unsafe.ReadUnaligned<nint>((void*)SlotAddress(index));
    }
    internal nint TakeReference(uint index)
    {
        byte* slot = (byte*)SlotAddress(index);
        nint value = Unsafe.ReadUnaligned<nint>(slot);
        Unsafe.WriteUnaligned(slot, (nint)0);
        return value;
    }
    // Publish the replacement before releasing the old reference, as CopyBuffer
    // does. The caller owns the retained replacement and must release the result.
    internal nint ExchangeReference(uint index, nint value)
    {
        if (type.Kind != VmArrayElementKind.Handle) throw new InvalidOperationException("Not a handle array.");
        byte* slot = (byte*)SlotAddress(index);
        nint previous = Unsafe.ReadUnaligned<nint>(slot);
        Unsafe.WriteUnaligned(slot, value);
        return previous;
    }
    private static void Move(byte* destination, byte* source, nuint bytes)
    {
        if (destination > source && destination < source + bytes)
            for (nuint i = bytes; i != 0;) { --i; destination[i] = source[i]; }
        else
            for (nuint i = 0; i < bytes; i++) destination[i] = source[i];
    }
    internal nint At(uint index)
    {
        Header* h = CheckedHeader();
        if (index >= h->Length) throw new IndexOutOfRangeException("Index out of bounds");
        byte* slot = Slot(index);
        return type.Kind == VmArrayElementKind.Object ? Unsafe.ReadUnaligned<nint>(slot) : (nint)slot;
    }
    internal void Reserve(uint capacity)
    {
        Header* h = CheckedHeader();
        if (capacity <= h->Capacity) return;
        CheckSize(capacity);
        byte* data = (byte*)NativeMemory.Alloc((nuint)capacity * (uint)Size);
        if (data == null) throw new OutOfMemoryException("Out of memory");
        allocations?.Allocated((nuint)capacity * (uint)Size);
        if (h->Length != 0) Buffer.MemoryCopy(h->Data, data, (long)capacity * Size, (long)h->Length * Size);
        if (h->Data != null) allocations?.Freed((nuint)h->Capacity * (uint)Size);
        NativeMemory.Free(h->Data);
        h->Data = data;
        h->Capacity = capacity;
    }
    private void Construct(byte* slot)
    {
        NativeMemory.Clear(slot, (nuint)Size);
        if (type.Kind == VmArrayElementKind.Object)
        {
            if (type.ArrayValue)
                throw new InvalidOperationException("Nested array construction requires a VM continuation.");
            nint value = type.Create!();
            if (value == 0) throw new InvalidOperationException("Object construction failed");
            Unsafe.WriteUnaligned(slot, value);
        }
    }
    private void Destroy(byte* slot)
    {
        if (type.Kind is VmArrayElementKind.Object or VmArrayElementKind.Handle)
        {
            nint value = Unsafe.ReadUnaligned<nint>(slot);
            Unsafe.WriteUnaligned(slot, (nint)0);
            if (value != 0) type.Release!(value);
        }
    }
    internal void Resize(uint length)
    {
        Header* h = CheckedHeader();
        CheckSize(length);
        if (length < h->Length) { RemoveRange(length, h->Length - length); return; }
        Reserve(length);
        if (type.Kind != VmArrayElementKind.Object)
        {
            // Primitive and handle slots are constructed by zeroing alone.
            if (length > h->Length) NativeMemory.Clear(Slot(h->Length), (nuint)(length - h->Length) * (uint)Size);
            h->Length = length;
            return;
        }
        while (h->Length < length)
        {
            Construct(Slot(h->Length));
            h->Length++;
        }
    }
    // value points to a primitive/handle slot, or to the object payload for an object value.
    internal void Set(uint index, nint value)
    {
        byte* destination = (byte*)At(index);
        if (value == 0) throw new ArgumentNullException(nameof(value));
        if (type.Kind == VmArrayElementKind.Object) type.Assign!((nint)destination, value);
        else if (type.Kind == VmArrayElementKind.Handle)
        {
            nint next = Unsafe.ReadUnaligned<nint>((void*)value);
            nint previous = Unsafe.ReadUnaligned<nint>(destination);
            if (next != 0) type.AddRef!(next);
            Unsafe.WriteUnaligned(destination, next);
            if (previous != 0) type.Release!(previous);
        }
        else Buffer.MemoryCopy((void*)value, destination, Size, Size);
    }
    internal void Insert(uint index, nint value)
    {
        Header* h = CheckedHeader();
        if (index > h->Length) throw new IndexOutOfRangeException("Index out of bounds");
        if (value == 0) throw new ArgumentNullException(nameof(value));
        if (h->Length == uint.MaxValue) throw new InvalidOperationException("Too large array size");
        CheckSize(h->Length + 1);
        // Capture a primitive or handle before Reserve/shift invalidates an aliased slot.
        byte* saved = stackalloc byte[8];
        nint retained = 0;
        if (type.Kind != VmArrayElementKind.Object)
        {
            Buffer.MemoryCopy((void*)value, saved, 8, Size);
            value = (nint)saved;
            if (type.Kind == VmArrayElementKind.Handle)
            {
                retained = Unsafe.ReadUnaligned<nint>(saved);
                if (retained != 0) type.AddRef!(retained);
            }
        }
        try
        {
            // Construct separately so a throwing factory cannot corrupt existing slots.
            byte* fresh = stackalloc byte[8];
            Construct(fresh);
            try
            {
                Reserve(h->Length + 1);
                Move(Slot(index + 1), Slot(index), (nuint)(h->Length - index) * (uint)Size);
                Buffer.MemoryCopy(fresh, Slot(index), Size, Size);
                h->Length++;
            }
            catch { Destroy(fresh); throw; }
            try { Set(index, value); }
            catch { RemoveAt(index); throw; }
        }
        finally { if (retained != 0) type.Release!(retained); }
    }
    internal void RemoveAt(uint index)
    {
        if (index >= Length) throw new IndexOutOfRangeException("Index out of bounds");
        RemoveRange(index, 1);
    }
    internal void RemoveRange(uint start, uint count)
    {
        Header* h = CheckedHeader();
        if (count == 0) return;
        if (start > h->Length) throw new IndexOutOfRangeException("Index out of bounds");
        count = Math.Min(count, h->Length - start);
        for (uint i = start; i < start + count; i++) Destroy(Slot(i));
        Move(Slot(start), Slot(start + count), (nuint)(h->Length - start - count) * (uint)Size);
        h->Length -= count;
    }
    internal void Swap(uint first, uint second)
    {
        Header* h = CheckedHeader();
        if (first >= h->Length || second >= h->Length) throw new IndexOutOfRangeException("Index out of bounds");
        if (first == second) return;
        byte* tmp = stackalloc byte[8];
        Buffer.MemoryCopy(Slot(first), tmp, 8, Size);
        Buffer.MemoryCopy(Slot(second), Slot(first), Size, Size);
        Buffer.MemoryCopy(tmp, Slot(second), Size, Size);
    }
    internal void Reverse()
    {
        Header* h = CheckedHeader();
        byte* tmp = stackalloc byte[8];
        for (uint i = 0; i < h->Length / 2; i++)
        {
            byte* a = Slot(i); byte* b = Slot(h->Length - i - 1);
            Buffer.MemoryCopy(a, tmp, 8, Size); Buffer.MemoryCopy(b, a, Size, Size); Buffer.MemoryCopy(tmp, b, Size, Size);
        }
    }
    private bool Less(byte* a, byte* b) => type.Kind switch
    {
        VmArrayElementKind.Bool or VmArrayElementKind.UInt8 => *a < *b,
        VmArrayElementKind.Int8 => *(sbyte*)a < *(sbyte*)b,
        VmArrayElementKind.Int16 => Unsafe.ReadUnaligned<short>(a) < Unsafe.ReadUnaligned<short>(b),
        VmArrayElementKind.UInt16 => Unsafe.ReadUnaligned<ushort>(a) < Unsafe.ReadUnaligned<ushort>(b),
        VmArrayElementKind.Int32 => Unsafe.ReadUnaligned<int>(a) < Unsafe.ReadUnaligned<int>(b),
        VmArrayElementKind.UInt32 => Unsafe.ReadUnaligned<uint>(a) < Unsafe.ReadUnaligned<uint>(b),
        VmArrayElementKind.Int64 => Unsafe.ReadUnaligned<long>(a) < Unsafe.ReadUnaligned<long>(b),
        VmArrayElementKind.UInt64 => Unsafe.ReadUnaligned<ulong>(a) < Unsafe.ReadUnaligned<ulong>(b),
        VmArrayElementKind.Float => Unsafe.ReadUnaligned<float>(a) < Unsafe.ReadUnaligned<float>(b),
        VmArrayElementKind.Double => Unsafe.ReadUnaligned<double>(a) < Unsafe.ReadUnaligned<double>(b),
        VmArrayElementKind.Object when type.Compare is not null => type.Compare(Unsafe.ReadUnaligned<nint>(a), Unsafe.ReadUnaligned<nint>(b)) < 0,
        _ => throw new InvalidOperationException("Object comparison requires a VM continuation")
    };
    internal void Sort(uint start, uint count, bool ascending = true)
    {
        Header* h = CheckedHeader();
        if (type.Kind is VmArrayElementKind.Handle || type.Kind == VmArrayElementKind.Object && type.Compare is null)
            throw new InvalidOperationException("Object comparison requires a VM continuation");
        if (count < 2) return;
        if (start >= h->Length || count > h->Length - start) throw new IndexOutOfRangeException("Index out of bounds");
        byte* tmp = stackalloc byte[8];
        for (uint i = start + 1; i < start + count; i++)
        {
            Buffer.MemoryCopy(Slot(i), tmp, 8, Size);
            uint j = i;
            while (j > start && (ascending ? Less(tmp, Slot(j - 1)) : Less(Slot(j - 1), tmp)))
            { Buffer.MemoryCopy(Slot(j - 1), Slot(j), Size, Size); j--; }
            Buffer.MemoryCopy(tmp, Slot(j), Size, Size);
        }
    }
    internal int Find(nint value, uint start = 0)
    {
        Header* h = CheckedHeader();
        if (type.Kind is VmArrayElementKind.Handle || type.Kind == VmArrayElementKind.Object && type.Compare is null)
            throw new InvalidOperationException("Object comparison requires a VM continuation");
        if (value == 0) throw new ArgumentNullException(nameof(value));
        for (uint i = start; i < h->Length; i++)
        {
            byte* a = Slot(i); byte* b = (byte*)value;
            if (type.Kind == VmArrayElementKind.Object)
            {
                if (type.Compare!(Unsafe.ReadUnaligned<nint>(a), value) == 0) return checked((int)i);
                continue;
            }
            // Native float equality treats NaN as unequal and signed zero as equal.
            bool equal = type.Kind switch
            {
                VmArrayElementKind.Float => Unsafe.ReadUnaligned<float>(a) == Unsafe.ReadUnaligned<float>(b),
                VmArrayElementKind.Double => Unsafe.ReadUnaligned<double>(a) == Unsafe.ReadUnaligned<double>(b),
                _ => new ReadOnlySpan<byte>(a, Size).SequenceEqual(new ReadOnlySpan<byte>(b, Size))
            };
            if (equal) return checked((int)i);
        }
        return -1;
    }
    internal int FindByRef(nint value, uint start = 0)
    {
        Header* h = CheckedHeader();
        if (type.Kind == VmArrayElementKind.Handle && value == 0) throw new ArgumentNullException(nameof(value));
        nint target = type.Kind == VmArrayElementKind.Handle ? Unsafe.ReadUnaligned<nint>((void*)value) : value;
        for (uint i = start; i < h->Length; i++)
        {
            nint candidate = type.Kind == VmArrayElementKind.Handle ? Unsafe.ReadUnaligned<nint>(Slot(i)) : At(i);
            if (candidate == target) return checked((int)i);
        }
        return -1;
    }
    public void Dispose()
    {
        Header* h = header;
        if (h == null) return;
        if (type.Kind is VmArrayElementKind.Object or VmArrayElementKind.Handle)
            for (uint i = 0; i < h->Length; i++) Destroy(Slot(i));
        if (h->Data != null) allocations?.Freed((nuint)h->Capacity * (uint)Size);
        allocations?.Freed((nuint)sizeof(Header));
        NativeMemory.Free(h->Data);
        NativeMemory.Free(h);
        header = null;
    }
}
