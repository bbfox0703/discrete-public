// SpcOperandTests — an operand box of the SPC query that is empty against one that cannot be read.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public sealed class SpcOperandTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "SpcOperandTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;
    private readonly SpcQueryViewModel _spc;

    public SpcOperandTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        var settings = new UserSettings { SnapshotDbDirectory = Path.Combine(_tempDir, "db"), AutoSaveSnapshots = false };
        var snap = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), _logger), settings);
        _spc = new SpcQueryViewModel(snap, _logger);
        // f0..f19 hold 1000, 1100 .. 2900, and 100 more in the second snapshot.
        foreach (int s in new[] { 0, 1 })
            snap.Snapshots.Add(new SnapshotEnvelope
            {
                ServerId = $"{s}", Label = $"{s}", CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T1{s}:00:00Z",
                GameBuildId = "b", GameSessionId = "s", TotalClasses = 1, TotalInstances = 1, ClassesLoaded = true,
                Classes = new List<SnapshotClassEntry>
                {
                    new()
                    {
                        Assembly = "Assembly-CSharp", Namespace = "G", Name = "Player",
                        Instances = new List<SnapshotInstanceEntry>
                        {
                            new()
                            {
                                Address = "0x1",
                                Fields = Enumerable.Range(0, 20).Select(i => new SnapshotFieldEntry
                                    { Name = $"f{i}", Type = "System.Int32", Offset = 16 + 4 * i, ValueRaw = $"{1000 + 100 * (i + s)}" }).ToList(),
                            },
                        },
                    },
                },
            });
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    [Theory]
    [InlineData(SpcPredicateKind.Range,      "1,100", "1200",  "Operand '1,100' is not a number")]
    [InlineData(SpcPredicateKind.Range,      "1100",  "1 200", "Operand 2 '1 200' is not a number")]
    [InlineData(SpcPredicateKind.Range,      "",      "12oo",  "Operand 2 '12oo' is not a number")]
    [InlineData(SpcPredicateKind.Range,      "NaN",   "",      "Operand 'NaN' is not a number")]
    [InlineData(SpcPredicateKind.DeltaRange, "+ 50",  "150",   "Operand '+ 50' is not a number")]
    [InlineData(SpcPredicateKind.DeltaRange, "50",    "1,50",  "Operand 2 '1,50' is not a number")]
    public async Task ABoundThatCannotBeRead_IsReported(SpcPredicateKind kind, string lower, string upper, string error)
    {
        SpcSnapshotRow row = Predicate(kind, lower, upper);
        await _spc.RunAsync();
        Assert.Contains($"Snapshot [{row.Index}] predicate '{kind}': {error}", _spc.ErrorMessage);
        Assert.Empty(_spc.Results);
        Assert.False(_spc.IsRunning);
    }

    [Theory]
    [InlineData(SpcPredicateKind.Range,      "1100", "1200", 2)]
    [InlineData(SpcPredicateKind.Range,      "2800", "",     2)]
    [InlineData(SpcPredicateKind.Range,      " ",    "1200", 3)]
    [InlineData(SpcPredicateKind.DeltaRange, "1e2",  "",     20)]
    [InlineData(SpcPredicateKind.Exact,      "1100", "n/a",  1)]   // the second box is no part of it
    public async Task AnEmptyBound_IsOpen(SpcPredicateKind kind, string lower, string upper, int matches)
    {
        Predicate(kind, lower, upper);
        await _spc.RunAsync();
        Assert.Empty(_spc.ErrorMessage);
        Assert.Equal(matches, _spc.Results.Count);
    }

    private SpcSnapshotRow Predicate(SpcPredicateKind kind, string lower, string upper)
    {
        SpcSnapshotRow row = _spc.SelectionRows[kind == SpcPredicateKind.DeltaRange ? 1 : 0];
        (row.PredicateKind, row.OperandText, row.Operand2Text) = (kind, lower, upper);
        return row;
    }

    [Theory]
    [InlineData("Range",    "10,000", "12000",  "Slot 2: Range value '10,000' is not a number.")]
    [InlineData("Range",    "10000",  "12,000", "Slot 2: Range upper bound '12,000' is not a number.")]
    [InlineData("Range",    "",       "x",      "Slot 2: Range upper bound 'x' is not a number.")]
    [InlineData("Exact",    "10,000", "",       "Slot 2: Exact value '10,000' is not a number.")]
    [InlineData("NotEqual", "",       "",       "Slot 2: NotEqual needs a value.")]
    [InlineData("Range",    "",       "",       "Slot 2: Range needs at least one bound.")]
    public async Task AGroupSlotThatCannotBeRead_IsReported(string kind, string value, string upper, string error)
    {
        _spc.IsGroupMode = true;
        _spc.GroupInputs[0].FirstKind = "Any";
        (_spc.GroupInputs[1].FirstKind, _spc.GroupInputs[1].Operand, _spc.GroupInputs[1].Operand2) = (kind, value, upper);
        await _spc.RunGroupCommand.ExecuteAsync(null);
        Assert.Equal(error, _spc.ErrorMessage);
    }

    [Fact]
    public void AGroupSlot_IgnoresTheBoxesItDoesNotShow()
    {
        var slot = new SpcGroupSlotInput { FirstKind = "Exact", Operand = "5", Operand2 = "x" };
        Assert.Equal(5, slot.BuildFirst().Operand?.Value);
        slot.FirstKind = "Any";
        slot.Operand   = "x";
        Assert.Equal(SpcPredicateKind.Any, slot.BuildFirst().Kind);
        (slot.FirstKind, slot.Operand, slot.Operand2) = ("Range", "", "12");
        Assert.Equal(((double?)null, 12d), (slot.BuildFirst().Operand?.Value, slot.BuildFirst().Operand2?.Value));
    }
}
