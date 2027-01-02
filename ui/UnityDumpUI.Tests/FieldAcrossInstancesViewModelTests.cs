// FieldAcrossInstancesViewModelTests — the class-wide freeze says what it does: it goes off
// when its loop ends, and a list that stopped at its limit does not pass for all instances.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class FieldAcrossInstancesViewModelTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "FieldAcrossInstancesViewModelTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private const int Alive = 5;

    /// <summary>The window's view model on a float field of a class with five live instances.</summary>
    private Task WithWindow(Func<FieldAcrossInstancesViewModel, CommandPipe, Task> body)
        => UiThread.Run(async () =>
        {
            await using CommandPipe game = await CommandPipe.StartAsync((cmd, args) => Task.FromResult(Answer(cmd, args)));
            using var logger = new FileLogger(Path.Combine(_tempDir, "logs"));
            var vm = new FieldAcrossInstancesViewModel(
                game.Adapter, logger, "Assembly-CSharp", "Game", "Enemy", "hp", "System.Single", 0x20);
            try { await body(vm, game).ConfigureAwait(true); }
            finally { vm.Cleanup(); }
        });

    private static string Answer(string cmd, JsonElement args)
    {
        if (cmd != "listFieldValuesAcrossInstances") return "{\"ok\":true}";
        int limit = args.GetProperty("limit").GetInt32();
        // At a limit of 4 the game drops one of the matches it stopped at.
        bool   filtered = limit == Alive - 1;
        int    count    = Math.Min(limit, Alive) - (filtered ? 1 : 0);
        string reached  = filtered ? "\"limit_reached\":true," : string.Empty;
        string rows = string.Join(",", Enumerable.Range(1, count).Select(
            i => $"{{\"instance\":\"0x{i:X}000\",\"fieldAddress\":\"0x{i:X}020\",\"value\":1.5}}"));
        return $"{{{reached}\"count\":{count},\"limit\":{limit},\"rows\":[{rows}]}}";
    }

    [Fact]
    public Task Freeze_AtANumberThatIsNotFinite_IsRefused() => WithWindow(async (vm, game) =>
    {
        vm.FreezeValueInput = "1e999";
        vm.IsFrozen = true;

        await UiThread.Until(() => !vm.IsFrozen, "the revert");
        Assert.Contains("finite", vm.FreezeStatus);
        Assert.Empty(game.Seen);
    });

    // The second click came while the revert of the first was under way.
    [Fact]
    public Task Freeze_WithACorrectedValue_RightAfterARefusal_IsOn() => WithWindow(async (vm, _) =>
    {
        vm.FreezeValueInput = "abc";
        vm.IsFrozen = true;
        vm.IsFrozen = false;
        vm.FreezeValueInput = "5";
        vm.IsFrozen = true;

        await UiThread.Until(() => vm.FreezeStatus == "Frozen 5/5 instance(s) at 5.", "the writes");
        Assert.True(vm.IsFrozen);
    });

    [Fact]
    public Task Freeze_EditedToAnInvalidValue_SaysSo_AndGoesOnWithTheNextValidOne() => WithWindow(async (vm, _) =>
    {
        vm.FreezeValueInput = "5";
        vm.IsFrozen = true;
        await UiThread.Until(() => vm.FreezeStatus == "Frozen 5/5 instance(s) at 5.", "the first round of writes");

        vm.FreezeValueInput = "NaN";
        await UiThread.Until(() => vm.FreezeStatus.StartsWith("Not writing", StringComparison.Ordinal), "the refusal");
        Assert.True(vm.IsFrozen);

        vm.FreezeValueInput = "6";
        await UiThread.Until(() => vm.FreezeStatus == "Frozen 5/5 instance(s) at 6.", "the corrected value");
    });

    [Fact]
    public Task Freeze_WhoseLoopFails_TurnsItsToggleOff_AndCanStartAgain() => WithWindow(async (vm, game) =>
    {
        bool failed = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (failed || e.PropertyName != nameof(vm.FreezeStatus)) return;
            failed = true;
            throw new InvalidOperationException("the view is gone");
        };
        vm.FreezeValueInput = "5";
        vm.IsFrozen = true;
        await UiThread.Until(() => !vm.IsFrozen, "the toggle went off");
        Assert.Equal("Freeze stopped: InvalidOperationException: the view is gone", vm.FreezeStatus);

        vm.IsFrozen = true;
        await UiThread.Until(() => vm.FreezeStatus.StartsWith("Frozen", StringComparison.Ordinal), "writes again");
        Assert.True(vm.IsFrozen);
    });

    [Fact]
    public Task Limit_WhenReached_ShowsInTheCountAndInTheFreezeStatus() => WithWindow(async (vm, game) =>
    {
        Assert.Equal(256, vm.InstanceLimit);
        vm.InstanceLimit = 3;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.Rows.Count);
        Assert.Equal("3+ (limit reached)", vm.CountLabel);

        vm.FreezeValueInput = "5";
        vm.IsFrozen = true;
        await UiThread.Until(() => vm.FreezeStatus == "Frozen 3/3+ (limit reached) instance(s) at 5.", "the status");
        vm.IsFrozen = false;

        vm.InstanceLimit = 4;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("3+ (limit reached)", vm.CountLabel);

        vm.InstanceLimit = 100000;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("5 live", vm.CountLabel);
        Assert.Equal(FieldAcrossInstancesViewModel.MaxInstanceLimit,
                     game.Seen.Last(r => r.Cmd == "listFieldValuesAcrossInstances").Args.GetProperty("limit").GetInt32());
    });
}
