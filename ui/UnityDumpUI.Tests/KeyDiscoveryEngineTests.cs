// KeyDiscoveryEngineTests — pivot key discovery.
//
// Covers Stage 1 field key auto-discovery:
//   * stable-unique field tops the chart
//   * cardinality: unique-per-instance vs constant
//   * TypePrior ordering (int > float > bool > reference)
//   * NamePrior (id / name / group lift)
//   * composite Score ordering
//   * greedy: single key when already unique
//   * greedy: compound key when single field collides
//   * suggested-key reason text
//   * validation

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class KeyDiscoveryEngineTests
{
    // ─── Fixtures ──────────────────────────────────────────────────────

    private static SnapshotEnvelope MakeEnv(params SnapshotClassEntry[] classes)
        => new()
        {
            ServerId = "t", Label = "t",
            CapturedAt = DateTime.UtcNow, CapturedAtUtc = DateTime.UtcNow.ToString("o"),
            GameBuildId = "b1", GameSessionId = "s1",
            TotalClasses = classes.Length,
            TotalInstances = classes.Sum(c => c.Instances?.Count ?? 0),
            Classes = classes.ToList(), ClassesLoaded = true,
        };

    private static SnapshotClassEntry MakeClass(string fqn, params SnapshotInstanceEntry[] instances)
    {
        int dot = fqn.LastIndexOf('.');
        return new SnapshotClassEntry
        {
            Assembly  = "asm",
            Namespace = dot >= 0 ? fqn.Substring(0, dot) : string.Empty,
            Name      = dot >= 0 ? fqn.Substring(dot + 1) : fqn,
            Instances = instances.ToList(),
        };
    }

    private static SnapshotInstanceEntry Inst(string addr, params SnapshotFieldEntry[] fields)
        => new() { Address = addr, Fields = fields.ToList() };

    private static SnapshotFieldEntry IntF(string name, int v)
        => new()
        {
            Name = name, Type = "System.Int32",
            Value = JsonDocument.Parse(v.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone(),
        };

    private static SnapshotFieldEntry FloatF(string name, double v)
        => new()
        {
            Name = name, Type = "System.Single",
            Value = JsonDocument.Parse(v.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone(),
        };

    private static SnapshotFieldEntry BoolF(string name, bool v)
        => new()
        {
            Name = name, Type = "System.Boolean",
            Value = JsonDocument.Parse(v ? "true" : "false").RootElement.Clone(),
        };

    private static SnapshotFieldEntry PtrF(string name, long v)
        => new()
        {
            Name = name, Type = "System.IntPtr",
            Value = JsonDocument.Parse(v.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone(),
        };

    private static KeyDiscoveryResult RunOn(params SnapshotEnvelope[] snaps)
        => KeyDiscoveryEngine.Run(new KeyDiscoveryQuery
        {
            Snapshots = snaps, Assembly = "asm", ClassFqn = "Game.Stat",
        });

    // 29i-2: a reference-array field whose elements carry inner Fields
    // (Layer B capture). Each element is one SnapshotFieldEntry[].
    private static SnapshotFieldEntry RefArrayF(string name, params SnapshotFieldEntry[][] elements)
    {
        var fe = new SnapshotFieldEntry
        {
            Name = name, Type = "Game.Elem[]",
            ArrayElements = new SnapshotArrayElements
            {
                Length = (ulong)elements.Length, Count = elements.Length,
                IsPointer = true, ElementType = "Game.Elem",
                Elements = new List<SnapshotArrayElement>(),
            },
        };
        for (int i = 0; i < elements.Length; i++)
            fe.ArrayElements.Elements.Add(new SnapshotArrayElement
            {
                Index = i, Fields = elements[i].ToList(),
            });
        return fe;
    }

    private static KeyDiscoveryResult RunElementOn(string arrayField, params SnapshotEnvelope[] snaps)
        => KeyDiscoveryEngine.Run(new KeyDiscoveryQuery
        {
            Snapshots = snaps, Assembly = "asm", ClassFqn = "Game.Stat",
            ArrayField = arrayField,
        });

    private static FieldScore ScoreOf(KeyDiscoveryResult r, string field)
        => r.Fields.Single(f => f.FieldName == field);

    // ─── Validation ────────────────────────────────────────────────────

    [Fact]
    public void Run_EmptySnapshots_Throws()
    {
        Assert.Throws<ArgumentException>(() => KeyDiscoveryEngine.Run(new KeyDiscoveryQuery
        {
            Snapshots = Array.Empty<SnapshotEnvelope>(), Assembly = "asm", ClassFqn = "X",
        }));
    }

    // ─── Cardinality ───────────────────────────────────────────────────

    [Fact]
    public void Score_UniquePerInstanceField_HasHighCardinality()
    {
        // _id unique per instance → cardinality 1.0. _const same for all
        // → cardinality 1/3.
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_id", 1), IntF("_const", 9)),
            Inst("0x2", IntF("_id", 2), IntF("_const", 9)),
            Inst("0x3", IntF("_id", 3), IntF("_const", 9))));
        var r = RunOn(snap);
        Assert.Equal(1.0, ScoreOf(r, "_id").SCardinality, 3);
        Assert.Equal(1.0 / 3, ScoreOf(r, "_const").SCardinality, 3);
    }

    [Fact]
    public void AFieldWhoseNameHoldsDots_IsReadWhenTheKeyIsTried()
    {
        // The backing field of `int IEntity.Id { get; set; }`.
        const string id = "<Game.IEntity.Id>k__BackingField";
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF(id, 1), IntF("_const", 9)),
            Inst("0x2", IntF(id, 2), IntF("_const", 9)),
            Inst("0x3", IntF(id, 3), IntF("_const", 9))));
        Assert.Equal(new[] { id }, RunOn(snap).SuggestedKey);
    }

    [Fact]
    public void ResolveDottedFieldValue_FollowsTheNamesAndNotTheDots()
    {
        const string pos = "<Game.IMover.Pos>k__BackingField";
        var fields = new List<SnapshotFieldEntry>
        {
            IntF("hp", 5),
            new() { Name = pos, Type = "Game.Vec", Fields = new List<SnapshotFieldEntry> { IntF("x", 7) } },
            new() { Name = "a", Type = "Game.Pair", Fields = new List<SnapshotFieldEntry> { IntF("b", 8) } },
        };
        Assert.Equal("5", SnapshotEnvelope.ResolveDottedFieldValue(fields, "hp"));
        Assert.Equal("7", SnapshotEnvelope.ResolveDottedFieldValue(fields, pos + ".x"));
        Assert.Equal("8", SnapshotEnvelope.ResolveDottedFieldValue(fields, "a.b"));
        Assert.Null(SnapshotEnvelope.ResolveDottedFieldValue(fields, "a.c"));
        Assert.Null(SnapshotEnvelope.ResolveDottedFieldValue(fields, "h"));
        Assert.Null(SnapshotEnvelope.ResolveDottedFieldValue(fields, "hp.x"));
    }

    // ─── Stability ─────────────────────────────────────────────────────

    [Fact]
    public void Score_StableValueSet_HasHighStability()
    {
        // _propertyID holds {101,201} both snaps → Jaccard 1.0.
        // _frame holds disjoint sets → Jaccard 0.
        var s1 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_propertyID", 101), IntF("_frame", 10)),
            Inst("0x2", IntF("_propertyID", 201), IntF("_frame", 11))));
        var s2 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x3", IntF("_propertyID", 101), IntF("_frame", 90)),
            Inst("0x4", IntF("_propertyID", 201), IntF("_frame", 91))));
        var r = RunOn(s1, s2);
        Assert.Equal(1.0, ScoreOf(r, "_propertyID").SStable, 3);
        Assert.Equal(0.0, ScoreOf(r, "_frame").SStable, 3);
    }

    // ─── Type prior ────────────────────────────────────────────────────

    [Fact]
    public void Score_TypePrior_IntBeatsFloatBeatsBool()
    {
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("i", 1), FloatF("f", 1.5), BoolF("b", true))));
        var r = RunOn(snap);
        Assert.Equal(1.00, ScoreOf(r, "i").TypePrior, 3);
        Assert.Equal(0.20, ScoreOf(r, "f").TypePrior, 3);
        Assert.Equal(0.10, ScoreOf(r, "b").TypePrior, 3);
    }

    [Fact]
    public void Score_EnumTypePrior_IsHigh()
    {
        var enumF = new SnapshotFieldEntry
        {
            Name = "_type", Type = "Game.StatType", IsEnum = true,
            Value = JsonDocument.Parse("3").RootElement.Clone(),
        };
        var snap = MakeEnv(MakeClass("Game.Stat", Inst("0x1", enumF)));
        var r = RunOn(snap);
        Assert.Equal(0.85, ScoreOf(r, "_type").TypePrior, 3);
    }

    // ─── Name prior ────────────────────────────────────────────────────

    [Fact]
    public void Score_NamePrior_IdNameGroupGetLift()
    {
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_propertyID", 1), IntF("_itemGroup", 2), IntF("plain", 3))));
        var r = RunOn(snap);
        Assert.Equal(0.30, ScoreOf(r, "_propertyID").NamePrior, 3);  // "id"
        Assert.Equal(0.15, ScoreOf(r, "_itemGroup").NamePrior, 3);   // "group"
        Assert.Equal(0.0,  ScoreOf(r, "plain").NamePrior, 3);
    }

    // ─── Composite ordering ────────────────────────────────────────────

    [Fact]
    public void Score_StableUniqueIdField_TopsTheChart()
    {
        // _propertyID: stable, int, name lift. _value: changes (low
        // stability), int. _flag: bool. The id field should rank #1.
        var s1 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_propertyID", 101), IntF("_value", 10160), BoolF("_flag", true)),
            Inst("0x2", IntF("_propertyID", 201), IntF("_value", 1200),  BoolF("_flag", false))));
        var s2 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x3", IntF("_propertyID", 101), IntF("_value", 9910),  BoolF("_flag", true)),
            Inst("0x4", IntF("_propertyID", 201), IntF("_value", 1180),  BoolF("_flag", false))));
        var r = RunOn(s1, s2);
        Assert.Equal("_propertyID", r.Fields[0].FieldName);
    }

    // ─── Greedy suggested key ──────────────────────────────────────────

    [Fact]
    public void Suggest_UniqueSingleField_IsSuggestedAlone()
    {
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_id", 1), IntF("v", 10)),
            Inst("0x2", IntF("_id", 2), IntF("v", 20)),
            Inst("0x3", IntF("_id", 3), IntF("v", 30))));
        var r = RunOn(snap);
        Assert.Equal(new[] { "_id" }, r.SuggestedKey.ToArray());
        Assert.Contains("unique in every snapshot", r.SuggestedKeyReason);
    }

    [Fact]
    public void Suggest_CollidingSingleField_ProducesCompoundKey()
    {
        // Neither _itemGroup nor _property is unique on its own (each
        // value appears twice), but (_itemGroup, _property) is unique.
        // No single-field unique escape hatch here, so greedy must
        // build the compound key. (A unique-per-instance field would
        // correctly win as a lone key — that's covered separately.)
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_itemGroup", 1), IntF("_property", 101)),
            Inst("0x2", IntF("_itemGroup", 2), IntF("_property", 101)),
            Inst("0x3", IntF("_itemGroup", 1), IntF("_property", 102)),
            Inst("0x4", IntF("_itemGroup", 2), IntF("_property", 102))));
        var r = RunOn(snap);
        Assert.True(r.SuggestedKey.Count >= 2, "expected a compound key");
        Assert.Contains("_itemGroup", r.SuggestedKey);
        Assert.Contains("_property", r.SuggestedKey);
        Assert.Contains("unique in every snapshot", r.SuggestedKeyReason);
    }

    // ─── Address / native-pointer demotion ─────────────────────────────

    [Fact]
    public void Score_PointerField_IsDemoted_AndNotSuggestedAsKey()
    {
        // m_CachedPtr (System.IntPtr) is unique per instance + session-stable
        // — perfect cardinality, perfect stability — so the raw score would
        // crown it. _type collides (two instances share each value), so
        // without the address override the pointer outranks the real key.
        // The override must zero the pointer's TypePrior, sink its composite,
        // and keep it out of the suggested key.
        var s1 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", PtrF("m_CachedPtr", 0x1000), IntF("_type", 1), IntF("_value", 100)),
            Inst("0x2", PtrF("m_CachedPtr", 0x2000), IntF("_type", 1), IntF("_value", 200)),
            Inst("0x3", PtrF("m_CachedPtr", 0x3000), IntF("_type", 2), IntF("_value", 300)),
            Inst("0x4", PtrF("m_CachedPtr", 0x4000), IntF("_type", 2), IntF("_value", 400))));
        var s2 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", PtrF("m_CachedPtr", 0x1000), IntF("_type", 1), IntF("_value", 110)),
            Inst("0x2", PtrF("m_CachedPtr", 0x2000), IntF("_type", 1), IntF("_value", 210)),
            Inst("0x3", PtrF("m_CachedPtr", 0x3000), IntF("_type", 2), IntF("_value", 310)),
            Inst("0x4", PtrF("m_CachedPtr", 0x4000), IntF("_type", 2), IntF("_value", 410))));
        var r = RunOn(s1, s2);

        var ptr = ScoreOf(r, "m_CachedPtr");
        Assert.Equal(0.0, ptr.TypePrior, 3);
        Assert.True(ptr.Score < 0.15, $"pointer should be penalized, was {ptr.Score}");
        Assert.DoesNotContain("m_CachedPtr", r.SuggestedKey);
        Assert.True(ScoreOf(r, "_type").Score > ptr.Score,
            "a real key must outrank the demoted pointer");
    }

    [Fact]
    public void Score_NameEndingInPtr_IsTreatedAsAddress()
    {
        // Even when the reported type isn't IntPtr, a …Ptr name is a native
        // pointer by Unity convention → never a key.
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("nativePtr", 111), IntF("_id", 1)),
            Inst("0x2", IntF("nativePtr", 222), IntF("_id", 2))));
        var r = RunOn(snap);
        Assert.Equal(0.0, ScoreOf(r, "nativePtr").TypePrior, 3);
        Assert.DoesNotContain("nativePtr", r.SuggestedKey);
        Assert.Equal(new[] { "_id" }, r.SuggestedKey.ToArray());
    }

    [Fact]
    public void Suggest_UnresolvableCollision_ReportsRemaining()
    {
        // Two instances are identical on every field → no key set can
        // separate them. Reason should report the remaining collision.
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("a", 1), IntF("b", 2)),
            Inst("0x2", IntF("a", 1), IntF("b", 2))));
        var r = RunOn(snap);
        Assert.Contains("still share a key", r.SuggestedKeyReason);
    }

    // ─── 29i-2: element mode (array inner-field scoring) ────────────────

    [Fact]
    public void ElementMode_ScoresInnerFields_NotInstanceOrArrayField()
    {
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_ownerId", 1),
                RefArrayF("_arr",
                    new[] { IntF("_propertyID", 101), IntF("_amount", 5) },
                    new[] { IntF("_propertyID", 102), IntF("_amount", 7) }))));
        var r = RunElementOn("_arr", snap);

        Assert.Contains(r.Fields, f => f.FieldName == "_propertyID");
        Assert.Contains(r.Fields, f => f.FieldName == "_amount");
        // The owning instance's own field and the array field itself are
        // NOT element fields — element mode must not surface them.
        Assert.DoesNotContain(r.Fields, f => f.FieldName == "_ownerId");
        Assert.DoesNotContain(r.Fields, f => f.FieldName == "_arr");
    }

    [Fact]
    public void ElementMode_StableUniqueInnerKey_TopsAndIsSuggested()
    {
        // _propertyID = {101,102} every snap (stable + unique within the
        // 2-element set); _amount drifts. Element key should win.
        var s1 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", RefArrayF("_arr",
                new[] { IntF("_propertyID", 101), IntF("_amount", 5) },
                new[] { IntF("_propertyID", 102), IntF("_amount", 7) }))));
        var s2 = MakeEnv(MakeClass("Game.Stat",
            Inst("0x9", RefArrayF("_arr",
                new[] { IntF("_propertyID", 101), IntF("_amount", 50) },
                new[] { IntF("_propertyID", 102), IntF("_amount", 70) }))));
        var r = RunElementOn("_arr", s1, s2);

        Assert.Equal("_propertyID", r.Fields[0].FieldName);
        Assert.Equal(1.0, ScoreOf(r, "_propertyID").SStable, 3);
        Assert.Equal(1.0, ScoreOf(r, "_propertyID").SCardinality, 3);
        Assert.Equal(new[] { "_propertyID" }, r.SuggestedKey.ToArray());
    }

    [Fact]
    public void ElementMode_NoCapturedInnerFields_YieldsNoScores()
    {
        // Array present but elements have no inner Fields (Layer A only /
        // Layer B not enabled) → nothing to score.
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", RefArrayF("_arr",
                System.Array.Empty<SnapshotFieldEntry>(),
                System.Array.Empty<SnapshotFieldEntry>()))));
        var r = RunElementOn("_arr", snap);
        Assert.Empty(r.Fields);
    }

    [Fact]
    public void InstanceMode_Unchanged_WhenArrayFieldNull()
    {
        // Regression: with ArrayField null the engine scores instance
        // fields exactly as before (the array field collapses to a single
        // reference field, not its elements).
        var snap = MakeEnv(MakeClass("Game.Stat",
            Inst("0x1", IntF("_ownerId", 1),
                RefArrayF("_arr", new[] { IntF("_propertyID", 101) }))));
        var r = RunOn(snap);
        Assert.Contains(r.Fields, f => f.FieldName == "_ownerId");
        Assert.Contains(r.Fields, f => f.FieldName == "_arr");
        Assert.DoesNotContain(r.Fields, f => f.FieldName == "_propertyID");
    }

    // ─── Object references, arrays and values that never recur ─────────

    private static SnapshotFieldEntry RefF(string name, long address, string type = "Game.Player")
        => new() { Name = name, Type = type, Ptr = $"0x{address:X16}" };

    private static SnapshotFieldEntry TextF(string name, string? text, long address = 0x5000)
        => new() { Name = name, Type = "System.String", StringValue = text, Ptr = $"0x{(text is null ? 0 : address):X16}" };

    /// <summary>20 instances, _type x5 and _slot x2: no combination of those is unique.</summary>
    private static SnapshotEnvelope Colliding(Func<int, SnapshotFieldEntry> extra)
        => MakeEnv(MakeClass("Game.Stat", Enumerable.Range(0, 20)
            .Select(i => Inst($"0x{i:X}", IntF("_type", i % 5), IntF("_slot", i / 5 % 2), extra(i)))
            .ToArray()));

    [Theory]
    [InlineData(0x1000)]   // same addresses: one session
    [InlineData(0x900000)] // all moved: another session
    public void Suggest_NeverPicksAnObjectReference(long secondSession)
    {
        KeyDiscoveryResult r = RunOn(Colliding(i => RefF("_owner", 0x1000 + i * 16)),
                                     Colliding(i => RefF("_owner", secondSession + i * 16)));
        Assert.Equal(new[] { "_slot", "_type" }, r.SuggestedKey.Order());
        Assert.Equal(0.0, ScoreOf(r, "_owner").TypePrior, 3);
        Assert.NotEqual("_owner", r.Fields[0].FieldName);
    }

    [Fact]
    public void Suggest_AnArray_IsNoKey_WhateverItsTextSays()
    {
        SnapshotFieldEntry List(int i) => new()
        {
            Name = "_items", Type = "Game.Bag", Ptr = $"0x{0x1000 + i * 16:X16}",
            ArrayElements = new SnapshotArrayElements { Length = (ulong)i, Count = i, Elements = new List<SnapshotArrayElement>() },
        };
        Assert.DoesNotContain("_items", RunOn(Colliding(List)).SuggestedKey);
        SnapshotFieldEntry NoPtr(int i) { SnapshotFieldEntry f = List(i); f.Ptr = null; return f; }
        Assert.DoesNotContain("_items", RunOn(Colliding(NoPtr)).SuggestedKey);
    }

    [Fact]
    public void Suggest_AStructTuple_StaysUsable_UnlessItHoldsAReference()
    {
        static SnapshotFieldEntry Struct(params SnapshotFieldEntry[] members)
            => new() { Name = "_cell", Type = "Game.Cell", IsValueType = true, Fields = members.ToList() };
        // Floats as members, so the tuple and not a component is what separates the instances.
        KeyDiscoveryResult plain = RunOn(Colliding(i => Struct(FloatF("x", i % 4), FloatF("y", i / 4))));
        Assert.Equal(0.05, ScoreOf(plain, "_cell").TypePrior, 3);
        Assert.Contains("_cell", plain.SuggestedKey);

        KeyDiscoveryResult withRef = RunOn(Colliding(i => Struct(IntF("x", 1), RefF("owner", 0x1000 + i * 16))));
        Assert.DoesNotContain(withRef.SuggestedKey, f => f.StartsWith("_cell", StringComparison.Ordinal));
    }

    [Fact]
    public void Suggest_AName_StaysUsable_WhenSomeInstancesHaveNone()
    {
        // A null string, an empty one, and an unreadable one that has only its address to show.
        static SnapshotFieldEntry Unreadable()
        {
            SnapshotFieldEntry f = TextF("_name", "");
            f.StringValue = null;
            f.StringError = "chars unreadable";
            return f;
        }
        KeyDiscoveryResult r = RunOn(Colliding(i => i == 2 ? Unreadable()
            : TextF("_name", i == 0 ? null : i == 1 ? "" : $"n{i}")));
        Assert.Equal(new[] { "_name" }, r.SuggestedKey);
        Assert.Equal(0.85, ScoreOf(r, "_name").TypePrior, 3);
    }

    [Fact]
    public void Suggest_AFieldThatNeverRepeatsAValue_IsNoKey()
    {
        KeyDiscoveryResult r = RunOn(Colliding(i => IntF("_frame", 100 + i)), Colliding(i => IntF("_frame", 500 + i)));
        Assert.Equal(new[] { "_slot", "_type" }, r.SuggestedKey.Order());
    }

    [Fact]
    public void Suggest_NothingUsable_SuggestsNothing()
    {
        var snap = MakeEnv(MakeClass("Game.Stat", Inst("0x1", RefF("_a", 0x10)), Inst("0x2", RefF("_a", 0x20))));
        KeyDiscoveryResult r = RunOn(snap);
        Assert.Empty(r.SuggestedKey);
        Assert.Contains("No field can serve as a key", r.SuggestedKeyReason);
    }

    // ─── Value fields in use ───────────────────────────────────────────

    [Theory]
    [InlineData("_value")]
    [InlineData("_value.x")]   // a component of the excluded struct's tuple
    public void Suggest_LeavesOutTheValueFields(string excluded)
    {
        KeyDiscoveryResult r = KeyDiscoveryEngine.Run(new KeyDiscoveryQuery
        {
            Snapshots = new[] { Colliding(i => new()
            {
                Name = "_value", Type = "Game.V", Fields = new List<SnapshotFieldEntry> { IntF("x", 1000 + i) },
            }) },
            Assembly = "asm", ClassFqn = "Game.Stat", ExcludedKeyFields = new[] { excluded },
        });
        Assert.Equal(new[] { "_slot", "_type" }, r.SuggestedKey.Order());
        Assert.Contains(r.Fields, f => f.FieldName == "_value.x");   // still listed
    }

    [Theory]
    [InlineData("_pos", "_pos", true)]
    [InlineData("_pos", "_pos.x", true)]
    [InlineData("_pos.x", "_pos", true)]
    [InlineData("_pos.x", "_pos.y", false)]
    [InlineData("_pos", "_position", false)]
    public void SameOrNested_FollowsTheNames(string a, string b, bool expected)
        => Assert.Equal(expected, KeyDiscoveryEngine.SameOrNested(a, b));
}
