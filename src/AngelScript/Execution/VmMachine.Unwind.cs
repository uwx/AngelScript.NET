using AngelScript.Compilation;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    private void ResumeCaughtException()
    {
        if (DeferArrayAssignmentException()) return;
        if (arraySorts.Count != 0 && arraySorts[^1].Depth == frames.Count)
            ClearArraySorts(frames.Count);
        ClearArrayValues(frames.Count);
        if (arrayCleanups.Count != 0 && arrayCleanups[^1].Depth >= frames.Count)
        {
            arrayCleanupExceptions.Push((frames.Count, State.ExceptionDescription, State.HostException, deferredExceptionStack, resumeUnwindCaller));
            resumeUnwindCaller = false;
            State.Status = VmRunStatus.Running;
            return;
        }
        ClearScriptObjectAssignments(frames.Count);
        int boundary = DestructorBoundary();
        bool hasCatch = HasCatch(boundary);
        // A failed element factory is a nested native call. Its array must
        // finish construction (including GC registration) before an outer
        // frame is unwound, even when the outer exception is uncaught.
        if (!hasCatch && !HasPendingArrayFactoryCallback(boundary))
        {
            if (boundary != 0) FinishFailedDestructor(boundary);
            return;
        }
        if (!hasCatch && deferredExceptionStack == null)
            deferredExceptionStack = CaptureExceptionStack();
        int previousInsertion = cleanupInsertion;
        cleanupInsertion = objectReleaseStack.Count;
        try
        {
            bool caller = resumeUnwindCaller || pendingCleanup != null || State.HostException != null;
            resumeUnwindCaller = false;
            CleanDelegateReturn();
            CleanPendingArguments();
            while (true)
            {
                if (!hasCatch && !HasPendingArrayFactoryCallback(boundary)) return;
                var code = State.Function.Image.Code!;
                ImageTryCatch? handler = FindCatch(code, State.Pc);
                CleanLocals(code, State.FramePointer, handler, caller);
                if (handler is { } caught)
                {
                    State.StackPointer = State.FramePointer - code.VariableSpace - caught.StackSize;
                    State.Pc = checked((int)caught.CatchPosition);
                    State.ExceptionDescription = null;
                    State.HostException = null;
                    deferredExceptionStack = null;
                    State.Status = VmRunStatus.Running;
                    return;
                }
                CleanArguments(State.Function.Image, State.FramePointer);
                bool continueFactory = ContinueFailedArrayValueFactory();
                RestoreCaller(preserveArrayAtDepth: continueFactory);
                if (continueFactory)
                {
                    State.ExceptionDescription = null;
                    State.HostException = null;
                    deferredExceptionStack = null;
                    State.Status = VmRunStatus.Running;
                    return;
                }
                if (arrayCleanups.Count != 0 && arrayCleanups[^1].Depth >= frames.Count)
                {
                    arrayCleanupExceptions.Push((frames.Count, State.ExceptionDescription, State.HostException, deferredExceptionStack, true));
                    State.Status = VmRunStatus.Running;
                    return;
                }
                caller = true;
            }
        }
        finally { cleanupInsertion = previousInsertion; }
    }

    private bool HasCatch(int boundary)
    {
        if (FindCatch(State.Function.Image.Code!, State.Pc) != null) return true;
        for (int i = frames.Count - 1; i >= boundary; --i)
            if (FindCatch(frames[i].Function.Image.Code!, frames[i].Pc) != null) return true;
        return false;
    }

    private void FinishAbortedDestructor()
    {
        abortAfterDestructors = true;
        FinishFailedDestructor(DestructorBoundary());
    }

    private void FinishFailedDestructor(int boundary)
    {
        int previousInsertion = cleanupInsertion;
        cleanupInsertion = objectReleaseStack.Count;
        try
        {
            CleanPendingArguments();
            CleanDelegateReturn();
            bool caller = false;
            while (frames.Count >= boundary)
            {
                CleanLocals(State.Function.Image.Code!, State.FramePointer, null, caller);
                CleanArguments(State.Function.Image, State.FramePointer);
                RestoreCaller();
                caller = true;
            }
        }
        finally { cleanupInsertion = previousInsertion; }
        // The saved caller stack includes the synthetic receiver argument.
        State.StackPointer += 2;
        State.ExceptionDescription = null;
        State.HostException = null;
        State.Status = VmRunStatus.Running;
    }

    private static ImageTryCatch? FindCatch(ImageCode code, int pc)
    {
        ImageTryCatch? result = null;
        foreach (var item in code.TryCatch)
        {
            if ((uint)pc < item.TryPosition) break;
            if ((uint)pc < item.CatchPosition) result = item;
        }
        return result;
    }

    private void UnwindAll()
    {
        if (State.SegmentIndex < 0) return;
        int previousInsertion = cleanupInsertion;
        cleanupInsertion = objectReleaseStack.Count;
        try
        {
            bool caller = State.Status == VmRunStatus.Exception &&
                (pendingCleanup != null || State.HostException != null);
            CleanDelegateReturn();
            CleanPendingArguments();
            while (true)
            {
                CleanLocals(State.Function.Image.Code!, State.FramePointer, null, caller);
                CleanArguments(State.Function.Image, State.FramePointer);
                if (frames.Count == 0) break;
                RestoreCaller();
                if (arrayCleanups.Count != 0 && arrayCleanups[^1].Depth >= frames.Count)
                {
                    // Reset has no outer dispatcher. Complete this nested
                    // factory and preceding releases before its caller.
                    cleanupInsertion = -1;
                    try { DrainObjectReleases(); }
                    finally { cleanupInsertion = objectReleaseStack.Count; }
                }
                caller = true;
            }
        }
        finally { cleanupInsertion = previousInsertion; }
        ClearArraySorts();
        ClearArrayValues();
        ClearScriptObjectAssignments();
        DrainObjectReleases();
        State.SegmentIndex = -1;
        State.FramePointer = null;
        State.StackPointer = null;
    }

    private void RestoreCaller(bool preserveArrayAtDepth = false)
    {
        int index = frames.Count - 1;
        Frame frame = frames[index];
        frames.RemoveAt(index);
        if (frame.ArrayCallback) ClearArraySorts(index);
        ClearArrayValues(index + (preserveArrayAtDepth ? 1 : 0));
        ClearScriptObjectAssignments(index + (preserveArrayAtDepth ? 1 : 0));
        State.Function = frame.Function;
        State.Pc = frame.Pc;
        State.FramePointer = frame.FramePointer;
        State.StackPointer = frame.StackPointer;
        State.SegmentIndex = frame.Segment;
    }

    private void CleanPendingArguments()
    {
        if (pendingCleanup is not { } pending) return;
        pendingCleanup = null;
        CleanArguments(pending.Image, State.StackPointer);
    }

    private void CleanLocals(ImageCode code, uint* fp, ImageTryCatch? caught, bool caller)
    {
        // A caller's PC points past a call that has not returned. In the active
        // frame failed instructions normally leave PC at their first DWORD.
        uint scopePosition = (uint)State.Pc;
        uint livePosition = (caller || State.Status == VmRunStatus.Exception) && scopePosition != 0
            ? scopePosition - 1 : scopePosition;
        for (int index = 0; index < code.Locals.Length; ++index)
        {
            var local = code.Locals[index];
            if (local.Offset <= 0 || (local.Type.Flags & 1) != 0 ||
                (local.Type.Id & 0x1c000000) == 0 ||
                ActiveLocal(code, local.Offset, scopePosition) != index) continue;
            // Temporaries have no declaration and must be cleaned even when
            // their slot was previously used by a pre-try local.
            if (caught is { } handler && local.Name.Length != 0 && local.DeclaredAt < handler.TryPosition)
                continue;
            if (local.OnHeap)
            {
                uint* slot = fp - local.Offset;
                nint value = VmState.Read<nint>(slot);
                if (value == 0) continue;
                FreeOwnedValue(local.Type, value);
                VmState.Write(slot, (nint)0);
            }
            else if (IsLiveValue(code, local.Offset, livePosition))
            {
                int id = local.Type.Id & ~0x60000000;
                int dense = VmState.Read<int>((void*)State.Image.GetTypeCell(id));
                var type = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid owned value type.");
                if (strings != null && type.Image.Name == "string" && type.Image.Namespace.Length == 0)
                    strings.Destroy(fp - local.Offset);
                else if ((type.Image.Flags & 0xau) != 0xau || type.Image.Behaviours[5] >= 0)
                    throw new InvalidDataException($"Object cleanup is not available for {type.Image.Name}.");
            }
        }
    }

    internal static int ActiveLocal(ImageCode code, int offset, uint position)
    {
        int active = -1;
        for (int i = 0; i < code.Locals.Length; ++i)
        {
            var local = code.Locals[i];
            if (local.Offset != offset || !IsInScope(code, local, position)) continue;
            if (active < 0 || local.DeclaredAt > code.Locals[active].DeclaredAt ||
                (local.DeclaredAt == code.Locals[active].DeclaredAt && local.Name.Length != 0 && code.Locals[active].Name.Length == 0))
                active = i;
        }
        return active;
    }

    private static bool IsInScope(ImageCode code, ImageLocal local, uint position)
    {
        if (local.DeclaredAt > position) return false;
        bool found = local.Name.Length == 0 || !code.Lifetimes.Any(e =>
            e.Option == 4 && e.Offset == local.Offset && e.Position == local.DeclaredAt);
        int level = 0;
        foreach (var entry in code.Lifetimes)
        {
            if (entry.Position < local.DeclaredAt) continue;
            if (entry.Position > position) break;
            if (!found && entry.Position == local.DeclaredAt && entry.Option != 4) continue;
            found = true;
            if (entry.Option == 2) ++level;
            else if (entry.Option == 3 && --level < 0) return false;
        }
        return true;
    }

    internal static bool IsLiveValue(ImageCode code, int offset, uint position)
    {
        int balance = 0, closedBlocks = 0;
        for (int i = code.Lifetimes.Length - 1; i >= 0; --i)
        {
            var entry = code.Lifetimes[i];
            if (entry.Position > position) continue;
            if (entry.Option == 3) { ++closedBlocks; continue; }
            if (entry.Option == 2) { if (closedBlocks > 0) --closedBlocks; continue; }
            if (closedBlocks != 0 || entry.Offset != offset) continue;
            if (entry.Option == 0) --balance;
            else if (entry.Option == 1) ++balance;
        }
        return balance > 0;
    }

    private void CleanArguments(ImageFunction function, uint* fp)
    {
        if (function.DontCleanUpOnException) return;
        int offset = (function.HasThis ? 2 : 0) + (function.ReturnOnStack ? 2 : 0);
        foreach (var parameter in function.Parameters)
        {
            int id = parameter.Type.Id;
            bool reference = (parameter.Modifiers & 3) != 0 || (parameter.Type.Flags & 1) != 0;
            bool dynamicType = (parameter.Type.Flags & 32) != 0;
            bool objectType = id != -1 && (id & 0x1c000000) != 0;
            if (objectType && !reference)
            {
                uint* slot = fp + offset;
                nint value = VmState.Read<nint>(slot);
                if (value != 0)
                {
                    FreeOwnedValue(parameter.Type, value);
                    VmState.Write(slot, (nint)0);
                }
            }
            offset += (dynamicType ? 1 : 0) + (reference || objectType || id is 5 or 9 or 11 ? 2 : 1);
        }
    }

    private void FreeOwnedValue(ImageDataType dataType, nint value)
    {
        int id = dataType.Id & ~0x60000000;
        int dense = VmState.Read<int>((void*)State.Image.GetTypeCell(id));
        var type = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid owned value type.");
        if ((type.Image.Flags & 0x02000000u) != 0)
        {
            FreeListBuffer(value);
            return;
        }
        if (type.Image.Category == 4 || type.Image.Id == -2)
        {
            ReleaseFunctionReference(value);
            return;
        }
        if (type.Image.Name == "array" && type.Image.Namespace.Length == 0)
        {
            BeginArrayRelease(value);
            return;
        }
        if ((type.Image.Flags & 0x40001u) == 0x40001u) return;
        if ((type.Image.Flags & 0x200000u) != 0)
        {
            ReleaseScriptObject(value);
            return;
        }
        if (type.Image.Name == "string" && type.Image.Namespace.Length == 0)
        {
            (strings ?? throw new InvalidOperationException("Standard string storage is not registered.")).Destroy((void*)value);
            State.Image.Heap.FreePod(value);
            return;
        }
        if ((dataType.Flags & 4) != 0 || (type.Image.Flags & 0xau) != 0xau || type.Image.Behaviours[5] >= 0)
            throw new InvalidDataException($"Object cleanup is not available for {type.Image.Name}.");
        State.Image.Heap.FreePod(value);
    }
}
