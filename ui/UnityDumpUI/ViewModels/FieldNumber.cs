// FieldNumber — how a captured field's number compares with one the user typed.
//
// A System.Single is captured as the double it widens to (1.1f reads
// 1.100000023841858), while a typed 1.1 is the double nearest to 1.1. The two
// meet only once the typed number is rounded to float as well.
//
// A double tells two neighbouring integers apart up to 2^53. A 64-bit field can hold
// more, so from there on a captured integer and a typed number keep their exact value.

using System;
using System.Globalization;

namespace UnityDumpUI.ViewModels;

/// <summary>A number read from a captured value. An integer from 2^53 on is kept as the
/// integer it is, every other number as a double.</summary>
public readonly struct CapturedNumber
{
    private enum Form : byte { None, Double, Signed, Unsigned }

    private readonly long _bits;
    private readonly Form _form;

    private CapturedNumber(long bits, Form form) { _bits = bits; _form = form; }

    public CapturedNumber(double value) : this(BitConverter.DoubleToInt64Bits(value), Form.Double) { }

    /// <summary>The value of a field of <paramref name="fieldType"/>, from its text
    /// (<see cref="GroupMatch.TryParseNumeric"/>).</summary>
    public static CapturedNumber Read(string fieldType, string? text)
        => GroupMatch.TryParseNumeric(text) is double d ? Read(fieldType, text!, d) : default;

    /// <summary>The same when <paramref name="text"/> is known to read as <paramref name="value"/>.</summary>
    internal static CapturedNumber Read(string fieldType, string text, double value)
    {
        if (Math.Abs(value) < FieldNumber.ExactBelow || FieldNumber.IsFloating(fieldType)) return new(value);
        // Not as an Int128, whose parser takes several times as long.
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long signed))
            return new(signed, Form.Signed);
        if (ulong.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong unsigned))
            return new(unchecked((long)unsigned), Form.Unsigned);
        return new(value);
    }

    /// <summary>False when the value was no number.</summary>
    public bool IsNumber => _form != Form.None;

    /// <summary>The number, rounded when a double does not hold it.</summary>
    public double Value => _form switch
    {
        Form.Double   => BitConverter.Int64BitsToDouble(_bits),
        Form.Signed   => _bits,
        Form.Unsigned => unchecked((ulong)_bits),
        _             => double.NaN,
    };

    /// <summary>Is this an integer that <see cref="Value"/> may not hold exactly?</summary>
    internal bool IsBig => _form >= Form.Signed;

    internal bool IsWhole => IsBig || double.IsInteger(Value);

    /// <summary>The exact value when <see cref="IsWhole"/>.</summary>
    internal Int128 Whole => _form switch
    {
        Form.Signed   => _bits,
        Form.Unsigned => unchecked((ulong)_bits),
        _             => (Int128)Value,
    };
}

/// <summary>A number the user typed: the double nearest to it, and exactly.</summary>
public readonly struct TypedNumber
{
    // Beyond every value and every difference of 64-bit integers.
    private const double ExactLimit = 1e28;

    private TypedNumber(double value, Int128 floor, double fraction, bool isRounded)
    {
        Value = value; Floor = floor; Fraction = fraction; IsRounded = isRounded;
    }

    public double Value { get; }

    /// <summary>The largest integer that is not above the number.</summary>
    internal Int128 Floor { get; }

    /// <summary>What the number has more than <see cref="Floor"/>; 0 for an integer alone.</summary>
    internal double Fraction { get; }

    /// <summary>Does <see cref="Value"/> stand elsewhere among the integers than the number?</summary>
    internal bool IsRounded { get; }

    public static implicit operator TypedNumber(double value)
    {
        double at = Math.Clamp(value, -ExactLimit, ExactLimit), floor = Math.Floor(at);
        return new(value, (Int128)floor, at - floor, false);
    }

    /// <summary>False when the text is no finite number.</summary>
    public static bool TryParse(string? text, out TypedNumber number, NumberStyles styles = NumberStyles.Float)
    {
        number = default;
        if (!double.TryParse(text, styles, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            return false;
        number = value;
        // A number too small for a decimal reads as 0, and the double knows better.
        if (Math.Abs(value) < ExactLimit
            && decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out decimal exact) && (exact != 0 || value == 0))
        {
            decimal floor = decimal.Floor(exact);
            TypedNumber near = number;
            number = new(value, (Int128)floor, (double)(exact - floor),
                         (Int128)floor != near.Floor || (exact != floor) != (near.Fraction != 0));
        }
        return true;
    }

    /// <summary>Sign of <paramref name="whole"/> minus this number.</summary>
    internal int CompareFrom(Int128 whole)
        => whole < Floor ? -1 : whole > Floor ? 1 : Fraction != 0 ? -1 : 0;

    /// <summary>How far <paramref name="whole"/> is from this number.</summary>
    internal double DistanceFrom(Int128 whole) => Math.Abs((double)(whole - Floor) - Fraction);

    public override string ToString()
        => Fraction == 0 && Math.Abs(Value) < ExactLimit
            ? Floor.ToString(CultureInfo.InvariantCulture)
            : Value.ToString("0.######", CultureInfo.InvariantCulture);
}

internal static class FieldNumber
{
    /// <summary>2^53: below it a double holds every integer.</summary>
    internal const double ExactBelow = 9007199254740992.0;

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

    /// <summary>Sign of a field's value minus a typed number; null when one of them is NaN,
    /// which has no order.</summary>
    internal static int? Compare(string fieldType, CapturedNumber held, TypedNumber typed)
    {
        if (NeedsIntegers(fieldType, held, typed)) return typed.CompareFrom(held.Whole);
        return Sign(As(fieldType, held.Value), As(fieldType, typed.Value));
    }

    /// <summary>How far a field's value is from a typed number.</summary>
    internal static double Distance(string fieldType, CapturedNumber held, TypedNumber typed)
        => NeedsIntegers(fieldType, held, typed) ? typed.DistanceFrom(held.Whole) : Math.Abs(held.Value - typed.Value);

    private static bool NeedsIntegers(string fieldType, CapturedNumber held, TypedNumber typed)
        => held.IsBig || (typed.IsRounded && !IsFloating(fieldType) && held.IsWhole);

    /// <summary>Sign of what a field's value changed by; null when one of them is NaN.</summary>
    internal static int? Direction(CapturedNumber from, CapturedNumber to)
        => from.IsBig && to.IsBig ? to.Whole.CompareTo(from.Whole) : Sign(to.Value, from.Value);

    /// <summary>Sign of what a field's value changed by minus a typed delta; 0 for a float that
    /// <see cref="MovedBy"/> says moved by it.</summary>
    internal static int? CompareMove(string fieldType, CapturedNumber from, CapturedNumber to, TypedNumber delta)
    {
        double moved = to.Value - from.Value;
        if ((from.IsBig || to.IsBig || delta.IsRounded || Math.Abs(moved) >= ExactBelow)
            && !IsFloating(fieldType) && from.IsWhole && to.IsWhole)
            return delta.CompareFrom(to.Whole - from.Whole);
        return MovedBy(fieldType, from.Value, to.Value, delta.Value) ? 0 : Sign(moved, delta.Value);
    }

    private static int? Sign(double a, double b) => a < b ? -1 : a > b ? 1 : a == b ? 0 : null;

    /// <summary>The value of an integer field from its text. The difference of an Int64 and a
    /// UInt64 fits neither type.</summary>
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
