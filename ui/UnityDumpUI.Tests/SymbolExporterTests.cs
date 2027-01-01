// SymbolExporterTests.cs — covers the three debugger-symbol exporters
// (x64dbg .dd64 JSON, Ghidra label text, IDA .idc script). The exporters
// are pure functions over SymbolDumpRow lists, so these tests pin the
// label-naming contract + overload-collision behaviour + format-specific
// quirks (module-relative addressing for x64dbg, the function tag
// for Ghidra, MakeName/MakeComm pairing for IDA) without touching the
// pipe layer.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class SymbolExporterTests
{
    // ---- names an obfuscator made ------------------------------------------

    [Theory]
    [InlineData('\n')]
    [InlineData('\r')]
    [InlineData('\0')]
    [InlineData('\t')]
    [InlineData('\u007F')]
    [InlineData('\u0085')]
    [InlineData('\u2028')]
    [InlineData('\u2029')]
    public void ControlCharacters_InAName_BreakNoFormat(char c)
    {
        string evil = $"a{c}\"\\b";
        var rows = new List<SymbolDumpRow>
        {
            new()
            {
                Kind = "method", Assembly = evil, Namespace = evil, Class = evil, Name = evil, HumanSuffix = evil,
                Address = "0x00007FF600000010",
            },
        };

        string idc = SymbolExporter.RenderIdaScript(rows);
        Assert.DoesNotContain(idc.ReplaceLineEndings(""), x => char.IsControl(x) || x is '\u2028' or '\u2029');
        string comment = Assert.Single(idc.Split('\n'), l => l.Contains("MakeComm")).TrimEnd('\r');
        const string name = "a \\\"\\\\b";   // a "\b, escaped
        Assert.Equal($"    MakeComm(0x00007FF600000010, \"{name}:{name}.{name}\");", comment);

        string line = Assert.Single(SymbolExporter.RenderGhidraSymbols(rows).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'));
        Assert.Matches("^[A-Za-z0-9_]+ 0x00007FF600000010 f$", line);

        using JsonDocument db = JsonDocument.Parse(SymbolExporter.RenderX64dbgDatabase(rows, "GameAssembly.dll", 0));
        Assert.Equal($"{evil}:{evil}.{evil}", db.RootElement.GetProperty("comments")[0].GetProperty("text").GetString());
    }

    // ---- label sanitisation -----------------------------------------------

    [Theory]
    [InlineData("Foo.Bar",          "Foo_Bar")]
    [InlineData("Foo/Bar",          "Foo_Bar")]
    [InlineData("Foo<T>",           "Foo_T_")]
    [InlineData("Foo`1",            "Foo_1")]
    [InlineData("My Class",         "My_Class")]
    [InlineData("Already_Safe123",  "Already_Safe123")]
    [InlineData("",                 "unknown")]
    public void SanitizeLabel_CollapsesNonAlnumToUnderscore(string input, string expected)
    {
        Assert.Equal(expected, SymbolExporter.SanitizeLabel(input));
    }

    // ---- label naming -----------------------------------------------------

    [Fact]
    public void BuildLabel_MethodRow_IncludesHumanSuffixForOverloadDisambiguation()
    {
        var a = new SymbolDumpRow
        {
            Kind = "method", Assembly = "Assembly-CSharp",
            Namespace = "Game", Class = "Player",
            Name = "TakeDamage", HumanSuffix = "int",
            Address = "0x00007FF600000010",
        };
        var b = new SymbolDumpRow
        {
            Kind = "method", Assembly = "Assembly-CSharp",
            Namespace = "Game", Class = "Player",
            Name = "TakeDamage", HumanSuffix = "float",
            Address = "0x00007FF600000020",
        };
        string la = SymbolExporter.BuildLabel(a);
        string lb = SymbolExporter.BuildLabel(b);
        Assert.Equal("Game_Player__TakeDamage_int",   la);
        Assert.Equal("Game_Player__TakeDamage_float", lb);
        Assert.NotEqual(la, lb);
    }

    [Fact]
    public void BuildLabel_MethodRow_NoNamespace_StartsWithClass()
    {
        var row = new SymbolDumpRow
        {
            Kind = "method", Assembly = "Assembly-CSharp",
            Namespace = "", Class = "Bootstrapper",
            Name = "Start", HumanSuffix = "noargs",
            Address = "0x00007FF600000100",
        };
        Assert.Equal("Bootstrapper__Start_noargs", SymbolExporter.BuildLabel(row));
    }

    // ---- class rows -------------------------------------------------------

    // The runtime allocates an Il2CppClass: its address is outside GameAssembly.dll, above
    // it or below it, so no label file for that module can hold it.
    [Theory]
    [InlineData("0x000001F2C4990400")]
    [InlineData("0x00007FFFC4990400")]
    public void AClassRow_IsInNoFormat_AndItsMethodsStay(string classAddress)
    {
        const ulong baseAddr = 0x00007FF6_00000000ul;
        var rows = new List<SymbolDumpRow>
        {
            new() { Kind = "class", Namespace = "Game", Class = "Player",
                    Assembly = "Assembly-CSharp", Address = classAddress },
            new() { Kind = "method", Namespace = "Game", Class = "Player",
                    Name = "Update", HumanSuffix = "noargs",
                    Assembly = "Assembly-CSharp", Address = "0x00007FF600001234" },
        };

        using var doc = JsonDocument.Parse(
            SymbolExporter.RenderX64dbgDatabase(rows, "GameAssembly.dll", baseAddr));
        JsonElement label = Assert.Single(doc.RootElement.GetProperty("labels").EnumerateArray());
        Assert.Equal("Game_Player__Update_noargs", label.GetProperty("text").GetString());

        Assert.Equal("Game_Player__Update_noargs 0x00007FF600001234 f",
            SymbolExporter.RenderGhidraSymbols(rows).TrimEnd());

        string idc = SymbolExporter.RenderIdaScript(rows);
        Assert.DoesNotContain(classAddress, idc);
        Assert.Contains("MakeName(0x00007FF600001234, \"Game_Player__Update_noargs\");", idc);
    }

    // ---- x64dbg .dd64 -----------------------------------------------------

    [Fact]
    public void RenderX64dbgDatabase_EmitsModuleRelativeHexWithPrefix()
    {
        const ulong baseAddr = 0x00007FF6_00000000ul;
        var rows = new List<SymbolDumpRow>
        {
            new() {
                Kind = "method", Namespace = "Game", Class = "Player",
                Name = "Update", HumanSuffix = "noargs",
                Assembly = "Assembly-CSharp",
                Address = "0x00007FF600001234",
            },
        };

        string json = SymbolExporter.RenderX64dbgDatabase(
            rows, "GameAssembly.dll", baseAddr);

        using var doc = JsonDocument.Parse(json);
        var labels = doc.RootElement.GetProperty("labels");
        Assert.Equal(1, labels.GetArrayLength());

        var label = labels[0];
        Assert.Equal("GameAssembly.dll", label.GetProperty("module").GetString());
        // 0x00007FF600001234 - 0x00007FF600000000 = 0x1234. x64dbg parses
        // with "0x%llX": without the prefix every address reads as 0.
        Assert.Equal("0x1234", label.GetProperty("address").GetString());
        Assert.Equal("Game_Player__Update_noargs", label.GetProperty("text").GetString());
        Assert.True(label.GetProperty("manual").GetBoolean());
    }

    [Fact]
    public void RenderX64dbgDatabase_MethodRow_AlsoEmitsClassQualifierComment()
    {
        var rows = new List<SymbolDumpRow>
        {
            new() {
                Kind = "method", Namespace = "Game.Combat", Class = "Damageable",
                Name = "Hit", HumanSuffix = "int",
                Assembly = "Assembly-CSharp",
                Address = "0x00007FF6FFFF0001",
            },
        };
        string json = SymbolExporter.RenderX64dbgDatabase(
            rows, "GameAssembly.dll", 0x00007FF6_00000000ul);
        using var doc = JsonDocument.Parse(json);
        var comments = doc.RootElement.GetProperty("comments");
        Assert.Equal(1, comments.GetArrayLength());
        Assert.Equal("Assembly-CSharp:Game.Combat.Damageable",
            comments[0].GetProperty("text").GetString());
        Assert.Equal("0xFFFF0001", comments[0].GetProperty("address").GetString());
    }

    [Fact]
    public void RenderX64dbgDatabase_ZeroModuleBase_FallsBackToAbsolute()
    {
        var rows = new List<SymbolDumpRow>
        {
            new() {
                Kind = "method", Namespace = "Game", Class = "World",
                Name = "Load", HumanSuffix = "noargs",
                Assembly = "Assembly-CSharp",
                Address = "0x00007FF600005000",
            },
        };
        string json = SymbolExporter.RenderX64dbgDatabase(rows, "GameAssembly.dll", 0ul);
        using var doc = JsonDocument.Parse(json);
        // moduleBase = 0 → emit absolute hex.
        Assert.Equal("0x7FF600005000",
            doc.RootElement.GetProperty("labels")[0].GetProperty("address").GetString());
    }

    // ---- Ghidra -----------------------------------------------------------

    [Fact]
    public void RenderGhidraSymbols_WritesOneFunctionPerLine()
    {
        var rows = new List<SymbolDumpRow>
        {
            new() { Kind = "method", Namespace = "Game", Class = "Player",
                    Name = "Stop", HumanSuffix = "noargs",
                    Assembly = "Assembly-CSharp",
                    Address = "0x00007FF6CAFEBABE" },
            new() { Kind = "method", Namespace = "Game", Class = "Player",
                    Name = "Move", HumanSuffix = "Vector3",
                    Assembly = "Assembly-CSharp",
                    Address = "0x00007FF6DEADBEEF" },
        };
        string text = SymbolExporter.RenderGhidraSymbols(rows);

        // ImportSymbolsScript.py reads the second word of every line as an address,
        // so any line that is no symbol stops the import.
        Assert.Equal(
            new[]
            {
                "Game_Player__Stop_noargs 0x00007FF6CAFEBABE f",
                "Game_Player__Move_Vector3 0x00007FF6DEADBEEF f",
            },
            text.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')));
    }

    // ---- IDA .idc ---------------------------------------------------------

    [Fact]
    public void RenderIdaScript_WrapsInIdcMain_EmitsMakeNameAndMakeComm()
    {
        var rows = new List<SymbolDumpRow>
        {
            new() { Kind = "method", Namespace = "Game", Class = "Player",
                    Name = "TakeDamage", HumanSuffix = "int",
                    Assembly = "Assembly-CSharp",
                    Address = "0x00007FF600009999" },
        };
        string idc = SymbolExporter.RenderIdaScript(rows);

        Assert.Contains("#include <idc.idc>", idc);
        Assert.Contains("static main() {", idc);
        Assert.Contains("MakeName(0x00007FF600009999, \"Game_Player__TakeDamage_int\");", idc);
        // Method rows also annotate with the declaring class.
        Assert.Contains("MakeComm(0x00007FF600009999, \"Assembly-CSharp:Game.Player\");", idc);
        Assert.EndsWith("}\r\n", idc.Replace("\n", "\r\n").TrimEnd() + "\r\n");
    }

    [Fact]
    public void RenderIdaScript_EscapesEmbeddedQuotes()
    {
        // Defensive — though SanitizeLabel collapses quotes to '_', the IDC
        // string-literal escape lives in EscapeIdcString. The MakeComm
        // payload (BuildClassQualifier) is NOT sanitised, so a class
        // genuinely named with a quote would otherwise blow up the IDC
        // parser.
        var rows = new List<SymbolDumpRow>
        {
            new() {
                Kind = "method", Namespace = "He said \"hi\"",
                Class = "Player",
                Name = "Start", HumanSuffix = "noargs",
                Assembly = "Assembly-CSharp",
                Address = "0x00007FF600000300",
            },
        };
        string idc = SymbolExporter.RenderIdaScript(rows);
        // Comment should contain escaped quotes — \" rather than a raw ".
        Assert.Contains("MakeComm(0x00007FF600000300, \"Assembly-CSharp:He said \\\"hi\\\".Player\");", idc);
    }
}
