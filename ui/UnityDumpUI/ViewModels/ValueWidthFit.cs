// ValueWidthFit.cs — the operands of one scan over several numeric widths, fitted to each.
//
// The user types a number and not a width, so a width that cannot hold it is an answer
// ("nothing of this width matches") and no error of the input.

using System;
using System.Globalization;
using System.Text.Json;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

internal static class ValueWidthFit
{
    private const decimal Tiniest = 0.0000000000000000000000000001m;

    /// <summary>False, with the reason, when the text is no number of any width.</summary>
    public static bool IsNumber(string? text, out string error)
        => ValueScanWireEncoder.TryEncodeNumericArg(ValueScanWireEncoder.AggregateAll, text, out _, out error);

    /// <summary>A number as an argument for <paramref name="type"/>. False when the type has no
    /// such value.</summary>
    public static bool TryExact(string type, string text, out JsonElement value)
    {
        value = default;
        if (!TryRead(text, out decimal exact, out double real)) return false;
        if (!IntegerLimits(type, out decimal min, out decimal max)) return TryEncode(type, real, out value);
        return exact == decimal.Truncate(exact) && exact >= min && exact <= max && TryEncode(type, exact, out value);
    }

    /// <summary>The part of a range that <paramref name="type"/> covers: a bound beyond the type
    /// moves to the type's own limit, a fraction rounds inwards for an integer. False when no
    /// value of the type is in the range.</summary>
    public static bool TryRange(string type, string from, string to, out JsonElement lower, out JsonElement upper)
    {
        lower = upper = default;
        if (!TryRead(from, out decimal lo, out double realLo) || !TryRead(to, out decimal hi, out double realHi)) return false;
        if (IntegerLimits(type, out decimal min, out decimal max))
        {
            lo = Math.Max(decimal.Ceiling(lo), min);
            hi = Math.Min(decimal.Floor(hi), max);
            return lo <= hi && TryEncode(type, lo, out lower) && TryEncode(type, hi, out upper);
        }
        if (type == "float")
        {
            if (float.IsNegativeInfinity((float)realLo)) realLo = float.MinValue;
            if (float.IsPositiveInfinity((float)realHi)) realHi = float.MaxValue;
        }
        return realLo <= realHi && TryEncode(type, realLo, out lower) && TryEncode(type, realHi, out upper);
    }

    private static bool TryEncode(string type, decimal v, out JsonElement e)
        => ValueScanWireEncoder.TryEncodeNumericArg(type,
            v == 0 ? "0" : decimal.Truncate(v).ToString(CultureInfo.InvariantCulture), out e, out _);

    private static bool TryEncode(string type, double v, out JsonElement e)
        => ValueScanWireEncoder.TryEncodeNumericArg(type, v.ToString("R", CultureInfo.InvariantCulture), out e, out _);

    /// <summary>The number twice: a double does not hold every 64-bit integer, and a decimal
    /// not every double. One beyond the decimals stands at their limit, which is beyond every
    /// integer type too.</summary>
    private static bool TryRead(string text, out decimal exact, out double real)
    {
        exact = 0;
        real  = 0;
        if (!ValueScanWireEncoder.TryEncodeNumericArg(
                ValueScanWireEncoder.AggregateAll, text, out JsonElement e, out _)) return false;
        real = e.GetDouble();
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out exact))
        {
            if (exact == 0 && real != 0) exact = real > 0 ? Tiniest : -Tiniest;   // still no whole number
        }
        else if (e.TryGetInt64(out long i))   exact = i;   // written as 0x...
        else if (e.TryGetUInt64(out ulong u)) exact = u;
        else exact = real > 0 ? decimal.MaxValue : decimal.MinValue;
        return true;
    }

    private static bool IntegerLimits(string type, out decimal min, out decimal max)
    {
        (min, max) = type switch
        {
            "int8"   => (sbyte.MinValue, sbyte.MaxValue),
            "uint8"  => (byte.MinValue, byte.MaxValue),
            "int16"  => (short.MinValue, short.MaxValue),
            "uint16" => (ushort.MinValue, ushort.MaxValue),
            "int32"  => (int.MinValue, int.MaxValue),
            "uint32" => (uint.MinValue, uint.MaxValue),
            "int64"  => (long.MinValue, long.MaxValue),
            "uint64" => (ulong.MinValue, ulong.MaxValue),
            _        => (0m, 0m),
        };
        return max != 0;
    }
}
