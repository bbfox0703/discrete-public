// DataGridSortComparers.cs — AOT-safe per-column sort comparers for
// Avalonia 12 DataGrid.
//
// Why this exists — three-layer trap defeated Avalonia's default sort under
// AOT trimming on this project:
//
//   1. With AvaloniaUseCompiledBindingsByDefault=true and a Window-level
//      `x:DataType` in scope, column Bindings compile to `CompiledBinding`
//      whose Path string is empty at runtime.
//   2. Without a readable Path, the DataGrid auto-sets each column's
//      CanUserSort=False (even though CanUserSortColumns=True on the grid).
//      Header clicks become silent no-ops — the Sorting event never fires.
//   3. Even if we restore CanUserSort by setting it explicitly + setting
//      SortMemberPath, Avalonia's default sort uses reflection on
//      SortMemberPath to read each row's property value. The AOT trimmer
//      drops that reflection path, so the comparer reads nothing and
//      "sorts" produce no reorder.
//
// The escape hatch is `DataGridColumn.CustomSortComparer` — when set, the
// DataGrid uses our IComparer directly and skips the reflection path.
// This file provides typed factories so each window's code-behind reads
// like a small dictionary mapping SortMemberPath → row-property selector.
//
// Per-row XAML stays minimal — each column needs:
//   * SortMemberPath="<PropertyName>"  — defeats the CompiledBinding-empty-
//     Path auto-disable (layer 2)
//   * CanUserSort="True"               — belt-and-braces against the same
//   * (CustomSortComparer wired here at Loaded time — layer 3)
//
// Cross-checked against sibling project D:\Github\CrimsonAtomtic which uses
// the same Avalonia 12 + Native AOT setup. CrimsonAtomtic doesn't need
// CustomSortComparer because its XAML scope shape produces a plain
// `Binding` (not `CompiledBinding`) for column Bindings, which keeps the
// default reflection path alive. The helper here is the strict-superset
// fix — works in both scope shapes.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace UnityDumpUI.Core.Services;

/// <summary>
/// Helpers for wiring AOT-safe per-column sort on Avalonia 12 DataGrids.
/// </summary>
/// <remarks>
/// Pure factories — kept Avalonia-free so this lives in
/// UnityDumpUI.Core. The matching <c>DataGrid.WireSortComparers(...)</c>
/// extension method lives in the UI project where Avalonia.Controls is
/// referenced.
/// </remarks>
public static class DataGridSortComparers
{
    /// <summary>
    /// Hex-address sort comparer — parses "0x..." (or bare hex) to ulong and
    /// compares numerically so "0x100000000" doesn't sort before
    /// "0x80000000" the way an alphabetical compare would. Blank cells sort
    /// first, text that is no address ("static") after every address.
    /// </summary>
    public static IComparer Hex<TRow>(Func<TRow, string?> selector) where TRow : class
        => new HexAddressComparer<TRow>(selector);

    /// <summary>
    /// Ordinal string comparer — case-sensitive, culture-invariant. Best
    /// default for property values the user will visually compare letter by
    /// letter (assembly names, type names, etc.).
    /// </summary>
    public static IComparer Ordinal<TRow>(Func<TRow, string?> selector) where TRow : class
        => new OrdinalStringComparer<TRow>(selector);

    /// <summary>
    /// Smart comparer for a heterogeneous display column whose cells are
    /// stringified values that may be numbers OR text. Blank cells sort first,
    /// then the numbers (invariant culture, integer / decimal / exponent, incl.
    /// leading sign) by value, then the <c>0x</c> pointers by value, then the
    /// text by ordinal compare. Lets a numeric
    /// field column (Int32 Hp, Single Avoid) sort 9 &lt; 54 &lt; 520 instead of
    /// lexicographically "520" &lt; "54" &lt; "9", while quoted strings /
    /// "true" / "null" still sort sanely.
    /// </summary>
    public static IComparer NumericOrString<TRow>(Func<TRow, string?> selector) where TRow : class
        => new NumericOrStringComparer<TRow>(selector);

    /// <summary>
    /// Comparer for a cell that shows a sequence of values: by the first value
    /// that differs, each compared as in <see cref="NumericOrString{TRow}"/>.
    /// A sequence sorts before a longer one that starts with it.
    /// </summary>
    public static IComparer NumericOrStringSequence<TRow>(Func<TRow, IReadOnlyList<string>?> selector)
        where TRow : class
        => new NumericOrStringSequenceComparer<TRow>(selector);

    /// <summary>
    /// Numeric comparer for integer-typed properties (Int32 / UInt32 / etc.).
    /// </summary>
    public static IComparer Number<TRow>(Func<TRow, long> selector) where TRow : class
        => new NumberComparer<TRow>(selector);

    /// <summary>
    /// Numeric comparer for floating-point properties (CV, ratios, scores).
    /// </summary>
    public static IComparer Double<TRow>(Func<TRow, double> selector) where TRow : class
        => new DoubleComparer<TRow>(selector);

    /// <summary>
    /// Boolean comparer — false sorts before true (matches conventional
    /// "unchecked first" UX in spreadsheet apps).
    /// </summary>
    public static IComparer Bool<TRow>(Func<TRow, bool> selector) where TRow : class
        => new BoolComparer<TRow>(selector);

    // ---- Concrete comparers ------------------------------------------------

    // Parsed cells and text must not be compared with each other as text: 9 < 10
    // by value while "10" < "1a" < "9" as text is a cycle, and a sort over a
    // cyclic order leaves the rows in no order at all. So each kind has a rank.
    private static int Rank(string cell, bool parsed) => parsed ? 1 : cell.Length == 0 ? 0 : 2;

