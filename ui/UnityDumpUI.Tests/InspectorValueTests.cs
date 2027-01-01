// InspectorValueTests — how a decoded value is shown, sorted and edited: numbers by value, a
// float that is no number by its name, a struct by its members.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using UnityDumpUI.Views;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class InspectorValueTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "InspectorValueTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public InspectorValueTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private static readonly WalkedFieldActions NoActions = new();

    private static string ShownAs(string type, string payload) => WalkedFieldNode.FromInstanceField(
        JsonSerializer.Deserialize<WalkedField>($"{{\"name\":\"f\",\"type\":\"{type}\",\"offset\":16,\"address\":\"0x10\",{payload}}}")!,
        0, NoActions).DisplayValue;

    // ---------- Floats without a JSON number

    [Theory]
    [InlineData("\"value\":null,\"value_kind\":\"nan\"", "NaN")]
    [InlineData("\"value\":null,\"value_kind\":\"infinity\"", "Infinity")]
    [InlineData("\"value\":null,\"value_kind\":\"-infinity\"", "-Infinity")]
    [InlineData("\"value\":1.5,\"value_kind\":\"normal\"", "1.5")]
    [InlineData("\"value\":null", "")]   // a DLL that does not say
    public void AFloatThatIsNoNumber_IsNamed(string payload, string shown)
    {
        Assert.Equal(shown, ShownAs("System.Single", payload));
        var element = JsonSerializer.Deserialize<WalkedArrayElement>($"{{\"index\":0,\"address\":\"0x10\",{payload}}}")!;
        WalkedFieldNode slot = WalkedFieldNode.FromArrayElement(element, "System.Single", false, 1, NoActions);
        Assert.Equal(shown, slot.DisplayValue);
        Assert.Equal(element.ValueKind, slot.ToWalkedField().ValueKind);
    }

    private Task WithWindow(string type, string payload, Func<FieldAcrossInstancesViewModel, Task> body) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => Task.FromResult(
            $"{{\"count\":1,\"limit\":256,\"rows\":[{{\"instance\":\"0x1000\",\"fieldAddress\":\"0x1010\",{payload}}}]}}"));
        var vm = new FieldAcrossInstancesViewModel(game.Adapter, _logger, "Asm", "Game", "Enemy", "f", type, 16);
        try
        {
            await vm.RefreshCommand.ExecuteAsync(null);
            await body(vm);
        }
        finally { vm.Cleanup(); }
    });

    [Theory]
    [InlineData("System.Single", "\"value\":null,\"value_kind\":\"infinity\"", "Infinity")]
    [InlineData("System.Single", "\"value\":null", "")]
    [InlineData("UnityEngine.Vector3", "\"fields\":[{\"name\":\"x\",\"type\":\"System.Single\",\"offset\":0,\"value\":1.5},"
        + "{\"name\":\"y\",\"type\":\"System.Single\",\"offset\":4,\"value\":null,\"value_kind\":\"nan\"},"
        + "{\"name\":\"z\",\"type\":\"System.Single\",\"offset\":8,\"value\":-3}]", "(1.5, NaN, -3)")]
    [InlineData("UnityEngine.Vector2", "\"fields\":[{\"name\":\"x\",\"type\":\"System.Single\",\"offset\":0,\"value\":1},"
        + "{\"name\":\"y\",\"type\":\"System.Single\",\"offset\":4,\"value\":null}]", "(1, (no value))")]
    public Task AValueAcrossInstances_IsShown(string type, string payload, string shown) => WithWindow(type, payload, vm =>
    {
        Assert.Equal(shown, Assert.Single(vm.Rows).Value);
        return Task.CompletedTask;
    });

    [Fact]
    public Task AStructAcrossInstances_CanBeFilteredAndCopied_ButNotFrozen() => WithWindow("UnityEngine.Vector2Int",
        "\"fields\":[{\"name\":\"x\",\"type\":\"System.Int32\",\"offset\":0,\"value\":7},{\"name\":\"y\",\"type\":\"System.Int32\",\"offset\":4,\"value\":8}]",
        async vm =>
        {
            Assert.False(vm.CanFreeze);
            vm.ValueFilter = "7, 8";
            FieldAcrossInstanceRow row = Assert.Single(vm.FilteredRows);
            string? copied = null;
            vm.CopyToClipboardAsync = text => { copied = text; return Task.FromResult(true); };
            await vm.CopyValueCommand.ExecuteAsync(row);
            Assert.Equal("(7, 8)", copied);
        });

    // ---------- Write value

    // Nothing answers this pipe: a write that is sent ends in another error.
    private FieldWriteViewModel Editor(string type, string shown) => new(
        new BackendAdapter(new PipeClient("tests-never-connect")), _logger, "f", type, "Game.Hero", "0x1000", shown);

    [Theory]
    [InlineData("NaN")]
    [InlineData("-Infinity")]
    [InlineData("")]
    public async Task TheEditorOfAFloatThatIsNoNumber_IsEmpty_AndNotWrittenAsIs(string shown)
    {
        FieldWriteViewModel vm = Editor("System.Single", shown);
        Assert.Equal(string.Empty, vm.FloatText);
        await vm.WriteCommand.ExecuteAsync(null);
        Assert.Equal("enter a number", vm.ErrorMessage);
    }

    [Theory]
    [InlineData("System.Int32", "1.5")]
    [InlineData("System.Int32", "-1.7")]
    [InlineData("System.UInt64", "2.9")]
    public async Task AFractionForAWholeNumberField_IsRefused(string type, string typed)
    {
        FieldWriteViewModel vm = Editor(type, "100");
        vm.NumericValue = decimal.Parse(typed, System.Globalization.CultureInfo.InvariantCulture);
        await vm.WriteCommand.ExecuteAsync(null);
        Assert.Equal($"{typed} is not a whole number", vm.ErrorMessage);
    }

    [Fact]
    public Task AWholeNumberTypedWithDecimals_IsWritten() => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((_, _) => Task.FromResult("{\"ok\":true,\"written\":4}"));
        var vm = new FieldWriteViewModel(game.Adapter, _logger, "f", "System.Int32", "Game.Hero", "0x1000", "100");
        vm.NumericValue = 2.0m;
        await vm.WriteCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("2", Assert.Single(game.Seen).Args.GetProperty("value").GetRawText());
    });

    // ---------- Sort

    private static readonly string[] InOrder =
    {
        "", "NaN", "-Infinity", "-50", "-5", "1E-05", "0.5", "9", "25", "1000",
        "9007199254740992", "9007199254740993", "18446744073709551614", "18446744073709551615", "Infinity",
        "0x0000000000000010", "0x00000001000000000", "\"10\" (len 2)", "(struct — expand)", "false", "true",
    };

    private static string[] Shuffled() => InOrder.OrderBy(t => t.Length * 7919 % 31).ThenByDescending(t => t, StringComparer.Ordinal).ToArray();

    private static WalkedFieldNode Node(string name, string value) => new(
        name, "System.Object", 0, "C", null, value, null, 0, WalkedFieldKind.Leaf, null, null);

    [Fact]
    public void TheValueColumn_SortsNumbersByValue_PointersByAddress_AndThenText()
    {
        var vm = new LiveInspectionViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger);
        foreach (string text in Shuffled()) vm.Fields.Add(Node("f", text));
        vm.SortTree("DisplayValue", ascending: true);
        Assert.Equal(InOrder, vm.FilteredFields.Select(n => n.DisplayValue));
        vm.SortTree("DisplayValue", ascending: false);
        Assert.Equal(InOrder.Reverse(), vm.FilteredFields.Select(n => n.DisplayValue));
    }

    [Fact]
    public void TheValueOrder_IsTotal()
    {
        string[] cells = InOrder.Concat(new[] { "1E+19", "10000000000000000000", "10000000000000000001", "9.0", "0x", "0x1z" }).ToArray();
        foreach (string a in cells)
            foreach (string b in cells)
            {
                int ab = Math.Sign(DataGridSortComparers.CompareNumericOrString(a, b));
                Assert.Equal(-ab, Math.Sign(DataGridSortComparers.CompareNumericOrString(b, a)));
                foreach (string c in cells)
                    if (ab <= 0 && DataGridSortComparers.CompareNumericOrString(b, c) <= 0)
                        Assert.True(DataGridSortComparers.CompareNumericOrString(a, c) <= 0, $"{a} <= {b} <= {c}");
            }
    }

    [Fact]
    public void ArraySlots_SortByIndex()
    {
        var vm = new LiveInspectionViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger);
        foreach (string name in new[] { "[10]", "[1]", "[2]", "[Sword]", "[Axe]" }) vm.Fields.Add(Node(name, ""));
        vm.SortTree("Name", ascending: true);
        Assert.Equal(new[] { "[1]", "[2]", "[10]", "[Axe]", "[Sword]" }, vm.FilteredFields.Select(n => n.Name));
    }

    private static IComparer Wired(string table, string column)
        => ((IReadOnlyDictionary<string, IComparer>)typeof(MainWindow)
            .GetField(table, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)[column];

    [Fact]
    public void ValueSearch_SortsItsCurrentValueAsNumbers()
    {
        static ValueSearchRow Row(string value)
            => new(new ValueScanCandidate { CurrentValue = JsonSerializer.Deserialize<JsonElement>(value) });
        Assert.True(Wired("ValueSearchSortComparers", "CurrentValue").Compare(Row("9"), Row("1000")) < 0);
    }

    [Theory]
    [InlineData("OldValue", "9", "1000")]
    [InlineData("NewValue", "9007199254740992", "9007199254740993")]
    [InlineData("Delta", "+9", "+1000")]
    [InlineData("Delta", "-1000", "-9")]
    public void TheSnapshotDiff_SortsItsValuesAsNumbers(string column, string less, string more)
    {
        SnapshotDiffRow Row(string value)
        {
            var row = (SnapshotDiffRow)RuntimeHelpers.GetUninitializedObject(typeof(SnapshotDiffRow));
            typeof(SnapshotDiffRow).GetProperty(column)!.SetValue(row, value);
            return row;
        }
        Assert.True(Wired("SnapshotDiffSortComparers", column).Compare(Row(less), Row(more)) < 0);
    }
}
