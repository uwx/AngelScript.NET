using AngelScript.Compilation;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    // These limits are the pinned native pow_info table, including its
    // conservative unsigned-64 thresholds. They are not generic CLR limits.
    private static ReadOnlySpan<ushort> Signed32Limits =>
        [0, 0, 46340, 1290, 215, 73, 35, 21, 14, 10, 8, 7, 5, 5, 4, 4, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2];
    private static ReadOnlySpan<ushort> Unsigned32Limits =>
        [0, 0, 65535, 1625, 255, 84, 40, 23, 15, 11, 9, 7, 6, 5, 4, 4, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2];
    private static ReadOnlySpan<uint> Signed64Limits =>
        [0, 0, 2147483647, 1664510, 46340, 5404, 1290, 463, 215, 118, 73, 49, 35, 27, 21, 17, 14, 12, 10, 9, 8, 7, 7, 6, 5, 5, 5, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3, 3, 3, 3];
    private static ReadOnlySpan<ulong> Unsigned64Limits =>
        [0, 0, 3037000499, 2097152, 55108, 6208, 1448, 511, 234, 128, 78, 52, 38, 28, 22, 18, 15, 13, 11, 9, 8, 8, 7, 6, 6, 5, 5, 5, 4, 4, 4, 4, 3, 3, 3, 3, 3, 3, 3, 3];

    private void ExecuteIntegerPower(VmOpcode op)
    {
        var s = State;
        bool wide = op is VmOpcode.POWi64 or VmOpcode.POWu64;
        bool signed = op is VmOpcode.POWi or VmOpcode.POWi64;
        ulong value = wide ? s.Load<ulong>(s.B) : s.Load<uint>(s.B);
        ulong exponent = wide ? s.Load<ulong>(s.C) : s.Load<uint>(s.C);
        long signedValue = wide ? unchecked((long)value) : unchecked((int)value);
        long signedExponent = wide ? unchecked((long)exponent) : unchecked((int)exponent);
        bool overflow = false;
        ulong result;
        if (signed && signedExponent < 0)
        {
            overflow = value == 0;
            result = 0;
        }
        else if (exponent == 0 && value == 0)
        {
            overflow = true;
            result = 0;
        }
        else if (exponent >= (wide ? (signed ? 63UL : 64UL) : (signed ? 31UL : 32UL)))
        {
            if (value == 0) result = 0;
            else if (value == 1) result = 1;
            else if (signed && signedValue == -1) result = (exponent & 1) == 0 ? 1UL : ulong.MaxValue;
            else { overflow = true; result = 0; }
        }
        else
        {
            int e = (int)exponent;
            ulong limit = e < 2 ? 0 : wide
                ? e < 40 ? signed ? Signed64Limits[e] : Unsigned64Limits[e] : 2
                : signed ? Signed32Limits[e] : Unsigned32Limits[e];
            // The native helper performs the absolute-value operation in the
            // signed operand width, including its two's-complement minimum.
            long magnitude = wide ? (signedValue < 0 ? unchecked(-signedValue) : signedValue)
                : (signedValue < 0 ? unchecked(-(int)signedValue) : signedValue);
            overflow = limit != 0 && (signed ? magnitude > (long)limit : value > limit);
            result = 1;
            if (!overflow)
            {
                ulong factor = value;
                while (e != 0)
                {
                    if ((e & 1) != 0) result = unchecked(result * factor);
                    e >>= 1;
                    if (e != 0) factor = unchecked(factor * factor);
                }
            }
            else result = 0;
        }
        if (wide) s.Store(s.A, result); else s.Store(s.A, unchecked((uint)result));
        if (overflow) s.Fail("Overflow in exponent operation"); else s.Pc += 2;
    }
}
