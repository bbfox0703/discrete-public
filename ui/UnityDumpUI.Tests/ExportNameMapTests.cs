// ExportNameMapTests.cs — the name-map XML comment must stay well-formed XML 1.0
// whatever the class names hold, or CE rejects the whole table.

using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using Xunit;

namespace UnityDumpUI.Tests;

public class ExportNameMapTests
{
    private static string ParseComment(params string[] rawNames)
    {
        var map = new ExportNameMap();
        foreach (string n in rawNames) map.Register(n);
        string comment = map.ToXmlComment();
        Assert.NotEqual(string.Empty, comment);
        XDocument doc = XDocument.Parse(comment + "<CheatTable/>");
        return ((XComment)doc.FirstNode!).Value;
    }

    [Theory]
    [InlineData("Outer/\u0001x")]
    [InlineData("Outer/￾x")]
    [InlineData("Outer/a--b")]
    [InlineData("Outer/a---b-->")]
    [InlineData("Outer/a-")]
    [InlineData("--/--")]
    public void AnyClassName_YieldsAWellFormedComment(string raw)
        => ParseComment(raw, "Outer/Inner");

    // Attribute arguments are UTF-8 in metadata, which cannot hold a lone surrogate.
    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void LoneSurrogate_YieldsAWellFormedComment(int unit)
        => Assert.Contains($"\\u{unit:X4}", ParseComment("Outer/" + (char)unit + "x"));

    [Fact]
    public void ForbiddenCharacters_AreEscaped_OthersAreKept()
    {
        string c = ParseComment("Outer/\u0001a--b", "A/B-C\U0001F600");
        Assert.Contains("\\u0001a-\\u002Db", c);
        Assert.Contains("A/B-C\U0001F600", c);
        Assert.DoesNotContain("--", c);
    }
}
