// ExportReport.cs — what one render left out.
//
// A limit the user set (depth, array items), a bound of ours (output size, enum lists) or
// something the game did not tell (a type that does not resolve, an object that does not
// read) all produce an output that looks complete. The report is the one line that says it
// is not: on the status line for every format, and as an XML comment ahead of a cheat
// table, where Cheat Engine skips it. A .csx carries none, as CE's structure loader takes
// every child node for an element.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnityDumpUI.Core.Services.Export;

public sealed class ExportReport
{
    private readonly SortedSet<string> _unresolved = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _parameterLayouts = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _withoutOffsets = new(StringComparer.Ordinal);
    private int _depth;
    private int _arrayLimit;

    /// <summary>The output reached its size bound and stops there.</summary>
    public bool Stopped { get; private set; }

    /// <summary>The bound it reached, in characters.</summary>
    public int StoppedAtChars { get; private set; }

    /// <summary>Collections with more slots than were written.</summary>
    public int ArraysCut { get; private set; }

    /// <summary>Items of the longest one.</summary>
    public ulong LongestArray { get; private set; }

    /// <summary>Lists whose capacity was not written whole and whose item count is not known:
    /// the rest may hold nothing.</summary>
    public int ListsCut { get; private set; }

    /// <summary>Capacity of the largest one.</summary>
    public ulong LargestCapacity { get; private set; }

    /// <summary>Collections not listed because the array limit is 0.</summary>
    public int ArraysOff { get; internal set; }

    /// <summary>Collections written with a fixed slot count, because a layout knows no length.</summary>
    public int TemplateArrays { get; internal set; }

    public int DictionariesCut { get; internal set; }

    /// <summary>Objects, structs and collections not expanded because of the drilldown depth.</summary>
    public int DepthStops { get; internal set; }

    /// <summary>References back to an object that is being expanded.</summary>
    public int Cycles { get; internal set; }

    /// <summary>Objects and collections that could not be read.</summary>
    public int Unreadable { get; internal set; }

    /// <summary>Enum drop-down lists that hold only the first members.</summary>
    public int EnumListsShortened { get; internal set; }

    /// <summary>Enums without a list: their members could not be read, or a bound was reached.</summary>
    public int EnumListsMissing { get; internal set; }

    /// <summary>Types nothing is known about: a field of one is written as an opaque value, the
    /// items of an array of one are left out.</summary>
    public IReadOnlyCollection<string> UnresolvedTypes => _unresolved;

    /// <summary>Generic classes written with the offsets of their definition, which are those of
    /// an object whose type argument is a class. For a value type they can differ.</summary>
    public IReadOnlyCollection<string> ParameterLayouts => _parameterLayouts;

    /// <summary>Generic definitions whose own fields were left out because IL2CPP lays no
    /// definition out, or the single field where its class is not known.</summary>
    public IReadOnlyCollection<string> WithoutOffsets => _withoutOffsets;

    internal void Begin(ExportOptions options)
    {
        _depth      = options.DrilldownDepth;
        _arrayLimit = options.ArrayWalkLimit;
    }

    internal void Stop(int chars)
    {
        Stopped = true;
        StoppedAtChars = chars;
    }

    internal void CutArray(ulong length)
    {
        ArraysCut++;
        LongestArray = Math.Max(LongestArray, length);
    }

    internal void CutList(ulong capacity)
    {
        ListsCut++;
        LargestCapacity = Math.Max(LargestCapacity, capacity);
    }

    internal void Unresolved(string? type)
        => _unresolved.Add(string.IsNullOrEmpty(type) ? "?" : type);

    internal void ParameterLayout(string type) => _parameterLayouts.Add(type);

    internal void WithoutOffset(string typeOrField) => _withoutOffsets.Add(typeOrField);

    /// <summary>One compact line, or an empty string when nothing was left out.</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Stopped)
                parts.Add($"STOPPED at the output limit of {N(StoppedAtChars)} characters: lower the depth or the array limit");
            if (ArraysCut > 0)
                parts.Add($"{Count(ArraysCut, "array")} cut at {N(_arrayLimit)} items (longest {N(LongestArray)})");
            if (ListsCut > 0)
                parts.Add($"{Count(ListsCut, "list")} cut at {N(_arrayLimit)} slots (item count not known, capacity up to {N(LargestCapacity)})");
            if (ArraysOff > 0)
                parts.Add($"{Count(ArraysOff, "array")} not listed (array limit 0)");
            if (TemplateArrays > 0)
                parts.Add($"{Count(TemplateArrays, "array")} shown with {N(_arrayLimit)} slots, length not known");
            if (DictionariesCut > 0)
                parts.Add(DictionariesCut == 1 ? "1 dictionary cut" : $"{N(DictionariesCut)} dictionaries cut");
            if (DepthStops > 0)
                parts.Add($"{Count(DepthStops, "value")} not expanded past depth {N(_depth)}");
            if (Cycles > 0)
                parts.Add(Count(Cycles, "cycle") + " not followed");
            if (Unreadable > 0)
                parts.Add(Count(Unreadable, "object") + " not readable");
            if (_unresolved.Count > 0)
                parts.Add($"{Count(_unresolved.Count, "type")} not resolved ({NameList(_unresolved)})");
            if (_withoutOffsets.Count > 0)
                parts.Add($"fields without an offset, as IL2CPP gives a generic definition none ({NameList(_withoutOffsets)})");
            if (_parameterLayouts.Count > 0)
                parts.Add($"exact offsets for value-type arguments of {Count(_parameterLayouts.Count, "generic type")} ({NameList(_parameterLayouts)})");
            if (EnumListsShortened > 0)
                parts.Add(Count(EnumListsShortened, "enum list") + " shortened");
            if (EnumListsMissing > 0)
                parts.Add(Count(EnumListsMissing, "enum") + " without a list");
            return string.Join("; ", parts);
        }
    }

    /// <summary><paramref name="done"/> with the summary, where there is one.</summary>
    public string Status(string done)
    {
        string s = Summary;
        return s.Length == 0 ? done : $"{done} — left out: {s}";
    }

    private static string NameList(SortedSet<string> names)
    {
        const int kShown = 3;
        var shown = new List<string>(kShown + 1);
        foreach (string t in names)
        {
            if (shown.Count == kShown) { shown.Add("…"); break; }
            shown.Add(t);
        }
        return string.Join(", ", shown);
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{N(n)} {noun}s";

    private static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    private static string N(ulong n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
