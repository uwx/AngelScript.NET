using System.Runtime.CompilerServices;
using AngelScript.Compilation;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SetV1")]
    [VmOpcode("SetV2")]
    private int HandleSetV1(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.ArgOperand(pc)); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SetV8")]
    private int HandleSetV8(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.ArgOperand64(pc)); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyVtoV4")]
    private int HandleCpyVtoV4(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.Load<uint>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyVtoV8")]
    private int HandleCpyVtoV8(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.Load<ulong>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyVtoR8")]
    private int HandleCpyVtoR8(VmOpcode op, VmState s, int pc)
    {
                s.ValueRegister = s.Load<ulong>(s.ArgA(pc)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyRtoV8")]
    private int HandleCpyRtoV8(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.ValueRegister); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyVtoG4")]
    private int HandleCpyVtoG4(VmOpcode op, VmState s, int pc)
    {
                VmState.Write((void*)s.ArgOperandPointer(pc), s.Load<uint>(s.ArgA(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CpyGtoV4")]
    private int HandleCpyGtoV4(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), VmState.Read<uint>((void*)s.ArgOperandPointer(pc))); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshV8")]
    private int HandlePshV8(VmOpcode op, VmState s, int pc)
    {
                s.Push64(s.Load<ulong>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("PshC8")]
    private int HandlePshC8(VmOpcode op, VmState s, int pc)
    {
                s.Push64(s.ArgOperand64(pc)); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("NOT")]
    private int HandleNOT(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), s.Load<byte>(s.ArgA(pc)) == 0 ? s.Image.Image.Abi.BoolTrue : 0u); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("NEGi")]
    private int HandleNEGi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(0u - s.Load<uint>(s.ArgA(pc)))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("NEGf")]
    private int HandleNEGf(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), -s.Load<float>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("NEGd")]
    private int HandleNEGd(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), -s.Load<double>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("NEGi64")]
    private int HandleNEGi64(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(0UL - s.Load<ulong>(s.ArgA(pc)))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("BNOT")]
    private int HandleBNOT(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), ~s.Load<uint>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("BNOT64")]
    private int HandleBNOT64(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), ~s.Load<ulong>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("DecVi")]
    private int HandleDecVi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(s.Load<uint>(s.ArgA(pc)) - 1)); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("BAND")]
    [VmOpcode("BOR")]
    [VmOpcode("BXOR")]
    [VmOpcode("BSLL")]
    [VmOpcode("BSRL")]
    [VmOpcode("BSRA")]
    private int HandleBAND(VmOpcode op, VmState s, int pc)
    {
            {
                uint left = s.Load<uint>(s.ArgB(pc)), right = s.Load<uint>(s.ArgC(pc));
                uint value = op switch { VmOpcode.BAND => left & right, VmOpcode.BOR => left | right,
                    VmOpcode.BXOR => left ^ right, VmOpcode.BSLL => left << (int)right,
                    VmOpcode.BSRL => left >> (int)right, _ => unchecked((uint)(unchecked((int)left) >> (int)right)) };
                s.Store(s.ArgA(pc), value); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDi64")]
    [VmOpcode("SUBi64")]
    [VmOpcode("MULi64")]
    [VmOpcode("DIVi64")]
    [VmOpcode("MODi64")]
    [VmOpcode("DIVu64")]
    [VmOpcode("MODu64")]
    [VmOpcode("BAND64")]
    [VmOpcode("BOR64")]
    [VmOpcode("BXOR64")]
    [VmOpcode("BSLL64")]
    [VmOpcode("BSRL64")]
    [VmOpcode("BSRA64")]
    private int HandleADDi64(VmOpcode op, VmState s, int pc)
    {
            {
                ulong left = s.Load<ulong>(s.ArgB(pc));
                ulong right = op is VmOpcode.BSLL64 or VmOpcode.BSRL64 or VmOpcode.BSRA64
                    ? s.Load<uint>(s.ArgC(pc)) : s.Load<ulong>(s.ArgC(pc));
                if (op is VmOpcode.DIVi64 or VmOpcode.MODi64 or VmOpcode.DIVu64 or VmOpcode.MODu64)
                {
                    if (right == 0) { s.Fail("Divide by zero"); return pc; }
                    if (op is VmOpcode.DIVi64 or VmOpcode.MODi64 && left == 0x8000000000000000UL && right == ulong.MaxValue)
                    { s.Fail("Overflow in integer division"); return pc; }
                }
                ulong value = op switch
                {
                    VmOpcode.ADDi64 => unchecked(left + right), VmOpcode.SUBi64 => unchecked(left - right),
                    VmOpcode.MULi64 => unchecked(left * right),
                    VmOpcode.DIVi64 => unchecked((ulong)(unchecked((long)left) / unchecked((long)right))),
                    VmOpcode.MODi64 => unchecked((ulong)(unchecked((long)left) % unchecked((long)right))),
                    VmOpcode.DIVu64 => left / right, VmOpcode.MODu64 => left % right,
                    VmOpcode.BAND64 => left & right, VmOpcode.BOR64 => left | right, VmOpcode.BXOR64 => left ^ right,
                    VmOpcode.BSLL64 => left << (int)right, VmOpcode.BSRL64 => left >> (int)right,
                    _ => unchecked((ulong)(unchecked((long)left) >> (int)right)),
                };
                s.Store(s.ArgA(pc), value); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("TZ")]
    [VmOpcode("TNZ")]
    [VmOpcode("TS")]
    [VmOpcode("TNS")]
    [VmOpcode("TP")]
    [VmOpcode("TNP")]
    private int HandleTZ(VmOpcode op, VmState s, int pc)
    {
            {
                int value = unchecked((int)s.Low32);
                bool result = op switch { VmOpcode.TZ => value == 0, VmOpcode.TNZ => value != 0,
                    VmOpcode.TS => value < 0, VmOpcode.TNS => value >= 0,
                    VmOpcode.TP => value > 0, _ => value <= 0 };
                s.ValueRegister = result ? s.Image.Image.Abi.BoolTrue : 0UL; return pc + 1;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CMPu")]
    [VmOpcode("CMPf")]
    [VmOpcode("CMPd")]
    [VmOpcode("CMPi64")]
    [VmOpcode("CMPu64")]
    private int HandleCMPu(VmOpcode op, VmState s, int pc)
    {
            {
                int result = op switch
                {
                    VmOpcode.CMPu => CompareValues(s.Load<uint>(s.ArgA(pc)), s.Load<uint>(s.ArgB(pc))),
                    VmOpcode.CMPf => CompareFloat(s.Load<float>(s.ArgA(pc)), s.Load<float>(s.ArgB(pc))),
                    VmOpcode.CMPd => CompareFloat(s.Load<double>(s.ArgA(pc)), s.Load<double>(s.ArgB(pc))),
                    VmOpcode.CMPi64 => CompareValues(s.Load<long>(s.ArgA(pc)), s.Load<long>(s.ArgB(pc))),
                    _ => CompareValues(s.Load<ulong>(s.ArgA(pc)), s.Load<ulong>(s.ArgB(pc))),
                };
                s.Low32 = unchecked((uint)result); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CMPIu")]
    private int HandleCMPIu(VmOpcode op, VmState s, int pc)
    {
                s.Low32 = unchecked((uint)CompareValues(s.Load<uint>(s.ArgA(pc)), s.ArgOperand(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("CMPIf")]
    private int HandleCMPIf(VmOpcode op, VmState s, int pc)
    {
                s.Low32 = unchecked((uint)CompareFloat(s.Load<float>(s.ArgA(pc)), BitConverter.Int32BitsToSingle(unchecked((int)s.ArgOperand(pc))))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("SUBi")]
    [VmOpcode("MULi")]
    [VmOpcode("DIVi")]
    [VmOpcode("MODi")]
    [VmOpcode("DIVu")]
    [VmOpcode("MODu")]
    private int HandleSUBi(VmOpcode op, VmState s, int pc)
    {
            {
                uint left = s.Load<uint>(s.ArgB(pc)), right = s.Load<uint>(s.ArgC(pc));
                if (op is VmOpcode.DIVi or VmOpcode.MODi or VmOpcode.DIVu or VmOpcode.MODu)
                {
                    if (right == 0) { s.Fail("Divide by zero"); return pc; }
                    if (op is VmOpcode.DIVi or VmOpcode.MODi && left == 0x80000000 && right == uint.MaxValue)
                    { s.Fail("Overflow in integer division"); return pc; }
                }
                uint value = op switch
                {
                    VmOpcode.SUBi => unchecked(left - right), VmOpcode.MULi => unchecked(left * right),
                    VmOpcode.DIVi => unchecked((uint)(unchecked((int)left) / unchecked((int)right))),
                    VmOpcode.MODi => unchecked((uint)(unchecked((int)left) % unchecked((int)right))),
                    VmOpcode.DIVu => left / right, _ => left % right,
                };
                s.Store(s.ArgA(pc), value); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("MULIi")]
    private int HandleMULIi(VmOpcode op, VmState s, int pc)
    {
                s.Store(s.ArgA(pc), unchecked(s.Load<uint>(s.ArgB(pc)) * s.Code[pc + 2])); return pc + 3;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDf")]
    [VmOpcode("SUBf")]
    [VmOpcode("MULf")]
    [VmOpcode("DIVf")]
    [VmOpcode("MODf")]
    private int HandleADDf(VmOpcode op, VmState s, int pc)
    {
            {
                float left = s.Load<float>(s.ArgB(pc)), right = s.Load<float>(s.ArgC(pc));
                if (op is VmOpcode.DIVf or VmOpcode.MODf && right == 0) { s.Fail("Divide by zero"); return pc; }
                float value = op switch { VmOpcode.ADDf => left + right, VmOpcode.SUBf => left - right,
                    VmOpcode.MULf => left * right, VmOpcode.DIVf => left / right, _ => left % right };
                s.Store(s.ArgA(pc), value); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDd")]
    [VmOpcode("SUBd")]
    [VmOpcode("MULd")]
    [VmOpcode("DIVd")]
    [VmOpcode("MODd")]
    private int HandleADDd(VmOpcode op, VmState s, int pc)
    {
            {
                double left = s.Load<double>(s.ArgB(pc)), right = s.Load<double>(s.ArgC(pc));
                if (op is VmOpcode.DIVd or VmOpcode.MODd && right == 0) { s.Fail("Divide by zero"); return pc; }
                double value = op switch { VmOpcode.ADDd => left + right, VmOpcode.SUBd => left - right,
                    VmOpcode.MULd => left * right, VmOpcode.DIVd => left / right, _ => left % right };
                s.Store(s.ArgA(pc), value); return pc + 2;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("ADDIf")]
    [VmOpcode("SUBIf")]
    [VmOpcode("MULIf")]
    private int HandleADDIf(VmOpcode op, VmState s, int pc)
    {
            {
                float left = s.Load<float>(s.ArgB(pc)), right = BitConverter.Int32BitsToSingle(unchecked((int)s.Code[pc + 2]));
                s.Store(s.ArgA(pc), op == VmOpcode.ADDIf ? left + right : op == VmOpcode.SUBIf ? left - right : left * right);
                return pc + 3;
            }
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("iTOf")]
    private int HandleiTOf(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (float)s.Load<int>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("uTOf")]
    private int HandleuTOf(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (float)s.Load<uint>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("fTOi")]
    [VmOpcode("fTOu")]
    private int HandlefTOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), NativeInt32(s.Load<float>(s.ArgA(pc)))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("sbTOi")]
    private int HandlesbTOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (int)s.Load<sbyte>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("swTOi")]
    private int HandleswTOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (int)s.Load<short>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("ubTOi")]
    private int HandleubTOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (uint)s.Load<byte>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("uwTOi")]
    private int HandleuwTOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (uint)s.Load<ushort>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("iTOb")]
    private int HandleiTOb(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (uint)(byte)s.Load<uint>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("iTOw")]
    private int HandleiTOw(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (uint)(ushort)s.Load<uint>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("dTOi")]
    [VmOpcode("dTOu")]
    private int HandledTOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), NativeInt32(s.Load<double>(s.ArgB(pc)))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("dTOf")]
    private int HandledTOf(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (float)s.Load<double>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("iTOd")]
    private int HandleiTOd(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (double)s.Load<int>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar]
    [VmOpcode("uTOd")]
    private int HandleuTOd(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (double)s.Load<uint>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("fTOd")]
    private int HandlefTOd(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (double)s.Load<float>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("i64TOi")]
    private int Handlei64TOi(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), unchecked((uint)s.Load<ulong>(s.ArgB(pc)))); return pc + 2;
    }

    [VmScalar]
    [VmOpcode("uTOi64")]
    private int HandleuTOi64(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (ulong)s.Load<uint>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("iTOi64")]
    private int HandleiTOi64(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (long)s.Load<int>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("fTOi64")]
    [VmOpcode("fTOu64")]
    private int HandlefTOi64(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), NativeInt64(s.Load<float>(s.ArgB(pc)))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("dTOi64")]
    [VmOpcode("dTOu64")]
    private int HandledTOi64(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), NativeInt64(s.Load<double>(s.ArgA(pc)))); return pc + 1;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("i64TOf")]
    private int Handlei64TOf(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (float)s.Load<long>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar]
    [VmOpcode("u64TOf")]
    private int Handleu64TOf(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (float)s.Load<ulong>(s.ArgB(pc))); return pc + 2;
    }

    [VmScalar, MethodImpl(MethodImplOptions.AggressiveInlining)]
    [VmOpcode("i64TOd")]
    private int Handlei64TOd(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (double)s.Load<long>(s.ArgA(pc))); return pc + 1;
    }

    [VmScalar]
    [VmOpcode("u64TOd")]
    private int Handleu64TOd(VmOpcode op, VmState s, int pc)
    {
 s.Store(s.ArgA(pc), (double)s.Load<ulong>(s.ArgA(pc))); return pc + 1;
    }

    [VmOpcode("POWi")]
    [VmOpcode("POWu")]
    [VmOpcode("POWi64")]
    [VmOpcode("POWu64")]
    private void HandlePOWi(VmOpcode op, VmState s)
    {
                ExecuteIntegerPower(op); return;
    }

    [VmOpcode("POWf")]
    private void HandlePOWf(VmOpcode op, VmState s)
    {
            {
                float result = MathF.Pow(s.Load<float>(s.B), s.Load<float>(s.C));
                s.Store(s.A, result);
                if (float.IsInfinity(result)) s.Fail("Overflow in exponent operation"); else s.Pc += 2;
                return;
            }
    }

    [VmOpcode("POWd")]
    [VmOpcode("POWdi")]
    private void HandlePOWd(VmOpcode op, VmState s)
    {
            {
                double exponent = op == VmOpcode.POWdi ? s.Load<int>(s.C) : s.Load<double>(s.C);
                double result = Math.Pow(s.Load<double>(s.B), exponent);
                s.Store(s.A, result);
                if (double.IsInfinity(result)) s.Fail("Overflow in exponent operation"); else s.Pc += 2;
                return;
            }
    }


    private static int CompareValues<T>(T left, T right) where T : unmanaged, IComparable<T> => left.CompareTo(right);
    // Native comparisons deliberately classify unordered NaN as greater.
    private static int CompareFloat(double left, double right) => left == right ? 0 : left < right ? -1 : 1;
    // MSVC x64's truncating conversions produce the signed minimum for NaN
    // and out-of-range inputs; CLR unchecked casts instead saturate.
    private static int NativeInt32(double value) =>
        double.IsNaN(value) || value >= 2147483648d || value < -2147483648d ? int.MinValue : (int)value;
    private static long NativeInt64(double value) =>
        double.IsNaN(value) || value >= 9223372036854775808d || value < -9223372036854775808d ? long.MinValue : (long)value;
}
