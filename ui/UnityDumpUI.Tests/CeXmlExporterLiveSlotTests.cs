// CeXmlExporterLiveSlotTests.cs — live CE XML leaf sites: math-struct slots, native
// ints on x86, enum widths, element types walkArray could not resolve, and the
// metadata fill of inline structs.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class CeXmlExporterLiveSlotTests
{
    private const string Base = "0x000000000000B900";
    private const string ArrayObj = "0x0000000000500000";

    private sealed class FakeLive : ILiveExportSource
    {
        public WalkInstanceResult Root { get; init; } = new();
        public string? Memory { get; init; }
        /// <summary>walkArray reply for a given elementSize argument.</summary>
        public Func<int?, WalkArrayResult> Array { get; init; } = _ => new WalkArrayResult { Error = "no array" };
        public Dictionary<string, GetClassInfoResult> Classes { get; } = new();
        public List<int?> ElementSizes { get; } = new();
        public List<string?> ElementNames { get; } = new();
        public List<string> HeaderWalks { get; } = new();

        public FakeLive Add(string ns, string name, string parent, params FieldEntry[] fields)
        {
            Classes[$"{ns}.{name}"] = new GetClassInfoResult
            {
                Namespace = ns, Name = name, Fields = fields.ToList(),
                Parent = new ClassRef { Namespace = "System", Name = parent },
            };
            return this;
        }

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult(Classes.TryGetValue($"{ns}.{n}", out GetClassInfoResult? c) ? c : null);
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(Memory is null
                ? new ReadMemoryResult { Error = "unmapped" }
                : new ReadMemoryResult { Hex = Memory[..Math.Min(Memory.Length, size * 2)] });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? l, int? elementSize,
            string? ea, string? en, string? em, CancellationToken ct = default)
        {
            ElementSizes.Add(elementSize);
            ElementNames.Add(em);
            return Task.FromResult(Array(elementSize));
        }
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
            => Task.FromResult(Root);
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
        {
            HeaderWalks.Add(a);
            return Task.FromResult(new WalkInstanceResult { Error = "not found" });
        }
    }

    private static FieldEntry F(string name, string type, int offset)
        => new() { Name = name, Type = type, Offset = offset };

    private static JsonElement Json(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static WalkInstanceResult RootOf(int ptr, params WalkedField[] fields)
        => new() { PointerSize = ptr, Fields = fields.ToList() };

    private static WalkedField ArrayField(string type)
        => new() { Name = "arr", Type = type, Offset = 0x20, Address = "0x000000000000B920", Ptr = ArrayObj };

    private static WalkArrayResult Slots(int elementSize, bool isPointer, int dataOff, string? className = null,
                                         string ptr = "0x0000000500000004")
        => new()
        {
            Length = 2, Count = 2, IsPointer = isPointer, ElementSize = elementSize,
            ElementClassName = className,
            DataAddress = $"0x{0x500000 + dataOff:X16}",
            Elements = Enumerable.Range(0, 2).Select(i => new WalkedArrayElement
            {
                Index = i,
                Address = $"0x{0x500000 + dataOff + i * elementSize:X16}",
                Ptr = isPointer ? ptr : null,
            }).ToList(),
        };

    private const string StructData = "0x0000000500000004";

    /// <summary>The reply of a DLL that does not know the element's size.</summary>
    private static WalkArrayResult Assumed(string? className = null, bool? isValueType = null)
    {
        WalkArrayResult r = Slots(8, isPointer: true, dataOff: 0x20, className, StructData);
        r.ElementLayout = "assumed";
        r.ElementIsValueType = isValueType;
        return r;
    }

    private static async Task<XDocument> Render(FakeLive live, int depth = 1, bool fill = false,
                                                bool pad = false, ExportReport? report = null)
        => XDocument.Parse(await CeXmlExporter.RenderAsync(
            Base, new GetClassInfoResult { Namespace = "Game", Name = "Hero" }, ancestors: null,
            "Assembly-CSharp",
            ExportOptions.Defaults with { LiveData = true, DrilldownDepth = depth, ArrayLimit = 2, FillEmptyArraySlots = fill, PadArraySlots = pad },
            live, TestContext.Current.CancellationToken, report: report));

    private static string?[] SlotAddresses(XDocument doc)
        => doc.Descendants("CheatEntry")
              .Where(e => ((string?)e.Element("Description") ?? "").StartsWith("\"["))
              .Select(e => (string?)e.Element("Address")).ToArray();

    private static XElement Entry(XDocument doc, string desc)
        => doc.Descendants("CheatEntry")
              .First(e => ((string?)e.Element("Description") ?? "").StartsWith($"\"{desc}"));

    [Fact]
    public async Task Vector3Array_AtDefaultDepth_EmitsComponents()
    {
        var live = new FakeLive
        {
            Root = RootOf(8, ArrayField("UnityEngine.Vector3[]")),
            Array = _ => Slots(12, isPointer: false, dataOff: 0x20),
        };
        XDocument xml = await Render(live);
        Assert.Equal("+2C", (string?)Entry(xml, "[1]").Element("Address"));
        Assert.Equal(new[] { "Float", "Float", "Float" },
                     Entry(xml, "[1]").Element("CheatEntries")!.Elements().Select(e => (string?)e.Element("VariableType")));
        Assert.DoesNotContain(xml.Descendants("VariableType"), v => v.Value == "Array of byte");
    }

    [Fact]
    public async Task IntPtrArray_OnX86_IsFourBytes()
    {
        var live = new FakeLive
        {
            Root = RootOf(4, ArrayField("System.IntPtr[]")),
            Array = _ => Slots(4, isPointer: false, dataOff: 0x10),
        };
        XDocument xml = await Render(live);
        Assert.Equal("4 Bytes", (string?)Entry(xml, "[1]").Element("VariableType"));
        Assert.Equal("+14", (string?)Entry(xml, "[1]").Element("Address"));
    }

    [Theory]
    [InlineData("Game.Tile[][]", null)]
    [InlineData("Game.Tile[,][]", null)]
    [InlineData("System.Collections.Generic.List<Game.Tile>[]", null)]
    [InlineData("System.Collections.Generic.List<Game.Tile[]>", null)]
    [InlineData("Game.Tile[]", "Tile")]
    [InlineData("System.Collections.Generic.List<Game.Tile>", "Tile")]
    public async Task ElementClass_IsTheClassOfASlot_NotOneFurtherIn(string type, string? expected)
    {
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField(type)),
            Array = _ => Slots(8, isPointer: true, dataOff: 0x20),
            // List<T>: _items at +0x10, _size at +0x18.
            Memory = "0000500000000000" + "02000000" + "00000000",
        }.Add("Game", "Tile", "ValueType", F("a", "System.Int32", 0x10));
        await Render(live);
        Assert.NotEmpty(live.ElementNames);
        Assert.All(live.ElementNames, n => Assert.Equal(expected, n));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task EnumArray_UsesTheUnderlyingType_AtAnyDepth(int depth)
    {
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField("Game.Rarity[]")),
            Array = _ => Slots(1, isPointer: false, dataOff: 0x20, className: "Rarity"),
        }.Add("Game", "Rarity", "Enum", F("value__", "System.Byte", 0x10));
        XDocument xml = await Render(live, depth);
        XElement slot = Entry(xml, "[1]");
        Assert.Null(slot.Element("GroupHeader"));
        Assert.Equal("Byte", (string?)slot.Element("VariableType"));
        Assert.Equal("+21", (string?)slot.Element("Address"));
    }

    [Fact]
    public async Task StructArray_AtDepthCap_IsOpaqueBytesOfTheStride()
    {
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField("Game.Stat[]")),
            Array = _ => Slots(12, isPointer: false, dataOff: 0x20, className: "Stat"),
        }.Add("Game", "Stat", "ValueType", F("a", "System.Int32", 0x10), F("b", "System.Int32", 0x14), F("c", "System.Int32", 0x18));
        XDocument xml = await Render(live);
        Assert.Equal("Array of byte", (string?)Entry(xml, "[1]").Element("VariableType"));
        Assert.Equal("12", (string?)Entry(xml, "[1]").Element("ByteLength"));
    }

    [Fact]
    public async Task ElementClassTheWalkCouldNotResolve_IsWalkedAgainWithItsInlineSize()
    {
        // An element class the DLL could not read comes back as assumed pointer slots.
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField("UnityEngine.KeyCode[]")),
            Array = size => size is int s ? Slots(s, isPointer: false, dataOff: 0x20)
                                          : Slots(8, isPointer: true, dataOff: 0x20),
        }.Add("UnityEngine", "KeyCode", "Enum", F("value__", "System.Int32", 0x10));
        XDocument xml = await Render(live, depth: 3);
        Assert.Equal(new int?[] { null, 4 }, live.ElementSizes);
        Assert.Equal("4 Bytes", (string?)Entry(xml, "[1]").Element("VariableType"));
        Assert.Equal("+24", (string?)Entry(xml, "[1]").Element("Address"));
        Assert.Null(Entry(xml, "[1]").Element("Offsets"));
    }

    [Fact]
    public async Task ReferenceElements_AreNotWalkedAgain()
    {
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField("UnityEngine.Transform[]")),
            Array = _ => Slots(8, isPointer: true, dataOff: 0x20),
        }.Add("UnityEngine", "Transform", "Object", F("x", "System.Int32", 0x10));
        XDocument xml = await Render(live);
        Assert.Single(live.ElementSizes);
        Assert.Equal("+28", (string?)Entry(xml, "[1]").Element("Address"));
    }

    // ---- An array whose element size nobody knows ------------------------

    [Theory]
    [InlineData("Game.Missing[]", "Game.Missing", null, null, false)]
    [InlineData("Game.Missing[]", "Game.Missing", null, null, true)]
    [InlineData("T[]", "T", null, null, false)]
    [InlineData("Game.Opaque[]", "Game.Opaque", "Opaque", true, false)]   // a struct, says the DLL
    [InlineData("Game.Opaque[]", "Game.Opaque", "Opaque", true, true)]
    public async Task ElementsOfUnknownSize_HaveNoSlots_AndAreNotWalked(
        string type, string element, string? className, bool? isValueType, bool pad)
    {
        var live = new FakeLive
        {
            Root = RootOf(8, ArrayField(type)),
            Array = _ => Assumed(className, isValueType),
        };
        var report = new ExportReport();
        XDocument xml = await Render(live, depth: 3, pad: pad, report: report);
        Assert.Empty(SlotAddresses(xml));
        Assert.Equal("+18", (string?)Entry(xml, "length").Element("Address"));
        Assert.Equal(new[] { element }, report.UnresolvedTypes);
        Assert.DoesNotContain(StructData, live.HeaderWalks);
    }

    [Fact]
    public async Task AStructTheWalkNamesWithoutASize_IsWalkedAgainWithItsInlineSize()
    {
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField("Game.Opaque[]")),
            Array = size => size is int s ? Slots(s, isPointer: false, dataOff: 0x20, className: "Opaque")
                                          : Assumed("Opaque", isValueType: true),
        }.Add("Game", "Opaque", "ValueType",
              F("a", "System.Int32", 0x10), F("b", "System.Int32", 0x14), F("c", "System.Int32", 0x18));
        XDocument xml = await Render(live);
        Assert.Equal(new int?[] { null, 12 }, live.ElementSizes);
        Assert.Equal(new[] { "+20", "+2C" }, SlotAddresses(xml));
    }

    [Theory]
    [InlineData("Game.Node[]")]
    [InlineData("Game.Marker[]")]   // no field of its own
    [InlineData("Game.Tile[][]")]
    [InlineData("Game.Tile[,][]")]
    [InlineData("System.Int32*[]")]
    [InlineData("System.String[]")]
    [InlineData("System.Collections.Generic.List<Game.Tile>[]")]
    [InlineData("System.Collections.Generic.Dictionary<System.Int32,Game.Tile>[]")]
    public async Task AssumedSlotsOfAReference_StayAtPointerStride(string type)
    {
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, ArrayField(type)),
            Array = _ => Assumed(),
        }.Add("Game", "Node", "Object", F("x", "System.Int32", 0x10)).Add("Game", "Marker", "Object");
        var report = new ExportReport();
        XDocument xml = await Render(live, report: report);
        Assert.Equal(new[] { "+20", "+28" }, SlotAddresses(xml));
        Assert.Single(live.ElementSizes);
        Assert.Empty(report.UnresolvedTypes);
    }

    [Fact]
    public async Task FilledStringSlots_TakeTheirLengthFromText_NotFromAnUnreadableSlot()
    {
        WalkArrayResult walk = Slots(8, isPointer: true, dataOff: 0x20, className: "String");
        walk.Length = 5;
        walk.Count = 5;
        walk.Elements = new List<WalkedArrayElement>
        {
            new() { Index = 0, Ptr = "0x0000000000600000", String = "abc", StringLength = 3 },
            new() { Index = 1, Ptr = "0x0000000000600100", StringError = "not text", StringLength = 5000 },
            new() { Index = 2, Ptr = "0x0000000000600200", StringError = "not read", StringLength = 900 },
            new() { Index = 3, Ptr = "0x0000000000000000" },
            new() { Index = 4, Ptr = "0x0000000000600400", StringError = "implausible length", StringLength = 2_000_000_000 },
        };
        var live = new FakeLive { Root = RootOf(8, ArrayField("System.String[]")), Array = _ => walk };
        XDocument xml = await Render(live, fill: true);
        Assert.Equal(new[] { "3", "5000", "900", "3", "3" },
                     Enumerable.Range(0, 5).Select(i => (string?)Entry(xml, $"[{i}]").Element("Length")));
    }

    [Theory]
    [InlineData("System.Byte",   "Byte",    "0")]
    [InlineData("System.SByte",  "Byte",    "1")]
    [InlineData("System.Int16",  "2 Bytes", "1")]
    [InlineData("System.UInt32", "4 Bytes", "0")]
    [InlineData("System.Int64",  "8 Bytes", "1")]
    [InlineData(null,            "Byte",    "1")]   // unknown: nothing an edit could overrun
    public async Task EnumField_UsesTheReportedUnderlyingType(string? underlying, string vartype, string signed)
    {
        var live = new FakeLive
        {
            Root = RootOf(8, new WalkedField
            {
                Name = "kind", Type = "Game.Kind", Offset = 0x20, Address = "0x000000000000B920",
                IsEnum = true, IsValueType = true, UnderlyingType = underlying, Value = Json("1"),
            }),
        };
        XElement kind = Entry(await Render(live), "kind");
        Assert.Equal(vartype, (string?)kind.Element("VariableType"));
        Assert.Equal(signed, (string?)kind.Element("ShowAsSigned"));
    }

    [Fact]
    public async Task EnumField_WithoutUnderlyingType_IsResolvedFromItsClass()
    {
        // Embedded dictionary pairs carry is_enum but no underlying_type.
        FakeLive live = new FakeLive
        {
            Root = RootOf(8, new WalkedField
            {
                Name = "kind", Type = "Game.Kind", Offset = 0x20, Address = "0x000000000000B920",
                IsEnum = true, Value = Json("1"),
            }),
        }.Add("Game", "Kind", "Enum", F("value__", "System.UInt16", 0x10));
        Assert.Equal("2 Bytes", (string?)Entry(await Render(live), "kind").Element("VariableType"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task MetadataFill_StripsTheBoxedHeaderOfInlineStructs(int ptr)
    {
        int h = 2 * ptr, data = 4 * ptr;
        FakeLive live = new FakeLive
        {
            Root = RootOf(ptr, ArrayField("Game.Unit[]")),
            Array = _ => Slots(ptr, isPointer: true, dataOff: data, className: "Unit", ptr: "0x0000000000000000"),
        }
        .Add("Game", "Unit", "Object",
             F("stats", "Game.Stats", 0x20), F("pos", "UnityEngine.Vector3", 0x30),
             F("handle", "System.IntPtr", 0x40), F("key", "UnityEngine.KeyCode", 0x48),
             F("tr", "UnityEngine.Transform", 0x50), F("self", "Game.Unit", 0x58))
        .Add("Game", "Stats", "ValueType", F("hp", "System.Int32", h), F("mp", "System.Int32", h + 4))
        .Add("UnityEngine", "KeyCode", "Enum", F("value__", "System.Int32", h))
        .Add("UnityEngine", "Transform", "Object", F("x", "System.Int32", h));

        XDocument xml = await Render(live, depth: 4, fill: true);
        XElement stats = Entry(xml, "stats :");
        Assert.Equal("+20", (string?)stats.Element("Address"));
        Assert.Null(stats.Element("Offsets"));
        Assert.Equal("+0", (string?)Entry(xml, "hp :").Element("Address"));
        Assert.Equal("+4", (string?)Entry(xml, "mp :").Element("Address"));
        Assert.Equal(3, Entry(xml, "pos :").Element("CheatEntries")!.Elements().Count());
        Assert.Equal(ptr == 4 ? "4 Bytes" : "8 Bytes", (string?)Entry(xml, "handle :").Element("VariableType"));
        Assert.Equal("4 Bytes", (string?)Entry(xml, "key :").Element("VariableType"));
        Assert.Null(Entry(xml, "tr :").Element("Offsets"));       // engine reference: a watchable leaf
        Assert.NotNull(Entry(xml, "self :").Element("Offsets"));  // game reference: a deref group
    }

    // ---- A failed root walk or a lost pipe fails the export --------------

    [Fact]
    public async Task RootWalkError_FailsTheExport()
    {
        var live = new FakeLive { Root = new WalkInstanceResult { Error = "class not found: Game.Hero" } };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Render(live));
        Assert.Contains("class not found", ex.Message);
    }

    [Fact]
    public async Task LostPipe_FailsTheExport()
    {
        var live = new FakeLive
        {
            Root = RootOf(8, ArrayField("Game.Stat[]")),
            Array = _ => throw new PipeDisconnectedException("game exited"),
        };
        await Assert.ThrowsAsync<PipeDisconnectedException>(() => Render(live));
    }
}
