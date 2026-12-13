// CeXmlRecordSafetyTests.cs — what a CE record the exporter writes may do to the game:
//   * every record has a VariableType Cheat Engine reads a value with, and a size;
//   * no leaf is wider than the field it stands for, so editing it cannot reach the next one;
//   * a string record is sized in characters and is read-only unless the user asked otherwise.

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

public class CeXmlRecordSafetyTests
{
    private const string Base = "0x000000000000B900";
    private const string Null = "0x0000000000000000";

    private sealed class FakeLive : ILiveExportSource
    {
        private readonly Dictionary<string, WalkInstanceResult> _objects = new();
        private readonly Dictionary<string, GetClassInfoResult> _classes = new();
        private readonly Dictionary<string, WalkArrayResult> _arrays = new();

        public FakeLive Object(string addr, params WalkedField[] fields)
        {
            _objects[addr] = new WalkInstanceResult { Fields = fields.ToList() };
            return this;
        }

        public FakeLive Root(int ptr, params WalkedField[] fields)
        {
            _objects[Base] = new WalkInstanceResult { PointerSize = ptr, Fields = fields.ToList() };
            return this;
        }

        public FakeLive Array(string addr, WalkArrayResult r) { _arrays[addr] = r; return this; }

        public FakeLive Class(string ns, string name, string parent, params FieldEntry[] fields)
        {
            _classes[$"{ns}.{name}"] = new GetClassInfoResult
            {
                Namespace = ns, Name = name, Fields = fields.ToList(),
                Parent = new ClassRef { Namespace = "System", Name = parent },
            };
            return this;
        }

