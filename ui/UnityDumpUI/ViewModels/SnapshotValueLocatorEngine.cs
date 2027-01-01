// SnapshotValueLocatorEngine — value-driven class location.
//
// The inverse of the pivot funnel: the user already knows a VALUE they can
// see in-game (money reads 9410; it dropped from 10160) but NOT which class
// holds it. This engine sweeps the hydrated snapshot blob and returns the
// (class, field[, array element]) candidates that carry that value — so the
// user goes value → class instead of guessing the class up front.
//
// Two modes:
//   * Exact   — a (class, field) is a hit if the target value appears in its
//               value set in >=1 snapshot. Ranked by snaps-hit desc, then by
//               match RARITY (a field where only 1 instance equals 9410 is a
//               far stronger signal than one where 500 instances do).
//   * Delta   — numeric only. A (class, field) is a hit if its value universe
//               MOVED by Delta across two chosen snaps: exists Va in set(A),
//               Vb in set(B) with Vb - Va == Delta (within the rounding of a
//               float or double, or a given tolerance). This is
//               Cheat Engine's "changed/decreased value" idea, but on the
//               structured blob — and it works by SET MEMBERSHIP, so it needs
//               no per-instance alignment across snaps (that alignment is what
//               Stage 1 + the Pivot do next, on the confirmed field).
//
// Cross-session capable: it reads stored values, not live memory, so unlike
// Value Search it finds the field even across dead game sessions. The handoff
// address is process-local, so it's only live for the still-attached session.
//
// Cost: one linear pass over the hydrated Classes[].Instances[].Fields[] per
// query (same budget as Stage 0). No Jaccard, no per-instance alignment.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

public sealed class ValueLocatorQuery
{
    public required IReadOnlyList<SnapshotEnvelope> Snapshots { get; init; }

    /// <summary>Exact-match assembly scope (e.g. "Assembly-CSharp"). Null /
    /// whitespace = sweep every assembly.</summary>
    public string? AssemblyFilter { get; init; }

    // ── Exact mode ─────────────────────────────────────────────────────
    /// <summary>The value to find, as the user typed it. Compared against
    /// both the rendered form ("9410", "\"Money\"") and the raw form
    /// (9410, Money) so the user can type either; a number also matches by
    /// value, so 9410 finds a float stored as 9410.0, and 1.1 one stored as
    /// 1.100000023841858 (see <see cref="FieldNumber"/>). Required in exact mode.</summary>
    public string? ExactValue { get; init; }

    /// <summary>Optional ± window for numeric matches (handles float jitter
    /// / off-by-one), around the value or the delta. When set, numeric fields match
    /// if within tolerance.</summary>
    public double? NumericTolerance { get; init; }

    // ── Delta mode (set when all three are present) ─────────────────────
    public int?    SnapA { get; init; }
    public int?    SnapB { get; init; }
    /// <summary>Cross-snap change to find, e.g. -750 for 10160 → 9410.</summary>
    public double? Delta { get; init; }
    /// <summary>The same delta when it was typed as an integer: from 2^53 on the double is
    /// not always the number typed. Optional.</summary>
    public Int128? WholeDelta { get; init; }

    // ── Shared options ─────────────────────────────────────────────────
    /// <summary>Also sweep array elements: Layer A primitive element values
    /// and Layer B inner element fields (rendered as <c>arrayField[].inner</c>).</summary>
    public bool IncludeArrayElements { get; init; }

    /// <summary>Only consider numeric-valued observations (skip strings /
    /// pointers). Always on in delta mode.</summary>
    public bool NumericOnly { get; init; }

    /// <summary>Include compiler-generated (<c>&lt;…&gt;</c>) classes. Off by
    /// default — they rarely hold the value the user is hunting.</summary>
    public bool IncludeSynthetic { get; init; }

    /// <summary>Cap on returned hits (ranked). Default 200.</summary>
    public int MaxHits { get; init; } = 200;

    /// <summary>Per-field distinct-value cap in delta mode — bounds memory on
    /// pathological fields. Default 4096.</summary>
    public int DeltaSetCap { get; init; } = 4096;
}

