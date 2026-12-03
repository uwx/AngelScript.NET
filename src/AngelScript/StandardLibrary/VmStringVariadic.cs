using System.Globalization;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;

namespace AngelScript.StandardLibrary;

// Generic variadic calls have a DWORD argument count after the return pointer,
// followed by the fixed string reference and (address, runtime type ID) pairs.
internal static unsafe class VmStringVariadic
{
    private static readonly ulong formatId = Identity("string format(const string&in, const ?&in...)");
    private static readonly ulong scanId = Identity("uint scan(const string&in, ?&out...)");

    private static ulong Identity(string declaration)
    {
        ulong hash = 14695981039346656037UL;
        foreach (byte b in Encoding.UTF8.GetBytes("asnet-addon-v1/1/" + declaration))
            hash = unchecked((hash ^ b) * 1099511628211UL);
        return hash;
    }

    internal static bool Supports(ulong id) => id == formatId || id == scanId;

    internal readonly struct Argument(int type, nint address)
    {
        internal readonly int Type = type;
        internal readonly nint Address = address;
    }

    internal static void Invoke(VmState state, LinkedFunction function, Utf8StringStorage strings)
    {
        ulong id = function.Image.System?.Id ?? 0;
        if (!Supports(id)) throw new InvalidOperationException("Unsupported variadic string operation.");
        uint* stack = state.StackPointer;
        void* destination = null;
        if (id == formatId) { destination = (void*)VmState.Read<nuint>(stack); stack += 2; }
        uint count = *stack++;
        if (count == 0 || count > int.MaxValue) throw new InvalidDataException("Invalid variadic argument count.");
        void* input = (void*)VmState.Read<nuint>(stack);
        if (input == null) throw new InvalidOperationException("Null pointer access");
        stack += 2;
        var arguments = new Argument[checked((int)count - 1)];
        for (int i = 0; i < arguments.Length; i++, stack += 3)
        {
            int runtimeId = unchecked((int)stack[2]);
            int dense = runtimeId & ~0x60000000;
            int typeId = runtimeId;
            if (dense > 11)
            {
                if ((uint)dense >= (uint)state.Image.DenseTypes.Length || state.Image.DenseTypes[dense] is not { } type)
                    throw new InvalidDataException("Invalid dynamic argument type.");
                typeId = type.Image.Id | (runtimeId & 0x60000000);
            }
            arguments[i] = new(typeId, VmState.Read<nint>(stack));
        }
        int stringId = 0, stringSize = 0;
        foreach (var type in state.Image.Image.Types)
            if (type.Name == "string" && type.Namespace.Length == 0) { stringId = type.Id; stringSize = type.Size; break; }
        if (stringSize < sizeof(nint)) throw new InvalidDataException("Missing string type metadata.");
        if (id == formatId)
        {
            byte[] result = Format(strings.AsBytes(input), arguments, stringId, strings);
            if (destination == null) throw new InvalidOperationException("Null pointer access");
            Utf8StringStorage.Initialize(destination, stringSize);
            strings.Assign(destination, result);
        }
        else state.Low32 = Scan(strings.AsBytes(input), arguments, stringId, strings, state.Image.Image.Abi.BoolTrue);
    }

    internal static byte[] Format(ReadOnlySpan<byte> format, ReadOnlySpan<Argument> arguments, int stringId, Utf8StringStorage strings)
    {
        var result = new List<byte>(format.Length);
        int argument = 0;
        for (int i = 0; i < format.Length; i++)
        {
            byte c = format[i];
            if (c == '{')
            {
                if (i + 1 == format.Length) throw new InvalidOperationException("Invalid format string");
                if (format[i + 1] == '{') { result.Add(c); i++; continue; }
                if (argument >= arguments.Length) throw new InvalidOperationException("Index out of range");
                var a = arguments[argument++];
                void* p = (void*)a.Address;
                if (p == null) throw new InvalidOperationException("Null pointer access");
                if (a.Type == stringId) { result.AddRange(strings.AsBytes(p).ToArray()); continue; }
                string text = a.Type switch
                {
                    1 => VmState.Read<byte>(p) != 0 ? "true" : "false",
                    2 => VmState.Read<sbyte>(p).ToString(CultureInfo.InvariantCulture),
                    3 => VmState.Read<short>(p).ToString(CultureInfo.InvariantCulture),
                    4 => VmState.Read<int>(p).ToString(CultureInfo.InvariantCulture),
                    5 => VmState.Read<long>(p).ToString(CultureInfo.InvariantCulture),
                    6 => VmState.Read<byte>(p).ToString(CultureInfo.InvariantCulture),
                    7 => VmState.Read<ushort>(p).ToString(CultureInfo.InvariantCulture),
                    8 => VmState.Read<uint>(p).ToString(CultureInfo.InvariantCulture),
                    9 => VmState.Read<ulong>(p).ToString(CultureInfo.InvariantCulture),
                    10 => FloatText(VmState.Read<float>(p)),
                    11 => FloatText(VmState.Read<double>(p)),
                    _ when (a.Type & unchecked((int)0xfc000000)) == 0 => VmState.Read<int>(p).ToString(CultureInfo.InvariantCulture),
                    _ => throw new InvalidOperationException("Unformattable")
                };
                result.AddRange(Encoding.ASCII.GetBytes(text));
            }
            else if (c == '}') { if (i + 1 < format.Length && format[i + 1] == '}') { result.Add(c); i++; } }
            else result.Add(c);
        }
        return result.ToArray();
    }