        public GetClassInfoResult ClassInfo(string ns, string name) => _classes[$"{ns}.{name}"];

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult(_classes.TryGetValue($"{ns}.{n}", out GetClassInfoResult? c) ? c : null);
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(new ReadMemoryResult { Error = "unmapped" });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? l, int? es,
            string? ea, string? en, string? em, CancellationToken ct = default)
            => Task.FromResult(_arrays.TryGetValue(a, out WalkArrayResult? r) ? r : new WalkArrayResult { Error = "no array" });
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
            => Task.FromResult(_objects.TryGetValue(a, out WalkInstanceResult? r) ? r : new WalkInstanceResult { Error = "no object" });
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
            => WalkInstanceAsync(a, "", null, "", ct);
    }

    private static FieldEntry F(string name, string type, int offset)
        => new() { Name = name, Type = type, Offset = offset };

    private static JsonElement Json(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static WalkedField W(string name, string type, int offset, string? ptr = null, string? value = null,
                                 bool valueType = false, bool address = true)
        => new()
        {
            Name = name, Type = type, Offset = offset, Ptr = ptr, IsValueType = valueType,
            Value = value is null ? null : Json(value),
            Address = address ? $"0x{0xB900 + offset:X16}" : null,
        };

    private static async Task<XDocument> Live(FakeLive live, ExportOptions options)
        => XDocument.Parse(await CeXmlExporter.RenderAsync(
            Base, new GetClassInfoResult { Namespace = "Game", Name = "Hero" }, ancestors: null,
            "Assembly-CSharp", options with { LiveData = true }, live, TestContext.Current.CancellationToken));

    private static async Task<XDocument> Template(GetClassInfoResult c, IClassInfoLookup? lookup, ExportOptions options)
        => XDocument.Parse(await CeXmlExporter.RenderAsync(
            "INSTANCE_ADDRESS", c, ancestors: null, "Assembly-CSharp", options, lookup,
            TestContext.Current.CancellationToken));

    private static XElement Entry(XDocument doc, string desc)
        => doc.Descendants("CheatEntry")
              .First(e => ((string?)e.Element("Description") ?? "").StartsWith($"\"{desc}"));

    /// <summary>Bytes the record writes at its address.</summary>
    private static int Width(XElement entry) => (string?)entry.Element("VariableType") switch
    {
        "Byte"    => 1,
        "2 Bytes" => 2,
        "4 Bytes" or "Float"  => 4,
        "8 Bytes" or "Double" => 8,
        "Array of byte" => (int)entry.Element("ByteLength")!,
        var v => throw new InvalidOperationException($"no width for '{v}'"),
    };

    // ---- Every record has a type CE reads --------------------------------

    // cheat-engine 7.5 CEFuncProc.pas StringToVariableType, without "Pointer" (the record
    // reads 0 bytes, so its value is blank) and "Unicode String" (kept for old tables).
    private static readonly HashSet<string> s_ceTypes = new(StringComparer.Ordinal)
    {
        "All", "Binary", "Array of byte", "Byte", "2 Bytes", "4 Bytes", "8 Bytes",
        "Float", "Double", "String", "Custom", "Grouped", "Auto Assembler Script",
    };

    private static void AssertRecordsAreReadable(XDocument xml)
    {
        foreach (XElement e in xml.Descendants("CheatEntry"))
        {
            string what = (string?)e.Element("Description") ?? "?";
            string? vt = (string?)e.Element("VariableType");
            if (vt is null)
            {
                Assert.True((string?)e.Element("GroupHeader") == "1", $"{what}: a record without a type");
                continue;
            }
            Assert.True(s_ceTypes.Contains(vt), $"{what}: VariableType '{vt}'");
            if (vt == "Array of byte")
                Assert.True((int?)e.Element("ByteLength") > 0, $"{what}: no ByteLength");
            if (vt == "String")
                Assert.InRange((int)e.Element("Length")!, 1, 65536);
        }
    }

    private static readonly string[] s_types =
    {
        "System.Boolean", "System.Byte", "System.SByte", "System.Char", "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
        "System.IntPtr", "System.UIntPtr", "System.String", "System.Object", "System.Decimal", "System.DateTime",
        "System.Nullable<System.Boolean>", "System.Action", "System.Int32*", "System.Int32[]", "System.String[]",
        "UnityEngine.Vector2", "UnityEngine.Vector3", "UnityEngine.Quaternion", "UnityEngine.Color32",
        "UnityEngine.Bounds", "UnityEngine.Vector3[]", "UnityEngine.Transform", "UnityEngine.KeyCode",
        "UnityEngine.Unknown", "Unity.Entities.Entity", "System.Collections.Generic.List<Game.Item>",
        "System.Collections.Generic.Dictionary<System.Int32,Game.Item>", "System.Collections.Generic.HashSet<Game.Item>",
        "Game.Item", "Game.Stat", "Game.Stat[]", "Game.Rarity", "Game.Missing", "Game.Missing[]", "Game.Open<System.Int32>",
    };

    private static FakeLive World(int ptr) => new FakeLive()
        .Class("Game", "Item", "Object", F("id", "System.Int32", 2 * ptr), F("owner", "Game.Item", 4 * ptr))
        .Class("Game", "Stat", "ValueType", F("a", "System.Int32", 2 * ptr), F("b", "System.Byte", 2 * ptr + 4))
        .Class("Game", "Rarity", "Enum", F("value__", "System.Byte", 2 * ptr))
        .Class("Game", "Open`1", "ValueType", F("v", "T", 0))
        .Class("Unity.Entities", "Entity", "ValueType", F("Index", "System.Int32", 2 * ptr), F("Version", "System.Int32", 2 * ptr + 4))
        .Class("UnityEngine", "KeyCode", "Enum", F("value__", "System.Int32", 2 * ptr))
        .Class("UnityEngine", "Transform", "Object", F("x", "System.Int32", 2 * ptr));

    private static IEnumerable<ExportOptions> OptionSets(int ptr)
    {
        foreach (int depth in new[] { 0, 1, 3 })
            foreach (bool flatten in new[] { false, true })
                yield return ExportOptions.Defaults with
                {
                    PointerSize = ptr, DrilldownDepth = depth, ArrayLimit = 2, FlattenValueStructs = flatten,
                    FlattenLeafRecords = flatten, CollapseLeafPointers = flatten, CollapseChain = flatten,
                    FillEmptyArraySlots = flatten, VerboseDescription = !flatten,
                };
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task Template_EveryRecord_HasATypeCheatEngineReads(int ptr)
    {
        var hero = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Hero",
            Fields = s_types.Select((t, i) => F($"f{i}", t, 0x20 + 0x20 * i)).ToList(),
        };
        foreach (ExportOptions o in OptionSets(ptr))
        {
            AssertRecordsAreReadable(await Template(hero, World(ptr), o));
            AssertRecordsAreReadable(await Template(hero, lookup: null, o));
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task Live_EveryRecord_HasATypeCheatEngineReads(int ptr)
    {
        // Each type as the DLL may report it: a null reference, a pointer word, a value
        // struct, a decoded value, an enum, a decode error.
        var fields = new List<WalkedField>();
        foreach (string t in s_types)
        {
            int Off() => 0x20 + 0x20 * fields.Count;
            fields.Add(W($"null{fields.Count}", t, Off(), ptr: Null));
            fields.Add(W($"ptr{fields.Count}", t, Off(), ptr: "0x0000000000660000"));
            fields.Add(W($"struct{fields.Count}", t, Off(), ptr: "0x0000000500000004", valueType: true));
            fields.Add(W($"value{fields.Count}", t, Off(), value: "1", valueType: true));
            fields.Add(W($"error{fields.Count}", t, Off(), address: false));
            WalkedField e = W($"enum{fields.Count}", t, Off(), value: "1", valueType: true);
            e.IsEnum = true;
            fields.Add(e);
        }
        fields.Add(new WalkedField
        {
            Name = "dict", Type = "System.Collections.Generic.Dictionary<System.Int32,Game.Stat>", Offset = 0x10,
            Dict = true, DictCount = 1, DictEntriesOffset = 0x18, DictDataOffset = 4 * ptr, DictStride = 0x18,
            Ptr = "0x0000000000770000",
            Fields = s_types.Select((t, i) =>
            {
                WalkedField v = W($"[{i}]", t, 8, ptr: "0x0000000500000004", valueType: true);
                v.Index = i;
                return v;
            }).ToList(),
        });
        FakeLive live = World(ptr).Root(ptr, fields.ToArray())
            .Object("0x0000000000660000", W("only", "Game.Odd", 0x10, value: "1"));
        foreach (ExportOptions o in OptionSets(ptr))
            AssertRecordsAreReadable(await Live(live, o));
    }

    [Theory]
    [InlineData(8, "8 Bytes")]
    [InlineData(4, "4 Bytes")]
    public async Task Live_NullReference_IsAPointerWideHexRecord(int ptr, string vartype)
    {
        FakeLive live = new FakeLive().Root(ptr, W("weapon", "Game.Weapon", 0x20, ptr: Null));
        XElement weapon = Entry(await Live(live, ExportOptions.Defaults), "weapon");
        Assert.Equal(vartype, (string?)weapon.Element("VariableType"));
        Assert.Equal("1", (string?)weapon.Element("ShowAsHex"));
    }

    // ---- No leaf is wider than its field ---------------------------------

    private static FakeLive Structs(int ptr)
    {
        int h = 2 * ptr;
        return new FakeLive()
            .Class("Game", "One", "ValueType", F("a", "System.Byte", h))
            .Class("Game", "Three", "ValueType", F("a", "System.Byte", h), F("b", "System.Byte", h + 1), F("c", "System.Byte", h + 2))
            .Class("Game", "Four", "ValueType", F("a", "System.Int32", h))
            .Class("Game", "Twelve", "ValueType", F("a", "System.Int32", h), F("b", "System.Int32", h + 4), F("c", "System.Int32", h + 8))
            .Class("Game", "Elsewhere", "ValueType", F("a", "System.Int32", h), F("e", "Other.Enum", h + 4))
            .Class("Game", "Open`1", "ValueType", F("v", "T", 0))
            .Class("Unity.Collections", "Handle", "ValueType", F("a", "System.Int16", h))
            .Class("UnityEngine", "LayerMask", "ValueType", F("m_Mask", "System.Int32", h));
    }

    [Theory]
    [InlineData("Game.One", 1)]
    [InlineData("Game.Three", 3)]
    [InlineData("Game.Four", 4)]
    [InlineData("Game.Twelve", 12)]
    [InlineData("Game.Elsewhere", 5)]          // 4 known bytes, then a member of unknown type
    [InlineData("Game.Open<System.Int32>", 1)] // unknown layout
    [InlineData("Game.Missing", 1)]            // unresolved
    [InlineData("Unity.Collections.Handle", 2)]
    [InlineData("UnityEngine.LayerMask", 4)]
    [InlineData("System.Nullable<System.Boolean>", 2)]
    [InlineData("System.Nullable<Other.Enum>", 2)]
    [InlineData("System.Decimal", 16)]
    public async Task Live_StructLeaf_IsNotWiderThanTheStruct(string type, int width)
    {
        foreach (int ptr in new[] { 8, 4 })
        {
            foreach (bool address in new[] { true, false })
            {
                FakeLive live = Structs(ptr).Root(ptr,
                    W("s", type, 0x20, ptr: "0x0000000500000004", valueType: true, address: address));
                XElement s = Entry(await Live(live, ExportOptions.Defaults with { DrilldownDepth = 0 }), "s :");
                Assert.Null(s.Element("Offsets"));
                Assert.Equal(width, Width(s));
            }
        }
    }

    // Pack = 1, 5 bytes: only the runtime can say that no padding follows.
    private static FakeLive Packed(int? valueSize = null)
    {
        FakeLive live = new FakeLive().Class("Game", "Packed", "ValueType",
            F("a", "System.Int32", 0x10), F("b", "System.Byte", 0x14));
        if (valueSize is not null) live.ClassInfo("Game", "Packed").ValueSize = valueSize;
        return live;
    }

    [Fact]
    public async Task APackedStruct_HasNoTrailingPadding_WhereverItIs()
    {
        FakeLive live = Packed().Root(8,
            W("p", "Game.Packed", 0x20, valueType: true), W("next", "System.Byte", 0x25, value: "1", valueType: true),
            W("last", "Game.Packed", 0x28, valueType: true));
        XDocument xml = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 0 });
        Assert.Equal(5, Width(Entry(xml, "p :")));
        Assert.Equal(5, Width(Entry(xml, "last")));

        // The last field of a class: a derived class's first field may follow at +5.
        var hero = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Hero", Fields = new List<FieldEntry> { F("last", "Game.Packed", 0x20) },
        };
        ExportOptions o = ExportOptions.Defaults with { DrilldownDepth = 0 };
        Assert.Equal(5, Width(Entry(await Template(hero, Packed(), o), "last")));
        string csx = await CsxExporter.RenderAsync(hero, null, "Assembly-CSharp", o, Packed(), TestContext.Current.CancellationToken);
        Assert.Contains("Bytesize=\"5\"", csx);

        FakeLive fill = Packed()
            .Class("Game", "Unit", "Object", F("last", "Game.Packed", 0x10))
            .Root(8, W("arr", "Game.Unit[]", 0x20, ptr: "0x0000000000500000"))
            .Array("0x0000000000500000", NullSlot());
        Assert.Equal(5, Width(Entry(await Live(fill, ExportOptions.Defaults with { DrilldownDepth = 2, FillEmptyArraySlots = true }), "last")));
    }

    private static WalkArrayResult NullSlot() => new()
    {
        Length = 1, Count = 1, IsPointer = true, ElementSize = 8, ElementClassName = "Unit",
        DataAddress = "0x0000000000500020",
        Elements = new List<WalkedArrayElement> { new() { Index = 0, Address = "0x0000000000500020", Ptr = Null } },
    };

    [Fact]
    public async Task TheRuntimesSize_IsTaken_FromTheClassOrTheField()
    {
        ExportOptions o = ExportOptions.Defaults with { DrilldownDepth = 0 };
        WalkedField byField = W("f", "Game.Missing", 0x20, valueType: true);
        byField.ValueSize = 3;
        WalkedField generic = W("g", "Game.Open<System.Int32>", 0x24, valueType: true);
        generic.ValueSize = 16;
        FakeLive live = Packed(8).Class("Game", "Open`1", "ValueType", F("v", "T", 0))
            .Root(8, byField, generic, W("c", "Game.Packed", 0x40, valueType: true));
        XDocument xml = await Live(live, o);
        Assert.Equal(3, Width(Entry(xml, "f :")));
        Assert.Equal(16, Width(Entry(xml, "g :")));
        Assert.Equal(8, Width(Entry(xml, "c :")));   // the padding is certain now

        var hero = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Hero",
            Fields = new List<FieldEntry>
            {
                new() { Name = "key", Type = "UnityEngine.KeyCode", Offset = 0x20, IsEnum = true, IsValueType = true, UnderlyingType = "System.Int16", ValueSize = 2 },
                new() { Name = "odd", Type = "UnityEngine.Odd", Offset = 0x22, IsEnum = true, IsValueType = true, ValueSize = 1 },
                new() { Name = "val", Type = "UnityEngine.Handle", Offset = 0x28, IsValueType = true, ValueSize = 24 },
                new() { Name = "end", Type = "Game.Missing", Offset = 0x40, IsValueType = true, ValueSize = 5 },
            },
        };
        xml = await Template(hero, lookup: null, o);
        Assert.Equal(2, Width(Entry(xml, "key")));
        Assert.Equal("1", (string?)Entry(xml, "key").Element("ShowAsSigned"));
        Assert.Equal(1, Width(Entry(xml, "odd")));
        Assert.Equal(24, Width(Entry(xml, "val")));
        Assert.Equal(5, Width(Entry(xml, "end")));
        Assert.Empty(xml.Descendants("Offsets"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task Live_AGuessedWidth_StopsAtTheNextField(int ptr)
    {
        FakeLive live = new FakeLive().Root(ptr,
            W("r", "Other.Thing", 0x20, ptr: Null), W("b", "System.Byte", 0x22, value: "1", valueType: true),
            W("free", "Other.Thing", 0x28, ptr: Null));
        XDocument xml = await Live(live, ExportOptions.Defaults with { PointerSize = ptr });
        Assert.Equal(2, Width(Entry(xml, "r :")));
        Assert.Equal(ptr, Width(Entry(xml, "free")));
    }

    [Fact]
    public async Task Room_SpansTheInheritanceChain()
    {
        var parent = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Base", Fields = new List<FieldEntry> { F("what", "UnityEngine.Unknown", 0x20) },
        };
        var self = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Hero", Fields = new List<FieldEntry> { F("own", "System.Int32", 0x24) },
        };
        ExportOptions o = ExportOptions.Defaults with { DrilldownDepth = 0 };
        CancellationToken ct = TestContext.Current.CancellationToken;
        XDocument xml = XDocument.Parse(await CeXmlExporter.RenderAsync(
            "X", self, new[] { parent }, "Assembly-CSharp", o, null, ct));
        Assert.Equal(4, Width(Entry(xml, "what")));
        Assert.Contains("Bytesize=\"4\"", (await CsxExporter.RenderAsync(self, new[] { parent }, null, o, new FakeLive(), ct))
            .Split('\n').Single(l => l.Contains("what")));

        // Copy of selected fields: across levels, and with the chain the caller knows.
        FieldEntry what = parent.Fields[0], own = self.Fields[0];
        Assert.Equal(4, Width(Entry(XDocument.Parse(await CeXmlExporter.RenderFieldsAsync(
            "0x1000", new[] { what, own }, parent, null, o, null, ct)), "what")));
        Assert.Equal(4, Width(Entry(XDocument.Parse(await CeXmlExporter.RenderFieldAsync(
            "0x1000", what, parent, null, o, null, ct, new[] { what, own })), "what")));

        FakeLive fill = new FakeLive()
            .Class("Game", "Base", "Object", F("what", "UnityEngine.Unknown", 0x10))
            .Class("Game", "Unit", "Object", F("own", "System.Int32", 0x14))
            .Root(8, W("arr", "Game.Unit[]", 0x20, ptr: "0x0000000000500000"))
            .Array("0x0000000000500000", NullSlot());
        fill.ClassInfo("Game", "Unit").Parent = new ClassRef { Namespace = "Game", Name = "Base" };
        Assert.Equal(4, Width(Entry(await Live(fill, ExportOptions.Defaults with { DrilldownDepth = 2, FillEmptyArraySlots = true }), "what")));
    }

    [Fact]
    public async Task AnOverlappingMember_DoesNotShrinkAStructOfKnownSize()
    {
        var union = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Union",
            Fields = new List<FieldEntry>
            {
                F("whole", "Game.Twelve", 0x20), F("inner", "System.Byte", 0x21), F("low", "System.Int32", 0x20),
            },
        };
        ExportOptions o = ExportOptions.Defaults with { DrilldownDepth = 0 };
        Assert.Equal(12, Width(Entry(await Template(union, Structs(8), o), "whole")));
        Assert.Contains("Bytesize=\"12\"", (await CsxExporter.RenderAsync(
            union, null, null, o, Structs(8), TestContext.Current.CancellationToken)).Split('\n').Single(l => l.Contains("whole")));
    }

    private static WalkedField Enum(string name, string type, int offset, int? valueSize = null)
    {
        WalkedField f = W(name, type, offset, value: "1", valueType: true);
        f.IsEnum = true;
        f.ValueSize = valueSize;
        return f;
    }

    [Fact]
    public async Task Live_EnumOfUnknownUnderlyingType_UsesItsSize_ThenItsRoom_ThenOneByte()
    {
        FakeLive live = new FakeLive()
            .Class("System", "DayOfWeek", "Enum", F("value__", "System.Int32", 0x10))
            .Class("Game", "Outer/Mid/Inner", "Enum", F("value__", "System.Int16", 0x10))
            .Root(8, Enum("sized", "Other.A", 0x20, 2), Enum("room2", "Other.B", 0x22), Enum("room8", "Other.C", 0x24),
                     Enum("bcl", "System.DayOfWeek", 0x2C), Enum("nested", "Game.Outer.Mid.Inner", 0x30), Enum("last", "Other.D", 0x34));
        XDocument xml = await Live(live, ExportOptions.Defaults);
        Assert.Equal(2, Width(Entry(xml, "sized")));
        Assert.Equal(2, Width(Entry(xml, "room2")));
        Assert.Equal(4, Width(Entry(xml, "room8")));   // the C# default, inside its room
        Assert.Equal(4, Width(Entry(xml, "bcl")));
        Assert.Equal(2, Width(Entry(xml, "nested")));
        Assert.Equal(1, Width(Entry(xml, "last")));
    }

    [Fact]
    public async Task Live_FlattenedAndCollapsedEnums_FollowTheSameRule()
    {
        const string obj = "0x0000000000660000";
        FakeLive live = new FakeLive()
            .Class("System", "DayOfWeek", "Enum", F("value__", "System.Int64", 0x10))
            .Root(8, W("s", "Game.S", 0x20, valueType: true), W("p", "Game.Box", 0x40, ptr: obj))
            .Object($"0x{0xB920:X16}", Enum("a", "Other.A", 0), Enum("b", "System.DayOfWeek", 8), Enum("c", "Other.C", 16))
            .Object(obj, Enum("e", "Other.A", 0x10));
        XDocument xml = await Live(live, ExportOptions.Defaults with { FlattenValueStructs = true, CollapseLeafPointers = true });
        Assert.Equal(4, Width(Entry(xml, "s ▸ a")));
        Assert.Equal(8, Width(Entry(xml, "s ▸ b")));
        Assert.Equal(1, Width(Entry(xml, "s ▸ c")));
        Assert.Equal(1, Width(Entry(xml, "p ▸ e")));
    }

    [Fact]
    public async Task Live_Color32AtTheDepthCap_IsFourByteComponents()
    {
        FakeLive live = new FakeLive().Root(8, W("tint", "UnityEngine.Color32", 0x20, valueType: true));
        XElement tint = Entry(await Live(live, ExportOptions.Defaults with { DrilldownDepth = 0 }), "tint");
        Assert.Equal(new[] { "Byte", "Byte", "Byte", "Byte" },
                     tint.Descendants("VariableType").Select(v => v.Value));
    }

    [Fact]
    public async Task Live_EngineInternalAndOpaqueStructs_KeepTheirSizeAtAnyDepth()
    {
        FakeLive live = Structs(8).Root(8,
            W("handle", "Unity.Collections.Handle", 0x20, valueType: true),
            W("mask", "UnityEngine.LayerMask", 0x24, valueType: true),
            W("raw", "Unity.Entities.SystemState*", 0x28, valueType: true));
        XDocument xml = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 5 });
        Assert.Equal(2, Width(Entry(xml, "handle")));
        Assert.Equal(4, Width(Entry(xml, "mask")));
        Assert.Equal(8, Width(Entry(xml, "raw")));
    }

    [Fact]
    public async Task Live_DictionaryStructValue_KeepsItsSize()
    {
        WalkedField pair = W("[1]", "Game.Three", 8, ptr: "0x0000000500000004", valueType: true);
        pair.Index = 0;
        FakeLive live = Structs(8).Root(8, new WalkedField
        {
            Name = "d", Type = "System.Collections.Generic.Dictionary<System.Int32,Game.Three>", Offset = 0x20,
            Ptr = "0x0000000000770000", Dict = true, DictCount = 1, DictEntriesOffset = 0x18,
            DictDataOffset = 0x20, DictStride = 0x10, Fields = new List<WalkedField> { pair },
        });
        Assert.Equal(3, Width(Entry(await Live(live, ExportOptions.Defaults), "[1]")));
    }

    [Fact]
    public async Task Live_FlattenedMemberOfUnknownType_IsOneByte()
    {
        const string obj = "0x0000000000660000";
        FakeLive live = new FakeLive()
            .Root(8, W("s", "Game.S", 0x20, valueType: true), W("p", "Game.Box", 0x30, ptr: obj))
            .Object($"0x{0xB920:X16}", W("odd", "Game.Odd", 0x4, value: "1"))
            .Object(obj, W("odd", "Game.Odd", 0x10, value: "1"));
        XDocument xml = await Live(live, ExportOptions.Defaults with { FlattenValueStructs = true, CollapseLeafPointers = true });
        Assert.Equal(1, Width(Entry(xml, "s ▸ odd")));
        Assert.Equal(1, Width(Entry(xml, "p ▸ odd")));
        Assert.Equal("10", (string?)Entry(xml, "p ▸ odd").Element("Offsets")!.Element("Offset"));
    }

    [Fact]
    public async Task Live_StructArrayWithoutAStride_AddressesNoSlot()
    {
        // walkArray could not resolve the element class and reports struct data as pointers.
        FakeLive live = Structs(8)
            .Root(8, W("arr", "Game.Open<System.Int32>[]", 0x20, ptr: "0x0000000000500000"))
            .Array("0x0000000000500000", new WalkArrayResult
            {
                Length = 1, Count = 1, IsPointer = true, ElementSize = 8, DataAddress = "0x0000000000500020",
                Elements = new List<WalkedArrayElement> { new() { Index = 0, Address = "0x0000000000500020", Ptr = "0x0000000500000004" } },
            });
        XDocument xml = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 3 });
        // The length record reads the array header, not a slot.
        Assert.DoesNotContain(Entry(xml, "arr").Element("CheatEntries")!.Elements(),
                              e => !((string?)e.Element("Description") ?? "").StartsWith("\"length"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task Template_Leaf_StopsAtTheNextField(int ptr)
    {
        int h = 2 * ptr;
        FakeLive lookup = Structs(ptr)
            // Pack = 1: the sequential layout would pad it to 8 bytes.
            .Class("Game", "Packed", "ValueType", F("a", "System.Int32", h), F("b", "System.Byte", h + 4));
        var hero = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Hero",
            Fields = new List<FieldEntry>
            {
                F("packed", "Game.Packed", 0x20), F("after", "System.Byte", 0x25),
                F("engine", "UnityEngine.Unknown", 0x26), F("enumish", "Game.Missing", 0x28), F("end", "System.Byte", 0x2A),
                F("open", "Game.Open<System.Int32>", 0x2C), F("last", "Game.Missing", 0x30),
            },
        };
        ExportOptions o = ExportOptions.Defaults with { PointerSize = ptr, DrilldownDepth = 0 };
        XDocument xml = await Template(hero, lookup, o);
        Assert.Equal(5, Width(Entry(xml, "packed")));
        Assert.Equal(2, Width(Entry(xml, "engine")));
        Assert.Equal(2, Width(Entry(xml, "enumish")));
        Assert.Equal(1, Width(Entry(xml, "open")));
        Assert.NotNull(Entry(xml, "last").Element("Offsets"));   // room for a pointer

        string one = await CeXmlExporter.RenderFieldAsync("0x1000", hero.Fields![2], hero, "Assembly-CSharp", o, lookup,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, Width(Entry(XDocument.Parse(one), "engine")));

        XDocument csx = XDocument.Parse(await CsxExporter.RenderAsync(hero, null, "Assembly-CSharp", o, lookup,
            TestContext.Current.CancellationToken));
        int Size(string name) => (int)csx.Descendants("Element")
            .First(e => ((string)e.Attribute("Description")!).StartsWith(name + " :")).Attribute("Bytesize")!;
        Assert.Equal(5, Size("packed"));
        Assert.Equal(2, Size("engine"));
        Assert.Equal(2, Size("enumish"));
        Assert.Equal(1, Size("open"));
        Assert.Equal(ptr, Size("last"));
    }

    [Fact]
    public async Task MetadataFill_Leaf_IsNotWiderThanItsField()
    {
        FakeLive live = Structs(8)
            .Class("Game", "Unit", "Object",
                F("open", "Game.Open<System.Int32>", 0x10), F("engine", "UnityEngine.Unknown", 0x14),
                F("three", "Game.Three", 0x18), F("tr", "UnityEngine.Transform", 0x20))
            .Class("UnityEngine", "Transform", "Object", F("x", "System.Int32", 0x10))
            .Root(8, W("arr", "Game.Unit[]", 0x20, ptr: "0x0000000000500000"))
            .Array("0x0000000000500000", new WalkArrayResult
            {
                Length = 1, Count = 1, IsPointer = true, ElementSize = 8, ElementClassName = "Unit",
                DataAddress = "0x0000000000500020",
                Elements = new List<WalkedArrayElement> { new() { Index = 0, Address = "0x0000000000500020", Ptr = Null } },
            });
        XDocument xml = await Live(live, ExportOptions.Defaults with { DrilldownDepth = 2, FillEmptyArraySlots = true });
        Assert.Equal(1, Width(Entry(xml, "open")));
        Assert.Equal(4, Width(Entry(xml, "engine")));
        Assert.Equal(3, Width(Entry(xml, "three")));
        Assert.Equal(8, Width(Entry(xml, "tr")));
    }

    // ---- Strings ---------------------------------------------------------

    private static WalkedField Str(int? length, string? text = "x")
        => new()
        {
            Name = "name", Type = "System.String", Offset = 0x18, Address = "0x000000000000B918",
            Ptr = "0x0000000000A00000", String = text, StringLength = length,
        };

    private static async Task<XElement> StringRecord(WalkedField f, ExportOptions options)
        => (await Live(new FakeLive().Root(8, f), options)).Descendants("CheatEntry")
            .Single(e => (string?)e.Element("VariableType") == "String");

    [Theory]
    [InlineData(0, 0, 1)]           // 0 would make CE read nothing
    [InlineData(5, 0, 5)]           // characters: CE doubles it and adds the terminator
    [InlineData(5, 32, 32)]
    [InlineData(40, 32, 40)]
    [InlineData(65536, 0, 65536)]
    [InlineData(65537, 0, 64)]      // not a length the DLL decodes
    [InlineData(int.MaxValue, 0, 64)]
    [InlineData(-1, 0, 64)]
    [InlineData(null, 0, 64)]
    public async Task StringLength_IsInCharacters(int? decoded, int min, int expected)
    {
        XElement rec = await StringRecord(Str(decoded), ExportOptions.Defaults with
        {
            EnforceMinStringLength = min > 0, MinStringLength = min,
        });
        Assert.Equal(expected, (int)rec.Element("Length")!);
        Assert.Equal("1", (string?)rec.Element("Unicode"));
    }

    private static void AssertReadOnly(XElement rec, bool readOnly)
    {
        XElement? list = rec.Element("DropDownList");
        if (!readOnly) { Assert.Null(list); return; }
        Assert.NotNull(list);
        Assert.Equal("1", (string?)list.Attribute("ReadOnly"));
        Assert.Null(list.Attribute("DisplayValueAsItem"));   // the value column shows the live string
        Assert.StartsWith("*:", list.Value);                 // CE drops a trailing wildcard: nothing to pick
        Assert.DoesNotContain("\n", list.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StringRecords_AreReadOnlyUnlessAskedFor(bool editable)
    {
        ExportOptions o = ExportOptions.Defaults with { EditableStringRecords = editable, ArrayLimit = 2 };
        AssertReadOnly(await StringRecord(Str(5), o), !editable);

        var hero = new GetClassInfoResult
        {
            Namespace = "Game", Name = "Hero",
            Fields = new List<FieldEntry> { F("name", "System.String", 0x18), F("tags", "System.String[]", 0x20) },
        };
        List<XElement> records = (await Template(hero, null, o)).Descendants("CheatEntry")
            .Where(e => (string?)e.Element("VariableType") == "String").ToList();
        Assert.Equal(3, records.Count);
        Assert.All(records, r => AssertReadOnly(r, !editable));
    }
}
