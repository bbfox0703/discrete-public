// PivotDialogTests — the markup and the code-behind of the Class Pivot dialogs. It reads the files;
// no window is opened here.

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace UnityDumpUI.Tests;

public class PivotDialogTests
{
    private static string Views => Path.Combine(TestRepo.Root(), "ui", "UnityDumpUI", "Views");

    public static TheoryData<string> Dialogs => new(Directory
        .GetFiles(Views, "Pivot*Window.axaml").Select(p => Path.GetFileNameWithoutExtension(p)!));

    // The dialogs are modal, so the banner of the tab behind them is out of sight.
    [Theory]
    [MemberData(nameof(Dialogs))]
    public void EveryDialog_HasTheStatusStrip(string dialog)
    {
        XDocument window = XDocument.Load(Path.Combine(Views, dialog + ".axaml"));
        Assert.Single(window.Descendants(), e => e.Name.LocalName == "PivotStatusStrip");
    }

    [Theory]
    [InlineData("Text", "{Binding ClassPivot.ErrorMessage}")]
    [InlineData("Text", "{Binding ClassPivot.StatusMessage}")]
    [InlineData("IsVisible", "{Binding ClassPivot.IsRunning}")]
    public void TheStatusStrip_Shows(string attribute, string binding)
    {
        XDocument strip = XDocument.Load(Path.Combine(Views, "PivotStatusStrip.axaml"));
        Assert.Single(strip.Descendants(), e => (string?)e.Attribute(attribute) == binding);
    }

    // The grid raises the event for a header and a scroll bar too, while some row is selected.
    [Theory]
    [MemberData(nameof(Dialogs))]
    public void ADoubleTap_ActsOnTheRowUnderThePointer(string dialog)
    {
        XDocument window = XDocument.Load(Path.Combine(Views, dialog + ".axaml"));
        string code = File.ReadAllText(Path.Combine(Views, dialog + ".axaml.cs")).ReplaceLineEndings("\n");
        foreach (string handler in window.Descendants().Attributes("DoubleTapped").Select(a => a.Value))
        {
            string body = Regex.Match(code, $@"void {handler}\(.*?\n    \}}", RegexOptions.Singleline).Value;
            Assert.Contains("DataGridHit.Row<", body);
            Assert.Contains("(e.Source)", body);
            Assert.DoesNotContain("SelectedItem", body);
        }
    }
}
