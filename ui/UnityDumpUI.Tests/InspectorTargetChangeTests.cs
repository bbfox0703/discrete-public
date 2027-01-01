// InspectorTargetChangeTests — the Inspector's target changes while the game still works
// on a request of the previous one. The late answer belongs to nobody: it must not fill
// the new target's lists, report its error, or keep the bulk lane.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class InspectorTargetChangeTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "InspectorTargetChangeTests_" + Guid.NewGuid().ToString("N"));

    public InspectorTargetChangeTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>A game that answers each request when the test says so. As the DLL does,
    /// it takes cancelScan on another connection and ends the held scan as cancelled.</summary>
    private sealed class Game : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = new();
        private readonly Dictionary<string, TaskCompletionSource<string>> _held = new();
        private readonly object _mu = new();

        public string PipeName { get; } = "DiscreteTargetChange_" + Guid.NewGuid().ToString("N");
        public ConcurrentQueue<string> Seen { get; } = new();

        public Game()
        {
            for (int i = 0; i < 4; ++i) _connections.Add(Task.Run(ServeAsync));
        }

        /// <summary>Hold requests whose log line is <paramref name="key"/> until Answer.</summary>
        public void Hold(string key)
        {
            lock (_mu) _held[key] = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Answer(string key, string result)
        {
            lock (_mu) _held[key].TrySetResult(result);
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(
                        PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                    await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
                        { NewLine = "\n", AutoFlush = true };
                    while (await reader.ReadLineAsync(_stop.Token).ConfigureAwait(false) is { } line)
                    {
                        using JsonDocument req = JsonDocument.Parse(line);
                        string id = req.RootElement.GetProperty("id").GetRawText();
                        string result = await HandleAsync(req.RootElement).ConfigureAwait(false);
                        await writer.WriteLineAsync($"{{\"id\":{id},\"result\":{result}}}").ConfigureAwait(false);
                    }
                }
                catch (Exception) when (_stop.IsCancellationRequested) { return; }
                catch (IOException) { /* the client left */ }
            }
        }

        private Task<string> HandleAsync(JsonElement req)
        {
            string cmd = req.GetProperty("cmd").GetString()!;
            string name = req.TryGetProperty("args", out JsonElement a) && a.TryGetProperty("name", out JsonElement n)
                ? n.GetString()! : string.Empty;
            string key = name.Length == 0 ? cmd : $"{cmd} {name}";
            Seen.Enqueue(key);
            if (cmd == "cancelScan")
            {
                lock (_mu)
                    foreach (var (k, t) in _held)
                        if (k.StartsWith("findInstances", StringComparison.Ordinal) && Seen.Contains(k))
                            t.TrySetResult("{\"cancelled\":true,\"error\":\"cancelled\",\"matches\":[]}");
                return Task.FromResult("{\"ok\":true}");
            }
            lock (_mu)
                if (_held.TryGetValue(key, out var held)) return held.Task;
            return Task.FromResult(cmd == "findInstances" ? Found("0x" + name.GetHashCode().ToString("X8")) : "{}");
        }

        public static string Found(params string[] addresses)
            => $"{{\"class_ptr\":\"0xC1A55\",\"count\":{addresses.Length},\"limit\":256,\"matches\":["
               + string.Join(",", addresses.Select(x => $"\"{x}\"")) + "]}";

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            lock (_mu) foreach (var t in _held.Values) t.TrySetResult("{}");
            await Task.WhenAll(_connections).ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>The Inspector in front of a game, on a UI thread.</summary>
    private Task WithInspector(Func<LiveInspectionViewModel, Game, BulkOperationGate, Task> body)
        => UiThread.Run(async () =>
        {
            await using var game = new Game();
            await using var interactive = new PipeClient(game.PipeName);
            await using var bulk = new PipeClient(game.PipeName);
            await interactive.ConnectAsync(5000, CancellationToken.None).ConfigureAwait(true);
            await bulk.ConnectAsync(5000, CancellationToken.None).ConfigureAwait(true);
            var gate = new BulkOperationGate();
            var logger = new FileLogger(Path.Combine(_tempDir, "logs-" + Guid.NewGuid().ToString("N")));
            _backend = new BackendAdapter(interactive, bulk);
            // A recall saves the pins, and the file without a game is one for all tests.
            var vm = new LiveInspectionViewModel(_backend, logger, gate) { GameKey = "tests-" + Guid.NewGuid().ToString("N") };
            await body(vm, game, gate).ConfigureAwait(true);
            await vm.DisposeAsync().ConfigureAwait(true);
        });

    private BackendAdapter _backend = null!;

    private static Task Find(LiveInspectionViewModel vm) => vm.FindInstancesCommand.ExecuteAsync(null);

    [Fact]
    public Task AFindOfTheOldTarget_DoesNotFillTheNewOne() => WithInspector(async (vm, game, gate) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        game.Hold("findInstances Old");
        Task old = Find(vm);
        await UiThread.Until(() => game.Seen.Contains("findInstances Old"), "the find reached the game");

        vm.SetTarget("Asm", "Game", "New");
        game.Answer("findInstances Old", Game.Found("0x1000", "0x2000"));
        await old.WaitAsync(Limit);

        Assert.Equal("New", vm.TargetName);
        Assert.Empty(vm.Instances);
        Assert.Null(vm.ClassPointer);
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.IsLoadingInstances);
        Assert.False(gate.IsBusy);
    });

    [Fact]
    public Task AFailedFindOfTheOldTarget_IsNotReportedOnTheNewOne() => WithInspector(async (vm, game, _) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        game.Hold("findInstances Old");
        Task old = Find(vm);
        await UiThread.Until(() => game.Seen.Contains("findInstances Old"), "the find reached the game");

        vm.SetTarget("Asm", "Game", "New");
        game.Answer("findInstances Old", "{\"error\":\"class not found\",\"matches\":[]}");
        await old.WaitAsync(Limit);

        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task AFindOfTheNewTarget_StopsTheOldOneAndRuns() => WithInspector(async (vm, game, gate) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        game.Hold("findInstances Old");
        Task old = Find(vm);
        await UiThread.Until(() => game.Seen.Contains("findInstances Old"), "the find reached the game");

        vm.SetTarget("Asm", "Game", "New");
        game.Hold("findInstances New");
        Task latest = Find(vm);
        await UiThread.Until(() => game.Seen.Contains("findInstances New"), "the second find reached the game");
        await old.WaitAsync(Limit);
        // The first one ended while the second runs: the indicator is the second one's.
        Assert.True(vm.IsLoadingInstances);
        Assert.True(gate.IsBusy);

        game.Answer("findInstances New", Game.Found("0x3000"));
        await latest.WaitAsync(Limit);

        Assert.Equal(new[] { "0x3000" }, vm.Instances.Select(i => i.Address));
        Assert.Equal(new[] { "findInstances Old", "cancelScan", "findInstances New" }, game.Seen);
        Assert.False(vm.IsLoadingInstances);
        Assert.False(gate.IsBusy);
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task OfSeveralFindsThatWait_OnlyTheLastOneRuns() => WithInspector(async (vm, game, gate) =>
    {
        vm.SetTarget("Asm", "Game", "First");
        game.Hold("findInstances First");
        Task first = Find(vm);
        await UiThread.Until(() => game.Seen.Contains("findInstances First"), "the find reached the game");

        vm.SetTarget("Asm", "Game", "Second");
        Task second = Find(vm);
        vm.SetTarget("Asm", "Game", "Third");
        game.Hold("findInstances Third");
        Task third = Find(vm);
        await Task.WhenAll(first, second).WaitAsync(Limit);
        await UiThread.Until(() => game.Seen.Contains("findInstances Third"), "the last find reached the game");
        game.Answer("findInstances Third", Game.Found("0x4000"));
        await third.WaitAsync(Limit);

        // Nothing may cancel the last one, or its list would be a part of the answer.
        Assert.Equal("findInstances Third", game.Seen.Last());
        Assert.DoesNotContain("findInstances Second", game.Seen);
        Assert.Equal(new[] { "0x4000" }, vm.Instances.Select(i => i.Address));
        Assert.Null(vm.ErrorMessage);
        Assert.False(gate.IsBusy);
    });

    [Fact]
    public Task ARecallDuringAFind_LeavesNoIndicatorOn() => WithInspector(async (vm, game, gate) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        game.Hold("findInstances Old");
        Task old = Find(vm);
        await UiThread.Until(() => game.Seen.Contains("findInstances Old"), "the find reached the game");
        Assert.True(vm.IsLoadingInstances);

        game.Hold("findInstances Pinned");
        var pin = new InstanceBookmark
            { Label = "pin", Assembly = "Asm", Namespace = "Game", Class = "Pinned", Address = "0x5000" };
        Task recall = vm.RecallBookmarkCommand.ExecuteAsync(pin);
        await UiThread.Until(() => game.Seen.Contains("findInstances Pinned"), "the recall reached the game");
        game.Answer("findInstances Pinned", Game.Found("0x5000"));
        await Task.WhenAll(old, recall).WaitAsync(Limit);

        Assert.False(vm.IsLoadingInstances);
        Assert.False(gate.IsBusy);
        Assert.Equal("Pinned", vm.TargetName);
    });

    [Fact]
    public Task AFindThatStillWaitsInTheQueue_IsDropped_WithoutStoppingAnotherTabsScan() => WithInspector(async (vm, game, _) =>
    {
        // The player locator scans on the same connection and takes no bulk lease.
        game.Hold("findInstances Locator");
        Task<FindInstancesResult> locator = _backend.FindInstancesAsync(
            "Asm", "Game", "Locator", 16, aliveOnly: true);
        await UiThread.Until(() => game.Seen.Contains("findInstances Locator"), "the locator's scan runs");

        vm.SetTarget("Asm", "Game", "Old");
        Task old = Find(vm);
        vm.SetTarget("Asm", "Game", "New");
        Task latest = Find(vm);
        await old.WaitAsync(Limit);
        game.Answer("findInstances Locator", Game.Found("0x6000"));
        await latest.WaitAsync(Limit);

        Assert.Equal(new[] { "0x6000" }, (await locator).Matches);
        Assert.Equal(new[] { "findInstances Locator", "findInstances New" }, game.Seen);
        Assert.Single(vm.Instances);
    });

    [Fact]
    public Task AnExpandOfTheOldTarget_IsNotReportedOnTheNewOne() => WithInspector(async (vm, game, _) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        game.Hold("walkInstance Old");
        vm.SelectedInstance = new InstanceItem(0, "0x1000");
        await UiThread.Until(() => game.Seen.Contains("walkInstance Old"), "the walk reached the game");
        game.Answer("walkInstance Old",
            "{\"depth\":1,\"count\":1,\"fields\":[{\"name\":\"boss\",\"type\":\"Game.Boss\",\"offset\":16,"
            + "\"address\":\"0x1010\",\"ptr\":\"0x2000\"}]}");
        await UiThread.Until(() => vm.Fields.Count == 1 && !vm.IsLoadingWalk, "the walk ended");
        WalkedFieldNode boss = vm.Fields[0];
        Assert.True(boss.CanExpand);

        game.Hold("walkInstance");   // by the object's header, so without a name
        Task expand = vm.ToggleExpandAsync(boss);
        await UiThread.Until(() => game.Seen.Contains("walkInstance"), "the expand reached the game");
        vm.SetTarget("Asm", "Game", "New");
        game.Answer("walkInstance", "{\"error\":\"class_ptr does not look valid\"}");
        await expand.WaitAsync(Limit);

        Assert.Null(vm.ErrorMessage);
        Assert.Empty(vm.Fields);
        Assert.False(boss.IsLoading);
        Assert.False(boss.IsExpanded);
    });

    [Fact]
    public Task AFindWhileAnotherTabScans_SaysSo_AndKeepsTheList() => WithInspector(async (vm, game, gate) =>
    {
        vm.SetTarget("Asm", "Game", "Enemy");
        await Find(vm).WaitAsync(Limit);
        Assert.Single(vm.Instances);
        using IDisposable? other = gate.TryEnter("Take snapshot");

        await Find(vm).WaitAsync(Limit);

        Assert.Contains("Another bulk operation is running", vm.ErrorMessage);
        Assert.Single(vm.Instances);
        Assert.False(vm.IsLoadingInstances);
        Assert.DoesNotContain("cancelScan", game.Seen);
        Assert.Equal("Take snapshot", gate.CurrentOperation);
    });

    [Fact]
    public Task AWalkOfTheOldTarget_DoesNotFillTheNewOne() => WithInspector(async (vm, game, _) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        game.Hold("walkInstance Old");
        vm.SelectedInstance = new InstanceItem(0, "0x1000");
        await UiThread.Until(() => game.Seen.Contains("walkInstance Old"), "the walk reached the game");
        Assert.True(vm.IsLoadingWalk);

        vm.SetTarget("Asm", "Game", "New");
        game.Answer("walkInstance Old",
            "{\"depth\":1,\"count\":1,\"fields\":[{\"name\":\"hp\",\"type\":\"System.Int32\",\"offset\":16,\"value\":5}]}");
        await UiThread.Until(() => !vm.IsLoadingWalk, "the walk ended");

        Assert.Empty(vm.Fields);
        Assert.Equal(string.Empty, vm.WalkSummary);
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task AutoRefresh_GoesOnWithTheNewTarget_AndEndsWithClear() => WithInspector(async (vm, _, _) =>
    {
        vm.SetTarget("Asm", "Game", "Old");
        Assert.False(vm.IsAutoRefreshRunning);
        vm.AutoRefreshIntervalMs = 600_000;   // running is what counts here, not a tick
        await UiThread.Until(() => vm.IsAutoRefreshRunning, "auto-refresh started");

        vm.SetTarget("Asm", "Game", "New");
        await UiThread.Until(() => vm.IsAutoRefreshRunning, "auto-refresh runs for the new target");
        Assert.Equal(600_000, vm.AutoRefreshIntervalMs);

        vm.ClearCommand.Execute(null);
        Assert.Equal(0, vm.AutoRefreshIntervalMs);
        Assert.False(vm.IsAutoRefreshRunning);
        await Task.Delay(50).ConfigureAwait(true);
        Assert.False(vm.IsAutoRefreshRunning);
    });
}
