// ExportBatchWalkTests.cs — batch walks change how the live export reads the game, not what
// it writes nor what it walks: every fixture is rendered over a source with and without
// them. Plus the walkInstances wire shape of BackendAdapter.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class ExportBatchWalkTests
{
    private const ulong Root = 0x10000;

    /// <summary>A generated object graph: pointers (shared, cyclic, broken), structs, arrays of
    /// both, lists, a dictionary and engine types.</summary>
    private class Graph : ILiveExportSource
    {
        private readonly Dictionary<string, WalkInstanceResult> _objects = new();
        private readonly Dictionary<string, WalkArrayResult> _arrays = new();
        private readonly Dictionary<string, ulong> _memory = new();
        public List<WalkRequest> Walks { get; } = new();
        public int Singles;
        public int ArrayWalks;

        /// <summary>Header walks fail, as on a runtime that cannot read an object's class.</summary>
        public bool NamesOnly;

        public Graph(int seed, int objects, int maxFields = 7)
        {
            var rng = new Random(seed);
            ulong At(int i) => Root + (ulong)i * 0x1000;
            for (int i = 0; i < objects; ++i)
            {
                var fields = new List<WalkedField>();
                int off = 0x10;
                int n = rng.Next(1, maxFields);
                for (int k = 0; k < n; ++k, off += 0x20)
                {
                    ulong at = At(i) + (ulong)off;
                    string name = $"f{i}_{k}";
                    ulong to = At(rng.Next(objects + 2));   // the last two are not mapped
                    switch (rng.Next(10))
                    {
                        case 0: case 1: case 2:
                            fields.Add(Ptr(name, "Game.Node", off, at, to)); break;
                        case 3:
                            fields.Add(Ptr(name, "UnityEngine.Transform", off, at, to)); break;
                        case 4:
                            fields.Add(new WalkedField { Name = name, Type = "Game.Rec", Offset = off, IsValueType = true, Address = Hex(at) });
                            _objects[Hex(at)] = new WalkInstanceResult
                            {
                                Namespace = "Game", Name = "Rec",
                                Fields = rng.Next(2) == 0
                                    ? new() { Int("x", 0), Int("y", 4) }
                                    : new() { Int("x", 0), Ptr("p", "Game.Node", 8, at + 8, to) },
                            };
                            break;
                        case 5:
                        {
                            bool pointers = rng.Next(2) == 0;
                            ulong arr = 0x9000_0000 + (ulong)(i * 64 + k) * 0x1000;
                            fields.Add(Ptr(name, pointers ? "Game.Node[]" : "Game.Rec[]", off, at, arr));
                            AddArray(arr, pointers, rng, At, objects);
                            break;
                        }
                        case 6:
                        {
                            ulong list = 0xA000_0000 + (ulong)(i * 64 + k) * 0x1000, arr = list + 0x800;
                            fields.Add(Ptr(name, "System.Collections.Generic.List<Game.Node>", off, at, list));
                            _memory[Hex(list + 0x10)] = arr;
                            AddArray(arr, pointers: true, rng, At, objects);
                            break;
                        }
                        case 7:
                            fields.Add(new WalkedField
                            {
                                Name = name, Type = "System.Collections.Generic.Dictionary<System.Int32,Game.Node>", Offset = off,
                                Address = Hex(at), Ptr = Hex(0xB000_0000), Dict = true, DictCount = 3, DictEntriesOffset = 0x18,
                                DictDataOffset = 0x20, DictStride = 0x18,
                                Fields = Enumerable.Range(0, 3).Select(q =>
                                {
                                    WalkedField p = Ptr($"[{q}]", "Game.Node", 0x10, at + (ulong)q, At(rng.Next(objects)));
                                    p.Index = q;
                                    return p;
                                }).ToList(),
                            });
                            break;
                        default:
                            fields.Add(Int(name, off)); break;
                    }
                }
                _objects[Hex(At(i))] = new WalkInstanceResult
                {
                    Namespace = "Game", Name = i % 5 == 0 ? "Sub" : "Node", PointerSize = 8, Fields = fields,
                };
            }
        }

        private void AddArray(ulong arr, bool pointers, Random rng, Func<int, ulong> at, int objects)
        {
            int n = rng.Next(1, 6);
            _arrays[Hex(arr)] = new WalkArrayResult
            {
                Length = (ulong)n, Count = n, IsPointer = pointers, ElementSize = pointers ? 8 : 16,
                ElementClassName = pointers ? "Node" : "Rec", DataAddress = Hex(arr + 0x20),
                Elements = Enumerable.Range(0, n).Select(i =>
                {
                    ulong slot = arr + 0x20 + (ulong)i * 16;
                    if (!pointers) _objects[Hex(slot)] = new WalkInstanceResult { Fields = new() { Int("a", 0), Ptr("n", "Game.Node", 8, slot + 8, at(rng.Next(objects))) } };
                    return new WalkedArrayElement
                    {
                        Index = i, Address = Hex(slot),
                        Ptr = pointers ? (rng.Next(5) == 0 ? Hex(0) : Hex(at(rng.Next(objects)))) : null,
                    };
                }).ToList(),
            };
        }

        public static string Hex(ulong a) => $"0x{a:X16}";
        private static WalkedField Ptr(string name, string type, int off, ulong at, ulong to)
            => new() { Name = name, Type = type, Offset = off, Address = Hex(at), Ptr = Hex(to) };
        private static WalkedField Int(string name, int off)
            => new() { Name = name, Type = "System.Int32", Offset = off, Value = JsonDocument.Parse("5").RootElement.Clone() };

        protected WalkInstanceResult Answer(WalkRequest r)
        {
            Walks.Add(r);
            if (r.Name is null && NamesOnly) return new WalkInstanceResult { Error = "no header" };
            return _objects.TryGetValue(r.Address, out WalkInstanceResult? o) ? o : new WalkInstanceResult { Error = "unreadable" };
        }

        public Task<GetClassInfoResult?> GetClassInfoAsync(string a, string ns, string n, CancellationToken ct = default)
            => Task.FromResult<GetClassInfoResult?>(n switch
            {
                "Node" or "Sub" => new GetClassInfoResult
                {
                    Namespace = "Game", Name = n, Parent = new ClassRef { Namespace = "System", Name = "Object" },
                    Fields = new() { new FieldEntry { Name = "a", Type = "System.Int32", Offset = 0x10 } },
                },
                "Rec" => new GetClassInfoResult
                {
                    Namespace = "Game", Name = n, Parent = new ClassRef { Namespace = "System", Name = "ValueType" },
                    Fields = new() { new FieldEntry { Name = "a", Type = "System.Int64", Offset = 0x10 }, new FieldEntry { Name = "b", Type = "System.Int64", Offset = 0x18 } },
                },
                _ => null,
            });
        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => Task.FromResult(_memory.TryGetValue(address, out ulong v)
                ? new ReadMemoryResult { Hex = Convert.ToHexString(BitConverter.GetBytes(v)) }
                : new ReadMemoryResult { Error = "unmapped" });
        public Task<WalkArrayResult> WalkArrayAsync(string a, string? et, int? l, int? es, string? ea, string? en,
                                                    string? em, CancellationToken ct = default)
        {
            ArrayWalks++;
            return Task.FromResult(_arrays.TryGetValue(a, out WalkArrayResult? r) ? r : new WalkArrayResult { Error = "no array" });
        }
        public Task<WalkInstanceResult> WalkInstanceAsync(string a, string asm, string? ns, string n, CancellationToken ct = default)
        {
            Singles++;
            return Task.FromResult(Answer(new WalkRequest(a, asm, ns, n)));
        }
        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string a, CancellationToken ct = default)
        {
            Singles++;
            return Task.FromResult(Answer(WalkRequest.FromHeader(a)));
        }
    }

    private sealed class BatchGraph : Graph, IBatchWalkSource
    {
        public BatchGraph(int seed, int objects, int maxFields = 7) : base(seed, objects, maxFields) { }
        public bool CanWalkInstances { get; set; } = true;
        public List<int> Batches { get; } = new();

        /// <summary>How many of a batch's items the server answers.</summary>
        public Func<int, int> Answered { get; set; } = n => n;
        public Exception? Throws { get; set; }

        public Task<IReadOnlyList<WalkInstanceResult>> WalkInstancesAsync(IReadOnlyList<WalkRequest> items, CancellationToken ct = default)
        {
            Batches.Add(items.Count);
            if (Throws is not null) return Task.FromException<IReadOnlyList<WalkInstanceResult>>(Throws);
            return Task.FromResult<IReadOnlyList<WalkInstanceResult>>(
                items.Take(Answered(items.Count)).Select(Answer).ToList());
        }
    }

    private static Task<string> Render(ILiveExportSource live, ExportOptions options, ExportReport? report = null)
        => CeXmlExporter.RenderAsync(
            Graph.Hex(Root), new GetClassInfoResult { Namespace = "Game", Name = "Node" }, null, "Assembly-CSharp",
            options with { LiveData = true, ArrayLimit = 8, MaxOutputChars = 3_000_000 }, live,
            TestContext.Current.CancellationToken, report: report);

    public static TheoryData<int, int, bool> Cases()
    {
        var d = new TheoryData<int, int, bool>();
        for (int seed = 1; seed <= 6; ++seed)
            for (int variant = 0; variant < 4; ++variant)
            {
                d.Add(seed, variant, false);
                d.Add(seed, variant, true);
            }
        return d;
    }

    private static ExportOptions Variant(int v) => ExportOptions.Defaults with
    {
        DrilldownDepth       = v == 0 ? 1 : 4,
        FlattenValueStructs  = v == 2,
        CollapseLeafPointers = v == 2,
        CollapseChain        = v == 2,
        FillEmptyArraySlots  = v == 3,
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task OutputAndWalks_AreTheSame_WithAndWithoutBatches(int seed, int variant, bool namesOnly)
    {
        var plain = new Graph(seed, 25) { NamesOnly = namesOnly };
        var batch = new BatchGraph(seed, 25) { NamesOnly = namesOnly };
        ExportReport a = new(), b = new();
        string expected = await Render(plain, Variant(variant), a);
        ILiveExportSource live = TemplateExportHelpers.Memoize(batch);
        string actual   = await Render(live, Variant(variant), b);

        Assert.Equal(expected, actual);
        Assert.Equal(a.Summary, b.Summary);
        Assert.Equal(plain.ArrayWalks, batch.ArrayWalks);
        // Nothing is walked that the emitter would not walk, and never more often than it would.
        Dictionary<WalkRequest, int> allowed = plain.Walks.GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        if (a.Stopped) return;   // a batch may hold the few walks past the bound
        foreach (IGrouping<WalkRequest, WalkRequest> g in batch.Walks.GroupBy(w => w))
            Assert.InRange(g.Count(), 1, allowed.GetValueOrDefault(g.Key));
        Assert.Equal(allowed.Count, batch.Walks.Distinct().Count());
        Assert.Equal(0, TemplateExportHelpers.PrefetchOf(live)!.Kept);   // and all of it was used
    }

    [Fact]
    public async Task DeepExport_TakesAThirdOfTheRoundTripsOrLess()
    {
        ExportOptions options = ExportOptions.Defaults with { DrilldownDepth = 3 };
        int singles = 0, trips = 0;
        for (int seed = 1; seed <= 12; ++seed)
        {
            var plain = new Graph(seed, 60, maxFields: 16);
            var batch = new BatchGraph(seed, 60, maxFields: 16);
            ExportReport report = new();
            string expected = await Render(plain, options, report);
            Assert.False(report.Stopped);
            Assert.Equal(expected, await Render(batch, options));
            singles += plain.Singles;
            trips   += batch.Singles + batch.Batches.Count;
            Assert.All(batch.Batches, n => Assert.InRange(n, 1, WalkPrefetch.BatchItems));
        }
        Assert.True(trips * 3 < singles, $"{trips} round trips against {singles}");
    }

    [Fact]
    public async Task PartialReplies_AreResentAndTheOutputIsTheSame()
    {
        ExportOptions options = Variant(1);
        string expected = await Render(new Graph(4, 40), options);
        foreach (Func<int, int> answered in new Func<int, int>[] { n => Math.Min(n, 3), _ => 1, _ => 0, n => n + 5 })
        {
            var batch = new BatchGraph(4, 40) { Answered = answered };
            Assert.Equal(expected, await Render(batch, options));
        }
    }

    [Fact]
    public async Task OlderDllOrFailingCommand_FallsBackToSingleWalks()
    {
        ExportOptions options = Variant(1);
        string expected = await Render(new Graph(4, 40), options);

        var old = new BatchGraph(4, 40) { CanWalkInstances = false };
        Assert.Equal(expected, await Render(old, options));
        Assert.Empty(old.Batches);

        var refusing = new BatchGraph(4, 40) { Throws = new PipeProtocolException("Pipe error -32601: unknown cmd") };
        Assert.Equal(expected, await Render(refusing, options));
        Assert.Single(refusing.Batches);   // one refusal is enough

        foreach (Exception fatal in new Exception[] { new PipeDisconnectedException("gone"), new OperationCanceledException() })
        {
            var gone = new BatchGraph(4, 40) { Throws = fatal };
            await Assert.ThrowsAsync(fatal.GetType(), () => Render(gone, options));
        }
    }

    [Fact]
    public async Task KeptResults_AreBounded()
    {
        var source = new BatchGraph(4, 40);
        var prefetch = new WalkPrefetch(source);
        WalkRequest[] many = Enumerable.Range(0, 200).Select(i => WalkRequest.FromHeader(Graph.Hex((ulong)i + 1))).ToArray();
        WalkInstanceResult?[] r = await prefetch.FetchAsync(many.Concat(many.Take(1)).ToArray(), TestContext.Current.CancellationToken);
        Assert.All(r, Assert.NotNull);
        Assert.Equal(new[] { 64, 64, 64, 8 }, source.Batches);
        // The one asked for twice is handed out twice, the others once.
        Assert.True(prefetch.TryTake(many[0], out _) && prefetch.TryTake(many[0], out _) && !prefetch.TryTake(many[0], out _));
        Assert.True(prefetch.TryTake(many[1], out _) && !prefetch.TryTake(many[1], out _));
        Assert.Equal(198, prefetch.Kept);
    }

    // ---- Wire ------------------------------------------------------------

    [Fact]
    public async Task BackendAdapter_SendsItemsOfWalkInstance_AndReadsResultsInOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(new[]
        {
            """{"backend":"mono","commands":["handshake","walkInstance","walkInstances"]}""",
            """{"requested":3,"count":2,"stop":"time","results":[{"address":"0x1","name":"Node","pointer_size":8,"fields":[{"name":"hp","type":"System.Int32","offset":16,"value":7}]},{"error":"unreadable"}]}""",
            """{"error":"mono runtime not resolved"}""",
        }, ct);
        Assert.False(fp.Adapter.CanWalkInstances);   // not before a handshake said so
        await fp.Adapter.HandshakeAsync(ct);
        Assert.True(fp.Adapter.CanWalkInstances);

        IReadOnlyList<WalkInstanceResult> r = await fp.Adapter.WalkInstancesAsync(new[]
        {
            WalkRequest.FromHeader("0x1"), new WalkRequest("0x2", "Asm", "", "Rec"), WalkRequest.FromHeader("0x3"),
        }, ct);
        Assert.Equal(2, r.Count);
        Assert.Equal(("hp", 8), (r[0].Fields![0].Name, r[0].PointerSize));
        Assert.Equal("unreadable", r[1].Error);
        await Assert.ThrowsAsync<PipeProtocolException>(() => fp.Adapter.WalkInstancesAsync(new[] { WalkRequest.FromHeader("0x1") }, ct));

        List<string> sent = await fp.ServerTask;
        using JsonDocument doc = JsonDocument.Parse(sent[1]);
        Assert.Equal(PipeCommands.WalkInstances, doc.RootElement.GetProperty("cmd").GetString());
        JsonElement items = TeleportFakePipe.Params(sent[1]).GetProperty("items");
        Assert.Equal("""{"address":"0x1","klass_from_header_addr":"0x1"}""", items[0].GetRawText());
        Assert.Equal("""{"address":"0x2","assembly":"Asm","namespace":"","name":"Rec"}""", items[1].GetRawText());
    }

    [Fact]
    public async Task BackendAdapter_OlderDll_OrANewConnection_HasNoBatch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TeleportFakePipe fp = await TeleportFakePipe.StartAsync(new[]
        {
            """{"backend":"mono"}""",
            """{"backend":"mono","commands":["walkInstances"]}""",
        }, ct);
        await fp.Adapter.HandshakeAsync(ct);
        Assert.False(fp.Adapter.CanWalkInstances);
        await fp.Adapter.HandshakeAsync(ct);
        Assert.True(fp.Adapter.CanWalkInstances);
        await using var other = new PipeClient("DiscreteUITest_unused");
        fp.Adapter.ReplacePipe(other);
        Assert.False(fp.Adapter.CanWalkInstances);
    }
}