public sealed class ValueLocatorHit
{
    public required string  Assembly       { get; init; }
    public required string  ClassFqn       { get; init; }
    /// <summary>Field name, <c>structField.member</c> for a struct component;
    /// <c>arrayField[]</c> for a Layer A element value, <c>arrayField[].inner</c>
    /// for a Layer B inner element field.</summary>
    public required string  FieldName      { get; init; }
    public required bool    InArrayElement { get; init; }
    public required int     SnapHitCount   { get; init; }
    public required string  SampleValue    { get; init; }
    public required string? SampleAddress  { get; init; }
    /// <summary># observations equal to the target (exact mode; 0 in delta).</summary>
    public required long    MatchObs       { get; init; }
    /// <summary># observations of this field across the swept snaps.</summary>
    public required long    TotalObs       { get; init; }
    /// <summary>Distinct values of this field (delta mode signal; 0 in exact).</summary>
    public required int     Cardinality    { get; init; }

    /// <summary>Fraction of this field's observations that matched the target.
    /// Lower = rarer = stronger signal. 1.0 when unknown.</summary>
    public double MatchRarity => TotalObs > 0 ? (double)MatchObs / TotalObs : 1.0;

    /// <summary>Composite: more snaps hit + rarer match ranks higher.</summary>
    public double Score => SnapHitCount + (1.0 - MatchRarity);

    // Display helpers (AOT-safe; no converters).
    public string SnapHitDisplay => SnapHitCount.ToString(CultureInfo.InvariantCulture);
    public string ArrayDisplay   => InArrayElement ? "yes" : string.Empty;
    public string RarityDisplay  => TotalObs > 0
        ? (MatchRarity * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%"
        : "—";
    public string ScoreDisplay   => Score.ToString("0.00", CultureInfo.InvariantCulture);
}

public sealed class ValueLocatorResult
{
    public required IReadOnlyList<ValueLocatorHit> Hits    { get; init; }
    public required string                         Summary { get; init; }
}

public static class SnapshotValueLocatorEngine
{
    public static ValueLocatorResult Run(ValueLocatorQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Snapshots.Count == 0)
            throw new ArgumentException("Value locator needs at least one snapshot.", nameof(query));

        bool deltaMode = query.Delta.HasValue && query.SnapA.HasValue && query.SnapB.HasValue;
        return deltaMode ? RunDelta(query) : RunExact(query);
    }

    // ── Exact mode ─────────────────────────────────────────────────────

    private sealed class ExactAcc
    {
        public string?       SampleAddress;
        public string        SampleValue = string.Empty;
        public long          MatchObs, TotalObs;
        public HashSet<int>  Snaps = new();
    }

    /// <summary>Every comma splits off three digits. The parser takes one anywhere, and
    /// would read "7,5" as 75.</summary>
    private static bool HasThousandsOnly(string text)
    {
        string whole = text.Trim().TrimStart('+', '-');
        int end = whole.IndexOfAny(new[] { '.', 'e', 'E' });
        string[] groups = (end < 0 ? whole : whole[..end]).Split(',');
        return (end < 0 || !whole[end..].Contains(','))
            && (groups.Length == 1 || (groups[0].Length is > 0 and <= 3 && groups.Skip(1).All(g => g.Length == 3)));
    }

