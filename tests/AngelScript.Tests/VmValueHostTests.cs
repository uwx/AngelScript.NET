using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed unsafe class VmValueHostTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vec3 { internal float X, Y, Z; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Packed { internal byte A; internal int B; internal double C; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Tri { internal byte A, B, C; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Constructed { internal int A; public Constructed() { A = 77; } }
    [StructLayout(LayoutKind.Explicit)]
    private struct Union { [FieldOffset(0)] internal int I; [FieldOffset(0)] internal float F; }

    [Fact]
    public void ValueReferenceArgumentsRetainLayoutAndAliasing()
    {
        const string source = "int run() { Vec3 v; v.x=1; v.y=2; v.z=3; bumpVec(v,v); return int(v.x*100+v.y*10+v.z); }";
        var image = Compile(source);
        var host = Assert.Single(image.Functions, f => f.Name == "bumpVec" && f.System != null);
        int valueType = Assert.Single(image.Types, t => t.Name == "Vec3").Id;
        var invalid = host with { System = host.System! with { Cleanup = [new(valueType, 1, 0), new(valueType, 1, 1)] } };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == host.Id ? invalid : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid system cleanup layout", error.Message);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        RuntimeTypeHandle[] types = [typeof(Vec3).TypeHandle, typeof(Vec3).TypeHandle];
        VmHostBinding[] bindings = [new(&Bump, null, types)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(345u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(1, "void bumpVec(Vec3 &inout, Vec3 &inout)")],
            [new("Vec3", 12, 0x2010a, [new("float x", 0), new("float y", 4), new("float z", 8)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void PackedValueMembersRemainUnalignedAndMatchNative()
    {
        Assert.Equal(13, Unsafe.SizeOf<Packed>());
        Packed value = default;
        ref byte start = ref Unsafe.As<Packed, byte>(ref value);
        Assert.Equal((nint)1, Unsafe.ByteOffset(ref start, ref Unsafe.As<int, byte>(ref value.B)));
        Assert.Equal((nint)5, Unsafe.ByteOffset(ref start, ref Unsafe.As<double, byte>(ref value.C)));
        const string source = "int run() { Packed p; p.a=17; p.b=100; p.c=1; touch(p); return int(p.a)+p.b+int(p.c*10); }";
        var image = Compile(source);
        var run = Assert.Single(image.Functions, f => f.Name == "run");
        var packedLocal = Assert.Single(run.Code!.Locals, l => l.Name == "p");
        var invalidLocals = run.Code.Locals.Select(l => l == packedLocal ? l with { Offset = 1 } : l).ToArray();
        var invalidRun = run with { Code = run.Code with { Locals = invalidLocals } };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == run.Id ? invalidRun : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid local variable metadata", error.Message);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null, [typeof(Packed).TypeHandle])];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(134u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(2, "void touch(Packed &inout)")],
            [new("Packed", 13, 0x10a, [new("uint8 a", 0), new("int b", 1), new("double c", 5)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ValueArgumentAndReturnUseExactPayloadBytes()
    {
        const string source = "int run() { Vec3 v; v.x=1; v.y=2; v.z=3; Vec3 w=shift(v); return int(w.x*100+w.y*10+w.z); }";
        var image = Compile(source);
        var shift = Assert.Single(image.Functions, f => f.Name == "shift" && f.System != null);
        var cleanup = Assert.Single(shift.System!.Cleanup);
        var invalidSystem = shift.System with { Cleanup = [cleanup with { Offset = shift.System.ParameterSize }] };
        var invalidFunction = shift with { System = invalidSystem };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == shift.Id ? invalidFunction : f).ToArray() };
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        invalidSystem = shift.System with { ParameterSize = shift.ArgumentSpace + 2, Cleanup = [cleanup with { Offset = shift.ArgumentSpace }] };
        invalidFunction = shift with { System = invalidSystem };
        invalidImage = image with { Functions = image.Functions.Select(f => f.Id == shift.Id ? invalidFunction : f).ToArray() };
        var cleanupError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid system cleanup layout", cleanupError.Message);
        invalidSystem = shift.System with { Cleanup = [cleanup, cleanup] };
        invalidFunction = shift with { System = invalidSystem };
        invalidImage = image with { Functions = image.Functions.Select(f => f.Id == shift.Id ? invalidFunction : f).ToArray() };
        cleanupError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid system cleanup layout", cleanupError.Message);
        invalidFunction = shift with { ReturnOnStack = false };
        invalidImage = image with { Functions = image.Functions.Select(f => f.Id == shift.Id ? invalidFunction : f).ToArray() };
        var layoutError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid function call layout", layoutError.Message);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null),
            new(&Shift, null, [typeof(Vec3).TypeHandle], typeof(Vec3).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(234u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        for (int i = 0; i < 100; ++i)
        {
            vm.Prepare(function);
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
        }
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(3, "Vec3 shift(Vec3)")],
            [new("Vec3", 12, 0x2010a, [new("float x", 0), new("float y", 4), new("float z", 8)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void MutableValueReceiverMatchesNative()
    {
        const string source = "int run() { Vec3 v; v.x=1; v.y=2; v.z=3; v.move(2.0f); return int(v.x*100+v.y*10+v.z); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null, receiverValueType: typeof(Vec3).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(345u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(5, "void move(float)", 4, "Vec3")],
            [new("Vec3", 12, 0x2010a, [new("float x", 0), new("float y", 4), new("float z", 8)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    private static void Move(ref VmHostCall call) => MoveValue(ref call.GetReceiver<Vec3>(), call.GetArgument<float>(0));
    private static void MoveValue(ref Vec3 value, float amount) { value.X += amount; value.Y += amount; value.Z += amount; }

    [Fact]
    public void ExplicitParameterlessValueConstructorExecutes()
    {
        const string source = "int run() { Constructed value; return value.a; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(77u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(6, "void f()", 5, "Constructed")],
            [new("Constructed", 4, 0x1030a, [new("int a", 0)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ConstructedValueCanBePassedToScriptByValue()
    {
        const string source = "int use(Constructed x) { return x.a; } int run() { return use(Constructed()); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(77u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(6, "void f()", 5, "Constructed")],
            [new("Constructed", 4, 0x1030a, [new("int a", 0)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void NullFunctionCallCleansOwnedValueArgumentBeforeCatch()
    {
        const string source = "funcdef int Operation(Constructed); int run() { Operation@ f; try { f(Constructed()); } catch { return 42; } return 0; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(6, "void f()", 5, "Constructed")],
            [new("Constructed", 4, 0x1030a, [new("int a", 0)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void NullHostMethodCleansValueAfterDynamicArgument()
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(3u);
            Record(writer, 1, 4, 0x10a, "Value", "");
            Record(writer, 1, 0, 0x40001, "Host", "");
            Record(writer, 4, 0, 1, "Host", "void take(const ?&in, Value)");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "dynamic"); writer.Write(1u); Text(writer, "test");
            Text(writer, "int run() { Host@ h; int n=5; try { h.take(n,Value()); } catch { return 42; } return 0; }");
        }
        compiler.Compile(request.ToArray());
        var image = compiler.ReadImage("dynamic"u8, static (kind, id) => kind == 1 && id == 1 || kind == 2 && id is >= 1 and <= 18);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void ExceptionCleansOwnedArgumentFollowingEnum()
    {
        const string source = "enum E { A=3 } int zero; int bad(E e, Constructed value) { return 1/zero; } int run() { try { bad(A,Constructed()); } catch { return 42; } return 0; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void CaughtExceptionReleasesOwnedValueArguments()
    {
        const string source = "int zero; int bad(Constructed x) { return 1/zero; } int run() { try { bad(Constructed()); } catch { return 42; } return 0; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(6, "void f()", 5, "Constructed")],
            [new("Constructed", 4, 0x1030a, [new("int a", 0)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ReusedSlotSelectsCurrentDeclarationAndIgnoresClosedBlockLifetime()
    {
        ImageDataType valueType = new(0x04000001, 0);
        ImageCode code = new(4, 4, [], [], [],
            [new("old", valueType, 2, false, 2), new("current", valueType, 2, false, 8)],
            [new(1, 0, 2), new(2, 2, 4), new(3, 2, 1), new(5, 2, 0), new(6, 0, 3),
             new(7, 0, 2), new(8, 2, 4), new(9, 2, 1), new(11, 2, 0), new(12, 0, 3)],
            [], "", 0, [], []);
        Assert.Equal(0, VmMachine.ActiveLocal(code, 2, 3));
        Assert.True(VmMachine.IsLiveValue(code, 2, 3));
        Assert.Equal(1, VmMachine.ActiveLocal(code, 2, 8));
        Assert.False(VmMachine.IsLiveValue(code, 2, 8));
        Assert.True(VmMachine.IsLiveValue(code, 2, 9));
        Assert.False(VmMachine.IsLiveValue(code, 2, 11));
        Assert.Equal(-1, VmMachine.ActiveLocal(code, 2, 12));
    }

    [Theory]
    [InlineData("int zero; int run() { Constructed outer; outer.a = 17; try { Constructed inner; inner.a = 9; int x = 1/zero; } catch { return outer.a; } return 0; }", 17u)]
    [InlineData("int zero; int run() { { Constructed oldValue; oldValue.a = 3; } try { Constructed current; current.a = 8; int x = 1/zero; } catch { return 42; } return 0; }", 42u)]
    [InlineData("int zero; int fail() { Constructed inner; return 1/zero; } int run() { Constructed outer; outer.a = 23; try { fail(); } catch { return outer.a; } return 0; }", 23u)]
    public void ExceptionCleanupHonorsLocalScopesAndTryBoundaries(string source, uint expected)
    {
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(expected, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(6, "void f()", 5, "Constructed")],
            [new("Constructed", 4, 0x1030a, [new("int a", 0)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ReprepareUnwindsUncaughtValueArguments()
    {
        var image = Compile("int zero; int bad(Constructed x) { return 1/zero; } int run() { return bad(Constructed()); }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("Divide by zero", vm.State.ExceptionDescription);
        Assert.Equal(1, linked.Heap.ActiveAllocations);
        vm.Prepare(function);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void ReprepareUnwindsSuspendedValueArguments()
    {
        var image = Compile("int worker(Constructed x) { pause(); return x.a; } int run() { return worker(Constructed()); } int done() { return 42; }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var run = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        var done = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "done").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null, receiverValueType: typeof(Constructed).TypeHandle),
            new(&Alter, null), default];
        using var vm = new VmMachine(linked, run, 128 * 1024, 64, bindings);
        bindings[7] = new(&Pause, vm);
        vm.Prepare(run);
        Assert.Equal(VmRunStatus.Suspended, vm.Execute());
        Assert.Equal(1, linked.Heap.ActiveAllocations);
        vm.Prepare(done);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
    }

    private static void Pause(ref VmHostCall call)
    {
        ((VmMachine)call.Target!).RequestSuspend();
        int result = 0;
        call.SetReturnValue(in result);
    }

    private static void Construct(ref VmHostCall call)
    {
        ref Constructed value = ref call.GetReceiver<Constructed>();
        value = new Constructed();
    }

    [Fact]
    public void ExplicitUnionOverlapsPreserveBitRepresentation()
    {
        Assert.Equal(4, Unsafe.SizeOf<Union>());
        const string source = "int run() { Union u; u.i=1065353216; alter(u); return int(u.f*10)+(u.i==1073741824?100:0); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null), new(&Shift3, null),
            new(&Move, null), new(&Construct, null), new(&Alter, null, [typeof(Union).TypeHandle])];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(120u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(7, "void alter(Union &inout)")],
            [new("Union", 4, 0x10001010a, [new("int i", 0), new("float f", 0)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    private static void Alter(ref VmHostCall call) => AlterValue(ref call.GetArgumentReference<Union>(0));
    private static void AlterValue(ref Union value) => value.F += 1;

    [Fact]
    public void ThreeByteValueCopiesPreserveAdjacentStorage()
    {
        Assert.Equal(3, Unsafe.SizeOf<Tri>());
        const string source = "int run() { Tri v; v.a=1; v.b=2; v.c=3; int sentinel=555; Tri w=shift3(v); return sentinel+int(w.a)*100+int(w.b)*10+int(w.c); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null), new(&Shift, null),
            new(&Shift3, null, [typeof(Tri).TypeHandle], typeof(Tri).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(789u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", [],
            (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeBump,
            [new(4, "Tri shift3(Tri)")],
            [new("Tri", 3, 0x1010a, [new("uint8 a", 0), new("uint8 b", 1), new("uint8 c", 2)])]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    private static void Shift3(ref VmHostCall call)
    {
        Tri result = ShiftTri(call.GetArgument<Tri>(0));
        call.SetReturnValue(in result);
    }
    private static Tri ShiftTri(Tri value) { value.A++; value.B++; value.C++; return value; }

    [Fact]
    public void ThrowingValueCallReleasesItsOwnedArgument()
    {
        var image = Compile("int run() { Vec3 v; v.x=1; v.y=2; v.z=3; Vec3 w=shift(v); return int(w.x); }");
        using var linker = new RuntimeImageLinker(new HostServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        var original = new InvalidOperationException("value call failed");
        VmHostBinding[] bindings = [new(&Bump, null), new(&Touch, null),
            new(&ThrowValue, original, [typeof(Vec3).TypeHandle], typeof(Vec3).TypeHandle)];
        using var vm = new VmMachine(linked, function, 128 * 1024, 64, bindings);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Same(original, vm.State.HostException);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    private static void ThrowValue(ref VmHostCall call) => throw (Exception)call.Target!;

    private static void Shift(ref VmHostCall call)
    {
        Vec3 result = ShiftValue(call.GetArgument<Vec3>(0));
        call.SetReturnValue(in result);
    }
    private static Vec3 ShiftValue(Vec3 value) { value.X++; value.Y++; value.Z++; return value; }

    private static void Touch(ref VmHostCall call) => TouchValue(ref call.GetArgumentReference<Packed>(0));
    private static void TouchValue(ref Packed value) { value.B += 2; value.C += 0.5; }

    private static void Bump(ref VmHostCall call)
    {
        ref Vec3 a = ref call.GetArgumentReference<Vec3>(0);
        ref Vec3 b = ref call.GetArgumentReference<Vec3>(1);
        BumpValues(ref a, ref b);
    }

    private static void BumpValues(ref Vec3 a, ref Vec3 b)
    {
        a.X++; a.Y++; a.Z++;
        b.X++; b.Y++; b.Z++;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeBump(nint user, ulong id, nint call, byte* error, uint capacity, uint* errorLength)
    {
        try
        {
            if (id == 6)
            {
                if (NativeReference.CallReceiver(call, out _, out nint receiver) != 0) return 1;
                ref Constructed value = ref Unsafe.AsRef<Constructed>((void*)receiver);
                value = new Constructed();
                return 0;
            }
            if (NativeReference.CallArgument(call, 0, out _, out _, out nint a) != 0) return 1;
            if (id == 7) { AlterValue(ref Unsafe.AsRef<Union>((void*)a)); return 0; }
            if (id == 5)
            {
                if (NativeReference.CallReceiver(call, out _, out nint receiver) != 0) return 1;
                MoveValue(ref Unsafe.AsRef<Vec3>((void*)receiver), Unsafe.ReadUnaligned<float>((void*)a));
                return 0;
            }
            if (id == 2) { TouchValue(ref Unsafe.AsRef<Packed>((void*)a)); return 0; }
            if (id == 3)
            {
                Vec3 result = ShiftValue(Unsafe.ReadUnaligned<Vec3>((void*)a));
                return NativeReference.CallReturn(call, 5, &result, (uint)sizeof(Vec3));
            }
            if (id == 4)
            {
                Tri result = ShiftTri(Unsafe.ReadUnaligned<Tri>((void*)a));
                return NativeReference.CallReturn(call, 5, &result, (uint)sizeof(Tri));
            }
            if (id != 1 || NativeReference.CallArgument(call, 1, out _, out _, out nint b) != 0) return 1;
            BumpValues(ref Unsafe.AsRef<Vec3>((void*)a), ref Unsafe.AsRef<Vec3>((void*)b));
            return 0;
        }
        catch { if (errorLength != null) *errorLength = 0; return 1; }
    }

    private static ModuleImage Compile(string source)
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(25u);
            Record(writer, 1, 12, 0x2010aul, "Vec3", "");
            Record(writer, 1, 13, 0x10aul, "Packed", "");
            Record(writer, 1, 3, 0x1010aul, "Tri", "");
            Record(writer, 1, 4, 0x1030aul, "Constructed", "");
            Record(writer, 1, 4, 0x10001010aul, "Union", "");
            Record(writer, 2, 0, 0, "Vec3", "float x");
            Record(writer, 2, 4, 0, "Vec3", "float y");
            Record(writer, 2, 8, 0, "Vec3", "float z");
            Record(writer, 2, 0, 0, "Packed", "uint8 a");
            Record(writer, 2, 1, 0, "Packed", "int b");
            Record(writer, 2, 5, 0, "Packed", "double c");
            Record(writer, 2, 0, 0, "Tri", "uint8 a");
            Record(writer, 2, 1, 0, "Tri", "uint8 b");
            Record(writer, 2, 2, 0, "Tri", "uint8 c");
            Record(writer, 2, 0, 0, "Constructed", "int a");
            Record(writer, 2, 0, 0, "Union", "int i");
            Record(writer, 2, 0, 0, "Union", "float f");
            Record(writer, 3, 0, 1, "", "void bumpVec(Vec3 &inout, Vec3 &inout)");
            Record(writer, 3, 0, 2, "", "void touch(Packed &inout)");
            Record(writer, 3, 0, 3, "", "Vec3 shift(Vec3)");
            Record(writer, 3, 0, 4, "", "Tri shift3(Tri)");
            Record(writer, 4, 0, 5, "Vec3", "void move(float)");
            Record(writer, 5, 0, 6, "Constructed", "void f()");
            Record(writer, 3, 0, 7, "", "void alter(Union &inout)");
            Record(writer, 3, 0, 8, "", "int pause()");
        }
        compiler.Register(registration.ToArray());
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "values"); writer.Write(1u); Text(writer, "test"); Text(writer, source);
        }
        compiler.Compile(request.ToArray());
        return compiler.ReadImage("values"u8,
            static (kind, id) => kind == 1 && id is >= 1 and <= 8 || kind == 2 && id is >= 1 and <= 18);
    }
    private static void Record(BinaryWriter writer, uint kind, ulong value, ulong id, string type, string declaration)
    {
        writer.Write(kind); writer.Write(value); writer.Write(id); Text(writer, type); Text(writer, declaration);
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
            1 when system.Id is >= 1 and <= 8 => (int)system.Id - 1,
            2 when system.Id is >= 1 and <= 18 => (int)system.Id,
            _ => -1
        };
        public nint CreateStringConstant(ReadOnlySpan<byte> bytes) => throw new InvalidOperationException("String bindings are not registered.");
        public void DestroyStringConstant(nint address) => NativeMemory.Free((void*)address);
    }
}
