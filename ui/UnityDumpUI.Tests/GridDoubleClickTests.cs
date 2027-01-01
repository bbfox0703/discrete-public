// GridDoubleClickTests.cs — a grid raises DoubleTapped for its headers and scroll bars too, and
// then the selection is still some other row. The handlers are read from the source files.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace UnityDumpUI.Tests;

public class GridDoubleClickTests
{
    public static TheoryData<string, string> Handlers()
    {
        var data = new TheoryData<string, string>();
        foreach (string file in Directory.GetFiles(Path.Combine(TestRepo.Root(), "ui", "UnityDumpUI", "Views"), "*.axaml"))
        {
            string view = Path.GetFileNameWithoutExtension(file);
            foreach (XElement grid in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "DataGrid"))
                if ((string?)grid.Attribute("DoubleTapped") is { } handler) data.Add(view, handler);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Handlers))]
    public void ADoubleClick_ActsOnTheRowUnderThePointer(string view, string handler)
    {
        string source = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "ui", "UnityDumpUI", "Views", view + ".axaml.cs"));
        Match method = Regex.Match(source,
            @"void " + handler + @"\([^)]*TappedEventArgs e\)\s*(?<body>\{.*?\n    \}|=>.*?;)", RegexOptions.Singleline);
        Assert.True(method.Success, $"{handler} not found in {view}");
        string body = method.Groups["body"].Value;
        Assert.Contains("DataGridHit.Row<", body, StringComparison.Ordinal);
        Assert.Contains("(e.Source)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedItem", body, StringComparison.Ordinal);
    }
}
