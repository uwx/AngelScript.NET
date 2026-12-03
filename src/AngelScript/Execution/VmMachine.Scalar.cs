using AngelScript.Compilation;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    [VmOpcode("SetV1")]
    [VmOpcode("SetV2")]
    private void HandleSetV1(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.Operand); s.Pc += 2; return;
    }

    [VmOpcode("SetV8")]
    private void HandleSetV8(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.Operand64); s.Pc += 3; return;
    }

    [VmOpcode("CpyVtoV4")]
    private void HandleCpyVtoV4(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.Load<uint>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("CpyVtoV8")]
    private void HandleCpyVtoV8(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.Load<ulong>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("CpyVtoR8")]
    private void HandleCpyVtoR8(VmOpcode op)
    {
        var s = State;
                s.ValueRegister = s.Load<ulong>(s.A); ++s.Pc; return;
    }

    [VmOpcode("CpyRtoV8")]
    private void HandleCpyRtoV8(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.ValueRegister); ++s.Pc; return;
    }

    [VmOpcode("CpyVtoG4")]
    private void HandleCpyVtoG4(VmOpcode op)
    {
        var s = State;
                VmState.Write((void*)s.OperandPointer, s.Load<uint>(s.A)); s.Pc += 3; return;
    }

    [VmOpcode("CpyGtoV4")]
    private void HandleCpyGtoV4(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, VmState.Read<uint>((void*)s.OperandPointer)); s.Pc += 3; return;
    }

    [VmOpcode("PshV8")]
    private void HandlePshV8(VmOpcode op)
    {
        var s = State;
                s.Push64(s.Load<ulong>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("PshC8")]
    private void HandlePshC8(VmOpcode op)
    {
        var s = State;
                s.Push64(s.Operand64); s.Pc += 3; return;
    }

    [VmOpcode("NOT")]
    private void HandleNOT(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, s.Load<byte>(s.A) == 0 ? s.Image.Image.Abi.BoolTrue : 0u); ++s.Pc; return;
    }

    [VmOpcode("NEGi")]
    private void HandleNEGi(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, unchecked(0u - s.Load<uint>(s.A))); ++s.Pc; return;
    }

    [VmOpcode("NEGf")]
    private void HandleNEGf(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, -s.Load<float>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("NEGd")]
    private void HandleNEGd(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, -s.Load<double>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("NEGi64")]
    private void HandleNEGi64(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, unchecked(0UL - s.Load<ulong>(s.A))); ++s.Pc; return;
    }

    [VmOpcode("BNOT")]
    private void HandleBNOT(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, ~s.Load<uint>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("BNOT64")]
    private void HandleBNOT64(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, ~s.Load<ulong>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("DecVi")]
    private void HandleDecVi(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, unchecked(s.Load<uint>(s.A) - 1)); ++s.Pc; return;
    }

    [VmOpcode("BAND")]
    [VmOpcode("BOR")]
    [VmOpcode("BXOR")]
    [VmOpcode("BSLL")]
    [VmOpcode("BSRL")]
    [VmOpcode("BSRA")]
    private void HandleBAND(VmOpcode op)
    {
        var s = State;
            {
                uint left = s.Load<uint>(s.B), right = s.Load<uint>(s.C);
                uint value = op switch { VmOpcode.BAND => left & right, VmOpcode.BOR => left | right,
                    VmOpcode.BXOR => left ^ right, VmOpcode.BSLL => left << (int)right,
                    VmOpcode.BSRL => left >> (int)right, _ => unchecked((uint)(unchecked((int)left) >> (int)right)) };
                s.Store(s.A, value); s.Pc += 2; return;
            }
    }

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
    private void HandleADDi64(VmOpcode op)
    {
        var s = State;
            {
                ulong left = s.Load<ulong>(s.B);
                ulong right = op is VmOpcode.BSLL64 or VmOpcode.BSRL64 or VmOpcode.BSRA64
                    ? s.Load<uint>(s.C) : s.Load<ulong>(s.C);
                if (op is VmOpcode.DIVi64 or VmOpcode.MODi64 or VmOpcode.DIVu64 or VmOpcode.MODu64)
                {
                    if (right == 0) { s.Fail("Divide by zero"); return; }
                    if (op is VmOpcode.DIVi64 or VmOpcode.MODi64 && left == 0x8000000000000000UL && right == ulong.MaxValue)
                    { s.Fail("Overflow in integer division"); return; }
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
                s.Store(s.A, value); s.Pc += 2; return;
            }
    }

    [VmOpcode("TZ")]
    [VmOpcode("TNZ")]
    [VmOpcode("TS")]
    [VmOpcode("TNS")]
    [VmOpcode("TP")]
    [VmOpcode("TNP")]
    private void HandleTZ(VmOpcode op)
    {
        var s = State;
            {
                int value = unchecked((int)s.Low32);
                bool result = op switch { VmOpcode.TZ => value == 0, VmOpcode.TNZ => value != 0,
                    VmOpcode.TS => value < 0, VmOpcode.TNS => value >= 0,
                    VmOpcode.TP => value > 0, _ => value <= 0 };
                s.ValueRegister = result ? s.Image.Image.Abi.BoolTrue : 0UL; ++s.Pc; return;
            }
    }

    [VmOpcode("CMPu")]
    [VmOpcode("CMPf")]
    [VmOpcode("CMPd")]
    [VmOpcode("CMPi64")]
    [VmOpcode("CMPu64")]
    private void HandleCMPu(VmOpcode op)
    {
        var s = State;
            {
                int result = op switch
                {
                    VmOpcode.CMPu => CompareValues(s.Load<uint>(s.A), s.Load<uint>(s.B)),
                    VmOpcode.CMPf => CompareFloat(s.Load<float>(s.A), s.Load<float>(s.B)),
                    VmOpcode.CMPd => CompareFloat(s.Load<double>(s.A), s.Load<double>(s.B)),
                    VmOpcode.CMPi64 => CompareValues(s.Load<long>(s.A), s.Load<long>(s.B)),
                    _ => CompareValues(s.Load<ulong>(s.A), s.Load<ulong>(s.B)),
                };
                s.Low32 = unchecked((uint)result); s.Pc += 2; return;
            }
    }

    [VmOpcode("CMPIu")]
    private void HandleCMPIu(VmOpcode op)
    {
        var s = State;
                s.Low32 = unchecked((uint)CompareValues(s.Load<uint>(s.A), s.Operand)); s.Pc += 2; return;
    }

    [VmOpcode("CMPIf")]
    private void HandleCMPIf(VmOpcode op)
    {
        var s = State;
                s.Low32 = unchecked((uint)CompareFloat(s.Load<float>(s.A), BitConverter.Int32BitsToSingle(unchecked((int)s.Operand)))); s.Pc += 2; return;
    }

    [VmOpcode("SUBi")]
    [VmOpcode("MULi")]
    [VmOpcode("DIVi")]
    [VmOpcode("MODi")]
    [VmOpcode("DIVu")]
    [VmOpcode("MODu")]
    private void HandleSUBi(VmOpcode op)
    {
        var s = State;
            {
                uint left = s.Load<uint>(s.B), right = s.Load<uint>(s.C);
                if (op is VmOpcode.DIVi or VmOpcode.MODi or VmOpcode.DIVu or VmOpcode.MODu)
                {
                    if (right == 0) { s.Fail("Divide by zero"); return; }
                    if (op is VmOpcode.DIVi or VmOpcode.MODi && left == 0x80000000 && right == uint.MaxValue)
                    { s.Fail("Overflow in integer division"); return; }
                }
                uint value = op switch
                {
                    VmOpcode.SUBi => unchecked(left - right), VmOpcode.MULi => unchecked(left * right),
                    VmOpcode.DIVi => unchecked((uint)(unchecked((int)left) / unchecked((int)right))),
                    VmOpcode.MODi => unchecked((uint)(unchecked((int)left) % unchecked((int)right))),
                    VmOpcode.DIVu => left / right, _ => left % right,
                };
                s.Store(s.A, value); s.Pc += 2; return;
            }
    }

    [VmOpcode("MULIi")]
    private void HandleMULIi(VmOpcode op)
    {
        var s = State;
                s.Store(s.A, unchecked(s.Load<uint>(s.B) * s.Code[s.Pc + 2])); s.Pc += 3; return;
    }

    [VmOpcode("ADDf")]
    [VmOpcode("SUBf")]
    [VmOpcode("MULf")]
    [VmOpcode("DIVf")]
    [VmOpcode("MODf")]
    private void HandleADDf(VmOpcode op)
    {
        var s = State;
            {
                float left = s.Load<float>(s.B), right = s.Load<float>(s.C);
                if (op is VmOpcode.DIVf or VmOpcode.MODf && right == 0) { s.Fail("Divide by zero"); return; }
                float value = op switch { VmOpcode.ADDf => left + right, VmOpcode.SUBf => left - right,
                    VmOpcode.MULf => left * right, VmOpcode.DIVf => left / right, _ => left % right };
                s.Store(s.A, value); s.Pc += 2; return;
            }
    }

    [VmOpcode("ADDd")]
    [VmOpcode("SUBd")]
    [VmOpcode("MULd")]
    [VmOpcode("DIVd")]
    [VmOpcode("MODd")]
    private void HandleADDd(VmOpcode op)
    {
        var s = State;
            {
                double left = s.Load<double>(s.B), right = s.Load<double>(s.C);
                if (op is VmOpcode.DIVd or VmOpcode.MODd && right == 0) { s.Fail("Divide by zero"); return; }
                double value = op switch { VmOpcode.ADDd => left + right, VmOpcode.SUBd => left - right,
                    VmOpcode.MULd => left * right, VmOpcode.DIVd => left / right, _ => left % right };
                s.Store(s.A, value); s.Pc += 2; return;
            }
    }

    [VmOpcode("ADDIf")]
    [VmOpcode("SUBIf")]
    [VmOpcode("MULIf")]
    private void HandleADDIf(VmOpcode op)
    {
        var s = State;
            {
                float left = s.Load<float>(s.B), right = BitConverter.Int32BitsToSingle(unchecked((int)s.Code[s.Pc + 2]));
                s.Store(s.A, op == VmOpcode.ADDIf ? left + right : op == VmOpcode.SUBIf ? left - right : left * right);
                s.Pc += 3; return;
            }
    }

    [VmOpcode("iTOf")]
    private void HandleiTOf(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (float)s.Load<int>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("uTOf")]
    private void HandleuTOf(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (float)s.Load<uint>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("fTOi")]
    [VmOpcode("fTOu")]
    private void HandlefTOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, NativeInt32(s.Load<float>(s.A))); ++s.Pc; return;
    }

    [VmOpcode("sbTOi")]
    private void HandlesbTOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (int)s.Load<sbyte>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("swTOi")]
    private void HandleswTOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (int)s.Load<short>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("ubTOi")]
    private void HandleubTOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (uint)s.Load<byte>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("uwTOi")]
    private void HandleuwTOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (uint)s.Load<ushort>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("iTOb")]
    private void HandleiTOb(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (uint)(byte)s.Load<uint>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("iTOw")]
    private void HandleiTOw(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (uint)(ushort)s.Load<uint>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("dTOi")]
    [VmOpcode("dTOu")]
    private void HandledTOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, NativeInt32(s.Load<double>(s.B))); s.Pc += 2; return;
    }

    [VmOpcode("dTOf")]
    private void HandledTOf(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (float)s.Load<double>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("iTOd")]
    private void HandleiTOd(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (double)s.Load<int>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("uTOd")]
    private void HandleuTOd(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (double)s.Load<uint>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("fTOd")]
    private void HandlefTOd(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (double)s.Load<float>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("i64TOi")]
    private void Handlei64TOi(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, unchecked((uint)s.Load<ulong>(s.B))); s.Pc += 2; return;
    }

    [VmOpcode("uTOi64")]
    private void HandleuTOi64(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (ulong)s.Load<uint>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("iTOi64")]
    private void HandleiTOi64(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (long)s.Load<int>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("fTOi64")]
    [VmOpcode("fTOu64")]
    private void HandlefTOi64(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, NativeInt64(s.Load<float>(s.B))); s.Pc += 2; return;
    }

    [VmOpcode("dTOi64")]
    [VmOpcode("dTOu64")]
    private void HandledTOi64(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, NativeInt64(s.Load<double>(s.A))); ++s.Pc; return;
    }

    [VmOpcode("i64TOf")]
    private void Handlei64TOf(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (float)s.Load<long>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("u64TOf")]
    private void Handleu64TOf(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (float)s.Load<ulong>(s.B)); s.Pc += 2; return;
    }

    [VmOpcode("i64TOd")]
    private void Handlei64TOd(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (double)s.Load<long>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("u64TOd")]
    private void Handleu64TOd(VmOpcode op)
    {
        var s = State;
 s.Store(s.A, (double)s.Load<ulong>(s.A)); ++s.Pc; return;
    }

    [VmOpcode("POWi")]
    [VmOpcode("POWu")]
    [VmOpcode("POWi64")]
    [VmOpcode("POWu64")]
    private void HandlePOWi(VmOpcode op)
    {
        var s = State;
                ExecuteIntegerPower(op); return;
    }

    [VmOpcode("POWf")]
    private void HandlePOWf(VmOpcode op)
    {
        var s = State;
            {
                float result = MathF.Pow(s.Load<float>(s.B), s.Load<float>(s.C));
                s.Store(s.A, result);
                if (float.IsInfinity(result)) s.Fail("Overflow in exponent operation"); else s.Pc += 2;
                return;
            }
    }

    [VmOpcode("POWd")]
    [VmOpcode("POWdi")]
    private void HandlePOWd(VmOpcode op)
    {
        var s = State;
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
