// SnapshotLeaseTests — what a query loads leaves memory when the last query that reads it
// ends, and not before; and the snapshot DB is never waited for on the UI thread.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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

public class SnapshotLeaseTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "SnapshotLeaseTests_" + Guid.NewGuid().ToString("N"));

    public SnapshotLeaseTests()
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
        var vm = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), logger), SettingsFor("snapshots"));
        return (vm, logger);
    }

    private UserSettings SettingsFor(string folder) => new()
    {
        SnapshotDbDirectory     = Path.Combine(_tempDir, folder),
        AutoSaveSnapshots       = false,
        AutoPruneThresholdBytes = 0,
    };

    private static SnapshotFieldEntry IntF(string name, int offset, int v) => new()
    {
        Name = name, Type = "System.Int32", Offset = offset,
        Value = JsonDocument.Parse(v.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone(),
    };

    private static SnapshotEnvelope Env(string label, int hour, int hp, string session = "s1") => new()
    {
        ServerId = label, Label = label,
        CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T{hour:00}:00:00Z",
        GameBuildId = "b1", GameSessionId = session, TotalClasses = 1, TotalInstances = 1,
        ClassesLoaded = true,
        Classes = new List<SnapshotClassEntry>
        {
            new()
            {
                Assembly = "Assembly-CSharp", Namespace = "Game", Name = "Stat",
                Instances = new List<SnapshotInstanceEntry>
                {
                    new() { Address = "0x1000", Fields = { IntF("hp", 0x10, hp), IntF("mp", 0x14, 50) } },
                },
            },
        },
    };

    /// <summary>Snapshots of one game, saved, and unloaded again but for the first
    /// <paramref name="loaded"/> ones.</summary>
    private async Task<List<SnapshotEnvelope>> SavedAsync(SnapshotViewModel vm, int count, int loaded = 0)
    {
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        var all = new List<SnapshotEnvelope>();
        for (int i = 0; i < count; ++i)
        {
            SnapshotEnvelope env = Env("snap" + i, 10 + i, 100 + i);
            vm.Snapshots.Add(env);
            await vm.SaveSnapshotAsync(env).ConfigureAwait(true);
            if (i >= loaded) env.Unload();
            all.Add(env);
        }
        return all;
    }

    // ─── The lease ─────────────────────────────────────────────────────

    [Fact]
    public Task TheLastOfTwoLeases_Unloads() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope env = (await SavedAsync(vm, 1))[0];

        SnapshotLease first = vm.LeaseEnvelopes(new[] { env });
        SnapshotLease second = vm.LeaseEnvelopes(new[] { env, env });   // named twice, held once
        await Task.WhenAll(first.HydrateAsync(), second.HydrateAsync()).ConfigureAwait(true);

        Assert.Equal(0, first.Release());
        Assert.True(env.ClassesLoaded);
        Assert.Equal(0, first.Release());   // a second release is no release of the other
        first.Dispose();
        Assert.True(env.ClassesLoaded);
        Assert.Equal(1, second.Release());
        Assert.False(env.ClassesLoaded);
    });

    [Fact]
    public Task WhatWasInMemoryBefore_Stays() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope open = (await SavedAsync(vm, 1, loaded: 1))[0];
        SnapshotEnvelope unsaved = Env("unsaved", 20, 7);
        vm.Snapshots.Add(unsaved);

        using (SnapshotLease lease = vm.LeaseEnvelopes(new[] { open, unsaved }))
        {
            await lease.HydrateAsync(withIndex: true).ConfigureAwait(true);
            Assert.True(open.FieldIndexBuilt);
        }

        Assert.True(open.ClassesLoaded);
        Assert.True(unsaved.ClassesLoaded);
        Assert.False(open.FieldIndexBuilt);      // the index the query built goes
        Assert.False(unsaved.FieldIndexBuilt);
    });

    [Fact]
    public Task AnIndexTheUserAlreadyHad_Stays() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope open = (await SavedAsync(vm, 1, loaded: 1))[0];
        open.EnsureFieldIndex();
        using (SnapshotLease lease = vm.LeaseEnvelopes(new[] { open }))
            await lease.HydrateAsync(withIndex: true).ConfigureAwait(true);
        Assert.True(open.FieldIndexBuilt);
    });

    [Fact]
    public Task Diff_KeepsItsPair_WhenAQueryThatLoadedItEnds() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        List<SnapshotEnvelope> s = await SavedAsync(vm, 2);
        SnapshotLease query = vm.LeaseEnvelopes(s);
        await query.HydrateAsync().ConfigureAwait(true);

        vm.SelectedSnapshotA = s[0];
        vm.SelectedSnapshotB = s[1];
        await vm.DiffAsync().ConfigureAwait(true);
        query.Release();

        Assert.True(s[0].ClassesLoaded);
        Assert.True(s[1].ClassesLoaded);
        Assert.NotEmpty(vm.DiffRows);
    });

    [Fact]
    public Task Diff_DoesNotUnload_WhatAQueryStillReads() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        List<SnapshotEnvelope> s = await SavedAsync(vm, 3, loaded: 3);
        SnapshotLease query = vm.LeaseEnvelopes(new[] { s[2] });
        await query.HydrateAsync().ConfigureAwait(true);

        vm.SelectedSnapshotA = s[0];
        vm.SelectedSnapshotB = s[1];
        await vm.DiffAsync().ConfigureAwait(true);

        Assert.True(s[2].ClassesLoaded);
        query.Release();
        Assert.False(s[2].ClassesLoaded);   // not wanted since the diff
    });

    [Fact]
    public Task ASnapshotWhoseDbWasClosed_FailsTheQuery() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope env = (await SavedAsync(vm, 1))[0];
        using SnapshotLease lease = vm.LeaseEnvelopes(new[] { env });
        await vm.OnGameDbContextAsync("b2", "mono.dll", Ct).ConfigureAwait(true);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => lease.HydrateAsync());
        Assert.Contains("no longer available", ex.Message);
    });

    [Fact]
    public Task ASnapshotThatTheDbNoLongerHolds_FailsTheQuery() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope env = (await SavedAsync(vm, 1))[0];
        // As a delete does whose result has not reached the list yet.
        await vm.Store!.DeleteSnapshotAsync(env.PersistedId!.Value, Ct).ConfigureAwait(true);
        using SnapshotLease lease = vm.LeaseEnvelopes(new[] { env });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => lease.HydrateAsync());
        Assert.Contains("was deleted", ex.Message);
        Assert.False(env.ClassesLoaded);
    });

    [Fact]
    public Task AGameSwitchDuringTheLoad_FailsTheQuery() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope env = (await SavedAsync(vm, 1))[0];
        using SnapshotLease lease = vm.LeaseEnvelopes(new[] { env });
        Task load = lease.HydrateAsync();
        Task change = vm.OnGameDbContextAsync("b2", "mono.dll", Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => load);
        await change.ConfigureAwait(true);
        Assert.Equal("b2", vm.Store!.GameBuildId);
    });

    [Fact]
    public Task AnIndexAskedForTooEarly_IsNotKept() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope env = (await SavedAsync(vm, 1))[0];
        Assert.Empty(env.EnsureFieldIndex());
        Assert.False(env.FieldIndexBuilt);
        await vm.EnsureLoadedAsync(env, Ct).ConfigureAwait(true);
        Assert.Equal(2, env.EnsureFieldIndex().Count);
    });

    // ─── Its users ─────────────────────────────────────────────────────

    private static void TwoSlots(SpcQueryViewModel spc, string first, string second)
    {
        spc.IsGroupMode = true;
        (spc.GroupInputs[0].Operand, spc.GroupInputs[0].RestKind) = (first, "Increased");
        (spc.GroupInputs[1].Operand, spc.GroupInputs[1].RestKind) = (second, "Unchanged");
    }

    [Fact]
    public Task SpcGroup_UnloadsWhatItLoaded() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, FileLogger logger) = BuildVm();
        List<SnapshotEnvelope> s = await SavedAsync(vm, 3, loaded: 1);
        var spc = new SpcQueryViewModel(vm, logger);
        TwoSlots(spc, "100", "50");

        await spc.RunGroupCommand.ExecuteAsync(null).ConfigureAwait(true);

        Assert.Equal(string.Empty, spc.ErrorMessage ?? string.Empty);
        Assert.Single(spc.GroupResults);
        Assert.True(s[0].ClassesLoaded);
        Assert.False(s[1].ClassesLoaded);
        Assert.False(s[2].ClassesLoaded);
        Assert.All(s, e => Assert.False(e.FieldIndexBuilt));
        Assert.Contains("evicted 2", spc.StatusMessage);
    });

    [Fact]
    public Task SpcGroup_IgnoresTheHiddenFiltersOfTheSingleQuery() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, FileLogger logger) = BuildVm();
        await SavedAsync(vm, 2);
        var spc = new SpcQueryViewModel(vm, logger) { ClassFilter = "NothingIsCalledThis", StaticsOnly = true };
        TwoSlots(spc, "100", "50");

        await spc.RunGroupCommand.ExecuteAsync(null).ConfigureAwait(true);

        Assert.Single(spc.GroupResults);
        Assert.DoesNotContain("statics-only", spc.StatusMessage);
    });

    [Fact]
    public Task SpcGroup_AcrossSessions_SaysStaticsOnly_AndLeavesTheSingleQueryAlone() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, FileLogger logger) = BuildVm();
        vm.Snapshots.Add(Env("A", 10, 100, "s1"));
        vm.Snapshots.Add(Env("B", 11, 101, "s2"));
        var spc = new SpcQueryViewModel(vm, logger);
        TwoSlots(spc, "100", "50");

        await spc.RunGroupCommand.ExecuteAsync(null).ConfigureAwait(true);

        Assert.Empty(spc.GroupResults);
        Assert.Contains("statics-only", spc.StatusMessage);
        Assert.False(spc.StaticsOnly);
    });

    [Fact]
    public Task Pivot_ThatEndsEarly_UnloadsWhatItLoaded() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, FileLogger logger) = BuildVm();
        List<SnapshotEnvelope> s = await SavedAsync(vm, 2);
        var pivot = new PivotViewModel(vm, logger)
        {
            ClassFqn = "Game.Missing", KeyFieldsText = "hp", ValueFieldsText = "mp",
        };

        await pivot.RunAsync().ConfigureAwait(true);

        Assert.Contains("not found in any selected snapshot", pivot.ErrorMessage);
        Assert.All(s, e => Assert.False(e.ClassesLoaded));
    });

    // ─── The DB stays off the UI thread ────────────────────────────────

    [Fact]
    public Task Delete_DoesNotHoldTheUiThread_WhileTheDbIsBusy() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        SnapshotEnvelope env = (await SavedAsync(vm, 1))[0];
        await using var other = new SqliteConnection($"Data Source={vm.Store!.DatabasePath};Pooling=False");
        await other.OpenAsync(Ct).ConfigureAwait(true);
        void Exec(string sql) { using var c = other.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }

        Exec("BEGIN IMMEDIATE");
        var sw = Stopwatch.StartNew();
        Task delete = vm.DeleteSnapshotFromDbAsync(env);
        TimeSpan held = sw.Elapsed;
        bool pending = !delete.IsCompleted;
        Exec("ROLLBACK");
        await delete.WaitAsync(TimeSpan.FromSeconds(30), Ct).ConfigureAwait(true);

        Assert.True(pending, "the delete cannot have finished under another writer's lock");
        Assert.True(held < TimeSpan.FromSeconds(2), $"the caller was held for {held.TotalSeconds:F1} s");
        Assert.Empty(vm.Snapshots);
        Assert.Empty(await vm.Store.ListSnapshotsAsync(Ct));
    });

    [Fact]
    public Task TwoGamesInARow_TheLastOneWins() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        await SavedAsync(vm, 1);
        Task a = vm.OnGameDbContextAsync("b2", "mono.dll", Ct);
        Task b = vm.OnGameDbContextAsync("b3", "mono.dll", Ct);
        Task back = vm.OnGameDbContextAsync("b1", "mono.dll", Ct);
        await Task.WhenAll(a, b, back).ConfigureAwait(true);

        Assert.Equal("b1", vm.Store!.GameBuildId);
        Assert.Equal("snap0", Assert.Single(vm.Snapshots).Label);
    });

    /// <summary>The DB of b1 in another folder, locked, so that opening it does not end
    /// until the lock goes.</summary>
    private async Task<(UserSettings Here, UserSettings There, SqliteConnection Lock)> LockedElsewhereAsync(SnapshotViewModel vm)
    {
        await vm.OnGameDbContextAsync("b1", "mono.dll", Ct).ConfigureAwait(true);
        UserSettings here = SettingsFor("snapshots"), there = SettingsFor("other");
        await vm.ApplySettingsAsync(there, Ct).ConfigureAwait(true);
        string path = vm.Store!.DatabasePath;
        await vm.ApplySettingsAsync(here, Ct).ConfigureAwait(true);
        Assert.NotEqual(path, vm.Store!.DatabasePath);
        var other = new SqliteConnection($"Data Source={path};Pooling=False");
        await other.OpenAsync(Ct).ConfigureAwait(true);
        Exec(other, "BEGIN EXCLUSIVE");
        return (here, there, other);
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using SqliteCommand c = db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    [Fact]
    public Task AFolderChangedBackWhileItOpens_StaysWhereItWas() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        (UserSettings here, UserSettings there, SqliteConnection held) = await LockedElsewhereAsync(vm);
        await using SqliteConnection closing = held;
        string wanted = vm.Store!.DatabasePath;

        Task away = vm.ApplySettingsAsync(there, Ct);
        await Task.Delay(200, Ct).ConfigureAwait(true);   // its settings are saved, its DB is opening
        Assert.False(away.IsCompleted);
        await vm.ApplySettingsAsync(here, Ct).ConfigureAwait(true);
        Exec(held, "ROLLBACK");
        await away.WaitAsync(TimeSpan.FromSeconds(30), Ct).ConfigureAwait(true);

        Assert.Equal(wanted, vm.Store!.DatabasePath);
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task TheOtherGamesDb_IsClosedAtOnce_WhileASwitchIsUnderWay() => UiThread.Run(async () =>
    {
        (SnapshotViewModel vm, _) = BuildVm();
        (_, UserSettings there, SqliteConnection held) = await LockedElsewhereAsync(vm);
        await using SqliteConnection closing = held;

        Task away = vm.ApplySettingsAsync(there, Ct);
        await Task.Delay(200, Ct).ConfigureAwait(true);
        Assert.Equal("b1", vm.Store!.GameBuildId);
        int lineChanges = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.DbStatusLine)) lineChanges++; };
        Task next = vm.OnGameDbContextAsync("b2", "mono.dll", Ct);
        Assert.Null(vm.Store);   // a capture of b2 must not find it
        Assert.Equal(1, lineChanges);   // nor may the tab go on naming it
        Assert.Equal(string.Empty, vm.DbStatusLine);
        Exec(held, "ROLLBACK");
        await Task.WhenAll(away, next).WaitAsync(TimeSpan.FromSeconds(30), Ct).ConfigureAwait(true);

        Assert.Equal("b2", vm.Store!.GameBuildId);
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public async Task ClosingTheStore_WaitsForTheOperationInProgress_AndFailsTheNext()
    {
        string path = Path.Combine(_tempDir, "x.db");
        SnapshotStore store = await SnapshotStore.OpenAsync(path, "b1", "mono.dll", ct: Ct);
        await using var other = new SqliteConnection($"Data Source={path};Pooling=False");
        await other.OpenAsync(Ct);
        Exec(other, "BEGIN EXCLUSIVE");

        Task<int> inProgress = Task.Run(() => store.DeleteSnapshotAsync(1, Ct), Ct);   // waits for the lock
        await Task.Delay(200, Ct);
        Task waiting = Task.Run(() => store.ListSnapshotsAsync(Ct), Ct);
        Task closing = Task.Run(async () => await store.DisposeAsync(), Ct);
        await Task.Delay(200, Ct);
        Assert.False(inProgress.IsCompleted || waiting.IsCompleted || closing.IsCompleted);

        Exec(other, "ROLLBACK");
        Assert.Equal(0, await inProgress.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await closing.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // It gets an answer or an error, and does not wait for ever.
        await waiting.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => store.ListSnapshotsAsync(Ct)).WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
