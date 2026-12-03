using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.StandardLibrary;

namespace AngelScript;

/// <summary>Owns registered host bindings and linked script modules.</summary>
public sealed unsafe class ScriptEngine : IDisposable, IRuntimeImageServices
{
    internal readonly record struct Registration(uint Kind, ulong Value, ulong Id, string Object, string Declaration);
    private readonly List<Registration> registrations = [];
    private readonly List<HostBindingTarget> bindings = [];
    private readonly Dictionary<Type, (string Name, int Size)> valueTypes = [];
    private readonly List<(Type Type, string Name, int Size, string Member)> generatedTypeDependencies = [];
    private readonly Dictionary<string, ScriptModule> modules = new(StringComparer.Ordinal);
    private readonly List<ScriptModule> retiringModules = [];
    private readonly List<ScriptModule> retainedModules = [];
    private int publicationDepth;
    private ulong moduleVersion;
    internal ulong ModuleVersion => moduleVersion;
    private bool drainingModules;
    private int activeCollections;
    private List<ScriptModule>? detectorLeases;
    private readonly HashSet<ScriptContext> contexts = [];
    private readonly RuntimeImageLinker linker;
    private readonly Utf8StringStorage strings;
    private readonly VmArrayOperations arrays;
    private bool frozen, disposing, disposed;
    private int hostHandles;
    private bool storageDisposed;
    private int stringSlotSize = IntPtr.Size;
    private readonly long maxStackBytes;
    private readonly int maxCallDepth;
    private readonly ScriptDispatchMode dispatchMode;
    private readonly int ownerThread = Environment.CurrentManagedThreadId;

    public ScriptEngine(ScriptEngineOptions? options = null)
    {
        options ??= new ScriptEngineOptions();
        // Measured Auto policy: JIT runs varied from a 16% geometric gain to a 13%
        // per-workload regression, and AOT regressed arithmetic by 8%. The plan's
        // rule therefore keeps Auto on the bounded Switch interpreter.
        dispatchMode = options.DispatchMode == ScriptDispatchMode.Auto ? ScriptDispatchMode.Switch : options.DispatchMode;
        maxStackBytes = options.MaxStackBytes;
        maxCallDepth = options.MaxCallDepth;
        linker = new RuntimeImageLinker(this);
        strings = new Utf8StringStorage(linker.Heap.Allocations);
        arrays = new VmArrayOperations(linker.Heap.Allocations);
    }

