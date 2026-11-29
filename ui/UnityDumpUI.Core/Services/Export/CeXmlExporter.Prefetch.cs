// CeXmlExporter.Prefetch.cs — batch walks for the live CE XML render.
//
// The emitter is depth first and walks an object when it reaches it. Before it emits a list
// of siblings it knows which of them it will walk, so it asks for those in one round trip,
// and, while a bound of kept results allows, for the next breadth levels below them too. The
// emitter itself is unchanged: its walk calls find the result here, and whatever is missing
// (an older DLL, a batch that stopped early, a name retry) is a single walk as before.
//
// PlanWalk is the emitter's own decision about one field and must not ask for more than it
// walks: a needless walk is a needless entry into the game's runtime.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Core.Services.Export;

/// <summary>Walk results fetched ahead of use. Each is handed out as often as it was asked for.</summary>
internal sealed class WalkPrefetch
{
    /// <summary>Items per round trip; below the DLL's own limit.</summary>
    internal const int BatchItems = 64;

    /// <summary>Results kept for later. Past it only the siblings about to be emitted are fetched.</summary>
    internal const int MaxKept = 512;

    private readonly IBatchWalkSource? _source;
    private readonly Dictionary<WalkRequest, (WalkInstanceResult Result, int Uses)> _kept = new();
    private bool _off;

    public WalkPrefetch(IBatchWalkSource? source) => _source = source;

    public bool Enabled => !_off && _source is { CanWalkInstances: true };

    public int Kept => _kept.Count;

    public bool TryTake(WalkRequest request, out WalkInstanceResult result)
    {
        if (!_kept.TryGetValue(request, out (WalkInstanceResult Result, int Uses) e))
        {
            result = null!;
            return false;
        }
        result = e.Result;
        if (e.Uses > 1) _kept[request] = (e.Result, e.Uses - 1);
        else _kept.Remove(request);
        return true;
    }

    /// <summary>Make every request available for as many uses as it occurs here. A level above
    /// may have asked for it already, so a kept result is not given more uses than that. The
    /// result of the same index; null where none came, which leaves that one to a single
    /// walk.</summary>
    public async Task<WalkInstanceResult?[]> FetchAsync(IReadOnlyList<WalkRequest> requests, CancellationToken ct)
    {
        var results = new WalkInstanceResult?[requests.Count];
        var missing = new List<WalkRequest>();
        var asked   = new Dictionary<WalkRequest, int>();
        foreach (WalkRequest r in requests)
        {
            int n = asked.GetValueOrDefault(r);
            if (n == 0 && !_kept.ContainsKey(r)) missing.Add(r);
            asked[r] = n + 1;
        }

        int done = 0;
        while (done < missing.Count && Enabled)
        {
            ct.ThrowIfCancellationRequested();
            List<WalkRequest> batch = missing.GetRange(done, Math.Min(BatchItems, missing.Count - done));
            IReadOnlyList<WalkInstanceResult> got;
            try
            {
                got = await _source!.WalkInstancesAsync(batch, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex))
            {
                _off = true;   // not served, or refused: single walks say what is wrong
                break;
            }
            int n = Math.Min(got.Count, batch.Count);
            if (n == 0) break;   // cancelled on the other side
            for (int i = 0; i < n; ++i)
                if (got[i] is { } w) _kept[batch[i]] = (w, asked[batch[i]]);
            done += n;
        }

        for (int i = 0; i < requests.Count; ++i)
        {
            if (!_kept.TryGetValue(requests[i], out (WalkInstanceResult Result, int Uses) e)) continue;
            _kept[requests[i]] = (e.Result, Math.Max(e.Uses, asked[requests[i]]));
            results[i] = e.Result;
        }
        return results;
    }
}

public static partial class CeXmlExporter
{
    /// <summary>One walk the emitter is going to make; its fields are emitted at
    /// <see cref="ChildDepth"/>.</summary>
    private sealed record PlannedWalk(WalkRequest Request, int ChildDepth);

    /// <summary>The walk <see cref="EmitWalkedFieldLiveAsync"/> starts with for
    /// <paramref name="f"/> at <paramref name="depth"/>; null when it makes none. A cycle inside
    /// the levels being planned asks only for what is kept already, so <paramref name="visited"/>
    /// alone guards.</summary>
    private static PlannedWalk? PlanWalk(
        WalkedField f, string? assemblyName, ExportOptions options,
        HashSet<string> visited, int depth)
    {
        if (depth >= options.DrilldownDepth || IsEngineInternalType(f.Type)) return null;
        string key;
        WalkRequest request;
        switch (InstanceFieldClassifier.Classify(f, IsPointerValue(f)))
        {
            case WalkedFieldKind.PointerToClass when !IsFrameworkReferenceType(f.Type):
                key     = f.Ptr!;
                request = WalkRequest.FromHeader(f.Ptr!);
                break;
            case WalkedFieldKind.ValueStruct
                when !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(f.Type)
                     && !string.IsNullOrEmpty(f.Address)
                     && InstanceFieldClassifier.TryParseClassName(f.Type, out string ns, out string name):
                key     = StructCycleKey(f.Address!, ns, name);
                request = new WalkRequest(f.Address!, BuildExportAssemblyCandidates(assemblyName, ns)[0], ns, name);
                break;
            default:
                return null;
        }
        return visited.Contains(key) ? null : new PlannedWalk(request, depth + 1);
    }

