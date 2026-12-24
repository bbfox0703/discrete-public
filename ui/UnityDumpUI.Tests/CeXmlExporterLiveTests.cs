// CeXmlExporterLiveTests.cs — regression coverage for the walkInstance-driven
// live CE XML export (2026-05-30 rewrite).
//
// The old live path resolved child classes by name (getClassInfo) + decoded
// field bytes with UnityTypeMap, so it couldn't drill nested classes, decode
// enums, decode strings, or drill List<T> elements. The rewrite drives the
// export off a fake ILiveExportSource here — the same walkInstance /
// walkInstanceFromHeader contract the real backend implements — and asserts:
//   * enum field → signed int leaf at the field address (NOT a pointer-deref
//     group with a bogus enum-value "address"),
//   * String field → CE <VariableType>String</VariableType> entry at the
//     inline UTF-16 buffer (strObj + 2*ptr + 4), not an 8-byte pointer group,
//   * pointer-to-class field → group rooted at the deref'd object whose
//     members come from walkInstanceFromHeader,
//   * List<String> → group with per-slot String entries.

using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class CeXmlExporterLiveTests
{
    // ---- Fake live source ------------------------------------------------

    private sealed class FakeLive : ILiveExportSource
    {
        // All maps are keyed by the NORMALISED address (0x + 16 upper-hex)
        // because the exporter queries with the X16-padded form while tests
        // set up keys in shorthand — Norm() bridges the two so a "0x20000000"
        // store matches a "0x0000000020000000" lookup.
        private readonly Dictionary<string, WalkInstanceResult> _instances = new();
        private readonly Dictionary<string, WalkArrayResult>   _arrays    = new();
        private readonly Dictionary<string, string>            _memory    = new();
        // Metadata class layouts keyed by "ns.name" — feeds GetClassInfoAsync so
        // the Feature 2 metadata fill (null slots / empty collections) resolves.
        private readonly Dictionary<string, GetClassInfoResult> _classes  = new();

        // ns/name are optional — set them when a test needs the header walk to
        // report a concrete runtime type (Feature 2 richest-subclass discovery).
        public void AddInstance(string addr, List<WalkedField> fields,
                                string? @namespace = null, string? name = null)
            => _instances[Norm(addr)] = new WalkInstanceResult
            { Fields = fields, Namespace = @namespace, Name = name };
        public void AddArray(string addr, WalkArrayResult r)           => _arrays[Norm(addr)]    = r;
        public void AddMemory(string addr, string leHex)               => _memory[Norm(addr)]    = leHex;
        public void AddClassInfo(string @namespace, string name, List<FieldEntry> fields, ClassRef? parent = null)
            => _classes[$"{@namespace}.{name}"] = new GetClassInfoResult
            { Namespace = @namespace, Name = name, Fields = fields, Parent = parent };

        internal static string Norm(string a)
        {
            string t = a.StartsWith("0x", System.StringComparison.OrdinalIgnoreCase) ? a.Substring(2) : a;
            return ulong.TryParse(t, System.Globalization.NumberStyles.HexNumber,
                                  System.Globalization.CultureInfo.InvariantCulture, out ulong v)
                ? "0x" + v.ToString("X16", System.Globalization.CultureInfo.InvariantCulture)
                : a;
        }

        public Task<GetClassInfoResult?> GetClassInfoAsync(
            string assembly, string @namespace, string name, CancellationToken ct = default)
            => Task.FromResult(_classes.TryGetValue($"{@namespace}.{name}", out GetClassInfoResult? c) ? c : null);

        public int? LastReadMemorySize { get; private set; }

        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
        {
            LastReadMemorySize = size;
            if (!_memory.TryGetValue(Norm(address), out string? hex))
                return Task.FromResult(new ReadMemoryResult { Address = address, Size = size, Error = "unmapped" });
            int wantChars = size > 0 ? size * 2 : 0;
            string slice = hex.Length > wantChars ? hex.Substring(0, wantChars) : hex;
            return Task.FromResult(new ReadMemoryResult { Address = address, Size = size, Hex = slice });
        }

        public Task<WalkArrayResult> WalkArrayAsync(
            string address, string? elementType, int? limit, int? elementSize,
            string? elementAssembly, string? elementNamespace, string? elementName,
            CancellationToken ct = default)
            => Task.FromResult(_arrays.TryGetValue(Norm(address), out WalkArrayResult? r)
                ? r : new WalkArrayResult { Error = "no array" });

        public Task<WalkInstanceResult> WalkInstanceAsync(
            string address, string assembly, string? @namespace, string name, CancellationToken ct = default)
            => Task.FromResult(_instances.TryGetValue(Norm(address), out WalkInstanceResult? r)
                ? r : new WalkInstanceResult());

        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string address, CancellationToken ct = default)
            => Task.FromResult(_instances.TryGetValue(Norm(address), out WalkInstanceResult? r)
                ? r : new WalkInstanceResult());
    }

    private static JsonElement Json(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static GetClassInfoResult RootClass() => new()
    {
        Namespace = "MainGame",
        Name      = "CharacterData",
        Fields    = new List<FieldEntry>(),   // unused in live mode
    };

    [Fact]
    public async Task RenderLive_EnumString_NestedClass_AndStringList()
    {
        const string baseAddr = "0x000000000000B900";   // root instance
        const string charaInfoPtr = "0x00000000000660C0";
        const string strObj = "0x0000000000097C440";    // charaName_ String object
        const string listObj = "0x0000000000009C5280";  // hasSkill_ List object
        const string itemsArr = "0x000000000009E0000";   // List._items T[]
        const string s0 = "0x00000000000A0000";          // hasSkill_[0] String obj

        var live = new FakeLive();

        // Root instance fields (what walkInstance(base) returns).
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            // String field — decoded text present, non-null ptr.
            new() { Name = "charaName_", Type = "System.String", Offset = 0x18,
                    Address = "0x000000000000B918", Ptr = strObj,
                    String = "Chara_00000", StringLength = 11 },
            // Enum field — server classifies IsEnum, value is the underlying int.
            new() { Name = "charaKind_", Type = "CharacterData.CharaKind", Offset = 0x20,
                    Address = "0x000000000000B920", Value = Json("101"), IsEnum = true },
            // Plain int.
            new() { Name = "level_", Type = "System.Int32", Offset = 0x3C,
                    Address = "0x000000000000B93C", Value = Json("1") },
            // Pointer-to-class — nested CharacterData.CharacterInfo.
            new() { Name = "charaInfo", Type = "CharacterData.CharacterInfo", Offset = 0x130,
                    Address = "0x000000000000BA30", Ptr = charaInfoPtr, IsValueType = false },
            // List<String> — non-null handle.
            new() { Name = "hasSkill_", Type = "System.Collections.Generic.List`1<System.String>",
                    Offset = 0x1C0, Address = "0x000000000000BAC0", Ptr = listObj },
        });

        // Nested CharacterInfo fields (walkInstanceFromHeader(charaInfoPtr)).
        live.AddInstance(charaInfoPtr, new List<WalkedField>
        {
            new() { Name = "EnableWP", Type = "System.Boolean", Offset = 0x10,
                    Address = "0x00000000000660D0", Value = Json("false") },
            new() { Name = "GemCount", Type = "System.Int32", Offset = 0x18,
                    Address = "0x00000000000660D8", Value = Json("7") },
        });

        // List<String>._items pointer at listObj + 0x10 → itemsArr (LE hex).
        live.AddMemory(HexAdd(listObj, 0x10), LeHex(0x0000000009E0000UL));

        // walkArray(itemsArr) → 1 string slot.
        live.AddArray(itemsArr, new WalkArrayResult
        {
            Length = 1, Count = 1, IsPointer = true,
            ElementClassName = "String",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Address = "0x000000000009E0020", Ptr = s0,
                        String = "PlayerAttack_0000", StringLength = 17 },
            },
        });

        var options = new ExportOptions(
            DrilldownDepth: 3, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8, CollapseStrings: false);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        // ---- Relative addressing: the ONLY absolute address is the root.
        Assert.Contains($"<Address>{baseAddr}</Address>", xml);
        // No other field carries an absolute (0x…) address — everything below
        // the root is +offset. (Count the 0x-prefixed <Address> entries: 1.)
        Assert.Equal(1, CountOccurrences(xml, "<Address>0x"));

        // ---- Enum: signed int leaf at +offset (was the bogus 0x65 deref group).
        Assert.Contains("charaKind_ : CharacterData.CharaKind", xml);
        Assert.Contains("<Address>+20</Address>", xml);   // enum field offset 0x20

        // ---- String: 2-level deref group at +18 (charaName_ offset) → the
        //      length/chars pair. Decoded text in the label.
        Assert.Contains("<VariableType>String</VariableType>", xml);
        Assert.Contains("charaName_", xml);
        Assert.Contains("Chara_00000", xml);
        Assert.Contains("<Address>+18</Address>", xml);   // charaName_ deref group
        Assert.Contains("length (int32)", xml);
        Assert.Contains("chars (UTF-16)", xml);
        Assert.Contains("<Address>+10</Address>", xml);   // length child (2*ptr)
        Assert.Contains("<Address>+14</Address>", xml);   // chars child (2*ptr+4)

        // ---- Nested class: pointer deref group at +130; drilled members at
        //      their relative offsets (GemCount at +18 within CharacterInfo).
        Assert.Contains("charaInfo : CharacterData.CharacterInfo", xml);
        Assert.Contains("<Address>+130</Address>", xml);  // charaInfo deref group
        Assert.Contains("EnableWP", xml);
        Assert.Contains("GemCount", xml);

        // ---- List<String>: outer deref group at +1C0, inner _items group,
        //      per-slot String deref group. Decoded text present.
        Assert.Contains("hasSkill_", xml);
        Assert.Contains("PlayerAttack_0000", xml);
        Assert.Contains("<Address>+1C0</Address>", xml);  // hasSkill_ outer deref
        Assert.Contains("_items", xml);

        // ---- Pointer groups carry the Offsets=[0] dereference.
        Assert.Contains("<Offset>0</Offset>", xml);
    }

    [Fact]
    public async Task RenderLive_CompactDescriptions_EmitBareFieldName()
    {
        // VerboseDescription:false → every entry's <Description> is the bare
        // field name. The " : Type" suffix, the string " = \"value\"" decode,
        // and the collection "[N of T]" header text are all dropped — while the
        // addresses, offsets, deref structure and variable types are unchanged,
        // so the CE table still resolves.
        const string baseAddr = "0x000000000000B900";
        const string strObj   = "0x0000000000097C440";

        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "charaName_", Type = "System.String", Offset = 0x18,
                    Address = "0x000000000000B918", Ptr = strObj,
                    String = "Chara_00000", StringLength = 11 },
            new() { Name = "charaKind_", Type = "CharacterData.CharaKind", Offset = 0x20,
                    Address = "0x000000000000B920", Value = Json("101"), IsEnum = true },
        });

        var options = new ExportOptions(
            DrilldownDepth: 1, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8, VerboseDescription: false, CollapseStrings: false);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        // Bare field-name descriptions only — no type, no decoded value.
        Assert.Contains("<Description>\"charaName_\"</Description>", xml);
        Assert.Contains("<Description>\"charaKind_\"</Description>", xml);
        Assert.DoesNotContain("charaName_ : System.String", xml);
        Assert.DoesNotContain("charaKind_ : CharacterData.CharaKind", xml);
        Assert.DoesNotContain("Chara_00000", xml);

        // Structure intact: the String stays a 2-level deref group (typed child
        // rows present) and the enum stays an int leaf at its offset.
        Assert.Contains("<VariableType>String</VariableType>", xml);
        Assert.Contains("length (int32)", xml);
        Assert.Contains("<Address>+18</Address>", xml);   // charaName_ deref group
        Assert.Contains("<Address>+20</Address>", xml);   // charaKind_ enum leaf
    }

    [Theory]
    [InlineData(8, "14")]
    [InlineData(4, "C")]
    public async Task RenderLive_CollapsedString_IsOneRecordThatDerefsToItsChars(int ptrSize, string charsOff)
    {
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "charaName_", Type = "System.String", Offset = 0x18,
                    Address = "0x000000000000B918", Ptr = "0x0000000000097C440",
                    String = "Chara_00000", StringLength = 11 },
        });
        var options = new ExportOptions(
            DrilldownDepth: 1, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: ptrSize, VerboseDescription: false);
        Assert.True(options.CollapseStrings);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        var entry = System.Xml.Linq.XDocument.Parse("<r>" + System.Text.RegularExpressions.Regex.Replace(xml, @"<\?xml[^>]*\?>", "") + "</r>").Descendants("CheatEntry")
            .Single(e => (string?)e.Element("Description") == "\"charaName_\"");
        Assert.Equal("String", (string?)entry.Element("VariableType"));
        Assert.Equal("1", (string?)entry.Element("Unicode"));
        Assert.Equal("+18", (string?)entry.Element("Address"));
        Assert.Equal(new[] { charsOff }, entry.Element("Offsets")!.Elements("Offset").Select(o => o.Value));
        Assert.Null(entry.Element("GroupHeader"));
        Assert.Null(entry.Element("CheatEntries"));
        Assert.DoesNotContain("length (int32)", xml);
        Assert.DoesNotContain("chars (UTF-16)", xml);
    }

    [Fact]
    public async Task RenderLive_CollapsedString_InACollection_KeepsItsLabelAndColour()
    {
        const string fieldAddr = "0x0000000027BDD1C0";
        var field = new WalkedField
        {
            Name = "[0]", Type = "System.String", Offset = 0x10,
            Address = fieldAddr, Ptr = "0x000000000A0B0C00",
            String = "karma01", StringLength = 7,
        };
        var options = new ExportOptions(
            DrilldownDepth: 2, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8, VerboseDescription: false);

        string xml = await CeXmlExporter.RenderFieldNodesLiveAsync(
            new[] { (field, fieldAddr) }, "Assembly-CSharp", options, new FakeLive(),
            TestContext.Current.CancellationToken);

        var entry = System.Xml.Linq.XDocument.Parse("<r>" + System.Text.RegularExpressions.Regex.Replace(xml, @"<\?xml[^>]*\?>", "") + "</r>").Descendants("CheatEntry").Single();
        Assert.Equal("String", (string?)entry.Element("VariableType"));
        Assert.Equal(fieldAddr, (string?)entry.Element("Address"));
        Assert.Equal(new[] { "14" }, entry.Element("Offsets")!.Elements("Offset").Select(o => o.Value));
    }

    [Fact]
    public async Task RenderLive_EngineInternalTypes_NotRecursed()
    {
        // A deep Copy-CE-XML walk must NOT recurse into Unity DOTS
        // / native / pointer types (the recursion that exploded into the ECS
        // graph and CTD'd Core Keeper). They appear as watchable pointer leaves
        // but their children are never walked. Gameplay fields still recurse.
        const string baseAddr = "0x000000000000C000";
        const string sysObj   = "0x00000000000D0000";   // an ECS system object

        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            // Real gameplay field — must still be emitted.
            new() { Name = "_hp", Type = "System.Int32", Offset = 0x10,
                    Address = "0x000000000000C010", Value = Json("100") },
            // Unity DOTS system pointer — engine-internal, must NOT recurse.
            new() { Name = "ecbSystem",
                    Type = "Unity.Entities.BeginSimulationEntityCommandBufferSystem",
                    Offset = 0x18, Address = "0x000000000000C018", Ptr = sysObj },
            // Native pointer type (ends with '*') — must NOT recurse.
            new() { Name = "m_StatePtr", Type = "Unity.Entities.SystemState*",
                    Offset = 0x20, Address = "0x000000000000C020", Ptr = sysObj },
            // UnityEngine reference objects — must NOT recurse (scene graph /
            // invocation list explosion). Emitted as pointer leaves.
            new() { Name = "optionalTransformToFollow", Type = "UnityEngine.Transform",
                    Offset = 0x28, Address = "0x000000000000C028", Ptr = sysObj },
            new() { Name = "onDeath", Type = "UnityEngine.Events.UnityEvent",
                    Offset = 0x30, Address = "0x000000000000C030", Ptr = sysObj },
        });
        // The ECS object's fields — reachable only if the gate fails.
        live.AddInstance(sysObj, new List<WalkedField>
        {
            new() { Name = "SECRET_ECS_FIELD", Type = "System.Int32", Offset = 0x10,
                    Address = "0x00000000000D0010", Value = Json("999") },
        });

        var options = new ExportOptions(
            DrilldownDepth: 5, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        Assert.Contains("_hp", xml);                    // gameplay field kept
        Assert.Contains("ecbSystem", xml);              // pointer leaf still listed
        Assert.Contains("m_StatePtr", xml);
        Assert.Contains("optionalTransformToFollow", xml);  // UnityEngine ref → leaf
        Assert.Contains("onDeath", xml);                    // UnityEvent → leaf
        Assert.DoesNotContain("SECRET_ECS_FIELD", xml); // but NOT recursed into
    }

    [Fact]
    public async Task RenderLive_X86_StringBufferOffsetIsPlus0xC()
    {
        const string baseAddr = "0x10000000";
        const string strObj   = "0x20000000";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "name_", Type = "System.String", Offset = 0x8,
                    Address = "0x10000008", Ptr = strObj, String = "abc", StringLength = 3 },
        });

        var options = new ExportOptions(
            DrilldownDepth: 1, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 4, CollapseStrings: false);   // 32-bit target

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        // x86: header = 2*4, so within the String object the length child is at
        // +8 and the chars child at +C. The field itself is a deref group at +8
        // (name_ offset). Relative addressing → only the root is absolute.
        Assert.Contains("<VariableType>String</VariableType>", xml);
        Assert.Contains("<Address>+8</Address>", xml);    // name_ deref group AND _stringLength (both +8)
        Assert.Contains("<Address>+C</Address>", xml);    // _firstChar (2*4 + 4)
        Assert.Equal(1, CountOccurrences(xml, "<Address>0x"));   // only the root is absolute
    }

    [Fact]
    public async Task RenderFieldNodes_StandaloneSubtree_StringExpandsNotFlatLeaf()
    {
        // "Copy CE field" on a String field/slot must emit a STANDALONE subtree
        // rooted at the field's absolute address with the length/chars deref
        // children — NOT a single flat pointer leaf (the old WrapLeavesXml bug
        // where [0] came out as "<VariableType>Pointer</VariableType>").
        const string fieldAddr = "0x0000000027BDD1C0";   // the String slot's storage
        var live = new FakeLive();
        var field = new WalkedField
        {
            Name = "[0]", Type = "System.String", Offset = 0x10,
            Address = fieldAddr, Ptr = "0x000000000A0B0C00",
            String = "karma01", StringLength = 7,
        };

        var options = new ExportOptions(
            DrilldownDepth: 2, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8, CollapseStrings: false);

        string xml = await CeXmlExporter.RenderFieldNodesLiveAsync(
            new[] { (field, fieldAddr) }, "Assembly-CSharp", options, live,
            TestContext.Current.CancellationToken);

        // Root entry carries the field's ABSOLUTE address (not +offset) and
        // is a deref GROUP, not a flat pointer leaf.
        Assert.Contains($"<Address>{fieldAddr}</Address>", xml);
        Assert.Contains("<GroupHeader>1</GroupHeader>", xml);
        Assert.Contains("<Offset>0</Offset>", xml);             // deref the String object
        Assert.Contains("length (int32)", xml);
        Assert.Contains("chars (UTF-16)", xml);
        Assert.Contains("karma01", xml);                        // decoded text in label
        Assert.DoesNotContain("<VariableType>Pointer</VariableType>", xml);  // the old bug
    }

    [Fact]
    public async Task RenderFieldNodes_MultiSelect_OneRootPerNode()
    {
        var live = new FakeLive();
        var a = new WalkedField { Name = "_value", Type = "System.Int32", Offset = 0x28,
                                  Address = "0x1000", Value = Json("58") };
        var b = new WalkedField { Name = "_max", Type = "System.Int32", Offset = 0x30,
                                  Address = "0x1008", Value = Json("100") };

        var options = new ExportOptions(
            DrilldownDepth: 1, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8);

        string xml = await CeXmlExporter.RenderFieldNodesLiveAsync(
            new[] { (a, "0x1000"), (b, "0x1008") }, "Assembly-CSharp", options, live,
            TestContext.Current.CancellationToken);

        // Two standalone scalar leaves, each at its own absolute address.
        Assert.Contains("_value : System.Int32", xml);
        Assert.Contains("_max : System.Int32", xml);
        Assert.Contains("<Address>0x1000</Address>", xml);
        Assert.Contains("<Address>0x1008</Address>", xml);
        Assert.Equal(2, CountOccurrences(xml, "<CheatEntry>"));
    }

    [Fact]
    public async Task RenderFieldNodes_RootAsOffset_EmitsRelativeRoot()
    {
        // "Copy CE field (relative root)" — the top entry's Address is the field's
        // +offset (paste under the parent struct in CE), not the absolute address.
        var live = new FakeLive();
        var field = new WalkedField { Name = "_value", Type = "System.Int32", Offset = 0x28,
                                      Address = "0x1000", Value = Json("58") };
        var options = new ExportOptions(
            DrilldownDepth: 1, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8);

        string xml = await CeXmlExporter.RenderFieldNodesLiveAsync(
            new[] { (field, "0x1000") }, "Assembly-CSharp", options, live,
            TestContext.Current.CancellationToken, progress: null, rootAsOffset: true);

        Assert.Contains("<Address>+28</Address>", xml);          // offset 0x28 → +28 (hex, no 0x)
        Assert.DoesNotContain("<Address>0x1000</Address>", xml); // not the absolute addr
    }

    [Fact]
    public async Task RenderLive_Dictionary_RelativeDerefChain_PerPair()
    {
        // Dictionary<string,int> fanned out by the DLL: parent carries dict=true
        // + chain offsets, each pair a child WalkedField named "[key]". The
        // exporter must emit: dict field deref → entries deref → per-pair value
        // leaf at +(data_offset + index*stride + value_offset).
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new()
            {
                Name = "game_flags",
                Type = "System.Collections.Generic.Dictionary<System.String,System.Int32>",
                Offset = 0xE8, Address = "0x000000000000B9E8",
                Dict = true, DictCount = 2,
                DictEntriesOffset = 0x10,   // `entries` field within dict object
                DictDataOffset = 0x20,      // SZARRAY data start
                DictStride = 0x18,          // Entry<string,int> size
                Fields = new List<WalkedField>
                {
                    // value member offset within the Entry = 0x10.
                    new() { Name = "[sc_00_01000]", Type = "System.Int32", Offset = 0x10,
                            Index = 0, Value = Json("1"), DictKey = "sc_00_01000" },
                    new() { Name = "[sc_01_05050]", Type = "System.Int32", Offset = 0x10,
                            Index = 1, Value = Json("254"), DictKey = "sc_01_05050" },
                },
            },
        });

        var options = new ExportOptions(
            DrilldownDepth: 3, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 8);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        // Relative throughout — only the root is absolute.
        Assert.Equal(1, CountOccurrences(xml, "<Address>0x"));
        // Two pointer derefs (dict object + entries array).
        Assert.Contains("<Offset>0</Offset>", xml);
        // Outer dict deref group at the field offset, entries group at +10.
        Assert.Contains("game_flags", xml);
        Assert.Contains("<Address>+E8</Address>", xml);   // dict field deref
        Assert.Contains("entries", xml);
        Assert.Contains("<Address>+10</Address>", xml);   // entries field deref
        // Per-pair value leaves: +(0x20 + index*0x18 + 0x10).
        Assert.Contains("[sc_00_01000]", xml);
        Assert.Contains("<Address>+30</Address>", xml);   // 0x20 + 0*0x18 + 0x10
        Assert.Contains("[sc_01_05050]", xml);
        Assert.Contains("<Address>+48</Address>", xml);   // 0x20 + 1*0x18 + 0x10
        // Int values render as a 4-byte leaf.
        Assert.Contains("<VariableType>4 Bytes</VariableType>", xml);
    }

    // Mirror of LiveInspectionViewModel.HexAdd / little-endian formatting so the
    // fake's memory map keys match what the exporter computes.
    private static string HexAdd(string hexAddr, long delta)
    {
        string t = hexAddr.StartsWith("0x", System.StringComparison.OrdinalIgnoreCase)
            ? hexAddr.Substring(2) : hexAddr;
        ulong v = ulong.Parse(t, System.Globalization.NumberStyles.HexNumber,
                              System.Globalization.CultureInfo.InvariantCulture);
        return "0x" + (v + (ulong)delta).ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string LeHex(ulong v)
    {
        var sb = new System.Text.StringBuilder(16);
        for (int i = 0; i < 8; ++i) { sb.Append((v & 0xFF).ToString("X2")); v >>= 8; }
        return sb.ToString();
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, System.StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    // ---- DLL-reported pointer size overrides the caller's value -----------

    /// <summary>A fake whose walks report pointer_size=4 (x86/WOW64). The
    /// live export must adopt it over a caller-supplied PointerSize:8, so an
    /// IntPtr field emits "4 Bytes" and the managed-String length sits at the
    /// x86 header offset (+0x8) instead of x64 (+0x10). Regression for the
    /// 活俠傳 Copy CE XML bug where a stale GamePointerSize=0→8 produced x64
    /// offsets + "8 Bytes" on a 32-bit target.</summary>
    private sealed class FakeLiveX86 : ILiveExportSource
    {
        private readonly List<WalkedField> _rootFields;
        public FakeLiveX86(List<WalkedField> rootFields) { _rootFields = rootFields; }

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string n, string m, CancellationToken ct = default)
            => Task.FromResult<GetClassInfoResult?>(null);
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(new ReadMemoryResult { Address = address, Size = size, Error = "unmapped" });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? l, int? es,
            string? ea, string? en, string? em, CancellationToken ct = default)
            => Task.FromResult(new WalkArrayResult { Error = "no array" });
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
            => Task.FromResult(new WalkInstanceResult { Fields = _rootFields, PointerSize = 4 });
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
            => Task.FromResult(new WalkInstanceResult { Fields = _rootFields, PointerSize = 4 });
    }

    [Fact]
    public async Task RenderLive_DllReportsX86_OverridesCallerPointerSize()
    {
        const string baseAddr = "0x0000000027313000";
        var live = new FakeLiveX86(new List<WalkedField>
        {
            new() { Name = "m_CachedPtr", Type = "System.IntPtr", Offset = 0x8,
                    Address = "0x0000000027313008", Ptr = "0x00000000093DBEA0" },
            new() { Name = "_name", Type = "System.String", Offset = 0x10,
                    Address = "0x0000000027313010", Ptr = "0x000000002731FD68",
                    String = "學問", StringLength = 2 },
        });

        // Caller passes the WRONG (x64) pointer size — the DLL's pointer_size=4
        // must win.
        var options = ExportOptions.Defaults with { LiveData = true, PointerSize = 8, DrilldownDepth = 2, CollapseStrings = false };
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", options, live,
            TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        // IntPtr leaf is pointer-sized → "4 Bytes" on x86 (NOT "8 Bytes").
        Assert.Contains("<VariableType>4 Bytes</VariableType>", xml);
        Assert.DoesNotContain("<VariableType>8 Bytes</VariableType>", xml);
        // String length child sits at the x86 header offset +0x8 (2*ptr),
        // chars at +0xC — not the x64 +0x10/+0x14.
        Assert.Contains("<Address>+8</Address>", xml);
        Assert.Contains("<Address>+C</Address>", xml);
        Assert.DoesNotContain("<Address>+14</Address>", xml);
    }

    // ---- Feature 1: minimum CE String buffer length ----------------------

    [Fact]
    public async Task RenderLive_EnforceMinStringLength_FloorsShortStringsOnly()
    {
        // A short string (< floor) is read up to the floor; a string already
        // at/above the floor is left exactly as decoded. <Length> is in CHARACTERS.
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "shortName", Type = "System.String", Offset = 0x10,
                    Address = "0x000000000000B910", Ptr = "0x00000000000A0000",
                    String = "abc", StringLength = 3 },
            new() { Name = "longName", Type = "System.String", Offset = 0x18,
                    Address = "0x000000000000B918", Ptr = "0x00000000000A1000",
                    String = new string('x', 50), StringLength = 50 },
        });

        // Floor OFF (baseline): each string's own length.
        var off = ExportOptions.Defaults with { LiveData = true, PointerSize = 8 };
        string xmlOff = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", off, live,
            TestContext.Current.CancellationToken);
        Assert.Contains("<Length>3</Length>", xmlOff);
        Assert.Contains("<Length>50</Length>", xmlOff);

        // Floor ON at 32: short is raised to 32; long (>= 32) unchanged.
        var on = off with { EnforceMinStringLength = true, MinStringLength = 32 };
        string xmlOn = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", on, live,
            TestContext.Current.CancellationToken);
        Assert.Contains("<Length>32</Length>", xmlOn);      // short floored
        Assert.Contains("<Length>50</Length>", xmlOn);      // long untouched
        Assert.DoesNotContain("<Length>3</Length>", xmlOn); // no un-floored short
    }

    // ---- Feature 2: fill empty / null array slots ------------------------

    private static WalkedField QuestArrayField(string arrayObj) => new()
    {
        Name = "quests_", Type = "MainGame.QuestData[]", Offset = 0x18,
        Address = "0x000000000000B918", Ptr = arrayObj,
    };

    private static List<FieldEntry> QuestDataLayout() => new()
    {
        new() { Name = "questId", Type = "System.Int32",  Offset = 0x10 },
        new() { Name = "title",   Type = "System.String", Offset = 0x18 },
    };

    private static List<WalkedField> QuestInstance(int id, string titlePtr, string title) => new()
    {
        new() { Name = "questId", Type = "System.Int32", Offset = 0x10, Value = Json(id.ToString()) },
        new() { Name = "title", Type = "System.String", Offset = 0x18,
                Ptr = titlePtr, String = title, StringLength = title.Length },
    };

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_NullPointerSlots_FilledFromMetadata()
    {
        // A QuestData[] with slots 0,2 populated and 1,3 null. With fill ON every
        // slot carries the element field tree (populated from the live walk, null
        // from QuestData metadata); with fill OFF null slots stay bare leaves.
        const string baseAddr = "0x000000000000B900";
        const string arrayObj = "0x0000000000500000";
        const string q0 = "0x0000000000600000";
        const string q2 = "0x0000000000600100";

        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField> { QuestArrayField(arrayObj) });
        live.AddArray(arrayObj, new WalkArrayResult
        {
            Length = 4, Count = 4, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000500020",            // dataOff = 0x20
            ElementClassName = "QuestData",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Ptr = q0 },
                new() { Index = 1, Ptr = "0x0000000000000000" },   // null
                new() { Index = 2, Ptr = q2 },
                new() { Index = 3, Ptr = "0x0000000000000000" },   // null
            },
        });
        live.AddInstance(q0, QuestInstance(5, "0x0000000000600080", "Q0"));
        live.AddInstance(q2, QuestInstance(7, "0x0000000000600180", "Q2"));
        live.AddClassInfo("MainGame", "QuestData", QuestDataLayout());

        var off = ExportOptions.Defaults with { LiveData = true, PointerSize = 8, DrilldownDepth = 2 };
        string xmlOff = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", off, live,
            TestContext.Current.CancellationToken);
        // Only the 2 populated slots are walked → 2 questId leaves.
        Assert.Equal(2, CountOccurrences(xmlOff, "questId"));

        var on = off with { FillEmptyArraySlots = true };
        string xmlOn = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", on, live,
            TestContext.Current.CancellationToken);
        // Every slot (2 populated + 2 filled-from-metadata) now carries questId + title.
        Assert.Equal(4, CountOccurrences(xmlOn, "questId"));
        Assert.Equal(4, CountOccurrences(xmlOn, "title"));
        // The null slot [1] group sits at dataOff + 1*stride = 0x20 + 8 = +28.
        Assert.Contains("<Address>+28</Address>", xmlOn);
        // Still relative — only the root instance carries an absolute address.
        Assert.Equal(1, CountOccurrences(xmlOn, "<Address>0x"));
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_FrameworkElement_NotFilled()
    {
        // A framework-reference element array (Transform[]) must NOT be filled —
        // the framework skip wins over fill, so a null slot stays a leaf and the
        // element class is never fanned out (even though metadata is available).
        const string baseAddr = "0x000000000000C000";
        const string arrayObj = "0x0000000000700000";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "bones_", Type = "UnityEngine.Transform[]", Offset = 0x10,
                    Address = "0x000000000000C010", Ptr = arrayObj },
        });
        live.AddArray(arrayObj, new WalkArrayResult
        {
            Length = 2, Count = 2, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000700020", ElementClassName = "Transform",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Ptr = "0x0000000000000000" },   // null
                new() { Index = 1, Ptr = "0x0000000000000000" },   // null
            },
        });
        // Metadata IS available — but must NOT be used for a framework type.
        live.AddClassInfo("UnityEngine", "Transform", new List<FieldEntry>
        {
            new() { Name = "SECRET_TRANSFORM_FIELD", Type = "System.Int32", Offset = 0x10 },
        });

        var on = ExportOptions.Defaults with
        { LiveData = true, PointerSize = 8, DrilldownDepth = 2, FillEmptyArraySlots = true };
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", on, live,
            TestContext.Current.CancellationToken);

        Assert.Contains("bones_", xml);                              // field still listed
        Assert.DoesNotContain("SECRET_TRANSFORM_FIELD", xml);        // never fanned out
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_UnallocatedList_FilledFromMetadata()
    {
        // A List<QuestData> whose handle is null (game hasn't built it yet). With
        // fill ON it becomes an outer deref + _items group + ArrayLimit metadata
        // slots so the table is ready once the game allocates it; with fill OFF a
        // single watchable pointer leaf (historical behaviour).
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "quests_",
                    Type = "System.Collections.Generic.List`1<MainGame.QuestData>",
                    Offset = 0x20, Address = "0x000000000000B920",
                    Ptr = "0x0000000000000000" },   // unallocated
        });
        live.AddClassInfo("MainGame", "QuestData", QuestDataLayout());

        var baseOpts = ExportOptions.Defaults with
        { LiveData = true, PointerSize = 8, DrilldownDepth = 2, ArrayLimit = 4 };

        string xmlOff = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", baseOpts, live,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, CountOccurrences(xmlOff, "questId"));        // just a leaf

        string xmlOn = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            baseOpts with { FillEmptyArraySlots = true }, live,
            TestContext.Current.CancellationToken);
        Assert.Equal(4, CountOccurrences(xmlOn, "questId"));         // ArrayLimit slots filled
        Assert.Contains("_items", xmlOn);                            // List inner deref group
        Assert.Contains("empty, filled 4 of", xmlOn);               // header annotation
    }

    [Theory]
    [InlineData("MainGame.QuestData[]", "<Description>\"length\"</Description>", "_size")]
    [InlineData("System.Collections.Generic.List`1<MainGame.QuestData>", "<Description>\"_size\"</Description>",
                "<Description>\"length\"</Description>")]
    public async Task RenderLive_FillEmptyArraySlots_UnallocatedCollection_HasItsCount(
        string type, string count, string notCount)
    {
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "quests_", Type = type, Offset = 0x20, Address = "0x000000000000B920",
                    Ptr = "0x0000000000000000" },
        });
        live.AddClassInfo("MainGame", "QuestData", QuestDataLayout());

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            ExportOptions.Defaults with
            {
                LiveData = true, PointerSize = 8, DrilldownDepth = 2, ArrayLimit = 4,
                FillEmptyArraySlots = true, VerboseDescription = false,
            },
            live, TestContext.Current.CancellationToken);
        Assert.Equal(4, CountOccurrences(xml, "questId"));           // the filled path ran
        Assert.Equal(1, CountOccurrences(xml, count));
        Assert.DoesNotContain(notCount, xml);
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_StringArray_NullSlotGetsMaxLengthDerefGroup()
    {
        // A String[] with a null middle slot. Fill ON → every slot (incl. the
        // null one) is a String deref group whose length is the array MAX
        // (10 chars). Fill OFF → the null slot is a
        // "<null>" leaf and populated slots keep their own length.
        const string baseAddr = "0x000000000000B900";
        const string arrayObj = "0x0000000000800000";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "names_", Type = "System.String[]", Offset = 0x10,
                    Address = "0x000000000000B910", Ptr = arrayObj },
        });
        live.AddArray(arrayObj, new WalkArrayResult
        {
            Length = 3, Count = 3, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000800020", ElementClassName = "String",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Ptr = "0x00000000008A0000", String = "abcdefghij", StringLength = 10 },
                new() { Index = 1, Ptr = "0x0000000000000000" },   // null
                new() { Index = 2, Ptr = "0x00000000008A2000", String = "xy", StringLength = 2 },
            },
        });

        var baseOpts = ExportOptions.Defaults with { LiveData = true, PointerSize = 8, DrilldownDepth = 1 };

        string xmlOff = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", baseOpts, live,
            TestContext.Current.CancellationToken);
        Assert.Contains("&lt;null&gt;", xmlOff);                     // null slot is a leaf
        Assert.Equal(2, CountOccurrences(xmlOff, "<VariableType>String</VariableType>"));

        string xmlOn = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            baseOpts with { FillEmptyArraySlots = true }, live,
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain("&lt;null&gt;", xmlOn);                // null slot now a deref group
        Assert.Equal(3, CountOccurrences(xmlOn, "<VariableType>String</VariableType>"));
        Assert.Contains("<Length>10</Length>", xmlOn);               // uniform max length
        Assert.DoesNotContain("<Length>2</Length>", xmlOn);          // no per-slot (2-char) length
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_EnumMember_InlineFourByteLeaf_NotDerefGroup()
    {
        // A metadata-filled null slot must emit an ENUM member as an inline 4-byte
        // signed leaf (like the live walk), NOT a pointer-deref group that recurses
        // into the enum's value__ (which would deref the inline int as a pointer →
        // garbage). Reference-vs-value/enum is decided from the class's base type.
        const string baseAddr = "0x000000000000B900";
        const string arrayObj = "0x0000000000500000";
        const string q0 = "0x0000000000600000";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField> { QuestArrayField(arrayObj) });
        live.AddArray(arrayObj, new WalkArrayResult
        {
            Length = 2, Count = 2, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000500020", ElementClassName = "QuestData",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Ptr = q0 },
                new() { Index = 1, Ptr = "0x0000000000000000" },   // null → filled from metadata
            },
        });
        live.AddInstance(q0, QuestInstance(5, "0x0000000000600080", "Q0"));
        // QuestData has an enum member `status : MainGame.QuestStatus`.
        live.AddClassInfo("MainGame", "QuestData", new List<FieldEntry>
        {
            new() { Name = "questId", Type = "System.Int32", Offset = 0x10 },
            new() { Name = "status",  Type = "MainGame.QuestStatus", Offset = 0x14 },
        });
        // QuestStatus is an ENUM (base System.Enum).
        live.AddClassInfo("MainGame", "QuestStatus",
            new List<FieldEntry> { new() { Name = "value__", Type = "System.Int32", Offset = 0x0 } },
            parent: new ClassRef { Namespace = "System", Name = "Enum" });

        var on = ExportOptions.Defaults with
        { LiveData = true, PointerSize = 8, DrilldownDepth = 2, FillEmptyArraySlots = true };
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", on, live,
            TestContext.Current.CancellationToken);

        Assert.Contains("status", xml);                              // enum member present in the fill
        Assert.DoesNotContain("value__", xml);                       // NOT recursed as a deref group
        // The filled null slot's status leaf is a 4-byte SIGNED enum leaf at +14.
        Assert.Contains("<Address>+14</Address>", xml);
        Assert.Contains("<ShowAsSigned>1</ShowAsSigned>", xml);
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_ValueStructElementArray_NotFilledAsReference()
    {
        // An empty VALUE-struct element array must NOT be filled with reference
        // (pointer-stride + deref) semantics — that would mis-address inline
        // structs and deref their bytes as a pointer. It falls back to a single
        // watchable leaf instead. Reference/value is read from the base type.
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "coords_", Type = "MainGame.SomeStruct[]", Offset = 0x18,
                    Address = "0x000000000000B918", Ptr = "0x0000000000000000" },   // unallocated
        });
        // SomeStruct is a VALUE type (base System.ValueType).
        live.AddClassInfo("MainGame", "SomeStruct",
            new List<FieldEntry> { new() { Name = "structFieldX", Type = "System.Int32", Offset = 0x0 } },
            parent: new ClassRef { Namespace = "System", Name = "ValueType" });

        var on = ExportOptions.Defaults with
        { LiveData = true, PointerSize = 8, DrilldownDepth = 2, ArrayLimit = 4, FillEmptyArraySlots = true };
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp", on, live,
            TestContext.Current.CancellationToken);

        Assert.Contains("coords_", xml);                             // field still listed (as a leaf)
        Assert.DoesNotContain("empty, filled", xml);                 // NOT templated as a reference array
        Assert.DoesNotContain("structFieldX", xml);                  // struct members not fanned out
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_PolymorphicArray_AllSlotsUseRichestSubclass()
    {
        // A LibraryItemData[] that actually holds a MIX of Book (subclass, more
        // fields) and base LibraryItemData, plus a null slot. With fill on, EVERY
        // slot is templated from the RICHEST concrete type (Book) so the array is
        // uniform and any slot resolves for a fully-completed save — instead of a
        // Book slot (3 fields) sitting next to a base slot (1) as different shapes.
        const string baseAddr = "0x000000000000B900";
        const string arrayObj = "0x0000000000500000";
        const string book0    = "0x0000000000600000";
        const string base2    = "0x0000000000600200";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "items_", Type = "MainGame.LibraryItemData[]", Offset = 0x18,
                    Address = "0x000000000000B918", Ptr = arrayObj },
        });
        live.AddArray(arrayObj, new WalkArrayResult
        {
            Length = 3, Count = 3, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000500020", ElementClassName = "LibraryItemData",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Ptr = book0 },                    // Book (rich)
                new() { Index = 1, Ptr = "0x0000000000000000" },     // null
                new() { Index = 2, Ptr = base2 },                    // base LibraryItemData
            },
        });
        // Header walks report the concrete runtime type: slot 0 → Book (3 fields),
        // slot 2 → base LibraryItemData (1 field).
        live.AddInstance(book0, new List<WalkedField>
        {
            new() { Name = "id",        Type = "System.Int32",   Offset = 0x10, Value = Json("1") },
            new() { Name = "unlocked",  Type = "System.Boolean", Offset = 0x14, Value = Json("true") },
            new() { Name = "pageCount", Type = "System.Int32",   Offset = 0x18, Value = Json("42") },
        }, "MainGame", "Book");
        live.AddInstance(base2, new List<WalkedField>
        {
            new() { Name = "id", Type = "System.Int32", Offset = 0x10, Value = Json("2") },
        }, "MainGame", "LibraryItemData");
        // Metadata: Book (richest) = id + unlocked + pageCount; base = id only.
        live.AddClassInfo("MainGame", "Book", new List<FieldEntry>
        {
            new() { Name = "id",        Type = "System.Int32",   Offset = 0x10 },
            new() { Name = "unlocked",  Type = "System.Boolean", Offset = 0x14 },
            new() { Name = "pageCount", Type = "System.Int32",   Offset = 0x18 },
        });
        live.AddClassInfo("MainGame", "LibraryItemData", new List<FieldEntry>
        {
            new() { Name = "id", Type = "System.Int32", Offset = 0x10 },
        });

        var on = ExportOptions.Defaults with
        { LiveData = true, PointerSize = 8, DrilldownDepth = 2, FillEmptyArraySlots = true };
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "MainGame", on, live,
            TestContext.Current.CancellationToken);

        // All 3 slots (Book, null, base) carry the richest (Book) structure —
        // pageCount is Book-only, so it appears once per slot = 3 times.
        Assert.Equal(3, CountOccurrences(xml, "pageCount"));
        Assert.Equal(3, CountOccurrences(xml, "unlocked"));

        // With fill OFF, the base slot [2] keeps its own 1-field walk and the null
        // slot is a bare leaf → pageCount comes only from the Book slot (once).
        var off = on with { FillEmptyArraySlots = false };
        string xmlOff = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "MainGame", off, live,
            TestContext.Current.CancellationToken);
        Assert.Equal(1, CountOccurrences(xmlOff, "pageCount"));
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_ABaseWithoutALayout_KeepsTheWalks()
    {
        const string baseAddr = "0x000000000000B900";
        const string enemies  = "0x0000000000500000";
        const string boss     = "0x0000000000600000";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "enemies_", Type = "MainGame.Enemy[]", Offset = 0x18, Address = "0x000000000000B918", Ptr = enemies },
        });
        live.AddArray(enemies, new WalkArrayResult
        {
            Length = 1, Count = 1, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000500020", ElementClassName = "Enemy",
            Elements = new List<WalkedArrayElement> { new() { Index = 0, Ptr = boss } },
        });
        live.AddInstance(boss, new List<WalkedField>
        {
            new() { Name = "owner", Type = "System.Int32", Offset = 0x24, Value = Json("3") },
            new() { Name = "phase", Type = "System.Int32", Offset = 0x28, Value = Json("1") },
        }, "MainGame", "Boss");
        live.AddClassInfo("MainGame", "Boss", new List<FieldEntry> { new() { Name = "phase", Type = "System.Int32", Offset = 0x28 } },
            new ClassRef { Namespace = "MainGame", Name = "Pooled`1" });
        live.AddClassInfo("MainGame", "Pooled`1", new List<FieldEntry> { new() { Name = "owner", Type = "System.Int32", Offset = 0 } });

        var report = new ExportReport();
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "MainGame",
            ExportOptions.Defaults with { LiveData = true, PointerSize = 8, DrilldownDepth = 2, FillEmptyArraySlots = true },
            live, TestContext.Current.CancellationToken, report: report);

        Assert.Equal(1, CountOccurrences(xml, "owner"));
        Assert.Equal(1, CountOccurrences(xml, "phase"));
        Assert.Contains("<Address>+24</Address>", xml);
        Assert.Empty(report.UnresolvedTypes);
    }

    [Fact]
    public async Task RenderLive_FillEmptyArraySlots_AGenericClassGivesNoLayout()
    {
        // Metadata has the open definition of a generic class, whose offsets are not
        // those of an object. A null slot leaves such a base out and says so; slots
        // that hold generic objects keep the walks of the objects.
        const string baseAddr = "0x000000000000B900";
        const string quests   = "0x0000000000500000";
        const string slots    = "0x0000000000510000";
        const string held     = "0x0000000000600000";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "quests_", Type = "MainGame.Quest[]", Offset = 0x18, Address = "0x000000000000B918", Ptr = quests },
            new() { Name = "slots_",  Type = "MainGame.Slot[]",  Offset = 0x20, Address = "0x000000000000B920", Ptr = slots },
        });
        live.AddArray(quests, new WalkArrayResult
        {
            Length = 1, Count = 1, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000500020", ElementClassName = "Quest",
            Elements = new List<WalkedArrayElement> { new() { Index = 0, Ptr = "0x0000000000000000" } },
        });
        live.AddArray(slots, new WalkArrayResult
        {
            Length = 1, Count = 1, IsPointer = true, ElementSize = 8,
            DataAddress = "0x0000000000510020", ElementClassName = "Slot",
            Elements = new List<WalkedArrayElement> { new() { Index = 0, Ptr = held } },
        });
        live.AddInstance(held, new List<WalkedField>
        {
            new() { Name = "amount", Type = "System.Int32", Offset = 0x24, Value = Json("3") },
        }, "MainGame", "SlotOf`1");
        live.AddClassInfo("MainGame", "Quest", new List<FieldEntry> { new() { Name = "questId", Type = "System.Int32", Offset = 0x28 } },
            new ClassRef { Namespace = "MainGame", Name = "Pooled`1" });
        live.AddClassInfo("MainGame", "Pooled`1", new List<FieldEntry> { new() { Name = "owner", Type = "System.Int32", Offset = 0 } },
            new ClassRef { Namespace = "MainGame", Name = "Entity" });
        live.AddClassInfo("MainGame", "Entity", new List<FieldEntry> { new() { Name = "serial", Type = "System.Int32", Offset = 0x10 } });
        live.AddClassInfo("MainGame", "SlotOf`1", new List<FieldEntry> { new() { Name = "amount", Type = "System.Int32", Offset = 0 } });

        var report = new ExportReport();
        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "MainGame",
            ExportOptions.Defaults with { LiveData = true, PointerSize = 8, DrilldownDepth = 2, FillEmptyArraySlots = true },
            live, TestContext.Current.CancellationToken, report: report);

        Assert.Equal(1, CountOccurrences(xml, "questId"));
        Assert.Equal(1, CountOccurrences(xml, "serial"));
        Assert.DoesNotContain("owner", xml);
        Assert.Contains("MainGame.Pooled`1", report.UnresolvedTypes);
        Assert.Equal(1, CountOccurrences(xml, "amount"));
        Assert.Contains("<Address>+24</Address>", xml);
    }

    [Fact]
    public async Task RenderLive_X86_NonEmptyList_ReadsFourByteItemsPointer()
    {
        // On 32-bit Mono targets (PointerSize == 4),
        // List<T>._items sits at +0x8 (4 bytes) and _size sits right next to it
        // at +0xC (4 bytes). Reading 8 bytes would sweep _size into the upper 32
        // bits of the pointer (_items | (_size << 32)) and make WalkArrayAsync
        // fail on every non-empty List<T>.
        const string baseAddr = "0x0000000010000000";
        const string listObj  = "0x0000000012340000";
        const string itemsArr = "0x0000000020001000";
        const string s0       = "0x0000000020005000";

        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "skills_",
                    Type = "System.Collections.Generic.List`1<System.String>",
                    Offset = 0x14, Address = "0x0000000010000014", Ptr = listObj },
        });

        // Memory at listObj + 0x8 holds 4-byte _items (0x20001000) followed by
        // 4-byte _size (3). An 8-byte read would produce 0x0000000320001000 and
        // miss the array entry below; a 4-byte read slices to the 8 hex chars of
        // _items and resolves itemsArr cleanly.
        live.AddMemory(HexAdd(listObj, 0x8), LeHex(0x00000003_20001000UL));
        live.AddArray(itemsArr, new WalkArrayResult
        {
            Length = 3, Count = 1, IsPointer = true, ElementSize = 4,
            DataAddress = "0x0000000020001010",   // x86 SZARRAY data start = +0x10
            ElementClassName = "String",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Address = "0x0000000020001010", Ptr = s0,
                        String = "HeroSkill_01", StringLength = 12 },
            },
        });

        var options = new ExportOptions(
            DrilldownDepth: 3, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 4);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        Assert.Equal(4, live.LastReadMemorySize);
        Assert.DoesNotContain("(walk failed)", xml);
        Assert.DoesNotContain("&lt;empty&gt;", xml);
        Assert.Contains("skills_", xml);
        Assert.Contains("_items", xml);
        Assert.Contains("<Address>+8</Address>", xml);    // x86 _items offset (2 * 4)
        Assert.Contains("<Address>+10</Address>", xml);   // x86 array data start (4 * 4)
        Assert.Contains("HeroSkill_01", xml);
        Assert.Contains("<Address>+C</Address>", xml);    // x86 String._firstChar (2 * 4 + 4)
        Assert.Equal(1, CountOccurrences(xml, "<Address>0x"));
    }

    [Fact]
    public async Task RenderLive_X86_NonEmptyList_ParsesExactFourByteHexResponse()
    {
        // Complement to the 8-byte buffer test: when the DLL returns an exact
        // 4-byte (8-hex-char) readMemory payload on x86, the exporter must parse
        // it rather than rejecting lengths < 16 as empty.
        const string baseAddr = "0x0000000010000000";
        const string listObj  = "0x0000000012340000";
        const string itemsArr = "0x0000000020001000";

        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new() { Name = "ids_",
                    Type = "System.Collections.Generic.List`1<System.Int32>",
                    Offset = 0x10, Address = "0x0000000010000010", Ptr = listObj },
        });

        // Exact 4-byte little-endian hex for 0x20001000 (8 hex chars).
        live.AddMemory(HexAdd(listObj, 0x8), "00100020");
        live.AddArray(itemsArr, new WalkArrayResult
        {
            Length = 2, Count = 2, IsPointer = false, ElementSize = 4,
            DataAddress = "0x0000000020001010",
            ElementClassName = "Int32",
            Elements = new List<WalkedArrayElement>
            {
                new() { Index = 0, Address = "0x0000000020001010", Value = Json("42") },
                new() { Index = 1, Address = "0x0000000020001014", Value = Json("99") },
            },
        });

        var options = new ExportOptions(
            DrilldownDepth: 3, ArrayLimit: 16, CollapsePointerNodes: true,
            LiveData: true, PointerSize: 4);

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            options, live, TestContext.Current.CancellationToken);

        Assert.Equal(4, live.LastReadMemorySize);
        Assert.DoesNotContain("(walk failed)", xml);
        Assert.DoesNotContain("&lt;empty&gt;", xml);
        Assert.Contains("[0]", xml);
        Assert.Contains("[1]", xml);
        Assert.Contains("<Address>+10</Address>", xml);   // slot 0: dataOff (0x10)
        Assert.Contains("<Address>+14</Address>", xml);   // slot 1: dataOff + 4
    }

    [Fact]
    public async Task RenderLive_Dictionary_MissingPairIndex_FallsBackToPointerLeaf()
    {
        // Older DLL responses without per-pair `index` must fall back to a
        // pointer leaf rather than stacking every pair onto Entry[0].
        const string baseAddr = "0x000000000000B900";
        var live = new FakeLive();
        live.AddInstance(baseAddr, new List<WalkedField>
        {
            new()
            {
                Name = "legacy_dict",
                Type = "System.Collections.Generic.Dictionary<System.String,System.Int32>",
                Offset = 0x20, Address = "0x000000000000B920",
                Dict = true, DictCount = 2,
                DictEntriesOffset = 0x10, DictDataOffset = 0x20, DictStride = 0x18,
                Fields = new List<WalkedField>
                {
                    new() { Name = "[a]", Type = "System.Int32", Offset = 0x10, Index = null, Value = Json("1") },
                    new() { Name = "[b]", Type = "System.Int32", Offset = 0x10, Index = null, Value = Json("2") },
                },
            },
        });

        string xml = await CeXmlExporter.RenderAsync(
            baseAddr, RootClass(), ancestors: null, "Assembly-CSharp",
            ExportOptions.Defaults with { LiveData = true, DrilldownDepth = 2 },
            live, TestContext.Current.CancellationToken);

        Assert.Contains("legacy_dict", xml);
        Assert.DoesNotContain("[a]", xml);
        Assert.DoesNotContain("[b]", xml);
    }
}
