using System.Runtime.InteropServices;
using AngelScript.Execution;
using AngelScript.Memory;

namespace AngelScript.Compilation;

// ResolveSystem is a lookup over frozen engine-owned bindings and has no side effects.
// The string service returns the address of the script string value, not its character buffer.
internal unsafe interface IRuntimeImageServices
{
    int ResolveSystem(ImageSystem system);
    nint CreateStringConstant(ReadOnlySpan<byte> bytes);
    void DestroyStringConstant(nint address);
    // A binding belongs to its linked function, not to the module that happens
    // to invoke it. Test linkers may instead supply bindings directly to a VM.
    VmHostBinding? ResolveHostBinding(ImageFunction function, ModuleImage image) => null;
}

// A linker is confined to its engine's execution thread. Only one transaction may be
// outstanding: no partially linked image can then be observed by another preparation.
internal sealed unsafe class RuntimeImageLinker : IDisposable
{
    private readonly IRuntimeImageServices _services;
    internal readonly VmHeap Heap = new();
    private readonly Dictionary<int, LinkedType> _types = new();
    private readonly Dictionary<int, LinkedFunction> _functions = new();
    private readonly Dictionary<uint, LinkedGlobal> _globals = new();
    private readonly List<LinkedType?> _denseTypes = new(new LinkedType?[12]);
    // Dense function ID zero is reserved for bytecode's null/absent constructor.
    private readonly List<LinkedFunction?> _denseFunctions = [null];
    private LinkedType?[] _typeTable = new LinkedType?[12];
    private LinkedFunction?[] _functionTable = [null];
    private readonly List<(nint Address, nuint Size)> _allocations = new();
    private readonly List<nint> _constants = new();
    private readonly List<LinkedImage> _modules = new();
    private readonly List<LinkedImage> _retiredModules = new();
    private ImageAbi? _abi;
    private LinkTransaction? _active;
    private bool _disposed;

    internal RuntimeImageLinker(IRuntimeImageServices services) =>
        _services = services ?? throw new ArgumentNullException(nameof(services));

    internal LinkedType?[] DenseTypes => _typeTable;
    internal LinkedFunction?[] DenseFunctions => _functionTable;
    internal nint GetEngineTypeCell(int id) => _types[id].Cell;
    internal LinkedFunction GetEngineFunction(int id) => _functions[id];
    internal bool HasLiveScriptObjects => Heap.ScriptObjects().Count != 0;

    internal bool ContainsGlobal(nuint address, nuint bytes)
    {
        foreach (var global in _globals.Values)
        {
            nuint start = (nuint)global.Address;
            nuint size = global.Image.IsObject ? (nuint)IntPtr.Size : (nuint)Math.Max(global.Image.MemorySize, 1);
            if (address >= start && bytes <= size && address - start <= size - bytes) return true;
        }
        return false;
    }

