// SnapshotResultTests — what the SPC and Class Pivot tabs show goes when one of the snapshots it
// was computed from goes, and stays as long as they are all there.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class SnapshotResultTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "SnapshotResultTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;
    private readonly SnapshotViewModel _snap;
    private readonly PivotViewModel _pivot;
    private readonly SpcQueryViewModel _spc;
    private readonly Dictionary<string, Shown> _shown;

    public SnapshotResultTests()
    {
        SQLitePCL.Batteries_V2.Init();
        Directory.CreateDirectory(_tempDir);
        _logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        _snap = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), _logger), Settings());
        _pivot = new PivotViewModel(_snap, _logger)
        {
            ClassFqn = "G.Player", KeyFieldsText = "_id", ValueFieldsText = "_hp", LocatorValue = "7", ArrayFieldName = "_bag",
        };
        _spc = new SpcQueryViewModel(_snap, _logger) { IsGroupMode = true };
        foreach (SpcGroupSlotInput slot in _spc.GroupInputs) { slot.FirstKind = "Any"; slot.RestKind = "Any"; }

        _shown = new()
        {
            ["spc"] = new(_spc.RunCommand, () => _spc.Results.Count, () => _spc.StatusMessage, () => _spc.ErrorMessage),
            ["spc group"] = new(_spc.RunGroupCommand, () => _spc.GroupResults.Count, () => _spc.StatusMessage, () => _spc.ErrorMessage)
            {
                Select = () => _spc.SelectedGroupRow = _spc.GroupResults[0], Selected = () => _spc.SelectedGroupRow,
                Refilter = () => _spc.IgnoreSystemAssembliesGroup = false,
            },
            ["pivot"] = new(_pivot.RunCommand, () => _pivot.Results.Count, () => _pivot.StatusMessage, () => _pivot.ErrorMessage),
            ["find"] = new(_pivot.FindByValueCommand, () => _pivot.LocatorHits.Count, () => _pivot.LocatorStatus, () => _pivot.ErrorMessage)
            {
                Select = () => _pivot.SelectedLocatorHit = _pivot.LocatorHits[0], Selected = () => _pivot.SelectedLocatorHit,
            },
            ["shortlist"] = new(_pivot.AnalyzeClassesCommand, () => _pivot.ClassShortlist.Count, () => _pivot.ShortlistStatus, () => _pivot.ErrorMessage)
            {
                Select = () => _pivot.SelectedShortlistRow = _pivot.ClassShortlist[0],
                Selected = () => _pivot.SelectedShortlistRow ?? (object?)_pivot.ShortlistFields.FirstOrDefault(),
                Refilter = () => _pivot.ShortlistShowPartial = true,
            },
            ["rank"] = new(_pivot.RankLikelyGameStateCommand, () => _pivot.InterestRows.Count, () => _pivot.InterestStatus, () => _pivot.ErrorMessage)
            {
                Select = () => _pivot.SelectedInterestRow = _pivot.InterestRows[0],
                Selected = () => _pivot.SelectedInterestRow ?? (object?)_pivot.InterestPreview.FirstOrDefault(),
                Refilter = () => _pivot.InterestFilter = "G.",
            },
            ["fields"] = new(_pivot.ScoreFieldsCommand, () => _pivot.FieldScores.Count, () => _pivot.FieldScoreStatus, () => _pivot.ErrorMessage)
            {
                Selected = () => _pivot.SuggestedKeyDisplay + _pivot.SuggestedKeyReason is { Length: > 0 } s ? s : null,
                Refilter = () => _pivot.FieldScoreFilter = "_", Prompt = "Set a Class FQN",
            },
            ["elements"] = new(_pivot.ScoreElementFieldsCommand, () => _pivot.ElementFieldScores.Count, () => _pivot.ElementFieldScoreStatus, () => _pivot.ErrorMessage)
            {
                Selected = () => _pivot.SuggestedInnerKeyDisplay + _pivot.SuggestedInnerKeyReason is { Length: > 0 } s ? s : null,
                Refilter = () => _pivot.ElementFieldScoreFilter = "_", Prompt = "Set a Class FQN",
            },
        };
    }

    public void Dispose()
    {
        _logger.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>One result on screen: the command that makes it, and what shows it.</summary>
    private sealed record Shown(IAsyncRelayCommand Command, Func<int> Rows, Func<string> Status, Func<string> Error)
    {
        public Action Select { get; init; } = () => { };
        public Func<object?>? Selected { get; init; }
        /// <summary>Fills the grid again from the unfiltered rows that are kept.</summary>
        public Action Refilter { get; init; } = () => { };
        public string Prompt { get; init; } = string.Empty;

        public async Task RunAsync()
        {
            Assert.True(Command.CanExecute(null));
            await Command.ExecuteAsync(null).ConfigureAwait(true);
            Assert.Empty(Error());
            Assert.NotEqual(0, Rows());
        }

        public void AssertThere()
        {
            Assert.NotEqual(0, Rows());
            Assert.Matches(@"\d", Status());
            if (Selected is not null) Assert.NotNull(Selected());
        }

        public void AssertGone()
        {
            Assert.Equal(0, Rows());
            if (Prompt.Length == 0) Assert.Empty(Status());
            else                    Assert.StartsWith(Prompt, Status());
            if (Selected is not null) Assert.Null(Selected());
            Refilter();
            Assert.Equal(0, Rows());
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private UserSettings Settings(long pruneBytes = 0) => new()
    {
        SnapshotDbDirectory = Path.Combine(_tempDir, "db"), AutoSaveSnapshots = false, AutoPruneThresholdBytes = pruneBytes,
    };

    private static SnapshotFieldEntry Int(string name, int value) => new()
        { Name = name, Type = "System.Int32", ValueRaw = value.ToString(CultureInfo.InvariantCulture) };

    private static SnapshotInstanceEntry Player(int id, int hp) => new()
    {
        Address = $"0x{id}000",
        Fields = new List<SnapshotFieldEntry>
        {
            Int("_id", id), Int("_hp", hp), Int("_max", 7),
            new()
            {
                Name = "_bag", Type = "G.Item[]",
                ArrayElements = new SnapshotArrayElements
                {
                    ElementType = "G.Item", Length = 2, Count = 2, IsPointer = true,
                    Elements = Enumerable.Range(0, 2).Select(i => new SnapshotArrayElement
                        { Index = i, Ptr = "0x9", Fields = new List<SnapshotFieldEntry> { Int("_slot", i), Int("_count", 8) } }).ToList(),
                },
            },
        },
    };

    // With so many objects a query is still at work when it has given the UI thread back.
    private const int Many = 2000;

    private SnapshotEnvelope Add(int n, int more = 0, string session = "s")
    {
        var env = new SnapshotEnvelope
        {
            ServerId = "s" + n, Label = "s" + n, CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T1{n}:00:00Z",
            GameBuildId = "b1", GameSessionId = session, TotalClasses = 1, TotalInstances = 2, ClassesLoaded = true, IsDirty = true,
            Classes = new List<SnapshotClassEntry>
            {
                new()
                {
                    Assembly = "asm", Namespace = "G", Name = "Player",
                    Instances = Enumerable.Range(3, more).Select(id => Player(id, 300 + n))
                        .Prepend(Player(2, 200 - n)).Prepend(Player(1, 100 + n)).ToList(),
                },
            },
        };
        _snap.Snapshots.Add(env);
        return env;
    }

    private void Tick(params SnapshotEnvelope[] of)
    {
        foreach (PivotSnapshotRow r in _pivot.SelectionRows) r.Include = of.Contains(r.Snapshot);
        foreach (SpcSnapshotRow r in _spc.SelectionRows)     r.Include = of.Contains(r.Snapshot);
    }

    public static TheoryData<string> Kinds => new() { "spc", "spc group", "pivot", "find", "shortlist", "rank", "fields", "elements" };

    private static readonly string[] s_goes  = { "switch", "closed", "drop", "delete", "prune", "clear" };
    private static readonly string[] s_stays = { "drop other", "new", "unload", "keeps unsaved" };

    public static TheoryData<string, string, bool> KindsAndEvents
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (string kind in Kinds.Select(k => k.Data))
            {
                foreach (string how in s_goes)  data.Add(kind, how, true);
                foreach (string how in s_stays) data.Add(kind, how, false);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(KindsAndEvents))]
    public Task AResult_GoesWithItsSnapshots_AndNotBefore(string kind, string how, bool gone) => UiThread.Run(async () =>
    {
        await _snap.OnGameDbContextAsync("b1", "mono.dll", Ct);
        SnapshotEnvelope a = Add(0), b = Add(1), other = Add(2);
        if (how != "keeps unsaved")
            foreach (SnapshotEnvelope env in new[] { a, b }) await _snap.SaveSnapshotAsync(env);
        Tick(a, b);
        Shown shown = _shown[kind];
        await shown.RunAsync();
        shown.Select();

        switch (how)
        {
            case "switch" or "keeps unsaved": await _snap.OnGameDbContextAsync("b2", "other.dll", Ct); break;
            case "closed":
                File.WriteAllText(Path.Combine(_tempDir, "blocked"), "");
                _snap.Settings.SnapshotDbDirectory = Path.Combine(_tempDir, "blocked");
                await _snap.OnGameDbContextAsync("b2", "other.dll", Ct);
                Assert.Null(_snap.Store);
                break;
            case "drop":
                _snap.SelectedSnapshotA = a;
                _snap.DropSnapshotACommand.Execute(null);
                break;
            case "delete": await _snap.DeleteSnapshotFromDbCommand.ExecuteAsync(b); break;
            case "prune":
                await _snap.ApplySettingsAsync(Settings(pruneBytes: 1), Ct);
                Assert.DoesNotContain(a, _snap.Snapshots);
                Assert.Contains(b, _snap.Snapshots);
                break;
            case "clear": _snap.ClearAllCommand.Execute(null); break;
            case "drop other":
                _snap.SelectedSnapshotB = other;
                _snap.DropSnapshotBCommand.Execute(null);
                Assert.DoesNotContain(other, _snap.Snapshots);
                break;
            case "new": Add(3); break;
            case "unload": a.Unload(); b.Unload(); break;
        }
        if (gone) shown.AssertGone();
        else      shown.AssertThere();
    });

    [Theory]
    [MemberData(nameof(Kinds))]
    public Task ARunWhoseSnapshotsGoMeanwhile_ShowsNothing_AndSaysWhy(string kind) => UiThread.Run(async () =>
    {
        Add(0, Many);
        Add(1, Many);
        Shown shown = _shown[kind];
        Task run = shown.Command.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        _snap.ClearAllCommand.Execute(null);
        await run;

        Assert.Equal(0, shown.Rows());
        Assert.Contains("no longer available", shown.Error());
        Assert.DoesNotContain("Hydrating", shown.Status());
        Assert.Empty(_pivot.ModeBanner);
        Assert.False(_pivot.IsRunning || _spc.IsRunning);
    });

    /// <summary>The result on screen and the one that is on its way are of different snapshots.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public Task ARun_ShowsItsResult_WhenOnlyThoseOfTheLastOneWent(string kind) => UiThread.Run(async () =>
    {
        SnapshotEnvelope a = Add(0), b = Add(1), c = Add(2, Many), d = Add(3, Many);
        Shown shown = _shown[kind];
        Tick(a, b);
        await shown.RunAsync();

        Tick(c, d);
        Task run = shown.Command.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        _snap.SelectedSnapshotA = a;
        _snap.DropSnapshotACommand.Execute(null);
        Assert.Equal(0, shown.Rows());
        await run;
        Assert.Empty(shown.Error());
        Assert.NotEqual(0, shown.Rows());

        _snap.SelectedSnapshotA = b;   // the last run has nothing to do with it
        _snap.DropSnapshotACommand.Execute(null);
        Assert.NotEqual(0, shown.Rows());
        _snap.SelectedSnapshotA = c;
        _snap.DropSnapshotACommand.Execute(null);
        shown.AssertGone();
    });

    [Theory]
    [MemberData(nameof(Kinds))]
    public Task ARunThatIsDropped_LeavesTheLastResult_OrNoStatusOfOne(string kind) => UiThread.Run(async () =>
    {
        SnapshotEnvelope a = Add(0), b = Add(1), c = Add(2, Many), d = Add(3, Many);
        Shown shown = _shown[kind];
        Tick(a, b);
        await shown.RunAsync();
        int rows = shown.Rows();
        string status = shown.Status();

        Tick(c, d);
        Task run = shown.Command.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        _snap.SelectedSnapshotA = c;
        _snap.DropSnapshotACommand.Execute(null);
        await run;
        Assert.Contains("no longer available", shown.Error());
        bool emptiedByTheRun = kind is "spc group" or "find";
        Assert.Equal(emptiedByTheRun ? 0 : rows, shown.Rows());
        if (emptiedByTheRun) Assert.Empty(shown.Status());
        else if (kind is "spc" or "pivot") Assert.Equal(status, shown.Status());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AStatusOrBannerThatSaysSomethingElse_StaysOrGoesWithItsOwnResult(bool pivot) => UiThread.Run(async () =>
    {
        SnapshotEnvelope a = Add(0);
        var later = new SnapshotEnvelope
        {
            ServerId = "x", Label = "x", CapturedAt = DateTime.UtcNow, CapturedAtUtc = "2026-05-30T10:00:00Z",
            GameBuildId = "b1", GameSessionId = "another", TotalClasses = 1, TotalInstances = 2, ClassesLoaded = true,
            Classes = a.Classes,
        };
        _snap.Snapshots.Add(later);
        _pivot.CopyToClipboardAsync = _spc.CopyToClipboardAsync = _ => Task.FromResult(true);
        if (pivot)
        {
            await _pivot.RunCommand.ExecuteAsync(null);
            Assert.Contains("Cross-session", _pivot.ModeBanner);
            await _pivot.CopyKeyTupleCommand.ExecuteAsync(_pivot.Results[0]);
        }
        else
        {
            a.Classes[0].Statics = new List<SnapshotFieldEntry> { Int("s_best", 1) };
            await _spc.RunCommand.ExecuteAsync(null);
            Assert.Contains("Cross-session", _spc.ModeBanner);
            await _spc.CopyClassFieldCommand.ExecuteAsync(_spc.Results[0]);
        }
        _snap.ClearAllCommand.Execute(null);
        Assert.StartsWith("Copied", pivot ? _pivot.StatusMessage : _spc.StatusMessage);
        Assert.Empty(pivot ? _pivot.ModeBanner : _spc.ModeBanner);
    });

    [Fact]
    public Task ALargeSpcRunThatIsDropped_LeavesNoProgressText() => UiThread.Run(async () =>
    {
        for (int i = 0; i < 6; i++) Add(i, Many);
        Task run = _spc.RunCommand.ExecuteAsync(null);
        Assert.StartsWith("Hydrating 6", _spc.StatusMessage);
        _snap.ClearAllCommand.Execute(null);
        await run;
        Assert.Empty(_spc.StatusMessage);
        Assert.Contains("no longer available", _spc.ErrorMessage);
    });

    [Fact]
    public Task ALargeSpcRunThatIsDropped_LeavesTheStatusOfTheRowsThatStay() => UiThread.Run(async () =>
    {
        SnapshotEnvelope a = Add(0), b = Add(1);
        Tick(a, b);
        await _spc.RunCommand.ExecuteAsync(null);
        string status = _spc.StatusMessage;
        SnapshotEnvelope[] six = Enumerable.Range(2, 6).Select(i => Add(i, Many)).ToArray();
        Tick(six);
        Task run = _spc.RunCommand.ExecuteAsync(null);
        Assert.StartsWith("Hydrating 6", _spc.StatusMessage);
        _snap.SelectedSnapshotA = six[0];
        _snap.DropSnapshotACommand.Execute(null);
        await run;
        Assert.NotEmpty(_spc.Results);
        Assert.Equal(status, _spc.StatusMessage);
    });

    [Theory]
    [InlineData("spc")]
    [InlineData("spc group")]
    public Task AnSpcRun_ShowsThatItWorks_AfterTheLastResultWent(string kind) => UiThread.Run(async () =>
    {
        Func<bool> strip = kind == "spc" ? () => _spc.HasStatusStrip : () => _spc.HasGroupStatusStrip;
        Add(0);
        Add(1);
        await _shown[kind].RunAsync();
        _snap.ClearAllCommand.Execute(null);
        Assert.False(strip());

        Add(2, Many);
        Add(3, Many);
        var told = new List<string?>();
        _spc.PropertyChanged += (_, e) => told.Add(e.PropertyName);
        Task run = _shown[kind].Command.ExecuteAsync(null);
        Assert.True(_spc.IsRunning);
        Assert.Contains(kind == "spc" ? nameof(_spc.HasStatusStrip) : nameof(_spc.HasGroupStatusStrip), told);
        Assert.True(strip());
        await run;
        Assert.True(strip());
    });

    /// <summary>The banner is about the rows on screen, so a run that is not done has none.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheModeBanner_ComesWithTheResult(bool pivot) => UiThread.Run(async () =>
    {
        Add(0, Many, "one");
        Add(1, Many, "two");
        Func<string> banner = pivot ? () => _pivot.ModeBanner : () => _spc.ModeBanner;
        Task run = _shown[pivot ? "pivot" : "spc"].Command.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        Assert.Empty(banner());
        await run;
        Assert.Contains("Cross-session", banner());
        if (!pivot) Assert.True(_spc.HasStatusStrip);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALookup_GoesWithItsSnapshots_AndNotBefore(bool byClass) => UiThread.Run(async () =>
    {
        _snap.SelectedSnapshotA = Add(0);
        SnapshotEnvelope other = Add(1);
        _snap.DebugLookupClass   = "Player";
        _snap.DebugLookupAddress = "0x1000";
        IAsyncRelayCommand lookup = byClass ? _snap.DebugLookupClassInstancesCommand : _snap.DebugLookupInstanceCommand;
        await lookup.ExecuteAsync(null);
        string output = _snap.DebugLookupOutput;
        Assert.Contains(byClass ? "0x1000" : "Per-field diff at this address", output);

        _snap.SelectedSnapshotB = other;
        _snap.DropSnapshotBCommand.Execute(null);
        Assert.Equal(output, _snap.DebugLookupOutput);
        _snap.DropSnapshotACommand.Execute(null);
        Assert.Empty(_snap.DebugLookupOutput);
    });

    [Fact]
    public Task AFindByDelta_IsOfItsTwoSnapshots() => UiThread.Run(async () =>
    {
        SnapshotEnvelope a = Add(0);
        Add(1);
        SnapshotEnvelope other = Add(2);
        _pivot.LocatorDeltaMode  = true;
        _pivot.LocatorDelta      = "1";
        _pivot.LocatorSnapA      = _pivot.SelectionRows[0];
        _pivot.LocatorSnapB      = _pivot.SelectionRows[1];
        await _shown["find"].RunAsync();
        _snap.SelectedSnapshotA = other;
        _snap.DropSnapshotACommand.Execute(null);
        Assert.NotEmpty(_pivot.LocatorHits);
        _snap.SelectedSnapshotA = a;
        _snap.DropSnapshotACommand.Execute(null);
        Assert.Empty(_pivot.LocatorHits);
    });
}
