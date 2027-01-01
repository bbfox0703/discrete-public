// AobMakerCallerTests.cs — what the view models tell the user about a push to CE, an
// AOB request, and a clipboard write.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class AobMakerCallerTests : IDisposable
{
    private const string Il2cppPattern =
        "{\"address\":\"0x7FF600001000\",\"pattern\":\"48 89 5C 24 08\",\"moduleName\":\"GameAssembly.dll\",\"moduleOffset\":\"0x1000\"}";
    private const string MonoPattern =
        "{\"address\":\"0x1F000001000\",\"pattern\":\"48 89 5C 24 08\",\"moduleName\":\"\",\"moduleOffset\":\"0x0\"}";

    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "AobMakerCallerTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public AobMakerCallerTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MethodOverloadsViewModel Overloads(BackendAdapter backend, IAobMakerBridge bridge,
                                               IAobMakerAppClient? app = null, int rows = 1, bool autoActivate = false)
    {
        var vm = new MethodOverloadsViewModel(backend, _logger, "Assembly-CSharp", "Game", "Hero", "Hit",
            bridge, supportsSignatureMatch: true, aobMakerApp: app, autoActivateInCe: autoActivate);
        for (int i = 0; i < rows; ++i)
        {
            vm.Overloads.Add(new MethodOverloadRow(new MethodOverloadEntry
            {
                Name = "Hit", Address = $"0x7FF60000{i + 1}000", Compiled = true,
                Signature = $"(System.Int32,{i})", HumanSuffix = $"int{i}", ParamTypes = new() { "System.Int32" },
            }) { IsSelected = true });
        }
        return vm;
    }

    // ---------- unique AOB ----------------------------------------------

    [Fact]
    public async Task Sync01_ARejectedAob_IsNamedInTheStatus_AndAboveTheScript()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern, Il2cppPattern }, Ct);
        var app = new FakeAobMakerApp
        {
            Answer = _ => GenerateAobResult.Fail(GenerateAobFailure.Rejected, "Rejected: lower\r\nintegrity level"),
        };
        var bridge = new FakeAobMakerBridge();
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, bridge, app, rows: 2);

        await vm.CreateAaScriptInCeCommand.ExecuteAsync(null);

        Assert.Contains("same elevation", vm.StatusMessage);
        Assert.Contains("2 of 2", vm.StatusMessage);
        string script = Assert.Single(bridge.Scripts).Script;
        string[] head = script.Split('\n').TakeWhile(l => l.Trim() != "[ENABLE]").ToArray();
        Assert.Equal(2, head.Length);
        Assert.All(head, l => Assert.StartsWith("// WARNING: no unique AOB for Hit", l));
        Assert.Contains("same elevation", head[0]);
        Assert.Contains("aobscanmodule", script);
        // The answer is about the app, so it is not asked again for the second overload.
        Assert.Single(app.Requests);
    }

    [Fact]
    public async Task Sync01_ANotCodeAnswer_IsAboutOneAddress_SoTheNextIsStillAsked()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern, Il2cppPattern }, Ct);
        int n = 0;
        var app = new FakeAobMakerApp
        {
            Answer = _ => n++ == 0
                ? GenerateAobResult.Fail(GenerateAobFailure.NotCode, "Not code: address 0x1")
                : new GenerateAobResult { Success = true, Aob = "AA BB", MatchCount = 1, Module = "GameAssembly.dll" },
        };
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, new FakeAobMakerBridge(), app, rows: 2);
        string? copied = null;
        vm.CopyToClipboardAsync = t => { copied = t; return Task.FromResult(true); };

        await vm.CopyAobScriptCommand.ExecuteAsync(null);

        Assert.Equal(2, app.Requests.Count);
        Assert.Contains("Not code: address 0x1", vm.StatusMessage);
        Assert.Contains("1 of 2", vm.StatusMessage);
        Assert.Contains("AA BB", copied);
        Assert.Contains("// WARNING: no unique AOB", copied);
    }

    [Fact]
    public async Task Sync01_AUniqueAob_LeavesTheScriptAndStatusAlone()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern }, Ct);
        var app = new FakeAobMakerApp { Answer = _ => new GenerateAobResult { Success = true, Aob = "AA BB", MatchCount = 1, Module = "GameAssembly.dll" } };
        var bridge = new FakeAobMakerBridge();
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, bridge, app);

        await vm.CreateAaScriptInCeCommand.ExecuteAsync(null);

        Assert.StartsWith("[ENABLE]", Assert.Single(bridge.Scripts).Script);
        Assert.DoesNotContain("unique AOB", vm.StatusMessage);
    }

    // ---------- push outcome --------------------------------------------

    [Fact]
    public async Task Sync25_APushIsUntickedByDefault_AndTheCheckboxIsHandedOn()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern, MonoPattern }, Ct);
        var bridge = new FakeAobMakerBridge();
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, bridge);
        var saved = new List<bool>();
        vm.AutoActivateChanged = saved.Add;
        Assert.False(vm.AutoActivateInCe);

        await vm.CreateAaScriptInCeCommand.ExecuteAsync(null);
        Assert.False(bridge.Scripts[0].AutoActivate);
        Assert.Contains("not enabled", vm.StatusMessage);

        vm.AutoActivateInCe = true;
        Assert.Equal(new[] { true }, saved);
        await vm.CreateMonoSymbolInCeCommand.ExecuteAsync(null);
        Assert.True(bridge.Scripts[1].AutoActivate);

        Assert.True(Overloads(pipe.Adapter, bridge, autoActivate: true).AutoActivateInCe);
    }

    [Fact]
    public async Task Sync25_TheAutoActivateChoice_IsSaved_AndCloned()
    {
        var store = new UserSettingsStore(Path.Combine(_tempDir, "settings.json"));
        Assert.False((await store.LoadAsync(Ct)).PushAutoActivate);

        await store.SaveAsync(new UserSettings { PushAutoActivate = true }.Clone(), Ct);

        Assert.True((await store.LoadAsync(Ct)).PushAutoActivate);
    }

    [Fact]
    public async Task Sync02_AScriptCeDidNotEnable_IsReportedWithTheReason()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern }, Ct);
        var bridge = new FakeAobMakerBridge
        {
            CreateResult = new AobMakerResult(AobMakerOutcome.Ok, "CE did not activate the script: no match", Activated: false),
        };
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, bridge, autoActivate: true);

        await vm.CreateAaScriptInCeCommand.ExecuteAsync(null);

        Assert.Contains("CE did not enable it: no match", vm.StatusMessage);
    }

    [Theory]
    [InlineData(AobMakerOutcome.Refused, false, "refused: plugin text")]
    [InlineData(AobMakerOutcome.Busy, false, "busy")]
    [InlineData(AobMakerOutcome.TimedOut, true, "check CE before retrying")]
    [InlineData(AobMakerOutcome.Unreachable, false, "pipe unavailable")]
    public async Task Sync03_EveryPush_SaysWhatHappened_AndIsSentOnce(AobMakerOutcome outcome, bool mayHave, string expected)
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern, MonoPattern }, Ct);
        var bridge = new FakeAobMakerBridge { CreateResult = new AobMakerResult(outcome, "plugin text", MayHaveTakenEffect: mayHave) };
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, bridge);

        await vm.CreateAaScriptInCeCommand.ExecuteAsync(null);
        Assert.Contains(expected, vm.StatusMessage);
        await vm.CreateMonoSymbolInCeCommand.ExecuteAsync(null);
        Assert.Contains(expected, vm.StatusMessage);
        Assert.Equal(2, bridge.Scripts.Count);

        AddressLookupViewModel lookup = Lookup(bridge, "System.Int32");
        await lookup.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Contains(expected, lookup.ErrorMessage);
        Assert.Null(lookup.SendStatus);

        var call = new MethodCallViewModel(Disconnected(), _logger, "A", "N", "C", "M", "()", "()",
            Array.Empty<string>(), Array.Empty<string>(), "System.Void", isStatic: true) { AobMaker = bridge };
        await call.SendToCeTableCommand.ExecuteAsync(null);
        Assert.Contains(expected, call.StatusMessage);
    }

    [Fact]
    public async Task Sync03_ANavigationCeRefused_IsNotReportedAsAMissingPipe()
    {
        var bridge = new FakeAobMakerBridge { NavigateResult = new AobMakerResult(AobMakerOutcome.Refused, "bad address") };

        MethodOverloadsViewModel vm = Overloads(Disconnected(), bridge);
        await vm.GoToMethodAddressInCeCommand.ExecuteAsync(vm.Overloads[0]);
        Assert.Contains("bad address", vm.StatusMessage);

        var refs = new FieldReferencesViewModel(Disconnected(), _logger, "A", "N", "C", "f", "System.Int32", false, aobMaker: bridge);
        await refs.GoToMethodHeadInCeCommand.ExecuteAsync(
            new FieldReferenceRowVm("A", "N", "C", "M", "read", "high", "0x1000", "0x1004", "", false));
        Assert.Contains("bad address", refs.ErrorMessage);
        Assert.Equal(2, bridge.Navigations.Count);
    }

    [Fact]
    public async Task Sync03_AWaitingPush_CanBeCancelled_AndLeavesTheWindowUsable()
    {
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern }, Ct);
        var reached = new TaskCompletionSource();
        var bridge = new FakeAobMakerBridge
        {
            OnCreateScript = async ct =>
            {
                reached.SetResult();
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                return new AobMakerResult(AobMakerOutcome.Cancelled, MayHaveTakenEffect: true);
            },
        };
        MethodOverloadsViewModel vm = Overloads(pipe.Adapter, bridge, autoActivate: true);

        Task push = vm.CreateAaScriptInCeCommand.ExecuteAsync(null);
        await reached.Task.WaitAsync(Ct);
        Assert.True(vm.IsPushing);
        vm.CancelPushCommand.Execute(null);
        await push.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Contains("check CE before retrying", vm.StatusMessage);
        Assert.False(vm.IsPushing);
        Assert.False(vm.IsBusy);
    }

    // ---------- string fields -------------------------------------------

    private static BackendAdapter Disconnected() => new(new PipeClient(pipeName: "tests-never-connect"));

    private AddressLookupViewModel Lookup(IAobMakerBridge bridge, string fieldType) =>
        new(Disconnected(), _logger)
        {
            AobMaker = bridge,
            GamePointerSize = 8,
            Result = new WhatIsAtResult
            {
                Found = true, Instance = "0x1000", Class = "Hero", Namespace = "Game", Assembly = "Assembly-CSharp",
                Field = new WhatIsAtField { Name = "name", Type = fieldType, Offset = 0x28, Size = 8 },
            },
        };

    [Fact]
    public async Task Sync17_AStringField_GoesThroughTheRecordTree_WithALength()
    {
        var bridge = new FakeAobMakerBridge();
        AddressLookupViewModel vm = Lookup(bridge, "System.String");

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        Assert.Empty(bridge.ScriptsWithRecords);
        IReadOnlyList<CeRecordNode> nodes = Assert.Single(bridge.Trees).Nodes;
        Assert.Equal(2, nodes.Count);
        Assert.StartsWith("DiscreteAt_Hero_1000_", nodes[1].Address);
        Assert.Contains($"registersymbol({nodes[1].Address})", nodes[0].Script);
        Assert.Equal(0, nodes[1].Parent);
        Assert.Equal("String", nodes[1].Type);
        Assert.Equal(AddressLookupAaScriptGenerator.StringRecordLength, nodes[1].Length);
        Assert.True(nodes[1].Unicode);
        Assert.StartsWith("*", nodes[1].DropDown);
        Assert.True(nodes[1].DropDownReadOnly);
        Assert.DoesNotContain("view only", nodes[1].Description);
        Assert.Contains("view only", nodes[1].NoteWithoutDropDown);
        Assert.Equal(new[] { 0x14, 0x28 }, nodes[1].Offsets);
        Assert.Contains("Created", vm.SendStatus);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Sync17_OtherFields_KeepTheOneCallPath()
    {
        var bridge = new FakeAobMakerBridge();
        await Lookup(bridge, "System.Int32").SendToCeTableCommand.ExecuteAsync(null);

        Assert.Empty(bridge.Trees);
        Assert.Null(Assert.Single(Assert.Single(bridge.ScriptsWithRecords).Records).StringLength);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStructWithoutAScalarWidth_GoesThroughTheRecordTree_WhereThereIsOne(bool oldPlugin)
    {
        var bridge = new FakeAobMakerBridge();
        if (oldPlugin) bridge.TreeResult = new AobMakerResult(AobMakerOutcome.NotSupported, "Unknown type");
        AddressLookupViewModel vm = Lookup(bridge, "Game.Packed");
        vm.Result!.Field!.IsValueType = true;
        vm.Result!.Field!.Size = 5;

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        Assert.Equal(5, Assert.Single(bridge.Trees).Nodes[1].ByteLength);
        if (oldPlugin)
            Assert.Equal(CeValueType.Dword, Assert.Single(Assert.Single(bridge.ScriptsWithRecords).Records).ValueType);
        else
            Assert.Empty(bridge.ScriptsWithRecords);
        Assert.Contains("Created", vm.SendStatus);
        Assert.Null(vm.ErrorMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sync17_AnOldPlugin_GetsCeXmlOnTheClipboard_AndSaysNothingWasCreated(bool clipboardWorks)
    {
        var bridge = new FakeAobMakerBridge { TreeResult = new AobMakerResult(AobMakerOutcome.NotSupported, "Unknown type") };
        AddressLookupViewModel vm = Lookup(bridge, "System.String");
        string? copied = null;
        vm.CopyToClipboardAsync = t => { copied = t; return Task.FromResult(clipboardWorks); };

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        Assert.Contains("nothing was created", vm.ErrorMessage);
        Assert.Contains(AobMakerResult.RecordTreeMinimumVersion, vm.ErrorMessage);
        Assert.Contains(clipboardWorks ? "paste it into CE" : "still holds the previous content", vm.ErrorMessage);
        Assert.Null(vm.SendStatus);
        Assert.NotNull(copied);
        Assert.Empty(bridge.ScriptsWithRecords);
    }

    [Fact]
    public async Task Sync17_AnyOtherTreeFailure_IsNotRetriedInAnotherForm()
    {
        var bridge = new FakeAobMakerBridge { TreeResult = new AobMakerResult(AobMakerOutcome.TimedOut, MayHaveTakenEffect: true) };
        AddressLookupViewModel vm = Lookup(bridge, "System.String");
        vm.CopyToClipboardAsync = _ => throw new InvalidOperationException("must not copy");

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        Assert.Contains("check CE before retrying", vm.ErrorMessage);
        Assert.Empty(bridge.ScriptsWithRecords);
    }

    [Theory]
    [InlineData(8, "14")]
    [InlineData(4, "C")]
    public void Sync17_TheCeXml_IsAReadableZeroTerminatedUnicodeString(int pointerSize, string charsOffset)
    {
        AddressLookupAaPayload payload = AddressLookupAaScriptGenerator.Build(new AddressLookupRequest
        {
            Instance = "0x1000", ClassName = "List<A&B>", PointerSize = pointerSize,
            Field = new AddressLookupField { Name = "name", Type = "System.String", Offset = 0x28, Size = pointerSize },
        });
        Assert.True(payload.NeedsRecordTree);

        XElement root = XDocument.Parse(payload.ToCeXml()).Root!.Element("CheatEntries")!.Element("CheatEntry")!;
        Assert.Equal("Auto Assembler Script", root.Element("VariableType")!.Value);
        Assert.Contains("registersymbol(", root.Element("AssemblerScript")!.Value);
        XElement str = root.Element("CheatEntries")!.Element("CheatEntry")!;
        Assert.Equal("String", str.Element("VariableType")!.Value);
        Assert.Equal("64", str.Element("Length")!.Value);
        Assert.Equal("1", str.Element("Unicode")!.Value);
        Assert.Equal("1", str.Element("ZeroTerminate")!.Value);
        Assert.Equal("1", str.Element("DropDownList")!.Attribute("ReadOnly")!.Value);
        Assert.Equal(new[] { charsOffset, "28" }, str.Element("Offsets")!.Elements("Offset").Select(o => o.Value));
        Assert.Contains("view only", str.Element("Description")!.Value);
    }

    // ---------- clipboard -----------------------------------------------

    [Fact]
    public async Task Sync13_AWrite_IsRetriedABoundedNumberOfTimes()
    {
        int calls = 0;
        Assert.True(await ClipboardCopy.WriteAsync(() =>
            ++calls < 3 ? throw new TimeoutException() : Task.CompletedTask, retryDelayMs: 1));
        Assert.Equal(3, calls);

        calls = 0;
        Assert.False(await ClipboardCopy.WriteAsync(() => { ++calls; throw new TimeoutException(); }, retryDelayMs: 1));
        Assert.Equal(3, calls);

        Assert.False(await ClipboardCopy.WriteAsync(null));
    }

    [Fact]
    public async Task Sync13_ALaterCopyTakesBackOnlyTheClipboardError()
    {
        string? error = null;
        await ClipboardCopy.ReportAsync(_ => Task.FromResult(false), "x", () => error, e => error = e);
        Assert.Equal(ClipboardCopy.FailedText, error);
        await ClipboardCopy.ReportAsync(_ => Task.FromResult(true), "x", () => error, e => error = e);
        Assert.Null(error);

        error = "something else";
        await ClipboardCopy.ReportAsync(_ => Task.FromResult(true), "x", () => error, e => error = e);
        Assert.Equal("something else", error);
    }

    [Fact]
    public async Task Sync13_NoViewModelClaimsACopyTheClipboardRefused()
    {
        static Task<bool> Refuse(string _) => Task.FromResult(false);
        await using var pipe = await TeleportFakePipe.StartAsync(new[] { Il2cppPattern, MonoPattern }, Ct);

        MethodOverloadsViewModel overloads = Overloads(pipe.Adapter, new FakeAobMakerBridge());
        overloads.CopyToClipboardAsync = Refuse;
        foreach (var command in new[] { overloads.CopyAobScriptCommand, overloads.CopyMonoSymbolScriptCommand,
                                        overloads.CopyRegisterSymbolScriptCommand, overloads.CopyAddressesCommand })
        {
            overloads.StatusMessage = null;
            await command.ExecuteAsync(null);
            Assert.Equal(ClipboardCopy.FailedText, overloads.StatusMessage);
        }

        AddressLookupViewModel lookup = Lookup(new FakeAobMakerBridge(), "System.Int32");
        lookup.CopyToClipboardAsync = Refuse;
        await lookup.CopyInstanceAddrCommand.ExecuteAsync(null);
        Assert.Equal(ClipboardCopy.FailedText, lookup.ErrorMessage);

        var refs = new FieldReferencesViewModel(Disconnected(), _logger, "A", "N", "C", "f", "System.Int32", false)
        { CopyToClipboardAsync = Refuse };
        var refRow = new FieldReferenceRowVm("A", "N", "C", "M", "read", "high", "0x1000", "0x1004", "", false);
        foreach (var command in new[] { refs.CopyClassCommand, refs.CopyMethodCommand, refs.CopyAddressCommand, refs.CopyHitAddressCommand })
        {
            refs.ErrorMessage = null;
            await command.ExecuteAsync(refRow);
            Assert.Equal(ClipboardCopy.FailedText, refs.ErrorMessage);
        }

        var live = new LiveInspectionViewModel(Disconnected(), _logger) { CopyToClipboardAsync = Refuse };
        live.ClassPointer = "0x1000";
        await live.CopyClassAddressCommand.ExecuteAsync(null);
        Assert.Equal(ClipboardCopy.FailedText, live.ErrorMessage);
    }
}