    internal LinkTransaction Prepare(ModuleImage image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(image);
        if (_active != null) throw new InvalidOperationException("An image link transaction is already active.");
        if (!BitConverter.IsLittleEndian || IntPtr.Size != 8 || image.Abi.PointerWidth != 8)
            throw ImageReader.Invalid("the runtime image linker requires a 64-bit little-endian ABI");
        if (_abi is { } abi && !SameAbi(abi, image.Abi))
            throw ImageReader.Invalid("incompatible compiler ABI or fingerprints");
        ImageValidation.Validate(image);

        // Reserve all registry and rollback tracking capacity before changing any registry.
        _types.EnsureCapacity(checked(_types.Count + image.Types.Length));
        _functions.EnsureCapacity(checked(_functions.Count + image.Functions.Length));
        _globals.EnsureCapacity(checked(_globals.Count + image.Globals.Length));
        _denseTypes.EnsureCapacity(checked(_denseTypes.Count + image.Types.Length));
        _denseFunctions.EnsureCapacity(checked(_denseFunctions.Count + image.Functions.Length));
        _allocations.EnsureCapacity(checked(_allocations.Count + image.Types.Length + 2 * image.Functions.Length + image.Globals.Length));
        _constants.EnsureCapacity(checked(_constants.Count + image.Constants.Length));
        _modules.EnsureCapacity(checked(_modules.Count + 1));
        var transaction = new LinkTransaction(this, image.Types.Length, image.Functions.Length, image.Globals.Length,
            _allocations.Count, _constants.Count, _denseTypes.Count, _denseFunctions.Count, _typeTable, _functionTable);
        _active = transaction;
        try
        {
            foreach (var type in image.Types)
            {
                if (_types.TryGetValue(type.Id, out var existing))
                {
                    if (!SameType(existing.Image, type)) throw ImageReader.Invalid($"incompatible duplicate type {type.Id}");
                    continue;
                }
                if (_denseTypes.Count >= 0x20000000) throw ImageReader.Invalid("too many runtime types");
                int denseId = _denseTypes.Count;
                nint cell = Allocate(8);
                *(int*)cell = denseId;
                var linked = new LinkedType(denseId, cell, type);
                transaction.AddType(type.Id);
                _types.Add(type.Id, linked);
                _denseTypes.Add(linked);
            }
            foreach (var global in image.Globals)
            {
                if (_globals.TryGetValue(global.Id, out var existing))
                {
                    if (existing.Image != global) throw ImageReader.Invalid($"incompatible duplicate global {global.Id}");
                    continue;
                }
                // Non-handle object globals store an object pointer; primitive
                // and handle slots may be copied at DWORD granularity.
                nuint size = global.IsObject
                    ? (nuint)IntPtr.Size
                    : checked(((nuint)Math.Max(Math.Max(global.MemorySize, 1), checked(global.StackSize * 4)) + 3) & ~(nuint)3);
                nint address = Allocate(size);
                transaction.AddGlobal(global.Id);
                _globals.Add(global.Id, new LinkedGlobal(address, global));
            }
            foreach (var function in image.Functions)
            {
                if (_functions.TryGetValue(function.Id, out var existing))
                {
                    if (!SameFunction(existing.Image, existing.SourceImage, function, image))
                        throw ImageReader.Invalid($"incompatible duplicate function {function.Id}");
                    continue;
                }
                int systemTarget = function.System is { } system ? _services.ResolveSystem(system) : -1;
                if (function.System != null && systemTarget < 0)
                    throw ImageReader.Invalid($"unresolved system binding in {function.Declaration}");
                int denseId = _denseFunctions.Count;
                nint cell = Allocate(8);
                *(int*)cell = denseId;
                nint code = 0;
                int codeWords = function.Code?.Words.Length ?? 0;
                if (function.Code is { } source && codeWords != 0)
                {
                    code = Allocate(checked((nuint)codeWords * sizeof(uint)));
                    source.Words.AsSpan().CopyTo(new Span<uint>((void*)code, codeWords));
                }
                var linked = new LinkedFunction(denseId, cell, code, codeWords, systemTarget, function, image,
                    function.System?.Kind == 1 ? _services.ResolveHostBinding(function, image) : null);
                transaction.AddFunction(function.Id);
                _functions.Add(function.Id, linked);
                _denseFunctions.Add(linked);
            }
            foreach (int id in transaction.TypeIds)
            {
                var type = _types[id];
                type.BaseTypeDense = type.Image.BaseType < 0 ? 0 : _types[type.Image.BaseType].DenseId;
                var table = type.Image.Vtable.Length == 0 ? [] : new int[type.Image.Vtable.Length];
                for (int i = 0; i < table.Length; ++i)
                    table[i] = type.Image.Vtable[i] < 0 ? 0 : _functions[type.Image.Vtable[i]].DenseId;
                type.VirtualFunctions = table;
                var propertyTypes = type.Image.Properties.Length == 0 ? [] : new int[type.Image.Properties.Length];
                for (int i = 0; i < propertyTypes.Length; ++i)
                {
                    int propertyId = type.Image.Properties[i].Type.Id;
                    if ((propertyId & 0x1c000000) != 0)
                        propertyTypes[i] = _types[propertyId & ~0x60000000].DenseId;
                }
                type.PropertyTypes = propertyTypes;
            }
            foreach (int id in transaction.FunctionIds)
            {
                var function = _functions[id];
                if (function.Image.Code is not { } code) continue;
                int[]? signatures = null;
                for (int pc = 0; pc < code.Words.Length;)
                {
                    var op = (VmOpcode)(byte)code.Words[pc];
                    VmOpcodeMetadata.TryGet((byte)op, out var info);
                    if (op == VmOpcode.CallPtr)
                    {
                        int offset = unchecked((short)(code.Words[pc] >> 16));
                        ImageDataType? type = null;
                        int localIndex = VmMachine.ActiveLocal(code, offset, (uint)pc);
                        if (localIndex >= 0) type = code.Locals[localIndex].Type;
                        if (type is null && offset <= 0)
                        {
                            int position = -(function.Image.HasThis ? 2 : 0) - (function.Image.ReturnOnStack ? 2 : 0);
                            foreach (var parameter in function.Image.Parameters)
                            {
                                if (position == offset) { type = parameter.Type; break; }
                                int parameterId = parameter.Type.Id;
                                bool dynamicType = (parameter.Type.Flags & 32) != 0;
                                bool reference = (parameter.Type.Flags & 1) != 0;
                                int bare = parameterId & ~0x60000000;
                                bool objectType = parameterId > 11 && _types.TryGetValue(bare, out var parameterType) && parameterType.Image.Category != 2;
                                position -= (dynamicType ? 1 : 0) + (reference || objectType || parameterId is -1 or 5 or 9 or 11 ? 2 : 1);
                            }
                        }
                        if (type is null) throw ImageReader.Invalid($"missing function handle metadata in {function.Image.Declaration} at DWORD {pc}");
                        int typeId = type.Value.Id & ~0x60000000;
                        if (!_types.TryGetValue(typeId, out var handleType) || handleType.Image.Category != 4 ||
                            !_functions.TryGetValue(handleType.Image.Funcdef, out var signature))
                            throw ImageReader.Invalid($"invalid function handle metadata in {function.Image.Declaration} at DWORD {pc}");
                        signatures ??= new int[code.Words.Length];
                        signatures[pc] = signature.DenseId;
                    }
                    pc += info.Size;
                }
                function.IndirectCallSignatures = signatures;
            }
            var constants = new nint[image.Constants.Length];
            for (int i = 0; i < constants.Length; i++)
            {
                nint address = _services.CreateStringConstant(image.Constants[i]);
                if (address == 0) throw ImageReader.Invalid($"string constant {i} has no storage");
                _constants.Add(address);
                constants[i] = address;
            }
            // Only newly allocated code is patched; shared code remains unchanged.
            foreach (int id in transaction.FunctionIds)
            {
                var linked = _functions[id];
                if (linked.Image.Code is not { } code) continue;
                foreach (var relocation in code.Relocations)
                {
                    ulong value = relocation.Kind switch
                    {
                        0 => TypeTarget(relocation),
                        1 => FunctionTarget(relocation),
                        2 => unchecked((ulong)(nuint)_globals[checked((uint)relocation.Target)].Address),
                        3 => unchecked((ulong)(nuint)constants[checked((int)relocation.Target)]),
                        _ => throw ImageReader.Invalid("unknown relocation kind")
                    };
                    uint* operand = (uint*)linked.Code + checked((int)(relocation.InstructionOffset + relocation.OperandOffset));
                    operand[0] = unchecked((uint)value);
                    if (relocation.Width == 2) operand[1] = (uint)(value >> 32);
                }
            }
            _typeTable = _denseTypes.ToArray();
            _functionTable = _denseFunctions.ToArray();
            var linkedImage = new LinkedImage(this, image, _types, _functions, _globals, constants);
            foreach (int id in image.RootImports)
            {
                if (!transaction.FunctionIds.Contains(id)) continue;
                var imported = _functions[id];
                imported.ImportTarget = FindImportTarget(imported.Image, _modules, linkedImage);
            }
            transaction.SetImage(linkedImage);
            return transaction;
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    private ulong TypeTarget(ImageRelocation relocation)
    {
        uint raw = checked((uint)relocation.Target);
        int signed = unchecked((int)raw);
        if (relocation.Width == 2)
        {
            if (!_types.TryGetValue(signed, out var type))
                throw ImageReader.Invalid($"type pointer relocation has no type cell: {signed}");
            return unchecked((ulong)(nuint)type.Cell);
        }
        if (signed is -2 or -3) return (uint)_types[signed].DenseId;
        uint bare = raw & ~0x60000000u;
        if (bare <= 11) return raw;
        return (uint)_types[checked((int)bare)].DenseId | (raw & 0x60000000u);
    }

    private ulong FunctionTarget(ImageRelocation relocation)
    {
        var function = _functions[checked((int)relocation.Target)];
        return relocation.Width == 1 ? (uint)function.DenseId : unchecked((ulong)(nuint)function.Cell);
    }

    private nint Allocate(nuint size)
    {
        void* memory = NativeMemory.AllocZeroed(size);
        if (memory == null) throw new OutOfMemoryException();
        Heap.Allocations.Allocated(size);
        nint address = (nint)memory;
        try { _allocations.Add((address, size)); }
        catch { NativeMemory.Free(memory); Heap.Allocations.Freed(size); throw; }
        return address;
    }

    internal void Commit(LinkTransaction transaction, ModuleImage image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(_active, transaction)) throw new InvalidOperationException("The image link transaction is not active.");
        var pending = transaction.Image;
        var updates = new List<(LinkedFunction Function, int Target)>();
        foreach (var importer in _modules.Append(pending))
        {
            foreach (int id in importer.Image.RootImports)
            {
                var imported = _functions[id];
                int target = FindImportTarget(imported.Image, _modules, pending);
                if (imported.ImportTarget != target) updates.Add((imported, target));
            }
        }
        _modules.Add(pending);
        foreach (var update in updates) update.Function.ImportTarget = update.Target;
        _abi ??= image.Abi;
        _active = null;
    }

    internal void Deactivate(LinkedImage module)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_modules.Remove(module)) return;
        _retiredModules.Add(module);
        foreach (var importer in _modules)
            foreach (int id in importer.Image.RootImports)
                _functions[id].ImportTarget = FindImportTarget(_functions[id].Image, _modules, null);
    }

    internal void Unpublish(LinkedImage module)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Deactivate(module);
        if (!_retiredModules.Contains(module)) return;
        // A live script object can have escaped through a shared type or an
        // import. Its destructor still resolves native IDs through this linker.
        // Keep all mappings while any such object survives; recycled IDs then
        // fail compatibility checks instead of invalidating a live object.
        if (HasLiveScriptObjects) return;
        _retiredModules.Remove(module);

        // Stable cells and code remain allocated until engine disposal. Remove
        // native ID mappings only when no remaining image refers to them, since
        // the compiler may recycle IDs when a module is discarded.
        var types = new HashSet<int>();
        var functions = new HashSet<int>();
        var globals = new HashSet<uint>();
        foreach (var image in _modules.Concat(_retiredModules))
        {
            foreach (var type in image.Image.Types) types.Add(type.Id);
            foreach (var function in image.Image.Functions) functions.Add(function.Id);
            foreach (var global in image.Image.Globals) globals.Add(global.Id);
        }
        foreach (var type in module.Image.Types) if (!types.Contains(type.Id)) _types.Remove(type.Id);
        foreach (var function in module.Image.Functions) if (!functions.Contains(function.Id)) _functions.Remove(function.Id);
        foreach (var global in module.Image.Globals) if (!globals.Contains(global.Id)) _globals.Remove(global.Id);
    }

    private int FindImportTarget(ImageFunction imported, List<LinkedImage> modules, LinkedImage? pending)
    {
        LinkedFunction? match = null;
        void Search(LinkedImage provider)
        {
            if (provider.Image.Module != imported.ImportModule) return;
            foreach (int id in provider.Image.RootFunctions)
            {
                var candidate = _functions[id];
                if (!SameSignature(imported, candidate.Image)) continue;
                if (match != null && match.DenseId != candidate.DenseId)
                    throw ImageReader.Invalid($"ambiguous import {imported.Declaration}");
                match = candidate;
            }
        }
        foreach (var module in modules) Search(module);
        if (pending != null) Search(pending);
        return match?.DenseId ?? 0;
    }

    private static bool SameSignature(ImageFunction import, ImageFunction target)
    {
        if (target.ObjectType != -1 || import.Name != target.Name || import.Namespace != target.Namespace ||
            import.ReturnType != target.ReturnType || import.ReturnFlags != target.ReturnFlags ||
            import.Parameters.Length != target.Parameters.Length) return false;
        for (int i = 0; i < import.Parameters.Length; ++i)
            if (import.Parameters[i].Type != target.Parameters[i].Type ||
                import.Parameters[i].Modifiers != target.Parameters[i].Modifiers) return false;
        return true;
    }

    internal void Rollback(LinkTransaction transaction)
    {
        if (!ReferenceEquals(_active, transaction)) return;
        foreach (int id in transaction.TypeIds) _types.Remove(id);
        foreach (int id in transaction.FunctionIds) _functions.Remove(id);
        foreach (uint id in transaction.GlobalIds) _globals.Remove(id);
        _denseTypes.RemoveRange(transaction.TypeCount, _denseTypes.Count - transaction.TypeCount);
        _denseFunctions.RemoveRange(transaction.FunctionCount, _denseFunctions.Count - transaction.FunctionCount);
        _typeTable = transaction.PreviousTypeTable;
        _functionTable = transaction.PreviousFunctionTable;
        _active = null;
        Release(transaction.AllocationCount, transaction.ConstantCount);
    }

    private void Release(int allocationCount, int constantCount)
    {
        Exception? error = null;
        for (int i = _constants.Count - 1; i >= constantCount; --i)
        {
            try { _services.DestroyStringConstant(_constants[i]); }
            catch (Exception ex) { error ??= ex; }
        }
        _constants.RemoveRange(constantCount, _constants.Count - constantCount);
        for (int i = _allocations.Count - 1; i >= allocationCount; --i)
        {
            NativeMemory.Free((void*)_allocations[i].Address);
            Heap.Allocations.Freed(_allocations[i].Size);
        }
        _allocations.RemoveRange(allocationCount, _allocations.Count - allocationCount);
        if (error != null) throw new InvalidOperationException("Failed to release a string constant.", error);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = null;
        Heap.Dispose();
        _types.Clear(); _functions.Clear(); _globals.Clear();
        _modules.Clear();
        _retiredModules.Clear();
        _denseTypes.Clear(); _denseFunctions.Clear();
        _typeTable = [];
        _functionTable = [];
        Release(0, 0);
    }

    private static bool SameAbi(ImageAbi a, ImageAbi b) =>
        a.PointerWidth == b.PointerWidth && a.BoolSize == b.BoolSize && a.BoolTrue == b.BoolTrue &&
        a.ObjectHeaderSize == b.ObjectHeaderSize && a.OptionsFingerprint == b.OptionsFingerprint &&
        a.RegistrationFingerprint == b.RegistrationFingerprint;

    private static bool SameType(ImageType a, ImageType b) =>
        a with { Interfaces = null!, Properties = null!, Methods = null!, Vtable = null!, Behaviours = null!, Factories = null!,
            Constructors = null!, ChildFuncdefs = null!, Subtypes = null!, Pattern = null!, EnumValues = null! } ==
        b with { Interfaces = null!, Properties = null!, Methods = null!, Vtable = null!, Behaviours = null!, Factories = null!,
            Constructors = null!, ChildFuncdefs = null!, Subtypes = null!, Pattern = null!, EnumValues = null! } &&
        a.Interfaces.SequenceEqual(b.Interfaces) && a.Properties.SequenceEqual(b.Properties) &&
        a.Methods.SequenceEqual(b.Methods) && a.Vtable.SequenceEqual(b.Vtable) &&
        a.Behaviours.SequenceEqual(b.Behaviours) && a.Factories.SequenceEqual(b.Factories) &&
        a.Constructors.SequenceEqual(b.Constructors) && a.ChildFuncdefs.SequenceEqual(b.ChildFuncdefs) &&
        a.Subtypes.SequenceEqual(b.Subtypes) && a.Pattern.SequenceEqual(b.Pattern) && a.EnumValues.SequenceEqual(b.EnumValues);

    private static bool SameSystem(ImageSystem? a, ImageSystem? b) =>
        a == null ? b == null : b != null &&
        a with { ParameterAutoHandles = null!, Cleanup = null! } == b with { ParameterAutoHandles = null!, Cleanup = null! } &&
        a.ParameterAutoHandles.SequenceEqual(b.ParameterAutoHandles) && a.Cleanup.SequenceEqual(b.Cleanup);

    private static bool SameFunction(ImageFunction a, ModuleImage aImage, ImageFunction b, ModuleImage bImage) =>
        a with { Parameters = null!, Subtypes = null!, Pattern = null!, System = null, Code = null } ==
        b with { Parameters = null!, Subtypes = null!, Pattern = null!, System = null, Code = null } &&
        a.Parameters.SequenceEqual(b.Parameters) && a.Subtypes.SequenceEqual(b.Subtypes) &&
        a.Pattern.SequenceEqual(b.Pattern) && SameSystem(a.System, b.System) && SameCode(a.Code, aImage, b.Code, bImage);

    private static bool SameCode(ImageCode? a, ModuleImage aImage, ImageCode? b, ModuleImage bImage)
    {
        if (a == null || b == null) return a == b;
        if (a with { Words = null!, JumpTables = null!, Relocations = null!, Locals = null!, Lifetimes = null!, TryCatch = null!, Lines = null!, Sections = null! } !=
            b with { Words = null!, JumpTables = null!, Relocations = null!, Locals = null!, Lifetimes = null!, TryCatch = null!, Lines = null!, Sections = null! } ||
            !a.Words.SequenceEqual(b.Words) || !a.JumpTables.SequenceEqual(b.JumpTables) || !a.Locals.SequenceEqual(b.Locals) ||
            !a.Lifetimes.SequenceEqual(b.Lifetimes) || !a.TryCatch.SequenceEqual(b.TryCatch) ||
            !a.Lines.SequenceEqual(b.Lines) || !a.Sections.SequenceEqual(b.Sections) || a.Relocations.Length != b.Relocations.Length)
            return false;
        for (int i = 0; i < a.Relocations.Length; i++)
        {
            var x = a.Relocations[i]; var y = b.Relocations[i];
            if (x.Kind == 3 && y.Kind == 3)
            {
                if (x with { Target = 0 } != y with { Target = 0 } ||
                    !aImage.Constants[checked((int)x.Target)].AsSpan().SequenceEqual(bImage.Constants[checked((int)y.Target)])) return false;
            }
            else if (x != y) return false;
        }
        return true;
    }
}

