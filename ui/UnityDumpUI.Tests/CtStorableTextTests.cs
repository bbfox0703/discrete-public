// CtStorableTextTests.cs — text sent through the AOBMaker plugin ends up in a .CT that CE writes
// without escaping it, so the characters CE 7.7 cannot store must not reach it.

using System.Collections.Generic;
using System.Text.Json;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class CtStorableTextTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("hp : System.Int32", "hp : System.Int32")]
    [InlineData("a<b>&\"c'", "a<b>&\"c'")]               // CE escapes XML syntax itself
    [InlineData("tab\there\r\nok", "tab\there\r\nok")]
    [InlineData("a\u0001b", "a\\u0001b")]
    [InlineData("\u001F", "\\u001F")]
    [InlineData("x\uFFFEy\uFFFF", "x\\uFFFEy\\uFFFF")]
    [InlineData("pair\uD83D\uDE00ok", "pair\uD83D\uDE00ok")]
    [InlineData("漢字", "漢字")]
    public void CtStorableText(string text, string expected)
        => Assert.Equal(expected, TemplateExportHelpers.CtStorableText(text));

    // Lone surrogates do not survive test-case serialisation, so they are built here.
    [Fact]
    public void CtStorableText_EscapesLoneSurrogates()
    {
        Assert.Equal("lone\\uD800", TemplateExportHelpers.CtStorableText("lone" + (char)0xD800));
        Assert.Equal("\\uDC00lone", TemplateExportHelpers.CtStorableText((char)0xDC00 + "lone"));
    }

    [Fact]
    public void CtStorableText_ReturnsTheSameString_WhenNothingChanges()
    {
        string s = "Player.hp";
        Assert.Same(s, TemplateExportHelpers.CtStorableText(s));
    }

    [Fact]
    public void Encode_EscapesEveryFieldCeStores_AndLeavesFileContentAlone()
    {
        var msg = new AobMakerMessage
        {
            Type        = "CreateAAScriptWithRecords",
            Description = "name\u0002",
            Group       = "grp\uFFFF",
            Script      = "[ENABLE]\u0003",
            Address     = "base\u0004",
            Content     = "keep\u0005",
            Records     = new List<AaScriptChildRecordWire> { new() { Description = "r\u0006", Address = "a\u0007" } },
            Nodes       = new List<CeRecordNodeWire> { new() { Desc = "n\u0008", Addr = "x\u000B", Script = "s\u000C" } },
        };

        using JsonDocument doc = JsonDocument.Parse(AobMakerBridge.Encode(msg));
        JsonElement root = doc.RootElement;
        Assert.Equal("name\\u0002", root.GetProperty("description").GetString());
        Assert.Equal("grp\\uFFFF", root.GetProperty("group").GetString());
        Assert.Equal("[ENABLE]\\u0003", root.GetProperty("script").GetString());
        Assert.Equal("base\\u0004", root.GetProperty("address").GetString());
        Assert.Equal("keep\u0005", root.GetProperty("content").GetString());
        JsonElement rec = root.GetProperty("records")[0];
        Assert.Equal("r\\u0006", rec.GetProperty("description").GetString());
        Assert.Equal("a\\u0007", rec.GetProperty("address").GetString());
        JsonElement node = root.GetProperty("nodes")[0];
        Assert.Equal("n\\u0008", node.GetProperty("desc").GetString());
        Assert.Equal("x\\u000B", node.GetProperty("addr").GetString());
        Assert.Equal("s\\u000C", node.GetProperty("script").GetString());
    }

    [Theory]
    [InlineData("a\uFFFEb", "a\\u{FFFE}b")]
    [InlineData("\uFFFF", "\\u{FFFF}")]
    public void LuaQuoted_EscapesTheNonCharacters(string text, string expected)
        => Assert.Equal(expected, LuaText.Quoted(text));

    [Fact]
    public void LuaComment_TurnsTheNonCharactersIntoSpaces()
        => Assert.Equal("a b c", LuaText.Comment("a\uFFFEb\uFFFFc"));
}