    private static ValueLocatorResult RunExact(ValueLocatorQuery query)
    {
        if (string.IsNullOrEmpty(query.ExactValue))
            throw new ArgumentException("Exact mode needs a value to find.", nameof(query));

        string?  asm    = string.IsNullOrWhiteSpace(query.AssemblyFilter) ? null : query.AssemblyFilter;
        // Without parentheses: "(1,2)" is a struct's rendering, not -12.
        double   tgtNum = 0;
        bool     hasTgt = HasThousandsOnly(query.ExactValue)
            && double.TryParse(query.ExactValue, NumberStyles.Float | NumberStyles.AllowThousands,
                               CultureInfo.InvariantCulture, out tgtNum);
        // From 2^53 on a double no longer tells two neighbouring integers apart; the text does.
        // A float field has no more to tell than its value, so that one always goes by value.
        bool     byValue = hasTgt && Math.Abs(tgtNum) < 9007199254740992.0;
        double?  tol    = query.NumericTolerance;

        var acc = new Dictionary<(string Asm, string Fqn, string Field, bool InArr), ExactAcc>();

        for (int s = 0; s < query.Snapshots.Count; s++)
        {
            var snap = query.Snapshots[s];
            if (snap.Classes is null) continue;
            foreach (var c in snap.Classes)
            {
                if (asm is not null && !string.Equals(c.Assembly, asm, StringComparison.Ordinal)) continue;
                if (!query.IncludeSynthetic && SnapshotEnvelope.IsSyntheticClassName(c.Name)) continue;
                if (c.Instances is null) continue;
                string fqn = Fqn(c);

                foreach (var inst in c.Instances)
                    foreach (var o in Observations(inst, query.IncludeArrayElements))
                    {
                        if (query.NumericOnly && o.Num is null) continue;

                        var key = (c.Assembly, fqn, o.Field, o.InArr);
                        if (!acc.TryGetValue(key, out var a)) { a = new ExactAcc(); acc[key] = a; }
                        a.TotalObs++;

                        bool match;
                        if (tol.HasValue && hasTgt && o.Num is double dn)
                            match = Math.Abs(dn - tgtNum) <= tol.Value
                                 || (FieldNumber.IsSingle(o.Type)
                                     && dn >= FieldNumber.As(o.Type, tgtNum - tol.Value)
                                     && dn <= FieldNumber.As(o.Type, tgtNum + tol.Value));
                        else
                            match = string.Equals(o.Rendered, query.ExactValue, StringComparison.Ordinal)
                                 || string.Equals(o.Raw,      query.ExactValue, StringComparison.Ordinal)
                                 || (hasTgt && !tol.HasValue && o.Num is double v
                                     && (byValue || FieldNumber.IsSingle(o.Type))
                                     && FieldNumber.As(o.Type, v) == FieldNumber.As(o.Type, tgtNum));

                        if (!match) continue;
                        a.MatchObs++;
                        a.Snaps.Add(s);
                        if (a.SampleAddress is null) { a.SampleAddress = o.Addr; a.SampleValue = o.Rendered; }
                    }
            }
        }

        var hits = new List<ValueLocatorHit>();
        foreach (var (key, a) in acc)
        {
            if (a.Snaps.Count == 0) continue;
            hits.Add(new ValueLocatorHit
            {
                Assembly = key.Asm, ClassFqn = key.Fqn, FieldName = key.Field,
                InArrayElement = key.InArr,
                SnapHitCount = a.Snaps.Count, SampleValue = a.SampleValue,
                SampleAddress = a.SampleAddress,
                MatchObs = a.MatchObs, TotalObs = a.TotalObs, Cardinality = 0,
            });
        }

        hits.Sort(static (a, b) =>
        {
            int c = b.SnapHitCount.CompareTo(a.SnapHitCount); if (c != 0) return c;
            c = a.MatchRarity.CompareTo(b.MatchRarity);       if (c != 0) return c;  // rarer first
            c = string.CompareOrdinal(a.ClassFqn, b.ClassFqn); if (c != 0) return c;
            return string.CompareOrdinal(a.FieldName, b.FieldName);
        });

        int total = hits.Count;
        if (hits.Count > query.MaxHits) hits = hits.Take(query.MaxHits).ToList();
        string capNote = total > hits.Count ? $" (showing top {hits.Count} of {total})" : string.Empty;
        return new ValueLocatorResult
        {
            Hits    = hits,
            Summary = $"Exact '{query.ExactValue}': {total} candidate field(s){capNote}.",
        };
    }

    // ── Delta mode ─────────────────────────────────────────────────────

    private sealed class DeltaAcc
    {
        public required string         Type;
        public HashSet<ObservedNumber> A = new();
        public HashSet<ObservedNumber> B = new();
        public string?                 SampleAddress;   // from snap B
        public bool                    ACapped, BCapped;
    }

    /// <summary><see cref="Whole"/> is the exact value of an integer field.</summary>
    private readonly record struct ObservedNumber(double Value, Int128? Whole)
    {
        public override string ToString()
            => Whole is Int128 w ? w.ToString(CultureInfo.InvariantCulture) : Fmt(Value);
    }

