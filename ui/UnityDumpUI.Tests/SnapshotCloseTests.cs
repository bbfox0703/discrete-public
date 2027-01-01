// SnapshotCloseTests — the program closes while a snapshot capture runs: what becomes of the
// capture, its row in the DB and the session in the DLL. The gate is wired as MainWindow does it.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class SnapshotCloseTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "SnapshotCloseTests_" + Guid.NewGuid().ToString("N"));

    public SnapshotCloseTests()
    {
        SQLitePCL.Batteries_V2.Init();
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A game with two chunks. It answers the command <see cref="Held"/> when
    /// <see cref="Release"/> is set.</summary>
    private sealed class Game
    {
        public string Held = "";
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CommandPipe Pipe = null!;

        public static async Task<Game> StartAsync(string held)
        {
            var game = new Game { Held = held };
            game.Pipe = await CommandPipe.StartAsync(game.AnswerAsync);
            return game;
        }

        private async Task<string> AnswerAsync(string cmd, JsonElement args)
        {
            int cursor = cmd == "snapshotChunk" ? args.GetProperty("cursor").GetInt32() : 0;
            if (Held == cmd || Held == $"{cmd} {cursor}") await Release.Task.ConfigureAwait(false);
            return cmd switch
            {
                "snapshotBegin" => "{\"ok\":true,\"snapshotId\":\"snap-1\",\"capturedAt\":\"2026-05-29T12:00:00Z\","
                    + "\"gameBuildId\":\"b1\",\"gameSessionId\":\"s1\",\"totalClasses\":50,\"totalInstances\":0,\"plan\":[]}",
                "snapshotChunk" => $"{{\"ok\":true,\"snapshotId\":\"snap-1\",\"cursor\":{cursor},\"nextCursor\":{cursor + 25},"
                    + $"\"done\":{(cursor > 0 ? "true" : "false")},\"classes\":[{{\"assembly\":\"Assembly-CSharp\",\"namespace\":\"Game\","
                    + $"\"name\":\"C{cursor}\",\"instances\":[]}}]}}",
                _ => "{\"ok\":true,\"snapshotId\":\"snap-1\",\"dropped\":true}",
            };
        }

        public int Count(string cmd) => Pipe.Seen.Count(s => s.Cmd == cmd);
        public bool IsAsked() => Count(Held.Split(' ')[0]) > (Held.EndsWith(" 25", StringComparison.Ordinal) ? 1 : 0);
    }

    /// <summary>What MainWindow puts around the gate; <see cref="Ask"/> is the dialog.</summary>
    private sealed class Window
    {
        public Func<Task<bool>> Ask = () => throw new InvalidOperationException("not expected to ask");
        public bool Closed, CapturingAtTheEnd;
        public Exception? Reported;
        private readonly SnapshotViewModel _vm;
        private readonly UnsavedCloseGate _gate;

        public Window(SnapshotViewModel vm)
        {
            _vm = vm;
            _gate = new UnsavedCloseGate(
                () => vm.GetUnsavedDirtySnapshots().Count > 0, () => Ask(),
                () => vm.IsCapturing, vm.StopCaptureForCloseAsync, Close, ex => Reported = ex);
        }

        public void Close()
        {
            if (_gate.OnClosing()) return;
            CapturingAtTheEnd = _vm.IsCapturing;
            Closed = true;
        }
    }

    private async Task<SnapshotViewModel> BuildVmAsync(Game game, bool autoSave, int closeWaitMs = 30_000)
    {
        var logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        var vm = new SnapshotViewModel(game.Pipe.Adapter, logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), logger),
            new UserSettings
            {
                SnapshotDbDirectory     = Path.Combine(_tempDir, "snapshots"),
                AutoSaveSnapshots       = autoSave,
                AutoPruneThresholdBytes = 0,
            })
        { CloseWait = TimeSpan.FromMilliseconds(closeWaitMs) };
        await vm.OnGameDbContextAsync("b1", "Game.exe", Ct);
        return vm;
    }

    private static SnapshotEnvelope Unsaved() => new()
    {
        ServerId = "old", Label = "old", CapturedAt = DateTime.Now, CapturedAtUtc = "2026-05-29T10:00:00Z",
        GameBuildId = "b1", GameSessionId = "s1", Classes = new(), ClassesLoaded = true, IsDirty = true,
    };

    /// <summary>Rows, the hidden one of an unfinished capture included.</summary>
    private static long Rows(SnapshotViewModel vm)
    {
        using var c = new SqliteConnection($"Data Source={vm.Store!.DatabasePath};Mode=ReadOnly;Pooling=False");
        c.Open();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM snapshots;";
        return (long)cmd.ExecuteScalar()!;
    }

    private static Task StartCapture(SnapshotViewModel vm) => vm.TakeSnapshotCommand.ExecuteAsync(null);

    [Theory]
    [InlineData("snapshotBegin", true, 0)]
    [InlineData("snapshotChunk 25", true, 1)]
    [InlineData("snapshotChunk 25", false, 0)]
    [InlineData("snapshotEnd", true, 1)]
    [InlineData("snapshotEnd", false, 0)]   // everything has arrived, and nothing is in the list yet
    public Task Close_CancelsTheCapture_AndKeepsNothingOfIt(string at, bool autoSave, int rowsBefore) => UiThread.Run(async () =>
    {
        Game game = await Game.StartAsync(at);
        await using CommandPipe _ = game.Pipe;
        SnapshotViewModel vm = await BuildVmAsync(game, autoSave);
        var window = new Window(vm);
        Task capture = StartCapture(vm);
        await UiThread.Until(game.IsAsked, $"{at} is asked");
        Assert.Equal(rowsBefore, Rows(vm));

        window.Close();
        await UiThread.Until(() => vm.StatusMessage == "Cancelling…", "the capture is cancelled");
        window.Close();   // a second click
        Assert.False(window.Closed);
        game.Release.SetResult();
        await UiThread.Until(() => window.Closed, "the window closes");

        Assert.True(capture.IsCompleted);
        Assert.False(window.CapturingAtTheEnd);
        Assert.Equal(1, game.Count("snapshotEnd"));
        Assert.Empty(vm.Snapshots);
        Assert.Equal(0, Rows(vm));
        Assert.Null(window.Reported);
    });

    [Theory]
    [InlineData("snapshotBegin", false)]
    [InlineData("snapshotChunk 25", false)]
    [InlineData("snapshotEnd", false)]
    [InlineData("snapshotChunk 25", true)]
    public Task Close_DoesNotWaitForAGameThatDoesNotAnswer(string at, bool gameExits) => UiThread.Run(async () =>
    {
        Game game = await Game.StartAsync(at);
        await using CommandPipe _ = game.Pipe;
        SnapshotViewModel vm = await BuildVmAsync(game, autoSave: true, closeWaitMs: gameExits ? 30_000 : 300);
        var window = new Window(vm);
        Task capture = StartCapture(vm);
        await UiThread.Until(game.IsAsked, $"{at} is asked");

        window.Close();
        if (gameExits) game.Pipe.Exit();
        var waited = Stopwatch.StartNew();
        await UiThread.Until(() => window.Closed, "the window closes");

        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5), $"{waited.Elapsed}");
        Assert.True(capture.IsCompleted);
        Assert.False(window.CapturingAtTheEnd);
        Assert.Empty(vm.Snapshots);
        Assert.Equal(0, Rows(vm));
    });

    [Fact]
    public Task CancelDuringTheBegin_DoesNotWaitForeverForTheEndOfTheSession() => UiThread.Run(async () =>
    {
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CommandPipe pipe = await CommandPipe.StartAsync(async (cmd, _) =>
        {
            await (cmd == "snapshotBegin" ? begin : never).Task.ConfigureAwait(false);
            return "{\"ok\":true,\"snapshotId\":\"snap-1\",\"capturedAt\":\"2026-05-29T12:00:00Z\","
                 + "\"gameBuildId\":\"b1\",\"gameSessionId\":\"s1\",\"totalClasses\":1,\"totalInstances\":0,\"plan\":[]}";
        });
        pipe.Adapter.EndSessionWait = TimeSpan.FromMilliseconds(200);
        using var cancel = new CancellationTokenSource();
        Task asked = pipe.Adapter.SnapshotBeginAsync(ct: cancel.Token);
        await UiThread.Until(() => pipe.Seen.Any(s => s.Cmd == "snapshotBegin"), "the begin is asked");
        cancel.Cancel();
        begin.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Contains(pipe.Seen, s => s.Cmd == "snapshotEnd");
        never.SetResult();
    });

    [Fact]
    public Task Cancel_LetsTheCaptureFinish_AndItIsUnsavedToo() => UiThread.Run(async () =>
    {
        Game game = await Game.StartAsync("snapshotChunk 25");
        await using CommandPipe _ = game.Pipe;
        SnapshotViewModel vm = await BuildVmAsync(game, autoSave: false);
        vm.Snapshots.Add(Unsaved());
        var answer = new TaskCompletionSource<bool>();
        int asked = 0;
        var window = new Window(vm) { Ask = () => { asked++; return answer.Task; } };
        Task capture = StartCapture(vm);
        await UiThread.Until(game.IsAsked, "the capture runs");
        // The dialog looks for new ones when this changes.
        int unsavedAtTheEnd = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsCapturing)) unsavedAtTheEnd = vm.GetUnsavedDirtySnapshots().Count;
        };

        window.Close();
        await UiThread.Until(() => asked == 1, "the question is asked");
        Assert.True(vm.IsCapturing);
        game.Release.SetResult();
        await capture;
        Assert.Equal(2, unsavedAtTheEnd);

        answer.SetResult(false);
        await Task.Delay(50, Ct);
        Assert.False(window.Closed);
        Assert.Equal(2, vm.GetUnsavedDirtySnapshots().Count);
        Assert.StartsWith("Snapshot #2", vm.StatusMessage);
    });

    [Fact]
    public Task Save_KeepsWhatWasListed_AndCancelsTheCapture() => UiThread.Run(async () =>
    {
        Game game = await Game.StartAsync("snapshotChunk 25");
        await using CommandPipe _ = game.Pipe;
        SnapshotViewModel vm = await BuildVmAsync(game, autoSave: false);
        vm.Snapshots.Add(Unsaved());
        bool capturingAfterTheSave = false;
        var window = new Window(vm)
        {
            Ask = async () =>
            {
                string? problem = await vm.SaveAllUnsavedAsync();
                capturingAfterTheSave = vm.IsCapturing;
                return problem is null;
            },
        };
        Task capture = StartCapture(vm);
        await UiThread.Until(game.IsAsked, "the capture runs");

        window.Close();
        await UiThread.Until(() => vm.StatusMessage == "Cancelling…", "the capture is cancelled");
        game.Release.SetResult();
        await UiThread.Until(() => window.Closed, "the window closes");

        Assert.True(capturingAfterTheSave);
        Assert.True(capture.IsCompleted);
        Assert.Equal("old", Assert.Single(vm.Snapshots).Label);
        Assert.Equal("old", Assert.Single(await vm.Store!.ListSnapshotsAsync(Ct)).Label);
        Assert.Equal(1, game.Count("snapshotEnd"));
    });
}
