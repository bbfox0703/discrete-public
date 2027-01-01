// GroupMatch — pure C# port of the DLL's group-scan SDR / assignment matcher
// (header dll/src/shared/GroupMatch.h, itself the discrete analogue of
// UE5CEDumper's Orden::MatchGroup). For the DB-driven group surfaces —
// **Snapshot Group Match** and **SPC Group** — finding objects in the captured
// corpus that hold ALL of N values at DISTINCT numeric fields, in any order (a
// System of Distinct Representatives).
//
// Source-agnostic by design: the matcher is fed Leaf/Slot pairs and knows
// nothing about the SQLite store, the pipe, or live memory. Two seams:
//   * The Snapshot surface uses the Leaf/Slot/Run path below directly (absolute
//     Exact/Bigger/Smaller/Between + relative Changed/Unchanged/Increased/
//     Decreased over each leaf's per-snapshot value sequence).
//   * The SPC surface builds its OWN per-slot membership (the richer
//     SpcPredicateKind chain via SpcQueryEngine) and reuses only the pure SDR
//     core (HasDistinctAssignment / Assignment) — same matcher, different
//     leaf-fit rule.
//
// discrete deltas vs UE5's GroupMatch.cs: discrete snapshot numerics are
// DISPLAY-STRING parsed (SnapshotFieldValue.ValueDisplay -> double via the same
// rule SpcQueryEngine uses), NOT hex/byte decoded, and there is no
// FloatRoundMode — a target is compared with a System.Single as a float and with
// every other type as a double (see FieldNumber). FieldType is the
// fully-qualified CLR name ("System.Int32" / "System.Single" ...), so the
// width-scope gate keys on those, mirroring ClassInterestEngine.NumericTypes.
//
// Pure + AOT-safe: static methods, no reflection, no dynamic dispatch.
// See docs/group-scan-plan.md.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace UnityDumpUI.ViewModels;

public static class GroupMatch
{
    /// <summary>Width scope for a slot — which leaf widths are eligible. Mirrors
    /// the live scan's aggregate "any numeric width" vs "exclude 1-byte"
    /// distinction (a small value matches a huge number of 1-byte fields).</summary>
    public enum Scope
    {
        /// <summary>Numeric fields excluding 1-byte (Byte / SByte) — the default.</summary>
        NumericNoByte,
        /// <summary>All numeric fields including 1-byte.</summary>
        NumericAll,
    }

    /// <summary>Per-slot predicate. Absolute predicates compare the leaf's value
    /// in the NEWEST snapshot against a target; relative predicates compare the
    /// leaf's value across the snapshot sequence (first-vs-last).</summary>
    public enum Predicate
    {
        // Absolute (need a target; evaluated on the newest snapshot).
        Exact,
        Bigger,
        Smaller,
        Between,
        // Relative (no target; compare first-vs-last across the sequence — needs >= 2).
        Changed,
        Unchanged,
        Increased,
        Decreased,
    }

    /// <summary>One numeric leaf of a captured object: its offset + declared CLR
    /// type + the per-snapshot value sequence. <see cref="Display"/> and
    /// <see cref="Num"/> are index-aligned across the selected snapshots
    /// (oldest -> newest). <see cref="Tag"/> is an opaque caller handle (echoed
    /// back via the matched leaf index) so the engine can rebuild display
    /// metadata without a second lookup; the matcher never interprets it.</summary>
    public sealed class Leaf
    {
        public int Offset;
        public string FieldType = "";
        public IReadOnlyList<string> Display = Array.Empty<string>();
        public IReadOnlyList<double?> Num = Array.Empty<double?>();
        public int Tag;
    }

    /// <summary>One slot's predicate + (for absolute predicates) target value(s).</summary>
    public sealed class Slot
    {
        public Scope Scope = Scope.NumericNoByte;
        public Predicate Predicate = Predicate.Exact;
        public double? Target;     // absolute predicates
        public double? Target2;    // Between upper bound
    }

    // ---- width / type helpers (mirror ClassInterestEngine.NumericTypes) ----

    private static int WidthBytes(string t) => t switch
    {
        "System.Byte" or "System.SByte" => 1,
        "System.Int16" or "System.UInt16" => 2,
        "System.Int32" or "System.UInt32" or "System.Single" => 4,
        "System.Int64" or "System.UInt64" or "System.Double" => 8,
        "System.Decimal" => 16,
        _ => 0, // non-numeric — never a group leaf
    };

    private static bool IsOneByte(string t) => t is "System.Byte" or "System.SByte";

    private static bool IsFloat(string t) =>
        t is "System.Single" or "System.Double" or "System.Decimal";

    private static bool IsUnsigned(string t) =>
        t is "System.Byte" or "System.UInt16" or "System.UInt32" or "System.UInt64";

