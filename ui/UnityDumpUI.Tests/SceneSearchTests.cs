// SceneSearchTests.cs — a scene search whose game stops answering while the names are read,
// and one that the user cancels.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class SceneSearchTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "SceneSearchTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public SceneSearchTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private const string DrainTimeout =
        "{\"ok\":false,\"error\":\"main-thread queue drain timeout\",\"dispatch\":{\"main_thread\":true,\"timed_out\":true}}";

    /// <summary>Search a scene of five objects; <paramref name="third"/> answers for the third
    /// name, and the others are called Player1 to Player5.</summary>
    private Task Search(string third, string pattern, Action<SceneExplorerViewModel, int> check) => UiThread.Run(async () =>
    {
        int names = 0;
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, args) =>
        {
            if (cmd == "walkArray")
                return Task.FromResult("{\"length\":5,\"count\":5,\"elements\":["
                    + string.Join(",", Enumerable.Range(1, 5).Select(i => $"{{\"index\":{i - 1},\"ptr\":\"0x{i}000\"}}")) + "]}");
            if (args.GetProperty("method").GetString() != "get_name")
                return Task.FromResult("{\"ok\":true,\"returnValue\":\"0x9000\"}");
            return Task.FromResult(++names == 3 ? third : $"{{\"ok\":true,\"returnValue\":\"Player{names}\"}}");
        });
        var scene = new SceneExplorerViewModel(new SceneEnumerator(game.Adapter, _logger), _logger)
        {
            RunInBackgroundEnabled = true,   // no focus check before the search
            Pattern = pattern,
        };

        await scene.SearchCommand.ExecuteAsync(null);

        check(scene, names);
        Assert.False(scene.IsBusy);
    });

    [Theory]
    [InlineData("")]
    [InlineData("player")]
    public Task ADrainTimeout_StopsTheSearch_AndSaysTheListIsPartial(string pattern) =>
        Search(DrainTimeout, pattern, (scene, names) =>
        {
            Assert.Equal(3, names);
            Assert.Equal(new[] { "Player1", "Player2" }, scene.Roots.Select(r => r.Name));
            Assert.StartsWith("Partial: 2 ", scene.StatusMessage);
            Assert.Contains("3 not read", scene.StatusMessage);
            Assert.Contains("after 2 of 5 names", scene.ErrorMessage);
            Assert.Contains("main-thread queue drain timeout", scene.ErrorMessage);
            Assert.Contains("focusing the game window", scene.ErrorMessage);
        });

    [Fact]
    public Task AnotherRefusal_StopsTheSearch_WithoutTheFocusHint() =>
        Search("{\"ok\":false,\"error\":\"dispatcher not initialized\"}", "", (scene, names) =>
        {
            Assert.Equal(3, names);
            Assert.Contains("dispatcher not initialized", scene.ErrorMessage);
            Assert.DoesNotContain("focus", scene.ErrorMessage);
        });

    // ─── Cancel ────────────────────────────────────────────────────────

    /// <summary>A game with five objects that holds its answer to the first call of
    /// <paramref name="held"/> after <paramref name="free"/> free ones, until the test completes it.</summary>
    private Task WithHeldGame(string held, int free,
        Func<SceneExplorerViewModel, CommandPipe, TaskCompletionSource<string>, Task> body) => UiThread.Run(async () =>
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, names = 0;
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, args) =>
        {
            string what = cmd == "callMethod" ? args.GetProperty("method").GetString()! : cmd;
            if (what == held && calls++ == free) return answer.Task;
            return Task.FromResult(what switch
            {
                "walkArray" => "{\"length\":5,\"count\":5,\"elements\":["
                    + string.Join(",", Enumerable.Range(1, 5).Select(i => $"{{\"index\":{i - 1},\"ptr\":\"0x{i}000\"}}")) + "]}",
                "get_name" => $"{{\"ok\":true,\"returnValue\":\"Player{++names}\"}}",
                _          => "{\"ok\":true,\"returnValue\":\"0x9000\"}",
            });
        });
        var scene = new SceneExplorerViewModel(new SceneEnumerator(game.Adapter, _logger), _logger)
        {
            RunInBackgroundEnabled = held != "set_runInBackground",
        };
        Assert.False(scene.CancelCommand.CanExecute(null));
        await body(scene, game, answer);
    });

    private static int Asked(CommandPipe game, string method) => game.Seen.Count(
        r => r.Cmd == "callMethod" && r.Args.GetProperty("method").GetString() == method);

    [Theory]
    [InlineData("", "Search cancelled: 2 GameObject(s) shown, 3 not read.")]
    [InlineData("player2", "Search cancelled: 1 match(es) for \"player2\" in the 2 name(s) read, 3 not read.")]
    public Task Cancel_KeepsWhatWasFound_AndTheNextSearchCanStartAtOnce(string pattern, string status) =>
        WithHeldGame("get_name", 2, async (scene, game, answer) =>
        {
            scene.Pattern = pattern;
            Task search = scene.SearchCommand.ExecuteAsync(null);
            await UiThread.Until(() => Asked(game, "get_name") == 3, "the third name is asked for");
            int found = scene.Roots.Count;
            Assert.True(scene.CancelCommand.CanExecute(null));

            scene.CancelCommand.Execute(null);
            await UiThread.Until(() => !scene.IsBusy, "the tab is free while the game still holds the call");
            await search;
            Assert.Equal(status, scene.StatusMessage);
            Assert.Null(scene.ErrorMessage);
            Assert.True(found > 0);
            Assert.Equal(found, scene.Roots.Count);
            Assert.False(scene.CancelCommand.CanExecute(null));
            Assert.True(scene.SearchCommand.CanExecute(null));

            scene.Pattern = "";
            Task again = scene.SearchCommand.ExecuteAsync(null);
            Assert.True(scene.CancelCommand.CanExecute(null));
            answer.SetResult("{\"ok\":true,\"returnValue\":\"Late\"}");
            await again;
            Assert.Equal(5, scene.Roots.Count);
            Assert.DoesNotContain(scene.Roots, r => r.Name == "Late");
            Assert.StartsWith("5 GameObject(s) shown of 5", scene.StatusMessage);
            Assert.Equal(3 + 5, Asked(game, "get_name"));   // none of the cancelled search's other names
        });

    [Fact]
    public Task Cancel_WhileTheObjectsAreListed_FindsNothing() =>
        WithHeldGame("FindObjectsByType", 0, async (scene, game, _) =>
        {
            Task search = scene.SearchCommand.ExecuteAsync(null);
            await UiThread.Until(() => Asked(game, "FindObjectsByType") == 1, "the list is asked for");
            scene.CancelCommand.Execute(null);
            await UiThread.Until(() => !scene.IsBusy, "the tab is free");
            await search;
            Assert.Equal("Search cancelled.", scene.StatusMessage);
            Assert.Empty(scene.Roots);
        });

    [Fact]
    public Task Cancel_EndsTheCountdown_BeforeTheGameIsAsked() =>
        WithHeldGame("", 0, async (scene, game, _) =>
        {
            scene.RunInBackgroundEnabled = false;
            scene.FocusDelaySeconds = 10;
            foreach (var command in new[] { scene.SearchCommand, scene.EnableRunInBackgroundCommand })
            {
                Task run = command.ExecuteAsync(null);
                Assert.True(scene.CancelCommand.CanExecute(null));
                scene.CancelCommand.Execute(null);
                await UiThread.Until(() => !scene.IsBusy, "the countdown ends");
                await run;
                Assert.Contains("cancelled.", scene.StatusMessage);
            }
            Assert.Empty(game.Seen);
        });

    [Fact]
    public Task Cancel_OfTheEnableStep_LeavesItToBeTriedAgain() =>
        WithHeldGame("set_runInBackground", 0, async (scene, game, answer) =>
        {
            Task enable = scene.EnableRunInBackgroundCommand.ExecuteAsync(null);
            await UiThread.Until(() => Asked(game, "set_runInBackground") == 1, "the setter is called");
            scene.CancelCommand.Execute(null);
            await UiThread.Until(() => !scene.IsBusy, "the tab is free");
            await enable;
            Assert.StartsWith("Cancelled. If the game already had the request", scene.StatusMessage);
            Assert.False(scene.RunInBackgroundEnabled);

            answer.SetResult("{\"ok\":true}");
            await scene.EnableRunInBackgroundCommand.ExecuteAsync(null);
            Assert.True(scene.RunInBackgroundEnabled);
        });

    [Fact]
    public void TheCancelButton_StandsOnTheTab_WhileSomethingRuns()
    {
        XDocument window = XDocument.Load(Path.Combine(
            TestRepo.Root(), "ui", "UnityDumpUI", "Views", "MainWindow.axaml"));
        XElement cancel = Assert.Single(window.Descendants(),
            e => (string?)e.Attribute("Command") == "{Binding Scene.CancelCommand}");
        Assert.Equal("{Binding Scene.IsBusy}", (string?)cancel.Attribute("IsVisible"));
        Assert.Contains(cancel.Parent!.Elements(),
            e => (string?)e.Attribute("Command") == "{Binding Scene.SearchCommand}");
    }

    // The tab of the next game does not report the search of the last one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // the answer is here, and the search has not gone on with it yet
    public Task AReset_IsNotShownAsACancel(bool answered) =>
        WithHeldGame("get_name", 2, async (scene, game, answer) =>
        {
            string idle = scene.StatusMessage;
            Task search = scene.SearchCommand.ExecuteAsync(null);
            await UiThread.Until(() => Asked(game, "get_name") == 3, "the third name is asked for");
            if (answered)
            {
                answer.SetResult("{\"ok\":true,\"returnValue\":\"Late\"}");
                System.Threading.Thread.Sleep(200);   // holds the message loop
            }
            scene.ResetForNewConnection();
            await UiThread.Until(() => !scene.IsBusy, "the search ends");
            await search;
            Assert.Equal(idle, scene.StatusMessage);
            Assert.Empty(scene.Roots);
        });

    // Destroyed, and collected since it was listed.
    [Theory]
    [InlineData("{\"ok\":false,\"returnValue\":null,\"exception\":\"MissingReferenceException: destroyed\"}")]
    [InlineData("{\"ok\":false,\"error\":\"instance_not_an_object\"}")]
    [InlineData("{\"ok\":false,\"error\":\"instance_class_mismatch\"}")]
    public Task AnObjectThatIsGone_IsSkipped_AndTheSearchGoesOn(string gone) =>
        Search(gone, "player", (scene, names) =>
        {
            Assert.Equal(5, names);
            Assert.Equal(4, scene.Roots.Count);
            Assert.Null(scene.ErrorMessage);
            Assert.StartsWith("4 match(es)", scene.StatusMessage);
        });
}
