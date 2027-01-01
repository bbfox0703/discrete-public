// SettingsLoadTests.cs — a settings file that is there and not loaded: the user is told, and
// what is in the file is neither lost nor forgotten.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class SettingsLoadTests : IDisposable
{
    private const string Mine =
        """{ "snapshot_db_directory": "D:\\mine", "auto_prune_threshold_bytes": 0, "export_array_limit": 64, "push_folder": "Mine" }""";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SettingsLoadTests_" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    private readonly FileLogger _logger;

    public SettingsLoadTests()
    {
        Directory.CreateDirectory(_dir);
        _path   = Path.Combine(_dir, "settings.json");
        _logger = new FileLogger(Path.Combine(_dir, "logs"));
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FileStream Hold() => new(_path, FileMode.Open, FileAccess.Read, FileShare.None);

    private UserSettings OnDisk() => new UserSettingsStore(_path).LoadAsync(Ct).GetAwaiter().GetResult();

    /// <summary>The parts of the main window that share the settings, put together as it does.</summary>
    private sealed class App : IDisposable
    {
        public readonly UserSettingsStore Store;
        public readonly AssemblyBrowserViewModel Browser;
        public readonly SettingsLoad Load;
        private readonly SettingsAutoSave _save;
        private bool _loaded;

        public UserSettings Settings = new();
        private string? _banner;
        public string? Banner
        {
            get => _banner;
            set { _banner = value; Load?.TellAgain(); }
        }
        public string? OtherFolder;
        public int Saves;
        public int Settled;

        public App(string path, FileLogger logger)
        {
            Store   = new UserSettingsStore(path, logger);
            Browser = new AssemblyBrowserViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), logger);
            _save   = new SettingsAutoSave(Store, Current, () => Banner, t => Banner = t, logger);
            Load    = new SettingsLoad(Store, Current, Apply, Changed, () => OtherFolder, () => Banner, t => Banner = t, retryMs: 20);
            Load.Settled += () => ++Settled;
            Store.Saved += () => Interlocked.Increment(ref Saves);
            Browser.ExportOptionsChanged += Changed;
        }

        private UserSettings Current()
        {
            Browser.WriteExportSettings(Settings);
            return Settings;
        }

        private void Apply(UserSettings s)
        {
            _loaded = false;
            Settings = s;
            Browser.ApplyExportSettings(s);
            _loaded = true;
        }

        public void Changed()
        {
            if (!_loaded) return;
            if (!Load.HoldsSaves) _save.Schedule();
        }

        /// <summary>Another program can hold the new file for a moment, and a save that failed waits for a change.</summary>
        public async Task UntilSaved()
        {
            var since = System.Diagnostics.Stopwatch.StartNew();
            await UiThread.Until(() =>
            {
                if (since.ElapsedMilliseconds > 1500 && !Load.HoldsSaves) { since.Restart(); Changed(); }
                return Saves > 0;
            }, "the save");
        }

        public void Dispose() { Load.Dispose(); _save.Dispose(); }
    }

    [Fact]
    public Task AFileThatLoads_SaysNothing() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine);
        using var app = new App(_path, _logger);
        await app.Load.RunAsync();
        Assert.Null(app.Banner);
        Assert.Equal(1, app.Settled);
        Assert.Equal(@"D:\mine", app.Settings.SnapshotDbDirectory);
        Assert.Equal(64, app.Browser.ArrayLimit);
    });

    [Fact]
    public Task ADamagedFile_IsSaid_WithThePlaceOfTheOldOne() => UiThread.Run(async () =>
    {
        string damaged = Mine[..40];
        File.WriteAllText(_path, damaged);
        using var app = new App(_path, _logger);
        await app.Load.RunAsync();
        Assert.Contains("damaged", app.Banner);
        Assert.Contains(_path + ".bak", app.Banner);
        // The user is sent to choose the folder again: opening it must not delete what is over a limit they never set.
        Assert.Equal(0, app.Settings.AutoPruneThresholdBytes);
        Assert.Contains("size limit", app.Banner);

        app.Browser.ArrayLimit = 32;
        await app.UntilSaved();
        await UiThread.Until(() => app.Store.LoadProblem == SettingsLoadProblem.None, "the new file");
        await UiThread.Until(() => app.Settled == 1, "the settings in use");
        Assert.Equal(damaged, File.ReadAllText(_path + ".bak"));
        Assert.Equal(32, OnDisk().ExportArrayLimit);
        await UiThread.Until(() => app.Banner?.Contains("is kept as") == true, "the text for after the save");
        Assert.Contains(_path + ".bak", app.Banner);
        Assert.Contains("choose it again", app.Banner);
        Assert.DoesNotContain("The next change", app.Banner);

        app.Settings.SnapshotDbDirectory = @"D:\mine";
        app.Changed();
        await UiThread.Until(() => app.Banner?.Contains("choose it again") == false, "the folder no longer asked for");
        Assert.Contains("size limit", app.Banner);
        app.Settings.AutoPruneThresholdBytes = 1;
        app.Changed();
        await UiThread.Until(() => app.Banner is null, "nothing left to say");
    });

    [Fact]
    public Task ASaveThatFails_IsSaidBesideADamagedFile_AndNotInItsPlace() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine[..40]);
        using var app = new App(_path, _logger);
        await app.Load.RunAsync();
        Directory.CreateDirectory(_path + ".bak");   // no place for the copy, so the file stays
        app.Browser.ArrayLimit = 32;
        await UiThread.Until(() => app.Banner!.Contains("could not be saved"), "the failed save");
        Assert.Contains("is damaged", app.Banner);
        Directory.Delete(_path + ".bak");
        await app.UntilSaved();
        await UiThread.Until(() => app.Banner?.Contains("is kept as") == true, "the text for after the save");
        Assert.DoesNotContain("could not be saved", app.Banner);
        Assert.Contains("choose it again", app.Banner);
    });

    [Fact]
    public Task AFileThatComesBackLate_IsNotReplacedByTheDefaults() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine);
        using var app = new App(_path, _logger);
        using (Hold()) await app.Load.RunAsync();
        File.Delete(_path);
        await UiThread.Until(() => app.Banner?.Contains("is gone now") == true, "the file given up");
        await Task.Delay(100, Ct);
        // Nothing may be saved by itself, as the hint does when it starts: the file can still come back.
        Assert.Equal((0, 0), (app.Settled, app.Saves));

        File.WriteAllText(_path, Mine);
        // Before the next look.
        Assert.Throws<IOException>(() => app.Store.SaveAsync(new UserSettings(), Ct).GetAwaiter().GetResult());
        await UiThread.Until(() => app.Settings.SnapshotDbDirectory is not null, "the file's settings");
        await app.UntilSaved();
        Assert.Equal((@"D:\mine", 64), (OnDisk().SnapshotDbDirectory, OnDisk().ExportArrayLimit));
        await UiThread.Until(() => app.Banner is null, "nothing left to say");
        Assert.Equal(1, app.Settled);
    });

    [Fact]
    public Task AMessageSomethingElseTookAway_StaysAway_AfterASave() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, "null");   // JSON, and no settings
        using var app = new App(_path, _logger);
        await app.Load.RunAsync();
        Assert.Contains("damaged", app.Banner);
        app.Banner = null;   // as a connect does
        Assert.Contains("damaged", app.Banner);   // as long as it is true
        app.Browser.ArrayLimit = 32;
        await app.UntilSaved();
        await UiThread.Until(() => app.Banner?.Contains("is kept as") == true, "the text for after the save");
        app.Banner = null;
        Assert.Null(app.Banner);
        app.Saves = 0;
        app.Browser.ArrayLimit = 33;
        await app.UntilSaved();
        await Task.Delay(50, Ct);
        Assert.Null(app.Banner);
        Assert.Equal("null", File.ReadAllText(_path + ".bak"));
    });

    [Fact]
    public Task AFileThatGoesAway_IsSaid_AndOneThatComesBackSoonIsTaken() => UiThread.Run(async () =>
    {
        foreach (bool comesBack in new[] { true, false })
        {
            File.WriteAllText(_path, Mine);
            using var app = new App(_path, _logger);
            using (Hold())
            {
                await app.Load.RunAsync();
                app.Browser.DrilldownDepth = 3;
            }
            File.Delete(_path);
            if (comesBack)
            {
                await UiThread.Until(() => app.Store.LoadProblemReason.Contains("not there"), "a load without the file");
                File.WriteAllText(_path, Mine);
                await UiThread.Until(() => app.Settings.SnapshotDbDirectory is not null, "the file's settings");
                Assert.Contains("your settings are in use", app.Banner);
            }
            else
            {
                await UiThread.Until(() => app.Banner?.Contains("is gone now") == true, "the end of the tries");
                Assert.DoesNotContain("your settings are in use", app.Banner);
                Assert.Equal(0, app.Settings.AutoPruneThresholdBytes);
            }
            await app.UntilSaved();
            if (!comesBack)
                await UiThread.Until(() => app.Banner!.Contains("a new one is written"), "the text for after the save");
            await Task.Delay(50, Ct);
            Assert.Equal(comesBack, app.Banner!.Contains("your settings are in use"));   // and the save leaves it there
            Assert.Equal((comesBack ? @"D:\mine" : null, 3), (OnDisk().SnapshotDbDirectory, OnDisk().ExportDrilldownDepth));
        }
    });

    [Fact]
    public Task AFileThatIsHeld_IsTakenOverLater_AndTheMessageGoes() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine);
        using var app = new App(_path, _logger);
        using (Hold())
        {
            await app.Load.RunAsync();
            Assert.Contains("cannot be read", app.Banner);
            Assert.Contains(_path, app.Banner);
            Assert.Null(app.Settings.SnapshotDbDirectory);

            app.Banner = null;   // as a connect does
            Assert.Contains("cannot be read", app.Banner);
            app.Banner = "the export failed";
            Assert.StartsWith("the export failed\n", app.Banner);
            Assert.Contains("cannot be read", app.Banner);
            app.Banner = null;
            Assert.Equal(0, app.Settled);   // the keys of the hints that were shown are not known yet
        }
        await UiThread.Until(() => app.Banner is null, "the message gone");
        await UiThread.Until(() => app.Settled == 1, "the settings in use");
        Assert.Equal(@"D:\mine", app.Settings.SnapshotDbDirectory);
        Assert.Equal(64, app.Browser.ArrayLimit);
        await app.UntilSaved();
        Assert.Equal(@"D:\mine", OnDisk().SnapshotDbDirectory);
    });

    [Fact]
    public Task WhatTheUserChangedMeanwhile_IsKept_WithTheRestOfTheFile() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine);
        using var app = new App(_path, _logger);
        using (Hold())
        {
            await app.Load.RunAsync();
            app.Browser.DrilldownDepth = 3;
            app.Settings.PushFolder = "Other";
            app.Changed();
        }
        await UiThread.Until(() => app.Settings.SnapshotDbDirectory is not null, "the file's settings");
        Assert.Contains("what you changed meanwhile is kept", app.Banner);
        Assert.DoesNotContain("cannot be read", app.Banner);
        Assert.Equal(3, app.Browser.DrilldownDepth);
        Assert.Equal("Other", app.Settings.PushFolder);
        Assert.Equal(64, app.Browser.ArrayLimit);

        await app.UntilSaved();
        UserSettings saved = OnDisk();
        Assert.Equal((@"D:\mine", 0L, 64, 3, "Other"), (saved.SnapshotDbDirectory, saved.AutoPruneThresholdBytes,
            saved.ExportArrayLimit, saved.ExportDrilldownDepth, saved.PushFolder));
    });

    /// <summary>The program that holds the file can be writing it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AFileReadHalfWritten_IsNotReplaced_AndIsTakenOverWhenItIsWhole(bool heldAtStart) => UiThread.Run(async () =>
    {
        string half = Mine[..40];
        File.WriteAllText(_path, half);
        using var app = new App(_path, _logger);
        if (heldAtStart)
            using (Hold()) await app.Load.RunAsync();
        else
            await app.Load.RunAsync();
        await UiThread.Until(() => app.Banner?.Contains("is damaged") == true, "the damaged file");
        await Task.Delay(700, Ct);   // longer than a save waits
        Assert.Equal((0, 0, half), (app.Saves, app.Settled, File.ReadAllText(_path)));

        File.WriteAllText(_path, Mine);
        Assert.Throws<IOException>(() => app.Store.SaveAsync(new UserSettings(), Ct).GetAwaiter().GetResult());
        Assert.Equal(Mine, File.ReadAllText(_path));
        await UiThread.Until(() => app.Settled == 1, "the settings in use");
        Assert.Null(app.Banner);
        Assert.Equal((@"D:\mine", 64), (app.Settings.SnapshotDbDirectory, app.Browser.ArrayLimit));
        Assert.False(File.Exists(_path + ".bak"));
    });

    [Fact]
    public Task ADamagedFileThatIsDeleted_IsNotSaidToBeKept() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine[..40]);
        using var app = new App(_path, _logger);
        await app.Load.RunAsync();
        File.Delete(_path);
        app.Settings.PushFolder = "Other";
        // It can be on its way back.
        Assert.Throws<IOException>(() => app.Store.SaveAsync(app.Settings, Ct).GetAwaiter().GetResult());
        await UiThread.Until(() => app.Banner?.Contains("a new one is written") == true, "the save, without another change");
        Assert.DoesNotContain(".bak", app.Banner);
        Assert.False(File.Exists(_path + ".bak"));
        Assert.Equal("Other", OnDisk().PushFolder);
    });

    [Fact]
    public Task ASaveRefusedForAFileThatGoesAgain_IsMadeLater() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine);
        using var app = new App(_path, _logger);
        using (Hold()) await app.Load.RunAsync();
        File.Delete(_path);
        await UiThread.Until(() => app.Banner?.Contains("is gone now") == true, "the file given up");

        // All in one turn of the UI thread, so that no look at the file comes between.
        File.WriteAllText(_path, Mine);
        app.Settings.PushFolder = "Other";
        Assert.Throws<IOException>(() => app.Store.SaveAsync(app.Settings, Ct).GetAwaiter().GetResult());
        File.Delete(_path);

        await UiThread.Until(() => app.Saves > 0, "the save, without another change");
        Assert.Equal("Other", OnDisk().PushFolder);
    });

    [Fact]
    public Task AFileThatTurnsOutDamaged_IsSaid_AndTheChangesAreSaved() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, "{ damaged");
        using var app = new App(_path, _logger);
        using (Hold())
        {
            await app.Load.RunAsync();
            app.Browser.DrilldownDepth = 3;
        }
        await app.UntilSaved();
        await UiThread.Until(() => app.Banner?.Contains("was damaged") == true, "the text for after the save");
        Assert.Equal("{ damaged", File.ReadAllText(_path + ".bak"));
        Assert.Equal(3, OnDisk().ExportDrilldownDepth);
    });

    [Fact]
    public Task SnapshotsOfAnotherFolder_AreNotSwitchedAway_ButNamed_AndOtherErrorsStay() => UiThread.Run(async () =>
    {
        File.WriteAllText(_path, Mine);
        using var app = new App(_path, _logger);
        using (Hold())
        {
            app.Banner = "another error";
            await app.Load.RunAsync();
            Assert.StartsWith("another error\n", app.Banner);
            Assert.Contains("cannot be read", app.Banner);
            app.OtherFolder = @"C:\standard";
        }
        await UiThread.Until(() => app.Settings.SnapshotDbDirectory is not null, "the file's settings");
        Assert.StartsWith("another error\n", app.Banner);
        Assert.Contains(@"C:\standard", app.Banner);
        Assert.DoesNotContain("cannot be read", app.Banner);

        await app.UntilSaved();
        app.Load.OnFolderChanged();
        Assert.Contains(@"C:\standard", app.Banner);
        app.Banner = "the connect failed";   // takes the place of all text
        Assert.StartsWith("the connect failed\n", app.Banner);
        Assert.Contains(@"C:\standard", app.Banner);

        app.OtherFolder = null;   // the user opened the folder of the settings
        app.Load.OnFolderChanged();
        Assert.Equal("the connect failed", app.Banner);

        app.OtherFolder = @"C:\standard";   // a database that was still opening when the file was read
        app.Load.OnFolderChanged();
        Assert.Contains(@"C:\standard", app.Banner);
    });
}
