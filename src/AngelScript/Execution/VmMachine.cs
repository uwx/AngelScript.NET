using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using AngelScript.Compilation;
using AngelScript.StandardLibrary;

[assembly: AngelScript.Execution.ValidateVmOpcodeHandlers]

namespace AngelScript.Execution;

// The interpreter never calls itself for a script call. Each frame retains the
// caller's exact stack pointer, including when a callee moves to a new segment.
internal sealed unsafe partial class VmMachine : IDisposable
{
    private const int SuspendRequested = 1;
    private const int AbortRequested = 2;
    private readonly VmStack stack;
    private readonly nuint maxStackBytes;
    private readonly int maxCallDepth;
    private readonly ScriptDispatchMode dispatchMode;
    private readonly VmHostBinding[] hostBindings;
    private readonly Utf8StringStorage? strings;
    private readonly VmArrayOperations? arrays;
    private readonly ScriptEngine? engine;
    private readonly List<Frame> frames = [];
    private readonly List<nint> failedFactoryReturns = [];
    private int[] importTargets;
    private bool explicitImportTargets;
    private readonly PendingList<ArraySortContinuation> arraySorts;
    private bool pendingContinuations;

    // Adds and inserts can happen from nested callbacks. Removal deliberately
    // leaves the flag set until the dispatcher has rechecked all continuations.
    private readonly struct PendingList<T>(VmMachine owner)
    {
        private readonly List<T> items = [];
        internal int Count => items.Count;
        internal T this[int index] { get => items[index]; set => items[index] = value; }
        internal bool Contains(T item) => items.Contains(item);
        internal void Add(T item) { items.Add(item); owner.pendingContinuations = true; }
        internal void Insert(int index, T item) { items.Insert(index, item); owner.pendingContinuations = true; }
        internal void RemoveAt(int index) => items.RemoveAt(index);
        internal void EnsureCapacity(int capacity) => items.EnsureCapacity(capacity);
    }

    private void RetainFailedFactoryReturn(nint handle) => failedFactoryReturns.Add(handle);

    private void ReleaseFailedFactoryReturns()
    {
        foreach (nint handle in failedFactoryReturns) arrays!.Release(handle);
        failedFactoryReturns.Clear();
    }

    private sealed class ArraySortContinuation(VmArrayStorage storage, nint handle, LinkedFunction callback, nint cell, nint receiver, int depth, uint start, uint end, bool objectMethod = false, bool ascending = true)
    {
        internal readonly VmArrayStorage Storage = storage;
        internal readonly nint Handle = handle;
        internal readonly LinkedFunction Callback = callback;
        internal readonly nint Cell = cell;
        internal readonly nint Receiver = receiver;
        internal readonly int Depth = depth;
        internal readonly uint End = end;
        internal readonly bool ObjectMethod = objectMethod;
        internal readonly bool Ascending = ascending;
        internal uint I = start, Best = start, J = start + 1;
        internal bool Awaiting;
        internal bool Finding, Equality, ComparingArrays;
        internal nint SearchValue, OtherHandle;
    }
    internal (nint Address, int Size)[] ArgumentCells = [];
    private LinkedFunction? pendingCleanup;
    private int requests;
    private int executing;
    private bool disposed;
    private bool resetting;
    private bool abortAfterDestructors;
    private bool singleStep;
    private bool prepared;
    private object? externalAssignment;

    private readonly struct Frame(LinkedFunction function, int pc, uint* fp, uint* sp, int segment, bool arrayCallback = false)
    {
        internal readonly LinkedFunction Function = function;
        internal readonly int Pc = pc;
        internal readonly uint* FramePointer = fp;
        internal readonly uint* StackPointer = sp;
        internal readonly int Segment = segment;
        internal readonly bool ArrayCallback = arrayCallback;
    }
    private ScriptStackFrame[]? deferredExceptionStack;

    internal ScriptStackFrame[] CaptureExceptionStack()
    {
        if (deferredExceptionStack != null) return deferredExceptionStack;
        var result = new ScriptStackFrame[frames.Count + 1];
        result[0] = ExceptionFrame(State.Function, State.Pc, pendingCleanup != null || State.HostException != null);
        for (int i = frames.Count - 1, destination = 1; i >= 0; --i, ++destination)
            result[destination] = ExceptionFrame(frames[i].Function, frames[i].Pc, true);
        return result;
    }

    private static ScriptStackFrame ExceptionFrame(LinkedFunction function, int pc, bool afterCall)
    {
        var code = function.Image.Code;
        int line = 0;
        string? section = code?.Section;
        if (afterCall && pc > 0) --pc;
        if (code != null)
        {
            foreach (var entry in code.Lines) if (entry.Position <= pc) line = entry.Line; else break;
            foreach (var entry in code.Sections) if (entry.Position <= pc) section = entry.Section; else break;
        }
        return new ScriptStackFrame(function.Image.Declaration, section, line & 0xfffff, line >> 20);
    }

