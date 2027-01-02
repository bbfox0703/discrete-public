// CopyActionFeedbackTests — copy and CE actions that did nothing without saying
// why, and the Inspector rows they act on (dev-log COPY-CE-ACTIONS-2026-12-13).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class CopyActionFeedbackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "CopyActionFeedbackTests_" + Guid.NewGuid().ToString("N"));

    public CopyActionFeedbackTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private FileLogger Logger() => new(Path.Combine(_tempDir, "logs-" + Guid.NewGuid().ToString("N")));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("0x", true)]
    [InlineData("0x00000000", true)]
    [InlineData("0x0000000000000000", true)]
    [InlineData("0X0", true)]
    [InlineData("0x0000000000001000", false)]
    [InlineData("0x00001000", false)]
    public void IsNullPointer_AnyWidth(string? hex, bool expected) =>
        Assert.Equal(expected, InstanceFieldClassifier.IsNullPointer(hex));

    private static WalkedFieldNode Slot(string? ptr) =>
        WalkedFieldNode.FromArrayElement(
            new WalkedArrayElement { Index = 63, Address = "0x0000000000002000", Ptr = ptr },
            "Game.NamedCompletion", isPointerArray: true, indent: 1, actions: new WalkedFieldActions());

    [Fact]
    public void NullReferenceSlot_IsALeaf()
    {
        WalkedFieldNode nul = Slot("0x0000000000000000");
        Assert.Equal(WalkedFieldKind.ArraySlotLeaf, nul.Kind);
        Assert.False(nul.CanExpand);
        Assert.False(nul.CanCopyPtr);

        Assert.False(Slot("0x00000000").CanExpand);

        WalkedFieldNode live = Slot("0x0000000000003000");
        Assert.Equal(WalkedFieldKind.ArraySlotPointer, live.Kind);
        Assert.True(live.CanExpand);
    }

    [Fact]
    public void EnumSlot_IsALeafWithItsValue()
    {
        using var three = JsonDocument.Parse("3");
        WalkedFieldNode Element(bool isEnum) => WalkedFieldNode.FromArrayElement(
            new WalkedArrayElement { Index = 0, Address = "0x0000000000002000", Value = three.RootElement.Clone() },
            "Game.Rarity", isPointerArray: false, indent: 1, actions: new WalkedFieldActions(),
            elementSize: 1, isEnum: isEnum, underlyingType: isEnum ? "System.Byte" : null);

        WalkedFieldNode slot = Element(isEnum: true);
        Assert.Equal(WalkedFieldKind.ArraySlotLeaf, slot.Kind);
        Assert.False(slot.CanExpand);
        Assert.Contains("3", slot.DisplayValue);
        Assert.True(Element(isEnum: false).CanExpand);   // a struct opens
    }

    [Fact]
    public void Preview_FirstLineCutAndLineCount()
    {
        Assert.Equal("0x1000", CopyToast.Preview("0x1000"));
        Assert.Equal("(empty)", CopyToast.Preview(""));
        Assert.Equal("<?xml version=\"1.0\"?> (3 lines)", CopyToast.Preview("<?xml version=\"1.0\"?>\r\n<a/>\r\n<b/>\r\n"));
        string longLine = new('x', CopyToast.PreviewMaxChars + 10);
        Assert.Equal(new string('x', CopyToast.PreviewMaxChars) + "…", CopyToast.Preview(longLine));
    }

    [Fact]
    public async Task NothingCopiedMessage_GoesAwayOnTheNextCopy()
    {
        string? error = ClipboardCopy.NothingCopiedPrefix + "that cell is empty.";
        await ClipboardCopy.ReportAsync(_ => Task.FromResult(true), "x", () => error, e => error = e);
        Assert.Null(error);
    }

    private static string WalkJson(params string[] names) =>
        "{\"depth\":1,\"count\":" + names.Length + ",\"fields\":["
        + string.Join(",", names.Select((n, i) =>
            $"{{\"name\":\"{n}\",\"type\":\"System.Int32\",\"offset\":{0x10 + 4 * i},"
            + $"\"from\":\"Player\",\"address\":\"0x{0x1010 + 4 * i:X16}\",\"value\":{i}}}"))
        + "]}";

    private async Task<(LiveInspectionViewModel vm, TeleportFakePipe pipe)> WalkedVmAsync(int walks)
    {
        string json = WalkJson("a", "b", "c");
        TeleportFakePipe pipe = await TeleportFakePipe.StartAsync(Enumerable.Repeat(json, walks).ToArray(), Ct);
        var vm = new LiveInspectionViewModel(pipe.Adapter, Logger());
        vm.SetTarget("Assembly-CSharp", "", "Player");
        vm.SelectedInstance = new InstanceItem(0, "0x0000000000001000");
        for (int i = 0; i < 200 && (vm.Fields.Count == 0 || vm.IsLoadingWalk); i++)
            await Task.Delay(10, Ct);
        Assert.Equal(3, vm.Fields.Count);
        return (vm, pipe);
    }

    [Fact]
    public async Task Rewalk_KeepsTheSelectedRows()
    {
        var (vm, pipe) = await WalkedVmAsync(walks: 2);
        await using (pipe)
        {
            IReadOnlyList<WalkedFieldNode>? reselected = null;
            WalkedFieldNode a = vm.Fields[0], c = vm.Fields[2];
            vm.SelectedNode = c;
            vm.GetSelectedNodes = () => new[] { a, c };
            vm.SelectFieldNodes = nodes => reselected = nodes;

            await vm.RefreshWalkCommand.ExecuteAsync(null);

            Assert.NotSame(c, vm.SelectedNode);
            Assert.Equal("c", vm.SelectedNode?.Name);
            Assert.NotNull(reselected);
            Assert.Equal(new[] { "c", "a" }, reselected!.Select(n => n.Name));
        }
    }

    [Fact]
    public void AutoRefreshHold_Nests()
    {
        var vm = new LiveInspectionViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), Logger());
        Assert.False(vm.IsAutoRefreshHeld);
        vm.HoldAutoRefresh(true);
        vm.HoldAutoRefresh(true);
        vm.HoldAutoRefresh(false);
        Assert.True(vm.IsAutoRefreshHeld);
        vm.HoldAutoRefresh(false);
        Assert.False(vm.IsAutoRefreshHeld);
        vm.HoldAutoRefresh(false);
        vm.HoldAutoRefresh(true);
        Assert.True(vm.IsAutoRefreshHeld);
    }

    [Fact]
    public async Task CopyCeField_WithNoAddressableRow_SaysSo()
    {
        var vm = new LiveInspectionViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), Logger())
        {
            CopyToClipboardAsync = _ => Task.FromResult(true),
        };
        vm.SelectedNode = WalkedFieldNode.FromArrayElement(
            new WalkedArrayElement { Index = 0 }, "System.Int32", isPointerArray: false, indent: 0,
            actions: new WalkedFieldActions());
        await vm.CopyCeFieldNodeCommand.ExecuteAsync(null);
        Assert.Contains("no address", vm.CopyCeXmlProgress);
    }

    [Theory]
    [InlineData("UnityEngine", "UnityEngine.CoreModule", "UnityEngine.CoreModule", "UnityEngine")]
    [InlineData("", "Assembly-CSharp-firstpass", "Assembly-CSharp-firstpass", "")]   // the global namespace is an answer
    [InlineData(null, null, "Assembly-CSharp", "Game")]                                // an older DLL
    public void DeclaringClass_OfAnInheritedField_IsWhereItIsDeclared(
        string? fromNamespace, string? fromAssembly, string assembly, string ns)
    {
        var node = new WalkedFieldNode("m_Id", "System.Int32", 16, "Base", "0x10", "1", null, 0, WalkedFieldKind.Leaf, "0x10",
            actions: null, source: new WalkedField { Name = "m_Id", From = "Base", FromNamespace = fromNamespace, FromAssembly = fromAssembly });
        Assert.Equal((assembly, ns, "Base"), node.DeclaringClassOr("Assembly-CSharp", "Game", "Hero"));
    }

    [Fact]
    public void DeclaringClass_OfAnArraySlot_IsTheTarget()
        => Assert.Equal(("Assembly-CSharp", "Game", "Hero"),
            new WalkedFieldNode("[0]", "System.Int32", -1, "", "0x10", "1", null, 1, WalkedFieldKind.Leaf, "0x10", actions: null)
                .DeclaringClassOr("Assembly-CSharp", "Game", "Hero"));
}
