// MethodCallArgumentTests.cs — what a method-call argument row becomes: on the wire
// (CallArgFactory) and in the generated CE table script (Send to CE).

using System;
using System.Collections.Generic;
using System.IO;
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

    [Fact]
    public async Task Call_WithAnEmptiedNumberBox_IsRefused_NotSentWithTheOldNumber()
    {
        var vm = new MethodCallViewModel(
            new BackendAdapter(new PipeClient(pipeName: "tests-never-connect")),
            new FileLogger(Path.Combine(_tempDir, "logs")),
            "Assembly-CSharp", "Game", "Hero", "AddGold", "(System.Int32)", "(System.Int32)",
            new[] { "System.Int32" }, new[] { "amount" }, "System.Void", isStatic: true);
        MethodCallParamRow row = Assert.Single(vm.Params);
        row.NumericValue = 100;
        Assert.Equal("100", row.ValueText);

        row.NumericValue = null;
        await vm.CallCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, row.ValueText);
        Assert.Equal("Argument parse failed.", vm.StatusMessage);
        Assert.Contains("amount", vm.ResultError);
    }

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
