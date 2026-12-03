using AngelScript.NativeCompiler;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace AngelScript.Tests;

[ScriptModule]
public static partial class GeneratedMathFixture
{
    [ScriptExport]
    public static int Twice(int value) => value * 2;

    [ScriptExport]
    public static void Bump(ref int a, ref int b) { a++; b++; }
}

public enum GeneratedSigned : int { Start = -7 }
public enum GeneratedUnsigned : ulong { High = 0xfedcba9876543210UL }
public enum GeneratedByte : byte { High = 250 }

[ScriptModule]
public static partial class GeneratedEnumFixture
{
    [ScriptExport] public static GeneratedSigned EchoSigned(GeneratedSigned value) => value;
    [ScriptExport] public static GeneratedUnsigned EchoUnsigned(GeneratedUnsigned value) => value;
    [ScriptExport] public static GeneratedByte EchoByte(GeneratedByte value) => value;
    [ScriptExport] public static void BumpEnums(ref GeneratedSigned a, ref GeneratedSigned b)
    {
        a = (GeneratedSigned)((int)a + 1);
        b = (GeneratedSigned)((int)b + 1);
    }
}

[ScriptModule]
public static partial class GeneratedReferenceFixture
{
    [ScriptExport] public static ref GeneratedSigned EnumAlias(ref GeneratedSigned value) => ref value;
    [ScriptExport] public static ref bool BoolAlias(ref bool value) => ref value;
    [ScriptExport("int &BadReference()")] public static int BadReference() => 42;
}

[ScriptModule]
public partial class GeneratedEscapingReferenceFixture
{
    private int value;
    [ScriptExport] public ref int EscapingReference() => ref value;
}

[ScriptModule]
public static partial class GeneratedStringFixture
{
    [ScriptExport]
    public static string EchoString(string value) => value + "!";
}

[ScriptValueType("Vec3")]
public partial struct GeneratedVec3
{
    public float x, y, z;

    public GeneratedVec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }

    [ScriptExport]
    public void Move(float amount) { x += amount; y += amount; z += amount; }
}

[ScriptValueType("OperatorNumber")]
public partial struct GeneratedOperatorNumber
{
    public int value;

    [ScriptExport("OperatorNumber opNeg() const")]
    public static GeneratedOperatorNumber operator -(GeneratedOperatorNumber n) => new() { value = -n.value };

    [ScriptExport("OperatorNumber opAdd(const OperatorNumber &in) const")]
    public static GeneratedOperatorNumber operator +(GeneratedOperatorNumber a, GeneratedOperatorNumber b) => new() { value = a.value + b.value };

    [ScriptExport("OperatorNumber opPreInc()")]
    public static GeneratedOperatorNumber operator ++(GeneratedOperatorNumber n) => new() { value = n.value + 1 };
}

[ScriptValueType("Comparable")]
public partial struct GeneratedComparable
{
    public int value;
    [ScriptExport("int opCmp(const Comparable &in) const")]
    public readonly int Compare(in GeneratedComparable other) => value.CompareTo(other.value);
}

[ScriptModule]
public static partial class GeneratedVectorOperations
{
    [ScriptExport]
    public static GeneratedVec3 Shift(GeneratedVec3 value) => new() { x = value.x + 1, y = value.y + 1, z = value.z + 1 };
}

[ScriptModule]
public partial class GeneratedServiceFixture(int offset)
{
    [ScriptExport]
    public int AddOffset(int value) => value + offset;

    [ScriptProperty]
    public int Count { get; set; }
}

public interface IGeneratedCounter { void Update(ref int first, ref int second); }
[ScriptModule]
public partial class GeneratedExplicitService : IGeneratedCounter
{
    public int Calls;
    [ScriptExport] void IGeneratedCounter.Update(ref int first, ref int second) { first++; second++; Calls++; }
}
[ScriptValueType("Union")]
[StructLayout(LayoutKind.Explicit)]
public partial struct GeneratedUnion
{
    [FieldOffset(0)] public int bits;
    [FieldOffset(0)] public float value;
}

[ScriptValueType("OversizedOffset")]
[StructLayout(LayoutKind.Explicit, Size = 32772)]
public partial struct GeneratedOversizedOffset
{
    [FieldOffset(32768)] public int farField;
}


