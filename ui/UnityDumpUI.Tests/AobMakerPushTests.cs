// AobMakerPushTests.cs — where a push lands, whether CE is on the game, how old
// AOBMaker is, and what "Send to CE" makes of a CE XML table.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class AobMakerPushTests : IDisposable
{
    private const string Script = "[ENABLE]\n[DISABLE]\n";
    private const string Ok = "{\"type\":\"R\",\"success\":true}";
    private const string UnknownType = "{\"type\":\"Error\",\"success\":false,\"message\":\"Unknown type\"}";
    private const string NewPlugin = "{\"type\":\"GetRecordValuesResult\",\"success\":true,\"values\":[\"\"],\"statuses\":[\"missing\"]}";
    private const string OldPlugin = "{\"type\":\"GetRecordValuesResult\",\"success\":true,\"values\":[],\"statuses\":[]}";
    private const string AppProbeAnswer = "{\"type\":\"Error\",\"success\":false,\"message\":\"Unknown message type: X\"}";
    private const string Il2cppPattern =
        "{\"address\":\"0x7FF600001000\",\"pattern\":\"48 89 5C 24 08\",\"moduleName\":\"GameAssembly.dll\",\"moduleOffset\":\"0x1000\"}";

    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "AobMakerPushTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public AobMakerPushTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static uint Me => (uint)Environment.ProcessId;
    private static AobMakerBridge Bridge(RawPipeServer s, Func<string, bool>? pipeExists = null) =>
        new(logger: null, s.Name, Patient, RawPipeServer.PatientMs, pipeExists);

    private static AobMakerBridge.Timeouts Patient => new()
    {
        Short = RawPipeServer.PatientMs, Create = RawPipeServer.PatientMs,
        Activate = RawPipeServer.PatientMs, Attach = RawPipeServer.PatientMs,
    };

    private static AobMakerAppClient App(RawPipeServer s, int importTimeoutMs = RawPipeServer.PatientMs,
                                         Func<uint, Version?>? fileVersionOf = null) =>
        new(logger: null, s.Name, RawPipeServer.PatientMs, RawPipeServer.PatientMs, pipeExists: null,
            importTimeoutMs, RawPipeServer.PatientMs, fileVersionOf);
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;
    private static BackendAdapter Disconnected() => new(new PipeClient(pipeName: "tests-never-connect"));

    private static CePushGuard Guard(IAobMakerBridge? bridge, uint? game = 10, Func<uint, string?>? name = null) =>
        new(() => bridge, () => game, name ?? (pid => $"P{pid}"));

    // ---------- unique AOB ----------------------------------------------

    [Theory]
    [InlineData("GameAssembly.dll", 1, true, "")]
    [InlineData("gameassembly.DLL", 1, true, "")]
    [InlineData("GameAssembly.dll", 3, false, "3 times")]
    [InlineData("GameAssembly.dll", 0, false, "does not say how often")]
    [InlineData("Other.dll", 1, false, "is for Other.dll")]
    [InlineData(null, 1, false, "does not name the module")]
    public async Task Sync32_OnlyOneMatchInTheMethodsModule_IsVerifiedUnique(
        string? replyModule, int matches, bool unique, string reason)
    {
        string moduleMember = replyModule is null ? "" : $",\"module\":\"{replyModule}\"";
        await using var server = RawPipeServer.Replying(
            $"{{\"type\":\"GenerateAobResult\",\"success\":true,\"aob\":\"AA BB CC\",\"matchCount\":{matches}{moduleMember}}}");
        using var app = App(server);
        await app.CheckAvailabilityAsync(Ct);
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern }, Ct);
        var vm = new MethodOverloadsViewModel(pipe.Adapter, _logger, "A", "N", "Hero", "Hit", new FakeAobMakerBridge(),
            aobMakerApp: app);
        vm.Overloads.Add(new MethodOverloadRow(new MethodOverloadEntry
        {
            Name = "Hit", Address = "0x7FF600001000", Compiled = true, Signature = "()", HumanSuffix = "x",
        }) { IsSelected = true });
        string? copied = null;
        vm.CopyToClipboardAsync = t => { copied = t; return Task.FromResult(true); };

        await vm.CopyAobScriptCommand.ExecuteAsync(null);

        Assert.Equal(unique, copied!.Contains("verified unique", StringComparison.Ordinal));
        Assert.Equal(unique, copied.Contains("AA BB CC", StringComparison.Ordinal));
        if (unique) return;
        Assert.Contains("48 89 5C 24 08", copied);
        Assert.Contains(reason, vm.StatusMessage);
        Assert.Contains(reason, copied);
    }

    // ---------- how old is AOBMaker -------------------------------------

    [Theory]
    [InlineData(NewPlugin, AobMakerPluginBuild.V20260930OrLater)]
    [InlineData(OldPlugin, AobMakerPluginBuild.BeforeV20260930)]
    [InlineData(UnknownType, AobMakerPluginBuild.BeforeV20260813)]
    [InlineData(null, AobMakerPluginBuild.Unknown)]
    [InlineData("{\"type\":\"R\",\"success\":false,\"message\":\"busy\"}", AobMakerPluginBuild.Unknown)]
    public async Task Sync32_ThePluginsReply_TellsItsAge(string? reply, AobMakerPluginBuild expected)
    {
        await using var server = RawPipeServer.Replying(reply);
        using AobMakerBridge bridge = Bridge(server);

        Assert.Equal(expected, await bridge.DetectBuildAsync(Ct));

        // The space is what an old plugin trips over.
        Assert.Equal("{\"type\":\"GetRecordValues\",\"ids\": [2147483000]}", Assert.Single(server.Requests));
    }

    [Fact]
    public async Task Sync32_ANewPluginIsAskedOnce_AnOldOneAgain()
    {
        await using var server = RawPipeServer.Replying(OldPlugin, NewPlugin);
        using AobMakerBridge bridge = Bridge(server);
        var seen = new List<AobMakerPluginBuild>();
        bridge.PluginBuildChanged += (_, b) => seen.Add(b);

        for (int i = 0; i < 3; ++i) await bridge.DetectBuildAsync(Ct);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(new[] { AobMakerPluginBuild.BeforeV20260930, AobMakerPluginBuild.V20260930OrLater }, seen);
    }

    [Fact]
    public async Task Sync32_AnActivationNobodyReports_IsAnOldPlugin()
    {
        await using var server = RawPipeServer.Replying(Ok, Ok, "{\"type\":\"R\",\"success\":true,\"activated\":true}");
        using AobMakerBridge bridge = Bridge(server);

        await bridge.CreateAAScriptAsync("d", Script, ct: Ct);
        Assert.Equal(AobMakerPluginBuild.Unknown, bridge.PluginBuild);
        await bridge.CreateAAScriptAsync("d", Script, autoActivate: true, ct: Ct);
        Assert.Equal(AobMakerPluginBuild.BeforeV20260930, bridge.PluginBuild);
        await bridge.CreateAAScriptAsync("d", Script, autoActivate: true, ct: Ct);
        Assert.Equal(AobMakerPluginBuild.V20260930OrLater, bridge.PluginBuild);
    }

    [Fact]
    public async Task Sync32_APluginThatWentAway_IsNotRememberedAsOld()
    {
        var server = RawPipeServer.Replying(OldPlugin);
        using var bridge = new AobMakerBridge(null, server.Name, connectTimeoutMs: 100);
        await bridge.DetectBuildAsync(Ct);
        Assert.Equal(AobMakerPluginBuild.BeforeV20260930, bridge.PluginBuild);
        await server.DisposeAsync();

        await bridge.CheckAvailabilityAsync(Ct);

        Assert.Equal(AobMakerPluginBuild.Unknown, bridge.PluginBuild);
    }

    [Theory]
    [InlineData("{\"type\":\"GenerateAobResult\",\"message\":\"no\"}", AobMakerAppBuild.BeforeV20260930)]
    [InlineData("{\"type\":\"GenerateAobResult\",\"success\":false,\"message\":\"no\"}", AobMakerAppBuild.V20260930OrLater)]
    public async Task Sync32_AFailureWithoutASuccessMember_IsAnOldApp(string reply, AobMakerAppBuild expected)
    {
        await using var server = RawPipeServer.Replying(reply);
        using var app = App(server);

        Assert.False((await app.GenerateAobAsync("m.dll", "1000", ct: Ct)).Success);

        Assert.Equal(expected, app.Build);
    }

    [Fact]
    public void Sync32_TheHint_IsShownOncePerPart_AndNeverAgain()
    {
        string? stored = null;
        AobMakerUpdateHint Hint() => new(() => stored, v => stored = v);

        AobMakerUpdateHint first = Hint();
        first.OnPluginBuild(AobMakerPluginBuild.BeforeV20260930);
        Assert.Null(first.Text);   // the stored keys are not loaded yet
        first.Start();
        Assert.Contains("CE plugin is older than " + AobMakerResult.MinimumVersion, first.Text);
        first.DismissCommand.Execute(null);
        first.OnPluginBuild(AobMakerPluginBuild.Unknown);
        first.OnPluginBuild(AobMakerPluginBuild.BeforeV20260813);
        Assert.Null(first.Text);
        first.OnAppBuild(AobMakerAppBuild.BeforeV20260930);
        Assert.Contains("AOBMaker app is older", first.Text);

        AobMakerUpdateHint next = Hint();
        next.Start();
        next.OnPluginBuild(AobMakerPluginBuild.BeforeV20260930);
        next.OnAppBuild(AobMakerAppBuild.BeforeV20260930);
        Assert.Null(next.Text);

        stored = null;
        AobMakerUpdateHint current = Hint();
        current.Start();
        current.OnPluginBuild(AobMakerPluginBuild.V20260930OrLater);
        current.OnAppBuild(AobMakerAppBuild.V20260930OrLater);
        Assert.Null(current.Text);
        Assert.Null(stored);
    }

    // ---------- which process is CE on ----------------------------------

    [Fact]
    public async Task Sync33_TheAttachedProcess_IsRead_AnsiNameIncluded()
    {
        await using var server = new RawPipeServer((_, _) =>
            Task.FromResult<string?>("{\"type\":\"AttachedProcessResult\",\"success\":true,\"processId\":4242,\"processName\":\"Game.exe\"}"));
        using AobMakerBridge bridge = Bridge(server);

        Assert.Equal(new CeAttachedProcess(4242, "Game.exe"), await bridge.GetAttachedProcessAsync(Ct));
        Assert.Equal("{\"type\":\"GetAttachedProcess\"}", Assert.Single(server.Requests));
    }

    [Fact]
    public async Task Sync33_ANameThatIsNotUtf8_DoesNotHideTheProcessId()
    {
        // Big5 bytes, as the plugin copies them from the ANSI API.
        byte[] reply = "{\"type\":\"R\",\"success\":true,\"processId\":7,\"processName\":\""u8.ToArray()
            .Concat(new byte[] { 0xAC, 0xA1, 0xAB, 0x4C }).Concat(".exe\"}"u8.ToArray()).ToArray();
        string name = $"AobMakerTest_{Guid.NewGuid():N}";
        await using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        Task serve = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(Ct);
            byte[] prefix = new byte[4];
            await server.ReadExactlyAsync(prefix, Ct);
            await server.ReadExactlyAsync(new byte[BitConverter.ToUInt32(prefix)], Ct);
            await server.WriteAsync(BitConverter.GetBytes((uint)reply.Length), Ct);
            await server.WriteAsync(reply, Ct);
            server.WaitForPipeDrain();
        }, Ct);
        using var bridge = new AobMakerBridge(null, name, Patient, RawPipeServer.PatientMs);

        CeAttachedProcess? got = await bridge.GetAttachedProcessAsync(Ct);
        await serve.WaitAsync(TimeSpan.FromSeconds(30), Ct);   // a loaded machine fails here, and does not hang

        Assert.Equal(7u, got!.Value.ProcessId);
    }

    [Theory]
    [InlineData(UnknownType)]
    [InlineData(null)]
    [InlineData(Ok)]
    public async Task Sync33_APluginThatCannotSay_IsNoAnswer(string? reply)
    {
        await using var server = RawPipeServer.Replying(reply);
        using AobMakerBridge bridge = Bridge(server);
        Assert.Null(await bridge.GetAttachedProcessAsync(Ct));
    }

    [Fact]
    public async Task Sync33_TheQuestion_IsBounded_AndCostsNothingWithoutAPlugin()
    {
        Assert.True(new AobMakerBridge.Timeouts().Attach <= 2_000);

        using var absent = new AobMakerBridge(null, $"AobMakerTest_{Guid.NewGuid():N}", connectTimeoutMs: Timeout.Infinite);
        Assert.Null(await absent.GetAttachedProcessAsync(Ct).WaitAsync(TimeSpan.FromMinutes(1), Ct));

        await using var stuck = new RawPipeServer(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        using var bridge = new AobMakerBridge(null, stuck.Name, new AobMakerBridge.Timeouts { Attach = 100 });
        Assert.Null(await bridge.GetAttachedProcessAsync(Ct).WaitAsync(TimeSpan.FromMinutes(1), Ct));
    }

    [Fact]
    public async Task Sync33_TheQuestion_WaitsForTheRequestInFlight()
    {
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var server = new RawPipeServer(async (request, ct) =>
        {
            if (!request.Contains("CreateAAScript")) return "{\"type\":\"R\",\"success\":true,\"processId\":1}";
            reached.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Ok;
        });
        // A question that does not wait finds a pipe that has not answered yet, and looks whether it exists.
        bool looked = false;
        using AobMakerBridge bridge = Bridge(server, _ => looked = true);

        Task<AobMakerResult> push = bridge.CreateAAScriptAsync("d", Script, ct: Ct);
        await reached.Task.WaitAsync(Ct);
        Task<CeAttachedProcess?> question = bridge.GetAttachedProcessAsync(Ct);
        Assert.False(question.IsCompleted);
        release.SetResult();

        Assert.True((await push).Ok);
        Assert.Equal(1u, (await question)!.Value.ProcessId);
        Assert.False(looked);
    }

    [Fact]
    public async Task APipe_IsFound_WhileOthersClose()
    {
        int asked = 0;
        for (int round = 0; round < 40; ++round)
        {
            // They come before this test's pipe in the system's list.
            var others = Enumerable.Range(0, 60).Select(_ => new System.IO.Pipes.NamedPipeServerStream(
                $"AobMakerTest_{Guid.NewGuid():N}", System.IO.Pipes.PipeDirection.InOut, 1)).ToList();
            await using var server = RawPipeServer.Replying(Ok);
            Task closing = Task.Run(() => { foreach (var other in others) { other.Dispose(); Thread.SpinWait(3000); } }, Ct);
            do
            {
                ++asked;
                Assert.True(AobMakerPipe.PipeExists(server.Name), $"round {round}, question {asked}");
            }
            while (!closing.IsCompleted);
            await closing;
        }
    }

    [Fact]
    public async Task APipeExists_WhenItIsBusy_AndNotWhenItIsGone_AndAskingDoesNotTakeIt()
    {
        string name = $"AobMakerTest_{Guid.NewGuid():N}";
        Assert.False(AobMakerPipe.PipeExists(name));
        await using (var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous))
        {
            Task accepted = server.WaitForConnectionAsync(Ct);
            Assert.True(AobMakerPipe.PipeExists(name));
            Assert.False(accepted.IsCompleted);
            await using var client = new System.IO.Pipes.NamedPipeClientStream(name);
            await client.ConnectAsync(RawPipeServer.PatientMs, Ct);
            await accepted;
            Assert.True(AobMakerPipe.PipeExists(name));
        }
        Assert.False(AobMakerPipe.PipeExists(name));
    }

    [Fact]
    public void Sync33_TheWarning_NamesBothProcesses_AndIsSilentWhenItCannotTell()
    {
        static string? Name(uint pid) => pid switch { 10 => "MyGame", 11 => "Notepad", _ => null };

        Assert.Null(CePushGuard.Describe(null, 10, Name));
        Assert.Null(CePushGuard.Describe(new CeAttachedProcess(10, "whatever.exe"), 10, Name));
        Assert.Contains("no process open", CePushGuard.Describe(new CeAttachedProcess(0, ""), 10, Name));

        string other = CePushGuard.Describe(new CeAttachedProcess(11, "n?.exe"), 10, Name)!;
        Assert.Contains("Notepad (process 11)", other);
        Assert.Contains("MyGame (process 10)", other);

        string ended = CePushGuard.Describe(new CeAttachedProcess(12, "Old.exe"), 10, Name)!;
        Assert.Contains("Old.exe (process 12)", ended);
        Assert.Contains("has ended", ended);
    }

    [Fact]
    public async Task Sync33_AHeldPush_RunsOnPushAnyway_AndOnlyThen()
    {
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(11, "") };
        CePushGuard guard = Guard(bridge);
        int pushed = 0;
        bool busy = true;
        Task Push() { ++pushed; return Task.CompletedTask; }

        Assert.False(guard.PushAnywayCommand.CanExecute(null));
        Assert.False(await guard.AllowsAsync(Push, () => busy, Ct));
        Assert.Contains("P11", guard.Warning);
        Assert.Equal(0, pushed);

        await guard.PushAnywayCommand.ExecuteAsync(null);   // the owner is busy: keep it
        Assert.Equal(0, pushed);
        Assert.NotNull(guard.Warning);
        busy = false;
        await guard.PushAnywayCommand.ExecuteAsync(null);
        Assert.Equal(1, pushed);
        Assert.Null(guard.Warning);
        await guard.PushAnywayCommand.ExecuteAsync(null);
        Assert.Equal(1, pushed);

        Assert.False(await guard.AllowsAsync(Push, ct: Ct));
        guard.DismissCommand.Execute(null);
        Assert.Null(guard.Warning);
        await guard.PushAnywayCommand.ExecuteAsync(null);
        Assert.Equal(1, pushed);
    }

    [Fact]
    public async Task AHeldPush_DoesNotOutliveItsGame()
    {
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(11, "") };
        uint? game = 10;
        int connection = 1, pushed = 0;
        var guard = new CePushGuard(() => bridge, () => game, pid => $"P{pid}", () => connection);
        Task Push() { ++pushed; return Task.CompletedTask; }

        foreach (Action change in new Action[]
                 {
                     () => game = 12,         // another game
                     () => game = null,       // none
                     () => connection++,      // the same one, connected to again
                 })
        {
            game = 10;
            Assert.False(await guard.AllowsAsync(Push, ct: Ct));
            Assert.True(guard.PushAnywayCommand.CanExecute(null));
            change();
            await guard.PushAnywayCommand.ExecuteAsync(null);
            Assert.Equal(0, pushed);
            Assert.Equal(CePushGuard.DroppedText, guard.Warning);
            Assert.False(guard.PushAnywayCommand.CanExecute(null));
            await guard.PushAnywayCommand.ExecuteAsync(null);
            Assert.Equal(0, pushed);
            guard.DismissCommand.Execute(null);
            Assert.Null(guard.Warning);
        }
    }

    [Fact]
    public async Task AGameThatChangesDuringTheQuestion_GetsNothing()
    {
        uint? game = 10;
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(12, ""), OnAttachQuestion = () => game = 12 };
        var guard = new CePushGuard(() => bridge, () => game, pid => $"P{pid}");
        int pushed = 0;
        Assert.False(await guard.AllowsAsync(() => { ++pushed; return Task.CompletedTask; }, ct: Ct));
        Assert.Equal(CePushGuard.GameChangedText, guard.Warning);
        await guard.PushAnywayCommand.ExecuteAsync(null);
        Assert.Equal(0, pushed);
    }

    [Fact]
    public async Task TheEndOfAConnection_DropsTheHeldPush_OfAWindowToo()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(Array.Empty<string>(), Ct);
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(0, "") };
        var call = new MethodCallViewModel(pipe.Adapter, _logger, "A", "N", "C", "M", "()", "()",
            Array.Empty<string>(), Array.Empty<string>(), "System.Void", isStatic: true) { AobMaker = bridge };
        await call.SendToCeTableCommand.ExecuteAsync(null);
        Assert.NotNull(call.PushGuard.Warning);

        int before = pipe.Adapter.ConnectionId;
        await pipe.Adapter.DisconnectAsync();
        Assert.NotEqual(before, pipe.Adapter.ConnectionId);
        Assert.Equal(CePushGuard.DroppedText, call.PushGuard.Warning);
        await call.PushGuard.PushAnywayCommand.ExecuteAsync(null);
        Assert.Empty(bridge.Scripts);
        Assert.Empty(bridge.Files);
    }

    [Fact]
    public async Task ANewConnection_StartsWithoutTheLastOnesHandshake()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(
            new[] { """{"backend":"mono","commands":["walkInstances"]}""" }, Ct);
        await pipe.Adapter.HandshakeAsync(Ct);
        Assert.True(pipe.Adapter.CanWalkInstances);
        await Assert.ThrowsAnyAsync<Exception>(() => pipe.Adapter.ConnectAsync("DiscreteUITest_nobody", 50, Ct));
        Assert.False(pipe.Adapter.CanWalkInstances);
    }

    [Theory]
    [InlineData("Unique AOB found in GameAssembly.dll (+1000)", null)]
    [InlineData("Unique AOB found in GameAssembly.dll (+1000). Warning: the bytes changed. Copy again.", "the bytes changed. Copy again.")]
    [InlineData("Unique AOB found in GameAssembly.dll (+1000). Warning:  ", null)]
    [InlineData(null, null)]
    public void APatternTheAppDoubts_IsNotTakenAsUnique(string? message, string? warning)
    {
        var r = new GenerateAobResult
        {
            Success = true, Aob = "AA", MatchCount = 1, Module = "GameAssembly.dll", Message = message,
        };
        Assert.Equal(warning, r.Warning);
        Assert.Equal(warning is null, r.IsUniqueIn("GameAssembly.dll"));
        if (warning is not null)
            Assert.EndsWith("which is not used: the bytes changed. Copy again.", r.DescribeNotUnique("GameAssembly.dll"));
        Assert.Null(GenerateAobResult.Fail(GenerateAobFailure.Failed, message).Warning);
    }

    [Theory]
    [InlineData("2026.12.27.201", 201)]
    [InlineData("1.0.0.0", null)]      // not AOBMaker's own stamp
    [InlineData("2026.12.27.0", null)]
    [InlineData(null, null)]
    public async Task TheAppsBuildNumber_ComesFromTheFileOfTheProcessOnThePipe(string? version, int? build)
    {
        await using var server = RawPipeServer.Replying(Ok);
        uint asked = 0;
        using var app = App(server, fileVersionOf: pid => { asked = pid; return version is null ? null : Version.Parse(version); });

        Assert.Equal(build, await app.GetBuildNumberAsync(Ct));

        Assert.Equal(Me, asked);
        Assert.Empty(server.Requests);
        using var absent = new AobMakerAppClient(null, $"AobMakerTest_{Guid.NewGuid():N}",
            fileVersionOf: _ => throw new InvalidOperationException("nobody to ask about"));
        Assert.Null(await absent.GetBuildNumberAsync(Ct));
    }

    [Fact]
    public void TheFileVersionOfAProcess_IsRead()
    {
        System.Diagnostics.FileVersionInfo mine =
            System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!);
        Assert.Equal(new Version(mine.FileMajorPart, mine.FileMinorPart, mine.FileBuildPart, mine.FilePrivatePart),
                     UnityDumpUI.Platform.WindowsProcessFileVersion.Of(Me));
        Assert.Null(UnityDumpUI.Platform.WindowsProcessFileVersion.Of(3));   // never a process id
    }

    private const string Capabilities201 =
        "{\"type\":\"GetCapabilitiesResult\",\"success\":true,\"build\":201,\"commands\":[\"FindRecords\"],"
        + "\"features\":[\"bulk.plainGroupHeader\",\"bulk.parentId\",\"bulk.dropDown\"]}";

    [Theory]
    [InlineData(Capabilities201, 3)]
    [InlineData(UnknownType, 0)]
    [InlineData(null, -1)]
    public async Task ThePluginsFeatures_AreAskedByName(string? reply, int count)
    {
        await using var server = RawPipeServer.Replying(reply);
        using AobMakerBridge bridge = Bridge(server);
        IReadOnlyList<string>? features = await bridge.GetFeaturesAsync(Ct);
        Assert.Equal(count, features?.Count ?? -1);
        Assert.Equal("{\"type\":\"GetCapabilities\"}", Assert.Single(server.Requests));
    }

    // ---------- drop-down lists, with an AOBMaker that builds them or not ----

    private static readonly string[] ListPlugin = { AobMakerBridge.FeatureDropDown };

    [Fact]
    public async Task AnAobMakerWithLists_GetsTheTableAsItIs_AndTheStatusHasNoWarning()
    {
        foreach (string xml in new[] { EnumTable, LockedString })
        {
            var app = new FakeAobMakerApp { BuildNumber = AobMakerResult.DropDownBuild, ImportResult = new() { Created = 3 } };
            CeXmlSender sender = Sender(app, new FakeAobMakerBridge { Features = ListPlugin });
            await sender.SendAsync(xml, "what", _ => throw new InvalidOperationException("must not copy"), Ct);
            Assert.Equal(xml, Assert.Single(app.Imports));
            Assert.DoesNotContain("not locked", sender.Status);
            Assert.DoesNotContain("plain numbers", sender.Status);
            Assert.DoesNotContain("left out", sender.Status);
        }
    }

    [Theory]
    [InlineData(200, true, "AOBMaker app is older than v20261227")]
    [InlineData(201, false, "CE plugin is older than v20261227")]
    [InlineData(null, true, "could not tell")]
    [InlineData(201, null, "could not tell")]
    public async Task AnAobMakerWithoutLists_GetsMarkedRows_AndTheStatusSaysWhichPartIsOld(
        int? appBuild, bool? plugin, string why)
    {
        var app = new FakeAobMakerApp { BuildNumber = appBuild };
        var bridge = new FakeAobMakerBridge
        {
            Features = plugin switch { true => ListPlugin, false => Array.Empty<string>(), null => null },
        };
        CeXmlSender sender = Sender(app, bridge);

        await sender.SendAsync(LockedString, "what", null, Ct);
        Assert.Contains("view only", app.Imports[0]);
        // Not asked successfully is not the same as lost: an AOBMaker that does build the lock may have answered late.
        Assert.Contains(why == "could not tell" ? "1 string record(s) may not be locked" : "1 string record(s) are not locked", sender.Status);
        Assert.Contains("Their descriptions say so", sender.Status);
        Assert.Contains(why, sender.Status);

        await sender.SendAsync(EnumTable, "what", null, Ct);
        Assert.DoesNotContain("DropDown", app.Imports[1]);
        Assert.Contains("3 enum record(s) show plain numbers", sender.Status);
        Assert.Contains(why, sender.Status);
    }

    [Theory]
    [InlineData(200, "AOBMaker app is older than v20261227")]
    [InlineData(null, "could not tell")]
    [InlineData(201, null)]
    public async Task ALostColor_IsExplainedToo(int? appBuild, string? why)
    {
        string xml = Plain.Replace("<VariableType>", "<Color>FF8080</Color><VariableType>", StringComparison.Ordinal);
        Assert.NotEqual(Plain, xml);
        var app = new FakeAobMakerApp { BuildNumber = appBuild };
        if (why is not null)
            app.ImportResult = new() { Created = 1, Dropped = new[] { new CeTableDropped("Color", 1, "a") } };
        CeXmlSender sender = Sender(app, new FakeAobMakerBridge { Features = ListPlugin });
        await sender.SendAsync(xml, "what", null, Ct);
        if (why is null) Assert.DoesNotContain("v2026", sender.Status);
        else Assert.Contains(why, sender.Status);
    }

    [Fact]
    public async Task ATableWithoutListsOrColors_AsksNothing()
    {
        var app = new FakeAobMakerApp { BuildNumber = 201 };
        await Sender(app, new FakeAobMakerBridge()).SendAsync(Plain, "what", null, Ct);
        Assert.Equal(0, app.BuildQuestions);
        Assert.Same(Plain, Assert.Single(app.Imports));
    }

    [Fact]
    public void AReplyThatDroppedTheLists_OverrulesWhatWasExpected()
    {
        var dropped = new CeTableImportResult { Created = 3, Dropped = new[] { new CeTableDropped("DropDownList", 2, "chars") } };
        string locks = CeTableImportPlan.Build(LockedString, CeListSupport.Full).DescribeImported(dropped);
        Assert.Contains("left out: DropDownList (2 record(s)", locks);
        Assert.Contains("1 string record(s) are not locked", locks);
        Assert.DoesNotContain("Their descriptions say so", locks);   // they do not: the rows went out unmarked

        string enums = CeTableImportPlan.Build(EnumTable, CeListSupport.Full).DescribeImported(dropped);
        Assert.Contains("3 enum record(s) show plain numbers", enums);
    }

    [Fact]
    public async Task ATableOverTheLimit_LosesItsEnumLists_AndKeepsItsLocks()
    {
        string both = EnumTable.Replace("      <CheatEntry><ID>3</ID>",
            "      <CheatEntry><ID>9</ID><Description>\"s\"</Description><VariableType>String</VariableType>"
            + "<DropDownList ReadOnly=\"1\">*:x</DropDownList><Address>+20</Address></CheatEntry>\n      <CheatEntry><ID>3</ID>",
            StringComparison.Ordinal);
        string big = both.Replace("1:Run", "1:" + new string('r', CeTableImportPlan.MaxBytes), StringComparison.Ordinal);
        CeTableImportResult ok = new() { Created = 5 };
        // Over the limit by its own length, and only as the request the client builds.
        foreach ((string xml, int sent) in new[] { (big, 1), (both, 2) })
        {
            var app = new FakeAobMakerApp { BuildNumber = 201 };
            app.OnImport = _ => app.Imports.Count < sent ? CeTableImportResult.Nothing(CeTableImportFailure.TooLarge, "x") : ok;
            CeXmlSender sender = Sender(app, new FakeAobMakerBridge { Features = ListPlugin });
            await sender.SendAsync(xml, "what", _ => throw new InvalidOperationException("must not copy"), Ct);

            Assert.Equal(sent, app.Imports.Count);
            Assert.Contains("ReadOnly=\"1\"", app.Imports[^1]);
            Assert.DoesNotContain("DisplayValueAsItem", app.Imports[^1]);
            Assert.DoesNotContain("view only", app.Imports[^1]);
            Assert.Contains("over AOBMaker's size limit", sender.Status);
            Assert.DoesNotContain("not locked", sender.Status);
        }

        // Any other failure is final, and so is a table that is too large without its lists.
        foreach (var failure in new[]
                 {
                     CeTableImportResult.Nothing(CeTableImportFailure.Failed, "x"),
                     new CeTableImportResult { Failure = CeTableImportFailure.TimedOut },
                 })
        {
            var app = new FakeAobMakerApp { BuildNumber = 201, ImportResult = failure };
            await Sender(app, new FakeAobMakerBridge { Features = ListPlugin }).SendAsync(both, "what", null, Ct);
            Assert.Single(app.Imports);
        }
        var never = new FakeAobMakerApp { BuildNumber = 201, ImportResult = CeTableImportResult.Nothing(CeTableImportFailure.TooLarge, "x") };
        await Sender(never, new FakeAobMakerBridge { Features = ListPlugin }).SendAsync(both, "what", null, Ct);
        Assert.Equal(2, never.Imports.Count);
    }

    // ---------- enum drop-downs do not travel ---------------------------

    private const string EnumTable =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<CheatTable>\n  <CheatEntries>\n"
        + "    <CheatEntry><ID>0</ID><Description>\"root\"</Description><GroupHeader>1</GroupHeader><Address>1000</Address><CheatEntries>\n"
        + "      <CheatEntry><ID>1</ID><Description>\"a\"</Description>\n        <DropDownListLink>enum list: A!S (4 bytes, signed)</DropDownListLink>\n"
        + "        <VariableType>4 Bytes</VariableType><Address>+10</Address></CheatEntry>\n"
        + "      <CheatEntry><ID>2</ID><Description>\"b\"</Description><DropDownListLink>enum list: A!S (4 bytes, signed)</DropDownListLink>"
        + "<VariableType>4 Bytes</VariableType><Address>+14</Address></CheatEntry>\n"
        + "      <CheatEntry><ID>3</ID><Description>\"c\"</Description><DropDownList DisplayValueAsItem=\"1\">1:X</DropDownList>"
        + "<VariableType>4 Bytes</VariableType><Address>+18</Address></CheatEntry>\n"
        + "      <CheatEntry><ID>4</ID><Description>\"enum lists (1)\"</Description><Options moHideChildren=\"1\"/><GroupHeader>1</GroupHeader><CheatEntries>\n"
        + "        <CheatEntry><ID>5</ID><Description>\"enum list: A!S (4 bytes, signed)\"</Description>"
        + "<DropDownList DisplayValueAsItem=\"1\">0:Idle\n1:Run</DropDownList><GroupHeader>1</GroupHeader></CheatEntry>\n"
        + "      </CheatEntries></CheatEntry>\n    </CheatEntries></CheatEntry>\n  </CheatEntries>\n</CheatTable>\n";

    [Fact]
    public void AnImport_IsSentWithoutEnumLists_AndTheRowsThatOnlyHoldThem()
    {
        CeTableImportPlan plan = CeTableImportPlan.Build(EnumTable, CeListSupport.Unknown);
        Assert.Equal(4, plan.Records);
        Assert.Equal(3, plan.EnumLists);
        Assert.DoesNotContain("DropDown", plan.Xml);
        Assert.DoesNotContain("enum list", plan.Xml);
        Assert.Empty(plan.NotCarried);
        Assert.Equal(new[] { "root", "a", "b", "c" },
            XDocument.Parse(plan.Xml).Descendants("Description").Select(d => d.Value.Trim('"')));
        string said = plan.DescribeImported(new CeTableImportResult { Created = 4 });
        Assert.Contains("3 enum record(s) show plain numbers", said);
        Assert.DoesNotContain("left out", said);
    }

    [Fact]
    public void ALockedString_IsNotAnEnumList()
    {
        CeTableImportPlan plan = CeTableImportPlan.Build(LockedString, CeListSupport.Unknown);
        Assert.Equal(0, plan.EnumLists);
        Assert.Equal(1, plan.UnlockedStrings);
    }

    [Fact]
    public async Task ATableOnlyTooLargeForItsEnumLists_IsSent_AndAPasteKeepsThem()
    {
        string big = EnumTable.Replace("1:Run", "1:" + new string('r', CeTableImportPlan.MaxBytes), StringComparison.Ordinal);
        var app = new FakeAobMakerApp { ImportResult = new CeTableImportResult { Created = 4 } };
        CeXmlSender sender = Sender(app, new FakeAobMakerBridge());
        await sender.SendAsync(big, "what", _ => throw new InvalidOperationException("must not copy"), Ct);
        Assert.DoesNotContain("DropDown", Assert.Single(app.Imports));

        app = new FakeAobMakerApp { ImportResult = CeTableImportResult.Nothing(CeTableImportFailure.NotRunning) };
        sender = Sender(app, new FakeAobMakerBridge());
        string? copied = null;
        await sender.SendAsync(EnumTable, "what", t => { copied = t; return Task.FromResult(true); }, Ct);
        Assert.Equal(EnumTable, copied);
    }

    [Fact]
    public async Task Sync33_NothingIsAsked_WithoutAGameOrAPlugin()
    {
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(0, "") };
        Assert.True(await Guard(bridge, game: null).AllowsAsync(() => Task.CompletedTask, ct: Ct));
        Assert.True(await Guard(null).AllowsAsync(() => Task.CompletedTask, ct: Ct));
        Assert.Equal(0, bridge.AttachQuestions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync33_AScriptPush_IsHeldWhileCeIsElsewhere(bool onTheGame)
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern }, Ct);
        // The fake game's pipe lives in this process.
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(onTheGame ? Me : 4, "System") };
        var vm = new MethodOverloadsViewModel(pipe.Adapter, _logger, "A", "N", "Hero", "Hit", bridge);
        vm.Overloads.Add(new MethodOverloadRow(new MethodOverloadEntry
        {
            Name = "Hit", Address = "0x7FF600001000", Compiled = true, Signature = "()", HumanSuffix = "x",
        }) { IsSelected = true });

        await vm.CreateAaScriptInCeCommand.ExecuteAsync(null);

        Assert.Equal(1, bridge.AttachQuestions);
        Assert.False(vm.IsBusy);
        if (!onTheGame)
        {
            Assert.Empty(bridge.Scripts);
            Assert.Equal(CePushGuard.HeldText, vm.StatusMessage);
            Assert.Contains("process 4", vm.PushGuard.Warning);
            await vm.PushGuard.PushAnywayCommand.ExecuteAsync(null);
        }
        Assert.Single(bridge.Scripts);
        Assert.Contains("Created", vm.StatusMessage);
        Assert.Null(vm.PushGuard.Warning);
        Assert.Equal(1, bridge.AttachQuestions);
    }

    [Fact]
    public async Task Sync33_AMethodCallPush_IsHeld_EmbeddedFileIncluded()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(Array.Empty<string>(), Ct);
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(0, "") };
        var call = new MethodCallViewModel(pipe.Adapter, _logger, "A", "N", "C", "M", "()", "()",
            Array.Empty<string>(), Array.Empty<string>(), "System.Void", isStatic: true) { AobMaker = bridge };

        await call.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Empty(bridge.Files);
        Assert.Empty(bridge.Scripts);
        Assert.False(call.IsBusy);

        await call.PushGuard.PushAnywayCommand.ExecuteAsync(null);
        Assert.Single(bridge.Files);
        Assert.Single(bridge.Scripts);
    }

    [Fact]
    public async Task Sync33_PushAnyway_PushesWhatWasHeld_NotWhatIsShownNow()
    {
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(11, "") };
        AddressLookupViewModel vm = Lookup(bridge, "System.Int32", Guard(bridge));

        await vm.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Equal(CePushGuard.HeldText, vm.SendStatus);
        vm.Result = new WhatIsAtResult { Found = true, Instance = "0x2000", Class = "Other", Assembly = "A" };
        await vm.PushGuard!.PushAnywayCommand.ExecuteAsync(null);

        Assert.Contains("Hero", Assert.Single(bridge.ScriptsWithRecords).Description);
    }

    private AddressLookupViewModel Lookup(IAobMakerBridge bridge, string fieldType, CePushGuard? guard = null) =>
        new(Disconnected(), _logger)
        {
            AobMaker = bridge,
            PushGuard = guard,
            Result = new WhatIsAtResult
            {
                Found = true, Instance = "0x1000", Class = "Hero", Assembly = "A",
                Field = new WhatIsAtField { Name = "name", Type = fieldType, Offset = 0x28, Size = 8 },
            },
        };

    // ---------- the folder ----------------------------------------------

    [Fact]
    public async Task Sync37_ScriptsGoIntoTheFolder_TheBridgeEntryToTheRoot()
    {
        await using var server = RawPipeServer.Replying(Ok);
        using AobMakerBridge bridge = Bridge(server);
        bridge.PushFolder = " Discrete (pushed) ";
        var records = new[] { new AaScriptChildRecord { Description = "r", Address = "a", ValueType = CeValueType.Dword } };

        await bridge.CreateAAScriptAsync("a", Script, ct: Ct);
        await bridge.CreateAAScriptWithRecordsAsync("b", Script, records, ct: Ct);
        await bridge.CreateAAScriptAsync("c", Script, atRoot: true, ct: Ct);
        bridge.PushFolder = "";
        await bridge.CreateAAScriptAsync("d", Script, ct: Ct);
        await bridge.CreateMemoryRecordAsync("e", "1000", CeValueType.Dword, ct: Ct);

        Assert.Equal("Discrete (pushed)", Json(server.Requests[0]).GetProperty("group").GetString());
        Assert.Equal("Discrete (pushed)", Json(server.Requests[1]).GetProperty("group").GetString());
        // Old plugins take the first occurrence of a key, so the request's own come first.
        Assert.True(server.Requests[1].IndexOf("\"group\"", StringComparison.Ordinal)
                    < server.Requests[1].IndexOf("\"records\"", StringComparison.Ordinal));
        for (int i = 2; i < 5; ++i)
            Assert.False(Json(server.Requests[i]).TryGetProperty("group", out _));
    }

    [Theory]
    [InlineData(NewPlugin, true)]
    [InlineData(OldPlugin, true)]
    [InlineData(UnknownType, false)]   // a plugin from before the folder was added
    public async Task Sync37_TheStatus_NamesTheFolder_OnlyWhenThePluginReadsIt(string age, bool named)
    {
        await using var server = RawPipeServer.Replying(age, Ok);
        using AobMakerBridge bridge = Bridge(server);
        bridge.PushFolder = "F";
        await bridge.DetectBuildAsync(Ct);

        AobMakerResult r = await bridge.CreateAAScriptAsync("X", Script, ct: Ct);

        Assert.Equal(named, r.DescribeCreated("X", autoActivate: false).Contains("folder 'F'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sync37_TheBridgeInstall_StaysAtTheRoot()
    {
        var bridge = new FakeAobMakerBridge { PushFolder = "F" };
        Assert.True((await BridgeInjector.InjectAsync(bridge, ct: Ct)).Ok);
        Assert.Null(Assert.Single(bridge.Folders));
    }

    [Fact]
    public async Task Sync37_ARecordTree_SaysItIsNotInTheFolder()
    {
        var bridge = new FakeAobMakerBridge { PushFolder = "F" };
        AddressLookupViewModel vm = Lookup(bridge, "System.String");
        await vm.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Single(bridge.Trees);
        Assert.Contains("at the root of CE's address list, not in 'F'", vm.SendStatus);

        bridge.TreeResult = new AobMakerResult(AobMakerOutcome.Ok, Folder: "F");
        await vm.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Contains("folder 'F'", vm.SendStatus);
        Assert.DoesNotContain("root", vm.SendStatus);

        bridge.TreeResult = new AobMakerResult(AobMakerOutcome.Ok);
        bridge.PushFolder = null;
        await vm.SendToCeTableCommand.ExecuteAsync(null);
        Assert.DoesNotContain("root", vm.SendStatus);

        bridge.PushFolder = "F";
        AddressLookupViewModel scalar = Lookup(bridge, "System.Int32");
        await scalar.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Equal("F", bridge.Folders.Last());
        Assert.DoesNotContain("root", scalar.SendStatus);
    }

    private const string BatchBegin =
        "{\"type\":\"R\",\"success\":true,\"batchId\":\"b\",\"features\":[\"bulk.parentId\",\"bulk.dropDown\"]}";
    private const string BatchBeginOld = "{\"type\":\"R\",\"success\":true,\"batchId\":\"b\",\"features\":[]}";

    private static readonly CeRecordNode[] Tree =
    {
        new() { Description = "script", Script = "[ENABLE]" },
        new()
        {
            Parent = 0, Description = "name", Address = "Sym", Type = "String", Length = 64, Unicode = true,
            DropDown = "*:x\u0001", DropDownReadOnly = true, NoteWithoutDropDown = " [note]",
        },
    };

    /// <summary>A plugin that knows folders; <paramref name="find"/> answers the search for one.</summary>
    private static RawPipeServer FolderPlugin(string? capabilities, string find, Func<string, string>? begin = null) =>
        new((request, _) => Task.FromResult(
            request.Contains("GetCapabilities") ? capabilities
            : request.Contains("FindRecords") ? find
            : request.Contains("TreeBegin") ? begin?.Invoke(request) ?? BatchBegin
            : request.Contains("TreeEnd") ? "{\"type\":\"R\",\"success\":true,\"totalCreated\":"
                + (request.Length > 0 ? "9" : "0") + "}"
            : "{\"type\":\"R\",\"success\":true,\"created\":9}"));

    [Fact]
    public async Task ARecordTree_GoesUnderTheFolderThatIsThere()
    {
        await using var server = FolderPlugin(Capabilities201, "{\"type\":\"R\",\"success\":true,\"groupFound\":true,\"groupId\":42}");
        using AobMakerBridge bridge = Bridge(server);
        bridge.PushFolder = " F ";

        AobMakerResult r = await bridge.CreateRecordTreeAsync("t", Tree, Ct);

        Assert.True(r.Ok);
        Assert.Equal("F", r.Folder);
        JsonElement find = Json(server.Requests[1]), begin = Json(server.Requests[2]), nodes = Json(server.Requests[3]).GetProperty("nodes");
        Assert.Equal("F", find.GetProperty("group").GetString());
        Assert.Equal("", find.GetProperty("description").GetString());
        Assert.Equal(42, begin.GetProperty("parentId").GetInt32());
        Assert.Equal("F", begin.GetProperty("parentDescription").GetString());
        Assert.Equal(2, nodes.GetArrayLength());
        Assert.False(nodes[0].TryGetProperty("parent", out _));
        Assert.Equal("name", nodes[1].GetProperty("desc").GetString());
        Assert.True(nodes[1].GetProperty("dropDownReadOnly").GetBoolean());
        Assert.DoesNotContain('\u0001', nodes[1].GetProperty("dropDown").GetString()!);   // a .CT cannot hold it
    }

    [Fact]
    public async Task ARecordTree_BringsTheFolderThatIsMissing()
    {
        await using var server = FolderPlugin(Capabilities201, "{\"type\":\"R\",\"success\":true,\"groupFound\":false}");
        using AobMakerBridge bridge = Bridge(server);
        bridge.PushFolder = "F";

        Assert.Equal("F", (await bridge.CreateRecordTreeAsync("t", Tree, Ct)).Folder);

        JsonElement begin = Json(server.Requests[2]), nodes = Json(server.Requests[3]).GetProperty("nodes");
        Assert.False(begin.TryGetProperty("parentId", out _));
        Assert.Equal(3, begin.GetProperty("totalNodes").GetInt32());
        Assert.Equal(("F", true, ""), (nodes[0].GetProperty("desc").GetString(), nodes[0].GetProperty("group").GetBoolean(),
                                       nodes[0].GetProperty("addr").GetString()));
        Assert.Equal(0, nodes[1].GetProperty("parent").GetInt32());
        Assert.Equal(1, nodes[2].GetProperty("parent").GetInt32());
    }

    [Theory]
    [InlineData(UnknownType, "", 4, true)]                                                 // an older plugin: no search
    [InlineData(null, "", 4, false)]
    [InlineData(Capabilities201, "{\"type\":\"R\",\"success\":false,\"message\":\"too many\"}", 5, false)]
    [InlineData(Capabilities201, "{\"type\":\"R\",\"success\":true,\"groupFound\":true}", 5, false)]   // no id: never a second folder
    public async Task ARecordTree_GoesToTheRoot_WhenTheFolderCannotBeTold(string? capabilities, string find, int requests, bool tooOld)
    {
        await using var server = FolderPlugin(capabilities, find, _ => BatchBeginOld);
        using AobMakerBridge bridge = Bridge(server);
        bridge.PushFolder = "F";

        AobMakerResult r = await bridge.CreateRecordTreeAsync("t", Tree, Ct);

        Assert.True(r.Ok);
        Assert.Null(r.Folder);
        Assert.Equal(tooOld, r.FolderUnsupported);
        Assert.Equal(requests, server.Requests.Count);
        JsonElement nodes = Json(server.Requests[^2]).GetProperty("nodes");
        Assert.Equal(2, nodes.GetArrayLength());
        Assert.Equal("name [note]", nodes[1].GetProperty("desc").GetString());   // no list, so the row says it
        Assert.False(nodes[1].TryGetProperty("dropDown", out _));
        Assert.False(nodes[1].TryGetProperty("dropDownReadOnly", out _));
    }

    [Fact]
    public async Task AFolderThatWentAwayMeanwhile_LeavesTheTreeAtTheRoot()
    {
        await using var server = FolderPlugin(Capabilities201, "{\"type\":\"R\",\"success\":true,\"groupFound\":true,\"groupId\":42}",
            request => request.Contains("parentId") ? "{\"type\":\"R\",\"success\":false,\"message\":\"no record 42\"}" : BatchBegin);
        using AobMakerBridge bridge = Bridge(server);
        bridge.PushFolder = "F";
        AobMakerResult r = await bridge.CreateRecordTreeAsync("t", Tree, Ct);
        Assert.True(r.Ok);
        Assert.Null(r.Folder);
        Assert.False(r.FolderUnsupported);
        Assert.Single(server.Requests, q => q.Contains("TreeChunk"));
    }

    [Fact]
    public async Task Sync37_TheFolderSetting_HasADefault_ASwitch_AndIsSaved()
    {
        Assert.Equal("Discrete (pushed)", new UserSettings().EffectivePushFolder);
        Assert.Equal("Discrete (pushed)", new UserSettings { PushFolder = "  " }.EffectivePushFolder);
        Assert.Equal("Mine", new UserSettings { PushFolder = " Mine " }.EffectivePushFolder);
        Assert.Null(new UserSettings { PushFolder = "Mine", PushFolderOff = true }.EffectivePushFolder);

        var store = new UserSettingsStore(Path.Combine(_tempDir, "settings.json"));
        await store.SaveAsync(new UserSettings
        {
            PushFolder = "Mine", PushFolderOff = true, AobMakerHintsShown = "k",
        }.Clone(), Ct);
        UserSettings loaded = await store.LoadAsync(Ct);
        Assert.Equal("Mine", loaded.PushFolder);
        Assert.True(loaded.PushFolderOff);
        Assert.Equal("k", loaded.AobMakerHintsShown);
        Assert.DoesNotContain("Effective", await File.ReadAllTextAsync(store.SettingsPath, Ct));
    }

    // ---------- CE XML into CE ------------------------------------------

    private const string LockedString =
        "<CheatTable><CheatEntries><CheatEntry><ID>0</ID><Description>\"root\"</Description><Color>FF0000</Color>"
        + "<GroupHeader>1</GroupHeader><Address>1000</Address><CheatEntries>"
        + "<CheatEntry><ID>1</ID><Description>\"chars\"</Description><VariableType>String</VariableType><Length>5</Length>"
        + "<Unicode>1</Unicode><CodePage>0</CodePage><ZeroTerminate>1</ZeroTerminate>"
        + "<DropDownList ReadOnly=\"1\">*:read-only</DropDownList><Address>+14</Address></CheatEntry>"
        + "<CheatEntry><ID>2</ID><Description>\"kind\"</Description><VariableType>4 Bytes</VariableType>"
        + "<DropDownList>0:A</DropDownList><Hotkeys/><Address>+8</Address></CheatEntry>"
        + "</CheatEntries></CheatEntry></CheatEntries></CheatTable>";

    private const string Plain =
        "<CheatTable><CheatEntries><CheatEntry><ID>0</ID><Description>\"a\"</Description>"
        + "<VariableType>4 Bytes</VariableType><Address>1000</Address></CheatEntry></CheatEntries></CheatTable>";

    [Fact]
    public void Sync36_APlan_CountsWhatIsLost_AndMarksStringsThatLoseTheirLock()
    {
        CeTableImportPlan plan = CeTableImportPlan.Build(LockedString, CeListSupport.Unknown);

        Assert.Equal(3, plan.Records);
        Assert.Equal(1, plan.UnlockedStrings);
        Assert.Equal(new[] { ("Color", 1, "root"), ("DropDownList", 2, "chars") },
            plan.NotCarried.Select(d => (d.Element, d.Records, d.FirstDescription!)));
        XElement[] entries = XDocument.Parse(plan.Xml).Descendants("CheatEntry").ToArray();
        Assert.EndsWith("[view only: CE writes a longer text past the end of the string]\"", entries[1].Element("Description")!.Value);
        Assert.Equal("\"kind\"", entries[2].Element("Description")!.Value);

        // A row that already says so is not marked twice, and other text is sent as it is.
        Assert.Equal(1, CeTableImportPlan.Build(plan.Xml, CeListSupport.Unknown).Xml.Split("view only").Length - 1);
        Assert.Same(Plain, CeTableImportPlan.Build(Plain, CeListSupport.Unknown).Xml);
    }

    [Fact]
    public void Sync36_TheReport_ListsWhatWasDropped_OrWhatMustHaveBeen()
    {
        CeTableImportPlan plan = CeTableImportPlan.Build(LockedString, CeListSupport.Unknown);

        string told = plan.DescribeImported(new CeTableImportResult
        {
            Created = 3, Dropped = new[] { new CeTableDropped("Hotkeys", 2, "kind") },
        });
        Assert.Contains("3 record(s)", told);
        Assert.Contains("left out: Hotkeys (2 record(s), first 'kind')", told);
        Assert.Contains("1 string record(s) may not be locked", told);

        string silent = plan.DescribeImported(new CeTableImportResult { Created = 2 });
        Assert.Contains("2 of 3 record(s)", silent);
        Assert.Contains("did not say", silent);
        Assert.Contains("DropDownList (2 record(s)", silent);

        string clean = CeTableImportPlan.Build(Plain, CeListSupport.Unknown).DescribeImported(new CeTableImportResult { Created = 1 });
        Assert.DoesNotContain("left out", clean);
        Assert.DoesNotContain("locked", clean);
    }

    [Fact]
    public async Task Sync36_AnImport_AsksTheAppsAgeOnce_AndReadsTheReply()
    {
        const string reply = "{\"type\":\"ImportCheatTableXmlResult\",\"success\":true,\"totalCreated\":2,\"message\":\"Imported\","
            + "\"dropped\":[{\"element\":\"Color\",\"recordCount\":4,\"firstNodeId\":0,\"firstDescription\":\"Skill\"}]}";
        await using var server = RawPipeServer.Replying(AppProbeAnswer, reply, reply);
        using var app = App(server);

        CeTableImportResult r = await app.ImportCheatTableXmlAsync(Plain, "what", Ct);
        Assert.True(r.Ok);
        Assert.Equal(2, r.Created);
        Assert.Equal(new CeTableDropped("Color", 4, "Skill"), Assert.Single(r.Dropped!));
        Assert.True((await app.ImportCheatTableXmlAsync(Plain, "what", Ct)).Ok);

        Assert.Equal(3, server.Requests.Count);
        JsonElement sent = Json(server.Requests[1]);
        Assert.Equal("ImportCheatTableXml", sent.GetProperty("type").GetString());
        Assert.Equal(Plain, sent.GetProperty("xml").GetString());
        Assert.Contains("<CheatTable>", server.Requests[1]);   // not <: the request has a size limit
        Assert.False(sent.TryGetProperty("autoActivate", out _));
        Assert.False(sent.TryGetProperty("processId", out _));
    }

    [Fact]
    public async Task Sync36_AnAppThatDropsThingsSilently_IsNotAsked()
    {
        await using var server = RawPipeServer.Replying((string?)null);
        using var app = App(server);

        CeTableImportResult r = await app.ImportCheatTableXmlAsync(Plain, "what", Ct);

        Assert.Equal(CeTableImportFailure.TooOld, r.Failure);
        Assert.True(r.NothingCreated);
        Assert.Contains(AobMakerResult.MinimumVersion, r.DescribeFailure());
        Assert.DoesNotContain("ImportCheatTableXml", Assert.Single(server.Requests));
        Assert.Equal(AobMakerAppBuild.BeforeV20260930, app.Build);
    }

    [Theory]
    [InlineData("\"message\":\"Rejected: the caller must run as the same user\"", CeTableImportFailure.Rejected, true, "same elevation")]
    [InlineData("\"message\":\"Invalid CheatTable XML: x\"", CeTableImportFailure.Failed, true, "Invalid CheatTable XML")]
    [InlineData("\"totalCreated\":0,\"message\":\"Refused, nothing was created: bulk.async (1 record(s))\"", CeTableImportFailure.Failed, true, "bulk.async")]
    [InlineData("\"totalCreated\":0,\"message\":\"Begin failed: no response\"", CeTableImportFailure.Failed, true, "Begin failed")]
    [InlineData("\"totalCreated\":0,\"message\":\"Chunk 0 failed: no response\"", CeTableImportFailure.Failed, false, "check CE")]
    [InlineData("\"totalCreated\":7,\"message\":\"Chunk 1 failed: x\"", CeTableImportFailure.Failed, false, "7 record(s) are in CE")]
    [InlineData("\"message\":\"Internal error: x\"", CeTableImportFailure.Failed, false, "check CE")]
    public async Task Sync36_AFailedImport_SaysWhetherCeGotAnything(
        string members, CeTableImportFailure failure, bool nothing, string text)
    {
        await using var server = RawPipeServer.Replying(AppProbeAnswer,
            "{\"type\":\"ImportCheatTableXmlResult\",\"success\":false," + members + "}");
        using var app = App(server);

        CeTableImportResult r = await app.ImportCheatTableXmlAsync(Plain, "what", Ct);

        Assert.Equal(failure, r.Failure);
        Assert.Equal(nothing, r.NothingCreated);
        Assert.Contains(text, r.DescribeFailure());
    }

    [Fact]
    public async Task Sync36_NoReplyToAnImport_MayStillBeAnImport()
    {
        await using var server = new RawPipeServer(async (request, ct) =>
        {
            if (!request.Contains("ImportCheatTableXml")) return AppProbeAnswer;
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        using var app = App(server, importTimeoutMs: 2_000);

        CeTableImportResult r = await app.ImportCheatTableXmlAsync(Plain, "what", Ct);

        Assert.Equal(CeTableImportFailure.TimedOut, r.Failure);
        Assert.False(r.NothingCreated);
        Assert.Contains("check CE", r.DescribeFailure());
    }

    [Fact]
    public async Task Sync36_AnOversizeTable_IsNotSent()
    {
        await using var server = RawPipeServer.Replying(Ok);
        using var app = App(server);

        CeTableImportResult r = await app.ImportCheatTableXmlAsync(new string('x', CeTableImportPlan.MaxBytes), "what", Ct);

        Assert.Equal(CeTableImportFailure.TooLarge, r.Failure);
        Assert.True(r.NothingCreated);
        Assert.Equal(0, server.Connections);
    }

    private static CeXmlSender Sender(FakeAobMakerApp app, FakeAobMakerBridge bridge) => new(app, bridge, Guard(bridge));

    [Fact]
    public async Task Sync36_ASentTable_LeavesTheClipboardAlone_AndHasThePluginToItself()
    {
        var app = new FakeAobMakerApp { ImportResult = new CeTableImportResult { Created = 3 } };
        var bridge = new FakeAobMakerBridge();
        CeXmlSender sender = Sender(app, bridge);

        await sender.SendAsync(LockedString, "what", _ => throw new InvalidOperationException("must not copy"), Ct);

        Assert.Contains("view only", Assert.Single(app.Imports));
        Assert.Equal(1, bridge.Exclusive);
        Assert.StartsWith("Sent to CE: 3 record(s)", sender.Status);
        sender.DismissStatusCommand.Execute(null);
        Assert.Null(sender.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sync36_ATableCeNeverGot_GoesToTheClipboard_AsItWas(bool clipboardWorks)
    {
        var app = new FakeAobMakerApp { ImportResult = CeTableImportResult.Nothing(CeTableImportFailure.NotRunning) };
        CeXmlSender sender = Sender(app, new FakeAobMakerBridge());
        string? copied = null;

        await sender.SendAsync(LockedString, "what", t => { copied = t; return Task.FromResult(clipboardWorks); }, Ct);

        Assert.Equal(LockedString, copied);   // a paste keeps the lock, so the rows need no warning
        Assert.StartsWith("Nothing was sent to CE. The AOBMaker app is not running.", sender.Status);
        Assert.Contains(clipboardWorks ? "on the clipboard instead" : "still holds the previous content", sender.Status);
    }

    [Fact]
    public async Task Sync36_ATableCeMayHave_IsNotCopiedToo()
    {
        var app = new FakeAobMakerApp
        {
            ImportResult = new CeTableImportResult { Failure = CeTableImportFailure.Failed, Message = "Chunk 1 failed", Created = 7 },
        };
        CeXmlSender sender = Sender(app, new FakeAobMakerBridge());

        await sender.SendAsync(Plain, "what", _ => throw new InvalidOperationException("must not copy"), Ct);

        Assert.Contains("7 record(s) are in CE already", sender.Status);
        Assert.DoesNotContain("clipboard", sender.Status);
    }

    [Fact]
    public async Task Sync36_ATableTooLargeToSend_IsNeverBuilt()
    {
        var app = new FakeAobMakerApp();
        CeXmlSender sender = Sender(app, new FakeAobMakerBridge());
        bool copied = false;

        await sender.SendAsync(new string('<', CeTableImportPlan.MaxBytes + 1), "what",
            _ => { copied = true; return Task.FromResult(true); }, Ct);

        Assert.Empty(app.Imports);
        Assert.True(copied);
        Assert.Contains("too large", sender.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync36_AnInspectorNode_IsSent_OrHeld(bool elsewhere)
    {
        var app = new FakeAobMakerApp();
        var bridge = new FakeAobMakerBridge { Attached = new CeAttachedProcess(elsewhere ? 11u : 10u, "") };
        CeXmlSender sender = Sender(app, bridge);
        var vm = new LiveInspectionViewModel(Disconnected(), _logger) { CeSender = sender };
        vm.SelectedNode = new WalkedFieldNode("hp", "System.Int32", 0x10, "Hero", "0x1010", "5", null, 0,
            WalkedFieldKind.Leaf, "0x1010", actions: null);

        await vm.SendCeFieldNodeCommand.ExecuteAsync(null);

        if (elsewhere)
        {
            Assert.Empty(app.Imports);
            Assert.NotNull(sender.Guard.Warning);
            Assert.Contains("not sent", vm.CopyCeXmlProgress);
            vm.SelectedNode = null;
            await sender.Guard.PushAnywayCommand.ExecuteAsync(null);
        }
        Assert.Contains("hp", Assert.Single(app.Imports));
        Assert.StartsWith("Sent to CE", sender.Status);
        Assert.False(vm.IsExporting);
    }
}
