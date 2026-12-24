// ExporterInheritedFieldsTests — a class the structure exporters drill into shows the
// fields of the game's own base classes, and says so when it cannot.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class ExporterInheritedFieldsTests
{
    private sealed class Lookup : IClassInfoLookup
    {
        private readonly Dictionary<(string, string), GetClassInfoResult> _map = new();
        public List<string> Asked { get; } = new();

        public Lookup Add(string ns, string name, ClassRef? parent, params FieldEntry[] fields)
        {
            _map[(ns, name)] = new GetClassInfoResult { Namespace = ns, Name = name, Parent = parent, Fields = fields.ToList() };
            return this;
        }

        public Task<GetClassInfoResult?> GetClassInfoAsync(
            string assembly, string @namespace, string name, CancellationToken ct = default)
        {
            Asked.Add($"{@namespace}.{name}");
            return Task.FromResult(_map.GetValueOrDefault((@namespace, name)));
        }
    }

    private static FieldEntry F(string name, string type, int offset) => new() { Name = name, Type = type, Offset = offset };
    private static ClassRef Ref(string ns, string name) => new() { Namespace = ns, Name = name };

    private static Lookup Game() => new Lookup()
        .Add("Game", "Boss", Ref("Game", "Enemy"), F("loot", "System.Int32", 0x40))
        .Add("Game", "Enemy", Ref("Game", "Character"), F("rage", "Game.Unknown", 0x20))
        .Add("Game", "Character", Ref("UnityEngine", "MonoBehaviour"), F("hp", "System.Int32", 0x18), F("mp", "System.Int32", 0x24));

    private static GetClassInfoResult Root(string type) => new()
    {
        Namespace = "Game", Name = "Spawner", Fields = new List<FieldEntry> { F("boss", type, 0x10) },
    };

    private static ExportOptions Opts => ExportOptions.Defaults with
    {
        LiveData = false, PointerSize = 8, DrilldownDepth = 2, ArrayLimit = 2, VerboseDescription = true,
    };

    private static async Task<(XDocument, ExportReport)> RenderAsync(bool csx, string type, Lookup lookup)
    {
        var report = new ExportReport();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string xml = csx
            ? await CsxExporter.RenderAsync(Root(type), null, "Asm", Opts, lookup, report: report, ct: ct)
            : await CeXmlExporter.RenderAsync("0x0", Root(type), null, "Asm", Opts, lookup, report: report, ct: ct);
        return (XDocument.Parse(xml), report);
    }

    private static string[] Leaves(XDocument doc, bool csx, params string[] names)
    {
        IEnumerable<string> all = csx
            ? doc.Descendants("Element").Select(e => (string)e.Attribute("Description")!)
            : doc.Descendants("CheatEntry").Select(e => ((string)e.Element("Description")!).Trim('"'));
        return all.Select(d => names.FirstOrDefault(n => d.Split(' ', ':')[0] == n)).OfType<string>().ToArray();
    }

    [Theory]
    [InlineData(true,  "Game.Boss",   1)]
    [InlineData(false, "Game.Boss",   1)]
    [InlineData(true,  "Game.Boss[]", 2)]
    [InlineData(false, "Game.Boss[]", 2)]
    public async Task ADrilledClass_ListsInheritedFieldsFirst(bool csx, string type, int copies)
    {
        Lookup lookup = Game();
        (XDocument doc, _) = await RenderAsync(csx, type, lookup);
        string[] one = { "hp", "mp", "rage", "loot" };
        Assert.Equal(Enumerable.Repeat(one, copies).SelectMany(x => x), Leaves(doc, csx, one));
        Assert.DoesNotContain(lookup.Asked, a => a.StartsWith("UnityEngine."));
    }

    [Fact]
    public async Task Csx_TheStructureCoversTheWholeObject()
    {
        Lookup lookup = new Lookup()
            .Add("Game", "Boss", Ref("Game", "Character"))
            .Add("Game", "Character", null, F("hp", "System.Int32", 0x18));
        (XDocument doc, _) = await RenderAsync(csx: true, "Game.Boss", lookup);
        XElement boss = doc.Descendants("Structure").Single(s => ((string)s.Attribute("Name")!).Contains("Boss"));
        Assert.Equal("28", (string?)boss.Attribute("AutoCreateStructsize"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABaseClassThatIsNotFound_IsReported(bool csx)
    {
        Lookup lookup = new Lookup().Add("Game", "Boss", Ref("Game", "Elsewhere"), F("loot", "System.Int32", 0x40));
        (XDocument doc, ExportReport report) = await RenderAsync(csx, "Game.Boss", lookup);
        Assert.Equal(new[] { "loot" }, Leaves(doc, csx, "loot"));
        Assert.Contains("Game.Elsewhere", report.UnresolvedTypes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGenericBase_IsReported_NotGuessed_AndItsOwnBasesAreListed(bool csx)
    {
        Lookup lookup = new Lookup()
            .Add("Game", "Boss", Ref("Game", "Pooled`1"), F("loot", "System.Int32", 0x40))
            .Add("Game", "Pooled`1", Ref("Game", "Character"), F("owner", "T", 0))
            .Add("Game", "Character", null, F("hp", "System.Int32", 0x18));
        (XDocument doc, ExportReport report) = await RenderAsync(csx, "Game.Boss", lookup);
        Assert.Equal(new[] { "hp", "loot" }, Leaves(doc, csx, "hp", "owner", "loot"));
        Assert.Contains("Game.Pooled`1", report.UnresolvedTypes);
    }

    [Theory]
    [InlineData("csx")]
    [InlineData("xml")]
    [InlineData("header")]
    public async Task AGenericBaseOfTheRoot_IsReported_AndNotWritten(string format)
    {
        var bases = new List<GetClassInfoResult>
        {
            new() { Namespace = "Game", Name = "Character", Fields = new List<FieldEntry> { F("hp", "System.Int32", 0x18) } },
            new() { Namespace = "Game", Name = "Pooled`1",  Fields = new List<FieldEntry> { F("owner", "System.Int32", 0) } },
        };
        GetClassInfoResult root = new()
            { Namespace = "Game", Name = "Boss", Fields = new List<FieldEntry> { F("loot", "System.Int32", 0x40) } };
        var report = new ExportReport();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string text = format switch
        {
            "csx" => await CsxExporter.RenderAsync(root, bases, "Asm", Opts, new Lookup(), report: report, ct: ct),
            "xml" => await CeXmlExporter.RenderAsync("0x0", root, bases, "Asm", Opts, new Lookup(), report: report, ct: ct),
            _     => await SdkHeaderExporter.RenderAsync(root, bases, "Asm", Opts, new Lookup(), report: report, ct: ct),
        };
        Assert.Contains("hp", text);
        Assert.Contains("loot", text);
        Assert.DoesNotContain("owner", text);
        Assert.Contains("Game.Pooled`1", report.UnresolvedTypes);
    }

    [Theory]
    [InlineData("csx")]
    [InlineData("xml")]
    [InlineData("header")]
    public async Task AGenericBaseWithALayout_IsWritten(string format)
    {
        // Mono lays a definition out as if T were a class.
        static GetClassInfoResult Base(bool open) => new()
        {
            Namespace = "Game", Name = "Singleton`1", LayoutOpen = open,
            Fields = new List<FieldEntry>
            {
                new() { Name = "_instance", Type = "T", Static = true },
                F("delay", "System.Single", 0x18),
            },
        };
        GetClassInfoResult root = new()
            { Namespace = "Game", Name = "Boss", Fields = new List<FieldEntry> { F("loot", "System.Int32", 0x40) } };
        foreach (bool open in new[] { false, true })
        {
            var report = new ExportReport();
            CancellationToken ct = TestContext.Current.CancellationToken;
            var bases = new List<GetClassInfoResult> { Base(open) };
            string text = format switch
            {
                "csx" => await CsxExporter.RenderAsync(root, bases, "Asm", Opts, new Lookup(), report: report, ct: ct),
                "xml" => await CeXmlExporter.RenderAsync("0x0", root, bases, "Asm", Opts, new Lookup(), report: report, ct: ct),
                _     => await SdkHeaderExporter.RenderAsync(root, bases, "Asm", Opts, new Lookup(), report: report, ct: ct),
            };
            Assert.Contains("delay", text);
            Assert.Empty(report.UnresolvedTypes);
            Assert.Equal(open, report.ParameterLayouts.Contains("Game.Singleton`1"));
            Assert.Equal(open, report.Summary.Contains("Game.Singleton`1"));
        }
    }

    [Fact]
    public void AGenericBaseWithoutInstanceFields_LeavesNothingOut()
    {
        var report = new ExportReport();
        var bases = new List<GetClassInfoResult>
        {
            new() { Namespace = "Game", Name = "Singleton`1", LayoutOpen = true,
                    Fields = new List<FieldEntry> { new() { Name = "_instance", Type = "T", Static = true } } },
        };
        Assert.Single(TemplateExportHelpers.WithKnownLayout(bases, report)!);
        Assert.Empty(report.Summary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AParentCycle_Ends(bool csx)
    {
        Lookup lookup = new Lookup()
            .Add("Game", "Boss", Ref("Game", "Enemy"), F("loot", "System.Int32", 0x40))
            .Add("Game", "Enemy", Ref("Game", "Boss"), F("rage", "System.Int32", 0x20));
        (XDocument doc, _) = await RenderAsync(csx, "Game.Boss", lookup);
        Assert.Contains("loot", Leaves(doc, csx, "loot"));
    }
}
