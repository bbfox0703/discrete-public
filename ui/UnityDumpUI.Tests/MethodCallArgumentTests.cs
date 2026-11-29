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

    private sealed class CapturingBridge : IAobMakerBridge
    {
        public string? Script { get; private set; }
        public bool IsAvailable => true;
#pragma warning disable CS0067 // required by the interface
        public event EventHandler<bool>? AvailabilityChanged;
#pragma warning restore CS0067
        public Task<bool> CheckAvailabilityAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<(bool Ok, string? ErrorMessage)> InjectTableFileAsync(string f, string c, CancellationToken ct = default)
            => Task.FromResult((true, (string?)null));
        public Task<bool> CreateAAScriptAsync(string d, string script, bool a = false, CancellationToken ct = default)
        {
            Script = script;
            return Task.FromResult(true);
        }
        public Task<bool> NavigateHexViewAsync(string a, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> NavigateDisassemblerAsync(string a, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CreateMemoryRecordAsync(string d, string a, CeValueType v, bool s = false, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CreateAAScriptWithRecordsAsync(string d, string s, IReadOnlyList<AaScriptChildRecord> r, bool aa = false, bool hc = true, CancellationToken ct = default) => Task.FromResult(true);
    }

    [Theory]
    [InlineData("System.Int32", "10", "argInt32(10)")]
    [InlineData("System.Byte",  "10", "argByte(10)")]
    [InlineData("System.UInt64", "18446744073709551615", "argUInt64(0xFFFFFFFFFFFFFFFF)")]
    public async Task SendToCe_EnumParameter_IsSentAsItsUnderlyingType(string underlying, string wire, string expected)
    {
        var bridge = new CapturingBridge();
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

        Assert.NotNull(bridge.Script);
        Assert.Contains(expected, bridge.Script);
        Assert.DoesNotContain("argAddress", bridge.Script);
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
