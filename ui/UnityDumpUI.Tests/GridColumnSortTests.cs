// GridColumnSortTests.cs — every sortable grid column has a typed comparer, and the comparers
// order the cells as their values. The markup and the wiring are read from the source files:
// a column without a comparer still sorts in this test host and only fails in the AOT build.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;
using UnityDumpUI.Views;
using Xunit;

namespace UnityDumpUI.Tests;

public class GridColumnSortTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string ViewsDir =
        Path.Combine(TestRepo.Root(), "ui", "UnityDumpUI", "Views");

    private sealed record Grid(string View, string Name, XElement Element)
    {
        public override string ToString() => $"{View}/{Name}";
    }

    private static List<Grid> Grids()
    {
        var grids = new List<Grid>();
        foreach (string file in Directory.GetFiles(ViewsDir, "*.axaml"))
            foreach (XElement e in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "DataGrid"))
                grids.Add(new Grid(Path.GetFileNameWithoutExtension(file),
                    (string?)e.Attribute(X + "Name") ?? (string?)e.Attribute("Name") ?? "(unnamed)", e));
        return grids;
    }

    /// <summary>What the code-behind of a view wires: grid name to the dictionary's source name.</summary>
    private static Dictionary<string, string> Wiring(string view)
        => Regex.Matches(File.ReadAllText(Path.Combine(ViewsDir, view + ".axaml.cs")),
                @"FindControl<DataGrid>\(""(\w+)""\)(?:(?!FindControl)[^{}])*?\.WireSortComparers\(([\w.]+)\)")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, IComparer> Comparers(string view, string source)
    {
        string[] parts = source.Split('.');
        string type = parts.Length == 1 ? view : parts[0];
        FieldInfo? field = typeof(MainWindow).Assembly.GetType("UnityDumpUI.Views." + type)?
            .GetField(parts[^1], BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return Assert.IsAssignableFrom<IReadOnlyDictionary<string, IComparer>>(field?.GetValue(null));
    }

    [Fact]
    public void EverySortableColumn_HasAComparerForItsPath()
    {
        List<Grid> grids = Grids();
        Assert.True(grids.Count > 20, $"only {grids.Count} grids found under {ViewsDir}");
        var wrong = new List<string>();
        foreach (Grid grid in grids)
        {
            if ((string?)grid.Element.Attribute("CanUserSortColumns") == "False") continue;
            // A grid with its own Sorting handler does not use comparers.
            if (grid.Element.Attribute("Sorting") is not null) continue;

            IReadOnlyDictionary<string, IComparer>? comparers =
                Wiring(grid.View).TryGetValue(grid.Name, out string? source) ? Comparers(grid.View, source) : null;
            XElement columns = Assert.Single(grid.Element.Elements(), e => e.Name.LocalName == "DataGrid.Columns");
            foreach (XElement column in columns.Elements())
            {
                string? canSort = (string?)column.Attribute("CanUserSort");
                string? path    = (string?)column.Attribute("SortMemberPath");
                string  where   = $"{grid}/{(string?)column.Attribute("Header") ?? "(no header)"}";
                if (canSort == "False") continue;
                if (canSort != "True")          wrong.Add($"{where}: no CanUserSort");
                else if (path is null)          wrong.Add($"{where}: no SortMemberPath");
                else if (comparers is null)     wrong.Add($"{where}: the grid is not wired");
                else if (!comparers.ContainsKey(path)) wrong.Add($"{where}: no comparer for {path}");
            }
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    private sealed record Cell(string? Text);

    private static string?[] Sorted(IComparer comparer, params string?[] cells)
        => cells.Select(c => new Cell(c)).Order(Comparer<Cell>.Create((a, b) => comparer.Compare(a, b)))
                .Select(c => c.Text).ToArray();

    private static void AssertTotalOrder(IComparer comparer, params string?[] texts)
    {
        Cell[] cells = texts.Select(t => new Cell(t)).ToArray();
        foreach (Cell a in cells)
            foreach (Cell b in cells)
            {
                int ab = Math.Sign(comparer.Compare(a, b));
                Assert.Equal(-ab, Math.Sign(comparer.Compare(b, a)));
                foreach (Cell c in cells)
                    if (ab <= 0 && comparer.Compare(b, c) <= 0)
                        Assert.True(comparer.Compare(a, c) <= 0, $"{a} <= {b} <= {c}, but not {a} <= {c}");
            }
    }

    [Fact]
    public void NumericOrString_PutsNumbersByValueAheadOfText()
    {
        IComparer comparer = DataGridSortComparers.NumericOrString<Cell>(c => c.Text);
        Assert.Equal(new[] { "", "-3", "9", "10", "1.5e3", "\"abc\"", "1a", "true" },
                     Sorted(comparer, "true", "10", "1a", "9", "", "\"abc\"", "1.5e3", "-3"));
        AssertTotalOrder(comparer, "9", "10", "1a", "", null, "true", "-3", "NaN", "0x10", "\"9\"", "1.5e3");
    }

    [Fact]
    public void Hex_PutsAddressesByValueAheadOfText()
    {
        IComparer comparer = DataGridSortComparers.Hex<Cell>(c => c.Text);
        Assert.Equal(new[] { "", "0x9", "0x80000000", "0x100000000", "static" },
                     Sorted(comparer, "static", "0x100000000", "0x80000000", "", "0x9"));
        AssertTotalOrder(comparer, "0x9", "0x10", "0x1z", "", null, "static", "n/a", "FF");
    }

    private static SpcMatch Spc(params string[] values) => new()
    {
        Key = "k", Assembly = "A", ClassFqn = "C", FieldName = "f", FieldType = "System.Int32",
        InstanceAddress = "0x10", IsStatic = false, FieldOffset = 0,
        ValueDisplays = values, NumericValues = new double?[values.Length],
    };

    [Fact]
    public void SpcValues_SortByTheFirstValueThatDiffers()
    {
        IComparer comparer = ResultGridSortComparers.SpcResults["ValueDisplays"];
        SpcMatch[] inOrder = { Spc("9"), Spc("9", "20"), Spc("9", "100"), Spc("10", "1"), Spc("dead") };
        Assert.Equal(inOrder, inOrder.Reverse().Order(Comparer<SpcMatch>.Create((a, b) => comparer.Compare(a, b))));
    }

    private static StatFindingRow Finding(int score, bool confirmed = false, bool live = false, string? value = null)
        => new(new StatFinding
        {
            Field = new InterestingField
            {
                Assembly = "A", Namespace = "", Class = "C", Name = "f", Type = "System.Int32",
                Offset = score, Score = score, IsStatic = false, IsNumeric = true,
                Category = FieldCategory.Stats, MatchedKeywords = Array.Empty<string>(),
            },
            Confidence = score, Confirmed = confirmed, LiveInstanceExists = live, LiveValue = value,
        });

    [Theory]
    [InlineData("Score")]
    [InlineData("Confidence")]
    [InlineData("OffsetLabel")]
    public void StatFindings_SortNumbersByValue(string column)
        => Assert.True(ResultGridSortComparers.StatFindings[column].Compare(Finding(9), Finding(100)) < 0);

    [Fact]
    public void StatFindings_SortTheMarkByHowMuchIsConfirmed()
    {
        IComparer comparer = ResultGridSortComparers.StatFindings["ConfirmedMark"];
        Assert.True(comparer.Compare(Finding(1), Finding(1, live: true)) < 0);
        Assert.True(comparer.Compare(Finding(1, live: true), Finding(1, confirmed: true, live: true)) < 0);
        Assert.True(ResultGridSortComparers.StatFindings["LiveValue"]
            .Compare(Finding(1, value: "9"), Finding(1, value: "100")) < 0);
    }
}
