// ProxyLeftoverTests.cs — the cleanup of folders an uninstalled game left behind.
//
// Most of these assert a refusal: the cost of missing a leftover is a stray
// folder, the cost of a wrong match is somebody's files.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Platform;
using UnityDumpUI.Models;
using UnityDumpUI.Platform;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class ProxyLeftoverTests
{
    /// <summary>A Steam library on disk plus a "Recycle Bin" folder. A DLL is ours when its text says so.</summary>
    private sealed class Library : IDisposable
    {
        public string Root   { get; } = Path.Combine(Path.GetTempPath(), "discrete_leftover_test_" + Guid.NewGuid().ToString("N"));
        public string Common => Path.Combine(Root, "steamapps", "common");
        public List<string> Recycled { get; } = new();
        public bool HasBin { get; set; } = true;
        public bool Slashes { get; set; }
        public Func<string, bool>? OnRecycle { get; set; }

        public Library() => Directory.CreateDirectory(Common);

        public string Game(string name, params string[] files)
        {
            string dir = Path.Combine(Common, name);
            Directory.CreateDirectory(dir);
            foreach (string f in files) Put(dir, f, "DISCRETE:0.1.0.200");
            return dir;
        }

        public static void Put(string dir, string name, string text)
        {
            string path = Path.Combine(dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void Manifest(string id, string text) =>
            File.WriteAllText(Path.Combine(Root, "steamapps", $"appmanifest_{id}.acf"), text);

        public WindowsProxyLeftoverCleaner Cleaner() => new(
            libraries:     () => new[] { Slashes ? Root.Replace('\\', '/') : Root },
            isOurDll:      IsOurs,
            readVersion:   p => IsOurs(p) ? File.ReadAllText(p)["DISCRETE:".Length..] : null,
            hasRecycleBin: _ => HasBin,
            recycle:       p =>
            {
                if (OnRecycle is not null && !OnRecycle(p)) return false;
                File.Delete(p);
                Recycled.Add(Path.GetFileName(p));
                return true;
            });

        private static bool IsOurs(string p) =>
            File.Exists(p) && File.ReadAllText(p).StartsWith("DISCRETE:", StringComparison.Ordinal);

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best-effort temp cleanup */ }
        }
    }

    private static readonly string[] Deployed = { "version.dll", "Discrete-Mono.dll", "Discrete-IL2CPP.dll" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ProxyLeftover> FindOne(Library lib) =>
        Assert.Single((await lib.Cleaner().FindAsync(Ct)).Items);

    private static async Task AssertNone(Library lib) =>
        Assert.Empty((await lib.Cleaner().FindAsync(Ct)).Items);

    // ---------- Finding and removing --------------------------------------

    [Fact]
    public async Task FolderWithOnlyOurFiles_IsFoundAndRemovedCompletely()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", Deployed);
        lib.Manifest("1", "\"AppState\" { \"installdir\"\t\t\"Other\" }");

        ProxyLeftover item = await FindOne(lib);
        Assert.Equal(dir, item.Folder);
        Assert.Equal(Deployed.Order(), item.FileNames.Order());
        Assert.Equal("0.1.0.200", item.FileVersion);
        Assert.True(item.RemovesFolder);
        Assert.Null(item.BlockedReason);
        Assert.Equal(3, Directory.GetFiles(dir).Length);   // finding changes nothing

        ProxyLeftoverRemoval r = await lib.Cleaner().RemoveAsync(item, Ct);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(3, r.FilesRecycled);
        Assert.True(r.FolderRemoved);
        Assert.False(Directory.Exists(dir));
        Assert.True(Directory.Exists(lib.Common));
    }

    [Fact]
    public async Task OtherContent_KeepsTheFolder_ButOurFilesGo()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", Deployed);
        Library.Put(dir, @"Gone_Data\StreamingAssets\game.ini", "settings");

        ProxyLeftover item = await FindOne(lib);
        Assert.False(item.RemovesFolder);
        Assert.Contains("Gone_Data", item.Note);

        ProxyLeftoverRemoval r = await lib.Cleaner().RemoveAsync(item, Ct);
        Assert.True(r.Ok, r.Message);
        Assert.False(r.FolderRemoved);
        Assert.Empty(Directory.GetFiles(dir));
        Assert.True(File.Exists(Path.Combine(dir, @"Gone_Data\StreamingAssets\game.ini")));
    }

    [Fact]
    public async Task HiddenFile_CountsAsOtherContent()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", Deployed);
        Library.Put(dir, "save.dat", "progress");
        File.SetAttributes(Path.Combine(dir, "save.dat"), FileAttributes.Hidden | FileAttributes.System);

        Assert.False((await FindOne(lib)).RemovesFolder);
    }

    [Fact]
    public async Task ForeignProxy_IsNeverListedOrTouched()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", "winmm.dll");
        Library.Put(dir, "version.dll", "RESHADE:5.9.0");

        ProxyLeftover item = await FindOne(lib);
        Assert.Equal(new[] { "winmm.dll" }, item.FileNames);
        await lib.Cleaner().RemoveAsync(item, Ct);
        Assert.Equal("RESHADE:5.9.0", File.ReadAllText(Path.Combine(dir, "version.dll")));

        await AssertNone(lib);   // a foreign proxy alone is not a leftover of ours
    }

    [Fact]
    public async Task StagedAndParkedFiles_AreOurs()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone");
        Library.Put(dir, "Discrete-Mono.dll.discrete.2.bak", "x");
        Library.Put(dir, "version.dll.discrete.tmp", "half a file");

        ProxyLeftover item = await FindOne(lib);
        Assert.True(item.RemovesFolder);
        Assert.True((await lib.Cleaner().RemoveAsync(item, Ct)).FolderRemoved);
    }

    // ---------- The game is still there -----------------------------------

    [Fact]
    public async Task ExecutableInTheFolder_MeansNotALeftover()
    {
        using var lib = new Library();
        Library.Put(lib.Game("Installed", Deployed), "Game.exe", "MZ");
        await AssertNone(lib);
    }

    [Fact]
    public async Task ExecutableFurtherDown_IsReportedButBlocked()
    {
        using var lib = new Library();
        string dir = lib.Game("Modded", Deployed);
        Library.Put(dir, @"MelonLoader\Tools\Helper.EXE", "MZ");

        ProxyLeftover item = await FindOne(lib);
        Assert.Contains("Helper.EXE", item.BlockedReason);
        Assert.False((await lib.Cleaner().RemoveAsync(item, Ct)).Ok);
        Assert.Equal(3, Directory.GetFiles(dir).Length);
    }

    [Fact]
    public async Task LibraryPathWithForwardSlashes_CanBeCleaned()
    {
        using var lib = new Library { Slashes = true };
        lib.Game("Gone", Deployed);
        Assert.True((await lib.Cleaner().RemoveAsync(await FindOne(lib), Ct)).Ok);
    }

    [Fact]
    public async Task SteamManifest_MeansNotALeftover()
    {
        using var lib = new Library();
        lib.Game("Updating", Deployed);
        lib.Manifest("1", "\"AppState\"\n{\n\t\"installdir\"\t\t\"updating\"\n}");
        await AssertNone(lib);
    }

    [Fact]
    public async Task DamagedManifest_BlocksInsteadOfGuessing()
    {
        using var lib = new Library();
        string dir = lib.Game("Maybe", Deployed);
        lib.Manifest("1", "\"AppState\" { \"installdir\"  \"May");

        ProxyLeftover item = await FindOne(lib);
        Assert.Contains("appmanifest_1.acf", item.BlockedReason);
        Assert.False((await lib.Cleaner().RemoveAsync(item, Ct)).Ok);
        Assert.Equal(3, Directory.GetFiles(dir).Length);
    }

    [Fact]
    public async Task NoRecycleBin_BlocksTheRemoval()
    {
        using var lib = new Library { HasBin = false };
        string dir = lib.Game("Gone", Deployed);

        ProxyLeftover item = await FindOne(lib);
        Assert.Contains("Recycle Bin", item.BlockedReason);
        Assert.False((await lib.Cleaner().RemoveAsync(item, Ct)).Ok);
        Assert.Equal(3, Directory.GetFiles(dir).Length);
    }

    [Fact]
    public void Judge_RefusesALink()
    {
        ProxyLeftover? item = ProxyLeftoverPolicy.Judge(@"C:\common\G",
            new FolderSnapshot(Deployed, Array.Empty<string>(), IsLink: true),
            _ => true, _ => null, () => new GamePresenceResult(GamePresence.Gone, ""), () => true);
        Assert.NotNull(item!.BlockedReason);
        Assert.False(item.RemovesFolder);
    }

    // ---------- Between the confirmation and the removal ------------------

    [Fact]
    public async Task GameReinstalledMeanwhile_NothingIsRemoved()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", Deployed);
        ProxyLeftover item = await FindOne(lib);
        Library.Put(dir, "Gone.exe", "MZ");

        Assert.False((await lib.Cleaner().RemoveAsync(item, Ct)).Ok);
        Assert.Equal(4, Directory.GetFiles(dir).Length);
    }

    [Fact]
    public async Task RemovalNeverExceedsWhatWasConfirmed()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", "version.dll");
        Library.Put(dir, "notes.txt", "mine");
        ProxyLeftover item = await FindOne(lib);
        Assert.False(item.RemovesFolder);

        // The folder is now ours alone and holds one more DLL; neither was confirmed.
        File.Delete(Path.Combine(dir, "notes.txt"));
        Library.Put(dir, "Discrete-Mono.dll", "DISCRETE:0.1.0.200");
        await lib.Cleaner().RemoveAsync(item, Ct);
        Assert.Equal(new[] { "version.dll" }, lib.Recycled);
        Assert.True(File.Exists(Path.Combine(dir, "Discrete-Mono.dll")));

        File.Delete(Path.Combine(dir, "Discrete-Mono.dll"));
        Library.Put(dir, "version.dll", "DISCRETE:0.1.0.200");
        Assert.True((await lib.Cleaner().RemoveAsync(item, Ct)).Ok);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task FileThatCannotBeRecycled_KeepsTheFolder_AndIsNamed()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", Deployed);
        File.SetAttributes(Path.Combine(dir, "version.dll"), FileAttributes.ReadOnly);
        lib.OnRecycle = p => !p.EndsWith("Discrete-Mono.dll", StringComparison.Ordinal);

        ProxyLeftoverRemoval r = await lib.Cleaner().RemoveAsync(await FindOne(lib), Ct);
        File.SetAttributes(Path.Combine(dir, "version.dll"), FileAttributes.Normal);
        Assert.False(r.Ok);
        Assert.Equal(1, r.FilesRecycled);
        Assert.Contains("version.dll (read-only)", r.Message);
        Assert.Contains("Discrete-Mono.dll", r.Message);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task FileAppearingDuringTheRemoval_SurvivesWithItsFolder()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", "version.dll");
        ProxyLeftover item = await FindOne(lib);
        lib.OnRecycle = _ => { Library.Put(dir, "save.dat", "progress"); return true; };

        ProxyLeftoverRemoval r = await lib.Cleaner().RemoveAsync(item, Ct);
        Assert.True(r.Ok, r.Message);
        Assert.False(r.FolderRemoved);
        Assert.True(File.Exists(Path.Combine(dir, "save.dat")));
    }

    [Fact]
    public async Task FolderOutsideALibrary_IsRefused()
    {
        using var lib = new Library();
        string dir = Path.Combine(lib.Root, "elsewhere");
        Library.Put(dir, "version.dll", "DISCRETE:0.1.0.200");
        var item = new ProxyLeftover(dir, new[] { "version.dll" }, null, true, null, null);

        Assert.False((await lib.Cleaner().RemoveAsync(item, Ct)).Ok);
        Assert.True(File.Exists(Path.Combine(dir, "version.dll")));
    }

    [Fact]
    public async Task Cancelled_ReportsWhatWasAlreadyMoved()
    {
        using var lib = new Library();
        string dir = lib.Game("Gone", Deployed);
        ProxyLeftover item = await FindOne(lib);
        using var cts = new CancellationTokenSource();
        lib.OnRecycle = _ => { cts.Cancel(); return true; };

        ProxyLeftoverRemoval r = await lib.Cleaner().RemoveAsync(item, cts.Token);
        Assert.False(r.Ok);
        Assert.Equal(1, r.FilesRecycled);
        Assert.Contains("1 of 3", r.Message);
        Assert.Equal(2, Directory.GetFiles(dir).Length);
    }

    // ---------- Names and settings ----------------------------------------

    [Theory]
    [InlineData("version.dll.discrete.tmp", true)]
    [InlineData("Discrete-IL2CPP.dll.discrete.bak", true)]
    [InlineData("WINMM.DLL.discrete.12.bak", true)]
    [InlineData("version.dll.discrete.txt", false)]
    [InlineData("version.dll.discrete.x.bak", false)]
    [InlineData("version.dll.bak", false)]
    [InlineData("version.dll", false)]
    [InlineData("dxgi.dll.discrete.bak", false)]
    public void StagedOrParkedName(string name, bool expected) =>
        Assert.Equal(expected, ProxyFiles.IsStagedOrParked(name));

    [Theory]
    [InlineData(null, null, null, null, true, null, false)]   // a machine nobody configured
    [InlineData(null, null, null, null, true, 1, true)]
    [InlineData(null, null, 1, null, true, 1, false)]         // the global switch overrules the volume
    [InlineData(null, null, 1, 1, true, null, true)]
    [InlineData(null, null, null, 1, true, 0, false)]         // and is ignored while it is off
    [InlineData(1, null, 1, 0, true, 0, true)]
    [InlineData(null, 1, null, null, true, null, true)]
    [InlineData(null, null, null, null, false, null, true)]   // unknown volume: no promise
    public void RecycleBinDisabled(int? machine, int? user, int? useGlobal, int? global,
                                   bool known, int? volume, bool expected) =>
        Assert.Equal(expected, RecycleBinPolicy.IsDisabled(machine, user, useGlobal, global, known, volume));

    [Theory]
    [InlineData(2_178_048, null, true)]
    [InlineData(2_178_048, 1, false)]
    [InlineData(2_097_152, 2, true)]
    [InlineData(2_097_153, 2, false)]
    [InlineData(2_178_048, -1, true)]   // a DWORD above int.MaxValue
    public void RecycleBinCapacity(long bytes, int? maxMb, bool expected) =>
        Assert.Equal(expected, RecycleBinPolicy.Fits(bytes, maxMb));

    [Fact]
    public void RecycleBin_RefusesWhatIsNotThere_AndUncPaths()
    {
        Assert.False(WindowsRecycleBin.MoveFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        Assert.False(WindowsRecycleBin.IsAvailableFor(@"\\localhost\no-such-share\x.dll"));
    }

    // ---------- View model ------------------------------------------------

    private sealed class NoGames : IUnityGameScanner
    {
        public IReadOnlyList<UnityGameEntry> Games { get; init; } = Array.Empty<UnityGameEntry>();
        public Task<IReadOnlyList<UnityGameEntry>> ScanAsync(CancellationToken ct = default) => Task.FromResult(Games);
    }

    private static ProxyDeployViewModel Vm(Library lib) => new(new NoGames(), new WindowsProxyInstaller(), lib.Cleaner());

    [Fact]
    public async Task ViewModel_RemovesOnlyTickedRows_AfterAYes()
    {
        using var lib = new Library();
        string a = lib.Game("A", Deployed), b = lib.Game("B", Deployed);
        using ProxyDeployViewModel vm = Vm(lib);
        IReadOnlyList<ProxyLeftoverRow>? asked = null;
        bool answer = false;
        vm.ConfirmLeftoverRemoval = rows => { asked = rows; return Task.FromResult(answer); };

        await vm.FindLeftoversCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Leftovers.Count);
        Assert.Empty(vm.Games);
        Assert.All(vm.Leftovers, r => Assert.False(r.IsSelected));
        Assert.False(vm.RemoveLeftoversCommand.CanExecute(null));

        ProxyLeftoverRow row = vm.Leftovers.Single(r => r.Folder == a);
        row.IsSelected = true;
        Assert.True(vm.RemoveLeftoversCommand.CanExecute(null));

        await vm.RemoveLeftoversCommand.ExecuteAsync(null);   // the answer is no
        Assert.Same(row, Assert.Single(asked!));
        Assert.True(Directory.Exists(a));

        answer = true;
        await vm.RemoveLeftoversCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(a));
        Assert.True(Directory.Exists(b));
        Assert.True(row.IsRemoved);
        Assert.False(row.CanSelect);
        Assert.False(vm.RemoveLeftoversCommand.CanExecute(null));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ViewModel_WithoutAConfirmation_RemovesNothing()
    {
        using var lib = new Library();
        string a = lib.Game("A", Deployed);
        using ProxyDeployViewModel vm = Vm(lib);
        await vm.FindLeftoversCommand.ExecuteAsync(null);
        vm.Leftovers[0].IsSelected = true;
        await vm.RemoveLeftoversCommand.ExecuteAsync(null);
        Assert.True(Directory.Exists(a));
    }

    // ---------- A backup that was in use at uninstall time ----------------

    [Fact]
    public async Task Uninstall_CanBeRepeated_WhenABackupWasInUse()
    {
        using var lib = new Library();
        string dir = lib.Game("Played", Deployed);
        string exe = Path.Combine(dir, "Played.exe");
        File.WriteAllText(exe, "MZ");
        string parked = Path.Combine(dir, "version.dll.discrete.bak");
        File.WriteAllText(parked, "DISCRETE:0.1.0.100");
        var installer = new WindowsProxyInstaller(_ => dir,
            p => File.Exists(p) && File.ReadAllText(p).StartsWith("DISCRETE:", StringComparison.Ordinal),
            _ => "0.1.0.200");

        var game = new UnityGameEntry(exe, dir, "Played", UnityBackend.Mono, ExeBitness.X64, "Played_Data",
            ProxyKind.Version, "Steam", "0.1.0.200", "0.1.0.200", hasRemovableFiles: true);
        using var vm = new ProxyDeployViewModel(new NoGames { Games = new[] { game } }, installer);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Games[0].IsSelected = true;

        // Read-only stands in for a DLL the running game has mapped: it cannot be deleted.
        File.SetAttributes(parked, FileAttributes.ReadOnly);
        await vm.UninstallSelectedCommand.ExecuteAsync(null);
        Assert.Equal(ProxyDeployStatus.NotDeployed, vm.Games[0].DeployStatus);
        Assert.Contains("use Uninstall", vm.Games[0].DeployStatusLabel);

        File.SetAttributes(parked, FileAttributes.Normal);
        await vm.UninstallSelectedCommand.ExecuteAsync(null);
        Assert.Equal(new[] { exe }, Directory.GetFiles(dir));
        Assert.Equal("Not deployed", vm.Games[0].DeployStatusLabel);

        await vm.UninstallSelectedCommand.ExecuteAsync(null);
        Assert.Contains("nothing to do", vm.LastBulkMessage);
    }
}
