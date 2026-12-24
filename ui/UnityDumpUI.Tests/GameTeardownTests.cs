// GameTeardownTests — nothing of a game stays on screen, or arrives later, once the user
// disconnected from it or picked something else.

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using UnityDumpUI.Views;
using Xunit;

namespace UnityDumpUI.Tests;

public class GameTeardownTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "GameTeardownTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public GameTeardownTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public Task ResetPerGameTabs_DropsEveryAddressOfTheOldGame() => UiThread.Run(async () =>
    {
        await using var client = new PipeClient("tests-never-connect");
        var backend = new BackendAdapter(client);
        var enumerator = new SceneEnumerator(backend, _logger);
        var inspector = new LiveInspectionViewModel(backend, _logger);
        var lookup    = new AddressLookupViewModel(backend, _logger);
        var scene     = new SceneExplorerViewModel(enumerator, _logger);
        var teleport  = new TeleportViewModel(backend, _logger);
        inspector.GameKey = "tests-" + Guid.NewGuid().ToString("N");
        inspector.SetTarget("Assembly-CSharp", "Game", "Hero");
        lookup.AddressInput = "0x1000";
        lookup.Result = new WhatIsAtResult { Found = true, Instance = "0x1000", Class = "Hero", Assembly = "Assembly-CSharp" };
        Assert.True(lookup.InspectInstanceCommand.CanExecute(null));
        scene.Roots.Add(new SceneNode(enumerator, _logger, "0x2000", "Player"));
        scene.SelectedNode = scene.Roots[0];
        teleport.TargetAddressInput = "0x3000";
        inspector.RelatedObjects.Add(new RelatedObject
        {
            Kind = RelatedKind.GameObject, Label = "Hero", Address = "0x4000",
            Assembly = "UnityEngine.CoreModule", Namespace = "UnityEngine", Class = "GameObject",
        });
        var search = new ValueSearchViewModel(backend, _logger) { ValueText = "100", SessionId = "3", GroupSessionId = "4" };
        var hit = new ValueSearchRow(new ValueScanCandidate { Address = "0x5000" });
        search.Results.Add(hit);
        search.FilteredResults.Add(hit);
        search.SelectedRow = hit;
        search.GroupResults.Add(new GroupCandidateRow(new GroupCandidate { InstanceAddr = "0x6000" }));

        MainWindowViewModel.ResetPerGameTabs(inspector, lookup, scene, teleport, search);

        Assert.Null(inspector.GameKey);
        Assert.False(inspector.HasTarget);
        Assert.Null(lookup.Result);
        Assert.Empty(lookup.AddressInput);
        Assert.False(lookup.InspectInstanceCommand.CanExecute(null));
        Assert.Empty(scene.Roots);
        Assert.Null(scene.SelectedNode);
        Assert.Empty(teleport.TargetAddressInput);
        Assert.Empty(inspector.RelatedObjects);
        Assert.False(search.HasSession || search.HasGroupSession);
        Assert.Empty(search.Results);
        Assert.Empty(search.FilteredResults);
        Assert.Null(search.SelectedRow);
        Assert.Empty(search.GroupResults);
        Assert.Equal("100", search.ValueText);
        await inspector.DisposeAsync().ConfigureAwait(true);
    });

    [Fact]
    public Task AddressLookup_ClearedWhileItRuns_StaysEmpty() => UiThread.Run(async () =>
    {
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => held.Task);
        var vm = new AddressLookupViewModel(game.Adapter, _logger) { AddressInput = "0x1000" };
        Task lookup = vm.LookupCommand.ExecuteAsync(null);
        await UiThread.Until(() => !game.Seen.IsEmpty, "the lookup reached the game");

        vm.ClearCommand.Execute(null);
        held.SetResult("{\"found\":true,\"instance\":\"0x1000\",\"class\":\"Hero\"}");
        await lookup;

        Assert.Null(vm.Result);
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task Classes_OfAnAssemblyNoLongerSelected_DoNotArrive() => UiThread.Run(async () =>
    {
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => held.Task);
        var vm = new AssemblyBrowserViewModel(game.Adapter, _logger)
        {
            SelectedAssembly = new AssemblyItem("Assembly-CSharp", null),
        };
        await UiThread.Until(() => game.Seen.Any(r => r.Cmd == "getClasses"), "the load reached the game");

        vm.SelectedAssembly = null;
        held.SetResult("{\"count\":1,\"classes\":[{\"namespace\":\"Game\",\"name\":\"Hero\"}]}");
        await UiThread.Until(() => !vm.IsLoadingClasses, "the load ended");

        Assert.Empty(vm.Classes);
        Assert.Empty(vm.FilteredClasses);
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task Classes_ThatFailAfterTheirAssemblyWasLeft_ReportNothing() => UiThread.Run(async () =>
    {
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CommandPipe game = await CommandPipe.StartAsync((_, _) => held.Task);
        var vm = new AssemblyBrowserViewModel(game.Adapter, _logger)
        {
            SelectedAssembly = new AssemblyItem("Assembly-CSharp", null),
        };
        await UiThread.Until(() => game.Seen.Any(r => r.Cmd == "getClasses"), "the load reached the game");

        vm.SelectedAssembly = null;
        await game.DisposeAsync();
        await UiThread.Until(() => !vm.IsLoadingClasses, "the load ended");

        Assert.Null(vm.ErrorMessage);
    });

    // Two widths ("1.5" fits float and double): one answers, the game is left while the other runs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ScanOfEveryWidth_WhoseGameIsLeft_LeavesTheTabEmpty(bool refine) => UiThread.Run(async () =>
    {
        const string hit = "{\"ok\":true,\"sessionId\":\"1\",\"totalCandidates\":1,\"candidates\":[{\"addr\":\"0x1000\"}]}";
        string heldCommand = refine ? "refineValueScan" : "beginValueScan";
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, _) =>
            cmd == heldCommand && ++asked == 2 ? held.Task : Task.FromResult(hit));
        var vm = new ValueSearchViewModel(game.Adapter, _logger)
        {
            SelectedDataType = ValueSearchViewModel.AggregateNoByte, ValueText = "1.5",
        };
        string ready = vm.StatusMessage;
        if (refine)
        {
            await vm.FirstScanAsync();
            Assert.True(vm.HasSession);
            vm.SelectedRefineType = "unchanged";
        }
        Task scan = refine ? vm.NextScanAsync() : vm.FirstScanAsync();
        await UiThread.Until(() => game.Seen.Count(r => r.Cmd == heldCommand) == 2, "the second width reached the game");

        vm.ResetForNewConnection();
        held.SetResult(hit);
        await scan;

        Assert.Empty(vm.Results);
        Assert.False(vm.HasSession);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(ready, vm.StatusMessage);
        Assert.False(vm.IsBusy);
    });

    [Theory]
    [InlineData("beginValueScan")]
    [InlineData("refineValueScan")]
    [InlineData("beginGroupScan")]
    [InlineData("refineGroupScan")]
    public Task Scan_BrokenOffByTheEndOfItsGame_ReportsNothing(string command) => UiThread.Run(async () =>
    {
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CommandPipe game = await CommandPipe.StartAsync((_, _) => held.Task);
        var vm = new ValueSearchViewModel(game.Adapter, _logger) { ValueText = "100" };
        foreach (GroupSlotInput slot in vm.GroupInputs) slot.Value = "100";
        string ready = vm.StatusMessage;
        if (command == "refineValueScan") vm.SessionId = "1";
        if (command == "refineGroupScan") vm.GroupSessionId = "1";
        Task scan = command switch
        {
            "beginValueScan"  => vm.FirstScanAsync(),
            "refineValueScan" => vm.NextScanAsync(),
            "beginGroupScan"  => vm.GroupFirstScanAsync(),
            _                 => vm.GroupNextScanAsync(),
        };
        await UiThread.Until(() => game.Seen.Any(r => r.Cmd == command), "the scan reached the game");

        vm.ShowElapsed("Tick");
        Assert.StartsWith("Tick", vm.StatusMessage);
        vm.ResetForNewConnection();
        vm.ShowElapsed("Tick");
        Assert.Equal(ready, vm.StatusMessage);
        await game.DisposeAsync();
        await scan;

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(ready, vm.StatusMessage);
        Assert.False(vm.HasSession || vm.HasGroupSession || vm.IsBusy);
    });

    [Theory]
    [InlineData(".dd64")]
    [InlineData("dd64")]
    public void SaveOptions_TakeAnExtensionWithOrWithoutItsDot(string ext)
    {
        FilePickerSaveOptions options = MainWindow.SaveOptions("symbols.dd64", "x64dbg database", ext);
        Assert.Equal("dd64", options.DefaultExtension);
        Assert.Equal(new[] { "*.dd64" }, Assert.Single(options.FileTypeChoices!).Patterns);
    }
}
