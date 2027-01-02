// PivotViewModelTests — Class Pivot tab view model.
//
// Covers the ViewModel layer above PivotEngine:
//   * SelectionRows mirror the shared snapshot pool in capture order
//   * Include-state survives pool resync
//   * Preflight rejects empty class FQN / key fields / value fields
//   * Class FQN not in any snap → friendly error, not exception
//   * Cross-session banner reads as "feature" (pivot is built for it),
//     cross-build banner stays a warning
//   * End-to-end killer use case — money tracking across drifting
//     instance addresses across multiple sessions
//   * Compound key disambiguates collisions; HasCollision row marker
//   * Clipboard hooks fire the registered delegate
//   * KnownClasses + KnownFieldNames refresh after Run from hydrated
//     snapshots
//   * Multi-value-field trajectory display renders one line per field

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class PivotViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public PivotViewModelTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _tempDir = Path.Combine(Path.GetTempPath(), "PivotVmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    // ─── Fixture helpers ───────────────────────────────────────────────

    private (SnapshotViewModel snap, PivotViewModel pivot) BuildVms()
    {
        var settings = new UserSettings
        {
            SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
            AutoSaveSnapshots       = false,
            AutoPruneThresholdBytes = 0,
        };
        var pipe    = new PipeClient(pipeName: "tests-never-connect");
        var backend = new BackendAdapter(pipe);
        var logger  = new FileLogger(Path.Combine(_tempDir, "logs-" + Guid.NewGuid().ToString("N")));
        var settingsStore = new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), logger);
        var snap  = new SnapshotViewModel(backend, logger, settingsStore, settings);
        var pivot = new PivotViewModel(snap, logger);
        return (snap, pivot);
    }

    private static SnapshotEnvelope MakeEnv(
        string label, string buildId, string sessionId, string capturedAtUtc,
        params SnapshotClassEntry[] classes)
        => MakeEnv(label, buildId, sessionId, capturedAtUtc, string.Empty, classes);

    private static SnapshotEnvelope MakeEnv(
        string label, string buildId, string sessionId, string capturedAtUtc, string codeId,
        params SnapshotClassEntry[] classes)
    {
        return new SnapshotEnvelope
        {
            ServerId       = label,
            Label          = label,
            CapturedAt     = DateTime.UtcNow,
            CapturedAtUtc  = capturedAtUtc,
            GameBuildId    = buildId,
            GameCodeId     = codeId,
            GameSessionId  = sessionId,
            TotalClasses   = classes.Length,
            TotalInstances = classes.Sum(c => c.Instances?.Count ?? 0),
            Classes        = classes.ToList(),
            ClassesLoaded  = true,
        };
    }

    private static SnapshotClassEntry MakeClass(
        string fqn, string assembly,
        params SnapshotInstanceEntry[] instances)
    {
        int dot = fqn.LastIndexOf('.');
        string ns   = dot >= 0 ? fqn.Substring(0, dot) : string.Empty;
        string name = dot >= 0 ? fqn.Substring(dot + 1) : fqn;
        return new SnapshotClassEntry
        {
            Assembly  = assembly,
            Namespace = ns,
            Name      = name,
            Instances = instances.ToList(),
        };
    }

    private static SnapshotInstanceEntry MakeInstance(
        string address, params (string name, string type, object? value)[] fields)
    {
        var inst = new SnapshotInstanceEntry { Address = address };
        foreach (var (name, type, value) in fields)
        {
            var fe = new SnapshotFieldEntry { Name = name, Type = type };
            switch (value)
            {
                case int or long:
                    fe.Value = JsonDocument.Parse(((IFormattable)value).ToString(null, System.Globalization.CultureInfo.InvariantCulture))
                                          .RootElement.Clone();
                    break;
                case string s:
                    fe.StringValue = s;
                    break;
                case null:
                    break;
                default:
                    throw new ArgumentException($"Unhandled value type {value.GetType()}");
            }
            inst.Fields.Add(fe);
        }
        return inst;
    }

    // ─── Layer B (29f-4) array-element fixtures ────────────────────────

    private static SnapshotFieldEntry MakeFieldEntry(string name, string type, object? value)
    {
        var fe = new SnapshotFieldEntry { Name = name, Type = type };
        switch (value)
        {
            case int i:
                fe.Value = JsonDocument.Parse(i.ToString(System.Globalization.CultureInfo.InvariantCulture))
                                      .RootElement.Clone();
                break;
            case string s: fe.StringValue = s; break;
            case null: break;
            default: throw new ArgumentException($"Unhandled value type {value.GetType()}");
        }
        return fe;
    }

    private static SnapshotArrayElement Elem(string addr,
        params (string name, string type, object? value)[] fields)
        => new()
        {
            Address = addr, Ptr = addr,
            Fields = fields.Select(f => MakeFieldEntry(f.name, f.type, f.value)).ToList(),
        };

    private static SnapshotArrayElement ElemNoFields(string addr)
        => new() { Address = addr, Ptr = addr };   // pre-Layer-B / primitive slot

    /// <summary>Instance with optional owner fields + a reference-array
    /// field whose elements carry inner Fields (Layer B).</summary>
    private static SnapshotInstanceEntry MakeInstanceWithArray(
        string address, string arrayFieldName, string elementType,
        SnapshotArrayElement[] elements,
        params (string name, string type, object? value)[] ownerFields)
    {
        var inst = MakeInstance(address, ownerFields);
        inst.Fields.Add(new SnapshotFieldEntry
        {
            Name = arrayFieldName, Type = elementType + "[]",
            ArrayElements = new SnapshotArrayElements
            {
                Length = (ulong)elements.Length, Count = elements.Length,
                ElementType = elementType, ElementSize = 8, IsPointer = true,
                Elements = elements.ToList(),
            },
        });
        return inst;
    }

    // ─── Selection sync + ordering ─────────────────────────────────────

    [Fact]
    public void SelectionRows_MirrorPoolInCaptureOrder()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("C", "b1", "s1", "2026-05-29T12:00:00Z"));
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z"));
        snap.Snapshots.Add(MakeEnv("B", "b1", "s1", "2026-05-29T11:00:00Z"));

        Assert.Equal(new[] { "A", "B", "C" },
            pivot.SelectionRows.Select(r => r.Snapshot.Label));
        Assert.All(pivot.SelectionRows, r => Assert.True(r.Include));
    }

    [Fact]
    public void SelectionRows_PreserveIncludeFlagOnPoolChange()
    {
        var (snap, pivot) = BuildVms();
        var a = MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z");
        snap.Snapshots.Add(a);
        pivot.SelectionRows[0].Include = false;

        snap.Snapshots.Add(MakeEnv("B", "b1", "s1", "2026-05-29T11:00:00Z"));

        var aRow = pivot.SelectionRows.Single(r => ReferenceEquals(r.Snapshot, a));
        Assert.False(aRow.Include);
    }

    // ─── Preflight ─────────────────────────────────────────────────────

    [Fact]
    public async Task Run_NoSelectedSnapshots_ReportsError()
    {
        var (_, pivot) = BuildVms();
        pivot.ClassFqn        = "Foo";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "v";
        await pivot.RunAsync();
        Assert.Contains("at least 1 snapshot", pivot.ErrorMessage);
    }

    [Fact]
    public async Task Run_MissingClassFqn_ReportsError()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z"));
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "v";
        await pivot.RunAsync();
        Assert.Contains("Class FQN is required", pivot.ErrorMessage);
    }

    [Fact]
    public async Task Run_EmptyKeyOrValueFields_ReportsError()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z"));
        pivot.ClassFqn        = "Foo";
        pivot.ValueFieldsText = "v";   // key empty
        await pivot.RunAsync();
        Assert.Contains("key field", pivot.ErrorMessage);

        pivot.ErrorMessage     = string.Empty;
        pivot.KeyFieldsText    = "id";
        pivot.ValueFieldsText  = string.Empty;
        await pivot.RunAsync();
        Assert.Contains("value field", pivot.ErrorMessage);
    }

    [Fact]
    public async Task Run_ClassNotInAnySnapshot_FriendlyError()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.RealClass", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1)))));
        pivot.ClassFqn        = "Game.MissingClass";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "id";

        await pivot.RunAsync();
        Assert.Contains("not found in any selected snapshot", pivot.ErrorMessage);
        Assert.Empty(pivot.Results);
    }

    // ─── Field names that are in no snapshot ───────────────────────────

    private async Task<PivotViewModel> PivotStatAsync(string keys, string values)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm", MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32", 10)))));
        // A field that came with a later version of the class is not missing.
        snap.Snapshots.Add(MakeEnv("B", "b1", "s1", "2026-05-29T11:00:00Z",
            MakeClass("Game.Stat", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32", 20), ("mp", "System.Int32", 5)))));
        pivot.ClassFqn        = "Game.Stat";
        pivot.KeyFieldsText   = keys;
        pivot.ValueFieldsText = values;
        await pivot.RunAsync();
        return pivot;
    }

    [Theory]
    [InlineData("id", "hp, mp", null)]
    [InlineData("id", "Hp", "value 'Hp'")]
    [InlineData("id, nope", "hp, hq, hr", "key 'nope'; value 'hq', 'hr'")]
    public async Task Run_AFieldNameOfNoSnapshot_IsNamedNextToTheResult(string keys, string values, string? named)
    {
        PivotViewModel pivot = await PivotStatAsync(keys, values);

        Assert.Empty(pivot.ErrorMessage);
        Assert.Single(pivot.Results);
        if (named is null) Assert.DoesNotContain("⚠", pivot.StatusMessage);
        else Assert.Contains($" ⚠ No selected snapshot has these instance fields (case-sensitive): {named}.", pivot.StatusMessage);
    }

    [Fact]
    public async Task Run_WithoutAnyKeyField_IsAnError()
    {
        PivotViewModel pivot = await PivotStatAsync("ID, nope", "hp");

        Assert.Contains("the key field(s) 'ID', 'nope'", pivot.ErrorMessage);
        Assert.Empty(pivot.Results);
    }

    [Theory]
    [InlineData("owner", "id", "amount", null, null)]
    [InlineData("owner", "id", "owner", "value 'owner'", null)]   // the instance has it, the element has not
    [InlineData("owner, x", "id, y", "amount", "key 'x'; inner key 'y'", null)]
    [InlineData("owner", "owner", "amount", null, "the inner key field(s) 'owner' in an array element")]
    [InlineData("id", "id", "amount", null, "the key field(s) 'id'")]
    public async Task Run_ArrayMode_LooksForEachNameWhereItIsRead(
        string outer, string inner, string values, string? warned, string? refused)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm", MakeInstanceWithArray("0x1", "_list", "Game.Item",
                [ElemNoFields("0x10"), Elem("0x11", ("id", "System.Int32", 7), ("amount", "System.Int32", 3))],
                ("owner", "System.Int32", 1)))));
        pivot.ClassFqn             = "Game.Stat";
        pivot.ArrayPivotMode       = true;
        pivot.ArrayFieldName       = "_list";
        pivot.KeyFieldsText        = outer;
        pivot.InnerKeyFieldsText   = inner;
        pivot.InnerValueFieldsText = values;
        await pivot.RunAsync();

        if (refused is not null) { Assert.Contains(refused, pivot.ErrorMessage); return; }
        Assert.Empty(pivot.ErrorMessage);
        Assert.Single(pivot.Results);
        if (warned is null) Assert.DoesNotContain("⚠", pivot.StatusMessage);
        else Assert.Contains($"(case-sensitive): {warned}.", pivot.StatusMessage);
    }

    // ─── Find by value ─────────────────────────────────────────────────

    // "1,5" is one and a half in half the world, and never fifteen.
    [Theory]
    [InlineData("1,5", "0", "Delta")]
    [InlineData("(750)", "0", "Delta")]
    [InlineData("750", "0,5", "tolerance")]
    [InlineData("750", "abc", "tolerance")]
    [InlineData("750", "-1", "tolerance")]
    [InlineData("750", "NaN", "tolerance")]
    public async Task FindByValue_ANumberItCannotRead_IsReported(string delta, string tolerance, string named)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z"));
        snap.Snapshots.Add(MakeEnv("B", "b1", "s1", "2026-05-29T11:00:00Z"));
        pivot.LocatorDeltaMode  = true;
        pivot.LocatorSnapA      = pivot.SelectionRows[0];
        pivot.LocatorSnapB      = pivot.SelectionRows[1];
        pivot.LocatorDelta      = delta;
        pivot.LocatorTolerance  = tolerance;
        await pivot.FindByValueAsync();
        Assert.Contains(named, pivot.ErrorMessage);
    }

    [Theory]
    [InlineData("9007199254740993", 1)]
    [InlineData("9007199254740992", 0)]
    public async Task FindByValue_ABigDelta_IsTheIntegerTyped(string delta, int hits)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm", MakeInstance("0x1", ("v", "System.Int64", 1L)))));
        snap.Snapshots.Add(MakeEnv("B", "b1", "s1", "2026-05-29T11:00:00Z",
            MakeClass("Game.Stat", "asm", MakeInstance("0x1", ("v", "System.Int64", 9007199254740994L)))));
        pivot.LocatorDeltaMode  = true;
        pivot.LocatorSnapA      = pivot.SelectionRows[0];
        pivot.LocatorSnapB      = pivot.SelectionRows[1];
        pivot.LocatorDelta      = delta;
        await pivot.FindByValueCommand.ExecuteAsync(null);
        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal(hits, pivot.LocatorHits.Count);
    }

    // ─── Banner copy ───────────────────────────────────────────────────

    [Fact]
    public async Task Run_CrossSession_BannerReadsAsFeature()
    {
        var (snap, pivot) = BuildVms();
        var c1 = MakeClass("Game.Stat", "asm",
            MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10)));
        var c2 = MakeClass("Game.Stat", "asm",
            MakeInstance("0xff", ("id", "System.Int32", 1), ("v", "System.Int32", 20)));
        snap.Snapshots.Add(MakeEnv("A", "b1", "sX", "2026-05-29T10:00:00Z", c1));
        snap.Snapshots.Add(MakeEnv("B", "b1", "sY", "2026-05-29T11:00:00Z", c2));
        pivot.ClassFqn        = "Game.Stat";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "v";

        await pivot.RunAsync();
        Assert.Empty(pivot.ErrorMessage);
        Assert.Contains("Cross-session pivot", pivot.ModeBanner);
        Assert.Contains("sidesteps address drift", pivot.ModeBanner);
        Assert.Single(pivot.Results);
    }

    [Theory]
    [InlineData("v1", "v2", "Cross-build pivot")]
    [InlineData("v1", "v1", "Cross-session pivot")]
    [InlineData("",   "v2", "Cross-session pivot")]
    public async Task Run_AcrossAPatchOfTheGame_Warns(string codeA, string codeB, string banner)
    {
        var (snap, pivot) = BuildVms();
        var c1 = MakeClass("Game.Stat", "asm", MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10)));
        var c2 = MakeClass("Game.Stat", "asm", MakeInstance("0xff", ("id", "System.Int32", 1), ("v", "System.Int32", 20)));
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z", codeA, c1));
        snap.Snapshots.Add(MakeEnv("B", "b1", "s2", "2026-05-29T11:00:00Z", codeB, c2));
        pivot.ClassFqn        = "Game.Stat";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "v";

        await pivot.RunAsync();

        Assert.Contains(banner, pivot.ModeBanner);
    }

    [Fact]
    public async Task Run_CrossBuild_BannerStaysAWarning()
    {
        var (snap, pivot) = BuildVms();
        var c1 = MakeClass("Game.Stat", "asm",
            MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10)));
        var c2 = MakeClass("Game.Stat", "asm",
            MakeInstance("0xff", ("id", "System.Int32", 1), ("v", "System.Int32", 20)));
        snap.Snapshots.Add(MakeEnv("A", "bA", "s1", "2026-05-29T10:00:00Z", c1));
        snap.Snapshots.Add(MakeEnv("B", "bB", "s1", "2026-05-29T11:00:00Z", c2));
        pivot.ClassFqn        = "Game.Stat";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "v";

        await pivot.RunAsync();
        Assert.Contains("Cross-build pivot", pivot.ModeBanner);
        Assert.Contains("⚠", pivot.ModeBanner);
    }

    // ─── End-to-end killer use case ────────────────────────────────────

    [Fact]
    public async Task Run_KillerUseCase_TracksMoneyAcrossDriftingAddresses()
    {
        // Mortal.Core.GameStat shows up at different addresses across
        // sessions but always carries _propertyID == 101 for Money.
        // Pivot keyed by _propertyID must produce one row with the
        // full _value trajectory.
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "S1", "2026-05-29T10:00:00Z",
            MakeClass("Mortal.Core.GameStat", "Assembly-CSharp",
                MakeInstance("0x1f3a000", ("_propertyID", "System.Int32", 101), ("_value", "System.Int32", 10160)),
                MakeInstance("0x1f3a020", ("_propertyID", "System.Int32", 201), ("_value", "System.Int32", 1200)))));
        snap.Snapshots.Add(MakeEnv("snap2", "b1", "S2", "2026-05-29T11:00:00Z",
            MakeClass("Mortal.Core.GameStat", "Assembly-CSharp",
                MakeInstance("0x1f60a00", ("_propertyID", "System.Int32", 201), ("_value", "System.Int32", 1180)),
                MakeInstance("0x1f60a20", ("_propertyID", "System.Int32", 101), ("_value", "System.Int32",  9910)))));
        snap.Snapshots.Add(MakeEnv("snap3", "b1", "S3", "2026-05-29T12:00:00Z",
            MakeClass("Mortal.Core.GameStat", "Assembly-CSharp",
                MakeInstance("0x1f80a40", ("_propertyID", "System.Int32", 101), ("_value", "System.Int32",  9410)))));

        pivot.ClassFqn        = "Mortal.Core.GameStat";
        pivot.KeyFieldsText   = "_propertyID";
        pivot.ValueFieldsText = "_value";
        pivot.KeyFilter       = "101";   // narrow to the money row

        await pivot.RunAsync();

        Assert.Empty(pivot.ErrorMessage);
        var money = Assert.Single(pivot.Results);
        Assert.Equal("101", money.KeyTupleDisplay);
        Assert.False(money.HasCollision);
        Assert.Contains("10160", money.TrajectoryDisplay);
        Assert.Contains("9910",  money.TrajectoryDisplay);
        Assert.Contains("9410",  money.TrajectoryDisplay);
        Assert.Contains("→",     money.TrajectoryDisplay);
        // AddressPerSnap traces the drifting addresses across sessions.
        Assert.Equal("0x1f3a000", money.AddressPerSnap[0]);
        Assert.Equal("0x1f60a20", money.AddressPerSnap[1]);
        Assert.Equal("0x1f80a40", money.AddressPerSnap[2]);
        Assert.Contains("Cross-session pivot", pivot.ModeBanner);
        Assert.Contains("1 row", pivot.StatusMessage);
    }

    // ─── Compound key + collision ──────────────────────────────────────

    [Fact]
    public async Task Run_CompoundKey_DisambiguatesCollisions()
    {
        // Single _propertyID=101 would collide between Currency and
        // Weapon groups. Compound (_itemGroup, _propertyID) splits
        // them into 2 distinct rows.
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Item", "asm",
                MakeInstance("0xa", ("_itemGroup", "string", "Currency"), ("_propertyID", "System.Int32", 101), ("_count", "System.Int32", 100)),
                MakeInstance("0xb", ("_itemGroup", "string", "Weapon"),   ("_propertyID", "System.Int32", 101), ("_count", "System.Int32",   3)))));

        pivot.ClassFqn        = "Game.Item";
        pivot.KeyFieldsText   = "_itemGroup, _propertyID";
        pivot.ValueFieldsText = "_count";

        await pivot.RunAsync();
        Assert.Equal(2, pivot.Results.Count);
        Assert.Contains(pivot.Results, r => r.KeyTupleDisplay.Contains("Currency") && r.TrajectoryDisplay.Contains("100"));
        Assert.Contains(pivot.Results, r => r.KeyTupleDisplay.Contains("Weapon")   && r.TrajectoryDisplay.Contains("3"));
    }

    [Fact]
    public async Task Run_SingleKeyWithCollision_FlagsRow()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Item", "asm",
                MakeInstance("0x1", ("_propertyID", "System.Int32", 42), ("_count", "System.Int32", 5)),
                MakeInstance("0x2", ("_propertyID", "System.Int32", 42), ("_count", "System.Int32", 7)))));

        pivot.ClassFqn        = "Game.Item";
        pivot.KeyFieldsText   = "_propertyID";
        pivot.ValueFieldsText = "_count";

        await pivot.RunAsync();
        var row = Assert.Single(pivot.Results);
        Assert.True(row.HasCollision);
        Assert.Equal("⚠", row.CollisionMarker);
        Assert.Contains("collision", pivot.StatusMessage);
    }

    // ─── Multi-value-field trajectory ──────────────────────────────────

    [Fact]
    public async Task Run_MultipleValueFields_TrajectoryHasOneLinePerField()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Player", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32", 100), ("mp", "System.Int32", 30)))));
        snap.Snapshots.Add(MakeEnv("snap2", "b1", "s1", "2026-05-29T11:00:00Z",
            MakeClass("Game.Player", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32",  80), ("mp", "System.Int32", 50)))));

        pivot.ClassFqn        = "Game.Player";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "hp, mp";

        await pivot.RunAsync();
        var row = Assert.Single(pivot.Results);
        Assert.Contains("hp:", row.TrajectoryDisplay);
        Assert.Contains("mp:", row.TrajectoryDisplay);
        Assert.Contains("100", row.TrajectoryDisplay);
        Assert.Contains("80",  row.TrajectoryDisplay);
        Assert.Contains("30",  row.TrajectoryDisplay);
        Assert.Contains("50",  row.TrajectoryDisplay);
    }

    // ─── Autocomplete refresh ──────────────────────────────────────────

    [Fact]
    public async Task Run_RefreshesKnownClassesAndFieldNames()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Player", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32", 100)))));
        pivot.ClassFqn        = "Game.Player";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "hp";

        Assert.Empty(pivot.KnownClasses);   // pre-run

        await pivot.RunAsync();
        Assert.Contains("Game.Player", pivot.KnownClasses);
        Assert.Contains("id", pivot.KnownFieldNames);
        Assert.Contains("hp", pivot.KnownFieldNames);
    }

    // ─── Clipboard hooks ───────────────────────────────────────────────

    [Fact]
    public async Task CopyKeyTuple_FiresClipboardDelegate()
    {
        var (_, pivot) = BuildVms();
        string captured = string.Empty;
        pivot.CopyToClipboardAsync = s => { captured = s; return Task.FromResult(true); };

        var row = new PivotResultRow
        {
            KeyTupleDisplay        = "Currency, 101",
            KeyTuple               = new[] { "Currency", "101" },
            TrajectoryDisplay      = "10160 → 9910",
            AddressPerSnap         = new string?[] { "0x1", "0xff" },
            HasCollision           = false,
            PerValueFieldSequences = new List<PivotValueFieldSequence>
            {
                new() { FieldName = "_value", Values = new string?[] { "10160", "9910" } },
            },
        };

        await pivot.CopyKeyTupleAsync(row);
        Assert.Equal("Currency, 101", captured);

        pivot.CopyToClipboardAsync = _ => Task.FromResult(false);
        await pivot.CopyKeyTupleAsync(row);
        Assert.Contains("previous content", pivot.StatusMessage);
        await pivot.CopyValueSequenceAsync(row);
        Assert.Contains("previous content", pivot.StatusMessage);
        await pivot.CopyAddressLatestAsync(row);
        Assert.Contains("previous content", pivot.StatusMessage);
    }

    [Fact]
    public async Task CopyValueSequence_FormatsPerFieldLine()
    {
        var (_, pivot) = BuildVms();
        string captured = string.Empty;
        pivot.CopyToClipboardAsync = s => { captured = s; return Task.FromResult(true); };

        var row = new PivotResultRow
        {
            KeyTupleDisplay        = "1",
            KeyTuple               = new[] { "1" },
            TrajectoryDisplay      = "hp: 100 → 80\nmp: 30 → 50",
            AddressPerSnap         = new string?[] { "0x1", "0x1" },
            HasCollision           = false,
            PerValueFieldSequences = new List<PivotValueFieldSequence>
            {
                new() { FieldName = "hp", Values = new string?[] { "100", "80" } },
                new() { FieldName = "mp", Values = new string?[] {  "30", "50" } },
            },
        };

        await pivot.CopyValueSequenceAsync(row);
        Assert.Contains("hp:", captured);
        Assert.Contains("mp:", captured);
        Assert.Contains("100 → 80", captured);
        Assert.Contains("30 → 50",  captured);
    }

    [Fact]
    public async Task CopyAddressLatest_PicksLastNonNullAddress()
    {
        var (_, pivot) = BuildVms();
        string captured = string.Empty;
        pivot.CopyToClipboardAsync = s => { captured = s; return Task.FromResult(true); };

        var row = new PivotResultRow
        {
            KeyTupleDisplay        = "1",
            KeyTuple               = new[] { "1" },
            TrajectoryDisplay      = "x",
            AddressPerSnap         = new string?[] { "0xAAA", null, "0xCCC", null },
            HasCollision           = false,
            PerValueFieldSequences = new List<PivotValueFieldSequence>(),
        };

        await pivot.CopyAddressLatestAsync(row);
        Assert.Equal("0xCCC", captured);
    }

    // ─── NavigateToInspector handoff ───────────────────────────────────

    [Fact]
    public void RequestInspectInstance_RaisesEventWithLatestAddress()
    {
        var (_, pivot) = BuildVms();
        string? raised = null;
        pivot.NavigateToInspectorRequested += (_, addr) => raised = addr;

        var row = new PivotResultRow
        {
            KeyTupleDisplay        = "1",
            KeyTuple               = new[] { "1" },
            TrajectoryDisplay      = "x",
            AddressPerSnap         = new string?[] { "0x1", null, "0x3" },
            HasCollision           = false,
            PerValueFieldSequences = new List<PivotValueFieldSequence>(),
        };

        pivot.RequestInspectInstance(row);
        Assert.Equal("0x3", raised);
    }

    [Fact]
    public void RequestInspectInstance_NoAddressAvailable_NoOp()
    {
        var (_, pivot) = BuildVms();
        bool raised = false;
        pivot.NavigateToInspectorRequested += (_, _) => raised = true;

        var row = new PivotResultRow
        {
            KeyTupleDisplay        = "1",
            KeyTuple               = new[] { "1" },
            TrajectoryDisplay      = "x",
            AddressPerSnap         = new string?[] { null, null },
            HasCollision           = false,
            PerValueFieldSequences = new List<PivotValueFieldSequence>(),
        };

        pivot.RequestInspectInstance(row);
        Assert.False(raised);
    }

    // ─── Stage 0: class shortlist (29e-3) ──────────────────────────────

    [Fact]
    public async Task AnalyzeClasses_PopulatesShortlistAndAssemblies()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "Assembly-CSharp",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10)),
                MakeInstance("0x2", ("id", "System.Int32", 2), ("v", "System.Int32", 20)))));
        snap.Snapshots.Add(MakeEnv("snap2", "b1", "s1", "2026-05-29T11:00:00Z",
            MakeClass("Game.Stat", "Assembly-CSharp",
                MakeInstance("0x3", ("id", "System.Int32", 1), ("v", "System.Int32", 11)),
                MakeInstance("0x4", ("id", "System.Int32", 2), ("v", "System.Int32", 21)))));

        await pivot.AnalyzeClassesAsync();

        var stat = Assert.Single(pivot.ClassShortlist);
        Assert.Equal("Game.Stat", stat.ClassFqn);
        Assert.Equal(2, stat.Presence);
        Assert.Equal(0.0, stat.Cv, 5);   // 2 instances both snaps → stable
        Assert.Contains("Assembly-CSharp", pivot.KnownAssemblies);
        Assert.Contains("Analyzed", pivot.ShortlistStatus);
    }

    [Fact]
    public async Task AnalyzeClasses_DefaultFilterHidesSyntheticAndPartialAndTiny()
    {
        var (snap, pivot) = BuildVms();
        // Real full-presence class with 2 fields → shown.
        // Synthetic class → hidden by default.
        // Tiny (1 field) class → hidden (nothing to key+value on).
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Good", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10))),
            MakeClass("<>c__Synthetic", "asm",
                MakeInstance("0x2", ("id", "System.Int32", 1), ("v", "System.Int32", 2))),
            MakeClass("Game.Tiny", "asm",
                MakeInstance("0x3", ("only", "System.Int32", 1)))));

        await pivot.AnalyzeClassesAsync();
        Assert.Single(pivot.ClassShortlist);
        Assert.Equal("Game.Good", pivot.ClassShortlist[0].ClassFqn);

        // Toggling synthetic on surfaces the synthetic class too.
        pivot.ShortlistShowSynthetic = true;
        Assert.Contains(pivot.ClassShortlist, r => r.ClassFqn == "<>c__Synthetic");
    }

    [Fact]
    public async Task AnalyzeClasses_AssemblyFilterScopesResults()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.A", "Assembly-CSharp",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10))),
            MakeClass("Plugin.B", "PluginAsm",
                MakeInstance("0x2", ("id", "System.Int32", 1), ("v", "System.Int32", 20)))));
        pivot.AssemblyFilter = "PluginAsm";

        await pivot.AnalyzeClassesAsync();
        Assert.Single(pivot.ClassShortlist);
        Assert.Equal("Plugin.B", pivot.ClassShortlist[0].ClassFqn);
    }

    [Fact]
    public void UseShortlistRow_SetsClassFqnAndAssembly()
    {
        var (_, pivot) = BuildVms();
        var row = new ClassShortlistRow
        {
            Assembly = "Assembly-CSharp", ClassFqn = "Mortal.Core.GameStat",
            Presence = 4, SnapCount = 4, InstancesPerSnap = new[] { 100, 101, 100, 102 },
            AvgInstances = 100.75, StdDevInstances = 0.8, Cv = 0.008,
            FieldCount = 13, PrimitiveFieldRatio = 0.8, StringFieldRatio = 0.1,
            ArrayFieldRatio = 0.05, NullFieldRatio = 0.02, IsSynthetic = false,
            Fields = System.Array.Empty<ClassFieldInfo>(),
        };

        pivot.UseShortlistRow(row);
        Assert.Equal("Mortal.Core.GameStat", pivot.ClassFqn);
        Assert.Equal("Assembly-CSharp", pivot.AssemblyFilter);
        Assert.Contains("Class set to", pivot.StatusMessage);
    }

    // ─── Stage 1: field key auto-discovery (29e-4) ─────────────────────

    [Fact]
    public async Task ScoreFields_PopulatesScoresAndSuggestsKey()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm",
                MakeInstance("0x1", ("_propertyID", "System.Int32", 101), ("_value", "System.Int32", 10)),
                MakeInstance("0x2", ("_propertyID", "System.Int32", 201), ("_value", "System.Int32", 20)))));
        snap.Snapshots.Add(MakeEnv("snap2", "b1", "s1", "2026-05-29T11:00:00Z",
            MakeClass("Game.Stat", "asm",
                MakeInstance("0x3", ("_propertyID", "System.Int32", 101), ("_value", "System.Int32", 11)),
                MakeInstance("0x4", ("_propertyID", "System.Int32", 201), ("_value", "System.Int32", 21)))));
        pivot.ClassFqn = "Game.Stat";

        await pivot.ScoreFieldsAsync();

        Assert.Empty(pivot.ErrorMessage);
        Assert.NotEmpty(pivot.FieldScores);
        // _propertyID is stable + unique → should be the suggested key.
        Assert.Contains("_propertyID", pivot.SuggestedKeyDisplay);
        Assert.Contains("unique", pivot.SuggestedKeyReason);
    }

    [Fact]
    public async Task ScoreFields_MissingClass_ReportsError()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Real", "asm", MakeInstance("0x1", ("id", "System.Int32", 1)))));
        pivot.ClassFqn = "Game.Missing";

        await pivot.ScoreFieldsAsync();
        Assert.Contains("not found", pivot.ErrorMessage);
    }

    [Fact]
    public async Task ApplySuggestedKey_FillsKeyFieldsText()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm",
                MakeInstance("0x1", ("_id", "System.Int32", 1), ("v", "System.Int32", 10)),
                MakeInstance("0x2", ("_id", "System.Int32", 2), ("v", "System.Int32", 20)))));
        pivot.ClassFqn = "Game.Stat";
        await pivot.ScoreFieldsAsync();

        pivot.ApplySuggestedKey();
        Assert.Equal("_id", pivot.KeyFieldsText);
    }

    [Fact]
    public async Task AddFieldToKeysAndValues_AppendDedup()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm",
                MakeInstance("0x1", ("_itemGroup", "System.Int32", 1), ("_property", "System.Int32", 101), ("_value", "System.Int32", 10)))));
        pivot.ClassFqn = "Game.Stat";
        await pivot.ScoreFieldsAsync();

        var group    = pivot.FieldScores.Single(f => f.FieldName == "_itemGroup");
        var property = pivot.FieldScores.Single(f => f.FieldName == "_property");
        var value    = pivot.FieldScores.Single(f => f.FieldName == "_value");

        pivot.AddFieldToKeys(group);
        pivot.AddFieldToKeys(property);
        pivot.AddFieldToKeys(group);   // dedup — no double-add
        pivot.AddFieldToValues(value);

        Assert.Equal("_itemGroup, _property", pivot.KeyFieldsText);
        Assert.Equal("_value", pivot.ValueFieldsText);
    }

    [Fact]
    public async Task ScoreFields_FilterNarrowsTheList()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Stat", "asm",
                MakeInstance("0x1", ("_hp", "System.Int32", 1), ("_mp", "System.Int32", 2), ("_name", "string", "Bob")))));
        pivot.ClassFqn = "Game.Stat";
        await pivot.ScoreFieldsAsync();
        int total = pivot.FieldScores.Count;
        Assert.True(total >= 3);

        pivot.FieldScoreFilter = "_m";   // matches _mp only
        Assert.Single(pivot.FieldScores);
        Assert.Equal("_mp", pivot.FieldScores[0].FieldName);
    }

    // ─── Stage 0 class-name filter + sort (29e-5 polish) ───────────────

    [Fact]
    public async Task ClassNameFilter_NarrowsShortlist()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10))),
            MakeClass("Game.PlayerData", "asm",
                MakeInstance("0x2", ("id", "System.Int32", 1), ("v", "System.Int32", 20)))));
        await pivot.AnalyzeClassesAsync();
        Assert.Equal(2, pivot.ClassShortlist.Count);

        pivot.ClassNameFilter = "stat";   // case-insensitive
        Assert.Single(pivot.ClassShortlist);
        Assert.Equal("Game.GameStat", pivot.ClassShortlist[0].ClassFqn);
    }

    // (Column sort for the shortlist / field-score / results grids now
    // goes through the shared CustomSortComparer mechanism wired in
    // MainWindow.axaml.cs — a view-layer concern, not unit-tested here.)

    // ─── Stage 0 DB-seeded autocomplete (29e-7) ───────────────────────

    [Fact]
    public async Task SeedKnownClassesFromDb_PopulatesClassesAndAssembliesPreHydrate()
    {
        // VM #1 saves a snapshot to the per-game DB.
        var (snap1, _) = BuildVms();
        await snap1.OnGameDbContextAsync("b1", "mono.dll", TestContext.Current.CancellationToken);
        var env = MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.Money", "Assembly-CSharp",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("v", "System.Int32", 10))));
        env.IsDirty = true;
        env.BuildFieldIndex();
        snap1.Snapshots.Add(env);
        await snap1.SaveSnapshotAsync(env);

        // VM #2 reopens the same DB → envelopes are metadata-only (not
        // hydrated). Seeding must still fill the autocomplete from the
        // DB metadata columns, with no blob load.
        var (snap2, pivot2) = BuildVms();
        await snap2.OnGameDbContextAsync("b1", "mono.dll", TestContext.Current.CancellationToken);
        Assert.Empty(pivot2.KnownClasses);   // nothing analysed yet

        await pivot2.SeedKnownClassesFromDbAsync();
        Assert.Contains("Game.Money", pivot2.KnownClasses);
        Assert.Contains("Assembly-CSharp", pivot2.KnownAssemblies);
    }

    [Fact]
    public async Task SeedKnownClassesFromDb_NoStore_IsNoOp()
    {
        var (_, pivot) = BuildVms();   // no OnGameDbContextAsync → no store
        await pivot.SeedKnownClassesFromDbAsync();
        Assert.Empty(pivot.KnownClasses);   // soft no-op, no throw
    }

    // ─── Layer B array inner-pivot (29f-4) ─────────────────────────────

    [Fact]
    public async Task ArrayPivot_TracksElementInnerValue_AcrossSlotShuffle()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("s1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm",
                MakeInstanceWithArray("0xI1", "_statAdditionData", "Game.Add", new[]
                {
                    Elem("0xA", ("_propertyID", "System.Int32", 101), ("_amount", "System.Int32", 10)),
                    Elem("0xB", ("_propertyID", "System.Int32", 202), ("_amount", "System.Int32", 20)),
                }))));
        snap.Snapshots.Add(MakeEnv("s2", "b1", "s1", "2026-05-29T11:00:00Z",
            MakeClass("Game.GameStat", "asm",
                MakeInstanceWithArray("0xI1", "_statAdditionData", "Game.Add", new[]
                {   // reordered slots — index keying would report a false change
                    Elem("0xC", ("_propertyID", "System.Int32", 202), ("_amount", "System.Int32", 25)),
                    Elem("0xD", ("_propertyID", "System.Int32", 101), ("_amount", "System.Int32", 15)),
                }))));

        pivot.ClassFqn             = "Game.GameStat";
        pivot.ArrayPivotMode       = true;
        pivot.ArrayFieldName       = "_statAdditionData";
        pivot.InnerKeyFieldsText   = "_propertyID";
        pivot.InnerValueFieldsText = "_amount";

        await pivot.RunAsync();

        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal(2, pivot.Results.Count);
        Assert.Equal("10 → 15", pivot.Results.Single(r => r.KeyTupleDisplay == "101").TrajectoryDisplay);
        Assert.Equal("20 → 25", pivot.Results.Single(r => r.KeyTupleDisplay == "202").TrajectoryDisplay);
    }

    [Fact]
    public async Task ArrayPivot_CompoundOuterKey_SeparatesSameInnerKey()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("s1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm",
                MakeInstanceWithArray("0xI1", "_data", "Game.Add",
                    new[] { Elem("0xA", ("_pid", "System.Int32", 101), ("_amt", "System.Int32", 10)) },
                    ("_statId", "System.Int32", 1)),
                MakeInstanceWithArray("0xI2", "_data", "Game.Add",
                    new[] { Elem("0xB", ("_pid", "System.Int32", 101), ("_amt", "System.Int32", 99)) },
                    ("_statId", "System.Int32", 2)))));

        pivot.ClassFqn             = "Game.GameStat";
        pivot.ArrayPivotMode       = true;
        pivot.ArrayFieldName       = "_data";
        pivot.KeyFieldsText        = "_statId";   // outer key
        pivot.InnerKeyFieldsText   = "_pid";
        pivot.InnerValueFieldsText = "_amt";

        await pivot.RunAsync();

        Assert.Equal(2, pivot.Results.Count);
        Assert.Equal("10", pivot.Results.Single(r => r.KeyTupleDisplay == "1, 101").TrajectoryDisplay);
        Assert.Equal("99", pivot.Results.Single(r => r.KeyTupleDisplay == "2, 101").TrajectoryDisplay);
    }

    [Fact]
    public async Task ArrayPivot_MissingArrayField_ReportsError()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("s1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm", MakeInstance("0x1", ("id", "System.Int32", 1)))));
        pivot.ClassFqn             = "Game.GameStat";
        pivot.ArrayPivotMode       = true;
        pivot.InnerKeyFieldsText   = "_pid";
        pivot.InnerValueFieldsText = "_amt";
        // ArrayFieldName left blank
        await pivot.RunAsync();
        Assert.Contains("Array field is required", pivot.ErrorMessage);
    }

    [Fact]
    public async Task ArrayPivot_MissingInnerKeyOrValue_ReportsError()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("s1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm", MakeInstance("0x1", ("id", "System.Int32", 1)))));
        pivot.ClassFqn       = "Game.GameStat";
        pivot.ArrayPivotMode = true;
        pivot.ArrayFieldName = "_data";
        pivot.InnerValueFieldsText = "_amt";   // inner key blank
        await pivot.RunAsync();
        Assert.Contains("inner key field", pivot.ErrorMessage);

        pivot.ErrorMessage         = string.Empty;
        pivot.InnerKeyFieldsText   = "_pid";
        pivot.InnerValueFieldsText = string.Empty;   // inner value blank
        await pivot.RunAsync();
        Assert.Contains("inner value field", pivot.ErrorMessage);
    }

    [Fact]
    public async Task ArrayPivot_NoCapturedElements_ZeroRowsWithLayerBHint()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("s1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm",
                MakeInstanceWithArray("0xI1", "_data", "Game.Add", new[]
                {   // pre-Layer-B elements: no inner fields captured
                    ElemNoFields("0xA"), ElemNoFields("0xB"),
                }))));
        pivot.ClassFqn             = "Game.GameStat";
        pivot.ArrayPivotMode       = true;
        pivot.ArrayFieldName       = "_data";
        pivot.InnerKeyFieldsText   = "_pid";
        pivot.InnerValueFieldsText = "_amt";

        await pivot.RunAsync();

        Assert.Empty(pivot.ErrorMessage);
        Assert.Empty(pivot.Results);
        Assert.Contains("Capture array element fields", pivot.StatusMessage);
    }

    [Fact]
    public void ArrayPivot_AutocompletePopulatesFromHydratedElements()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("s1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Game.GameStat", "asm",
                MakeInstanceWithArray("0xI1", "_statAdditionData", "Game.Add", new[]
                {
                    Elem("0xA", ("_propertyID", "System.Int32", 101), ("_amount", "System.Int32", 10)),
                }))));

        pivot.ClassFqn = "Game.GameStat";
        Assert.Contains("_statAdditionData", pivot.KnownArrayFields);

        pivot.ArrayFieldName = "_statAdditionData";
        Assert.Contains("_propertyID", pivot.KnownElementFieldNames);
        Assert.Contains("_amount", pivot.KnownElementFieldNames);
    }


    // ─── The same FQN in two assemblies ────────────────────────────────

    [Theory]
    [InlineData("",             "Assembly-CSharp", "100")]
    [InlineData(" PluginAsm ",  "PluginAsm",       "7")]
    public async Task Run_PivotsTheClassOfThePickedAssembly(string filter, string assembly, string hp)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Player", "Assembly-CSharp",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32", 100))),
            MakeClass("Player", "PluginAsm",
                MakeInstance("0x2", ("id", "System.Int32", 1), ("hp", "System.Int32", 7)))));
        pivot.ClassFqn        = "Player ";
        pivot.AssemblyFilter  = filter;
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "hp";

        await pivot.RunAsync();

        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal(hp, Assert.Single(pivot.Results).TrajectoryDisplay);
        Assert.Contains($"[{assembly}]", pivot.StatusMessage);
    }

    [Fact]
    public async Task ClassNotInThePickedAssembly_IsTakenFromTheOneThatHasIt_AndSaidSo()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("snap1", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("Player", "Assembly-CSharp",
                MakeInstance("0x1", ("id", "System.Int32", 1), ("hp", "System.Int32", 100)))));
        pivot.ClassFqn        = "Player";
        pivot.AssemblyFilter  = "PluginAsm";
        pivot.KeyFieldsText   = "id";
        pivot.ValueFieldsText = "hp";

        await pivot.RunAsync();

        const string Note = "The class is not in 'PluginAsm' (Assembly box); used the one in 'Assembly-CSharp'.";
        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal("100", Assert.Single(pivot.Results).TrajectoryDisplay);
        Assert.EndsWith(Note, pivot.StatusMessage);

        await pivot.ScoreFieldsAsync();
        Assert.Empty(pivot.ErrorMessage);
        Assert.EndsWith(Note, pivot.FieldScoreStatus);
    }

    [Fact]
    public void ClassHandoff_WithoutAnAssembly_DropsTheOldFilter()
    {
        var (_, pivot) = BuildVms();
        pivot.ReceiveClassHandoff("PluginAsm", "Player");
        Assert.Equal("PluginAsm", pivot.AssemblyFilter);
        pivot.ReceiveClassHandoff(null, "Game.Stat");
        Assert.Equal(string.Empty, pivot.AssemblyFilter);
        Assert.Equal("Game.Stat", pivot.ClassFqn);
    }

    // ─── Suggested key ─────────────────────────────────────────────────

    /// <summary>20 objects, _type x5 and _slot x2, a unique _value that moves by -3 and an
    /// _owner reference at another address in every session.</summary>
    private static SnapshotEnvelope Inventory(string label, int drift, long owners)
    {
        var instances = Enumerable.Range(0, 20).Select(i =>
        {
            SnapshotInstanceEntry inst = MakeInstance($"0x{owners + i:X}",
                ("_type", "System.Int32", i % 5), ("_slot", "System.Int32", i / 5 % 2),
                ("_value", "System.Int32", 1000 + i + drift));
            inst.Fields.Add(new SnapshotFieldEntry { Name = "_owner", Type = "G.Owner", Ptr = $"0x{owners + i * 16:X16}" });
            return inst;
        });
        return MakeEnv(label, "b1", label, $"2026-05-29T1{label}:00:00Z", MakeClass("G.Item", "asm", instances.ToArray()));
    }

    [Fact]
    public async Task SuggestKeyAndRun_KeepsTheValueAndTheReferencesOutOfTheKey()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(Inventory("0", 0, 0x1000));
        snap.Snapshots.Add(Inventory("1", -3, 0x900000));
        pivot.ClassFqn        = "G.Item";
        pivot.ValueFieldsText = "_value";

        await pivot.SuggestKeyAndRunAsync();

        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal(new[] { "_slot", "_type" }, pivot.KeyFieldsText.Split(", ").Order());
        Assert.Equal(10, pivot.Results.Count);
        Assert.All(pivot.Results, r => Assert.DoesNotContain("—", r.TrajectoryDisplay));
    }

    [Fact]
    public async Task SuggestKeyAndRun_NoUsableKey_DoesNotRunWithAnOldOne()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z",
            MakeClass("G.S", "asm", MakeInstance("0x1", ("_value", "System.Int32", 1)))));
        pivot.ClassFqn        = "G.S";
        pivot.ValueFieldsText = "_value";
        pivot.KeyFieldsText   = "_idOfAnotherClass";
        await pivot.SuggestKeyAndRunAsync();
        Assert.Contains("No key could be suggested", pivot.ErrorMessage);
        Assert.Empty(pivot.Results);
    }

    [Fact]
    public async Task ApplySuggestedKey_AfterItsFieldBecameAValue_IsRefused()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(Inventory("0", 0, 0x1000));
        pivot.ClassFqn = "G.Item";
        await pivot.ScoreFieldsAsync();
        Assert.Contains("_value", pivot.SuggestedKeyDisplay);

        pivot.AddFieldNameToValues("_value");
        pivot.ApplySuggestedKey();
        Assert.Empty(pivot.KeyFieldsText);
        Assert.Contains("'_value'", pivot.ErrorMessage);

        await pivot.ScoreFieldsAsync();
        pivot.ApplySuggestedKey();
        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal(new[] { "_slot", "_type" }, pivot.KeyFieldsText.Split(", ").Order());
    }

    [Fact]
    public async Task ScoreElementFields_KeepsTheInnerValueOutOfTheInnerKey()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(MakeEnv("A", "b1", "s1", "2026-05-29T10:00:00Z", MakeClass("G.S", "asm",
            MakeInstanceWithArray("0x1", "_arr", "G.E", Enumerable.Range(0, 4).Select(i => Elem($"0x{i + 2}",
                ("_kind", "System.Int32", i / 2), ("_amount", "System.Int32", 50 + i))).ToArray()))));
        pivot.ClassFqn             = "G.S";
        pivot.ArrayFieldName       = "_arr";
        pivot.InnerValueFieldsText = "_amount";
        await pivot.ScoreElementFieldsAsync();
        Assert.Equal("(_kind)", pivot.SuggestedInnerKeyDisplay);
    }

    // ─── What a dialog shows after a failure ───────────────────────────

    public static TheoryData<string> Commands => new("run", "suggest", "score", "scoreElements", "find", "rank", "analyze");

    private static async Task<string> StatusAfter(PivotViewModel p, string command)
    {
        switch (command)
        {
            case "run":           await p.RunAsync();                 return p.StatusMessage;
            case "suggest":       await p.SuggestKeyAndRunAsync();    return p.StatusMessage + p.FieldScoreStatus;
            case "score":         await p.ScoreFieldsAsync();         return p.FieldScoreStatus;
            case "scoreElements": await p.ScoreElementFieldsAsync();  return p.ElementFieldScoreStatus;
            case "find":          await p.FindByValueAsync();         return p.LocatorStatus;
            case "rank":          await p.RankLikelyGameStateAsync(); return p.InterestStatus;
            default:              await p.AnalyzeClassesAsync();      return p.ShortlistStatus;
        }
    }

    private static void FillQuery(PivotViewModel pivot)
    {
        pivot.ClassFqn        = "G.Missing";
        pivot.KeyFieldsText   = "_id";
        pivot.ValueFieldsText = "_value";
        pivot.ArrayFieldName  = "_arr";
        pivot.LocatorValue    = "1";
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task AFailedCommand_LeavesTheErrorAndNoProgressText(string command)
    {
        var (snap, pivot) = BuildVms();
        // Six, so that Run announces the hydration; none of them can be read back.
        for (int i = 0; i < 6; i++)
        {
            SnapshotEnvelope env = MakeEnv($"S{i}", "b1", "s1", $"2026-05-29T1{i}:00:00Z");
            env.ClassesLoaded = false;
            snap.Snapshots.Add(env);
        }
        FillQuery(pivot);
        Assert.Empty(await StatusAfter(pivot, command));
        Assert.Contains("no longer available", pivot.ErrorMessage);
        Assert.False(pivot.IsRunning);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("suggest")]
    [InlineData("score")]
    [InlineData("scoreElements")]
    public async Task AMistypedClass_LeavesTheErrorAndNoProgressText(string command)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(Inventory("0", 0, 0x1000));
        FillQuery(pivot);
        Assert.Empty(await StatusAfter(pivot, command));
        Assert.Contains("not found", pivot.ErrorMessage);
    }

    [Fact]
    public async Task FindByValue_Refused_DropsTheResultLineOfTheLastSearch()
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(Inventory("0", 0, 0x1000));
        snap.Snapshots.Add(Inventory("1", -3, 0x1000));
        pivot.LocatorValue = "1005";
        await pivot.FindByValueAsync();
        Assert.NotEmpty(pivot.LocatorStatus);

        pivot.LocatorDeltaMode = true;   // without A and B
        await pivot.FindByValueAsync();
        Assert.Empty(pivot.LocatorStatus);
        Assert.Contains("snapshot A and snapshot B", pivot.ErrorMessage);
    }

    // ─── Array mode ends with the class it was set for ─────────────────

    private static ValueLocatorHit Hit(string field, bool inArray) => new()
    {
        Assembly = "asm", ClassFqn = "G.S", FieldName = field, InArrayElement = inArray,
        SnapHitCount = 1, SampleValue = "1", SampleAddress = null, MatchObs = 1, TotalObs = 1, Cardinality = 1,
    };

    [Theory]
    [InlineData("hit")]
    [InlineData("primitive")]
    [InlineData("interest")]
    [InlineData("shortlist")]
    [InlineData("handoff")]
    public async Task LoadingAnythingElse_TurnsArrayModeOff(string next)
    {
        var (snap, pivot) = BuildVms();
        snap.Snapshots.Add(Inventory("0", 0, 0x1000));
        snap.Snapshots.Add(Inventory("1", -3, 0x1000));
        await pivot.AnalyzeClassesAsync();
        pivot.UseLocatorHit(Hit("_arr[]._amount", inArray: true));
        Assert.True(pivot.ArrayPivotMode);

        switch (next)
        {
            case "hit":       pivot.UseLocatorHit(Hit("_value", inArray: false)); break;
            case "primitive": pivot.UseLocatorHit(Hit("_scores[]", inArray: true)); break;
            case "shortlist": pivot.UseShortlistRow(pivot.ClassShortlist.Single()); break;
            case "handoff":   pivot.ReceiveClassHandoff("asm", "G.Item"); break;
            default:
                pivot.UseInterestRow(new ClassInterestRow
                {
                    Assembly = "asm", ClassFqn = "G.Item", BestKeyScore = 1, MaxVolatility = 1, InterestScore = 1,
                    KeyFields = new[] { "_type" }, TopValueFieldsList = new[] { "_value" },
                });
                break;
        }
        Assert.False(pivot.ArrayPivotMode);
    }

    [Fact]
    public void UseInterestRow_WithoutAKey_LeavesNoKeyOfTheLastClass()
    {
        var (_, pivot) = BuildVms();
        pivot.KeyFieldsText = "_id";
        pivot.UseInterestRow(new ClassInterestRow
        {
            Assembly = "asm", ClassFqn = "G.Wallet", BestKeyScore = 0.7, MaxVolatility = 1, InterestScore = 0.7,
            KeyFields = Array.Empty<string>(), TopValueFieldsList = new[] { "_gold" },
        });
        Assert.Empty(pivot.KeyFieldsText);
        Assert.Contains("Pick a key field", pivot.StatusMessage);
    }
}
