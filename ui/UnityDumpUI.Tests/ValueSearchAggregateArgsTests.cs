// ValueSearchAggregateArgsTests — a value or an upper bound that no numeric width can take is an
// error of the user's input: nothing was searched, so nothing was found to be gone.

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

public sealed class ValueSearchAggregateArgsTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "ValueSearchAggregateArgsTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;

    public ValueSearchAggregateArgsTests() => _logger = new FileLogger(Path.Combine(_tempDir, "logs"));

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private Task WithSearch(Func<ValueSearchViewModel, CommandPipe, Task> body)
        => UiThread.Run(async () =>
        {
            int session = 0;
            await using CommandPipe pipe = await CommandPipe.StartAsync((cmd, _) => Task.FromResult(cmd switch
            {
                "beginValueScan"  => $"{{\"ok\":true,\"sessionId\":\"{++session}\",\"totalCandidates\":1,\"candidates\":[{{\"addr\":\"0x1000\"}}]}}",
                "refineValueScan" => "{\"ok\":true,\"totalCandidates\":1,\"removed\":0,\"candidates\":[{\"addr\":\"0x1000\"}]}",
                _                 => "{\"ok\":true}",
            }));
            var vm = new ValueSearchViewModel(pipe.Adapter, _logger) { SelectedDataType = ValueSearchViewModel.AggregateNoByte };
            await body(vm, pipe).ConfigureAwait(true);
        });

    private static int Count(CommandPipe pipe, string cmd) => pipe.Seen.Count(r => r.Cmd == cmd);

    [Theory]
    [InlineData("exact",    "",      "",    "Refine mode 'exact': Value cannot be empty.")]
    [InlineData("newValue", "12o",   "",    "Refine mode 'newValue': Value '12o' is not a valid number.")]
    [InlineData("range",    "5",     "",    "Refine mode 'range': Range upper bound: Value cannot be empty.")]
    [InlineData("range",    "5",     "9o",  "Refine mode 'range': Range upper bound: Value '9o' is not a valid number.")]
    [InlineData("range",    "x",     "9",   "Refine mode 'range': Value 'x' is not a valid number.")]
    public Task ANextScanWithAnUnusableValue_KeepsTheRowsAndTheSessions(string refine, string value, string to, string error)
        => WithSearch(async (vm, pipe) =>
        {
            vm.ValueText = "100";
            await vm.FirstScanAsync();
            Assert.Single(vm.Results);

            vm.SelectedRefineType = refine;
            vm.ValueText   = value;
            vm.ValueToText = to;
            await vm.NextScanAsync();

            Assert.Equal(error, vm.ErrorMessage);
            Assert.Equal("Next Scan failed.", vm.StatusMessage);
            Assert.Single(vm.Results);
            Assert.Single(vm.FilteredResults);
            Assert.Equal(0, Count(pipe, "refineValueScan"));

            // Every session is there for the corrected value.
            vm.SelectedRefineType = "exact";
            vm.ValueText = "100";
            await vm.NextScanAsync();
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(8, Count(pipe, "refineValueScan"));
        });

    [Fact]
    public Task AValueThatFitsSomeWidths_RefinesThose() => WithSearch(async (vm, pipe) =>
    {
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        vm.ValueText = "1.5";
        await vm.NextScanAsync();
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(2, Count(pipe, "refineValueScan"));
    });

    // Sessions of some widths only: the number is fine, the widths are not.
    [Fact]
    public Task AValueTooLargeForEveryScannedWidth_NamesTheWidth() => WithSearch(async (vm, pipe) =>
    {
        vm.SelectedScanType = "range";
        vm.ValueText   = "0";
        vm.ValueToText = "1e39";   // float cannot hold it, double can
        await vm.FirstScanAsync();
        Assert.Equal(1, Count(pipe, "beginValueScan"));
        Assert.Null(vm.ErrorMessage);
        vm.ValueText = "1e400";
        await vm.NextScanAsync();
        Assert.Contains("'1e400'", vm.ErrorMessage);
        Assert.Single(vm.Results);
    });

    [Theory]
    [InlineData("exact", "12o", "",  "Value '12o' is not a valid number.")]
    [InlineData("range", "5",   "",  "Range upper bound: Value cannot be empty.")]
    public Task AFirstScanWithAnUnusableValue_IsAnError(string scan, string value, string to, string error)
        => WithSearch(async (vm, pipe) =>
        {
            vm.SelectedScanType = scan;
            vm.ValueText   = value;
            vm.ValueToText = to;
            await vm.FirstScanAsync();
            Assert.Equal(error, vm.ErrorMessage);
            Assert.Equal("First Scan failed.", vm.StatusMessage);
            Assert.False(vm.IsBusy);
            Assert.Equal(0, Count(pipe, "beginValueScan"));
        });

    [Fact]
    public Task TheUpperBound_IsShownForEitherRange_AndSentForItsOwn() => WithSearch(async (vm, pipe) =>
    {
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(vm.NeedsValueTo);
        vm.SelectedRefineType = "range";
        Assert.True(vm.NeedsValueTo);
        Assert.Contains(nameof(vm.NeedsValueTo), changed);

        // The refine mode is no part of a First Scan.
        vm.ValueText = "100";
        await vm.FirstScanAsync();
        Assert.Null(vm.ErrorMessage);
        Assert.All(pipe.Seen.Where(r => r.Cmd == "beginValueScan"), r => Assert.False(r.Args.TryGetProperty("valueTo", out _)));
        vm.SelectedDataType = "int32";
        await vm.FirstScanAsync();
        Assert.Null(vm.ErrorMessage);

        vm.SelectedScanType   = "range";
        vm.SelectedRefineType = "unchanged";
        Assert.True(vm.NeedsValueTo);
        changed.Clear();
        vm.SelectedDataType = "string";
        Assert.False(vm.NeedsValueTo);
        Assert.Contains(nameof(vm.NeedsValueTo), changed);
    });
}
