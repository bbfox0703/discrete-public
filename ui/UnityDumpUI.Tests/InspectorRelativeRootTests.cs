// InspectorRelativeRootTests — "Copy CE field (relative root)" writes the distance from what the
// parent's group in CE resolves to. For a slot that is the array object, not the slot itself;
// where the parent's group stops at the collection, the copy brings the array's group along.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class InspectorRelativeRootTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "InspectorRelativeRootTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public InspectorRelativeRootTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private Task WithOpenField(int pointerSize, string field, string walkArray, string items,
                               Func<LiveInspectionViewModel, WalkedFieldNode, CommandPipe, Task> body)
        => UiThread.Run(async () =>
        {
            await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, args) => Task.FromResult(cmd switch
            {
                "walkInstance" when args.TryGetProperty("name", out JsonElement n) && n.GetString() == "Hero"
                    => $"{{\"depth\":1,\"count\":1,\"pointer_size\":{pointerSize},\"fields\":[{field}]}}",
                "walkInstance" when args.TryGetProperty("name", out JsonElement n) && n.GetString() == "Cell"
                    => "{\"depth\":1,\"count\":2,\"fields\":[" +
                       "{\"name\":\"id\",\"type\":\"System.Int32\",\"offset\":0,\"address\":\"0x2038\",\"value\":1}," +
                       "{\"name\":\"weight\",\"type\":\"System.Int32\",\"offset\":4,\"address\":\"0x203C\",\"value\":2}]}",
                "walkArray"  => walkArray,
                "readMemory" => $"{{\"hex\":\"{items}\"}}",
                _            => "{\"error\":\"class not found\"}",
            }));
            var vm = new LiveInspectionViewModel(pipe.Adapter, _logger) { GamePointerSize = pointerSize };
            vm.SetTarget("Asm", "Game", "Hero");
            vm.FocusOnInstance("0x1000");
            await UiThread.Until(() => vm.Fields.Count == 1, "the instance is walked");
            await vm.ToggleExpandAsync(vm.Fields[0]);
            await body(vm, vm.Fields[0], pipe).ConfigureAwait(true);
            await vm.DisposeAsync().ConfigureAwait(true);
        });

    private static string Field(string type, string extra = "")
        => $"{{\"name\":\"arr\",\"type\":\"{type}\",\"offset\":24,\"address\":\"0x1018\",\"ptr\":\"0x2000\"{extra}}}";

    private static string Ints(ulong data, int count)
        => $"{{\"length\":{count},\"count\":{count},\"element_size\":4,\"is_pointer\":false,\"element_layout\":\"runtime\",\"elements\":["
           + string.Join(",", Enumerable.Range(0, count).Select(i =>
               $"{{\"index\":{i},\"address\":\"0x{data + 4 * (ulong)i:X}\",\"value\":{i}}}")) + "]}";

    private static async Task<string[]> CopyAsync(
        LiveInspectionViewModel vm, bool relative, params WalkedFieldNode[] nodes)
        => (await CopyEntriesAsync(vm, relative, nodes)).Select(e => (string)e.Element("Address")!).ToArray();

    private static async Task<XElement[]> CopyEntriesAsync(
        LiveInspectionViewModel vm, bool relative, params WalkedFieldNode[] nodes)
    {
        string? copied = null;
        vm.CopyToClipboardAsync = s => { copied = s; return Task.FromResult(true); };
        vm.SelectedNode = nodes[0];
        vm.GetSelectedNodes = () => nodes;
        await (relative ? vm.CopyCeFieldNodeRelativeCommand : vm.CopyCeFieldNodeCommand).ExecuteAsync(null);
        Assert.NotNull(copied);
        return Children(XDocument.Parse(copied!).Root!);
    }

    private static XElement[] Children(XElement e)
        => e.Element("CheatEntries")?.Elements("CheatEntry").ToArray() ?? Array.Empty<XElement>();

    /// <summary>Address and dereference of every record from here down to each leaf, which is what
    /// CE resolves it by.</summary>
    private static string[] Paths(XElement e)
    {
        string own = (string)e.Element("Address")! + (e.Element("Offsets") is null ? "" : "*");
        XElement[] below = Children(e);
        return below.Length == 0 ? new[] { own } : below.SelectMany(Paths).Select(p => own + " " + p).ToArray();
    }

    /// <summary>Pasted under the group that <paramref name="parent"/> exports as, each copied
    /// record must be one that group has itself.</summary>
    private static async Task<string[]> CopiedUnderAsync(
        LiveInspectionViewModel vm, WalkedFieldNode parent, params WalkedFieldNode[] nodes)
    {
        string[] copied = (await CopyEntriesAsync(vm, relative: true, nodes)).SelectMany(Paths).ToArray();
        string[] inGroup = Children(Assert.Single(await CopyEntriesAsync(vm, relative: false, parent)))
            .SelectMany(Paths).ToArray();
        Assert.All(copied, p => Assert.Contains(p, inGroup));
        return copied;
    }

    [Theory]
    [InlineData(8, 0x2020UL, "+20", "+34")]
    [InlineData(4, 0x2010UL, "+10", "+24")]
    public Task AnArraySlot_CountsFromTheArrayObject(int pointerSize, ulong data, string first, string sixth)
        => WithOpenField(pointerSize, Field("System.Int32[]"), Ints(data, 6), "", async (vm, arr, _) =>
        {
            string[] relative = await CopyAsync(vm, relative: true, arr.Children[0], arr.Children[5]);
            Assert.Equal(new[] { first, sixth }, relative);
            string[] absolute = await CopyAsync(vm, relative: false, arr.Children[5]);
            Assert.Equal(new[] { arr.Children[5].Address }, absolute);
            // Nothing that looks for a field of a class may take the slot for one.
            Assert.False(InspectorFieldOffsetResolver.Resolve(arr.Children[5]).Supported);
            Assert.Empty(arr.Children[5].OffsetHex);
        });

    // _items and _size, little-endian: the slots belong to the array at 0x3000, not to the list.
    [Theory]
    [InlineData(8, "003000000000000003000000", 0x3020UL, new[] { "+10* +20", "+10* +28" })]
    [InlineData(4, "0030000003000000", 0x3010UL, new[] { "+8* +10", "+8* +18" })]
    public Task AListSlot_ComesWithTheItemsArray(int pointerSize, string items, ulong data, string[] expected)
        => WithOpenField(pointerSize, Field("System.Collections.Generic.List<System.Int32>"), Ints(data, 3), items,
            async (vm, list, _) =>
            {
                Assert.Equal(expected, await CopiedUnderAsync(vm, list, list.Children[0], list.Children[2]));
                Assert.Single(await CopyEntriesAsync(vm, relative: true, list.Children[0], list.Children[2]));
                Assert.Equal(new[] { list.Children[2].Address! }, await CopyAsync(vm, relative: false, list.Children[2]));
            });

    [Fact]
    public Task AStructSlot_CountsFromTheArray_AndItsMembersFromTheSlot()
        => WithOpenField(8, Field("Game.Cell[]"),
            "{\"length\":2,\"count\":2,\"element_size\":24,\"is_pointer\":false,\"element_layout\":\"runtime\"," +
            "\"element_class_namespace\":\"Game\",\"element_class_name\":\"Cell\",\"element_is_value_type\":true,\"elements\":[" +
            "{\"index\":0,\"address\":\"0x2020\"},{\"index\":1,\"address\":\"0x2038\"}]}", "",
            async (vm, arr, _) =>
            {
                WalkedFieldNode slot = arr.Children[1];
                string[] relative = await CopyAsync(vm, relative: true, slot);
                Assert.Equal(new[] { "+38" }, relative);

                await vm.ToggleExpandAsync(slot);
                relative = await CopyAsync(vm, relative: true, slot.Children[1]);
                Assert.Equal(new[] { "+4" }, relative);
            });

    [Fact]
    public Task ADictionaryValue_ComesWithTheEntriesArray()
        => WithOpenField(8, Field("System.Collections.Generic.Dictionary<System.Int32,System.Int32>",
            ",\"dict\":true,\"dict_count\":2,\"dict_entries_offset\":24,\"dict_data_offset\":32,\"dict_stride\":24,\"fields\":[" +
            "{\"name\":\"[1]\",\"type\":\"System.Int32\",\"offset\":12,\"address\":\"0x302C\",\"index\":0,\"value\":7}," +
            "{\"name\":\"[9]\",\"type\":\"System.Int32\",\"offset\":12,\"address\":\"0x305C\",\"index\":2,\"value\":8}]"), "{}", "",
            async (vm, dict, _) =>
            {
                Assert.Equal(new[] { "+18* +2C", "+18* +5C" }, await CopiedUnderAsync(vm, dict, dict.Children.ToArray()));
                // The grid shows where the value is in its entry.
                Assert.Equal("0xC", dict.Children[1].OffsetHex);
            });

    [Fact]
    public Task AFieldOfAClass_KeepsItsOffset()
        => WithOpenField(8, Field("System.Int32[]"), Ints(0x2020, 1), "", async (vm, arr, _) =>
        {
            string[] relative = await CopyAsync(vm, relative: true, arr);
            Assert.Equal(new[] { "+18" }, relative);
        });

    [Fact]
    public Task TheLogSaysWhereTheSlotIs()
        => WithOpenField(8, Field("System.Int32[]"), Ints(0x2020, 6), "", async (vm, arr, _) =>
        {
            await CopyAsync(vm, relative: true, arr.Children[5]);
            _logger.Dispose();
            string log = string.Join("\n", Directory.GetFiles(_tempDir, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            Assert.Contains("copy CE field node [5] @ +34 ", log);
            Assert.DoesNotContain("FFFFFFFF", log);
        });
}
