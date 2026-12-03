using System.Runtime.CompilerServices;
using AngelScript.Compilation;

namespace AngelScript.Execution;

internal enum VmRunStatus { Prepared, Running, Suspended, Finished, Aborted, Exception }
internal enum VmExit { Continue, Stop }

// Register values use AngelScript's DWORD convention. Code, frames and values
// live in nonmoving unmanaged storage; no native AngelScript execution occurs.
internal sealed unsafe class VmState
{
    internal readonly LinkedImage Image;
    internal readonly VmMachine Machine;
    internal readonly VmStack Stack;
    private LinkedFunction function;
    // Code is derived from function but is read by every operand accessor.
    // Keeping it in a field avoids two dependent loads (Function -> Code) on
    // every A/B/C/Instruction access, which dominates scalar opcode cost.
    internal uint* Code;
    internal LinkedFunction Function
    {
        get => function;
        set { function = value; Code = (uint*)value.Code; }
    }
    internal uint* FramePointer;
    internal uint* StackPointer;
    internal int SegmentIndex;
    internal int Pc;
    internal ulong ValueRegister;
    internal nint ObjectRegister;
    internal int ObjectTypeId;
    internal VmRunStatus Status;
    internal string? ExceptionDescription;
    internal Exception? HostException;

    internal VmState(VmMachine machine, LinkedImage image, VmStack stack, LinkedFunction function)
    {
        Machine = machine;
        Image = image;
        Stack = stack;
        Function = function;
        SegmentIndex = -1;
        Status = VmRunStatus.Prepared;
    }
    internal uint Instruction => Code[Pc];
    internal short A => unchecked((short)(Instruction >> 16));
    internal short B => unchecked((short)Code[Pc + 1]);
    internal short C => unchecked((short)(Code[Pc + 1] >> 16));
    internal ushort U0 => unchecked((ushort)(Instruction >> 16));
    internal ushort U1 => unchecked((ushort)Code[Pc + 1]);
    internal uint Operand => Code[Pc + 1];
    internal ulong Operand64 => Read<ulong>(Code + Pc + 1);
    internal nint OperandPointer => Read<nint>(Code + Pc + 1);

    // A 32-bit or 8-bit write must preserve the upper half of ValueRegister to
    // match the native register semantics. Writing through a typed reference
    // lets the JIT emit a single store instead of load-mask-or-store.
    internal uint Low32
    {
        get => unchecked((uint)ValueRegister);
        set => Unsafe.As<ulong, uint>(ref ValueRegister) = value;
    }
    internal byte Low8
    {
        get => unchecked((byte)ValueRegister);
        set => Unsafe.As<ulong, byte>(ref ValueRegister) = value;
    }
    internal uint* Local(short offset) => FramePointer - offset;
    internal T Load<T>(short offset) where T : unmanaged => Read<T>(Local(offset));
    internal void Store<T>(short offset, T value) where T : unmanaged => Write(Local(offset), value);
    internal static T Read<T>(void* address) where T : unmanaged => Unsafe.ReadUnaligned<T>(address);
    internal static void Write<T>(void* address, T value) where T : unmanaged => Unsafe.WriteUnaligned(address, value);

    internal void Push32(uint value) { --StackPointer; *StackPointer = value; }
    internal void Push64(ulong value) { StackPointer -= 2; Write(StackPointer, value); }
    internal uint Pop32() { uint value = *StackPointer; ++StackPointer; return value; }
    internal ulong Pop64() { ulong value = Read<ulong>(StackPointer); StackPointer += 2; return value; }
    internal void Fail(string description) { ExceptionDescription = description; Status = VmRunStatus.Exception; }
}
