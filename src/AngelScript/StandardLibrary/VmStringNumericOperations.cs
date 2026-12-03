using System.Buffers;
using System.Globalization;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;

namespace AngelScript.StandardLibrary;

// The identities match the bridge's canonical declarations for the primitive
// overloads registered by RegisterStdString_Native.
internal static unsafe class VmStringNumericOperations
{
    private enum Number { Double, Float, Int64, UInt64, Bool }
    private enum Action { Assign, Append, Add, AddReverse }
    private readonly record struct Operation(Number Number, Action Action);
    private static readonly Dictionary<ulong, Operation> operations = CreateOperations();

    private static Dictionary<ulong, Operation> CreateOperations()
    {
        var result = new Dictionary<ulong, Operation>();
        foreach (var (name, number) in new[] { ("double", Number.Double), ("float", Number.Float),
                     ("int64", Number.Int64), ("uint64", Number.UInt64), ("bool", Number.Bool) })
        {
            Add($"string& string::opAssign({name})", number, Action.Assign);
            Add($"string& string::opAddAssign({name})", number, Action.Append);
            Add($"string string::opAdd({name}) const", number, Action.Add);
            Add($"string string::opAdd_r({name}) const", number, Action.AddReverse);
        }
        return result;

        void Add(string declaration, Number number, Action action)
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte value in Encoding.UTF8.GetBytes("asnet-addon-v1/1/" + declaration))
                hash = unchecked((hash ^ value) * 1099511628211UL);
            result.Add(hash, new(number, action));
        }
    }

    internal static bool Supports(ulong id) => operations.ContainsKey(id);

    internal static void Invoke(VmState state, LinkedFunction function, Utf8StringStorage strings)
    {
        if (function.Image.System is not { Kind: 3 } system || !operations.TryGetValue(system.Id, out var operation))
            throw new InvalidOperationException($"Unsupported standard library operation: {function.Image.Declaration}.");
        uint* args = state.StackPointer;
        void* receiver = (void*)VmState.Read<nuint>(args);
        if (receiver == null) throw new InvalidOperationException("Null pointer access");
        uint* parameter = args + 2 + (function.Image.ReturnOnStack ? 2 : 0);
        Span<byte> numeric = stackalloc byte[64];
        int length = operation.Number switch
        {
            Number.Double => FormatDouble(VmState.Read<double>(parameter), numeric),
            Number.Float => FormatFloat(VmState.Read<float>(parameter), numeric),
            Number.Int64 => FormatInt64(VmState.Read<long>(parameter), numeric),
            Number.UInt64 => FormatUInt64(VmState.Read<ulong>(parameter), numeric),
            _ => FormatBool(*(byte*)parameter != 0, numeric)
        };
        ReadOnlySpan<byte> text = numeric[..length];
        if (operation.Action == Action.Assign)
        {
            strings.Assign(receiver, text);
            state.ValueRegister = (ulong)(nuint)receiver;
            return;
        }

        void* destination = receiver;
        if (operation.Action != Action.Append)
        {
            destination = (void*)VmState.Read<nuint>(args + 2);
            int slotSize = 0;
            foreach (var type in state.Image.Image.Types)
                if (type.Id == function.Image.ObjectType) { slotSize = type.Size; break; }
            if (slotSize < sizeof(nint)) throw new InvalidOperationException("Invalid string slot size.");
            Utf8StringStorage.Initialize(destination, slotSize);
        }
        Combine(strings, destination, receiver, text, operation.Action == Action.AddReverse);
        if (operation.Action == Action.Append) state.ValueRegister = (ulong)(nuint)receiver;
    }

    // Assignment occurs only after both inputs have been copied, including when
    // destination aliases the receiver. The pooled buffer is never retained.
    private static void Combine(Utf8StringStorage strings, void* destination, void* receiver, ReadOnlySpan<byte> numeric, bool reverse)
    {
        ReadOnlySpan<byte> original = strings.AsBytes(receiver);
        int size = checked(original.Length + numeric.Length);
        byte[]? rented = null;
        Span<byte> buffer = size <= 256 ? stackalloc byte[size] : (rented = ArrayPool<byte>.Shared.Rent(size)).AsSpan(0, size);
        try
        {
            if (reverse) { numeric.CopyTo(buffer); original.CopyTo(buffer[numeric.Length..]); }
            else { original.CopyTo(buffer); numeric.CopyTo(buffer[original.Length..]); }
            strings.Assign(destination, buffer);
        }
        finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented); }
    }

    internal static int FormatBool(bool value, Span<byte> output)
    {
        ReadOnlySpan<byte> text = value ? "true"u8 : "false"u8;
        text.CopyTo(output);
        return text.Length;
    }

    internal static int FormatInt64(long value, Span<byte> output) => Format(value, output, default);
    internal static int FormatUInt64(ulong value, Span<byte> output) => Format(value, output, default);
    internal static int FormatFloat(float value, Span<byte> output) => FormatFloating(value, output);
    internal static int FormatDouble(double value, Span<byte> output) => FormatFloating(value, output);

    private static int FormatFloating<T>(T value, Span<byte> output) where T : ISpanFormattable
    {
        Span<char> chars = stackalloc char[64];
        if (!value.TryFormat(chars, out int count, "G6", CultureInfo.InvariantCulture))
            throw new InvalidOperationException("Numeric formatting failed.");
        ReadOnlySpan<char> text = chars[..count];
        // MSVC's default iostream formatting uses lowercase inf/nan and e, with
        // at least two exponent digits (unlike .NET's three-digit exponent).
        if (text.SequenceEqual("Infinity")) return CopyAscii("inf", output);
        if (text.SequenceEqual("-Infinity")) return CopyAscii("-inf", output);
        if (text.SequenceEqual("NaN")) return CopyAscii("nan", output);
        int written = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == 'E')
            {
                output[written++] = (byte)'e';
                if (++i < text.Length && (text[i] == '+' || text[i] == '-')) output[written++] = (byte)text[i++];
                while (i + 2 < text.Length && text[i] == '0') i++;
                for (; i < text.Length; i++) output[written++] = (byte)text[i];
                break;
            }
            output[written++] = (byte)c;
        }
        return written;
    }

    private static int Format<T>(T value, Span<byte> output, ReadOnlySpan<char> format) where T : ISpanFormattable
    {
        Span<char> chars = stackalloc char[64];
        if (!value.TryFormat(chars, out int count, format, CultureInfo.InvariantCulture))
            throw new InvalidOperationException("Numeric formatting failed.");
        return CopyAscii(chars[..count], output);
    }

    private static int CopyAscii(ReadOnlySpan<char> input, Span<byte> output)
    {
        for (int i = 0; i < input.Length; i++) output[i] = (byte)input[i];
        return input.Length;
    }
}
