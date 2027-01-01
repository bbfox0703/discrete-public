// StateFileTests.cs — the state files when a write fails or ended between its two renames: the old
// content stays, the failure is said or logged, and a file that has only its backup is found.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Input;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class StateFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "StateFileTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public StateFileTests()
    {
        Directory.CreateDirectory(_dir);
        _logger = new FileLogger(Path.Combine(_dir, "logs"));
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string At(string name) => Path.Combine(_dir, name);

    // Others may read it; it cannot be replaced.
    private static FileStream HoldForWriting(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    // What File.Replace leaves when it fails after the first of its two renames.
    private static void LeaveOnlyTheBackup(string path) => File.Move(path, path + ".bak", overwrite: true);

    private static IEnumerable<string> LinesOfAFullDisk()
    {
        yield return "new";
        throw new IOException("There is not enough space on the disk.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWriteThatStopsHalfWay_LeavesTheOldFile_AndNoOther(bool keepBackup)
    {
        string path = At("state.txt");
        StateFile.WriteAllLines(path, new[] { "old", "state" }, keepBackup);

        Assert.Throws<IOException>(() => StateFile.WriteAllLines(path, LinesOfAFullDisk(), keepBackup));

        Assert.Equal(new[] { "old", "state" }, File.ReadAllLines(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatCannotBeReplaced_Stays_AndNoTempFileIsLeft(bool keepBackup)
    {
        string path = At("state.txt");
        StateFile.WriteAllLines(path, new[] { "old" }, keepBackup);
        using (HoldForWriting(path))
            Assert.ThrowsAny<SystemException>(() => StateFile.WriteAllLines(path, new[] { "new" }, keepBackup));
        Assert.Equal(new[] { "old" }, File.ReadAllLines(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
    }

    // ── only the backup is there ─────────────────────────────────────────────

    private static InstanceBookmark Pin(string cls) => new()
        { Label = "", Assembly = "Asm", Namespace = "Game", Class = cls, Address = "0x1" };

    [Fact]
    public void Bookmarks_ThatHaveOnlyTheBackup_AreLoaded_AndTheNextSaveKeepsThem()
    {
        var store = new BookmarkStore(_dir);
        store.Save("game", new[] { Pin("Older") });
        store.Save("game", new[] { Pin("Hero"), Pin("Boss") });
        string path = store.PathFor("game");
        LeaveOnlyTheBackup(path);

        store = new BookmarkStore(_dir);   // the next start
        List<InstanceBookmark> list = store.Load("game");
        Assert.Equal(new[] { "Hero", "Boss" }, list.Select(b => b.Class));
        store.Save("game", list.Append(Pin("Npc")).ToList());
        Assert.Null(store.SaveError("game"));

        Assert.True(File.Exists(path));
        Assert.Equal(new[] { "Hero", "Boss", "Npc" }, new BookmarkStore(_dir).Load("game").Select(b => b.Class));
    }

    [Fact]
    public void ABackupThatCannotBeRead_IsNotAnEmptyList()
    {
        var store = new BookmarkStore(_dir);
        store.Save("game", new[] { Pin("Hero") });
        string path = store.PathFor("game");
        LeaveOnlyTheBackup(path);
        using (File.Open(path + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(store.Load("game"));
            Assert.True(store.IsUnreadable("game"));
        }
        store.Save("game", new[] { Pin("New") });
        Assert.Equal(new[] { "New", "Hero" }, new BookmarkStore(_dir).Load("game").Select(b => b.Class));
    }

    /// <summary>An old backup does not come back as long as the file is there, an emptied one included.</summary>
    [Fact]
    public void AStaleBackup_IsNotUsed()
    {
        var store = new BookmarkStore(_dir);
        store.Save("game", new[] { Pin("Hero") });
        store.Save("game", Array.Empty<InstanceBookmark>());
        Assert.True(File.Exists(store.PathFor("game") + ".bak"));
        Assert.Empty(new BookmarkStore(_dir).Load("game"));
    }

    // ── teleport hotkeys ─────────────────────────────────────────────────────

    private TeleportViewModel Teleport(string path)
    {
        var vm = new TeleportViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger)
            { HotkeyStore = new TeleportHotkeyStore(path) };
        vm.LoadHotkeys();
        return vm;
    }

    private static TeleportHotkeyRow Row(TeleportViewModel vm, string id) => vm.HotkeyRows.Single(r => r.ActionId == id);

    private static void Bind(TeleportViewModel vm, string id, Key key)
    {
        Row(vm, id).BeginCaptureCommand.Execute(null);
        Assert.True(vm.ApplyCapturedKey(key, KeyModifiers.Control));
    }

    private static string Saved(string path, string id) =>
        new TeleportHotkeyStore(path).Load()!.TryGetValue(id, out TeleportHotkeyBinding b) ? b.Label : string.Empty;

    [Fact]
    public void Hotkeys_ThatHaveOnlyTheBackup_AreLoaded_AndNotReplacedByTheDefaults()
    {
        string path = At("hotkeys.txt");
        Bind(Teleport(path), "save0", Key.F5);
        LeaveOnlyTheBackup(path);

        TeleportViewModel vm = Teleport(path);   // the next start
        Assert.Equal("Ctrl+F5", Row(vm, "save0").Label);
        Bind(vm, "forward", Key.F7);
        Assert.Equal("Ctrl+F5", Saved(path, "save0"));
        Assert.Equal("Ctrl+F7", Saved(path, "forward"));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AHotkeyThatWasNotSaved_IsSaid_AndTheNextSaveWritesIt()
    {
        string path = At("hotkeys.txt");
        TeleportViewModel vm = Teleport(path);
        Assert.Equal("Off.", vm.HotkeyStatus);
        string before = File.ReadAllText(path);
        using (HoldForWriting(path))
        {
            Bind(vm, "save0", Key.F5);
            Assert.StartsWith("Bound Save marker 1", vm.HotkeyStatus);
            Assert.Contains("could not be saved", vm.HotkeyStatus);
            Row(vm, "undo").ClearCommand.Execute(null);
            Assert.StartsWith("Cleared", vm.HotkeyStatus);
            Assert.Contains("could not be saved", vm.HotkeyStatus);
        }
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal("Ctrl+F5", Row(vm, "save0").Label);

        Bind(vm, "forward", Key.F7);

        Assert.DoesNotContain("could not be saved", vm.HotkeyStatus);
        Assert.Equal("Ctrl+F5", Saved(path, "save0"));
        Assert.Equal("Ctrl+F7", Saved(path, "forward"));
        Assert.Empty(Saved(path, "undo"));
    }

    [Fact]
    public void TheSameComboAgain_SavesWhatWasNotSaved()
    {
        string path = At("hotkeys.txt");
        TeleportViewModel vm = Teleport(path);
        using (HoldForWriting(path))
        {
            Bind(vm, "save0", Key.F5);
            Bind(vm, "save0", Key.F5);
            Assert.Contains("already Ctrl+F5", vm.HotkeyStatus);
            Assert.Contains("could not be saved", vm.HotkeyStatus);
        }
        Bind(vm, "save0", Key.F5);
        Assert.Equal("Save marker 1 is already Ctrl+F5.", vm.HotkeyStatus);
        Assert.Equal("Ctrl+F5", Saved(path, "save0"));
    }

    // ── window placement ─────────────────────────────────────────────────────

    [Fact]
    public void AWindowPlacementThatIsNotSaved_IsLogged_AndTheOldOneStays()
    {
        string path = At("window-state.txt");
        var old = new WindowStateRecord(1, 2, 800, 600, false);
        var store = new WindowStateStore(path, _logger);
        store.Save(old);
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));

        Directory.CreateDirectory(path + ".tmp");   // the temp file cannot be made
        store.Save(new WindowStateRecord(3, 4, 900, 700, true));

        Assert.Equal(old, new WindowStateStore(path).Load());
        _logger.Dispose();
        Assert.Contains("window placement NOT saved",
            File.ReadAllText(Path.Combine(_dir, "logs", UnityDumpUI.Core.Constants.LogCategoryView, "current.log")));
    }

    // ── settings ─────────────────────────────────────────────────────────────

    [Fact]
    public Task SettingsThatAreNotSaved_AreSaid_UntilASaveWorks() => UiThread.Run(async () =>
    {
        string path = At("settings.json");
        var store = new UserSettingsStore(path, _logger);
        var settings = new UserSettings();
        await store.SaveAsync(settings, TestContext.Current.CancellationToken);
        string? shown = null;
        var save = new SettingsAutoSave(store, () => settings, () => shown, text => shown = text, _logger);

        settings.PushAutoActivate = !settings.PushAutoActivate;
        using (HoldForWriting(path))
        {
            save.Schedule();
            await UiThread.Until(() => shown is not null, "the message");
            Assert.Contains("could not be saved", shown);
        }
        await SaveUntil(() => shown is null, "the message gone");
        Assert.Equal(settings.PushAutoActivate,
            (await new UserSettingsStore(path).LoadAsync(TestContext.Current.CancellationToken)).PushAutoActivate);

        shown = "another error";
        settings.AutoPruneThresholdBytes = 12345;
        DateTime before = File.GetLastWriteTimeUtc(path);   // reading the file would be in the way of the save
        await SaveUntil(() => File.GetLastWriteTimeUtc(path) != before, "the save");
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal("another error", shown);

        // A virus scanner can hold the new file for a moment, and a save that failed waits for a change.
        async Task SaveUntil(Func<bool> done, string what)
        {
            var since = System.Diagnostics.Stopwatch.StartNew();
            save.Schedule();
            await UiThread.Until(() =>
            {
                if (done()) return true;
                if (since.ElapsedMilliseconds > 1500) { since.Restart(); save.Schedule(); }
                return false;
            }, what);
        }
    });

    [Fact]
    public Task SettingsThatSomethingElseSaved_AreNotSaidToBeUnsaved() => UiThread.Run(async () =>
    {
        string path = At("settings.json");
        var store = new UserSettingsStore(path, _logger);
        var settings = new UserSettings();
        await store.SaveAsync(settings, TestContext.Current.CancellationToken);
        string? shown = null;
        using var save = new SettingsAutoSave(store, () => settings, () => shown, text => shown = text, _logger);
        using (HoldForWriting(path))
        {
            save.Schedule();
            await UiThread.Until(() => shown is not null, "the message");
        }
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir, "settings.json*"));   // no temp file is left

        for (int attempt = 1; ; attempt++)
        {
            try { await store.SaveAsync(settings, TestContext.Current.CancellationToken); break; }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
        }
        await UiThread.Until(() => shown is null, "the message gone");
    });
}
