// CeXmlExporterPadAndDictSlotTests.cs — the two opt-ins that make a live CE table fit another
// save: array slots written past the walked ones, and dictionary entries named by slot.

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

public class CeXmlExporterPadAndDictSlotTests
{
    private const string Base = "0x000000000000B900";
    private const string ArrayObj = "0x0000000000500000";

    private sealed class FakeLive : ILiveExportSource
    {
        public Dictionary<string, WalkInstanceResult> Instances { get; } = new();
        public WalkArrayResult Array { get; set; } = new() { Error = "no array" };
        public Dictionary<string, GetClassInfoResult> Classes { get; } = new();
        public List<int?> Limits { get; } = new();
        public Dictionary<string, string> Memory { get; } = new();

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult(Classes.TryGetValue($"{ns}.{n}", out GetClassInfoResult? c) ? c : null);
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(Memory.TryGetValue(Norm(address), out string? hex)
                ? new ReadMemoryResult { Hex = hex }
                : new ReadMemoryResult { Error = "unmapped" });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? limit, int? elementSize,
            string? ea, string? en, string? em, CancellationToken ct = default)
        {
            Limits.Add(limit);
            return Task.FromResult(Array);
        }
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
            => Task.FromResult(Instances.TryGetValue(Norm(a), out WalkInstanceResult? r) ? r : new WalkInstanceResult());
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
            => Task.FromResult(Instances.TryGetValue(Norm(a), out WalkInstanceResult? r) ? r : new WalkInstanceResult());

        private static string Norm(string a)
            => "0x" + ulong.Parse(a.Substring(2), System.Globalization.NumberStyles.HexNumber,
                                  System.Globalization.CultureInfo.InvariantCulture)
                          .ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static JsonElement Json(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static readonly ExportOptions Live = ExportOptions.Defaults with
    {
        LiveData = true, PointerSize = 8, DrilldownDepth = 2, ArrayLimit = 16,
    };

    private static async Task<XDocument> Render(FakeLive live, ExportOptions options)
        => XDocument.Parse(await CeXmlExporter.RenderAsync(
            Base, new GetClassInfoResult { Namespace = "Game", Name = "Hero" }, ancestors: null,
            "Assembly-CSharp", options, live, TestContext.Current.CancellationToken));

    private static List<XElement> Slots(XDocument doc)
        => doc.Descendants("CheatEntry")
              .Where(e => ((string?)e.Element("Description") ?? "").StartsWith("\"["))
              .ToList();

    private static string Addr(XElement e) => (string?)e.Element("Address") ?? "";

    // ---- Array padding ----------------------------------------------------

    // A NamedData[] of 4 slots: 0 and 1 hold items, 2 and 3 are null.
    private static FakeLive Items()
    {
        const string i0 = "0x0000000000600000", i1 = "0x0000000000600100";
        var live = new FakeLive();
        live.Instances[Base] = new WalkInstanceResult
        {
            Fields = new List<WalkedField>
            {
                new() { Name = "items", Type = "Game.NamedData[]", Offset = 0x18,
                        Address = "0x000000000000B918", Ptr = ArrayObj },
            },
        };
        live.Array = new WalkArrayResult
        {
            Length = 4, Count = 4, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000500020", ElementClassName = "NamedData",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Ptr = i0 },
                new() { Index = 1, Ptr = i1 },
                new() { Index = 2, Ptr = "0x0000000000000000" },
                new() { Index = 3, Ptr = "0x0000000000000000" },
            },
        };
        foreach (string p in new[] { i0, i1 })
            live.Instances[p] = new WalkInstanceResult
            {
                Namespace = "Game", Name = "NamedData",
                Fields = new List<WalkedField>
                {
                    new() { Name = "count", Type = "System.Int32", Offset = 0x10, Value = Json("3") },
                },
            };
        live.Classes["Game.NamedData"] = new GetClassInfoResult
        {
            Namespace = "Game", Name = "NamedData",
            Fields = new List<FieldEntry> { new() { Name = "count", Type = "System.Int32", Offset = 0x10 } },
            Parent = new ClassRef { Namespace = "System", Name = "Object" },
        };
        return live;
    }

