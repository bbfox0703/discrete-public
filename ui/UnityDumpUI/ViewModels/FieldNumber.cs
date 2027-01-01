// FieldNumber — how a captured field's number compares with one the user typed.
//
// A System.Single is captured as the double it widens to (1.1f reads
// 1.100000023841858), while a typed 1.1 is the double nearest to 1.1. The two
// meet only once the typed number is rounded to float as well.

using System;

namespace UnityDumpUI.ViewModels;

internal static class FieldNumber
{
    internal static bool IsSingle(string fieldType) => fieldType == "System.Single";

    /// <summary><paramref name="x"/> as a field of <paramref name="fieldType"/> holds it. Put
    /// both sides of a comparison through this. A number that no float can stand for stays as
    /// it is: rounded to infinity or to zero it would meet fields it is not equal to.</summary>
    internal static double As(string fieldType, double x)
    {
        if (!IsSingle(fieldType)) return x;
        float f = (float)x;
        return float.IsFinite(f) && (f != 0 || x == 0) ? f : x;
    }

    /// <summary>Did the value move from <paramref name="from"/> to <paramref name="to"/> by
    /// <paramref name="delta"/>? Each end of a float move carries its own rounding error, which
    /// grows with that end and not with the move, so the tolerance does too. No move at all
    /// answers to a delta of zero alone. The limit itself is no match: from 2^23 on it is a whole
    /// step, and floats hold every integer there exactly. A game that adds a large delta to a
    /// small value rounds the delta too, so its own float addition counts as well.</summary>
    internal static bool MovedBy(string fieldType, double from, double to, double delta)
    {
        double moved = to - from;
        if (!IsSingle(fieldType) || moved == 0 || delta == 0) return moved == delta;
        return Math.Abs(moved - delta) < RoundingOf(from) + RoundingOf(to)
            || (float)(from + (float)delta) == (float)to;
    }

    /// <summary>The most a number can have moved when it was rounded to the float
    /// <paramref name="x"/>: half the distance to the next one.</summary>
    private static double RoundingOf(double x)
    {
        float f = MathF.Abs((float)x);
        float next = MathF.BitIncrement(f);
        return float.IsFinite(next) ? ((double)next - f) / 2 : ((double)f - MathF.BitDecrement(f)) / 2;
    }
}
