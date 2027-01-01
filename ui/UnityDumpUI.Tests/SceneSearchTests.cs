// SceneSearchTests.cs — a scene search whose game stops answering while the names are read.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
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