    internal VmMachine(LinkedImage image, LinkedFunction initialFunction, nuint maxStackBytes, int maxCallDepth,
        VmHostBinding[]? hostBindings = null, Utf8StringStorage? strings = null, VmArrayOperations? arrays = null,
        ScriptDispatchMode dispatchMode = ScriptDispatchMode.Switch, ScriptEngine? engine = null)
    {
        if (maxCallDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxCallDepth));
        objectReleaseStack = new(this);
        objectAssignments = new(this);
        arrayReleases = new(this);
        arrayCleanups = new(this);
        arrayValues = new(this);
        arraySorts = new(this);
        stack = new VmStack(maxStackBytes, image.Heap.Allocations);
        this.maxStackBytes = maxStackBytes;
        this.maxCallDepth = maxCallDepth;
        this.dispatchMode = dispatchMode;
        this.hostBindings = hostBindings ?? [];
        this.strings = strings;
        this.engine = engine;
        this.arrays = arrays;
        importTargets = image.CaptureImportTargets();
        State = new VmState(this, image, stack, initialFunction);
    }

    internal VmState State { get; }

    internal void SetImportTargets(int[] targets)
    {
        importTargets = targets ?? throw new ArgumentNullException(nameof(targets));
        explicitImportTargets = true;
    }
    private int ImportTarget(LinkedFunction function) =>
        (uint)function.DenseId < (uint)importTargets.Length ? importTargets[function.DenseId] : 0;

    internal void Prepare(LinkedFunction function)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref executing) != 0 || resetting) throw new InvalidOperationException("The context is executing or resetting.");
        ArgumentNullException.ThrowIfNull(function);
        var functions = State.Image.DenseFunctions;
        if ((uint)function.DenseId >= (uint)functions.Length || !ReferenceEquals(functions[function.DenseId], function))
            throw new InvalidOperationException("The function belongs to a different runtime image owner.");
        var code = function.Image.Code ?? throw new InvalidOperationException("Function has no script bytecode.");
        Reset();
        if (!explicitImportTargets) importTargets = State.Image.CaptureImportTargets(importTargets);
        Volatile.Write(ref requests, 0);
        State.Function = function;
        State.Pc = 0;
        State.ValueRegister = 0;
        State.ObjectRegister = 0;
        State.ObjectTypeId = 0;
        State.ExceptionDescription = null;
        State.HostException = null;
        deferredExceptionStack = null;
        State.Status = VmRunStatus.Prepared;
        State.SegmentIndex = -1;
        State.FramePointer = null;
        State.StackPointer = null;
        pendingCleanup = null;
        externalAssignment = null;
        abortAfterDestructors = false;
        prepared = true;
        uint arguments = function.ArgumentWords;
        uint returnWords = 0;
        if (function.Image.ReturnOnStack)
        {
            int id = function.Image.ReturnType.Id & ~0x60000000;
            int dense = VmState.Read<int>((void*)State.Image.GetTypeCell(id));
            int size = (State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid return type.")).Image.Size;
            returnWords = checked(((uint)size + 3) / 4);
        }
        if (!stack.TryReserve(-1, null, checked(arguments + returnWords), checked((uint)code.StackNeeded), out int segment, out uint* fp))
        {
            State.Fail("Stack overflow");
            return;
        }
        new Span<uint>(fp, checked((int)(arguments + returnWords))).Clear();
        if (returnWords != 0) VmState.Write(fp + (function.Image.HasThis ? 2 : 0), (nint)(fp + arguments));
        State.SegmentIndex = segment;
        State.FramePointer = fp;
        State.StackPointer = fp - code.VariableSpace;
        ClearHeapLocals(function, fp);
    }

    internal void RequestSuspend() => Interlocked.Or(ref requests, SuspendRequested);
    internal void Abort() => Interlocked.Or(ref requests, AbortRequested);

    internal VmRunStatus Execute()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (resetting) throw new InvalidOperationException("The context is resetting.");
        if (!prepared) throw new InvalidOperationException("The context has not been prepared.");
        if (Interlocked.CompareExchange(ref executing, 1, 0) != 0) throw new InvalidOperationException("The context is already executing.");
        try
        {
            if (State.Status is VmRunStatus.Exception or VmRunStatus.Aborted or VmRunStatus.Finished) return State.Status;
            State.Status = VmRunStatus.Running;
            bool firstChunk = true;
            while (PrepareNextInstruction())
            {
                if (!firstChunk && CheckRequests())
                {
                    if (State.Status == VmRunStatus.Aborted && DestructorBoundary() != 0)
                    {
                        FinishAbortedDestructor();
                        firstChunk = true;
                        continue;
                    }
                    if (State.Status == VmRunStatus.Suspended && DestructorBoundary() != 0)
                        State.Status = VmRunStatus.Running;
                    else break;
                }
                firstChunk = false;
                if (dispatchMode == ScriptDispatchMode.Threaded) DispatchThreaded(State, 64);
                else DispatchSwitch(State, 64);
            }
            if ((State.Status is VmRunStatus.Aborted or VmRunStatus.Exception) && automaticSweepActive)
                DrainObjectReleases();
            return State.Status;
        }
        finally { Volatile.Write(ref executing, 0); }
    }

    // True when continuation queues, the automatic sweep, an external
    // assignment or a pending abort need servicing before the next instruction.
    // Kept tiny and inlinable so the generated dispatch loop can skip the call
    // to PrepareNextInstruction in the overwhelmingly common case.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal bool NeedsPreparation() =>
        State.Status != VmRunStatus.Running || pendingContinuations || automaticSweepActive ||
        externalAssignment != null || abortAfterDestructors || (arrays != null && arrays.HasPendingReleases);

    // Continuations must be serviced between instructions, including inside a
    // threaded chunk. They may enter script frames or finish the outer operation.
    private bool PrepareNextInstruction()
    {
        // Processing the queues is the dominant per-instruction cost when there
        // is nothing to do, so the empty case is checked first.
        if (!NeedsPreparation()) return true;
        while (State.Status == VmRunStatus.Running)
        {
            ProcessObjectReleases();
            bool releaseReady = true, sortReady = true, valuesReady = true, copyReady = true, sweepReady = true, cleanupReady = true;
            try
            {
                releaseReady = ProcessArrayReleases();
                if (releaseReady) sweepReady = ProcessAutomaticSweep();
                if (releaseReady && sweepReady) cleanupReady = ProcessArrayCleanups();
                if (releaseReady && sweepReady && cleanupReady) copyReady = ProcessScriptObjectAssignments();
                if (releaseReady && sweepReady && cleanupReady && copyReady) valuesReady = ProcessArrayValues();
                if (releaseReady && sweepReady && cleanupReady && copyReady && valuesReady) sortReady = ProcessArraySort();
            }
            catch (Exception exception) { State.HostException = exception; State.Fail(exception.Message); }
            if (State.Status == VmRunStatus.Exception) ResumeCaughtException();
            if (State.Status != VmRunStatus.Running) return false;
            if (externalAssignment != null && !ScriptObjectAssignmentPending(externalAssignment))
            {
                externalAssignment = null;
                State.Status = VmRunStatus.Finished;
                return false;
            }
            // A continuation can enqueue another continuation while it runs.
            // Clear the conservative flag only after checking every list again.
            pendingContinuations = objectReleaseStack.Count != 0 || objectAssignments.Count != 0 ||
                arrayReleases.Count != 0 || arrayCleanups.Count != 0 || arrayValues.Count != 0 || arraySorts.Count != 0;
            if (!releaseReady || !sweepReady || !cleanupReady || !copyReady || !sortReady || !valuesReady) continue;
            if (abortAfterDestructors && objectReleaseStack.Count == 0)
            {
                State.Status = VmRunStatus.Aborted;
                return false;
            }
            return true;
        }
        return false;
    }

    internal bool FinishInstruction()
    {
        if (State.Status == VmRunStatus.Exception) ResumeCaughtException();
        if (State.Status == VmRunStatus.Aborted && DestructorBoundary() != 0) FinishAbortedDestructor();
        if (State.Status == VmRunStatus.Suspended && DestructorBoundary() != 0) State.Status = VmRunStatus.Running;
        return State.Status == VmRunStatus.Running;
    }

    // Out of line: building the message inside the dispatcher would add a string
    // format, an allocation and their temporaries to its already huge frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private InvalidDataException UnknownOpcode() => new($"No managed opcode handler for {(VmOpcode)(byte)State.Instruction} at {State.Function.Image.Declaration} DWORD {State.Pc}.");

    // Cleanup has its own exception and destructor-boundary processing.
    private void Step()
    {
        bool wasSingleStep = singleStep;
        singleStep = true;
        try
        {
            if (dispatchMode == ScriptDispatchMode.Threaded) DispatchThreaded(State, 1);
            else DispatchSwitch(State, 1);
        }
        finally { singleStep = wasSingleStep; }
    }

    internal void PrepareObjectAssignment(nint destination, nint source, int typeDense)
    {
        if (!prepared || State.Status != VmRunStatus.Prepared || State.FramePointer == null)
            throw new InvalidOperationException("The assignment context is not prepared.");
        externalAssignment = BeginScriptObjectAssignment(destination, source, typeDense);
    }

    // Every SUSPEND polls for abort/suspend, so the no-request case is kept
    // small and inlinable. The rare paths (state transition and clearing the
    // suspend flag) stay out of line to keep the dispatcher compact.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool CheckRequests()
    {
        if (Volatile.Read(ref requests) == 0) return false;
        return CheckRequestsSlow();
    }

    private bool CheckRequestsSlow()
    {
        int flags = Volatile.Read(ref requests);
        if ((flags & AbortRequested) != 0) { State.Status = VmRunStatus.Aborted; return true; }
        if ((flags & SuspendRequested) != 0)
        {
            Interlocked.And(ref requests, ~SuspendRequested);
            State.Status = VmRunStatus.Suspended;
            return true;
        }
        return false;
    }

    private void Enter(LinkedFunction function)
    {
        var s = State;
        if (function.Image.Code is null) throw new InvalidDataException("A script call targets a non-script function.");
        if (frames.Count + 1 >= maxCallDepth)
        {
            pendingCleanup = function;
            s.Fail("Stack overflow");
            return;
        }
        if (!stack.TryReserve(s.SegmentIndex, s.StackPointer, function.ArgumentWords, function.StackNeeded, out int segment, out uint* fp))
        {
            pendingCleanup = function;
            s.Fail("Stack overflow");
            return;
        }
        try { frames.Add(new Frame(s.Function, s.Pc, s.FramePointer, s.StackPointer, s.SegmentIndex)); }
        catch (OutOfMemoryException) { pendingCleanup = function; s.Fail("Stack overflow"); return; }
        s.Function = function;
        s.Pc = 0;
        s.SegmentIndex = segment;
        s.FramePointer = fp;
        s.StackPointer = fp - function.VariableSpace;
        if (function.HeapLocalOffsets.Length != 0) ClearHeapLocals(function, fp);
    }

    private void Return(ushort words)
    {
        var s = State;
        int index = frames.Count - 1;
        if (index < 0) { s.Status = VmRunStatus.Finished; return; }
        Frame frame = frames[index];
        frames.RemoveAt(index);
        s.Function = frame.Function;
        s.Pc = frame.Pc;
        s.FramePointer = frame.FramePointer;
        s.StackPointer = frame.StackPointer + (frame.ArrayCallback ? 0 : words);
        s.SegmentIndex = frame.Segment;
    }

    internal bool ContainsLiveAddress(nuint address, nuint bytes)
    {
        static bool InFrame(nuint value, nuint length, uint* sp, uint* fp, LinkedFunction function)
        {
            nuint start = (nuint)sp;
            nuint end = (nuint)(fp + function.ArgumentWords);
            return value >= start && value <= end && length <= end - value;
        }
        if (InFrame(address, bytes, State.StackPointer, State.FramePointer, State.Function)) return true;
        foreach (var frame in frames)
            if (InFrame(address, bytes, frame.StackPointer, frame.FramePointer, frame.Function)) return true;
        foreach (var cell in ArgumentCells)
        {
            nuint start = (nuint)cell.Address, size = (nuint)cell.Size;
            if (cell.Address != 0 && address >= start && bytes <= size && address - start <= size - bytes) return true;
        }
        return State.Image.ContainsGlobal(address, bytes) || State.Image.Heap.Contains(address, bytes) ||
            (strings?.Contains(address, bytes) ?? false) || (arrays?.Contains(address, bytes) ?? false);
    }

    private static void ClearHeapLocals(LinkedFunction function, uint* fp)
    {
        foreach (int offset in function.HeapLocalOffsets) VmState.Write(fp - offset, (nint)0);
    }

    [VmOpcode("SUSPEND")]
    private void HandleSUSPEND(VmOpcode op, VmState s)
    {
                ++s.Pc;
                CheckRequests();
                return;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SetV4")]
    private int HandleSetV4(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.ArgOperand(pc)); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SetG4")]
    private int HandleSetG4(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)s.ArgOperandPointer(pc), s.Code[pc + 3]); return pc + 4;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyVtoR4")]
    private int HandleCpyVtoR4(VmOpcode op, VmState s, int pc)
    {
                s.Low32 = s.Load<uint>(s.ArgA(pc)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyRtoV4")]
    private int HandleCpyRtoV4(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.Low32); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshV4")]
    private int HandlePshV4(VmOpcode op, VmState s, int pc)
    {
                s.Push32(s.Load<uint>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDi")]
    private int HandleADDi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(s.Load<int>(s.ArgB(pc)) + s.Load<int>(s.ArgC(pc)))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SUBIi")]
    private int HandleSUBIi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(s.Load<int>(s.ArgB(pc)) - (int)s.Code[pc + 2])); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDIi")]
    private int HandleADDIi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(s.Load<int>(s.ArgB(pc)) + (int)s.Code[pc + 2])); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("IncVi")]
    private int HandleIncVi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(s.Load<int>(s.ArgA(pc)) + 1)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CMPi")]
    private int HandleCMPi(VmOpcode op, VmState s, int pc)
    {
                s.Low32 = unchecked((uint)Compare(s.Load<int>(s.ArgA(pc)), s.Load<int>(s.ArgB(pc)))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CMPIi")]
    private int HandleCMPIi(VmOpcode op, VmState s, int pc)
    {
                s.Low32 = unchecked((uint)Compare(s.Load<int>(s.ArgA(pc)), unchecked((int)s.ArgOperand(pc)))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JMP")]
    private int HandleJMP(VmOpcode op, VmState s, int pc)
    {
                return pc + 2 + unchecked((int)s.ArgOperand(pc));
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JZ")]
    private int HandleJZ(VmOpcode op, VmState s, int pc)
    {
                return Branch(s, pc, unchecked((int)s.Low32) == 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JNZ")]
    private int HandleJNZ(VmOpcode op, VmState s, int pc)
    {
                return Branch(s, pc, unchecked((int)s.Low32) != 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JS")]
    private int HandleJS(VmOpcode op, VmState s, int pc)
    {
                return Branch(s, pc, unchecked((int)s.Low32) < 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JNS")]
    private int HandleJNS(VmOpcode op, VmState s, int pc)
    {
                return Branch(s, pc, unchecked((int)s.Low32) >= 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JP")]
    private int HandleJP(VmOpcode op, VmState s, int pc)
    {
                return Branch(s, pc, unchecked((int)s.Low32) > 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JNP")]
    private int HandleJNP(VmOpcode op, VmState s, int pc)
    {
                return Branch(s, pc, unchecked((int)s.Low32) <= 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CALL")]
    private void HandleCALL(VmOpcode op, VmState s)
    {
            {
                if (CheckRequests()) return;
                int target = checked((int)s.Operand);
                s.Pc += 2;
                Enter(s.Image.DenseFunctions[target] ?? throw new InvalidDataException("Invalid script call target."));
                return;
            }
    }

    [VmOpcode("CALLINTF")]
    private void HandleCALLINTF(VmOpcode op, VmState s)
    {
            {
                if (CheckRequests()) return;
                var function = s.Image.DenseFunctions[checked((int)s.Operand)] ?? throw new InvalidDataException("Invalid virtual call target.");
                nint receiver = VmState.Read<nint>(s.StackPointer);
                s.Pc += 2;
                if (receiver == 0) { pendingCleanup = function; s.Fail("Null pointer access"); return; }
                var target = ResolveVirtual(function, receiver);
                if (target != null) Enter(target);
                return;
            }
    }

    [VmOpcode("CALLSYS")]
    [VmOpcode("Thiscall1")]
    private void HandleCALLSYS(VmOpcode op, VmState s)
    {
            {
                var function = s.Image.DenseFunctions[checked((int)s.Operand)] ?? throw new InvalidDataException("Invalid host call target.");
                if (NeedsAutomaticSweepForHost(function) && DeferForAutomaticSweep(2)) return;
                InvokeHost(function);
                s.Pc += 2;
                if (s.Status == VmRunStatus.Running && automaticArrayRegistration == 0) CheckRequests();
                return;
            }
    }

    [VmOpcode("CALLBND")]
    private void HandleCALLBND(VmOpcode op, VmState s)
    {
            {
                if (CheckRequests()) return;
                int target = checked((int)s.Operand);
                var imported = s.Image.DenseFunctions[target] ?? throw new InvalidDataException("Invalid import target.");
                int binding = ImportTarget(imported);
                if (binding == 0) { s.Pc += 2; pendingCleanup = imported; s.Fail("Unbound function called"); }
                else
                {
                    var bound = s.Image.DenseFunctions[binding] ?? throw new InvalidDataException("Invalid bound target.");
                    if (bound.Image.Kind == 0 && NeedsAutomaticSweepForHost(bound) && DeferForAutomaticSweep(2)) return;
                    s.Pc += 2;
                    if (bound.Image.Kind == 0)
                    {
                        InvokeHost(bound);
                        if (s.Status == VmRunStatus.Running && automaticArrayRegistration == 0) CheckRequests();
                    }
                    else Enter(bound);
                }
                return;
            }
    }

    [VmOpcode("CallPtr")]
    private void HandleCallPtr(VmOpcode op, VmState s)
    {
            {
                if (CheckRequests()) return;
                nint cell = s.Load<nint>(s.A);
                if (cell == 0)
                {
                    int signature = s.Function.IndirectCallSignatures![s.Pc];
                    pendingCleanup = s.Image.DenseFunctions[signature] ?? throw new InvalidDataException("Invalid function handle signature.");
                    ++s.Pc;
                    s.Fail("Unbound function called");
                    return;
                }
                ValidateFunctionCell(cell);
                bool isDelegate = s.Image.Heap.TryGetDelegate(cell, out int delegateTarget, out nint receiver);
                int denseId = isDelegate ? delegateTarget : VmState.Read<int>((void*)cell);
                var function = s.Image.DenseFunctions[denseId] ?? throw new InvalidDataException("Invalid function handle.");
                if (function.Image.Kind == 5)
                {
                    int binding = ImportTarget(function);
                    if (binding == 0) { ++s.Pc; pendingCleanup = function; s.Fail("Unbound function called"); return; }
                    function = s.Image.DenseFunctions[binding] ?? throw new InvalidDataException("Invalid bound target.");
                }
                if (!isDelegate && function.Image.Kind == 0 && NeedsAutomaticSweepForHost(function) && DeferForAutomaticSweep(2)) return;
                ++s.Pc;
                if (isDelegate)
                {
                    s.Push64(unchecked((ulong)(nuint)receiver));
                    if (receiver == 0) { pendingCleanup = function; s.Fail("Null pointer access"); return; }
                    if (function.Image.Kind is 2 or 3)
                    {
                        var resolved = ResolveVirtual(function, receiver);
                        if (resolved == null) return;
                        function = resolved;
                    }
                }
                if (function.Image.Kind == 0)
                {
                    InvokeHost(function);
                    if (s.Status == VmRunStatus.Running && automaticArrayRegistration == 0) CheckRequests();
                }
                else Enter(function);
                return;
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("RET")]
    private void HandleRET(VmOpcode op, VmState s)
    {
                Return(s.U0);
                return;
    }

    [VmOpcode("STR")]
    private void HandleSTR(VmOpcode op, VmState s) => throw new InvalidDataException("Obsolete STR opcode cannot execute.");


    private LinkedFunction? ResolveVirtual(LinkedFunction function, nint receiver)
    {
        var type = State.Image.DenseTypes[State.Image.Heap.ScriptType(receiver)] ?? throw new InvalidDataException("Invalid receiver type.");
        // Call sites are overwhelmingly monomorphic; the last resolution is
        // reused while the receiver type matches.
        if (function.VirtualCache is { } cached && ReferenceEquals(cached.ReceiverType, type)) return cached.Target;
        int slot = function.Image.VirtualSlot;
        if (function.Image.Kind == 2)
        {
            bool found = false;
            foreach (var item in type.Image.Interfaces)
                if (item.TypeId == function.Image.ObjectType) { slot += item.VtableOffset; found = true; break; }
            if (!found) { pendingCleanup = function; State.Fail("Null pointer access"); return null; }
        }
        if ((uint)slot >= (uint)type.VirtualFunctions.Length)
            throw new InvalidDataException("Invalid virtual function slot.");
        var target = State.Image.DenseFunctions[type.VirtualFunctions[slot]] ?? throw new InvalidDataException("Invalid virtual function.");
        function.VirtualCache = new VirtualTarget(type, target);
        return target;
    }

    private void InvokeHost(LinkedFunction function)
    {
        var s = State;
        var route = function.HostRoute ?? CreateHostRoute(function);
        if (route.Kind == 1 && function.HostBinding == null && (uint)function.SystemTarget >= (uint)hostBindings.Length)
            throw new InvalidDataException($"No managed system binding for {function.Image.Declaration}.");
        if (route.HasThis && VmState.Read<nuint>(s.StackPointer) == 0)
        {
            pendingCleanup = function;
            s.Fail("Null pointer access");
            return;
        }
        bool deferredArrayFactory = false;
        try
        {
            if (route.Kind == 1) InvokeBinding(function);
            else if (route.Kind == 2) InvokeIntrinsic(function, function.Image.System!.Id);
            else if (route.ArrayOperation is { } operation) deferredArrayFactory = InvokeArrayOperation(function, operation);
            else VmStringOperations.Invoke(s, function, strings ?? throw new InvalidOperationException("Standard string storage is not registered."), route.ReceiverSize);
        }
        catch (Exception exception) { s.HostException = exception; s.Fail(exception.Message); }
        if (route.Cleanup.Length != 0) CleanupHostArguments(function, route);
        uint words = route.Words;
        if (route.Variadic)
        {
            uint returnWords = function.Image.ReturnOnStack ? 2u : 0u;
            uint count = s.StackPointer[returnWords];
            words = checked(returnWords + count * 3);
        }
        if (deferredArrayFactory) automaticArrayStackWords = words;
        else s.StackPointer += words;
    }

    // Everything about a system call that depends only on its declaration is
    // resolved once; the per-call path then avoids repeated identity lookups.
    private VmHostRoute CreateHostRoute(LinkedFunction function)
    {
        var system = function.Image.System ?? throw new InvalidDataException($"No managed system binding for {function.Image.Declaration}.");
        if (system.Kind is not (1 or 2 or 3))
            throw new InvalidDataException($"No managed system binding for {function.Image.Declaration}.");
        VmArrayOperations.Operation? arrayOperation = null;
        if (system.Kind == 3 && VmArrayOperations.TryGetOperation(system.Id, out var operation))
        {
            if (operation == VmArrayOperations.Operation.TemplateCallback)
                throw new InvalidDataException($"Compiler-only array template callback cannot be executed: {function.Image.Declaration}.");
            arrayOperation = operation;
        }
        // Template factory system functions retain an objectType in metadata,
        // but are global calls; their first stack argument is the hidden type.
        bool hasThis = function.Image.HasThis && !(arrayOperation is { } factory && VmArrayOperations.IsFactory(factory));
        var cleanup = new VmHostCleanup[system.Cleanup.Length];
        for (int i = 0; i < cleanup.Length; ++i)
        {
            var entry = system.Cleanup[i];
            int dense = VmState.Read<int>((void*)State.Image.GetTypeCell(entry.TypeId));
            var type = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid system cleanup type.");
            bool isString = type.Image.Name == "string" && type.Image.Namespace.Length == 0 && entry.Operation is 1 or 2;
            cleanup[i] = new VmHostCleanup(entry.Offset, isString ? VmHostCleanupAction.DestroyString :
                entry.Operation == 1 ? VmHostCleanupAction.Free : VmHostCleanupAction.Unsupported);
        }
        uint words = checked((uint)function.Image.ArgumentSpace + (hasThis ? 2u : 0u) + (function.Image.ReturnOnStack ? 2u : 0u));
        int receiverSize = 0;
        if (function.Image.HasThis)
            foreach (var type in State.Image.Image.Types)
                if (type.Id == function.Image.ObjectType) { receiverSize = type.Size; break; }
        var route = new VmHostRoute(system.Kind, arrayOperation, hasThis, words, receiverSize,
            system.Kind == 3 && VmStringVariadic.Supports(system.Id), cleanup);
        function.HostRoute = route;
        return route;
    }

    private void CleanupHostArguments(LinkedFunction function, VmHostRoute route)
    {
        var s = State;
        uint* args = s.StackPointer + (route.HasThis ? 2 : 0) + (function.Image.ReturnOnStack ? 2 : 0);
        foreach (var cleanup in route.Cleanup)
        {
            nint value = VmState.Read<nint>(args + cleanup.Offset);
            if (cleanup.Action == VmHostCleanupAction.DestroyString)
            {
                if (value != 0) (strings ?? throw new InvalidOperationException("Standard string storage is not registered.")).Destroy((void*)value);
            }
            else if (cleanup.Action == VmHostCleanupAction.Unsupported)
                throw new InvalidDataException($"Object argument cleanup is not available for {function.Image.Declaration}.");
            s.Image.Heap.FreePod(value);
        }
    }

    // Kept separate so the binding's by-value call record does not enlarge the
    // frame of every standard-library call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InvokeBinding(LinkedFunction function)
    {
        var binding = function.HostBinding ?? hostBindings[function.SystemTarget];
        if (binding.Invoke == null) throw new InvalidDataException($"The host binding for {function.Image.Declaration} has no thunk.");
        var call = new VmHostCall(this, State, function, binding);
        binding.Invoke(ref call);
    }

    // Returns true when a factory's collector registration was deferred to an
    // automatic sweep; the caller then leaves the arguments for the resumption.
    private bool InvokeArrayOperation(LinkedFunction function, VmArrayOperations.Operation operation)
    {
        var s = State;
        arrays?.CheckReentrantAccess(operation, s.StackPointer);
        switch (operation)
        {
            case VmArrayOperations.Operation.SortCallback:
                BeginArraySort(function);
                return false;
            case VmArrayOperations.Operation.SortAsc or VmArrayOperations.Operation.SortAscRange or
                VmArrayOperations.Operation.SortDesc or VmArrayOperations.Operation.SortDescRange
                when arrays != null && arrays.RequiresScriptComparison(VmState.Read<nint>(s.StackPointer)):
                BeginArrayObjectSort(operation is VmArrayOperations.Operation.SortAsc or VmArrayOperations.Operation.SortAscRange,
                    operation is VmArrayOperations.Operation.SortAscRange or VmArrayOperations.Operation.SortDescRange);
                return false;
            case VmArrayOperations.Operation.Find or VmArrayOperations.Operation.FindFrom
                when arrays != null && arrays.RequiresScriptComparison(VmState.Read<nint>(s.StackPointer)):
                BeginArrayObjectFind(operation == VmArrayOperations.Operation.FindFrom);
                return false;
            case VmArrayOperations.Operation.Equals
                when arrays != null && arrays.RequiresScriptComparison(VmState.Read<nint>(s.StackPointer)):
                BeginArrayObjectEquals();
                return false;
            case VmArrayOperations.Operation.Release:
                BeginArrayRelease(VmState.Read<nint>(s.StackPointer));
                return false;
        }
        if (TryBeginArrayRemoval(operation) || TryBeginArrayValues(operation)) return false;
        var arrayHeap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        bool factory = VmArrayOperations.IsFactory(operation);
        nint initialValue = operation == VmArrayOperations.Operation.FactoryValue ? VmState.Read<nint>(s.StackPointer + 3) : 0;
        VmArrayOperations.Invoke(s, function, operation, arrayHeap, strings, deferFactoryCollector: factory);
        if (!factory) return false;
        try
        {
            if (arrayHeap.NeedsCollectorRegistration(s.ObjectRegister) && DeferForAutomaticSweep(5))
            {
                automaticArrayRegistration = s.ObjectRegister;
                automaticArrayInitialValue = initialValue;
                return true;
            }
            arrayHeap.CompleteVmConstruction(s.ObjectRegister);
            arrayHeap.InitializeFactoryValue(s.ObjectRegister, initialValue);
            return false;
        }
        catch
        {
            arrayHeap.Release(s.ObjectRegister);
            s.ObjectRegister = 0;
            throw;
        }
    }

    private void InvokeIntrinsic(LinkedFunction function, ulong id)
    {
        if (id == 2)
        {
            nint destination = VmState.Read<nint>(State.StackPointer);
            nint source = VmState.Read<nint>(State.StackPointer + 2);
            if (destination == 0 || source == 0) { State.Fail("Null pointer access"); return; }
            BeginScriptObjectAssignment(destination, source, State.Image.Heap.ScriptType(destination));
            State.ValueRegister = unchecked((ulong)(nuint)destination);
            return;
        }
        if (id != 18) throw new InvalidDataException($"Unsupported intrinsic {id} in {function.Image.Declaration}.");
        nint cell = VmState.Read<nint>(State.StackPointer);
        nint receiver = VmState.Read<nint>(State.StackPointer + 2);
        State.ObjectTypeId = 0;
        State.ObjectRegister = 0;
        if (cell == 0 || receiver == 0) return;
        ValidateFunctionCell(cell);
        int targetId = VmState.Read<int>((void*)cell);
        var target = State.Image.DenseFunctions[targetId] ?? throw new InvalidDataException("Invalid delegate target.");
        if (!target.Image.HasThis || State.Image.Heap.TryGetDelegate(cell, out _, out _))
            throw new InvalidDataException("Invalid delegate method.");
        var type = State.Image.DenseTypes[State.Image.Heap.ScriptType(receiver)] ?? throw new InvalidDataException("Invalid delegate receiver.");
        if ((type.Image.Flags & 0x200000u) == 0)
            throw new InvalidDataException("Delegate receiver is not a managed script object.");
        State.ObjectRegister = State.Image.Heap.AllocateDelegate(targetId, receiver);
        State.ObjectTypeId = -2;
    }

    private void BeginArraySort(LinkedFunction function)
    {
        var heap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        uint* args = State.StackPointer;
        nint handle = VmState.Read<nint>(args);
        var storage = heap.GetSortStorage(handle);
        nint cell = VmState.Read<nint>(args + 2);
        uint start = args[4], count = args[5];
        if (count < 2) return;
        if (start >= storage.Length) throw new IndexOutOfRangeException("Index out of bounds");
        uint end = (uint)Math.Min((ulong)storage.Length, (ulong)start + count);
        if (end - start < 2) return;
        if (cell == 0) throw new InvalidOperationException("Unbound function called");
        ValidateFunctionCell(cell);
        bool isDelegate = State.Image.Heap.TryGetDelegate(cell, out int delegateTarget, out nint receiver);
        var callback = State.Image.DenseFunctions[isDelegate ? delegateTarget : VmState.Read<int>((void*)cell)]!;
        if (callback.Image.Kind == 5)
        {
            int binding = ImportTarget(callback);
            callback = binding != 0 ? State.Image.DenseFunctions[binding]! : throw new InvalidOperationException("Unbound function called");
        }
        if (isDelegate && callback.Image.Kind is 2 or 3)
            callback = receiver != 0 ? ResolveVirtual(callback, receiver) ?? throw new InvalidOperationException("Null pointer access") : throw new InvalidOperationException("Null pointer access");
        if ((callback.Image.Code is null && callback.Image.Kind != 0) || callback.Image.HasThis != isDelegate || callback.Image.ReturnOnStack || callback.ArgumentWords != (isDelegate ? 6u : 4u))
            throw new NotSupportedException($"Array comparator {callback.Image.Declaration} has an unsupported call layout.");
        heap.AddRef(handle);
        AddFunctionReference(cell);
        try { arraySorts.Add(new ArraySortContinuation(storage, handle, callback, cell, receiver, frames.Count, start, end)); }
        catch { ReleaseFunctionReference(cell); heap.Release(handle); throw; }
    }

    private void BeginArrayObjectSort(bool ascending, bool range)
    {
        var heap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        uint* args = State.StackPointer;
        nint handle = VmState.Read<nint>(args);
        var storage = heap.GetSortStorage(handle);
        var callback = ArrayComparisonMethod(storage, false, out _)!;
        uint start = range ? args[2] : 0, count = range ? args[3] : storage.Length;
        if (count < 2) return;
        if (start >= storage.Length || count > storage.Length - start) throw new IndexOutOfRangeException("Index out of bounds");
        heap.AddRef(handle);
        try { arraySorts.Add(new ArraySortContinuation(storage, handle, callback, 0, 0, frames.Count, start, start + count, true, ascending)); }
        catch { heap.Release(handle); throw; }
    }

    private LinkedFunction? ArrayComparisonMethod(VmArrayStorage storage, bool find, out bool equality, bool allowMissing = false)
    {
        int id = storage.ElementType.TypeId;
        int dense = VmState.Read<int>((void*)State.Image.GetTypeCell(id & ~0x60000000));
        var subtype = State.Image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid array subtype.");
        LinkedFunction? equal = null, compare = null;
        bool equalAmbiguous = false, compareAmbiguous = false;
        foreach (int methodId in subtype.Image.Methods)
        {
            var candidate = State.Image.GetFunction(methodId);
            var method = candidate.Image;
            bool isEqual = find && method.Name == "opEquals" && method.ReturnType.Id == 1;
            bool isCompare = method.Name == "opCmp" && method.ReturnType.Id == 4;
            if ((!isEqual && !isCompare) || method.ReturnFlags != 0 || method.Parameters.Length != 1 ||
                (id & 0x20000000) != 0 && (method.Traits & 4) == 0) continue;
            var parameter = method.Parameters[0];
            bool inReference = (parameter.Modifiers & 1) != 0;
            bool handleParameter = (parameter.Type.Id & 0x40000000) != 0;
            if ((parameter.Type.Id & ~0x60000000) != (id & ~0x60000000) ||
                (inReference ? handleParameter || (id & 0x20000000) != 0 && (parameter.Modifiers & 4) == 0 :
                    !handleParameter || (id & 0x20000000) != 0 && (parameter.Type.Id & 0x20000000) == 0)) continue;
            if (isEqual) { if (equal != null) equalAmbiguous = true; else equal = candidate; }
            else { if (compare != null) compareAmbiguous = true; else compare = candidate; }
        }
        equality = find && equal != null && !equalAmbiguous;
        var callback = equality ? equal : compareAmbiguous ? null : compare;
        if (callback == null)
        {
            if (allowMissing) return null;
            bool ambiguous = find ? equalAmbiguous || compareAmbiguous : compareAmbiguous;
            string names = find ? "opEquals or opCmp" : "opCmp";
            throw new InvalidOperationException($"Type '{subtype.Image.Name}' {(ambiguous ? "has multiple matching" : "does not have a matching")} {names} method{(find ? "s" : "")}");
        }
        if (!callback.Image.HasThis || callback.Image.ReturnOnStack || callback.ArgumentWords != 4)
            throw new InvalidDataException($"Invalid array comparator layout: {callback.Image.Declaration}.");
        return callback;
    }

    private void BeginArrayObjectFind(bool from)
    {
        var heap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        uint* args = State.StackPointer;
        nint handle = VmState.Read<nint>(args);
        var storage = heap.GetSortStorage(handle);
        var callback = ArrayComparisonMethod(storage, true, out bool equality)!;
        uint start = from ? args[2] : 0;
        nint value = VmState.Read<nint>(args + (from ? 3 : 2));
        if (value == 0) throw new InvalidOperationException("Null pointer access");
        if (start >= storage.Length) { State.Low32 = uint.MaxValue; return; }
        heap.AddRef(handle);
        try
        {
            arraySorts.Add(new ArraySortContinuation(storage, handle, callback, 0, 0, frames.Count, start, storage.Length, true)
                { Finding = true, Equality = equality, SearchValue = value });
        }
        catch { heap.Release(handle); throw; }
    }

    private void BeginArrayObjectEquals()
    {
        var heap = arrays ?? throw new InvalidOperationException("Standard array storage is not registered.");
        nint handle = VmState.Read<nint>(State.StackPointer);
        nint otherHandle = VmState.Read<nint>(State.StackPointer + 2);
        var storage = heap.GetSortStorage(handle);
        var other = heap.GetSortStorage(otherHandle);
        if (storage.ElementType.TypeId != other.ElementType.TypeId || storage.Length != other.Length)
        {
            State.Low8 = 0;
            return;
        }
        if (storage.Length == 0) { State.Low8 = (byte)State.Image.Image.Abi.BoolTrue; return; }
        var callback = ArrayComparisonMethod(storage, true, out bool equality, allowMissing: true);
        if (callback == null)
        {
            bool equal = storage.ElementType.Kind == VmArrayElementKind.Handle;
            for (uint i = 0; equal && i < storage.Length; i++)
                equal = storage.ReferenceAt(i) == other.ReferenceAt(i);
            State.Low8 = (byte)(equal ? State.Image.Image.Abi.BoolTrue : 0);
            return;
        }
        heap.AddRef(handle);
        try { heap.AddRef(otherHandle); }
        catch { heap.Release(handle); throw; }
        try
        {
            arraySorts.Add(new ArraySortContinuation(storage, handle, callback, 0, 0, frames.Count, 0, storage.Length, true)
                { Finding = true, Equality = equality, ComparingArrays = true, OtherHandle = otherHandle });
        }
        catch { heap.Release(otherHandle); heap.Release(handle); throw; }
    }

    private bool ProcessArraySort()
    {
        if (arraySorts.Count == 0) return true;
        var sort = arraySorts[^1];
        if (frames.Count != sort.Depth) return true;
        if (sort.Finding)
        {
            if (sort.Awaiting)
            {
                bool equal = sort.Equality ? State.Low8 != 0 : State.Low32 == 0;
                sort.Awaiting = false;
                if (sort.ComparingArrays ? !equal : equal)
                {
                    State.Low32 = sort.ComparingArrays ? 0u : sort.I;
                    arraySorts.RemoveAt(arraySorts.Count - 1);
                    if (sort.OtherHandle != 0) arrays!.Release(sort.OtherHandle);
                    arrays!.Release(sort.Handle);
                    return true;
                }
                ++sort.I;
            }
            if (sort.I >= sort.End)
            {
                State.Low32 = sort.ComparingArrays ? (uint)State.Image.Image.Abi.BoolTrue : uint.MaxValue;
                arraySorts.RemoveAt(arraySorts.Count - 1);
                if (sort.OtherHandle != 0) arrays!.Release(sort.OtherHandle);
                arrays!.Release(sort.Handle);
                return true;
            }
        }
        else if (sort.Awaiting)
        {
            if (sort.ObjectMethod ? unchecked((int)State.Low32) < 0 : State.Low8 != 0) sort.Best = sort.J;
            sort.J++;
            sort.Awaiting = false;
        }
        while (!sort.Finding && sort.J >= sort.End)
        {
            sort.Storage.Swap(sort.I, sort.Best);
            if (++sort.I + 1 >= sort.End)
            {
                arraySorts.RemoveAt(arraySorts.Count - 1);
                arrays!.Release(sort.Handle);
                if (sort.Cell != 0) ReleaseFunctionReference(sort.Cell);
                return true;
            }
            sort.Best = sort.I;
            sort.J = sort.I + 1;
        }
        if (CheckRequests()) return false;
        LinkedFunction callback = sort.Callback;
        nint left = 0, right = 0;
        if (sort.ObjectMethod)
        {
            left = sort.Storage.ReferenceAt(sort.Finding ? sort.I : sort.Ascending ? sort.J : sort.Best);
            right = sort.ComparingArrays ? arrays!.GetSortStorage(sort.OtherHandle).ReferenceAt(sort.I) : sort.Finding
                ? sort.Storage.ElementType.Kind == VmArrayElementKind.Handle ? VmState.Read<nint>((void*)sort.SearchValue) : sort.SearchValue
                : sort.Storage.ReferenceAt(sort.Ascending ? sort.Best : sort.J);
            if (sort.Finding && sort.Storage.ElementType.Kind == VmArrayElementKind.Handle && left == right)
            {
                State.Low32 = sort.Equality ? 1u : 0u;
                sort.Awaiting = true;
                return false;
            }
            if (left == 0 || right == 0)
            {
                State.Low32 = sort.Finding ? sort.Equality ? 0u : 1u : left == 0 ? uint.MaxValue : 0;
                sort.Awaiting = true;
                return false;
            }
            if (callback.Image.Kind is 2 or 3) callback = ResolveVirtual(callback, left) ?? throw new InvalidOperationException("Null pointer access");
        }
        var code = callback.Image.Code;
        uint words = sort.Receiver != 0 ? 6u : 4u;
        if (frames.Count + 1 >= maxCallDepth || !stack.TryReserve(State.SegmentIndex, State.StackPointer, 0,
                checked((uint)(code?.StackNeeded ?? 0) + words), out int segment, out uint* end))
        {
            State.Fail("Stack overflow");
            return false;
        }
        uint* fp = end - words;
        uint* args = fp;
        if (sort.ObjectMethod)
        {
            VmState.Write(args, left);
            if ((callback.Image.Parameters[0].Type.Id & 0x40000000) != 0 &&
                (callback.Image.Parameters[0].Modifiers & 3) == 0 && right != 0)
                State.Image.Heap.AddReference(right);
            VmState.Write(args + 2, right);
        }
        else
        {
            if (sort.Receiver != 0) { VmState.Write(args, sort.Receiver); args += 2; }
            VmState.Write(args, sort.Storage.At(sort.J));
            VmState.Write(args + 2, sort.Storage.At(sort.Best));
        }
        if (code is null)
        {
            uint* savedStack = State.StackPointer;
            int savedSegment = State.SegmentIndex;
            State.StackPointer = fp;
            State.SegmentIndex = segment;
            try { InvokeHost(callback); }
            finally { State.StackPointer = savedStack; State.SegmentIndex = savedSegment; }
            sort.Awaiting = true;
            if (State.Status == VmRunStatus.Running) CheckRequests();
            return false;
        }
        frames.Add(new Frame(State.Function, State.Pc, State.FramePointer, State.StackPointer, State.SegmentIndex, true));
        sort.Awaiting = true;
        State.Function = callback;
        State.Pc = 0;
        State.SegmentIndex = segment;
        State.FramePointer = fp;
        State.StackPointer = fp - code.VariableSpace;
        ClearHeapLocals(callback, fp);
        return true;
    }

    private void ClearArraySorts(int minimumDepth = 0)
    {
        while (arraySorts.Count != 0 && arraySorts[^1].Depth >= minimumDepth)
        {
            if (arraySorts[^1].OtherHandle != 0) arrays!.Release(arraySorts[^1].OtherHandle);
            arrays!.Release(arraySorts[^1].Handle);
            if (arraySorts[^1].Cell != 0) ReleaseFunctionReference(arraySorts[^1].Cell);
            arraySorts.RemoveAt(arraySorts.Count - 1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Branch(VmState s, int pc, bool condition) => condition ? pc + 2 + unchecked((int)s.Code[pc + 1]) : pc + 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Compare(int left, int right) => left == right ? 0 : left < right ? -1 : 1;

    // Release live state without discarding stack segments or frame capacity.
    internal void Reset()
        // A pending sweep normally finishes before execution can suspend. Reset
        // also reconciles the guard if an exception interrupted its driver.
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref executing) != 0 || resetting) throw new InvalidOperationException("The context is executing or resetting.");
        if (!prepared) return;
        resetting = true;
        try
        {
            // Destructors during unprepare run in a fresh native context (or
            // a pushed context state), not with the aborted call's requests.
            // Consume those requests before driving cleanup continuations so
            // their script calls can complete; later requests remain observable.
            Interlocked.Exchange(ref requests, 0);
            arrayCleanupExceptions.Clear();
            resumeUnwindCaller = false;
            if (automaticSweepActive) DrainObjectReleases();
            if (State.Status != VmRunStatus.Finished) UnwindAll();
            CleanFinishedObjectReturn();
            CleanDelegateReturn();
            ClearArraySorts();
            ClearArrayValues();
            ClearScriptObjectAssignments();
            DrainObjectReleases();
            ReleaseFailedFactoryReturns();
            DrainObjectReleases();
            if (automaticSweepActive) EndAutomaticSweep(false);
            automaticSweepReady = false;
            automaticSweepOwner = null;
            frames.Clear();
            ArgumentCells = [];
            State.FramePointer = null;
            State.StackPointer = null;
            State.ObjectRegister = 0;
            prepared = false;
        }
        finally { resetting = false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        Reset();
        disposed = true;
        stack.Dispose();
    }
}