    /// <summary>The order of <see cref="NumericOrString{TRow}"/>, for two cells.</summary>
    public static int CompareNumericOrString(string a, string b)
    {
        bool na = TryParseNumber(a, out double da);
        bool nb = TryParseNumber(b, out double db);
        if (na && nb)
        {
            int byValue = da.CompareTo(db);
            return byValue != 0 ? byValue : WholePart(a, da).CompareTo(WholePart(b, db));
        }
        bool pa = TryParsePointer(a, out ulong ua);
        bool pb = TryParsePointer(b, out ulong ub);
        if (pa && pb) return ua.CompareTo(ub);
        int byRank = CellRank(a, na, pa).CompareTo(CellRank(b, nb, pb));
        return byRank != 0 ? byRank : string.Compare(a, b, StringComparison.Ordinal);
    }

    private static int CellRank(string cell, bool number, bool pointer)
        => cell.Length == 0 ? 0 : number ? 1 : pointer ? 2 : 3;

    // Two 64-bit integers can be the same double.
    private static Int128 WholePart(string s, double parsed)
        => Int128.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out Int128 exact)
            ? exact : (Int128)parsed;

    private static bool TryParsePointer(string s, out ulong value)
    {
        value = 0;
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    // NumberStyles.Float covers leading sign, decimal point, and exponent
    // (e.g. "6.55e-38"). Invariant culture matches the DLL's JSON
    // GetRawText() formatting.
    private static bool TryParseNumber(string s, out double value)
        => double.TryParse(s.AsSpan(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private sealed class HexAddressComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, string?> _selector;
        public HexAddressComparer(Func<TRow, string?> selector) { _selector = selector; }

        public int Compare(object? x, object? y)
        {
            string a = (x is TRow ax ? _selector(ax) : null) ?? string.Empty;
            string b = (y is TRow by ? _selector(by) : null) ?? string.Empty;
            bool ha = TryParseHex(a, out ulong ua);
            bool hb = TryParseHex(b, out ulong ub);
            if (ha && hb) return ua.CompareTo(ub);
            int byRank = Rank(a, ha).CompareTo(Rank(b, hb));
            return byRank != 0 ? byRank : string.Compare(a, b, StringComparison.Ordinal);
        }

        private static bool TryParseHex(string s, out ulong value)
        {
            ReadOnlySpan<char> span = s.AsSpan();
            if (span.Length > 2 && span[0] == '0' && (span[1] == 'x' || span[1] == 'X'))
                span = span.Slice(2);
            return ulong.TryParse(span, NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out value);
        }
    }

    private sealed class OrdinalStringComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, string?> _selector;
        public OrdinalStringComparer(Func<TRow, string?> selector) { _selector = selector; }
        public int Compare(object? x, object? y)
        {
            string a = (x is TRow ax ? _selector(ax) : null) ?? string.Empty;
            string b = (y is TRow by ? _selector(by) : null) ?? string.Empty;
            return string.Compare(a, b, StringComparison.Ordinal);
        }
    }

    private sealed class NumericOrStringComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, string?> _selector;
        public NumericOrStringComparer(Func<TRow, string?> selector) { _selector = selector; }
        public int Compare(object? x, object? y)
        {
            string a = (x is TRow ax ? _selector(ax) : null) ?? string.Empty;
            string b = (y is TRow by ? _selector(by) : null) ?? string.Empty;
            return CompareNumericOrString(a, b);
        }
    }

    private sealed class NumericOrStringSequenceComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, IReadOnlyList<string>?> _selector;
        public NumericOrStringSequenceComparer(Func<TRow, IReadOnlyList<string>?> selector) { _selector = selector; }
        public int Compare(object? x, object? y)
        {
            IReadOnlyList<string> a = (x is TRow ax ? _selector(ax) : null) ?? Array.Empty<string>();
            IReadOnlyList<string> b = (y is TRow by ? _selector(by) : null) ?? Array.Empty<string>();
            int shared = Math.Min(a.Count, b.Count);
            for (int i = 0; i < shared; i++)
            {
                int c = CompareNumericOrString(a[i] ?? string.Empty, b[i] ?? string.Empty);
                if (c != 0) return c;
            }
            return a.Count.CompareTo(b.Count);
        }
    }

    private sealed class NumberComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, long> _selector;
        public NumberComparer(Func<TRow, long> selector) { _selector = selector; }
        public int Compare(object? x, object? y)
        {
            long a = x is TRow ax ? _selector(ax) : 0L;
            long b = y is TRow by ? _selector(by) : 0L;
            return a.CompareTo(b);
        }
    }

    private sealed class BoolComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, bool> _selector;
        public BoolComparer(Func<TRow, bool> selector) { _selector = selector; }
        public int Compare(object? x, object? y)
        {
            bool a = x is TRow ax && _selector(ax);
            bool b = y is TRow by && _selector(by);
            return a.CompareTo(b);
        }
    }

    private sealed class DoubleComparer<TRow> : IComparer where TRow : class
    {
        private readonly Func<TRow, double> _selector;
        public DoubleComparer(Func<TRow, double> selector) { _selector = selector; }
        public int Compare(object? x, object? y)
        {
            double a = x is TRow ax ? _selector(ax) : 0d;
            double b = y is TRow by ? _selector(by) : 0d;
            return a.CompareTo(b);
        }
    }
}
