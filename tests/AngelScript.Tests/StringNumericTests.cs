using System.Globalization;
using System.Text;
using AngelScript.StandardLibrary;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed class StringNumericTests
{
    // Exercise all four native overloads, including raw bytes on either side of
    // the conversion, against the separately linked native reference engine.
    [Theory]
    [InlineData("double", "1.25", "1.25")]
    [InlineData("double", "0.00001234567", "1.23457e-05")]
    [InlineData("double", "1234567.0", "1.23457e+06")]
    [InlineData("double", "-0.0", "-0")]
    [InlineData("float", "float(1.234567)", "1.23457")]
    [InlineData("float", "float(0.00001)", "1e-05")]
    [InlineData("int64", "int64(-9223372036854775807)-1", "-9223372036854775808")]
    [InlineData("int64", "int64(9223372036854775807)", "9223372036854775807")]
    [InlineData("uint64", "uint64(18446744073709551615)", "18446744073709551615")]
    [InlineData("bool", "true", "true")]
    [InlineData("bool", "false", "false")]
    public void PrimitiveOperationsMatchNative(string type, string expression, string expected)
    {
        Span<byte> bytes = stackalloc byte[64];
        int count = type switch
        {
            "double" when expression == "-0.0" => VmStringNumericOperations.FormatDouble(-0.0, bytes),
            "double" => VmStringNumericOperations.FormatDouble(double.Parse(expression, CultureInfo.InvariantCulture), bytes),
            "float" when expression.Contains("0.00001") => VmStringNumericOperations.FormatFloat(0.00001f, bytes),
            "float" => VmStringNumericOperations.FormatFloat(1.234567f, bytes),
            "int64" when expression.Contains("-922") => VmStringNumericOperations.FormatInt64(long.MinValue, bytes),
            "int64" => VmStringNumericOperations.FormatInt64(long.MaxValue, bytes),
            "uint64" => VmStringNumericOperations.FormatUInt64(ulong.MaxValue, bytes),
            _ => VmStringNumericOperations.FormatBool(expression == "true", bytes)
        };
        string actual = Encoding.ASCII.GetString(bytes[..count]);
        Assert.Equal(expected, actual);
        string source = $$"""
            int run() {
                {{type}} n = {{expression}};
                string a = "discard"; a = n;
                string b = "x\0"; b += n;
                string c = "x\0" + n;
                string d = n + "x\0";
                if (a != "{{actual}}") return 1;
                if (b != "x\0{{actual}}") return 2;
                if (c != "x\0{{actual}}") return 3;
                if (d != "{{actual}}x\0") return 4;
                return 0;
            }
            """;
        var result = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, result.State);
        Assert.Equal(0u, (uint)result.Value);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("numeric", new ScriptSection("numeric", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(0, context.GetReturnValue<int>());
    }

    [Fact]
    public void FormattingIsInvariantAndUsesNativeExponentSpelling()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Span<byte> output = stackalloc byte[64];
            int length = VmStringNumericOperations.FormatDouble(1.234567e20, output);
            Assert.Equal("1.23457e+20", Encoding.ASCII.GetString(output[..length]));
            length = VmStringNumericOperations.FormatDouble(double.PositiveInfinity, output);
            Assert.Equal("inf", Encoding.ASCII.GetString(output[..length]));
            length = VmStringNumericOperations.FormatDouble(double.NegativeInfinity, output);
            Assert.Equal("-inf", Encoding.ASCII.GetString(output[..length]));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
