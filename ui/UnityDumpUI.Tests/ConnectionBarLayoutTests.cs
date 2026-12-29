// ConnectionBarLayoutTests — the markup of the top bar. It reads the file; nothing is laid out here.

using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace UnityDumpUI.Tests;

public class ConnectionBarLayoutTests
{
    // Neither side has a background, so two in one column are painted through each other.
    [Fact]
    public void TheReminder_SharesNoColumnWithTheControls()
    {
        XDocument window = XDocument.Load(Path.Combine(
            TestRepo.Root(), "ui", "UnityDumpUI", "Views", "MainWindow.axaml"));
        XElement reminder = Assert.Single(window.Descendants(),
            e => (string?)e.Attribute("Text") == "{StaticResource App.DevToolWarning}");
        XElement bar = reminder.Parent!;

        Assert.Equal("Grid", bar.Name.LocalName);
        Assert.Equal("Auto,*", (string?)bar.Attribute("ColumnDefinitions"));
        Assert.Same(reminder, Assert.Single(bar.Elements(), e => Column(e) == 1));
        Assert.NotNull(reminder.Attribute("TextTrimming"));

        XElement controls = Assert.Single(bar.Elements(), e => e.Descendants().Any(
            d => (string?)d.Attribute("Text") == "{StaticResource Tools.AobMakerAppStatusLabel}"));
        Assert.Equal(0, Column(controls));
    }

    private static int Column(XElement e) => (int?)e.Attribute("Grid.Column") ?? 0;
}
