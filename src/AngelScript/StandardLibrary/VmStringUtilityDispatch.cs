using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;

namespace AngelScript.StandardLibrary;

// The bridge hashes the add-on number and GetDeclaration(true, true, false).
internal static unsafe class VmStringUtilityDispatch
{
    private enum Operation { FormatInt, FormatUInt, FormatFloat, ParseInt, ParseUInt, ParseFloat }
    private static readonly Dictionary<ulong, Operation> operations = CreateOperations();

    private static Dictionary<ulong, Operation> CreateOperations()
    {
        var result = new Dictionary<ulong, Operation>();
        Add("string formatInt(int64, const string&in = \"\", uint = 0)", Operation.FormatInt);
        Add("string formatUInt(uint64, const string&in = \"\", uint = 0)", Operation.FormatUInt);
        Add("string formatFloat(double, const string&in = \"\", uint = 0, uint = 0)", Operation.FormatFloat);
        Add("int64 parseInt(const string&in, uint = 10, uint&out = 0)", Operation.ParseInt);
        Add("uint64 parseUInt(const string&in, uint = 10, uint&out = 0)", Operation.ParseUInt);
        Add("double parseFloat(const string&in, uint&out = 0)", Operation.ParseFloat);
        return result;

        void Add(string declaration, Operation operation)
        {
            ulong hash = 14695981039346656037UL;
            foreach (byte value in Encoding.UTF8.GetBytes("asnet-addon-v1/1/" + declaration))
                hash = unchecked((hash ^ value) * 1099511628211UL);
            result.Add(hash, operation);
        }
    }

    internal static bool Supports(ulong id) => operations.ContainsKey(id);

    internal static void Invoke(VmState state, LinkedFunction function, Utf8StringStorage strings)
    {
        if (function.Image.System is not { Kind: 3 } system || !operations.TryGetValue(system.Id, out var operation))
            throw new InvalidOperationException($"Unsupported standard library operation: {function.Image.Declaration}.");

        uint* args = state.StackPointer;
        if (operation is Operation.FormatInt or Operation.FormatUInt or Operation.FormatFloat)
        {
            void* destination = (void*)VmState.Read<nuint>(args);
            uint* parameters = args + 2;
            void* options = (void*)VmState.Read<nuint>(parameters + 2);
            if (destination == null || options == null) throw new InvalidOperationException("Null pointer access");
            ReadOnlySpan<byte> optionBytes = strings.AsBytes(options);
            uint width = parameters[4];
            byte[] result = operation switch
            {
                Operation.FormatInt => VmStringUtilities.FormatInt(VmState.Read<long>(parameters), optionBytes, width),
                Operation.FormatUInt => VmStringUtilities.FormatUInt(VmState.Read<ulong>(parameters), optionBytes, width),
                _ => VmStringUtilities.FormatFloat(VmState.Read<double>(parameters), optionBytes, width, parameters[5])
            };
            int slotSize = 0;
            int typeId = function.Image.ReturnType.Id & ~0x60000000;
            foreach (var type in state.Image.Image.Types)
                if (type.Id == typeId) { slotSize = type.Size; break; }
            if (slotSize < sizeof(nint)) throw new InvalidOperationException("Invalid string slot size.");
            Utf8StringStorage.Initialize(destination, slotSize);
            strings.Assign(destination, result);
            return;
        }

        void* input = (void*)VmState.Read<nuint>(args);
        if (input == null) throw new InvalidOperationException("Null pointer access");
        ReadOnlySpan<byte> bytes = strings.AsBytes(input);
        uint count;
        uint* countAddress;
        switch (operation)
        {
            case Operation.ParseInt:
                state.ValueRegister = unchecked((ulong)VmStringUtilities.ParseInt(bytes, args[2], out count));
                countAddress = (uint*)VmState.Read<nuint>(args + 3);
                break;
            case Operation.ParseUInt:
                state.ValueRegister = VmStringUtilities.ParseUInt(bytes, args[2], out count);
                countAddress = (uint*)VmState.Read<nuint>(args + 3);
                break;
            default:
                state.ValueRegister = unchecked((ulong)BitConverter.DoubleToInt64Bits(VmStringUtilities.ParseFloat(bytes, out count)));
                countAddress = (uint*)VmState.Read<nuint>(args + 2);
                break;
        }
        if (countAddress != null) VmState.Write(countAddress, count);
    }
}
