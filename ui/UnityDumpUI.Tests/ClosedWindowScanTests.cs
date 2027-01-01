// ClosedWindowScanTests.cs — a field window that closes while its scan runs stops that scan in
// the game, and holds the bulk lane until the game has answered. It stops no other scan.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class ClosedWindowScanTests : IDisposable
{
    public const string References = "findFieldReferences", Across = "listFieldValuesAcrossInstances";

    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "ClosedWindowScanTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>A game whose scans answer when they are told to stop, or released.</summary>
    private sealed class Rig(CommandPipe light, CommandPipe bulk, BackendAdapter backend, FileLogger logger)
    {
        public readonly BulkOperationGate Gate = new();
        public BackendAdapter Backend => backend;
        public CommandPipe Bulk => bulk;
        public TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Cancels => light.Seen.Count(r => r.Cmd == "cancelScan");
        public int Scans(string cmd) => bulk.Seen.Count(r => r.Cmd == cmd);

        public (IAsyncRelayCommand Refresh, Action Cleanup, FieldAcrossInstancesViewModel? Freezer) Open(string cmd)
        {
            if (cmd == References)
            {
                var refs = new FieldReferencesViewModel(
                    backend, logger, "Assembly-CSharp", "Game", "Enemy", "hp", "System.Single", false, Gate);
                return (refs.RefreshCommand, refs.Cleanup, null);
            }
            var across = new FieldAcrossInstancesViewModel(
                backend, logger, "Assembly-CSharp", "Game", "Enemy", "hp", "System.Single", 0x20, Gate);
            return (across.RefreshCommand, across.Cleanup, across);
        }
    }

    /// <param name="body">What the test does.</param>
    /// <param name="obeys">Whether the game's scan ends at a cancel.</param>
    private Task WithRig(Func<Rig, Task> body, bool obeys = true) => UiThread.Run(async () =>
    {
        Rig? rig = null;
        await using CommandPipe light = await CommandPipe.StartAsync((cmd, _) =>
        {
            if (cmd == "cancelScan" && obeys) rig!.Stopped.TrySetResult();
            return Task.FromResult("""{"ok":true}""");
        });
        await using CommandPipe bulk = await CommandPipe.StartAsync(async (_, _) =>
        {
            await rig!.Stopped.Task;
            return """{"ok":false,"cancelled":true,"error":"cancelled"}""";
        });
        using var logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        rig = new Rig(light, bulk, new BackendAdapter(light.Client, bulk.Client), logger);
        await body(rig);
    });

    [Theory]
    [InlineData(References)]
    [InlineData(Across)]
    public Task Closing_StopsTheScan_AndHoldsTheLaneUntilItEnded(string cmd) => WithRig(async rig =>
    {
        var (refresh, cleanup, _) = rig.Open(cmd);
        Task run = refresh.ExecuteAsync(null);
        await UiThread.Until(() => rig.Scans(cmd) == 1, "the scan");

        cleanup();
        cleanup();
        Assert.True(rig.Gate.IsBusy);
        await UiThread.Until(() => rig.Cancels > 0, "the cancel");
        await Task.Delay(100);
        Assert.True(rig.Gate.IsBusy);   // the game has not answered yet
        Assert.Equal(1, rig.Cancels);

        rig.Stopped.SetResult();
        await UiThread.Until(() => !rig.Gate.IsBusy, "the lane is free");
        await run;
        Assert.Equal(1, rig.Cancels);
    }, obeys: false);

    [Theory]
    [InlineData(References)]
    [InlineData(Across)]
    public Task Closing_WhileTheScanWaitsBehindAnother_LeavesThatOneAlone(string cmd) => WithRig(async rig =>
    {
        Task other = rig.Backend.DumpClassInfoAsync(["Assembly-CSharp"]);
        await UiThread.Until(() => rig.Scans("dumpClassInfo") == 1, "the other scan");
        var (refresh, cleanup, _) = rig.Open(cmd);
        Task run = refresh.ExecuteAsync(null);

        cleanup();
        await run;
        await UiThread.Until(() => !rig.Gate.IsBusy, "the lane is free");
        await Task.Delay(100);

        Assert.Equal(0, rig.Cancels);
        Assert.Equal(0, rig.Scans(cmd));
        Assert.False(other.IsCompleted);
        rig.Stopped.SetResult();
        await other;
    });

    [Theory]
    [InlineData(References)]
    [InlineData(Across)]
    public Task Closing_WhileAnotherTabHoldsTheLane_SendsNoCancel_AndLeavesItTheLane(string cmd) => WithRig(async rig =>
    {
        using IDisposable snapshot = rig.Gate.TryEnter("Snapshot")!;
        var (refresh, cleanup, _) = rig.Open(cmd);
        Task run = refresh.ExecuteAsync(null);
        await UiThread.Until(() => rig.Scans(cmd) == 1, "the scan");

        cleanup();
        await Task.Delay(150);
        Assert.Equal(0, rig.Cancels);
        rig.Stopped.SetResult();
        await run;
        Assert.Equal("Snapshot", rig.Gate.CurrentOperation);
    });

    [Theory]
    [InlineData(References)]
    [InlineData(Across)]
    public Task Closing_AfterTheOtherTabLeftTheLane_StopsTheScan(string cmd) => WithRig(async rig =>
    {
        IDisposable snapshot = rig.Gate.TryEnter("Snapshot")!;
        var (refresh, cleanup, _) = rig.Open(cmd);
        Task run = refresh.ExecuteAsync(null);
        await UiThread.Until(() => rig.Scans(cmd) == 1, "the scan");
        snapshot.Dispose();

        cleanup();
        Assert.True(rig.Gate.IsBusy);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await UiThread.Until(() => !rig.Gate.IsBusy, "the free lane");
        Assert.Equal(1, rig.Cancels);
    });

    [Theory]
    [InlineData(References)]
    [InlineData(Across)]
    public Task Closing_AfterTheScan_SendsNoCancel(string cmd) => WithRig(async rig =>
    {
        rig.Stopped.SetResult();
        var (refresh, cleanup, _) = rig.Open(cmd);
        await refresh.ExecuteAsync(null);
        Assert.False(rig.Gate.IsBusy);

        using IDisposable other = rig.Gate.TryEnter("Snapshot")!;
        cleanup();
        await Task.Delay(150);
        Assert.Equal(0, rig.Cancels);
        Assert.Equal("Snapshot", rig.Gate.CurrentOperation);
    });

    [Fact]
    public Task Closing_WhileTheFreezeListsItsInstances_SendsNoCancel() => WithRig(async rig =>
    {
        var (_, cleanup, freezer) = rig.Open(Across);
        freezer!.FreezeValueInput = "5";
        freezer.IsFrozen = true;
        await UiThread.Until(() => rig.Scans(Across) == 1, "the freeze's own listing");

        cleanup();
        await Task.Delay(150);
        Assert.Equal(0, rig.Cancels);
    });

    [Theory]
    [InlineData(References)]
    [InlineData(Across)]
    public Task Closing_OnADeadPipe_FreesTheLane(string cmd) => WithRig(async rig =>
    {
        var (refresh, cleanup, _) = rig.Open(cmd);
        Task run = refresh.ExecuteAsync(null);
        await UiThread.Until(() => rig.Scans(cmd) == 1, "the scan");

        cleanup();
        await rig.Bulk.Client.DisconnectAsync();
        await run;
        await UiThread.Until(() => !rig.Gate.IsBusy, "the lane is free");
    });
}
