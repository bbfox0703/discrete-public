// KeyDiscoveryEngine — Stage 1 of the Class Pivot funnel.
//
// Once the user has picked a class (Stage 0), they still have to nominate
// WHICH field is the stable business key and WHICH is the value to track.
// On 活俠傳's GameStat that's _propertyID / _type vs _value — but the user
// shouldn't have to know that. Stage 1 scores every field on its
// suitability as a key so the good candidates float to the top.
//
// Per field, four sub-scores in [0,1] (class-pivot.md §4):
//
//   S_stable      avg pairwise Jaccard of the field's distinct-value set
//                 across snapshot pairs. A real key (_propertyID) holds
//                 the same value universe every snap → ~1.0; a volatile
//                 counter (_frameCount) has disjoint sets → ~0.
//
//   S_cardinality distinct values / instance count, averaged over snaps.
//                 1.0 = every instance has a unique value (perfect key);
//                 1/N = the field is a constant.
//
//   TypePrior     int/uint/long = 1.0, string/enum/char = 0.8-0.85,
//                 float/double = 0.20, bool = 0.10, struct = 0.05,
//                 array and object reference = 0.0. Keys are almost never
//                 floats or bools.
//
//   NamePrior     weak signal from the field name — "id"/"name"/"key"/
//                 "hash"/"type"/"group"/"code" etc. Max of any match.
//
//   Score = 0.40·S_stable + 0.30·S_cardinality + 0.20·TypePrior
//         + 0.10·NamePrior
//
// Then a hard override: address-like fields (System.IntPtr / …Ptr, e.g.
// Unity's m_CachedPtr, and every field that renders as an object reference)
// are per-instance unique + session-stable, so the raw score rates them
// "perfect keys" — the exact trap this tab exists to avoid, since addresses
// drift across AND within sessions. Their TypePrior is zeroed and the
// composite multiplied by AddressKeyPenalty, so they sink below every real
// candidate and are never suggested.
//
// Plus a greedy compound-key suggestion: start from the top-scored
// field; if it still collides (two instances share its value within a
// snap), add the next-best field that breaks the most collisions, until
// the key is unique in every snap or a 3-field cap is hit. This is the
// answer to the user's "_property=99 collides" problem — the engine
// proposes (_type, _property) or whatever disambiguates.
//
// Cost: one pass to build per-field-per-snap value sets (same budget as
// Stage 0) + a few re-walks for the greedy collision checks.

using System;
using System.Collections.Generic;
using System.Linq;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

public sealed class KeyDiscoveryQuery
{
    public required IReadOnlyList<SnapshotEnvelope> Snapshots { get; init; }
    public required string Assembly { get; init; }
    public required string ClassFqn { get; init; }

    /// <summary>Cap on the greedy compound-key length. Default 3 — more
    /// than that and the "key" is really a fingerprint, not a key.</summary>
    public int MaxCompoundKey { get; init; } = 3;

    /// <summary>Element mode. Null (default) = score the class's own
    /// top-level instance fields. When set to a reference-array field name
    /// on the class (e.g. <c>_statAdditionData</c>), the engine instead
    /// scores the fields INSIDE each captured array element (Layer B), so
    /// the inner-pivot key/value pickers get the same ranking as Stage 1.
    /// Every sub-score works on a flat field-set, so the scoring machinery
    /// is unchanged — only the iteration source differs.</summary>
    public string? ArrayField { get; init; }

    /// <summary>Fields that must stay out of the suggested key: the values to track. A tracked
    /// value in the key gives every change a row of its own, with nothing to compare it to. They
    /// are still scored and listed. A struct and its components exclude each other.</summary>
    public IReadOnlyList<string> ExcludedKeyFields { get; init; } = Array.Empty<string>();
}

public sealed class FieldScore
{
    public required string FieldName    { get; init; }
    public required string FieldType    { get; init; }
    public required bool   IsEnum       { get; init; }
    public required double SStable      { get; init; }
    public required double SCardinality { get; init; }
    public required double TypePrior    { get; init; }
    public required double NamePrior    { get; init; }
    public required double Score        { get; init; }

    // Display helpers (AOT-safe; no converters).
    public string ScoreDisplay  => Score.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    public string StablePctDisplay => Pct(SStable);
    public string CardPctDisplay   => Pct(SCardinality);
    public string TypePriorDisplay => TypePrior.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    public string NamePriorDisplay => NamePrior.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    private static string Pct(double r)
        => (r * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%";
}

public sealed class KeyDiscoveryResult
{
    /// <summary>All fields, sorted by composite Score descending.</summary>
    public required IReadOnlyList<FieldScore> Fields { get; init; }
    /// <summary>Greedy compound-key proposal. Empty when no field can serve as a key.</summary>
    public required IReadOnlyList<string> SuggestedKey { get; init; }
    /// <summary>Human-readable note on the suggestion quality.</summary>
    public required string SuggestedKeyReason { get; init; }
}

public static class KeyDiscoveryEngine
{
    public static KeyDiscoveryResult Run(KeyDiscoveryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Snapshots.Count == 0)
            throw new ArgumentException("Key discovery needs at least one snapshot.", nameof(query));
        if (string.IsNullOrEmpty(query.Assembly))
            throw new ArgumentException("Assembly is required.", nameof(query));
        if (string.IsNullOrEmpty(query.ClassFqn))
            throw new ArgumentException("ClassFqn is required.", nameof(query));

