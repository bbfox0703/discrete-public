// InspectorRefreshTests — what the user did to the Inspector's rows outlives a re-walk: the
// sort, the open rows, an error message, the picked filter field. A row that could not be read
// stays closed and is read again.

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

public sealed class InspectorRefreshTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "InspectorRefreshTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public InspectorRefreshTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>A game with one Hero at 0x1000. The test sets what an address answers, and can
    /// hold the answer back.</summary>
    private sealed class Game
    {
        public readonly Dictionary<string, string> Walks = new()
        {
            ["0x1000"] = Walk(Ptr("pet", 16, "0x2000"), Int("level", 24, 9), Int("gold", 28, 1000), Ptr("bag", 32, "0x3000")),
            ["0x2000"] = Walk(Int("young", 16, 2), Int("age", 20, 11)),
            ["0x3000"] = Walk(Int("slots", 16, 4)),
        };
        private readonly Dictionary<string, TaskCompletionSource> _held = new();
        public readonly List<string> Asked = new();

        public void Hold(string address)
            => _held[address] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release(string address) { _held[address].SetResult(); _held.Remove(address); }

        public async Task<string> Answer(string cmd, JsonElement args)
        {
            if (cmd != "walkInstance") return "{}";
            string address = args.GetProperty("address").GetString()!;
            lock (Asked) Asked.Add(address);
            if (_held.TryGetValue(address, out TaskCompletionSource? held)) await held.Task.ConfigureAwait(false);
            return Walks[address];
        }

        public int Count(string address) { lock (Asked) return Asked.Count(a => a == address); }
    }

    private static string Walk(params string[] fields)
        => $"{{\"depth\":1,\"count\":{fields.Length},\"fields\":[{string.Join(",", fields)}]}}";

    private static string Int(string name, int offset, long value, string from = "Hero", string type = "System.Int32")
        => $"{{\"name\":\"{name}\",\"type\":\"{type}\",\"offset\":{offset},\"from\":\"{from}\",\"address\":\"0x{0x1000 + offset:X}\",\"value\":{value}}}";

    private static string Ptr(string name, int offset, string target)
        => $"{{\"name\":\"{name}\",\"type\":\"Game.Part\",\"offset\":{offset},\"from\":\"Hero\",\"address\":\"0x{0x1000 + offset:X}\",\"ptr\":\"{target}\"}}";

    private Task WithHero(Func<LiveInspectionViewModel, Game, Task> body) => UiThread.Run(async () =>
    {
        var game = new Game();
        await using CommandPipe pipe = await CommandPipe.StartAsync(game.Answer);
        var vm = new LiveInspectionViewModel(pipe.Adapter, _logger);
        await Show(vm, "Hero");
        await body(vm, game).ConfigureAwait(true);
        await vm.DisposeAsync().ConfigureAwait(true);
    });

    private static async Task Show(LiveInspectionViewModel vm, string name)
    {
        vm.SetTarget("Asm", "Game", name);
        vm.FocusOnInstance("0x1000");
        await UiThread.Until(() => vm.Fields.Count > 0 && !vm.IsLoadingWalk, "the instance is walked");
    }

    private static Task Rewalk(LiveInspectionViewModel vm) => vm.RefreshWalkCommand.ExecuteAsync(null);
    private static Task<bool> Tick(LiveInspectionViewModel vm) => vm.WalkInstanceAsync("0x1000", autoRefresh: true);
    private static WalkedFieldNode Row(LiveInspectionViewModel vm, string name) => vm.Fields.Single(n => n.Name == name);
    private static string Shown(LiveInspectionViewModel vm) => string.Join(" ", vm.FilteredFields.Select(n => n.Name));

    // ---------- Sort

    [Fact]
    public Task TheSort_SurvivesAReWalkATickAndAnExpansion() => WithHero(async (vm, game) =>
    {
        vm.ToggleSort("Name");
        Assert.Equal("bag gold level pet", Shown(vm));

        await Tick(vm);
        Assert.Equal("bag gold level pet", Shown(vm));

        await vm.ToggleExpandAsync(Row(vm, "pet"));
        Assert.Equal("bag gold level pet age young", Shown(vm));

        await Rewalk(vm);
        Assert.Equal("bag gold level pet age young", Shown(vm));

        // The rows are ascending, so the next click on the same header turns them around.
        vm.ToggleSort("Name");
        Assert.Equal("pet young age level gold bag", Shown(vm));
        await Tick(vm);
        Assert.Equal("pet young age level gold bag", Shown(vm));
    });

    [Fact]
    public Task TheSort_FollowsTheNewValues_AndLeavesEqualRowsInWireOrder() => WithHero(async (vm, game) =>
    {
        vm.ToggleSort("DisplayValue");
        Assert.Equal("level gold pet bag", Shown(vm));

        game.Walks["0x1000"] = Walk(Int("a", 16, 5), Int("b", 20, 3), Int("c", 24, 5), Int("d", 28, 3));
        await Tick(vm);
        Assert.Equal("b d a c", Shown(vm));
        vm.ToggleSort("DisplayValue");
        Assert.Equal("a c b d", Shown(vm));
    });

    [Fact]
    public Task AnotherClass_StartsInWireOrder_AndItsFirstClickSortsAscending() => WithHero(async (vm, game) =>
    {
        vm.ToggleSort("Name");
        await Show(vm, "Villain");
        Assert.Equal("pet level gold bag", Shown(vm));
        vm.ToggleSort("Name");
        Assert.Equal("bag gold level pet", Shown(vm));
    });

    [Fact]
    public Task AFoundValueInAStruct_IsReached_WhenTheRowsAreSorted() => WithHero(async (vm, game) =>
    {
        static string Struct(string name, int offset)
            => $"{{\"name\":\"{name}\",\"type\":\"Game.Stats\",\"offset\":{offset},\"address\":\"0x{0x1000 + offset:X}\",\"is_value_type\":true}}";
        game.Walks["0x1000"] = Walk(Struct("a", 16), Struct("c", 32), Struct("b", 48));
        game.Walks["0x1020"] = Walk(Int("x", 32, 1), Int("y", 36, 2));
        await Rewalk(vm);
        vm.SortTree("Name", ascending: true);   // c, the one it is in, is last

        vm.FocusOnInstance("0x1000", "0x1024");
        await UiThread.Until(() => vm.SelectedNode?.Name == "y", "the member is selected");
        Assert.Equal("a b c x y", Shown(vm));
        Assert.Equal(0, game.Count("0x1030") + game.Count("0x1010"));
    });

    // ---------- Open rows

    [Fact]
    public Task ARowOpenedDuringAWalk_IsOpenAfterIt() => WithHero(async (vm, game) =>
    {
        game.Hold("0x1000");
        Task<bool> tick = Tick(vm);
        await UiThread.Until(() => game.Count("0x1000") == 2, "the walk reached the game");
        Task expand = vm.ToggleExpandAsync(Row(vm, "pet"));
        Assert.True(Row(vm, "pet").IsLoading);   // its answer comes after the walk's
        game.Release("0x1000");
        await Task.WhenAll(tick, expand);

        Assert.True(Row(vm, "pet").IsExpanded);
        Assert.Equal("pet young age level gold bag", Shown(vm));
    });

    [Fact]
    public Task ARowOpenedAndClosedDuringAWalk_IsClosedAfterIt() => WithHero(async (vm, game) =>
    {
        game.Hold("0x1000");
        game.Hold("0x2000");
        Task<bool> tick = Tick(vm);
        await UiThread.Until(() => game.Count("0x1000") == 2, "the walk reached the game");
        Task expand = vm.ToggleExpandAsync(Row(vm, "pet"));
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Release("0x1000");
        await tick.WaitAsync(TimeSpan.FromSeconds(10));   // without waiting for a row that nobody wants
        game.Release("0x2000");
        await expand;

        Assert.False(Row(vm, "pet").IsExpanded);
        Assert.Equal("pet level gold bag", Shown(vm));
    });

    [Theory]
    [InlineData("0x1000", true)]    // while the object itself is read
    [InlineData("0x3000", true)]    // while the other open row is read again
    [InlineData("0x3000", false)]
    [InlineData("0x2000", false)]   // while its own object is, which fails
    public Task ARowClosedDuringAWalk_StaysClosed(string during, bool readable) => WithHero(async (vm, game) =>
    {
        string good = game.Walks["0x2000"];
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        await vm.ToggleExpandAsync(Row(vm, "bag"));
        if (!readable) game.Walks["0x2000"] = "{\"error\":\"object header unreadable\"}";
        int before = game.Count(during);
        game.Hold(during);
        Task tick = Tick(vm);
        await UiThread.Until(() => game.Count(during) > before, "the walk reached the game");
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Release(during);
        await tick;
        game.Walks["0x2000"] = good;
        if (!readable) await Tick(vm);

        Assert.False(Row(vm, "pet").IsExpanded);
        Assert.Equal("pet level gold bag slots", Shown(vm));
    });

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]    // an auto-refresh tick reads the object meanwhile
    [InlineData(3, false)]
    [InlineData(3, true)]
    public Task AClickOnARowThatIsStillLoading_TakesTheOneBeforeBack(int clicks, bool tick) => WithHero(async (vm, game) =>
    {
        WalkedFieldNode pet = Row(vm, "pet");
        bool open = clicks % 2 == 1;
        game.Hold("0x2000");
        var running = new List<Task> { Click(pet) };
        await UiThread.Until(() => game.Count("0x2000") == 1, "the expand reached the game");
        if (tick) running.Add(Tick(vm));
        for (int i = 1; i < clicks; i++) running.Add(Click(pet));
        Assert.Equal(open ? "⋯" : "▶", pet.ExpandGlyph);
        game.Release("0x2000");
        await Task.WhenAll(running);

        string closed = "pet level gold bag", opened = "pet young age level gold bag";
        Assert.Equal(open, Row(vm, "pet").IsExpanded);
        Assert.Equal(open ? opened : closed, Shown(vm));
        if (!tick) Assert.Equal(1, game.Count("0x2000"));

        await vm.ToggleExpandAsync(Row(vm, "pet"));
        Assert.Equal(open ? closed : opened, Shown(vm));
        if (!tick) Assert.Equal(1, game.Count("0x2000"));   // what was read is kept
    });

    /// <summary>A click on the expander, which does nothing while its command is disabled.</summary>
    private static Task Click(WalkedFieldNode node)
    {
        Assert.True(node.ToggleCommand.CanExecute(null));
        return node.ToggleCommand.ExecuteAsync(null);
    }

    [Fact]
    public Task ARowStillLoadingWhenItsParentIsClosed_IsClosedWhenThatOpensAgain() => WithHero(async (vm, game) =>
    {
        game.Walks["0x2000"] = Walk(Ptr("toy", 24, "0x4000"));
        game.Walks["0x4000"] = Walk(Int("noise", 16, 1));
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Hold("0x4000");
        Task expand = vm.ToggleExpandAsync(Row(vm, "toy"));
        await UiThread.Until(() => game.Count("0x4000") == 1, "the expand reached the game");
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Release("0x4000");
        await expand;

        await vm.ToggleExpandAsync(Row(vm, "pet"));
        Assert.False(Row(vm, "toy").IsExpanded);
        await vm.ToggleExpandAsync(Row(vm, "toy"));
        Assert.Equal("pet toy noise level gold bag", Shown(vm));
    });

    [Fact]
    public Task TheErrorOfAClickOnARowThatATickCouldNotRead_Stays() => WithHero(async (vm, game) =>
    {
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Walks["0x2000"] = "{\"error\":\"object header unreadable\"}";
        await Tick(vm);
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        await Tick(vm);
        Assert.StartsWith("expand pet", vm.ErrorMessage);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AFailedExpand_StaysClosed_AndIsReadAgain(bool thrown) => WithHero(async (vm, game) =>
    {
        string good = game.Walks["0x2000"];
        game.Walks["0x2000"] = thrown ? "[]" : "{\"error\":\"object header unreadable\"}";
        WalkedFieldNode pet = Row(vm, "pet");
        await vm.ToggleExpandAsync(pet);
        Assert.False(pet.IsExpanded);
        Assert.False(pet.IsLoaded);
        Assert.StartsWith("expand pet", vm.ErrorMessage);

        game.Walks["0x2000"] = good;
        await vm.ToggleExpandAsync(pet);
        Assert.True(pet.IsExpanded);
        Assert.Equal("pet young age level gold bag", Shown(vm));
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task AnOpenRowThatFailsInAReWalk_IsTriedOnce() => WithHero(async (vm, game) =>
    {
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Walks["0x2000"] = "{\"error\":\"object header unreadable\"}";
        int before = game.Count("0x2000");
        await Rewalk(vm).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(Row(vm, "pet").IsExpanded);
        Assert.StartsWith("expand pet", vm.ErrorMessage);
        // By the object's header, and by the name of its class.
        Assert.Equal(before + 2, game.Count("0x2000"));
    });

    [Fact]
    public Task AnOpenRowThatFailsInATick_ComesBackWithItsObject() => WithHero(async (vm, game) =>
    {
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        string readable = game.Walks["0x2000"];
        game.Walks["0x2000"] = "{\"error\":\"object header unreadable\"}";
        await Tick(vm);
        await Tick(vm);
        Assert.False(Row(vm, "pet").IsExpanded);
        Assert.StartsWith("expand pet", vm.ErrorMessage);

        game.Walks["0x2000"] = readable;
        await Tick(vm);
        Assert.True(Row(vm, "pet").IsExpanded);
        Assert.Null(vm.ErrorMessage);

        // Closed by the user, it stays closed, also after it was unreadable.
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        await Tick(vm);
        Assert.False(Row(vm, "pet").IsExpanded);
    });

    [Fact]
    public Task ARowThatFailsInATick_LeavesTheUsersOwnMessage() => WithHero(async (vm, game) =>
    {
        await vm.ToggleExpandAsync(Row(vm, "pet"));
        game.Walks["0x2000"] = "{\"error\":\"object header unreadable\"}";
        vm.ErrorMessage = "Enter a numeric value for level.";
        await Tick(vm);
        Assert.Equal("Enter a numeric value for level.", vm.ErrorMessage);
    });

    [Fact]
    public Task AnArrayThatCannotBeRead_StaysClosed() => UiThread.Run(async () =>
    {
        bool readable = false;
        await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, _) => Task.FromResult(cmd switch
        {
            "walkInstance" => Walk("{\"name\":\"hits\",\"type\":\"System.Int32[]\",\"offset\":16,\"address\":\"0x1010\",\"ptr\":\"0x2000\"}"),
            "walkArray" when !readable => "{\"error\":\"header unreadable\"}",
            _ => "{\"length\":1,\"count\":1,\"element_size\":4,\"elements\":[{\"index\":0,\"address\":\"0x2020\",\"value\":7}]}",
        }));
        var vm = new LiveInspectionViewModel(pipe.Adapter, _logger);
        await Show(vm, "Hero");
        await vm.ToggleExpandAsync(Row(vm, "hits"));
        Assert.False(Row(vm, "hits").IsExpanded);
        Assert.Contains("header unreadable", vm.ErrorMessage);

        readable = true;
        await vm.ToggleExpandAsync(Row(vm, "hits"));
        Assert.Equal("hits [0]", Shown(vm));
        await vm.DisposeAsync();
    });

    // ---------- Error message

    [Fact]
    public Task ATick_KeepsAnErrorOfTheUsersOwnAction() => WithHero(async (vm, game) =>
    {
        vm.AddFilterPredicateCommand.Execute(null);
        Assert.Equal("Pick a field to filter on first.", vm.ErrorMessage);
        Assert.True(await Tick(vm));
        Assert.Equal("Pick a field to filter on first.", vm.ErrorMessage);

        await Rewalk(vm);
        Assert.Null(vm.ErrorMessage);
    });

    [Fact]
    public Task ATick_ClearsTheErrorOfAnEarlierWalk() => WithHero(async (vm, game) =>
    {
        string good = game.Walks["0x1000"];
        game.Walks["0x1000"] = "{\"error\":\"address unreadable\"}";
        Assert.False(await Tick(vm));
        Assert.Equal("walkInstance: address unreadable", vm.ErrorMessage);

        game.Walks["0x1000"] = good;
        Assert.True(await Tick(vm));
        Assert.Null(vm.ErrorMessage);
    });

    // ---------- Filter builder

    [Theory]
    [InlineData(16)]
    [InlineData(40)]
    public Task ThePickedFilterField_StaysTheSame_WhenAnotherHasItsName(int offset) => WithHero(async (vm, game) =>
    {
        game.Walks["0x1000"] = Walk(Int("level", 16, 1, from: "Unit"), Int("level", 40, 2));
        await Rewalk(vm);
        vm.SelectedFilterField = vm.FilterFieldOptions.Single(o => o.Offset == offset);
        await Tick(vm);
        Assert.Equal(offset, vm.SelectedFilterField?.Offset);

        // Gone from there: the one that still has the name.
        game.Walks["0x1000"] = Walk(Int("level", 20, 1));
        await Tick(vm);
        Assert.Equal(20, vm.SelectedFilterField?.Offset);
    });

    [Theory]
    [InlineData("System.UInt64", "14695981039346656037", true)]
    [InlineData("System.UInt64", "18446744073709551616", false)]
    [InlineData("System.Int64", "14695981039346656037", false)]
    [InlineData("System.Int64", "-5", true)]
    public Task TheFilterBuilder_TakesWhatTheFieldCanHold(string type, string value, bool taken) => WithHero((vm, _) =>
    {
        vm.SelectedFilterField = new FilterFieldOption("id", 16, type);
        vm.FilterValue1 = value;
        vm.AddFilterPredicateCommand.Execute(null);
        Assert.Equal(taken ? $"[{{\"offset\":16,\"type\":\"{type}\",\"op\":\"==\",\"value\":{value}}}]" : "", vm.FieldFilterJson);
        Assert.Equal(taken, vm.ErrorMessage is null);
        return Task.CompletedTask;
    });
}