    /// <summary>Is <paramref name="t"/> a numeric field eligible under
    /// <paramref name="scope"/>? Public so source-agnostic callers (e.g. the SPC
    /// group matcher, which evaluates per-slot predicate chains via
    /// <see cref="SpcQueryEngine"/> instead of <see cref="LeafSatisfiesSlot"/>)
    /// can reuse the same width-scope gate.</summary>
    public static bool TypeInScope(string t, Scope scope)
    {
        if (WidthBytes(t) == 0) return false;
        if (scope == Scope.NumericNoByte && IsOneByte(t)) return false;
        return true;
    }

    /// <summary>Can the leaf's declared type hold <paramref name="target"/>? An
    /// integer leaf refuses a non-integral or out-of-range one; a float leaf accepts
    /// any finite double. This is what stops "70000" from matching an Int16 field.
    /// It is a question for a value to equal, not for a bound: every Int16 is
    /// smaller than 70000.</summary>
    private static bool TargetFitsWidth(double target, string t)
    {
        if (!double.IsFinite(target)) return false;
        if (IsFloat(t)) return true; // Single/Double/Decimal hold any finite value (lenient on precision)

        // Integer types: target must be integral and within range.
        if (Math.Floor(target) != target) return false;
        int w = WidthBytes(t);
        bool uns = IsUnsigned(t);
        double min, max;
        switch (w)
        {
            case 1: (min, max) = uns ? (0, 255) : (-128, 127); break;
            case 2: (min, max) = uns ? (0, 65535) : (-32768, 32767); break;
            case 4: (min, max) = uns ? (0, 4294967295d) : (-2147483648d, 2147483647d); break;
            // 8-byte: values beyond 2^53 lose precision (the same caveat the rest
            // of the snapshot subsystem carries). Accept the full 64-bit range
            // conceptually — direction/magnitude stay correct.
            case 8: (min, max) = uns ? (0, 18446744073709551615d) : (-9223372036854775808d, 9223372036854775807d); break;
            default: return false;
        }
        return target >= min && target <= max;
    }

    /// <summary>True when <paramref name="leaf"/> satisfies <paramref name="slot"/>.
    /// Absolute predicates evaluate the NEWEST snapshot value (last index);
    /// relative predicates compare first-vs-last and require >= 2 snapshots (a
    /// single snapshot has no baseline, mirroring the live first-scan rejecting
    /// prev-value predicates).</summary>
    public static bool LeafSatisfiesSlot(Leaf leaf, Slot slot)
    {
        if (leaf == null || slot == null) return false;
        if (!TypeInScope(leaf.FieldType, slot.Scope)) return false;

        switch (slot.Predicate)
        {
            case Predicate.Exact:
            case Predicate.Bigger:
            case Predicate.Smaller:
            case Predicate.Between:
            {
                if (slot.Target is not double target) return false;
                if (leaf.Num.Count == 0) return false;
                if (leaf.Num[leaf.Num.Count - 1] is not double v) return false; // null/NaN in newest
                if (!double.IsFinite(target)) return false;
                v = FieldNumber.As(leaf.FieldType, v);
                double t = FieldNumber.As(leaf.FieldType, target);
                return slot.Predicate switch
                {
                    Predicate.Exact   => TargetFitsWidth(target, leaf.FieldType) && v == t,
                    Predicate.Bigger  => v > t,
                    Predicate.Smaller => v < t,
                    Predicate.Between => slot.Target2 is double hi && double.IsFinite(hi)
                        && v >= t && v <= FieldNumber.As(leaf.FieldType, hi),
                    _ => false,
                };
            }

            case Predicate.Changed:
            case Predicate.Unchanged:
            {
                if (leaf.Display.Count < 2) return false; // no baseline (Mode A)
                // Textual equality (ordinal) — works for any display, mirrors
                // SpcQueryEngine's Unchanged semantics.
                string a = leaf.Display[0] ?? "";
                string b = leaf.Display[leaf.Display.Count - 1] ?? "";
                bool same = string.Equals(a, b, StringComparison.Ordinal);
                return slot.Predicate == Predicate.Unchanged ? same : !same;
            }

            case Predicate.Increased:
            case Predicate.Decreased:
            {
                if (leaf.Num.Count < 2) return false;
                if (leaf.Num[0] is not double first) return false;
                if (leaf.Num[leaf.Num.Count - 1] is not double last) return false;
                return slot.Predicate == Predicate.Increased ? last > first : last < first;
            }

            default:
                return false;
        }
    }

    // ---- SDR / Kuhn's augmenting-path matching (port of GroupMatch.h HasDistinctAssignment) ----

    private static bool TryAssign(int slot, List<int>[] m, int[] leafToSlot, bool[] seen)
    {
        foreach (int leaf in m[slot])
        {
            if (seen[leaf]) continue;
            seen[leaf] = true;
            if (leafToSlot[leaf] == -1 || TryAssign(leafToSlot[leaf], m, leafToSlot, seen))
            {
                leafToSlot[leaf] = slot;
                return true;
            }
        }
        return false;
    }