        int snapCount = query.Snapshots.Count;

        // fieldName → per-snap distinct value sets.
        var valueSets = new Dictionary<string, List<HashSet<string>>>(StringComparer.Ordinal);
        // fieldName → (type, isEnum) sampled from first observation.
        var fieldMeta = new Dictionary<string, (string Type, bool IsEnum)>(StringComparer.Ordinal);
        var instanceCount = new int[snapCount];
        var holdsHandle = new HashSet<string>(StringComparer.Ordinal);
        var holdsText   = new HashSet<string>(StringComparer.Ordinal);

        for (int s = 0; s < snapCount; s++)
        {
            foreach (var fields in FieldSetsOf(query, query.Snapshots[s]))
            {
                instanceCount[s]++;
                // Flatten so inline value-type struct components
                // (e.g. _position.x) are scored as key candidates too.
                foreach (var (name, leaf) in SnapshotEnvelope.EnumerateFlatFields(fields))
                {
                    if (!valueSets.TryGetValue(name, out var perSnap))
                    {
                        perSnap = new List<HashSet<string>>(snapCount);
                        for (int k = 0; k < snapCount; k++) perSnap.Add(new HashSet<string>(StringComparer.Ordinal));
                        valueSets[name] = perSnap;
                        fieldMeta[name] = (leaf.Type, leaf.IsEnum == true);
                    }
                    perSnap[s].Add(SnapshotEnvelope.FormatFieldValue(leaf));
                    if (HoldsHandle(leaf)) holdsHandle.Add(name);
                    if (!string.IsNullOrEmpty(leaf.StringValue)) holdsText.Add(name);
                }
            }
        }

        var scores = new List<FieldScore>(valueSets.Count);
        foreach (var (name, perSnap) in valueSets)
        {
            var (type, isEnum) = fieldMeta[name];
            double sStable = AvgPairwiseJaccard(perSnap);

            double cardSum = 0; int snapsWithInst = 0;
            for (int s = 0; s < snapCount; s++)
            {
                if (instanceCount[s] == 0) continue;
                cardSum += (double)perSnap[s].Count / instanceCount[s];
                snapsWithInst++;
            }
            double sCard = snapsWithInst > 0 ? cardSum / snapsWithInst : 0;

            // An empty or undecodable string has only its address, which must not rule out a
            // field that holds text in other instances.
            bool addrLike = IsAddressLike(name, type, isEnum)
                         || (holdsHandle.Contains(name) && !holdsText.Contains(name));
            double tp = addrLike ? 0.0 : TypePrior(type, isEnum);
            double np = NamePrior(name);
            double score = 0.40 * sStable + 0.30 * sCard + 0.20 * tp + 0.10 * np;
            // Raw addresses (native pointers, object references) are per-instance unique + session-stable, so the statistical
            // scores rate them as perfect keys — the exact trap this tab exists to
            // avoid, since addresses drift both across AND within sessions. Sink
            // them so they never win the suggestion or sit at the top of the picker.
            if (addrLike) score *= AddressKeyPenalty;

            scores.Add(new FieldScore
            {
                FieldName = name, FieldType = type, IsEnum = isEnum,
                SStable = sStable, SCardinality = sCard, TypePrior = tp, NamePrior = np,
                Score = score,
            });
        }

        scores.Sort((a, b) =>
        {
            int c = b.Score.CompareTo(a.Score);
            return c != 0 ? c : string.CompareOrdinal(a.FieldName, b.FieldName);
        });

        var (suggestedKey, reason) = SuggestKey(query, scores);

        return new KeyDiscoveryResult
        {
            Fields             = scores,
            SuggestedKey       = suggestedKey,
            SuggestedKeyReason = reason,
        };
    }

    // ── Greedy compound key ────────────────────────────────────────────

