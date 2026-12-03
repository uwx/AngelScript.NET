using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed unsafe class VmHostCallTests
{
    [Fact]
    public void ScalarCallsAndAliasedReferencesInvokeTypedManagedThunks()
    {
        const string source = "int calc(int n) { int x=n; bump(x,x); return add(x,3); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(10u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int calc(int)", [5], (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(1, "int add(int, int)"), new(2, "void bump(int &inout, int &inout)")]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
        for (int i = 0; i < 200; ++i)
        {
            vm.Prepare(function);
            vm.State.FramePointer[0] = 5;
            vm.Execute();
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        uint checksum = 0;
        for (int i = 0; i < 1000; ++i)
        {
            vm.Prepare(function);
            vm.State.FramePointer[0] = 5;
            vm.Execute();
            checksum += vm.State.Low32;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(10000u, checksum);
        Assert.Equal(0, allocated);
    }

    [Theory]
    [InlineData(true, 255u)]
    [InlineData(false, 0u)]
    public void HostBooleanReturnUsesCompilerRepresentation(bool value, uint expected)
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u); Function(writer, 1, "bool flag()");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "boolabi"); writer.Write(1u); Text(writer, "test"); Text(writer, "bool run() { return flag(); }");
        }
        compiler.Compile(request.ToArray());
        var original = compiler.ReadImage("boolabi"u8, static (kind, id) => kind == 1 && id == 1 || kind == 2 && id is >= 1 and <= 18);
        var image = original with { Abi = original.Abi with { BoolTrue = 255 } };
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&ReturnBoolean, value)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(expected, vm.State.Low32);
    }

    [Fact]
    public void HostBooleanArgumentsUseCanonicalManagedRepresentation()
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u); Function(writer, 1, "bool canonical(bool)");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "boolarg"); writer.Write(1u); Text(writer, "test");
            Text(writer, "bool run(bool value) { return canonical(value); }");
        }
        compiler.Compile(request.ToArray());
        var original = compiler.ReadImage("boolarg"u8, static (kind, id) => kind == 1 && id == 1 || kind == 2 && id is >= 1 and <= 18);
        var image = original with { Abi = original.Abi with { BoolTrue = 255 } };
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&CheckCanonicalBoolean, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 255;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(255u, vm.State.Low32);
    }

    private static void CheckCanonicalBoolean(ref VmHostCall call)
    {
        bool value = call.GetArgument<bool>(0);
        bool canonical = Unsafe.As<bool, byte>(ref value) == 1;
        call.SetReturnValue(in canonical);
    }

    private static void ReturnBoolean(ref VmHostCall call)
    {
        bool value = (bool)call.Target!;
        call.SetReturnValue(in value);
    }

    [Fact]
    public void EnumArgumentOccupiesOneWordBeforeFollowingArgument()
    {
        var image = Compile("enum E { A } int calc() { return add(1,2); }");
        var host = Assert.Single(image.Functions, f => f.Name == "add" && f.System != null);
        var enumeration = Assert.Single(image.Types, t => t.Name == "E");
        var parameters = (ImageParameter[])host.Parameters.Clone();
        parameters[0] = parameters[0] with { Type = new ImageDataType(enumeration.Id, 0) };
        var layout = new VmHostCallLayout(host with { Parameters = parameters }, image);
        Assert.Equal(0, layout.Offsets[0]);
        Assert.Equal(1, layout.Offsets[1]);
    }

    [Fact]
    public void DynamicArgumentCarriesRuntimeTypeAndFollowingArgument()
    {
        const string source = "int calc(int n) { return inspect(n,7); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, null), new(&Mix, null), new(&Alias, null), new(&ManagedRef, null), new(&Inspect, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [5],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(7, "int inspect(const ?&in, int)")]);
        Assert.Equal(0, native.State);
        Assert.Equal(16u, vm.State.Low32);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void DynamicArgumentRejectsMismatchedManagedType()
    {
        var image = Compile("int calc(int n) { return inspect(n,7); }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, null), new(&Mix, null), new(&Alias, null), new(&ManagedRef, null), new(&WrongDynamicType, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("The host argument type does not match the script declaration.", vm.State.ExceptionDescription);
    }

    private static void WrongDynamicType(ref VmHostCall call) => _ = call.GetArgument<double>(0);

    private static void Inspect(ref VmHostCall call)
    {
        int result = call.GetRuntimeTypeId(0) + call.GetArgument<int>(0) + call.GetArgument<int>(1);
        call.SetReturnValue(in result);
    }

    [Fact]
    public void HostFunctionHandleInvokesManagedThunk()
    {
        const string source = "funcdef int Binary(int,int); int calc(int n) { Binary@ f=@add; return f(n,3); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [5],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(1, "int add(int, int)")]);
        Assert.Equal(0, native.State);
        Assert.Equal(8u, vm.State.Low32);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void MixedWidthArgumentsAndReturnsMatchNative()
    {
        const string source = "int calc(int n) { return int(mix(n,int64(10000000000),7)); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, null), new(&Mix, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [5], (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(4, "int64 mix(int, int64, int)")]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void BoundServiceTargetIsPreservedAcrossCalls()
    {
        var image = Compile("int calc(int n) { return add(n,1)+add(n,2); }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        var service = new CounterService();
        VmHostBinding[] bindings = [new(&ServiceAdd, service)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(13u, vm.State.Low32);
        Assert.Equal(2, service.Calls);
    }

    private sealed class CounterService
    {
        internal int Calls;
        internal int Add(int a, int b) { ++Calls; return a + b; }
    }
    private static void ServiceAdd(ref VmHostCall call)
    {
        int result = ((CounterService)call.Target!).Add(call.GetArgument<int>(0), call.GetArgument<int>(1));
        call.SetReturnValue(in result);
    }

    [Fact]
    public void ReferenceReturnCanExposeLiveCallerStorage()
    {
        const string source = "int calc(int n) { int x=n; alias(x)=17; return x; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, null), new(&Mix, null), new(&Alias, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(17u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int calc(int)", [5], (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(5, "int &alias(int &inout)")]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ReferenceReturnRejectsMovableManagedFields()
    {
        var image = Compile("int calc() { return managedRef(); }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        var target = new ReferenceHolder { Value = 9 };
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, null), new(&Mix, null), new(&Alias, null), new(&ManagedRef, target)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("A host reference return must point into live VM-owned storage.", vm.State.ExceptionDescription);
        Assert.Equal(9, target.Value);
    }

    private sealed class ReferenceHolder { internal int Value; }
    private static void Alias(ref VmHostCall call) => call.SetReturnReference(ref call.GetArgumentReference<int>(0));
    private static void ManagedRef(ref VmHostCall call) => call.SetReturnReference(ref ((ReferenceHolder)call.Target!).Value);

    [Fact]
    public void HostExceptionsBecomeScriptExceptionsWithOriginalCause()
    {
        var image = Compile("int calc() { return fail(); }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        var original = new InvalidOperationException("host failure");
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, original)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("host failure", vm.State.ExceptionDescription);
        Assert.Same(original, vm.State.HostException);
    }

    [Fact]
    public void NestedCatchUsesInnermostHandler()
    {
        const string source = "int calc() { try { try { fail(); } catch { return 12; } } catch { return 24; } return 0; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, new InvalidOperationException("failure"))];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc()", [], (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(3, "int fail()")]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ScriptCatchHandlesExceptionAcrossScriptFrames()
    {
        const string source = "int trouble() { return fail(); } int calc() { try { trouble(); } catch { return 42; } return 0; }";
        var image = Compile(source);
        var calc = Assert.Single(image.Functions, f => f.Name == "calc");
        var code = calc.Code!;
        var handler = Assert.Single(code.TryCatch);
        Assert.True(VmOpcodeMetadata.TryGet((byte)code.Words[handler.TryPosition], out var info));
        uint inner = handler.TryPosition + (uint)info.Size;
        Assert.True(inner < handler.CatchPosition);
        var invalidCode = code with { TryCatch = [handler with { TryPosition = inner }, handler] };
        var invalidFunctions = image.Functions.Select(f => f.Id == calc.Id ? f with { Code = invalidCode } : f).ToArray();
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = invalidFunctions }));
        Assert.True(code.VariableSpace > 0);
        invalidCode = code with { TryCatch = [handler with { StackSize = (uint)code.StackNeeded }] };
        invalidFunctions = image.Functions.Select(f => f.Id == calc.Id ? f with { Code = invalidCode } : f).ToArray();
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = invalidFunctions }));
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        var original = new InvalidOperationException("host failure");
        VmHostBinding[] bindings = [new(&Add, null), new(&Bump, null), new(&Fail, original)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int calc()", [], (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeCallback,
            [new(3, "int fail()")]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    private static void Add(ref VmHostCall call)
    {
        int result = AddValues(call.GetArgument<int>(0), call.GetArgument<int>(1));
        call.SetReturnValue(in result);
    }

    private static void Bump(ref VmHostCall call)
    {
        ref int a = ref call.GetArgumentReference<int>(0);
        ref int b = ref call.GetArgumentReference<int>(1);
        BumpValues(ref a, ref b);
    }

    private static void Mix(ref VmHostCall call)
    {
        long result = MixValues(call.GetArgument<int>(0), call.GetArgument<long>(1), call.GetArgument<int>(2));
        call.SetReturnValue(in result);
    }

    private static void Fail(ref VmHostCall call) => throw (Exception)call.Target!;

    private static int AddValues(int a, int b) => a + b;
    private static void BumpValues(ref int a, ref int b) { ++a; ++b; }
    private static long MixValues(int a, long b, int c) => a + b + c;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeCallback(nint user, ulong id, nint call, byte* error, uint capacity, uint* errorLength)
    {
        try
        {
            if (id == 3) return 1;
            if (NativeReference.CallArgument(call, 0, out int typeId, out _, out nint a) != 0) return 1;
            if (id == 5) return NativeReference.CallReturn(call, 6, (void*)a, (uint)sizeof(nint));
            if (NativeReference.CallArgument(call, 1, out _, out _, out nint b) != 0) return 1;
            if (id == 7)
            {
                int result = typeId + *(int*)a + *(int*)b;
                return NativeReference.CallReturn(call, 3, &result, sizeof(int));
            }
            if (id == 1)
            {
                int result = AddValues(*(int*)a, *(int*)b);
                return NativeReference.CallReturn(call, 3, &result, sizeof(int));
            }
            if (id == 2) { BumpValues(ref Unsafe.AsRef<int>((void*)a), ref Unsafe.AsRef<int>((void*)b)); return 0; }
            if (id == 4)
            {
                if (NativeReference.CallArgument(call, 2, out _, out _, out nint c) != 0) return 1;
                long result = MixValues(*(int*)a, Unsafe.ReadUnaligned<long>((void*)b), *(int*)c);
                return NativeReference.CallReturn(call, 4, &result, sizeof(long));
            }
            return 1;
        }
        catch { if (errorLength != null) *errorLength = 0; return 1; }
    }

    [Fact]
    public void NullHostReceiverReleasesOwnedArgumentsOnCaughtException()
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(3u);
            writer.Write(1u); writer.Write(4ul); writer.Write(0x10aul); Text(writer, "Value"); Text(writer, "");
            writer.Write(1u); writer.Write(0ul); writer.Write(0x40001ul); Text(writer, "Host"); Text(writer, "");
            writer.Write(4u); writer.Write(0ul); writer.Write(1ul); Text(writer, "Host"); Text(writer, "void take(Value)");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "nullhost"); writer.Write(1u); Text(writer, "test");
            Text(writer, "int run() { Host@ h; try { h.take(Value()); } catch { return 42; } return 0; }");
        }
        compiler.Compile(request.ToArray());
        var image = compiler.ReadImage("nullhost"u8, static (kind, id) => kind == 1 && id == 1 || kind == 2 && id is >= 1 and <= 18);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        Assert.Contains(function.Image.Code!.Words, word => (VmOpcode)(byte)word == VmOpcode.CALLSYS);
        VmHostBinding[] bindings = [new(&Add, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void UncountedHostReferenceRemainsExternallyOwned()
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u);
            writer.Write(1u); writer.Write(0ul); writer.Write(0x40001ul); Text(writer, "Host"); Text(writer, "");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "ownership"); writer.Write(1u); Text(writer, "test");
            Text(writer, "class Holder { Host@ member; Holder@ next; } int zero; int run(Host@ value) { { Holder h; @h.member=value; } return 42; } int cycle(Host@ value) { Holder a; Holder b; @a.member=value; @a.next=@b; @b.next=@a; return 43; } int fail(Host@ value) { return 1/zero; }");
        }
        compiler.Compile(request.ToArray());
        var image = compiler.ReadImage("ownership"u8, static (kind, id) => kind == 2 && id is >= 1 and <= 18);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        int external = 17;
        vm.Prepare(function);
        VmState.Write(vm.State.FramePointer, (nint)(&external));
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(17, external);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var cycle = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "cycle").Id);
        vm.Prepare(cycle);
        VmState.Write(vm.State.FramePointer, (nint)(&external));
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(43u, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(17, external);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var fail = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "fail").Id);
        vm.Prepare(fail);
        VmState.Write(vm.State.FramePointer, (nint)(&external));
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        vm.Prepare(function);
        Assert.Equal(17, external);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    private static ModuleImage Compile(string source)
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(7u);
            Function(writer, 1, "int add(int, int)");
            Function(writer, 2, "void bump(int &inout, int &inout)");
            Function(writer, 3, "int fail()");
            Function(writer, 4, "int64 mix(int, int64, int)");
            Function(writer, 5, "int &alias(int &inout)");
            Function(writer, 6, "int &managedRef()");
            Function(writer, 7, "int inspect(const ?&in, int)");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "host"); writer.Write(1u); Text(writer, "test"); Text(writer, source);
        }
        compiler.Compile(request.ToArray());
        return compiler.ReadImage("host"u8,
            static (kind, id) => kind == 1 && id is >= 1 and <= 7 || kind == 2 && id is >= 1 and <= 18);
    }

    private static void Function(BinaryWriter writer, ulong id, string declaration)
    {
        writer.Write(3u); writer.Write(0ul); writer.Write(id); Text(writer, ""); Text(writer, declaration);
    }
    private static void Text(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }

    private sealed class HostServices : IRuntimeImageServices
    {
        public int ResolveSystem(ImageSystem system) => system.Kind switch
        {
            1 when system.Id is >= 1 and <= 7 => (int)system.Id - 1,
            2 when system.Id is >= 1 and <= 18 => (int)system.Id,
            _ => -1
        };
        public nint CreateStringConstant(ReadOnlySpan<byte> bytes) => throw new InvalidOperationException("String bindings are not registered.");
        public void DestroyStringConstant(nint address) => NativeMemory.Free((void*)address);
    }
}
