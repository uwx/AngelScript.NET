using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed class StringUtilityDispatchTests
{
    [Fact]
    public void HexFloatExtremeExponentMatchesNative()
    {
        string number = "0x0." + new string('0', 25000) + "1p100004";
        string source = $"int run() {{ double x=parseFloat(\"{number}\"); return x == 0.0625 ? 1 : (x == 0.0 ? 2 : 3); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("long_hex_fraction", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Fact]
    public void HexFloatWithLongMantissaMatchesNative()
    {
        string number = "0x1" + new string('0', 300) + "p-1200";
        string source = $"int run() {{ return parseFloat(\"{number}\") == 1.0 ? 1 : 0; }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("long_hex", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData("return parseFloat(\"0x1p-1074\") > 0.0 ? 1 : 0;")]
    [InlineData("return parseFloat(\"0x1p-1075\") == 0.0 ? 1 : 0;")]
    [InlineData("return parseFloat(\"0x1.00000000000008p0\") == 1.0 ? 1 : 0;")]
    [InlineData("return parseFloat(\"0x1.00000000000018p0\") == 1.0000000000000004 ? 1 : 0;")]
    [InlineData("string s=formatInt(-123, \"+0\", 8); return s == \"-0000123\" ? 17 : 1;")]
    [InlineData("string s=formatUInt(uint64(48879), \"H\", 6); return s == \"  BEEF\" ? 18 : 2;")]
    [InlineData("string s=formatFloat(12.375, \"\", 0, 2); return s == \"12.38\" ? 19 : 3;")]
    [InlineData("uint n=99; int64 v=parseInt(\"-123tail\", 10, n); return int(v)+int(n)*1000;")]
    [InlineData("uint n=99; uint64 v=parseUInt(\"ffz\", 16, n); return int(v)+int(n)*1000;")]
    [InlineData("uint n=99; double v=parseFloat(\"12.5tail\", n); return int(v*100)+int(n)*1000;")]
    [InlineData("return int(parseInt(\"42\")) + int(parseUInt(\"3\")) + int(parseFloat(\"2.5\"));")]
    [InlineData("string s=formatInt(42)+formatUInt(3)+formatFloat(2.0); return int(s.length());")]
    public void UtilityCallsMatchNative(string body)
    {
        string source = $"int run() {{ {body} }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        if (body.StartsWith("return parseFloat(\"0x", StringComparison.Ordinal))
            Assert.Equal(1u, (uint)native.Value);
        foreach (var mode in new[] { ScriptDispatchMode.Switch, ScriptDispatchMode.Threaded })
        {
            using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
            engine.RegisterStandardLibrary();
            using var compiler = new NativeScriptCompiler(engine);
            using var module = compiler.Compile("utilities", new ScriptSection("utilities", source));
            using var context = engine.CreateContext();
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
        }
    }
}
