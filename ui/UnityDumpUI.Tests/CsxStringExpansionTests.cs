// CsxStringExpansionTests.cs — a System.String in a Structure Dissect file is a pointer to
// the string object's length and text, in the form Cheat Engine 7.5 loads
// (StructuresFrm2.pas createFromXMLElement, CEFuncProc.pas StringToVariableType).

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class CsxStringExpansionTests
{
    private sealed class Lookup : IClassInfoLookup
    {
        public Dictionary<string, GetClassInfoResult> Classes { get; } = new();
        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult(Classes.TryGetValue($"{ns}.{n}", out GetClassInfoResult? c) ? c : null);
    }

    private static FieldEntry F(string name, string type, int offset)
        => new() { Name = name, Type = type, Offset = offset };

    private static GetClassInfoResult Class(string name, string parent, params FieldEntry[] fields)
        => new()
        {
            Namespace = "Game", Name = name, Fields = fields.ToList(),
            Parent = new ClassRef { Namespace = "System", Name = parent },
        };

    private static async Task<XDocument> Render(GetClassInfoResult c, ExportOptions options, Lookup? lookup = null)
        => XDocument.Parse(await CsxExporter.RenderAsync(
            c, null, "Assembly-CSharp", options, lookup ?? new Lookup(), TestContext.Current.CancellationToken));

    private static XElement Element(XContainer doc, string desc)
        => doc.Descendants("Element").First(e => ((string)e.Attribute("Description")!).StartsWith(desc));

    /// <summary>The attributes CE converts with strtoint / requires, and the vartypes it knows.</summary>
    private static void AssertLoads(XDocument doc)
    {
        var known = new HashSet<string> { "Byte", "2 Bytes", "4 Bytes", "8 Bytes", "Float", "Double",
                                          "Array of byte", "Pointer", "String", "Unicode String" };
        foreach (XElement e in doc.Descendants("Element"))
        {
            Assert.Contains((string)e.Attribute("Vartype")!, known);
            Assert.True((int)e.Attribute("Bytesize")! > 0);
            Assert.Equal(((int)e.Attribute("Offset")!).ToString("X8"), (string)e.Attribute("OffsetHex")!);
            Assert.NotNull(e.Attribute("DisplayMethod"));
            if (e.Element("Structure") is not null) Assert.Equal("Pointer", (string)e.Attribute("Vartype")!);
        }
        // CE casts every child of <Elements> to an element.
        Assert.All(doc.Descendants("Elements"), es => Assert.All(es.Nodes(), n => Assert.True(
            n is XElement { Name.LocalName: "Element" } || n is XText { Value: var t } && t.Trim().Length == 0)));
        Assert.DoesNotContain(doc.DescendantNodes(), n => n is XComment);
    }

    private static void AssertString(XElement pointer, int ptr, int bytes)
    {
        Assert.Equal("Pointer", (string)pointer.Attribute("Vartype")!);
        Assert.Equal(ptr, (int)pointer.Attribute("Bytesize")!);
        XElement[] parts = pointer.Element("Structure")!.Element("Elements")!.Elements("Element").ToArray();
        Assert.Equal(2, parts.Length);
        Assert.Equal((2 * ptr, "4 Bytes", 4),
            ((int)parts[0].Attribute("Offset")!, (string)parts[0].Attribute("Vartype")!, (int)parts[0].Attribute("Bytesize")!));
        Assert.Equal((2 * ptr + 4, "Unicode String", bytes),
            ((int)parts[1].Attribute("Offset")!, (string)parts[1].Attribute("Vartype")!, (int)parts[1].Attribute("Bytesize")!));
        Assert.Equal(2 * ptr + 4 + bytes, (int)pointer.Element("Structure")!.Attribute("AutoCreateStructsize")!);
        Assert.Equal("0", (string)pointer.Element("Structure")!.Attribute("DoNotSaveLocal")!);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task StringField_IsAPointerToLengthAndText(int ptr)
    {
        XDocument doc = await Render(Class("Hero", "Object", F("name", "System.String", 2 * ptr), F("hp", "System.Int32", 3 * ptr)),
                                     ExportOptions.Defaults with { PointerSize = ptr });
        AssertString(Element(doc, "name"), ptr, 2 * 64);   // 64 characters of UTF-16, in bytes
        Assert.Equal(3 * ptr + 4, (int)doc.Root!.Element("Structure")!.Attribute("AutoCreateStructsize")!);
        AssertLoads(doc);
    }

    [Fact]
    public async Task MinimumStringLength_WidensTheTextWindow()
    {
        XDocument doc = await Render(Class("Hero", "Object", F("name", "System.String", 0x10)),
            ExportOptions.Defaults with { EnforceMinStringLength = true, MinStringLength = 200 });
        AssertString(Element(doc, "name"), 8, 400);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task StringsInListsArraysStructsAndObjects_AreExpandedWithinTheDepth(int ptr)
    {
        var lookup = new Lookup();
        lookup.Classes["Game.Rec"]  = Class("Rec", "ValueType", F("title", "System.String", 2 * ptr));
        lookup.Classes["Game.Item"] = Class("Item", "Object", F("label", "System.String", 2 * ptr));
        XDocument doc = await Render(
            Class("Hero", "Object", F("tags", "System.String[]", 0x20), F("notes", "System.Collections.Generic.List<System.String>", 0x28),
                  F("rec", "Game.Rec", 0x30), F("item", "Game.Item", 0x38)),
            ExportOptions.Defaults with { PointerSize = ptr, DrilldownDepth = 2, ArrayLimit = 2 }, lookup);

        Assert.Equal(6, doc.Descendants("Structure").Count(s => (string)s.Attribute("Name")! == "System.String"));
        XElement[] slots = doc.Descendants("Element").Where(e => ((string)e.Attribute("Description")!) == "[1] System.String").ToArray();
        Assert.Equal(2, slots.Length);
        Assert.All(slots, s => Assert.Equal(4 * ptr + ptr, (int)s.Attribute("Offset")!));
        Assert.All(slots, s => AssertString(s, ptr, 128));
        AssertString(Element(doc, "rec.title"), ptr, 128);
        AssertString(Element(doc, "label"), ptr, 128);
        AssertLoads(doc);
    }

    [Fact]
    public async Task DepthZero_AndTheSynchronousRender_StayFlatPointers()
    {
        GetClassInfoResult hero = Class("Hero", "Object", F("name", "System.String", 0x10));
        XDocument doc = await Render(hero, ExportOptions.Defaults with { DrilldownDepth = 0 });
        Assert.Null(Element(doc, "name").Element("Structure"));
        doc = XDocument.Parse(CsxExporter.Render(hero));
        Assert.Null(Element(doc, "name").Element("Structure"));
    }
}