    private readonly record struct WantedMove(double Delta, Int128? Whole, double? Tolerance)
    {
        public bool IsMetBy(string fieldType, ObservedNumber from, ObservedNumber to)
        {
            if (from.Whole is Int128 a && to.Whole is Int128 b)
            {
                if (Whole is Int128 whole)
                    return Tolerance is double near ? (double)Int128.Abs(b - a - whole) <= near : b - a == whole;
                return Tolerance is double tol && Math.Abs((double)(b - a) - Delta) <= tol;
            }

            // Cheap and wider than any rounding of these numbers; most pairs end here.
            double off = Math.Abs(to.Value - from.Value - Delta), t = Tolerance ?? 0;
            if (off > t + (Math.Abs(from.Value) + Math.Abs(Delta) + t) * 1e-6 + 1e-40) return false;

            if (FieldNumber.MovedBy(fieldType, from.Value, to.Value, Delta)) return true;
            return Tolerance.HasValue
                && (off <= t
                    || FieldNumber.MovedBy(fieldType, from.Value, to.Value, Delta - t)
                    || FieldNumber.MovedBy(fieldType, from.Value, to.Value, Delta + t));
        }
    }

    private static ValueLocatorResult RunDelta(ValueLocatorQuery query)
    {
        int n = query.Snapshots.Count;
        int ia = query.SnapA!.Value, ib = query.SnapB!.Value;
        if (ia < 0 || ia >= n || ib < 0 || ib >= n)
            throw new ArgumentException("Delta mode snapshot indices out of range.", nameof(query));
        if (ia == ib)
            throw new ArgumentException("Delta mode needs two DIFFERENT snapshots.", nameof(query));

        double delta = query.Delta!.Value;
        Int128? whole = query.WholeDelta
            ?? (double.IsInteger(delta) && Math.Abs(delta) < 1e30 ? (Int128)delta : null);
        var wanted   = new WantedMove(delta, whole, query.NumericTolerance);
        string? asm  = string.IsNullOrWhiteSpace(query.AssemblyFilter) ? null : query.AssemblyFilter;

        var acc = new Dictionary<(string Asm, string Fqn, string Field, bool InArr), DeltaAcc>();

        CollectDeltaSide(query, query.Snapshots[ia], asm, acc, takeA: true);
        CollectDeltaSide(query, query.Snapshots[ib], asm, acc, takeA: false);

        var hits = new List<ValueLocatorHit>();
        foreach (var (key, a) in acc)
        {
            if (a.A.Count == 0 || a.B.Count == 0) continue;
            (ObservedNumber From, ObservedNumber To)? move = null;
            foreach (ObservedNumber va in a.A)
            {
                foreach (ObservedNumber vb in a.B)
                    if (wanted.IsMetBy(a.Type, va, vb)) { move = (va, vb); break; }
                if (move.HasValue) break;
            }
            if (move is not { } found) continue;

            int card = Math.Max(a.A.Count, a.B.Count);
            hits.Add(new ValueLocatorHit
            {
                Assembly = key.Asm, ClassFqn = key.Fqn, FieldName = key.Field,
                InArrayElement = key.InArr,
                SnapHitCount = 2,
                SampleValue = $"{found.From} → {found.To}",
                SampleAddress = a.SampleAddress,
                MatchObs = 0, TotalObs = 0, Cardinality = card,
            });
        }

        // Fewer distinct values whose set moved by Δ = stronger signal.
        hits.Sort(static (a, b) =>
        {
            int c = a.Cardinality.CompareTo(b.Cardinality); if (c != 0) return c;
            c = string.CompareOrdinal(a.ClassFqn, b.ClassFqn); if (c != 0) return c;
            return string.CompareOrdinal(a.FieldName, b.FieldName);
        });

        int total = hits.Count;
        if (hits.Count > query.MaxHits) hits = hits.Take(query.MaxHits).ToList();
        string capNote = total > hits.Count ? $" (showing top {hits.Count} of {total})" : string.Empty;
        return new ValueLocatorResult
        {
            Hits    = hits,
            Summary = $"Delta {whole?.ToString(CultureInfo.InvariantCulture) ?? Fmt(delta)} (snap {ia} → {ib}): {total} candidate field(s){capNote}.",
        };
    }