    internal IReadOnlyList<Registration> Freeze()
    {
        CheckAvailable();
        if (frozen) throw new InvalidOperationException("An engine can have only one compiler session.");
        foreach (var dependency in generatedTypeDependencies)
        {
            if (!valueTypes.TryGetValue(dependency.Type, out var registered) ||
                registered.Name != dependency.Name || registered.Size != dependency.Size)
                throw new InvalidOperationException($"Generated binding '{dependency.Member}' requires value type {dependency.Type} registered as '{dependency.Name}' with size {dependency.Size}.");
        }
        frozen = true;
        return registrations;
    }
    private void Check()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("The script engine is confined to its creating thread.");
    }
    private void CheckAvailable()
    {
        Check();
        ObjectDisposedException.ThrowIf(disposing, this);
    }
    private void CheckRegistration() { CheckAvailable(); if (frozen) throw new InvalidOperationException("Registration is frozen."); }

    public void RegisterStandardLibrary()
    {
        CheckRegistration();
        if (registrations.Any(r => r.Kind == 6))
            throw new InvalidOperationException("The standard library is already registered.");
        registrations.Add(new(6, 0, 0, "", ""));
    }

    public void RegisterFunction(string declaration, delegate* managed<ref HostCall, void> invoke, object? target = null)
        => AddBinding(3, "", declaration, invoke, target);
    public void RegisterMethod<T>(string declaration, delegate* managed<ref HostCall, void> invoke) where T : unmanaged
        => AddBinding(4, GetTypeName<T>(), declaration, invoke, null);
    public void RegisterValueConstructor<T>(string declaration, delegate* managed<ref HostCall, void> invoke) where T : unmanaged
        => AddBinding(5, GetTypeName<T>(), declaration, invoke, null);
    /// <summary>Records a generated binding's value-type identity for validation when registrations are frozen.</summary>
    public void RegisterGeneratedTypeDependency<T>(string name, string member) where T : unmanaged
    {
        CheckRegistration();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        generatedTypeDependencies.Add((typeof(T), name, Unsafe.SizeOf<T>(), member));
    }
    public void RegisterValueType<T>(string name, ReadOnlySpan<ScriptFieldDescriptor> fields) where T : unmanaged
    {
        CheckRegistration();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (typeof(T).IsAutoLayout || RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            throw new ArgumentException($"Type {typeof(T)} must have an unmanaged sequential or explicit layout.");
        if (valueTypes.ContainsKey(typeof(T)) || valueTypes.Values.Any(v => v.Name == name))
            throw new InvalidOperationException($"Value type {name} is already registered.");
        int size = Unsafe.SizeOf<T>();
        var declarations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(field.Declaration, nameof(fields));
            if (field.Offset < 0 || field.Offset > short.MaxValue || field.Offset >= size)
                throw new ArgumentOutOfRangeException(nameof(fields), $"Invalid offset for {field.Declaration}.");
            if (!declarations.Add(field.Declaration))
                throw new ArgumentException($"Duplicate field declaration: {field.Declaration}", nameof(fields));
        }
        valueTypes.Add(typeof(T), (name, size));
        registrations.Add(new(1, (ulong)size, 0x10a, name, ""));
        foreach (var field in fields) registrations.Add(new(2, (ulong)field.Offset, 0, name, field.Declaration));
    }
    private string GetTypeName<T>() where T : unmanaged => valueTypes.TryGetValue(typeof(T), out var type)
        ? type.Name : throw new InvalidOperationException($"Value type {typeof(T)} is not registered.");
    internal bool IsRegisteredValueType<T>(Compilation.ImageType type) where T : unmanaged =>
        valueTypes.TryGetValue(typeof(T), out var registered) &&
        registered.Name == (type.Namespace.Length == 0 ? type.Name : type.Namespace + "::" + type.Name) &&
        registered.Size == type.Size && registered.Size == Unsafe.SizeOf<T>();
    private void AddBinding(uint kind, string type, string declaration, delegate* managed<ref HostCall, void> invoke, object? target)
    {
        CheckRegistration();
        ArgumentException.ThrowIfNullOrWhiteSpace(declaration);
        if (invoke == null) throw new ArgumentNullException(nameof(invoke));
        if (registrations.Any(r => r.Kind == kind && r.Object == type && r.Declaration == declaration))
            throw new InvalidOperationException($"Duplicate binding: {declaration}");
        bindings.Add(new(invoke, target));
        registrations.Add(new(kind, 0, (ulong)bindings.Count, type, declaration));
    }
    internal bool ResolveIdentity(byte kind, ulong id) => kind == 1 ? id > 0 && id <= (ulong)bindings.Count :
        kind == 2 ? id is >= 1 and <= 18 : kind == 3 && (VmStringOperations.Supports(id) || VmArrayOperations.Supports(id));
    int IRuntimeImageServices.ResolveSystem(ImageSystem system) => system.Kind == 1 && system.Id > 0 && system.Id <= (ulong)bindings.Count
        ? checked((int)system.Id - 1) : system.Kind == 2 && system.Id is >= 1 and <= 18 ||
            system.Kind == 3 && (VmStringOperations.Supports(system.Id) || VmArrayOperations.Supports(system.Id)) ? 0 : -1;
    nint IRuntimeImageServices.CreateStringConstant(ReadOnlySpan<byte> bytes)
    {
        nuint size = checked((nuint)stringSlotSize + (nuint)sizeof(nuint));
        nuint* allocation = (nuint*)NativeMemory.AllocZeroed(size);
        if (allocation == null) throw new OutOfMemoryException();
        *allocation = size;
        linker.Heap.Allocations.Allocated(size);
        void* slot = allocation + 1;
        try { strings.Assign(slot, bytes); return (nint)slot; }
        catch { NativeMemory.Free(allocation); linker.Heap.Allocations.Freed(size); throw; }
    }
    void IRuntimeImageServices.DestroyStringConstant(nint address)
    {
        strings.Destroy((void*)address);
        nuint* allocation = (nuint*)address - 1;
        nuint size = *allocation;
        NativeMemory.Free(allocation);
        linker.Heap.Allocations.Freed(size);
    }

    internal bool HasModule(string name) { CheckAvailable(); return modules.ContainsKey(name) || retiringModules.Any(m => m.Name == name) || retainedModules.Any(m => m.Name == name); }
    internal ScriptModule Publish(ModuleImage image, Action? discardCompilerModule = null)
    {
        CheckAvailable();
        modules.EnsureCapacity(checked(modules.Count + 1));
        if (HasModule(image.Module)) throw new InvalidOperationException($"Module {image.Module} is already loaded or awaiting cleanup.");
        // Linking can change import targets and dense tables, even if publication fails.
        unchecked { ++moduleVersion; }
        if (image.Constants.Length != 0)
            stringSlotSize = Math.Max(IntPtr.Size, image.Types.FirstOrDefault(t => t.Name == "string" && t.Namespace.Length == 0)?.Size ?? IntPtr.Size);
        ++publicationDepth;
        try { return PublishImage(image, discardCompilerModule); }
        finally
        {
            --publicationDepth;
            if (publicationDepth == 0) DrainRetiringModules();
        }
    }
    private ScriptModule PublishImage(ModuleImage image, Action? discardCompilerModule)
    {
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        int initializedGlobals = 0;
        try
        {
            foreach (uint id in image.RootGlobals)
            {
                var global = image.Globals.First(g => g.Id == id);
                if (global.Initializer >= 0)
                {
                    var function = linked.GetFunction(global.Initializer);
                    using var vm = new VmMachine(linked, function, checked((nuint)maxStackBytes), maxCallDepth, null, strings, arrays, dispatchMode, this);
                    vm.Prepare(function);
                    if (vm.Execute() != VmRunStatus.Finished)
                        throw new InvalidOperationException($"Global initializer {global.Declaration} failed: {vm.State.ExceptionDescription}", vm.State.HostException);
                }
                ++initializedGlobals;
            }
            var module = new ScriptModule(this, linked, discardCompilerModule);
            transaction.Commit();
            modules.Add(image.Module, module);
            if (detectorLeases != null) EnsureDetectorLeases();
            return module;
        }
        catch (Exception publicationError)
        {
            try { CleanupGlobals(linked, initializedCount: initializedGlobals); }
            catch (Exception cleanupError) { throw new AggregateException("Module publication and global cleanup both failed.", publicationError, cleanupError); }
            throw;
        }
    }
    private void CleanupGlobals(LinkedImage linked, int[]? importTargets = null, int initializedCount = int.MaxValue)
    {
        var image = linked.Image;
        // A global object necessarily has an initializer, but a module with only
        // primitive globals may have no script function at all.
        var anchor = image.Functions.Where(f => f.Code != null)
            .OrderBy(f => (long)f.Code!.StackNeeded + f.ArgumentSpace).FirstOrDefault();
        if (anchor == null) return;
        var function = linked.GetFunction(anchor.Id);
        using var vm = new VmMachine(linked, function, checked((nuint)maxStackBytes), maxCallDepth, null, strings, arrays, dispatchMode, this);
        if (importTargets != null) vm.SetImportTargets(importTargets);
        vm.Prepare(function);
        if (vm.State.FramePointer == null) throw new InvalidOperationException("Unable to prepare global cleanup context.");
        // The anchor is never executed; its frame is only a continuation for destructors.
        vm.State.Status = VmRunStatus.Finished;
        List<Exception>? errors = null;
        foreach (uint id in image.RootGlobals.Take(initializedCount))
        {
            try { vm.ReleaseGlobal(image.Globals.First(g => g.Id == id)); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        try { vm.CollectCycles(); }
        catch (Exception error) { (errors ??= []).Add(error); }
        if (errors != null) throw new AggregateException("Global cleanup failed.", errors);
    }
    VmHostBinding? IRuntimeImageServices.ResolveHostBinding(ImageFunction function, ModuleImage image)
    {
        if (function.System is not { Kind: 1 } system || system.Id == 0 || system.Id > (ulong)bindings.Count)
            return null;
        RuntimeTypeHandle Find(int id)
        {
            int bare = id & ~0x60000000;
            var type = image.Types.FirstOrDefault(t => t.Id == bare);
            if (type == null) return default;
            foreach (var pair in valueTypes)
                if (pair.Value.Name == type.Name && pair.Value.Size == type.Size) return pair.Key.TypeHandle;
            return default;
        }
        var parameters = function.Parameters.Select(p => Find(p.Type.Id)).ToArray();
        int index = checked((int)system.Id - 1);
        return new VmHostBinding(&HostBindingTarget.Dispatch, bindings[index], parameters,
            Find(function.ReturnType.Id), Find(function.ObjectType), strings);
    }

    public ScriptContext CreateContext() { CheckAvailable(); var context = new ScriptContext(this); contexts.Add(context); return context; }
    internal VmMachine CreateMachine(LinkedImage image, LinkedFunction function)
    {
        var machine = new VmMachine(image, function, checked((nuint)maxStackBytes), maxCallDepth, null, strings, arrays, dispatchMode, this);
        try { machine.SetImportTargets(image.CaptureImportTargets()); return machine; }
        catch { machine.Dispose(); throw; }
    }
    // SetArgObject copies reference-type values through the script type's copy
    // factory, rather than copying its payload (which may contain owned handles).
    internal unsafe nint CopyContextObject(LinkedImage image, ImageDataType type, nint source, int[] imports)
    {
        int dense = VmState.Read<int>((void*)image.GetTypeCell(type.Id & ~0x60000000));
        var target = image.DenseTypes[dense] ?? throw new InvalidDataException("Invalid script argument type.");
        int factoryId = target.Image.Behaviours[2];
        if (factoryId < 0) return CopyContextObjectWithAssignment(image, type, source, imports, target);
        var factory = image.GetFunction(factoryId);
        if (factory.Image.Code == null || factory.Image.HasThis || factory.Image.ReturnOnStack || factory.Image.Parameters.Length != 1)
            throw new InvalidDataException($"Invalid copy factory for {target.Image.Name}.");
        using var vm = CreateMachine(image, factory);
        vm.SetImportTargets(imports);
        vm.Prepare(factory);
        if (vm.State.FramePointer == null)
            throw new InvalidOperationException(vm.State.ExceptionDescription ?? "Unable to prepare copy factory.");
        var parameter = factory.Image.Parameters[0];
        bool reference = (parameter.Modifiers & 3) != 0 || (parameter.Type.Flags & 1) != 0;
        if (!reference)
        {
            if ((parameter.Type.Id & 0x40000000) == 0)
                throw new InvalidDataException($"Invalid copy factory argument for {target.Image.Name}.");
            vm.RetainHostHandle(source, parameter.Type);
        }
        nint* handleCell = stackalloc nint[1];
        *handleCell = source;
        VmState.Write(vm.State.FramePointer, reference && (parameter.Type.Id & 0x40000000) != 0
            ? (nint)handleCell : source);
        VmRunStatus status;
        do { status = vm.Execute(); } while (status == VmRunStatus.Suspended);
        if (status != VmRunStatus.Finished)
            throw new InvalidOperationException(vm.State.ExceptionDescription ?? "Script object copy failed.", vm.State.HostException);
        nint result = vm.State.ObjectRegister;
        if (result == 0) throw new InvalidOperationException("Script object copy factory returned null.");
        vm.RetainHostHandle(result, type);
        return result;
    }

    private unsafe nint CopyContextObjectWithAssignment(LinkedImage image, ImageDataType type, nint source,
        int[] imports, LinkedType target)
    {
        int factoryId = target.Image.Behaviours[0];
        if (factoryId < 0 || target.Image.Behaviours[6] < 0)
            throw new InvalidOperationException($"Type {target.Image.Name} has neither a copy factory nor a default factory and assignment operator.");
        var factory = image.GetFunction(factoryId);
        if (factory.Image.Code == null || factory.Image.HasThis || factory.Image.ReturnOnStack || factory.Image.Parameters.Length != 0)
            throw new InvalidDataException($"Invalid default factory for {target.Image.Name}.");
        nint result;
        using (var vm = CreateMachine(image, factory))
        {
            vm.SetImportTargets(imports);
            vm.Prepare(factory);
            if (vm.State.FramePointer == null)
                throw new InvalidOperationException(vm.State.ExceptionDescription ?? "Unable to prepare default factory.");
            VmRunStatus status;
            do { status = vm.Execute(); } while (status == VmRunStatus.Suspended);
            if (status != VmRunStatus.Finished)
                throw new InvalidOperationException(vm.State.ExceptionDescription ?? "Script object construction failed.", vm.State.HostException);
            result = vm.State.ObjectRegister;
            if (result == 0) throw new InvalidOperationException("Script object factory returned null.");
            vm.RetainHostHandle(result, type);
        }
        try
        {
            using var vm = CreateMachine(image, factory);
            vm.SetImportTargets(imports);
            vm.Prepare(factory);
            if (vm.State.FramePointer == null)
                throw new InvalidOperationException(vm.State.ExceptionDescription ?? "Unable to prepare assignment.");
            vm.PrepareObjectAssignment(result, source, target.DenseId);
            VmRunStatus status;
            do { status = vm.Execute(); } while (status == VmRunStatus.Suspended);
            if (status != VmRunStatus.Finished)
                throw new InvalidOperationException(vm.State.ExceptionDescription ?? "Script object assignment failed.", vm.State.HostException);
            return result;
        }
        catch
        {
            ReleaseContextValue(image, factory, imports, type, result);
            throw;
        }
    }
    internal void Remove(ScriptContext context) => contexts.Remove(context);
    internal ScriptModule[] AcquireContextLease(ScriptModule module)
    {
        CheckAvailable();
        module.EnsureAvailable();
        var visited = new HashSet<ScriptModule>();
        void Visit(ScriptModule current)
        {
            if (!visited.Add(current)) return;
            foreach (int id in current.Linked.Image.RootImports)
            {
                var import = current.Linked.GetFunction(id);
                if (import.ImportTarget != 0 && import.Image.ImportModule is { } source &&
                    modules.TryGetValue(source, out var provider)) Visit(provider);
            }
            // Shared code and types can reference an owner without an import.
            void VisitOwner(string name)
            {
                if (modules.TryGetValue(name, out var owner)) Visit(owner);
            }
            foreach (var type in current.Linked.Image.Types)
                if (type.HasModule) VisitOwner(type.Module);
            foreach (var function in current.Linked.Image.Functions)
                if (function.Code != null) VisitOwner(function.Module);
            foreach (var global in current.Linked.Image.Globals) VisitOwner(global.Module);
        }
        Visit(module);
        var leases = visited.ToArray();
        foreach (var lease in leases)
            if (lease.ContextLeases == int.MaxValue) throw new InvalidOperationException("Too many module leases.");
        foreach (var lease in leases) ++lease.ContextLeases;
        return leases;
    }
    internal ScriptModule[] DuplicateLeases(IEnumerable<ScriptModule> source)
    {
        var leases = source.Distinct().ToArray();
        foreach (var module in leases)
            if (module.ContextLeases == int.MaxValue) throw new InvalidOperationException("Too many module leases.");
        foreach (var module in leases) ++module.ContextLeases;
        return leases;
    }

    // Candidate-map references can outlive the VM that performed the step.
    // Keep their code, globals and imports alive until the detector releases
    // its map, and include modules published during an in-progress pass.
    internal void EnsureDetectorLeases()
    {
        detectorLeases ??= [];
        foreach (var module in modules.Values.Concat(retiringModules).Concat(retainedModules))
        {
            if (detectorLeases.Contains(module)) continue;
            if (module.ContextLeases == int.MaxValue) throw new InvalidOperationException("Too many module leases.");
            detectorLeases.Add(module);
            ++module.ContextLeases;
        }
    }

    internal void ReleaseDetectorLeases()
    {
        var leases = detectorLeases;
        if (leases == null) return;
        detectorLeases = null;
        ReleaseContextLease(leases.ToArray());
    }

    // Collection can enter arbitrary script destructors. Keep every published or
    // retiring module alive across those callbacks, including modules unrelated
    // to the context that happened to request this engine-wide collection.
    internal ScriptModule[] BeginCollection()
    {
        if (activeCollections == int.MaxValue) throw new InvalidOperationException("Too many active collections.");
        var leases = DuplicateLeases(modules.Values.Concat(retiringModules).Concat(retainedModules));
        ++activeCollections;
        return leases;
    }

    internal void EndCollection(ScriptModule[] leases)
    {
        --activeCollections;
        ReleaseContextLease(leases);
    }

    internal int[] CaptureCollectionImports(LinkedImage origin, int[] originTargets)
    {
        var targets = origin.CaptureImportTargets();
        void Restore(LinkedImage image, int[]? saved)
        {
            if (saved == null) return;
            foreach (int id in image.Image.RootImports)
            {
                int dense = image.GetFunction(id).DenseId;
                if ((uint)dense < (uint)saved.Length && (uint)dense < (uint)targets.Length)
                    targets[dense] = saved[dense];
            }
        }
        foreach (var module in retiringModules.Concat(retainedModules))
            Restore(module.Linked, module.CleanupImportTargets);
        // Preserve the caller's prepared import bindings without applying its
        // older snapshot to unrelated modules compiled in the meantime.
        Restore(origin, originTargets);
        return targets;
    }

    internal HandleLease RetainHandle(VmMachine vm, ImageDataType type, nint value,
        ScriptModule[] leases, IEnumerable<ScriptModule[]> additionalLeases, LinkedFunction anchor, int[] imports)
    {
        CheckAvailable();
        var retained = DuplicateLeases(leases.Concat(additionalLeases.SelectMany(static x => x)));
        try
        {
            if (hostHandles == int.MaxValue) throw new InvalidOperationException("Too many host handles.");
            vm.RetainHostHandle(value, type);
            try
            {
                var result = new HandleLease(this, vm.State.Image, anchor, (int[])imports.Clone(), type, value, retained);
                ++hostHandles;
                return result;
            }
            catch { vm.ReleaseHostHandle(value, type); throw; }
        }
        catch { ReleaseContextLease(retained); throw; }
    }

    internal void ReleaseHandle(HandleLease handle)
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("The script engine is confined to its creating thread.");
        bool consumed = false;
        try
        {
            using var vm = new VmMachine(handle.Image, handle.Anchor, checked((nuint)maxStackBytes), maxCallDepth,
                null, strings, arrays, dispatchMode, this);
            vm.SetImportTargets(handle.Imports);
            vm.Prepare(handle.Anchor);
            if (vm.State.FramePointer == null) throw new InvalidOperationException("Unable to prepare handle cleanup context.");
            vm.State.Status = VmRunStatus.Finished;
            handle.MarkReleased();
            consumed = true;
            vm.ReleaseHostHandle(handle.Value, handle.Type);
        }
        finally
        {
            if (consumed)
            {
                --hostHandles;
                try { ReleaseContextLease(handle.Leases); }
                finally { if (disposed && hostHandles == 0) DisposeStorage(); }
            }
        }
    }
    internal void ReleaseContextValue(LinkedImage image, LinkedFunction anchor, int[] imports, ImageDataType type, nint value)
    {
        if (value == 0) return;
        using var vm = new VmMachine(image, anchor, checked((nuint)maxStackBytes), maxCallDepth,
            null, strings, arrays, dispatchMode, this);
        vm.SetImportTargets(imports);
        vm.Prepare(anchor);
        if (vm.State.FramePointer == null) throw new InvalidOperationException("Unable to prepare argument cleanup context.");
        vm.State.Status = VmRunStatus.Finished;
        vm.ReleaseHostHandle(value, type);
    }
    internal void ReleaseContextLease(ScriptModule[] leases)
    {
        foreach (var module in leases) --module.ContextLeases;
        if (publicationDepth == 0) DrainRetiringModules();
    }
    internal void Remove(ScriptModule module)
    {
        unchecked { ++moduleVersion; }
        if (modules.TryGetValue(module.Name, out var current) && ReferenceEquals(current, module)) modules.Remove(module.Name);
        module.CleanupImportTargets = module.Linked.CaptureImportTargets();
        linker.Deactivate(module.Linked);
        retiringModules.Add(module);
        if (publicationDepth == 0) DrainRetiringModules();
    }
    private void DrainRetiringModules()
    {
        if (drainingModules || publicationDepth != 0) return;
        drainingModules = true;
        List<Exception>? errors = null;
        try
        {
            // Detector-owned leases cannot wait for global cleanup, which is
            // itself gated on those leases. Finish the in-progress collector
            // first, while the retiring module's globals and imports are live.
            if (activeCollections == 0 && detectorLeases != null &&
                retiringModules.Any(module => module.ContextLeases == 1 && detectorLeases.Contains(module)))
            {
                var anchorModule = detectorLeases.FirstOrDefault(module =>
                    module.Linked.Image.Functions.Any(function => function.Code != null));
                if (anchorModule == null)
                    throw new InvalidOperationException("No script frame is available to reconcile collector leases.");
                var anchorImage = anchorModule.Linked.Image.Functions.Where(function => function.Code != null)
                    .OrderBy(function => (long)function.Code!.StackNeeded + function.ArgumentSpace).First();
                var anchor = anchorModule.Linked.GetFunction(anchorImage.Id);
                using var vm = new VmMachine(anchorModule.Linked, anchor, checked((nuint)maxStackBytes), maxCallDepth,
                    null, strings, arrays, dispatchMode, this);
                if (anchorModule.CleanupImportTargets != null) vm.SetImportTargets(anchorModule.CleanupImportTargets);
                vm.Prepare(anchor);
                if (vm.State.FramePointer == null) throw new InvalidOperationException("Unable to prepare collector reconciliation context.");
                vm.State.Status = VmRunStatus.Finished;
                vm.CollectCycles();
            }
            while (true)
            {
                int index = retiringModules.FindIndex(module => module.ContextLeases == 0);
                if (index < 0) break;
                var module = retiringModules[index];
                // Keep the module visible to a collector started by its global
                // cleanup until all collector callbacks have returned.
                if (!module.GlobalsCleaned)
                {
                    module.GlobalsCleaned = true;
                    try { CleanupGlobals(module.Linked, module.CleanupImportTargets); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                }
                retiringModules.RemoveAt(index);
                try { linker.Unpublish(module.Linked); }
                catch (Exception error) { (errors ??= []).Add(error); }
                if (linker.HasLiveScriptObjects) retainedModules.Add(module);
                else
                {
                    try { module.DiscardCompilerModule(); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                }
            }
            if (!linker.HasLiveScriptObjects)
            {
                foreach (var module in retainedModules)
                {
                    try { linker.Unpublish(module.Linked); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                    try { module.DiscardCompilerModule(); }
                    catch (Exception error) { (errors ??= []).Add(error); }
                }
                retainedModules.Clear();
            }
        }
        finally { drainingModules = false; }
        if (errors != null) throw new AggregateException("Module cleanup failed.", errors);
    }
    internal void EnsureAlive() => Check();
    public void Dispose()
    {
        if (disposed) return;
        if (disposing || drainingModules || publicationDepth != 0 || activeCollections != 0)
            throw new InvalidOperationException("The engine is disposing, publishing, cleaning up a module, or collecting.");
        Check();
        disposing = true;
        try
        {
            foreach (var context in contexts.ToArray()) context.Dispose();
            foreach (var module in modules.Values.ToArray()) module.Dispose();
            // A host handle may keep code and object storage alive, but engine
            // disposal still removes global roots before returning.
            drainingModules = true;
            try
            {
                foreach (var module in retiringModules)
                {
                    if (module.GlobalsCleaned) continue;
                    module.GlobalsCleaned = true;
                    CleanupGlobals(module.Linked, module.CleanupImportTargets);
                }
            }
            finally { drainingModules = false; }
            DrainRetiringModules();
            disposed = true;
            if (hostHandles == 0) DisposeStorage();
        }
        finally { disposing = false; }
    }

    private void DisposeStorage()
    {
        if (storageDisposed) return;
        storageDisposed = true;
        arrays.Dispose();
        linker.Dispose();
        strings.Dispose();
    }
}
