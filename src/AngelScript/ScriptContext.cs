using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.Execution;
using AngelScript.Compilation;

namespace AngelScript;

public enum ScriptExecutionStatus { Finished, Suspended, Aborted, Exception }

/// <summary>A script call site in an exception stack, innermost first.</summary>
public sealed record ScriptStackFrame(string Declaration, string? Section, int Line, int Column);

public sealed record ScriptExceptionInfo(string Description, Exception? HostException, string? Section, int Line, int Column)
{
    /// <summary>Script frames captured at the point of the unhandled exception.</summary>
    public IReadOnlyList<ScriptStackFrame> ScriptStack { get; init; } = Array.Empty<ScriptStackFrame>();
}

/// <summary>Owns an explicit managed interpreter stack and argument cells.</summary>
public sealed unsafe class ScriptContext : IDisposable
{
    private readonly ScriptEngine engine;
    private VmMachine? machine;
    private VmMachine? cachedMachine;
    private ScriptFunction? function;
    private nint[] cells = [];
    private nuint[] cellSizes = [];
    private int[] offsets = [];
    private bool[] objectValues = [];
    private bool[] handleArguments = [];
    private bool[] objectReferences = [];
    private bool[] scriptObjectValues = [];
    private readonly List<ScriptModule[]> argumentLeases = [];
    private int[]? cleanupImports;
    private nint argumentFrame;
    private bool disposed;
    private ScriptModule[]? moduleLeases;
    private ulong preparedModuleVersion;
    private bool reusableScalar;
    private bool resetting;
    internal ScriptContext(ScriptEngine engine) => this.engine = engine;
    private void Check()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        engine.EnsureAlive();
        if (resetting) throw new InvalidOperationException("The context is resetting.");
    }
    public ScriptExceptionInfo? Exception { get; private set; }

    public void Prepare(ScriptFunction function)
    {
        Check();
        ArgumentNullException.ThrowIfNull(function);
        function.Module.EnsureAvailable();
        if (!ReferenceEquals(function.Module.Engine, engine)) throw new ArgumentException("Function belongs to another engine.", nameof(function));
        var metadata = function.Linked.Image;
        if (metadata.HasThis) throw new NotSupportedException("Object receivers require the object argument API.");
        // Keep the existing leases and import snapshot only while the module graph
        // is unchanged. Scalar arguments have no independently owned cells.
        if (reusableScalar && ReferenceEquals(this.function?.Linked, function.Linked) &&
            ReferenceEquals(this.function?.Module, function.Module) && preparedModuleVersion == engine.ModuleVersion && machine is { } existing)
        {
            var argumentCells = existing.ArgumentCells;
            existing.Reset();
            Check();
            function.Module.EnsureAvailable();
            if (preparedModuleVersion == engine.ModuleVersion)
            {
                existing.Prepare(function.Linked);
                existing.ArgumentCells = argumentCells;
                argumentFrame = (nint)existing.State.FramePointer;
                Exception = null;
                return;
            }
        }
        Reset();
        var leases = engine.AcquireContextLease(function.Module);
        VmMachine? vm = null;
        try
        {
            if (cachedMachine is { } cached && ReferenceEquals(cached.State.Image, function.Module.Linked))
            {
                cachedMachine = null;
                vm = cached;
                vm.SetImportTargets(function.Module.Linked.CaptureImportTargets());
            }
            else
            {
                cachedMachine?.Dispose();
                cachedMachine = null;
                vm = engine.CreateMachine(function.Module.Linked, function.Linked);
            }
            vm.Prepare(function.Linked);
            cells = new nint[metadata.Parameters.Length];
            cellSizes = new nuint[metadata.Parameters.Length];
            var argumentCells = new (nint Address, int Size)[metadata.Parameters.Length + (metadata.ReturnOnStack ? 1 : 0)];
            var newOffsets = new int[metadata.Parameters.Length];
            var newHandleArguments = new bool[metadata.Parameters.Length];
            var newObjectReferences = new bool[metadata.Parameters.Length];
            var newObjectValues = new bool[metadata.Parameters.Length];
            var newScriptObjectValues = new bool[metadata.Parameters.Length];
            int offset = metadata.ReturnOnStack ? 2 : 0;
            if (metadata.ReturnOnStack && vm.State.FramePointer != null)
            {
                var returnType = FindValueType(function.Module.Linked.Image, metadata.ReturnType);
                argumentCells[^1] = (VmState.Read<nint>(vm.State.FramePointer), returnType.Size);
            }
            for (int i = 0; i < metadata.Parameters.Length; i++)
            {
                var parameter = metadata.Parameters[i];
                bool reference = (parameter.Modifiers & 3) != 0 || (parameter.Type.Flags & 1) != 0;
                int id = parameter.Type.Id;
                bool objectValue = (id & 0x1c000000) != 0;
                bool handle = (id & 0x40000000) != 0;
                if ((parameter.Type.Flags & 32) != 0 || (!objectValue && id is < 1 or > 11))
                    throw new NotSupportedException("Dynamic arguments require a typed argument API.");
                var objectType = objectValue ? function.Module.Linked.Image.Types.FirstOrDefault(t => t.Id == (id & ~0x60000000)) : null;
                bool scriptObject = objectValue && !handle && objectType != null && (objectType.Flags & 0x200001u) == 0x200001u;
                bool objectReference = objectValue && !handle && reference && objectType != null && (objectType.Flags & 1u) != 0;
                bool scriptObjectValue = scriptObject && !reference;
                if (handle || objectReference || scriptObjectValue)
                {
                    if (vm.State.FramePointer != null)
                    {
                        void* cell = NativeMemory.AllocZeroed((nuint)IntPtr.Size);
                        if (cell == null) throw new OutOfMemoryException();
                        cells[i] = (nint)cell;
                        cellSizes[i] = (nuint)IntPtr.Size;
                        vm.State.Image.Heap.Allocations.Allocated(cellSizes[i]);
                        argumentCells[i] = ((nint)cell, IntPtr.Size);
                        if (handle && reference) VmState.Write(vm.State.FramePointer + offset, (nint)cell);
                    }
                    newOffsets[i] = offset;
                    newHandleArguments[i] = handle;
                    newObjectReferences[i] = objectReference;
                    newScriptObjectValues[i] = scriptObjectValue;
                    offset += 2;
                    continue;
                }
                ImageType? type = objectValue ? FindValueType(function.Module.Linked.Image, parameter.Type) : null;
                int size = type?.Size ?? (id switch { 1 => checked((int)function.Module.Linked.Image.Abi.BoolSize), 2 or 6 => 1, 3 or 7 => 2, 5 or 9 or 11 => 8, _ => 4 });
                newOffsets[i] = offset;
                newObjectValues[i] = objectValue && !reference;
                if ((reference || objectValue) && vm.State.FramePointer != null)
                {
                    nuint capacity = checked((nuint)((size + 3) & ~3));
                    void* cell = NativeMemory.AllocZeroed(capacity);
                    if (cell == null) throw new OutOfMemoryException();
                    cells[i] = (nint)cell;
                    cellSizes[i] = capacity;
                    vm.State.Image.Heap.Allocations.Allocated(capacity);
                    argumentCells[i] = ((nint)cell, size);
                    if (objectValue && !reference)
                    {
                        int dense = VmState.Read<int>((void*)vm.State.Image.GetTypeCell(id));
                        nint owned = vm.State.Image.Heap.AllocatePod(vm.State.Image.DenseTypes[dense]!);
                        VmState.Write(vm.State.FramePointer + offset, owned);
                    }
                    else VmState.Write(vm.State.FramePointer + offset, (nint)cell);
                }
                offset += reference || objectValue || id is 5 or 9 or 11 ? 2 : 1;
            }
            vm.ArgumentCells = argumentCells;
            offsets = newOffsets; objectValues = newObjectValues; handleArguments = newHandleArguments;
            objectReferences = newObjectReferences; argumentFrame = (nint)vm.State.FramePointer;
            scriptObjectValues = newScriptObjectValues;
            cleanupImports = function.Module.Linked.CaptureImportTargets();
            reusableScalar = !metadata.ReturnOnStack && (metadata.ReturnType.Id & 0x1c000000) == 0;
            for (int i = 0; i < cells.Length; ++i)
                if (cells[i] != 0 || (metadata.Parameters[i].Modifiers & 3) != 0 ||
                    (metadata.Parameters[i].Type.Flags & 1) != 0 || handleArguments[i] || objectReferences[i] || scriptObjectValues[i]) reusableScalar = false;
            preparedModuleVersion = engine.ModuleVersion;
            this.function = function; moduleLeases = leases; Volatile.Write(ref machine, vm);
        }
        catch
        {
            vm?.Dispose();
            for (int i = 0; i < cells.Length; ++i)
                if (cells[i] != 0) { NativeMemory.Free((void*)cells[i]); vm!.State.Image.Heap.Allocations.Freed(cellSizes[i]); }
            cells = []; cellSizes = [];
            engine.ReleaseContextLease(leases);
            throw;
        }
    }
    private static ImageType FindValueType(ModuleImage image, ImageDataType dataType)
    {
        int id = dataType.Id & ~0x60000000;
        var type = image.Types.FirstOrDefault(t => t.Id == id);
        if (type == null || (type.Flags & 0xau) != 0xau || type.Size <= 0)
            throw new NotSupportedException("Only registered POD value types are supported by this API.");
        return type;
    }
    private bool Matches<T>(ImageDataType type) where T : unmanaged
    {
        if ((type.Id & 0x1c000000) == 0) return Primitive<T>() == type.Id;
        if ((type.Id & 0x60000000) != 0) return false;
        return engine.IsRegisteredValueType<T>(FindValueType(function!.Module.Linked.Image, type));
    }
    private void* Argument<T>(int index) where T : unmanaged
    {
        Check();
        var vm = machine ?? throw new InvalidOperationException("Context is not prepared.");
        var parameters = function!.Linked.Image.Parameters;
        if ((uint)index >= (uint)parameters.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (handleArguments[index] || objectReferences[index] || scriptObjectValues[index])
            throw new ArgumentException("Argument is an object or function handle.");
        if (!Matches<T>(parameters[index].Type)) throw new ArgumentException("Argument type does not match the script parameter.");
        if (argumentFrame == 0) throw new InvalidOperationException("The script frame could not be allocated.");
        return cells[index] != 0 ? (void*)cells[index] : (uint*)argumentFrame + offsets[index];
    }
    public void SetArgument<T>(int index, in T value) where T : unmanaged
    {
        void* address = Argument<T>(index);
        if (machine!.State.Status != VmRunStatus.Prepared) throw new InvalidOperationException("Arguments can only be set before execution.");
        if (typeof(T) == typeof(bool))
        {
            uint bits = Unsafe.As<T, bool>(ref Unsafe.AsRef(in value)) ? function!.Module.Linked.Image.Abi.BoolTrue : 0;
            switch (function!.Module.Linked.Image.Abi.BoolSize)
            {
                case 1: VmState.Write(address, (byte)bits); break;
                case 2: VmState.Write(address, (ushort)bits); break;
                case 4: VmState.Write(address, bits); break;
                default: throw new InvalidDataException("Invalid boolean ABI width.");
            }
        }
        else VmState.Write(address, value);
        if (objectValues[index])
        {
            nint owned = VmState.Read<nint>((uint*)argumentFrame + offsets[index]);
            VmState.Write((void*)owned, value);
        }
    }
    public T GetArgument<T>(int index) where T : unmanaged
    {
        void* address = Argument<T>(index);
        if (typeof(T) == typeof(bool))
        {
            bool value = function!.Module.Linked.Image.Abi.BoolSize switch
            {
                1 => VmState.Read<byte>(address) != 0,
                2 => VmState.Read<ushort>(address) != 0,
                4 => VmState.Read<uint>(address) != 0,
                _ => throw new InvalidDataException("Invalid boolean ABI width.")
            };
            return Unsafe.As<bool, T>(ref value);
        }
        return VmState.Read<T>(address);
    }
    public T GetReturnValue<T>() where T : unmanaged
    {
        Check();
        var vm = machine ?? throw new InvalidOperationException("Context is not prepared.");
        if (vm.State.Status != VmRunStatus.Finished) throw new InvalidOperationException("Execution has not finished.");
        if (!Matches<T>(function!.Linked.Image.ReturnType) || function.Linked.Image.ReturnFlags != 0 ||
            (function.Linked.Image.ReturnType.Flags & 1) != 0)
            throw new ArgumentException("Return type does not match the script function.");
        if (typeof(T) == typeof(bool))
        {
            uint bits = function.Module.Linked.Image.Abi.BoolSize switch
            {
                1 => (byte)vm.State.ValueRegister,
                2 => (ushort)vm.State.ValueRegister,
                4 => vm.State.Low32,
                _ => throw new InvalidDataException("Invalid boolean ABI width.")
            };
            bool value = bits != 0;
            return Unsafe.As<bool, T>(ref value);
        }
        if (function.Linked.Image.ReturnOnStack)
            return VmState.Read<T>((void*)VmState.Read<nint>(vm.State.FramePointer));
        return Unsafe.ReadUnaligned<T>(ref Unsafe.As<ulong, byte>(ref vm.State.ValueRegister));
    }

    private (VmMachine Machine, ImageDataType Type) HandleArgument(int index, bool functionHandle)
    {
        Check();
        var vm = machine ?? throw new InvalidOperationException("Context is not prepared.");
        var parameters = function!.Linked.Image.Parameters;
        if ((uint)index >= (uint)parameters.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (!handleArguments[index] && !objectReferences[index] && !scriptObjectValues[index])
            throw new ArgumentException("Argument is not an object or function handle.", nameof(index));
        var type = parameters[index].Type;
        var info = function.Module.Linked.Image.Types.First(t => t.Id == (type.Id & ~0x60000000));
        if ((info.Category == 4) != functionHandle)
            throw new ArgumentException("Argument handle kind does not match the script parameter.", nameof(index));
        if (argumentFrame == 0) throw new InvalidOperationException("The script frame could not be allocated.");
        return (vm, type);
    }

    private void SetHandleArgument(int index, HandleLease? handle, bool functionHandle)
    {
        var (vm, type) = HandleArgument(index, functionHandle);
        if (vm.State.Status != VmRunStatus.Prepared) throw new InvalidOperationException("Arguments can only be set before execution.");
        nint value = 0;
        if (handle != null)
        {
            handle.EnsureAvailable();
            if (!ReferenceEquals(handle.Engine, engine)) throw new ArgumentException("Handle belongs to another engine.");
            value = handle.Value;
            if (!vm.IsHostHandleAssignable(value, handle.Type, type)) throw new ArgumentException("Handle type does not match the script parameter.");
            var leases = engine.DuplicateLeases(handle.Leases);
            try { argumentLeases.Add(leases); }
            catch { engine.ReleaseContextLease(leases); throw; }
            if (cleanupImports!.Length < handle.Imports.Length) Array.Resize(ref cleanupImports, handle.Imports.Length);
            for (int i = 0; i < handle.Imports.Length; ++i)
                if (handle.Imports[i] != 0 && cleanupImports![i] == 0) cleanupImports[i] = handle.Imports[i];
        }
        if (scriptObjectValues[index])
        {
            if (value == 0) throw new ArgumentNullException(nameof(handle), "A script class value cannot be null.");
            nint copy = engine.CopyContextObject(function!.Module.Linked, type, value, cleanupImports!);
            nint previousValue = VmState.Read<nint>((void*)cells[index]);
            nint previousArgument = VmState.Read<nint>((uint*)argumentFrame + offsets[index]);
            try { vm.RetainHostHandle(copy, type); }
            catch { vm.ReleaseHostHandle(copy, type); throw; }
            VmState.Write((void*)cells[index], copy);
            VmState.Write((uint*)argumentFrame + offsets[index], copy);
            if (previousArgument != 0) vm.ReleaseHostHandle(previousArgument, type);
            if (previousValue != 0) vm.ReleaseHostHandle(previousValue, type);
            return;
        }
        bool byValue = handleArguments[index] && (function!.Linked.Image.Parameters[index].Modifiers & 3) == 0 &&
            (type.Flags & 1) == 0;
        nint previous = VmState.Read<nint>((void*)cells[index]);
        nint previousFrame = byValue ? VmState.Read<nint>((uint*)argumentFrame + offsets[index]) : 0;
        vm.RetainHostHandle(value, type);
        try { if (byValue) vm.RetainHostHandle(value, type); }
        catch { vm.ReleaseHostHandle(value, type); throw; }
        VmState.Write((void*)cells[index], value);
        if (byValue || objectReferences[index]) VmState.Write((uint*)argumentFrame + offsets[index], value);
        if (previousFrame != 0) vm.ReleaseHostHandle(previousFrame, type);
        if (previous != 0) vm.ReleaseHostHandle(previous, type);
    }

    /// <summary>Set a script object, array handle, or reference-type object argument.</summary>
    public void SetObjectArgument(int index, ScriptObjectHandle? value) => SetHandleArgument(index, value?.Lease, false);
    /// <summary>Set a script function or delegate handle argument.</summary>
    public void SetFunctionArgument(int index, ScriptFunctionHandle? value) => SetHandleArgument(index, value?.Lease, true);

    private HandleLease? GetHandleArgument(int index, bool functionHandle)
    {
        var (vm, type) = HandleArgument(index, functionHandle);
        nint value = VmState.Read<nint>((void*)cells[index]);
        return value == 0 ? null : engine.RetainHandle(vm, type, value, moduleLeases!, argumentLeases, function!.Linked, cleanupImports!);
    }

    /// <summary>Get an independently owning copy of an object or array argument, including an out/inout result.</summary>
    public ScriptObjectHandle? GetObjectArgument(int index)
    {
        var lease = GetHandleArgument(index, false);
        return lease == null ? null : new ScriptObjectHandle(lease);
    }

    /// <summary>Get an independently owning copy of a function or delegate argument.</summary>
    public ScriptFunctionHandle? GetFunctionArgument(int index)
    {
        var lease = GetHandleArgument(index, true);
        return lease == null ? null : new ScriptFunctionHandle(lease);
    }

    private HandleLease? GetHandleReturn(bool functionHandle)
    {
        Check();
        var vm = machine ?? throw new InvalidOperationException("Context is not prepared.");
        if (vm.State.Status != VmRunStatus.Finished) throw new InvalidOperationException("Execution has not finished.");
        var metadata = function!.Linked.Image;
        var type = metadata.ReturnType;
        if ((type.Id & 0x1c000000) == 0 || metadata.ReturnOnStack || metadata.ReturnFlags != 0 || (type.Flags & 1) != 0)
            throw new ArgumentException("The script function does not return an object or function handle.");
        var info = function.Module.Linked.Image.Types.First(t => t.Id == (type.Id & ~0x60000000));
        if ((info.Category == 4) != functionHandle || ((type.Id & 0x40000000) == 0 && (info.Flags & 1u) == 0))
            throw new ArgumentException("Return handle kind does not match the script function.");
        nint value = vm.State.ObjectRegister;
        return value == 0 ? null : engine.RetainHandle(vm, type, value, moduleLeases!, argumentLeases, function.Linked, cleanupImports!);
    }

    /// <summary>Get an independently owning copy of a returned object or array handle.</summary>
    public ScriptObjectHandle? GetObjectReturnValue()
    {
        var lease = GetHandleReturn(false);
        return lease == null ? null : new ScriptObjectHandle(lease);
    }

    /// <summary>Get an independently owning copy of a returned function or delegate handle.</summary>
    public ScriptFunctionHandle? GetFunctionReturnValue()
    {
        var lease = GetHandleReturn(true);
        return lease == null ? null : new ScriptFunctionHandle(lease);
    }
    private static int Primitive<T>() where T : unmanaged
    {
        if (typeof(T) == typeof(bool)) return 1;
        if (typeof(T) == typeof(sbyte)) return 2;
        if (typeof(T) == typeof(short)) return 3;
        if (typeof(T) == typeof(int)) return 4;
        if (typeof(T) == typeof(long) || typeof(T) == typeof(nint)) return 5;
        if (typeof(T) == typeof(byte)) return 6;
        if (typeof(T) == typeof(ushort) || typeof(T) == typeof(char)) return 7;
        if (typeof(T) == typeof(uint)) return 8;
        if (typeof(T) == typeof(ulong) || typeof(T) == typeof(nuint)) return 9;
        if (typeof(T) == typeof(float)) return 10;
        if (typeof(T) == typeof(double)) return 11;
        return -1;
    }
    public ScriptExecutionStatus Execute()
    {
        Check();
        var vm = machine ?? throw new InvalidOperationException("Context is not prepared.");
        var status = vm.Execute();
        if (status == VmRunStatus.Exception)
        {
            var stack = vm.CaptureExceptionStack();
            var location = stack[0];
            Exception = new(vm.State.ExceptionDescription ?? "Script exception", vm.State.HostException, location.Section, location.Line, location.Column)
            {
                ScriptStack = Array.AsReadOnly(stack)
            };
        }
        return status switch { VmRunStatus.Finished => ScriptExecutionStatus.Finished, VmRunStatus.Suspended => ScriptExecutionStatus.Suspended, VmRunStatus.Aborted => ScriptExecutionStatus.Aborted, VmRunStatus.Exception => ScriptExecutionStatus.Exception, _ => throw new InvalidOperationException("Unexpected VM state.") };
    }
    public void RequestSuspend() { ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this); Volatile.Read(ref machine)?.RequestSuspend(); }
    public void Abort() { ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this); Volatile.Read(ref machine)?.Abort(); }
    public void Reset()
    {
        Check();
        if (resetting) throw new InvalidOperationException("The context is resetting.");
        resetting = true;
        try
        {
            var previousMachine = Volatile.Read(ref machine);
            previousMachine?.Reset();
            Volatile.Write(ref machine, null);
            cachedMachine = previousMachine ?? cachedMachine;
            if (function is { } prepared)
            {
                for (int i = 0; i < cells.Length; ++i)
                {
                    if (cells[i] == 0 || (!handleArguments[i] && !objectReferences[i] && !scriptObjectValues[i])) continue;
                    nint value = VmState.Read<nint>((void*)cells[i]);
                    if (value != 0)
                    {
                        VmState.Write((void*)cells[i], (nint)0);
                        engine.ReleaseContextValue(prepared.Module.Linked, prepared.Linked, cleanupImports!, prepared.Linked.Image.Parameters[i].Type, value);
                    }
                }
            }
            function = null;
            for (int i = 0; i < cells.Length; ++i)
                if (cells[i] != 0) { NativeMemory.Free((void*)cells[i]); previousMachine!.State.Image.Heap.Allocations.Freed(cellSizes[i]); }
            cells = []; cellSizes = []; offsets = []; objectValues = []; handleArguments = []; objectReferences = [];
            scriptObjectValues = [];
            argumentFrame = 0; cleanupImports = null; Exception = null; reusableScalar = false;
            foreach (var lease in argumentLeases) engine.ReleaseContextLease(lease);
            argumentLeases.Clear();
            if (moduleLeases is { } leases) { moduleLeases = null; engine.ReleaseContextLease(leases); }
        }
        finally { resetting = false; }
    }
    public void Dispose()
    {
        if (disposed) return;
        Reset();
        cachedMachine?.Dispose();
        cachedMachine = null;
        Volatile.Write(ref disposed, true); engine.Remove(this);
    }
}