    [Fact]
    public async Task Pad_WritesEverySlotUpToTheMinimum_WithTheElementLayout()
    {
        FakeLive live = Items();
        XDocument doc = await Render(live, Live with { PadArraySlots = true, PadArrayMinSlots = 6 });

        List<XElement> slots = Slots(doc);
        Assert.Equal(6, slots.Count);
        Assert.Equal(6, doc.Descendants("Description").Count(d => d.Value.StartsWith("\"count")));
        // Slot 5 sits at the data start + 5 pointers, and dereferences like the walked ones.
        Assert.Equal("+48", Addr(slots[5]));
        Assert.Equal("0", (string?)slots[5].Element("Offsets")?.Element("Offset"));
        Assert.Contains("padded to 6", doc.ToString());
        // The walk is asked for as many elements as the padding writes.
        Assert.Equal(16, live.Limits.Single());
    }

    [Fact]
    public async Task Pad_ArrayLongerThanTheMinimum_WritesTheWholeArray()
    {
        XDocument doc = await Render(Items(), Live with { PadArraySlots = true, PadArrayMinSlots = 2 });
        Assert.Equal(4, Slots(doc).Count);
        Assert.Equal(4, doc.Descendants("Description").Count(d => d.Value.StartsWith("\"count")));
    }

    [Fact]
    public async Task Pad_AsksTheWalkForTheMinimum_WhenItIsAboveTheArrayLimit()
    {
        FakeLive live = Items();
        await Render(live, Live with { ArrayLimit = 2, PadArraySlots = true, PadArrayMinSlots = 300 });
        Assert.Equal(300, live.Limits.Single());
    }

    [Fact]
    public async Task Pad_Off_LeavesNullSlotsBare_AndWritesNothingPastTheWalk()
    {
        XDocument doc = await Render(Items(), Live);
        Assert.Equal(4, Slots(doc).Count);
        Assert.Equal(2, doc.Descendants("Description").Count(d => d.Value.StartsWith("\"count")));
        Assert.DoesNotContain("padded", doc.ToString());
    }

