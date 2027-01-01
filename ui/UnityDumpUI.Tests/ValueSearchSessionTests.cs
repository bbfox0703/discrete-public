// ValueSearchSessionTests.cs — ValueSearchViewModel scan commands driven through a
// fake pipe: group slots with the aggregate data types, and a Next Scan whose
// session no longer exists in the DLL.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class ValueSearchSessionTests : IDisposable
{
    private const string Gone = """{ "error": "session_not_found" }""";

    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "ValueSearchSessionTests_" + Guid.NewGuid().ToString("N"));

    public ValueSearchSessionTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private ValueSearchViewModel BuildVm(TeleportFakePipe pipe)
        => new(pipe.Adapter, new FileLogger(Path.Combine(_tempDir, "logs-" + Guid.NewGuid().ToString("N"))));

    private static string Cmd(string requestLine)
    {
        using var doc = JsonDocument.Parse(requestLine);
        return doc.RootElement.GetProperty("cmd").GetString()!;
    }

    [Theory]
    [InlineData(ValueSearchViewModel.AggregateNoByte, "aggregateNoByte")]
    [InlineData(ValueSearchViewModel.AggregateAll, "aggregateAll")]
    public async Task GroupScan_AggregateSlots_ReachTheWire(string display, string wire)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            """{ "ok": true, "sessionId": "7", "totalCandidates": 0, "candidates": [] }""",
            """{ "ok": true, "sessionId": "7", "totalCandidates": 0, "removed": 0, "candidates": [] }""",
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.IsGroupMode = true;
            vm.GroupInputs[0].DataType = display;
            vm.GroupInputs[0].Value    = "638500000000000123";
            vm.GroupInputs[1].DataType = display;
            vm.GroupInputs[1].Value    = "1.5";
            await vm.GroupFirstScanAsync().ConfigureAwait(true);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal("7", vm.GroupSessionId);

            vm.GroupInputs[0].ScanType = "newValue";
            vm.GroupInputs[0].Value    = "638500000000000124";
            vm.GroupInputs[1].ScanType = "range";
            vm.GroupInputs[1].Value    = "1";
            vm.GroupInputs[1].ValueTo  = "2.5";
            await vm.GroupNextScanAsync().ConfigureAwait(true);
            Assert.Null(vm.ErrorMessage);

            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            Assert.Equal("beginGroupScan", Cmd(reqs[0]));
            JsonElement first = TeleportFakePipe.Params(reqs[0]).GetProperty("slots");
            Assert.Equal(wire, first[0].GetProperty("dataType").GetString());
            Assert.Equal("638500000000000123", first[0].GetProperty("value").GetRawText());
            Assert.Equal("1.5", first[1].GetProperty("value").GetRawText());

            Assert.Equal("refineGroupScan", Cmd(reqs[1]));
            JsonElement next = TeleportFakePipe.Params(reqs[1]).GetProperty("slots");
            Assert.Equal("638500000000000124", next[0].GetProperty("value").GetRawText());
            Assert.Equal("2.5", next[1].GetProperty("valueTo").GetRawText());
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task GroupScan_ARangeThatNoWidthHasAValueIn_IsNotSent_AndKeepsTheSession()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            """{ "ok": true, "sessionId": "7", "totalCandidates": 1, "candidates": [{ "instAddr": "0x10", "asm": "Game", "slots": [] }] }""",
            """{ "ok": true, "sessionId": "7", "totalCandidates": 0, "removed": 1, "candidates": [] }""",
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.IsGroupMode = true;
            vm.GroupInputs[0].Value = "7";
            GroupSlotInput range = vm.GroupInputs[1];
            (range.ScanType, range.Value, range.ValueTo) = ("range", "5", "3");
            await vm.GroupFirstScanAsync().ConfigureAwait(true);
            Assert.StartsWith("Slot 2: None of the scanned widths (int16, ", vm.ErrorMessage);
            Assert.EndsWith("can hold a value from 5 to 3.", vm.ErrorMessage);
            Assert.False(vm.HasGroupSession);

            // Beyond the small widths, and no whole number: the DLL cuts it to each width.
            (range.Value, range.ValueTo) = ("-0.5", "50000");
            await vm.GroupFirstScanAsync().ConfigureAwait(true);
            Assert.Null(vm.ErrorMessage);
            Assert.Single(vm.GroupResults);

            (range.Value, range.ValueTo) = ("5", "3");
            await vm.GroupNextScanAsync().ConfigureAwait(true);
            Assert.EndsWith("can hold a value from 5 to 3.", vm.ErrorMessage);
            Assert.Equal("Next Scan failed.", vm.StatusMessage);
            Assert.Equal("7", vm.GroupSessionId);
            Assert.Single(vm.GroupResults);

            // A type picked by name goes to the DLL as it is.
            range.DataType = "int32";
            await vm.GroupNextScanAsync().ConfigureAwait(true);
            Assert.Null(vm.ErrorMessage);

            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            Assert.Equal(new[] { "beginGroupScan", "refineGroupScan" }, reqs.Select(Cmd));
            JsonElement sent = TeleportFakePipe.Params(reqs[0]).GetProperty("slots")[1];
            Assert.Equal(("-0.5", "50000"), (sent.GetProperty("value").GetRawText(), sent.GetProperty("valueTo").GetRawText()));
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task GroupNextScan_SessionGone_ClearsTheSession()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[] { Gone }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.IsGroupMode    = true;
            vm.GroupSessionId = "7";
            foreach (GroupSlotInput s in vm.GroupInputs) s.ScanType = "unchanged";
            await vm.GroupNextScanAsync().ConfigureAwait(true);

            Assert.False(vm.HasGroupSession);
            Assert.False(vm.GroupNextScanCommand.CanExecute(null));
            Assert.Equal(ValueSearchViewModel.SessionExpiredMessage, vm.ErrorMessage);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task GroupNextScan_AsksForTheLimit_AndSaysWhatIsLeftOutOrHidden()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            """
            { "ok": true, "sessionId": "7", "count": 2, "totalCandidates": 9, "removed": 4, "truncated": true, "candidates": [
              { "instAddr": "0x1000", "asm": "Assembly-CSharp", "class": "Hero" },
              { "instAddr": "0x2000", "asm": "UnityEngine.UI", "class": "Slider" } ] }
            """.ReplaceLineEndings(" "),
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.IsGroupMode    = true;
            vm.Limit          = 2;
            vm.GroupSessionId = "7";
            foreach (GroupSlotInput s in vm.GroupInputs) s.ScanType = "unchanged";
            await vm.GroupNextScanAsync().ConfigureAwait(true);

            Assert.Null(vm.ErrorMessage);
            Assert.StartsWith("1 shown (1 system hidden) of 9 group candidate(s) remaining, removed 4", vm.StatusMessage);
            Assert.EndsWith("Raise Limit or refine again to see the rest.", vm.StatusMessage);
            string request = Assert.Single(await fp.ServerTask.ConfigureAwait(true));
            Assert.Equal(2, TeleportFakePipe.Params(request).GetProperty("limit").GetInt32());
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task NextScan_SessionGone_ClearsTheSessionAndKeepsTheRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[] { Gone }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.Results.Add(new ValueSearchRow(new ValueScanCandidate { Address = "0x1000" }));
            vm.SessionId          = "3";
            vm.SelectedRefineType = "unchanged";
            await vm.NextScanAsync().ConfigureAwait(true);

            Assert.False(vm.HasSession);
            Assert.False(vm.NextScanCommand.CanExecute(null));
            Assert.Equal(ValueSearchViewModel.SessionExpiredMessage, vm.ErrorMessage);
            Assert.Single(vm.Results);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task AggregateNextScan_EverySessionGone_ClearsThemAndKeepsTheRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // "1.5" fits only the two floating-point widths.
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            """{ "ok": true, "sessionId": "1", "totalCandidates": 1, "candidates": [ { "addr": "0x1000" } ] }""",
            """{ "ok": true, "sessionId": "2", "totalCandidates": 0, "candidates": [] }""",
            Gone,
            Gone,
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.SelectedDataType = ValueSearchViewModel.AggregateNoByte;
            vm.ValueText        = "1.5";
            await vm.FirstScanAsync().ConfigureAwait(true);
            Assert.True(vm.HasSession);

            vm.SelectedRefineType = "unchanged";
            await vm.NextScanAsync().ConfigureAwait(true);
            Assert.False(vm.HasSession);
            Assert.Equal(ValueSearchViewModel.SessionExpiredMessage, vm.ErrorMessage);
            Assert.Single(vm.Results);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    private static string Hits(string session, int first, int count, string extra = "")
    {
        string rows = string.Join(", ", Enumerable.Range(first, count).Select(i => $$"""{ "addr": "0x{{i:X}}" }"""));
        return $$"""{ "ok": true, "sessionId": "{{session}}", "totalCandidates": {{count}}, {{extra}} "candidates": [ {{rows}} ] }""";
    }

    [Fact]
    public async Task AggregateFirstScan_OneWidthFillsTheLimit_EveryWidthIsStillScannedShownAndKept()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] widths = { "int16", "uint16", "int32", "uint32", "int64", "uint64", "float", "double" };
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            Hits("1", 0x1000, 10, "\"rawTruncated\": true, \"truncated\": true,"),
            Hits("2", 0x1000, 10), Hits("3", 0x3000, 1), Hits("4", 0x3000, 1),
            Hits("5", 0, 0), Hits("6", 0, 0),
            Hits("7", 0x7000, 10, "\"retainTruncated\": true, \"truncated\": true,"), Hits("8", 0, 0),
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.SelectedDataType = ValueSearchViewModel.AggregateNoByte;
            vm.ValueText        = "100";
            vm.Limit            = 10;
            vm.MaxCandidates    = 12345;
            await vm.FirstScanAsync().ConfigureAwait(true);

            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            Assert.Equal(widths, reqs.Select(r => TeleportFakePipe.Params(r).GetProperty("dataType").GetString()));
            Assert.All(reqs, r => Assert.Equal(12345, TeleportFakePipe.Params(r).GetProperty("retainCap").GetInt32()));
            Assert.Equal(10, vm.Results.Count);
            Assert.Contains(vm.Results, r => r.Address == "0x3000");
            Assert.Contains(vm.Results, r => r.Address.StartsWith("0x70", StringComparison.Ordinal));
            Assert.Contains("all 8 width(s)", vm.StatusMessage);
            Assert.Contains("truncated at limit=10", vm.StatusMessage);
            Assert.Contains("int16: more matches exist", vm.StatusMessage);
            Assert.Contains("float: only the first matches are kept", vm.StatusMessage);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task AggregateFirstScan_UntouchedMaxCandidates_LeavesTheCapToTheDll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[] { Hits("1", 0, 0), Hits("2", 0, 0) }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.SelectedDataType = ValueSearchViewModel.AggregateNoByte;
            vm.ValueText        = "1.5";
            await vm.FirstScanAsync().ConfigureAwait(true);
            foreach (string r in await fp.ServerTask.ConfigureAwait(true))
                Assert.False(TeleportFakePipe.Params(r).TryGetProperty("retainCap", out _));
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task AggregateFirstScan_Cancelled_KeepsTheFinishedWidthsAndEndsTheLateOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ValueSearchViewModel? vm = null;
        // Request 1 is the second width: the user cancels while its answer is on the way.
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            Hits("1", 0x1000, 2),
            Hits("2", 0x2000, 2),
            """{ "ok": true }""",
        }, ct, beforeAnswer: i =>
        {
            if (i == 1) vm!.CancelScanCommand.Execute(null);
            return Task.CompletedTask;
        });
        try
        {
            vm = BuildVm(fp);
            vm.SelectedDataType = ValueSearchViewModel.AggregateNoByte;
            vm.ValueText        = "100";
            await vm.FirstScanAsync().ConfigureAwait(true);

            Assert.True(vm.HasSession);
            Assert.Equal(2, vm.Results.Count);
            Assert.StartsWith("Scan cancelled", vm.StatusMessage);
            Assert.Contains("all 1 width(s)", vm.StatusMessage);

            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            string end = Assert.Single(reqs, r => Cmd(r) == "endValueScan");
            Assert.Equal("2", TeleportFakePipe.Params(end).GetProperty("sessionId").GetString());
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Theory]
    [InlineData("float", 1)]
    [InlineData(ValueSearchViewModel.AggregateNoByte, 2)]
    public async Task NextScan_SendsTheToleranceOfTheFirstScan(string dataType, int widths)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var answers = new List<string>();
        for (int i = 0; i < 2 * widths; i++) answers.Add(Hits((i % widths + 1).ToString(), 0x1000, 1));
        var fp = await TeleportFakePipe.StartAsync(answers, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.SelectedDataType   = dataType;
            vm.ValueText          = "99.5";
            vm.ToleranceText      = "0.25";
            await vm.FirstScanAsync().ConfigureAwait(true);
            vm.SelectedRefineType = "exact";
            vm.ValueText          = "89.5";
            await vm.NextScanAsync().ConfigureAwait(true);
            Assert.Null(vm.ErrorMessage);

            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            Assert.Equal(widths, reqs.Count(r => Cmd(r) == "refineValueScan"));
            Assert.All(reqs, r => Assert.Equal(0.25, TeleportFakePipe.Params(r).GetProperty("tolerance").GetDouble()));
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task FirstScan_CancelledWhileItClosesTheOldSessions_StillClosesAllOfThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ValueSearchViewModel? vm = null;
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            Hits("1", 0x1000, 1), Hits("2", 0x2000, 1),
            """{ "ok": true }""", """{ "ok": true }""",
        }, ct, beforeAnswer: i =>
        {
            if (i == 2) vm!.CancelScanCommand.Execute(null);
            return Task.CompletedTask;
        });
        try
        {
            vm = BuildVm(fp);
            vm.SelectedDataType = ValueSearchViewModel.AggregateNoByte;
            vm.ValueText        = "1.5";
            await vm.FirstScanAsync().ConfigureAwait(true);
            Assert.True(vm.HasSession);

            await vm.FirstScanAsync().ConfigureAwait(true);
            Assert.False(vm.HasSession);
            Assert.StartsWith("Scan cancelled", vm.StatusMessage);

            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            Assert.Equal(new[] { "1", "2" }, reqs.Where(r => Cmd(r) == "endValueScan")
                .Select(r => TeleportFakePipe.Params(r).GetProperty("sessionId").GetString()));
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public void ShareRows_ShortGroupsKeepTheirRows()
    {
        static List<int> G(int first, int count) => Enumerable.Range(first, count).ToList();
        static List<int> Share(int limit, params List<int>[] groups)
            => ValueSearchViewModel.ShareRows(groups, x => x.ToString(CultureInfo.InvariantCulture), limit);

        Assert.Equal(new[] { 1, 11, 12 }, Share(100, G(1, 1), G(11, 2)));
        List<int> cut = Share(23, G(100, 50), G(200, 3), G(300, 40));
        Assert.Equal((10, 3, 10), (cut.Count(x => x < 200), cut.Count(x => x is >= 200 and < 300), cut.Count(x => x >= 300)));
        // A row both hold: the long group's turn does not come to it, the short one's does.
        Assert.Equal(new[] { 1, 2, 3, 50, 90, 91 }, Share(6, G(1, 60), new List<int> { 50 }, G(90, 9)));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Share(10, G(1, 3), G(1, 4)).Order());
        Assert.Empty(Share(0, G(1, 5)));
        Assert.Empty(Share(10));
    }

    [Theory]
    [InlineData("float", 1)]
    [InlineData(ValueSearchViewModel.AggregateNoByte, 2)]
    public async Task NextScan_CancelledWhileTheAnswerIsOnTheWay_ShowsWhatTheGameNowHolds(string dataType, int widths)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ValueSearchViewModel? vm = null;
        var answers = new List<string>();
        for (int i = 0; i < widths; i++) answers.Add(Hits($"{i + 1}", 0x1000 * (i + 1), 2));
        for (int i = 0; i < widths; i++) answers.Add(Hits($"{i + 1}", 0x1000 * (i + 1), 1));
        var fp = await TeleportFakePipe.StartAsync(answers, ct, beforeAnswer: i =>
        {
            if (i == widths) vm!.CancelScanCommand.Execute(null);
            return Task.CompletedTask;
        });
        try
        {
            vm = BuildVm(fp);
            vm.SelectedDataType = dataType;
            vm.ValueText        = "1.5";
            await vm.FirstScanAsync().ConfigureAwait(true);
            Assert.Equal(2 * widths, vm.Results.Count);

            vm.SelectedRefineType = "unchanged";
            await vm.NextScanAsync().ConfigureAwait(true);
            Assert.Equal(widths, vm.Results.Count);
            Assert.StartsWith("refined 'unchanged'", vm.StatusMessage);
            Assert.True(vm.HasSession);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Theory]
    [InlineData(true, "an instance may be missing")]
    [InlineData(false, "refine to narrow")]
    public async Task GroupScan_SaysWhenAnInstanceMayBeMissing(bool raw, string expected)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string rawJson = raw ? "true" : "false";
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            $$"""{ "ok": true, "sessionId": "7", "truncated": true, "rawTruncated": {{rawJson}}, "candidates": [] }""",
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.IsGroupMode = true;
            vm.GroupInputs[0].Value = "1";
            vm.GroupInputs[1].Value = "2";
            await vm.GroupFirstScanAsync().ConfigureAwait(true);
            Assert.Null(vm.ErrorMessage);
            Assert.Contains(expected, vm.StatusMessage);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    private static string CutHits(string session, int first, int count, int total)
    {
        string rows = string.Join(", ", Enumerable.Range(first, count).Select(i => $$"""{ "addr": "0x{{i:X}}" }"""));
        return $$"""{ "ok": true, "sessionId": "{{session}}", "totalCandidates": {{total}}, "truncated": true, "candidates": [ {{rows}} ] }""";
    }

    [Theory]
    [InlineData(700, 700)]
    [InlineData(999999, ValueSearchViewModel.MaxDisplayRows)]
    public async Task NextScan_AsksForTheLimit_AndSaysWhenRowsAreLeftOut(int limit, int sent)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[] { CutHits("3", 0x1000, 3, 20) }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.SessionId          = "3";
            vm.Limit              = limit;
            vm.SelectedRefineType = "unchanged";
            await vm.NextScanAsync().ConfigureAwait(true);

            Assert.Null(vm.ErrorMessage);
            string request = Assert.Single(await fp.ServerTask.ConfigureAwait(true));
            Assert.Equal(sent, TeleportFakePipe.Params(request).GetProperty("limit").GetInt32());
            Assert.Contains("20 remaining (showing 3 of 20", vm.StatusMessage);
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public async Task AggregateNextScan_SharesTheLimitBetweenTheWidths()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var fp = await TeleportFakePipe.StartAsync(new[]
        {
            Hits("1", 0x1000, 1), Hits("2", 0x2000, 1),
            CutHits("1", 0x1000, 4, 10), Hits("2", 0x2000, 2),
        }, ct);
        try
        {
            var vm = BuildVm(fp);
            vm.SelectedDataType = ValueSearchViewModel.AggregateNoByte;
            vm.ValueText        = "1.5";
            vm.Limit            = 4;
            await vm.FirstScanAsync().ConfigureAwait(true);
            vm.SelectedRefineType = "unchanged";
            await vm.NextScanAsync().ConfigureAwait(true);

            Assert.Null(vm.ErrorMessage);
            Assert.Equal(new[] { "0x1000", "0x1001", "0x2000", "0x2001" }, vm.Results.Select(r => r.Address));
            Assert.Contains("12 remaining (showing 4 of 12", vm.StatusMessage);
            List<string> reqs = await fp.ServerTask.ConfigureAwait(true);
            Assert.All(reqs.Where(r => Cmd(r) == "refineValueScan"),
                r => Assert.Equal(4, TeleportFakePipe.Params(r).GetProperty("limit").GetInt32()));
        }
        finally { await fp.DisposeAsync().ConfigureAwait(true); }
    }

    [Fact]
    public void RefineShownNote_KeepsTheFiltersAndTheCutApart()
    {
        Assert.Equal(string.Empty, ValueSearchViewModel.RefineShownNote(5, 5, 5, cut: false));
        Assert.Equal(" (showing 2 after filters)", ValueSearchViewModel.RefineShownNote(5, 2, 5, cut: false));
        Assert.StartsWith(" (showing 5 of 9;", ValueSearchViewModel.RefineShownNote(5, 5, 9, cut: true));
        Assert.StartsWith(" (showing 5 of 9, 2 left after filters;", ValueSearchViewModel.RefineShownNote(5, 2, 9, cut: true));
    }
}