internal sealed class LinkedType(int denseId, nint cell, ImageType image)
{
    internal int DenseId { get; } = denseId;
    internal nint Cell { get; } = cell;
    internal ImageType Image { get; } = image;
    internal int[] VirtualFunctions { get; set; } = [];
    internal int BaseTypeDense { get; set; }
    internal int[] PropertyTypes { get; set; } = [];
}

internal sealed record VirtualTarget(LinkedType ReceiverType, LinkedFunction Target);

internal sealed class LinkedFunction(int denseId, nint cell, nint code, int codeWords, int systemTarget,
    ImageFunction image, ModuleImage sourceImage, VmHostBinding? hostBinding = null)
{
    internal int DenseId { get; } = denseId;
    internal nint Cell { get; } = cell;
    internal nint Code { get; } = code;
    internal int CodeWords { get; } = codeWords;
    // Frame shape read on every script call; fixed by the declaration.
    internal uint ArgumentWords { get; } = checked((uint)image.ArgumentSpace + (image.HasThis ? 2u : 0u) + (image.ReturnOnStack ? 2u : 0u));
    internal uint StackNeeded { get; } = checked((uint)(image.Code?.StackNeeded ?? 0));
    internal uint VariableSpace { get; } = image.Code?.VariableSpace ?? 0;
    internal int SystemTarget { get; } = systemTarget;
    internal VmHostBinding? HostBinding { get; } = hostBinding;
    internal VmHostCallLayout? HostLayout { get; } = image.System?.Kind == 1 ? new VmHostCallLayout(image, sourceImage) : null;
    internal int[]? IndirectCallSignatures { get; set; }
    // Resolved by the VM on first invocation of a system function; type and
    // identity tables are engine-wide, so the route is valid for every context.
    internal VmHostRoute? HostRoute { get; set; }
    // Last receiver type and override resolved for this virtual or interface
    // method; replaced as a unit so a reader never sees a mismatched pair.
    internal VirtualTarget? VirtualCache { get; set; }
    // Zero denotes an unbound imported function. Updated only at publication.
    internal int ImportTarget { get; set; }
    internal ImageFunction Image { get; } = image;
    internal ModuleImage SourceImage { get; } = sourceImage;

    // Frame entry must zero the heap-allocated locals of the new frame so a
    // stale pointer from a previous call can never be observed. The offsets are
    // fixed for the lifetime of the function, so compute them once instead of
    // walking the local metadata on every call.
    internal int[] HeapLocalOffsets { get; } = ComputeHeapLocalOffsets(image);

    private static int[] ComputeHeapLocalOffsets(ImageFunction image)
    {
        if (image.Code is not { } code) return [];
        int count = 0;
        foreach (var local in code.Locals)
            if (local.Offset > 0 && local.OnHeap && (unchecked((uint)local.Type.Id) & 0x1c000000u) != 0) ++count;
        if (count == 0) return [];
        var offsets = new int[count];
        int index = 0;
        foreach (var local in code.Locals)
            if (local.Offset > 0 && local.OnHeap && (unchecked((uint)local.Type.Id) & 0x1c000000u) != 0)
                offsets[index++] = local.Offset;
        return offsets;
    }
}

