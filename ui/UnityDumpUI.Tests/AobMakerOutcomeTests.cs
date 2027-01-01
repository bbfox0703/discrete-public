// AobMakerOutcomeTests.cs — what the AOBMaker clients report for each way a request
// can end, and that their requests never overlap.

using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using Xunit;

namespace UnityDumpUI.Tests;

public class AobMakerOutcomeTests
{
    private const string Script = "[ENABLE]\n[DISABLE]\n";
    private const string Ok = "{\"type\":\"R\",\"success\":true}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AobMakerBridge Bridge(RawPipeServer s, AobMakerBridge.Timeouts? timeouts = null) =>
        new(logger: null, s.Name, timeouts, connectTimeoutMs: RawPipeServer.PatientMs);

    private static AobMakerBridge.Timeouts Fast => new() { Short = 200, Create = 200, Activate = 200 };

    // ---------- activation result ---------------------------------------

    [Theory]
    [InlineData("{\"type\":\"R\",\"success\":true,\"activated\":true}", true)]
    [InlineData("{\"type\":\"R\",\"success\":true,\"activated\":false,\"message\":\"CE did not activate the script: no AOB\"}", false)]
    [InlineData("{\"type\":\"R\",\"success\":true}", null)]
    [InlineData("{\"type\":\"R\",\"success\":true,\"activated\":null}", null)]
    public async Task Sync02_Activated_IsTriState(string reply, bool? expected)
    {
        await using var server = RawPipeServer.Replying(reply);
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.CreateAAScriptAsync("d", Script, autoActivate: true, ct: Ct);

        Assert.True(r.Ok);
        Assert.Equal(expected, r.Activated);
    }

    [Fact]
    public void Sync02_TheSentence_NeverClaimsAnActivationNobodyReported()
    {
        Assert.Equal("Created 'X', but CE did not enable it: Error in line 2",
            new AobMakerResult(AobMakerOutcome.Ok, "CE did not activate the script: Error in line 2", Activated: false)
                .DescribeCreated("X", autoActivate: true));
        Assert.Equal("Created 'X', but CE did not enable it: CE gave no reason",
            new AobMakerResult(AobMakerOutcome.Ok, null, Activated: false).DescribeCreated("X", autoActivate: true));

        string unknown = new AobMakerResult(AobMakerOutcome.Ok).DescribeCreated("X", autoActivate: true);
        Assert.Contains("does not report", unknown);
        Assert.DoesNotContain("CE enabled it.", unknown);

        Assert.Contains("CE enabled it.",
            new AobMakerResult(AobMakerOutcome.Ok, null, Activated: true).DescribeCreated("X", autoActivate: true));
        Assert.Contains("not enabled",
            new AobMakerResult(AobMakerOutcome.Ok).DescribeCreated("X", autoActivate: false));
    }

    // ---------- outcomes ------------------------------------------------

    [Fact]
    public async Task Sync03_Refusal_CarriesThePluginsText()
    {
        await using var server = RawPipeServer.Replying("{\"type\":\"R\",\"success\":false,\"message\":\"no CE table\"}");
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.CreateAAScriptAsync("d", Script, ct: Ct);

        Assert.Equal(AobMakerOutcome.Refused, r.Outcome);
        Assert.Contains("no CE table", r.DescribeFailure());
        Assert.DoesNotContain("pipe unavailable", r.DescribeFailure());
        Assert.False(r.MayHaveTakenEffect);
        Assert.True(bridge.IsAvailable);
    }

