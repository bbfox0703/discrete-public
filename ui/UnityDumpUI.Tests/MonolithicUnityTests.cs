// MonolithicUnityTests.cs — a game whose engine is one UnityEngine.dll (Unity 2017.1 and
// older). The fake answers by assembly name, with the texts the DLL uses, so a caller that
// names a module of the split engine gets what it would get from the real game.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class MonolithicUnityTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "MonolithicUnityTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public MonolithicUnityTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static readonly string[] Images = { "mscorlib", "UnityEngine", "Assembly-CSharp" };

    private static Task<CommandPipe> StartGame() =>
        CommandPipe.StartAsync((cmd, args) => Task.FromResult(Answer(cmd, args)));

    private static string Answer(string cmd, JsonElement args)
    {
        if (cmd == "walkArray")
            return """{"address":"0x5000","length":1,"limit":1,"count":1,"is_pointer":true,"elements":[{"index":0,"ptr":"0x1300"}]}""";

        string assembly = args.GetProperty("assembly").GetString()!;
        if (!Images.Contains(assembly)) return $"{{\"error\":\"assembly not found: {assembly}\"}}";
        if (cmd != "callMethod") return """{"fields":[]}""";

        switch (args.GetProperty("method").GetString())
        {
            case "GetType":
                string fqn = args.GetProperty("args")[0].GetProperty("value").GetString()!;
                return Ref(fqn.EndsWith(", UnityEngine", StringComparison.Ordinal) ? "0x0000000000000100" : NullRef);
            case "get_main":           return Ref("0x1000");
            case "get_transform":      return Ref(args.GetProperty("instance").GetString() == "0x1000" ? "0x1100" : "0x2000");
            case "get_parent":         return Ref(args.GetProperty("instance").GetString() == "0x1100" ? "0x1200" : NullRef);
            case "get_gameObject":     return Ref("0x1300");
            case "FindObjectsByType":  return Ref("0x5000");
            case "get_name":           return Result("\"Hero\"");
            case "get_timeScale":      return Result("0.5");
            case "get_position" or "get_eulerAngles" or "get_gravity":
                return $"{{\"ok\":true,\"returnValue\":null,\"returnStructBytes\":\"{CallArgFactory.Vector3(1f, 2f, 3f).Bytes}\",\"returnStructSize\":12}}";
            default:                   return Result("null");
        }
    }

    private const string NullRef = "0x0000000000000000";
    private static string Ref(string address) => Result($"\"{address}\"");
    private static string Result(string value) => $"{{\"ok\":true,\"returnValue\":{value}}}";

    /// <summary>The assemblies the calls of <paramref name="method"/> named, in order.</summary>
    private static string[] AssembliesOf(CommandPipe game, string method) =>
        game.Seen.Where(r => r.Cmd == "callMethod" && r.Args.GetProperty("method").GetString() == method)
                 .Select(r => r.Args.GetProperty("assembly").GetString()!).ToArray();

    [Fact]
    public async Task Teleport_ResolvesReadsAndWrites()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CommandPipe game = await StartGame();
        var svc = new TeleportService(game.Adapter);

        (string? transform, string? error) = await svc.ResolveTransformAsync("0x3000", targetIsGameObject: false, ct);
        TeleportPose pose = await svc.ReadPoseAsync("0x2000", ct);
        (bool ok, string? writeError) = await svc.WritePoseAsync("0x2000", 1, 2, 3, euler: null, ct: ct);

        Assert.Null(error);
        Assert.Equal("0x2000", transform);
        Assert.True(pose.Ok, pose.Error);
        Assert.Equal((1.0, 2.0, 3.0), (pose.X, pose.Y, pose.Z));
        Assert.True(ok, writeError);
        Assert.Equal(new[] { "UnityEngine.CoreModule", "UnityEngine" }, AssembliesOf(game, "set_position"));
    }

    [Fact]
    public async Task Teleport_SwitchesTheCharacterControllerOffAndOn()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CommandPipe game = await StartGame();
        var driver = new MovementDriver { Kind = MovementDriverKind.CharacterController, ComponentAddress = "0xCC00" };

        (bool ok, string? error) = await new TeleportService(game.Adapter)
            .WritePoseAsync("0x2000", 1, 2, 3, euler: null, driver, ct);

        Assert.True(ok, error);
        // The driver is off before the write and on again after it, in the assembly that has it.
        var done = game.Seen.Where(r => r.Args.GetProperty("assembly").GetString() == "UnityEngine").ToArray();
        Assert.Equal(new[] { "set_enabled", "set_position", "set_enabled" },
                     done.Select(r => r.Args.GetProperty("method").GetString()));
        Assert.False(done[0].Args.GetProperty("args")[0].GetProperty("value").GetBoolean());
        Assert.True(done[2].Args.GetProperty("args")[0].GetProperty("value").GetBoolean());
    }

    [Fact]
    public async Task Tweaks_ReachTimeAndPhysics()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CommandPipe game = await StartGame();
        var svc = new GameTweaksService(game.Adapter);

        Assert.Equal((true, null), await svc.SetTimeScaleAsync(0.5f, ct));
        Assert.Equal(0.5f, await svc.GetTimeScaleAsync(ct));
        Assert.Equal((true, null), await svc.SetGravityAsync(1f, 2f, 3f, ct));
        Assert.Equal((1f, 2f, 3f), await svc.GetGravityAsync(ct));
        Assert.Equal(new[] { "UnityEngine.PhysicsModule", "UnityEngine" }, AssembliesOf(game, "set_gravity"));
    }

    [Fact]
    public async Task PlayerDetection_FindsTheCandidate_AndAsksForTheModuleOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CommandPipe game = await StartGame();
        var cameraOnly = new PlayerLocateOptions
        {
            EnableCameraChain = true, EnableTagLookup = false, EnableCharacterController = false,
            EnableWellKnownNames = false, EnableUserClassScan = false,
        };

        PlayerLocateResult r = await new PlayerLocator(game.Adapter).LocateAsync(cameraOnly, ct);

        Assert.True(r.Ok, r.Error);
        PlayerCandidate candidate = Assert.Single(r.Candidates);
        Assert.Equal("0x1200", candidate.TransformAddress);
        Assert.Equal("Hero", candidate.Name);
        Assert.Single(game.Seen, s => s.Args.GetProperty("assembly").GetString() == "UnityEngine.CoreModule");
    }

    [Fact]
    public Task Scene_OpensTheGameObjectInTheInspector() => UiThread.Run(async () =>
    {
        await using CommandPipe game = await StartGame();
        var scene = new SceneExplorerViewModel(new SceneEnumerator(game.Adapter, _logger), _logger)
        {
            RunInBackgroundEnabled = true,   // no focus check before the search
            Limit = 1,
        };
        var inspector = new LiveInspectionViewModel(game.Adapter, _logger);
        scene.NavigateToInspectorRequested += (address, assembly) =>
            MainWindowViewModel.InspectGameObject(inspector, address, assembly);

        await scene.SearchCommand.ExecuteAsync(null);
        SceneNode hero = Assert.Single(scene.Roots);
        scene.NavigateToInspector(hero);
        await UiThread.Until(() => game.Seen.Any(r => r.Cmd == "walkInstance"), "the walk reached the game");

        JsonElement walk = game.Seen.First(r => r.Cmd == "walkInstance").Args;
        Assert.Equal("0x1300", walk.GetProperty("address").GetString());
        Assert.Equal("UnityEngine", walk.GetProperty("assembly").GetString());
        Assert.Equal("GameObject", walk.GetProperty("name").GetString());
        await inspector.DisposeAsync().ConfigureAwait(true);
    });

    // A split engine without the physics module, and one UnityEngine.dll without the class.
    [Theory]
    [InlineData("assembly not found: UnityEngine", "assembly not found: UnityEngine.PhysicsModule")]
    [InlineData("class not found: UnityEngine.Physics", "class not found: UnityEngine.Physics")]
    public async Task WhenNoAssemblyHasTheClass_TheErrorNamesTheReason(string fromTheSingleDll, string reported)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CommandPipe game = await CommandPipe.StartAsync((_, args) =>
        {
            string assembly = args.GetProperty("assembly").GetString()!;
            string error = assembly == "UnityEngine" ? fromTheSingleDll : $"assembly not found: {assembly}";
            return Task.FromResult($"{{\"error\":\"{error}\"}}");
        });

        (bool ok, string? error) = await new GameTweaksService(game.Adapter).SetGravityAsync(0f, 0f, 0f, ct);
        (bool wrote, string? writeError) = await new TeleportService(game.Adapter)
            .WritePoseAsync("0x2000", 1, 2, 3, euler: null, ct: ct);

        Assert.False(ok);
        Assert.Equal(reported, error);
        Assert.False(wrote);
        Assert.Contains(reported.Replace("PhysicsModule", "CoreModule"), writeError);
    }

    // A class that was found, and then failed, is not looked for anywhere else.
    [Theory]
    [InlineData("assembly not found: UnityEngine.CoreModule", true)]
    [InlineData("class not found: UnityEngine.Component", true)]
    [InlineData("method_not_found", false)]
    [InlineData("main-thread queue drain timeout", false)]
    [InlineData("mono runtime not resolved", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsNotHere_IsAMissingAssemblyOrClass(string? error, bool expected) =>
        Assert.Equal(expected, EngineAssemblies.IsNotHere(error));

    // The two texts below are what the callers above tell a missing assembly by.
    [Fact]
    public void TheDllStillSaysItThisWay()
    {
        string source = File.ReadAllText(Path.Combine(RepoRoot(), "dll", "src", "shared", "ExportAPI.cpp"));
        MatchCollection resolvers = Regex.Matches(source,
            @"auto resolveClassFromArgs = .*?errOut = ""assembly not found: "" \+ assemblyName; return nullptr;" +
            @".*?errOut = ""class not found: "" \+ ns \+ ""\."" \+ name; return nullptr;",
            RegexOptions.Singleline);
        Assert.Equal(2, resolvers.Count);   // Mono and IL2CPP
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "dll", "src", "shared", "ExportAPI.cpp"))) return d.FullName;
        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
