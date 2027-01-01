// ClassInterestEngineTests — class interest ranking.
//
// Covers the unsupervised "likely game-state" ranking:
//   * a stable-key + drifting-value class ranks above a constant class
//   * volatility is 0 for a constant value field, >0 for a drifting one
//   * interestingness = bestKeyScore * maxVolatility
//   * top value fields surface the drifting field
//   * validation

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class ClassInterestEngineTests
{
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

    private static ClassInterestCandidate Cand(string fqn)
        => new() { Assembly = "asm", ClassFqn = fqn };

    private static ClassInterestRow RowFor(List<ClassInterestRow> rows, string fqn)
        => rows.Single(r => r.ClassFqn == fqn);

    // ─── Validation ────────────────────────────────────────────────────

    [Fact]
    public void Run_EmptySnapshots_Throws()
    {
        Assert.Throws<ArgumentException>(() => ClassInterestEngine.Run(new ClassInterestQuery
        {
            Snapshots = Array.Empty<SnapshotEnvelope>(),
            Candidates = new[] { Cand("X") },
        }));
    }

    // ─── Ranking ───────────────────────────────────────────────────────

    [Fact]
    public void Run_DriftingValueClass_RanksAboveConstantClass()
    {
        // Game.Money: _id is a stable unique key, _money drifts per key.
        // Game.Const: _id stable unique key, _const never changes.
        var s1 = MakeEnv(
            MakeClass("Game.Money",
                Inst("0x1", IntF("_id", 1), IntF("_money", 100)),
                Inst("0x2", IntF("_id", 2), IntF("_money", 200))),
            MakeClass("Game.Const",
                Inst("0xC1", IntF("_id", 1), IntF("_const", 9)),
                Inst("0xC2", IntF("_id", 2), IntF("_const", 9))));
        var s2 = MakeEnv(
            MakeClass("Game.Money",
                Inst("0x3", IntF("_id", 1), IntF("_money", 150)),
                Inst("0x4", IntF("_id", 2), IntF("_money", 260))),
            MakeClass("Game.Const",
                Inst("0xC3", IntF("_id", 1), IntF("_const", 9)),
                Inst("0xC4", IntF("_id", 2), IntF("_const", 9))));

        var rows = ClassInterestEngine.Run(new ClassInterestQuery
        {
            Snapshots = new[] { s1, s2 },
            Candidates = new[] { Cand("Game.Money"), Cand("Game.Const") },
        });

        var money = RowFor(rows, "Game.Money");
        var konst = RowFor(rows, "Game.Const");

        Assert.True(money.MaxVolatility > 0.99, $"money should drift, vol={money.MaxVolatility}");
        Assert.Equal(0.0, konst.MaxVolatility, 5);          // constant → no drift
        Assert.True(money.InterestScore > konst.InterestScore);
        Assert.Equal("Game.Money", rows[0].ClassFqn);       // sorted interest desc
        Assert.Contains("_money", money.TopValueFieldsList);
        Assert.Equal(money.BestKeyScore * money.MaxVolatility, money.InterestScore, 6);
    }

    [Fact]
    public void Run_ConstantClass_HasZeroInterest()
    {
        var s1 = MakeEnv(MakeClass("Game.Const",
            Inst("0x1", IntF("_id", 1), IntF("_const", 9)),
            Inst("0x2", IntF("_id", 2), IntF("_const", 9))));
        var s2 = MakeEnv(MakeClass("Game.Const",
            Inst("0x3", IntF("_id", 1), IntF("_const", 9)),
            Inst("0x4", IntF("_id", 2), IntF("_const", 9))));

        var rows = ClassInterestEngine.Run(new ClassInterestQuery
        {
            Snapshots = new[] { s1, s2 }, Candidates = new[] { Cand("Game.Const") },
        });
        var konst = RowFor(rows, "Game.Const");
        Assert.Equal(0.0, konst.MaxVolatility, 5);
        Assert.Equal(0.0, konst.InterestScore, 5);
        Assert.Empty(konst.TopValueFieldsList);   // no drifting field to surface
    }

    [Fact]
    public void Run_PartialDrift_VolatilityIsFraction()
    {
        // Two keys; only key 1's _hp changes across snaps, key 2 is steady.
        // vol(_hp) = 1 of 2 multi-snap keys changed = 0.5.
        var s1 = MakeEnv(MakeClass("Game.Unit",
            Inst("0x1", IntF("_id", 1), IntF("_hp", 100)),
            Inst("0x2", IntF("_id", 2), IntF("_hp", 50))));
        var s2 = MakeEnv(MakeClass("Game.Unit",
            Inst("0x3", IntF("_id", 1), IntF("_hp", 80)),
            Inst("0x4", IntF("_id", 2), IntF("_hp", 50))));

        var rows = ClassInterestEngine.Run(new ClassInterestQuery
        {
            Snapshots = new[] { s1, s2 }, Candidates = new[] { Cand("Game.Unit") },
        });
        Assert.Equal(0.5, RowFor(rows, "Game.Unit").MaxVolatility, 5);
    }

    [Fact]
    public void Run_StructComponents_AreKeysAndValuesToo()
    {
        static SnapshotFieldEntry Struct(string name, SnapshotFieldEntry member)
            => new() { Name = name, Type = "Game.S", Fields = new List<SnapshotFieldEntry> { member } };
        SnapshotEnvelope Env(int a, int b) => MakeEnv(MakeClass("Game.Unit",
            Inst("0x1", Struct("_id", IntF("raw", 1)), Struct("_stat", IntF("hp", a))),
            Inst("0x2", Struct("_id", IntF("raw", 2)), Struct("_stat", IntF("hp", b)))));

        List<ClassInterestRow> rows = ClassInterestEngine.Run(new ClassInterestQuery
        {
            Snapshots = new[] { Env(100, 200), Env(150, 260) }, Candidates = new[] { Cand("Game.Unit") },
        });

        ClassInterestRow row = RowFor(rows, "Game.Unit");
        Assert.True(row.InterestScore > 0);
        Assert.Contains(row.TopValueFieldsList, f => f.Contains("_stat.hp"));
    }

    // ─── Keys shared by several instances ──────────────────────────────

    /// <summary>64 instances, _group x4 and four 2-valued fields: no three of them are unique.</summary>
    private static SnapshotEnvelope Table(Func<int, int> d)
        => MakeEnv(MakeClass("Game.Table", Enumerable.Range(0, 64).Select(i => Inst($"0x{i:X}",
            IntF("_group", i / 16), IntF("_a", i & 1), IntF("_b", i >> 1 & 1),
            IntF("_c", i >> 2 & 1), IntF("_d", d(i)))).ToArray()));

    private static ClassInterestRow RankTable(params SnapshotEnvelope[] snaps)
        => RowFor(ClassInterestEngine.Run(new ClassInterestQuery
        {
            Snapshots = snaps, Candidates = new[] { Cand("Game.Table") },
        }), "Game.Table");

    [Fact]
    public void Run_InstancesSharingAKey_AreNoChangeOverTime()
    {
        static int D(int i) => i >> 3 & 1;
        ClassInterestRow row = RankTable(Table(D), Table(D), Table(D));
        Assert.Equal(3, row.KeyFields.Count);
        Assert.Equal(0.0, row.MaxVolatility, 5);
        Assert.Empty(row.TopValueFieldsList);
    }

    [Fact]
    public void Run_AChangeUnderASharedKey_IsSeen()
    {
        // _d moves in group 0 alone, and back again in the last snapshot.
        static int D(int i) => i >> 3 & 1;
        static int Moved(int i) => i < 16 ? D(i) + 7 : D(i);
        ClassInterestRow row = RankTable(Table(D), Table(Moved), Table(D));
        Assert.DoesNotContain("_d", row.KeyFields);
        Assert.Equal(new[] { "_d" }, row.TopValueFieldsList);
        Assert.Equal(0.25, row.MaxVolatility, 5);
    }

    private static SnapshotFieldEntry Ref(long a) => new() { Name = "_owner", Type = "Game.P", Ptr = $"0x{a:X16}" };

    private static SnapshotEnvelope NoKeyEnv(string session, int hp)
    {
        SnapshotEnvelope e = MakeEnv(MakeClass("Game.Table",
            Inst("0x1", Ref(0x10), IntF("_hp", hp)), Inst("0x2", Ref(0x20), IntF("_hp", hp + 1))));
        return new()
        {
            ServerId = "t", Label = "t", GameBuildId = "b1", GameSessionId = session,
            Classes = e.Classes, ClassesLoaded = true,
        };
    }

    [Theory]
    [InlineData("s1", "s2")]
    [InlineData("", "")]     // sessions nobody recorded may differ
    public void Run_NoUsableKey_AcrossSessions_ScoresZero(string first, string second)
    {
        ClassInterestRow row = RankTable(NoKeyEnv(first, 100), NoKeyEnv(second, 200));
        Assert.Empty(row.KeyFields);
        Assert.Equal(0.0, row.InterestScore, 5);
    }

    [Fact]
    public void Run_NoUsableKey_InOneSession_FollowsTheAddress()
    {
        ClassInterestRow row = RankTable(NoKeyEnv("s1", 100), NoKeyEnv("s1", 200));
        Assert.Empty(row.KeyFields);
        Assert.Equal(1.0, row.MaxVolatility, 5);
        Assert.True(row.InterestScore > 0);
        Assert.Equal(new[] { "_hp" }, row.TopValueFieldsList);
    }

    [Theory]
    [InlineData("0x1")]
    [InlineData("0x9")]   // loaded again somewhere else
    public void Run_TheOnlyInstance_NeedsNoKey(string secondAddress)
    {
        static SnapshotEnvelope Env(string at, int gold)
            => MakeEnv(MakeClass("Game.Table", Inst(at, Ref(0x10), IntF("_gold", gold))));
        ClassInterestRow row = RankTable(Env("0x1", 1000), Env(secondAddress, 900));
        Assert.Empty(row.KeyFields);
        Assert.True(row.InterestScore > 0);
        Assert.Equal(new[] { "_gold" }, row.TopValueFieldsList);
    }

    [Fact]
    public void Run_ANumberThatChanges_StaysOutOfTheKey()
    {
        // 20 enemies of 4 types; half of them lose hp, which alone would tell them apart.
        static SnapshotEnvelope Env(int lost) => MakeEnv(MakeClass("Game.Table", Enumerable.Range(0, 20)
            .Select(i => Inst($"0x{i + 1:X}", IntF("_type", i % 4), IntF("_hp", 100 + i - (i % 2) * lost))).ToArray()));
        ClassInterestRow row = RankTable(Env(0), Env(50));
        Assert.Equal(new[] { "_type" }, row.KeyFields);
        Assert.Equal(new[] { "_hp" }, row.TopValueFieldsList);
        Assert.True(row.InterestScore > 0);
    }

    [Theory]
    [InlineData("_state")]
    [InlineData("_scene")]
    [InlineData("_sceneName")]   // named as an identifier is, yet there is no other object
    public void Run_TheOnlyInstance_ChangesUnderNoChangingKey(string other)
    {
        SnapshotFieldEntry Other(int v) => other == "_state"
            ? new() { Name = other, Type = "Game.State", IsEnum = true, Value = IntF(other, v).Value }
            : new() { Name = other, Type = "System.String", StringValue = $"s{v}" };
        SnapshotEnvelope Env(int v, int hp) => MakeEnv(MakeClass("Game.Table", Inst("0x1", Other(v), IntF("_hp", hp))));
        ClassInterestRow row = RankTable(Env(0, 100), Env(1, 80), Env(1, 80));
        Assert.Equal(new[] { "_hp" }, row.TopValueFieldsList);
        Assert.True(row.InterestScore > 0);
    }

    [Theory]
    [InlineData("_keyCount")]
    [InlineData("_coins")]
    public void Run_ACount_IsNoIdentifier_WhateverItsName(string name)
    {
        SnapshotEnvelope Env(int first) => MakeEnv(MakeClass("Game.Table",
            Inst("0x1", IntF(name, first)), Inst("0x2", IntF(name, 7))));
        Assert.True(RankTable(Env(3), Env(4)).InterestScore > 0);
    }

    [Fact]
    public void Run_ATableLoadedAgain_IsNoChange()
    {
        // The same 20 rows, in the second snapshot moved so that each address but one is new.
        static SnapshotEnvelope Env(int shift) => MakeEnv(MakeClass("Game.Table", Enumerable.Range(0, 20)
            .Select(i => Inst($"0x{i + shift:X}", IntF("_level", i), IntF("_expNeeded", i * 100))).ToArray()));
        ClassInterestRow row = RankTable(Env(1), Env(20));
        Assert.NotEmpty(row.KeyFields);
        Assert.Equal(0.0, row.InterestScore, 5);
    }

    [Fact]
    public void Run_AnId_StaysTheKey_WhenAnAddressWasTakenOver()
    {
        static SnapshotEnvelope Env(int thirdId, int hp) => MakeEnv(MakeClass("Game.Table",
            Inst("0x1", IntF("_unitId", 1), IntF("_hp", hp)), Inst("0x2", IntF("_unitId", 2), IntF("_hp", 50)),
            Inst("0x3", IntF("_unitId", thirdId), IntF("_hp", 50))));
        Assert.Equal(new[] { "_unitId" }, RankTable(Env(3, 90), Env(4, 80)).KeyFields);
    }
}
