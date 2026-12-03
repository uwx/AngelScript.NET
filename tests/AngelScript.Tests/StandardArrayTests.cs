using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.StandardLibrary;
using AngelScript.Memory;

namespace AngelScript.Tests;

public sealed unsafe class StandardArrayTests
{
    private static int Read(VmArrayStorage a, uint i) => Unsafe.ReadUnaligned<int>((void*)a.At(i));
    private static void Set(VmArrayStorage a, uint i, int value) => a.Set(i, (nint)(&value));
    private static void Insert(VmArrayStorage a, uint i, int value) => a.Insert(i, (nint)(&value));

    [Fact]
    public void ArrayStorageAccountingBalancesGrowthAndRelease()
    {
        var allocations = new NativeAllocationTracker();
        using var heap = new VmArrayOperations(allocations);
        nint handle = heap.Create(new(4, VmArrayElementKind.Int32), 2);
        Assert.True(allocations.LiveBytes > 8);
        heap.Reserve(handle, 20);
        Assert.True(allocations.TotalFreedBytes > 0);
        int first = 1, second = 2;
        heap.Insert(handle, 0, (nint)(&first));
        heap.Insert(handle, 1, (nint)(&second));
        ulong before = allocations.TotalAllocatedBytes;
        heap.InsertArray(handle, 1, handle);
        Assert.True(allocations.TotalAllocatedBytes > before);
        heap.Release(handle);
        Assert.Equal(0UL, allocations.LiveBytes);
        Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Fact]
    public void SelfInsertionReleasesSnapshotWhenElementRetainFails()
    {
        var allocations = new NativeAllocationTracker();
        bool fail = false;
        int references = 1;
        void AddRef(nint _) { if (fail) throw new InvalidOperationException("retain failed"); references++; }
        void Release(nint _) => references--;
        using var heap = new VmArrayOperations(allocations);
        nint array = heap.Create(new(3, VmArrayElementKind.Handle, AddRef: AddRef, Release: Release));
        nint value = 123;
        heap.Insert(array, 0, (nint)(&value));
        heap.Reserve(array, 4);
        ulong live = allocations.LiveBytes;
        fail = true;
        Assert.Throws<InvalidOperationException>(() => heap.InsertArray(array, 0, array));
        Assert.Equal(live, allocations.LiveBytes);
        Assert.Equal(2, references);
        heap.Release(array);
        Assert.Equal(1, references);
        Assert.Equal(0UL, allocations.LiveBytes);
        Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Fact]
    public void PrimitiveStorageSupportsAliasingGrowthRangesAndSort()
    {
        using var a = new VmArrayStorage(new(1, VmArrayElementKind.Int32), 3);
        nint identity = a.Address;
        Set(a, 0, 3); Set(a, 1, 1); Set(a, 2, 2);
        a.Insert(1, a.At(2)); // source is in the old buffer
        Assert.Equal(identity, a.Address);
        Assert.Equal(new[] { 3, 2, 1, 2 }, Enumerable.Range(0, 4).Select(i => Read(a, (uint)i)));
        a.Sort(0, a.Length);
        Assert.Equal(new[] { 1, 2, 2, 3 }, Enumerable.Range(0, 4).Select(i => Read(a, (uint)i)));
        a.Sort(1, 2, ascending: false);
        Assert.Equal(new[] { 1, 2, 2, 3 }, Enumerable.Range(0, 4).Select(i => Read(a, (uint)i)));
        a.Sort(0, 4, ascending: false);
        Assert.Equal(new[] { 3, 2, 2, 1 }, Enumerable.Range(0, 4).Select(i => Read(a, (uint)i)));
        a.Sort(0, 4);
        int needle = 2;
        Assert.Equal(1, a.Find((nint)(&needle)));
        Assert.Equal(2, a.FindByRef(a.At(2)));
        a.Reverse();
        a.RemoveRange(1, uint.MaxValue);
        Assert.Equal(1u, a.Length);
        Assert.Equal(3, Read(a, 0));
        a.Resize(3);
        Assert.Equal(0, Read(a, 2));
        Assert.Throws<IndexOutOfRangeException>(() => a.At(3));
        Assert.Throws<InvalidOperationException>(() => a.Reserve(uint.MaxValue));
        a.RemoveRange(uint.MaxValue, 0);
    }

