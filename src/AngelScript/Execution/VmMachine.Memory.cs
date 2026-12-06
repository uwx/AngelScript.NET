using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.Compilation;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    private void FreeListBuffer(nint value)
    {
        nuint* allocation = (nuint*)value - 1;
        nuint size = *allocation + (nuint)sizeof(nuint);
        NativeMemory.Free(allocation);
        State.Image.Heap.Allocations.Freed(size);
    }

    [VmOpcode("ALLOC")]
    private void HandleALLOC(VmOpcode op, VmState s)
    {
            {
                int typeId = VmState.Read<int>((void*)s.OperandPointer);
                var type = s.Image.DenseTypes[typeId] ?? throw new InvalidDataException("Invalid allocated type.");
                int constructor = checked((int)s.Code[s.Pc + 3]);
                if ((type.Image.Flags & 0x200000u) != 0)
                {
                    if (CheckRequests()) return;
                    if ((type.Image.Flags & 4u) != 0 && DeferForAutomaticSweep(1)) return;
                    var target = s.Image.DenseFunctions[constructor] ?? throw new InvalidDataException("Invalid script constructor.");
                    nint instance = s.Image.Heap.AllocateScriptObject(type, s.Image.Image.Abi.ObjectHeaderSize);
                    nint address = VmState.Read<nint>(s.StackPointer + target.Image.ArgumentSpace);
                    if (address != 0) VmState.Write((void*)address, instance);
                    s.Push64(unchecked((ulong)(nuint)instance));
                    s.Pc += 4;
                    Enter(target);
                    return;
                }
                bool stringValue = strings != null && type.Image.Name == "string" && type.Image.Namespace.Length == 0;
                nint value = stringValue ? s.Image.Heap.AllocateValue(type) : s.Image.Heap.AllocatePod(type);
                if (constructor != 0)
                {
                    s.Push64(unchecked((ulong)(nuint)value));
                    InvokeHost(s.Image.DenseFunctions[constructor] ?? throw new InvalidDataException("Invalid value constructor."));
                }
                nint destination = unchecked((nint)s.Pop64());
                if (s.Status != VmRunStatus.Running)
                {
                    s.Image.Heap.FreePod(value);
                    if (destination != 0) VmState.Write((void*)destination, (nint)0);
                }
                else if (destination != 0) VmState.Write((void*)destination, value);
                s.Pc += 4;
                if (s.Status == VmRunStatus.Running) CheckRequests();
                return;
            }
    }

    [VmOpcode("FREE")]
    private void HandleFREE(VmOpcode op, VmState s)
    {
            {
                nint value = s.Load<nint>(s.A);
                if (value != 0)
                {
                    int typeId = VmState.Read<int>((void*)s.OperandPointer);
                    var type = s.Image.DenseTypes[typeId] ?? throw new InvalidDataException("Invalid freed type.");
                    if ((type.Image.Flags & 0x02000000u) != 0)
                    {
                        FreeListBuffer(value);
                        s.Store(s.A, (nint)0);
                        s.Pc += 3;
                        return;
                    }
                    if (type.Image.Name == "array" && type.Image.Namespace.Length == 0)
                    {
                        BeginArrayRelease(value);
                        s.Store(s.A, (nint)0);
                        s.Pc += 3;
                        return;
                    }
                    if (type.Image.Category == 4 || type.Image.Id == -2)
                        ReleaseFunctionReference(value);
                    else if ((type.Image.Flags & 0x200000u) != 0)
                    {
                        ReleaseScriptObject(value, (nint)s.Local(s.A));
                        s.Pc += 3;
                        return;
                    }
                    else if ((type.Image.Flags & 0x40001u) != 0x40001u)
                    {
                        if (type.Image.Name == "string" && type.Image.Namespace.Length == 0 && strings != null)
                            strings.Destroy((void*)value);
                        else if ((type.Image.Flags & 0xau) != 0xau || type.Image.Behaviours[5] >= 0)
                            throw new InvalidDataException($"Destruction dispatch is not available for {type.Image.Name}.");
                        s.Image.Heap.FreePod(value);
                    }
                    s.Store(s.A, (nint)0);
                }
                s.Pc += 3; return;
            }
    }

    [VmOpcode("REFCPY")]
    private void HandleREFCPY(VmOpcode op, VmState s)
    {
            {
                void* destination = (void*)(nuint)s.Pop64();
                nint source = VmState.Read<nint>(s.StackPointer);
                AssignObjectReference(destination, source, s.OperandPointer);
                s.Pc += 3; return;
            }
    }

    [VmOpcode("RefCpyV")]
    private void HandleRefCpyV(VmOpcode op, VmState s)
    {
                AssignObjectReference(s.Local(s.A), VmState.Read<nint>(s.StackPointer), s.OperandPointer);
                s.Pc += 3; return;
    }

    [VmOpcode("Cast")]
    private void HandleCast(VmOpcode op, VmState s)
    {
            {
                nint address = unchecked((nint)s.Pop64());
                nint value = address == 0 ? 0 : VmState.Read<nint>((void*)address);
                if (value != 0 && IsScriptAssignable(s.Image.Heap.ScriptType(value), (int)(s.Operand & ~0x60000000u)))
                {
                    s.ObjectTypeId = 0;
                    s.ObjectRegister = value;
                    s.Image.Heap.AddReference(value);
                }
                s.Pc += 2; return;
            }
    }

    [VmOpcode("LOADOBJ")]
    private void HandleLOADOBJ(VmOpcode op, VmState s)
    {
                s.ObjectRegister = s.Load<nint>(s.A);
                s.ObjectTypeId = s.ObjectRegister != 0 && s.Image.Heap.TryGetDelegate(s.ObjectRegister, out _, out _) ? -2 : 0;
                s.Store(s.A, (nint)0);
                ++s.Pc; return;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("STOREOBJ")]
    private int HandleSTOREOBJ(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.ObjectRegister);
                s.ObjectRegister = 0;
                s.ObjectTypeId = 0;
                return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("TYPEID")]
    private int HandleTYPEID(VmOpcode op, VmState s, int pc)
    {
 s.Push32(s.ArgOperand(pc)); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("OBJTYPE")]
    private int HandleOBJTYPE(VmOpcode op, VmState s, int pc)
    {
 s.Push64(unchecked((ulong)(nuint)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("FuncPtr")]
    private int HandleFuncPtr(VmOpcode op, VmState s, int pc)
    {
                s.Push64(unchecked((ulong)(nuint)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PopPtr")]
    private int HandlePopPtr(VmOpcode op, VmState s, int pc)
    {
 s.StackPointer += 2; return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshC4")]
    private int HandlePshC4(VmOpcode op, VmState s, int pc)
    {
 s.Push32(s.ArgOperand(pc)); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ClrVPtr")]
    private int HandleClrVPtr(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), 0UL); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PSF")]
    private int HandlePSF(VmOpcode op, VmState s, int pc)
    {
 s.Push64((ulong)(nuint)s.Local(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshVPtr")]
    private int HandlePshVPtr(VmOpcode op, VmState s, int pc)
    {
 s.Push64(s.Load<ulong>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshGPtr")]
    private int HandlePshGPtr(VmOpcode op, VmState s, int pc)
    {
 s.Push64(VmState.Read<ulong>((void*)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshG4")]
    private int HandlePshG4(VmOpcode op, VmState s, int pc)
    {
 s.Push32(VmState.Read<uint>((void*)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PGA")]
    private int HandlePGA(VmOpcode op, VmState s, int pc)
    {
 s.Push64(unchecked((ulong)(nuint)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshNull")]
    private int HandlePshNull(VmOpcode op, VmState s, int pc)
    {
 s.Push64(0); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshRPtr")]
    private int HandlePshRPtr(VmOpcode op, VmState s, int pc)
    {
 s.Push64(s.ValueRegister); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PopRPtr")]
    private int HandlePopRPtr(VmOpcode op, VmState s, int pc)
    {
 s.ValueRegister = s.Pop64(); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SwapPtr")]
    private int HandleSwapPtr(VmOpcode op, VmState s, int pc)
    {
            {
                ulong first = VmState.Read<ulong>(s.StackPointer);
                VmState.Write(s.StackPointer, VmState.Read<ulong>(s.StackPointer + 2));
                VmState.Write(s.StackPointer + 2, first); return pc + 1;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CmpPtr")]
    private int HandleCmpPtr(VmOpcode op, VmState s, int pc)
    {
                s.Low32 = unchecked((uint)CompareValues(s.Load<ulong>(s.ArgA(pc)), s.Load<ulong>(s.ArgB(pc)))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("COPY")]
    private int HandleCOPY(VmOpcode op, VmState s, int pc)
    {
            {
                ulong destination = s.Pop64(), source = VmState.Read<ulong>(s.StackPointer);
                if (destination == 0 || source == 0) { s.Fail("Null pointer access"); return pc; }
                NativeMemory.Copy((void*)(nuint)source, (void*)(nuint)destination, (nuint)s.ArgU0(pc) * 4);
                VmState.Write(s.StackPointer, destination); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("LDG")]
    private int HandleLDG(VmOpcode op, VmState s, int pc)
    {
 s.ValueRegister = unchecked((ulong)(nuint)s.ArgOperandPointer(pc)); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("LDV")]
    private int HandleLDV(VmOpcode op, VmState s, int pc)
    {
 s.ValueRegister = (ulong)(nuint)s.Local(s.ArgA(pc)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("LoadVObjR")]
    private int HandleLoadVObjR(VmOpcode op, VmState s, int pc)
    {
                s.ValueRegister = unchecked((ulong)(nuint)s.Local(s.ArgA(pc)) + (ulong)(long)s.ArgB(pc)); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("LoadRObjR")]
    private int HandleLoadRObjR(VmOpcode op, VmState s, int pc)
    {
            {
                ulong pointer = s.Load<ulong>(s.ArgA(pc));
                if (pointer == 0) { s.Fail("Null pointer access"); return pc; }
                s.ValueRegister = unchecked(pointer + (ulong)(long)s.ArgB(pc)); return pc + 3;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("LoadThisR")]
    private int HandleLoadThisR(VmOpcode op, VmState s, int pc)
    {
            {
                ulong pointer = VmState.Read<ulong>(s.FramePointer);
                if (pointer == 0) { s.Fail("Null pointer access"); return pc; }
                s.ValueRegister = unchecked(pointer + (ulong)(long)s.ArgA(pc)); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("LdGRdR4")]
    private int HandleLdGRdR4(VmOpcode op, VmState s, int pc)
    {
                s.ValueRegister = unchecked((ulong)(nuint)s.ArgOperandPointer(pc));
                s.Store(s.ArgA(pc), VmState.Read<uint>((void*)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("VAR")]
    private int HandleVAR(VmOpcode op, VmState s, int pc)
    {
 s.Push64(unchecked((ulong)(long)s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("GETREF")]
    private int HandleGETREF(VmOpcode op, VmState s, int pc)
    {
            {
                uint* slot = s.StackPointer + s.ArgU0(pc);
                int offset = unchecked((int)VmState.Read<ulong>(slot));
                VmState.Write(slot, (nuint)(s.FramePointer - offset)); return pc + 1;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("GETOBJREF")]
    private int HandleGETOBJREF(VmOpcode op, VmState s, int pc)
    {
            {
                uint* slot = s.StackPointer + s.ArgU0(pc);
                int offset = unchecked((int)VmState.Read<ulong>(slot));
                VmState.Write(slot, VmState.Read<ulong>(s.FramePointer - offset)); return pc + 1;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("GETOBJ")]
    private int HandleGETOBJ(VmOpcode op, VmState s, int pc)
    {
            {
                uint* slot = s.StackPointer + s.ArgU0(pc);
                int offset = unchecked((int)VmState.Read<ulong>(slot));
                uint* variable = s.FramePointer - offset;
                VmState.Write(slot, VmState.Read<ulong>(variable));
                VmState.Write(variable, 0UL); return pc + 1;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("RDSPtr")]
    private int HandleRDSPtr(VmOpcode op, VmState s, int pc)
    {
            {
                ulong pointer = VmState.Read<ulong>(s.StackPointer);
                if (pointer == 0) { s.Fail("Null pointer access"); return pc; }
                VmState.Write(s.StackPointer, VmState.Read<ulong>((void*)(nuint)pointer)); return pc + 1;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CHKREF")]
    private int HandleCHKREF(VmOpcode op, VmState s, int pc)
    {
                if (VmState.Read<ulong>(s.StackPointer) == 0) { s.Fail("Null pointer access"); return pc; }
                return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ChkRefS")]
    private int HandleChkRefS(VmOpcode op, VmState s, int pc)
    {
                if (VmState.Read<ulong>((void*)(nuint)VmState.Read<ulong>(s.StackPointer)) == 0) { s.Fail("Null pointer access"); return pc; }
                return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ChkNullV")]
    private int HandleChkNullV(VmOpcode op, VmState s, int pc)
    {
                if (s.Load<ulong>(s.ArgA(pc)) == 0) { s.Fail("Null pointer access"); return pc; }
                return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ChkNullS")]
    private int HandleChkNullS(VmOpcode op, VmState s, int pc)
    {
                if (VmState.Read<ulong>(s.StackPointer + s.ArgU0(pc)) == 0) { s.Fail("Null pointer access"); return pc; }
                return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("INCi8")]
    [VmOpcode("DECi8")]
    private int HandleINCi8(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked((byte)(VmState.Read<byte>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi8 ? 1 : -1)))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("INCi16")]
    [VmOpcode("DECi16")]
    private int HandleINCi16(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked((ushort)(VmState.Read<ushort>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi16 ? 1 : -1)))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("INCi")]
    [VmOpcode("DECi")]
    private int HandleINCi(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked(VmState.Read<uint>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi ? 1u : uint.MaxValue))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("INCi64")]
    [VmOpcode("DECi64")]
    private int HandleINCi64(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked(VmState.Read<ulong>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi64 ? 1UL : ulong.MaxValue))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("INCf")]
    [VmOpcode("DECf")]
    private int HandleINCf(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)(nuint)s.ValueRegister, VmState.Read<float>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCf ? 1f : -1f)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("INCd")]
    [VmOpcode("DECd")]
    private int HandleINCd(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)(nuint)s.ValueRegister, VmState.Read<double>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCd ? 1d : -1d)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("WRTV1")]
    private int HandleWRTV1(VmOpcode op, VmState s, int pc)
    {
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<byte>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDSi")]
    private int HandleADDSi(VmOpcode op, VmState s, int pc)
    {
            {
                ulong pointer = VmState.Read<ulong>(s.StackPointer);
                if (pointer == 0) { s.Fail("Null pointer access"); return pc; }
                VmState.Write(s.StackPointer, unchecked(pointer + (ulong)(long)s.ArgA(pc))); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("WRTV2")]
    private int HandleWRTV2(VmOpcode op, VmState s, int pc)
    {
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<ushort>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("WRTV4")]
    private int HandleWRTV4(VmOpcode op, VmState s, int pc)
    {
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<uint>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("WRTV8")]
    private int HandleWRTV8(VmOpcode op, VmState s, int pc)
    {
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<ulong>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("RDR1")]
    private int HandleRDR1(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (uint)VmState.Read<byte>((void*)(nuint)s.ValueRegister)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("RDR2")]
    private int HandleRDR2(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (uint)VmState.Read<ushort>((void*)(nuint)s.ValueRegister)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("RDR4")]
    private int HandleRDR4(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), VmState.Read<uint>((void*)(nuint)s.ValueRegister)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("RDR8")]
    private int HandleRDR8(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), VmState.Read<ulong>((void*)(nuint)s.ValueRegister)); return pc + 1;
    }

    [VmOpcode("JMPP")]
    private void HandleJMPP(VmOpcode op, VmState s)
    {
        uint index = s.Load<uint>(s.A);
        foreach (var table in s.Function.Image.Code!.JumpTables)
        {
            if (table.Position != (uint)s.Pc) continue;
            if (index >= table.Count) throw new InvalidDataException("Jump table index is out of bounds.");
            s.Pc += 1 + checked((int)index * 2);
            return;
        }
        throw new InvalidDataException("Missing jump table metadata.");
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JLowZ")]
    private int HandleJLowZ(VmOpcode op, VmState s, int pc)
    {
        return Branch(s, pc, s.Low8 == 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("JLowNZ")]
    private int HandleJLowNZ(VmOpcode op, VmState s, int pc)
    {
        return Branch(s, pc, s.Low8 != 0);
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ClrHi")]
    private int HandleClrHi(VmOpcode op, VmState s, int pc)
    {
 s.Low32 = s.Low8; return pc + 1;
    }

    [VmOpcode("AllocMem")]
    private void HandleAllocMem(VmOpcode op, VmState s)
    {
            {
                nuint length = s.Operand == 0 ? (nuint)1 : s.Operand;
                void* allocation = NativeMemory.AllocZeroed(checked(length + (nuint)sizeof(nuint)));
                if (allocation == null) throw new OutOfMemoryException("Out of memory");
                *(nuint*)allocation = length;
                s.Image.Heap.Allocations.Allocated(length + (nuint)sizeof(nuint));
                void* buffer = (nuint*)allocation + 1;
                s.Store(s.A, (nint)buffer);
                s.Pc += 2; return;
            }
    }

    [VmOpcode("SetListSize")]
    [VmOpcode("SetListType")]
    private void HandleSetListSize(VmOpcode op, VmState s)
    {
            {
                byte* buffer = (byte*)s.Load<nint>(s.A);
                VmState.Write(buffer + s.Operand, s.Code[s.Pc + 2]);
                s.Pc += 3; return;
            }
    }

    [VmOpcode("PshListElmnt")]
    private void HandlePshListElmnt(VmOpcode op, VmState s)
    {
            {
                byte* buffer = (byte*)s.Load<nint>(s.A);
                s.Push64((ulong)(nuint)(buffer + s.Operand));
                s.Pc += 2; return;
            }
    }

    [VmOpcode("JitEntry")]
    private void HandleJitEntry(VmOpcode op, VmState s)
    {
 s.Pc += 3; return;
    }

}
