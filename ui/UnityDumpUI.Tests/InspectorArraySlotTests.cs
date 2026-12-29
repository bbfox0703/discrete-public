// InspectorArraySlotTests — the rows the Inspector builds for the slots of an array:
// string slots, and slots whose stride nobody knows.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class InspectorArraySlotTests : IDisposable
{
    private const string SlotPtr = "0x0000000500000004";

    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "InspectorArraySlotTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public InspectorArraySlotTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>An instance with an int and an array of <paramref name="type"/>, whose array row
    /// is open when <paramref name="body"/> runs.</summary>
    private Task WithOpenArray(string type, string walkArray, Func<LiveInspectionViewModel, CommandPipe, Task> body)
        => UiThread.Run(async () =>
        {
            string walk = "{\"depth\":1,\"count\":2,\"pointer_size\":8,\"fields\":[" +
                "{\"name\":\"hp\",\"type\":\"System.Int32\",\"offset\":16,\"address\":\"0x1010\",\"value\":5}," +
                $"{{\"name\":\"arr\",\"type\":\"{type}\",\"offset\":24,\"address\":\"0x1018\",\"ptr\":\"0x2000\"}}]}}";
            await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, args) => Task.FromResult(cmd switch
            {
                "walkInstance" when args.TryGetProperty("name", out JsonElement n) && n.GetString() == "Hero" => walk,
                "walkArray"  => walkArray,
                "readMemory" => "{\"hex\":\"\"}",
                "getClassInfo" when args.TryGetProperty("name", out JsonElement n) && n.GetString() is "Item" or "Cell"
                    => $"{{\"namespace\":\"Game\",\"name\":\"{args.GetProperty("name").GetString()}\",\"fields\":[]," +
                       $"\"parent\":{{\"namespace\":\"System\",\"name\":\"{(args.GetProperty("name").GetString() == "Cell" ? "ValueType" : "Object")}\"}}}}",
                _            => "{\"error\":\"class not found\"}",
            }));
            var vm = new LiveInspectionViewModel(pipe.Adapter, _logger);
            vm.SetTarget("Asm", "Game", "Hero");
            vm.FocusOnInstance("0x1000");
            await UiThread.Until(() => vm.Fields.Count == 2, "the instance is walked");
            await vm.ToggleExpandAsync(vm.Fields[1]);
            await body(vm, pipe).ConfigureAwait(true);
            await vm.DisposeAsync().ConfigureAwait(true);
        });

    private static string Assumed(string classInfo = "")
        => "{\"length\":1,\"count\":1,\"element_size\":8,\"is_pointer\":true,\"element_layout\":\"assumed\"," + classInfo +
           $"\"data_address\":\"0x2020\",\"elements\":[{{\"index\":0,\"address\":\"0x2020\",\"ptr\":\"{SlotPtr}\"}}]}}";

    private static bool Asked(CommandPipe pipe, string cmd, string text)
        => pipe.Seen.Any(r => r.Cmd == cmd && r.Args.ValueKind == JsonValueKind.Object
                              && r.Args.GetRawText().Contains(text, StringComparison.Ordinal));

    [Theory]
    [InlineData("Game.Missing[]", "")]
    [InlineData("Game.Cell[]", "")]   // found by name: a struct
    [InlineData("T[]", "")]
    [InlineData("Game.Opaque[]",
                "\"element_class_namespace\":\"Game\",\"element_class_name\":\"Opaque\",\"element_is_value_type\":true,")]
    public Task ASlotOfUnknownSize_IsShown_ButNeitherOpenedNorExported(string type, string classInfo)
        => WithOpenArray(type, Assumed(classInfo), async (vm, pipe) =>
        {
            string? copied = null;
            vm.CopyToClipboardAsync = s => { copied = s; return Task.FromResult(true); };
            WalkedFieldNode hp = vm.Fields[0], arr = vm.Fields[1];
            WalkedFieldNode slot = Assert.Single(arr.Children);
            Assert.Contains("element size unknown", arr.LoadHint);
            Assert.Equal(SlotPtr, slot.DisplayValue);
            Assert.False(slot.CanExpand);

            vm.SelectedNode = slot;
            await vm.CopyCeFieldNodeCommand.ExecuteAsync(null);
            Assert.Null(copied);
            Assert.Equal("nothing exported; left out 1 array slot of unknown element size", vm.CopyCeXmlProgress);

            vm.GetSelectedNodes = () => new[] { hp, slot };
            await vm.CopyCeFieldNodeCommand.ExecuteAsync(null);
            Assert.Contains("hp", copied);
            Assert.DoesNotContain("[0]", copied);
            Assert.EndsWith("; left out 1 array slot of unknown element size", vm.CopyCeXmlProgress);

            Assert.False(Asked(pipe, "walkInstance", SlotPtr));
        });

    [Theory]
    [InlineData("Game.Tile[][]")]
    [InlineData("Game.Item[]")]   // found by name: a class
    [InlineData("System.Collections.Generic.HashSet<Game.Tile>[]")]
    public Task ASlotThatCertainlyHoldsAPointer_IsExported(string type)
        => WithOpenArray(type, Assumed(), async (vm, _) =>
        {
            string? copied = null;
            vm.CopyToClipboardAsync = s => { copied = s; return Task.FromResult(true); };
            WalkedFieldNode arr = vm.Fields[1];
            Assert.DoesNotContain("unknown", arr.LoadHint);
            vm.SelectedNode = Assert.Single(arr.Children);
            await vm.CopyCeFieldNodeCommand.ExecuteAsync(null);
            Assert.Contains("[0]", copied);
        });

    [Fact]
    public Task StringSlots_ShowWhatTheReplySays_WithoutReadingMemory()
        => WithOpenArray("System.String[]",
            "{\"length\":5,\"count\":5,\"element_size\":8,\"is_pointer\":true,\"element_layout\":\"runtime\"," +
            "\"element_class_namespace\":\"System\",\"element_class_name\":\"String\",\"element_is_value_type\":false,\"elements\":[" +
            "{\"index\":0,\"address\":\"0x2020\",\"ptr\":\"0x3000\",\"string\":\"Hello\",\"string_length\":5}," +
            "{\"index\":1,\"address\":\"0x2028\",\"ptr\":\"0x3100\",\"string_error\":\"not a System.String object\"}," +
            "{\"index\":2,\"address\":\"0x2030\",\"ptr\":\"0x3200\",\"string_length\":900,\"string_error\":\"not read (reply limit)\"}," +
            "{\"index\":3,\"address\":\"0x2038\",\"ptr\":\"0x0000000000000000\",\"string\":null}," +
            "{\"index\":4,\"address\":\"0x2040\",\"ptr\":\"0x3400\"}]}",   // a DLL that decodes no string slots
            (vm, pipe) =>
            {
                Assert.Equal(new[]
                {
                    "\"Hello\" (len 5)",
                    "<string_error: not a System.String object> 0x3100",
                    "<string_error: not read (reply limit)> 0x3200",
                    "0x0000000000000000",
                    "0x3400",
                }, vm.Fields[1].Children.Select(c => c.DisplayValue));
                Assert.DoesNotContain(pipe.Seen, r => r.Cmd == "readMemory");
                return Task.CompletedTask;
            });
}