internal sealed record LinkedGlobal(nint Address, ImageGlobal Image);

internal sealed class LinkedImage
{
    private readonly RuntimeImageLinker _owner;
    private readonly Dictionary<int, LinkedType> _types;
    private readonly Dictionary<int, LinkedFunction> _functions;
    private readonly Dictionary<uint, LinkedGlobal> _globals;
    private readonly nint[] _constants;

    internal LinkedImage(RuntimeImageLinker owner, ModuleImage image, Dictionary<int, LinkedType> types,
        Dictionary<int, LinkedFunction> functions, Dictionary<uint, LinkedGlobal> globals, nint[] constants)
    {
        _owner = owner;
        Image = image;
        _types = types; _functions = functions; _globals = globals;
        _constants = constants;
    }
    internal ModuleImage Image { get; }
    internal VmHeap Heap => _owner.Heap;
    internal bool ContainsGlobal(nuint address, nuint bytes) => _owner.ContainsGlobal(address, bytes);
    internal int[] CaptureImportTargets(int[]? reusable = null)
    {
        var functions = _owner.DenseFunctions;
        var targets = reusable != null && reusable.Length == functions.Length ? reusable : new int[functions.Length];
        for (int i = 1; i < functions.Length; ++i)
            targets[i] = functions[i]?.ImportTarget ?? 0;
        return targets;
    }
    internal LinkedType?[] DenseTypes => _owner.DenseTypes;
    internal LinkedFunction?[] DenseFunctions => _owner.DenseFunctions;
    internal nint GetGlobalAddress(uint nativeId) => _globals[nativeId].Address;
    internal LinkedFunction GetFunction(int nativeId) => _functions[nativeId];
    internal LinkedFunction GetEngineFunction(int nativeId) => _owner.GetEngineFunction(nativeId);
    internal nint GetEngineTypeCell(int nativeId) => _owner.GetEngineTypeCell(nativeId);
    internal nint GetTypeCell(int nativeId) => _types[nativeId].Cell;
    internal nint GetConstantAddress(int index) => _constants[index];
}