    private static string FloatText(double value)
    {
        if (double.IsNaN(value)) return double.IsNegative(value) ? "-nan" : "nan";
        if (double.IsPositiveInfinity(value)) return "inf";
        if (double.IsNegativeInfinity(value)) return "-inf";
        return value.ToString("F6", CultureInfo.InvariantCulture);
    }

    internal static uint Scan(ReadOnlySpan<byte> input, ReadOnlySpan<Argument> arguments, int stringId, Utf8StringStorage strings, uint boolTrue)
    {
        // Native stringstream owns a copy, so an output may alias the input.
        input = input.ToArray();
        int pos = 0;
        uint scanned = 0;
        foreach (var a in arguments)
        {
            void* p = (void*)a.Address;
            if (p == null) throw new InvalidOperationException("Null pointer access");
            while (pos < input.Length && IsSpace(input[pos])) pos++;
            if (pos == input.Length) break;
            if (a.Type == stringId)
            {
                int start = pos;
                while (pos < input.Length && !IsSpace(input[pos])) pos++;
                strings.Assign(p, input[start..pos]);
            }
            else if (a.Type == 6) VmState.Write(p, input[pos++]);
            else if ((a.Type & unchecked((int)0xfc000000)) != 0) break;
            else if (a.Type is 10 or 11)
            {
                int start = pos;
                if (input[pos] is (byte)'+' or (byte)'-') pos++;
                bool digits = false, nonzero = false;
                while (pos < input.Length && IsDigit(input[pos])) { digits = true; nonzero |= input[pos] != '0'; pos++; }
                if (pos < input.Length && input[pos] == '.') { pos++; while (pos < input.Length && IsDigit(input[pos])) { digits = true; nonzero |= input[pos] != '0'; pos++; } }
                if (!digits) break;
                if (pos < input.Length && input[pos] is (byte)'e' or (byte)'E')
                {
                    pos++;
                    if (pos < input.Length && input[pos] is (byte)'+' or (byte)'-') pos++;
                    int exponent = pos;
                    while (pos < input.Length && IsDigit(input[pos])) pos++;
                    if (pos == exponent) break;
                }
                string token = Encoding.ASCII.GetString(input[start..pos]);
                if (a.Type == 10)
                {
                    if (!float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || float.IsInfinity(value) || (value == 0 && nonzero)) break;
                    VmState.Write(p, value);
                }
                else
                {
                    if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || double.IsInfinity(value) || (value == 0 && nonzero)) break;
                    VmState.Write(p, value);
                }
            }
            else
            {
                int start = pos;
                bool negative = input[pos] == '-';
                if (input[pos] is (byte)'+' or (byte)'-') pos++;
                int digits = pos;
                ulong value = 0;
                bool overflow = false;
                while (pos < input.Length && IsDigit(input[pos]))
                {
                    uint d = (uint)(input[pos++] - '0');
                    if (value > (ulong.MaxValue - d) / 10) overflow = true;
                    else value = value * 10 + d;
                }
                if (pos == digits || overflow) break;
                if (a.Type == 1)
                {
                    if (value > 1 || (negative && value != 0)) break;
                    VmState.Write(p, (byte)(value == 0 ? 0 : boolTrue));
                }
                else if (a.Type is 7 or 8 or 9)
                {
                    ulong max = a.Type == 7 ? ushort.MaxValue : a.Type == 8 ? uint.MaxValue : ulong.MaxValue;
                    if (value > max) break;
                    ulong v = negative ? unchecked(0UL - value) : value;
                    if (a.Type == 7) VmState.Write(p, (ushort)v);
                    else if (a.Type == 8) VmState.Write(p, (uint)v);
                    else VmState.Write(p, v);
                }
                else
                {
                    long max = a.Type == 3 ? short.MaxValue : a.Type == 5 ? long.MaxValue : int.MaxValue;
                    if (value > (ulong)max + (negative ? 1UL : 0UL)) break;
                    long v = negative ? unchecked(-(long)value) : (long)value;
                    if (a.Type == 3) VmState.Write(p, (short)v);
                    else if (a.Type == 5) VmState.Write(p, v);
                    else VmState.Write(p, (int)v);
                }
                _ = start;
            }
            scanned++;
        }
        return scanned;
    }

    private static bool IsDigit(byte c) => c >= '0' && c <= '9';
    private static bool IsSpace(byte c) => c is 9 or 10 or 11 or 12 or 13 or 32;
}
