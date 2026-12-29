// ExporterTypeClassificationTests.cs — how the template exporters (CE XML, CSX, SDK
// header) treat a field type UnityTypeMap knows nothing about:
//   * engine / BCL enums and value structs are values, never dereferenced;
//   * a struct re-entered through a reference cycle is still a value;
//   * an inline struct's stride uses its members' real alignment;
//   * only an unresolved game type keeps the pointer-deref group;
//   * an array of an unresolved type has no slots, as nothing says how far apart they are.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class ExporterTypeClassificationTests
{
    private sealed class FakeLookup : IClassInfoLookup
    {
        private readonly Dictionary<(string, string), GetClassInfoResult> _map = new();
        public List<string> Calls { get; } = new();

        public FakeLookup Add(string ns, string name, string parent, params FieldEntry[] fields)
        {
            _map[(ns, name)] = new GetClassInfoResult
            {
                Namespace = ns,
                Name      = name,
                Parent    = new ClassRef { Namespace = "System", Name = parent },
                Fields    = fields.ToList(),
            };
            return this;
        }

        public Task<GetClassInfoResult?> GetClassInfoAsync(
            string assembly, string @namespace, string name, CancellationToken ct = default)
        {
            Calls.Add($"{@namespace}.{name}");
            return Task.FromResult(_map.TryGetValue((@namespace, name), out GetClassInfoResult? r) ? r : null);
        }
    }

    private static FieldEntry F(string name, string type, int offset)
        => new() { Name = name, Type = type, Offset = offset };

    private static FakeLookup Engine(int ptr)
    {
        int h = 2 * ptr;
        return new FakeLookup()
            .Add("UnityEngine", "KeyCode", "Enum", F("value__", "System.Int32", h))
            .Add("System", "DayOfWeek", "Enum", F("value__", "System.Int32", h))
            .Add("UnityEngine", "SmallFlags", "Enum", F("value__", "System.Byte", h))
            .Add("UnityEngine", "LayerMask", "ValueType", F("m_Mask", "System.Int32", h))
            .Add("UnityEngine", "Vector3Int", "ValueType",
                 F("m_X", "System.Int32", h), F("m_Y", "System.Int32", h + 4), F("m_Z", "System.Int32", h + 8))
            .Add("Unity.Mathematics", "float3", "ValueType",
                 F("x", "System.Single", h), F("y", "System.Single", h + 4), F("z", "System.Single", h + 8))
            .Add("UnityEngine", "Handle", "ValueType",
                 F("a", "System.Int32", h), F("b", "System.Int32", h + 4), F("c", "System.Int32", h + 8))
            .Add("UnityEngine", "Transform", "Object", F("x", "System.Int32", h))
            .Add("System.Collections.Generic", "KeyValuePair`2", "ValueType",
                 F("key", "TKey", 0), F("value", "TValue", 0));
    }

    private static GetClassInfoResult Class(params FieldEntry[] fields) => new()
    {
        Namespace = "Game",
        Name      = "Hero",
        Fields    = fields.ToList(),
    };

    private static async Task<XDocument> CeXml(GetClassInfoResult c, IClassInfoLookup? lookup,
                                               int ptr = 8, int depth = 1, int limit = 2)
        => XDocument.Parse(await CeXmlExporter.RenderAsync(
            "INSTANCE_ADDRESS", c, ancestors: null, "Assembly-CSharp",
            ExportOptions.Defaults with { PointerSize = ptr, DrilldownDepth = depth, ArrayLimit = limit },
            lookup, TestContext.Current.CancellationToken));

    private static async Task<XDocument> Csx(GetClassInfoResult c, IClassInfoLookup? lookup,
                                             int ptr = 8, int depth = 1, int limit = 2)
        => XDocument.Parse(await CsxExporter.RenderAsync(
            c, ancestors: null, "Assembly-CSharp",
            ExportOptions.Defaults with { PointerSize = ptr, DrilldownDepth = depth, ArrayLimit = limit },
            lookup, TestContext.Current.CancellationToken));

    private static XElement Entry(XDocument doc, string desc)
        => doc.Descendants("CheatEntry")
              .First(e => ((string?)e.Element("Description") ?? "").StartsWith($"\"{desc}"));

    private static XElement Elem(XDocument doc, string desc)
        => doc.Descendants("Element")
              .First(e => ((string?)e.Attribute("Description") ?? "").StartsWith(desc));

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task EngineAndBclValues_AreInlineTypedLeaves(int ptr)
    {
        GetClassInfoResult hero = Class(
            F("key",   "UnityEngine.KeyCode",   0x20),
            F("flags", "UnityEngine.SmallFlags", 0x24),
            F("day",   "System.DayOfWeek",      0x28),
            F("mask",  "UnityEngine.LayerMask", 0x2C),
            F("when",  "System.DateTime",       0x30),
            F("span",  "System.TimeSpan",       0x38),
            F("money", "System.Decimal",        0x40),
            F("id",    "System.Guid",           0x50),
            F("maybe", "System.Nullable<System.Int32>",    0x60),
            F("mayIl", "System.Nullable`1<System.Double>", 0x68),
            F("pair",  "System.Collections.Generic.KeyValuePair<System.Int32,System.Int32>", 0x78));

        XDocument xml = await CeXml(hero, Engine(ptr), ptr);
        Assert.Empty(xml.Descendants("Offsets"));

        void Leaf(string name, string vartype, int? byteLength = null)
        {
            XElement e = Entry(xml, name + " :");
            Assert.Null(e.Element("GroupHeader"));
            Assert.Equal(vartype, (string?)e.Element("VariableType"));
            Assert.Equal(byteLength?.ToString(), (string?)e.Element("ByteLength"));
        }
        Leaf("key",   "4 Bytes");
        Leaf("flags", "Byte");
        Leaf("day",   "4 Bytes");
        Leaf("mask",  "4 Bytes");
        Leaf("when",  "8 Bytes");
        Leaf("span",  "8 Bytes");
        Leaf("money", "Array of byte", 16);
        Leaf("id",    "Array of byte", 16);
        Leaf("maybe", "8 Bytes");
        Leaf("mayIl", "Array of byte", 16);
        Leaf("pair",  "Byte");   // a value of unknown size: nothing an edit could overrun

        XDocument csx = await Csx(hero, Engine(ptr), ptr);
        Assert.DoesNotContain(csx.Descendants("Element"), e => (string?)e.Attribute("Vartype") == "Pointer");
        Assert.Equal("4 Bytes", (string?)Elem(csx, "key").Attribute("Vartype"));
        Assert.Equal("4",  (string?)Elem(csx, "mask").Attribute("Bytesize"));
        Assert.Equal("16", (string?)Elem(csx, "money").Attribute("Bytesize"));
        Assert.Equal("8",  (string?)Elem(csx, "maybe").Attribute("Bytesize"));
    }

    [Fact]
    public async Task EngineMathStructs_ExpandInline_OtherEngineStructsStayOpaque()
    {
        GetClassInfoResult hero = Class(
            F("cell",   "UnityEngine.Vector3Int",   0x20),
            F("pos",    "Unity.Mathematics.float3", 0x2C),
            F("handle", "UnityEngine.Handle",       0x38));

        XDocument xml = await CeXml(hero, Engine(8));
        Assert.Empty(xml.Descendants("Offsets"));
        XElement cell = Entry(xml, "cell :");
        Assert.Equal(new[] { "+0", "+4", "+8" },
                     cell.Element("CheatEntries")!.Elements("CheatEntry").Select(e => (string?)e.Element("Address")));
        Assert.NotNull(Entry(xml, "pos :").Element("CheatEntries"));
        Assert.Equal("12", (string?)Entry(xml, "handle :").Element("ByteLength"));

        XDocument csx = await Csx(hero, Engine(8));
        Assert.Equal("36", (string?)Elem(csx, "cell.m_Y").Attribute("Offset"));
        Assert.Equal("12", (string?)Elem(csx, "handle").Attribute("Bytesize"));
    }

    [Fact]
    public async Task UnresolvedEngineType_IsNotDereferenced_ResolvedReferenceIs()
    {
        GetClassInfoResult hero = Class(
            F("what", "UnityEngine.Unknown",   0x20),
            F("tr",   "UnityEngine.Transform", 0x28),
            F("mine", "Game.Missing",          0x30),
            F("any",  "System.Object",         0x38));
        FakeLookup lookup = Engine(8);

        XDocument xml = await CeXml(hero, lookup);
        Assert.Null(Entry(xml, "what :").Element("Offsets"));
        Assert.Equal("8 Bytes", (string?)Entry(xml, "what :").Element("VariableType"));
        XElement tr = Entry(xml, "tr :");
        Assert.NotNull(tr.Element("Offsets"));
        Assert.Empty(tr.Element("CheatEntries")!.Elements());   // engine references are not drilled
        Assert.NotNull(Entry(xml, "mine :").Element("Offsets"));
        Assert.NotNull(Entry(xml, "any :").Element("Offsets"));

        XDocument csx = await Csx(hero, lookup);
        Assert.Equal("8 Bytes", (string?)Elem(csx, "what").Attribute("Vartype"));
        Assert.Equal("Pointer", (string?)Elem(csx, "tr").Attribute("Vartype"));
        Assert.Equal("Pointer", (string?)Elem(csx, "mine").Attribute("Vartype"));
        Assert.Equal("Pointer", (string?)Elem(csx, "any").Attribute("Vartype"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task EngineElementArrays_UseTheElementSize(int ptr)
    {
        int data = 4 * ptr;
        GetClassInfoResult hero = Class(
            F("keys",  "UnityEngine.KeyCode[]", 0x20),
            F("masks", "System.Collections.Generic.List<UnityEngine.LayerMask>", 0x28),
            F("cells", "UnityEngine.Vector3Int[]", 0x30),
            F("ids",   "System.Guid[]", 0x38),
            F("trs",   "UnityEngine.Transform[]", 0x40));

        XDocument xml = await CeXml(hero, Engine(ptr), ptr);
        string?[] Slots(string field) => Entry(xml, field + " :").Descendants("CheatEntry")
            .Where(e => ((string?)e.Element("Description") ?? "").StartsWith("\"["))
            .Select(e => (string?)e.Element("Address")).ToArray();
        static string Hex(int v) => "+" + v.ToString("X");
        Assert.Equal(new[] { Hex(data), Hex(data + 4) },   Slots("keys"));
        Assert.Equal(new[] { Hex(data), Hex(data + 4) },   Slots("masks"));
        Assert.Equal(new[] { Hex(data), Hex(data + 12) },  Slots("cells"));
        Assert.Equal(new[] { Hex(data), Hex(data + 16) },  Slots("ids"));
        Assert.Equal(new[] { Hex(data), Hex(data + ptr) }, Slots("trs"));

        XDocument csx = await Csx(hero, Engine(ptr), ptr);
        string?[] CsxSlots(string field) => Elem(csx, field).Descendants("Element")
            .Where(e => ((string?)e.Attribute("Description") ?? "").StartsWith("["))
            .Select(e => (string?)e.Attribute("Offset")).ToArray();
        Assert.Equal(new[] { $"{data}", $"{data + 4}" },  CsxSlots("keys"));
        Assert.Equal(new[] { $"{data}", $"{data + 16}" }, CsxSlots("ids"));
    }

    private static string?[] CeSlots(XDocument xml) => xml.Descendants("CheatEntry")
        .Where(e => ((string?)e.Element("Description") ?? "").StartsWith("\"["))
        .Select(e => (string?)e.Element("Address")).ToArray();

    private static string?[] CsxSlots(XDocument csx) => csx.Descendants("Element")
        .Where(e => ((string?)e.Attribute("Description") ?? "").StartsWith("["))
        .Select(e => (string?)e.Attribute("Offset")).ToArray();

    private static async Task<(XDocument Xml, ExportReport XmlReport, XDocument Csx, ExportReport CsxReport)>
        RenderArray(string type, int ptr)
    {
        GetClassInfoResult hero = Class(F("arr", type, 0x20));
        ExportOptions o = ExportOptions.Defaults with { PointerSize = ptr, DrilldownDepth = 1, ArrayLimit = 2 };
        ExportReport xmlReport = new(), csxReport = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string xml = await CeXmlExporter.RenderAsync("INSTANCE_ADDRESS", hero, null, "Assembly-CSharp", o,
                                                     Engine(ptr), ct, report: xmlReport);
        string csx = await CsxExporter.RenderAsync(hero, null, "Assembly-CSharp", o, Engine(ptr), ct, csxReport);
        return (XDocument.Parse(xml), xmlReport, XDocument.Parse(csx), csxReport);
    }

    [Theory]
    [InlineData("Game.Missing[]", "Game.Missing")]
    [InlineData("T[]", "T")]
    [InlineData("System.Collections.Generic.List<T>", "T")]
    [InlineData("Game.TileList<System.Int32>[]", "Game.TileList<System.Int32>")]
    [InlineData("System.Collections.Generic.Dictionary<System.Int32,Game.Tile>.Entry[]",
                "System.Collections.Generic.Dictionary<System.Int32,Game.Tile>.Entry")]
    public async Task UnresolvedElements_HaveNoSlots_AndAreReported(string type, string element)
    {
        foreach (int ptr in new[] { 8, 4 })
        {
            var r = await RenderArray(type, ptr);
            Assert.Empty(CeSlots(r.Xml));
            Assert.Equal(new[] { element }, r.XmlReport.UnresolvedTypes);
            Assert.Empty(CsxSlots(r.Csx));
            Assert.Equal(new[] { element }, r.CsxReport.UnresolvedTypes);
        }
    }

    [Theory]
    [InlineData("UnityEngine.Transform[]")]
    [InlineData("Game.Tile[][]")]
    [InlineData("Game.Tile[,][]")]
    [InlineData("System.Int32*[]")]
    [InlineData("System.Collections.Generic.List<Game.Tile>[]")]
    [InlineData("System.Collections.Generic.List<System.Collections.Generic.HashSet<Game.Tile>>")]
    [InlineData("System.Collections.Generic.Dictionary`2<System.Int32,Game.Tile>[]")]
    public async Task PointerWideElements_KeepTheirSlots_WithoutALookup(string type)
    {
        foreach (int ptr in new[] { 8, 4 })
        {
            int data = 4 * ptr;
            var r = await RenderArray(type, ptr);
            Assert.Equal(new[] { $"+{data:X}", $"+{data + ptr:X}" }, CeSlots(r.Xml));
            Assert.Empty(r.XmlReport.UnresolvedTypes);
            Assert.Equal(new[] { $"{data}", $"{data + ptr}" }, CsxSlots(r.Csx));
            Assert.Empty(r.CsxReport.UnresolvedTypes);
        }
    }

    [Theory]
    [InlineData("System.String", true)]
    [InlineData("System.IDisposable", true)]
    [InlineData("System.Action<Game.Tile>", true)]
    [InlineData("System.Collections.Generic.IReadOnlyList<Game.Tile>", true)]
    [InlineData("System.Void*", true)]
    [InlineData("Game.Tile[,,]", true)]
    [InlineData("Game.Tile", false)]
    [InlineData("Game.TileList<Game.Tile>", false)]
    [InlineData("System.Collections.Generic.List<Game.Tile>.Enumerator", false)]
    [InlineData("System.Nullable<Game.Tile>", false)]
    [InlineData("System.Int32", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPointerWideTypeName_IsTrueForCertainReferences(string? type, bool expected)
        => Assert.Equal(expected, TemplateExportHelpers.IsPointerWideTypeName(type));

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task StructStride_UsesMemberAlignment_NotNestedStructSize(int ptr)
    {
        int h = 2 * ptr, data = 4 * ptr;
        FakeLookup lookup = Engine(ptr)
            .Add("Game", "Stat", "ValueType",
                 F("a", "System.Int32", h), F("b", "System.Int32", h + 4), F("c", "System.Int32", h + 8))
            .Add("Game", "Item", "ValueType",                       // 12 + 4 + 4 = 20, align 4
                 F("s", "Game.Stat", h), F("x", "System.Int32", h + 12), F("y", "System.Int32", h + 16))
            .Add("Game", "Cell", "ValueType",                       // 12 + 4 + 2 + pad = 20, align 4
                 F("p", "UnityEngine.Vector3Int", h), F("m", "UnityEngine.LayerMask", h + 12),
                 F("k", "System.Int16", h + 16))
            .Add("Game", "Pos2", "ValueType",                       // 8 + 4 = 12, align 4
                 F("v", "UnityEngine.Vector2", h), F("i", "System.Int32", h + 8))
            .Add("Game", "Price", "ValueType",                      // 16 + 4 = 20, align 4
                 F("d", "System.Decimal", h), F("n", "System.Int32", h + 16))
            .Add("Game", "Score", "ValueType",                      // 8 + 4 + pad = 16, align 8
                 F("total", "System.Int64", h), F("rank", "System.Int32", h + 8));

        GetClassInfoResult hero = Class(
            F("items",  "Game.Item[]",  0x20),
            F("cells",  "Game.Cell[]",  0x28),
            F("pos2",   "Game.Pos2[]",  0x30),
            F("prices", "Game.Price[]", 0x38),
            F("scores", "Game.Score[]", 0x40));

        XDocument xml = await CeXml(hero, lookup, ptr, depth: 1);
        XDocument csx = await Csx(hero, lookup, ptr, depth: 1);
        foreach ((string field, int stride) in new[] { ("items", 20), ("cells", 20), ("pos2", 12), ("prices", 20), ("scores", 16) })
        {
            XElement slot1 = Entry(xml, field + " :").Descendants("CheatEntry")
                .First(e => ((string?)e.Element("Description") ?? "").StartsWith("\"[1]"));
            Assert.Equal("+" + (data + stride).ToString("X"), (string?)slot1.Element("Address"));
            XElement first = Elem(csx, field).Descendants("Element")
                .First(e => ((string?)e.Attribute("Description") ?? "").StartsWith("[1]."));
            Assert.Equal((data + stride).ToString(), (string?)first.Attribute("Offset"));
        }
    }

    [Fact]
    public async Task StructReenteredThroughAReferenceCycle_IsStillAValue()
    {
        // Slot (struct) -> Node (class) -> Slot: the second Slot sits inside its own
        // expansion, but it is inline data, not a pointer.
        FakeLookup lookup = new FakeLookup()
            .Add("Game", "Slot", "ValueType", F("node", "Game.Node", 0x10), F("n", "System.Int32", 0x18))
            .Add("Game", "Node", "Object", F("inner", "Game.Slot", 0x10), F("next", "Game.Node", 0x20));
        GetClassInfoResult hero = Class(F("slot", "Game.Slot", 0x20));

        XDocument xml = await CeXml(hero, lookup, depth: 4);
        XElement inner = Entry(xml, "inner :");
        Assert.Null(inner.Element("Offsets"));
        Assert.Equal("12", (string?)inner.Element("ByteLength"));   // its members; the padding is not certain
        Assert.NotNull(Entry(xml, "next :").Element("Offsets"));   // a reference cycle stays a deref

        XDocument csx = await Csx(hero, lookup, depth: 4);
        XElement csxInner = Elem(csx, "inner");
        Assert.Equal("Array of byte", (string?)csxInner.Attribute("Vartype"));
        Assert.Equal("12", (string?)csxInner.Attribute("Bytesize"));
    }

    [Fact]
    public async Task EachClassIsLookedUpOncePerRender()
    {
        FakeLookup lookup = Engine(8);
        GetClassInfoResult hero = Class(Enumerable.Range(0, 10)
            .Select(i => F($"k{i}", "UnityEngine.KeyCode", 0x20 + 4 * i)).ToArray());
        await CeXml(hero, lookup);
        Assert.Single(lookup.Calls);
    }

    [Fact]
    public async Task BclEnumWithAnAcronymName_IsLookedUp_NotTakenForAnInterface()
    {
        FakeLookup lookup = Engine(8).Add("System.Net.NetworkInformation", "IPStatus", "Enum",
            F("value__", "System.Int32", 0x10));
        XDocument xml = await CeXml(Class(F("status", "System.Net.NetworkInformation.IPStatus", 0x20)), lookup, 8);
        XElement entry = Entry(xml, "status :");
        Assert.Equal("4 Bytes", (string?)entry.Element("VariableType"));
        Assert.Null(entry.Element("Offsets"));
    }

    [Fact]
    public async Task KnownFrameworkReferences_AreNotLookedUp()
    {
        FakeLookup lookup = Engine(8);
        GetClassInfoResult hero = Class(
            F("a", "System.Action<System.Int32>", 0x10), F("b", "System.IDisposable", 0x18),
            F("c", "UnityEngine.GameObject", 0x20), F("d", "System.Func`2<System.Int32,System.Int32>", 0x28));
        XDocument xml = await CeXml(hero, lookup);
        Assert.Empty(lookup.Calls);
        foreach (string n in new[] { "a", "b", "c", "d" })
            Assert.NotNull(Entry(xml, n + " :").Element("Offsets"));
    }

    [Fact]
    public async Task SdkHeader_SizesEngineAndBclValues()
    {
        string h = await SdkHeaderExporter.RenderAsync(
            Class(F("day", "System.DayOfWeek", 0x10), F("key", "UnityEngine.KeyCode", 0x14),
                  F("money", "System.Decimal", 0x18), F("cell", "UnityEngine.Vector3Int", 0x28),
                  F("text", "System.String", 0x38)),
            ancestors: null, "Assembly-CSharp", ExportOptions.Defaults, Engine(8),
            TestContext.Current.CancellationToken);
        Assert.Contains("int32_t day;", h);
        Assert.Contains("int32_t key;", h);
        Assert.Contains("uint8_t money[0x10];", h);
        Assert.Contains("uint8_t cell[0xC];", h);
        Assert.Contains("void* text;", h);
    }
}
