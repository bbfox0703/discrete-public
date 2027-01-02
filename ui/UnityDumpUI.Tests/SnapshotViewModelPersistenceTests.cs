// SnapshotViewModelPersistenceTests — Snapshot tab persistence.
//
// Covers the integration glue between SnapshotViewModel + SnapshotStore +
// UserSettingsStore + UserSettings:
//   * OnGameDbContextAsync round-trip — fresh DB → save → reopen → see meta
//   * Lazy-load on diff (envelope arrives empty, EnsureLoadedAsync hydrates)
//   * Cross-session diff defaults to statics-only
//   * Cross-build diff is unblocked + carries the yellow banner copy
//   * ForceIncludeInstancesCrossSession toggle re-runs diff with instances
//   * Auto-save honors UserSettings.AutoSaveSnapshots toggle
//   * GetUnsavedDirtySnapshots surfaces in-memory-only envelopes
//   * Auto-prune kicks in after Save when threshold exceeded
//   * ApplySettingsAsync persists to disk + reopens DB on dir change
//   * Unsaved snapshots survive a store switch and reach their own game's DB
//   * SaveAllUnsavedAsync saves each one once and says what is not kept
//   * A cancelled capture leaves no DLL session and no DB row
//
// Most tests construct SnapshotViewModel with a BackendAdapter that never
// connects; the capture tests talk to a TeleportFakePipe. None needs a live
// game.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class SnapshotViewModelPersistenceTests : IDisposable
{
    private readonly string _tempDir;

    public SnapshotViewModelPersistenceTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _tempDir = Path.Combine(Path.GetTempPath(), "SnapVmPersistTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static System.Threading.CancellationToken Ct =>
        TestContext.Current.CancellationToken;

    /// <summary>Build a SnapshotViewModel against a temp dir-scoped
    /// UserSettings so each test gets its own DB folder. Backend pipe
    /// stays unconnected — never used by the code paths under test.
    /// <para/>
    /// Per-VM logger root so multiple VMs in the same test don't fight
    /// over a single exclusive log file handle.</summary>
    private SnapshotViewModel BuildVm(out UserSettings settings, out string settingsPath, string vmTag = "vm1")
    {
        settingsPath = Path.Combine(_tempDir, "settings.json");
        settings = new UserSettings
        {
            SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
            AutoSaveSnapshots       = false,
            AutoPruneThresholdBytes = 0,  // disabled by default; tests opt in
        };
        var pipe    = new PipeClient(pipeName: "tests-never-connect");
        var backend = new BackendAdapter(pipe);
        var logger  = new FileLogger(Path.Combine(_tempDir, "logs-" + vmTag));
        var settingsStore = new UserSettingsStore(settingsPath, logger);
        return new SnapshotViewModel(backend, logger, settingsStore, settings);
    }

    private static SnapshotEnvelope MakeFreshEnvelope(
        string buildId, string sessionId, string label,
        int classCount = 2, int instancesPerClass = 1, int fieldsPerInstance = 2,
        DateTime? capturedAtLocal = null, string gameModule = "")
    {
        var classes = new List<SnapshotClassEntry>(classCount);
        for (int ci = 0; ci < classCount; ci++)
        {
            var instances = new List<SnapshotInstanceEntry>(instancesPerClass);
            for (int ii = 0; ii < instancesPerClass; ii++)
            {
                var fields = new List<SnapshotFieldEntry>(fieldsPerInstance);
                for (int fi = 0; fi < fieldsPerInstance; fi++)
                {
                    fields.Add(new SnapshotFieldEntry
                    {
                        Name   = $"field_{fi}",
                        Type   = "System.Int32",
                        Offset = fi * 4,
                        Value  = System.Text.Json.JsonDocument.Parse($"\"{ii * 10 + fi}\"").RootElement,
                    });
                }
                instances.Add(new SnapshotInstanceEntry
                {
                    Address = $"0x{(ulong)(0x1000 + ii):X16}",
                    Fields  = fields,
                });
            }
            classes.Add(new SnapshotClassEntry
            {
                Assembly  = "Assembly-CSharp",
                Namespace = "Game",
                Name      = $"Class{ci}",
                Instances = instances,
                Statics   = new List<SnapshotFieldEntry>
                {
                    new() { Name = "kStaticConst", Type = "System.Int32", Offset = 0,
                            Value = System.Text.Json.JsonDocument.Parse($"\"{ci * 100}\"").RootElement },
                },
            });
        }
        var local = capturedAtLocal ?? DateTime.Now;
        var env = new SnapshotEnvelope
        {
            ServerId       = "in-memory",
            Label          = label,
            CapturedAt     = local,
            CapturedAtUtc  = local.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            GameBuildId    = buildId,
            GameSessionId  = sessionId,
            GameModule     = gameModule,
            TotalClasses   = classCount,
            TotalInstances = classCount * instancesPerClass,
            Classes        = classes,
            ClassesLoaded  = true,
            IsDirty        = true,
        };
        env.BuildFieldIndex();
        return env;
    }

    // ─── OnGameDbContextAsync ──────────────────────────────────────────

    [Fact]
    public async Task OnGameDbContextAsync_FreshDbStartsEmpty()
    {
        var vm = BuildVm(out var settings, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        Assert.NotNull(vm.Store);
        Assert.Empty(vm.Snapshots);
        // DB lives under the per-test SnapshotDbDirectory override.
        Assert.StartsWith(settings.SnapshotDbDirectory!, vm.Store!.DatabasePath);
        Assert.EndsWith(".db", vm.Store.DatabasePath);
    }

    [Fact]
    public async Task OnGameDbContextAsync_ReloadsPreviouslySavedSnapshotsAsLazyMetadata()
    {
        // First "session": open DB, persist a snapshot, then dispose.
        string savedDbPath;
        {
            var vm = BuildVm(out _, out _);
            await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
            savedDbPath = vm.Store!.DatabasePath;
            var env = MakeFreshEnvelope("build1", "session-A", "first-capture");
            vm.Snapshots.Add(env);
            await vm.SaveSnapshotAsync(env);
            Assert.NotNull(env.PersistedId);
        }
        // Second "session": new VM (separate logger root so we don't
        // collide on the exclusive log file handle), same DB path, must
        // surface the earlier snapshot as a lazy-loaded envelope.
        {
            var vm2 = BuildVm(out var s2, out _, vmTag: "vm2");
            s2.SnapshotDbDirectory = Path.GetDirectoryName(savedDbPath);
            await vm2.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
            Assert.Single(vm2.Snapshots);
            var reloaded = vm2.Snapshots[0];
            Assert.Equal("first-capture", reloaded.Label);
            // Lazy — Classes empty until EnsureLoadedAsync.
            Assert.False(reloaded.ClassesLoaded);
            Assert.Empty(reloaded.Classes);
            await vm2.EnsureLoadedAsync(reloaded, Ct);
            Assert.True(reloaded.ClassesLoaded);
            Assert.NotEmpty(reloaded.Classes);
            // The FieldIndex is lazy — not built on load. The
            // cheap field-value count is refreshed though, and the index
            // builds on demand from the round-tripped Classes.
            Assert.False(reloaded.FieldIndexBuilt);
            Assert.True(reloaded.FieldValueCount > 0);
            Assert.NotEmpty(reloaded.EnsureFieldIndex());
        }
    }

    [Fact]
    public async Task OnGameDbContextAsync_DifferentBuildId_DropsSavedAndKeepsUnsaved()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build_A", "mono-2.0-bdwgc.dll", Ct);
        var firstPath = vm.Store!.DatabasePath;

        var saved = MakeFreshEnvelope("build_A", "session-1", "saved");
        var unsaved = MakeFreshEnvelope("build_A", "session-1", "unsaved");
        vm.Snapshots.Add(saved);
        await vm.SaveSnapshotAsync(saved);
        vm.Snapshots.Add(unsaved);
        vm.SelectedSnapshotA = saved;
        vm.SelectedSnapshotB = unsaved;

        await vm.OnGameDbContextAsync("build_B", "GameAssembly.dll", Ct);

        // The saved one is still in its own DB; memory is the one place the
        // other exists.
        Assert.NotEqual(firstPath, vm.Store!.DatabasePath);
        Assert.Same(unsaved, Assert.Single(vm.Snapshots));
        Assert.True(unsaved.IsDirty);
        Assert.True(unsaved.IsStale);
        Assert.Null(vm.SelectedSnapshotA);
        Assert.Null(vm.SelectedSnapshotB);
        Assert.Contains("Kept 1 unsaved", vm.StatusMessage);
    }

    [Fact]
    public async Task OnGameDbContextAsync_SameBuildIdIsIdempotentNoOp()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        var dbPath = vm.Store!.DatabasePath;

        var env = MakeFreshEnvelope("build1", "s1", "should-survive");
        vm.Snapshots.Add(env);
        Assert.Single(vm.Snapshots);

        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        Assert.Equal(dbPath, vm.Store!.DatabasePath);
        Assert.Single(vm.Snapshots);
    }

    private SnapshotEnvelope MakeVersion(string codeId, string sessionId)
    {
        var made = MakeFreshEnvelope("build1", sessionId, codeId);
        return new SnapshotEnvelope
        {
            Label = codeId, CapturedAt = made.CapturedAt, CapturedAtUtc = made.CapturedAtUtc,
            GameBuildId = "build1", GameCodeId = codeId, GameSessionId = sessionId,
            TotalClasses = made.TotalClasses, TotalInstances = made.TotalInstances,
            Classes = made.Classes, ClassesLoaded = true, IsDirty = true,
        };
    }

    [Fact]
    public async Task AfterAPatchOfTheGame_ItsOlderSnapshotsAreStale()
    {
        var vm = BuildVm(out var settings, out _);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct, "v1");
        foreach (var env in new[] { MakeVersion("v1", "s1"), MakeVersion("", "s1") })
        {
            vm.Snapshots.Add(env);
            await vm.SaveSnapshotAsync(env);
        }
        Assert.DoesNotContain(vm.Snapshots, s => s.IsStale);

        // The program stays open and its DB stays the same one.
        var store = vm.Store;
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct, "v2");
        Assert.Same(store, vm.Store);
        Assert.Equal(new[] { true, false }, vm.Snapshots.Select(s => s.IsStale));
        Assert.Contains("other game version", vm.Snapshots[0].DisplayName);

        // A DLL that does not say which version it is.
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        Assert.DoesNotContain(vm.Snapshots, s => s.IsStale);

        // Read back from the DB.
        var later = BuildVm(out var laterSettings, out _, vmTag: "later");
        laterSettings.SnapshotDbDirectory = settings.SnapshotDbDirectory;
        await later.OnGameDbContextAsync("build1", "Game.exe", Ct, "v2");
        Assert.Equal(new[] { ("", false), ("v1", true) },
            later.Snapshots.Select(s => (s.GameCodeId, s.IsStale)).Order());

        await later.OnGameDbContextAsync("build2", "Game.exe", Ct, "v2");
        var other = MakeVersion("v1", "s1");
        other.CompareWithGame("build2", "v2");
        Assert.Contains("different game)", other.DisplayName);
    }

    [Theory]
    [InlineData("v1", "v2", "Cross-build")]
    [InlineData("v1", "v1", "Cross-session")]
    [InlineData("v1", "",   "Cross-session")]
    public async Task Diff_AcrossAPatchOfTheGame_Warns(string codeA, string codeB, string banner)
    {
        var vm = BuildVm(out _, out _);
        vm.Snapshots.Add(MakeVersion(codeA, "s1"));
        vm.Snapshots.Add(MakeVersion(codeB, "s2"));
        vm.SelectedSnapshotA = vm.Snapshots[0];
        vm.SelectedSnapshotB = vm.Snapshots[1];

        await vm.DiffAsync();

        Assert.Contains(banner, vm.CrossSessionBanner);
    }

    // ─── Save / Delete ─────────────────────────────────────────────────

    [Fact]
    public async Task SaveSnapshotAsync_FlipsIsDirtyAndAssignsPersistedId()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        var env = MakeFreshEnvelope("build1", "s1", "tag");
        vm.Snapshots.Add(env);
        Assert.True(env.IsDirty);
        Assert.Null(env.PersistedId);

        await vm.SaveSnapshotAsync(env);
        Assert.False(env.IsDirty);
        Assert.NotNull(env.PersistedId);
        Assert.True(env.PersistedId!.Value > 0);
        Assert.Contains("✓ saved", env.PersistenceStatus);
    }

    [Fact]
    public async Task SaveSnapshotAsync_IsIdempotent()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        var env = MakeFreshEnvelope("build1", "s1", "tag");
        vm.Snapshots.Add(env);
        await vm.SaveSnapshotAsync(env);
        long firstId = env.PersistedId!.Value;
        await vm.SaveSnapshotAsync(env);  // no-op
        Assert.Equal(firstId, env.PersistedId);
        Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct));
    }

    [Fact]
    public async Task DeleteSnapshotFromDbAsync_RemovesFromMemoryAndDb()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        var env = MakeFreshEnvelope("build1", "s1", "tag");
        vm.Snapshots.Add(env);
        await vm.SaveSnapshotAsync(env);
        Assert.NotNull(env.PersistedId);

        await vm.DeleteSnapshotFromDbAsync(env);
        Assert.DoesNotContain(env, vm.Snapshots);
        Assert.Empty(await vm.Store!.ListSnapshotsAsync(Ct));
    }

    // ─── Auto-save ─────────────────────────────────────────────────────

    [Fact]
    public async Task AutoSave_OffMeansFreshEnvelopeStaysDirty()
    {
        var vm = BuildVm(out var s, out _);
        s.AutoSaveSnapshots = false;
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        var env = MakeFreshEnvelope("build1", "s1", "tag");
        // Manually simulate the TakeSnapshot path's dirty mark + auto-save check —
        // TakeSnapshotAsync uses the pipe so we'd otherwise need a fake backend.
        // The behaviour under test is the auto-save check (no actual TakeSnapshot).
        vm.Snapshots.Add(env);
        Assert.True(env.IsDirty);  // not auto-saved
    }

    [Fact]
    public async Task GetUnsavedDirtySnapshots_SurfacesInMemoryOnlyEnvelopes()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);

        var dirty = MakeFreshEnvelope("build1", "s1", "unsaved");
        var saved = MakeFreshEnvelope("build1", "s1", "persisted");
        vm.Snapshots.Add(dirty);
        vm.Snapshots.Add(saved);
        await vm.SaveSnapshotAsync(saved);

        var pending = vm.GetUnsavedDirtySnapshots();
        Assert.Single(pending);
        Assert.Same(dirty, pending[0]);
    }

    // ─── Cross-session diff (29c-5) ────────────────────────────────────

    [Fact]
    public async Task DiffAsync_SameSessionIsLiveAndShowsAllRows()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);

        var a = MakeFreshEnvelope("build1", "session-X", "A");
        var b = MakeFreshEnvelope("build1", "session-X", "B");
        // Mutate one instance field in B so diff sees a "changed" row.
        b.Classes[0].Instances![0].Fields[0].Value =
            System.Text.Json.JsonDocument.Parse("\"999\"").RootElement;
        b.BuildFieldIndex();

        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync();

        Assert.Equal(string.Empty, vm.CrossSessionBanner);
        Assert.Contains(vm.DiffRows, r => r.ChangeKind == "changed");
    }

    [Fact]
    public async Task DiffAsync_CrossSessionDefaultsToStaticsOnlyWithBanner()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);

        var a = MakeFreshEnvelope("build1", "session-A", "A");
        var b = MakeFreshEnvelope("build1", "session-B", "B");
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync();

        Assert.Contains("Cross-session", vm.CrossSessionBanner);
        Assert.Contains("suppressed", vm.CrossSessionBanner);
        // Statics carry the same value on both sides (synthetic fixture) →
        // no "changed" rows from statics; instance rows are filtered out.
        Assert.All(vm.DiffRows, r => Assert.DoesNotContain("0x0000", r.InstanceAddress));
    }

    [Fact]
    public Task DiffAsync_ForceIncludeInstancesCrossSessionRevealsInstanceRows() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct).ConfigureAwait(true);

        var a = MakeFreshEnvelope("build1", "session-A", "A");
        var b = MakeFreshEnvelope("build1", "session-B", "B");
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        vm.ForceIncludeInstancesCrossSession = true;  // fires DiffAsync internally

        await UiThread.Until(() => vm.CrossSessionBanner.Length > 0, "the diff that the tick starts").ConfigureAwait(true);
        // Banner reflects the override.
        Assert.Contains("Force-include is ON", vm.CrossSessionBanner);
    });

    [Fact]
    public async Task DiffAsync_CrossBuildIsUnblockedWithStaticsOnlyAndYellowBanner()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("buildA", "mono-2.0-bdwgc.dll", Ct);

        var a = MakeFreshEnvelope("buildA", "s1", "A");
        var b = MakeFreshEnvelope("buildB", "s1", "B");  // different build
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync();

        Assert.Contains("Cross-build", vm.CrossSessionBanner);
        Assert.Contains("⚠", vm.CrossSessionBanner);
        // No "blocked" message in ErrorMessage anymore — the v1 behaviour
        // (block cross-build) is gone.
        Assert.True(string.IsNullOrEmpty(vm.ErrorMessage));
    }

    // ─── ApplySettingsAsync ────────────────────────────────────────────

    [Fact]
    public async Task SettingsThatComeLate_LeaveTheOpenFolder_UntilTheUserSavesThem()
    {
        var vm = BuildVm(out UserSettings settings, out _);
        Assert.Null(vm.FolderNotOfTheSettings);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        Assert.Null(vm.FolderNotOfTheSettings);
        string open = vm.Store!.DatabasePath;

        UserSettings late = settings.Clone();
        late.SnapshotDbDirectory = Path.Combine(_tempDir, "my own");
        vm.ApplyLoadedSettings(late);
        Assert.Equal(open, vm.Store!.DatabasePath);
        Assert.Equal(Path.GetDirectoryName(open), vm.FolderNotOfTheSettings);

        await vm.ApplySettingsAsync(vm.Settings.Clone(), Ct);
        Assert.StartsWith(late.SnapshotDbDirectory, vm.Store!.DatabasePath);
        Assert.Null(vm.FolderNotOfTheSettings);
    }

    /// <summary>The folder is open only because the settings came late: its snapshots are not the limit's to delete.</summary>
    [Fact]
    public Task TheSizeLimitOfSettingsThatComeLate_LeavesTheOtherFolderAlone() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out UserSettings settings, out _);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        UserSettings late = settings.Clone();
        late.SnapshotDbDirectory     = Path.Combine(_tempDir, "my own");
        late.AutoPruneThresholdBytes = 1;
        vm.ApplyLoadedSettings(late);
        DateTime now = DateTime.Now;
        vm.Snapshots.Add(MakeFreshEnvelope("build1", "s1", "older", capturedAtLocal: now.AddMinutes(-1)));
        vm.Snapshots.Add(MakeFreshEnvelope("build1", "s1", "newer", capturedAtLocal: now));
        Assert.Null(await vm.SaveAllUnsavedAsync());
        Assert.Equal(2, vm.Snapshots.Count);
        Assert.Equal(2, (await vm.Store!.ListSnapshotsAsync(Ct)).Count);

        late.SnapshotDbDirectory = settings.SnapshotDbDirectory;   // now it is the user's folder
        await vm.ApplySettingsAsync(late, Ct);
        Assert.Equal("newer", Assert.Single(vm.Snapshots).Label);
    });

    [Fact]
    public Task AFailedSaveOfTheSettings_IsNotSaidAnyMore_OnceTheyAreSaved() => UiThread.Run(async () =>
    {
        string path = Path.Combine(_tempDir, "held.json");
        File.WriteAllText(path, "{}");
        using var logger = new FileLogger(Path.Combine(_tempDir, "held-logs"));
        var store = new UserSettingsStore(path);
        var vm = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), logger, store);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await store.LoadAsync(Ct);
            await vm.ApplySettingsAsync(vm.Settings.Clone(), Ct);
            Assert.StartsWith("Settings save failed", vm.ErrorMessage);
        }
        await store.LoadAsync(Ct);
        vm.ErrorMessage += " Another error.";
        await store.SaveAsync(vm.Settings, Ct);
        await UiThread.Until(() => vm.ErrorMessage == "Another error.", "the message gone");
    });

    [Fact]
    public Task AFailedSave_IsNotSaidAgain_WhenTheSettingsAreSavedWhileTheFolderOpens() => UiThread.Run(async () =>
    {
        string path = Path.Combine(_tempDir, "held.json");
        File.WriteAllText(path, "{}");
        using var logger = new FileLogger(Path.Combine(_tempDir, "held-logs"));
        var store = new UserSettingsStore(path);
        var vm = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), logger, store,
            new UserSettings { SnapshotDbDirectory = Path.Combine(_tempDir, "a") });
        await vm.OnGameDbContextAsync("build1", "game.exe", Ct);

        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        await store.LoadAsync(Ct);
        bool saved = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (saved || e.PropertyName != nameof(vm.ErrorMessage) || vm.ErrorMessage?.StartsWith("Settings save failed") != true) return;
            saved = true;
            held.Dispose();
            Task.Run(async () => { await store.LoadAsync(Ct); await store.SaveAsync(vm.Settings, Ct); }, Ct).GetAwaiter().GetResult();
        };
        UserSettings other = vm.Settings.Clone();
        other.SnapshotDbDirectory = Path.Combine(_tempDir, "b");
        await vm.ApplySettingsAsync(other, Ct);
        Assert.True(saved);
        await UiThread.Until(() => vm.ErrorMessage is null, "no message");
        await vm.Store!.DisposeAsync();
    });

    // ─── Auto-eviction ─────────────────────────────────────────────────

    [Fact]
    public async Task DiffAsync_EvictsLoadedNonSelectedPersistedEnvelopes()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);

        // Persist three snapshots so all are eligible for eviction.
        var a = MakeFreshEnvelope("build1", "session-X", "A");
        var b = MakeFreshEnvelope("build1", "session-X", "B");
        var c = MakeFreshEnvelope("build1", "session-X", "C");
        // Make B differ from A so diff has signal.
        b.Classes[0].Instances![0].Fields[0].Value =
            System.Text.Json.JsonDocument.Parse("\"999\"").RootElement;
        b.BuildFieldIndex();
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.Snapshots.Add(c);
        await vm.SaveSnapshotAsync(a);
        await vm.SaveSnapshotAsync(b);
        await vm.SaveSnapshotAsync(c);

        // All three are loaded right now (saved from in-memory state).
        Assert.True(a.ClassesLoaded);
        Assert.True(b.ClassesLoaded);
        Assert.True(c.ClassesLoaded);

        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync();

        // After diff: A and B stay loaded (still selected), C gets dropped.
        Assert.True(a.ClassesLoaded);
        Assert.True(b.ClassesLoaded);
        Assert.False(c.ClassesLoaded);
        Assert.Empty(c.Classes);
        Assert.Empty(c.FieldIndex);
        // Status line surfaces the eviction count.
        Assert.Contains("evicted", vm.StatusMessage);
    }

    [Fact]
    public async Task DiffAsync_DoesNotEvictDirtyInMemoryEnvelopes()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);

        var a = MakeFreshEnvelope("build1", "session-X", "A");
        var b = MakeFreshEnvelope("build1", "session-X", "B");
        var dirty = MakeFreshEnvelope("build1", "session-X", "unsaved");
        b.Classes[0].Instances![0].Fields[0].Value =
            System.Text.Json.JsonDocument.Parse("\"999\"").RootElement;
        b.BuildFieldIndex();
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.Snapshots.Add(dirty);
        await vm.SaveSnapshotAsync(a);
        await vm.SaveSnapshotAsync(b);
        // dirty stays unsaved (PersistedId == null)

        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync();

        // Dirty envelope MUST stay loaded — there's no DB row to reload
        // from, dropping it would lose the user's work. Its
        // FieldIndex IS released (rebuildable cache), but Classes — the
        // unsaved data — are preserved so it can still be saved/rebuilt.
        Assert.Null(dirty.PersistedId);
        Assert.True(dirty.ClassesLoaded);
        Assert.NotEmpty(dirty.Classes);
        Assert.False(dirty.FieldIndexBuilt);
    }

    [Fact]
    public async Task DiffAsync_EvictedEnvelopeRehydratesOnSelection()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);

        var a = MakeFreshEnvelope("build1", "session-X", "A");
        var b = MakeFreshEnvelope("build1", "session-X", "B");
        var c = MakeFreshEnvelope("build1", "session-X", "C");
        b.Classes[0].Instances![0].Fields[0].Value =
            System.Text.Json.JsonDocument.Parse("\"999\"").RootElement;
        b.BuildFieldIndex();
        vm.Snapshots.Add(a);
        vm.Snapshots.Add(b);
        vm.Snapshots.Add(c);
        await vm.SaveSnapshotAsync(a);
        await vm.SaveSnapshotAsync(b);
        await vm.SaveSnapshotAsync(c);

        // First diff evicts C.
        vm.SelectedSnapshotA = a;
        vm.SelectedSnapshotB = b;
        await vm.DiffAsync();
        Assert.False(c.ClassesLoaded);

        // Swap A → C and re-diff. Eviction is at end of DiffAsync, AFTER
        // EnsureLoadedAsync has rehydrated C, so it must contain data.
        vm.SelectedSnapshotA = c;
        await vm.DiffAsync();
        Assert.True(c.ClassesLoaded);
        Assert.NotEmpty(c.FieldIndex);
        // A is now the one that got evicted (no longer selected).
        Assert.False(a.ClassesLoaded);
    }

    [Fact]
    public void DisplayName_BadgesUnsavedEnvelopes()
    {
        var env = MakeFreshEnvelope("b1", "s1", "fresh");
        // IsDirty defaults to true on a freshly captured envelope.
        Assert.True(env.IsDirty);
        Assert.Contains("● unsaved", env.DisplayName);

        env.IsDirty = false;  // simulate post-save state
        Assert.DoesNotContain("● unsaved", env.DisplayName);
    }

    [Fact]
    public void DisplayName_StaleBadgeWinsOverUnsavedWhenBothFire()
    {
        var env = MakeFreshEnvelope("b1", "s1", "label");
        env.IsDirty = true;
        env.IsStale = true;
        // Stale prefix is at the front; unsaved badge sits inside.
        Assert.StartsWith("⚠ stale", env.DisplayName);
        Assert.Contains("● unsaved", env.DisplayName);
    }

    [Fact]
    public async Task ApplySettingsAsync_PersistsToDiskAndUpdatesInMemorySettings()
    {
        var vm = BuildVm(out _, out var settingsPath);

        var draft = new UserSettings
        {
            SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
            AutoSaveSnapshots       = true,
            AutoPruneThresholdBytes = 250L * 1024 * 1024,
        };
        await vm.ApplySettingsAsync(draft, Ct);

        Assert.True(vm.Settings.AutoSaveSnapshots);
        Assert.Equal(250L * 1024 * 1024, vm.Settings.AutoPruneThresholdBytes);

        Assert.True(File.Exists(settingsPath));
        var contents = await File.ReadAllTextAsync(settingsPath, Ct);
        Assert.Contains("auto_save_snapshots", contents);
        Assert.Contains("true", contents);
    }

    [Fact]
    public async Task ApplySettingsAsync_DirectoryChangeReopensStoreUnderNewDir()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "mono-2.0-bdwgc.dll", Ct);
        var oldPath = vm.Store!.DatabasePath;

        string newDir = Path.Combine(_tempDir, "moved");
        var draft = new UserSettings
        {
            SnapshotDbDirectory     = newDir,
            AutoSaveSnapshots       = vm.Settings.AutoSaveSnapshots,
            AutoPruneThresholdBytes = vm.Settings.AutoPruneThresholdBytes,
        };
        await vm.ApplySettingsAsync(draft, Ct);

        Assert.NotNull(vm.Store);
        Assert.NotEqual(oldPath, vm.Store!.DatabasePath);
        Assert.StartsWith(newDir, vm.Store!.DatabasePath);
    }

    [Fact]
    public async Task ApplySettingsAsync_AFolderThatDoesNotOpen_KeepsTheStoreInUse()
    {
        var vm = BuildVm(out var settings, out _);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        var saved = MakeFreshEnvelope("build1", "s1", "saved");
        vm.Snapshots.Add(saved);
        await vm.SaveSnapshotAsync(saved);
        string inUse = vm.Store!.DatabasePath;
        string notAFolder = Path.Combine(_tempDir, "a-file");
        await File.WriteAllTextAsync(notAFolder, "x", Ct);

        await vm.ApplySettingsAsync(new UserSettings { SnapshotDbDirectory = notAFolder }, Ct);

        Assert.Equal(inUse, vm.Store?.DatabasePath);
        Assert.Same(saved, Assert.Single(vm.Snapshots));
        Assert.Contains("Still using", vm.ErrorMessage);

        // The same folder again: still bad, then repaired.
        await vm.ApplySettingsAsync(new UserSettings { SnapshotDbDirectory = notAFolder }, Ct);
        Assert.Contains("Still using", vm.ErrorMessage);
        File.Delete(notAFolder);
        await vm.ApplySettingsAsync(new UserSettings { SnapshotDbDirectory = notAFolder }, Ct);
        Assert.StartsWith(notAFolder, vm.Store!.DatabasePath);
        Assert.Null(vm.ErrorMessage);

        string good = Path.Combine(_tempDir, "good");
        await vm.ApplySettingsAsync(new UserSettings { SnapshotDbDirectory = good }, Ct);
        Assert.StartsWith(good, vm.Store!.DatabasePath);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task ApplySettingsAsync_NeitherSavedNorOpened_SaysBoth()
    {
        var vm = BuildVm(out _, out string settingsPath);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        string notAFolder = Path.Combine(_tempDir, "a-file");
        await File.WriteAllTextAsync(notAFolder, "x", Ct);
        await new UserSettingsStore(settingsPath).SaveAsync(new UserSettings(), Ct);
        using (File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await vm.ApplySettingsAsync(new UserSettings { SnapshotDbDirectory = notAFolder }, Ct);

        Assert.Contains("Settings save failed", vm.ErrorMessage);
        Assert.Contains("Failed to open snapshot DB", vm.ErrorMessage);
        Assert.Equal(notAFolder, vm.Settings.SnapshotDbDirectory);   // in use, and in the next save
    }

    [Fact]
    public async Task ApplySettingsAsync_AnotherFolder_KeepsUnsavedSnapshots()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        var unsaved = MakeFreshEnvelope("build1", "s1", "unsaved");
        vm.Snapshots.Add(unsaved);

        await vm.ApplySettingsAsync(new UserSettings { SnapshotDbDirectory = Path.Combine(_tempDir, "other") }, Ct);

        Assert.Same(unsaved, Assert.Single(vm.Snapshots));
        await vm.SaveSnapshotAsync(unsaved);
        Assert.False(unsaved.IsDirty);
        Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct));
    }

    [Fact]
    public async Task SaveSnapshotAsync_OfAnotherGame_GoesIntoThatGamesDb()
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct);
        var env = MakeFreshEnvelope("build_A", "s1", "from A", gameModule: "GameA.exe");
        vm.Snapshots.Add(env);
        await vm.OnGameDbContextAsync("other_B", "GameB.exe", Ct);

        await vm.SaveSnapshotAsync(env);

        Assert.Null(vm.ErrorMessage);
        Assert.Empty(vm.Snapshots);
        Assert.Empty(await vm.Store!.ListSnapshotsAsync(Ct));
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct);
        Assert.Equal("from A", Assert.Single(vm.Snapshots).Label);
    }

    [Fact]
    public async Task SaveSnapshotAsync_OfAnotherGame_WorksWhenThisGamesDbDidNotOpen()
    {
        var vm = BuildVm(out var settings, out _);
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct);
        var env = MakeFreshEnvelope("build_A", "s1", "from A", gameModule: "GameA.exe");
        vm.Snapshots.Add(env);
        // A folder where the DB file of game B should be.
        string dbOfB = Path.Combine(settings.SnapshotDbDirectory!, SnapshotStore.ResolveDatabaseFileName("GameB.exe", "other_B"));
        Directory.CreateDirectory(dbOfB);
        await vm.OnGameDbContextAsync("other_B", "GameB.exe", Ct);
        Assert.Null(vm.Store);
        Assert.Same(env, Assert.Single(vm.Snapshots));

        await vm.SaveSnapshotAsync(env);
        Assert.Empty(vm.Snapshots);

        var ofB = MakeFreshEnvelope("other_B", "s2", "from B", gameModule: "GameB.exe");
        vm.Snapshots.Add(ofB);
        await vm.SaveSnapshotAsync(ofB);
        Assert.Contains("did not open", vm.ErrorMessage);
        Assert.Same(ofB, Assert.Single(vm.Snapshots));

        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct);
        Assert.Contains(vm.Snapshots, s => s.Label == "from A");
        Assert.Null(vm.ErrorMessage);
    }

    // ─── Save all (asked when the program closes) ──────────────────────

    [Fact]
    public Task SaveSnapshotAsync_CalledTwiceAtOnce_WritesOneRow() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct).ConfigureAwait(true);
        var env = MakeFreshEnvelope("build1", "s1", "tag");
        vm.Snapshots.Add(env);

        await Task.WhenAll(vm.SaveSnapshotAsync(env), vm.SaveSnapshotAsync(env)).ConfigureAwait(true);

        Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct).ConfigureAwait(true));
        Assert.False(env.IsDirty);
    });

    // A folder where the DB file of a game should be: that DB does not open.
    private static string BlockDb(UserSettings settings, string gameModule, string buildId)
    {
        string path = Path.Combine(settings.SnapshotDbDirectory!, SnapshotStore.ResolveDatabaseFileName(gameModule, buildId));
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public Task SaveSnapshotAsync_AfterAFailedSave_CanBeRetried() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out var settings, out _);
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct).ConfigureAwait(true);
        var env = MakeFreshEnvelope("other_B", "s1", "from B", gameModule: "GameB.exe");
        vm.Snapshots.Add(env);
        string blocked = BlockDb(settings, "GameB.exe", "other_B");
        await vm.SaveSnapshotAsync(env).ConfigureAwait(true);
        Assert.True(env.IsDirty);
        Assert.Contains("Save failed", vm.ErrorMessage);

        Directory.Delete(blocked);
        await vm.SaveSnapshotAsync(env).ConfigureAwait(true);

        Assert.False(env.IsDirty);
        Assert.Empty(vm.Snapshots);
    });

    [Fact]
    public Task SaveAllUnsaved_SavesEveryOne_EachInItsGamesDb() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out _, out _);
        Assert.Null(await vm.SaveAllUnsavedAsync().ConfigureAwait(true));   // nothing to save
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct).ConfigureAwait(true);
        vm.Snapshots.Add(MakeFreshEnvelope("build_A", "s1", "from A", gameModule: "GameA.exe"));
        await vm.OnGameDbContextAsync("other_B", "GameB.exe", Ct).ConfigureAwait(true);
        vm.Snapshots.Add(MakeFreshEnvelope("other_B", "s2", "B one", gameModule: "GameB.exe"));
        vm.Snapshots.Add(MakeFreshEnvelope("other_B", "s2", "B two", gameModule: "GameB.exe"));

        Assert.Null(await vm.SaveAllUnsavedAsync().ConfigureAwait(true));

        Assert.Empty(vm.GetUnsavedDirtySnapshots());
        Assert.Equal(2, (await vm.Store!.ListSnapshotsAsync(Ct).ConfigureAwait(true)).Count);
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct).ConfigureAwait(true);
        Assert.Equal("from A", Assert.Single(vm.Snapshots).Label);
    });

    [Fact]
    public Task SaveAllUnsaved_WhenOneCannotBeSaved_SavesTheRestAndSaysWhy() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out var settings, out _);
        await vm.OnGameDbContextAsync("build_A", "GameA.exe", Ct).ConfigureAwait(true);
        var fails = MakeFreshEnvelope("other_B", "s1", "from B", gameModule: "GameB.exe");
        var works = MakeFreshEnvelope("build_A", "s2", "from A", gameModule: "GameA.exe");
        vm.Snapshots.Add(fails);
        vm.Snapshots.Add(works);
        BlockDb(settings, "GameB.exe", "other_B");

        Assert.Contains("Save failed", await vm.SaveAllUnsavedAsync().ConfigureAwait(true));

        Assert.Same(fails, Assert.Single(vm.GetUnsavedDirtySnapshots()));
        Assert.NotNull(works.PersistedId);
    });

    // The program must not close as if all was kept.
    [Fact]
    public Task SaveAllUnsaved_WhenTheSizeLimitRemovesOne_SaysSo() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out var settings, out _);
        settings.AutoPruneThresholdBytes = 1;
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct).ConfigureAwait(true);
        DateTime now = DateTime.Now;
        vm.Snapshots.Add(MakeFreshEnvelope("build1", "s1", "older", capturedAtLocal: now.AddMinutes(-1)));
        vm.Snapshots.Add(MakeFreshEnvelope("build1", "s1", "newer", capturedAtLocal: now));

        string? problem = await vm.SaveAllUnsavedAsync().ConfigureAwait(true);

        Assert.Contains("\"older\"", problem);
        Assert.DoesNotContain("\"newer\"", problem);
        Assert.Equal("newer", Assert.Single(vm.Snapshots).Label);
        Assert.Null(await vm.SaveAllUnsavedAsync().ConfigureAwait(true));   // said once, then it may close
    });

    [Fact]
    public Task SaveAllUnsaved_WhenTheListIsClearedMeanwhile_DoesNotBlameTheSizeLimit() => UiThread.Run(async () =>
    {
        var vm = BuildVm(out _, out _);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct).ConfigureAwait(true);
        vm.Snapshots.Add(MakeFreshEnvelope("build1", "s1", "kept on disk"));

        Task<string?> save = vm.SaveAllUnsavedAsync();
        vm.Snapshots.Clear();

        Assert.Null(await save.ConfigureAwait(true));
    });

    // ─── Capture ───────────────────────────────────────────────────────

    private const string BeginOk = """
        { "ok": true, "snapshotId": "snap-1", "capturedAt": "2026-05-29T12:00:00Z",
          "gameBuildId": "build1", "gameSessionId": "s1", "totalClasses": 50, "totalInstances": 0, "plan": [] }
        """;

    private static string ChunkOk(string name, bool done) => $$"""
        { "ok": true, "snapshotId": "snap-1", "cursor": 0, "nextCursor": 25, "done": {{(done ? "true" : "false")}},
          "classes": [ { "assembly": "Assembly-CSharp", "namespace": "Game", "name": "{{name}}", "instances": [] } ] }
        """;

    private SnapshotViewModel BuildCaptureVm(BackendAdapter backend, bool autoSave = true)
    {
        var logger = new FileLogger(Path.Combine(_tempDir, "logs-capture"));
        return new SnapshotViewModel(backend, logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), logger),
            new UserSettings
            {
                SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
                AutoSaveSnapshots       = autoSave,
                AutoPruneThresholdBytes = 0,
            });
    }

    private static async Task<long> CountSnapshotRowsAsync(string dbPath)
    {
        await using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        await c.OpenAsync(Ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM snapshots;";
        return (long)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakeSnapshot_RecordsTheVersionOfTheGame(bool autoSave)
    {
        string begin = BeginOk.Replace("\"gameSessionId\"", "\"gameCodeId\": \"v1\", \"gameSessionId\"");
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { begin, ChunkOk("A", done: true), """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """ }, Ct);
        var vm = BuildCaptureVm(fp.Adapter, autoSave);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);

        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal("v1", Assert.Single(vm.Snapshots).GameCodeId);
        if (!autoSave) await vm.SaveSnapshotAsync(vm.Snapshots[0]);
        Assert.Equal("v1", Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct)).GameCodeId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakeSnapshot_ShowsTheTimeTheCaptureBegan_AlsoAfterAReload(bool autoSave)
    {
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { BeginOk, ChunkOk("A", done: true), """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """ }, Ct);
        var vm = BuildCaptureVm(fp.Adapter, autoSave);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        SnapshotEnvelope taken = Assert.Single(vm.Snapshots);
        Assert.Equal(new DateTime(2026, 5, 29, 12, 0, 0, DateTimeKind.Utc).ToLocalTime(), taken.CapturedAt);
        if (!autoSave) await vm.SaveSnapshotAsync(taken);

        var later = BuildCaptureVm(new BackendAdapter(new PipeClient("tests-never-connect")), autoSave);
        await later.OnGameDbContextAsync("build1", "Game.exe", Ct);
        Assert.Equal(taken.CapturedAt, Assert.Single(later.Snapshots).CapturedAt);
    }

    [Fact]
    public void CaptureTime_HasItsDate_UnlessItIsToday()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            // Another time separator, another group separator.
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.DateTimeFormat.TimeSeparator = ".";
            culture.NumberFormat.NumberGroupSeparator = " ";
            CultureInfo.CurrentCulture = culture;

            var old = new SnapshotEnvelope { CapturedAt = new DateTime(2026, 5, 29, 9, 8, 7), TotalClasses = 1234 };
            Assert.Equal("2026-05-29 09:08:07", old.ShortLabel);
            Assert.StartsWith("2026-05-29 09:08:07 — 1,234 cls", old.DisplayName);
            old.Label = "boss";
            Assert.StartsWith("boss — 2026-05-29 09:08:07 — ", old.DisplayName);

            DateTime now = DateTime.Now;
            string shown = new SnapshotEnvelope { CapturedAt = now }.ShortLabel;
            if (DateTime.Today == now.Date)   // not when midnight came in between
                Assert.Equal(now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), shown);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData(0L, "+0.00 MB")]
    [InlineData(3L * 1024 * 1024 / 2, "+1.50 MB")]
    [InlineData(-3L * 1024 * 1024 / 2, "-1.50 MB")]
    [InlineData(-2L * 1024 * 1024 * 1024, "-2.00 GB")]
    public void MemoryChange_HasOneSign(long bytes, string shown) =>
        Assert.Equal(shown, SnapshotViewModel.FormatMemoryChange(bytes));

    [Fact]
    public async Task TakeSnapshot_CancelledBetweenChunks_LeavesNoSessionAndNoRow()
    {
        const string ended = """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """;
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { BeginOk, ChunkOk("A", done: false), ended }, Ct);
        var vm = BuildCaptureVm(fp.Adapter);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        Task? cancel = null;
        long rowsWhileStreaming = -1;
        vm.PropertyChanged += (_, e) =>
        {
            if (cancel is not null || e.PropertyName != nameof(vm.StatusMessage)
                || !vm.StatusMessage.StartsWith("Streaming chunk 1/", StringComparison.Ordinal)) return;
            rowsWhileStreaming = CountSnapshotRowsAsync(vm.Store!.DatabasePath).GetAwaiter().GetResult();
            cancel = vm.CancelCaptureCommand.ExecuteAsync(null);
        };

        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.NotNull(cancel);
        await cancel!;

        Assert.Equal(1, rowsWhileStreaming);
        List<string> sent = await fp.ServerTask;
        Assert.Contains("\"snapshotEnd\"", sent[2]);
        Assert.Contains("snap-1", sent[2]);
        Assert.Equal(0, await CountSnapshotRowsAsync(vm.Store!.DatabasePath));
        Assert.Empty(vm.Snapshots);
        Assert.False(vm.IsBusy);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Snapshot cancelled.", vm.StatusMessage);
        Assert.Empty(fp.Unexpected);
    }

    [Fact]
    public async Task TakeSnapshot_NotAutoSaved_CanBeSavedAfterAnotherGameConnected()
    {
        const string ended = """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """;
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { BeginOk, ChunkOk("A", done: true), ended }, Ct);
        var vm = BuildCaptureVm(fp.Adapter, autoSave: false);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        SnapshotEnvelope env = Assert.Single(vm.Snapshots);
        Assert.True(env.IsDirty);
        await vm.OnGameDbContextAsync("other_B", "GameB.exe", Ct);

        await vm.SaveSnapshotAsync(env);
        Assert.Empty(vm.Snapshots);

        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        Assert.NotNull(Assert.Single(vm.Snapshots).PersistedId);
    }

    [Fact]
    public async Task TakeSnapshot_ThatFinishes_EndsTheSessionOnceAndKeepsTheRow()
    {
        const string ended = """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """;
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { BeginOk, ChunkOk("A", done: false), ChunkOk("B", done: true), ended }, Ct);
        var vm = BuildCaptureVm(fp.Adapter);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);

        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Null(vm.ErrorMessage);
        Assert.Contains("\"snapshotEnd\"", (await fp.ServerTask)[3]);
        Assert.Empty(fp.Unexpected);
        SnapshotEnvelope env = Assert.Single(vm.Snapshots);
        Assert.Equal(env.PersistedId, Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct)).Id);
    }

    [Fact]
    public async Task TakeSnapshot_On32BitGame_KeepsCapsRaisedAfterConnecting()
    {
        const string ended = """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """;
        string begin = BeginOk.Replace("\"plan\"",
            "\"gamePointerSize\": 4, \"gameWorkingSet\": 1000, \"gamePrivateUsage\": 2000, \"plan\"", StringComparison.Ordinal);
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { begin, ChunkOk("A", done: true), ended }, Ct);
        var vm = BuildCaptureVm(fp.Adapter);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        vm.InstanceCap = 512;
        vm.ArrayCap    = 512;
        vm.OnGameConnected(4, 1, 2);
        Assert.Equal((256, 64), (vm.InstanceCap, vm.ArrayCap));
        vm.InstanceCap = 512;
        vm.ArrayCap    = 256;

        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal((512, 256), (vm.InstanceCap, vm.ArrayCap));
        Assert.Equal((1000UL, 2000UL), (vm.GameWorkingSet, vm.GamePrivateUsage));
        var saved = Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct));
        Assert.Equal((512, 256), (saved.InstanceCap, saved.ArrayCap));
    }

    [Fact]
    public async Task TakeSnapshot_ClampsCapsOfA32BitGameThatNoHandshakeNamed()
    {
        const string ended = """ { "ok": true, "snapshotId": "snap-1", "dropped": true } """;
        string begin = BeginOk.Replace("\"plan\"", "\"gamePointerSize\": 4, \"plan\"", StringComparison.Ordinal);
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(
            new[] { begin, ChunkOk("A", done: true), ended }, Ct);
        var vm = BuildCaptureVm(fp.Adapter);
        await vm.OnGameDbContextAsync("build1", "Game.exe", Ct);
        vm.InstanceCap = 512;

        await vm.TakeSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal((256, 64), (vm.InstanceCap, vm.ArrayCap));
    }
}
