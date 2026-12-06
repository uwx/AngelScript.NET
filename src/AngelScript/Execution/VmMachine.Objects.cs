using AngelScript.Memory;
using AngelScript.Compilation;
using System.Runtime.InteropServices;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    private readonly PendingList<ReleaseFrame> objectReleaseStack;
    private int cleanupInsertion = -1;
    private sealed class ReleaseCompletion { internal bool Done; }
    private readonly record struct ReleaseFrame(nint Value, nint Slot, nint Replacement, bool Assign,
        int NextProperty, int DestructorType, int AwaitDepth, ulong SavedValue, nint SavedObject, int SavedObjectType,
        bool DestructorOnly = false, bool CollectorRelease = false, ReleaseCompletion? Completion = null,
        object? ArrayRelease = null, bool ArrayAssignment = false, bool FunctionAssignment = false);
    private readonly PendingList<ObjectAssignment> objectAssignments;

    private sealed class ObjectAssignment(nint destination, nint source, int type, int depth)
    {
        internal readonly nint Destination = destination, Source = source;
        internal readonly int Type = type, Depth = depth;
        internal int Position = -2;
        internal bool AwaitingCall, HostCall, Done;
        internal object? ArrayToken, ChildToken;
        internal string? DeferredException;
        internal Exception? DeferredHostException;
        internal ScriptStackFrame[]? DeferredStack;
        internal ulong SavedValue;
        internal nint SavedObject;
        internal int SavedObjectType;
    }

    private object BeginScriptObjectAssignment(nint destination, nint source, int typeDense)
    {
        var work = new ObjectAssignment(destination, source, typeDense, frames.Count);
        objectAssignments.Add(work);
        return work;
    }

    private bool ScriptObjectAssignmentPending(object token) => !((ObjectAssignment)token).Done;

    private void FinishScriptObjectAssignment(ObjectAssignment work)
    {
        work.Done = true;
        objectAssignments.RemoveAt(objectAssignments.Count - 1);
        if (work.DeferredException != null)
            PropagateAssignmentException(work, work.DeferredException, work.DeferredHostException, work.DeferredStack);
    }

    private void ClearScriptObjectAssignments(int minimumDepth = 0)
    {
        while (objectAssignments.Count != 0 && objectAssignments[^1].Depth >= minimumDepth)
        {
            objectAssignments[^1].Done = true;
            objectAssignments.RemoveAt(objectAssignments.Count - 1);
        }
    }

    private bool ProcessScriptObjectAssignments()
    {
        while (objectAssignments.Count != 0)
        {
            if (DestructorBoundary() == 0 && CheckRequests()) return false;
            var work = objectAssignments[^1];
            if (frames.Count > work.Depth) return true;
            if (work.ArrayToken != null)
            {
                if (ArrayMemberAssignmentPending(work.ArrayToken)) return true;
                work.ArrayToken = null;
            }
            if (work.ChildToken != null)
            {
                if (ScriptObjectAssignmentPending(work.ChildToken)) return true;
                work.ChildToken = null;
            }
            if (work.AwaitingCall)
            {
                State.ValueRegister = work.SavedValue;
                State.ObjectRegister = work.SavedObject;
                State.ObjectTypeId = work.SavedObjectType;
                FinishScriptObjectAssignment(work);
                if (State.Status != VmRunStatus.Running) return false;
                continue;
            }
            var type = State.Image.DenseTypes[work.Type] ?? throw new InvalidDataException("Invalid assignment type.");
            if (work.Position == -2)
            {
                if (work.Destination == work.Source)
                {
                    FinishScriptObjectAssignment(work);
                    continue;
                }
                if (!IsScriptAssignable(State.Image.Heap.ScriptType(work.Source), work.Type))
                    throw new InvalidOperationException("Mismatching object types in value assignment");
                int copyId = type.Image.Behaviours[6];
                if (copyId < 0) throw new InvalidOperationException($"Cannot assign object of type {type.Image.Name}.");
                var copy = State.Image.GetFunction(copyId);
                if (copy.Image.System is not { Kind: 2, Id: 2 })
                {
                    StartAssignmentCall(work, copy);
                    return State.Status == VmRunStatus.Running && frames.Count > work.Depth;
                }
                work.Position = -1;
            }
            if (work.Position == -1)
            {
                work.Position = type.BaseTypeDense == 0 ? 0 :
                    (State.Image.DenseTypes[type.BaseTypeDense] ?? throw new InvalidDataException("Invalid base type.")).Image.Properties.Length;
                if (type.BaseTypeDense != 0)
                {
                    work.ChildToken = BeginScriptObjectAssignment(work.Destination, work.Source, type.BaseTypeDense);
                    continue;
                }
            }
            if (work.Position >= type.Image.Properties.Length)
            {
                FinishScriptObjectAssignment(work);
                if (State.Status != VmRunStatus.Running) return false;
                continue;
            }
            int index = work.Position++;
            var property = type.Image.Properties[index];
            if (property.CompositeOffset != 0 || property.CompositeIndirect)
                throw new InvalidDataException("Composite script object properties cannot be assigned.");
            nint destination = work.Destination + property.Offset, source = work.Source + property.Offset;
            int propertyDense = type.PropertyTypes[index];
            if (propertyDense == 0)
            {
                int size = property.Type.Id switch { 1 => checked((int)State.Image.Image.Abi.BoolSize), 2 or 6 => 1,
                    3 or 7 => 2, 5 or 9 or 11 => 8, _ => 4 };
                NativeMemory.Copy((void*)source, (void*)destination, (nuint)size);
                continue;
            }
            var member = State.Image.DenseTypes[propertyDense] ?? throw new InvalidDataException("Invalid assignment member type.");
            if ((property.Type.Id & 0x40000000) != 0 || (property.Type.Flags & 4) != 0 || member.Image.Category == 4)
            {
                AssignObjectReference((void*)destination, VmState.Read<nint>((void*)source), member.Cell);
                return false;
            }
            bool indirect = (property.Type.Flags & 1) != 0 || (member.Image.Flags & 1u) != 0;
            if (indirect)
            {
                destination = VmState.Read<nint>((void*)destination);
                source = VmState.Read<nint>((void*)source);
                if (destination == 0 || source == 0) throw new InvalidOperationException("Null pointer access");
            }
            if ((member.Image.Flags & 0x200000u) != 0)
                work.ChildToken = BeginScriptObjectAssignment(destination, source, propertyDense);
            else if (member.Image.Name == "string" && member.Image.Namespace.Length == 0)
                (strings ?? throw new InvalidOperationException("Standard string storage is not registered.")).Copy((void*)destination, (void*)source);
            else if (member.Image.Name == "array" && member.Image.Namespace.Length == 0)
                work.ArrayToken = BeginArrayMemberAssignment(destination, source);
            else if ((member.Image.Flags & 0xau) == 0xau && member.Image.Behaviours[6] < 0)
                NativeMemory.Copy((void*)source, (void*)destination, checked((nuint)member.Image.Size));
            else
            {
                int memberCopy = member.Image.Behaviours[6];
                if (memberCopy < 0) throw new InvalidOperationException($"Cannot assign object of type {member.Image.Name}.");
                var child = new ObjectAssignment(destination, source, propertyDense, frames.Count);
                objectAssignments.Add(child);
                work.ChildToken = child;
                StartAssignmentCall(child, State.Image.GetFunction(memberCopy));
                return State.Status == VmRunStatus.Running && frames.Count > child.Depth;
            }
        }
        return true;
    }

    private void StartAssignmentCall(ObjectAssignment work, LinkedFunction function)
    {
        var image = function.Image;
        if (!image.HasThis || image.ReturnOnStack || image.Parameters.Length != 1 || function.ArgumentWords != 4)
            throw new InvalidDataException($"Invalid assignment call layout: {image.Declaration}.");
        if (frames.Count + 1 >= maxCallDepth || !stack.TryReserve(State.SegmentIndex, State.StackPointer, 0,
            checked((uint)(image.Code?.StackNeeded ?? 0) + 6), out int segment, out uint* end))
        {
            State.Fail("Stack overflow");
            return;
        }
        uint* fp = end - 6;
        VmState.Write(fp, work.Destination);
        var parameter = image.Parameters[0];
        bool reference = (parameter.Modifiers & 3) != 0 || (parameter.Type.Flags & 1) != 0;
        bool handle = (parameter.Type.Id & 0x40000000) != 0;
        VmState.Write(fp + 4, work.Source);
        VmState.Write(fp + 2, reference && handle ? (nint)(fp + 4) : work.Source);
        if (!reference && handle) RetainHostHandle(work.Source, parameter.Type);
        work.SavedValue = State.ValueRegister;
        work.SavedObject = State.ObjectRegister;
        work.SavedObjectType = State.ObjectTypeId;
        work.AwaitingCall = true;
        if (image.Code == null)
        {
            work.HostCall = true;
            uint* savedStack = State.StackPointer;
            int savedSegment = State.SegmentIndex;
            State.StackPointer = fp;
            State.SegmentIndex = segment;
            try { InvokeHost(function); }
            finally { State.StackPointer = savedStack; State.SegmentIndex = savedSegment; }
            return;
        }
        try { frames.Add(new Frame(State.Function, State.Pc, State.FramePointer, State.StackPointer, State.SegmentIndex, true)); }
        catch
        {
            if (!reference && handle) ReleaseHostHandle(work.Source, parameter.Type);
            throw;
        }
        State.Function = function;
        State.Pc = 0;
        State.SegmentIndex = segment;
        State.FramePointer = fp;
        State.StackPointer = fp - image.Code.VariableSpace;
        ClearHeapLocals(function, fp);
    }

    private bool IsScriptAssignable(int actualId, int targetId)
    {
        var target = State.Image.DenseTypes[targetId] ?? throw new InvalidDataException("Invalid cast target type.");
        for (int id = actualId; id != 0;)
        {
            var actual = State.Image.DenseTypes[id] ?? throw new InvalidDataException("Invalid script object type.");
            if (id == targetId) return true;
            foreach (var item in actual.Image.Interfaces)
                if (item.TypeId == target.Image.Id) return true;
            id = actual.BaseTypeDense;
        }
        return false;
    }
    private void ValidateFunctionCell(nint cell)
    {
        if (State.Image.Heap.TryGetDelegate(cell, out int target, out _))
        {
            if ((uint)target >= (uint)State.Image.DenseFunctions.Length || State.Image.DenseFunctions[target] == null)
                throw new InvalidDataException("Invalid delegate target.");
            return;
        }
        int id = VmState.Read<int>((void*)cell);
        if ((uint)id >= (uint)State.Image.DenseFunctions.Length || State.Image.DenseFunctions[id]?.Cell != cell)
            throw new InvalidDataException("Invalid function handle cell.");
    }

    private void AddFunctionReference(nint cell)
    {
        ValidateFunctionCell(cell);
        if (State.Image.Heap.TryGetDelegate(cell, out _, out _)) State.Image.Heap.AddDelegateReference(cell);
    }

    private void ReleaseFunctionReference(nint cell)
    {
        ValidateFunctionCell(cell);
        if (!State.Image.Heap.TryGetDelegate(cell, out _, out _)) return;
        nint receiver = State.Image.Heap.DropDelegateReference(cell);
        if (receiver != 0) ReleaseScriptObject(receiver);
    }

    internal bool IsHostHandleAssignable(nint value, ImageDataType source, ImageDataType target)
    {
        int sourceId = source.Id & ~0x60000000;
        int targetId = target.Id & ~0x60000000;
        if ((source.Id & 0x20000000) != 0 && (target.Id & 0x20000000) == 0 && (target.Flags & 2) == 0) return false;
        int sourceDense = VmState.Read<int>((void*)State.Image.GetTypeCell(sourceId));
        int targetDense = VmState.Read<int>((void*)State.Image.GetTypeCell(targetId));
        var sourceType = State.Image.DenseTypes[sourceDense] ?? throw new InvalidDataException("Invalid source handle type.");
        var targetType = State.Image.DenseTypes[targetDense] ?? throw new InvalidDataException("Invalid target handle type.");
        if (sourceDense == targetDense) return true;
        if (sourceType.Image.Category == 4 || targetType.Image.Category == 4 ||
            sourceType.Image.Name == "array" && sourceType.Image.Namespace.Length == 0 ||
            targetType.Image.Name == "array" && targetType.Image.Namespace.Length == 0)
            return false;
        if ((sourceType.Image.Flags & 0x200000u) == 0 || (targetType.Image.Flags & 0x200000u) == 0)
            return false;
        return IsScriptAssignable(value == 0 ? sourceDense : State.Image.Heap.ScriptType(value), targetDense);
    }

    internal void RetainHostHandle(nint value, ImageDataType type)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (value == 0) return;
        int dense = VmState.Read<int>((void*)State.Image.GetTypeCell(type.Id & ~0x60000000));
        var linked = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid handle type.");
        if (linked.Image.Category == 4 || linked.Image.Id == -2) AddFunctionReference(value);
        else if (linked.Image.Name == "array" && linked.Image.Namespace.Length == 0)
            (arrays ?? throw new InvalidOperationException("Standard array storage is not registered.")).AddRef(value);
        else if ((linked.Image.Flags & 0x200000u) != 0) State.Image.Heap.AddReference(value);
        else throw new InvalidDataException($"Handle ownership is not available for {linked.Image.Name}.");
    }

    internal void ReleaseHostHandle(nint value, ImageDataType type)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (value == 0) return;
        FreeOwnedValue(type, value);
        DrainObjectReleases();
        CollectCycles();
    }

    private void CleanFinishedObjectReturn()
    {
        if (!prepared || State.Status != VmRunStatus.Finished || State.ObjectRegister == 0) return;
        var result = State.Function.Image.ReturnType;
        if ((result.Id & 0x1c000000) == 0 || (result.Flags & 1) != 0 || State.Function.Image.ReturnOnStack) return;
        nint value = State.ObjectRegister;
        State.ObjectRegister = 0;
        State.ObjectTypeId = 0;
        FreeOwnedValue(result, value);
    }

    private void CleanDelegateReturn()
    {
        if (State.ObjectTypeId != -2 || State.ObjectRegister == 0) return;
        nint cell = State.ObjectRegister;
        State.ObjectRegister = 0;
        State.ObjectTypeId = 0;
        ReleaseFunctionReference(cell);
    }


    private void AssignObjectReference(void* destination, nint source, nint typeCell)
    {
        int dense = VmState.Read<int>((void*)typeCell);
        var type = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid reference type.");
        nint previous = VmState.Read<nint>(destination);
        if (previous == source) return;
        if (type.Image.Id == -2 || type.Image.Category == 4)
        {
            if (previous != 0)
            {
                ValidateFunctionCell(previous);
                if (State.Image.Heap.TryGetDelegate(previous, out _, out _))
                {
                    nint receiver = State.Image.Heap.DropDelegateReference(previous);
                    if (receiver != 0)
                    {
                        ReleaseScriptObject(receiver, (nint)destination, source, true, functionAssignment: true);
                        return;
                    }
                }
            }
            if (source != 0) AddFunctionReference(source);
            VmState.Write(destination, source);
            return;
        }
        if (type.Image.Name == "array" && type.Image.Namespace.Length == 0)
        {
            var storage = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
            if (previous != 0)
            {
                var release = new ReleaseFrame(0, (nint)destination, source, true, 0, 0, 0, 0, 0, 0,
                    ArrayRelease: BeginArrayRelease(previous), ArrayAssignment: true);
                if (cleanupInsertion >= 0) objectReleaseStack.Insert(cleanupInsertion, release);
                else objectReleaseStack.Add(release);
            }
            else
            {
                if (source != 0) storage.AddRef(source);
                VmState.Write(destination, source);
            }
            return;
        }
        if ((type.Image.Flags & 0x40002u) == 0)
        {
            if ((type.Image.Flags & 0x200000u) == 0 && (previous != 0 || source != 0))
                throw new InvalidDataException($"Reference ownership is not available for {type.Image.Name}.");
            if (previous != 0)
                ReleaseScriptObject(previous, (nint)destination, source, true);
            else
            {
                if (source != 0) State.Image.Heap.AddReference(source);
                VmState.Write(destination, source);
            }
            return;
        }
        VmState.Write(destination, source);
    }


    // Array operations retain this token until the released element and all of
    // its script destructor frames have completed. No interpreter recursion is
    // needed even when destructors release further objects.
    private object BeginArrayElementRelease(nint value, bool function)
    {
        var completion = new ReleaseCompletion();
        if (value == 0) { completion.Done = true; return completion; }
        if (function)
        {
            ValidateFunctionCell(value);
            if (!State.Image.Heap.TryGetDelegate(value, out _, out _))
            {
                completion.Done = true;
                return completion;
            }
            value = State.Image.Heap.DropDelegateReference(value);
            if (value == 0) { completion.Done = true; return completion; }
        }
        ReleaseScriptObject(value, completion: completion);
        return completion;
    }

    private static bool ArrayElementReleasePending(object token) => !((ReleaseCompletion)token).Done;
    // A queued release owns the reference until its destructor and members have
    // completed. Destructor calls use ordinary VM frames, never CLR recursion.
    private void ReleaseScriptObject(nint value, nint slot = 0, nint replacement = 0, bool assign = false,
        ReleaseCompletion? completion = null, bool functionAssignment = false)
    {
        var release = new ReleaseFrame(value, slot, replacement, assign, -2, 0, 0, 0, 0, 0,
            Completion: completion, FunctionAssignment: functionAssignment);
        // Cleanup visits references in native order; the release work stack is LIFO.
        if (cleanupInsertion >= 0) objectReleaseStack.Insert(cleanupInsertion, release);
        else objectReleaseStack.Add(release);
    }

    private void ReleaseCollectorReference(nint value)
    {
        objectReleaseStack.Add(new ReleaseFrame(value, 0, 0, false, -2, 0, 0, 0, 0, 0, CollectorRelease: true));
        DrainObjectReleases();
    }

    private void RunCollectedDestructor(nint value)
    {
        var heap = State.Image.Heap;
        if (!heap.BeginDestructor(value)) return;
        objectReleaseStack.Add(new ReleaseFrame(value, 0, 0, false, -3, heap.ScriptType(value), 0, 0, 0, 0, true));
        DrainObjectReleases();
    }

    private void CompleteObjectRelease(ReleaseFrame frame)
    {
        if (frame.Assign && frame.Replacement != 0)
        {
            if (frame.FunctionAssignment) AddFunctionReference(frame.Replacement);
            else State.Image.Heap.AddReference(frame.Replacement);
        }
        if (frame.Slot != 0) VmState.Write((void*)frame.Slot, frame.Replacement);
        if (frame.Completion != null) frame.Completion.Done = true;
    }

    private void ProcessObjectReleases()
    {
        var heap = State.Image.Heap;
        while (true)
        {
            if (objectReleaseStack.Count == 0)
            {
                if (arrays == null || !arrays.TryTakePendingRelease(out var pending)) break;
                if (pending.Function) ReleaseFunctionReference(pending.Value);
                else ReleaseScriptObject(pending.Value);
                continue;
            }
            int index = objectReleaseStack.Count - 1;
            var frame = objectReleaseStack[index];
            if (frame.ArrayRelease != null)
            {
                if (ArrayReleasePending(frame.ArrayRelease)) return;
                frame = frame with { ArrayRelease = null };
                objectReleaseStack[index] = frame;
            }
            if (frame.ArrayAssignment)
            {
                if (frame.Replacement != 0) arrays!.AddRef(frame.Replacement);
                VmState.Write((void*)frame.Slot, frame.Replacement);
                objectReleaseStack.RemoveAt(index);
                continue;
            }
            if (frame.AwaitDepth != 0)
            {
                if (frames.Count >= frame.AwaitDepth) return;
                State.ValueRegister = frame.SavedValue;
                State.ObjectRegister = frame.SavedObject;
                State.ObjectTypeId = frame.SavedObjectType;
                frame = frame with { AwaitDepth = 0 };
                objectReleaseStack[index] = frame;
            }
            var type = State.Image.DenseTypes[heap.ScriptType(frame.Value)] ?? throw new InvalidDataException("Invalid script object type.");
            if (frame.NextProperty == -2)
            {
                if (heap.ReferenceCount(frame.Value) != 1)
                {
                    if (!frame.CollectorRelease) heap.DropReference(frame.Value);
                    CompleteObjectRelease(frame);
                    objectReleaseStack.RemoveAt(index);
                    continue;
                }
                bool callDestructor = heap.BeginDestructor(frame.Value);
                frame = frame with { NextProperty = -3, DestructorType = callDestructor ? type.DenseId : 0 };
                objectReleaseStack[index] = frame;
            }
            if (frame.NextProperty == -3)
            {
                if (frame.DestructorType != 0)
                {
                    var current = State.Image.DenseTypes[frame.DestructorType] ?? throw new InvalidDataException("Invalid destructor type.");
                    frame = frame with { DestructorType = current.BaseTypeDense };
                    objectReleaseStack[index] = frame;
                    int destructor = current.Image.Behaviours[5];
                    if (destructor >= 0)
                    {
                        var function = State.Image.GetEngineFunction(destructor);
                        frame = frame with { AwaitDepth = frames.Count + 1, SavedValue = State.ValueRegister,
                            SavedObject = State.ObjectRegister, SavedObjectType = State.ObjectTypeId };
                        objectReleaseStack[index] = frame;
                        State.ObjectRegister = 0;
                        State.ObjectTypeId = 0;
                        State.Push64(unchecked((ulong)(nuint)frame.Value));
                        Enter(function);
                        if (State.Status != VmRunStatus.Running)
                        {
                            // Native ignores destructor preparation failures and continues with base classes.
                            State.StackPointer += 2;
                            pendingCleanup = null;
                            State.Status = VmRunStatus.Running;
                            State.ExceptionDescription = null;
                            State.HostException = null;
                            continue;
                        }
                        return;
                    }
                    continue;
                }
                if (frame.DestructorOnly)
                {
                    objectReleaseStack.RemoveAt(index);
                    continue;
                }
                // A destructor may have retained this object.
                if (heap.ReferenceCount(frame.Value) != 1)
                {
                    // The collector keeps its reference if the destructor
                    // resurrected the object, just as the native collector does.
                    if (!frame.CollectorRelease) heap.DropReference(frame.Value);
                    CompleteObjectRelease(frame);
                    objectReleaseStack.RemoveAt(index);
                    continue;
                }
                frame = frame with { NextProperty = type.Image.Properties.Length - 1 };
                objectReleaseStack[index] = frame;
            }
            if (frame.NextProperty >= 0)
            {
                int propertyIndex = frame.NextProperty;
                objectReleaseStack[index] = frame with { NextProperty = propertyIndex - 1 };
                int propertyTypeId = type.PropertyTypes[propertyIndex];
                if (propertyTypeId == 0) continue;
                var property = type.Image.Properties[propertyIndex];
                var propertyType = State.Image.DenseTypes[propertyTypeId] ?? throw new InvalidDataException("Invalid object member type.");
                nint slot = frame.Value + property.Offset;
                if (propertyType.Image.Category == 4)
                {
                    nint function = VmState.Read<nint>((void*)slot);
                    VmState.Write((void*)slot, (nint)0);
                    if (function != 0) ReleaseFunctionReference(function);
                    continue;
                }
                if ((property.Type.Flags & 1) == 0 && (propertyType.Image.Flags & 1u) == 0)
                {
                    if (propertyType.Image.Name == "string" && propertyType.Image.Namespace.Length == 0)
                    {
                        (strings ?? throw new InvalidOperationException("Standard string storage is not registered.")).Destroy((void*)slot);
                        continue;
                    }
                    if (propertyType.Image.Behaviours[5] >= 0)
                        throw new InvalidDataException($"Value member destruction is not available for {propertyType.Image.Name}.");
                    continue;
                }
                nint child = VmState.Read<nint>((void*)slot);
                if (child == 0) continue;
                if (propertyType.Image.Name == "string" && propertyType.Image.Namespace.Length == 0)
                {
                    VmState.Write((void*)slot, (nint)0);
                    (strings ?? throw new InvalidOperationException("Standard string storage is not registered.")).Destroy((void*)child);
                    heap.FreePod(child);
                    continue;
                }
                if (propertyType.Image.Name == "array" && propertyType.Image.Namespace.Length == 0)
                {
                    VmState.Write((void*)slot, (nint)0);
                    objectReleaseStack[index] = objectReleaseStack[index] with { ArrayRelease = BeginArrayRelease(child) };
                    return;
                }
                if ((propertyType.Image.Flags & 0x40001u) == 0x40001u)
                {
                    VmState.Write((void*)slot, (nint)0);
                    continue;
                }
                if ((propertyType.Image.Flags & 0x200000u) == 0)
                    throw new InvalidDataException($"Object member cleanup is not available for {propertyType.Image.Name}.");
                ReleaseScriptObject(child, slot);
                continue;
            }
            if (frame.CollectorRelease) heap.ForgetCollectorReference(frame.Value);
            heap.DropReference(frame.Value);
            CompleteObjectRelease(frame);
            objectReleaseStack.RemoveAt(index);
        }
    }

    private int DestructorBoundary()
    {
        for (int i = objectReleaseStack.Count - 1; i >= 0; --i)
            if (objectReleaseStack[i].AwaitDepth != 0) return objectReleaseStack[i].AwaitDepth;
        return 0;
    }

    private void DrainObjectReleases()
    {
        if (objectReleaseStack.Count == 0 && arrays?.HasPendingReleases != true && !HasArrayReleases && !automaticSweepActive && arrayCleanups.Count == 0) return;
        var status = State.Status;
        var description = State.ExceptionDescription;
        var hostException = State.HostException;
        State.Status = VmRunStatus.Running;
        while (objectReleaseStack.Count != 0 || arrays?.HasPendingReleases == true || HasArrayReleases || automaticSweepActive || arrayCleanups.Count != 0)
        {
            ProcessObjectReleases();
            if (objectReleaseStack.Count == 0 && arrays?.HasPendingReleases != true && !HasArrayReleases && !automaticSweepActive && arrayCleanups.Count == 0) break;
            bool ready = true;
            try
            {
                ready = ProcessArrayReleases();
                if (ready) ready = ProcessAutomaticSweep();
                if (ready) ready = ProcessArrayCleanups();
                if (ready) ready = ProcessScriptObjectAssignments();
                if (ready) ready = ProcessArrayValues();
                if (ready) ready = ProcessArraySort();
            }
            catch (Exception exception) { State.HostException = exception; State.Fail(exception.Message); }
            if (State.Status == VmRunStatus.Running && ready) Step();
            if (State.Status == VmRunStatus.Exception) ResumeCaughtException();
            if (State.Status == VmRunStatus.Aborted) FinishAbortedDestructor();
            if (State.Status == VmRunStatus.Suspended) State.Status = VmRunStatus.Running;
        }
        State.Status = status;
        State.ExceptionDescription = description;
        State.HostException = hostException;
    }
}