    [Fact]
    public void PrimitiveSequenceMatchesNativeArray()
    {
        using var values = new VmArrayStorage(new(1, VmArrayElementKind.Int32), 3);
        Set(values, 0, 3); Set(values, 1, 1); Set(values, 2, 2);
        Insert(values, 1, 4);
        values.Sort(0, values.Length);
        values.RemoveAt(1);
        values.Reverse();
        int managed = Read(values, 0) * 100 + Read(values, 1) * 10 + Read(values, 2);
        const string source = "int run() { array<int> a={3,1,2}; a.insertAt(1,4); a.sortAsc(); a.removeAt(1); a.reverse(); return a[0]*100+a[1]*10+a[2]; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), managed);
    }

    [Fact]
    public void FloatingSearchUsesNumericEquality()
    {
        using var a = new VmArrayStorage(new(2, VmArrayElementKind.Float), 2);
        float negativeZero = -0f, nan = float.NaN, zero = 0f;
        a.Set(0, (nint)(&negativeZero)); a.Set(1, (nint)(&nan));
        Assert.Equal(0, a.Find((nint)(&zero)));
        Assert.Equal(-1, a.Find((nint)(&nan)));
    }

    [Fact]
    public void HandlesRetainAndReleaseExactlyOnceAndFindByIdentity()
    {
        var refs = new Dictionary<nint, int> { [(nint)11] = 1, [(nint)22] = 1 };
        void Add(nint p) => refs[p]++;
        void Release(nint p) => refs[p]--;
        using (var a = new VmArrayStorage(new(3, VmArrayElementKind.Handle, AddRef: Add, Release: Release), 2))
        {
            nint first = 11, second = 22;
            a.Set(0, (nint)(&first)); a.Set(1, (nint)(&second));
            a.Set(0, a.At(0));
            a.Insert(1, a.At(0));
            Assert.Equal(3, refs[first]);
            Assert.Equal(2, refs[second]);
            Assert.Equal(0, a.FindByRef((nint)(&first)));
            a.RemoveAt(0);
            Assert.Equal(2, refs[first]);
            a.Reverse();
            Assert.Throws<InvalidOperationException>(() => a.Sort(0, 2));
        }
        Assert.Equal(1, refs[(nint)11]);
        Assert.Equal(1, refs[(nint)22]);
    }

    [Fact]
    public void HandleArraysCompareIdenticalAndNullReferencesWithoutComparator()
    {
        int references = 1;
        var type = new VmArrayElementType(3, VmArrayElementKind.Handle,
            AddRef: _ => references++, Release: _ => references--);
        using (var arrays = new VmArrayOperations())
        {
            nint left = arrays.Create(type, 2), right = arrays.Create(type, 2);
            nint value = 11;
            arrays.GetSortStorage(left).Set(0, (nint)(&value));
            arrays.GetSortStorage(right).Set(0, (nint)(&value));
            Assert.True(arrays.Equals(left, right));
            Assert.Equal(3, references);
            arrays.Release(left);
            arrays.Release(right);
        }
        Assert.Equal(1, references);

        const string source = "class C {} int run() { C@ c = C(); array<C@> a = {c, null}; array<C@> b = {c, null}; return a == b ? 1 : 0; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(1u, (uint)native.Value);
    }

    [Fact]
    public void ObjectValuesAreIndividuallyAllocatedAndConstructedAndReleased()
    {
        var live = new HashSet<nint>();
        nint Create()
        {
            nint p = (nint)NativeMemory.AllocZeroed(4);
            live.Add(p);
            return p;
        }
        void Assign(nint to, nint from) => Unsafe.WriteUnaligned((void*)to, Unsafe.ReadUnaligned<int>((void*)from));
        void Release(nint p) { Assert.True(live.Remove(p)); NativeMemory.Free((void*)p); }
        using (var a = new VmArrayStorage(new(4, VmArrayElementKind.Object, Create, Assign, Release: Release), 2))
        {
            nint objectAddress = a.At(0);
            int value = 42;
            a.Set(0, (nint)(&value));
            a.Reserve(20);
            Assert.Equal(objectAddress, a.At(0));
            a.Insert(1, objectAddress);
            Assert.NotEqual(objectAddress, a.At(1));
            Assert.Equal(42, Unsafe.ReadUnaligned<int>((void*)a.At(1)));
            Assert.Equal(3, live.Count);
            a.Resize(1);
            Assert.Single(live);
        }
        Assert.Empty(live);
    }

    [Fact]
    public void FailedObjectConstructionReleasesAlreadyConstructedValues()
    {
        int created = 0, released = 0;
        nint Create() => ++created == 3 ? throw new InvalidOperationException("factory failed") : (nint)created;
        void Release(nint _) => released++;
        var type = new VmArrayElementType(5, VmArrayElementKind.Object, Create, (_, _) => { }, Release: Release);
        Assert.Throws<InvalidOperationException>(() => new VmArrayStorage(type, 5));
        Assert.Equal(2, released);
    }
}
