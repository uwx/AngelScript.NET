using System.Runtime.CompilerServices;
using AngelScript.Compilation;
using AngelScript.StandardLibrary;

namespace AngelScript.Execution;

// Layout is built once per linked system function. References address the
// original stable VM cell; they are never copied through temporary boxes.
internal sealed class VmHostCallLayout
{
    internal readonly ImageParameter[] Parameters;
    internal readonly int[] Offsets;
    internal readonly int[] ValueSizes;
    internal readonly int ReturnValueSize;
    internal readonly int ReceiverSize;
    internal readonly bool[] StringParameters;
    internal readonly bool StringReturn;

    internal VmHostCallLayout(ImageFunction function, ModuleImage image)
    {
        Parameters = function.Parameters;
        Offsets = new int[Parameters.Length];
        ValueSizes = new int[Parameters.Length];
        StringParameters = new bool[Parameters.Length];
        static bool IsString(int id, ModuleImage image)
        {
            if ((id & 0x40000000) != 0) return false;
            int bare = id & ~0x60000000;
            foreach (var type in image.Types)
                if (type.Id == bare) return type.Name == "string" && type.Namespace.Length == 0 && type.Size >= IntPtr.Size;
            return false;
        }
        StringReturn = IsString(function.ReturnType.Id, image);
        if (function.HasThis)
            foreach (var valueType in image.Types)
                if (valueType.Id == function.ObjectType) { ReceiverSize = valueType.Size; break; }
        if ((function.ReturnType.Id & 0x1c000000) != 0)
        {
            int bare = function.ReturnType.Id & ~0x60000000;
            foreach (var valueType in image.Types)
                if (valueType.Id == bare) { ReturnValueSize = valueType.Size; break; }
        }
        int offset = (function.HasThis ? 2 : 0) + (function.ReturnOnStack ? 2 : 0);
        for (int i = 0; i < Parameters.Length; ++i)
        {
            var parameter = Parameters[i];
            Offsets[i] = offset;
            StringParameters[i] = IsString(parameter.Type.Id, image) && (parameter.Type.Flags & 32) == 0;
            int id = parameter.Type.Id;
            ImageType? valueType = null;
            if (id > 11)
            {
                int bare = id & ~0x60000000;
                foreach (var candidate in image.Types)
                    if (candidate.Id == bare) { valueType = candidate; ValueSizes[i] = candidate.Size; break; }
            }
            bool reference = (parameter.Modifiers & 3) != 0 || (parameter.Type.Flags & 1) != 0;
            bool objectValue = valueType != null && valueType.Category != 2;
            offset += ((parameter.Type.Flags & 32) != 0 ? 1 : 0) +
                (reference || objectValue || id is -1 or 5 or 9 or 11 ? 2 : 1);
        }
    }
}

internal readonly unsafe struct VmHostBinding(
    delegate* managed<ref VmHostCall, void> invoke, object? target, RuntimeTypeHandle[]? valueTypes = null,
    RuntimeTypeHandle returnValueType = default, RuntimeTypeHandle receiverValueType = default,
    Utf8StringStorage? strings = null)
{
    internal readonly delegate* managed<ref VmHostCall, void> Invoke = invoke;
    internal readonly object? Target = target;
    internal readonly RuntimeTypeHandle[]? ValueTypes = valueTypes;
    internal readonly RuntimeTypeHandle ReturnValueType = returnValueType;
    internal readonly RuntimeTypeHandle ReceiverValueType = receiverValueType;
    internal readonly Utf8StringStorage? Strings = strings;
}

// A plain struct (not ref struct) so the public HostCall view can hold a ref
// to it; it still only ever lives on the dispatching frame.
internal unsafe struct VmHostCall
{
    private readonly VmState state;
    private readonly VmMachine owner;
    private readonly LinkedFunction function;
    private readonly VmHostCallLayout layout;
    private readonly uint* arguments;
    private readonly RuntimeTypeHandle[]? valueTypes;
    private readonly RuntimeTypeHandle returnValueType;
    private readonly RuntimeTypeHandle receiverValueType;
    private readonly Utf8StringStorage? strings;
    private bool stringReturnConstructed;
    internal object? Target { get; }