internal sealed class LinkTransaction : IDisposable
{
    private readonly RuntimeImageLinker _owner;
    private readonly List<int> _typeIds;
    private readonly List<int> _functionIds;
    private readonly List<uint> _globalIds;
    private LinkedImage? _image;
    private bool _finished;

    internal LinkTransaction(RuntimeImageLinker owner, int typeCapacity, int functionCapacity, int globalCapacity,
        int allocationCount, int constantCount, int typeCount, int functionCount,
        LinkedType?[] previousTypeTable, LinkedFunction?[] previousFunctionTable)
    {
        _owner = owner;
        _typeIds = new(typeCapacity); _functionIds = new(functionCapacity); _globalIds = new(globalCapacity);
        AllocationCount = allocationCount; ConstantCount = constantCount; TypeCount = typeCount; FunctionCount = functionCount;
        PreviousTypeTable = previousTypeTable; PreviousFunctionTable = previousFunctionTable;
    }
    internal IReadOnlyList<int> TypeIds => _typeIds;
    internal IReadOnlyList<int> FunctionIds => _functionIds;
    internal IReadOnlyList<uint> GlobalIds => _globalIds;
    internal int AllocationCount { get; }
    internal int ConstantCount { get; }
    internal int TypeCount { get; }
    internal int FunctionCount { get; }
    internal LinkedType?[] PreviousTypeTable { get; }
    internal LinkedFunction?[] PreviousFunctionTable { get; }
    internal LinkedImage Image => _image ?? throw new InvalidOperationException("The image is not prepared.");
    internal void AddType(int id) => _typeIds.Add(id);
    internal void AddFunction(int id) => _functionIds.Add(id);
    internal void AddGlobal(uint id) => _globalIds.Add(id);
    internal void SetImage(LinkedImage image) => _image = image;
    internal void Commit()
    {
        if (_finished) throw new InvalidOperationException("The image link transaction has finished.");
        _owner.Commit(this, Image.Image);
        _finished = true;
    }
    public void Dispose()
    {
        if (_finished) return;
        _finished = true;
        _owner.Rollback(this);
    }
}
