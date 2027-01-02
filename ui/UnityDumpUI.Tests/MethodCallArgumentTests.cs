// MethodCallArgumentTests.cs — what a method-call argument row becomes: on the wire
// (CallArgFactory) and in the generated CE table script (Send to CE).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class MethodCallArgumentTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "MethodCallArgumentTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("System.Int32", "10", "argInt32(10)")]
    [InlineData("System.Byte",  "10", "argByte(10)")]
    [InlineData("System.UInt64", "18446744073709551615", "argUInt64(0xFFFFFFFFFFFFFFFF)")]
    public async Task SendToCe_EnumParameter_IsSentAsItsUnderlyingType(string underlying, string wire, string expected)
    {
        var bridge = new FakeAobMakerBridge();
        var vm = new MethodCallViewModel(
            new BackendAdapter(new PipeClient(pipeName: "tests-never-connect")),
            new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "Equip", "(Game.WeaponType)", "(Game.WeaponType)",
            new[] { "Game.WeaponType" }, new[] { "type" }, "System.Void", isStatic: true)
        {
            AobMaker = bridge,
        };
        vm.Params[0].ApplyEnumChoices(
            new[] { new MethodCallEnumChoice("Axe", wire, $"Axe = {wire}") }, underlying);

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        string script = Assert.Single(bridge.Scripts).Script;
        Assert.Contains(expected, script);
        Assert.DoesNotContain("argAddress", script);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendToCe_KeepsTheMainThreadChoice(bool mainThread)
    {
        var bridge = new FakeAobMakerBridge();
        var vm = new MethodCallViewModel(
            new BackendAdapter(new PipeClient(pipeName: "tests-never-connect")),
            new FileLogger(Path.Combine(_tempDir, "logs")),
            "UnityEngine.CoreModule", "UnityEngine", "GameObject", "SetActive", "(System.Boolean)", "(System.Boolean)",
            new[] { "System.Boolean" }, new[] { "value" }, "System.Void", isStatic: false)
        {
            AobMaker = bridge,
            InstanceAddress = "0x1000",
            RunOnMainThread = mainThread,
        };

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        string script = Assert.Single(bridge.Scripts).Script;
        Assert.Contains(mainThread
            ? "  { signatureMatch = '(System.Boolean)', instance = '0x1000', mainThread = true })"
            : "  { signatureMatch = '(System.Boolean)', instance = '0x1000' })", script);
        Assert.Contains("opts.mainThread", Assert.Single(bridge.Files).Content);   // the script it loads knows the option
    }

    // An enum the dialog could not list is typed as its number; an address is not that short.
    [Theory]
    [InlineData("2", "argInt32(2)")]
    [InlineData("-1", "argInt32(-1)")]
    [InlineData("1048576", "argInt32(1048576)")]
    [InlineData("0x2000", "argAddress('0x2000')")]
    [InlineData("16F8CEA0BE0", "argAddress(")]
    [InlineData("1234567890123", "argAddress(")]
    public async Task AnUnlistedEnum_TakesItsNumber(string typed, string expected)
    {
        var bridge = new FakeAobMakerBridge();
        var vm = new MethodCallViewModel(
            new BackendAdapter(new PipeClient(pipeName: "tests-never-connect")),
            new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "Equip", "(Game.Slot<int>.Kind)", "(Game.Slot<int>.Kind)",
            new[] { "Game.Slot<int>.Kind" }, new[] { "kind" }, "System.Void", isStatic: true)
        {
            AobMaker = bridge,
        };
        vm.Params[0].ValueText = typed;

        await vm.SendToCeTableCommand.ExecuteAsync(null);

        Assert.Contains(expected, Assert.Single(bridge.Scripts).Script);
    }

    // For a reference or a pointer a 0 is null, and a short number an x86 address.
    [Theory]
    [InlineData("Game.Item[]", "0")]
    [InlineData("System.Byte*", "0")]
    [InlineData("System.Object", "0")]
    [InlineData("Game.Item", "0")]
    [InlineData("Game.Item", "2345678")]
    public Task ATypeThatIsNoEnum_TakesAnAddress(string type, string typed) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((_, args) => Task.FromResult(
            args.TryGetProperty("name", out var name) && name.GetString() == "Item"
                ? "{\"error\":\"class is not an enum\",\"parent\":\"System.Object\"}"
                : "{\"error\":\"class not found\"}"));
        var bridge = new FakeAobMakerBridge();
        var vm = new MethodCallViewModel(
            game.Adapter, new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "Equip", $"({type})", $"({type})",
            new[] { type }, new[] { "item" }, "System.Void", isStatic: true)
        {
            AobMaker = bridge,
        };
        await vm.InitializeAsync(TestContext.Current.CancellationToken);
        vm.Params[0].ValueText = typed;

        await vm.CallCommand.ExecuteAsync(null);
        await vm.SendToCeTableCommand.ExecuteAsync(null);

        JsonElement sent = game.Seen.Single(s => s.Cmd == "callMethod").Args.GetProperty("args")[0];
        Assert.Equal("address", sent.GetProperty("type").GetString());
        Assert.Contains($"argAddress('{typed}')", Assert.Single(bridge.Scripts).Script);
    });

    [Fact]
    public async Task ANestedEnum_IsLookedUpInsideItsClass()
    {
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => Task.FromResult(
            "{\"underlying_type\":\"System.Byte\",\"count\":1,\"values\":[{\"name\":\"Axe\",\"value\":2}]}"));
        var vm = new MethodCallViewModel(
            game.Adapter, new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "Equip", "(Game.Hero+Weapon)", "(Game.Hero+Weapon)",
            new[] { "Game.Hero+Weapon" }, new[] { "weapon" }, "System.Void", isStatic: true);

        await vm.InitializeAsync(TestContext.Current.CancellationToken);

        Assert.True(game.Seen.TryPeek(out var asked));
        Assert.Equal("Game", asked.Args.GetProperty("namespace").GetString());
        Assert.Equal("Hero/Weapon", asked.Args.GetProperty("name").GetString());
        Assert.Equal(MethodCallEditorKind.Enum, vm.Params[0].EditorKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("99999999999")]
    [InlineData("1.5")]
    public async Task Call_WithTextThatIsNoNumber_IsRefused_NotSentWithTheOldNumber(string typed)
    {
        var vm = new MethodCallViewModel(
            new BackendAdapter(new PipeClient(pipeName: "tests-never-connect")),
            new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "AddGold", "(System.Int32)", "(System.Int32)",
            new[] { "System.Int32" }, new[] { "amount" }, "System.Void", isStatic: true);
        MethodCallParamRow row = Assert.Single(vm.Params);
        Assert.True(row.IsEditorText);   // the box that hands over its text as it is
        row.ValueText = "100";

        row.ValueText = typed;
        await vm.CallCommand.ExecuteAsync(null);

        Assert.Equal("Argument parse failed.", vm.StatusMessage);
        Assert.Contains("amount", vm.ResultError);
    }

    [Theory]
    [InlineData("\"returnType\":\"System.String\",\"returnValue\":null", "(null)", null)]
    [InlineData("\"returnType\":\"System.String\",\"returnValue\":\"\"", "", null)]
    [InlineData("\"returnType\":\"System.String\",\"returnValue\":null,\"note\":\"70000 characters\"",
                "(not shown, see the note)", "70000 characters")]
    [InlineData("\"returnType\":\"System.Single\",\"returnValue\":\"Infinity\"", "Infinity", null)]
    public Task Call_ShowsWhatTheMethodReturned(string reply, string shown, string? note) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => Task.FromResult($"{{\"ok\":true,{reply}}}"));
        var vm = new MethodCallViewModel(
            game.Adapter, new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "Read", "()", "()",
            Array.Empty<string>(), Array.Empty<string>(), "System.String", isStatic: true);

        await vm.CallCommand.ExecuteAsync(null);

        Assert.True(vm.ResultOk);
        Assert.Equal(shown, vm.ResultReturnValue);
        Assert.Equal(note, vm.ResultNote);
    });

    [Theory]
    [InlineData(1.5, "1.5")]
    [InlineData(double.NaN, "\"NaN\"")]
    [InlineData(double.PositiveInfinity, "\"Infinity\"")]
    [InlineData(double.NegativeInfinity, "\"-Infinity\"")]
    public void CallArgFactory_Float_HasAWireFormForEveryValue(double value, string json)
        => Assert.Equal(json, CallArgFactory.Float("float", value).Value.GetRawText());

    [Fact]
    public void CallArgFactory_UInt_IsUnsignedOverTheFullRange()
        => Assert.Equal("18446744073709551615",
                        CallArgFactory.UInt("uint64", ulong.MaxValue).Value.GetRawText());
}
