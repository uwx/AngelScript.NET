using System.Globalization;
using System.Text;
using AngelScript.StandardLibrary;

namespace AngelScript.Tests;

public sealed class StringUtilitiesTests
{
    [Theory]
    [InlineData(-123L, "", 0u)]
    [InlineData(-123L, "0", 8u)]
    [InlineData(123L, "+0", 8u)]
    [InlineData(123L, "l+0", 8u)]
    [InlineData(-1L, "H", 20u)]
    [InlineData(long.MinValue, "hH", 0u)]
    [InlineData(42L, "h+0", 8u)]
    [InlineData(0L, " +", 3u)]
    public void SignedFormattingMatchesNative(long value, string options, uint width)
    {
        byte[] actual = VmStringUtilities.FormatInt(value, Encoding.ASCII.GetBytes(options), width);
        string literal = value == long.MinValue ? "(-9223372036854775807 - 1)" : value.ToString(CultureInfo.InvariantCulture);
        AssertNativeString($"formatInt({literal}, \"{options}\", {width})", actual);
    }

    [Theory]
    [InlineData(0UL, "+ ", 5u)]
    [InlineData(ulong.MaxValue, "0", 24u)]
    [InlineData(0xabcdefUL, "H", 10u)]
    [InlineData(42UL, "l0", 8u)]
    [InlineData(42UL, "H+0", 8u)]
    public void UnsignedFormattingMatchesNative(ulong value, string options, uint width)
    {
        byte[] actual = VmStringUtilities.FormatUInt(value, Encoding.ASCII.GetBytes(options), width);
        AssertNativeString($"formatUInt(uint64({value}), \"{options}\", {width})", actual);
    }

    [Theory]
    [InlineData(12.375, "", 0u, 2u)]
    [InlineData(-0.0, "+0", 12u, 3u)]
    [InlineData(1234.5, "e", 16u, 4u)]
    [InlineData(-0.00125, "El", 16u, 3u)]
    [InlineData(42.0, " 0", 8u, 0u)]
    public void FloatFormattingMatchesNative(double value, string options, uint width, uint precision)
    {
        byte[] actual = VmStringUtilities.FormatFloat(value, Encoding.ASCII.GetBytes(options), width, precision);
        string literal = BitConverter.DoubleToInt64Bits(value) == long.MinValue ? "-0.0" : value.ToString("R", CultureInfo.InvariantCulture);
        AssertNativeString($"formatFloat(double({literal}), \"{options}\", {width}, {precision})", actual);
    }

    [Theory]
    [InlineData("-123tail", 10u)]
    [InlineData("+", 10u)]
    [InlineData("-fFz", 16u)]
    [InlineData("0x20", 16u)]
    [InlineData(" 42", 10u)]
    [InlineData("123", 8u)]
    [InlineData("18446744073709551615", 10u)]
    [InlineData("-", 16u)]
    [InlineData("ffFFg", 16u)]
    [InlineData("", 10u)]
    public void IntegerParsingMatchesNative(string text, uint numberBase)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        long signed = VmStringUtilities.ParseInt(bytes, numberBase, out uint signedCount);
        ulong unsigned = VmStringUtilities.ParseUInt(bytes, numberBase, out uint unsignedCount);
        uint expectedSigned = Native($"uint n; int64 v=parseInt(\"{text}\",{numberBase},n); return uint(v) ^ (n*65537); ");
        uint expectedUnsigned = Native($"uint n; uint64 v=parseUInt(\"{text}\",{numberBase},n); return uint(v) ^ (n*65537); ");
        Assert.Equal(expectedSigned, unchecked((uint)signed) ^ (signedCount * 65537));
        Assert.Equal(expectedUnsigned, unchecked((uint)unsigned) ^ (unsignedCount * 65537));
    }

    [Theory]
    [InlineData("12.5rest")]
    [InlineData("  -1.25e2tail")]
    [InlineData(".75x")]
    [InlineData("1e+z")]
    [InlineData("+oops")]
    [InlineData("0x1.8p2!")]
    [InlineData("0x.p3")]
    [InlineData("-0x1p-2!")]
    [InlineData("1e-")]
    public void FloatParsingMatchesNative(string text)
    {
        double value = VmStringUtilities.ParseFloat(Encoding.ASCII.GetBytes(text), out uint count);
        uint expected = Native($"uint n; double v=parseFloat(\"{text}\",n); return uint(int(v*100)) ^ (n*65537); ");
        Assert.Equal(expected, unchecked((uint)(int)(value * 100)) ^ (count * 65537));
    }

    [Fact]
    public void ParsingStopsAtNulAndUsesAsciiByteCounts()
    {
        Assert.Equal(-12, VmStringUtilities.ParseInt("-12\0é"u8, 10, out uint count));
        Assert.Equal(3u, count);
        Assert.Equal(3.5, VmStringUtilities.ParseFloat("3.5\0é"u8, out count));
        Assert.Equal(3u, count);
        Assert.Equal(0UL, VmStringUtilities.ParseUInt("+12"u8, 10, out count));
        Assert.Equal(0u, count);
    }

    private static void AssertNativeString(string expression, byte[] actual)
    {
        uint hash = 2166136261;
        foreach (byte b in actual) hash = unchecked((hash ^ b) * 16777619);
        uint expected = Native($"string s={expression}; uint h=2166136261; for(uint i=0;i<s.length();i++) h=(h^s[i])*16777619; return h;");
        Assert.Equal(expected, hash);
    }

    private static uint Native(string body)
    {
        var result = NativeReference.Execute($"uint run() {{ {body} }}", "uint run()", []);
        Assert.Equal(0, result.State);
        return (uint)result.Value;
    }
}