[ScriptValueType("Packed")]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public partial struct GeneratedPacked
{
    public byte a;
    public int b;
    public double c;

    [ScriptExport]
    public void Touch() { a++; b += 2; c += 3; }
}

[ScriptValueType("Nested")]
public partial struct GeneratedNested
{
    public GeneratedPacked inner;
    public int tail;
}

[ScriptValueType("EnumNested")]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public partial struct GeneratedEnumNested
{
    public byte prefix;
    public GeneratedPacked inner;
    public GeneratedByte flag;
    public GeneratedUnsigned number;
}

[ScriptValueType("ConflictingNested")]
public partial struct GeneratedExpectedNested { public long value; }

[ScriptValueType("ConflictingNested")]
public partial struct GeneratedWrongNested { public int value; }

[ScriptValueType("ConflictingContainer")]
public partial struct GeneratedConflictingContainer { public GeneratedExpectedNested inner; }

[ScriptModule]
public static partial class GeneratedConflictingSignature
{
    [ScriptExport] public static GeneratedExpectedNested Identity(GeneratedExpectedNested value) => value;
}

[ScriptValueType("Constructed")]
public partial struct GeneratedConstructed
{
    public int value;
    public GeneratedConstructed() { value = 73; }
}

[ScriptValueType("ArrayConstructed")]
public partial struct GeneratedArrayConstructed
{
    public static int Calls;
    public static int ThrowOnCall;
    public int value;

    public GeneratedArrayConstructed()
    {
        int call = ++Calls;
        if (call == ThrowOnCall) throw new InvalidOperationException("array constructor failed");
        value = 73;
    }
}

[ScriptValueType("BufferValue")]
public unsafe partial struct GeneratedBufferValue
{
    public bool enabled;
    public char code;
    public fixed byte data[3];

    [ScriptExport] public void SetByte(uint index, byte value) { if (index < 3) data[index] = value; }
    [ScriptExport] public byte GetByte(uint index) => index < 3 ? data[index] : (byte)0;
}