    [Fact]
    public async Task Sync03_Timeout_SaysCheckCe_AndTheRequestIsSentOnce()
    {
        await using var server = new RawPipeServer(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        using AobMakerBridge bridge = Bridge(server, Fast);

        AobMakerResult r = await bridge.CreateAAScriptAsync("d", Script, autoActivate: true, ct: Ct);

        Assert.Equal(AobMakerOutcome.TimedOut, r.Outcome);
        Assert.True(r.MayHaveTakenEffect);
        Assert.Contains("check CE before retrying", r.DescribeFailure());
        await Task.Delay(300, Ct);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Sync03_ANavigationThatTimesOut_HasNothingToCheckFor()
    {
        await using var server = new RawPipeServer(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        using AobMakerBridge bridge = Bridge(server, Fast);

        AobMakerResult r = await bridge.NavigateHexViewAsync("1000", Ct);

        Assert.Equal(AobMakerOutcome.TimedOut, r.Outcome);
        Assert.False(r.MayHaveTakenEffect);
    }

    [Fact]
    public async Task Sync03_ActivationHasItsOwnDeadline()
    {
        Assert.True(new AobMakerBridge.Timeouts().Activate >= 30_000);

        await using var server = new RawPipeServer(async (_, ct) =>
        {
            await Task.Delay(400, ct);
            return "{\"type\":\"R\",\"success\":true,\"activated\":true}";
        });
        using AobMakerBridge bridge = Bridge(server, new AobMakerBridge.Timeouts { Short = 100, Create = 100, Activate = 20_000 });

        Assert.True((await bridge.CreateAAScriptAsync("d", Script, autoActivate: true, ct: Ct)).Activated);
        Assert.Equal(AobMakerOutcome.TimedOut, (await bridge.CreateAAScriptAsync("d", Script, autoActivate: false, ct: Ct)).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("this is not json")]
    public async Task Sync03_NoUsableReply_SaysCheckCe(string? reply)
    {
        await using var server = RawPipeServer.Replying(reply);
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.CreateAAScriptAsync("d", Script, ct: Ct);

        Assert.Equal(AobMakerOutcome.NoReply, r.Outcome);
        Assert.Contains("check CE before retrying", r.DescribeFailure());
    }

    [Fact]
    public async Task Sync03_APipeAnotherClientHolds_IsBusy_NotAbsent()
    {
        string name = $"AobMakerTest_{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var other = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task accepted = server.WaitForConnectionAsync(Ct);
        await other.ConnectAsync(2000, Ct);
        await accepted;
        using var bridge = new AobMakerBridge(logger: null, name, connectTimeoutMs: 200);

        AobMakerResult r = await bridge.CreateAAScriptAsync("d", Script, ct: Ct);

        Assert.Equal(AobMakerOutcome.Busy, r.Outcome);
        Assert.False(r.MayHaveTakenEffect);
        Assert.DoesNotContain("pipe unavailable", r.DescribeFailure());
        Assert.True(bridge.IsAvailable);
        Assert.True(await bridge.CheckAvailabilityAsync(Ct));
    }

    [Fact]
    public async Task Sync03_AnOversizeRequest_IsNotSent()
    {
        await using var server = RawPipeServer.Replying(Ok);
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.InjectTableFileAsync("a.lua", new string('x', AobMakerPipe.MaxMessageSize), Ct);

        Assert.Equal(AobMakerOutcome.NotSent, r.Outcome);
        Assert.Contains("10,485,760", r.DescribeFailure().Replace('.', ','));
        Assert.Equal(0, server.Connections);
    }

    // ---------- overlap and cancellation --------------------------------

    [Fact]
    public async Task Sync06_AProbeDuringAnInject_WaitsForIt_AndDoesNotCutItOff()
    {
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var server = new RawPipeServer(async (_, ct) =>
        {
            reached.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Ok;
        });
        using var bridge = new AobMakerBridge(logger: null, server.Name, connectTimeoutMs: 50);

        Task<AobMakerResult> inject = bridge.InjectTableFileAsync("a.lua", "-- x", Ct);
        await reached.Task.WaitAsync(Ct);
        Task<bool> probe = bridge.CheckAvailabilityAsync(Ct);
        await Task.Delay(150, Ct);
        Assert.False(probe.IsCompleted);
        Assert.False(inject.IsCompleted);

        release.SetResult();

        Assert.True((await inject).Ok);
        Assert.True(await probe);
    }

    [Fact]
    public async Task Sync06_ManyOverlappingRequests_AllGetTheirOwnReply()
    {
        await using var server = new RawPipeServer((request, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(request);
            string tag = doc.RootElement.TryGetProperty("fileName", out JsonElement f) ? f.GetString()!
                       : doc.RootElement.GetProperty("description").GetString()!;
            return Task.FromResult<string?>($"{{\"type\":\"R\",\"success\":true,\"message\":\"{tag}\"}}");
        });
        using var bridge = new AobMakerBridge(logger: null, server.Name, connectTimeoutMs: 10_000);

        var all = Enumerable.Range(0, 8).Select(async i =>
        {
            string tag = $"r{i}";
            AobMakerResult r = i % 2 == 0
                ? await bridge.InjectTableFileAsync(tag, "-- x", Ct)
                : await bridge.CreateAAScriptAsync(tag, Script, ct: Ct);
            return r.Ok && r.Message == tag;
        });

        Assert.All(await Task.WhenAll(all), Assert.True);
    }

    [Fact]
    public async Task Sync06_CancellingARequest_AndAWaiter_LeavesThePipeUsable()
    {
        int calls = 0;
        var reached = new TaskCompletionSource();
        await using var server = new RawPipeServer(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return Ok;
            reached.SetResult();
            // The plugin keeps working on a request its client gave up on.
            await Task.Delay(300, ct);
            return Ok;
        });
        using var bridge = new AobMakerBridge(logger: null, server.Name, connectTimeoutMs: 10_000);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();

        Task<AobMakerResult> running = bridge.CreateAAScriptAsync("a", Script, autoActivate: true, ct: first.Token);
        await reached.Task.WaitAsync(Ct);
        Task<AobMakerResult> waiting = bridge.InjectTableFileAsync("b.lua", "-- x", second.Token);
        second.Cancel();
        AobMakerResult waited = await waiting;
        Assert.Equal(AobMakerOutcome.Cancelled, waited.Outcome);
        Assert.False(waited.MayHaveTakenEffect);

        first.Cancel();
        AobMakerResult cancelled = await running;
        Assert.Equal(AobMakerOutcome.Cancelled, cancelled.Outcome);
        Assert.Contains("check CE before retrying", cancelled.DescribeFailure());

        Assert.True((await bridge.CreateAAScriptAsync("c", Script, ct: Ct)).Ok);
    }

    [Fact]
    public async Task Sync06_DisposingTheBridge_EndsARequestInFlight()
    {
        var reached = new TaskCompletionSource();
        await using var server = new RawPipeServer(async (_, ct) =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        AobMakerBridge bridge = Bridge(server);
        Task<AobMakerResult> running = bridge.CreateAAScriptAsync("a", Script, ct: Ct);
        await reached.Task.WaitAsync(Ct);

        bridge.Dispose();

        Assert.Equal(AobMakerOutcome.Cancelled, (await running.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Outcome);
        Assert.Equal(AobMakerOutcome.Cancelled, (await bridge.CreateAAScriptAsync("b", Script, ct: Ct)).Outcome);
    }

    // ---------- record tree ---------------------------------------------

    private static readonly CeRecordNode[] StringTree =
    {
        new() { Description = "root", Script = "[ENABLE]\r\n[DISABLE]\r\n", Collapsed = true },
        new()
        {
            Parent = 0, Description = "name", Address = "Sym", Type = "String",
            Offsets = new[] { 0x14, 0x28 }, Length = 64, Unicode = true,
        },
    };

    private static string Begin(params string[] features) =>
        "{\"type\":\"CreateRecordTreeBeginResult\",\"success\":true,\"batchId\":\"batch_7\""
        + (features.Length == 0 ? "" : $",\"features\":[{string.Join(',', features.Select(f => $"\"{f}\""))}]") + "}";

    private const string ChunkOk = "{\"type\":\"CreateRecordTreeChunkResult\",\"success\":true,\"created\":2}";
    private const string EndOk = "{\"type\":\"CreateRecordTreeEndResult\",\"success\":true,\"totalCreated\":2}";

    [Theory]
    [InlineData(false, "[ENABLE]\r\n[DISABLE]")]
    [InlineData(true, "[ENABLE]\r\n[DISABLE]\r\n")]
    public async Task Sync17_RecordTree_SendsTheStringWithItsLength(bool verbatim, string expectedScript)
    {
        await using var server = RawPipeServer.Replying(
            verbatim ? Begin(AobMakerBridge.FeatureScriptVerbatim) : Begin(), ChunkOk, EndOk);
        using AobMakerBridge bridge = Bridge(server);

        Assert.True((await bridge.CreateRecordTreeAsync("root", StringTree, Ct)).Ok);

        Assert.Equal(3, server.Requests.Count);
        string chunk = server.Requests[1];
        // Builds before v20260930 need the envelope first and no space after a colon.
        Assert.StartsWith("{\"type\":\"CreateRecordTreeChunk\",\"batchId\":\"batch_7\",\"seq\":0,\"nodes\":[{\"id\":0,", chunk);
        Assert.DoesNotContain("null", chunk);
        using JsonDocument doc = JsonDocument.Parse(chunk);
        JsonElement root = doc.RootElement.GetProperty("nodes")[0];
        Assert.Equal(expectedScript, root.GetProperty("script").GetString());
        Assert.True(root.GetProperty("collapsed").GetBoolean());
        Assert.False(root.TryGetProperty("parent", out _));
        JsonElement str = doc.RootElement.GetProperty("nodes")[1];
        Assert.Equal(0, str.GetProperty("parent").GetInt32());
        Assert.Equal("Sym", str.GetProperty("addr").GetString());
        Assert.Equal("String", str.GetProperty("type").GetString());
        Assert.Equal(64, str.GetProperty("length").GetInt32());
        Assert.True(str.GetProperty("unicode").GetBoolean());
        Assert.Equal(new[] { 0x14, 0x28 }, str.GetProperty("offsets").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Contains("\"CreateRecordTreeEnd\"", server.Requests[2]);
        Assert.Contains("\"batch_7\"", server.Requests[2]);
    }

    [Fact]
    public async Task Sync17_AnOldPlugin_IsNotSupported_AndNothingElseIsSent()
    {
        await using var server = RawPipeServer.Replying("{\"type\":\"Error\",\"success\":false,\"message\":\"Unknown type\"}");
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.CreateRecordTreeAsync("root", StringTree, Ct);

        Assert.Equal(AobMakerOutcome.NotSupported, r.Outcome);
        Assert.False(r.MayHaveTakenEffect);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Sync17_APartialTree_SaysHowMuchIsInCe_AndEndsTheBatchOnce()
    {
        await using var server = RawPipeServer.Replying(Begin(),
            "{\"type\":\"CreateRecordTreeChunkResult\",\"success\":false,\"created\":1,\"message\":\"boom\"}",
            "{\"type\":\"CreateRecordTreeEndResult\",\"success\":true,\"totalCreated\":1}");
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.CreateRecordTreeAsync("root", StringTree, Ct);

        Assert.Equal(AobMakerOutcome.Refused, r.Outcome);
        Assert.Contains("boom", r.Message);
        Assert.Contains("1 of 2", r.Message);
        Assert.Equal(3, server.Requests.Count);
    }

    [Theory]
    [InlineData(0, "none of the 2")]
    [InlineData(1, "1 of 2")]
    public async Task RecordTree_AChunkThatClaimsSuccess_IsCheckedAgainstWhatCeBuilt(int built, string expected)
    {
        // A plugin before v20260910 answers with the number sent, whatever happened.
        await using var server = RawPipeServer.Replying(Begin(), ChunkOk,
            $"{{\"type\":\"CreateRecordTreeEndResult\",\"success\":true,\"totalCreated\":{built}}}");
        using AobMakerBridge bridge = Bridge(server);

        AobMakerResult r = await bridge.CreateRecordTreeAsync("root", StringTree, Ct);

        Assert.Equal(AobMakerOutcome.Refused, r.Outcome);
        Assert.Contains(expected, r.Message);
        Assert.Contains(expected, r.DescribeFailure());
    }

    [Fact]
    public async Task RecordTree_WhenEndDoesNotAnswer_TheChunksNumberCounts()
    {
        await using var server = RawPipeServer.Replying(Begin(), ChunkOk, null);
        using AobMakerBridge bridge = Bridge(server);
        Assert.True((await bridge.CreateRecordTreeAsync("root", StringTree, Ct)).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordTree_AnArrayOfByte_IsSentWithItsLength_OrAsTheScalarInsideIt(bool supported)
    {
        await using var server = RawPipeServer.Replying(
            supported ? Begin(AobMakerBridge.FeatureByteLength) : Begin(), ChunkOk, EndOk);
        using AobMakerBridge bridge = Bridge(server);
        var tree = new[]
        {
            new CeRecordNode { Description = "root", Script = "[ENABLE]" },
            new CeRecordNode
            {
                Parent = 0, Description = "v", Address = "Sym", Type = "Array of byte", ByteLength = 5, ScalarType = "4 Bytes",
            },
        };
        Assert.True((await bridge.CreateRecordTreeAsync("root", tree, Ct)).Ok);

        using JsonDocument doc = JsonDocument.Parse(server.Requests[1]);
        JsonElement node = doc.RootElement.GetProperty("nodes")[1];
        Assert.Equal(supported ? "Array of byte" : "4 Bytes", node.GetProperty("type").GetString());
        Assert.Equal(supported, node.TryGetProperty("byteLength", out JsonElement len));
        if (supported) Assert.Equal(5, len.GetInt32());
        Assert.True(node.GetProperty("hex").GetBoolean());
    }

    [Fact]
    public async Task Sync17_CancellingTheTree_StillEndsTheBatch()
    {
        using var cts = new CancellationTokenSource();
        await using var server = new RawPipeServer(async (request, ct) =>
        {
            if (request.Contains("TreeBegin")) return Begin();
            if (request.Contains("TreeEnd")) return EndOk;
            cts.Cancel();
            await Task.Delay(100, ct);
            return null;
        });
        using var bridge = new AobMakerBridge(logger: null, server.Name, connectTimeoutMs: 5000);

        AobMakerResult r = await bridge.CreateRecordTreeAsync("root", StringTree, cts.Token);

        Assert.Equal(AobMakerOutcome.Cancelled, r.Outcome);
        Assert.True(r.MayHaveTakenEffect);
        Assert.Single(server.Requests, q => q.Contains("CreateRecordTreeEnd"));
    }

    // ---------- standalone app ------------------------------------------

    [Theory]
    [InlineData("{\"type\":\"GenerateAobResult\",\"success\":false,\"message\":\"Rejected: lower integrity level\"}", GenerateAobFailure.Rejected)]
    [InlineData("{\"type\":\"GenerateAobResult\",\"message\":\"Rejected: x\"}", GenerateAobFailure.Rejected)]
    [InlineData("{\"type\":\"GenerateAobResult\",\"success\":false,\"message\":\"Not code: address 0x1\"}", GenerateAobFailure.NotCode)]
    [InlineData("{\"type\":\"GenerateAobResult\",\"success\":false,\"message\":\"AOB matched 0 results\"}", GenerateAobFailure.Failed)]
    [InlineData("{\"type\":\"GenerateAobResult\",\"success\":true}", GenerateAobFailure.Failed)]
    [InlineData(null, GenerateAobFailure.NoReply)]
    [InlineData("nope", GenerateAobFailure.NoReply)]
    public async Task Sync01_GenerateAob_NamesTheFailure(string? reply, GenerateAobFailure expected)
    {
        await using var server = RawPipeServer.Replying(reply);
        using var app = new AobMakerAppClient(logger: null, server.Name);

        GenerateAobResult r = await app.GenerateAobAsync("GameAssembly.dll", "0x1", ct: Ct);

        Assert.False(r.Success);
        Assert.Equal(expected, r.Failure);
    }

    [Fact]
    public void Sync01_Rejected_AdvisesTheSameElevation_AndQuotesTheApp()
    {
        string text = GenerateAobResult.Fail(GenerateAobFailure.Rejected, "Rejected: integrity level").DescribeFailure();
        Assert.Contains("same elevation", text);
        Assert.Contains("Rejected: integrity level", text);
    }

    [Fact]
    public async Task Sync01_AnAppThatIsNotThere_OrTimesOut_IsNamedToo()
    {
        using var absent = new AobMakerAppClient(logger: null, $"AobMakerTest_{Guid.NewGuid():N}", connectTimeoutMs: 100);
        Assert.Equal(GenerateAobFailure.NotRunning, (await absent.GenerateAobAsync("m", "0x1", ct: Ct)).Failure);

        await using var server = new RawPipeServer(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        using var slow = new AobMakerAppClient(logger: null, server.Name, generateTimeoutMs: 150);
        Assert.Equal(GenerateAobFailure.TimedOut, (await slow.GenerateAobAsync("m", "0x1", ct: Ct)).Failure);
    }

    [Fact]
    public async Task Sync06_AnAppProbeDuringAScan_DoesNotCutItOff()
    {
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var server = new RawPipeServer(async (_, ct) =>
        {
            reached.TrySetResult();
            await release.Task.WaitAsync(ct);
            return "{\"type\":\"GenerateAobResult\",\"success\":true,\"aob\":\"90\",\"matchCount\":1}";
        });
        using var app = new AobMakerAppClient(logger: null, server.Name, connectTimeoutMs: 50);

        Task<GenerateAobResult> scan = app.GenerateAobAsync("m", "0x1", ct: Ct);
        await reached.Task.WaitAsync(Ct);
        Task<bool> probe = app.CheckAvailabilityAsync(Ct);
        await Task.Delay(150, Ct);
        Assert.False(probe.IsCompleted);
        release.SetResult();

        Assert.Equal("90", (await scan).Aob);
        Assert.True(await probe);
    }
}
