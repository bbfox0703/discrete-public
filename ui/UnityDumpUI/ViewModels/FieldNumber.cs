// FieldNumber — how a captured field's number compares with one the user typed.
//
// A System.Single is captured as the double it widens to (1.1f reads
// 1.100000023841858), while a typed 1.1 is the double nearest to 1.1. The two
// meet only once the typed number is rounded to float as well.

using System;
using System.Globalization;

namespace UnityDumpUI.ViewModels;

internal static class FieldNumber
{
    internal static bool IsSingle(string fieldType) => fieldType == "System.Single";

    internal static bool IsFloating(string fieldType) => fieldType is "System.Single" or "System.Double";

    /// <summary><paramref name="x"/> as a field of <paramref name="fieldType"/> holds it. Put
    /// both sides of a comparison through this. A number that no float can stand for stays as
    /// it is: rounded to infinity or to zero it would meet fields it is not equal to.</summary>
    internal static double As(string fieldType, double x)
    {
        if (!IsSingle(fieldType)) return x;
        float f = (float)x;
        return float.IsFinite(f) && (f != 0 || x == 0) ? f : x;
    }

    /// <summary>The value of an integer field from its text. A double holds them exactly up to
    /// 2^53 alone, and the difference of an Int64 and a UInt64 fits neither type.</summary>
    internal static bool TryInteger(string text, out Int128 value)
        => Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)
           && value >= long.MinValue && value <= ulong.MaxValue;

    /// <summary>Did the value move from <paramref name="from"/> to <paramref name="to"/> by
    /// <paramref name="delta"/>? Each end of a float move carries its own rounding error, which
    /// grows with that end and not with the move, so the tolerance does too. No move at all
    /// answers to a delta of zero alone. The limit itself is no match: from 2^23 on it is a whole
    /// step, and floats hold every integer there exactly. A game that adds a large delta to a
    /// small value rounds the delta too, so its own float addition counts as well.
    /// <para>A System.Double moves the same way, and with it the subtraction here and the typed
    /// delta are rounded too: 10.4 - 10.1 is not 0.3. Between two snapshots it can have moved in
    /// several steps, each rounded, so some more is allowed, as long as it is nothing next to the
    /// delta. Whole doubles are exact.</para></summary>
    internal static bool MovedBy(string fieldType, double from, double to, double delta)
    {
        double moved = to - from;
        if (moved == delta) return true;
        if (moved == 0 || delta == 0) return false;
        if (!IsFloating(fieldType)) return false;
        if (!IsSingle(fieldType))
        {
            if (double.IsInteger(from) && double.IsInteger(to)) return false;
            double off = Math.Abs(moved - delta), ends = DoubleRoundingOf(from) + DoubleRoundingOf(to);
            return off < ends + DoubleRoundingOf(moved) + DoubleRoundingOf(delta)
                || from + delta == to
                || off < Math.Min(StepsAllowed * ends, Math.Abs(delta) * 1e-6);
        }
        return Math.Abs(moved - delta) < RoundingOf(from) + RoundingOf(to)
            || (float)(from + (float)delta) == (float)to;
    }

    private const int StepsAllowed = 16;

    private static double DoubleRoundingOf(double x) => (Math.BitIncrement(Math.Abs(x)) - Math.Abs(x)) / 2;

    /// <summary>The most a number can have moved when it was rounded to the float
    /// <paramref name="x"/>: half the distance to the next one.</summary>
    private static double RoundingOf(double x)
    {
        float f = MathF.Abs((float)x);
        float next = MathF.BitIncrement(f);
        return float.IsFinite(next) ? ((double)next - f) / 2 : ((double)f - MathF.BitDecrement(f)) / 2;
    }
}
