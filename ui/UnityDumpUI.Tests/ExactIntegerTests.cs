// ExactIntegerTests — captured 64-bit integers and typed numbers that one double cannot tell
// apart, in the searches over snapshots: SPC, SPC group, Snapshot group. The commands are run
// as the user does, from the text in the boxes.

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

public sealed class ExactIntegerTests : IDisposable
{
    private const string T1 = "638000000000000001", T2 = "638000000000000002", T3 = "638000000000000003";
    private const string I64 = "System.Int64", U64 = "System.UInt64";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ExactIntegerTests_" + Guid.NewGuid().ToString("N"));
    private readonly FileLogger _logger;
    private readonly SnapshotViewModel _snap;

    public ExactIntegerTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _logger = new FileLogger(Path.Combine(_tempDir, "logs"));
        _snap = new SnapshotViewModel(new BackendAdapter(new PipeClient("tests-never-connect")), _logger,
            new UserSettingsStore(Path.Combine(_tempDir, "settings.json"), _logger),
            new UserSettings { SnapshotDbDirectory = Path.Combine(_tempDir, "db"), AutoSaveSnapshots = false });
    }

    public void Dispose()
    {
        _logger.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>One object whose field "v" holds the next of <paramref name="values"/> in each
    /// snapshot; "one" always holds 1.</summary>
    private void Capture(string type, params string[] values)
    {
        foreach (string value in values)
        {
            int n = _snap.Snapshots.Count;
            _snap.Snapshots.Add(new SnapshotEnvelope
            {
                ServerId = $"{n}", Label = $"{n}", CapturedAt = DateTime.UtcNow, CapturedAtUtc = $"2026-05-29T1{n}:00:00Z",
                GameBuildId = "b", GameSessionId = "s", TotalClasses = 1, TotalInstances = 1, ClassesLoaded = true,
                Classes = new List<SnapshotClassEntry>
                {
                    new()
                    {
                        Assembly = "Assembly-CSharp", Namespace = "G", Name = "Clock",
                        Instances = new List<SnapshotInstanceEntry>
                        {
                            new() { Address = "0x1", Fields = new List<SnapshotFieldEntry> { Field("v", 16, type, value), Field("one", 24, "System.Int32", "1") } },
                        },
                    },
                },
            });
        }
    }

    private static SnapshotFieldEntry Field(string name, int offset, string type, string json)
        => new() { Name = name, Type = type, Offset = offset, Value = JsonDocument.Parse(json).RootElement.Clone() };

    private async Task<bool> SpcFinds(SpcPredicateKind kind, string operand = "", string operand2 = "")
    {
        var spc = new SpcQueryViewModel(_snap, _logger);
        SpcSnapshotRow row = spc.SelectionRows[^1];
        (row.PredicateKind, row.OperandText, row.Operand2Text) = (kind, operand, operand2);
        await spc.RunCommand.ExecuteAsync(null);
        Assert.Empty(spc.ErrorMessage);
        return spc.Results.Any(r => r.FieldName == "v");
    }

    private async Task<bool> SnapshotGroupFinds(string predicate, string target = "", string target2 = "")
    {
        _snap.SelectedSnapshotA = _snap.Snapshots[0];
        _snap.SelectedSnapshotB = _snap.Snapshots[^1];
        _snap.IsGroupMode = true;
        (_snap.GroupInputs[0].Predicate, _snap.GroupInputs[0].Target, _snap.GroupInputs[0].Target2) = (predicate, target, target2);
        (_snap.GroupInputs[1].Predicate, _snap.GroupInputs[1].Target) = ("Exact", "1");
        await _snap.RunSnapshotGroupCommand.ExecuteAsync(null);
        Assert.Null(_snap.ErrorMessage);
        return _snap.GroupResults.Count == 1;
    }

    private async Task<bool> SpcGroupFinds(string first, string operand, string operand2, string rest)
    {
        var spc = new SpcQueryViewModel(_snap, _logger) { IsGroupMode = true };
        (spc.GroupInputs[0].FirstKind, spc.GroupInputs[0].Operand, spc.GroupInputs[0].Operand2, spc.GroupInputs[0].RestKind)
            = (first, operand, operand2, rest);
        (spc.GroupInputs[1].Operand, spc.GroupInputs[1].RestKind) = ("1", "Unchanged");
        await spc.RunGroupCommand.ExecuteAsync(null);
        Assert.Empty(spc.ErrorMessage);
        return spc.GroupResults.Count == 1;
    }

    // ─── SPC: what a value changed by ──────────────────────────────────

    [Theory]
    [InlineData(I64, T1, T2, "1", true)]
    [InlineData(I64, T1, T3, "1", false)]
    [InlineData(I64, T1, T1, "1", false)]
    [InlineData(I64, T2, T1, "-1", true)]
    [InlineData(I64, T1, T2, "1.0", true)]
    [InlineData(I64, T1, T2, "0.9999999", false)]
    [InlineData(I64, "-9223372036854775808", "-9223372036854775807", "1", true)]
    [InlineData(U64, "18446744073709551614", "18446744073709551615", "1", true)]
    [InlineData(I64, "1", "9007199254740994", "9007199254740993", true)]
    [InlineData(I64, "1", "9007199254740994", "9.007199254740993e15", true)]
    [InlineData(I64, "1", "9007199254740993", "9007199254740993", false)]
    [InlineData(I64, "-9007199254740991", "9007199254740990", "18014398509481981", true)]   // both ends fit a double
    [InlineData(I64, "-9007199254740991", "9007199254740990", "18014398509481980", false)]
    [InlineData("System.Int32", "10160", "9910", "-250", true)]
    [InlineData("G.Flags", T1, T2, "1", true)]   // an enum over Int64
    public async Task Spc_DeltaExact(string type, string from, string to, string delta, bool found)
    {
        Capture(type, from, to);
        Assert.Equal(found, await SpcFinds(SpcPredicateKind.DeltaExact, delta));
    }

    [Theory]
    [InlineData("1", "1", T1, T2, true)]
    [InlineData("1", "", T1, T1, false)]
    [InlineData("", "1", T1, T3, false)]
    [InlineData("1.5", "2.5", T1, T3, true)]
    [InlineData("2.5", "", T1, T3, false)]
    public async Task Spc_DeltaRange(string lower, string upper, string from, string to, bool found)
    {
        Capture(I64, from, to);
        Assert.Equal(found, await SpcFinds(SpcPredicateKind.DeltaRange, lower, upper));
    }

    [Theory]
    [InlineData(I64, T1, T2, 1)]
    [InlineData(I64, T2, T1, -1)]
    [InlineData(I64, T1, T1, 0)]
    [InlineData(I64, "-9223372036854775808", "-9223372036854775807", 1)]
    [InlineData(U64, "18446744073709551614", "18446744073709551615", 1)]
    [InlineData(U64, "9223372036854775807", "9223372036854775808", 1)]
    [InlineData(I64, "9007199254740993", "9007199254740991", -1)]
    public async Task Increased_AndDecreased(string type, string from, string to, int direction)
    {
        Capture(type, from, to);
        Assert.Equal(direction > 0, await SpcFinds(SpcPredicateKind.Increased));
        Assert.Equal(direction < 0, await SpcFinds(SpcPredicateKind.Decreased));
        Assert.Equal(direction > 0, await SpcGroupFinds("Any", "", "", "Increased"));
        Assert.Equal(direction < 0, await SpcGroupFinds("Any", "", "", "Decreased"));
        Assert.Equal(direction > 0, await SnapshotGroupFinds("Increased"));
        Assert.Equal(direction < 0, await SnapshotGroupFinds("Decreased"));
    }

    // ─── A value against a typed number ────────────────────────────────

    [Theory]
    [InlineData(I64, T1, T1, 0)]
    [InlineData(I64, T2, T1, 1)]
    [InlineData(I64, T1, T2, -1)]
    [InlineData(I64, T1, "638000000000000001.0", 0)]
    [InlineData(I64, T2, "638000000000000001.0", 1)]
    [InlineData(I64, T1, "6.38000000000000001e17", 0)]
    [InlineData(I64, T2, "6.38000000000000001E+17", 1)]
    [InlineData(I64, T1, "638000000000000001.5", -1)]
    [InlineData(I64, T2, "638000000000000001.5", 1)]
    [InlineData(I64, "-638000000000000001", "-638000000000000001.5", 1)]
    [InlineData(I64, "-638000000000000002", "-638000000000000001.5", -1)]
    [InlineData(I64, "-9223372036854775808", "-9223372036854775808", 0)]
    [InlineData(I64, "-9223372036854775807", "-9223372036854775808", 1)]
    [InlineData(I64, "9223372036854775807", "9223372036854775808", -1)]
    [InlineData(U64, "18446744073709551615", "18446744073709551615", 0)]
    [InlineData(U64, "18446744073709551614", "18446744073709551615", -1)]
    [InlineData(U64, "18446744073709551615", "18446744073709551616", -1)]
    [InlineData(U64, "18446744073709551615", "1e300", -1)]
    [InlineData(I64, "9007199254740992", "9007199254740993", -1)]
    [InlineData(I64, "9007199254740991", "9007199254740991.5", -1)]   // a double rounds this up, to 2^53
    [InlineData(I64, "4503599627370497", "4503599627370497.25", -1)]
    [InlineData(I64, "24", "24.5", -1)]
    [InlineData(I64, "24", "2.4e1", 0)]
    [InlineData(I64, "0", "1e-40", -1)]
    [InlineData(I64, "0", "-1e-40", 1)]
    [InlineData("System.Double", "9007199254740992.0", "9007199254740993", 0)]   // the double it is
    [InlineData("System.Single", "1.100000023841858", "1.1", 0)]
    [InlineData("System.Single", "638000025481314304.0", T1, 0)]
    public async Task AValue_AgainstATypedNumber(string type, string held, string typed, int order)
    {
        Capture(type, held, held);

        Assert.Equal(order == 0, await SpcFinds(SpcPredicateKind.Exact, typed));
        Assert.Equal(order != 0, await SpcFinds(SpcPredicateKind.NotEqual, typed));
        Assert.Equal(order >= 0, await SpcFinds(SpcPredicateKind.Range, typed, ""));
        Assert.Equal(order <= 0, await SpcFinds(SpcPredicateKind.Range, "", typed));

        Assert.Equal(order == 0, await SpcGroupFinds("Exact", typed, "", "Unchanged"));
        Assert.Equal(order != 0, await SpcGroupFinds("NotEqual", typed, "", "Unchanged"));
        Assert.Equal(order == 0, await SpcGroupFinds("Range", typed, typed, "Unchanged"));

        Assert.Equal(order == 0, await SnapshotGroupFinds("Exact", typed));
        Assert.Equal(order > 0,  await SnapshotGroupFinds("Bigger", typed));
        Assert.Equal(order < 0,  await SnapshotGroupFinds("Smaller", typed));
        Assert.Equal(order == 0, await SnapshotGroupFinds("Between", typed, typed));
    }
}
