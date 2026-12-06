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
    // The dispatcher inlines handlers into one very large method. Profile-guided
    // inlining there rejects callees on blocks the warm-up script never reached,
    // so the operand and frame primitives are forced inline to keep handler code
    // independent of which script ran first. They avoid calling each other: every
    // nested inlinee spends the dispatcher's inlining budget.
    internal uint Instruction { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Code[Pc]; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal byte OpcodeAt(int pc) => (byte)Code[pc];
    internal short A { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((short)(Code[Pc] >> 16)); }
    internal short B { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((short)Code[Pc + 1]); }
    internal short C { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((short)(Code[Pc + 1] >> 16)); }
    internal ushort U0 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((ushort)(Code[Pc] >> 16)); }
    internal ushort U1 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((ushort)Code[Pc + 1]); }
    internal uint Operand { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Code[Pc + 1]; }
    internal ulong Operand64 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Unsafe.ReadUnaligned<ulong>(Code + Pc + 1); }
    internal nint OperandPointer { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Unsafe.ReadUnaligned<nint>(Code + Pc + 1); }

    // The same operands, decoded at an instruction pointer the dispatcher holds
    // in a register instead of VmState.Pc. Flat, like the properties above, so
    // each costs one inlinee.
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal short ArgA(int pc) => unchecked((short)(Code[pc] >> 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal short ArgB(int pc) => unchecked((short)Code[pc + 1]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal short ArgC(int pc) => unchecked((short)(Code[pc + 1] >> 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal ushort ArgU0(int pc) => unchecked((ushort)(Code[pc] >> 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal uint ArgOperand(int pc) => Code[pc + 1];
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal ulong ArgOperand64(int pc) => Unsafe.ReadUnaligned<ulong>(Code + pc + 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] internal nint ArgOperandPointer(int pc) => Unsafe.ReadUnaligned<nint>(Code + pc + 1);

    // A 32-bit or 8-bit write must preserve the upper half of ValueRegister to
    // match the native register semantics. Writing through a typed reference
    // lets the JIT emit a single store instead of load-mask-or-store.
    internal uint Low32
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((uint)ValueRegister);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] set => Unsafe.As<ulong, uint>(ref ValueRegister) = value;
    }
    internal byte Low8
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] get => unchecked((byte)ValueRegister);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] set => Unsafe.As<ulong, byte>(ref ValueRegister) = value;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint* Local(short offset) => FramePointer - offset;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T Load<T>(short offset) where T : unmanaged => Unsafe.ReadUnaligned<T>(FramePointer - offset);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Store<T>(short offset, T value) where T : unmanaged => Unsafe.WriteUnaligned(FramePointer - offset, value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T Read<T>(void* address) where T : unmanaged => Unsafe.ReadUnaligned<T>(address);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write<T>(void* address, T value) where T : unmanaged => Unsafe.WriteUnaligned(address, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Push32(uint value) { --StackPointer; *StackPointer = value; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Push64(ulong value) { StackPointer -= 2; Unsafe.WriteUnaligned(StackPointer, value); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint Pop32() { uint value = *StackPointer; ++StackPointer; return value; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong Pop64() { ulong value = Unsafe.ReadUnaligned<ulong>(StackPointer); StackPointer += 2; return value; }
    internal void Fail(string description) { ExceptionDescription = description; Status = VmRunStatus.Exception; }
}
