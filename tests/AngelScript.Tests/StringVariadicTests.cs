using System.Text;
using AngelScript.StandardLibrary;

namespace AngelScript.Tests;

public sealed unsafe class StringVariadicTests
{
    private const int StringId = 0x04000001;

    [Fact]
    public void VariadicScanExecutesInManagedVm()
    {
        const string source = "int run() { int a=0,b=0; uint n=scan(\"12 34\",a,b); return int(n)*1000+a*10+b; }";
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new AngelScript.NativeCompiler.NativeScriptCompiler(engine);
        using var module = compiler.Compile("scan", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((int)(uint)native.Value, context.GetReturnValue<int>());
    }

    [Fact]
    public void VariadicFormatExecutesInManagedVm()
    {
        const string source = "int run() { string s=format(\"{}:{}\", 12, 34); return s == \"12:34\" ? 1 : 0; }";
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new AngelScript.NativeCompiler.NativeScriptCompiler(engine);
        using var module = compiler.Compile("variadic", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((int)(uint)native.Value, context.GetReturnValue<int>());
    }

    [Fact]
    public void FormatMatchesNativeForPrimitiveAndStringArguments()
    {
        using var strings = new Utf8StringStorage();
        byte* slot = stackalloc byte[32];
        Utf8StringStorage.Initialize(slot, 32);
        strings.Assign(slot, "é\0z"u8);
        int number = -42;
        double real = 1.25;
        byte boolean = 1;
        VmStringVariadic.Argument[] args = [new(4, (nint)(&number)), new(11, (nint)(&real)), new(1, (nint)(&boolean)), new(StringId, (nint)slot)];
        byte[] output = VmStringVariadic.Format("{{{} {} {} {}}}"u8, args, StringId, strings);
        uint expected = Native("string s=format(\"{{{} {} {} {}}}\", -42, double(1.25), true, \"é\\0z\"); uint h=2166136261; for(uint i=0;i<s.length();i++) h=(h^s[i])*16777619; return h;");
        Assert.Equal(expected, Hash(output));
        strings.Destroy(slot);
    }

    [Theory]
    [InlineData("{x}")]
    [InlineData("{0}")]
    [InlineData("a}b")]
    [InlineData("{{x}} {}")]
    public void FormatLiteralAndPlaceholderRulesMatchNative(string format)
    {
        using var strings = new Utf8StringStorage();
        int value = 42;
        VmStringVariadic.Argument[] args = [new(4, (nint)(&value))];
        byte[] actual = VmStringVariadic.Format(Encoding.ASCII.GetBytes(format), args, StringId, strings);
        uint expected = Native($"string s=format(\"{format}\",42); uint h=2166136261; for(uint i=0;i<s.length();i++) h=(h^s[i])*16777619; return h;");
        Assert.Equal(expected, Hash(actual));
    }

    [Fact]
    public void ScanMatchesNativeAndStopsBeforeFailedOutput()
    {
        using var strings = new Utf8StringStorage();
        byte* slot = stackalloc byte[32];
        Utf8StringStorage.Initialize(slot, 32);
        // AngelScript initializes an &out argument before entering scan.
        int first = 0, last = 0;
        byte character = 0;
        VmStringVariadic.Argument[] args = [new(4, (nint)(&first)), new(6, (nint)(&character)), new(StringId, (nint)slot), new(4, (nint)(&last))];
        uint count = VmStringVariadic.Scan("-12 Q é\0z nope"u8, args, StringId, strings, 1);
        uint hash = Hash(strings.AsBytes(slot));
        uint actual = unchecked(count * 13 + (uint)first * 17 + character * 19u + hash + (uint)last * 23);
        uint expected = Native("int a=0,b=99; uint8 c=0; string s; uint n=scan(\"-12 Q é\\0z nope\",a,c,s,b); uint h=2166136261; for(uint i=0;i<s.length();i++) h=(h^s[i])*16777619; return n*13+uint(a)*17+uint(c)*19+h+uint(b)*23;");
        Assert.Equal(expected, actual);
        strings.Destroy(slot);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    public void FormatReportsNativeErrors(string format)
    {
        using var strings = new Utf8StringStorage();
        var error = Assert.Throws<InvalidOperationException>(() => VmStringVariadic.Format(Encoding.ASCII.GetBytes(format), [], StringId, strings));
        Assert.Equal(format == "{" ? "Invalid format string" : "Index out of range", error.Message);
    }

    [Fact]
    public void ScanRejectsOutOfRangeWithoutChangingTarget()
    {
        using var strings = new Utf8StringStorage();
        short value = 17;
        VmStringVariadic.Argument[] args = [new(3, (nint)(&value))];
        uint count = VmStringVariadic.Scan("32768"u8, args, StringId, strings, 1);
        Assert.Equal(Native("int16 x=17; uint n=scan(\"32768\",x); return n*65536+uint(x);"), count * 65536 + (uint)value);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-65535")]
    [InlineData("-65536")]
    [InlineData("65535")]
    [InlineData("65536")]
    public void ScanUnsignedShortMatchesNative(string text)
    {
        using var strings = new Utf8StringStorage();
        ushort value = 0;
        VmStringVariadic.Argument[] args = [new(7, (nint)(&value))];
        uint count = VmStringVariadic.Scan(Encoding.ASCII.GetBytes(text), args, StringId, strings, 1);
        uint expected = Native($"uint16 x=0; uint n=scan(\"{text}\",x); return n*65536+uint(x);");
        Assert.Equal(expected, count * 65536 + value);
    }

    [Fact]
    public void ScanFloatRoundsDirectlyToNativePrecision()
    {
        const string text = "1.0000000596046447753906250000000001";
        using var strings = new Utf8StringStorage();
        float value = 0;
        VmStringVariadic.Argument[] args = [new(10, (nint)(&value))];
        uint count = VmStringVariadic.Scan(Encoding.ASCII.GetBytes(text), args, StringId, strings, 1);
        uint expected = Native($"float x=0; uint n=scan(\"{text}\",x); return n*10+(x>1.0f ? 1 : 0);");
        Assert.Equal(expected, count * 10 + (value > 1f ? 1u : 0u));
        Assert.Equal(11u, expected);
    }

    [Theory]
    [InlineData("1e-9999")]
    [InlineData("-1e-9999")]
    [InlineData("0e-9999")]
    [InlineData("1e-45")]
    [InlineData("1e-46")]
    [InlineData("1e-320")]
    [InlineData("1e-324")]
    public void ScanFloatingUnderflowMatchesNative(string text)
    {
        using var strings = new Utf8StringStorage();
        byte[] input = Encoding.ASCII.GetBytes(text);
        float single = 0;
        double wide = 0;
        VmStringVariadic.Argument[] singleArgs = [new(10, (nint)(&single))];
        VmStringVariadic.Argument[] wideArgs = [new(11, (nint)(&wide))];
        uint singleCount = VmStringVariadic.Scan(input, singleArgs, StringId, strings, 1);
        uint wideCount = VmStringVariadic.Scan(input, wideArgs, StringId, strings, 1);
        Assert.Equal(Native($"float x=0; return scan(\"{text}\",x);"), singleCount);
        Assert.Equal(Native($"double x=0; return scan(\"{text}\",x);"), wideCount);
    }

    [Theory]
    [InlineData("-0")]
    [InlineData("+0")]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("2")]
    public void ScanBooleanMatchesNative(string text)
    {
        using var strings = new Utf8StringStorage();
        byte value = 0;
        VmStringVariadic.Argument[] args = [new(1, (nint)(&value))];
        uint count = VmStringVariadic.Scan(Encoding.ASCII.GetBytes(text), args, StringId, strings, 1);
        uint expected = Native($"bool b=false; uint n=scan(\"{text}\",b); return n*10+(b ? 1 : 0);");
        Assert.Equal(expected, count * 10 + value);
    }

    private static uint Hash(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261;
        foreach (byte b in bytes) hash = unchecked((hash ^ b) * 16777619);
        return hash;
    }

    private static uint Native(string body)
    {
        var result = NativeReference.Execute($"uint run() {{ {body} }}", "uint run()", []);
        Assert.Equal(0, result.State);
        return (uint)result.Value;
    }
}
