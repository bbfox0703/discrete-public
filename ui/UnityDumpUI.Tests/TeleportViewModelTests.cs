// TeleportViewModelTests.cs — what the Teleport tab does when the game goes away during a
// command, and whose jump its Undo button takes back.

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

public sealed class TeleportViewModelTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "TeleportViewModelTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public TeleportViewModelTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private const string RpcError = "null,\"error\":{\"code\":-32603,\"message\":\"handler failed\"}";

    private static string Returns(string value) => $"{{\"ok\":true,\"returnValue\":{value}}}";

    private static string Position(float x, float y, float z) =>
        $"{{\"ok\":true,\"returnValue\":null,\"returnStructBytes\":\"{CallArgFactory.Vector3(x, y, z).Bytes}\",\"returnStructSize\":12}}";

    private static (IAsyncRelayCommand Command, object? Parameter) Find(TeleportViewModel vm, string name) => name switch
    {
        "speed"          => (vm.ApplyTimeScaleCommand, null),
        "speed reset"    => (vm.ResetTimeScaleCommand, null),
        "speed preset"   => (vm.ApplyTimeScalePresetCommand, "2"),
        "gravity"        => (vm.ApplyGravityCommand, null),
        "gravity reset"  => (vm.ResetGravityCommand, null),
        "gravity preset" => (vm.ApplyGravityPresetCommand, "0.5"),
        "auto-detect"    => (vm.AutoDetectCommand, null),
        "movement"       => (vm.DetectByMovementCommand, null),
        "set target"     => (vm.SetTargetCommand, null),
        "refresh"        => (vm.RefreshCommand, null),
        "forward"        => (vm.TeleportForwardCommand, null),
        "back"           => (vm.TeleportBackwardCommand, null),
        "coordinates"    => (vm.TeleportToCoordsCommand, null),
        "save"           => (vm.MarkerRows[0].SaveCommand, null),
        _                => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static string? StatusOf(TeleportViewModel vm, string name) =>
        name.StartsWith("speed", StringComparison.Ordinal) ? vm.TimeScaleStatus
        : name.StartsWith("gravity", StringComparison.Ordinal) ? vm.GravityStatus
        : vm.StatusMessage;

    [Theory]
    [InlineData("speed")]
    [InlineData("speed reset")]
    [InlineData("speed preset")]
    [InlineData("gravity")]
    [InlineData("gravity reset")]
    [InlineData("gravity preset")]
    public Task AnRpcError_IsReported_NotThrown(string name) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => Task.FromResult(RpcError));
        var vm = new TeleportViewModel(game.Adapter, _logger);

        (IAsyncRelayCommand command, object? parameter) = Find(vm, name);
        await command.ExecuteAsync(parameter);

        Assert.Contains("handler failed", StatusOf(vm, name));
    });

    [Theory]
    [InlineData("speed")]
    [InlineData("speed reset")]
    [InlineData("speed preset")]
    [InlineData("gravity")]
    [InlineData("gravity reset")]
    [InlineData("gravity preset")]
    [InlineData("auto-detect")]
    [InlineData("movement")]
    [InlineData("set target")]
    [InlineData("refresh")]
    [InlineData("forward")]
    [InlineData("back")]
    [InlineData("coordinates")]
    [InlineData("save")]
    public Task ADisconnectDuringTheCall_ReadsAsOne(string name) => UiThread.Run(async () =>
    {
        bool leave = false;
        CommandPipe? game = null;
        await using CommandPipe started = game = await CommandPipe.StartAsync((_, args) =>
            leave ? LeaveAsync(game!) : Task.FromResult(SceneAnswer(args)));
        var vm = new TeleportViewModel(game.Adapter, _logger)
        {
            TargetAddressInput = "0x1000", CoordinateInput = "1 2 3",
        };
        if (name is "refresh" or "forward" or "back" or "coordinates" or "save") await UseTarget(vm, "0xA000");
        leave = true;

        (IAsyncRelayCommand command, object? parameter) = Find(vm, name);
        await command.ExecuteAsync(parameter).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains("disconnected", StatusOf(vm, name));
        Assert.DoesNotContain("error", StatusOf(vm, name));
        Assert.DoesNotContain("Exception", StatusOf(vm, name));
    });

    /// <summary>The user disconnects while the game still owes this answer.</summary>
    private static Task<string> LeaveAsync(CommandPipe game)
    {
        _ = game.Client.DisconnectAsync();
        return new TaskCompletionSource<string>().Task;
    }

    private static async Task UseTarget(TeleportViewModel vm, string transform)
    {
        vm.TargetAddressInput = transform;
        await vm.SetTargetCommand.ExecuteAsync(null);
        Assert.True(vm.HasTarget, vm.StatusMessage);
    }

    [Fact]
    public Task ADisconnectDuringTheForegroundToggle_ReadsAsOne() => UiThread.Run(async () =>
    {
        CommandPipe? game = null;
        await using CommandPipe started = game = await CommandPipe.StartAsync((_, _) => LeaveAsync(game!));
        var vm = new TeleportViewModel(game.Adapter, _logger) { KeepForegroundEnabled = true };

        await UiThread.Until(() => vm.KeepForegroundStatus.Length > 0, "the toggle answers");

        Assert.Contains("disconnected", vm.KeepForegroundStatus);
    });

    // The write may have reached the game before the connection went, so a later read can
    // return our own value.
    [Fact]
    public Task Gravity_AfterAWriteWithoutAnAnswer_KeepsTheGamesOwnBase() => UiThread.Run(async () =>
    {
        CommandPipe? first = null;
        await using CommandPipe started = first = await CommandPipe.StartAsync((_, args) =>
            args.GetProperty("method").GetString() == "get_gravity"
                ? Task.FromResult(Position(0, -20, 0)) : LeaveAsync(first!));
        await using CommandPipe second = await CommandPipe.StartAsync((_, args) => Task.FromResult(
            args.GetProperty("method").GetString() == "get_gravity" ? Position(0, -10, 0) : Returns("null")));
        var vm = new TeleportViewModel(first.Adapter, _logger, () => 100) { GravityScaleInput = 0.5 };
        await vm.ApplyGravityCommand.ExecuteAsync(null);

        first.Adapter.ReplacePipe(second.Client);
        await vm.ResetGravityCommand.ExecuteAsync(null);

        (_, JsonElement sent) = Assert.Single(second.Seen);
        Assert.Equal(-20f, CallArgFactory.DecodeStructFloats(
            sent.GetProperty("args")[0].GetProperty("bytes").GetString(), 3)[1]);
        Assert.Contains("restored to base", vm.GravityStatus);
    });

    /// <summary>A scene where every object is its own Transform, and "0xDEAD" has none.</summary>
    private static string SceneAnswer(JsonElement args)
    {
        string method = args.GetProperty("method").GetString()!;
        string? self = args.TryGetProperty("instance", out JsonElement i) ? i.GetString() : null;
        return method switch
        {
            "get_transform" => self == "0xDEAD" ? "{\"error\":\"instance_not_an_object\"}" : Returns($"\"{self}\""),
            "get_position"  => Position(1, 2, 3),
            "get_forward"   => Position(0, 0, 1),
            "set_position"  => Returns("null"),
            _               => "{\"error\":\"method_not_found\"}",
        };
    }

    private static Task<CommandPipe> StartScene() =>
        CommandPipe.StartAsync((_, args) => Task.FromResult(SceneAnswer(args)));

    private static async Task<TeleportViewModel> JumpWithA(CommandPipe game, FileLogger logger)
    {
        var vm = new TeleportViewModel(game.Adapter, logger);
        await UseTarget(vm, "0xAAAA");
        await vm.MarkerRows[0].SaveCommand.ExecuteAsync(null);
        await vm.TeleportForwardCommand.ExecuteAsync(null);
        Assert.True(vm.HasUndo, vm.StatusMessage);
        return vm;
    }

    private static int Writes(CommandPipe game) =>
        game.Seen.Count(r => r.Args.GetProperty("method").GetString() == "set_position");

    [Fact]
    public Task Undo_IsGoneWithAnotherTarget_TheMarkersStay() => UiThread.Run(async () =>
    {
        await using CommandPipe game = await StartScene();
        TeleportViewModel vm = await JumpWithA(game, _logger);
        int writes = Writes(game);

        await UseTarget(vm, "0xBBBB");

        Assert.False(vm.HasUndo);
        Assert.True(vm.MarkerRows[0].HasMarker);
        await vm.UndoCommand.ExecuteAsync(null);   // the hotkey does not look at HasUndo
        Assert.Contains("nothing to undo", vm.StatusMessage);
        Assert.Equal(writes, Writes(game));
    });

    [Fact]
    public Task Undo_StaysWhenTheSameTargetIsSetAgain() => UiThread.Run(async () =>
    {
        await using CommandPipe game = await StartScene();
        TeleportViewModel vm = await JumpWithA(game, _logger);

        await UseTarget(vm, "0xAAAA");

        Assert.True(vm.HasUndo);
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.Equal("Undo: OK.", vm.StatusMessage);
    });

    [Fact]
    public Task Undo_IsGoneWhenTheTargetIsCleared() => UiThread.Run(async () =>
    {
        await using CommandPipe game = await StartScene();
        TeleportViewModel vm = await JumpWithA(game, _logger);

        vm.TargetAddressInput = "0xDEAD";
        await vm.SetTargetCommand.ExecuteAsync(null);
        Assert.False(vm.HasTarget);
        Assert.False(vm.HasUndo);

        vm = await JumpWithA(game, _logger);
        vm.ResetForNewConnection();
        Assert.False(vm.HasUndo);
        Assert.True(vm.MarkerRows[0].HasMarker);
    });
}
