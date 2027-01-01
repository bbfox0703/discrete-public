// SnapshotTabStateTests — what the Snapshot tab and its capture window show follows the
// snapshots: values as they were captured, the options a capture ran with, and status texts
// that change with what is in memory and in the DB.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class SnapshotTabStateTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "SnapshotTabStateTests_" + Guid.NewGuid().ToString("N"));

    public SnapshotTabStateTests()
    {
        SQLitePCL.Batteries_V2.Init();
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private UserSettings Settings(long pruneBytes = 0, bool autoSave = false) => new()
    {
        SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
        AutoSaveSnapshots       = autoSave,
        AutoPruneThresholdBytes = pruneBytes,
    };

    private SnapshotViewModel BuildVm(BackendAdapter? backend = null, BulkOperationGate? gate = null, bool autoSave = false)
    {
        var logger = new FileLogger(Path.Combine(_tempDir, "logs-" + Guid.NewGuid().ToString("N")));
        return new SnapshotViewModel(backend ?? new BackendAdapter(new PipeClient("tests-never-connect")), logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), logger), Settings(autoSave: autoSave), gate);
    }

    private static SnapshotFieldEntry Num(string name, string json, string type = "System.Int64") => new()
    {
        Name = name, Type = type, Value = JsonDocument.Parse(json).RootElement.Clone(),
    };

    private static SnapshotFieldEntry Text(string name, string? text, string ptr) => new()
    {
        Name = name, Type = "System.String", StringValue = text, Ptr = ptr,
    };

    /// <summary>One class with one instance; <paramref name="statics"/> are its static fields.</summary>
    private static SnapshotEnvelope Env(string label, SnapshotFieldEntry[] fields,
        SnapshotFieldEntry[]? statics = null, string session = "s1", int hour = 10) => new()
    {
        ServerId = label, Label = label,
        CapturedAt = new DateTime(2026, 5, 29, hour, 0, 0, DateTimeKind.Utc),
        CapturedAtUtc = $"2026-05-29T{hour:00}:00:00Z",
        GameBuildId = "b1", GameSessionId = session, TotalClasses = 1, TotalInstances = 1,
        ClassesLoaded = true, IsDirty = true,
        Classes = new List<SnapshotClassEntry>
        {
            new()
            {
                Assembly = "Assembly-CSharp", Namespace = "Game", Name = "Stat",
                Statics = statics?.ToList(),
                Instances = new List<SnapshotInstanceEntry> { new() { Address = "0x1000", Fields = fields.ToList() } },
            },
        },
    };

    private static async Task<SnapshotViewModel> DiffAsync(SnapshotViewModel vm, SnapshotEnvelope a, SnapshotEnvelope b)
    {
        foreach (SnapshotEnvelope env in new[] { a, b })
            if (!vm.Snapshots.Contains(env)) vm.Snapshots.Add(env);
        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync().ConfigureAwait(true);
        Assert.Null(vm.ErrorMessage);
        return vm;
    }

    // ─── Empty strings ─────────────────────────────────────────────────

    private static SnapshotFieldEntry[] StringsOfEveryShape(string text, string ptr) => new[]
    {
        Text("name", text, ptr),
        new SnapshotFieldEntry
        {
            Name = "names", Type = "System.String[]", Offset = 8,
            ArrayElements = new SnapshotArrayElements
            {
                ElementType = "System.String", Length = 1, Count = 1,
                Elements = new List<SnapshotArrayElement> { new() { Index = 0, String = text, Ptr = ptr } },
            },
        },
        new SnapshotFieldEntry
        {
            Name = "rec", Type = "Game.Rec", Offset = 16, Fields = new List<SnapshotFieldEntry> { Text("title", text, ptr) },
        },
    };

    [Fact]
    public async Task EmptyString_IsAnEmptyText_WhereverItIs_AndInASavedSnapshotToo()
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        SnapshotEnvelope saved = Env("old", StringsOfEveryShape("", "0xE0"));
        vm.Snapshots.Add(saved);
        await vm.SaveSnapshotAsync(saved);
        saved.Unload();   // what the diff reads comes out of the DB

        await DiffAsync(vm, saved, Env("new", StringsOfEveryShape("", "0xE8")));
        Assert.Empty(vm.DiffRows);
        Assert.Equal(new[] { "\"\"", "\"\"", "(\"\")", "\"\"" },
            new[] { "name", "names[0]", "rec", "rec.title" }
                .Select(f => saved.FieldIndex.Values.Single(v => v.FieldName == f).ValueDisplay));

        await DiffAsync(vm, saved, Env("named", new[] { Text("name", "Bob", "0xF0") }));
        SnapshotDiffRow row = Assert.Single(vm.DiffRows, r => r.ChangeKind == "changed");
        Assert.Equal(("\"\"", "\"Bob\"", DiffRowKind.String), (row.OldValue, row.NewValue, row.Kind));
    }

    [Fact]
    public async Task EmptyString_DiffersFromNullAndFromUnreadable_WhichKeepTheirAddress()
    {
        var unreadable = Text("c", null, "0xE0");
        unreadable.StringError = "chars unreadable";
        SnapshotViewModel vm = await DiffAsync(BuildVm(),
            Env("a", new[] { Text("n", null, "0x0"), Text("c", "", "0xE0") }),
            Env("b", new[] { Text("n", "", "0xE0"), unreadable }));
        Assert.Equal(new[] { ("c", "\"\"", "ptr=0xE0"), ("n", "ptr=0x0", "\"\"") },
            vm.DiffRows.OrderBy(r => r.Field).Select(r => (r.Field, r.OldValue, r.NewValue)));
        Assert.All(vm.DiffRows, r => Assert.Equal(DiffRowKind.String, r.Kind));
    }

    [Fact]
    public void EmptyString_IsFoundByTheValueLocator_AsText()
    {
        ValueLocatorResult r = SnapshotValueLocatorEngine.Run(new ValueLocatorQuery
        {
            Snapshots = new[] { Env("a", StringsOfEveryShape("", "0xE0")) }, ExactValue = "\"\"", IncludeArrayElements = true,
        });
        Assert.Equal(new[] { "name", "names[]", "rec.title" }, r.Hits.Select(h => h.FieldName).Order());
    }

    [Fact]
    public void EmptyStrings_AreNoAddresses_ForTheKeyDiscovery()
    {
        KeyDiscoveryResult r = KeyDiscoveryEngine.Run(new KeyDiscoveryQuery
        {
            Snapshots = new[] { Env("a", new[] { Text("_name", "", "0xE0") }) },
            Assembly = "Assembly-CSharp", ClassFqn = "Game.Stat",
        });
        Assert.Equal(0.85, Assert.Single(r.Fields).TypePrior, 3);
    }

    // ─── The value range of the diff ───────────────────────────────────

    // A float 0.1 and 0.3 as the DLL sends them, and the next float outside each.
    private const string Tenth = "0.10000000149011612", BelowTenth = "0.09999999403953552",
                         ThreeTenths = "0.30000001192092896", AboveThreeTenths = "0.3000000417232513";

    [Theory]
    [InlineData("System.Single", Tenth, "0.1", "0.3", true)]
    [InlineData("System.Single", ThreeTenths, "0.1", "0.3", true)]
    [InlineData("System.Single", BelowTenth, "0.1", "0.3", false)]
    [InlineData("System.Single", AboveThreeTenths, "0.1", "0.3", false)]
    [InlineData("System.Single", ThreeTenths, "0.3", null, true)]
    [InlineData("System.Single", ThreeTenths, null, "0.3", true)]
    [InlineData("System.Single", "0.699999988079071", "0.7", "0.8", true)]
    [InlineData("System.Double", "0.3", "0.1", "0.3", true)]
    [InlineData("System.Double", ThreeTenths, "0.1", "0.3", false)]
    [InlineData("System.Double", "925.8910920125857", "925.8910920125857", "925.8910920125857", true)]
    [InlineData("System.Int32", "40", "39.5", "40", true)]
    [InlineData("System.Int32", "41", "39.5", "40.9", false)]
    [InlineData("System.Int64", "638000000000000001", "638000000000000001", "638000000000000001", true)]
    [InlineData("System.Int64", "638000000000000002", "638000000000000001", "638000000000000001", false)]
    [InlineData("System.UInt64", "18446744073709551615", "18446744073709551615", null, true)]
    [InlineData("System.Int64", "4503599627370496", "4503599627370496.5", null, false)]
    [InlineData("System.Int64", "4503599627370497", "4503599627370496.5", null, true)]
    [InlineData("System.Int64", "4503599627370498", "0", "4503599627370497.5", false)]
    [InlineData("System.Int64", "638000000000000002", "0", "638000000000000001.5", false)]
    [InlineData("System.Double", "4503599627370496", "4503599627370496.5", null, true)]
    [InlineData("System.UInt64", "18446744073709551614", "18446744073709551615", null, false)]
    public async Task Diff_TheValueRange_IsComparedAsTheFieldHoldsIt(
        string type, string held, string? min, string? max, bool shown)
    {
        string outside = min is null ? "1000" : "-5";
        SnapshotViewModel vm = await DiffAsync(BuildVm(),
            Env("a", new[] { Num("v", outside, type) }), Env("b", new[] { Num("v", held, type) }));
        static decimal? Typed(string? s)
            => s is null ? null : decimal.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        vm.PendingValueRangeMin = Typed(min);
        vm.PendingValueRangeMax = Typed(max);
        vm.ApplyValueRangeFilterCommand.Execute(null);
        Assert.Equal(shown ? 1 : 0, vm.FilteredDiffRows.Count);
    }

    // ─── 64-bit integers ───────────────────────────────────────────────

    [Theory]
    [InlineData("638000000000000001", "638000000000000002", "+1", DiffRowKindSubclass.Increased)]
    [InlineData("638000000000000002", "638000000000000001", "-1", DiffRowKindSubclass.Decreased)]
    [InlineData("-9223372036854775808", "18446744073709551615", "+27670116110564327423", DiffRowKindSubclass.Increased)]
    [InlineData("18446744073709551615", "-9223372036854775808", "-27670116110564327423", DiffRowKindSubclass.Decreased)]
    [InlineData("100", "80", "-20", DiffRowKindSubclass.Decreased)]
    [InlineData("1.5", "2", "+0.5", DiffRowKindSubclass.Increased)]
    [InlineData("2.0", "1.25", "-0.75", DiffRowKindSubclass.Decreased)]
    [InlineData("1", "1.0", "0", DiffRowKindSubclass.OtherChanged)]
    public async Task Diff_IntegersAreSubtractedExactly(string from, string to, string delta, DiffRowKindSubclass direction)
    {
        SnapshotViewModel vm = await DiffAsync(BuildVm(),
            Env("a", new[] { Num("id", from) }), Env("b", new[] { Num("id", to) }));
        Assert.Equal(delta, Assert.Single(vm.DiffRows).Delta);

        vm.ShowIncreased    = direction == DiffRowKindSubclass.Increased;
        vm.ShowDecreased    = direction == DiffRowKindSubclass.Decreased;
        vm.ShowOtherChanged = direction == DiffRowKindSubclass.OtherChanged;
        Assert.Single(vm.FilteredDiffRows);
    }

    [Theory]
    [InlineData("76561198012345679")]
    [InlineData("638712345678901234")]
    [InlineData("18446744073709551615")]
    [InlineData("1.100000023841858")]
    public void GroupRows_ShowTheNumberAsCaptured(string value)
    {
        SnapshotEnvelope[] snaps =
        {
            Env("a", new[] { Num("id", "1"), Num("hp", "5") }), Env("b", new[] { Num("id", value), Num("hp", "5") }),
        };
        GroupScanMatches snapshot = SnapshotGroupEngine.Run(new SnapshotGroupQuery
        {
            Snapshots = snaps,
            Slots = new[]
            {
                new SnapshotGroupSlot { Predicate = GroupMatch.Predicate.Changed },
                new SnapshotGroupSlot { Predicate = GroupMatch.Predicate.Unchanged },
            },
        });
        GroupScanMatches spc = SpcGroupEngine.Run(new SpcGroupQuery
        {
            Snapshots = snaps,
            Slots = new[]
            {
                new SpcGroupSlot { Predicates = new[] { SpcPredicate.Exact(1), SpcPredicate.Increased } },
                new SpcGroupSlot { Predicates = new[] { SpcPredicate.Exact(5), SpcPredicate.Unchanged } },
            },
        });
        foreach (GroupScanMatches found in new[] { snapshot, spc })
            Assert.Equal(new[] { value, "5" },
                new GroupCandidateRow(Assert.Single(found)).Slots.Select(s => s.CurrentValue));
    }

    [Theory]
    [InlineData("12", JsonValueKind.Number, "12")]
    [InlineData("-1.5e3", JsonValueKind.Number, "-1.5e3")]
    [InlineData("+5", JsonValueKind.String, "+5")]
    [InlineData("NaN", JsonValueKind.String, "NaN")]
    [InlineData("\"12\"", JsonValueKind.String, "\"12\"")]
    [InlineData("true", JsonValueKind.String, "true")]
    [InlineData("(err: unreadable)", JsonValueKind.String, "(err: unreadable)")]
    public void GroupValue_IsANumberOrAString(string display, JsonValueKind kind, string shown)
    {
        JsonElement value = GroupMatch.ValueElement(display);
        Assert.Equal((kind, shown), (value.ValueKind, value.ToString()));
    }

    // ─── Capture options ───────────────────────────────────────────────

    private const string BeginOk = """
        { "ok": true, "snapshotId": "snap-1", "capturedAt": "2026-05-29T12:00:00Z",
          "gameBuildId": "b1", "gameSessionId": "s1", "totalClasses": 1, "totalInstances": 0, "plan": [] }
        """;
    private const string ChunkOk = """
        { "ok": true, "snapshotId": "snap-1", "cursor": 0, "nextCursor": 25, "done": true,
          "classes": [ { "assembly": "Assembly-CSharp", "namespace": "Game", "name": "A", "instances": [] } ] }
        """;
    private const string EndOk = """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """;

    /// <summary>Run one capture that is saved on the way; returns the view model and the
    /// request that started it.</summary>
    private async Task<(SnapshotViewModel Vm, JsonElement Begin)> CaptureAsync(Action<SnapshotViewModel> options)
    {
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(new[] { BeginOk, ChunkOk, EndOk }, Ct);
        SnapshotViewModel vm = BuildVm(fp.Adapter, autoSave: true);
        await vm.OnGameDbContextAsync("b1", "Game.exe", Ct);
        options(vm);
        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Null(vm.ErrorMessage);
        string request = (await fp.ServerTask)[0];
        return (vm, JsonDocument.Parse(request).RootElement.GetProperty("args").Clone());
    }

    [Theory]
    [InlineData("My Game Scripts", "My Game Scripts")]
    [InlineData("Assembly-CSharp, My Game Scripts", "Assembly-CSharp|My Game Scripts")]
    [InlineData("Core My Game Scripts\tAssembly-CSharp", "Core|My Game Scripts|Assembly-CSharp")]
    [InlineData("My Game My Game Scripts", "My Game|My Game Scripts")]
    [InlineData("My Game Scripts2", "My Game|Scripts2")]
    [InlineData("A B;C,,A", "A|B|C")]
    [InlineData("  ", "")]
    public void Scope_KeepsAKnownNameWithSpacesWhole(string text, string expected)
        => Assert.Equal(expected, string.Join('|', SnapshotViewModel.ParseScopeAssemblies(
            text, new[] { "Assembly-CSharp", "My Game", "My Game Scripts" })));

    [Fact]
    public async Task Capture_AsksForTheAssemblyThatHasSpacesInItsName()
    {
        (_, JsonElement begin) = await CaptureAsync(vm =>
        {
            vm.KnownScopeAssemblies.Add("My Game Scripts");
            vm.ScopeAssembliesText = "My Game Scripts";
        });
        Assert.Equal(new[] { "My Game Scripts" }, begin.GetProperty("assemblies").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Capture_ArrayCapOfZero_BecomesOne()
    {
        (SnapshotViewModel vm, JsonElement begin) = await CaptureAsync(vm => vm.ArrayCap = 0);
        Assert.Equal((1, 1), (vm.ArrayCap, begin.GetProperty("arrayCap").GetInt32()));
        Assert.Equal(1, Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct)).ArrayCap);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Capture_SaysAtTheEndThatElementFieldsWereDisabled(bool asked)
    {
        (SnapshotViewModel vm, _) = await CaptureAsync(vm => vm.CaptureArrayElementFields = asked);
        Assert.StartsWith("Snapshot #1", vm.StatusMessage);
        Assert.Equal(asked, vm.StatusMessage.Contains("element-field capture was disabled", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Capture_SaysSoForWhatItAskedFor_NotForTheBoxAsItIsLater(bool asked) => UiThread.Run(async () =>
    {
        await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, _) => Task.FromResult(
            (cmd == "snapshotBegin" ? BeginOk : cmd == "snapshotChunk" ? ChunkOk : EndOk).ReplaceLineEndings(" ")));
        SnapshotViewModel vm = BuildVm(pipe.Adapter, autoSave: false);
        vm.CaptureArrayElementFields = asked;
        Task capture = vm.TakeSnapshotAsync();
        vm.CaptureArrayElementFields = !asked;
        await capture.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(asked, vm.StatusMessage.Contains("element-field capture was disabled", StringComparison.Ordinal));
    });

    /// <summary>The caps of the reply, and what the row in the DB says. An older DLL reports
    /// none: then it is what was asked for.</summary>
    [Theory]
    [InlineData(true, "", 9000, 5000)]
    [InlineData(false, "", 9000, 5000)]
    [InlineData(true, "\"instanceCap\": 8192, \"arrayCap\": 4096, ", 8192, 4096)]
    [InlineData(false, "\"instanceCap\": 8192, \"arrayCap\": 4096, ", 8192, 4096)]
    public Task Capture_IsSavedWithTheOptionsItRanWith(bool autoSave, string reported, int instanceCap, int arrayCap) => UiThread.Run(async () =>
    {
        var walked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CommandPipe pipe = await CommandPipe.StartAsync(async (cmd, _) =>
        {
            if (cmd == "snapshotBegin") await walked.Task.ConfigureAwait(false);
            string reply = cmd == "snapshotBegin" ? BeginOk.Replace("\"ok\": true, ", "\"ok\": true, " + reported)
                         : cmd == "snapshotChunk" ? ChunkOk : EndOk;
            return reply.ReplaceLineEndings(" ");
        });
        SnapshotViewModel vm = BuildVm(pipe.Adapter, autoSave: autoSave);
        await vm.OnGameDbContextAsync("b1", "Game.exe", Ct);
        vm.InstanceCap          = 9000;
        vm.ArrayCap             = 5000;
        vm.IncludeUnchangedRows = true;
        vm.ScopeAssembliesText  = "Assembly-CSharp; Core";
        Task capture = vm.TakeSnapshotAsync();
        vm.InstanceCap          = 10;
        vm.ArrayCap             = 20;
        vm.IncludeUnchangedRows = false;
        vm.ScopeAssembliesText  = "Other";
        walked.SetResult();
        await capture.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        if (!autoSave) await vm.SaveSnapshotAsync(Assert.Single(vm.Snapshots));
        Assert.Null(vm.ErrorMessage);

        PersistedSnapshotMeta row = Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct));
        Assert.Equal((instanceCap, arrayCap, true, "Assembly-CSharp, Core"),
            (row.InstanceCap, row.ArrayCap, row.IncludeUnchanged, row.AssemblyFilter));
    });

    [Theory]
    [InlineData("after", "after")]   // typed for the next one: stays
    [InlineData(null, "")]
    public async Task Capture_KeepsTheLabelItStartedWith(string? typedMeanwhile, string left)
    {
        (SnapshotViewModel vm, _) = await CaptureAsync(vm =>
        {
            vm.PendingLabel = " before ";
            vm.PropertyChanged += (_, e) =>
            {
                if (typedMeanwhile is not null && e.PropertyName == nameof(vm.StatusMessage)
                    && vm.StatusMessage.StartsWith("Streaming chunk", StringComparison.Ordinal))
                    vm.PendingLabel = typedMeanwhile;
            };
        });
        Assert.Equal("before", Assert.Single(vm.Snapshots).Label);
        Assert.Equal("before", Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct)).Label);
        Assert.Equal(left, vm.PendingLabel);
    }

    [Fact]
    public void GroupRun_IsEnabledAgain_WhenAnotherBulkOperationEnds()
    {
        var gate = new BulkOperationGate();
        SnapshotViewModel vm = BuildVm(gate: gate);
        IDisposable scan = gate.TryEnter("Value scan")!;
        vm.IsGroupMode = true;
        vm.SelectedSnapshotA = Env("a", new[] { Num("hp", "1") });
        Assert.False(vm.RunSnapshotGroupCommand.CanExecute(null));
        bool? lastTold = null;
        vm.RunSnapshotGroupCommand.CanExecuteChanged += (_, _) => lastTold = vm.RunSnapshotGroupCommand.CanExecute(null);

        scan.Dispose();

        Assert.True(lastTold);
    }

    // ─── Status texts ──────────────────────────────────────────────────

    private static List<string?> Changes(INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    [Fact]
    public Task DbSize_FollowsWhatASettingsChangePrunes() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        for (int i = 0; i < 2; i++)
        {
            // Random, so that it does not compress away below what the line can show.
            string noise = string.Concat(Enumerable.Range(0, 5000).Select(_ => Guid.NewGuid().ToString("N")));
            SnapshotEnvelope env = Env("s" + i, new[] { Text("noise", noise, "0x1") }, hour: 10 + i);
            vm.Snapshots.Add(env);
            await vm.SaveSnapshotAsync(env).ConfigureAwait(true);
        }
        string before = Size(await vm.Store!.GetTotalPayloadBytesAsync(Ct).ConfigureAwait(true));
        Assert.Contains(before, vm.DbStatusLine);

        await vm.ApplySettingsAsync(Settings(pruneBytes: 1), Ct).ConfigureAwait(true);

        string after = Size(await vm.Store!.GetTotalPayloadBytesAsync(Ct).ConfigureAwait(true));
        Assert.NotEqual(before, after);
        Assert.Contains("1 saved  ·  " + after, vm.DbStatusLine);

        static string Size(long bytes)
            => (bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
    });

    [Fact]
    public Task MemoryEstimateAndLabels_FollowALoadAndAnUnload() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        SnapshotEnvelope env = Env("a", new[] { Num("hp", "1"), Num("mp", "2") });
        env.RecomputeFieldValueCount();
        vm.Snapshots.Add(env);
        await vm.SaveSnapshotAsync(env).ConfigureAwait(true);
        long loaded = env.EstimatedMemoryBytes;
        Assert.True(loaded > 0);
        var row = new PivotSnapshotRow { Snapshot = env };
        List<string?> ofEnv = Changes(env), ofVm = Changes(vm), ofRow = Changes(row);

        env.Unload();
        Assert.Equal((0L, 0L), (env.EstimatedMemoryBytes, vm.TotalSnapshotsMemoryBytes));
        Assert.Contains("load on diff", env.PersistenceStatus);
        Assert.Contains(nameof(env.PersistenceStatus), ofEnv);
        Assert.Contains(nameof(env.DisplayName), ofEnv);
        Assert.Contains(nameof(row.DisplayLabel), ofRow);

        ofEnv.Clear(); ofVm.Clear(); ofRow.Clear();
        await vm.EnsureLoadedAsync(env).ConfigureAwait(true);
        Assert.Equal((loaded, loaded), (env.EstimatedMemoryBytes, vm.TotalSnapshotsMemoryBytes));
        Assert.DoesNotContain("load on diff", env.PersistenceStatus);
        Assert.Contains(nameof(env.PersistenceStatus), ofEnv);
        Assert.Contains(nameof(env.DisplayName), ofEnv);
        Assert.Contains(nameof(vm.TotalSnapshotsMemoryBanner), ofVm);
        Assert.Contains(nameof(row.DisplayLabel), ofRow);
    });

    [Fact]
    public void PersistenceStatus_TellsWhenTheSizeArrives()
    {
        SnapshotEnvelope env = Env("a", new[] { Num("hp", "1") });
        env.PersistedId = 1;
        env.IsDirty = false;
        string? shown = null;
        env.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(env.PersistenceStatus)) shown = env.PersistenceStatus; };
        env.PersistedBytes = 12L * 1024 * 1024;
        Assert.Equal("✓ saved (12 MB)", shown);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("drop")]
    [InlineData("clear")]
    [InlineData("closed")]
    public async Task WhenTheDiffGoes_ItsStatisticsFilterLineAndBannerGoToo(string how)
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        await DiffAsync(vm,
            Env("a", new[] { Num("hp", "1") }, new[] { Num("best", "1") }),
            Env("b", new[] { Num("hp", "2") }, new[] { Num("best", "2") }, session: "s2"));
        Assert.NotEmpty(vm.FieldNameStats);
        Assert.NotEmpty(vm.FilterResultLine);
        Assert.NotEmpty(vm.CrossSessionBanner);

        switch (how)
        {
            case "switch": await vm.OnGameDbContextAsync("b2", "other.dll", Ct); break;
            case "drop":   vm.DropSnapshotA(); break;
            case "clear":  vm.ClearAll(); break;
            case "closed": await OpenADbThatDoesNotOpenAsync(vm); break;
        }

        Assert.Empty(vm.DiffRows);
        Assert.Empty(vm.FilteredDiffRows);
        Assert.Empty(vm.FieldNameStats);
        Assert.Equal((string.Empty, string.Empty), (vm.FilterResultLine, vm.CrossSessionBanner));
        Assert.False(vm.StatusMessage.StartsWith("Diff ", StringComparison.Ordinal), vm.StatusMessage);
    }

    [Fact]
    public async Task WhenTheDiffGoes_AnotherStatusStays()
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        await DiffAsync(vm, Hero("a"), Env("b", new[] { Num("hp", "2") }));
        Assert.StartsWith("Diff ", vm.StatusMessage);
        vm.StatusMessage = "something else";
        await OpenADbThatDoesNotOpenAsync(vm);
        Assert.Empty(vm.DiffRows);
        Assert.Equal("something else", vm.StatusMessage);
    }

    /// <summary>Another game, whose DB does not open: nothing else writes a status then.</summary>
    private async Task OpenADbThatDoesNotOpenAsync(SnapshotViewModel vm)
    {
        File.WriteAllText(Path.Combine(_tempDir, "blocked"), "");
        vm.Settings.SnapshotDbDirectory = Path.Combine(_tempDir, "blocked");
        await vm.OnGameDbContextAsync("b2", "other.dll", Ct);
        Assert.NotNull(vm.ErrorMessage);
    }

    [Fact]
    public async Task ADropOfAnotherSnapshot_LeavesTheDiff()
    {
        SnapshotViewModel vm = BuildVm();
        SnapshotEnvelope a = Env("a", new[] { Num("hp", "1") }), b = Env("b", new[] { Num("hp", "2") }, session: "s2"), other = Hero("other");
        vm.Snapshots.Add(other);
        vm.ForceIncludeInstancesCrossSession = true;
        await DiffAsync(vm, a, b);
        vm.SelectedSnapshotA = other;
        vm.DropSnapshotACommand.Execute(null);

        Assert.DoesNotContain(other, vm.Snapshots);
        Assert.Single(vm.DiffRows);
        Assert.Single(vm.FilteredDiffRows);
        Assert.NotEmpty(vm.FieldNameStats);
        Assert.NotEmpty(vm.CrossSessionBanner);

        vm.DropSnapshotBCommand.Execute(null);   // b is still picked
        Assert.Empty(vm.DiffRows);
    }

    // ─── Group results ─────────────────────────────────────────────────

    /// <summary>A search for hp = 1 and mp = 2 in snapshot A, which finds its one object.</summary>
    private static Task StartGroup(SnapshotViewModel vm, SnapshotEnvelope a)
    {
        vm.SelectedSnapshotA = a;
        vm.IsGroupMode = true;
        vm.GroupInputs[0].Target = "1";
        vm.GroupInputs[1].Target = "2";
        return vm.RunSnapshotGroupCommand.ExecuteAsync(null);
    }

    private static SnapshotEnvelope Hero(string label, int hour = 10)
        => Env(label, new[] { Num("hp", "1"), Num("mp", "2") }, hour: hour);

    [Theory]
    [InlineData("switch", true)]
    [InlineData("closed", true)]
    [InlineData("drop", true)]
    [InlineData("clear", true)]
    [InlineData("drop other", false)]
    public Task GroupResults_GoWithTheirSnapshots(string how, bool gone) => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        SnapshotEnvelope a = Hero("a"), other = Hero("other");
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(other);
        await StartGroup(vm, a);
        vm.SelectedGroupRow = Assert.Single(vm.GroupResults);
        Assert.StartsWith("Snapshot group", vm.StatusMessage);

        switch (how)
        {
            case "switch": await vm.OnGameDbContextAsync("b2", "other.dll", Ct); break;
            case "closed": await OpenADbThatDoesNotOpenAsync(vm); break;
            case "drop": vm.DropSnapshotA(); break;
            case "clear": vm.ClearAll(); break;
            case "drop other":
                vm.SelectedSnapshotB = other;
                vm.DropSnapshotB();
                break;
        }
        Assert.Equal(gone, vm.GroupResults.Count == 0);
        Assert.Equal(gone, vm.SelectedGroupRow is null);
        Assert.False(vm.StatusMessage.StartsWith("Snapshot group", StringComparison.Ordinal));

        vm.IgnoreSystemAssembliesGroup = false;   // shows them again from what is kept
        Assert.Equal(gone, vm.GroupResults.Count == 0);
    });

    [Fact]
    public Task AGroupSearch_WhoseSnapshotsGoMeanwhile_ShowsNothing() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = BuildVm();
        SnapshotEnvelope large = Hero("a");   // the search must still be at work when it gives the thread back
        large.Classes[0].Instances!.AddRange(Enumerable.Range(2, 20_000).Select(i => new SnapshotInstanceEntry
            { Address = $"0x{i}000", Fields = new List<SnapshotFieldEntry> { Num("hp", "1"), Num("mp", "2") } }));
        vm.Snapshots.Add(large);
        Task search = StartGroup(vm, large);
        Assert.False(search.IsCompleted);
        vm.ClearAll();
        string status = vm.StatusMessage;
        await search;

        Assert.Empty(vm.GroupResults);
        Assert.Equal(status, vm.StatusMessage);
        Assert.False(vm.IsBusy);
    });

    [Theory]
    [InlineData(0, true)]    // the size limit removes the oldest
    [InlineData(1, false)]
    public Task WhatASettingsChangePrunes_TakesItsDiffAndGroupResultsWithIt(int first, bool gone) => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        var all = new List<SnapshotEnvelope>();
        for (int i = 0; i < 2; i++)
        {
            SnapshotEnvelope env = Hero("s" + i, hour: 10 + i);
            vm.Snapshots.Add(env);
            await vm.SaveSnapshotAsync(env);
            all.Add(env);
        }
        SnapshotEnvelope unsaved = Env("unsaved", new[] { Num("hp", "9") }, hour: 20);
        await StartGroup(vm, all[first]);
        await DiffAsync(vm, all[first], unsaved);
        Assert.NotEmpty(vm.GroupResults);
        Assert.NotEmpty(vm.DiffRows);
        vm.SelectedSnapshotA = vm.SelectedSnapshotB = null;   // what is on screen counts, not what is picked

        await vm.ApplySettingsAsync(Settings(pruneBytes: 1), Ct);

        Assert.DoesNotContain(all[0], vm.Snapshots);
        Assert.Contains(all[1], vm.Snapshots);
        Assert.Equal(gone, vm.DiffRows.Count == 0);
        Assert.Equal(gone, vm.FilteredDiffRows.Count == 0);
        Assert.Equal(gone, vm.FilterResultLine.Length == 0);
        Assert.Equal(gone, vm.GroupResults.Count == 0);
    });

    [Fact]
    public Task ADiff_WhoseSnapshotGoesWhileTheOtherIsRead_ShowsNothing() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        SnapshotEnvelope inMemory = Hero("a"), onDisk = Env("b", new[] { Num("hp", "9") });
        vm.Snapshots.Add(inMemory);
        vm.Snapshots.Add(onDisk);
        await vm.SaveSnapshotAsync(onDisk);
        onDisk.Unload();
        vm.SelectedSnapshotA = inMemory;
        vm.SelectedSnapshotB = onDisk;
        Task diff = vm.DiffAsync();
        Assert.False(diff.IsCompleted);
        vm.DropSnapshotA();
        await diff;
        Assert.Empty(vm.DiffRows);
    });
}
