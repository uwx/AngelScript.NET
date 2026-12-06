using AngelScript.Compilation;
using AngelScript.StandardLibrary;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    private sealed class ArrayValueContinuation
    {
        internal required VmArrayStorage Storage;
        internal required LinkedType Type;
        internal required nint Handle;
        internal nint SourceHandle, SourceValue, SourceList;
        internal int Depth;
        internal uint ConstructIndex, ConstructEnd, AssignIndex, AssignEnd, InsertAt, OriginalLength;
        internal object? AssignmentToken, ReleaseToken;
        internal string? DeferredException;
        internal Exception? DeferredHostException;
        internal ScriptStackFrame[]? DeferredStack;
        internal bool Factory, ReturnReceiver, AwaitingFactory, AwaitingAssign, SelfInsert, ReleaseTokenArray = true, SourceValueRetained, CollectorRegistered, RegisterAfterAssignment, FailedFactory;
    }
    // Nested object-copy continuations use the same ownership and ordering as
    // opAssign; the returned token remains live until that copy has completed.
    private object? BeginArrayMemberAssignment(nint destination, nint source)
    {
        var heap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        if (destination == source) return null;
        var storage = heap.GetSortStorage(destination);
        var other = heap.GetSortStorage(source);
        if (storage.ElementType.TypeId != other.ElementType.TypeId) throw new InvalidOperationException("Mismatching array types");
        if (!storage.ElementType.RequiresVmAssignment &&
            !(storage.ElementType.Kind == VmArrayElementKind.Handle && storage.ElementType.TraceReferences))
        { heap.Assign(destination, source); return null; }
        heap.AddRef(destination);
        try { heap.AddRef(source); }
        catch { heap.Release(destination); throw; }
        try
        {
            uint oldLength = storage.Length;
            if (other.Length >= oldLength) storage.InsertEmpty(oldLength, other.Length - oldLength);
            var item = new ArrayValueContinuation
            {
                Storage = storage, Handle = destination, SourceHandle = source, Depth = frames.Count,
                Type = State.Image.DenseTypes[VmState.Read<int>((void*)State.Image.GetTypeCell(storage.ElementType.TypeId & ~0x60000000))]!,
                ConstructIndex = Math.Min(oldLength, other.Length), ConstructEnd = other.Length,
                AssignEnd = other.Length,
                ReleaseToken = other.Length < oldLength ? BeginArrayRemoval(storage, other.Length, oldLength - other.Length) : null
            };
            arrayValues.Add(item);
            return item;
        }
        catch { heap.Release(source); heap.Release(destination); throw; }
    }

    private bool ArrayMemberAssignmentPending(object? token) => token is ArrayValueContinuation item && arrayValues.Contains(item);

    private readonly PendingList<ArrayValueContinuation> arrayValues;
    private sealed class ArrayCleanup(nint handle, bool retain, int depth)
    {
        internal readonly nint Handle = handle;
        internal readonly bool Retain = retain;
        internal readonly int Depth = depth;
    }
    private readonly PendingList<ArrayCleanup> arrayCleanups;
    private readonly Stack<(int Depth, string? Description, Exception? Host, ScriptStackFrame[]? Stack, bool Caller)> arrayCleanupExceptions = new();
    private bool resumeUnwindCaller;

    private bool HasPendingArrayFactoryCallback(int boundary)
    {
        for (int i = arrayValues.Count - 1; i >= 0; --i)
        {
            var item = arrayValues[i];
            if (item.Factory && item.AwaitingFactory && item.Depth >= boundary &&
                item.Depth < frames.Count && frames[item.Depth].ArrayCallback)
                return true;
        }
        return false;
    }

    // CreateBuffer stops at the first failed element, but the native
    // value-initializing factory still assigns every successfully created
    // element after registering the array with the collector.
    private bool ContinueFailedArrayValueFactory()
    {
        if (frames.Count == 0 || !frames[frames.Count - 1].ArrayCallback) return false;
        for (int i = arrayValues.Count - 1; i >= 0; --i)
        {
            var item = arrayValues[i];
            if (item.Depth != frames.Count - 1 || !item.Factory || !item.AwaitingFactory || item.SourceValue == 0)
                continue;
            item.DeferredException = "An exception occurred in a nested call";
            item.DeferredHostException = State.HostException;
            item.DeferredStack = deferredExceptionStack ?? CaptureExceptionStack();
            item.AssignEnd = item.ConstructIndex;
            item.ConstructIndex = item.ConstructEnd;
            item.AwaitingFactory = false;
            item.FailedFactory = true;
            return true;
        }
        return false;
    }

    private bool ProcessArrayCleanups()
    {
        if (arrayCleanups.Count == 0) return true;
        var item = arrayCleanups[^1];
        if (item.Depth < frames.Count) return true;
        if (DeferForAutomaticSweep(6, item)) return false;
        arrays!.CompleteVmConstruction(item.Handle);
        if (item.Retain) RetainFailedFactoryReturn(item.Handle);
        else arrays.Release(item.Handle);
        arrayCleanups.RemoveAt(arrayCleanups.Count - 1);
        if (arrayCleanupExceptions.Count != 0 &&
            (arrayCleanups.Count == 0 || arrayCleanups[^1].Depth < arrayCleanupExceptions.Peek().Depth))
        {
            var saved = arrayCleanupExceptions.Pop();
            State.ExceptionDescription = saved.Description;
            State.HostException = saved.Host;
            deferredExceptionStack = saved.Stack;
            resumeUnwindCaller = saved.Caller;
            State.Status = VmRunStatus.Exception;
        }
        return false;
    }


    private sealed class ArrayReleaseContinuation(VmArrayStorage? storage)
    {
        internal readonly VmArrayStorage? Storage = storage;
        internal nint Handle;
        internal VmArrayStorage.ReleaseScope Scope;
        internal uint Index, End, RemoveStart, RemoveCount;
        internal object? Pending;
        internal bool PendingArray, Clear, Remove, Done = storage == null;
    }

    private readonly PendingList<ArrayReleaseContinuation> arrayReleases;
    private bool HasArrayReleases => arrayReleases.Count != 0;

    private object BeginArrayRelease(nint handle) => BeginArrayRelease(handle, false);

    private object BeginArrayCollectorRelease(nint handle) => BeginArrayRelease(handle, true);

    // Shared token for releases that finished synchronously or released nothing.
    private static readonly ArrayReleaseContinuation CompletedArrayRelease = new(null);

    private object BeginArrayRelease(nint handle, bool collector)
    {
        var heap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        var storage = collector ? heap.DetachForVmCollectorRelease(handle) : heap.DetachForVmRelease(handle);
        if (storage == null) return CompletedArrayRelease;
        // Primitive elements release nothing, so the continuation would finish
        // at the next boundary without running script; finish it now instead.
        if (storage.ElementType.Kind is not (VmArrayElementKind.Object or VmArrayElementKind.Handle))
        {
            heap.FinishVmRelease(handle, storage);
            return CompletedArrayRelease;
        }
        var scope = storage.BeginRelease(0, storage.Length);
        var item = new ArrayReleaseContinuation(storage) { Handle = handle, End = storage.Length, Scope = scope };
        arrayReleases.Add(item);
        return item;
    }

    private object BeginArrayClear(nint handle)
    {
        var storage = (arrays ?? throw new InvalidOperationException("Standard array storage is not registered."))
            .GetSortStorage(handle);
        var scope = storage.BeginRelease(0, storage.Length);
        var item = new ArrayReleaseContinuation(storage) { Clear = true, End = storage.Length, Scope = scope };
        arrayReleases.Add(item);
        return item;
    }

    private bool TryBeginArrayRemoval(VmArrayOperations.Operation operation)
    {
        if (arrays == null ||
            operation is not (VmArrayOperations.Operation.Resize or VmArrayOperations.Operation.RemoveAt or
                VmArrayOperations.Operation.RemoveLast or VmArrayOperations.Operation.RemoveRange)) return false;
        uint* args = State.StackPointer;
        var storage = arrays.GetSortStorage(VmState.Read<nint>(args));
        if (!storage.ElementType.TraceReferences) return false;
        uint length = storage.Length, start, count;
        switch (operation)
        {
            case VmArrayOperations.Operation.Resize:
                start = args[2];
                if (start >= length) return false;
                count = length - start;
                break;
            case VmArrayOperations.Operation.RemoveAt:
                start = args[2];
                if (start >= length) throw new IndexOutOfRangeException("Index out of bounds");
                count = 1;
                break;
            case VmArrayOperations.Operation.RemoveLast:
                if (length == 0) throw new IndexOutOfRangeException("Index out of bounds");
                start = length - 1;
                count = 1;
                break;
            default:
                start = args[2]; count = args[3];
                if (count == 0) return true;
                if (start > length) throw new IndexOutOfRangeException("Index out of bounds");
                count = Math.Min(count, length - start);
                break;
        }
        if (count != 0) BeginArrayRemoval(storage, start, count);
        return true;
    }

    private object BeginArrayRemoval(VmArrayStorage storage, uint start, uint count)
    {
        var scope = storage.BeginRelease(start, start + count, allowGrowth: true);
        var item = new ArrayReleaseContinuation(storage)
            { Remove = true, Index = start, End = start + count, RemoveStart = start, RemoveCount = count, Scope = scope };
        arrayReleases.Add(item);
        return item;
    }

    private static bool ArrayReleasePending(object token) => !((ArrayReleaseContinuation)token).Done;

    private bool ProcessArrayReleases()
    {
        if (arrayReleases.Count == 0) return true;
        var item = arrayReleases[^1];
        if (item.Pending != null)
        {
            if (item.PendingArray ? ArrayReleasePending(item.Pending) : ArrayElementReleasePending(item.Pending)) return true;
            item.Storage!.TakeReference(item.Index - 1);
            item.Pending = null;
        }
        var storage = item.Storage!;
        var element = storage.ElementType;
        if (element.Kind is not (VmArrayElementKind.Object or VmArrayElementKind.Handle) || item.Index >= item.End)
        {
            storage.EndRelease(item.Scope);
            if (item.Remove) storage.RemoveRange(item.RemoveStart, item.RemoveCount);
            else if (item.Clear) storage.Resize(0);
            else arrays!.FinishVmRelease(item.Handle, storage);
            item.Done = true;
            arrayReleases.RemoveAt(arrayReleases.Count - 1);
            return false;
        }
        nint value = storage.ReferenceAt(item.Index++);
        if (value == 0) return false;
        if (!element.TraceReferences)
        {
            element.Release!(value);
            storage.TakeReference(item.Index - 1);
            return false;
        }
        int dense = VmState.Read<int>((void*)State.Image.GetEngineTypeCell(element.TypeId & ~0x60000000));
        var type = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid array subtype.");
        if (type.Image.Name == "array" && type.Image.Namespace.Length == 0)
        {
            item.PendingArray = true;
            item.Pending = BeginArrayRelease(value);
        }
        else
        {
            item.PendingArray = false;
            item.Pending = BeginArrayElementRelease(value, type.Image.Category == 4 || type.Image.Id == -2);
        }
        return false;
    }

    private bool TryBeginArrayValues(VmArrayOperations.Operation operation)
    {
        if (arrays == null) return false;
        uint* p = State.StackPointer;
        bool factory = operation is VmArrayOperations.Operation.FactoryLength or VmArrayOperations.Operation.FactoryValue or VmArrayOperations.Operation.ListFactory;
        VmArrayStorage storage;
        nint handle;
        if (factory)
        {
            var element = VmArrayOperations.ElementType(State, VmState.Read<nint>(p), arrays, strings);
            if (!element.RequiresVmAssignment || operation == VmArrayOperations.Operation.ListFactory && !element.HostValue) return false;
            handle = arrays.Create(element, deferCollector: true);
            storage = arrays.GetSortStorage(handle);
        }
        else
        {
            if (operation is not (VmArrayOperations.Operation.Assign or VmArrayOperations.Operation.Resize or
                VmArrayOperations.Operation.Insert or VmArrayOperations.Operation.InsertLast or VmArrayOperations.Operation.InsertArray)) return false;
            handle = VmState.Read<nint>(p);
            storage = arrays.GetSortStorage(handle);
            if (!storage.ElementType.RequiresVmAssignment &&
                !(operation == VmArrayOperations.Operation.Assign && storage.ElementType.Kind == VmArrayElementKind.Handle && storage.ElementType.TraceReferences)) return false;
            arrays.AddRef(handle);
        }
        var item = new ArrayValueContinuation { Storage = storage, Handle = handle, Factory = factory, Depth = frames.Count,
            Type = State.Image.DenseTypes[VmState.Read<int>((void*)State.Image.GetTypeCell(storage.ElementType.TypeId & ~0x60000000))]!,
            RegisterAfterAssignment = operation == VmArrayOperations.Operation.ListFactory
        };
        try
        {
            uint oldLength = storage.Length, insert = oldLength, count = 0;
            if (factory)
            {
                if (operation == VmArrayOperations.Operation.ListFactory)
                {
                    byte* list = (byte*)VmState.Read<nint>(p + 2);
                    if (list == null) throw new InvalidOperationException("Null pointer access");
                    count = VmState.Read<uint>(list);
                    item.SourceList = (nint)(list + 4);
                }
                else
                {
                    count = p[2];
                    if (operation == VmArrayOperations.Operation.FactoryValue) item.SourceValue = VmState.Read<nint>(p + 3);
                }
            }
            else if (operation == VmArrayOperations.Operation.Resize)
            {
                uint length = p[2];
                if (length < oldLength) storage.RemoveRange(length, oldLength - length);
                else count = length - oldLength;
            }
            else if (operation == VmArrayOperations.Operation.Assign)
            {
                nint source = VmState.Read<nint>(p + 2);
                if (source == handle) { State.ValueRegister = (ulong)(nuint)handle; arrays.Release(handle); return true; }
                var other = arrays.GetSortStorage(source);
                if (other.ElementType.TypeId != storage.ElementType.TypeId) throw new InvalidOperationException("Mismatching array types");
                arrays.AddRef(source); item.SourceHandle = source; item.ReturnReceiver = true;
                if (other.Length < oldLength) item.ReleaseToken = BeginArrayRemoval(storage, other.Length, oldLength - other.Length);
                else count = other.Length - oldLength;
                item.AssignEnd = other.Length;
            }
            else if (operation == VmArrayOperations.Operation.InsertArray)
            {
                insert = p[2];
                nint source = VmState.Read<nint>(p + 3);
                var other = arrays.GetSortStorage(source);
                if (other.ElementType.TypeId != storage.ElementType.TypeId) throw new InvalidOperationException("Mismatching array types");
                count = other.Length;
                arrays.AddRef(source); item.SourceHandle = source;
                item.SelfInsert = source == handle; item.OriginalLength = oldLength;
                item.AssignIndex = insert; item.AssignEnd = checked(insert + count); item.InsertAt = insert;
            }
            else
            {
                insert = operation == VmArrayOperations.Operation.Insert ? p[2] : oldLength;
                item.SourceValue = VmState.Read<nint>(p + (operation == VmArrayOperations.Operation.Insert ? 3 : 2));
                if (item.SourceValue == 0) throw new InvalidOperationException("Null pointer access");
                count = 1; item.AssignIndex = insert; item.AssignEnd = checked(insert + 1);
            }
            if (item.SourceValue != 0 && !storage.ElementType.HostValue)
            {
                if (storage.ElementType.ArrayValue) arrays.AddRef(item.SourceValue);
                else State.Image.Heap.AddReference(item.SourceValue);
                item.SourceValueRetained = true;
            }
            storage.InsertEmpty(insert, count);
            item.ConstructIndex = insert; item.ConstructEnd = checked(insert + count);
            if (factory && (item.SourceValue != 0 || item.SourceList != 0)) item.AssignEnd = count;
            arrayValues.Add(item);
            return true;
        }
        catch
        {
            if (item.SourceHandle != 0) arrays.Release(item.SourceHandle);
            if (item.SourceValueRetained) storage.ElementType.Release!(item.SourceValue);
            arrays.Release(handle);
            throw;
        }
    }

    private bool ProcessArrayValues()
    {
        if (arrayValues.Count == 0) return true;
        if (DestructorBoundary() == 0 && CheckRequests()) return false;
        var item = arrayValues[^1];
        if (frames.Count != item.Depth) return true;
        if (item.ReleaseToken != null)
        {
            if (item.ReleaseTokenArray ? ArrayReleasePending(item.ReleaseToken) : ArrayElementReleasePending(item.ReleaseToken)) return true;
            item.ReleaseToken = null;
            item.ReleaseTokenArray = true;
        }
        if (item.AssignmentToken != null)
        {
            if (item.AssignmentToken is ArrayValueContinuation nested ? ArrayMemberAssignmentPending(nested) : ScriptObjectAssignmentPending(item.AssignmentToken)) return true;
            item.AssignmentToken = null;
        }
        if (item.AwaitingFactory)
        {
            nint value = State.ObjectRegister;
            State.ObjectRegister = 0; State.ObjectTypeId = 0;
            if (value == 0) throw new InvalidOperationException("Object construction failed");
            item.Storage.AdoptAt(item.ConstructIndex++, value);
            item.AwaitingFactory = false;
        }
        if (item.AwaitingAssign) { item.AwaitingAssign = false; ++item.AssignIndex; }
        if (item.ConstructIndex < item.ConstructEnd)
        {
            if (item.Storage.ElementType.Kind == VmArrayElementKind.Handle)
            {
                item.ConstructIndex = item.ConstructEnd;
                return false;
            }
            if (item.Storage.ElementType.ArrayValue)
            {
                if ((item.Type.Image.Flags & 4u) != 0 && DeferForAutomaticSweep(4, item)) return false;
                nint value = item.Storage.ElementType.Create!();
                try
                {
                    arrays!.CompleteVmConstruction(value);
                    item.Storage.AdoptAt(item.ConstructIndex++, value);
                }
                catch { arrays!.Release(value); throw; }
                return false;
            }
            if (item.Storage.ElementType.HostValue)
            {
                var constructor = State.Image.GetFunction(item.Type.Image.Behaviours[3]);
                if (constructor.Image.Code != null || !constructor.Image.HasThis ||
                    constructor.Image.ReturnOnStack || constructor.ArgumentWords != 2)
                    throw new InvalidDataException($"Invalid host value constructor: {constructor.Image.Declaration}.");
                // A system call in a template factory stub has already popped
                // its arguments. They still belong to the caller until RET.
                uint* scratch = State.StackPointer;
                uint* frameBottom = State.FramePointer - State.Function.Image.Code!.VariableSpace;
                if (scratch > frameBottom) scratch = frameBottom;
                if (frames.Count + 1 >= maxCallDepth || !stack.TryReserve(State.SegmentIndex, scratch, 0,
                    2, out int segment, out uint* end))
                {
                    State.Fail("Stack overflow");
                    return false;
                }
                nint value = item.Storage.ElementType.Create!();
                uint* savedStack = State.StackPointer;
                int savedSegment = State.SegmentIndex;
                try
                {
                    uint* args = end - 2;
                    VmState.Write(args, value);
                    State.StackPointer = args;
                    State.SegmentIndex = segment;
                    item.Storage.Constructing = true;
                    try { InvokeHost(constructor); }
                    finally
                    {
                        item.Storage.Constructing = false;
                        State.StackPointer = savedStack;
                        State.SegmentIndex = savedSegment;
                    }
                    if (State.Status != VmRunStatus.Running) return false;
                    item.Storage.AdoptAt(item.ConstructIndex++, value);
                    value = 0;
                }
                finally { if (value != 0) item.Storage.ElementType.Release!(value); }
                return false;
            }
            int id = item.Type.Image.Behaviours[0];
            if (id < 0) throw new InvalidOperationException($"Type {item.Type.Image.Name} has no default factory.");
            item.AwaitingFactory = true;
            return EnterArrayValueCall(State.Image.GetFunction(id), 0, 0, false);
        }
        // Native array constructors notify the collector after constructing
        // all elements and before copying the optional initial value.
        if (item.Factory && !item.CollectorRegistered && !item.RegisterAfterAssignment)
        {
            if (item.Storage.ElementType.CollectorHeap != null && DeferForAutomaticSweep(3, item)) return false;
            arrays!.CompleteVmConstruction(item.Handle);
            item.CollectorRegistered = true;
        }
        if (item.AssignIndex < item.AssignEnd)
        {
            if (item.Storage.ElementType.Kind == VmArrayElementKind.Handle)
            {
                nint next = arrays!.GetSortStorage(item.SourceHandle).ReferenceAt(item.AssignIndex);
                if (next != 0) item.Storage.ElementType.AddRef!(next);
                nint previous;
                try { previous = item.Storage.ExchangeReference(item.AssignIndex++, next); }
                catch { if (next != 0) item.Storage.ElementType.Release!(next); throw; }
                if (previous != 0)
                {
                    item.ReleaseTokenArray = item.Type.Image.Name == "array" && item.Type.Image.Namespace.Length == 0;
                    item.ReleaseToken = item.ReleaseTokenArray ? BeginArrayRelease(previous) :
                        BeginArrayElementRelease(previous, item.Type.Image.Category == 4 || item.Type.Image.Id == -2);
                }
                return false;
            }
            nint source = item.SourceValue;
            if (item.SourceList != 0)
                source = item.SourceList + checked((int)(item.AssignIndex * (uint)item.Type.Image.Size));
            if (item.SourceHandle != 0)
            {
                uint index = item.AssignIndex - item.InsertAt;
                if (item.SelfInsert && index >= item.InsertAt) index += item.OriginalLength;
                source = arrays!.GetSortStorage(item.SourceHandle).At(index);
            }
            nint destination = item.Storage.At(item.AssignIndex);
            if (item.Storage.ElementType.HostValue)
            {
                item.Storage.ElementType.Assign!(destination, source);
                ++item.AssignIndex;
                return false;
            }
            if (item.Storage.ElementType.ArrayValue)
            {
                item.AwaitingAssign = true;
                item.AssignmentToken = BeginArrayMemberAssignment(destination, source);
                return false;
            }
            int id = item.Type.Image.Behaviours[6];
            if (id < 0) throw new InvalidOperationException($"Type {item.Type.Image.Name} has no assignment operator.");
            var assignment = State.Image.GetFunction(id);
            if (assignment.Image.System is { Kind: 2, Id: 2 })
            {
                item.AwaitingAssign = true;
                item.AssignmentToken = BeginScriptObjectAssignment(destination, source, item.Type.DenseId);
                return false;
            }
            item.AwaitingAssign = true;
            return EnterArrayValueCall(assignment, destination, source, true);
        }
        // List construction copies all value elements before notifying the GC,
        // unlike the length/value factories which register before assignment.
        if (item.Factory && !item.CollectorRegistered)
        {
            if (item.Storage.ElementType.CollectorHeap != null && DeferForAutomaticSweep(3, item)) return false;
            arrays!.CompleteVmConstruction(item.Handle);
            item.CollectorRegistered = true;
        }
        if (item.SourceValueRetained)
        {
            item.SourceValueRetained = false;
            item.ReleaseTokenArray = item.Storage.ElementType.ArrayValue;
            item.ReleaseToken = item.ReleaseTokenArray ? BeginArrayRelease(item.SourceValue) :
                BeginArrayElementRelease(item.SourceValue, false);
            return false;
        }
        if (item.FailedFactory) resumeUnwindCaller = true;
        if (item.DeferredException != null)
            PropagateAssignmentException(item, item.DeferredException, item.DeferredHostException, item.DeferredStack);
        arrayValues.RemoveAt(arrayValues.Count - 1);
        if (item.SourceHandle != 0) arrays!.Release(item.SourceHandle);
        if (item.FailedFactory) RetainFailedFactoryReturn(item.Handle);
        else if (item.Factory) { State.ObjectRegister = item.Handle; State.ObjectTypeId = 0; }
        else
        {
            if (item.ReturnReceiver) State.ValueRegister = (ulong)(nuint)item.Handle;
            arrays!.Release(item.Handle);
        }
        return false;
    }

    // A native array CopyBuffer and a native script-object CopyFrom both keep
    // copying their remaining elements/properties after a nested call fails.
    // Pass the first failure through the actual continuation chain, which may
    // alternate between arrays, script objects, and base-class copies.
    private void PropagateAssignmentException(object child, string description, Exception? hostException, ScriptStackFrame[]? stack)
    {
        for (int i = objectAssignments.Count - 1; i >= 0; --i)
        {
            var parent = objectAssignments[i];
            if (!ReferenceEquals(parent.ArrayToken, child) && !ReferenceEquals(parent.ChildToken, child)) continue;
            if (parent.DeferredException == null)
            {
                parent.DeferredException = description;
                parent.DeferredHostException = hostException;
                parent.DeferredStack = stack;
            }
            return;
        }
        for (int i = arrayValues.Count - 1; i >= 0; --i)
        {
            var parent = arrayValues[i];
            if (!ReferenceEquals(parent.AssignmentToken, child)) continue;
            if (parent.DeferredException == null)
            {
                parent.DeferredException = description;
                parent.DeferredHostException = hostException;
                parent.DeferredStack = stack;
            }
            return;
        }
        State.HostException = hostException;
        deferredExceptionStack = stack;
        State.Fail(description);
    }

    // CopyBuffer invokes every element assignment even after a nested script
    // opAssign fails. Preserve the first exception until the native operation
    // finishes, while allowing catches inside the callback to run normally.
    private bool DeferArrayAssignmentException()
    {
        ArrayValueContinuation? array = null;
        ObjectAssignment? assignment = null;
        int depth = -1;
        for (int i = arrayValues.Count - 1; i >= 0; --i)
        {
            var item = arrayValues[i];
            if (!item.Storage.ElementType.ScriptValue || !item.AwaitingAssign || item.AssignmentToken != null ||
                frames.Count <= item.Depth || !frames[item.Depth].ArrayCallback || HasCatch(item.Depth + 1)) continue;
            array = item;
            depth = item.Depth;
            break;
        }
        for (int i = objectAssignments.Count - 1; i >= 0; --i)
        {
            var item = objectAssignments[i];
            if (!item.AwaitingCall || item.Depth < depth || frames.Count < item.Depth ||
                (frames.Count == item.Depth ? !item.HostCall :
                    !frames[item.Depth].ArrayCallback || HasCatch(item.Depth + 1))) continue;
            assignment = item;
            depth = item.Depth;
            break;
        }
        if (depth < 0) return false;
        if (assignment != null)
        {
            if (assignment.DeferredException == null)
            {
                assignment.DeferredException = frames.Count == depth && assignment.HostCall
                    ? State.ExceptionDescription ?? "An exception occurred in a nested call"
                    : "An exception occurred in a nested call";
                assignment.DeferredHostException = State.HostException;
                assignment.DeferredStack = CaptureExceptionStack();
            }
        }
        else
        {
            if (array!.DeferredException == null)
            {
                array.DeferredException = "An exception occurred in a nested call";
                array.DeferredHostException = State.HostException;
                array.DeferredStack = CaptureExceptionStack();
            }
        }
        int previousInsertion = cleanupInsertion;
        cleanupInsertion = objectReleaseStack.Count;
        try
        {
            if (frames.Count > depth)
            {
                CleanDelegateReturn();
                CleanPendingArguments();
            }
            bool caller = false;
            while (frames.Count > depth)
            {
                CleanLocals(State.Function.Image.Code!, State.FramePointer, null, caller);
                CleanArguments(State.Function.Image, State.FramePointer);
                RestoreCaller(preserveArrayAtDepth: frames.Count - 1 == depth);
                caller = true;
            }
        }
        finally { cleanupInsertion = previousInsertion; }
        State.ExceptionDescription = null;
        State.HostException = null;
        deferredExceptionStack = null;
        State.Status = VmRunStatus.Running;
        return true;
    }

    private bool EnterArrayValueCall(LinkedFunction function, nint receiver, nint argument, bool assign)
    {
        if (function.Image.Kind is 2 or 3) function = ResolveVirtual(function, receiver) ?? throw new InvalidOperationException("Null pointer access");
        var code = function.Image.Code ?? throw new InvalidDataException($"Array value callback is not script code: {function.Image.Declaration}.");
        uint words = assign ? 4u : 0u;
        if (function.ArgumentWords != words) throw new InvalidDataException($"Invalid array value callback layout: {function.Image.Declaration}.");
        if (frames.Count + 1 >= maxCallDepth || !stack.TryReserve(State.SegmentIndex, State.StackPointer, 0,
            checked((uint)code.StackNeeded + words), out int segment, out uint* end))
        { State.Fail("Stack overflow"); return false; }
        uint* fp = end - words;
        if (assign) { VmState.Write(fp, receiver); VmState.Write(fp + 2, argument); }
        frames.Add(new Frame(State.Function, State.Pc, State.FramePointer, State.StackPointer, State.SegmentIndex, true));
        State.Function = function; State.Pc = 0; State.SegmentIndex = segment;
        State.FramePointer = fp; State.StackPointer = fp - code.VariableSpace;
        ClearHeapLocals(function, fp);
        return true;
    }

    private void ClearArrayValues(int minimumDepth = 0)
    {
        int cleanupInsertionIndex = arrayCleanups.Count;
        while (arrayValues.Count != 0 && arrayValues[^1].Depth >= minimumDepth)
        {
            var item = arrayValues[^1];
            arrayValues.RemoveAt(arrayValues.Count - 1);
            if (item.SourceHandle != 0) arrays!.Release(item.SourceHandle);
            if (item.SourceValueRetained) item.Storage.ElementType.Release!(item.SourceValue);
            // Native CALLSYS leaves the partially constructed factory result in
            // the context return register when an element callback throws. It
            // remains owned by the context until the next prepare or disposal.
            bool retain = item.Factory && State.Status == VmRunStatus.Exception;
            if (item.Factory && arrays!.NeedsCollectorRegistration(item.Handle))
                arrayCleanups.Insert(cleanupInsertionIndex, new ArrayCleanup(item.Handle, retain, frames.Count));
            else if (retain) RetainFailedFactoryReturn(item.Handle);
            else arrays!.Release(item.Handle);
        }
    }
}
