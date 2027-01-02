// ViewMarkupWidthTests — widths that hold at any scaling and window size. It reads the markup;
// nothing is laid out here.

using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace UnityDumpUI.Tests;

public class ViewMarkupWidthTests
{
    private static string Views => Path.Combine(TestRepo.Root(), "ui", "UnityDumpUI", "Views");

    private static readonly string[] Addresses =
        ["Address", "FieldAddress", "HitAddress", "Instance", "InstanceAddr", "InstanceAddress", "InstanceLabel"];

    // How wide 18 characters are depends on the font and the scaling.
    [Fact]
    public void AnAddressColumn_GrowsToItsText()
    {
        var columns = Directory.GetFiles(Views, "*.axaml")
            .SelectMany(f => XDocument.Load(f).Descendants().Select(e => (File: Path.GetFileName(f), Column: e)))
            .Where(c => c.Column.Name.LocalName == "DataGridTextColumn"
                     && Addresses.Any(a => (string?)c.Column.Attribute("Binding") == $"{{Binding {a}}}"))
            .ToList();

        Assert.NotEmpty(columns);
        Assert.All(columns, c => Assert.True(
            (string?)c.Column.Attribute("Width") == "Auto" && c.Column.Attribute("MinWidth") is not null,
            $"{c.File}: {c.Column}"));
    }

    [Theory]
    [InlineData("SelectedSnapshotA")]
    [InlineData("SelectedSnapshotB")]
    public void TheSnapshotPickersOfADiff_KeepTheirWidth_InARowThatWraps(string pick)
    {
        XElement box = XDocument.Load(Path.Combine(Views, "MainWindow.axaml")).Descendants().First(e =>
            e.Name.LocalName == "ComboBox" && (string?)e.Attribute("SelectedItem") == $"{{Binding Snapshot.{pick}, Mode=TwoWay}}");

        Assert.True((int?)box.Attribute("MinWidth") >= 120);
        // The long name of a snapshot takes what the label and the button leave.
        XElement side = box.Parent!;
        Assert.Equal("Auto,*,Auto", (string?)side.Attribute("ColumnDefinitions"));
        Assert.Equal("WrapPanel", side.Parent!.Name.LocalName);
    }
}
