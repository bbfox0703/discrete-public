// BookmarkRecoveryTests.cs — bookmarks whose file could not be read when the game connected,
// and labels that look like a comment line.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class BookmarkRecoveryTests : IDisposable
{
    private const string Key = "game";

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "BookmarkRecovery_" + Guid.NewGuid().ToString("N"));
    private readonly BookmarkStore _store;

    public BookmarkRecoveryTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new BookmarkStore(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static InstanceBookmark Pin(string cls, string address, string label = "") => new()
    {
        Label = label, Assembly = "Assembly-CSharp", Namespace = "Game", Class = cls, Address = address,
    };

    private static FileStream Hold(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);

    private void LoadWhileHeld()
    {
        new BookmarkStore(_dir).Save(Key, new[] { Pin("Hero", "0xA1", "old hero"), Pin("Boss", "0xB1", "old boss") });
        using (Hold(_store.PathFor(Key))) Assert.Empty(_store.Load(Key));
        Assert.True(_store.IsUnreadable(Key));
    }

    private string[] OnDisk() => new BookmarkStore(_dir).Load(Key).Select(b => $"{b.Class}@{b.Address}").ToArray();

    [Fact]
    public void ASaveAfterAFailedLoad_KeepsWhatTheFileHolds()
    {
        LoadWhileHeld();

        IReadOnlyList<InstanceBookmark> kept = _store.Save(Key, new[] { Pin("New", "0xC1") });

        Assert.Equal(new[] { "New@0xC1", "Hero@0xA1", "Boss@0xB1" }, OnDisk());
        Assert.Equal(new[] { "old hero", "old boss" }, kept.Select(b => b.Label));
        Assert.False(_store.IsUnreadable(Key));
        // The caller has them now, so leaving one out is a removal again.
        Assert.Empty(_store.Save(Key, new[] { kept[0] }));
        Assert.Equal(new[] { "Hero@0xA1" }, OnDisk());
    }

    [Fact]
    public void TheSamePin_IsNotKeptTwice()
    {
        LoadWhileHeld();
        _store.Save(Key, new[] { Pin("Hero", "0xa1", "new hero") });
        Assert.Equal(new[] { "Hero@0xa1", "Boss@0xB1" }, OnDisk());
    }

    [Fact]
    public void WhileTheFileStaysUnreadable_NothingIsWritten_AndARemovedPinStaysRemoved()
    {
        LoadWhileHeld();
        string path = _store.PathFor(Key);
        string before = File.ReadAllText(path);

        using (Hold(path))
        {
            Assert.Empty(_store.Save(Key, new[] { Pin("New", "0xC1"), Pin("Boss", "0xB1") }));
            Assert.Empty(_store.Save(Key, new[] { Pin("New", "0xC1") }));   // "Boss" removed
            Assert.True(_store.IsUnreadable(Key));
        }
        Assert.Equal(before, File.ReadAllText(path));

        _store.Save(Key, Array.Empty<InstanceBookmark>());   // "New" removed too
        Assert.Equal(new[] { "Hero@0xA1" }, OnDisk());
    }

    [Fact]
    public void ASecondFailedLoad_ForgetsWhatTheEarlierListHeld()
    {
        LoadWhileHeld();
        using (Hold(_store.PathFor(Key)))
        {
            _store.Save(Key, new[] { Pin("Boss", "0xB1") });
            _store.Load(Key);   // a reconnect: the list starts over, nobody removed "Boss"
        }
        _store.Save(Key, Array.Empty<InstanceBookmark>());
        Assert.Equal(new[] { "Hero@0xA1", "Boss@0xB1" }, OnDisk());
    }

    [Theory]
    [InlineData("#1 boss")]
    [InlineData("# Discrete Inspector bookmarks")]
    public void ALabelThatStartsWithAHash_IsLoadedAgain(string label)
    {
        _store.Save(Key, new[] { Pin("Boss", "0x1", label), Pin("Hero", "0x2", "ok") });
        Assert.Equal(new[] { label, "ok" }, _store.Load(Key).Select(b => b.Label));
    }

    // The header of the released versions, as they wrote it.
    [Fact]
    public void AFileOfAReleasedVersion_LoadsWithoutItsHeader()
    {
        File.WriteAllLines(_store.PathFor(Key), new[]
        {
            "# Discrete Inspector bookmarks (label|assembly|namespace|class|address|isGameObject)",
            "#1 boss|Assembly-CSharp|Game|Boss|0x4000|1",
        });
        InstanceBookmark b = Assert.Single(_store.Load(Key));
        Assert.Equal("#1 boss", b.Label);
        Assert.True(b.IsGameObject);
    }

    [Fact]
    public Task TheInspector_SaysSo_AndShowsTheKeptPins() => UiThread.Run(async () =>
    {
        string game = "tests-" + Guid.NewGuid().ToString("N");
        var store = new BookmarkStore();
        Assert.StartsWith(TestAppData.Root, store.PathFor(game), StringComparison.OrdinalIgnoreCase);
        store.Save(game, new[] { Pin("Hero", "0xA1") });
        using var logger = new FileLogger(Path.Combine(_dir, "logs"));
        await using CommandPipe pipe = await CommandPipe.StartAsync((_, _) => Task.FromResult("{}"));
        await using var vm = new LiveInspectionViewModel(pipe.Adapter, logger);

        using (Hold(store.PathFor(game)))
        {
            vm.GameKey = game;
            Assert.Contains("can't be read", vm.ErrorMessage);
            vm.SetTarget("Asm", "Game", "Boss");
            vm.BookmarkCurrentCommand.Execute(null);
            Assert.Contains("can't be read", vm.ErrorMessage);
        }
        vm.SetTarget("Asm", "Game", "Npc");
        vm.BookmarkCurrentCommand.Execute(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(new[] { "Npc", "Boss", "Hero" }, vm.Bookmarks.Select(b => b.Class));
        vm.DeleteBookmarkCommand.Execute(vm.Bookmarks[0]);
        Assert.Equal(new[] { "Boss", "Hero" }, store.Load(game).Select(b => b.Class));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]    // after a game was connected
    public Task WithoutAGame_ThePinsOfItsFile_AreShownAndKept(bool afterAGame) => UiThread.Run(async () =>
    {
        const string game = Key;
        BookmarkStore store = _store;   // the file without a game is one for all tests in the default folder
        store.Save(null, new[] { Pin("Hero", "0xA1") });
        store.Save(game, new[] { Pin("Npc", "0xC1") });
        using var logger = new FileLogger(Path.Combine(_dir, "logs"));
        await using var vm = new LiveInspectionViewModel(
            new BackendAdapter(new PipeClient("tests-never-connect")), logger, bookmarkStore: new BookmarkStore(_dir));
        if (afterAGame)
        {
            vm.GameKey = game;
            vm.GameKey = null;
        }
        Assert.Equal(new[] { "Hero" }, vm.Bookmarks.Select(b => b.Class));

        vm.SetTarget("Asm", "Game", "Boss");
        vm.BookmarkCurrentCommand.Execute(null);
        Assert.Equal(new[] { "Boss", "Hero" }, store.Load(null).Select(b => b.Class));

        // They are not of the game that is connected next, and wait where they are.
        vm.GameKey = game;
        Assert.Equal(new[] { "Npc" }, vm.Bookmarks.Select(b => b.Class));
        vm.GameKey = string.Empty;
        Assert.Equal(new[] { "Boss", "Hero" }, vm.Bookmarks.Select(b => b.Class));
        vm.DeleteBookmarkCommand.Execute(vm.Bookmarks[0]);
        vm.DeleteBookmarkCommand.Execute(vm.Bookmarks[0]);
        Assert.Empty(store.Load(null));
        Assert.Equal(new[] { "Npc" }, store.Load(game).Select(b => b.Class));
    });

    // ─── A save that fails ─────────────────────────────────────────────

    // Others may read it, so it is not unreadable; it cannot be replaced.
    private static FileStream HoldForWriting(string path) => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    [Fact]
    public void AFailedSave_LeavesTheFile_AndItsListIsHandedOutUntilOneWorks()
    {
        _store.Save(Key, new[] { Pin("Hero", "0xA1") });
        string path = _store.PathFor(Key), before = File.ReadAllText(path);
        using (HoldForWriting(path))
        {
            _store.Save(Key, new[] { Pin("New", "0xC1"), Pin("Hero", "0xA1") });
            Assert.NotNull(_store.SaveError(Key));
            Assert.False(_store.IsUnreadable(Key));
            Assert.Null(_store.SaveError("another game"));
            Assert.Equal(before, File.ReadAllText(path));
        }
        // The game was left and is back.
        List<InstanceBookmark> list = _store.Load(Key);
        Assert.Equal(new[] { "New", "Hero" }, list.Select(b => b.Class));
        Assert.NotNull(_store.SaveError(Key));

        _store.Save(Key, list);
        Assert.Null(_store.SaveError(Key));
        Assert.Equal(new[] { "New@0xC1", "Hero@0xA1" }, OnDisk());
    }

    [Fact]
    public Task TheInspector_SaysThatASaveFailed_AndTheNextOneTriesAgain() => UiThread.Run(async () =>
    {
        _store.Save(Key, new[] { Pin("Hero", "0xA1") });
        using var logger = new FileLogger(Path.Combine(_dir, "logs"));
        await using var vm = new LiveInspectionViewModel(
            new BackendAdapter(new PipeClient("tests-never-connect")), logger, bookmarkStore: _store) { GameKey = Key };
        Assert.Null(vm.ErrorMessage);
        int told = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.ErrorMessage) && vm.ErrorMessage is not null) told++; };

        using (HoldForWriting(_store.PathFor(Key)))
        {
            vm.SetTarget("Asm", "Game", "Boss");
            vm.BookmarkCurrentCommand.Execute(null);
            Assert.Contains("could not be saved", vm.ErrorMessage);
            Assert.DoesNotContain("can't be read", vm.ErrorMessage);
            Assert.Equal(1, told);
            Assert.Equal(new[] { "Boss", "Hero" }, vm.Bookmarks.Select(b => b.Class));

            vm.GameKey = null;    // the game closes, and is started again
            Assert.Null(vm.ErrorMessage);
            vm.GameKey = Key;
            Assert.Contains("could not be saved", vm.ErrorMessage);
            Assert.Equal(new[] { "Boss", "Hero" }, vm.Bookmarks.Select(b => b.Class));
        }
        Assert.Equal(new[] { "Hero@0xA1" }, OnDisk());

        vm.SetTarget("Asm", "Game", "Npc");
        vm.BookmarkCurrentCommand.Execute(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(3, OnDisk().Length);
    });

    [Fact]
    public Task ARecallWhoseNewAddressIsNotSaved_SaysSo() => UiThread.Run(async () =>
    {
        _store.Save(Key, new[] { Pin("Hero", "0xA1") });
        using var logger = new FileLogger(Path.Combine(_dir, "logs"));
        await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, _) => Task.FromResult(
            cmd == "findInstances" ? """{"matches":["0xB2"],"count":1}""" : """{"fields":[],"count":0}"""));
        await using var vm = new LiveInspectionViewModel(pipe.Adapter, logger, bookmarkStore: _store) { GameKey = Key };
        using (HoldForWriting(_store.PathFor(Key)))
        {
            await vm.RecallBookmarkCommand.ExecuteAsync(vm.Bookmarks[0]);
            await UiThread.Until(() => !vm.IsLoadingWalk, "the walk of the recalled object");
        }
        Assert.Equal("0xB2", vm.Bookmarks[0].Address);
        Assert.Equal("0xB2", vm.SelectedInstance?.Address);
        Assert.Contains("could not be saved", vm.ErrorMessage);
    });
}