public sealed class GeneratedConsumerTests
{
    [Theory]
    [InlineData(ScriptDispatchMode.Switch, false)]
    [InlineData(ScriptDispatchMode.Switch, true)]
    [InlineData(ScriptDispatchMode.Threaded, false)]
    [InlineData(ScriptDispatchMode.Threaded, true)]
    public void NestedAndEnumFieldsRoundTripInEitherRegistrationOrder(ScriptDispatchMode mode, bool parentFirst)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        if (parentFirst) { GeneratedEnumNested.RegisterBindings(engine); GeneratedPacked.RegisterBindings(engine); }
        else { GeneratedPacked.RegisterBindings(engine); GeneratedEnumNested.RegisterBindings(engine); }
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_enum_layout", new ScriptSection("test", "EnumNested run(EnumNested v) { v.prefix += 1; v.inner.b += 2; v.flag += 3; v.number += 4; return v; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("EnumNested run(EnumNested)"));
        var input = new GeneratedEnumNested { prefix = 7, inner = new GeneratedPacked { a = 9, b = 100, c = 2.5 }, flag = GeneratedByte.High, number = GeneratedUnsigned.High };
        context.SetArgument(0, input);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var result = context.GetReturnValue<GeneratedEnumNested>();
        Assert.Equal((byte)8, result.prefix);
        Assert.Equal((byte)9, result.inner.a);
        Assert.Equal(102, result.inner.b);
        Assert.Equal(2.5, result.inner.c);
        Assert.Equal((GeneratedByte)253, result.flag);
        Assert.Equal((GeneratedUnsigned)(0xfedcba9876543210UL + 4), result.number);
        Assert.Equal(23, Unsafe.SizeOf<GeneratedEnumNested>());
        Assert.Equal(1, (int)Unsafe.ByteOffset(ref Unsafe.As<GeneratedEnumNested, byte>(ref input), ref Unsafe.As<GeneratedPacked, byte>(ref input.inner)));
        Assert.Equal(14, (int)Unsafe.ByteOffset(ref Unsafe.As<GeneratedEnumNested, byte>(ref input), ref Unsafe.As<GeneratedByte, byte>(ref input.flag)));
        Assert.Equal(15, (int)Unsafe.ByteOffset(ref Unsafe.As<GeneratedEnumNested, byte>(ref input), ref Unsafe.As<GeneratedUnsigned, byte>(ref input.number)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedNestedDependencyRejectsSameScriptNameWithWrongClrType(bool parentFirst)
    {
        using var engine = new ScriptEngine();
        if (parentFirst) { GeneratedConflictingContainer.RegisterBindings(engine); GeneratedWrongNested.RegisterBindings(engine); }
        else { GeneratedWrongNested.RegisterBindings(engine); GeneratedConflictingContainer.RegisterBindings(engine); }
        var error = Assert.Throws<InvalidOperationException>(() => new NativeScriptCompiler(engine));
        Assert.Contains("GeneratedConflictingContainer.inner", error.Message);
        Assert.Contains(nameof(GeneratedExpectedNested), error.Message);
        Assert.Contains("ConflictingNested", error.Message);
    }

    [Fact]
    public void GeneratedSignatureDependencyRejectsSameScriptNameWithWrongClrType()
    {
        using var engine = new ScriptEngine();
        GeneratedWrongNested.RegisterBindings(engine);
        GeneratedConflictingSignature.RegisterBindings(engine);
        var error = Assert.Throws<InvalidOperationException>(() => new NativeScriptCompiler(engine));
        Assert.Contains(nameof(GeneratedConflictingSignature.Identity), error.Message);
        Assert.Contains(nameof(GeneratedExpectedNested), error.Message);
    }

    [Fact]
    public void MissingGeneratedDependencyCanBeRegisteredAfterFailedFreeze()
    {
        using var engine = new ScriptEngine();
        GeneratedConflictingContainer.RegisterBindings(engine);
        var error = Assert.Throws<InvalidOperationException>(() => new NativeScriptCompiler(engine));
        Assert.Contains("GeneratedConflictingContainer.inner", error.Message);
        GeneratedExpectedNested.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("late_nested", new ScriptSection("test", "int run() { ConflictingContainer c; c.inner.value=42; return int(c.inner.value); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedValueRegistrationRejectsOversizedFieldOffset()
    {
        using var engine = new ScriptEngine();
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => GeneratedOversizedOffset.RegisterBindings(engine));
        Assert.Contains("farField", error.Message);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ExplicitInterfaceServicePreservesReferenceAliasing(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        var service = new GeneratedExplicitService();
        service.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("explicit_service", new ScriptSection("test", "int run() { int x=3; Update(x,x); return x; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(5, context.GetReturnValue<int>());
        Assert.Equal(1, service.Calls);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void GeneratedReferenceReturnsValidateStorageAndReturnMode(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        GeneratedReferenceFixture.RegisterBindings(engine);
        new GeneratedEscapingReferenceFixture().RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_references", new ScriptSection("test", """
            int valid() {
                int number = -7;
                bool flag = false;
                EnumAlias(number) = -5;
                BoolAlias(flag) = true;
                return flag ? number : 0;
            }
            void badValue() { BadReference(); }
            void escaping() { EscapingReference(); }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int valid()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(-5, context.GetReturnValue<int>());

        context.Prepare(module.GetFunction("void badValue()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.Equal("The host return type does not match the script declaration.", context.Exception!.Description);

        context.Prepare(module.GetFunction("void escaping()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.Equal("A host reference return must point into live VM-owned storage.", context.Exception!.Description);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void GeneratedValueArraySortFindAndEqualityUseHostComparison(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        GeneratedComparable.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_compare_array", new ScriptSection("test", """
            int run() {
                array<Comparable> a(3); a[0].value=3; a[1].value=1; a[2].value=2;
                a.sortAsc(); array<Comparable> b=a; Comparable needle; needle.value=2;
                return a[0].value*1000 + a[2].value*100 + a.find(needle)*10 + (a==b ? 1 : 0);
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(1311, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedEnumBindingsPreserveIntegerValuesAndReferenceAliasing()
    {
        using var engine = new ScriptEngine();
        GeneratedEnumFixture.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_enum", new ScriptSection("test", """
            int run() {
                int value = EchoSigned(-7);
                BumpEnums(value, value);
                if (value != -5) return 1;
                if (EchoByte(uint8(250)) != uint8(250)) return 2;
                if (EchoUnsigned(uint64(0xfedcba9876543210)) != uint64(0xfedcba9876543210)) return 3;
                return 0;
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(0, context.GetReturnValue<int>());
    }

    [Fact]
    public void StandardLibraryCanBeRegisteredAfterGeneratedBindings()
    {
        using var engine = new ScriptEngine();
        GeneratedStringFixture.RegisterBindings(engine);
        engine.RegisterStandardLibrary();
        Assert.Throws<InvalidOperationException>(() => engine.RegisterStandardLibrary());
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("late_standard", new ScriptSection("test", "int run() { return int(EchoString(\"hi\").length()); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(3, context.GetReturnValue<int>());
    }

    [Fact]
    public unsafe void GeneratedFixedBufferRoundTripsValuePayload()
    {
        using var engine = new ScriptEngine();
        GeneratedBufferValue.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("buffer_roundtrip", new ScriptSection("test", "BufferValue run(BufferValue v) { v.enabled = !v.enabled; v.code += 1; v.SetByte(1, 42); return v; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("BufferValue run(BufferValue)"));
        GeneratedBufferValue input = default;
        MemoryMarshal.CreateSpan(ref Unsafe.As<GeneratedBufferValue, byte>(ref input), Unsafe.SizeOf<GeneratedBufferValue>()).Fill(0xa5);
        input.enabled = true;
        input.code = 'A';
        input.data[0] = 5; input.data[1] = 6; input.data[2] = 7;
        context.SetArgument(0, input);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        GeneratedBufferValue result = context.GetReturnValue<GeneratedBufferValue>();
        Assert.False(result.enabled);
        Assert.Equal('B', result.code);
        Assert.Equal((byte)5, result.data[0]);
        Assert.Equal((byte)42, result.data[1]);
        Assert.Equal((byte)7, result.data[2]);
        Span<byte> bytes = MemoryMarshal.CreateSpan(ref Unsafe.As<GeneratedBufferValue, byte>(ref result), Unsafe.SizeOf<GeneratedBufferValue>());
        Assert.Equal((byte)0xa5, bytes[1]);
        Assert.Equal((byte)0xa5, bytes[7]);
        Assert.Equal(8, Unsafe.SizeOf<GeneratedBufferValue>());
    }

    [Fact]
    public void GeneratedFixedBufferBoolAndCharPreservePayload()
    {
        using var engine = new ScriptEngine();
        GeneratedBufferValue.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_buffer", new ScriptSection("test", "int run() { BufferValue v; v.enabled=true; v.code=65; v.SetByte(0,7); v.SetByte(1,9); v.SetByte(2,11); return (v.enabled ? int(v.code) : 0)*1000+int(v.GetByte(0))*100+int(v.GetByte(1))*10+int(v.GetByte(2)); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(65801, context.GetReturnValue<int>());
    }

    [Fact]
    public void WarmGeneratedScalarHostCallsAllocateNoManagedMemory()
    {
        using var engine = new ScriptEngine();
        GeneratedMathFixture.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_warm", new ScriptSection("test", "int run() { return Twice(21); }"));
        using var context = engine.CreateContext();
        var function = module.GetFunction("int run()");
        for (int i = 0; i < 100; ++i)
        {
            context.Prepare(function);
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = 0;
        for (int i = 0; i < 100; ++i)
        {
            context.Prepare(function);
            if (context.Execute() != ScriptExecutionStatus.Finished) throw new InvalidOperationException("Script execution failed.");
            sum += context.GetReturnValue<int>();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(4200, sum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void GeneratedStringBindingPreservesUtf8AndNul()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        GeneratedStringFixture.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_string", new ScriptSection("test", """
            int run() { string value = EchoString("é\0猫"); return int(value.length()) * 100 + int(value[2]); }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(700, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedOperatorsExecuteWithValueAndMutationSemantics()
    {
        using var engine = new ScriptEngine();
        GeneratedOperatorNumber.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_operators", new ScriptSection("test", """
            int run() {
                OperatorNumber a; a.value = 4;
                OperatorNumber b; b.value = 3;
                OperatorNumber sum = a + b;
                OperatorNumber neg = -a;
                OperatorNumber inc = ++a;
                return sum.value * 1000 + (neg.value + 10) * 100 + inc.value * 10 + a.value + b.value;
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(7658, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedHostFunctionExecutesThroughRealRuntime()
    {
        using var engine = new ScriptEngine();
        GeneratedMathFixture.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated", new ScriptSection("test", "int run(int n) { return Twice(n)+1; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run(int)"));
        context.SetArgument(0, 20);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(41, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedValueFieldsAndMutableReceiverExecute()
    {
        using var engine = new ScriptEngine();
        GeneratedVec3.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_value", new ScriptSection("test", "int run() { Vec3 v; v.x=1; v.y=2; v.z=3; v.Move(2); return int(v.x*100+v.y*10+v.z); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(345, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedReferenceArgumentsPreserveAliasing()
    {
        using var engine = new ScriptEngine();
        GeneratedMathFixture.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_alias", new ScriptSection("test", "int run() { int x=3; Bump(x,x); return x; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(5, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedStructArgumentsAndReturnsExecute()
    {
        using var engine = new ScriptEngine();
        GeneratedVec3.RegisterBindings(engine);
        GeneratedVectorOperations.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_copy", new ScriptSection("test", "int run() { Vec3 v; v.x=1; v.y=2; v.z=3; Vec3 w=Shift(v); return int(w.x*100+w.y*10+w.z); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(234, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedBoundServiceRetainsInstance()
    {
        using var engine = new ScriptEngine();
        new GeneratedServiceFixture(9).RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_service", new ScriptSection("test", "int run(int n) { return AddOffset(n); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run(int)"));
        context.SetArgument(0, 7);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(16, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedServicesRejectConflictingDeclarations()
    {
        using var engine = new ScriptEngine();
        new GeneratedServiceFixture(1).RegisterBindings(engine);
        Assert.Throws<InvalidOperationException>(() => new GeneratedServiceFixture(2).RegisterBindings(engine));
    }

    [Fact]
    public void GeneratedServicePropertyUsesBoundInstance()
    {
        using var engine = new ScriptEngine();
        var service = new GeneratedServiceFixture(9);
        service.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_property", new ScriptSection("test", "int run() { Count=12; return Count; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(12, context.GetReturnValue<int>());
        Assert.Equal(12, service.Count);
    }

    [Fact]
    public void GeneratedPackedFieldsUseManagedOffsets()
    {
        using var engine = new ScriptEngine();
        GeneratedPacked.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_packed", new ScriptSection("test", "int run() { Packed p; p.a=4; p.b=10; p.c=2; p.Touch(); return int(p.a)+p.b+int(p.c*10); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(67, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedConstructorInitializesValue()
    {
        using var engine = new ScriptEngine();
        GeneratedVec3.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_ctor", new ScriptSection("test", "int run() { Vec3 v(1,2,3); return int(v.x*100+v.y*10+v.z); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(123, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedExplicitDefaultConstructorExecutes()
    {
        using var engine = new ScriptEngine();
        GeneratedConstructed.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_default", new ScriptSection("test", "int run() { Constructed value; return value.value; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(73, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void NestedGeneratedValueArraysConstructAndCopy(ScriptDispatchMode mode)
    {
        GeneratedArrayConstructed.Calls = 0;
        GeneratedArrayConstructed.ThrowOnCall = 0;
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        GeneratedArrayConstructed.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_host_values", new ScriptSection("test", """
            int run() {
                array<array<ArrayConstructed>> a(1);
                a[0].resize(2);
                array<array<ArrayConstructed>> b=a;
                b[0][0].value=9;
                return a[0][0].value*100+b[0][0].value*10+b[0][1].value;
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(7463, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void GeneratedArrayConstructorsCopyResizeAndSurviveCreatingContext(ScriptDispatchMode mode)
    {
        GeneratedArrayConstructed.Calls = 0;
        GeneratedArrayConstructed.ThrowOnCall = 0;
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        GeneratedArrayConstructed.RegisterBindings(engine);
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_array_constructed", new ScriptSection("test", """
            array<ArrayConstructed>@ persisted;
            int make() {
                @persisted = array<ArrayConstructed>(2);
                persisted[0].value = 11;
                return persisted[1].value;
            }
            int use() {
                persisted.resize(3);
                array<ArrayConstructed> copy = persisted;
                copy[1].value = 9;
                copy.insertAt(1, copy[0]);
                return persisted[0].value * 10000 + persisted[1].value * 100
                     + copy[1].value + copy[2].value + copy[3].value;
            }
            """));
        using (var first = engine.CreateContext())
        {
            first.Prepare(module.GetFunction("int make()"));
            Assert.Equal(ScriptExecutionStatus.Finished, first.Execute());
            Assert.Equal(73, first.GetReturnValue<int>());
        }
        Assert.Equal(2, GeneratedArrayConstructed.Calls);
        using var second = engine.CreateContext();
        second.Prepare(module.GetFunction("int use()"));
        Assert.Equal(ScriptExecutionStatus.Finished, second.Execute());
        Assert.Equal(117393, second.GetReturnValue<int>());
        // The compiler also constructs a temporary for the indexed const-reference argument.
        Assert.Equal(8, GeneratedArrayConstructed.Calls);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void GeneratedArrayValueAndListFactoriesPreserveCopies(ScriptDispatchMode mode)
    {
        GeneratedArrayConstructed.Calls = 0;
        GeneratedArrayConstructed.ThrowOnCall = 0;
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        GeneratedArrayConstructed.RegisterBindings(engine);
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_array_factories", new ScriptSection("test", """
            int run() {
                ArrayConstructed value;
                value.value = 6;
                array<ArrayConstructed> filled(2, value);
                array<ArrayConstructed> listed = {value, value};
                filled.insertAt(1, filled);
                filled[0].value = 8;
                listed[0].value = 3;
                return filled[0].value * 10000 + filled[1].value * 1000
                     + filled[3].value * 100 + listed[0].value * 10 + listed[1].value;
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(86636, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void GeneratedArrayConstructorExceptionUnwindsAndContextCanBeReused(ScriptDispatchMode mode)
    {
        GeneratedArrayConstructed.Calls = 0;
        GeneratedArrayConstructed.ThrowOnCall = 2;
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        GeneratedArrayConstructed.RegisterBindings(engine);
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_array_throw", new ScriptSection("test", """
            int fail() { array<ArrayConstructed> values(3); return 0; }
            int succeed() { array<ArrayConstructed> values(2); return values[0].value + values[1].value; }
            int failResize() {
                array<ArrayConstructed> values(1);
                try { values.resize(3); } catch { return int(values.length())*100+values[0].value; }
                return 0;
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int fail()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.Equal("array constructor failed", context.Exception!.Description);
        Assert.IsType<InvalidOperationException>(context.Exception.HostException);
        Assert.Equal(2, GeneratedArrayConstructed.Calls);
        GeneratedArrayConstructed.ThrowOnCall = 0;
        context.Prepare(module.GetFunction("int succeed()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(146, context.GetReturnValue<int>());
        Assert.Equal(4, GeneratedArrayConstructed.Calls);
        GeneratedArrayConstructed.Calls = 0;
        GeneratedArrayConstructed.ThrowOnCall = 3;
        context.Prepare(module.GetFunction("int failResize()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(373, context.GetReturnValue<int>());
        Assert.Equal(3, GeneratedArrayConstructed.Calls);
    }

    [Fact]
    public void GeneratedExplicitUnionFieldsOverlap()
    {
        using var engine = new ScriptEngine();
        GeneratedUnion.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_union", new ScriptSection("test", "int run() { Union u; u.value=1.0f; return u.bits; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(0x3f800000, context.GetReturnValue<int>());
    }

    [Fact]
    public void GeneratedNestedValueFieldsPreserveOffsets()
    {
        using var engine = new ScriptEngine();
        GeneratedPacked.RegisterBindings(engine);
        GeneratedNested.RegisterBindings(engine);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("generated_nested", new ScriptSection("test", "int run() { Nested n; n.inner.a=3; n.inner.b=20; n.inner.c=2; n.tail=7; return int(n.inner.a)+n.inner.b+int(n.inner.c)+n.tail; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(32, context.GetReturnValue<int>());
    }
}