    private static (IReadOnlyList<string> Key, string Reason) SuggestKey(
        KeyDiscoveryQuery query, List<FieldScore> scores)
    {
        if (scores.Count == 0)
            return (Array.Empty<string>(), "No fields to key on.");

        // A field none of whose values recurs in another snapshot (SStable 0) cannot line up
        // a single row, so it is no key however well it separates the instances.
        var candidates = scores
            .Where(f => f.TypePrior > 0 && f.SStable > 0
                        && !query.ExcludedKeyFields.Any(x => SameOrNested(f.FieldName, x)))
            .ToList();
        if (candidates.Count == 0)
            return (Array.Empty<string>(),
                "No field can serve as a key: each one is an address, an array, a value field in use, or never holds the same value in two snapshots.");

        var chosen = new List<string> { candidates[0].FieldName };
        long best = CountCollisions(query, chosen);
        if (best == 0)
            return (chosen, $"'{chosen[0]}' is unique in every snapshot.");

        while (chosen.Count < query.MaxCompoundKey)
        {
            string? bestAdd = null;
            long bestAddColl = best;
            foreach (var f in candidates)
            {
                if (chosen.Contains(f.FieldName)) continue;
                var trial = new List<string>(chosen) { f.FieldName };
                long coll = CountCollisions(query, trial);
                if (coll < bestAddColl)
                {
                    bestAddColl = coll;
                    bestAdd = f.FieldName;
                }
            }
            if (bestAdd is null) break;   // no field reduces collisions
            chosen.Add(bestAdd);
            best = bestAddColl;
            if (best == 0) break;
        }

        string keyStr = string.Join(", ", chosen);
        return best == 0
            ? (chosen, $"({keyStr}) is unique in every snapshot.")
            : (chosen, $"({keyStr}) is the lowest-collision combination — {best} instance(s) still share a key. Add another field or accept the collision.");
    }

    /// <summary>True when one name is the other, or a struct and one of its components
    /// (<c>_position</c> and <c>_position.x</c>).</summary>
    internal static bool SameOrNested(string a, string b)
    {
        if (a.Length < b.Length) (a, b) = (b, a);
        return a.StartsWith(b, StringComparison.Ordinal)
            && (a.Length == b.Length || (b.Length > 0 && a[b.Length] == '.'));
    }

