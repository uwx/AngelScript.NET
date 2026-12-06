using System.Runtime.CompilerServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;

namespace AngelScript.StandardLibrary;

// IDs are FNV-1a of the bridge's canonical add-on declaration, not native addresses.
internal static unsafe class VmStringOperations
{
    private enum Operation { Construct, CopyConstruct, Destruct, Assign, AddAssign, Add, Index, Length, Equals, Compare, Empty, Resize, Substring, FindFirst, FindLast, FindFirstOf, FindFirstNotOf, FindLastOf, FindLastNotOf, Insert, Erase, RegexFind }
    private static readonly Dictionary<ulong, Operation> operations = CreateOperations();

    private static Dictionary<ulong, Operation> CreateOperations()
    {
        var result = new Dictionary<ulong, Operation>();
        void Add(string declaration, Operation operation) => result.Add(Identity(declaration), operation);
        Add("string::string()", Operation.Construct);
        Add("string::string(const string&in)", Operation.CopyConstruct);
        Add("string::~string()", Operation.Destruct);
        Add("string& string::opAssign(const string&in)", Operation.Assign);
        Add("string& string::opAddAssign(const string&in)", Operation.AddAssign);
        Add("string string::opAdd(const string&in) const", Operation.Add);
        Add("uint8& string::opIndex(uint)", Operation.Index);
        Add("const uint8& string::opIndex(uint) const", Operation.Index);
        Add("uint string::length() const", Operation.Length);
        Add("bool string::opEquals(const string&in) const", Operation.Equals);
        Add("int string::opCmp(const string&in) const", Operation.Compare);
        Add("bool string::isEmpty() const", Operation.Empty);
        Add("void string::resize(uint)", Operation.Resize);
        Add("string string::substr(uint = 0, int = -1) const", Operation.Substring);
        Add("int string::findFirst(const string&in, uint = 0) const", Operation.FindFirst);
        Add("int string::findLast(const string&in, int = -1) const", Operation.FindLast);
        Add("int string::findFirstOf(const string&in, uint = 0) const", Operation.FindFirstOf);
        Add("int string::findFirstNotOf(const string&in, uint = 0) const", Operation.FindFirstNotOf);
        Add("int string::findLastOf(const string&in, int = -1) const", Operation.FindLastOf);
        Add("int string::findLastNotOf(const string&in, int = -1) const", Operation.FindLastNotOf);
        Add("void string::insert(uint, const string&in)", Operation.Insert);
        Add("void string::erase(uint, int = -1)", Operation.Erase);
        Add("int string::regexFind(const string&in, uint = 0, uint&out = void) const", Operation.RegexFind);
        return result;
    }

    private static ulong Identity(string declaration)
    {
        ulong hash = 14695981039346656037UL;
        foreach (byte value in Encoding.UTF8.GetBytes("asnet-addon-v1/1/" + declaration))
            hash = unchecked((hash ^ value) * 1099511628211UL);
        return hash;
    }

    internal static bool Supports(ulong id) => operations.ContainsKey(id) || VmStringNumericOperations.Supports(id) || VmStringUtilityDispatch.Supports(id) || VmStringVariadic.Supports(id);

