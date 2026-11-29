// ValueSearchSessionTests.cs — ValueSearchViewModel scan commands driven through a
// fake pipe: group slots with the aggregate data types, and a Next Scan whose
// session no longer exists in the DLL.

using System;
using System.Collections.Generic;
using System.IO;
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
}