    /// <summary>Collisions = Σ_snaps (instanceCount − distinctKeyTuples).
    /// 0 means the key set is unique in every snapshot.</summary>
    private static long CountCollisions(KeyDiscoveryQuery query, List<string> keyFields)
    {
        long collisions = 0;
        foreach (var snap in query.Snapshots)
        {
            int instCount = 0;
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fields in FieldSetsOf(query, snap))
            {
                instCount++;
                distinct.Add(BuildKeyTuple(fields, keyFields));
            }
            collisions += instCount - distinct.Count;
        }
        return collisions;
    }

    private static string BuildKeyTuple(IReadOnlyList<SnapshotFieldEntry> fields, List<string> keyFields)
    {
        // ResolveDottedFieldValue handles both plain names and dotted struct
        // component paths (_position.x), descending into Fields as needed.
        var parts = new string[keyFields.Count];
        for (int i = 0; i < keyFields.Count; i++)
            parts[i] = SnapshotEnvelope.ResolveDottedFieldValue(fields, keyFields[i]) ?? "(missing)";
        return string.Join('\x1F', parts);
    }

    /// <summary>The unit of scoring: a flat field set per "logical row".
    /// Instance mode (query.ArrayField null) yields each instance's Fields;
    /// element mode yields the inner Fields of each captured element of the
    /// named reference array (Layer B). Everything downstream is identical.</summary>
    private static IEnumerable<IReadOnlyList<SnapshotFieldEntry>> FieldSetsOf(
        KeyDiscoveryQuery query, SnapshotEnvelope snap)
    {
        foreach (var inst in InstancesOf(snap, query.Assembly, query.ClassFqn))
        {
            if (string.IsNullOrEmpty(query.ArrayField))
            {
                yield return inst.Fields;
                continue;
            }
            foreach (var f in inst.Fields)
            {
                if (!string.Equals(f.Name, query.ArrayField, StringComparison.Ordinal)) continue;
                var els = f.ArrayElements?.Elements;
                if (els is null) continue;
                foreach (var el in els)
                    if (el.Fields is { Count: > 0 } inner)
                        yield return inner;
            }
        }
    }

    private static IEnumerable<SnapshotInstanceEntry> InstancesOf(
        SnapshotEnvelope snap, string assembly, string fqn)
    {
        if (snap.Classes is null) yield break;
        foreach (var c in snap.Classes)
        {
            if (!string.Equals(c.Assembly, assembly, StringComparison.Ordinal)) continue;
            string cfqn = string.IsNullOrEmpty(c.Namespace) ? c.Name : $"{c.Namespace}.{c.Name}";
            if (!SnapshotEnvelope.ClassFqnEquals(cfqn, fqn)) continue;
            if (c.Instances is null) continue;
            foreach (var inst in c.Instances) yield return inst;
        }
    }

    // ── Sub-scores ─────────────────────────────────────────────────────

    private static double AvgPairwiseJaccard(List<HashSet<string>> sets)
    {
        // Drop snaps with no observations so an absent snap doesn't drag
        // the score; a field present in only one snap is "trivially
        // stable" (1.0) since there's nothing to disagree with.
        var nonEmpty = sets.Where(s => s.Count > 0).ToList();
        if (nonEmpty.Count < 2) return 1.0;

        double sum = 0; int pairs = 0;
        for (int i = 0; i < nonEmpty.Count; i++)
            for (int j = i + 1; j < nonEmpty.Count; j++)
            {
                sum += Jaccard(nonEmpty[i], nonEmpty[j]);
                pairs++;
            }
        return pairs == 0 ? 0 : sum / pairs;
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        int inter = 0;
        foreach (var x in a) if (b.Contains(x)) inter++;
        int union = a.Count + b.Count - inter;
        return union == 0 ? 0 : (double)inter / union;
    }

    private static double TypePrior(string type, bool isEnum)
    {
        if (isEnum) return 0.85;
        if (type.EndsWith("[]", StringComparison.Ordinal)) return 0.0;
        return type switch
        {
            "System.Int16" or "System.UInt16" or
            "System.Int32" or "System.UInt32" or
            "System.Int64" or "System.UInt64" or
            "System.Byte"  or "System.SByte"  => 1.00,
            "System.String"                      => 0.85,
            "System.Char"                        => 0.80,
            "System.Single" or "System.Double" or "System.Decimal" => 0.20,
            "System.Boolean"                     => 0.10,
            _                                    => 0.05,   // struct; references are ruled out by HoldsHandle
        };
    }

    /// <summary>Composite-score multiplier for address-like fields — they
    /// can never be a stable cross-session key, so sink them well below any
    /// legitimate candidate while still showing them in the picker.</summary>
    private const double AddressKeyPenalty = 0.10;

    /// <summary>A raw address / native pointer is the one thing class-pivot
    /// must never key on: the whole reason this tab exists is that addresses
    /// drift across (and within) sessions while business field values don't.
    /// Unity's <c>m_CachedPtr</c> is <see cref="System.IntPtr"/>, per-instance
    /// unique and session-stable, so the statistical scores would rate it a
    /// "perfect key" — we override that with domain knowledge here.</summary>
    private static bool IsAddressLike(string name, string type, bool isEnum)
    {
        if (isEnum) return false;
        if (type is "System.IntPtr" or "System.UIntPtr") return true;
        string n = name.ToLowerInvariant();
        return n.EndsWith("ptr", StringComparison.Ordinal)
            || n.EndsWith("pointer", StringComparison.Ordinal);
    }

    /// <summary>True when what <see cref="SnapshotEnvelope.FormatFieldValue"/> shows for the
    /// field is, or contains, an object's address or an array's summary: neither identifies the
    /// owner in another session. A struct counts when one of its members does, because its tuple
    /// carries that member's text. A null string is a value like any other.</summary>
    private static bool HoldsHandle(SnapshotFieldEntry f)
    {
        if (!string.IsNullOrEmpty(f.Error)) return false;
        if (f.ArrayElements is not null || !string.IsNullOrEmpty(f.ArrayError)) return true;
        if (f.ValueRaw is not (null or "null") || !string.IsNullOrEmpty(f.StringValue)) return false;
        if (!string.IsNullOrEmpty(f.Ptr))
            return f.Type != "System.String" || f.Ptr.AsSpan().Trim("0x").Length > 0;
        return f.Fields is { } members && members.Any(HoldsHandle);
    }

    // internal for direct regression testing (UnityDumpUI.Tests has IVT).
    internal static double NamePrior(string name)
    {
        // Token-EXACT match (KeywordTokenizer), not naive substring: the old
        // n.Contains("id") false-fired on width/grid/guid/valid/rigidbody,
        // "key" on monkey/keyboard, "code" on decoded/barcode — inflating the
        // name prior for fields that are not keys. Tokenizing first means "id"
        // only credits a standalone token (userId -> {user, id}), never a
        // buried substring (grid -> {grid}). Fixes the latent scorer bug the
        // UE5 KeywordTokenizer port was brought in to close.
        HashSet<string> tokens = KeywordTokenizer.TokenizeAsSet(name);
        double max = 0;
        void Bump(string token, double w)
        {
            if (tokens.Contains(token) && w > max) max = w;
        }
        Bump("id", 0.30);
        Bump("name", 0.20);
        Bump("key", 0.20);
        Bump("hash", 0.20);
        Bump("type", 0.15);
        Bump("kind", 0.15);
        Bump("group", 0.15);
        Bump("category", 0.15);
        Bump("code", 0.10);
        return max > 1.0 ? 1.0 : max;
    }
}
