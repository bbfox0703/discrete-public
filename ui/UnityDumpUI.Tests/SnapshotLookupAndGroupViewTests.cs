// SnapshotLookupAndGroupViewTests — the debug lookups of the Snapshot tab read snapshots that
// are not in memory yet, and the group views say when they do not list every match.

using System;
using System.Collections.Generic;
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

public class SnapshotLookupAndGroupViewTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "SnapshotLookupTests_" + Guid.NewGuid().ToString("N"));

    public SnapshotLookupAndGroupViewTests()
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

    private (SnapshotViewModel, FileLogger) BuildVm()
    {
        var logger = new FileLogger(Path.Combine(_tempDir, "logs-" + Guid.NewGuid().ToString("N")));
        var settings = new UserSettings
        {
            SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
            AutoSaveSnapshots       = false,
            AutoPruneThresholdBytes = 0,
        };
        var vm = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), logger), settings);
        return (vm, logger);
    }

    private static SnapshotFieldEntry IntF(string name, int offset, int v) => new()
    {
        Name = name, Type = "System.Int32", Offset = offset,
        Value = JsonDocument.Parse(v.ToString(CultureInfo.InvariantCulture)).RootElement.Clone(),
    };

    private static SnapshotClassEntry Class(string assembly, string ns, string name, int firstAddress, int count, int first, int second)
        => new()
        {
            Assembly = assembly, Namespace = ns, Name = name,
            Instances = Enumerable.Range(0, count).Select(i => new SnapshotInstanceEntry
            {
                Address = $"0x{firstAddress + 0x20 * i:X16}",
                Fields = { IntF("hp", 0x10, first), IntF("mp", 0x14, second) },
            }).ToList(),
        };

    private static SnapshotEnvelope Env(string label, int hour, params SnapshotClassEntry[] classes) => new()
    {
        ServerId = label, Label = label,
        CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T{hour:00}:00:00Z",
        GameBuildId = "b1", GameSessionId = "s1",
        TotalClasses = classes.Length, TotalInstances = classes.Sum(c => c.Instances?.Count ?? 0),
        ClassesLoaded = true, Classes = classes.ToList(),
    };

    /// <summary>A and B selected, saved and out of memory.</summary>
    private async Task<SnapshotViewModel> SelectedPairAsync()
    {
        (SnapshotViewModel vm, _) = BuildVm();
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        for (int i = 0; i < 2; ++i)
        {
            SnapshotEnvelope env = Env("snap" + i, 10 + i, Class("Assembly-CSharp", "Game", "Stat", 0x1000, 1, 100 + i, 50));
            vm.Snapshots.Add(env);
            await vm.SaveSnapshotAsync(env).ConfigureAwait(true);
            env.Unload();
        }
        vm.SelectedSnapshotA = vm.Snapshots[0];
        vm.SelectedSnapshotB = vm.Snapshots[1];
        return vm;
    }

    [Fact]
    public Task AddressLookup_LoadsThePairFirst() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = await SelectedPairAsync();
        Assert.All(vm.Snapshots, e => Assert.False(e.ClassesLoaded));

        vm.DebugLookupAddress = "0x1000";
        await vm.DebugLookupInstanceAsync().ConfigureAwait(true);

        Assert.DoesNotContain("No rows matched", vm.DebugLookupOutput);
        Assert.Contains("Summary: 1 changed, 0 added (B-only), 0 removed (A-only), 1 unchanged.", vm.DebugLookupOutput);
        Assert.All(vm.Snapshots, e => Assert.True(e.ClassesLoaded));   // the active pair stays
    });

    [Fact]
    public Task ClassLookup_LoadsThePairFirst() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = await SelectedPairAsync();
        vm.DebugLookupClass = "Stat";
        await vm.DebugLookupClassInstancesAsync().ConfigureAwait(true);

        Assert.DoesNotContain("no class matched", vm.DebugLookupOutput);
        Assert.Contains("Game.Stat", vm.DebugLookupOutput);
    });

    [Fact]
    public Task Lookup_OfASnapshotThatCannotBeLoaded_SaysSo() => UiThread.Run(async () =>
    {
        SnapshotViewModel vm = await SelectedPairAsync();
        await vm.Store!.DeleteSnapshotAsync(vm.SelectedSnapshotA!.PersistedId!.Value, Ct).ConfigureAwait(true);

        vm.DebugLookupAddress = "0x1000";
        await vm.DebugLookupInstanceAsync().ConfigureAwait(true);
        Assert.StartsWith("Failed to load snapshot data", vm.DebugLookupOutput);

        vm.DebugLookupClass = "Stat";
        await vm.DebugLookupClassInstancesAsync().ConfigureAwait(true);
        Assert.StartsWith("Failed to load snapshot data", vm.DebugLookupOutput);
    });

    [Fact]
    public Task ALookup_WithNothingSelected_StillAnswers() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        vm.DebugLookupClass = "Stat";
        await vm.DebugLookupClassInstancesAsync().ConfigureAwait(true);
        Assert.Contains("(not selected)", vm.DebugLookupOutput);
    });

    /// <summary>600 engine objects ahead of the one game object that also matches.</summary>
    private static SnapshotEnvelope Crowded() => Env("crowded", 10,
        Class("UnityEngine.CoreModule", "UnityEngine", "Thing", 0x10000, 600, 1, 2),
        Class("Assembly-CSharp", "", "SystemManager", 0x1000, 1, 1, 2));

    private const string CrowdedCounts = "1 shown (600 system hidden) of 601 match(es)";
    private const string CrowdedNote   = "500 of 600 system matches";

    [Fact]
    public Task SnapshotGroup_ShowsTheGameObjectBehindTheEngineOnes() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        vm.Snapshots.Add(Crowded());
        vm.SelectedSnapshotA = vm.Snapshots[0];
        vm.IsGroupMode = true;
        vm.GroupInputs[0].Target = "1";
        vm.GroupInputs[1].Target = "2";
        await vm.RunSnapshotGroupCommand.ExecuteAsync(null).ConfigureAwait(true);

        Assert.Equal("SystemManager", Assert.Single(vm.GroupResults).Class);
        Assert.Contains(CrowdedCounts, vm.StatusMessage);
        Assert.Contains(CrowdedNote, vm.StatusMessage);
        vm.IgnoreSystemAssembliesGroup = false;
        Assert.Equal(501, vm.GroupResults.Count);
    });

    [Fact]
    public Task SpcGroup_ShowsTheGameObjectBehindTheEngineOnes() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, FileLogger logger) = BuildVm();
        vm.Snapshots.Add(Crowded());
        var spc = new SpcQueryViewModel(vm, logger) { IsGroupMode = true };
        spc.GroupInputs[0].Operand = "1";
        spc.GroupInputs[1].Operand = "2";
        await spc.RunGroupCommand.ExecuteAsync(null).ConfigureAwait(true);

        Assert.Equal("SystemManager", Assert.Single(spc.GroupResults).Class);
        Assert.Contains(CrowdedCounts, spc.StatusMessage);
        Assert.Contains(CrowdedNote, spc.StatusMessage);
        spc.IgnoreSystemAssembliesGroup = false;
        Assert.Equal(501, spc.GroupResults.Count);
    });
}
