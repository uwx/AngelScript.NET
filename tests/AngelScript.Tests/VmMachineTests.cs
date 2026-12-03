using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed unsafe class VmMachineTests
{
    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void JumpTableIndexCannotEscapeTable(ScriptDispatchMode mode)
    {
        var image = Compile("int run() { int x=0; return x; }");
        var function = Assert.Single(image.Functions, f => f.Name == "run");
        var original = function.Code!;
        uint ret = (uint)VmOpcode.RET | ((uint)function.ArgumentSpace << 16);
        var code = original with
        {
            Words = [(uint)VmOpcode.SetV4 | (1u << 16), 100, (uint)VmOpcode.JMPP | (1u << 16), (uint)VmOpcode.JMP, 0, ret],
            JumpTables = [new ImageJumpTable(2, 1)], Relocations = [], Locals = [], Lifetimes = [], TryCatch = [], Lines = [], Sections = []
        };
        var changed = function with { Code = code };
        image = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? changed : f).ToArray() };
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        using var vm = new VmMachine(linked, linked.GetFunction(changed.Id), 128 * 1024, 64, dispatchMode: mode);
        vm.Prepare(linked.GetFunction(changed.Id));
        var error = Assert.Throws<InvalidDataException>(() => vm.Execute());
        Assert.Contains("Jump table index is out of bounds", error.Message);
    }

    [Fact]
    public void ContextRejectsFunctionFromAnotherLinkerWithoutLosingPreparedState()
    {
        var image = Compile("int value() { return 42; }");
        using var first = new RuntimeImageLinker(new ScalarServices());
        using var second = new RuntimeImageLinker(new ScalarServices());
        using var firstTransaction = first.Prepare(image);
        using var secondTransaction = second.Prepare(image);
        var firstImage = firstTransaction.Image;
        var secondImage = secondTransaction.Image;
        firstTransaction.Commit();
        secondTransaction.Commit();
        int id = Assert.Single(image.Functions, f => f.Name == "value").Id;
        var function = firstImage.GetFunction(id);
        using var vm = new VmMachine(firstImage, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Throws<InvalidOperationException>(() => vm.Prepare(secondImage.GetFunction(id)));
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
    }

    [Fact]
    public void ManagedGlobalsLoopsAndDeepCallsSurviveCompilerDisposal()
    {
        ModuleImage image = Compile("int empty; int value=2; int other=value+4; int sum(int n) { int r=0; for(int i=0;i<n;i++) r+=i; return r; } int recurse(int n) { if(n==0) return 0; return recurse(n-1)+1; }");
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { RootGlobals = image.RootGlobals.Reverse().ToArray() }));
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { RootGlobals = image.RootGlobals.Skip(1).ToArray() }));
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        var global = Assert.Single(image.Globals, g => g.Name == "value");
        var initializer = linked.GetFunction(global.Initializer);
        using var vm = new VmMachine(linked, initializer, 64 * 1024 * 1024, 65536);
        foreach (uint id in image.RootGlobals)
        {
            var item = Assert.Single(image.Globals, g => g.Id == id);
            if (item.Initializer < 0) continue;
            vm.Prepare(linked.GetFunction(item.Initializer));
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
        }
        Assert.Equal(2, *(int*)linked.GetGlobalAddress(global.Id));
        Assert.Equal(6, *(int*)linked.GetGlobalAddress(Assert.Single(image.Globals, g => g.Name == "other").Id));
        var empty = Assert.Single(image.Globals, g => g.Name == "empty");
        Assert.Equal(-1, empty.Initializer);
        Assert.Equal(0, *(int*)linked.GetGlobalAddress(empty.Id));
        transaction.Commit();

        var sum = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "sum").Id);
        vm.Prepare(sum);
        vm.State.FramePointer[0] = 10;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(45u, vm.State.Low32);
        var nativeSum = NativeReference.Execute("int sum(int n) { int r=0; for(int i=0;i<n;i++) r+=i; return r; }", "int sum(int)", [10]);
        Assert.Equal(0, nativeSum.State);
        Assert.Equal(vm.State.Low32, (uint)nativeSum.Value);

        var recurse = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "recurse").Id);
        vm.Prepare(recurse);
        vm.State.FramePointer[0] = 10000;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(10000u, vm.State.Low32);
    }

    [Theory]
    [InlineData("a - b", 20, -7)]
    [InlineData("a * b", -30000, 70000)]
    [InlineData("a / b", -19, 4)]
    [InlineData("a % b", -19, 4)]
    [InlineData("a / b", 1, 0)]
    [InlineData("a % b", int.MinValue, -1)]
    [InlineData("a < b ? 7 : 9", -1, 1)]
    [InlineData("(a & b) | (a ^ b)", 10, 7)]
    [InlineData("a >> b", -12345, 4)]
    [InlineData("int((int64(a) * int64(b)) / 3)", -12345, 600)]
    [InlineData("a ** b", 2, 10)]
    [InlineData("a ** b", -2, 7)]
    [InlineData("a ** b", -1, -3)]
    [InlineData("a ** b", 0, 0)]
    [InlineData("a ** b", 46341, 2)]
    [InlineData("a ** b", 2, 31)]
    [InlineData("a ** b", int.MinValue, 1)]
    [InlineData("a ** b", int.MinValue, 2)]
    [InlineData("a ** b", -2, 30)]
    [InlineData("a ** b", -2, 31)]
    [InlineData("a ** b", 0, -1)]
    [InlineData("int(int64(a) ** int64(b))", 2, 20)]
    [InlineData("int(int64(a) ** int64(b))", 2, 63)]
    [InlineData("int(uint64(uint(a)) ** uint64(uint(b)))", -1294967296, 2)]
    [InlineData("int(uint(a) ** uint(b))", 65535, 2)]
    [InlineData("int(uint(a) ** uint(b))", 65536, 2)]
    [InlineData("int(uint(a) ** uint(b))", 2, 31)]
    [InlineData("int(uint(a) ** uint(b))", 2, 32)]
    [InlineData("int(uint64(uint(a)) ** uint64(uint(b)))", 3, 39)]
    [InlineData("int(uint64(uint(a)) ** uint64(uint(b)))", 4, 39)]
    [InlineData("int(uint64(uint(a)) ** uint64(uint(b)))", 2, 63)]
    [InlineData("int(uint64(uint(a)) ** uint64(uint(b)))", 2, 64)]
    [InlineData("int(int64(a) ** int64(b))", -1, 63)]
    [InlineData("int(int64(a) ** int64(b))", -1, -1)]
    [InlineData("int((int64(a) << 32) / int64(b))", int.MinValue, -1)]
    [InlineData("int((int64(a) << 32) % int64(b))", int.MinValue, 0)]
    public void IntegerOperationsMatchNativeReference(string expression, int a, int b)
    {
        string source = $"int calc(int a, int b) {{ return {expression}; }}";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = unchecked((uint)a);
        vm.State.FramePointer[1] = unchecked((uint)b);
        var status = vm.Execute();
        var native = NativeReference.Execute(source, "int calc(int, int)", [unchecked((uint)a), unchecked((uint)b)]);
        if (native.State == 0)
        {
            Assert.Equal(VmRunStatus.Finished, status);
            Assert.Equal((uint)native.Value, vm.State.Low32);
        }
        else
        {
            Assert.Equal(3, native.State);
            Assert.Equal(VmRunStatus.Exception, status);
            Assert.Contains(vm.State.ExceptionDescription!, native.Exception!);
        }
    }

    [Theory]
    [InlineData("int64 add64(int64 a, int64 b) { return a+b; }", (int)VmOpcode.ADDi64)]
    [InlineData("bool add64(int64 a, int64 b) { return a<b; }", (int)VmOpcode.CMPi64)]
    public void WideArithmeticCannotStraddleFrameBoundary(string source, int opcode)
    {
        var image = Compile(source);
        var function = Assert.Single(image.Functions, f => f.Name == "add64");
        uint[] words = (uint[])function.Code!.Words.Clone();
        int instruction = -1;
        for (int pc = 0; pc < words.Length;)
        {
            if ((byte)words[pc] == opcode) { instruction = pc; break; }
            Assert.True(VmOpcodeMetadata.TryGet((byte)words[pc], out var info));
            pc += info.Size;
        }
        Assert.True(instruction >= 0);
        words[instruction] = (words[instruction] & 0xffff) | 0x10000;
        var invalidFunction = function with { Code = function.Code with { Words = words } };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? invalidFunction : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("wide variable operand outside frame", error.Message);
    }

    [Fact]
    public void ConstantArgumentsCrossScriptCallFrames()
    {
        const string source = "int twice(int x) { return x+x; } int calc(int n) { return twice(42)+n; }";
        var image = Compile(source);
        var calc = Assert.Single(image.Functions, f => f.Name == "calc");
        var call = Assert.Single(calc.Code!.Relocations, r => r.Kind == 1);
        uint[] invalidWords = (uint[])calc.Code.Words.Clone();
        int callPc = checked((int)call.InstructionOffset);
        Assert.Equal(VmOpcode.CALL, (VmOpcode)(byte)invalidWords[callPc]);
        invalidWords[callPc] = (invalidWords[callPc] & 0xffffff00u) | (byte)VmOpcode.CALLSYS;
        var invalidCalc = calc with { Code = calc.Code with { Words = invalidWords } };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == calc.Id ? invalidCalc : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid relocation target or width", error.Message);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [5]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ScriptFunctionHandleInvokesManagedFunction()
    {
        const string source = "funcdef int Operation(int); int twice(int x) { return x+x; } int calc(int n) { Operation@ f=@twice; return f(n); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        var calc = Assert.Single(image.Functions, f => f.Name == "calc");
        uint[] invalidWords = (uint[])calc.Code!.Words.Clone();
        int callOffset = -1;
        for (int pc = 0; pc < invalidWords.Length;)
        {
            if ((VmOpcode)(byte)invalidWords[pc] == VmOpcode.CallPtr) { callOffset = pc; break; }
            Assert.True(VmOpcodeMetadata.TryGet((byte)invalidWords[pc], out var info));
            pc += info.Size;
        }
        Assert.True(callOffset >= 0);
        invalidWords[callOffset] &= 0xffff; // Offset zero is the integer parameter, not the function handle.
        var invalidCalc = calc with { Code = calc.Code with { Words = invalidWords } };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == calc.Id ? invalidCalc : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => linker.Prepare(invalidImage));
        Assert.Contains("wide variable operand outside frame", error.Message);
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 7;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(14u, vm.State.Low32);
        var native = NativeReference.Execute(source, "int calc(int)", [7]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void DistinctFunctionHandleSignaturesMatchNative()
    {
        const string source = "funcdef int One(int); funcdef int Two(int,int); int twice(int x) { return x+x; } int calc() { { One@ a=@twice; a(2); } { Two@ b; try { b(1,2); } catch { return 42; } } return 0; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void CopiedFunctionHandleSurvivesOriginalRelease()
    {
        const string source = "funcdef int Operation(int); int twice(int x) { return x+x; } int calc(int n) { Operation@ copy; { Operation@ original=@twice; @copy=@original; } return copy(n); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 7;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [7]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void FunctionHandleParameterUsesStableCell()
    {
        const string source = "funcdef int Operation(int); int twice(int x) { return x+x; } int apply(int64 a, Operation@ f,int n) { return f(n)+int(a); } int calc(int n) { return apply(int64(7),@twice,n); }";
        var image = Compile(source);
        var apply = Assert.Single(image.Functions, f => f.Name == "apply");
        var stripped = apply with { Code = apply.Code! with { Locals = apply.Code!.Locals.Where(l => l.Offset > 0).ToArray() } };
        image = image with { Functions = image.Functions.Select(f => f.Id == apply.Id ? stripped : f).ToArray() };
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 7;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [7]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void NullFunctionHandleRaisesScriptException()
    {
        const string source = "funcdef int Operation(int); int calc(int n) { Operation@ f; return f(n); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 7;
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("Unbound function called", vm.State.ExceptionDescription);
        var native = NativeReference.Execute(source, "int calc(int)", [7]);
        Assert.Equal(3, native.State);
        Assert.Contains("Unbound function called", native.Exception!);
    }

    [Fact]
    public void ScriptReferenceArgumentsPreserveAliasing()
    {
        const string source = "void bump(int &inout a, int &inout b) { a++; b++; } int calc(int n) { int x=n; bump(x,x); return x; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 5;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [5]);
        Assert.Equal(0, native.State);
        Assert.Equal(7u, vm.State.Low32);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Theory]
    [InlineData("uint8", "255", "x++", "int(x)")]
    [InlineData("uint16", "65535", "x++", "int(x)")]
    [InlineData("uint", "0", "x--", "int(x)")]
    [InlineData("uint64", "4294967296", "x--", "int(x >> 32) + int(uint(x))")]
    [InlineData("float", "5.0f", "x--", "int(x)")]
    [InlineData("double", "5.0", "x++", "int(x)")]
    public void PrimitiveReferenceMutationMatchesNativeReference(string type, string initial, string mutation, string result)
    {
        string source = $"void mutate({type} &inout x) {{ {mutation}; }} int calc(int n) {{ {type} x={initial}; mutate(x); return {result} + n; }}";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 3;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [3]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void CallerLocalReferenceSurvivesStackSegmentGrowth()
    {
        const string source = "void deep(int n, int &inout x) { if(n==0) { x++; return; } deep(n-1,x); } int calc(int n) { int x=4; deep(n,x); return x; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 8 * 1024 * 1024, 65536);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 10000;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(5u, vm.State.Low32);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    public void JumpTableMatchesNativeReference(int value)
    {
        const string source = "int calc(int n) { switch(n) { case 0: return 10; case 1: return 20; case 2: return 30; case 3: return 40; case 4: return 50; case 5: return 60; default: return 99; } }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = unchecked((uint)value);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(int)", [unchecked((uint)value)]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Theory]
    [InlineData(0x7fc00000u, 0x3f800000u)]
    [InlineData(0x7f800000u, 0x7f800000u)]
    [InlineData(0xbf800000u, 0x3f800000u)]
    public void FloatingComparisonMatchesNativeReference(uint a, uint b)
    {
        const string source = "int calc(float a, float b) { return a < b ? 7 : 9; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = a;
        vm.State.FramePointer[1] = b;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int calc(float, float)", [a, b]);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Theory]
    [InlineData("int(a / b)", 0x40e00000u, 0x40000000u)]
    [InlineData("int(a % b)", 0xc0e00000u, 0x40000000u)]
    [InlineData("int(a / b)", 0x3f800000u, 0u)]
    [InlineData("int(a / b)", 0x3f800000u, 0x80000000u)]
    [InlineData("int(a % b)", 0x3f800000u, 0x80000000u)]
    [InlineData("int(a - 3.5f)", 0x40e00000u, 0u)]
    [InlineData("a < 1.0f ? 1 : 0", 0x7fc00000u, 0u)]
    [InlineData("int(double(a) * double(b))", 0x40e00000u, 0xc0000000u)]
    [InlineData("int(a)", 0x7fc00000u, 0u)]
    [InlineData("int(a)", 0x7f800000u, 0u)]
    [InlineData("int(a)", 0xff800000u, 0u)]
    [InlineData("int(a)", 0x4f000000u, 0u)]
    [InlineData("int(a)", 0xcf000000u, 0u)]
    [InlineData("int(int64(a) >> 32)", 0x7fc00000u, 0u)]
    [InlineData("int(int64(a) >> 32)", 0x7f800000u, 0u)]
    [InlineData("int(int64(double(a)) >> 32)", 0x5f000000u, 0u)]
    [InlineData("int(int64(double(a)) >> 32)", 0xdf000000u, 0u)]
    [InlineData("int(uint(a))", 0x7fc00000u, 0u)]
    [InlineData("int(uint(a))", 0x4f000000u, 0u)]
    [InlineData("int(uint(a))", 0xbf800000u, 0u)]
    [InlineData("int(uint64(a) >> 32)", 0x7fc00000u, 0u)]
    [InlineData("int(uint64(double(a)) >> 32)", 0x7f800000u, 0u)]
    [InlineData("int(a ** b)", 0x40000000u, 0x40400000u)]
    [InlineData("int(a ** b)", 0x7f7fffffu, 0x40000000u)]
    [InlineData("int(a ** b)", 0xbf800000u, 0x3f000000u)]
    [InlineData("int(double(a) ** double(b))", 0x40000000u, 0x40400000u)]
    public void FloatingArithmeticMatchesNativeReference(string expression, uint a, uint b)
    {
        string source = $"int calc(float a, float b) {{ return {expression}; }}";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "calc").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = a;
        vm.State.FramePointer[1] = b;
        var status = vm.Execute();
        var native = NativeReference.Execute(source, "int calc(float, float)", [a, b]);
        if (native.State == 0)
        {
            Assert.Equal(VmRunStatus.Finished, status);
            Assert.Equal((uint)native.Value, vm.State.Low32);
        }
        else
        {
            Assert.Equal(3, native.State);
            Assert.Equal(VmRunStatus.Exception, status);
            Assert.Contains(vm.State.ExceptionDescription!, native.Exception!);
        }
    }

    [Fact]
    public void CrossThreadSuspendAndAbortInterruptExecution()
    {
        var image = Compile("void spin() { for(int n=0; n<100000000; n++) {} }");
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "spin").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        using var ready = new ManualResetEventSlim();
        vm.Prepare(function);
        VmRunStatus status = VmRunStatus.Prepared;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            ready.Set();
            try { status = vm.Execute(); }
            catch (Exception exception) { error = exception; }
        }) { IsBackground = true };
        thread.Start();
        ready.Wait();
        vm.RequestSuspend();
        bool stopped = thread.Join(TimeSpan.FromSeconds(5));
        if (!stopped) { vm.Abort(); thread.Join(); }
        Assert.True(stopped);
        Assert.Null(error);
        Assert.Equal(VmRunStatus.Suspended, status);
        vm.Abort();
        Assert.Equal(VmRunStatus.Aborted, vm.Execute());
    }

    [Fact]
    public void StackOverflowAndSuspendLeaveTheContextReusable()
    {
        var image = Compile("int recurse(int n) { if(n==0) return 0; return recurse(n-1)+1; }");
        using var linker = new RuntimeImageLinker(new ScalarServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "recurse").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 100;
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("Stack overflow", vm.State.ExceptionDescription);
        vm.Prepare(function);
        vm.State.FramePointer[0] = 3;
        vm.RequestSuspend();
        Assert.Equal(VmRunStatus.Suspended, vm.Execute());
        vm.RequestSuspend();
        Assert.Equal(VmRunStatus.Suspended, vm.Execute());
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(3u, vm.State.Low32);
    }

    private static ModuleImage Compile(string source)
    {
        using var compiler = new NativeCompilerSession();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "vm"); writer.Write(1u); Text(writer, "test"); Text(writer, source);
        }
        compiler.Compile(stream.ToArray());
        return compiler.ReadImage("vm"u8, static (kind, id) => kind == 2 && id is >= 1 and <= 18);
    }

    private static void Text(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }

    private sealed class ScalarServices : IRuntimeImageServices
    {
        public int ResolveSystem(ImageSystem system) => system.Kind == 2 ? checked((int)system.Id) : -1;
        public nint CreateStringConstant(ReadOnlySpan<byte> bytes) => throw new InvalidOperationException("String bindings are not registered.");
        public void DestroyStringConstant(nint address) => NativeMemory.Free((void*)address);
    }
}
