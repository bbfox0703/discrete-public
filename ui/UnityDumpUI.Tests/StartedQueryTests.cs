// StartedQueryTests — a query answers what was on screen when it started: its boxes can be
// changed while it loads the snapshots from the DB.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class StartedQueryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "StartedQueryTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;
    private readonly SnapshotViewModel _snap;

    public StartedQueryTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        _snap = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), _logger),
            new UserSettings { SnapshotDbDirectory = Path.Combine(_tempDir, "db"), AutoSaveSnapshots = false });
    }

    public void Dispose()
    {
        _logger.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SnapshotFieldEntry Int(string name, int value) => new()
        { Name = name, Type = "System.Int32", ValueRaw = value.ToString(CultureInfo.InvariantCulture) };

    private static SnapshotClassEntry Class(string name, string assembly, params SnapshotFieldEntry[] fields) => new()
    {
        Assembly = assembly, Namespace = "G", Name = name,
        Instances = new List<SnapshotInstanceEntry> { new() { Address = "0x1000", Fields = fields.ToList() } },
    };

    private static SnapshotFieldEntry Bag() => new()
    {
        Name = "_bag", Type = "G.Item[]",
        ArrayElements = new SnapshotArrayElements
        {
            ElementType = "G.Item", Length = 1, Count = 1, IsPointer = true,
            Elements = new List<SnapshotArrayElement>
            {
                new() { Index = 0, Ptr = "0x9", Fields = new List<SnapshotFieldEntry> { Int("_slot", 3), Int("_count", 8) } },
            },
        },
    };

    /// <summary>Two snapshots that a query has to load from the DB first.</summary>
    private async Task SaveTwoAsync()
    {
        await _snap.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        for (int i = 0; i < 2; i++)
        {
            var env = new SnapshotEnvelope
            {
                ServerId = "s" + i, Label = "s" + i, CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T1{i}:00:00Z",
                GameBuildId = "b1", GameSessionId = "s", TotalClasses = 3, TotalInstances = 3, ClassesLoaded = true,
                Classes = new List<SnapshotClassEntry>
                {
                    Class("Player", "asm", Int("_id", 1), Int("_hp", 100 + i), Bag()),
                    Class("Player", "mod", Int("_id", 2), Int("_hp", 7)),
                    Class("Enemy", "asm", Int("_id", 5), Int("_hp", 50)),
                },
            };
            _snap.Snapshots.Add(env);
            await _snap.SaveSnapshotAsync(env).ConfigureAwait(true);
            env.Unload();
        }
    }

    private static async Task<PivotViewModel> RunAsync(PivotViewModel pivot, Action<PivotViewModel> meanwhile)
    {
        Task run = pivot.RunAsync();
        Assert.False(run.IsCompleted);
        meanwhile(pivot);
        await run.ConfigureAwait(true);
        Assert.Empty(pivot.ErrorMessage);
        return pivot;
    }

    private PivotViewModel PlayerPivot(bool array)
    {
        var pivot = new PivotViewModel(_snap, _logger);
        pivot.ReceiveClassHandoff("asm", "G.Player");
        pivot.ArrayPivotMode       = array;
        pivot.KeyFieldsText        = "_id";
        pivot.ValueFieldsText      = "_hp";
        pivot.ArrayFieldName       = "_bag";
        pivot.InnerKeyFieldsText   = "_slot";
        pivot.InnerValueFieldsText = "_count";
        return pivot;
    }

    [Theory]
    [InlineData(false, "1", "100 → 101")]
    [InlineData(true, "1, 3", "8 → 8")]
    public Task Pivot_OfAClassReplacedMeanwhile_IsOfTheOneItStartedWith(bool array, string key, string values) => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = await RunAsync(PlayerPivot(array), p =>
        {
            p.ReceiveClassHandoff("asm", "G.Enemy");
            p.KeyFilter = "no such key";
        }).ConfigureAwait(true);

        PivotResultRow row = Assert.Single(pivot.Results);
        Assert.Equal((key, values), (row.KeyTupleDisplay, row.TrajectoryDisplay));
        Assert.StartsWith("Pivot of G.Player [asm]", pivot.StatusMessage);
        Assert.Contains("changed meanwhile", pivot.StatusMessage);
        Assert.Equal("G.Enemy", pivot.ClassFqn);
    });

    [Fact]
    public Task Pivot_LeavesTheSameClassOfAnotherAssembly_ThatWasLoadedMeanwhile() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = await RunAsync(PlayerPivot(array: false),
            p => p.ReceiveClassHandoff("mod", "G.Player")).ConfigureAwait(true);
        Assert.Equal("100 → 101", Assert.Single(pivot.Results).TrajectoryDisplay);

        // Still the class of "mod": loading it once more takes nothing away.
        pivot.KeyFieldsText = "_id";
        pivot.ReceiveClassHandoff("mod", "G.Player");
        Assert.Equal("_id", pivot.KeyFieldsText);
    });

    [Fact]
    public Task Pivot_OfTheQueryOnScreen_SaysNothingAboutAChange() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = await RunAsync(PlayerPivot(array: false), p => p.InnerKeyFieldsText = "not in use").ConfigureAwait(true);
        Assert.Single(pivot.Results);
        Assert.DoesNotContain("meanwhile", pivot.StatusMessage);
    });

    [Fact]
    public Task FindByValue_LooksForWhatItStartedWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        var pivot = new PivotViewModel(_snap, _logger) { LocatorValue = "50", AssemblyFilter = "asm" };
        Task find = pivot.FindByValueAsync();
        Assert.False(find.IsCompleted);
        pivot.LocatorValue   = "7";
        pivot.AssemblyFilter = "mod";
        await find.ConfigureAwait(true);

        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal("G.Enemy", Assert.Single(pivot.LocatorHits).ClassFqn);
    });

    [Fact]
    public Task Spc_FiltersWithWhatItStartedWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        var spc = new SpcQueryViewModel(_snap, _logger) { ClassFilter = "Enemy" };
        Task run = spc.RunAsync();
        Assert.False(run.IsCompleted);
        spc.ClassFilter = "Player";
        spc.TypeFilter  = "System.String";
        spc.StaticsOnly = true;
        await run.ConfigureAwait(true);

        Assert.Empty(spc.ErrorMessage);
        Assert.Equal(new[] { "_hp", "_id" }, spc.Results.Select(m => m.FieldName).Order());
        Assert.All(spc.Results, m => Assert.Equal("G.Enemy", m.ClassFqn));
    });

    /// <summary>Starts a command, changes boxes while the snapshots load, and waits for it.</summary>
    private static async Task StartAsync(CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command, Action meanwhile)
    {
        Assert.True(command.CanExecute(null));
        Task run = command.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        meanwhile();
        await run.ConfigureAwait(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Scores_AreOfTheAssemblyAndValueFieldsTheyStartedWith(bool elements) => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = PlayerPivot(array: elements);
        pivot.ValueFieldsText = pivot.InnerValueFieldsText = string.Empty;
        await StartAsync(elements ? pivot.ScoreElementFieldsCommand : pivot.ScoreFieldsCommand, () =>
        {
            pivot.AssemblyFilter       = "mod";   // its class has no array
            pivot.ValueFieldsText      = "_id";
            pivot.InnerValueFieldsText = "_slot, _count";
        }).ConfigureAwait(true);

        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal(elements ? new[] { "_count", "_slot" } : new[] { "_bag", "_hp", "_id" },
            (elements ? pivot.ElementFieldScores : pivot.FieldScores).Select(f => f.FieldName).Order());
        Assert.NotEqual("(none)", elements ? pivot.SuggestedInnerKeyDisplay : pivot.SuggestedKeyDisplay);
    });

    [Fact]
    public Task Shortlist_IsOfTheAssemblyItStartedWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        var pivot = new PivotViewModel(_snap, _logger) { AssemblyFilter = "asm" };
        await StartAsync(pivot.AnalyzeClassesCommand, () => pivot.AssemblyFilter = "mod").ConfigureAwait(true);
        Assert.Equal(new[] { "asm", "asm" }, pivot.ClassShortlist.Select(r => r.Assembly));
    });

    [Fact]
    public Task Ranking_IsOfTheAssemblyAndCountItStartedWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        var pivot = new PivotViewModel(_snap, _logger) { AssemblyFilter = "asm", InterestTopN = 40 };
        await StartAsync(pivot.RankLikelyGameStateCommand, () =>
        {
            pivot.AssemblyFilter = "mod";
            pivot.InterestTopN   = 1;
        }).ConfigureAwait(true);
        Assert.Empty(pivot.ErrorMessage);
        Assert.Contains("from 2 candidate classes", pivot.InterestStatus);
        Assert.All(pivot.InterestRows, r => Assert.Equal("asm", r.Assembly));
    });

    [Fact]
    public Task SuggestKeyAndRun_PivotsWhatItStartedWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = PlayerPivot(array: false);
        pivot.KeyFieldsText = string.Empty;
        await StartAsync(pivot.SuggestKeyAndRunCommand, () =>
        {
            pivot.AssemblyFilter  = "mod";
            pivot.ValueFieldsText = "_bag";
            pivot.KeyFilter       = "no such key";
            pivot.ArrayPivotMode  = true;
            pivot.SelectionRows[0].Include = false;
        }).ConfigureAwait(true);

        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal("_id", pivot.KeyFieldsText);
        Assert.Equal("100 → 101", Assert.Single(pivot.Results).TrajectoryDisplay);
        Assert.Contains("[asm]", pivot.StatusMessage);
        Assert.Contains("changed meanwhile", pivot.StatusMessage);
    });

    [Fact]
    public Task SuggestKeyAndRun_SaysWhyTheKeyIsNotUsed_AndDoesNotRunWithTheOldOne() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = PlayerPivot(array: false);
        pivot.KeyFieldsText = "_bag";
        await StartAsync(pivot.SuggestKeyAndRunCommand, () => pivot.ValueFieldsText = "_hp, _id").ConfigureAwait(true);

        Assert.Contains("holds '_id'", pivot.ErrorMessage);
        Assert.Contains("Press 'Suggest key & run' again", pivot.ErrorMessage);
        Assert.Equal("_bag", pivot.KeyFieldsText);
        Assert.Empty(pivot.Results);
        Assert.Empty(pivot.StatusMessage);

        pivot.ValueFieldsText = "_hp";   // again, as the text says
        await StartAsync(pivot.SuggestKeyAndRunCommand, () => { }).ConfigureAwait(true);
        Assert.Empty(pivot.ErrorMessage);
        Assert.Equal("1", Assert.Single(pivot.Results).KeyTupleDisplay);
    });

    [Fact]
    public Task SuggestKeyAndRun_SaysThatTheClassWasChanged() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        PivotViewModel pivot = PlayerPivot(array: false);
        await StartAsync(pivot.SuggestKeyAndRunCommand, () => pivot.ClassFqn = "G.Enemy").ConfigureAwait(true);
        Assert.Contains("Another class was set", pivot.ErrorMessage);
        Assert.Empty(pivot.Results);
    });

    [Fact]
    public Task Diff_IsMadeWithTheOptionsItStartedWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        _snap.SelectedSnapshotA = _snap.Snapshots[0];
        _snap.SelectedSnapshotB = _snap.Snapshots[1];
        await StartAsync(_snap.DiffCommand, () => _snap.IncludeUnchangedRows = true).ConfigureAwait(true);
        Assert.Equal("_hp", Assert.Single(_snap.DiffRows).Field);
        Assert.Contains("unchanged NOT captured", _snap.StatusMessage);
    });

    [Fact]
    public Task ForceIncludeInstances_TickedDuringACrossSessionDiff_IsWhatTheDiffEndsWith() => UiThread.Run(async () =>
    {
        await SaveTwoAsync().ConfigureAwait(true);
        var other = new SnapshotEnvelope
        {
            ServerId = "o", Label = "o", CapturedAt = DateTime.UtcNow, CapturedAtUtc = "2026-05-30T10:00:00Z",
            GameBuildId = "b1", GameSessionId = "another", TotalClasses = 1, TotalInstances = 1, ClassesLoaded = true,
            Classes = new List<SnapshotClassEntry> { Class("Player", "asm", Int("_hp", 5)) },
        };
        _snap.Snapshots.Add(other);
        _snap.SelectedSnapshotA = _snap.Snapshots[0];
        _snap.SelectedSnapshotB = other;
        await StartAsync(_snap.DiffCommand, () => _snap.ForceIncludeInstancesCrossSession = true).ConfigureAwait(true);
        await UiThread.Until(() => _snap.DiffRows.Count > 0, "the diff that the tick starts").ConfigureAwait(true);
        Assert.Contains("Force-include is ON", _snap.CrossSessionBanner);
    });

    [Fact]
    public Task ForceIncludeInstances_UntickedDuringTheDiffItStarted_TheLaterDiffStays() => UiThread.Run(async () =>
    {
        await _snap.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        // No instance is in both, so the diff with the box on has far more to do.
        SnapshotEnvelope Big(string session, int firstAddress) => new()
        {
            ServerId = session, Label = session, CapturedAt = DateTime.UtcNow, CapturedAtUtc = "2026-05-30T10:00:00Z",
            GameBuildId = "b1", GameSessionId = session, TotalClasses = 1, TotalInstances = 100_000, ClassesLoaded = true,
            Classes = new List<SnapshotClassEntry>
            {
                new()
                {
                    Assembly = "asm", Namespace = "G", Name = "Player",
                    Instances = Enumerable.Range(firstAddress, 100_000).Select(n => new SnapshotInstanceEntry
                        { Address = "0x" + n.ToString("X", CultureInfo.InvariantCulture), Fields = new List<SnapshotFieldEntry> { Int("_hp", 5) } }).ToList(),
                },
            },
        };
        SnapshotEnvelope a = Big("one", 0), b = Big("two", 1_000_000);
        _snap.Snapshots.Add(a);
        _snap.Snapshots.Add(b);
        _snap.SelectedSnapshotA = a;
        _snap.SelectedSnapshotB = b;
        await _snap.DiffAsync().ConfigureAwait(true);

        _snap.ForceIncludeInstancesCrossSession = true;
        Task withInstances = _snap.DiffAsync();
        _snap.ForceIncludeInstancesCrossSession = false;
        Task last = _snap.DiffAsync();
        await Task.WhenAll(withInstances, last).ConfigureAwait(true);
        Assert.Empty(_snap.DiffRows);
        Assert.DoesNotContain("Force-include is ON", _snap.CrossSessionBanner);
    });
}
