// CeXmlEnumDropDownTests.cs — the enum drop-down lists of a CE table, read the way Cheat
// Engine 7.5 reads them (MemoryRecordUnit.pas): a list is lines, a line is split at its
// first ':', a value matches by its displayed text, and a link is looked up by description
// over the whole address list, without case.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class CeXmlEnumDropDownTests
{
    private const string Base = "0x000000000000B900";
    private const string ArrayObj = "0x0000000000500000";

    private sealed class FakeLive : ILiveExportSource, IEnumValuesSource
    {
        public WalkInstanceResult Root { get; set; } = new() { PointerSize = 8 };
        public WalkArrayResult Array { get; set; } = new() { Error = "no array" };
        public Dictionary<string, WalkInstanceResult> Objects { get; } = new();
        public Dictionary<string, GetClassInfoResult> Classes { get; } = new();
        public Dictionary<string, GetEnumValuesResult> Enums { get; } = new();
        public List<string> EnumCalls { get; } = new();
        public Func<string, Exception?> EnumThrows { get; set; } = _ => null;

        public FakeLive Class(string ns, string name, string parent, params FieldEntry[] fields)
        {
            Classes[$"{ns}.{name}"] = new GetClassInfoResult
            {
                Namespace = ns, Name = name, Fields = fields.ToList(),
                Parent = new ClassRef { Namespace = "System", Name = parent },
            };
            return this;
        }

        public FakeLive Enum(string ns, string name, string underlying, params (string Name, string Json)[] values)
        {
            Enums[$"{ns}.{name}"] = new GetEnumValuesResult
            {
                Namespace = ns, Name = name, UnderlyingType = underlying, Count = values.Length,
                Values = values.Select(v => new EnumValueEntry
                {
                    Name = v.Name, Value = JsonDocument.Parse(v.Json).RootElement.Clone(),
                }).ToList(),
            };
            return Class(ns, name, "Enum", F("value__", underlying, 0x10));
        }

        public Task<GetEnumValuesResult> GetEnumValuesAsync(string a, string ns, string n, CancellationToken ct = default)
        {
            EnumCalls.Add($"{a}|{ns}.{n}");
            if (EnumThrows($"{ns}.{n}") is { } ex) return Task.FromException<GetEnumValuesResult>(ex);
            return Task.FromResult(Enums.TryGetValue($"{ns}.{n}", out GetEnumValuesResult? r)
                ? r : new GetEnumValuesResult { Error = "class not found" });
        }

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult(Classes.TryGetValue($"{ns}.{n}", out GetClassInfoResult? c) ? c : null);
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(new ReadMemoryResult { Error = "unmapped" });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? l, int? es, string? ea, string? en,
                                                    string? em, CancellationToken ct = default)
            => Task.FromResult(Array);
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
            => Task.FromResult(a == Base && !Objects.ContainsKey(a) ? Root
                : Objects.TryGetValue(a, out WalkInstanceResult? r) ? r : new WalkInstanceResult { Error = "no object" });
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
            => WalkInstanceAsync(a, "", null, "", ct);
    }

    private static FieldEntry F(string name, string type, int offset)
        => new() { Name = name, Type = type, Offset = offset };

    private static WalkedField E(string name, string type, int offset, string underlying = "System.Int32")
        => new()
        {
            Name = name, Type = type, Offset = offset, IsEnum = true, IsValueType = true, UnderlyingType = underlying,
            Address = $"0x{0xB900 + offset:X16}", Value = JsonDocument.Parse("1").RootElement.Clone(),
        };

    private static FakeLive LiveOf(params WalkedField[] fields)
        => new() { Root = new WalkInstanceResult { PointerSize = 8, Fields = fields.ToList() } };

    private static Task<string> LiveXml(FakeLive live, ExportOptions? options = null, ExportReport? report = null)
        => CeXmlExporter.RenderAsync(
            Base, new GetClassInfoResult { Namespace = "Game", Name = "Hero" }, null, "Assembly-CSharp",
            (options ?? ExportOptions.Defaults) with { LiveData = true }, live,
            TestContext.Current.CancellationToken, report: report);

    private static Task<string> TemplateXml(FakeLive lookup, GetClassInfoResult c, ExportOptions? options = null)
        => CeXmlExporter.RenderAsync(
            "INSTANCE_ADDRESS", c, null, "Assembly-CSharp", options ?? ExportOptions.Defaults, lookup,
            TestContext.Current.CancellationToken);

    private static GetClassInfoResult Hero(params FieldEntry[] fields)
        => new() { Namespace = "Game", Name = "Hero", Fields = fields.ToList() };

    private static FakeLive WithState(FakeLive live, string underlying = "System.Int32")
        => live.Enum("Game", "State", underlying, ("Idle", "0"), ("Run", "1"), ("Dead", "-1"));

    // ---- Cheat Engine's reading ------------------------------------------

    private static string Desc(XElement e)
    {
        string d = (string?)e.Element("Description") ?? "";
        return d.Length > 1 && d[0] == '"' && d[^1] == '"' ? d[1..^1] : d;
    }

    private static XElement Entry(XDocument doc, string desc)
        => doc.Descendants("CheatEntry").First(e => Desc(e) == desc || Desc(e).StartsWith(desc + " :", StringComparison.Ordinal));

    /// <summary>The element whose list CE uses for the record, following a link as CE does.</summary>
    private static XElement? ListOwner(XDocument doc, XElement record)
    {
        if (record.Element("DropDownListLink") is not { } link) return record.Element("DropDownList") is null ? null : record;
        Assert.Null(record.Element("DropDownList"));
        XElement owner = Assert.Single(doc.Descendants("CheatEntry"),
            e => string.Equals(Desc(e), link.Value, StringComparison.OrdinalIgnoreCase));
        Assert.Null(owner.Element("DropDownListLink"));
        return owner;
    }

    private static List<(string Value, string Name)> Items(XDocument doc, XElement record)
    {
        XElement? owner = ListOwner(doc, record);
        if (owner is null) return new();
        return owner.Element("DropDownList")!.Value.Split('\n')
            .Select(l => (l[..l.IndexOf(':')], l[(l.IndexOf(':') + 1)..])).ToList();
    }

    /// <summary>TMemoryRecord.GetValue for the bytes of <paramref name="bits"/>.</summary>
    private static string Shown(XElement record, ulong bits)
    {
        int width = (string?)record.Element("VariableType") switch
        {
            "Byte" => 1, "2 Bytes" => 2, "4 Bytes" => 4, "8 Bytes" => 8,
            var v => throw new InvalidOperationException(v),
        };
        ulong v64 = width == 8 ? bits : bits & ((1ul << (8 * width)) - 1);
        if ((string?)record.Element("ShowAsHex") == "1") return v64.ToString("X" + 2 * width, CultureInfo.InvariantCulture);
        if ((string?)record.Element("ShowAsSigned") != "1") return v64.ToString(CultureInfo.InvariantCulture);
        return width switch
        {
            1 => ((sbyte)(byte)v64).ToString(CultureInfo.InvariantCulture),
            2 => ((short)(ushort)v64).ToString(CultureInfo.InvariantCulture),
            4 => ((int)(uint)v64).ToString(CultureInfo.InvariantCulture),
            _ => ((long)v64).ToString(CultureInfo.InvariantCulture),
        };
    }

    private static void NeverReadOnly(XDocument doc)
        => Assert.DoesNotContain(doc.Descendants("DropDownList"),
               d => d.Attribute("ReadOnly") is not null || d.Attribute("DescriptionOnly") is not null);

    // ---- The list itself -------------------------------------------------

    [Fact]
    public async Task OneEnumField_CarriesItsOwnEditableList()
    {
        XDocument doc = XDocument.Parse(await LiveXml(WithState(LiveOf(E("state", "Game.State", 0x10)))));
        XElement rec = Entry(doc, "state");
        Assert.Equal(new[] { ("0", "Idle"), ("1", "Run"), ("-1", "Dead") }, Items(doc, rec));
        Assert.Equal("1", (string?)rec.Element("DropDownList")!.Attribute("DisplayValueAsItem"));
        Assert.Empty(doc.Descendants("DropDownListLink"));
        Assert.DoesNotContain(doc.Descendants("CheatEntry"), e => Desc(e).StartsWith("enum list", StringComparison.Ordinal));
        NeverReadOnly(doc);
    }

    [Theory]
    [InlineData("System.SByte")]
    [InlineData("System.Byte")]
    [InlineData("System.Int16")]
    [InlineData("System.UInt16")]
    [InlineData("System.Int32")]
    [InlineData("System.UInt32")]
    [InlineData("System.Int64")]
    [InlineData("System.UInt64")]
    public async Task ValueText_IsWhatTheRecordShows_LiveAndTemplate(string underlying)
    {
        int width = UnityTypeMap.Resolve(underlying).SizeBytes;
        bool signed = UnityTypeMap.CeDisplay(underlying).ShowAsSigned;
        ulong max = signed ? (1ul << (8 * width - 1)) - 1 : ulong.MaxValue >> (64 - 8 * width);
        string low = signed ? (-(long)max - 1).ToString(CultureInfo.InvariantCulture) : "0";
        ulong lowBits = signed ? unchecked((ulong)(-(long)max - 1)) : 0;
        FakeLive Make() => LiveOf(E("state", "Game.State", 0x10, underlying))
            .Enum("Game", "State", underlying, ("Low", low), ("Three", "3"),
                  ("Max", max.ToString(CultureInfo.InvariantCulture)));

        foreach (string xml in new[]
                 {
                     await LiveXml(Make()),
                     await TemplateXml(Make(), Hero(F("state", "Game.State", 0x10))),
                 })
        {
            XDocument doc = XDocument.Parse(xml);
            XElement rec = Entry(doc, "state");
            Assert.Equal(new[] { (Shown(rec, lowBits), "Low"), (Shown(rec, 3), "Three"), (Shown(rec, max), "Max") },
                         Items(doc, rec));
        }
    }

    [Fact]
    public async Task EqualValues_AreListedOnce_AndNamesCannotForgeEntriesOrBreakTheXml()
    {
        FakeLive live = LiveOf(E("state", "Game.State", 0x10)).Enum("Game", "State", "System.Int32",
            ("None", "0"), ("Default", "0"), ("A&B<C>", "1"), ("two\r\n9:lines", "2"), ("a:b", "3"), ("\u0001\uD800", "4"));
        XDocument doc = XDocument.Parse(await LiveXml(live));
        Assert.Equal(new[] { ("0", "None"), ("1", "A&B<C>"), ("2", "two 9:lines"), ("3", "a:b"), ("4", "\\u0001\\uD800") },
                     Items(doc, Entry(doc, "state")));
    }

    [Fact]
    public async Task FlagsEnum_KeepsItsList_AndACombinationStaysTypable()
    {
        FakeLive live = LiveOf(E("flags", "Game.Flags", 0x10)).Enum("Game", "Flags", "System.Int32",
            ("A", "1"), ("B", "2"), ("C", "4"));
        XDocument doc = XDocument.Parse(await LiveXml(live));
        Assert.Equal(3, Items(doc, Entry(doc, "flags")).Count);
        NeverReadOnly(doc);   // CE takes typed text unless ReadOnly
    }

    [Fact]
    public async Task LongEnum_IsCapped_WithANoteInTheOutputAndTheReport()
    {
        var values = Enumerable.Range(0, 600).Select(i => ($"M{i}", i.ToString(CultureInfo.InvariantCulture))).ToArray();
        var report = new ExportReport();
        string xml = await LiveXml(LiveOf(E("a", "Game.Item", 0x10), E("b", "Game.Item", 0x14))
            .Enum("Game", "Item", "System.Int32", values), report: report);
        XDocument doc = XDocument.Parse(xml);
        Assert.Equal(512, Items(doc, Entry(doc, "a")).Count);
        Assert.Equal(1, report.EnumListsShortened);
        Assert.Contains("1 enum list shortened", report.Summary);
        Assert.Contains("<!-- discrete: left out: ", xml);
        Assert.Contains("first 512 of 600 values", Desc(ListOwner(doc, Entry(doc, "a"))!));
    }

    // ---- Sharing ---------------------------------------------------------

    [Fact]
    public async Task SeveralRecordsOfOneEnum_LinkToOneUniquelyDescribedList()
    {
        FakeLive live = WithState(LiveOf(E("enum list: Game.State (4 bytes, signed)", "Game.State", 0x10),
                                         E("a", "Game.State", 0x14), E("b", "Game.State", 0x18)));
        live.Enum("Game", "STATE", "System.Int32", ("X", "7"));
        live.Root.Fields!.Add(E("c", "Game.STATE", 0x1C));
        live.Root.Fields!.Add(E("d", "Game.STATE", 0x20));
        XDocument doc = XDocument.Parse(await LiveXml(live, ExportOptions.Defaults with { VerboseDescription = true }));

        Assert.Equal(("0", "Idle"), Items(doc, Entry(doc, "a"))[0]);
        Assert.Same(ListOwner(doc, Entry(doc, "a")), ListOwner(doc, Entry(doc, "b")));
        // Descriptions are compared without case, so two enums that differ in case only need two.
        Assert.Equal(new[] { ("7", "X") }, Items(doc, Entry(doc, "c")));
        Assert.NotSame(ListOwner(doc, Entry(doc, "a")), ListOwner(doc, Entry(doc, "d")));

        // The owner is a row of its own that reads and writes nothing.
        XElement owner = ListOwner(doc, Entry(doc, "a"))!;
        Assert.Equal("1", (string?)owner.Element("GroupHeader"));
        Assert.Null(owner.Element("Address"));
        Assert.Null(owner.Element("VariableType"));
        NeverReadOnly(doc);
        List<string> ids = doc.Descendants("ID").Select(i => i.Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task OwnerDescription_IsPlainAscii_AndTheSameInEveryExport()
    {
        const string type = "Game.状態\"\\é";
        FakeLive Make() => LiveOf(E("a", type, 0x10), E("b", type, 0x14)).Enum("Game", "状態\"\\é", "System.Byte", ("X", "1"));
        FakeLive one = Make(), two = Make();
        foreach (WalkedField f in one.Root.Fields!.Concat(two.Root.Fields!)) f.UnderlyingType = "System.Byte";
        XDocument first = XDocument.Parse(await LiveXml(one)), second = XDocument.Parse(await LiveXml(two));
        string owner = Desc(ListOwner(first, Entry(first, "a"))!);
        Assert.All(owner, c => Assert.InRange(c, ' ', '~'));
        Assert.Equal(owner, Desc(ListOwner(second, Entry(second, "a"))!));
    }

    [Fact]
    public async Task OneEnumInTwoDisplayForms_GetsTwoLists()
    {
        // The walk says signed; a dictionary or a struct member may say unsigned.
        FakeLive live = WithState(LiveOf(E("a", "Game.State", 0x10), E("b", "Game.State", 0x14, "System.UInt32")));
        XDocument doc = XDocument.Parse(await LiveXml(live));
        Assert.Contains(("-1", "Dead"), Items(doc, Entry(doc, "a")));
        Assert.Contains(("4294967295", "Dead"), Items(doc, Entry(doc, "b")));
        Assert.Single(live.EnumCalls);
    }

    [Fact]
    public async Task RecordOfAnotherWidthThanTheEnum_HasNoList()
    {
        FakeLive live = WithState(LiveOf(E("a", "Game.State", 0x10, "System.Byte")), "System.Int32");
        XDocument doc = XDocument.Parse(await LiveXml(live));
        Assert.Null(ListOwner(doc, Entry(doc, "a")));
    }

    // ---- Every place an enum shows up ------------------------------------

    [Fact]
    public async Task Live_ArrayDictionaryFlattenedAndCollapsedMembers_HaveTheList()
    {
        FakeLive live = WithState(LiveOf(
            new WalkedField { Name = "arr", Type = "Game.State[]", Offset = 0x20, Ptr = ArrayObj, Address = "0xB920" },
            new WalkedField
            {
                Name = "dict", Type = "System.Collections.Generic.Dictionary<System.Int32,Game.State>", Offset = 0x28,
                Ptr = "0x0000000000600000", Dict = true, DictCount = 1, DictEntriesOffset = 0x18, DictDataOffset = 0x20,
                DictStride = 0x18,
                Fields = new List<WalkedField> { WithIndex(E("[7]", "Game.State", 0x14)) },
            },
            new WalkedField { Name = "rec", Type = "Game.Rec", Offset = 0x40, IsValueType = true, Address = "0x000000000000B940" },
            new WalkedField { Name = "ptr", Type = "Game.Holder", Offset = 0x50, Ptr = "0x0000000000700000", Address = "0xB950" }));
        live.Array = new WalkArrayResult
        {
            Length = 1, Count = 1, ElementSize = 4, IsPointer = false, ElementClassName = "State",
            DataAddress = "0x0000000000500020",
            Elements = new List<WalkedArrayElement> { new() { Index = 0, Address = "0x0000000000500020" } },
        };
        live.Objects["0x000000000000B940"] = new WalkInstanceResult { Fields = new() { E("st", "Game.State", 0) } };
        live.Objects["0x0000000000700000"] = new WalkInstanceResult { Fields = new() { E("only", "Game.State", 0x10) } };

        XDocument doc = XDocument.Parse(await LiveXml(live, ExportOptions.Defaults with
        {
            DrilldownDepth = 3, FlattenValueStructs = true, CollapseLeafPointers = true,
        }));
        foreach (string name in new[] { "[0]", "[7]", "rec ▸ st", "ptr ▸ only" })
            Assert.Equal(3, Items(doc, Entry(doc, name)).Count);
        Assert.Single(live.EnumCalls);   // one enum, one question

        static WalkedField WithIndex(WalkedField f) { f.Index = 0; return f; }
    }

    [Fact]
    public async Task Template_FieldsArraysAndCopyField_HaveTheList()
    {
        FakeLive lookup = WithState(new FakeLive());
        XDocument doc = XDocument.Parse(await TemplateXml(lookup, Hero(
            F("state", "Game.State", 0x10), F("all", "Game.State[]", 0x18)), ExportOptions.Defaults with { ArrayLimit = 2 }));
        foreach (string name in new[] { "state", "[0]", "[1]" })
            Assert.Equal(3, Items(doc, Entry(doc, name)).Count);

        GetClassInfoResult hero = Hero(F("state", "Game.State", 0x10));
        doc = XDocument.Parse(await CeXmlExporter.RenderFieldAsync(
            "X", hero.Fields![0], hero, "Assembly-CSharp", ExportOptions.Defaults, WithState(new FakeLive()),
            TestContext.Current.CancellationToken));
        Assert.Equal(3, Items(doc, Entry(doc, "state")).Count);
    }

    [Fact]
    public async Task CopyCeFieldNodes_ShareOneListAfterTheNodes()
    {
        FakeLive live = WithState(new FakeLive());
        string xml = await CeXmlExporter.RenderFieldNodesLiveAsync(
            new[] { (E("a", "Game.State", 0x10), "0xB910"), (E("b", "Game.State", 0x14), "0xB914") },
            "Assembly-CSharp", ExportOptions.Defaults, live, TestContext.Current.CancellationToken);
        XDocument doc = XDocument.Parse(xml);
        Assert.Equal(3, Items(doc, Entry(doc, "a")).Count);
        Assert.Equal(new[] { "a : Game.State", "b : Game.State", "enum lists (1)" },
                     doc.Root!.Element("CheatEntries")!.Elements("CheatEntry").Select(Desc));
    }

    [Fact]
    public async Task MetadataFill_EnumMember_HasTheList()
    {
        FakeLive live = WithState(LiveOf(new WalkedField
        {
            Name = "items", Type = "Game.Item[]", Offset = 0x20, Ptr = "0x0000000000000000", Address = "0xB920",
        }));
        live.Class("Game", "Item", "Object", F("state", "Game.State", 0x10));
        XDocument doc = XDocument.Parse(await LiveXml(live, ExportOptions.Defaults with
        {
            DrilldownDepth = 3, ArrayLimit = 2, FillEmptyArraySlots = true,
        }));
        Assert.Equal(3, Items(doc, Entry(doc, "state")).Count);
    }

    [Fact]
    public async Task NestedEnum_IsFoundUnderItsNestedSpelling()
    {
        FakeLive live = LiveOf(E("state", "Game.Hero.State", 0x10));
        live.Enum("Game", "Hero/State", "System.Int32", ("Idle", "0"));
        XDocument doc = XDocument.Parse(await LiveXml(live));
        Assert.Equal(new[] { ("0", "Idle") }, Items(doc, Entry(doc, "state")));
    }

    // ---- Off, failures, bounds -------------------------------------------

    [Fact]
    public async Task Off_OrWithoutASource_TheTableIsTheOneWithoutLists()
    {
        FakeLive Make() => WithState(LiveOf(E("a", "Game.State", 0x10), E("b", "Game.State", 0x14)));
        FakeLive off = Make();
        string plain = await LiveXml(off, ExportOptions.Defaults with { EnumDropDowns = false });
        Assert.Empty(off.EnumCalls);
        Assert.DoesNotContain("DropDown", plain);

        XDocument on = XDocument.Parse(await LiveXml(Make()));
        on.Descendants().Where(e => e.Name == "DropDownListLink").Remove();
        on.Descendants("CheatEntry").Where(e => Desc(e).StartsWith("enum list", StringComparison.Ordinal)).ToList()
          .ForEach(e => e.Remove());
        Assert.True(XNode.DeepEquals(XDocument.Parse(plain).Root, on.Root));
    }

    [Fact]
    public async Task FailuresDegradeToNoList_AndStopAsking()
    {
        WalkedField[] fields = Enumerable.Range(0, 40).Select(i => E($"f{i}", $"Game.E{i}", 0x10 + 4 * i)).ToArray();
        var report = new ExportReport();
        FakeLive live = LiveOf(fields);
        live.EnumThrows = _ => new PipeProtocolException("not available");
        XDocument doc = XDocument.Parse(await LiveXml(live, report: report));
        Assert.Equal(40, doc.Descendants("CheatEntry").Count(e => Desc(e).StartsWith('f')));
        Assert.Empty(doc.Descendants("DropDownList"));
        Assert.Equal(8, live.EnumCalls.Count);
        Assert.Equal(40, report.EnumListsMissing);
        Assert.Contains("40 enums without a list", report.Summary);
    }

    [Fact]
    public async Task LostPipeAndCancel_EndTheExport()
    {
        FakeLive live = LiveOf(E("a", "Game.State", 0x10));
        live.EnumThrows = _ => new PipeDisconnectedException("gone");
        await Assert.ThrowsAsync<PipeDisconnectedException>(() => LiveXml(live));
        live.EnumThrows = _ => new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LiveXml(live));
    }

    [Fact]
    public async Task EnumTypesAndListText_AreBounded()
    {
        var live = LiveOf(Enumerable.Range(0, 300).Select(i => E($"f{i}", $"Game.E{i}", 0x10 + 4 * i)).ToArray());
        string big = new('x', 20_000);
        for (int i = 0; i < 300; ++i) live.Enum("Game", $"E{i}", "System.Int32", (big, "1"));
        var report = new ExportReport();
        string xml = await LiveXml(live, report: report);
        Assert.Equal(256, live.EnumCalls.Count);
        Assert.InRange(xml.Length, 0, (1 << 20) + 300 * 600);
        Assert.Equal(300 - XDocument.Parse(xml).Descendants("DropDownList").Count(), report.EnumListsMissing);
    }
}
