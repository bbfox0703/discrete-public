using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class LuaTextTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("System.Int32[,]", "System.Int32[,]")]
    [InlineData("a'b\"c\\d", "a\\'b\\\"c\\\\d")]
    [InlineData("a\r\nb\tc", "a\\r\\nb\\009c")]
    [InlineData("\0" + "12", "\\00012")]
    [InlineData("a]]b", "a\\093]b")]
    [InlineData("]]]", "\\093\\093]")]
    [InlineData("]==]", "\\093==]")]
    [InlineData("x]=y", "x]=y")]
    [InlineData("漢字", "漢字")]
    public void Quoted(string? text, string expected) => Assert.Equal(expected, LuaText.Quoted(text));

    [Theory]
    [InlineData(null, "")]
    [InlineData("Ns.Cls.M(System.Int32[])", "Ns.Cls.M(System.Int32[])")]
    [InlineData("a\r\nb\0c\td", "a  b c d")]
    [InlineData("a]]b]==]c", "a] ]b] ==]c")]
    public void Comment(string? text, string expected) => Assert.Equal(expected, LuaText.Comment(text));

    [Fact]
    public void Comment_UnicodeLineBreaks_BecomeSpaces() =>
        Assert.Equal("a b c d", LuaText.Comment("a" + (char)0x2028 + "b" + (char)0x2029 + "c" + (char)0x85 + "d"));
}
