// ExportReportTests.cs — an export says what it left out, in compact mode too, and stops at
// its output bound with a document that still loads.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class ExportReportTests
{
    private const string Base = "0x000000000000B900";

    private sealed class FakeLive : ILiveExportSource
    {
        public Dictionary<string, WalkInstanceResult> Objects { get; } = new();
        public Dictionary<string, WalkArrayResult> Arrays { get; } = new();
        public Dictionary<string, GetClassInfoResult> Classes { get; } = new();
        public Dictionary<string, string> Memory { get; } = new();
        public int Walks;
        public CancellationTokenSource? CancelAfterWalks;
        public int CancelAt;

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult(Classes.TryGetValue($"{ns}.{n}", out GetClassInfoResult? c) ? c : null);
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(Memory.TryGetValue(address, out string? hex) && hex.Length == 2 * size
                ? new ReadMemoryResult { Hex = hex }
                : new ReadMemoryResult { Error = "unmapped" });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? l, int? es, string? ea, string? en,
                                                    string? em, CancellationToken ct = default)
            => Task.FromResult(Arrays.TryGetValue(a, out WalkArrayResult? r) ? r : new WalkArrayResult { Error = "no array" });
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
        {
            if (++Walks == CancelAt) CancelAfterWalks!.Cancel();
            return Task.FromResult(Objects.TryGetValue(a, out WalkInstanceResult? r) ? r : new WalkInstanceResult { Error = "no object" });
        }
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
            => WalkInstanceAsync(a, "", null, "", ct);
    }

    private static WalkedField P(string name, string type, int offset, ulong ptr)
        => new() { Name = name, Type = type, Offset = offset, Ptr = $"0x{ptr:X16}", Address = $"0x{0xB900 + offset:X16}" };

    private static WalkedField I(string name, int offset)
        => new() { Name = name, Type = "System.Int32", Offset = offset, Address = $"0x{0xB900 + offset:X16}",
                   Value = System.Text.Json.JsonDocument.Parse("1").RootElement.Clone() };

    private static FakeLive LiveOf(params WalkedField[] fields)
    {
        var live = new FakeLive();
        live.Objects[Base] = new WalkInstanceResult { PointerSize = 8, Fields = fields.ToList() };
        return live;
    }

    private static WalkArrayResult Array(ulong length, int shown, ulong at)
        => new()
        {
            Length = length, Count = shown, ElementSize = 4, IsPointer = false, ElementClassName = null,
            Elements = Enumerable.Range(0, shown).Select(i => new WalkedArrayElement { Index = i, Address = $"0x{at + (ulong)(32 + 4 * i):X16}" }).ToList(),
        };

    private static async Task<(string Xml, ExportReport Report)> Live(FakeLive live, ExportOptions? options = null, CancellationToken? ct = null)
    {
        var report = new ExportReport();
        string xml = await CeXmlExporter.RenderAsync(
            Base, new GetClassInfoResult { Namespace = "Game", Name = "Hero" }, null, "Assembly-CSharp",
            (options ?? ExportOptions.Defaults) with { LiveData = true, VerboseDescription = false }, live,
            ct ?? TestContext.Current.CancellationToken, report: report);
        return (xml, report);
    }

    private static FieldEntry F(string name, string type, int offset) => new() { Name = name, Type = type, Offset = offset };

    private static GetClassInfoResult Class(string name, string parent, params FieldEntry[] fields)
        => new() { Namespace = "Game", Name = name, Fields = fields.ToList(), Parent = new ClassRef { Namespace = "System", Name = parent } };

    // ---- What was left out -----------------------------------------------

    [Fact]
    public async Task CompleteExport_SaysNothing_AndCarriesNoComment()
    {
        FakeLive live = LiveOf(I("hp", 0x10), P("owner", "UnityEngine.Transform", 0x18, 0x900000));
        (string xml, ExportReport report) = await Live(live);
        Assert.Equal(string.Empty, report.Summary);
        Assert.Equal("copied 3 lines", report.Status("copied 3 lines"));
        Assert.DoesNotContain("<!--", xml);
    }

    [Fact]
    public async Task Live_EveryCutIsCounted_InCompactMode()
    {
        FakeLive live = LiveOf(
            P("ints", "System.Int32[]", 0x10, 0x500000),
            P("full", "System.Int32[]", 0x18, 0x510000),
            P("broken", "System.Int32[]", 0x20, 0x520000),
            new WalkedField
            {
                Name = "dict", Type = "System.Collections.Generic.Dictionary<System.Int32,System.Int32>", Offset = 0x28,
                Ptr = "0x0000000000600000", Dict = true, DictCount = 900, DictTruncated = true, DictEntriesOffset = 0x18,
                DictDataOffset = 0x20, DictStride = 0x18,
                Fields = new List<WalkedField> { new() { Name = "[1]", Type = "System.Int32", Offset = 12, Index = 0,
                    Value = System.Text.Json.JsonDocument.Parse("1").RootElement.Clone() } },
            },
            P("node", "Game.Node", 0x30, 0x700000),
            P("gone", "Game.Node", 0x38, 0x710000),
            new WalkedField { Name = "odd", Type = "Other.Blob", Offset = 0x40, IsValueType = true });
        live.Arrays["0x0000000000500000"] = Array(120, 16, 0x500000);
        live.Arrays["0x0000000000510000"] = Array(16, 16, 0x510000);
        live.Objects["0x0000000000700000"] = new WalkInstanceResult
        {
            Fields = new() { P("self", "Game.Node", 0x10, 0x700000), P("deeper", "Game.Node", 0x18, 0x720000) },
        };
        live.Objects["0x0000000000720000"] = new WalkInstanceResult { Fields = new() { P("deepest", "Game.Node", 0x10, 0x730000) } };

        (string xml, ExportReport r) = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 2 });
        Assert.Equal((1, 120ul), (r.ArraysCut, r.LongestArray));
        Assert.Equal(1, r.DictionariesCut);
        Assert.Equal(1, r.DepthStops);
        Assert.Equal(1, r.Cycles);
        Assert.Equal(2, r.Unreadable);   // the broken array and the gone object
        Assert.Equal(new[] { "Other.Blob" }, r.UnresolvedTypes);
        Assert.Equal("1 array cut at 16 items (longest 120); 1 dictionary cut; 1 value not expanded past depth 2; "
                     + "1 cycle not followed; 2 objects not readable; 1 type not resolved (Other.Blob)", r.Summary);

        // CE reads past the comment: it comes before the table and nowhere else.
        Assert.Contains($"<!-- discrete: left out: {r.Summary} -->\n<CheatTable>", xml);
        Assert.Single(XDocument.Parse(xml).DescendantNodes().OfType<XComment>());
        Assert.StartsWith("copied 9 lines — left out: 1 array cut", r.Status("copied 9 lines"));
    }

    [Fact]
    public async Task Live_APointerBackToTheRoot_IsNotExpandedAgain()
    {
        FakeLive live = LiveOf(
            I("hp", 0x10),
            P("self", "Game.Hero", 0x18, 0xB900),
            P("child", "Game.Node", 0x20, 0x700000),
            P("nodes", "Game.Hero[]", 0x28, 0x500000));
        live.Objects["0x0000000000700000"] = new WalkInstanceResult { Fields = new() { P("owner", "Game.Hero", 0x10, 0xB900) } };
        live.Arrays["0x0000000000500000"] = new WalkArrayResult
        {
            Length = 1, Count = 1, ElementSize = 8, IsPointer = true, ElementClassName = "Hero",
            Elements = new() { new() { Index = 0, Ptr = Base } },
        };

        (string xml, ExportReport r) = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 4 });

        Assert.Equal(3, r.Cycles);
        Assert.Single(XDocument.Parse(xml).Descendants("Description"), d => d.Value.Contains("hp"));
    }

    [Fact]
    public async Task Live_DepthStops_CountSlotsStructsAndCollections()
    {
        FakeLive live = LiveOf(
            P("nodes", "Game.Node[]", 0x10, 0x500000),
            new WalkedField { Name = "rec", Type = "Game.Rec", Offset = 0x20, IsValueType = true, Address = "0x000000000000B920" });
        live.Arrays["0x0000000000500000"] = new WalkArrayResult
        {
            Length = 2, Count = 2, ElementSize = 8, IsPointer = true, ElementClassName = "Node",
            Elements = new() { new() { Index = 0, Ptr = "0x0000000000700000" }, new() { Index = 1, Ptr = "0x0000000000000000" } },
        };
        live.Objects["0x000000000000B920"] = new WalkInstanceResult { Fields = new() { P("arr", "System.Int32[]", 0, 0x800000) } };
        (_, ExportReport r) = await Live(live);
        Assert.Equal(2, r.DepthStops);   // the one live slot, and the array inside the struct
        (_, r) = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 0 });
        Assert.Equal(2, r.DepthStops);   // the array and the struct
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnObjectWithoutFields_WasRead(bool collapse)
    {
        FakeLive live = LiveOf(
            P("marker", "Game.Marker", 0x10, 0x700000), P("gone", "Game.Marker", 0x18, 0x710000),
            new WalkedField { Name = "tag", Type = "Game.Tag", Offset = 0x20, IsValueType = true, Address = "0x000000000000B920" },
            P("markers", "Game.Marker[]", 0x28, 0x500000));
        live.Objects["0x0000000000700000"] = new WalkInstanceResult { Fields = new() };
        live.Objects["0x000000000000B920"] = new WalkInstanceResult();
        live.Arrays["0x0000000000500000"] = new WalkArrayResult
        {
            Length = 1, Count = 1, ElementSize = 8, IsPointer = true, ElementClassName = "Marker",
            Elements = new() { new() { Index = 0, Ptr = "0x0000000000700000" } },
        };
        (string xml, ExportReport r) = await Live(live, ExportOptions.Defaults with
        {
            DrilldownDepth = 3, CollapseLeafPointers = collapse, CollapseChain = collapse, FlattenValueStructs = collapse,
        });
        Assert.Equal(1, r.Unreadable);   // "gone", and only that
        Assert.Contains("marker", xml);
    }

    [Fact]
    public async Task ArrayLimitZero_IsNotADepthStop()
    {
        FakeLive live = LiveOf(P("ints", "System.Int32[]", 0x10, 0x500000));
        (_, ExportReport r) = await Live(live, ExportOptions.Defaults with { ArrayLimit = 0 });
        Assert.Equal((1, 0), (r.ArraysOff, r.DepthStops));
        Assert.Equal("1 array not listed (array limit 0)", r.Summary);
        (_, r) = await Live(live, ExportOptions.Defaults with { ArrayLimit = 0, DrilldownDepth = 0 });
        Assert.Equal((0, 1), (r.ArraysOff, r.DepthStops));

        GetClassInfoResult hero = Class("Hero", "Object", F("ints", "System.Int32[]", 0x10));
        ExportReport t = new(), c = new();
        ExportOptions options = ExportOptions.Defaults with { ArrayLimit = 0 };
        await CeXmlExporter.RenderAsync("X", hero, null, "A", options, new FakeLive(), TestContext.Current.CancellationToken, report: t);
        await CsxExporter.RenderAsync(hero, null, "A", options, new FakeLive(), TestContext.Current.CancellationToken, c);
        Assert.Equal((1, 0, 1, 0), (t.ArraysOff, t.DepthStops, c.ArraysOff, c.DepthStops));
    }

    [Theory]
    [InlineData(8, 16, 0, 0, 0, 16)]          // all items shown: the rest of the capacity is empty
    [InlineData(4, 16, 0, 0, 0, 16)]
    [InlineData(8, 40, 1, 40, 0, 16)]         // items were left out: how many there are
    [InlineData(8, -1, 0, 0, 1, 16)]          // _size could not be read
    [InlineData(8, 4096, 0, 0, 1, 16)]        // no count of a list that size
    public async Task AList_ReportsItsItems_NotItsCapacity(int ptr, int size, int cut, int longest, int listsCut, int limit)
    {
        FakeLive live = LiveOf(P("list", "System.Collections.Generic.List<System.Int32>", 0x10, 0x600000));
        live.Objects[Base].PointerSize = ptr;
        live.Memory[$"0x{0x600000 + 2 * ptr:X16}"] = Convert.ToHexString(BitConverter.GetBytes(0x500000ul))[..(2 * ptr)];
        if (size >= 0) live.Memory[$"0x{0x600000 + 3 * ptr:X16}"] = Convert.ToHexString(BitConverter.GetBytes(size));
        live.Arrays["0x0000000000500000"] = Array(64, 16, 0x500000);
        (_, ExportReport r) = await Live(live, ExportOptions.Defaults with { ArrayLimit = limit });
        Assert.Equal((cut, (ulong)longest, listsCut), (r.ArraysCut, r.LongestArray, r.ListsCut));
        if (listsCut > 0)
            Assert.Equal("1 list cut at 16 slots (item count not known, capacity up to 64)", r.Summary);
    }

    [Fact]
    public async Task Template_AndCsx_CountTheSameThings()
    {
        var lookup = new FakeLive();
        lookup.Classes["Game.Node"] = Class("Node", "Object", F("next", "Game.Node", 0x10), F("n", "System.Int32", 0x18));
        lookup.Classes["Game.Other"] = Class("Other", "Object", F("node", "Game.Node", 0x10));
        GetClassInfoResult hero = Class("Hero", "Object",
            F("ints", "System.Int32[]", 0x10), F("node", "Game.Node", 0x18), F("o", "Game.Other", 0x20), F("x", "Unknown.Thing", 0x28));

        var xmlReport = new ExportReport();
        string xml = await CeXmlExporter.RenderAsync("X", hero, null, "A", ExportOptions.Defaults, lookup,
            TestContext.Current.CancellationToken, report: xmlReport);
        var csxReport = new ExportReport();
        string csx = await CsxExporter.RenderAsync(hero, null, "A", ExportOptions.Defaults, lookup,
            TestContext.Current.CancellationToken, csxReport);

        foreach (ExportReport r in new[] { xmlReport, csxReport })
        {
            Assert.Equal(1, r.TemplateArrays);
            Assert.Equal(2, r.DepthStops);
            Assert.Equal(new[] { "Unknown.Thing" }, r.UnresolvedTypes);
        }
        Assert.Contains("1 array shown with 16 slots, length not known", xmlReport.Summary);
        Assert.Contains("<!-- discrete: left out: ", xml);
        Assert.DoesNotContain("<!--", csx);   // CE's structure loader takes a comment for an element
    }

    [Fact]
    public async Task SdkHeader_NamesTheTypesItCouldNotDeclare()
    {
        var lookup = new FakeLive();
        lookup.Classes["Game.Empty"] = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Empty", Parent = new ClassRef { Namespace = "System", Name = "ValueType" },
        };
        var report = new ExportReport();
        await SdkHeaderExporter.RenderAsync(Class("Hero", "Object", F("e", "Game.Empty", 0x10)), null, "A",
            ExportOptions.Defaults, lookup, TestContext.Current.CancellationToken, report);
        Assert.Equal(new[] { "Game.Empty" }, report.UnresolvedTypes);
    }

    [Fact]
    public void Summary_ListsAFewTypes_AndIsSafeInAComment()
    {
        var r = new ExportReport();
        foreach (string t in new[] { "A--B", "C", "D", "E" }) r.Unresolved(t);
        Assert.Contains("4 types not resolved (A--B, C, D, …)", r.Summary);
        Assert.DoesNotContain("--", TemplateExportHelpers.XmlCommentText(r.Summary));
    }

    // ---- The output bound ------------------------------------------------

    private static FakeLive Wide(int objects)
    {
        var fields = new List<WalkedField>();
        FakeLive live = LiveOf();
        for (int i = 0; i < objects; ++i)
        {
            fields.Add(P($"p{i}", "Game.Node", 0x10 + 8 * i, 0x700000 + (ulong)i * 0x100));
            live.Objects[$"0x{0x700000 + (ulong)i * 0x100:X16}"] = new WalkInstanceResult
            {
                Fields = Enumerable.Range(0, 20).Select(k => I($"v{k}", 0x10 + 4 * k)).ToList(),
            };
        }
        live.Objects[Base] = new WalkInstanceResult { PointerSize = 8, Fields = fields };
        return live;
    }

    [Fact]
    public async Task OutputBound_StopsTheWalk_SaysSo_AndTheTableLoads()
    {
        FakeLive live = Wide(500);
        (string xml, ExportReport r) = await Live(live, ExportOptions.Defaults with { MaxOutputChars = 50_000 });
        Assert.True(r.Stopped);
        Assert.StartsWith("STOPPED at the output limit of 50,000 characters", r.Summary);
        Assert.InRange(xml.Length, 50_000, 60_000);
        Assert.InRange(live.Walks, 1, 20);   // not 501
        XDocument doc = XDocument.Parse(xml);
        Assert.Equal("CheatTable", doc.Root!.Name.LocalName);
        Assert.Contains("STOPPED", doc.DescendantNodes().OfType<XComment>().Single().Value);
    }

    [Theory]
    [InlineData("System.Int32[]")]
    [InlineData("System.String[]")]
    [InlineData("Game.Node[]")]
    [InlineData("Game.Rec[]")]
    [InlineData("Game.State[]")]
    [InlineData("UnityEngine.Transform[]")]
    [InlineData("Game.Node[][]")]
    [InlineData("UnityEngine.Vector3[]")]
    public async Task EveryTemplateElementLoop_StopsAtTheBound_AndOnCancel(string arrayType)
    {
        var lookup = new FakeLive();
        lookup.Classes["Game.Node"]  = Class("Node", "Object", F("n", "System.Int32", 0x10));
        lookup.Classes["Game.Rec"]   = Class("Rec", "ValueType", F("n", "System.Int32", 0x10));
        lookup.Classes["Game.State"] = Class("State", "Enum", F("value__", "System.Int32", 0x10));
        GetClassInfoResult hero = Class("Hero", "Object", F("arr", arrayType, 0x10));
        ExportOptions options = ExportOptions.Defaults with { ArrayLimit = 5_000_000, MaxOutputChars = 40_000, DrilldownDepth = 2 };

        var report = new ExportReport();
        string xml = await CeXmlExporter.RenderAsync("X", hero, null, "A", options, lookup,
            TestContext.Current.CancellationToken, report: report);
        Assert.True(report.Stopped);
        Assert.InRange(xml.Length, 40_000, 60_000);
        XDocument.Parse(xml);

        report = new ExportReport();
        string csx = await CsxExporter.RenderAsync(hero, null, "A", options, lookup,
            TestContext.Current.CancellationToken, report);
        Assert.True(report.Stopped);
        Assert.InRange(csx.Length, 10_000, 120_000);
        XDocument.Parse(csx);

        // Unbounded output, cancelled: the loop itself has to notice.
        options = options with { MaxOutputChars = int.MaxValue, ArrayLimit = int.MaxValue / 64 };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() =>
            CeXmlExporter.RenderAsync("X", hero, null, "A", options, lookup, cts.Token)));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() =>
            CsxExporter.RenderAsync(hero, null, "A", options, lookup, cts2.Token)));
    }

    [Fact]
    public async Task EveryLiveElementLoop_StopsAtTheBound()
    {
        FakeLive ints = LiveOf(P("a", "System.Int32[]", 0x10, 0x500000));
        ints.Arrays["0x0000000000500000"] = Array(5000, 5000, 0x500000);

        FakeLive dict = LiveOf(new WalkedField
        {
            Name = "d", Type = "System.Collections.Generic.Dictionary<System.Int32,System.Int32>", Offset = 0x28,
            Ptr = "0x0000000000600000", Dict = true, DictCount = 5000, DictEntriesOffset = 0x18, DictDataOffset = 0x20, DictStride = 0x18,
            Fields = Enumerable.Range(0, 5000).Select(i =>
            {
                WalkedField f = I($"[{i}]", 12);
                f.Index = i;
                return f;
            }).ToList(),
        });

        FakeLive filled = LiveOf(new WalkedField { Name = "n", Type = "Game.Node[]", Offset = 0x10, Ptr = "0x0000000000000000", Address = "0xB910" });
        filled.Classes["Game.Node"] = Class("Node", "Object", F("n", "System.Int32", 0x10));

        foreach (FakeLive live in new[] { ints, dict, filled })
        {
            (string xml, ExportReport r) = await Live(live, ExportOptions.Defaults with
            {
                MaxOutputChars = 40_000, ArrayLimit = 5_000_000, FillEmptyArraySlots = true, DrilldownDepth = 3,
            });
            Assert.True(r.Stopped);
            Assert.InRange(xml.Length, 40_000, 50_000);
            XDocument.Parse(xml);
        }
    }

    [Fact]
    public async Task Live_CancelMidWay_EndsTheExport()
    {
        using var cts = new CancellationTokenSource();
        FakeLive live = Wide(500);
        live.CancelAfterWalks = cts;
        live.CancelAt = 5;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Live(live, ct: cts.Token));
        Assert.InRange(live.Walks, 5, 6);
    }

    [Fact]
    public void DefaultBound_LeavesRoomForARealTable()
    {
        Assert.Equal(256 * 1024 * 1024, ExportOptions.Defaults.MaxOutputChars);
    }
}
