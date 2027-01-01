// BrowseWindowStatusTests.cs — what the Browser, the Symbol Finder and the field and overload
// windows say about a request that runs, fails or finds a field without an offset.

using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class BrowseWindowStatusTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "BrowseWindowStatusTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private Task WithGame(Func<string, JsonElement, Task<string>> answer, Func<CommandPipe, FileLogger, Task> body)
        => UiThread.Run(async () =>
        {
            await using CommandPipe game = await CommandPipe.StartAsync(answer);
            using var logger = new FileLogger(Path.Combine(_tempDir, "logs"));
            await body(game, logger);
        });

    private const string NoClasses    = """{"count":0,"classes":[]}""";
    private const string NoAssemblies = """{"count":0,"assemblies":[]}""";

    // ---- the progress bars belong to the newest load ------------------------

    [Fact]
    public async Task Browser_TheClassBar_StaysForTheNewerAssembly()
    {
        var replies = new ConcurrentDictionary<string, TaskCompletionSource<string>>();
        TaskCompletionSource<string> Reply(string assembly) => replies.GetOrAdd(assembly,
            _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));

        await WithGame((_, args) => Reply(args.GetProperty("assembly").GetString()!).Task, async (game, logger) =>
        {
            var vm = new AssemblyBrowserViewModel(game.Adapter, logger);
            vm.SelectedAssembly = new AssemblyItem("Old", null);
            await UiThread.Until(() => game.Seen.Count == 1, "the first request");
            vm.SelectedAssembly = new AssemblyItem("New", null);

            Reply("Old").SetResult(NoClasses);
            await UiThread.Until(() => game.Seen.Count == 2, "the second request");
            await Task.Delay(50);
            Assert.True(vm.IsLoadingClasses);

            Reply("New").SetResult(NoClasses);
            await UiThread.Until(() => !vm.IsLoadingClasses, "the bar goes");
        });
    }

    [Fact]
    public async Task Browser_TheClassBar_GoesWhenTheAssemblyIsDeselected()
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithGame((_, _) => reply.Task, async (game, logger) =>
        {
            var vm = new AssemblyBrowserViewModel(game.Adapter, logger) { SelectedAssembly = new AssemblyItem("Old", null) };
            await UiThread.Until(() => game.Seen.Count == 1, "the request");
            vm.SelectedAssembly = null;
            reply.SetResult(NoClasses);
            await UiThread.Until(() => !vm.IsLoadingClasses, "the bar goes");
        });
    }

    [Fact]
    public async Task Browser_TheAssemblyBar_StaysForTheNewerRefresh()
    {
        var replies = new[] { 0, 1 }.Select(
            _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        int asked = -1;
        await WithGame((_, _) => replies[++asked].Task, async (game, logger) =>
        {
            var vm = new AssemblyBrowserViewModel(game.Adapter, logger);
            Task first  = vm.RefreshAssembliesCommand.ExecuteAsync(null);
            Task second = vm.RefreshAssembliesCommand.ExecuteAsync(null);

            replies[0].SetResult(NoAssemblies);
            await first;
            Assert.True(vm.IsLoadingAssemblies);

            replies[1].SetResult(NoAssemblies);
            await second;
            Assert.False(vm.IsLoadingAssemblies);
        });
    }

    // ---- Symbol Finder ------------------------------------------------------

    [Fact]
    public Task SymbolFinder_SearchFollowsTheAssemblyList() => WithGame((_, _) => Task.FromResult("{}"), (game, logger) =>
    {
        var assemblies = new ObservableCollection<AssemblyItem>();
        var vm = new SymbolFinderViewModel(game.Adapter, logger, assemblies) { SearchAllUserAssemblies = true, Pattern = "hp" };
        // A button asks when it is told to, and keeps the answer.
        bool enabled = vm.SearchCommand.CanExecute(null);
        vm.SearchCommand.CanExecuteChanged += (_, _) => enabled = vm.SearchCommand.CanExecute(null);
        Assert.False(enabled);

        assemblies.Add(new AssemblyItem("Assembly-CSharp", null));   // connected
        Assert.True(enabled);

        assemblies.Clear();                                          // Refresh
        Assert.False(enabled);
        assemblies.Add(new AssemblyItem("Assembly-CSharp", null));
        Assert.True(enabled);
        return Task.CompletedTask;
    });

    // ---- Method overloads ---------------------------------------------------

    [Theory]
    [InlineData("""{"error":"class_not_found"}""")]
    [InlineData("\"not an object\"")]
    public Task Overloads_AFailedSearch_IsNotStillSearching(string reply) => WithGame((_, _) => Task.FromResult(reply), async (game, logger) =>
    {
        var vm = new MethodOverloadsViewModel(game.Adapter, logger, "Assembly-CSharp", "Game", "Enemy", "Hit");
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.Equal("Search failed.", vm.StatusMessage);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Overloads_AFailedScript_IsNotStillGenerated(bool mono) => WithGame((_, _) => Task.FromResult("\"not an object\""), async (game, logger) =>
    {
        var vm = new MethodOverloadsViewModel(game.Adapter, logger, "Assembly-CSharp", "Game", "Enemy", "Hit")
        {
            CopyToClipboardAsync = _ => Task.FromResult(true),
        };
        vm.Overloads.Add(new MethodOverloadRow(new MethodOverloadEntry { Address = "0x1000", Compiled = true }) { IsSelected = true });
        await (mono ? vm.CopyMonoSymbolScriptCommand : vm.CopyAobScriptCommand).ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.EndsWith("script was generated.", vm.StatusMessage);
    });

    // ---- a field without an offset ------------------------------------------

    [Theory]
    [InlineData("-1", "none (thread-static)")]
    [InlineData("32", "+0x20 (32 bytes)")]
    public Task FieldReferences_NamesTheOffset_OrThatThereIsNone(string offset, string label)
        => WithGame((_, _) => Task.FromResult($$"""{"field":{"name":"s_now","offset":{{offset}}},"references":[]}"""), async (game, logger) =>
    {
        var vm = new FieldReferencesViewModel(
            game.Adapter, logger, "Assembly-CSharp", "Game", "Enemy", "s_now", "System.Int32", true);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(label, vm.ResolvedFieldOffsetLabel);
    });

    [Theory]
    [InlineData(-1, "")]
    [InlineData(0, "0x0")]
    [InlineData(32, "0x20")]
    public void Grids_ShowNoOffset_ForAFieldWithoutOne(int offset, string shown)
    {
        Assert.Equal(shown, new FieldRow("s_now", "System.Int32", offset, 0, true, "Game.Enemy").OffsetHex);
        Assert.Equal(shown, new SymbolFinderRow(new SearchSymbolMatch { Kind = "field", Name = "s_now", Offset = offset }).OffsetLabel);
        Assert.Equal(shown, new StatFindingRow(new StatFinding
        {
            Field = new InterestingField
            {
                Assembly = "Assembly-CSharp", Namespace = "Game", Class = "Enemy", Name = "s_now", Type = "System.Int32",
                Offset = offset, IsStatic = true, Category = FieldCategory.Other, IsNumeric = true, MatchedKeywords = [],
            },
        }).OffsetLabel);
    }
}
