// SnapshotValueLocatorEngineTests — locating a class by value.
//
// Covers value-driven class location:
//   * exact match finds the right (class, field)
//   * rarer-match field ranks above a field where every instance equals it
//   * delta mode finds a field whose value set moved by Δ; ignores others
//   * Layer A primitive array element + Layer B inner element hits
//   * numeric tolerance
//   * cross-session (mixed session_id) — found regardless
//   * synthetic classes excluded by default
//   * validation

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class SnapshotValueLocatorEngineTests
{
    // ─── Fixtures ──────────────────────────────────────────────────────

    private static SnapshotEnvelope MakeEnv(string session, params SnapshotClassEntry[] classes)
        => new()
        {
            ServerId = "t", Label = "t",
            CapturedAt = DateTime.UtcNow, CapturedAtUtc = DateTime.UtcNow.ToString("o"),
            GameBuildId = "b1", GameSessionId = session,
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

    private static SnapshotFieldEntry StrF(string name, string v)
        => new() { Name = name, Type = "System.String", StringValue = v };

    private static SnapshotFieldEntry IntArrF(string name, params int[] vals)
    {
        var fe = new SnapshotFieldEntry
        {
            Name = name, Type = "System.Int32[]",
            ArrayElements = new SnapshotArrayElements
            {
                Length = (ulong)vals.Length, Count = vals.Length,
                ElementType = "System.Int32", Elements = new List<SnapshotArrayElement>(),
            },
        };
        for (int i = 0; i < vals.Length; i++)
            fe.ArrayElements.Elements.Add(new SnapshotArrayElement
            {
                Index = i,
                Value = JsonDocument.Parse(vals[i].ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone(),
            });
        return fe;
    }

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

    private static ValueLocatorHit? Find(ValueLocatorResult r, string fqn, string field)
        => r.Hits.FirstOrDefault(h => h.ClassFqn == fqn && h.FieldName == field);

    // ─── Validation ────────────────────────────────────────────────────

    [Fact]
    public void Run_EmptySnapshots_Throws()
    {
        Assert.Throws<ArgumentException>(() => SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = Array.Empty<SnapshotEnvelope>(), ExactValue = "1",
        }));
    }

    [Fact]
    public void Run_ExactModeWithoutValue_Throws()
    {
        var snap = MakeEnv("s1", MakeClass("Game.A", Inst("0x1", IntF("v", 1))));
        Assert.Throws<ArgumentException>(() => SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap },   // no ExactValue, no delta
        }));
    }

    // ─── Exact mode ────────────────────────────────────────────────────

    [Fact]
    public void Exact_FindsFieldCarryingValue()
    {
        var snap = MakeEnv("s1", MakeClass("Mortal.GameStat",
            Inst("0x1", IntF("_propertyID", 101), IntF("_value", 9410)),
            Inst("0x2", IntF("_propertyID", 201), IntF("_value", 1200))));
        var r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410",
        });
        var hit = Find(r, "Mortal.GameStat", "_value");
        Assert.NotNull(hit);
        Assert.Equal(1, hit!.SnapHitCount);
        Assert.Equal("0x1", hit.SampleAddress);
    }

    [Fact]
    public void Exact_RarerMatch_RanksAboveUbiquitousMatch()
    {
        // _money: 1 of 3 instances == 9410 (rare → strong). _cap: all 3 ==
        // 9410 (ubiquitous → weak). Rarer field must rank first.
        var snap = MakeEnv("s1", MakeClass("Game.Stat",
            Inst("0x1", IntF("_money", 9410), IntF("_cap", 9410)),
            Inst("0x2", IntF("_money", 10),   IntF("_cap", 9410)),
            Inst("0x3", IntF("_money", 20),   IntF("_cap", 9410))));
        var r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410",
        });
        Assert.Equal("_money", r.Hits[0].FieldName);
        Assert.True(Find(r, "Game.Stat", "_money")!.MatchRarity <
                    Find(r, "Game.Stat", "_cap")!.MatchRarity);
    }

    [Fact]
    public void Exact_StringValue_MatchesRawOrRendered()
    {
        var snap = MakeEnv("s1", MakeClass("Game.Item",
            Inst("0x1", StrF("_name", "Money"))));
        var rawHit = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "Money",
        });
        Assert.NotNull(Find(rawHit, "Game.Item", "_name"));
        var quotedHit = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "\"Money\"",
        });
        Assert.NotNull(Find(quotedHit, "Game.Item", "_name"));
    }

    [Fact]
    public void Exact_NumericTolerance_MatchesNearbyFloat()
    {
        var snap = MakeEnv("s1", MakeClass("Game.Stat", Inst("0x1", FloatF("_hp", 9410.3))));

        var noTol = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410",
        });
        Assert.Null(Find(noTol, "Game.Stat", "_hp"));   // 9410 != 9410.3

        var withTol = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410", NumericTolerance = 0.5,
        });
        Assert.NotNull(Find(withTol, "Game.Stat", "_hp"));
    }

    [Fact]
    public void Exact_CrossSession_FoundRegardless()
    {
        // Different session ids + different addresses — engine keys on values.
        var s1 = MakeEnv("sessA", MakeClass("Game.Stat", Inst("0x1000", IntF("_money", 9410))));
        var s2 = MakeEnv("sessB", MakeClass("Game.Stat", Inst("0xFFFF", IntF("_money", 9410))));
        var r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { s1, s2 }, ExactValue = "9410",
        });
        Assert.Equal(2, Find(r, "Game.Stat", "_money")!.SnapHitCount);
    }

    [Fact]
    public void Exact_SyntheticClass_ExcludedByDefault_IncludedOnToggle()
    {
        var snap = MakeEnv("s1",
            MakeClass("Game.Real", Inst("0x1", IntF("v", 9410))),
            MakeClass("<>c__Hidden", Inst("0x2", IntF("v", 9410))));

        var def = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410",
        });
        Assert.NotNull(Find(def, "Game.Real", "v"));
        Assert.Null(Find(def, "<>c__Hidden", "v"));

        var inc = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410", IncludeSynthetic = true,
        });
        Assert.NotNull(Find(inc, "<>c__Hidden", "v"));
    }

    // ─── Array elements ────────────────────────────────────────────────

    [Fact]
    public void Exact_LayerAPrimitiveArrayElement_Hit()
    {
        var snap = MakeEnv("s1", MakeClass("Game.Bag",
            Inst("0x1", IntArrF("_inv", 1, 2, 9410))));

        var off = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410",   // arrays off → no element sweep
        });
        Assert.Null(Find(off, "Game.Bag", "_inv[]"));

        var on = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410", IncludeArrayElements = true,
        });
        var hit = Find(on, "Game.Bag", "_inv[]");
        Assert.NotNull(hit);
        Assert.True(hit!.InArrayElement);
    }

    [Fact]
    public void Exact_LayerBInnerElementField_Hit()
    {
        var snap = MakeEnv("s1", MakeClass("Mortal.GameStat",
            Inst("0x1", RefArrayF("_arr",
                new[] { IntF("_propertyID", 101), IntF("_amount", 9410) },
                new[] { IntF("_propertyID", 102), IntF("_amount", 7) }))));
        var r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap }, ExactValue = "9410", IncludeArrayElements = true,
        });
        var hit = Find(r, "Mortal.GameStat", "_arr[]._amount");
        Assert.NotNull(hit);
        Assert.True(hit!.InArrayElement);
    }

    // ─── Delta mode ────────────────────────────────────────────────────

    [Fact]
    public void Delta_FindsFieldWhoseSetMovedByDelta_IgnoresOthers()
    {
        // _money set moves 10160 → 9410 (Δ -750). _frame set 5 → 9 doesn't.
        var s1 = MakeEnv("s1", MakeClass("Game.Stat",
            Inst("a1", IntF("_money", 10160), IntF("_frame", 5)),
            Inst("a2", IntF("_money", 1200),  IntF("_frame", 5))));
        var s2 = MakeEnv("s1", MakeClass("Game.Stat",
            Inst("b1", IntF("_money", 9410),  IntF("_frame", 9)),
            Inst("b2", IntF("_money", 1200),  IntF("_frame", 9))));

        var r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { s1, s2 }, SnapA = 0, SnapB = 1, Delta = -750,
        });
        var money = Find(r, "Game.Stat", "_money");
        Assert.NotNull(money);
        Assert.Equal("10160 → 9410", money!.SampleValue);
        Assert.Null(Find(r, "Game.Stat", "_frame"));
    }

    [Fact]
    public void Delta_SameSnapIndices_Throws()
    {
        var snap = MakeEnv("s1", MakeClass("Game.Stat", Inst("0x1", IntF("v", 1))));
        Assert.Throws<ArgumentException>(() => SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { snap, snap }, SnapA = 0, SnapB = 0, Delta = 1,
        }));
    }

    private static SnapshotFieldEntry NumF(string type, string raw)
        => new() { Name = "v", Type = type, Value = JsonDocument.Parse(raw).RootElement.Clone() };

    private static ValueLocatorHit? MovedFrom(string type, string from, string to, TypedNumber delta,
                                              double? tolerance = null)
        => Find(SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[]
            {
                MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", NumF(type, from)))),
                MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", NumF(type, to)))),
            },
            SnapA = 0, SnapB = 1, Delta = delta, NumericTolerance = tolerance,
        }), "Game.Unit", "v");

    private static string Raw(float f) => ((double)f).ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(10.1f, 10.4f, 0.3, true)]
    [InlineData(5000.1f, 5000.4f, 0.3, true)]
    [InlineData(99.9f, 89.8f, -10.1, true)]
    [InlineData(24.86f, 24.86f + 553.72f, 553.72, true)]
    [InlineData(10.1f, 10.41f, 0.3, false)]
    [InlineData(10.1f, 10.3999f, 0.3, false)]
    [InlineData(5000.1f, 5000.4f, 0.301, false)]
    [InlineData(5f, 5f, 0.0000005, false)]             // it did not move
    [InlineData(0.0000001f, 0.0000003f, 0.0000005, false)]
    [InlineData(10000000f, 9999998f, -1, false)]
    public void Delta_OfAFloat_IsWhatItsTwoValuesShow(float from, float to, double delta, bool found)
        => Assert.Equal(found, MovedFrom("System.Single", Raw(from), Raw(to), delta) is not null);

    [Theory]
    [InlineData("10.1", "10.4", 0.3, true)]
    [InlineData("10000000000.1", "10000000000.4", 0.3, true)]
    [InlineData("10.1", "10.4000005", 0.3, false)]
    [InlineData("100", "99.70000000000002", -0.3, true)]    // three steps of -0.1
    [InlineData("99.70000000000002", "100", 0.3, true)]
    [InlineData("1000000000000000.5", "1000000000000001.25", 0.5, false)]
    [InlineData("5", "5", 0.0000005, false)]
    public void Delta_OfADouble_IsWhatItsTwoValuesShow(string from, string to, double delta, bool found)
        => Assert.Equal(found, MovedFrom("System.Double", from, to, delta) is not null);

    [Theory]
    [InlineData("10.1", "10.4", 0.2, 0.1, true)]
    [InlineData("0", "0.1", 0, 0.1, true)]
    [InlineData("10.1", "10.4", 0.2, 0.09, false)]
    [InlineData("10.1", "10.4", 0.3, 0, true)]
    public void Delta_TheToleranceReachesItsTypedEnds(string from, string to, double delta, double tolerance, bool found)
    {
        string Held(string s) => Raw(float.Parse(s, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(found, MovedFrom("System.Single", Held(from), Held(to), delta, tolerance) is not null);
        Assert.Equal(found, MovedFrom("System.Double", from, to, delta, tolerance) is not null);
    }

    [Theory]
    [InlineData("638000000000000001", "638000000000000002", 1, null, true)]
    [InlineData("638000000000000001", "638000000000000003", 1, null, false)]
    [InlineData("-9223372036854775808", "-9223372036854775807", 1, null, true)]
    [InlineData("638000000000000001", "638000000000000004", 1, 2.0, true)]
    [InlineData("638000000000000001", "638000000000000005", 1, 2.0, false)]
    [InlineData("5", "6", 0.9999999, null, false)]
    [InlineData("5", "6", 0.5, 0.5, true)]
    public void Delta_OfIntegers_IsExact(string from, string to, double delta, double? tolerance, bool found)
        => Assert.Equal(found, MovedFrom("System.Int64", from, to, delta, tolerance) is not null);

    [Theory]
    [InlineData("9007199254740993")]
    [InlineData("9007199254740993.0")]
    [InlineData("9.007199254740993e15")]
    public void Delta_ABigTypedInteger_IsNotItsNeighbour(string text)
    {
        Assert.True(TypedNumber.TryParse(text, out TypedNumber typed));
        ValueLocatorHit? hit = MovedFrom("System.Int64", "1", "9007199254740994", typed);
        Assert.Equal("1 → 9007199254740994", hit?.SampleValue);
        Assert.Null(MovedFrom("System.Int64", "1", "9007199254740993", typed));
    }

    [Fact]
    public void Delta_OfAFloatArrayElement_AllowsItsRounding()
    {
        SnapshotEnvelope Snap(float held)
        {
            SnapshotFieldEntry arr = IntArrF("speeds", 0);
            arr.ArrayElements!.ElementType = "System.Single";
            arr.ArrayElements.Elements[0].Value = NumF("System.Single", Raw(held)).Value;
            return MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", arr)));
        }
        ValueLocatorResult r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { Snap(5000.1f), Snap(5000.4f) },
            SnapA = 0, SnapB = 1, Delta = 0.3, IncludeArrayElements = true,
        });
        Assert.NotNull(Find(r, "Game.Unit", "speeds[]"));
    }

    // ─── Struct components, and numbers written another way ────────────

    private static SnapshotFieldEntry StructF(string name, params SnapshotFieldEntry[] members)
        => new() { Name = name, Type = "Game.Vec", Fields = members.ToList() };

    private static ValueLocatorResult Exact(string value, params SnapshotFieldEntry[] fields)
        => SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots  = new[] { MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", fields), Inst("0x2", IntF("other", 1)))) },
            ExactValue = value, IncludeArrayElements = true,
        });

    [Fact]
    public void Exact_FindsAStructComponent()
        => Assert.NotNull(Find(Exact("77", StructF("pos", IntF("x", 5), StructF("inner", IntF("deep", 77)))),
                               "Game.Unit", "pos.inner.deep"));

    [Fact]
    public void Exact_FindsAStructComponent_OfAnArrayElement()
        => Assert.NotNull(Find(Exact("77", RefArrayF("items", new[] { StructF("slot", IntF("count", 77)) })),
                               "Game.Unit", "items[].slot.count"));

    [Theory]
    [InlineData("9410")]
    [InlineData("9410.0")]
    [InlineData("9,410")]
    public void Exact_ANumberMatchesByValue(string typed)
    {
        ValueLocatorResult r = Exact(typed, FloatF("f", 9410.0), IntF("i", 9410), FloatF("near", 9410.5));
        Assert.NotNull(Find(r, "Game.Unit", "f"));
        Assert.NotNull(Find(r, "Game.Unit", "i"));
        Assert.Null(Find(r, "Game.Unit", "near"));
    }

    [Theory]
    [InlineData("-7,5", -75)]
    [InlineData("1,5", 15)]
    [InlineData("12,34", 1234)]
    public void Exact_ADecimalComma_IsNoThousandsSeparator(string typed, int notThis)
        => Assert.Null(Find(Exact(typed, IntF("i", notThis)), "Game.Unit", "i"));

    [Fact]
    public void Exact_ABigInteger_DoesNotMatchItsNeighbour()
    {
        SnapshotFieldEntry Long(string name, string v) => new()
        {
            Name = name, Type = "System.Int64", Value = JsonDocument.Parse(v).RootElement.Clone(),
        };
        foreach (string typed in new[] { "9007199254740993", "9,007,199,254,740,993", "9007199254740993.0", "9.007199254740993e15" })
        {
            ValueLocatorResult r = Exact(typed, Long("same", "9007199254740993"), Long("next", "9007199254740992"));
            Assert.NotNull(Find(r, "Game.Unit", "same"));
            Assert.Null(Find(r, "Game.Unit", "next"));
        }
    }

    [Theory]
    [InlineData("638000000000000001", "638000000000000003", 2, true)]
    [InlineData("638000000000000001", "638000000000000004", 2, false)]
    [InlineData("9007199254740993",   "9007199254740991",   1, false)]
    [InlineData("-9223372036854775807", "-9223372036854775808", 1, true)]
    public void Exact_TheToleranceAroundABigInteger_IsExact(string typed, string held, double tolerance, bool found)
    {
        ValueLocatorResult r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots  = new[] { MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", NumF("System.Int64", held)))) },
            ExactValue = typed, NumericTolerance = tolerance,
        });
        Assert.Equal(found, Find(r, "Game.Unit", "v") is not null);
    }

    [Fact]
    public void Exact_ABigDouble_IsFoundByItsValue()
    {
        ValueLocatorResult r = Exact("1e20", NumF("System.Double", "100000000000000000000.0"));
        Assert.NotNull(Find(r, "Game.Unit", "v"));
    }

    [Theory]
    [InlineData("1.1", 1.1f)]
    [InlineData("99.9", 99.9f)]
    [InlineData("1e20", 1e20f)]
    public void Exact_ATypedDecimal_FindsTheFloatItRoundsTo(string typed, float held)
    {
        SnapshotFieldEntry asDouble = FloatF("d", held);
        asDouble.Type = "System.Double";
        ValueLocatorResult r = Exact(typed, FloatF("f", held), asDouble);
        Assert.NotNull(Find(r, "Game.Unit", "f"));
        Assert.Null(Find(r, "Game.Unit", "d"));
    }

    [Fact]
    public void Exact_ATypedDecimal_FindsAFloatArrayElement()
    {
        SnapshotFieldEntry arr = IntArrF("speeds", 0);
        arr.ArrayElements!.ElementType = "System.Single";
        arr.ArrayElements.Elements[0].Value = FloatF("x", 1.1f).Value;
        Assert.NotNull(Find(Exact("1.1", arr), "Game.Unit", "speeds[]"));
    }

    [Fact]
    public void Exact_ZeroTolerance_IsNoStricterThanNone()
    {
        ValueLocatorResult r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots  = new[] { MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", FloatF("f", 1.1f)))) },
            ExactValue = "1.1", NumericTolerance = 0,
        });
        Assert.NotNull(Find(r, "Game.Unit", "f"));
    }

    [Theory]
    [InlineData("0.9", 1.0f, true)]
    [InlineData("0.9", 0.8f, true)]
    [InlineData("0.9", 1.01f, false)]
    [InlineData("10", 10.1f, true)]
    [InlineData("10", 9.9f, true)]
    [InlineData("10", 10.11f, false)]
    public void Exact_TheToleranceReachesItsTypedEnds(string typed, float held, bool found)
    {
        ValueLocatorResult r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots  = new[] { MakeEnv("s1", MakeClass("Game.Unit", Inst("0x1", FloatF("f", held)))) },
            ExactValue = typed, NumericTolerance = 0.1,
        });
        Assert.Equal(found, Find(r, "Game.Unit", "f") is not null);
    }

    [Fact]
    public void Exact_AnArrayIsFoundByItsAddress_AndShownByItsLength()
    {
        SnapshotFieldEntry arr = IntArrF("slots", 7, 8);
        arr.Ptr = "0xA0";
        Assert.Equal("[2 elements, captured 2]", Find(Exact("0xA0", arr), "Game.Unit", "slots")?.SampleValue);
    }
}