    private static string StructCycleKey(string address, string ns, string name) => $"{address}!{ns}.{name}";

    /// <summary>The batch walks of one list of siblings, fetched as the emitter gets to them.</summary>
    private sealed class SiblingWalks
    {
        private readonly WalkPrefetch _prefetch;
        private readonly List<(int Index, PlannedWalk Walk)> _planned;
        private readonly string? _assembly;
        private readonly ExportOptions _options;
        private readonly HashSet<string> _visited;
        private int _next;

        private SiblingWalks(
            WalkPrefetch prefetch, List<(int, PlannedWalk)> planned,
            string? assembly, ExportOptions options, HashSet<string> visited)
        {
            _prefetch = prefetch;
            _planned  = planned;
            _assembly = assembly;
            _options  = options;
            _visited  = visited;
        }

        /// <summary>Null when there is nothing to gain: no batch source, or fewer than two walks.</summary>
        public static SiblingWalks? For(
            ILiveExportSource live, int count, Func<int, PlannedWalk?> plan,
            string? assembly, ExportOptions options, HashSet<string> visited)
        {
            if (TemplateExportHelpers.PrefetchOf(live) is not { Enabled: true } prefetch) return null;
            var planned = new List<(int, PlannedWalk)>();
            for (int i = 0; i < count; ++i)
                if (plan(i) is { } w) planned.Add((i, w));
            return planned.Count < 2 ? null : new SiblingWalks(prefetch, planned, assembly, options, visited);
        }

        public static SiblingWalks? For(
            ILiveExportSource live, IReadOnlyList<WalkedField> fields,
            string? assembly, ExportOptions options, HashSet<string> visited, int depth)
            => For(live, fields.Count, i => PlanWalk(fields[i], assembly, options, visited, depth),
                   assembly, options, visited);

        /// <summary>Called before sibling <paramref name="index"/> is emitted.</summary>
        public async Task EnsureAsync(int index, CancellationToken ct)
        {
            if (_next >= _planned.Count || _planned[_next].Index > index || !_prefetch.Enabled) return;
            var level = new List<PlannedWalk>();
            while (_next < _planned.Count && level.Count < WalkPrefetch.BatchItems)
                level.Add(_planned[_next++].Walk);

            while (level.Count > 0)
            {
                WalkInstanceResult?[] results = await _prefetch
                    .FetchAsync(level.ConvertAll(w => w.Request), ct).ConfigureAwait(false);
                // The next breadth level, as far as results may be kept.
                var below = new List<PlannedWalk>();
                for (int i = 0; i < results.Length; ++i)
                {
                    if (results[i] is not { Fields: { } fields } r || !string.IsNullOrEmpty(r.Error)) continue;
                    foreach (WalkedField f in fields)
                    {
                        if (_prefetch.Kept + below.Count >= WalkPrefetch.MaxKept) break;
                        if (PlanWalk(f, _assembly, _options, _visited, level[i].ChildDepth) is { } w)
                            below.Add(w);
                    }
                }
                level = below;
            }
        }
    }

    /// <summary>Emit the fields of one object or struct, in order.</summary>
    private static async Task EmitWalkedFieldsLiveAsync(
        System.Text.StringBuilder sb, string indent, RenderState rs,
        List<WalkedField> fields, string? assemblyName, ExportOptions options,
        ILiveExportSource live, HashSet<string> visited, int depth, CancellationToken ct)
    {
        SiblingWalks? walks = SiblingWalks.For(live, fields, assemblyName, options, visited, depth);
        for (int i = 0; i < fields.Count; ++i)
        {
            if (rs.Full) return;
            if (walks is not null) await walks.EnsureAsync(i, ct).ConfigureAwait(false);
            await EmitWalkedFieldLiveAsync(sb, indent, rs, fields[i], assemblyName,
                                           options, live, visited, depth, ct,
                                           room: TemplateExportHelpers.RoomAt(fields, fields[i].Offset))
                .ConfigureAwait(false);
        }
    }
}