    internal VmHostCall(VmMachine owner, VmState state, LinkedFunction function, VmHostBinding binding)
    {
        this.state = state;
        this.owner = owner;
        this.function = function;
        layout = function.HostLayout ?? throw new InvalidOperationException("The function is not a host binding.");
        arguments = state.StackPointer;
        valueTypes = binding.ValueTypes;
        returnValueType = binding.ReturnValueType;
        receiverValueType = binding.ReceiverValueType;
        strings = binding.Strings;
        stringReturnConstructed = false;
        Target = binding.Target;
    }

    internal T GetArgument<T>(int index) where T : unmanaged
    {
        void* address = ArgumentAddress<T>(index);
        if (typeof(T) == typeof(bool))
        {
            bool value = VmState.Read<byte>(address) != 0;
            return Unsafe.As<bool, T>(ref value);
        }
        return VmState.Read<T>(address);
    }

    internal string GetStringArgument(int index)
    {
        if ((uint)index >= (uint)layout.Parameters.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (!layout.StringParameters[index]) throw new InvalidOperationException("The host argument type does not match the script declaration.");
        void* slot = (void*)VmState.Read<nuint>(arguments + layout.Offsets[index]);
        return (strings ?? throw new InvalidOperationException("The string service is not available.")).GetString(slot);
    }

    internal void SetStringReturn(string value)
    {
        if (!layout.StringReturn || !function.Image.ReturnOnStack || (function.Image.ReturnType.Flags & 1) != 0)
            throw new InvalidOperationException("The host return type does not match the script declaration.");
        void* slot = (void*)VmState.Read<nuint>(arguments + (function.Image.HasThis ? 2 : 0));
        Utf8StringStorage storage = strings ?? throw new InvalidOperationException("The string service is not available.");
        ArgumentNullException.ThrowIfNull(value);
        if (!stringReturnConstructed)
        {
            if (slot == null) throw new InvalidOperationException("Null pointer access");
            Utf8StringStorage.Initialize(slot, layout.ReturnValueSize);
            stringReturnConstructed = true;
        }
        storage.AssignString(slot, value);
    }

    internal int GetRuntimeTypeId(int index)
    {
        if ((uint)index >= (uint)layout.Parameters.Length || (layout.Parameters[index].Type.Flags & 32) == 0)
            throw new InvalidOperationException("The argument is not a dynamic type.");
        return unchecked((int)arguments[layout.Offsets[index] + 2]);
    }

    internal ref T GetReceiver<T>() where T : unmanaged
    {
        if (!function.Image.HasThis || !receiverValueType.Equals(typeof(T).TypeHandle) || layout.ReceiverSize != Unsafe.SizeOf<T>())
            throw new InvalidOperationException("The host receiver type does not match the script declaration.");
        void* receiver = (void*)VmState.Read<nuint>(arguments);
        if (receiver == null) throw new InvalidOperationException("Null pointer access");
        return ref Unsafe.AsRef<T>(receiver);
    }

    internal ref T GetArgumentReference<T>(int index) where T : unmanaged
    {
        if ((uint)index >= (uint)layout.Parameters.Length || (layout.Parameters[index].Modifiers & 3) == 0)
            throw new InvalidOperationException("The argument is not a reference.");
        return ref Unsafe.AsRef<T>(ArgumentAddress<T>(index));
    }

    internal void SetReturnValue<T>(in T value) where T : unmanaged
    {
        if ((function.Image.ReturnType.Flags & 1) != 0)
            throw new InvalidOperationException("The host return type does not match the script declaration.");
        int type = PrimitiveType<T>();
        if (type >= 0)
        {
            if (type != function.Image.ReturnType.Id || function.Image.ReturnFlags != 0)
                throw new InvalidOperationException("The host return type does not match the script declaration.");
            if (type == 1)
                state.Low32 = Unsafe.As<T, bool>(ref Unsafe.AsRef(in value)) ? state.Image.Image.Abi.BoolTrue : 0;
            else
                Unsafe.WriteUnaligned(ref Unsafe.As<ulong, byte>(ref state.ValueRegister), value);
            return;
        }
        if (!function.Image.ReturnOnStack || (function.Image.ReturnType.Id & 0x40000000) != 0 ||
            !returnValueType.Equals(typeof(T).TypeHandle) || layout.ReturnValueSize != Unsafe.SizeOf<T>())
            throw new InvalidOperationException("The host return type does not match the script declaration.");
        void* destination = (void*)VmState.Read<nuint>(arguments + (function.Image.HasThis ? 2 : 0));
        VmState.Write(destination, value);
    }

    internal void SetReturnReference<T>(ref T value) where T : unmanaged
    {
        int type = PrimitiveType<T>();
        if ((function.Image.ReturnType.Flags & 1) == 0 || (function.Image.ReturnType.Id & 0x40000000) != 0 ||
            (type >= 0 ? type != function.Image.ReturnType.Id :
                !returnValueType.Equals(typeof(T).TypeHandle) || layout.ReturnValueSize != Unsafe.SizeOf<T>()))
            throw new InvalidOperationException("The host reference return type does not match the script declaration.");
        fixed (T* pointer = &value)
        {
            if (!owner.ContainsLiveAddress((nuint)pointer, (nuint)Unsafe.SizeOf<T>()))
                throw new InvalidOperationException("A host reference return must point into live VM-owned storage.");
            state.ValueRegister = (ulong)(nuint)pointer;
        }
    }

    private void* ArgumentAddress<T>(int index) where T : unmanaged
    {
        if ((uint)index >= (uint)layout.Parameters.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        var parameter = layout.Parameters[index];
        int type = PrimitiveType<T>();
        if ((parameter.Type.Flags & 32) != 0)
        {
            if (type < 0 || type != GetRuntimeTypeId(index))
                throw new InvalidOperationException("The host argument type does not match the script declaration.");
            return (void*)VmState.Read<nuint>(arguments + layout.Offsets[index]);
        }
        bool objectValue = (parameter.Type.Id & 0x1c000000) != 0;
        if (type >= 0 ? type != parameter.Type.Id :
            !objectValue || (parameter.Type.Id & 0x40000000) != 0 || valueTypes == null || (uint)index >= (uint)valueTypes.Length ||
            !valueTypes[index].Equals(typeof(T).TypeHandle) || layout.ValueSizes[index] != Unsafe.SizeOf<T>())
            throw new InvalidOperationException("The host argument type does not match the script declaration.");
        uint* slot = arguments + layout.Offsets[index];
        return (parameter.Modifiers & 3) != 0 || objectValue ? (void*)VmState.Read<nuint>(slot) : slot;
    }

    private static int PrimitiveType<T>() where T : unmanaged
    {
        if (typeof(T) == typeof(bool)) return 1;
        if (typeof(T) == typeof(sbyte)) return 2;
        if (typeof(T) == typeof(short)) return 3;
        if (typeof(T) == typeof(int)) return 4;
        if (typeof(T) == typeof(long) || typeof(T) == typeof(nint)) return 5;
        if (typeof(T) == typeof(byte)) return 6;
        if (typeof(T) == typeof(ushort) || typeof(T) == typeof(char)) return 7;
        if (typeof(T) == typeof(uint)) return 8;
        if (typeof(T) == typeof(ulong) || typeof(T) == typeof(nuint)) return 9;
        if (typeof(T) == typeof(float)) return 10;
        if (typeof(T) == typeof(double)) return 11;
        return -1;
    }
}
