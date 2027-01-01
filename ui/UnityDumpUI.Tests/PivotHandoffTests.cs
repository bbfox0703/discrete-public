// PivotHandoffTests — what a class brings with it, or leaves behind, when it is loaded into the
// Class Pivot query, and what an array pivot says when it finds no row.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class PivotHandoffTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PivotHandoffTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;
    private readonly SnapshotViewModel _snap;
    private readonly PivotViewModel _pivot;

    public PivotHandoffTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        var settings = new UserSettings { SnapshotDbDirectory = Path.Combine(_tempDir, "db"), AutoSaveSnapshots = false };
        _snap = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), _logger), settings);
        _pivot = new PivotViewModel(_snap, _logger);
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    // ─── Fixtures ──────────────────────────────────────────────────────

    private static SnapshotFieldEntry Int(string name, int value) => new()
        { Name = name, Type = "System.Int32", ValueRaw = value.ToString(CultureInfo.InvariantCulture) };

    private static SnapshotClassEntry Class(string name, string assembly, params SnapshotFieldEntry[][] instances) => new()
    {
        Assembly = assembly, Namespace = "G", Name = name,
        Instances = instances.Select((f, i) => new SnapshotInstanceEntry { Address = $"0x{i + 1}", Fields = f.ToList() }).ToList(),
    };

    private void Snapshot(params SnapshotClassEntry[] classes) => _snap.Snapshots.Add(new SnapshotEnvelope
    {
        ServerId = "s", Label = "s", CapturedAt = DateTime.UtcNow, CapturedAtUtc = "2026-05-29T10:00:00Z",
        GameBuildId = "b", GameSessionId = "s", TotalClasses = classes.Length, TotalInstances = 1,
        Classes = classes.ToList(), ClassesLoaded = true,
    });

    private static ValueLocatorHit Hit(string fqn, string field, string assembly = "asm") => new()
    {
        Assembly = assembly, ClassFqn = fqn, FieldName = field, InArrayElement = field.Contains("[]"),
        SnapHitCount = 1, SampleValue = "1", SampleAddress = null, MatchObs = 1, TotalObs = 1, Cardinality = 1,
    };

    private static ClassShortlistRow Shortlisted(string fqn, string assembly = "asm") => new()
    {
        Assembly = assembly, ClassFqn = fqn, Presence = 1, SnapCount = 1, InstancesPerSnap = new[] { 1 },
        AvgInstances = 1, StdDevInstances = 0, Cv = 0, FieldCount = 2, PrimitiveFieldRatio = 1, StringFieldRatio = 0,
        ArrayFieldRatio = 0, NullFieldRatio = 0, IsSynthetic = false, Fields = Array.Empty<ClassFieldInfo>(),
    };

    private static ClassInterestRow Ranked(string fqn, string[] keys, string value) => new()
    {
        Assembly = "asm", ClassFqn = fqn, BestKeyScore = 1, MaxVolatility = 1, InterestScore = 1,
        KeyFields = keys, TopValueFieldsList = new[] { value },
    };

    private void FillLists()
    {
        _pivot.KeyFieldsText        = "_id";
        _pivot.KeyFilter            = "7";
        _pivot.InnerKeyFieldsText   = "_slot";
    }

    private string[] Lists() => new[]
    {
        _pivot.KeyFieldsText, _pivot.ValueFieldsText, _pivot.KeyFilter,
        _pivot.ArrayFieldName, _pivot.InnerKeyFieldsText, _pivot.InnerValueFieldsText,
    };

    // ─── Another class ─────────────────────────────────────────────────

    [Theory]
    [InlineData("hit",       "", "_hp", "",     "")]
    [InlineData("array",     "", "",    "_arr", "_n")]
    [InlineData("primitive", "", "",    "",     "")]
    [InlineData("shortlist", "", "",    "",     "")]
    [InlineData("handoff",   "", "",    "",     "")]
    [InlineData("bare",      "", "",    "",     "")]
    [InlineData("ranked",    "_type", "_hp", "", "")]
    [InlineData("structure", "_hp", "", "",     "")]
    public void AnotherClass_BringsOnlyItsOwnFields(string from, string key, string value, string array, string innerValue)
    {
        foreach (bool arrayModeBefore in new[] { false, true })
        {
            _pivot.UseLocatorHit(Hit("G.Player", "_money"));
            _pivot.UseLocatorHit(Hit("G.Player", "_bag[]._count"));
            FillLists();
            _pivot.ArrayPivotMode = arrayModeBefore;

            switch (from)
            {
                case "hit":       _pivot.UseLocatorHit(Hit("G.Enemy", "_hp")); break;
                case "array":     _pivot.UseLocatorHit(Hit("G.Enemy", "_arr[]._n")); break;
                case "primitive": _pivot.UseLocatorHit(Hit("G.Enemy", "_scores[]")); break;
                case "shortlist": _pivot.UseShortlistRow(Shortlisted("G.Enemy")); break;
                case "handoff":   _pivot.ReceiveClassHandoff("asm", "G.Enemy"); break;
                case "bare":      _pivot.ReceiveClassHandoff(null, "G.Enemy"); break;
                case "ranked":    _pivot.UseInterestRow(Ranked("G.Enemy", new[] { "_type" }, "_hp")); break;
                default:
                    _pivot.SelectedShortlistRow = Shortlisted("G.Enemy");
                    _pivot.AddFieldNameToKeys("_hp");
                    _pivot.UseShortlistRow(_pivot.SelectedShortlistRow);   // keeps what was picked for it
                    break;
            }
            Assert.Equal("G.Enemy", _pivot.ClassFqn);
            Assert.Equal(from == "array", _pivot.ArrayPivotMode);
            Assert.Equal(new[] { key, value, "", array, "", innerValue }, Lists());
        }
    }

    [Fact]
    public void TheSameNameInAnotherAssembly_IsAnotherClass()
    {
        _pivot.UseLocatorHit(Hit("G.Player", "_money"));
        _pivot.UseLocatorHit(Hit("G.Player", "_hp", assembly: "plugin"));
        Assert.Equal("_hp", _pivot.ValueFieldsText);
    }

    [Fact]
    public void AClassLoadedIntoAnEmptiedBox_DoesNotGetTheFieldsOfTheLastOne()
    {
        _pivot.UseLocatorHit(Hit("G.Player", "_money"));
        _pivot.ClassFqn = string.Empty;
        _pivot.UseLocatorHit(Hit("G.Enemy", "_hp"));
        Assert.Equal("_hp", _pivot.ValueFieldsText);
    }

    // ─── The same class ────────────────────────────────────────────────

    [Fact]
    public void TheSameClass_KeepsWhatIsThere_AndHitsAddUp()
    {
        _pivot.ClassFqn      = "G.Outer.Player";   // typed, so the assembly is not known
        _pivot.KeyFieldsText = "_id";
        _pivot.UseLocatorHit(Hit("G.Outer/Player", "_money"));
        _pivot.UseLocatorHit(Hit("G.Outer/Player", "_hp"));
        _pivot.ReceiveClassHandoff(null, "G.Outer/Player");
        _pivot.UseShortlistRow(Shortlisted("G.Outer/Player"));
        _pivot.UseInterestRow(Ranked("G.Outer/Player", Array.Empty<string>(), "_mp"));
        Assert.Contains("Run to confirm", _pivot.StatusMessage);
        _pivot.UseLocatorHit(Hit("G.Outer/Player", "_bag[]._count"));
        _pivot.UseLocatorHit(Hit("G.Outer/Player", "_bag[]._price"));
        Assert.Equal(new[] { "_id", "_money, _hp, _mp", "", "_bag", "", "_count, _price" }, Lists());
    }

    [Fact]
    public void FieldsTypedBeforeAnyClass_Stay()
    {
        _pivot.KeyFieldsText = "_id";
        _pivot.UseLocatorHit(Hit("G.Player", "_money"));
        Assert.Equal("_id", _pivot.KeyFieldsText);
    }

    [Fact]
    public void AnotherArrayOfTheSameClass_StartsItsOwnElementFields()
    {
        _pivot.UseLocatorHit(Hit("G.Player", "_bag[]._count"));
        _pivot.InnerKeyFieldsText = "_slot";
        _pivot.KeyFieldsText      = "_id";
        _pivot.UseLocatorHit(Hit("G.Player", "_quests[]._state"));
        Assert.Equal(new[] { "_id", "", "", "_quests", "", "_state" }, Lists());
    }

    [Fact]
    public void AFieldPickedForTheLoadedClass_LeavesArrayModeOn()
    {
        _pivot.UseLocatorHit(Hit("G.Player", "_bag[]._count"));
        _pivot.SelectedShortlistRow = Shortlisted("G.Player");
        _pivot.AddFieldNameToKeys("_id");
        Assert.True(_pivot.ArrayPivotMode);
        Assert.Equal("_id", _pivot.KeyFieldsText);
        Assert.Equal("_bag", _pivot.ArrayFieldName);
    }

    // ─── Scores and suggestions ────────────────────────────────────────

    [Theory]
    [InlineData("typed")]
    [InlineData("loaded")]
    [InlineData("assembly")]
    public async Task ScoresOfTheLastClass_AreGone(string change)
    {
        Snapshot(
            Class("Player", "asm", new[] { Int("_id", 1), Int("_money", 5) }, new[] { Int("_id", 2), Int("_money", 5) }),
            Class("Enemy", "asm", new[] { Int("_hp", 1) }));
        _pivot.ClassFqn = "G.Player";
        await _pivot.ScoreFieldsAsync();
        Assert.Equal("(_id)", _pivot.SuggestedKeyDisplay);
        _pivot.ClassFqn = " G.Player ";   // the same class
        Assert.NotEmpty(_pivot.FieldScores);

        if (change == "typed")       _pivot.ClassFqn = "G.Enemy";
        else if (change == "loaded") _pivot.UseShortlistRow(Shortlisted("G.Enemy"));
        else                         _pivot.UseShortlistRow(Shortlisted("G.Player", "plugin"));
        Assert.Empty(_pivot.FieldScores);
        Assert.Empty(_pivot.SuggestedKeyDisplay);
        _pivot.FieldScoreFilter = "_";   // the unfiltered list is gone as well
        Assert.Empty(_pivot.FieldScores);
        _pivot.ApplySuggestedKey();
        Assert.Empty(_pivot.KeyFieldsText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ScoresThatFinishAfterAnotherClassWasLoaded_AreDropped(bool run) => UiThread.Run(async () =>
    {
        Snapshot(Class("Player", "asm", new[] { Int("_id", 1), Int("_money", 5) }, new[] { Int("_id", 2), Int("_money", 5) }));
        _pivot.ClassFqn = "G.Player";
        _pivot.ValueFieldsText = "_money";
        Task scoring = run ? _pivot.SuggestKeyAndRunAsync() : _pivot.ScoreFieldsAsync();
        Assert.False(scoring.IsCompleted);
        _pivot.UseShortlistRow(Shortlisted("G.Player", "plugin"));
        await scoring;
        Assert.Empty(_pivot.FieldScores);
        Assert.Empty(_pivot.SuggestedKeyDisplay);
        if (run) Assert.StartsWith("Another class was set", _pivot.ErrorMessage);
        else     Assert.Empty(_pivot.ErrorMessage);
        Assert.Empty(_pivot.KeyFieldsText);
    });

    [Fact]
    public async Task ElementScoresOfAnotherArray_AreGone()
    {
        Snapshot(Class("Player", "asm", new[] { Array1("_bag", Element(Int("_slot", 1)), Element(Int("_slot", 2))) }));
        _pivot.ClassFqn       = "G.Player";
        _pivot.ArrayFieldName = "_bag";
        await _pivot.ScoreElementFieldsAsync();
        Assert.NotEmpty(_pivot.ElementFieldScores);
        _pivot.ArrayFieldName = "_quests";
        Assert.Empty(_pivot.ElementFieldScores);
        _pivot.ApplySuggestedInnerKey();
        Assert.Empty(_pivot.InnerKeyFieldsText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AnotherClassLoadedWhileTheSnapshotsAreRead_IsNotScored(bool elements) => UiThread.Run(async () =>
    {
        await _snap.OnGameDbContextAsync("b", "mono.dll", TestContext.Current.CancellationToken);
        Snapshot(Class("Player", "asm", new[] { Int("_id", 1), Array1("_bag", Element(Int("_slot", 1))) }),
                 Class("Enemy", "asm", new[] { Int("_hp", 1) }));
        SnapshotEnvelope saved = Assert.Single(_snap.Snapshots);
        await _snap.SaveSnapshotAsync(saved);
        saved.Unload();
        _pivot.ClassFqn       = "G.Player";
        _pivot.ArrayFieldName = "_bag";

        Task scoring = elements ? _pivot.ScoreElementFieldsAsync() : _pivot.ScoreFieldsAsync();
        Assert.False(scoring.IsCompleted);
        _pivot.UseLocatorHit(Hit("G.Enemy", "_hp"));
        await scoring;
        Assert.Empty(_pivot.ElementFieldScores);
        Assert.Empty(_pivot.FieldScores);
        Assert.Empty(_pivot.ErrorMessage);
        Assert.Contains("then Score", elements ? _pivot.ElementFieldScoreStatus : _pivot.FieldScoreStatus);
    });

    // ─── An array pivot without rows ───────────────────────────────────

    private static SnapshotArrayElement Element(params SnapshotFieldEntry[] fields)
        => new() { Ptr = "0xA", Fields = fields.Length == 0 ? null : fields.ToList() };

    private static SnapshotFieldEntry Array1(string name, params SnapshotArrayElement[] elements) => new()
    {
        Name = name, Type = "G.Item[]", Ptr = "0xB",
        ArrayElements = new SnapshotArrayElements
        {
            Length = (ulong)elements.Length, Count = elements.Length, ElementType = "G.Item", IsPointer = true,
            Elements = elements.ToList(),
        },
    };

    public static TheoryData<string, string, string> NoRows => new()
    {
        { "mistyped",  "_arx",   "no field '_arx'" },
        { "filter",    "_arr",   "key filter 'zzz' matches none" },
        { "uncaptured","_old",   "Capture array element fields" },
        { "scalar",    "_hp",    "'_hp' is not an array (System.Int32)" },
        { "empty",     "_empty", "empty or null in every" },
        { "null",      "_null",  "empty or null in every" },
        { "slots",     "_slots", "only null elements" },
        { "numbers",   "_nums",  "(System.Int32) have no fields" },
        { "strings",   "_names", "(System.String) have no fields" },
        { "error",     "_bad",   "could not be read (header_unreadable)" },
        { "class",     "_gone",  "could not be read (class_out_of_scope)" },
        { "missing",   "_raw",   "hold no elements of '_raw'" },
    };

    [Theory]
    [MemberData(nameof(NoRows))]
    public async Task AnArrayPivotWithoutRows_SaysWhy(string what, string array, string expected)
    {
        SnapshotFieldEntry numbers = Array1("_nums", new SnapshotArrayElement { ValueRaw = "1" });
        numbers.Type = "System.Int32[]";
        numbers.ArrayElements!.IsPointer   = false;
        numbers.ArrayElements!.ElementType = "System.Int32";
        SnapshotFieldEntry names = Array1("_names", new SnapshotArrayElement { Ptr = "0xC", String = "x" });
        names.ArrayElements!.ElementType = "System.String";
        Snapshot(Class("Player", "asm", new[]
        {
            Array1("_arr", Element(Int("_slot", 1), Int("_count", 2))),
            Array1("_old", Element()),
            Int("_hp", 5),
            Array1("_empty"),
            new SnapshotFieldEntry { Name = "_null", Type = "G.Item[]", Ptr = "0x0000000000000000" },
            Array1("_slots", new SnapshotArrayElement { Ptr = "0x0000000000000000" }),
            numbers,
            names,
            new SnapshotFieldEntry { Name = "_bad", Type = "G.Item[]", Ptr = "0xB", ArrayError = "header_unreadable" },
            Array1("_gone", new SnapshotArrayElement { Ptr = "0xD", SnapshotElementClassError = "class_out_of_scope" }),
            new SnapshotFieldEntry { Name = "_raw", Type = "G.Item[]", Ptr = "0xB" },
        }));
        _pivot.ClassFqn             = "G.Player";
        _pivot.ArrayPivotMode       = true;
        _pivot.ArrayFieldName       = array;
        _pivot.InnerKeyFieldsText   = "_slot";
        _pivot.InnerValueFieldsText = "_count";
        _pivot.KeyFilter            = what == "filter" ? "zzz" : string.Empty;

        await _pivot.RunAsync();
        Assert.Empty(_pivot.ErrorMessage);
        Assert.Empty(_pivot.Results);
        Assert.Contains(expected, _pivot.StatusMessage);
        Assert.Equal(what == "uncaptured", _pivot.StatusMessage.Contains("Re-take"));

        if (what == "filter") return;   // the scoring knows no filter
        await _pivot.ScoreElementFieldsAsync();
        Assert.Contains(expected, _pivot.ElementFieldScoreStatus);
    }

    [Fact]
    public async Task AnArrayPivotOfAClassWithoutInstances_SaysSo()
    {
        Snapshot(Class("Player", "asm"));
        _pivot.ClassFqn             = "G.Player";
        _pivot.ArrayPivotMode       = true;
        _pivot.ArrayFieldName       = "_arr";
        _pivot.InnerKeyFieldsText   = "_slot";
        _pivot.InnerValueFieldsText = "_count";
        await _pivot.RunAsync();
        Assert.Contains("no instance of the class", _pivot.StatusMessage);
    }
}
