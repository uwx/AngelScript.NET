using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.Memory;

namespace AngelScript.StandardLibrary;

// Engine-owned, thread-confined arrays use stable headers and movable element buffers.
// Index references remain valid until an operation shifts or reallocates the buffer.
internal sealed unsafe class VmArrayOperations : IDisposable
{
    internal enum Operation
    {
        Factory, FactoryLength, FactoryValue, ListFactory, AddRef, Release, Index,
        Assign, Insert, InsertArray, InsertLast, RemoveAt, RemoveLast, RemoveRange,
        Length, Reserve, Resize, SortAsc, SortAscRange, SortDesc, SortDescRange, SortCallback,
        Reverse, Find, FindFrom, FindByRef, FindByRefFrom, Equals, Empty,
        ForBegin, ForEnd, ForNext, ForValueIndex, GetRefCount, SetGcFlag, GetGcFlag, EnumRefs, ReleaseRefs,
        TemplateCallback
    }

    private static readonly Dictionary<ulong, Operation> operations = CreateOperations();

    private static Dictionary<ulong, Operation> CreateOperations()
    {
        var result = new Dictionary<ulong, Operation>();
        void Add(string declaration, Operation operation)
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte b in Encoding.UTF8.GetBytes("asnet-addon-v1/2/" + declaration))
                hash = unchecked((hash ^ b) * 1099511628211UL);
            result.Add(hash, operation);
        }
        foreach (string array in new[] { "T[]", "array<T>" })
        {
            Add($"{array}@ array(int&in)", Operation.Factory);
            Add($"{array}@ array(int&in, uint)", Operation.FactoryLength);
            Add($"{array}@ array(int&in, uint, const T&in)", Operation.FactoryValue);
            Add($"{array}@ $list(int&in, int&in) {{ repeat T }}", Operation.ListFactory);
            Add($"void {array}::$beh5()", Operation.AddRef);
            Add($"void {array}::$beh6()", Operation.Release);
            Add($"bool {array}::$beh8(int&in, bool&out)", Operation.TemplateCallback);
            Add($"int {array}::$beh9()", Operation.GetRefCount);
            Add($"void {array}::$beh10()", Operation.SetGcFlag);
            Add($"bool {array}::$beh11()", Operation.GetGcFlag);
            Add($"void {array}::$beh12(int&in)", Operation.EnumRefs);
            Add($"void {array}::$beh13(int&in)", Operation.ReleaseRefs);
            Add($"T& {array}::opIndex(uint)", Operation.Index);
            Add($"const T& {array}::opIndex(uint) const", Operation.Index);
            Add($"{array}& {array}::opAssign(const {array}&in)", Operation.Assign);
            Add($"void {array}::insertAt(uint, const T&in)", Operation.Insert);
            Add($"void {array}::insertAt(uint, const {array}&inout)", Operation.InsertArray);
            Add($"void {array}::insertLast(const T&in)", Operation.InsertLast);
            Add($"void {array}::removeAt(uint)", Operation.RemoveAt);
            Add($"void {array}::removeLast()", Operation.RemoveLast);
            Add($"void {array}::removeRange(uint, uint)", Operation.RemoveRange);
            Add($"uint {array}::length() const", Operation.Length);
            Add($"void {array}::reserve(uint)", Operation.Reserve);
            Add($"void {array}::resize(uint)", Operation.Resize);
            Add($"void {array}::sortAsc()", Operation.SortAsc);
            Add($"void {array}::sortAsc(uint, uint)", Operation.SortAscRange);
            Add($"void {array}::sortDesc()", Operation.SortDesc);
            Add($"void {array}::sortDesc(uint, uint)", Operation.SortDescRange);
            Add($"void {array}::sort({array}::less&in, uint = 0, uint = uint(-1))", Operation.SortCallback);
            Add($"void {array}::reverse()", Operation.Reverse);
            Add($"int {array}::find(const T&in) const", Operation.Find);
            Add($"int {array}::find(uint, const T&in) const", Operation.FindFrom);
            Add($"int {array}::findByRef(const T&in) const", Operation.FindByRef);
            Add($"int {array}::findByRef(uint, const T&in) const", Operation.FindByRefFrom);
            Add($"bool {array}::opEquals(const {array}&in) const", Operation.Equals);
            Add($"bool {array}::isEmpty() const", Operation.Empty);
            Add($"uint {array}::opForBegin() const", Operation.ForBegin);
            Add($"bool {array}::opForEnd(uint) const", Operation.ForEnd);
            Add($"uint {array}::opForNext(uint) const", Operation.ForNext);
            Add($"const T& {array}::opForValue0(uint) const", Operation.Index);
            Add($"uint {array}::opForValue1(uint) const", Operation.ForValueIndex);
        }
        return result;
    }

    internal static bool Supports(ulong id) => operations.ContainsKey(id);
    internal static bool TryGetOperation(ulong id, out Operation operation) => operations.TryGetValue(id, out operation);

    internal static bool IsFactory(ulong id) => operations.TryGetValue(id, out var operation) &&
        operation is Operation.Factory or Operation.FactoryLength or Operation.FactoryValue or Operation.ListFactory;

    // Image linking must recognize compiler metadata, even though the native
    // template callback runs only while the compiler validates an instantiation.
    internal static bool IsCompilerOnly(ulong id) => operations.TryGetValue(id, out Operation op) && op == Operation.TemplateCallback;

    internal static bool IsComparatorSort(ulong id) => operations.TryGetValue(id, out Operation op) && op == Operation.SortCallback;

    internal static bool TryGetDefaultSort(ulong id, out bool ascending, out bool range)
    {
        if (operations.TryGetValue(id, out var operation))
        {
            ascending = operation is Operation.SortAsc or Operation.SortAscRange;
            range = operation is Operation.SortAscRange or Operation.SortDescRange;
            return operation is Operation.SortAsc or Operation.SortAscRange or Operation.SortDesc or Operation.SortDescRange;
        }
        ascending = range = false;
        return false;
    }

    internal static bool TryGetFind(ulong id, out bool from)
    {
        if (operations.TryGetValue(id, out var operation))
        {
            from = operation == Operation.FindFrom;
            return operation is Operation.Find or Operation.FindFrom;
        }
        from = false;
        return false;
    }

    internal bool RequiresScriptComparison(nint handle)
    {
        var type = Get(handle).Type;
        return type.Kind == VmArrayElementKind.Handle || type.Kind == VmArrayElementKind.Object && type.Compare is null;
    }

    internal VmArrayStorage GetSortStorage(nint handle) => Get(handle).Storage;

    internal static VmArrayElementType ElementType(VmState state, nint typeCell, VmArrayOperations arrays, Utf8StringStorage? strings)
    {
        if (typeCell == 0) throw new InvalidDataException("Missing array type.");
        int dense = VmState.Read<int>((void*)typeCell);
        var type = state.Image.DenseTypes[dense]?.Image ?? throw new InvalidDataException("Invalid array type.");
        var element = ElementTypeCore(state, typeCell, arrays, strings);
        return (type.Flags & 4u) != 0 ? element with { CollectorHeap = state.Image.Heap } : element;
    }

    private static VmArrayElementType ElementTypeCore(VmState state, nint typeCell, VmArrayOperations arrays, Utf8StringStorage? strings)
    {
        if (typeCell == 0) throw new InvalidDataException("Missing array type.");
        int dense = VmState.Read<int>((void*)typeCell);
        var type = state.Image.DenseTypes[dense]?.Image ?? throw new InvalidDataException("Invalid array type.");
        if (type.Name != "array" || type.Namespace.Length != 0 || type.Subtypes.Length != 1)
            throw new InvalidDataException("Invalid array type.");
        int id = type.Subtypes[0].Id;
        VmArrayElementKind? kind = id switch
        {
            1 => VmArrayElementKind.Bool, 2 => VmArrayElementKind.Int8,
            3 => VmArrayElementKind.Int16, 4 => VmArrayElementKind.Int32,
            5 => VmArrayElementKind.Int64, 6 => VmArrayElementKind.UInt8,
            7 => VmArrayElementKind.UInt16, 8 => VmArrayElementKind.UInt32,
            9 => VmArrayElementKind.UInt64, 10 => VmArrayElementKind.Float,
            11 => VmArrayElementKind.Double, _ => null
        };
        if (kind is { } primitive) return new VmArrayElementType(id, primitive);
        int subtypeDense = VmState.Read<int>((void*)state.Image.GetTypeCell(id & ~0x60000000));
        var subtype = state.Image.DenseTypes[subtypeDense] ?? throw new InvalidDataException("Invalid array subtype.");
        if (subtype.Image.Category == 2) return new VmArrayElementType(id, VmArrayElementKind.Int32);
        bool handle = (id & 0x40000000) != 0 || (type.Subtypes[0].Flags & 4) != 0;
        if (subtype.Image.Name == "array" && subtype.Image.Namespace.Length == 0)
        {
            if (handle) return new VmArrayElementType(id, VmArrayElementKind.Handle,
                AddRef: arrays.AddRef, Release: arrays.Release, TransferList: true, TraceReferences: true);
            var element = ElementType(state, subtype.Cell, arrays, strings);
            return new VmArrayElementType(id, VmArrayElementKind.Object,
                Create: () => arrays.Create(element, deferCollector: true), Assign: arrays.Assign, Release: arrays.Release,
                TransferList: true, TraceReferences: true, ArrayValue: true);
        }
        if (handle)
        {
            var objectHeap = state.Image.Heap;
            if (subtype.Image.Category == 4 || subtype.Image.Id == -2)
                return new VmArrayElementType(id, VmArrayElementKind.Handle,
                    AddRef: value => { if (objectHeap.TryGetDelegate(value, out _, out _)) objectHeap.AddDelegateReference(value); },
                    Release: value => { if (objectHeap.TryGetDelegate(value, out _, out _)) arrays.pendingReleases.Enqueue((value, true)); },
                    TransferList: true, TraceReferences: true);
            if ((subtype.Image.Flags & 0x200000u) != 0)
                return new VmArrayElementType(id, VmArrayElementKind.Handle,
                    AddRef: objectHeap.AddReference,
                    Release: value => arrays.pendingReleases.Enqueue((value, false)),
                    TransferList: true, TraceReferences: true);
            throw new NotSupportedException($"Array handles to {subtype.Image.Name} require managed lifetime support.");
        }
        var heap = state.Image.Heap;
        if ((subtype.Image.Flags & 0x200000u) != 0)
            return new VmArrayElementType(id, VmArrayElementKind.Object,
                Create: () => throw new InvalidOperationException("Script object construction requires a VM continuation."),
                Assign: (_, _) => throw new InvalidOperationException("Script object assignment requires a VM continuation."),
                Release: value => arrays.pendingReleases.Enqueue((value, false)),
                TransferList: true, TraceReferences: true, ScriptValue: true);
        if (subtype.Image.Name == "string" && subtype.Image.Namespace.Length == 0)
        {
            var storage = strings ?? throw new InvalidOperationException("Standard string storage is not registered.");
            return new VmArrayElementType(id, VmArrayElementKind.Object,
                Create: () => heap.AllocateValue(subtype),
                Assign: (destination, source) => storage.Copy((void*)destination, (void*)source),
                Release: value => { storage.Destroy((void*)value); heap.FreePod(value); },
                Compare: (left, right) => storage.AsBytes((void*)left).SequenceCompareTo(storage.AsBytes((void*)right)),
                ListElementSize: subtype.Image.Size);
        }
        if ((subtype.Image.Flags & 0xau) == 0xau && subtype.Image.Behaviours[5] < 0)
            return new VmArrayElementType(id, VmArrayElementKind.Object,
                Create: () => heap.AllocatePod(subtype),
                Assign: (destination, source) => Buffer.MemoryCopy((void*)source, (void*)destination, subtype.Image.Size, subtype.Image.Size),
                Release: heap.FreePod, ListElementSize: subtype.Image.Size,
                HostValue: subtype.Image.Behaviours[3] >= 0);
        throw new NotSupportedException($"Array subtype {subtype.Image.Name} requires VM constructor and destructor continuations.");
    }

    internal static void Invoke(VmState state, LinkedFunction function, VmArrayOperations arrays, Utf8StringStorage? strings,
        bool deferFactoryCollector = false)
    {
        if (function.Image.System is not { Kind: 3 } system || !operations.TryGetValue(system.Id, out Operation op))
            throw new InvalidOperationException($"Invalid array operation: {function.Image.Declaration}.");
        if (op == Operation.TemplateCallback)
            throw new InvalidDataException($"Compiler-only array template callback cannot be executed: {function.Image.Declaration}.");
        uint* p = state.StackPointer;
        if (op is Operation.Factory or Operation.FactoryLength or Operation.FactoryValue or Operation.ListFactory)
        {
            var type = ElementType(state, VmState.Read<nint>(p), arrays, strings);
            p += 2;
            nint value;
            if (op == Operation.ListFactory)
            {
                byte* list = (byte*)VmState.Read<nint>(p);
                if (list == null) throw new InvalidOperationException("Null pointer access");
                uint count = VmState.Read<uint>(list);
                value = arrays.CreateListFromVm(type, count, list + 4, deferFactoryCollector);
            }
            else
                value = arrays.Create(type, op == Operation.Factory ? 0 : p[0],
                    op == Operation.FactoryValue && !deferFactoryCollector ? VmState.Read<nint>(p + 1) : 0, deferFactoryCollector);
            state.ObjectRegister = value;
            state.ObjectTypeId = 0;
            return;
        }
        nint receiver = VmState.Read<nint>(p);
        if (receiver == 0) throw new InvalidOperationException("Null pointer access");
        p += 2;
        switch (op)
        {
            case Operation.AddRef: arrays.AddRef(receiver); break;
            case Operation.Release: arrays.Release(receiver); break;
            case Operation.Index: state.ValueRegister = (ulong)(nuint)arrays.Index(receiver, p[0]); break;
            case Operation.Assign: arrays.Assign(receiver, VmState.Read<nint>(p)); state.ValueRegister = (ulong)(nuint)receiver; break;
            case Operation.Insert: arrays.Insert(receiver, p[0], VmState.Read<nint>(p + 1)); break;
            case Operation.InsertArray: arrays.InsertArray(receiver, p[0], VmState.Read<nint>(p + 1)); break;
            case Operation.InsertLast: arrays.InsertLast(receiver, VmState.Read<nint>(p)); break;
            case Operation.RemoveAt: arrays.RemoveAt(receiver, p[0]); break;
            case Operation.RemoveLast: arrays.RemoveLast(receiver); break;
            case Operation.RemoveRange: arrays.RemoveRange(receiver, p[0], p[1]); break;
            case Operation.Length: state.Low32 = arrays.Length(receiver); break;
            case Operation.Reserve: arrays.Reserve(receiver, p[0]); break;
            case Operation.Resize: arrays.Resize(receiver, p[0]); break;
            case Operation.SortAsc: arrays.Sort(receiver); break;
            case Operation.SortAscRange: arrays.Sort(receiver, p[0], p[1]); break;
            case Operation.SortDesc: arrays.Sort(receiver, false); break;
            case Operation.SortDescRange: arrays.Sort(receiver, p[0], p[1], false); break;
            case Operation.SortCallback: throw new InvalidOperationException("Array comparator sorting requires a VM continuation.");
            case Operation.Reverse: arrays.Reverse(receiver); break;
            case Operation.Find: state.Low32 = unchecked((uint)arrays.Find(receiver, VmState.Read<nint>(p))); break;
            case Operation.FindFrom: state.Low32 = unchecked((uint)arrays.Find(receiver, VmState.Read<nint>(p + 1), p[0])); break;
            case Operation.FindByRef: state.Low32 = unchecked((uint)arrays.FindByRef(receiver, VmState.Read<nint>(p))); break;
            case Operation.FindByRefFrom: state.Low32 = unchecked((uint)arrays.FindByRef(receiver, VmState.Read<nint>(p + 1), p[0])); break;
            case Operation.Equals: state.Low8 = (byte)(arrays.Equals(receiver, VmState.Read<nint>(p)) ? state.Image.Image.Abi.BoolTrue : 0); break;
            case Operation.Empty: state.Low8 = (byte)(arrays.IsEmpty(receiver) ? state.Image.Image.Abi.BoolTrue : 0); break;
            case Operation.ForBegin: state.Low32 = 0; break;
            case Operation.ForEnd: state.Low8 = (byte)(p[0] >= arrays.Length(receiver) ? state.Image.Image.Abi.BoolTrue : 0); break;
            case Operation.ForNext: state.Low32 = unchecked(p[0] + 1); break;
            case Operation.ForValueIndex: state.Low32 = p[0]; break;
            case Operation.GetRefCount: state.Low32 = arrays.Get(receiver).References; break;
            case Operation.SetGcFlag: arrays.Get(receiver).GcFlag = true; break;
            case Operation.GetGcFlag: state.Low8 = (byte)(arrays.Get(receiver).GcFlag ? state.Image.Image.Abi.BoolTrue : 0); break;
            // Primitive arrays contain no traced object edges.
            case Operation.EnumRefs: arrays.Get(receiver); break;
            case Operation.ReleaseRefs: arrays.Resize(receiver, 0); break;
        }
    }

    private sealed class Entry(VmArrayElementType type, VmArrayStorage storage)
    {
        internal readonly VmArrayElementType Type = type;
        internal readonly VmArrayStorage Storage = storage;
        internal uint References = 1;
        internal bool GcFlag, Destroying, CollectorOwned;
    }

    private readonly NativeAllocationTracker? Allocations;
    internal VmArrayOperations(NativeAllocationTracker? allocations = null) => Allocations = allocations;
    private readonly Dictionary<nint, Entry> entries = new();
    private readonly Queue<(nint Value, bool Function)> pendingReleases = new();
    internal bool HasPendingReleases => pendingReleases.Count != 0;
    internal bool TryTakePendingRelease(out (nint Value, bool Function) release) => pendingReleases.TryDequeue(out release);
    internal List<(nint Handle, uint References, VmArrayStorage Storage, bool CollectorOwned)> Snapshot()
    {
        var result = new List<(nint, uint, VmArrayStorage, bool)>(entries.Count);
        foreach (var pair in entries)
            result.Add((pair.Key, pair.Value.References, pair.Value.Storage, pair.Value.CollectorOwned));
        return result;
    }
    private bool disposed, disposing;

    private Entry Get(nint handle)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (handle == 0) throw new InvalidOperationException("Null pointer access");
        return entries.TryGetValue(handle, out Entry? entry) ? entry : throw new InvalidOperationException("Invalid array handle");
    }

    internal nint Create(VmArrayElementType type, uint length = 0, nint initialValue = 0, bool deferCollector = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(type);
        if (type.CollectorHeap != null && !deferCollector)
            throw new InvalidOperationException("GC array construction requires a VM registration continuation.");
        var storage = new VmArrayStorage(type, length, Allocations);
        try
        {
            if (initialValue != 0)
                for (uint i = 0; i < length; i++) storage.Set(i, initialValue);
            nint handle = storage.Address;
            var entry = new Entry(type, storage);
            entries.Add(handle, entry);
            return handle;
        }
        catch { storage.Dispose(); throw; }
    }

    internal bool NeedsCollectorRegistration(nint handle) =>
        Get(handle) is { CollectorOwned: false, Type.CollectorHeap: not null };

    internal uint GetGcReferenceCount(nint handle) => Get(handle).References;
    internal bool GetGcFlag(nint handle) => Get(handle).GcFlag;
    internal void SetGcFlag(nint handle) => Get(handle).GcFlag = true;
    internal VmArrayStorage GetGcStorage(nint handle) => Get(handle).Storage;
    internal void InitializeFactoryValue(nint handle, nint value)
    {
        if (value == 0) return;
        var storage = Get(handle).Storage;
        for (uint i = 0; i < storage.Length; ++i) storage.Set(i, value);
    }


    internal void CompleteVmConstruction(nint handle)
    {
        Entry entry = Get(handle);
        if (entry.CollectorOwned || entry.Type.CollectorHeap is not { } heap) return;
        if (entry.Destroying) throw new InvalidOperationException("Cannot register a destroying array.");
        uint references = checked(entry.References + 1);
        heap.RegisterGcNode(2, handle);
        entry.References = references;
        entry.CollectorOwned = true;
    }

    internal nint CreateList(VmArrayElementType type, uint count, ReadOnlySpan<byte> payload, bool deferCollector = false)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Kind is VmArrayElementKind.Object or VmArrayElementKind.Handle)
            throw new ArgumentException("Object list payloads require VM ownership transfer.", nameof(type));
        if ((ulong)count * (uint)type.SlotSize != (ulong)payload.Length)
            throw new ArgumentException("Invalid array list payload length", nameof(payload));
        nint handle = Create(type, count, deferCollector: deferCollector);
        try
        {
            if (!payload.IsEmpty)
            {
                fixed (byte* source = payload)
                    Buffer.MemoryCopy(source, (void*)Get(handle).Storage.At(0), payload.Length, payload.Length);
            }
            return handle;
        }
        catch { Release(handle); throw; }
    }

    private nint CreateListFromVm(VmArrayElementType type, uint count, byte* payload, bool deferCollector)
    {
        if (type.Kind is not (VmArrayElementKind.Object or VmArrayElementKind.Handle))
        {
            int length = checked((int)((ulong)count * (uint)type.SlotSize));
            return CreateList(type, count, new ReadOnlySpan<byte>(payload, length), deferCollector);
        }
        if (type.TransferList)
        {
            nint transferred = Create(type, deferCollector: deferCollector);
            try
            {
                var storage = Get(transferred).Storage;
                storage.Reserve(count);
                for (uint i = 0; i < count; i++)
                {
                    byte* slot = payload + (nuint)i * (uint)IntPtr.Size;
                    nint value = Unsafe.ReadUnaligned<nint>(slot);
                    storage.AppendAdopt(value);
                    Unsafe.WriteUnaligned(slot, (nint)0);
                }
                return transferred;
            }
            catch { Release(transferred); throw; }
        }
        if (type.ListElementSize <= 0) throw new InvalidDataException("Missing array list subtype size.");
        nint handle = Create(type, count, deferCollector: deferCollector);
        try
        {
            var storage = Get(handle).Storage;
            for (uint i = 0; i < count; i++)
                storage.Set(i, (nint)(payload + (nuint)i * (uint)type.ListElementSize));
            return handle;
        }
        catch { Release(handle); throw; }
    }

    internal bool Contains(nuint address, nuint bytes)
    {
        foreach (var entry in entries.Values)
            if (entry.Storage.Contains(address, bytes)) return true;
        return false;
    }

    internal void AddRef(nint handle)
    {
        Entry entry = Get(handle);
        if (entry.Destroying) throw new InvalidOperationException("Cannot retain an array while it is being destroyed.");
        entry.GcFlag = false;
        entry.References = checked(entry.References + 1);
    }

    internal void Release(nint handle)
    {
        if (disposing && !entries.ContainsKey(handle)) return;
        Entry entry = Get(handle);
        if (entry.Destroying) throw new InvalidOperationException("Cannot release an array while it is being destroyed.");
        if (entry.Storage.Releasing && entry.References == 1)
            throw new InvalidOperationException("Cannot destroy an array during element destruction.");
        entry.GcFlag = false;
        if (--entry.References != 0) return;
        if (entry.CollectorOwned) entry.Type.CollectorHeap!.ForgetGcNode(handle);
        entries.Remove(handle);
        entry.Storage.Dispose();
    }

    // Transfer the final reference to the VM so element destructors can run
    // one at a time on explicit frames instead of being queued in bulk.
    internal VmArrayStorage? DetachForVmRelease(nint handle)
    {
        Entry entry = Get(handle);
        if (entry.Destroying) throw new InvalidOperationException("Cannot release an array while it is being destroyed.");
        // A destructor may temporarily retain and release the array being
        // resized or cleared. Only destroying its final reference while its
        // buffer is already being traversed would invalidate that traversal.
        if (entry.Storage.Releasing && entry.References == 1)
            throw new InvalidOperationException("Cannot destroy an array during element destruction.");
        entry.GcFlag = false;
        if (--entry.References != 0) return null;
        entry.Destroying = true;
        return entry.Storage;
    }

    internal bool CanSweepCollectorReference(nint handle) =>
        entries.TryGetValue(handle, out var entry) && entry.CollectorOwned && entry.References == 1 &&
        !entry.Destroying && !entry.Storage.Releasing;

    internal VmArrayStorage? DetachForVmCollectorRelease(nint handle)
    {
        Entry entry = Get(handle);
        if (!entry.CollectorOwned) throw new InvalidOperationException("Invalid array collector reference state.");
        var storage = DetachForVmRelease(handle);
        entry.Type.CollectorHeap!.ForgetGcNode(handle);
        entry.CollectorOwned = false;
        return storage;
    }

    internal void FinishVmRelease(nint handle, VmArrayStorage storage)
    {
        Entry entry = Get(handle);
        if (!entry.Destroying || !ReferenceEquals(entry.Storage, storage))
            throw new InvalidOperationException("Invalid array release continuation.");
        entries.Remove(handle);
        storage.Dispose();
    }

    internal void CheckReentrantAccess(ulong id, uint* args)
    {
        if (!operations.TryGetValue(id, out var op) || op is not (
            Operation.Assign or Operation.Insert or Operation.InsertArray or Operation.InsertLast or
            Operation.RemoveAt or Operation.RemoveLast or Operation.RemoveRange or Operation.Reserve or
            Operation.Resize or Operation.SortAsc or Operation.SortAscRange or Operation.SortDesc or
            Operation.SortDescRange or Operation.SortCallback or Operation.Reverse or Operation.ReleaseRefs))
            return;
        nint receiver = VmState.Read<nint>(args);
        var storage = Get(receiver).Storage;
        if (storage.Constructing)
            throw new InvalidOperationException("Cannot structurally modify an array during element construction.");
        if (!storage.Releasing) return;
        // Mutations beyond the protected range are safe only without a buffer
        // relocation. Native Destruct keeps raw iterators into that buffer.
        if (op == Operation.Resize && args[2] == storage.Length ||
            op == Operation.Reserve && args[2] <= storage.Capacity ||
            op == Operation.Assign && VmState.Read<nint>(args + 2) == receiver ||
            op == Operation.RemoveRange && args[3] == 0 ||
            op == Operation.Reverse && storage.Length < 2 ||
            // These sort calls never touch a slot or invoke a comparator. Let
            // the normal sort path still validate subtype comparison support.
            (op is Operation.SortAsc or Operation.SortDesc) && storage.Length < 2 ||
            (op is Operation.SortAscRange or Operation.SortDescRange) && args[3] < 2 ||
            op == Operation.SortCallback && args[5] < 2 ||
            storage.AllowReleaseGrowth && (
                op == Operation.Resize && args[2] >= storage.ReleaseEnd && args[2] <= storage.Capacity ||
                op == Operation.Insert && args[2] >= storage.ReleaseEnd && storage.Length < storage.Capacity ||
                op == Operation.InsertLast && storage.Length < storage.Capacity ||
                op == Operation.RemoveAt && args[2] >= storage.ReleaseEnd ||
                op == Operation.RemoveLast && storage.Length > storage.ReleaseEnd ||
                op == Operation.RemoveRange && args[2] >= storage.ReleaseEnd))
            return;
        throw new InvalidOperationException("Cannot structurally modify an array during element destruction.");
    }

    internal uint Length(nint handle) => Get(handle).Storage.Length;
    internal bool IsEmpty(nint handle) => Length(handle) == 0;
    internal nint Index(nint handle, uint index) => Get(handle).Storage.At(index);
    internal void Reserve(nint handle, uint capacity) => Get(handle).Storage.Reserve(capacity);
    internal void Resize(nint handle, uint length) => Get(handle).Storage.Resize(length);
    internal void Insert(nint handle, uint index, nint value) => Get(handle).Storage.Insert(index, value);
    internal void InsertLast(nint handle, nint value) { VmArrayStorage a = Get(handle).Storage; a.Insert(a.Length, value); }
    internal void RemoveAt(nint handle, uint index) => Get(handle).Storage.RemoveAt(index);
    internal void RemoveLast(nint handle) { VmArrayStorage a = Get(handle).Storage; a.RemoveAt(unchecked(a.Length - 1)); }
    internal void RemoveRange(nint handle, uint start, uint count) => Get(handle).Storage.RemoveRange(start, count);
    internal void Reverse(nint handle) => Get(handle).Storage.Reverse();
    internal void Sort(nint handle, uint start, uint count, bool ascending = true) => Get(handle).Storage.Sort(start, count, ascending);
    internal void Sort(nint handle, bool ascending = true) { VmArrayStorage a = Get(handle).Storage; a.Sort(0, a.Length, ascending); }
    internal int Find(nint handle, nint value, uint start = 0) => Get(handle).Storage.Find(value, start);
    internal int FindByRef(nint handle, nint value, uint start = 0) => Get(handle).Storage.FindByRef(value, start);

    private static void CheckTypes(Entry left, Entry right)
    {
        if (left.Type.TypeId != right.Type.TypeId || left.Type.Kind != right.Type.Kind)
            throw new InvalidOperationException("Mismatching array types");
    }

    internal void Assign(nint destination, nint source)
    {
        Entry d = Get(destination), s = Get(source);
        CheckTypes(d, s);
        if (destination == source) return;
        d.Storage.Resize(s.Storage.Length);
        if (s.Type.Kind is VmArrayElementKind.Object or VmArrayElementKind.Handle)
        {
            for (uint i = 0; i < s.Storage.Length; i++) d.Storage.Set(i, s.Storage.At(i));
        }
        else if (s.Storage.Length != 0)
        {
            long bytes = (long)s.Storage.Length * s.Type.SlotSize;
            Buffer.MemoryCopy((void*)s.Storage.At(0), (void*)d.Storage.At(0), bytes, bytes);
        }
    }

    internal void InsertArray(nint destination, uint index, nint source)
    {
        Entry d = Get(destination), s = Get(source);
        CheckTypes(d, s);
        if (index > d.Storage.Length) throw new IndexOutOfRangeException("Index out of bounds");
        uint count = s.Storage.Length;
        ulong total = (ulong)d.Storage.Length + count;
        if (total > uint.MaxValue) throw new InvalidOperationException("Too large array size");
        // A stable snapshot is required for self-insertion because insertion shifts
        // and may relocate the source. No temporary is needed for distinct arrays.
        if (destination != source)
        {
            d.Storage.Reserve((uint)total);
            for (uint i = 0; i < count; i++) d.Storage.Insert(index + i, s.Storage.At(i));
            return;
        }
        nuint bytes = checked((nuint)count * (uint)s.Type.SlotSize);
        if (bytes == 0) return;
        byte* copy = (byte*)NativeMemory.Alloc(bytes);
        if (copy == null) throw new OutOfMemoryException("Out of memory");
        Allocations?.Allocated(bytes);
        try
        {
            Buffer.MemoryCopy((void*)s.Storage.SlotAddress(0), copy, (long)bytes, (long)bytes);
            d.Storage.Reserve((uint)total);
            for (uint i = 0; i < count; i++)
            {
                byte* item = copy + (nuint)i * (uint)s.Type.SlotSize;
                nint value = s.Type.Kind == VmArrayElementKind.Object ? Unsafe.ReadUnaligned<nint>(item) : (nint)item;
                d.Storage.Insert(index + i, value);
            }
        }
        finally { NativeMemory.Free(copy); Allocations?.Freed(bytes); }
    }

    internal bool Equals(nint left, nint right)
    {
        Entry a = Get(left), b = Get(right);
        if (a.Type.TypeId != b.Type.TypeId || a.Type.Kind != b.Type.Kind) return false;
        if (a.Storage.Length != b.Storage.Length) return false;
        for (uint i = 0; i < a.Storage.Length; i++)
        {
            void* x = (void*)a.Storage.At(i); void* y = (void*)b.Storage.At(i);
            bool equal = a.Type.Kind switch
            {
                VmArrayElementKind.Float => Unsafe.ReadUnaligned<float>(x) == Unsafe.ReadUnaligned<float>(y),
                VmArrayElementKind.Double => Unsafe.ReadUnaligned<double>(x) == Unsafe.ReadUnaligned<double>(y),
                VmArrayElementKind.Handle when Unsafe.ReadUnaligned<nint>(x) == Unsafe.ReadUnaligned<nint>(y) => true,
                VmArrayElementKind.Object when a.Type.Compare is not null => a.Type.Compare((nint)x, (nint)y) == 0,
                VmArrayElementKind.Object or VmArrayElementKind.Handle => throw new InvalidOperationException("Object comparison requires a VM continuation"),
                _ => new ReadOnlySpan<byte>(x, a.Type.SlotSize).SequenceEqual(new ReadOnlySpan<byte>(y, a.Type.SlotSize))
            };
            if (!equal) return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (disposed || disposing) return;
        disposing = true;
        try
        {
            while (entries.Count != 0)
            {
                var item = entries.First();
                entries.Remove(item.Key);
                if (item.Value.CollectorOwned) item.Value.Type.CollectorHeap!.ForgetGcNode(item.Key);
                item.Value.Storage.Dispose();
            }
        }
        finally { disposed = true; disposing = false; }
    }
}