    [Fact]
    public async Task Pad_ScalarArray_WritesTypedValuesAtTheStride()
    {
        var live = new FakeLive();
        live.Instances[Base] = new WalkInstanceResult
        {
            Fields = new List<WalkedField>
            {
                new() { Name = "counts", Type = "System.Int32[]", Offset = 0x18,
                        Address = "0x000000000000B918", Ptr = ArrayObj },
            },
        };
        live.Array = new WalkArrayResult
        {
            Length = 2, Count = 2, IsPointer = false, ElementSize = 4,
            DataAddress = "0x0000000000500020",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Address = "0x0000000000500020", Value = Json("1") },
                new() { Index = 1, Address = "0x0000000000500024", Value = Json("2") },
            },
        };
        XDocument doc = await Render(live, Live with { PadArraySlots = true, PadArrayMinSlots = 5 });

        List<XElement> slots = Slots(doc);
        Assert.Equal(5, slots.Count);
        Assert.Equal("+30", Addr(slots[4]));   // 0x20 + 4 * 4
        Assert.All(slots, s => Assert.Equal("4 Bytes", (string?)s.Element("VariableType")));
    }

    [Fact]
    public async Task Pad_ReportsNoArrayAsCut()
    {
        FakeLive live = Items();
        live.Array.Length = 40;
        var report = new ExportReport();
        await CeXmlExporter.RenderAsync(
            Base, new GetClassInfoResult { Namespace = "Game", Name = "Hero" }, ancestors: null,
            "Assembly-CSharp", Live with { PadArraySlots = true, PadArrayMinSlots = 8 }, live,
            TestContext.Current.CancellationToken, report: report);
        Assert.Equal(0, report.ArraysCut);
        Assert.Equal(0, report.ListsCut);
    }

    [Theory]
    [InlineData(46UL, 128)]
    [InlineData(2UL, 4)]
    [InlineData(16UL, 32)]
    [InlineData(17UL, 64)]
    [InlineData(1UL, 2)]
    [InlineData(0UL, 2)]
    [InlineData(255UL, 512)]
    [InlineData(256UL, 512)]
    [InlineData(257UL, 512)]
    [InlineData(100000UL, 512)]
    public void PadToPowerOfTwo_DoublesThePowerOfTwoThatHoldsTheItems(ulong items, int padTo)
    {
        var o = ExportOptions.Defaults with { ArrayLimit = 16, PadArraySlots = true, PadToPowerOfTwo = true };
        Assert.Equal(padTo, o.PadSlotsFor(length: 4096, used: items));
        Assert.Equal(padTo, o.PadSlotsFor(items));
        // The walk is not widened to a minimum that is not used.
        Assert.Equal(16, o.ArrayWalkLimit);
    }

    [Fact]
    public async Task PadToPowerOfTwo_Array_PadsFromItsLength()
    {
        FakeLive live = Items();   // a NamedData[4]
        XDocument doc = await Render(live, Live with { PadArraySlots = true, PadToPowerOfTwo = true,
                                                       PadArrayMinSlots = 100 });
        Assert.Equal(8, Slots(doc).Count);
        Assert.Equal(16, live.Limits.Single());
    }

    // A List<NamedData> holding 2 items in an array of 4.
    private static FakeLive ItemList()
    {
        const string list = "0x0000000000400000";
        FakeLive live = Items();
        live.Instances[Base] = new WalkInstanceResult
        {
            Fields = new List<WalkedField>
            {
                new() { Name = "items", Type = "System.Collections.Generic.List<Game.NamedData>", Offset = 0x18,
                        Address = "0x000000000000B918", Ptr = list },
            },
        };
        live.Memory["0x0000000000400010"] = "0000500000000000";   // _items
        live.Memory["0x0000000000400018"] = "02000000";           // _size
        return live;
    }

    [Fact]
    public async Task PadToPowerOfTwo_List_PadsFromItsCount_AndKeepsItsWholeArray()
    {
        XDocument doc = await Render(ItemList(), Live with { PadArraySlots = true, PadToPowerOfTwo = true });
        Assert.Equal(4, Slots(doc).Count);          // 2 items → 4, the array's 4 slots all written
        XDocument fixedMin = await Render(ItemList(), Live with { PadArraySlots = true, PadArrayMinSlots = 6 });
        Assert.Equal(6, Slots(fixedMin).Count);
    }

    [Theory]
    [InlineData(false, 3, 4)]   // 2 pairs in slots 0 and 1
    [InlineData(false, 37, 4)]  // the same 2 pairs after the dictionary grew
    [InlineData(true, 17, 8)]   // pairs in slots 0 and 2: 3 slots used
    public async Task PadToPowerOfTwo_Dictionary_PadsFromItsUsedSlots(bool gap, int capacity, int expected)
    {
        FakeLive live = gap ? DictWithGap(capacity) : Dict(keyOffsets: true);
        live.Instances[Base].Fields![0].DictCapacity = capacity;
        XDocument doc = await Render(live, Live with { DictSlotLabels = true, PadArraySlots = true,
                                                       PadToPowerOfTwo = true, PadArrayMinSlots = 100 });
        Assert.Equal(expected, Slots(doc).Count);
    }

    [Theory]
    [InlineData(false, 16, 128, 0UL, 16, 0)]
    [InlineData(true, 16, 128, 64UL, 128, 128)]
    [InlineData(true, 16, 32, 64UL, 32, 64)]
    [InlineData(true, 200, 32, 64UL, 200, 64)]
    [InlineData(true, 16, 9000, 9000UL, 4096, 4096)]
    [InlineData(true, 0, 128, 64UL, 0, 0)]
    public void PadCounts(bool pad, int limit, int min, ulong length, int walk, int padTo)
    {
        var o = ExportOptions.Defaults with { ArrayLimit = limit, PadArraySlots = pad, PadArrayMinSlots = min };
        Assert.Equal(walk, o.ArrayWalkLimit);
        Assert.Equal(padTo, o.PadSlotsFor(length));
        Assert.Equal(pad || o.FillEmptyArraySlots, o.FillsArraySlots);
    }

    // ---- Dictionary slot labels --------------------------------------------

    // Dictionary<string,int>: Entry = hashCode 0, next 4, key 8, value 0x10; stride 0x18.
    private static FakeLive Dict(bool keyOffsets)
    {
        var live = new FakeLive();
        live.Instances[Base] = new WalkInstanceResult
        {
            Fields = new List<WalkedField>
            {
                new()
                {
                    Name = "RuntimeData",
                    Type = "System.Collections.Generic.Dictionary<System.String,System.Int32>",
                    Offset = 0xE8, Address = "0x000000000000B9E8",
                    Dict = true, DictCount = 2, DictEntriesOffset = 0x10, DictDataOffset = 0x20, DictStride = 0x18,
                    Fields = new List<WalkedField>
                    {
                        new() { Name = "[Rosary Magnet]", Type = "System.Int32", Offset = 0x10, Index = 0,
                                Value = Json("1"), DictKey = "Rosary Magnet",
                                KeyOffset = keyOffsets ? 8 : null, KeyType = keyOffsets ? "System.String" : null },
                        new() { Name = "[Bone Necklace]", Type = "System.Int32", Offset = 0x10, Index = 1,
                                Value = Json("2"), DictKey = "Bone Necklace",
                                KeyOffset = keyOffsets ? 8 : null, KeyType = keyOffsets ? "System.String" : null },
                    },
                },
            },
        };
        return live;
    }

    [Fact]
    public async Task DictSlots_NameEntriesBySlot_WithAKeyRecordAndAValue()
    {
        XDocument doc = await Render(Dict(keyOffsets: true), Live with { DictSlotLabels = true });
        string xml = doc.ToString();
        Assert.DoesNotContain("Rosary Magnet", xml);
        Assert.DoesNotContain("Bone Necklace", xml);

        List<XElement> slots = Slots(doc);
        Assert.Equal(new[] { "\"[0]\"", "\"[1]\"" }, slots.Select(s => s.Element("Description")!.Value));
        Assert.Equal(new[] { "+20", "+38" }, slots.Select(Addr));   // 0x20 + slot * 0x18
        Assert.All(slots, s => Assert.Null(s.Element("Offsets")));   // the Entry is inline

        XElement[] inner = slots[1].Element("CheatEntries")!.Elements("CheatEntry").ToArray();
        Assert.Equal(2, inner.Length);
        Assert.Equal("\"key\"", inner[0].Element("Description")!.Value);
        Assert.Equal("+8", Addr(inner[0]));
        // The key reads as many characters as the longest key seen.
        Assert.Equal("13", inner[0].Descendants("Length").Single().Value);
        Assert.StartsWith("\"value", inner[1].Element("Description")!.Value);
        Assert.Equal("+10", Addr(inner[1]));
        Assert.Equal("4 Bytes", (string?)inner[1].Element("VariableType"));
    }

    [Fact]
    public async Task DictSlots_WithoutKeyOffsets_KeepTheSlotsAndTheValues()
    {
        XDocument doc = await Render(Dict(keyOffsets: false), Live with { DictSlotLabels = true });
        List<XElement> slots = Slots(doc);
        Assert.Equal(2, slots.Count);
        XElement[] inner = slots[0].Element("CheatEntries")!.Elements("CheatEntry").ToArray();
        Assert.Single(inner);
        Assert.StartsWith("\"value", inner[0].Element("Description")!.Value);
    }

    // Dictionary<Game.CellKey,int> with the key at +8. Whether CellKey is a struct or a class is
    // what its metadata says; null leaves it unresolved.
    private static async Task<XElement> KeyRecord(int valueOffset, string? parent, int pointerSize = 8)
    {
        FakeLive live = Dict(keyOffsets: true);
        WalkedField dict = live.Instances[Base].Fields![0];
        dict.DictStride = valueOffset + 4;
        foreach (WalkedField pair in dict.Fields!)
        {
            pair.Offset = valueOffset;
            pair.KeyType = "Game.CellKey";
        }
        if (parent is not null)
            live.Classes["Game.CellKey"] = new GetClassInfoResult
            {
                Namespace = "Game", Name = "CellKey",
                Fields = new List<FieldEntry> { new() { Name = "x", Type = "System.Int16", Offset = 0x10 } },
                Parent = new ClassRef { Namespace = "System", Name = parent },
            };
        XDocument doc = await Render(live, Live with { DictSlotLabels = true, PointerSize = pointerSize });
        XElement key = Slots(doc)[0].Element("CheatEntries")!.Elements("CheatEntry").First();
        Assert.Equal("\"key\"", key.Element("Description")!.Value);
        Assert.Equal("+8", Addr(key));
        return key;
    }

    [Theory]
    [InlineData(0x0C, "ValueType", 8, 4)]    // two shorts
    [InlineData(0x10, "ValueType", 8, 8)]    // as wide as a pointer
    [InlineData(0x14, "ValueType", 8, 12)]
    [InlineData(0x0C, "ValueType", 4, 4)]
    [InlineData(0x0C, null, 8, 4)]           // no room for a pointer
    [InlineData(0x18, null, 8, 16)]          // more room than a pointer leaves
    public async Task DictSlots_StructKey_IsItsBytesUpToTheValue(int valueOffset, string? parent, int ptr, int length)
    {
        XElement key = await KeyRecord(valueOffset, parent, ptr);
        Assert.Equal("Array of byte", (string?)key.Element("VariableType"));
        Assert.Equal(length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     (string?)key.Element("ByteLength"));
    }

    [Theory]
    [InlineData(0x10, "Object", 8, "8 Bytes")]
    [InlineData(0x10, null, 8, "8 Bytes")]
    [InlineData(0x0C, "Object", 4, "4 Bytes")]
    [InlineData(0x10, null, 4, "4 Bytes")]   // an 8-byte value is aligned past the key
    public async Task DictSlots_ClassKey_StaysAPointer(int valueOffset, string? parent, int ptr, string vartype)
    {
        XElement key = await KeyRecord(valueOffset, parent, ptr);
        Assert.Equal(vartype, (string?)key.Element("VariableType"));
        Assert.Null(key.Element("ByteLength"));
    }

    // Pairs in slots 0 and 2 of an Entry[5]; slot 1 is free and 3, 4 are unused.
    private static FakeLive DictWithGap(int? capacity)
    {
        FakeLive live = Dict(keyOffsets: true);
        WalkedField dict = live.Instances[Base].Fields![0];
        dict.Fields![1].Index = 2;
        dict.DictCapacity = capacity;
        return live;
    }

    [Fact]
    public async Task DictSlots_Pad_WritesEverySlotUpToTheCapacity_LikeTheLastPair()
    {
        XDocument doc = await Render(DictWithGap(capacity: 5),
                                     Live with { DictSlotLabels = true, PadArraySlots = true, PadArrayMinSlots = 0,
                                                 VerboseDescription = true });
        List<XElement> slots = Slots(doc);
        Assert.Equal(new[] { "\"[0]\"", "\"[1]\"", "\"[2]\"", "\"[3]\"", "\"[4]\"" },
                     slots.Select(s => s.Element("Description")!.Value));
        Assert.Equal(new[] { "+20", "+38", "+50", "+68", "+80" }, slots.Select(Addr));
        foreach (XElement slot in slots)
        {
            XElement[] inner = slot.Element("CheatEntries")!.Elements("CheatEntry").ToArray();
            Assert.Equal(2, inner.Length);
            Assert.Equal("\"key\"", inner[0].Element("Description")!.Value);
            Assert.Equal("+8", Addr(inner[0]));
            Assert.Equal("13", inner[0].Descendants("Length").Single().Value);
            Assert.Equal("+10", Addr(inner[1]));
            Assert.Equal("4 Bytes", (string?)inner[1].Element("VariableType"));
        }
        // A slot that holds no pair now has plain names: a verbose one would describe the
        // pair it was laid out from.
        static string ValueDesc(XElement slot) =>
            slot.Element("CheatEntries")!.Elements("CheatEntry").ElementAt(1).Element("Description")!.Value;
        Assert.StartsWith("\"value :", ValueDesc(slots[2]));
        Assert.Equal("\"value\"", ValueDesc(slots[1]));
        Assert.Equal("\"value\"", ValueDesc(slots[4]));
    }

    [Theory]
    [InlineData(5, 8, 8)]      // the minimum is above the capacity
    [InlineData(null, 0, 3)]   // an older DLL: up to the last pair
    [InlineData(5, 3, 5)]      // the capacity is above the minimum
    public async Task DictSlots_Pad_SlotCount(int? capacity, int min, int expected)
    {
        XDocument doc = await Render(DictWithGap(capacity),
                                     Live with { DictSlotLabels = true, PadArraySlots = true, PadArrayMinSlots = min });
        Assert.Equal(expected, Slots(doc).Count);
    }

    [Fact]
    public async Task DictSlots_PadWithoutSlotLabels_WritesOnlyThePairs()
    {
        XDocument doc = await Render(DictWithGap(capacity: 5), Live with { PadArraySlots = true, PadArrayMinSlots = 8 });
        Assert.Equal(2, Slots(doc).Count);
    }

    // ---- Dictionary values the flatten and collapse options reshape ---------

    public enum ValueShape { Struct, PointerToScalar, PointerChain }

    // Dictionary<string, V>: V an inline struct (IsUnlocked, AmountLeft), a class holding one int,
    // or a class holding one pointer to a class of two ints.
    private static FakeLive DictOf(ValueShape shape)
    {
        FakeLive live = Dict(keyOffsets: true);
        WalkedField dict = live.Instances[Base].Fields![0];
        string[] values = { "0x0000000000700030", "0x0000000000700048" };
        for (int i = 0; i < 2; ++i)
        {
            WalkedField pair = dict.Fields![i];
            pair.Value = null;
            if (shape == ValueShape.Struct)
            {
                pair.Type = "Game.ToolState";
                pair.IsValueType = true;
                pair.Address = values[i];
                live.Instances[values[i]] = new WalkInstanceResult
                {
                    Fields = new List<WalkedField>
                    {
                        new() { Name = "IsUnlocked", Type = "System.Boolean", Offset = 0, Value = Json("true") },
                        new() { Name = "AmountLeft", Type = "System.Int32", Offset = 4, Value = Json("0") },
                    },
                };
                continue;
            }
            string obj = $"0x00000000008{i}0000";
            pair.Type = "Game.Tool";
            pair.Ptr = obj;
            if (shape == ValueShape.PointerToScalar)
            {
                live.Instances[obj] = new WalkInstanceResult
                {
                    Fields = new List<WalkedField>
                    {
                        new() { Name = "amount", Type = "System.Int32", Offset = 0x10, Value = Json("5") },
                    },
                };
                continue;
            }
            string inner = $"0x00000000009{i}0000";
            live.Instances[obj] = new WalkInstanceResult
            {
                Fields = new List<WalkedField>
                {
                    new() { Name = "inner", Type = "Game.Inner", Offset = 0x10, Ptr = inner },
                },
            };
            live.Instances[inner] = new WalkInstanceResult
            {
                Fields = new List<WalkedField>
                {
                    new() { Name = "a", Type = "System.Int32", Offset = 0x10, Value = Json("1") },
                    new() { Name = "b", Type = "System.Int32", Offset = 0x14, Value = Json("2") },
                },
            };
        }
        return live;
    }

    private static ExportOptions Reshaping(string option) => (option switch
    {
        "FlattenValueStructs"  => Live with { FlattenValueStructs = true },
        "FlattenLeafRecords"   => Live with { FlattenLeafRecords = true },
        "CollapseLeafPointers" => Live with { CollapseLeafPointers = true },
        "CollapseChain"        => Live with { CollapseChain = true },
        _ => throw new System.ArgumentException(option),
    }) with { DrilldownDepth = 6, DescShowOffset = true, VerboseDescription = false };

    [Theory]
    [InlineData(ValueShape.Struct, "FlattenValueStructs", "value ▸ IsUnlocked (+10)")]
    [InlineData(ValueShape.Struct, "FlattenLeafRecords", "value ▸ AmountLeft (+14)")]
    [InlineData(ValueShape.PointerToScalar, "CollapseLeafPointers", "value ▸ amount (+10→+10)")]
    [InlineData(ValueShape.PointerChain, "CollapseChain", "value (+10) ▸ inner (+10)")]
    public async Task DictSlots_FlattenAndCollapse_NameTheValueNotTheKey(ValueShape shape, string option,
                                                                          string label)
    {
        XDocument doc = await Render(DictOf(shape), Reshaping(option) with { DictSlotLabels = true });
        string xml = doc.ToString();
        Assert.DoesNotContain("Rosary Magnet", xml);
        Assert.DoesNotContain("Bone Necklace", xml);
        List<XElement> slots = Slots(doc);
        Assert.Equal(2, slots.Count);
        foreach (XElement slot in slots)
            Assert.Contains($"\"{label}\"", slot.Descendants("Description").Select(d => d.Value));
    }

    [Theory]
    [InlineData(ValueShape.Struct, "FlattenValueStructs", "[Rosary Magnet] ▸ IsUnlocked (+10)")]
    [InlineData(ValueShape.PointerToScalar, "CollapseLeafPointers", "[Rosary Magnet] ▸ amount (+10→+10)")]
    [InlineData(ValueShape.PointerChain, "CollapseChain", "[Rosary Magnet] (+10) ▸ inner (+10)")]
    public async Task DictKeys_FlattenAndCollapse_StillNameTheKey(ValueShape shape, string option, string label)
    {
        XDocument doc = await Render(DictOf(shape), Reshaping(option));
        Assert.Contains($"\"{label}\"", doc.Descendants("Description").Select(d => d.Value));
    }

    // ---- Count records --------------------------------------------------

    private static XElement[] Children(XElement group)
        => group.Element("CheatEntries")!.Elements("CheatEntry").ToArray();

    private static XElement Field(XDocument doc, string startsWith)
        => doc.Descendants("CheatEntry")
              .First(e => ((string?)e.Element("Description") ?? "").StartsWith(startsWith));

    [Fact]
    public async Task CountRecords_List_HasItsSize_BesideItsArray()
    {
        XDocument doc = await Render(ItemList(), Live with { VerboseDescription = false });
        XElement[] inList = Children(Field(doc, "\"items"));
        Assert.Equal("\"_size\"", inList[0].Element("Description")!.Value);
        Assert.Equal("+18", Addr(inList[0]));          // _items at +10, then _size
        Assert.Equal("4 Bytes", (string?)inList[0].Element("VariableType"));
        Assert.Null(inList[0].Element("Offsets"));
        Assert.Equal("\"_items\"", inList[1].Element("Description")!.Value);

        XDocument off = await Render(ItemList(), Live with { VerboseDescription = false, CountRecords = false });
        Assert.DoesNotContain("_size", off.ToString());
    }

    [Theory]
    [InlineData(8, "+18", "8 Bytes")]
    [InlineData(4, "+C", "4 Bytes")]
    public async Task CountRecords_Array_HasItsLength_BeforeItsItems(int ptrSize, string at, string type)
    {
        XDocument doc = await Render(Items(), Live with { VerboseDescription = false, PointerSize = ptrSize });
        XElement[] inArray = Children(Field(doc, "\"items"));
        Assert.Equal("\"length\"", inArray[0].Element("Description")!.Value);
        Assert.Equal(at, Addr(inArray[0]));
        Assert.Equal(type, (string?)inArray[0].Element("VariableType"));
        Assert.Null(inArray[0].Element("Offsets"));
        Assert.Equal("\"[0]\"", inArray[1].Element("Description")!.Value);

        XDocument off = await Render(Items(), Live with { VerboseDescription = false, CountRecords = false });
        Assert.DoesNotContain("\"length\"", off.ToString());
    }

    // ---- Find entries ----------------------------------------------------

    private static string[] Descriptions(XElement[] entries)
        => entries.Select(e => e.Element("Description")!.Value).ToArray();

    private const string FindDesc = "\"" + CeFindScriptGenerator.Description + "\"";

    [Fact]
    public async Task FindScripts_Array_FollowsItsLength_AndPrecedesItsItems()
    {
        XDocument doc = await Render(Items(), Live with { VerboseDescription = false, FindScripts = true });
        string[] d = Descriptions(Children(Field(doc, "\"items")));
        Assert.Equal(new[] { "\"length\"", FindDesc, "\"[0]\"" }, d.Take(3));
        XElement find = Children(Field(doc, "\"items"))[1];
        Assert.Equal("Auto Assembler Script", (string?)find.Element("VariableType"));
        Assert.Equal(CeFindScriptGenerator.Build().Replace("\r\n", "\n"),
                     ((string?)find.Element("AssemblerScript"))!.Replace("\r\n", "\n"));
        Assert.Null(find.Element("Address"));
    }

    [Fact]
    public async Task FindScripts_List_FollowsItsSize_AndPrecedesItsItems()
    {
        XDocument doc = await Render(ItemList(), Live with { VerboseDescription = false, FindScripts = true });
        Assert.Equal(new[] { "\"_size\"", FindDesc, "\"_items\"" },
                     Descriptions(Children(Field(doc, "\"items"))));
    }

    [Fact]
    public async Task FindScripts_Dictionary_FollowsItsCounters_AndPrecedesItsEntries()
    {
        FakeLive live = Dict(keyOffsets: true);
        WalkedField dict = live.Instances[Base].Fields![0];
        dict.DictCountOffset = 0x40;
        dict.DictFreeCountOffset = 0x48;
        XDocument doc = await Render(live, Live with { VerboseDescription = false, FindScripts = true });
        Assert.Equal(new[] { "\"_count\"", "\"_freeCount\"", FindDesc, "\"entries\"" },
                     Descriptions(Children(Field(doc, "\"RuntimeData"))));
    }

    private static FakeLive Flat(string type, int count, bool strings = false)
    {
        var live = new FakeLive();
        live.Instances[Base] = new WalkInstanceResult
        {
            Fields = new List<WalkedField>
            {
                new() { Name = "items", Type = type, Offset = 0x18, Address = "0x000000000000B918", Ptr = ArrayObj },
            },
        };
        live.Array = new WalkArrayResult
        {
            Length = (ulong)count, Count = count, IsPointer = strings, ElementSize = strings ? 8 : 4,
            DataAddress = "0x0000000000500020", ElementClassName = strings ? "String" : "Int32",
            Elements = Enumerable.Range(0, count).Select(i => strings
                ? new WalkedArrayElement { Index = i, Address = $"0x{0x500020 + 8 * i:X16}",
                                           Ptr = $"0x{0x600000 + 0x100 * i:X16}", String = $"s{i}", StringLength = 2 }
                : new WalkedArrayElement { Index = i, Address = $"0x{0x500020 + 4 * i:X16}", Value = Json($"{i}") })
              .ToList(),
        };
        return live;
    }

    private static bool HasFind(XDocument doc) => doc.ToString().Contains(CeFindScriptGenerator.Description);

    [Theory]
    [InlineData("System.Int32[]", false, 8, 8, false)]
    [InlineData("System.Int32[]", false, 9, 8, true)]
    [InlineData("System.Int32[]", false, 3, 0, true)]
    [InlineData("System.String[]", true, 8, 8, false)]
    [InlineData("System.String[]", true, 9, 8, true)]
    public async Task FindScripts_FlatArrays_SkipWhenTheyFitOnScreen(
        string type, bool strings, int count, int skipUpTo, bool want)
    {
        XDocument doc = await Render(Flat(type, count, strings), Live with
        {
            VerboseDescription = false, FindScripts = true, FindScriptSkipFlatUpTo = skipUpTo,
        });
        Assert.Equal(want, HasFind(doc));
    }

    [Fact]
    public async Task FindScripts_FlatArray_CountsItsPaddedRows()
    {
        XDocument doc = await Render(Flat("System.Int32[]", 3), Live with
        {
            VerboseDescription = false, FindScripts = true, FindScriptSkipFlatUpTo = 8,
            PadArraySlots = true, PadArrayMinSlots = 16,
        });
        Assert.True(HasFind(doc));
    }

    [Fact]
    public async Task FindScripts_ObjectArrayAndDictionary_KeepTheirsWhenSmall()
    {
        var opts = Live with { VerboseDescription = false, FindScripts = true, FindScriptSkipFlatUpTo = 256 };
        Assert.True(HasFind(await Render(Items(), opts)));
        Assert.True(HasFind(await Render(Dict(keyOffsets: true), opts)));
    }

    [Fact]
    public async Task FindScripts_OffByDefault()
    {
        Assert.False(Live.FindScripts);
        XDocument doc = await Render(Items(), Live with { VerboseDescription = false });
        Assert.DoesNotContain(CeFindScriptGenerator.Description, doc.ToString());
    }

    [Fact]
    public async Task CountRecords_List_HasNoArrayLength()
    {
        XDocument doc = await Render(ItemList(), Live with { VerboseDescription = false });
        Assert.DoesNotContain("\"length\"", doc.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountRecords_Dictionary_HasItsCounters_BesideItsEntries(bool slots)
    {
        FakeLive live = Dict(keyOffsets: true);
        WalkedField dict = live.Instances[Base].Fields![0];
        dict.DictCountOffset = 0x40;
        dict.DictFreeCountOffset = 0x48;
        XDocument doc = await Render(live, Live with { VerboseDescription = false, DictSlotLabels = slots });
        XElement[] inDict = Children(Field(doc, "\"RuntimeData"));
        Assert.Equal(new[] { "\"_count\"", "\"_freeCount\"", "\"entries\"" },
                     inDict.Select(e => e.Element("Description")!.Value));
        Assert.Equal(new[] { "+40", "+48", "+10" }, inDict.Select(Addr));
        Assert.Equal("4 Bytes", (string?)inDict[0].Element("VariableType"));

        XDocument off = await Render(live, Live with { VerboseDescription = false, CountRecords = false });
        Assert.DoesNotContain("_count", off.ToString());
    }

    [Fact]
    public async Task CountRecords_Dictionary_FromAnOlderDll_HasNone()
    {
        XDocument doc = await Render(Dict(keyOffsets: true), Live with { VerboseDescription = false });
        Assert.DoesNotContain("_count", doc.ToString());
        Assert.DoesNotContain("_freeCount", doc.ToString());
    }

    [Fact]
    public async Task DictSlots_Off_NamesEntriesAfterTheirKeys()
    {
        XDocument doc = await Render(Dict(keyOffsets: true), Live);
        string xml = doc.ToString();
        Assert.Contains("[Rosary Magnet]", xml);
        Assert.Contains("<Address>+30</Address>", xml);   // 0x20 + 0 * 0x18 + 0x10
        Assert.DoesNotContain("\"key\"", xml);
    }
}
