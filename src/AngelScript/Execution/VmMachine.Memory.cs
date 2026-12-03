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
    private void HandleALLOC(VmOpcode op)
    {
        var s = State;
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
    private void HandleFREE(VmOpcode op)
    {
        var s = State;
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
    private void HandleREFCPY(VmOpcode op)
    {
        var s = State;
            {
                void* destination = (void*)(nuint)s.Pop64();
                nint source = VmState.Read<nint>(s.StackPointer);
                AssignObjectReference(destination, source, s.OperandPointer);
                s.Pc += 3; return;
            }
    }

    [VmOpcode("RefCpyV")]
    private void HandleRefCpyV(VmOpcode op)
    {
        var s = State;
                AssignObjectReference(s.Local(s.A), VmState.Read<nint>(s.StackPointer), s.OperandPointer);
                s.Pc += 3; return;
    }

    [VmOpcode("Cast")]
    private void HandleCast(VmOpcode op)
    {
        var s = State;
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
    private void HandleLOADOBJ(VmOpcode op)
    {
        var s = State;
                s.ObjectRegister = s.Load<nint>(s.A);
                s.ObjectTypeId = s.ObjectRegister != 0 && s.Image.Heap.TryGetDelegate(s.ObjectRegister, out _, out _) ? -2 : 0;
                s.Store(s.A, (nint)0);
                ++s.Pc; return;
    }

    [VmOpcode("STOREOBJ")]
    private void HandleSTOREOBJ(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.ObjectRegister);
                s.ObjectRegister = 0;
                s.ObjectTypeId = 0;
                ++s.Pc; return;
    }

    [VmOpcode("TYPEID")]
    private void HandleTYPEID(VmOpcode op)
    {
        var s = State;
 s.Push32(s.Operand); s.Pc += 2; return;
    }

    [VmOpcode("OBJTYPE")]
    private void HandleOBJTYPE(VmOpcode op)
    {
        var s = State;
 s.Push64(unchecked((ulong)(nuint)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("FuncPtr")]
    private void HandleFuncPtr(VmOpcode op)
    {
        var s = State;
                s.Push64(unchecked((ulong)(nuint)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("PopPtr")]
    private void HandlePopPtr(VmOpcode op)
    {
        var s = State;
 s.StackPointer += 2; ++s.Pc; return;
    }

    [VmOpcode("PshC4")]
    private void HandlePshC4(VmOpcode op)
    {
        var s = State;
 s.Push32(s.Operand); s.Pc += 2; return;
    }

    [VmOpcode("ClrVPtr")]
    private void HandleClrVPtr(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, 0UL); ++s.Pc; return;
    }

    [VmOpcode("PSF")]
    private void HandlePSF(VmOpcode op)
    {
        var s = State;
 s.Push64((ulong)(nuint)s.Local(s.A)); ++s.Pc; return;
    }

    [VmOpcode("PshVPtr")]
    private void HandlePshVPtr(VmOpcode op)
    {
        var s = State;
 s.Push64(s.Load<ulong>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("PshGPtr")]
    private void HandlePshGPtr(VmOpcode op)
    {
        var s = State;
 s.Push64(VmState.Read<ulong>((void*)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("PshG4")]
    private void HandlePshG4(VmOpcode op)
    {
        var s = State;
 s.Push32(VmState.Read<uint>((void*)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("PGA")]
    private void HandlePGA(VmOpcode op)
    {
        var s = State;
 s.Push64(unchecked((ulong)(nuint)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("PshNull")]
    private void HandlePshNull(VmOpcode op)
    {
        var s = State;
 s.Push64(0); ++s.Pc; return;
    }

    [VmOpcode("PshRPtr")]
    private void HandlePshRPtr(VmOpcode op)
    {
        var s = State;
 s.Push64(s.ValueRegister); ++s.Pc; return;
    }

    [VmOpcode("PopRPtr")]
    private void HandlePopRPtr(VmOpcode op)
    {
        var s = State;
 s.ValueRegister = s.Pop64(); ++s.Pc; return;
    }

    [VmOpcode("SwapPtr")]
    private void HandleSwapPtr(VmOpcode op)
    {
        var s = State;
            {
                ulong first = VmState.Read<ulong>(s.StackPointer);
                VmState.Write(s.StackPointer, VmState.Read<ulong>(s.StackPointer + 2));
                VmState.Write(s.StackPointer + 2, first); ++s.Pc; return;
            }
    }

    [VmOpcode("CmpPtr")]
    private void HandleCmpPtr(VmOpcode op)
    {
        var s = State;
                s.Low32 = unchecked((uint)CompareValues(s.Load<ulong>(s.A), s.Load<ulong>(s.B))); s.Pc += 2; return;
    }

    [VmOpcode("COPY")]
    private void HandleCOPY(VmOpcode op)
    {
        var s = State;
            {
                ulong destination = s.Pop64(), source = VmState.Read<ulong>(s.StackPointer);
                if (destination == 0 || source == 0) { s.Fail("Null pointer access"); return; }
                NativeMemory.Copy((void*)(nuint)source, (void*)(nuint)destination, (nuint)s.U0 * 4);
                VmState.Write(s.StackPointer, destination); s.Pc += 2; return;
            }
    }

    [VmOpcode("LDG")]
    private void HandleLDG(VmOpcode op)
    {
        var s = State;
 s.ValueRegister = unchecked((ulong)(nuint)s.OperandPointer); s.Pc += 3; return;
    }

    [VmOpcode("LDV")]
    private void HandleLDV(VmOpcode op)
    {
        var s = State;
 s.ValueRegister = (ulong)(nuint)s.Local(s.A); ++s.Pc; return;
    }

    [VmOpcode("LoadVObjR")]
    private void HandleLoadVObjR(VmOpcode op)
    {
        var s = State;
                s.ValueRegister = unchecked((ulong)(nuint)s.Local(s.A) + (ulong)(long)s.B); s.Pc += 3; return;
    }

    [VmOpcode("LoadRObjR")]
    private void HandleLoadRObjR(VmOpcode op)
    {
        var s = State;
            {
                ulong pointer = s.Load<ulong>(s.A);
                if (pointer == 0) { s.Fail("Null pointer access"); return; }
                s.ValueRegister = unchecked(pointer + (ulong)(long)s.B); s.Pc += 3; return;
            }
    }

    [VmOpcode("LoadThisR")]
    private void HandleLoadThisR(VmOpcode op)
    {
        var s = State;
            {
                ulong pointer = VmState.Read<ulong>(s.FramePointer);
                if (pointer == 0) { s.Fail("Null pointer access"); return; }
                s.ValueRegister = unchecked(pointer + (ulong)(long)s.A); s.Pc += 2; return;
            }
    }

    [VmOpcode("LdGRdR4")]
    private void HandleLdGRdR4(VmOpcode op)
    {
        var s = State;
                s.ValueRegister = unchecked((ulong)(nuint)s.OperandPointer);
                s.Store(s.A, VmState.Read<uint>((void*)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("VAR")]
    private void HandleVAR(VmOpcode op)
    {
        var s = State;
 s.Push64(unchecked((ulong)(long)s.A)); ++s.Pc; return;
    }

    [VmOpcode("GETREF")]
    private void HandleGETREF(VmOpcode op)
    {
        var s = State;
            {
                uint* slot = s.StackPointer + s.U0;
                int offset = unchecked((int)VmState.Read<ulong>(slot));
                VmState.Write(slot, (nuint)(s.FramePointer - offset)); ++s.Pc; return;
            }
    }

    [VmOpcode("GETOBJREF")]
    private void HandleGETOBJREF(VmOpcode op)
    {
        var s = State;
            {
                uint* slot = s.StackPointer + s.U0;
                int offset = unchecked((int)VmState.Read<ulong>(slot));
                VmState.Write(slot, VmState.Read<ulong>(s.FramePointer - offset)); ++s.Pc; return;
            }
    }

    [VmOpcode("GETOBJ")]
    private void HandleGETOBJ(VmOpcode op)
    {
        var s = State;
            {
                uint* slot = s.StackPointer + s.U0;
                int offset = unchecked((int)VmState.Read<ulong>(slot));
                uint* variable = s.FramePointer - offset;
                VmState.Write(slot, VmState.Read<ulong>(variable));
                VmState.Write(variable, 0UL); ++s.Pc; return;
            }
    }

    [VmOpcode("RDSPtr")]
    private void HandleRDSPtr(VmOpcode op)
    {
        var s = State;
            {
                ulong pointer = VmState.Read<ulong>(s.StackPointer);
                if (pointer == 0) { s.Fail("Null pointer access"); return; }
                VmState.Write(s.StackPointer, VmState.Read<ulong>((void*)(nuint)pointer)); ++s.Pc; return;
            }
    }

    [VmOpcode("CHKREF")]
    private void HandleCHKREF(VmOpcode op)
    {
        var s = State;
                if (VmState.Read<ulong>(s.StackPointer) == 0) s.Fail("Null pointer access"); else ++s.Pc;
                return;
    }

    [VmOpcode("ChkRefS")]
    private void HandleChkRefS(VmOpcode op)
    {
        var s = State;
                if (VmState.Read<ulong>((void*)(nuint)VmState.Read<ulong>(s.StackPointer)) == 0) s.Fail("Null pointer access"); else ++s.Pc;
                return;
    }

    [VmOpcode("ChkNullV")]
    private void HandleChkNullV(VmOpcode op)
    {
        var s = State;
                if (s.Load<ulong>(s.A) == 0) s.Fail("Null pointer access"); else ++s.Pc;
                return;
    }

    [VmOpcode("ChkNullS")]
    private void HandleChkNullS(VmOpcode op)
    {
        var s = State;
                if (VmState.Read<ulong>(s.StackPointer + s.U0) == 0) s.Fail("Null pointer access"); else ++s.Pc;
                return;
    }

    [VmOpcode("INCi8")]
    [VmOpcode("DECi8")]
    private void HandleINCi8(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked((byte)(VmState.Read<byte>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi8 ? 1 : -1)))); ++s.Pc; return;
    }

    [VmOpcode("INCi16")]
    [VmOpcode("DECi16")]
    private void HandleINCi16(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked((ushort)(VmState.Read<ushort>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi16 ? 1 : -1)))); ++s.Pc; return;
    }

    [VmOpcode("INCi")]
    [VmOpcode("DECi")]
    private void HandleINCi(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked(VmState.Read<uint>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi ? 1u : uint.MaxValue))); ++s.Pc; return;
    }

    [VmOpcode("INCi64")]
    [VmOpcode("DECi64")]
    private void HandleINCi64(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)(nuint)s.ValueRegister, unchecked(VmState.Read<ulong>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCi64 ? 1UL : ulong.MaxValue))); ++s.Pc; return;
    }

    [VmOpcode("INCf")]
    [VmOpcode("DECf")]
    private void HandleINCf(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)(nuint)s.ValueRegister, VmState.Read<float>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCf ? 1f : -1f)); ++s.Pc; return;
    }

    [VmOpcode("INCd")]
    [VmOpcode("DECd")]
    private void HandleINCd(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)(nuint)s.ValueRegister, VmState.Read<double>((void*)(nuint)s.ValueRegister) + (op == VmOpcode.INCd ? 1d : -1d)); ++s.Pc; return;
    }

    [VmOpcode("WRTV1")]
    private void HandleWRTV1(VmOpcode op)
    {
        var s = State;
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<byte>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("ADDSi")]
    private void HandleADDSi(VmOpcode op)
    {
        var s = State;
            {
                ulong pointer = VmState.Read<ulong>(s.StackPointer);
                if (pointer == 0) { s.Fail("Null pointer access"); return; }
                VmState.Write(s.StackPointer, unchecked(pointer + (ulong)(long)s.A)); s.Pc += 2; return;
            }
    }

    [VmOpcode("WRTV2")]
    private void HandleWRTV2(VmOpcode op)
    {
        var s = State;
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<ushort>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("WRTV4")]
    private void HandleWRTV4(VmOpcode op)
    {
        var s = State;
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<uint>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("WRTV8")]
    private void HandleWRTV8(VmOpcode op)
    {
        var s = State;
 VmState.Write((void*)(nuint)s.ValueRegister, s.Load<ulong>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("RDR1")]
    private void HandleRDR1(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (uint)VmState.Read<byte>((void*)(nuint)s.ValueRegister)); ++s.Pc; return;
    }

    [VmOpcode("RDR2")]
    private void HandleRDR2(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (uint)VmState.Read<ushort>((void*)(nuint)s.ValueRegister)); ++s.Pc; return;
    }

    [VmOpcode("RDR4")]
    private void HandleRDR4(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, VmState.Read<uint>((void*)(nuint)s.ValueRegister)); ++s.Pc; return;
    }

    [VmOpcode("RDR8")]
    private void HandleRDR8(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, VmState.Read<ulong>((void*)(nuint)s.ValueRegister)); ++s.Pc; return;
    }

    [VmOpcode("JMPP")]
    private void HandleJMPP(VmOpcode op)
    {
        var s = State;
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

    [VmOpcode("JLowZ")]
    private void HandleJLowZ(VmOpcode op)
    {
        var s = State;
 Branch(s.Low8 == 0); return;
    }

    [VmOpcode("JLowNZ")]
    private void HandleJLowNZ(VmOpcode op)
    {
        var s = State;
 Branch(s.Low8 != 0); return;
    }

    [VmOpcode("ClrHi")]
    private void HandleClrHi(VmOpcode op)
    {
        var s = State;
 s.Low32 = s.Low8; ++s.Pc; return;
    }

    [VmOpcode("AllocMem")]
    private void HandleAllocMem(VmOpcode op)
    {
        var s = State;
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
    private void HandleSetListSize(VmOpcode op)
    {
        var s = State;
            {
                byte* buffer = (byte*)s.Load<nint>(s.A);
                VmState.Write(buffer + s.Operand, s.Code[s.Pc + 2]);
                s.Pc += 3; return;
            }
    }

    [VmOpcode("PshListElmnt")]
    private void HandlePshListElmnt(VmOpcode op)
    {
        var s = State;
            {
                byte* buffer = (byte*)s.Load<nint>(s.A);
                s.Push64((ulong)(nuint)(buffer + s.Operand));
                s.Pc += 2; return;
            }
    }

    [VmOpcode("JitEntry")]
    private void HandleJitEntry(VmOpcode op)
    {
        var s = State;
 s.Pc += 3; return;
    }

}
