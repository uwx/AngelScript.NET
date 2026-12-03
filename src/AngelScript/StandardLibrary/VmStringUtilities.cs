using System.Globalization;
using System.Numerics;
using System.Text;

namespace AngelScript.StandardLibrary;

// The add-on consumes byte strings, not UTF-16 text. All numeric syntax is C-locale ASCII.
internal static class VmStringUtilities
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static byte[] FormatInt(long value, ReadOnlySpan<byte> options, uint width) =>
        FormatInteger(unchecked((ulong)value), value < 0, true, options, width);

    internal static byte[] FormatUInt(ulong value, ReadOnlySpan<byte> options, uint width) =>
        FormatInteger(value, false, false, options, width);

    private static byte[] FormatInteger(ulong value, bool negative, bool signed, ReadOnlySpan<byte> options, uint width)
    {
        bool hex = options.Contains((byte)'h') || options.Contains((byte)'H');
        string digits = hex ? value.ToString(options.Contains((byte)'h') ? "x" : "X", Invariant)
            : (negative ? unchecked(0UL - value) : value).ToString(Invariant);
        string sign = !hex && signed ? negative ? "-" : options.Contains((byte)'+') ? "+" : options.Contains((byte)' ') ? " " : "" : "";
        return Encoding.ASCII.GetBytes(Pad(sign, digits, options, width, true));
    }

    internal static byte[] FormatFloat(double value, ReadOnlySpan<byte> options, uint width, uint precision)
    {
        int p = checked((int)precision);
        bool negative = BitConverter.DoubleToInt64Bits(value) < 0;
        string sign = negative ? "-" : options.Contains((byte)'+') ? "+" : options.Contains((byte)' ') ? " " : "";
        double magnitude = Math.Abs(value);
        string digits;
        bool special = double.IsNaN(value) || double.IsInfinity(value);
        if (special) digits = double.IsNaN(value) ? "nan" : "inf";
        else
        {
            char style = options.Contains((byte)'e') ? 'e' : options.Contains((byte)'E') ? 'E' : 'f';
            digits = magnitude.ToString(string.Concat(style, p.ToString(Invariant)), Invariant);
            if (style != 'f')
            {
                int exponent = digits.IndexOf(style);
                // printf uses at least two exponent digits; .NET uses at least three.
                int first = exponent + 2;
                while (digits.Length - first > 2 && digits[first] == '0') digits = digits.Remove(first, 1);
            }
        }
        if (options.Contains((byte)'E') && !options.Contains((byte)'e') && special) digits = digits.ToUpperInvariant();
        return Encoding.ASCII.GetBytes(Pad(sign, digits, options, width, !special));
    }

    private static string Pad(string sign, string digits, ReadOnlySpan<byte> options, uint width, bool zeroAllowed)
    {
        int count = Math.Max(0, checked((int)width) - sign.Length - digits.Length);
        if (options.Contains((byte)'l')) return sign + digits + new string(' ', count);
        if (zeroAllowed && options.Contains((byte)'0')) return sign + new string('0', count) + digits;
        return new string(' ', count) + sign + digits;
    }

    internal static long ParseInt(ReadOnlySpan<byte> value, uint @base, out uint byteCount)
    {
        byteCount = 0;
        if (@base is not (10 or 16)) return 0;
        int index = 0;
        bool negative = false;
        if (!value.IsEmpty && (value[0] == '-' || value[0] == '+')) { negative = value[0] == '-'; index++; }
        ulong result = ParseDigits(value, @base, ref index);
        byteCount = (uint)index;
        return unchecked((long)(negative ? 0UL - result : result));
    }

    internal static ulong ParseUInt(ReadOnlySpan<byte> value, uint @base, out uint byteCount)
    {
        byteCount = 0;
        if (@base is not (10 or 16)) return 0;
        int index = 0;
        ulong result = ParseDigits(value, @base, ref index);
        byteCount = (uint)index;
        return result;
    }

    private static ulong ParseDigits(ReadOnlySpan<byte> value, uint @base, ref int index)
    {
        ulong result = 0;
        while (index < value.Length)
        {
            int digit = Digit(value[index]);
            if (digit < 0 || digit >= @base) break;
            result = unchecked(result * @base + (uint)digit);
            index++;
        }
        return result;
    }

    private static int Digit(byte c) => c is >= (byte)'0' and <= (byte)'9' ? c - '0'
        : c is >= (byte)'a' and <= (byte)'f' ? c - 'a' + 10
        : c is >= (byte)'A' and <= (byte)'F' ? c - 'A' + 10 : -1;

    internal static double ParseFloat(ReadOnlySpan<byte> value, out uint byteCount)
    {
        byteCount = 0;
        int i = 0;
        while (i < value.Length && value[i] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or (byte)'\v') i++;
        int start = i;
        bool negative = false;
        if (i < value.Length && value[i] is (byte)'+' or (byte)'-') { negative = value[i] == '-'; i++; }
        if (StartsIgnoreCase(value[i..], "inf"u8))
        {
            i += 3;
            if (StartsIgnoreCase(value[i..], "inity"u8)) i += 5;
            byteCount = (uint)i;
            return negative ? double.NegativeInfinity : double.PositiveInfinity;
        }
        if (StartsIgnoreCase(value[i..], "nan"u8))
        {
            i += 3;
            if (i < value.Length && value[i] == '(')
            {
                int j = i + 1;
                while (j < value.Length && (value[j] is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'_')) j++;
                if (j < value.Length && value[j] == ')') i = j + 1;
            }
            byteCount = (uint)i;
            return negative ? -double.NaN : double.NaN;
        }
        bool hex = i + 2 <= value.Length && value[i] == '0' && (value[i + 1] is (byte)'x' or (byte)'X');
        int numberStart = i;
        if (hex) i += 2;
        int digits = 0;
        int fractionalDigits = 0;
        while (i < value.Length && IsDigit(value[i], hex)) { i++; digits++; }
        if (i < value.Length && value[i] == '.')
        {
            i++;
            while (i < value.Length && IsDigit(value[i], hex)) { if (hex) fractionalDigits++; i++; digits++; }
        }
        if (digits == 0 && hex) { hex = false; i = numberStart + 1; digits = 1; }
        if (digits == 0) return 0;
        int mantissaEnd = i;
        int exp = 0;
        if (i < value.Length && (hex ? value[i] is (byte)'p' or (byte)'P' : value[i] is (byte)'e' or (byte)'E'))
        {
            int j = i + 1;
            bool expNegative = false;
            if (j < value.Length && value[j] is (byte)'+' or (byte)'-') { expNegative = value[j] == '-'; j++; }
            int expStart = j;
            while (j < value.Length && value[j] is >= (byte)'0' and <= (byte)'9') { exp = Math.Min(100000, exp * 10 + value[j] - '0'); j++; }
            if (j != expStart) { i = j; if (expNegative) exp = -exp; }
            else exp = 0;
        }
        byteCount = (uint)i;
        if (hex)
        {
            double result = ParseHexFloat(value[(numberStart + 2)..mantissaEnd], digits, (long)exp - 4L * fractionalDigits);
            return negative ? -result : result;
        }
        return double.Parse(Encoding.ASCII.GetString(value[start..i]), NumberStyles.Float, Invariant);
    }

    private static double ParseHexFloat(ReadOnlySpan<byte> mantissa, int digits, long scale)
    {
        int length = (digits / 2) + (digits % 2);
        Span<byte> bytes = length <= 64 ? stackalloc byte[length] : new byte[length];
        bytes.Clear();
        int nibble = 0;
        for (int i = mantissa.Length - 1; i >= 0; --i)
        {
            if (mantissa[i] == '.') continue;
            bytes[nibble / 2] |= (byte)(Digit(mantissa[i]) << ((nibble & 1) * 4));
            ++nibble;
        }
        var integer = new BigInteger(bytes, isUnsigned: true, isBigEndian: false);
        long bits = integer.GetBitLength();
        if (bits == 0 || bits + scale < -1075) return 0;
        if (bits + scale > 1025) return double.PositiveInfinity;
        int shift = checked((int)Math.Max(0, Math.Max(bits - 53, -1074 - scale)));
        if (shift != 0)
        {
            BigInteger rounded = integer >> shift;
            BigInteger remainder = integer - (rounded << shift);
            BigInteger half = BigInteger.One << (shift - 1);
            if (remainder > half || (remainder == half && !rounded.IsEven)) rounded++;
            integer = rounded;
        }
        return Math.ScaleB((double)integer, checked((int)(scale + shift)));
    }

    private static bool IsDigit(byte c, bool hex) => hex ? Digit(c) >= 0 : c is >= (byte)'0' and <= (byte)'9';
    private static bool StartsIgnoreCase(ReadOnlySpan<byte> value, ReadOnlySpan<byte> prefix)
    {
        if (value.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++) if ((value[i] | 32) != prefix[i]) return false;
        return true;
    }
}
