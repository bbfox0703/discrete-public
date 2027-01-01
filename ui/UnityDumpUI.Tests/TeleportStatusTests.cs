// TeleportStatusTests.cs — what the Teleport tab still says after the step that follows: an
// action's warning behind a failed pose read, the movement prompt, the driver line, and how
// sure auto-detect sounds.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class TeleportStatusTests : IDisposable
{
    private const string Timeout = "{\"error\":\"main-thread queue drain timeout\"}";

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "TeleportStatusTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public TeleportStatusTests() => _logger = new FileLogger(Path.Combine(_dir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static string Returns(string value) => $"{{\"ok\":true,\"returnValue\":{value}}}";

    private static readonly string Position =
        $"{{\"ok\":true,\"returnValue\":null,\"returnStructBytes\":\"{CallArgFactory.Vector3(1, 2, 3).Bytes}\",\"returnStructSize\":12}}";

    private static string Method(JsonElement args) => args.GetProperty("method").GetString()!;

    /// <summary>A player with a CharacterController on its own object.</summary>
    private static string ControllerScene(JsonElement args) => Method(args) switch
    {
        "GetType"       => Returns("\"0x9000\""),
        "GetComponent"  => Returns("\"0xCC00\""),
        "get_transform" => Returns("\"0xA000\""),
        "get_position"  => Position,
        "get_forward"   => Position,
        "set_enabled" or "set_position" => Returns("null"),
        _               => "{\"error\":\"method_not_found\"}",
    };

    private async Task<TeleportViewModel> WithTarget(CommandPipe game)
    {
        var vm = new TeleportViewModel(game.Adapter, _logger)
        {
            TargetAddressInput = "0xA000", CoordinateInput = "1 2 3",
        };
        await vm.SetTargetCommand.ExecuteAsync(null);
        Assert.Contains("CharacterController", vm.DriverText);
        return vm;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFrozenCharacterWarning_StaysBehindAFailedReRead(bool disconnect) => UiThread.Run(async () =>
    {
        bool paused = false;
        CommandPipe? game = null;
        await using CommandPipe started = game = await CommandPipe.StartAsync((cmd, args) =>
        {
            // The game stops between the disable and the enable.
            if (game!.Seen.Count(r => Method(r.Args) == "set_enabled") == 2) paused = true;
            if (paused && disconnect && Method(args) == "get_position")
            {
                _ = game.Client.DisconnectAsync();
                return new TaskCompletionSource<string>().Task;
            }
            return Task.FromResult(paused ? Timeout : ControllerScene(args));
        });
        TeleportViewModel vm = await WithTarget(game);

        await vm.TeleportToCoordsCommand.ExecuteAsync(null);

        Assert.StartsWith("Teleport to coordinates failed: teleported, but FAILED to re-enable", vm.StatusMessage);
        Assert.Contains("may be frozen", vm.StatusMessage);
        Assert.Contains(disconnect ? "disconnected" : "Read pose failed: ", vm.StatusMessage);
    });

    [Fact]
    public Task AFailedRefresh_StillSaysWhy_AndTheDriverLineStays() => UiThread.Run(async () =>
    {
        bool paused = false;
        await using CommandPipe game = await CommandPipe.StartAsync((_, args) =>
            Task.FromResult(paused ? Timeout : ControllerScene(args)));
        TeleportViewModel vm = await WithTarget(game);
        string driver = vm.DriverText;

        paused = true;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.StartsWith("Read pose failed: ", vm.StatusMessage);
        Assert.Equal("—", vm.PositionText);
        Assert.Equal(driver, vm.DriverText);

        paused = false;
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.NotEqual("—", vm.PositionText);
        Assert.Equal(driver, vm.DriverText);

        vm.ResetForNewConnection();
        Assert.Empty(vm.DriverText);
    });

    [Fact]
    public Task TheDriverLine_GoesWithTheTarget() => UiThread.Run(async () =>
    {
        bool gone = false;
        await using CommandPipe game = await CommandPipe.StartAsync((_, args) =>
            Task.FromResult(gone ? "{\"error\":\"instance_not_an_object\"}" : ControllerScene(args)));
        TeleportViewModel vm = await WithTarget(game);

        gone = true;
        await vm.SetTargetCommand.ExecuteAsync(null);

        Assert.False(vm.HasTarget);
        Assert.Empty(vm.DriverText);
    });

    [Theory]
    [InlineData(true)]    // the game is paused
    [InlineData(false)]   // nothing to sample
    public Task TheMovementPrompt_GoesWhenTheSampleDoesNotStart(bool paused) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, _) => Task.FromResult(
            paused ? Timeout
            : cmd == "callMethod" ? "{\"error\":\"method_not_found\"}"
            : "{\"count\":0,\"assemblies\":[]}"));
        var vm = new TeleportViewModel(game.Adapter, _logger);

        await vm.DetectByMovementCommand.ExecuteAsync(null);

        Assert.Empty(vm.MovementStatus);
        Assert.Contains(paused ? "aborted" : "no transforms", vm.StatusMessage);
    });

    [Theory]
    [InlineData(1, "Hero", "High", "best guess is on top")]
    [InlineData(3, "Hero", "Medium", "Detect by movement")]
    [InlineData(3, "CameraRig", "Low", "Low confidence")]
    public Task AutoDetect_IsSureOfAClass_OnlyWithOneInstance(
        int instances, string objectName, string confidence, string status) => UiThread.Run(async () =>
    {
        string[] found = Enumerable.Range(1, instances).Select(i => $"\"0x{i}000\"").ToArray();
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, args) => Task.FromResult(cmd switch
        {
            "getAssemblies" => "{\"count\":1,\"assemblies\":[{\"name\":\"Assembly-CSharp\"}]}",
            "getClasses"    => "{\"assembly\":\"Assembly-CSharp\",\"count\":1,\"classes\":[{\"namespace\":\"Game\",\"name\":\"UnitActor\"}]}",
            "findInstances" => $"{{\"count\":{instances},\"limit\":5,\"matches\":[{string.Join(",", found)}]}}",
            _ => Method(args) switch
            {
                "get_transform"  => Returns($"\"{args.GetProperty("instance").GetString()}\""),
                "get_gameObject" => Returns("\"0x7000\""),
                "get_name"       => Returns($"\"{objectName}\""),
                "get_position"   => Position,
                _                => "{\"error\":\"method_not_found\"}",
            },
        }));
        var vm = new TeleportViewModel(game.Adapter, _logger);

        await vm.AutoDetectCommand.ExecuteAsync(null);

        Assert.NotEmpty(vm.AutoDetectCandidates);
        Assert.All(vm.AutoDetectCandidates, c => Assert.Equal(confidence, c.Confidence));
        Assert.Contains(status, vm.StatusMessage);
    });
}