    // receiverSize is the declared size of the string slot, resolved once per
    // function by the caller; scanning the image's type table per call is linear.
    internal static void Invoke(VmState state, LinkedFunction function, Utf8StringStorage strings, int receiverSize)
    {
        if (function.Image.System is not { Kind: 3 } system)
            throw new InvalidOperationException($"Invalid standard library operation: {function.Image.Declaration}.");
        if (VmStringVariadic.Supports(system.Id))
        {
            VmStringVariadic.Invoke(state, function, strings);
            return;
        }
        if (VmStringUtilityDispatch.Supports(system.Id))
        {
            VmStringUtilityDispatch.Invoke(state, function, strings);
            return;
        }
        if (!operations.TryGetValue(system.Id, out var operation))
        {
            VmStringNumericOperations.Invoke(state, function, strings, receiverSize);
            return;
        }
        uint* args = state.StackPointer;
        void* receiver = (void*)VmState.Read<nuint>(args);
        if (receiver == null) throw new InvalidOperationException("Null pointer access");
        int slotSize = receiverSize;
        if (slotSize < sizeof(nint)) throw new InvalidOperationException("Invalid string slot size.");
        uint* parameters = args + 2 + (function.Image.ReturnOnStack ? 2 : 0);
        void* other = null;
        switch (operation)
        {
            case Operation.Construct:
                Utf8StringStorage.Initialize(receiver, slotSize);
                break;
            case Operation.CopyConstruct:
                other = (void*)VmState.Read<nuint>(parameters);
                Utf8StringStorage.Initialize(receiver, slotSize);
                strings.Copy(receiver, other);
                break;
            case Operation.Destruct:
                strings.Destroy(receiver);
                break;
            case Operation.Assign:
                strings.Copy(receiver, (void*)VmState.Read<nuint>(parameters));
                state.ValueRegister = (ulong)(nuint)receiver;
                break;
            case Operation.AddAssign:
                strings.Concatenate(receiver, receiver, (void*)VmState.Read<nuint>(parameters));
                state.ValueRegister = (ulong)(nuint)receiver;
                break;
            case Operation.Add:
                other = (void*)VmState.Read<nuint>(args + 2);
                Utf8StringStorage.Initialize(other, slotSize);
                strings.Concatenate(other, receiver, (void*)VmState.Read<nuint>(parameters));
                break;
            case Operation.Index:
                state.ValueRegister = (ulong)(nuint)Unsafe.AsPointer(ref strings.At(receiver, *parameters));
                break;
            case Operation.Length:
                state.Low32 = (uint)strings.Length(receiver);
                break;
            case Operation.Empty:
                state.Low8 = (byte)(strings.Length(receiver) == 0 ? state.Image.Image.Abi.BoolTrue : 0);
                break;
            case Operation.Equals:
                state.Low8 = (byte)(strings.Compare(receiver, (void*)VmState.Read<nuint>(parameters)) == 0 ? state.Image.Image.Abi.BoolTrue : 0);
                break;
            case Operation.Compare:
                state.Low32 = unchecked((uint)strings.Compare(receiver, (void*)VmState.Read<nuint>(parameters)));
                break;
            case Operation.Resize:
                strings.Resize(receiver, *parameters);
                break;
            case Operation.Substring:
                other = (void*)VmState.Read<nuint>(args + 2);
                Utf8StringStorage.Initialize(other, slotSize);
                strings.Substring(other, receiver, parameters[0], unchecked((int)parameters[1]));
                break;
            case Operation.FindFirst:
            case Operation.FindLast:
            case Operation.FindFirstOf:
            case Operation.FindFirstNotOf:
            case Operation.FindLastOf:
            case Operation.FindLastNotOf:
                other = (void*)VmState.Read<nuint>(parameters);
                uint start = parameters[2];
                int found = operation switch
                {
                    Operation.FindFirst => strings.FindFirst(receiver, other, start),
                    Operation.FindLast => strings.FindLast(receiver, other, unchecked((int)start)),
                    Operation.FindFirstOf => strings.FindFirstOf(receiver, other, start),
                    Operation.FindFirstNotOf => strings.FindFirstOf(receiver, other, start, true),
                    Operation.FindLastOf => strings.FindLastOf(receiver, other, start),
                    _ => strings.FindLastOf(receiver, other, start, true)
                };
                state.Low32 = unchecked((uint)found);
                break;
            case Operation.Insert:
                strings.Insert(receiver, parameters[0], (void*)VmState.Read<nuint>(parameters + 1));
                break;
            case Operation.Erase:
                strings.Erase(receiver, parameters[0], unchecked((int)parameters[1]));
                break;
            case Operation.RegexFind:
                other = (void*)VmState.Read<nuint>(parameters);
                int position = strings.RegexFind(receiver, other, parameters[2], out uint length);
                void* lengthAddress = (void*)VmState.Read<nuint>(parameters + 3);
                if (lengthAddress != null) VmState.Write(lengthAddress, length);
                state.Low32 = unchecked((uint)position);
                break;
        }
    }
}
