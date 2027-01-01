// InspectorNavigationTests — what the Inspector and the Browser show for something the user
// pointed at: a found value, a saved pin, a list, a set of fields to export.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class InspectorNavigationTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "InspectorNavigationTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public InspectorNavigationTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private Task WithInspector(Func<string, JsonElement, string> game, Func<LiveInspectionViewModel, CommandPipe, Task> body)
        => UiThread.Run(async () =>
        {
            await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, args) => Task.FromResult(game(cmd, args)));
            // A recall saves the pins, and the file without a game is one for all tests.
            var vm = new LiveInspectionViewModel(pipe.Adapter, _logger) { GameKey = "tests-" + Guid.NewGuid().ToString("N") };
            await body(vm, pipe).ConfigureAwait(true);
            await vm.DisposeAsync().ConfigureAwait(true);
        });

    private static string Walk(params string[] fields)
        => $"{{\"depth\":1,\"count\":{fields.Length},\"pointer_size\":8,\"fields\":[{string.Join(",", fields)}]}}";

    private static string Struct(string name, string type, string address)
        => $"{{\"name\":\"{name}\",\"type\":\"{type}\",\"offset\":0,\"address\":\"{address}\",\"is_value_type\":true}}";

    private static string Int(string name, string address)
        => $"{{\"name\":\"{name}\",\"type\":\"System.Int32\",\"offset\":0,\"address\":\"{address}\",\"value\":5}}";

    // stats, stats.wallet and stats.wallet.gold all start at 0x1010.
    private static string Nested(string cmd, JsonElement args)
        => cmd != "walkInstance" ? "{}" : args.GetProperty("name").GetString() switch
        {
            "Hero"   => Walk(Struct("stats", "Game.Stats", "0x1010"), Int("level", "0x1020")),
            "Stats"  => Walk(Struct("wallet", "Game.Wallet", "0x1010"), Int("hp", "0x1018")),
            "Wallet" => Walk(Int("gold", "0x1010"), Int("gems", "0x1014")),
            _        => Walk(),
        };

    [Theory]
    [InlineData("0x1010", "gold")]
    [InlineData("0x1014", "gems")]
    [InlineData("0x1018", "hp")]
    [InlineData("0x1020", "level")]
    public Task AFoundValue_IsShown_NotTheStructItIsIn(string address, string field)
        => WithInspector(Nested, async (vm, _) =>
        {
            vm.SetTarget("Asm", "Game", "Hero");
            vm.FocusOnInstance("0x1000", address);
            await UiThread.Until(() => vm.SelectedNode is { } n && n.Name == field, $"{field} is selected");
        });

    [Fact]
    public Task AStructThatDoesNotOpen_IsShownItself() => WithInspector(
        (cmd, args) => cmd == "walkInstance" && args.GetProperty("name").GetString() == "Hero"
            ? Walk(Struct("stats", "Game.Stats", "0x1010")) : "{\"error\":\"class not found\"}",
        async (vm, _) =>
        {
            vm.SetTarget("Asm", "Game", "Hero");
            vm.FocusOnInstance("0x1000", "0x1010");
            await UiThread.Until(() => vm.SelectedNode?.Name == "stats", "the struct is selected");
        });

    // The game stops at the limit; the pin may be behind it.
    [Theory]
    [InlineData("[\"0x1000\",\"0x2000\"]", 2, "Hero", "0x5000", "0x5000")]
    [InlineData("[\"0x1000\"]", 2, "Hero", "0x5000", "0x5000")]
    [InlineData("[\"0x1000\"]", 2, "Hero", "0x5000", "0x1000", "0000000000000000")]   // destroyed
    [InlineData("[\"0x1000\",\"0x2000\"]", 2, "Rock", "0x5000", "0x1000")]
    [InlineData("[\"0x1000\",\"0x2000\"]", 2, "Hero", "0x4FF0", "0x1000")]
    [InlineData("[\"0x1000\"]", 1, "Hero", "0x5000", "0x1000")]
    public Task APinBehindTheInstanceLimit_IsStillFound(
        string matches, int raw, string classThere, string instanceThere, string shown,
        string native = "00A0000000000000") => WithInspector(
        (cmd, args) => cmd switch
        {
            "readMemory"    => $"{{\"hex\":\"{(args.GetProperty("address").GetString()!.EndsWith("5010") ? native : "")}\"}}",
            "findInstances" => $"{{\"count\":1,\"limit\":2,\"matches\":{matches},\"filter\":{{\"applied\":true,\"raw_count\":{raw}}}}}",
            "whatIsAt"      => $"{{\"found\":true,\"instance\":\"{instanceThere}\",\"namespace\":\"Game\",\"class\":\"{classThere}\""
                + (args.GetProperty("address").GetString()!.EndsWith("5010")
                    ? ",\"field\":{\"name\":\"m_CachedPtr\",\"type\":\"System.IntPtr\",\"offset\":16,\"declaredIn\":\"Object\"}}" : "}"),
            _               => Walk(),
        },
        async (vm, _) =>
        {
            vm.InstanceLimit = 2;
            var pin = new InstanceBookmark { Label = "pin", Assembly = "Asm", Namespace = "Game", Class = "Hero", Address = "0x5000" };
            await vm.RecallBookmarkCommand.ExecuteAsync(pin);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(shown, vm.SelectedInstance?.Address);
            Assert.Equal(shown, pin.Address);
        });

    private static InstanceBookmark Pin() => new()
        { Label = "pin", Assembly = "Asm", Namespace = "Game", Class = "Save", Address = "0x5000" };

    // A DLL that tests the word behind the header in every class drops a plain object whose
    // first field is null. The object is there all the same.
    [Theory]
    [InlineData("[]", 1, "{\"name\":\"next\",\"type\":\"Game.Save\",\"offset\":16,\"declaredIn\":\"Save\"}", "0x5000")]
    [InlineData("[\"0x1000\"]", 2, "{\"name\":\"next\",\"type\":\"Game.Save\",\"offset\":16,\"declaredIn\":\"Save\"}", "0x5000")]
    [InlineData("[\"0x1000\"]", 2, "{\"name\":\"m_CachedPtr\",\"type\":\"System.IntPtr\",\"offset\":16,\"declaredIn\":\"Save\"}", "0x5000")]
    [InlineData("[\"0x1000\"]", 2, "{\"name\":\"m_CachedPtr\",\"type\":\"System.IntPtr\",\"offset\":16,\"declaredIn\":\"Object\"}", "0x1000")]
    public Task APlainObjectWithAnEmptyFirstField_IsStillThere(string matches, int raw, string field, string shown) => WithInspector(
        (cmd, _) => cmd switch
        {
            "readMemory"    => "{\"hex\":\"0000000000000000\"}",
            "findInstances" => $"{{\"count\":1,\"limit\":256,\"matches\":{matches},\"filter\":{{\"applied\":true,\"raw_count\":{raw}}}}}",
            "whatIsAt"      => $"{{\"found\":true,\"instance\":\"0x5000\",\"namespace\":\"Game\",\"class\":\"Save\",\"field\":{field}}}",
            _               => Walk(),
        },
        async (vm, _) =>
        {
            InstanceBookmark pin = Pin();
            await vm.RecallBookmarkCommand.ExecuteAsync(pin);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(shown, vm.SelectedInstance?.Address);
            Assert.Equal(shown, pin.Address);
        });

    // Behind the header of an object without fields starts the next object, which says nothing
    // about this one. On a 32-bit game the header is 8 bytes.
    [Theory]
    [InlineData(8, "0x5010")]
    [InlineData(4, "0x5008")]
    public Task TheWordBehindTheHeader_IsAskedForOfThisObject(int pointerSize, string behind) => WithInspector(
        (cmd, args) => cmd switch
        {
            "readMemory"    => "{\"hex\":\"0000000000000000\"}",
            "findInstances" => "{\"count\":0,\"limit\":256,\"matches\":[],\"filter\":{\"applied\":true,\"raw_count\":1}}",
            "whatIsAt"      => Convert.ToUInt64(args.GetProperty("address").GetString(), 16) == Convert.ToUInt64(behind, 16)
                ? $"{{\"found\":true,\"instance\":\"{behind}\",\"namespace\":\"Game\",\"class\":\"Unit\",\"field\":{{\"name\":\"m_CachedPtr\",\"offset\":0,\"declaredIn\":\"Object\"}}}}"
                : "{\"found\":true,\"instance\":\"0x5000\",\"namespace\":\"Game\",\"class\":\"Save\"}",
            _               => Walk(),
        },
        async (vm, pipe) =>
        {
            vm.GamePointerSize = pointerSize;
            await vm.RecallBookmarkCommand.ExecuteAsync(Pin());
            Assert.Null(vm.ErrorMessage);
            Assert.Equal("0x5000", vm.SelectedInstance?.Address);
            Assert.Contains(pipe.Seen, r => r.Cmd == "whatIsAt"
                && Convert.ToUInt64(r.Args.GetProperty("address").GetString(), 16) == Convert.ToUInt64(behind, 16));
        });

    [Fact]
    public Task TwoClassesOfOneName_KeepTheirOwnPins() => WithInspector((_, _) => Walk(), (vm, _) =>
    {
        vm.GameKey = "tests-" + Guid.NewGuid().ToString("N");
        foreach (string ns in new[] { "Game", "Editor", "Game" })
        {
            vm.SetTarget("Asm", ns, "Hero");
            vm.BookmarkCurrentCommand.Execute(null);
        }
        Assert.Equal(new[] { "Game", "Editor" }, vm.Bookmarks.Select(b => b.Namespace));
        return Task.CompletedTask;
    });

    [Fact]
    public Task APin_IsThereAgain_ForTheSameGame() => WithInspector((_, _) => Walk(), async (vm, pipe) =>
    {
        string game = "tests-" + Guid.NewGuid().ToString("N");
        string file = new BookmarkStore().PathFor(game);
        // Before anything is saved: the user's own folder is not for a test to write to.
        Assert.StartsWith(TestAppData.Root, file, StringComparison.OrdinalIgnoreCase);

        vm.GameKey = game;
        vm.SetTarget("Asm", "Game", "Hero");
        vm.BookmarkCurrentCommand.Execute(null);
        Assert.True(File.Exists(file));

        var again = new LiveInspectionViewModel(pipe.Adapter, _logger) { GameKey = game };
        Assert.Equal("Hero", Assert.Single(again.Bookmarks).Class);
        await again.DisposeAsync().ConfigureAwait(true);
    });

    // A list of `size` items in an array of 4: the slots behind them are not in the list.
    [Theory]
    [InlineData("02000000", 2)]
    [InlineData("00000000", 0)]
    [InlineData("04000000", 4)]
    [InlineData("FFFFFFFF", 4)]   // no count of such a list: show what is there
    public Task AList_ShowsItsItems_NotItsCapacity(string size, int shown)
    {
        string memory = "0030000000000000" + size;   // _items = 0x3000, _size
        return WithInspector((cmd, args) =>
        {
            switch (cmd)
            {
            case "walkInstance":
                return Walk("{\"name\":\"items\",\"type\":\"System.Collections.Generic.List<System.Int32>\"," +
                            "\"offset\":16,\"address\":\"0x1010\",\"ptr\":\"0x2000\"}");
            case "readMemory":
                int at = (int)(Convert.ToInt64(args.GetProperty("address").GetString(), 16) - 0x2010);
                return $"{{\"hex\":\"{memory.Substring(at * 2, args.GetProperty("size").GetInt32() * 2)}\"}}";
            case "walkArray":
                int n = Math.Min(4, args.GetProperty("limit").GetInt32());
                return $"{{\"length\":4,\"count\":{n},\"element_size\":4,\"elements\":[" + string.Join(",",
                    Enumerable.Range(0, n).Select(i => $"{{\"index\":{i},\"address\":\"0x30{i}0\",\"value\":{i}}}")) + "]}";
            default: return "{}";
            }
        },
        async (vm, _) =>
        {
            vm.SetTarget("Asm", "Game", "Bag");
            vm.FocusOnInstance("0x1000");
            await UiThread.Until(() => vm.Fields.Count == 1, "the instance is walked");
            WalkedFieldNode list = vm.Fields[0];
            await vm.ToggleExpandAsync(list);
            Assert.Equal(shown, list.Children.Count);
            Assert.Contains($"[{shown} of System.Int32", list.LoadHint);
        });
    }

    private const string Fields =
        "{\"namespace\":\"Game\",\"name\":\"Hero\",\"fields\":[" +
        "{\"name\":\"Shared\",\"type\":\"System.Int32\",\"offset\":0,\"static\":true}," +
        "{\"name\":\"hp\",\"type\":\"System.Int32\",\"offset\":16,\"static\":false}]}";

    // A static field is not in the instance the table is rooted at.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CopiedFields_LeaveOutTheStaticOnes(bool withAnInstanceField) => UiThread.Run(async () =>
    {
        await using CommandPipe game = await CommandPipe.StartAsync((cmd, _) => Task.FromResult(
            cmd == "getClasses" ? "{\"count\":0,\"classes\":[]}" : Fields));
        string? copied = null;
        var vm = new AssemblyBrowserViewModel(game.Adapter, _logger)
        {
            UseLiveData = false, CopyToClipboardAsync = s => { copied = s; return Task.FromResult(true); },
            SelectedAssembly = new AssemblyItem("Asm", null),
        };
        vm.SelectedClass = new ClassItem("Game", "Hero", 0x02000001);
        await UiThread.Until(() => vm.Fields.Count == 2, "the class is loaded");
        List<FieldRow> rows = vm.Fields.Where(f => withAnInstanceField || f.IsStatic).ToList();
        vm.GetSelectedFieldRows = () => rows;
        vm.SelectedFieldRow = rows[0];

        await vm.CopyCeFieldCommand.ExecuteAsync(null);

        Assert.Contains("static", vm.CopyCeXmlProgress);
        if (!withAnInstanceField) { Assert.Null(copied); return; }
        Assert.Contains("hp", copied);
        Assert.DoesNotContain("Shared", copied);
    });
}
