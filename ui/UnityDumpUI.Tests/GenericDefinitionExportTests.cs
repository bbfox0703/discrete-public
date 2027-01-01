// GenericDefinitionExportTests — IL2CPP gives the fields of a generic definition no offset. An
// export of such a class writes none of them at a made-up place, and says why.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class GenericDefinitionExportTests
{
    private const string Why = "fields without an offset, as IL2CPP gives a generic definition none (Game.Pool`1)";

    private static FieldEntry F(string name, string type, int offset, bool isStatic = false)
        => new() { Name = name, Type = type, Offset = offset, Static = isStatic };

    private static GetClassInfoResult Pool(int first = 0, int second = 0, bool open = true, string parent = "Object") => new()
    {
        Namespace = "Game", Name = "Pool`1", LayoutOpen = open,
        Parent = new ClassRef { Namespace = "System", Name = parent },
        Fields = new List<FieldEntry>
        {
            F("s_shared", "Game.Pool<T>", 0, isStatic: true), F("first", "T", first), F("amount", "System.Int32", second),
        },
        Methods = new List<MethodEntry> { new() { Name = "Take", Token = 1, Address = "0x00007FF600001000" } },
    };

    private static ExportOptions Opts => ExportOptions.Defaults with { LiveData = false, PointerSize = 8 };

    private static Task<string> RenderAsync(
        string format, GetClassInfoResult self, IReadOnlyList<GetClassInfoResult>? ancestors, ExportReport report)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        return format switch
        {
            "csx" => CsxExporter.RenderAsync(self, ancestors, "Asm", Opts, null, report: report, ct: ct),
            "xml" => CeXmlExporter.RenderAsync("0x0", self, ancestors, "Asm", Opts, null, report: report, ct: ct),
            _     => SdkHeaderExporter.RenderAsync(self, ancestors, "Asm", Opts, null, report: report, ct: ct),
        };
    }

    [Theory]
    [InlineData("csx")]
    [InlineData("xml")]
    [InlineData("header")]
    public async Task TheRoot_HasNoFieldAtZero_AndTheReportSaysWhy(string format)
    {
        var report = new ExportReport();
        var bases = new List<GetClassInfoResult>
        {
            new() { Namespace = "Game", Name = "Base", Fields = new List<FieldEntry> { F("hp", "System.Int32", 0x10) } },
        };
        string text = await RenderAsync(format, Pool(), bases, report);

        Assert.Equal(new[] { "Game.Pool`1" }, report.WithoutOffsets);
        Assert.Equal("saved — left out: " + Why, report.Status("saved"));
        Assert.Contains("hp", text);   // a base is laid out like any class
        Assert.DoesNotContain("s_shared", text);
        switch (format)
        {
        case "csx":
            Assert.DoesNotContain("amount", text);
            Assert.DoesNotContain("Offset=\"0\"", text);
            break;
        case "xml":
            Assert.DoesNotContain("amount", text);
            Assert.DoesNotContain("<Address>+0</Address>", text);
            Assert.Contains(Why, text);
            break;
        default:
            Assert.Contains("    // A generic definition: IL2CPP gives the fields it declares no offsets.\n"
                            + "    //   T first\n    //   System.Int32 amount\n", text);
            Assert.DoesNotContain("amount;", text);
            Assert.DoesNotContain("offsetof(Pool_1, amount)", text);
            Assert.Contains("offsetof(Pool_1, hp) == 0x10", text);
            break;
        }
    }

    [Fact]
    public void TheRendersWithoutALookup_HaveNoFieldAtZeroEither()
    {
        Assert.DoesNotContain("amount", CsxExporter.Render(Pool()));
        Assert.DoesNotContain("static_assert", SdkHeaderExporter.Render(Pool()));
    }

    // Mono lays a definition out as if T were a class, and a closed class has real offsets.
    [Theory]
    [InlineData("csx", true)]
    [InlineData("xml", true)]
    [InlineData("header", true)]
    [InlineData("csx", false)]
    [InlineData("xml", false)]
    [InlineData("header", false)]
    public async Task ALayoutThatIsThere_IsWritten(string format, bool open)
    {
        var report = new ExportReport();
        string text = await RenderAsync(format, Pool(0x10, 0x18, open), null, report);
        Assert.Contains("first", text);
        Assert.Contains("amount", text);
        Assert.Empty(report.WithoutOffsets);
        Assert.Equal(open, report.ParameterLayouts.Contains("Game.Pool`1"));
    }

    [Fact]
    public async Task ADefinitionWithStaticFieldsOnly_LeavesNothingOut()
    {
        GetClassInfoResult self = Pool();
        self.Fields!.RemoveAll(f => !f.Static);
        foreach (string format in new[] { "csx", "xml", "header" })
        {
            var report = new ExportReport();
            string text = await RenderAsync(format, self, null, report);
            Assert.Empty(report.Summary);
            Assert.DoesNotContain("generic definition", text);
        }
    }

    private static async Task<(string Xml, ExportReport Report)> FieldsAsync(
        GetClassInfoResult declaring, params FieldEntry[] fields)
    {
        var report = new ExportReport();
        string xml = await CeXmlExporter.RenderFieldsAsync(
            "0x1000", fields, declaring, "Asm", Opts, null, TestContext.Current.CancellationToken, report: report);
        return (xml, report);
    }

    [Fact]
    public async Task SelectedFields_WithoutAnOffset_AreLeftOut()
    {
        GetClassInfoResult pool = Pool();
        (string xml, ExportReport report) = await FieldsAsync(pool, pool.Fields![1], pool.Fields[2]);
        Assert.DoesNotContain("<Address>+0</Address>", xml);
        Assert.Contains(Why, xml);
        Assert.Equal(new[] { "Game.Pool`1" }, report.WithoutOffsets);

        // A selection over several classes of one object.
        var boss = new GetClassInfoResult
            { Namespace = "Game", Name = "Boss", Fields = new List<FieldEntry> { F("loot", "System.Int32", 0x40) } };
        (xml, report) = await FieldsAsync(boss, boss.Fields![0], pool.Fields[2]);
        Assert.Contains("<Address>+40</Address>", xml);
        Assert.DoesNotContain("<Address>+0</Address>", xml);
        Assert.Equal(new[] { "amount" }, report.WithoutOffsets);

        pool = Pool(0x10, 0x18);
        (xml, report) = await FieldsAsync(pool, pool.Fields![1], pool.Fields[2]);
        Assert.Contains("<Address>+10</Address>", xml);
        Assert.Contains("<Address>+18</Address>", xml);
        Assert.Empty(report.WithoutOffsets);
    }

    [Theory]
    [InlineData("Object")]
    [InlineData("ValueType")]
    public void TheWholeGameHeader_ListsThemInAComment(string parent)
    {
        static DumpedClassRow Row(GetClassInfoResult c) => new()
            { Assembly = "Asm", Namespace = c.Namespace, Name = c.Name!, Parent = c.Parent, Fields = c.Fields, Methods = c.Methods };
        GetClassInfoResult state = new()
        {
            Namespace = "Game", Name = "Pool`1/State", Parent = new ClassRef { Namespace = "System", Name = "Enum" },
            Fields = new List<FieldEntry> { F("value__", "System.Byte", 0) },
        };
        (string text, Il2cppHeaderBatchExporter.BatchStats stats) = Il2cppHeaderBatchExporter.RenderFromBulk(
            new[] { "Asm" }, new DumpClassInfoResult { Rows = new List<DumpedClassRow> { Row(Pool(parent: parent)), Row(state) } });

        Assert.Contains("struct Game_Pool_1 {\n"
                        + "    // A generic definition: IL2CPP gives the fields it declares no offsets.\n"
                        + "    //   T first\n    //   System.Int32 amount\n};\n", text);
        Assert.DoesNotContain("+0x0", text);
        Assert.Equal(0, stats.FieldsEmitted);
        Assert.Equal(1, stats.MethodsEmitted);
        Assert.Contains("enum class Game_Pool_1_State : uint8_t {};", text);   // needs no offset

        text = Il2cppHeaderBatchExporter.RenderFromBulk(
            new[] { "Asm" }, new DumpClassInfoResult { Rows = new List<DumpedClassRow> { Row(Pool(0x10, 0x18)) } }).Text;
        Assert.Contains("    int32_t amount;    // +0x18 ", text);
    }
}