    /// <summary>True when every slot can be assigned a DISTINCT leaf (an SDR
    /// exists). Handles the duplicate-value case (two slots both wanting "24"
    /// need two different leaves) naturally via the matching. O(slots x edges) —
    /// trivial for 2..4 slots.</summary>
    public static bool HasDistinctAssignment(List<int>[] perSlot, int nLeaves)
    {
        if (perSlot == null) return false;
        if (nLeaves < 0) return false;
        var leafToSlot = new int[nLeaves];
        for (int i = 0; i < nLeaves; i++) leafToSlot[i] = -1;
        for (int s = 0; s < perSlot.Length; s++)
        {
            if (perSlot[s].Count == 0) return false;
            var seen = new bool[nLeaves];
            if (!TryAssign(s, perSlot, leafToSlot, seen)) return false;
        }
        return true;
    }

    /// <summary>After a successful <see cref="Run"/> / <see cref="HasDistinctAssignment"/>,
    /// recover the actual SDR: <c>result[s]</c> = the DISTINCT leaf index assigned
    /// to slot <c>s</c> (or -1 if none). Use this for each slot's representative
    /// leaf instead of <c>perSlot[s][0]</c> — the first matching leaf can be
    /// shared by two slots (and array elements can all report offset 0), which
    /// would render the same field twice; the SDR guarantees distinct
    /// representatives. Returns null if no complete assignment exists (caller
    /// should only call this when Run returned true).</summary>
    public static int[]? Assignment(List<int>[] perSlot, int nLeaves)
    {
        if (perSlot == null || nLeaves < 0) return null;
        var leafToSlot = new int[nLeaves];
        for (int i = 0; i < nLeaves; i++) leafToSlot[i] = -1;
        for (int s = 0; s < perSlot.Length; s++)
        {
            if (perSlot[s].Count == 0) return null;
            var seen = new bool[nLeaves];
            if (!TryAssign(s, perSlot, leafToSlot, seen)) return null;
        }
        var slotToLeaf = new int[perSlot.Length];
        for (int s = 0; s < slotToLeaf.Length; s++) slotToLeaf[s] = -1;
        for (int leaf = 0; leaf < nLeaves; leaf++)
            if (leafToSlot[leaf] >= 0) slotToLeaf[leafToSlot[leaf]] = leaf;
        return slotToLeaf;
    }

    /// <summary>Build each slot's matching-leaf list (capped at
    /// <paramref name="perSlotCap"/>) and report whether a distinct simultaneous
    /// assignment exists. <paramref name="perSlot"/> is filled even on a false
    /// return (the convergence lists the caller persists), but a false return
    /// means the object is NOT a group candidate. Returns false for &lt; 2 slots
    /// (a group needs >= 2 values; the caller enforces the 2..4 bound).</summary>
    public static bool Run(IReadOnlyList<Leaf> leaves, IReadOnlyList<Slot> slots,
                           out List<int>[] perSlot, int perSlotCap = 8)
    {
        perSlot = new List<int>[slots.Count];
        for (int s = 0; s < slots.Count; s++) perSlot[s] = new List<int>();
        if (slots.Count < 2) return false;

        for (int s = 0; s < slots.Count; s++)
        {
            for (int li = 0; li < leaves.Count; li++)
            {
                if (LeafSatisfiesSlot(leaves[li], slots[s]))
                {
                    if (perSlot[s].Count < perSlotCap)
                        perSlot[s].Add(li);
                }
            }
            if (perSlot[s].Count == 0) return false; // early reject
        }
        return HasDistinctAssignment(perSlot, leaves.Count);
    }

    /// <summary>Parse a display string to a finite double the same way
    /// <see cref="SpcQueryEngine"/> does — quoted strings, <c>ptr=</c>, and
    /// error rows are non-numeric. Exposed so the group engines build
    /// <see cref="Leaf.Num"/> consistently with the rest of the snapshot
    /// subsystem.</summary>
    public static double? TryParseNumeric(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s[0] == '"') return null;                                  // quoted string
        if (s.StartsWith("(err:", StringComparison.Ordinal)) return null;
        if (s.StartsWith("(arr-err:", StringComparison.Ordinal)) return null;
        if (s.StartsWith("ptr=", StringComparison.Ordinal)) return null;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            ? d
            : (double?)null;
    }

    /// <summary>A snapshot value as the <c>currentValue</c> of a group row, in the shape the
    /// live scan sends: a number keeps the text it was captured with, because a double
    /// rounds a 64-bit integer; anything else becomes a string.</summary>
    public static JsonElement ValueElement(string display)
    {
        if (TryParseNumeric(display) is double d && double.IsFinite(d))
        {
            try
            {
                using var number = JsonDocument.Parse(display);
                return number.RootElement.Clone();
            }
            catch (JsonException) { /* a number, but not in JSON's notation */ }
        }
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) w.WriteStringValue(display);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }
}
