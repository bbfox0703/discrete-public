// ValueSearchWidthTests — an aggregate value scan over widths that cannot hold the value, and a
// scan whose boxes are changed while it runs.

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

public sealed class ValueSearchWidthTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "ValueSearchWidthTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public ValueSearchWidthTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    // ─── One width ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("int16",  "70000",   null)]
    [InlineData("int16",  "-32768",  "-32768")]
    [InlineData("uint16", "-5",      null)]
    [InlineData("uint16", "-0",      "0")]
    [InlineData("int32",  "100.5",   null)]
    [InlineData("int32",  "1e-40",   null)]
    [InlineData("int32",  "100.0",   "100")]
    [InlineData("int32",  "1e5",     "100000")]
    [InlineData("int32",  "0x64",    "100")]
    [InlineData("int64",  "9007199254740993.0",   "9007199254740993")]
    [InlineData("int64",  "9223372036854775808",  null)]
    [InlineData("uint64", "18446744073709551615", "18446744073709551615")]
    [InlineData("uint64", "1e30",    null)]
    [InlineData("float",  "0x64",    "100")]
    [InlineData("float",  "1e39",    null)]
    [InlineData("double", "1e39",    "1E+39")]
    public void AnExactValue_IsHeldOrNot(string type, string text, string? sent)
    {
        Assert.Equal(sent is not null, ValueWidthFit.TryExact(type, text, out JsonElement value));
        if (sent is not null) Assert.Equal(sent, value.GetRawText());
    }

    [Theory]
    [InlineData("uint8",  "-5",     "100",   "0",      "100")]
    [InlineData("int8",   "-500",   "500",   "-128",   "127")]
    [InlineData("int32",  "0.5",    "3.7",   "1",      "3")]
    [InlineData("int32",  "-3.7",   "-0.5",  "-3",     "-1")]
    [InlineData("uint32", "-0.5",   "1e-40", "0",      "0")]
    [InlineData("uint64", "0",      "1e30",  "0",      "18446744073709551615")]
    [InlineData("int64",  "-1e30",  "5",     "-9223372036854775808", "5")]
    [InlineData("int16",  "40000",  "70000", null,     null)]
    [InlineData("uint16", "-9",     "-1",    null,     null)]
    [InlineData("int32",  "3.2",    "3.7",   null,     null)]
    [InlineData("int32",  "200",    "100",   null,     null)]
    [InlineData("double", "200",    "100",   null,     null)]
    [InlineData("float",  "1e39",   "1e40",  null,     null)]
    [InlineData("float",  "0.5",    "2",     "0.5",    "2")]
    public void ARange_IsCutToTheWidth(string type, string from, string to, string? lower, string? upper)
    {
        Assert.Equal(lower is not null, ValueWidthFit.TryRange(type, from, to, out JsonElement lo, out JsonElement hi));
        if (lower is not null) Assert.Equal((lower, upper), (lo.GetRawText(), hi.GetRawText()));
    }

    [Fact]
    public void ARangeBeyondFloat_EndsAtItsLimits()
    {
        Assert.True(ValueWidthFit.TryRange("float", "-1e39", "1e39", out JsonElement lo, out JsonElement hi));
        Assert.Equal((float.MinValue, float.MaxValue), ((float)lo.GetDouble(), (float)hi.GetDouble()));
    }

    // ─── The scans ─────────────────────────────────────────────────────

    /// <summary>A game in which every width holds <c>held</c> candidates; a refine keeps one.</summary>
    private sealed class Game
    {
        private readonly Dictionary<string, (string Type, int Count)> _sessions = new();
        private int _next;
        public Action<string, string>? OnRequest;           // command, width
        public Func<string, string, string?>? Instead;      // command, width -> another answer
        public CommandPipe Pipe = null!;

        public Task<string> Answer(string cmd, JsonElement args)
        {
            string id = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("sessionId", out JsonElement s) ? s.GetString()! : "";
            string type = cmd == "beginValueScan" ? args.GetProperty("dataType").GetString()!
                        : _sessions.TryGetValue(id, out var open) ? open.Type : "";
            OnRequest?.Invoke(cmd, type);
            if (Instead?.Invoke(cmd, type) is { } other) return Task.FromResult(other);
            switch (cmd)
            {
                case "beginValueScan":
                    id = $"{++_next}";
                    _sessions[id] = (type, 3);
                    return Task.FromResult($"{{\"ok\":true,\"sessionId\":\"{id}\",\"totalCandidates\":3,\"candidates\":[{{\"addr\":\"0x{type}\"}}]}}");
                case "refineValueScan":
                    if (!_sessions.TryGetValue(id, out var was)) return Task.FromResult("{\"error\":\"session_not_found\"}");
                    _sessions[id] = (was.Type, 1);
                    return Task.FromResult($"{{\"ok\":true,\"totalCandidates\":1,\"removed\":{was.Count - 1},\"candidates\":[{{\"addr\":\"0x{type}\"}}]}}");
                case "endValueScan":
                    _sessions.Remove(id);
                    break;
            }
            return Task.FromResult("{\"ok\":true}");
        }

        public string[] Open => _sessions.Values.Select(s => s.Type).ToArray();
        public int Count(string cmd) => Pipe.Seen.Count(r => r.Cmd == cmd);
    }

    private static readonly string[] AllButBytes = { "int16", "uint16", "int32", "uint32", "int64", "uint64", "float", "double" };

    private Task WithGame(Func<ValueSearchViewModel, Game, Task> body) => UiThread.Run(async () =>
    {
        var game = new Game();
        await using CommandPipe pipe = game.Pipe = await CommandPipe.StartAsync(game.Answer);
        var vm = new ValueSearchViewModel(pipe.Adapter, _logger) { SelectedDataType = ValueSearchViewModel.AggregateNoByte };
        await body(vm, game).ConfigureAwait(true);
    });

    private static Task Next(ValueSearchViewModel vm, string refine, string value = "", string to = "")
    {
        vm.SelectedRefineType = refine;
        vm.ValueText   = value;
        vm.ValueToText = to;
        return vm.NextScanAsync();
    }

    [Theory]
    [InlineData("exact",    "70000", "int16, uint16",                                  6, 18)]
    [InlineData("newValue", "-5",    "uint16, uint32, uint64",                         5, 19)]
    [InlineData("exact",    "100.5", "int16, uint16, int32, uint32, int64, uint64",    2, 22)]
    public Task AWidthThatCannotHoldTheValue_Ends(string refine, string value, string gone, int left, int removed)
        => WithGame(async (vm, game) =>
        {
            vm.ValueText = "100";
            await vm.FirstScanAsync();
            await Next(vm, refine, value);

            string[] kept = AllButBytes.Except(gone.Split(", ")).ToArray();
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(kept, game.Open);
            Assert.Contains($"across {left} width(s) — {left} remaining", vm.StatusMessage);
            Assert.Contains($"removed {removed} this round", vm.StatusMessage);
            Assert.EndsWith($" {gone}: dropped, no such value in this width.", vm.StatusMessage);

            await Next(vm, "unchanged");
            Assert.Equal(kept.Select(t => "0x" + t), vm.Results.Select(r => r.Address));
            Assert.Contains($"{left} remaining", vm.StatusMessage);
            Assert.DoesNotContain("dropped", vm.StatusMessage);
        });

    [Fact]
    public Task ARange_RefinesEveryWidthWithinItsLimits() => WithGame(async (vm, game) =>
    {
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        await Next(vm, "range", "-5", "50000.5");
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(AllButBytes, game.Open);
        Assert.Equal(
            new[] { "-5..32767", "0..50000", "-5..50000", "0..50000", "-5..50000", "0..50000", "-5..50000.5", "-5..50000.5" },
            Bounds(game, "refineValueScan"));
    });

    [Fact]
    public Task AFirstScanOverARange_ScansEveryWidthWithinItsLimits() => WithGame(async (vm, game) =>
    {
        vm.SelectedScanType = "range";
        vm.ValueText        = "-5";
        vm.ValueToText      = "70000";
        await vm.FirstScanAsync();
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(
            new[] { "-5..32767", "0..65535", "-5..70000", "0..70000", "-5..70000", "0..70000", "-5..70000", "-5..70000" },
            Bounds(game, "beginValueScan"));
    });

    private static IEnumerable<string> Bounds(Game game, string cmd) => game.Pipe.Seen.Where(r => r.Cmd == cmd)
        .Select(r => $"{r.Args.GetProperty("value").GetRawText()}..{r.Args.GetProperty("valueTo").GetRawText()}");

    [Fact]
    public Task AFirstScanOverAnEmptyRange_SaysSo() => WithGame(async (vm, game) =>
    {
        vm.SelectedScanType = "range";
        vm.ValueText        = "200";
        vm.ValueToText      = "100";
        await vm.FirstScanAsync();
        Assert.Contains("can hold a value from 200 to 100", vm.ErrorMessage);
        Assert.Equal(0, game.Count("beginValueScan"));
    });

    [Fact]
    public Task WhenEveryWidthWouldEnd_NothingDoes() => WithGame(async (vm, game) =>
    {
        // Only the integer widths are left.
        game.Instead = (cmd, type) => cmd == "beginValueScan" && type is "float" or "double" ? "{\"error\":\"no\"}" : null;
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        int rows = vm.Results.Count;
        await Next(vm, "exact", "100.5");
        Assert.Equal("Refine mode 'exact': None of the scanned widths (int16, uint16, int32, uint32, int64, uint64) can hold 100.5.", vm.ErrorMessage);
        Assert.Equal("Next Scan failed.", vm.StatusMessage);
        Assert.Equal(rows, vm.Results.Count);
        Assert.Equal(6, game.Open.Length);
        Assert.Equal(0, game.Count("refineValueScan") + game.Count("endValueScan"));
    });

    [Theory]
    [InlineData(true)]    // cancelled before a width was refined
    [InlineData(false)]   // refused for every width that could take the value
    public Task AStepThatWasNotTaken_EndsNoWidth(bool cancel) => WithGame(async (vm, game) =>
    {
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        game.Instead = (cmd, _) =>
        {
            if (cmd != "refineValueScan") return null;
            if (!cancel) return "{\"error\":\"busy\"}";
            vm.CancelScanCommand.Execute(null);
            return "{\"error\":\"cancelled\"}";
        };
        await Next(vm, "exact", "70000");
        Assert.Equal(cancel ? 1 : 6, game.Count("refineValueScan"));
        Assert.Equal(8, game.Open.Length);
        Assert.Equal(0, game.Count("endValueScan"));
        Assert.True(vm.HasSession);
    });

    [Fact]
    public Task WhenTheOtherSessionsAreGone_TheSearchIsOver() => WithGame(async (vm, game) =>
    {
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        int rows = vm.Results.Count;
        game.Instead = (cmd, _) => cmd == "refineValueScan" ? "{\"error\":\"session_not_found\"}" : null;
        await Next(vm, "exact", "70000");
        Assert.Equal(ValueSearchViewModel.SessionExpiredMessage, vm.ErrorMessage);
        Assert.False(vm.HasSession);
        Assert.Equal(rows, vm.Results.Count);
        Assert.Equal(2, game.Count("endValueScan"));
    });

    // ─── The boxes while a scan runs ───────────────────────────────────

    [Fact]
    public Task AnAggregateFirstScan_IsTheOneThatWasStarted() => WithGame(async (vm, game) =>
    {
        vm.ValueText = "100";
        await vm.FirstScanAsync();

        void Change()
        {
            vm.SelectedDataType = "string";
            vm.SelectedScanType = "range";
            vm.ValueText        = "7";
            vm.ToleranceText    = "9";
            vm.Limit            = 1;
            vm.MaxCandidates    = 5;
            vm.ParallelScan     = false;
        }
        // While the sessions of the last scan are closed, which comes before the first width.
        game.OnRequest = (cmd, _) => { if (cmd == "endValueScan") Change(); };
        await vm.FirstScanAsync();

        var begins = game.Pipe.Seen.Where(r => r.Cmd == "beginValueScan").Skip(8).Select(r => r.Args).ToArray();
        Assert.Equal(AllButBytes, begins.Select(a => a.GetProperty("dataType").GetString()));
        Assert.All(begins, a =>
        {
            Assert.Equal("exact", a.GetProperty("scanType").GetString());
            Assert.Equal("100", a.GetProperty("value").GetRawText());
            Assert.Equal(0.5, a.GetProperty("tolerance").GetDouble());
            Assert.Equal(10000, a.GetProperty("limit").GetInt32());
            Assert.False(a.TryGetProperty("retainCap", out _));
            Assert.False(a.TryGetProperty("parallel", out _));
        });
        Assert.Equal(8, vm.Results.Count);
    });

    [Fact]
    public Task AnAggregateNextScan_KeepsItsComparator() => WithGame(async (vm, game) =>
    {
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        game.OnRequest = (_, _) => { vm.SelectedRefineType = "decreased"; vm.ToleranceText = "9"; };
        await Next(vm, "unchanged");
        var refines = game.Pipe.Seen.Where(r => r.Cmd == "refineValueScan").Select(r => r.Args).ToArray();
        Assert.Equal(8, refines.Length);
        Assert.All(refines, a => Assert.Equal("unchanged", a.GetProperty("scanType").GetString()));
        Assert.All(refines, a => Assert.Equal(0.5, a.GetProperty("tolerance").GetDouble()));
        Assert.StartsWith("refined 'unchanged'", vm.StatusMessage);
    });

    [Fact]
    public Task ASingleScan_RemembersTheTypeItScanned() => WithGame(async (vm, game) =>
    {
        vm.SelectedDataType = "int32";
        vm.ValueText        = "100";
        game.OnRequest = (cmd, _) => { if (cmd == "beginValueScan") vm.SelectedDataType = ValueSearchViewModel.AggregateAll; };
        await vm.FirstScanAsync();
        Assert.Null(vm.ErrorMessage);

        game.OnRequest = (_, _) => vm.SelectedRefineType = "changed";
        await Next(vm, "exact", "101");
        Assert.Null(vm.ErrorMessage);
        Assert.StartsWith("refined 'exact'", vm.StatusMessage);
        await Next(vm, "exact", "100.5");
        Assert.Contains("not a valid int32", vm.ErrorMessage);
    });

    [Fact]
    public Task AGroupFirstScan_KeepsItsLimits() => WithGame(async (vm, game) =>
    {
        vm.IsGroupMode    = true;
        vm.GroupSessionId = "9";
        vm.GroupInputs[0].Value = "1";
        vm.GroupInputs[1].Value = "2";
        game.OnRequest = (cmd, _) =>
        {
            if (cmd != "endGroupScan") return;
            vm.Limit         = 1;
            vm.MaxCandidates = 5;
            vm.ParallelScan  = false;
        };
        await vm.GroupFirstScanAsync();
        JsonElement begin = Assert.Single(game.Pipe.Seen, r => r.Cmd == "beginGroupScan").Args;
        Assert.Equal(10000, begin.GetProperty("limit").GetInt32());
        Assert.Equal(200000, begin.GetProperty("retainCap").GetInt32());
        Assert.False(begin.TryGetProperty("parallel", out _));
    });

    /// <summary>A range bound may have a fraction that a double has no room for: it rounds inwards.</summary>
    [Fact]
    public void ABoundWithAFractionBeyondADouble_IsANumber_AndRoundsInwards()
    {
        foreach (string to in new[] { "638500000000000123.5", "5000000000000000.5" })
        {
            Assert.True(ValueWidthFit.IsNumber(to, out string error), error);
            Assert.True(ValueWidthFit.TryRange("int64", "0", to, out _, out JsonElement hi));
            Assert.Equal(to[..^2], hi.GetRawText());
        }
    }
}