    private static void CollectDeltaSide(
        ValueLocatorQuery query, SnapshotEnvelope snap, string? asm,
        Dictionary<(string, string, string, bool), DeltaAcc> acc, bool takeA)
    {
        if (snap.Classes is null) return;
        foreach (var c in snap.Classes)
        {
            if (asm is not null && !string.Equals(c.Assembly, asm, StringComparison.Ordinal)) continue;
            if (!query.IncludeSynthetic && SnapshotEnvelope.IsSyntheticClassName(c.Name)) continue;
            if (c.Instances is null) continue;
            string fqn = Fqn(c);

            foreach (var inst in c.Instances)
                foreach (var o in Observations(inst, query.IncludeArrayElements))
                {
                    if (o.Num is not double dn) continue;   // delta = numeric only
                    var number = new ObservedNumber(dn,
                        !FieldNumber.IsFloating(o.Type) && FieldNumber.TryInteger(o.Raw, out Int128 w) ? w : null);
                    var key = (c.Assembly, fqn, o.Field, o.InArr);
                    if (!acc.TryGetValue(key, out var a)) { a = new DeltaAcc { Type = o.Type }; acc[key] = a; }
                    if (takeA)
                    {
                        if (a.A.Count < query.DeltaSetCap) a.A.Add(number); else a.ACapped = true;
                    }
                    else
                    {
                        if (a.B.Count < query.DeltaSetCap) a.B.Add(number); else a.BCapped = true;
                        a.SampleAddress ??= o.Addr;
                    }
                }
        }
    }

    // ── Observation source ─────────────────────────────────────────────

    private readonly struct Obs
    {
        public readonly string  Field;
        public readonly string  Type;
        public readonly bool    InArr;
        public readonly string  Rendered;
        public readonly string  Raw;
        public readonly double? Num;
        public readonly string? Addr;
        public Obs(string field, string type, bool inArr, string rendered, string raw, double? num, string? addr)
        { Field = field; Type = type; InArr = inArr; Rendered = rendered; Raw = raw; Num = num; Addr = addr; }
    }

    private static IEnumerable<Obs> Observations(SnapshotInstanceEntry inst, bool includeArrays)
    {
        foreach (var (name, f) in SnapshotEnvelope.EnumerateFlatFields(inst.Fields))
        {
            var (r, raw, num) = RenderField(f);
            yield return new Obs(name, f.Type, false, r, raw, num, inst.Address);

            if (!includeArrays || f.ArrayElements is not { } ae) continue;
            foreach (var el in ae.Elements)
            {
                if (el.Fields is { Count: > 0 } inner)
                {
                    foreach (var (innerName, ef) in SnapshotEnvelope.EnumerateFlatFields(inner))
                    {
                        var (r2, raw2, num2) = RenderField(ef);
                        yield return new Obs($"{name}[].{innerName}", ef.Type, true, r2, raw2, num2, inst.Address);
                    }
                }
                else
                {
                    var (r3, raw3, num3) = RenderElement(el);
                    yield return new Obs($"{name}[]", ae.ElementType ?? string.Empty, true, r3, raw3, num3, inst.Address);
                }
            }
        }
    }

    private static (string Rendered, string Raw, double? Num) RenderField(SnapshotFieldEntry f)
    {
        string rendered = SnapshotEnvelope.FormatFieldValue(f);
        if (f.Value is { } fv && fv.ValueKind == JsonValueKind.Number && fv.TryGetDouble(out double d))
            return (rendered, fv.GetRawText(), d);
        if (f.Value is { } fs && fs.ValueKind == JsonValueKind.String)
            return (rendered, fs.GetString() ?? rendered, null);
        if (f.StringValue is not null)            return (rendered, f.StringValue, null);
        if (!string.IsNullOrEmpty(f.Ptr))         return (rendered, f.Ptr, null);
        return (rendered, rendered, null);
    }

    private static (string Rendered, string Raw, double? Num) RenderElement(SnapshotArrayElement el)
    {
        if (!string.IsNullOrEmpty(el.Error)) { string e = $"(err: {el.Error})"; return (e, e, null); }
        if (el.Value is { } ev && ev.ValueKind == JsonValueKind.Number && ev.TryGetDouble(out double d))
            return (ev.GetRawText(), ev.GetRawText(), d);
        if (el.Value is { } es && es.ValueKind == JsonValueKind.String)
        { string sv = es.GetString() ?? "(null)"; return (sv, sv, null); }
        if (el.String is not null)            return ($"\"{el.String}\"", el.String, null);
        if (!string.IsNullOrEmpty(el.Hex))    return ($"hex={el.Hex}", el.Hex, null);
        if (!string.IsNullOrEmpty(el.Ptr))    return ($"ptr={el.Ptr}", el.Ptr, null);
        return ("(no value)", "(no value)", null);
    }

    private static string Fqn(SnapshotClassEntry c)
        => string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";

    private static string Fmt(double d)
        => d.ToString("0.######", CultureInfo.InvariantCulture);
}
