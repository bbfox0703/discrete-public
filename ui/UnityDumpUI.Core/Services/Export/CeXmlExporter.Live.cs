// CeXmlExporter.Live.cs — walkInstance-driven live CE XML emission.
//
// Addressing model (relative, UE5CEDumper-style) — 2026-05-30 rewrite:
//   The ENTIRE table carries exactly ONE absolute address: the root group's.
//   Every descendant is addressed RELATIVE to its parent's resolved address:
//     * scalar / enum / primitive  → <Address>+{offset}</Address>  (no Offsets)
//     * pointer field (class)      → group <Address>+{offset}</Address>
//                                     <Offsets><Offset>0</Offset></Offsets>
//                                     (CE dereferences *(parent+offset); the
//                                     children then offset from the target)
//     * inline value-type struct   → group <Address>+{offset}</Address>, NO
//                                     Offsets (struct lives inline at parent+off)
//     * System.String              → one String record +{offset} Offsets=[2*ptr+4]
//                                     (the first char), or with CollapseStrings off
//                                     a deref group Offsets=[0] → _stringLength
//                                     (4 Bytes @ +2*ptr) + _firstChar (@ +2*ptr+4)
//     * List<T> / T[]              → +{offset} Offsets=[0] (deref List/array obj);
//                                     List adds an inner _items group at +2*ptr
//                                     Offsets=[0] (→ inner T[]); elements offset
//                                     from the array data start (4*ptr + i*size).
//   Because nothing below the root is absolute, the user can swap the root
//   address for a CE symbol (e.g. an AOB-registered base) and the whole table
//   re-resolves for ANY instance of that class.
//
// Layout is still DISCOVERED live via walkInstance / walkInstanceFromHeader /
// walkArray (the same path the Inspector grid uses, so enums/strings/nested +
// generic classes all resolve), but only the RELATIVE offsets are emitted —
// the absolute addresses the walk returns are used solely to recurse, never
// written into the table.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Core.Services.Export;

/// <summary>An array that a collection object points to: the field that holds the pointer, its
/// type and its offset in the collection.</summary>
public sealed record InnerArray(string Name, string Type, int Offset);

public static partial class CeXmlExporter
{
    /// <summary>
    /// Emit one walkInstance-decoded field in live mode, addressed RELATIVE to
    /// its containing object (<c>+{f.Offset}</c>). Routes by the same
    /// <see cref="InstanceFieldClassifier"/> kind the Inspector uses. Cycle-
    /// detected on the concrete deref'd address; pointer/struct drilldown is
    /// bounded by <see cref="ExportOptions.DrilldownDepth"/>.
    /// <paramref name="room"/> is the distance to the next field: no leaf whose width is a
    /// guess is wider.
    /// </summary>
    private static async Task EmitWalkedFieldLiveAsync(
        StringBuilder sb, string indent, RenderState rs,
        WalkedField f, string? assemblyName, ExportOptions options,
        ILiveExportSource live, HashSet<string> visited,
        int currentDepth, CancellationToken ct,
        string? addrOverride = null, int room = int.MaxValue, string? name = null)
    {
        ct.ThrowIfCancellationRequested();
        if (rs.Full) return;
        string shown = name ?? f.Name;
        string desc = FieldDesc(shown, f.Type, options, f.Offset);
        // Normally a field is addressed RELATIVE to its parent (+offset). When
        // addrOverride is set (the "Copy CE field" standalone root), this node
        // uses that ABSOLUTE address instead so the entry stands on its own;
        // its drilldown children remain relative beneath it.
        string rel  = addrOverride ?? RelAddr(f.Offset);
        WalkedFieldKind kind = InstanceFieldClassifier.Classify(f, IsPointerValue(f));
        bool canDrill = currentDepth < options.DrilldownDepth;
        int ptrSize = TemplateExportHelpers.NormalizePointerSize(options.PointerSize);
        // Never recurse into Unity DOTS / native-backed / pointer types. They
        // are native-memory internals (SystemState*, UnsafeList<T>*,
        // NativeQueue<T>, EntityQuery, BlobAssetReference, JobHandle …), not
        // gameplay state. Recursing fans the walk out across the entire ECS
        // system graph — a storm of walkInstance + native-pointer derefs on the
        // Mono worker thread that CTDs the game (Core Keeper) — and produces
        // useless CE XML. Emit them as a watchable pointer leaf instead. Has no
        // effect on non-DOTS games (no such types).
        bool engineInternal = IsEngineInternalType(f.Type);

        // ---- Feature 2: a collection field with a null / empty handle is
        //      classified as a plain Leaf upstream (InstanceFieldClassifier Rule 2
        //      — no expand chevron in the Inspector). For CE export with fill on,
        //      route it through the collection emitter anyway so it can be
        //      templated from the element class's metadata (an unallocated "not
        //      loaded yet" list). Strings are excluded (handled just below); the
        //      framework skip is re-checked inside EmitCollectionLiveAsync.
        if (kind == WalkedFieldKind.Leaf && options.FillsArraySlots
            && !IsManagedString(f.Type)
            && (string.IsNullOrEmpty(f.Ptr) || f.Ptr == "0x0000000000000000")
            && !string.IsNullOrEmpty(f.Type)
            && InstanceFieldClassifier.TryParseCollectionType(f.Type!, out _, out _))
        {
            await EmitCollectionLiveAsync(sb, indent, rs, f, desc, rel, assemblyName,
                                          options, live, visited, currentDepth, ct)
                .ConfigureAwait(false);
            return;
        }

        // ---- String — always deref to the inline UTF-16 buffer (terminal, so
        //      not gated by depth), as one record or as the length / chars pair
        //      (CollapseStrings).
        if (kind == WalkedFieldKind.Leaf && IsManagedString(f.Type))
        {
            string slabel = options.VerboseDescription && f.String is not null
                ? $"{desc} = \"{f.String}\"" : desc;
            if (string.IsNullOrEmpty(f.Ptr) || f.Ptr == "0x0000000000000000")
            {
                // Null string handle — emit a plain pointer leaf so the slot is
                // still watchable, but no deref (would read garbage).
                EmitLeaf(sb, indent, rs, options.VerboseDescription ? slabel + "  <null>" : slabel,
                         vartype: PointerVartype(options), showAsHex: true, address: rel, offsets: null);
                return;
            }
            EmitStringDerefGroup(sb, indent, rs, slabel, rel, f.StringLength, options);
            return;
        }

        switch (kind)
        {
            // ---- Scalar leaf (primitive / enum-as-int / bool) at +offset.
            case WalkedFieldKind.Leaf:
            {
                if (f.IsEnum)
                    await EmitEnumLeafAsync(sb, indent, rs, desc, f, rel, offsets: null, room, assemblyName,
                                            live, ct).ConfigureAwait(false);
                else if (f.IsValueType)
                    await EmitInlineValueLeafAsync(sb, indent, rs, desc, f, rel, assemblyName,
                                                   options, live, ct).ConfigureAwait(false);
                else
                    EmitTypedValue(sb, indent, rs, desc, f.Type, rel, Math.Min(ptrSize, room), options);
                return;
            }

            // ---- Pointer-to-class — group +offset Offsets=[0]; recurse into
            //      the deref'd object via its header.
            case WalkedFieldKind.PointerToClass:
            {
                // Don't recurse into engine / framework REFERENCE objects
                // (UnityEngine.Transform → scene graph, GameObject → components,
                // UnityEvent → invocation lists, BCL internals). They explode
                // the export into hundreds of thousands of irrelevant rows and
                // aren't gameplay state — emit a watchable pointer leaf instead.
                // Game-namespace types (Assembly-CSharp / Pug.* / …) still
                // recurse; value structs (UnityEngine.Vector3) are unaffected
                // (different case → still expand to x/y/z).
                if (!canDrill || engineInternal || IsFrameworkReferenceType(f.Type)
                    || string.IsNullOrEmpty(f.Ptr) || f.Ptr == "0x0000000000000000")
                {
                    if (!engineInternal && !IsFrameworkReferenceType(f.Type)) rs.Report.DepthStops++;
                    EmitLeaf(sb, indent, rs, desc, vartype: PointerVartype(options),
                             showAsHex: true, address: rel, offsets: null);
                    return;
                }
                if (!visited.Add(f.Ptr!))
                {
                    rs.Report.Cycles++;
                    EmitLeaf(sb, indent, rs, options.VerboseDescription ? desc + "  (cycle elided)" : desc,
                             vartype: PointerVartype(options), showAsHex: true, address: rel, offsets: null);
                    return;
                }
                try
                {
                    // Collapse paths need the deref'd object's fields BEFORE deciding
                    // how to emit, so walk first when either is enabled. Otherwise fall
                    // straight through to the unchanged nested-group path.
                    if (options.CollapseLeafPointers || options.CollapseChain)
                    {
                        List<WalkedField>? kids = await WalkObjectByHeaderAsync(
                            f.Ptr!, assemblyName, options, live, f.Type, ct).ConfigureAwait(false);
                        if (kids is { Count: 0 })
                        {
                            OpenGroup(sb, indent, rs, desc, rel,
                                      offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                                      varType: null, showAsHex: true);
                            CloseGroup(sb, indent);
                            return;
                        }
                        if (kids is { Count: > 0 })
                        {
                            // Collapse pointer → a few scalar fields: one CE record each,
                            // <Address>+ptrOff</Address> <Offsets>[fieldOff]</Offsets>.
                            if (options.CollapseLeafPointers
                                && kids.Count <= Math.Clamp(options.CollapseLeafPointerMaxFields, 1,
                                                            ExportOptions.MaxCollapsedFields)
                                && kids.All(k => IsFlattenableScalarLive(k)
                                                 || (options.CollapseStrings && IsManagedString(k.Type))))
                            {
                                foreach (WalkedField kid in kids)
                                    await EmitCollapsedLeafPointerAsync(sb, indent, rs, f, shown, kid, options, rel,
                                                                        assemblyName, live, ct).ConfigureAwait(false);
                                return;
                            }
                            // Collapse a single-child pointer spine into one multi-level
                            // <Offsets> entry.
                            if (options.CollapseChain && kids.Count == 1 && IsFoldablePointerChild(kids[0]))
                            {
                                await EmitCollapsedChainAsync(sb, indent, rs, f, shown, kids, rel,
                                                              assemblyName, options, live, visited,
                                                              currentDepth, ct).ConfigureAwait(false);
                                return;
                            }
                            // Didn't qualify — emit the normal nested group from the
                            // already-walked children (no second walk).
                            OpenGroup(sb, indent, rs, desc, rel,
                                      offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                                      varType: null, showAsHex: true);
                            await EmitWalkedFieldsLiveAsync(sb, indent + "  ", rs, kids, assemblyName,
                                                            options, live, visited, currentDepth + 1, ct)
                                .ConfigureAwait(false);
                            CloseGroup(sb, indent);
                            return;
                        }
                        // Walk failed → fall through to the default path (which retries
                        // and degrades to an empty group, same as before).
                    }
                    OpenGroup(sb, indent, rs, desc, rel,
                              offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                              varType: null, showAsHex: true);
                    await EmitChildFieldsByHeaderAsync(sb, indent + "  ", rs, f.Ptr!,
                                                       assemblyName, options, live,
                                                       visited, currentDepth + 1, ct,
                                                       fallbackType: f.Type)
                        .ConfigureAwait(false);
                    CloseGroup(sb, indent);
                }
                finally { visited.Remove(f.Ptr!); }
                return;
            }

            // ---- Inline value-type struct — group +offset, NO Offsets (the
            //      struct storage IS at parent+offset). Walk it by name at its
            //      absolute storage address; children offset from the struct base.
            case WalkedFieldKind.ValueStruct:
            {
                // A framework value struct that ISN'T a small math/geometry/color
                // keeper (e.g. AsyncOperationHandle<T>, native handles) is opaque
                // engine bookkeeping — emit a leaf instead of fanning out its
                // internals (analysis: AsyncOperationHandle<Texture2D> alone was
                // ~20k rows / 1972 nodes). Game value structs + Vector3/Color/…
                // still expand.
                if (!canDrill || engineInternal || TemplateExportHelpers.IsOpaqueFrameworkValueStruct(f.Type)
                    || string.IsNullOrEmpty(f.Address))
                {
                    if (!canDrill && !engineInternal && !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(f.Type)
                        && UnityTypeMap.TryGetKnownMathComponents(f.Type) is null)
                        rs.Report.DepthStops++;
                    await EmitInlineValueLeafAsync(sb, indent, rs, desc, f, rel, assemblyName,
                                                   options, live, ct).ConfigureAwait(false);
                    return;
                }

                // Flatten path: walk the struct first so we can decide whether all
                // its members are flatten-eligible. Only entered when a flatten flag
                // is on; otherwise the default nested-group path below runs unchanged.
                if ((options.FlattenValueStructs || options.FlattenLeafRecords)
                    && InstanceFieldClassifier.TryParseClassName(f.Type, out string fvns, out string fvname))
                {
                    string fcycle = StructCycleKey(f.Address!, fvns, fvname);
                    if (visited.Add(fcycle))
                    {
                        try
                        {
                            List<WalkedField>? members = await WalkStructByNameAsync(
                                f.Address!, assemblyName, fvns, fvname, options, live, ct)
                                .ConfigureAwait(false);
                            if (members is { Count: > 0 })
                            {
                                bool flattenScalars = options.FlattenValueStructs
                                    && members.TrueForAll(IsFlattenableScalarLive);
                                bool flattenRecords = options.FlattenLeafRecords
                                    && members.TrueForAll(m => IsFlattenableLeafLive(m, allowStrings: true));
                                if (flattenScalars || flattenRecords)
                                {
                                    await EmitFlattenedStructLiveAsync(sb, indent, rs, f, shown, members, options, rel,
                                                                       assemblyName, live, ct).ConfigureAwait(false);
                                    return;   // finally removes fcycle
                                }
                                // Not flattenable — emit the normal nested group from the
                                // already-walked members (equivalent to EmitChildFieldsByName).
                                OpenGroup(sb, indent, rs, desc, rel,
                                          offsets: null, collapsed: options.CollapsePointerNodes,
                                          varType: null, showAsHex: true);
                                await EmitWalkedFieldsLiveAsync(sb, indent + "  ", rs, members, assemblyName,
                                                                options, live, visited, currentDepth + 1, ct)
                                    .ConfigureAwait(false);
                                CloseGroup(sb, indent);
                                return;
                            }
                        }
                        catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { /* fall through to default path */ }
                        finally { visited.Remove(fcycle); }
                    }
                }

                OpenGroup(sb, indent, rs, desc, rel,
                          offsets: null, collapsed: options.CollapsePointerNodes,
                          varType: null, showAsHex: true);
                if (InstanceFieldClassifier.TryParseClassName(f.Type, out string vns, out string vname))
                {
                    string cycleKey = StructCycleKey(f.Address!, vns, vname);
                    if (visited.Add(cycleKey))
                    {
                        await EmitChildFieldsByNameAsync(sb, indent + "  ", rs, f.Address!,
                                                         assemblyName, vns, vname, options,
                                                         live, visited, currentDepth + 1, ct)
                            .ConfigureAwait(false);
                        visited.Remove(cycleKey);
                    }
                }
                CloseGroup(sb, indent);
                return;
            }

            // ---- Collection (T[] / List<T>) — relative deref chain + per-slot.
            case WalkedFieldKind.Collection:
                await EmitCollectionLiveAsync(sb, indent, rs, f, desc, rel, assemblyName,
                                              options, live, visited, currentDepth, ct)
                    .ConfigureAwait(false);
                return;

            // ---- Dictionary<K,V> — relative deref chain (dict object → entries
            //      array) with each key→value pair emitted at its computed slot.
            case WalkedFieldKind.Dictionary:
                await EmitDictionaryLiveAsync(sb, indent, rs, f, desc, rel, assemblyName,
                                              options, live, visited, currentDepth, ct)
                    .ConfigureAwait(false);
                return;

            default:
                EmitLeaf(sb, indent, rs, desc,
                         vartype: PointerVartype(options), showAsHex: true, address: rel, offsets: null);
                return;
        }
    }

    private static bool IsPointerValue(WalkedField f)
        => !string.IsNullOrEmpty(f.Ptr) && f.Ptr != "0x0000000000000000"
           && !f.Value.HasValue && f.String is null;

    /// <summary>Emit an inline value that is not expanded as one record of its own size: the one
    /// the walk reports, else its class's. A built-in math struct still shows its
    /// components.</summary>
    private static async Task EmitInlineValueLeafAsync(
        StringBuilder sb, string indent, RenderState rs, string desc, WalkedField f, string rel,
        string? assemblyName, ExportOptions options, ILiveExportSource live, CancellationToken ct)
    {
        string? type = f.Type;
        int ptr = TemplateExportHelpers.NormalizePointerSize(options.PointerSize);
        string? scalar = null;
        int size = 0;
        if (!UnityTypeMap.Resolve(type, ptr).IsPointer)
        {
            scalar = type;
        }
        else if (!string.IsNullOrEmpty(type) && type.EndsWith("*", StringComparison.Ordinal))
        {
            size = ptr;   // an unmanaged pointer
        }
        else
        {
            TemplateExportHelpers.ClassResolver resolve =
                (cns, cname, rct) => ResolveClassInfoAsync(assemblyName, cns, cname, live, rct);
            TemplateExportHelpers.TypeClass tc = TemplateExportHelpers.WithShape(
                await TemplateExportHelpers.ClassifyAsync(type, assemblyName, ptr, resolve, ct).ConfigureAwait(false),
                isEnum: false, f.IsValueType, underlyingType: null, f.ValueSize ?? 0);
            scalar = tc.ScalarType;
            size = (await TemplateExportHelpers.LayoutOfAsync(
                tc, assemblyName, ptr, resolve, ct).ConfigureAwait(false)).SafeSize;
            if (scalar is null && size <= 0) rs.Report.Unresolved(type);
        }
        EmitTypedValue(sb, indent, rs, desc, scalar, rel, size, options);
    }

    /// <summary>True for Unity DOTS / native-backed / pointer types we must
    /// NOT recurse into during live export — they're native-memory internals,
    /// not gameplay state, and walking them explodes the walk across the ECS
    /// graph (CTD risk on the Mono worker thread) for no useful output.
    /// Covers pointer types (e.g. <c>SystemState*</c>, <c>UnsafeList&lt;T&gt;*</c>)
    /// and the Unity.Entities / Unity.Collections / Unity.Jobs / Unity.Burst
    /// namespaces (Entity, EntityQuery, EntityArchetype, BlobAssetReference,
    /// NativeQueue, AllocatorHelper, JobHandle, …). Leaves UnityEngine /
    /// Unity.Mathematics math structs (Vector3, float3, Quaternion) walkable.</summary>
    private static bool IsEngineInternalType(string? type)
    {
        if (string.IsNullOrEmpty(type)) return false;
        if (type.EndsWith("*", StringComparison.Ordinal)) return true;   // unmanaged pointer
        return type.StartsWith("Unity.Entities.", StringComparison.Ordinal)
            || type.StartsWith("Unity.Collections.", StringComparison.Ordinal)
            || type.StartsWith("Unity.Jobs.", StringComparison.Ordinal)
            || type.StartsWith("Unity.Burst.", StringComparison.Ordinal);
    }

    /// <summary>True for engine / framework REFERENCE types — emitted as a
    /// pointer leaf instead of recursed, to keep live export to gameplay data.
    /// Recursing into UnityEngine objects (Transform / GameObject / Component /
    /// MonoBehaviour / UnityEvent / Material …) walks the whole scene + engine
    /// graph; BCL reference internals (System.* dictionaries, delegates) are
    /// equally useless. Applied ONLY on the pointer-to-class path, so value
    /// structs (UnityEngine.Vector3, Unity.Mathematics.float3) still expand.
    /// Game types (no framework namespace prefix) are still recursed. The list
    /// is conservative-broad on purpose — a cheat table wants game state, not
    /// engine objects; a specific engine field can still be drilled manually
    /// from its emitted pointer address.</summary>
    private static bool IsFrameworkReferenceType(string? type)
    {
        if (string.IsNullOrEmpty(type)) return false;
        return type.StartsWith("UnityEngine.", StringComparison.Ordinal)
            || type.StartsWith("Unity.", StringComparison.Ordinal)
            || type.StartsWith("System.", StringComparison.Ordinal)
            || type.StartsWith("TMPro.", StringComparison.Ordinal)
            || type.StartsWith("Mono.", StringComparison.Ordinal)
            || type.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    /// <summary>walkInstance via the object header (resolves nested + generic
    /// classes from the runtime class pointer) and emit its fields. Each child
    /// is addressed relative to this object via its own <c>Offset</c>.
    ///
    /// The header path is IL2CPP-only — the Mono backend's walkInstance handler
    /// requires assembly+name and ignores the header address. So when the
    /// header walk yields nothing AND the caller knows the declared type
    /// (<paramref name="fallbackType"/>), retry with the name-based walk
    /// (mirrors the live Inspector's LoadPointerChildrenAsync fallback).
    /// Without this, pointer-to-class / array-element drilldown on Mono
    /// exported an empty group (活俠傳 StatConvertCollectionData[0] had no
    /// children).</summary>
    private static async Task EmitChildFieldsByHeaderAsync(
        StringBuilder sb, string indent, RenderState rs, string objAddr,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, int currentDepth, CancellationToken ct,
        string? fallbackType = null)
    {
        List<WalkedField>? resolved = await WalkObjectByHeaderAsync(
            objAddr, assemblyName, options, live, fallbackType, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            rs.Report.Unreadable++;
            return;
        }
        await EmitWalkedFieldsLiveAsync(sb, indent, rs, resolved, assemblyName,
                                        options, live, visited, currentDepth, ct).ConfigureAwait(false);
    }

    /// <summary>Walk an object via its header (IL2CPP) with the Mono name-based
    /// fallback, returning its fields — empty when it was read and has none, null when
    /// nothing resolves. The
    /// walk-only half of <see cref="EmitChildFieldsByHeaderAsync"/>, factored
    /// out so the collapse paths can inspect the deref'd object's members before
    /// choosing how to emit. Pure resolution: no emission, no cycle bookkeeping.</summary>
    private static async Task<List<WalkedField>?> WalkObjectByHeaderAsync(
        string objAddr, string? assemblyName, ExportOptions options, ILiveExportSource live,
        string? fallbackType, CancellationToken ct)
    {
        WalkInstanceResult? res = null;
        bool read = false;
        try
        {
            WalkInstanceResult attempt =
                await live.WalkInstanceFromHeaderAsync(objAddr, ct).ConfigureAwait(false);
            read = string.IsNullOrEmpty(attempt.Error);
            if (read && attempt.Fields is { Count: > 0 })
                res = attempt;
        }
        catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { /* fall through to name path */ }

        // Mono (or header-resolve miss): retry by declared type name across the
        // parent assembly + well-known fallbacks, same as the Inspector.
        if (res is null && InstanceFieldClassifier.TryParseClassName(fallbackType, out string ns, out string name))
        {
            bool isGeneric = fallbackType is { Length: > 0 } t && t.IndexOf('<') > 0;
            var nameVariants = new List<string> { name };
            if (isGeneric) { nameVariants.Add(name + "`1"); nameVariants.Add(name + "`2"); nameVariants.Add(name + "`3"); }
            foreach (string asm in BuildExportAssemblyCandidates(assemblyName, ns))
            {
                foreach (string nv in nameVariants)
                {
                    try
                    {
                        WalkInstanceResult attempt = await live
                            .WalkInstanceAsync(objAddr, asm, ns, nv, ct).ConfigureAwait(false);
                        read |= string.IsNullOrEmpty(attempt.Error);
                        if (string.IsNullOrEmpty(attempt.Error) && attempt.Fields is { Count: > 0 })
                        { res = attempt; break; }
                    }
                    catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { /* try next */ }
                }
                if (res is not null) break;
            }
        }

        return res?.Fields is { Count: > 0 } resolved ? resolved : read ? new List<WalkedField>() : null;
    }

    /// <summary>Assembly search order for the name-based walk fallback —
    /// mirrors LiveInspectionViewModel.BuildAssemblyCandidates: the owning
    /// assembly first, then well-known Unity / System images by namespace.</summary>
    private static string[] BuildExportAssemblyCandidates(string? primaryAssembly, string ns)
    {
        var list = new List<string>(4);
        if (!string.IsNullOrEmpty(primaryAssembly)) list.Add(primaryAssembly!);
        if (ns.StartsWith("UnityEngine", StringComparison.Ordinal))
        {
            if (!list.Contains("UnityEngine.CoreModule")) list.Add("UnityEngine.CoreModule");
            if (!list.Contains("UnityEngine"))            list.Add("UnityEngine");
        }
        else if (ns.StartsWith("System", StringComparison.Ordinal))
        {
            if (!list.Contains("mscorlib"))       list.Add("mscorlib");
            if (!list.Contains("System.Runtime")) list.Add("System.Runtime");
        }
        if (list.Count == 0) list.Add(string.Empty);
        return list.ToArray();
    }

    /// <summary>walkInstance via an explicit class name at <paramref name="addr"/>
    /// (for inline value-type structs, which have no header to read).
    ///
    /// walkInstance searches ONLY the named image, so a struct that lives in a
    /// DIFFERENT assembly than its containing class — most importantly
    /// UnityEngine.Vector3 / Quaternion / Color (in UnityEngine.CoreModule) used
    /// as fields of an Assembly-CSharp class — won't resolve under the parent's
    /// assembly. Mirror the live Inspector's LoadPointerChildrenAsync: try the
    /// parent assembly first, then well-known fallbacks by namespace, and the
    /// generic-arity name variants. Without this `now_position` (a Vector3 field)
    /// exported as an empty group — i.e. didn't expand to x/y/z.</summary>
    private static async Task EmitChildFieldsByNameAsync(
        StringBuilder sb, string indent, RenderState rs, string addr,
        string? assemblyName, string ns, string name, ExportOptions options,
        ILiveExportSource live, HashSet<string> visited, int currentDepth,
        CancellationToken ct)
    {
        List<WalkedField>? fields = await WalkStructByNameAsync(
            addr, assemblyName, ns, name, options, live, ct).ConfigureAwait(false);
        if (fields is null)
        {
            rs.Report.Unreadable++;
            return;
        }
        await EmitWalkedFieldsLiveAsync(sb, indent, rs, fields, assemblyName,
                                        options, live, visited, currentDepth, ct).ConfigureAwait(false);
    }

    /// <summary>Walk an inline value-type struct by explicit class name across
    /// the assembly candidate list (the walk-only half of
    /// <see cref="EmitChildFieldsByNameAsync"/>). Returns its members, none when it was read
    /// and has none, or null.
    /// Used by the flatten path to inspect members before emitting.</summary>
    private static async Task<List<WalkedField>?> WalkStructByNameAsync(
        string addr, string? assemblyName, string ns, string name, ExportOptions options,
        ILiveExportSource live, CancellationToken ct)
    {
        bool isGeneric = name.IndexOf('`') >= 0 || name.IndexOf('<') >= 0;
        var nameVariants = new List<string> { name };
        if (isGeneric) { nameVariants.Add(name + "`1"); nameVariants.Add(name + "`2"); nameVariants.Add(name + "`3"); }

        WalkInstanceResult? res = null;
        bool read = false;
        foreach (string asm in BuildExportAssemblyCandidates(assemblyName, ns))
        {
            foreach (string nv in nameVariants)
            {
                try
                {
                    WalkInstanceResult attempt = await live
                        .WalkInstanceAsync(addr, asm, ns, nv, ct).ConfigureAwait(false);
                    read |= string.IsNullOrEmpty(attempt.Error);
                    if (string.IsNullOrEmpty(attempt.Error) && attempt.Fields is { Count: > 0 })
                    { res = attempt; break; }
                }
                catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { /* try next */ }
            }
            if (res is not null) break;
        }
        return res?.Fields is { Count: > 0 } fields ? fields : read ? new List<WalkedField>() : null;
    }

    // ---------- Flatten / collapse (UE5CEDumper-style) --------------------

    /// <summary>True for a struct member that is a primitive SCALAR leaf —
    /// safe to promote to a sibling leaf when flattening. Keys off the DLL's
    /// own inline decode: an enum (int) or a field the runtime decoded into
    /// <see cref="WalkedField.Value"/>. A member that is itself a value struct,
    /// pointer-to-class, collection, dictionary, or managed string is NOT a
    /// scalar leaf (it would lose structure if flattened), so it disqualifies
    /// its parent from FlattenValueStructs. This is what keeps a Vector3 that's
    /// a member of a larger struct nested (it flattens at its own level) rather
    /// than collapsed into one opaque leaf.</summary>
    private static bool IsFlattenableScalarLive(WalkedField c)
    {
        if (c is null) return false;
        if (c.IsEnum) return true;
        if (c.Dict || c.Fields is { Count: > 0 }) return false;
        if (IsManagedString(c.Type)) return false;
        if (!string.IsNullOrEmpty(c.Type)
            && InstanceFieldClassifier.TryParseCollectionType(c.Type!, out _, out _)) return false;
        // The DLL decoded an inline primitive value (Int32 / Single / Boolean …).
        // Value structs come back with no Value (just Address); pointers come
        // back as Ptr. So Value.HasValue is the precise "scalar primitive" gate.
        return c.Value.HasValue;
    }

    /// <summary>Superset gate for FlattenLeafRecords: a scalar leaf, OR (when
    /// <paramref name="allowStrings"/>) a managed String member (emitted as a
    /// string record at the combined offset).</summary>
    private static bool IsFlattenableLeafLive(WalkedField c, bool allowStrings)
        => (allowStrings && IsManagedString(c.Type)) || IsFlattenableScalarLive(c);

    /// <summary>True when a deref'd object's single child is itself a drillable
    /// pointer-to-class (so a single-child spine can be folded). Excludes
    /// strings, value structs, collections, dictionaries, engine / framework
    /// reference types, and null pointers.</summary>
    private static bool IsFoldablePointerChild(WalkedField c)
    {
        if (c is null || string.IsNullOrEmpty(c.Ptr) || c.Ptr == "0x0000000000000000") return false;
        if (c.IsValueType || c.Dict || c.Fields is { Count: > 0 }) return false;
        if (IsManagedString(c.Type)) return false;
        if (IsEngineInternalType(c.Type) || IsFrameworkReferenceType(c.Type)) return false;
        if (!string.IsNullOrEmpty(c.Type)
            && InstanceFieldClassifier.TryParseCollectionType(c.Type!, out _, out _)) return false;
        return InstanceFieldClassifier.TryParseClassName(c.Type, out _, out _);
    }

    /// <summary>Description for a flattened struct member: <c>parent ▸ child</c>,
    /// with the child's type (verbose) and the COMBINED offset (DescShowOffset)
    /// appended.</summary>
    private static string FlattenSegLabel(string parentName, WalkedField child,
                                          ExportOptions options, int combinedOffset)
    {
        string s = $"{parentName} ▸ {child.Name}";
        if (options.VerboseDescription && !string.IsNullOrEmpty(child.Type))
            s += $" : {child.Type}";
        if (options.DescShowOffset)
            s += $" (+{combinedOffset:X})";
        return s;
    }

    /// <summary>Emit a value struct as flattened sibling leaves at combined
    /// offsets (<c>parentOffset + memberOffset</c>), one CE entry per member.
    /// Scalars become typed leaves; enums signed-int leaves; (records mode)
    /// String members a string record.</summary>
    private static async Task EmitFlattenedStructLiveAsync(
        StringBuilder sb, string indent, RenderState rs,
        WalkedField parent, string parentName, List<WalkedField> members, ExportOptions options,
        string baseRel, string? assemblyName, ILiveExportSource live, CancellationToken ct)
    {
        foreach (WalkedField child in members)
        {
            if (rs.Full) return;
            // Address is the struct's own base (relative OR absolute) + the
            // member offset; the label shows the in-object combined offset.
            int combined = parent.Offset + child.Offset;
            string rel    = OffsetAddr(baseRel, child.Offset);
            string label  = FlattenSegLabel(parentName, child, options, combined);

            if (IsManagedString(child.Type))
            {
                if (string.IsNullOrEmpty(child.Ptr) || child.Ptr == "0x0000000000000000")
                {
                    EmitLeaf(sb, indent, rs, options.VerboseDescription ? label + "  <null>" : label,
                             vartype: PointerVartype(options), showAsHex: true, address: rel, offsets: null);
                }
                else
                {
                    string slabel = options.VerboseDescription && child.String is not null
                        ? $"{label} = \"{child.String}\"" : label;
                    EmitStringDerefGroup(sb, indent, rs, slabel, rel, child.StringLength, options);
                }
            }
            else if (child.IsEnum)
            {
                await EmitEnumLeafAsync(sb, indent, rs, label, child, rel, offsets: null,
                                        TemplateExportHelpers.RoomAt(members, child.Offset),
                                        assemblyName, live, ct).ConfigureAwait(false);
            }
            else
            {
                EmitTypedValue(sb, indent, rs, label, child.Type, rel, 0, options);
            }
        }
    }

    /// <summary>Emit a pointer-to-single-scalar as ONE collapsed CE record:
    /// <c>&lt;Address&gt;+ptrOff&lt;/Address&gt; &lt;Offsets&gt;[fieldOff]&lt;/Offsets&gt;</c>
    /// — CE dereferences the pointer at <c>parent + ptrOff</c> then reads the
    /// scalar at <c>+ fieldOff</c>, no group wrapper.</summary>
    private static async Task EmitCollapsedLeafPointerAsync(
        StringBuilder sb, string indent, RenderState rs,
        WalkedField ptr, string ptrName, WalkedField child, ExportOptions options, string baseRel,
        string? assemblyName, ILiveExportSource live, CancellationToken ct)
    {
        string label = $"{ptrName} ▸ {child.Name}";
        if (options.VerboseDescription && !string.IsNullOrEmpty(child.Type))
            label += $" : {child.Type}";
        if (options.DescShowOffset)
            label += $" (+{ptr.Offset:X}→+{child.Offset:X})";

        // The pointer field's own address (relative in-place, or the absolute
        // standalone-copy root) — CE dereferences it, then +child.Offset.
        string rel = baseRel;
        var offsets = new[] { child.Offset };
        if (IsManagedString(child.Type))
        {
            // CE applies the last listed offset first: the field, then the string's characters.
            int charsOff = 2 * (options.PointerSize == 4 ? 4 : 8) + 4;
            EmitUnicodeStringRecord(sb, indent, rs, label, rel, new[] { charsOff, child.Offset },
                                    child.StringLength, options, color: null);
        }
        else if (child.IsEnum)
        {
            await EmitEnumLeafAsync(sb, indent, rs, label, child, rel, offsets, room: int.MaxValue,
                                    assemblyName, live, ct).ConfigureAwait(false);
        }
        else
        {
            EmitTypedValue(sb, indent, rs, label, child.Type, rel, 0, options, offsets: offsets);
        }
    }

    /// <summary>Fold a single-child pointer spine into ONE CE multi-level
    /// pointer entry. <paramref name="firstChildren"/> are the already-walked
    /// fields of the object the field points at. We keep descending while each
    /// object has exactly one foldable pointer child, accumulating the deref
    /// offsets, then emit a group whose <c>&lt;Offsets&gt;</c> chain resolves to
    /// the final object's base; its members are emitted relative beneath.
    ///
    /// CE offsets are applied innermost-last, so the chain is
    /// <c>[0, …reverse(chainOffsets)]</c>: the leading 0 is the final deref to
    /// the last object's base, then the intermediate field offsets in reverse
    /// depth order.</summary>
    private static async Task EmitCollapsedChainAsync(
        StringBuilder sb, string indent, RenderState rs,
        WalkedField f, string fName, List<WalkedField> firstChildren, string baseRel,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, int currentDepth, CancellationToken ct)
    {
        const int kMaxFold = 16;
        var chainOffsets = new List<int>();
        var labels       = new List<string> { LabelSeg(fName, f.Offset, options) };
        var added        = new List<string>();   // intermediate ptrs added to visited
        List<WalkedField> curChildren = firstChildren;

        try
        {
            while (curChildren.Count == 1 && chainOffsets.Count < kMaxFold)
            {
                WalkedField only = curChildren[0];
                if (!IsFoldablePointerChild(only)) break;
                if (!visited.Add(only.Ptr!)) break;   // cycle — stop folding here
                List<WalkedField>? next = await WalkObjectByHeaderAsync(
                    only.Ptr!, assemblyName, options, live, only.Type, ct).ConfigureAwait(false);
                if (next is not { Count: > 0 })
                {
                    visited.Remove(only.Ptr!);   // couldn't descend — don't fold this hop
                    break;
                }
                added.Add(only.Ptr!);
                chainOffsets.Add(only.Offset);
                labels.Add(LabelSeg(only.Name, only.Offset, options));
                curChildren = next;
            }

            // [0, …reverse(chainOffsets)]
            var offsets = new int[chainOffsets.Count + 1];
            offsets[0] = 0;
            for (int k = 0; k < chainOffsets.Count; k++)
                offsets[k + 1] = chainOffsets[chainOffsets.Count - 1 - k];

            OpenGroup(sb, indent, rs, string.Join(" ▸ ", labels), baseRel,
                      offsets: offsets, collapsed: options.CollapsePointerNodes,
                      varType: null, showAsHex: true);
            await EmitWalkedFieldsLiveAsync(sb, indent + "  ", rs, curChildren, assemblyName,
                                            options, live, visited, currentDepth + 1, ct).ConfigureAwait(false);
            CloseGroup(sb, indent);
        }
        finally
        {
            foreach (string p in added) visited.Remove(p);
        }
    }

    /// <summary>Emit an enum leaf as its underlying integer: the one the walk reports, else its
    /// class's. Where neither is known it is as wide as the reported size, else as the room
    /// allows up to the C# default of four bytes, else one byte. Its member names are its
    /// drop-down list.</summary>
    private static async Task EmitEnumLeafAsync(
        StringBuilder sb, string indent, RenderState rs, string desc, WalkedField f, string rel,
        int[]? offsets, int room, string? assemblyName, ILiveExportSource live, CancellationToken ct)
    {
        string? underlying = TemplateExportHelpers.IsIntegerType(f.UnderlyingType)
            ? f.UnderlyingType
            : await ResolveEnumUnderlyingAsync(f.Type, assemblyName, live, ct).ConfigureAwait(false);
        string vartype;
        bool signed = true;
        if (underlying is not null)
        {
            vartype = UnityTypeMap.Resolve(underlying).CeTypeKeyword;
            signed  = UnityTypeMap.CeDisplay(underlying).ShowAsSigned;
        }
        else
        {
            rs.Report.Unresolved(f.Type);
            int max = f.ValueSize is int vs and > 0 ? vs : room == int.MaxValue ? 1 : Math.Min(room, 4);
            vartype = TemplateExportHelpers.OpaqueVartype(TemplateExportHelpers.ScalarWidth(max));
        }
        int list = await rs.Enums.ForAsync(f.Type, f.EnumClass, vartype, hex: false, signed, ct).ConfigureAwait(false);
        EmitLeaf(sb, indent, rs, desc, vartype: vartype,
                 showAsHex: false, showAsSigned: signed, address: rel, offsets: offsets, enumList: list);
    }

    /// <summary>Underlying type of the enum <paramref name="type"/> from its class, whatever its
    /// namespace and nesting. Null when it cannot be resolved.</summary>
    private static async Task<string?> ResolveEnumUnderlyingAsync(
        string? type, string? assemblyName, ILiveExportSource live, CancellationToken ct)
    {
        TemplateExportHelpers.ClassResolver resolve =
            (cns, cname, rct) => ResolveClassInfoAsync(assemblyName, cns, cname, live, rct);
        TemplateExportHelpers.TypeClass tc = await TemplateExportHelpers.ClassifyAsync(
            type, assemblyName, 8, resolve, ct).ConfigureAwait(false);
        return tc.Category == TemplateExportHelpers.TypeCategory.Enum ? tc.ScalarType : null;
    }

    /// <summary>One segment label for a folded chain — bare field name plus an
    /// optional <c>(+offset)</c>. No type suffix on chain crumbs (matches the
    /// UE5 fold, which never decorates folded crumbs with the type).</summary>
    private static string LabelSeg(string name, int offset, ExportOptions options)
        => options.DescShowOffset ? $"{name} (+{offset:X})" : name;

    /// <summary>Add a byte delta to a CE base address string, preserving its
    /// form: a relative <c>+{hex}</c> stays relative (<c>+{hex+delta}</c>); an
    /// absolute <c>0x…</c> stays absolute. Addresses a flattened struct
    /// member relative to its struct's base, which is itself either relative
    /// (in-place export) or absolute (a standalone "Copy CE field" root /
    /// dictionary value).</summary>
    private static string OffsetAddr(string baseAddr, int delta)
    {
        if (delta == 0) return baseAddr;
        if (baseAddr.StartsWith("+", StringComparison.Ordinal)
            && int.TryParse(baseAddr.AsSpan(1), NumberStyles.HexNumber,
                            CultureInfo.InvariantCulture, out int relBase))
            return "+" + (relBase + delta).ToString("X", CultureInfo.InvariantCulture);
        if (baseAddr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ulong.TryParse(baseAddr.AsSpan(2), NumberStyles.HexNumber,
                              CultureInfo.InvariantCulture, out ulong absBase))
            return "0x" + (absBase + (ulong)(long)delta).ToString("X16", CultureInfo.InvariantCulture);
        return baseAddr;   // unrecognised form — leave as-is
    }

    /// <summary>
    /// Emit a <c>Dictionary&lt;K,V&gt;</c> as a relative deref chain. The DLL
    /// already decoded the live key→value pairs into <see cref="WalkedField.Fields"/>
    /// and supplied the chain offsets (entries-field offset, SZARRAY data start,
    /// Entry stride). We rebuild the CE addressing:
    /// <code>
    ///   dict field +rel               Offsets=[0]   (deref → dict object)
    ///     entries  +DictEntriesOffset  Offsets=[0]   (deref → Entry[] object)
    ///       [key] +(DictDataOffset + index*stride + valueOffset)   (per pair)
    /// </code>
    /// Each pair's VALUE is handed back to <see cref="EmitWalkedFieldLiveAsync"/>
    /// via <c>addrOverride</c>, so scalars / strings / pointer-to-class / nested
    /// dictionaries / value structs / byte[] all reuse the existing per-kind
    /// emit. Relative throughout, so swapping the root symbol re-targets the
    /// whole table (stable as long as the dict isn't rehashed).
    /// </summary>
    private static async Task EmitDictionaryLiveAsync(
        StringBuilder sb, string indent, RenderState rs, WalkedField f, string desc,
        string rel, string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, int currentDepth, CancellationToken ct)
    {
        bool canDrill = currentDepth < options.DrilldownDepth;
        List<WalkedField>? pairs = f.Fields;
        // No pairs (empty / dict_error / depth cap) or missing chain metadata
        // (older DLL) → emit a watchable pointer leaf instead of a broken chain.
        // A DLL build that reports no per-pair Entry[] `index` gives no slot to
        // address, so a pair without one also means a pointer leaf.
        if (!canDrill || pairs is not { Count: > 0 }
            || f.DictEntriesOffset <= 0 || f.DictStride <= 0
            || pairs.Any(p => p.Index is null))
        {
            if (!canDrill) rs.Report.DepthStops++;
            EmitLeaf(sb, indent, rs, desc, vartype: PointerVartype(options),
                     showAsHex: true, address: rel, offsets: null);
            return;
        }

        if (f.DictTruncated || f.DictCount > pairs.Count) rs.Report.DictionariesCut++;
        string headerLabel = options.VerboseDescription
            ? $"{desc}  [dict, {f.DictCount} entries{(f.DictTruncated ? "+" : string.Empty)}]"
            : desc;

        // Group 1: deref the dict field pointer → dict object.
        OpenGroup(sb, indent, rs, headerLabel, rel,
                  offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true);

        string entriesIndent = indent + "  ";
        if (options.CountRecords)
        {
            if (f.DictCountOffset is int countOff and > 0)
                EmitTypedValue(sb, entriesIndent, rs, FieldDesc("_count", "System.Int32", options, countOff),
                               "System.Int32", RelAddr(countOff), 4, options);
            if (f.DictFreeCountOffset is int freeOff and > 0)
                EmitTypedValue(sb, entriesIndent, rs, FieldDesc("_freeCount", "System.Int32", options, freeOff),
                               "System.Int32", RelAddr(freeOff), 4, options);
        }
        EmitFindScript(sb, entriesIndent, rs, options);

        // Group 2: deref the `entries` field → Entry[] array object.
        OpenGroup(sb, entriesIndent, rs, FieldDesc("entries", "Entry[]", options),
                  RelAddr(f.DictEntriesOffset),
                  offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true);

        string pairIndent = entriesIndent + "  ";
        SiblingWalks? walks = SiblingWalks.For(live, pairs, assemblyName, options, visited, currentDepth + 2);
        // Every key record reads as many characters as the longest key seen, so a longer key in
        // another save shows whole.
        int? keyChars = null;
        foreach (WalkedField p in pairs)
            if (p.DictKey is { } k && k.Length > (keyChars ?? -1)) keyChars = k.Length;
        if (options.DictSlotLabels && options.PadArraySlots && canDrill)
        {
            await EmitPaddedDictSlotsAsync(sb, pairIndent, rs, f, pairs, walks, keyChars, assemblyName,
                                           options, live, visited, currentDepth, ct).ConfigureAwait(false);
            CloseGroup(sb, entriesIndent);
            CloseGroup(sb, indent);
            return;
        }
        for (int i = 0; i < pairs.Count; ++i)
        {
            if (rs.Full) break;
            if (walks is not null) await walks.EnsureAsync(i, ct).ConfigureAwait(false);
            WalkedField pair = pairs[i];
            int idx = pair.Index ?? 0;
            if (options.DictSlotLabels)
            {
                await EmitDictSlotAsync(sb, pairIndent, rs, f, pair, idx, keyChars, assemblyName, options,
                                        live, visited, currentDepth, ct).ConfigureAwait(false);
                continue;
            }
            // Value address relative to the Entry[] object:
            //   data_offset + index*stride + value-member-offset (pair.Offset).
            string pairRel = RelAddr(f.DictDataOffset + idx * f.DictStride + pair.Offset);
            // +2 depth for the two derefs consumed above (matches the List path).
            await EmitWalkedFieldLiveAsync(sb, pairIndent, rs, pair, assemblyName,
                                           options, live, visited, currentDepth + 2, ct,
                                           addrOverride: pairRel,
                                           room: pair.Offset < f.DictStride ? f.DictStride - pair.Offset : int.MaxValue)
                .ConfigureAwait(false);
        }

        CloseGroup(sb, entriesIndent);
        CloseGroup(sb, indent);
    }

    /// <summary>
    /// Every Entry slot of a dictionary up to its capacity or the pad minimum, whichever is
    /// larger: a slot that holds a pair now is written from it, any other slot (free, or past the
    /// last pair) the way the last pair is, without its values. A dictionary puts a new pair into
    /// a free slot or the next unused one, so those rows resolve once a save holds more pairs.
    /// Slots past the capacity read what follows the Entry array until the dictionary grows.
    /// </summary>
    private static async Task EmitPaddedDictSlotsAsync(
        StringBuilder sb, string indent, RenderState rs, WalkedField dict, List<WalkedField> pairs,
        SiblingWalks? walks, int? keyChars, string? assemblyName, ExportOptions options,
        ILiveExportSource live, HashSet<string> visited, int currentDepth, CancellationToken ct)
    {
        var bySlot = new Dictionary<int, int>();
        for (int i = 0; i < pairs.Count; ++i) bySlot.TryAdd(pairs[i].Index ?? 0, i);
        int lastSlot = bySlot.Keys.Max();
        ulong capacity = (ulong)System.Math.Max(dict.DictCapacity ?? 0, lastSlot + 1);
        ulong used = (ulong)System.Math.Max(System.Math.Max(dict.DictCount, pairs.Count), lastSlot + 1);
        int to = System.Math.Max(options.PadSlotsFor(capacity, used), lastSlot + 1);
        int templateAt = bySlot[lastSlot];
        WalkedField template = pairs[templateAt];
        ExportOptions bare = options with { VerboseDescription = false };
        for (int slot = 0; slot < to; ++slot)
        {
            ct.ThrowIfCancellationRequested();
            if (rs.Full) return;
            if (bySlot.TryGetValue(slot, out int at))
            {
                if (walks is not null) await walks.EnsureAsync(at, ct).ConfigureAwait(false);
                await EmitDictSlotAsync(sb, indent, rs, dict, pairs[at], slot, keyChars, assemblyName, options,
                                        live, visited, currentDepth, ct).ConfigureAwait(false);
            }
            else
            {
                if (walks is not null) await walks.EnsureAsync(templateAt, ct).ConfigureAwait(false);
                await EmitDictSlotAsync(sb, indent, rs, dict, template, slot, keyChars, assemblyName, bare,
                                        live, visited, currentDepth, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>One dictionary pair as a group at its Entry, named by the slot it sits in, holding
    /// a record of its key (where the DLL reports one) and its value. Nothing in it names the key
    /// decoded now, so the rows read right for whichever keys a save holds.</summary>
    private static async Task EmitDictSlotAsync(
        StringBuilder sb, string indent, RenderState rs, WalkedField dict, WalkedField pair, int idx,
        int? keyChars, string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, int currentDepth, CancellationToken ct)
    {
        OpenGroup(sb, indent, rs, $"[{idx}]", RelAddr(dict.DictDataOffset + idx * dict.DictStride),
                  offsets: null, collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true, color: RecordColorFor(options, idx));
        string inner = indent + "  ";
        if (pair.KeyOffset is int keyOff && keyOff >= 0 && keyOff < dict.DictStride)
        {
            string keyRel = RelAddr(keyOff);
            string keyType = pair.KeyType ?? string.Empty;
            if (IsManagedString(keyType))
                EmitStringDerefGroup(sb, inner, rs, "key", keyRel, keyChars, options);
            else if (UnityTypeMap.TryGetKnownMathComponents(keyType) is not null
                     || !UnityTypeMap.Resolve(keyType, options.PointerSize).IsPointer)
                EmitTypedValue(sb, inner, rs, "key", keyType, keyRel, 0, options);
            else
            {
                int room = (pair.Offset > keyOff ? pair.Offset : dict.DictStride) - keyOff;
                bool pointer = await IsReferenceKeyAsync(keyType, room, assemblyName, options, live, ct)
                    .ConfigureAwait(false);
                EmitLeaf(sb, inner, rs, "key", vartype: pointer ? PointerVartype(options) : "Array of byte",
                         showAsHex: true, address: keyRel, offsets: null, byteLength: pointer ? null : room);
            }
        }
        await EmitWalkedFieldLiveAsync(sb, inner, rs, pair, assemblyName, options, live, visited,
                                       currentDepth + 2, ct, addrOverride: RelAddr(pair.Offset),
                                       room: pair.Offset < dict.DictStride ? dict.DictStride - pair.Offset : int.MaxValue,
                                       name: "value")
            .ConfigureAwait(false);
        CloseGroup(sb, indent);
    }

    /// <summary>Whether a dictionary key whose type is not a scalar is an object pointer, given the
    /// <paramref name="room"/> in bytes up to what follows it in the Entry. For a class that cannot
    /// be resolved the room decides: after a pointer the next field starts within 8 bytes, whatever
    /// its alignment.</summary>
    private static async Task<bool> IsReferenceKeyAsync(
        string keyType, int room, string? assemblyName, ExportOptions options,
        ILiveExportSource live, CancellationToken ct)
    {
        int ptr = options.PointerSize == 4 ? 4 : 8;
        if (room < ptr) return false;
        TemplateExportHelpers.ClassResolver resolve =
            (cns, cname, rct) => ResolveClassInfoAsync(assemblyName, cns, cname, live, rct);
        TemplateExportHelpers.TypeClass tc = await TemplateExportHelpers.ClassifyAsync(
            keyType, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
        return tc.Category switch
        {
            TemplateExportHelpers.TypeCategory.Reference  => true,
            TemplateExportHelpers.TypeCategory.Unresolved => room <= 8,
            _ => false,
        };
    }

    /// <summary>
    /// Emit a Collection field as a relative-addressed CE group. The field
    /// pointer is dereferenced (Offsets=[0]); for List&lt;T&gt; an inner
    /// <c>_items</c> group dereferences the backing array; per-slot children
    /// offset from the array data start. Pointer slots drill into the element
    /// object via its header; string slots become String deref groups; value
    /// slots become typed leaves.
    /// </summary>
    private static async Task EmitCollectionLiveAsync(
        StringBuilder sb, string indent, RenderState rs, WalkedField f, string desc,
        string rel, string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, int currentDepth, CancellationToken ct)
    {
        bool canDrill = currentDepth < options.DrilldownDepth;

        int ptr = options.PointerSize == 4 ? 4 : 8;
        int itemsOff = 2 * ptr;        // List<T>._items managed-field offset
        int dataOff  = 4 * ptr;        // SZARRAY data start (overridden below
                                       // from the walk's data_address when the
                                       // DLL reports it — exact, immune to a
                                       // mis-detected pointer size).

        bool isList = f.Type is { Length: > 0 } t
                      && InstanceFieldClassifier.TryParseCollectionType(t, out _, out bool il) && il;

        // Element type + class spec are needed both to walk a live array and to
        // fill an empty / null-slot one from metadata, so resolve them up front
        // (was computed after the array deref; hoisting is a pure move).
        InstanceFieldClassifier.TryParseCollectionType(f.Type ?? string.Empty,
                                                       out string elementType, out _);
        if (string.IsNullOrEmpty(elementType)) elementType = "System.Object";
        (string ns, string name)? elemSpec = SplitElementClass(elementType);
        bool elemIsFrameworkRef = IsEngineInternalType(elementType)
                                  || IsFrameworkReferenceType(elementType);
        // Feature 2 gates for THIS array. fillArray = the user opted in and depth
        // / limit allow slots. It intentionally does NOT exclude framework types,
        // because System.String IS a framework type yet string slots are safe (and
        // wanted) to fill — the string branch keys off elemIsString, so a
        // non-string framework array (List<Transform>) sees no effect from it.
        // fillFromMeta = the stricter gate for metadata-driven pointer-to-class
        // fill: never fan out a framework / engine reference class, and only when
        // the element class is resolvable and not a string.
        bool fillArray    = options.FillsArraySlots && canDrill && options.ArrayLimit > 0;
        bool fillFromMeta = fillArray && !elemIsFrameworkRef
                            && elemSpec is not null && !IsManagedString(elementType);

        // Depth / limit off → leaf regardless of fill (no slot level to fill).
        if (!canDrill || options.ArrayLimit <= 0)
        {
            if (!string.IsNullOrEmpty(f.Ptr) && f.Ptr != "0x0000000000000000")
            {
                if (canDrill) rs.Report.ArraysOff++;
                else rs.Report.DepthStops++;
            }
            EmitLeaf(sb, indent, rs, desc, vartype: PointerVartype(options), showAsHex: true,
                     address: rel, offsets: null);
            return;
        }
        // Unallocated collection (null field handle): the game hasn't built the
        // list yet. Fill from metadata so the relative deref re-resolves once it
        // does; else the historical watchable pointer leaf.
        if (string.IsNullOrEmpty(f.Ptr) || f.Ptr == "0x0000000000000000")
        {
            if (fillFromMeta)
            {
                await EmitFilledEmptyCollectionAsync(sb, indent, rs, desc, rel, elementType,
                                                     elemSpec!.Value, isList, ptr, itemsOff, dataOff,
                                                     assemblyName, options, live, currentDepth, ct)
                    .ConfigureAwait(false);
                return;
            }
            EmitLeaf(sb, indent, rs, desc, vartype: PointerVartype(options), showAsHex: true,
                     address: rel, offsets: null);
            return;
        }

        // Resolve the backing T[] object address (List<T> needs an extra deref
        // through _items; raw arrays point straight at the array object).
        ulong fieldPtr = ParseHexLoose(f.Ptr!);
        ulong arrayAbs = fieldPtr;
        if (isList)
        {
            try
            {
                // List<T>._items is pointer-sized (4 bytes on x86, 8 on x64).
                // Reading 8 bytes on x86 sweeps in the adjacent _size field at +0xC,
                // turning any non-empty List into a bogus >4 GiB address.
                ReadMemoryResult itemsMem = await live.ReadMemoryAsync(
                    $"0x{(fieldPtr + (ulong)itemsOff):X16}", ptr, ct).ConfigureAwait(false);
                arrayAbs = (string.IsNullOrEmpty(itemsMem.Error) && !string.IsNullOrEmpty(itemsMem.Hex))
                    ? ParseLePointer(itemsMem.Hex!, ptr) : 0;
            }
            catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { arrayAbs = 0; }
        }
        if (arrayAbs == 0)
        {
            // Allocated-but-empty List (_items == null). Same treatment as an
            // unallocated collection — fill from metadata when opted in.
            if (fillFromMeta)
            {
                await EmitFilledEmptyCollectionAsync(sb, indent, rs, desc, rel, elementType,
                                                     elemSpec!.Value, isList, ptr, itemsOff, dataOff,
                                                     assemblyName, options, live, currentDepth, ct)
                    .ConfigureAwait(false);
                return;
            }
            EmitLeaf(sb, indent, rs, options.VerboseDescription ? desc + "  <empty>" : desc,
                     vartype: PointerVartype(options), showAsHex: true, address: rel, offsets: null);
            return;
        }

        async Task<WalkArrayResult?> WalkAsync(int? elementSize)
        {
            try
            {
                return await live.WalkArrayAsync(
                    $"0x{arrayAbs:X16}", elementType: elementType, limit: options.ArrayWalkLimit,
                    elementSize: elementSize,
                    elementAssembly:  elemSpec is null ? null : (assemblyName ?? string.Empty),
                    elementNamespace: elemSpec?.ns,
                    elementName:      elemSpec?.name, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { return null; }
        }

        WalkArrayResult? walk = await WalkAsync(elementSize: null).ConfigureAwait(false);

        // Classify what the type map calls a pointer. A walkArray that does not know the
        // element's size falls back to pointer slots, so walk again with the real inline
        // stride.
        TemplateExportHelpers.TypeClass elemClass = default;
        var elemLayout = new TemplateExportHelpers.InlineLayout(0, 1);
        bool slotsAddressable = true;
        if (walk is not null && UnityTypeMap.Resolve(elementType).IsPointer && !IsManagedString(elementType)
            && (!walk.IsPointer || InstanceFieldClassifier.ArePointerSlotsAGuess(walk, elementType)))
        {
            TemplateExportHelpers.ClassResolver resolve =
                (cns, cname, rct) => ResolveClassInfoAsync(assemblyName, cns, cname, live, rct, allowNoFields: true);
            elemClass = await TemplateExportHelpers.ClassifyAsync(
                elementType, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
            elemLayout = await TemplateExportHelpers.LayoutOfAsync(
                elemClass, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
            if (walk.IsPointer && elemLayout.Size > 0)
                walk = await WalkAsync(elemLayout.Size).ConfigureAwait(false);
            else
            {
                // What may be an inline struct of unknown size has no stride, so no slot can be
                // addressed, and what the pointer walk reports as object pointers may be struct data.
                slotsAddressable = !walk.IsPointer
                    || (walk.ElementIsValueType != true
                        && TemplateExportHelpers.HasPointerSlots(elemClass, elementType));
                elemLayout = new TemplateExportHelpers.InlineLayout(0, 1);
            }
        }

        // Prefer the DLL-reported data start (data_address − array object) for
        // the element base offset — it's the exact SZARRAY vector offset for
        // the target's arch, so x86 (data at +0x10) and x64 (+0x20) are both
        // correct without relying on options.PointerSize being right.
        if (walk?.DataAddress is { Length: > 0 } da
            && TryParseHexAddress(da, out ulong dataAbs) && dataAbs > arrayAbs)
        {
            ulong delta = dataAbs - arrayAbs;
            if (delta <= 0x40) dataOff = (int)delta;   // sanity-bound the header
        }

        // Padding writes every slot up to the array's length and past it, so none is left out.
        // A list's items are its count, not its array's length.
        ulong? usedSlots = null;
        if (options.PadArraySlots && options.PadToPowerOfTwo && isList && walk is not null
            && string.IsNullOrEmpty(walk.Error)
            && await ReadListCountAsync(live, fieldPtr + (ulong)(itemsOff + ptr), walk.Length, ct)
                   .ConfigureAwait(false) is int listCount)
            usedSlots = (ulong)listCount;
        int padTo = walk is null || !string.IsNullOrEmpty(walk.Error) || !slotsAddressable
            ? 0 : options.PadSlotsFor(walk.Length, usedSlots);
        if (walk is null || !string.IsNullOrEmpty(walk.Error)) rs.Report.Unreadable++;
        else if (!slotsAddressable) rs.Report.Unresolved(elementType);
        else if (padTo == 0 && walk.Length > (ulong)(walk.Elements?.Count ?? 0))
        {
            // A list's array is its capacity: slots past its count hold nothing.
            int shown = walk.Elements?.Count ?? 0;
            if (!isList) rs.Report.CutArray(walk.Length);
            else if (await ReadListCountAsync(live, fieldPtr + (ulong)(itemsOff + ptr), walk.Length, ct)
                         .ConfigureAwait(false) is not int count) rs.Report.CutList(walk.Length);
            else if (count > shown) rs.Report.CutArray((ulong)count);
        }

        string headerLabel = !options.VerboseDescription
            ? desc
            : walk is null
                ? $"{desc}  (walk failed)"
                : $"{desc}  [{walk.Length} of {(walk.ElementClassName is { } cn && !cn.Contains('`') ? cn : elementType)}, showing {walk.Count}"
                  + (padTo > walk.Count ? $", padded to {padTo}]" : "]");

        // Outer group: deref the field pointer (List object or array object).
        OpenGroup(sb, indent, rs, headerLabel, rel,
                  offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true);

        // For List<T>, add an inner _items group that derefs the backing T[];
        // element children then sit under it. For raw arrays the outer group
        // already points at the array object, so elements are direct children.
        string elemIndent = indent + "  ";
        if (isList) EmitListSizeRecord(sb, elemIndent, rs, itemsOff + ptr, options);
        else EmitArrayLengthRecord(sb, elemIndent, rs, options);
        int rows = Math.Max(walk?.Elements?.Count ?? 0, padTo);
        if (!IsOneRowElement(elementType, elemClass.Category)
            || rows > Math.Clamp(options.FindScriptSkipFlatUpTo, 0, ExportOptions.MaxFindSkipRows))
            EmitFindScript(sb, elemIndent, rs, options);
        bool innerGroup = isList;
        if (innerGroup)
        {
            OpenGroup(sb, elemIndent, rs, FieldDesc("_items", elementType + "[]", options), RelAddr(itemsOff),
                      offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                      varType: null, showAsHex: true);
            elemIndent += "  ";
        }

        if (slotsAddressable && walk?.Elements is { } elems)
        {
            int stride = walk.ElementSize > 0 ? walk.ElementSize : ptr;
            // The DLL's element size is the class's own; a stride measured here may be part guess.
            int slotSize = elemLayout.SafeSize > 0 ? elemLayout.SafeSize : stride;
            bool elemIsString = IsManagedString(elementType);
            bool slotDrill = (currentDepth + 1) < options.DrilldownDepth;
            // elemIsFrameworkRef is hoisted above (also gates the fill flags):
            // engine/framework REFERENCE element types (UnityEngine.*, Unity.*
            // DOTS, System.* internals) are emitted as one watchable pointer leaf
            // per slot instead of fanning out full component subtrees — the
            // dominant Copy-CE-XML bloat source. GAME-type element collections
            // and value-struct elements (Color[], Vector3[]) are unaffected.

            // Feature 2 (string arrays): reserve the SAME max UTF-16 length for
            // every string slot so a currently-null / shorter slot still shows a
            // longer sibling's text under a different save; floored by
            // MinStringChars. Free — the walk already decoded each StringLength. The length of a
            // slot that is no text can be any number.
            int? fillChars = null;
            if (fillArray && elemIsString)
            {
                foreach (WalkedArrayElement e in elems)
                    if (string.IsNullOrEmpty(e.StringError) && e.StringLength is int sl && sl <= TemplateExportHelpers.MaxCeStringChars && sl > (fillChars ?? -1)) fillChars = sl;
            }

            // Feature 2 (polymorphic reference arrays): a collection declared as
            // base type T often holds subclass instances (e.g. LibraryItemData[]
            // actually holding Book — 19 fields vs the base's 7). Walking each
            // populated slot via its header shows each slot's REAL runtime type, so
            // a Book slot sits next to a base slot as structurally different rows.
            // To make the table uniform AND ready for a fully-completed save (where
            // any slot could hold the richest subclass), discover the richest
            // concrete type among the populated slots and emit EVERY slot from that
            // type's metadata template. Reference-element GAME arrays only;
            // string / value-struct / framework element arrays are unaffected.
            GetClassInfoResult? richestInfo = null;
            if (fillFromMeta && walk.IsPointer && !elemIsString && !elemIsFrameworkRef && slotDrill)
                richestInfo = await DiscoverRichestElementAsync(elems, elemSpec!.Value,
                                                                assemblyName, options, live, visited, ct)
                    .ConfigureAwait(false);

            // Enum elements: every slot carries the list of the one element type.
            int enumList = elemClass.Category == TemplateExportHelpers.TypeCategory.Enum
                ? await EnumListForAsync(rs, elementType, f.EnumClass, elemClass.ScalarType, slotSize, options, ct).ConfigureAwait(false)
                : -1;
            PlannedWalk? PlanSlot(int i)
            {
                WalkedArrayElement e = elems[i];
                if (!slotDrill) return null;
                if (walk.IsPointer)
                {
                    return richestInfo is null && !elemIsString && !elemIsFrameworkRef
                           && ParseHexLoose(e.Ptr ?? "0") != 0 && !visited.Contains(e.Ptr!)
                        ? new PlannedWalk(WalkRequest.FromHeader(e.Ptr!), currentDepth + 2)
                        : null;
                }
                if (!IsStructSlot(e, elemClass, elementType, out string sns, out string sname)) return null;
                return visited.Contains(StructCycleKey(e.Address!, sns, sname))
                    ? null
                    : new PlannedWalk(new WalkRequest(e.Address!, BuildExportAssemblyCandidates(assemblyName, sns)[0],
                                                      sns, sname), currentDepth + 2);
            }
            SiblingWalks? walks = SiblingWalks.For(live, elems.Count, PlanSlot, assemblyName, options, visited);

            for (int slot = 0; slot < elems.Count; ++slot)
            {
                ct.ThrowIfCancellationRequested();
                if (rs.Full) break;
                if (walks is not null) await walks.EnsureAsync(slot, ct).ConfigureAwait(false);
                WalkedArrayElement elem = elems[slot];
                string slotLabel = $"[{elem.Index}]";
                string slotRel = RelAddr(dataOff + elem.Index * stride);
                // Alternating record colour by element index (null when the
                // feature is off → no <Color>, CE keeps its theme).
                string? elemColor = RecordColorFor(options, elem.Index);

                if (walk.IsPointer && elemIsString)
                {
                    bool slotNull = string.IsNullOrEmpty(elem.Ptr) || elem.Ptr == "0x0000000000000000";
                    if (slotNull && !fillArray)
                    {
                        EmitLeaf(sb, elemIndent, rs, options.VerboseDescription ? slotLabel + "  <null>" : slotLabel,
                                 vartype: PointerVartype(options), showAsHex: true, address: slotRel, offsets: null,
                                 color: elemColor);
                    }
                    else
                    {
                        string lbl = options.VerboseDescription && elem.String is not null
                            ? $"{slotLabel} = \"{elem.String}\"" : slotLabel;
                        // Fill on → uniform max length (fillChars) for null AND
                        // populated slots; off → each slot's own decoded length. A text
                        // the DLL left out of its reply may be the longest one.
                        bool ownIsLonger = elem.StringLength is int own
                            && own <= TemplateExportHelpers.MaxCeStringChars && own > (fillChars ?? -1);
                        int? chars = !fillArray || ownIsLonger ? elem.StringLength : fillChars;
                        EmitStringDerefGroup(sb, elemIndent, rs, lbl, slotRel, chars, options,
                                             color: elemColor);
                    }
                }
                else if (walk.IsPointer)
                {
                    // Polymorphic-uniform path: emit EVERY slot (null or populated)
                    // from the richest concrete type's metadata template, so the
                    // whole array is uniform and any slot resolves for a fully-
                    // populated save. Only when a richest type was discovered
                    // (≥1 populated slot with a resolvable class); otherwise fall
                    // through to the per-slot path below.
                    if (richestInfo is not null)
                    {
                        OpenGroup(sb, elemIndent, rs, slotLabel, slotRel,
                                  offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                                  varType: null, showAsHex: true, color: elemColor);
                        await EmitMetadataClassAsync(sb, elemIndent + "  ", rs, richestInfo, assemblyName,
                                                     options, live, new HashSet<string>(),
                                                     currentDepth + 2, ct).ConfigureAwait(false);
                        CloseGroup(sb, elemIndent);
                        continue;
                    }
                    ulong slotPtr = ParseHexLoose(elem.Ptr ?? "0");
                    // Feature 2: a null pointer slot in an otherwise-populated
                    // array — fill it from the element class's metadata layout so
                    // it carries the same field structure a populated sibling does
                    // and re-resolves once the game writes an instance here. Only
                    // when the sibling path WOULD drill (slotDrill) and the element
                    // is a resolvable game type (fillFromMeta already excludes
                    // framework/engine refs). A fresh type-keyed cycle set per slot
                    // (address-agnostic — there is no live pointer to key on).
                    if (slotPtr == 0 && fillFromMeta && slotDrill)
                    {
                        OpenGroup(sb, elemIndent, rs, slotLabel, slotRel,
                                  offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                                  varType: null, showAsHex: true, color: elemColor);
                        await EmitMetadataBodyAsync(sb, elemIndent + "  ", rs, assemblyName,
                                                    elemSpec!.Value.ns, elemSpec!.Value.name,
                                                    options, live, new HashSet<string>(),
                                                    currentDepth + 2, ct).ConfigureAwait(false);
                        CloseGroup(sb, elemIndent);
                        continue;
                    }
                    if (slotPtr == 0 || !slotDrill || elemIsFrameworkRef || !visited.Add(elem.Ptr!))
                    {
                        if (slotPtr != 0 && !elemIsFrameworkRef)
                        {
                            if (slotDrill) rs.Report.Cycles++;
                            else rs.Report.DepthStops++;
                        }
                        EmitLeaf(sb, elemIndent, rs, slotLabel,
                                 vartype: PointerVartype(options), showAsHex: true, address: slotRel, offsets: null,
                                 color: elemColor);
                        continue;
                    }
                    OpenGroup(sb, elemIndent, rs, slotLabel, slotRel,
                              offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                              varType: null, showAsHex: true, color: elemColor);
                    await EmitChildFieldsByHeaderAsync(sb, elemIndent + "  ", rs, elem.Ptr!,
                                                       assemblyName, options, live,
                                                       visited, currentDepth + 2, ct,
                                                       fallbackType: elementType)
                        .ConfigureAwait(false);
                    CloseGroup(sb, elemIndent);
                    visited.Remove(elem.Ptr!);
                }
                else if (slotDrill && IsStructSlot(elem, elemClass, elementType, out string ens, out string ename))
                {
                    // Value-type STRUCT element (PlayerData[], Vector3[], a custom
                    // struct[]) — expand its members like an inline ValueStruct
                    // field, walked by name at the slot's absolute address.
                    // Primitive and enum elements are typed values, below.
                    string ecycle = StructCycleKey(elem.Address!, ens, ename);
                    if (visited.Add(ecycle))
                    {
                        OpenGroup(sb, elemIndent, rs, slotLabel, slotRel,
                                  offsets: null, collapsed: options.CollapsePointerNodes,
                                  varType: null, showAsHex: true, color: elemColor);
                        await EmitChildFieldsByNameAsync(sb, elemIndent + "  ", rs, elem.Address!,
                                                         assemblyName, ens, ename, options, live,
                                                         visited, currentDepth + 2, ct)
                            .ConfigureAwait(false);
                        CloseGroup(sb, elemIndent);
                        visited.Remove(ecycle);
                    }
                    else
                    {
                        EmitTypedValue(sb, elemIndent, rs, slotLabel, elementType, slotRel,
                                       slotSize, options, elemColor);
                    }
                }
                else
                {
                    if (!slotDrill && IsStructSlot(elem, elemClass, elementType, out _, out _)
                        && UnityTypeMap.Resolve(elementType).IsPointer)
                        rs.Report.DepthStops++;
                    EmitTypedValue(sb, elemIndent, rs, slotLabel, elemClass.ScalarType ?? elementType,
                                   slotRel, slotSize, options, elemColor, enumList: enumList);
                }
            }

            int nextSlot = elems.Count > 0 ? elems[^1].Index + 1 : 0;
            if (padTo > nextSlot)
                await EmitPaddedSlotsAsync(sb, elemIndent, rs, nextSlot, padTo, dataOff, stride, slotSize,
                                           walk.IsPointer, elemIsString, slotDrill, fillChars, richestInfo,
                                           fillFromMeta ? elemSpec : null, elemClass, elementType,
                                           elems.Count > 0 ? elems[^1] : null, enumList,
                                           assemblyName, options, live, visited, currentDepth, ct)
                    .ConfigureAwait(false);
        }

        if (innerGroup) CloseGroup(sb, indent + "  ");
        CloseGroup(sb, indent);
    }

    /// <summary>
    /// Slots <paramref name="from"/> up to <paramref name="to"/> of an array, past the walked ones,
    /// written the way an element of it is: an object slot from the element class's layout (the
    /// richest subclass when the array mixes them), a string slot at the longest length seen, a
    /// struct slot with the members of the last walked one, a number as a number. The addresses
    /// are relative, so a slot resolves once the game puts an element there. Slots past the
    /// array's length read what follows the array until the game allocates a longer one.
    /// </summary>
    private static async Task EmitPaddedSlotsAsync(
        StringBuilder sb, string indent, RenderState rs, int from, int to, int dataOff, int stride,
        int slotSize, bool isPointer, bool elemIsString, bool slotDrill, int? fillChars,
        GetClassInfoResult? richestInfo, (string ns, string name)? elemSpec,
        TemplateExportHelpers.TypeClass elemClass, string elementType, WalkedArrayElement? last,
        int enumList, string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, int currentDepth, CancellationToken ct)
    {
        // A struct slot copies the members of the last walked slot; its values belong to that slot.
        ExportOptions bare = options with { VerboseDescription = false };
        string sns = string.Empty, sname = string.Empty;
        bool structSlots = !isPointer && slotDrill && last is not null
                           && IsStructSlot(last, elemClass, elementType, out sns, out sname);
        for (int slot = from; slot < to; ++slot)
        {
            ct.ThrowIfCancellationRequested();
            if (rs.Full) return;
            string slotLabel = $"[{slot}]";
            string slotRel   = RelAddr(dataOff + slot * stride);
            string? color    = RecordColorFor(options, slot);
            if (isPointer && elemIsString)
            {
                EmitStringDerefGroup(sb, indent, rs, slotLabel, slotRel, fillChars, options, color: color);
            }
            else if (isPointer)
            {
                if (!slotDrill || (richestInfo is null && elemSpec is null))
                {
                    EmitLeaf(sb, indent, rs, slotLabel, vartype: PointerVartype(options), showAsHex: true,
                             address: slotRel, offsets: null, color: color);
                    continue;
                }
                OpenGroup(sb, indent, rs, slotLabel, slotRel,
                          offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                          varType: null, showAsHex: true, color: color);
                if (richestInfo is not null)
                    await EmitMetadataClassAsync(sb, indent + "  ", rs, richestInfo, assemblyName, options, live,
                                                 new HashSet<string>(), currentDepth + 2, ct).ConfigureAwait(false);
                else
                    await EmitMetadataBodyAsync(sb, indent + "  ", rs, assemblyName, elemSpec!.Value.ns,
                                                elemSpec!.Value.name, options, live, new HashSet<string>(),
                                                currentDepth + 2, ct).ConfigureAwait(false);
                CloseGroup(sb, indent);
            }
            else if (structSlots && visited.Add(StructCycleKey(last!.Address!, sns, sname)))
            {
                OpenGroup(sb, indent, rs, slotLabel, slotRel,
                          offsets: null, collapsed: options.CollapsePointerNodes,
                          varType: null, showAsHex: true, color: color);
                await EmitChildFieldsByNameAsync(sb, indent + "  ", rs, last.Address!, assemblyName, sns, sname,
                                                 bare, live, visited, currentDepth + 2, ct).ConfigureAwait(false);
                CloseGroup(sb, indent);
                visited.Remove(StructCycleKey(last.Address!, sns, sname));
            }
            else
            {
                EmitTypedValue(sb, indent, rs, slotLabel, elemClass.ScalarType ?? elementType,
                               slotRel, slotSize, options, color, enumList: enumList);
            }
        }
    }

    private static readonly string FindScript = CeFindScriptGenerator.Build();

    /// <summary>An element Cheat Engine shows as one row: a BCL primitive, an enum or a string.</summary>
    private static bool IsOneRowElement(string elementType, TemplateExportHelpers.TypeCategory category)
        => IsManagedString(elementType)
           || category == TemplateExportHelpers.TypeCategory.Enum
           || (!UnityTypeMap.Resolve(elementType).IsPointer
               && elementType.StartsWith("System.", StringComparison.Ordinal));

    /// <summary>The Find entry, when asked for. It searches the records after it in its group,
    /// so it goes after the collection's counters and before its items.</summary>
    private static void EmitFindScript(StringBuilder sb, string indent, RenderState rs, ExportOptions options)
    {
        if (!options.FindScripts) return;
        sb.Append(indent).Append("<CheatEntry>\n");
        sb.Append(indent).Append("  <ID>").Append(rs.Next()).Append("</ID>\n");
        sb.Append(indent).Append("  <Description>\"").Append(XmlEscape(CeFindScriptGenerator.Description))
          .Append("\"</Description>\n");
        sb.Append(indent).Append("  <VariableType>Auto Assembler Script</VariableType>\n");
        sb.Append(indent).Append("  <AssemblerScript>").Append(XmlEscape(FindScript)).Append("</AssemblerScript>\n");
        sb.Append(indent).Append("</CheatEntry>\n");
    }

    /// <summary>A raw array's length, from its header (max_length, pointer-sized after the
    /// object header and the bounds pointer), as a record of its own beside its items.</summary>
    private static void EmitArrayLengthRecord(StringBuilder sb, string indent, RenderState rs,
                                              ExportOptions options)
    {
        if (!options.CountRecords) return;
        int ptr = options.PointerSize == 4 ? 4 : 8;
        string type = ptr == 4 ? "System.Int32" : "System.Int64";
        EmitTypedValue(sb, indent, rs, FieldDesc("length", type, options, 3 * ptr),
                       type, RelAddr(3 * ptr), ptr, options);
    }

    /// <summary>A List's item count as a record of its own, beside its array.</summary>
    private static void EmitListSizeRecord(StringBuilder sb, string indent, RenderState rs, int sizeOffset,
                                           ExportOptions options)
    {
        if (!options.CountRecords) return;
        EmitTypedValue(sb, indent, rs, FieldDesc("_size", "System.Int32", options, sizeOffset),
                       "System.Int32", RelAddr(sizeOffset), 4, options);
    }

    /// <summary>List&lt;T&gt;._size at <paramref name="address"/>, the item count; null when it
    /// cannot be read or is no count of a list of that capacity.</summary>
    private static async Task<int?> ReadListCountAsync(
        ILiveExportSource live, ulong address, ulong capacity, CancellationToken ct)
    {
        try
        {
            ReadMemoryResult mem = await live.ReadMemoryAsync($"0x{address:X16}", 4, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(mem.Error) || mem.Hex is not { Length: >= 8 }) return null;
            int count = unchecked((int)(uint)ParseLePointer(mem.Hex, 4));
            return count >= 0 && (ulong)count <= capacity ? count : null;
        }
        catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { return null; }
    }

    /// <summary>True for an array slot that holds a struct to expand: primitives and enums are
    /// typed values, engine bookkeeping stays opaque.</summary>
    private static bool IsStructSlot(
        WalkedArrayElement elem, TemplateExportHelpers.TypeClass elemClass, string elementType,
        out string ns, out string name)
    {
        ns = name = string.Empty;
        return !string.IsNullOrEmpty(elem.Address)
            && elemClass.ScalarType is null
            && !IsEngineInternalType(elementType)
            && !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(elementType)
            && InstanceFieldClassifier.TryParseClassName(elementType, out ns, out name);
    }

    // ---------- Feature 2: metadata-driven fill of empty / null slots -------

    /// <summary>
    /// Emit an unallocated / empty collection (null field handle, or a List whose
    /// <c>_items</c> is null) as a fully-templated CE group: outer deref of the
    /// field pointer, an inner <c>_items</c> deref for List&lt;T&gt;, then
    /// <see cref="ExportOptions.ArrayWalkLimit"/> per-slot groups whose bodies come
    /// from the element class's METADATA layout (no live object needed). Every
    /// address is relative (slotRel / RelAddr), so once the game allocates the
    /// collection and writes instances into the slots CE dereferences the now-live
    /// pointers and the whole table resolves.
    /// <para/>
    /// Only REFERENCE element classes are filled: their slot stride is exactly the
    /// pointer size and each slot is a pointer deref. A VALUE-type element (struct
    /// / enum) is stored inline at a stride we cannot derive exactly from metadata
    /// (alignment / padding), so rather than risk a mis-strided, wrongly-deref'd
    /// table we fall back to a single watchable pointer leaf. Reference-vs-value is
    /// decided authoritatively from the element class's base type
    /// (System.ValueType / System.Enum ⇒ value), resolved once and reused per slot.
    /// </summary>
    private static async Task EmitFilledEmptyCollectionAsync(
        StringBuilder sb, string indent, RenderState rs, string desc, string rel,
        string elementType, (string ns, string name) elemSpec, bool isList,
        int ptr, int itemsOff, int dataOff,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        int currentDepth, CancellationToken ct)
    {
        // Resolve the element class once. If it can't be resolved, or it's a value
        // type (inline, unknown stride), don't fabricate a reference-array template
        // — emit the historical watchable pointer leaf instead.
        GetClassInfoResult? elemInfo = await ResolveClassInfoAsync(
            assemblyName, elemSpec.ns, elemSpec.name, live, ct).ConfigureAwait(false);
        if (elemInfo is null || TemplateExportHelpers.IsValueTypeClass(elemInfo))
        {
            EmitLeaf(sb, indent, rs, desc, vartype: PointerVartype(options), showAsHex: true,
                     address: rel, offsets: null);
            return;
        }

        string headerLabel = options.VerboseDescription
            ? $"{desc}  [empty, filled {options.ArrayWalkLimit} of {elementType}]"
            : desc;

        // Outer group: deref the field pointer (List object or array object).
        OpenGroup(sb, indent, rs, headerLabel, rel,
                  offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true);

        string elemIndent = indent + "  ";
        if (isList)
        {
            EmitListSizeRecord(sb, elemIndent, rs, itemsOff + ptr, options);
            EmitFindScript(sb, elemIndent, rs, options);
            OpenGroup(sb, elemIndent, rs, FieldDesc("_items", elementType + "[]", options), RelAddr(itemsOff),
                      offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                      varType: null, showAsHex: true);
            elemIndent += "  ";
        }
        else
        {
            EmitArrayLengthRecord(sb, elemIndent, rs, options);
            EmitFindScript(sb, elemIndent, rs, options);
        }

        bool slotDrill = (currentDepth + 1) < options.DrilldownDepth;
        rs.Report.TemplateArrays++;
        for (int i = 0; i < options.ArrayWalkLimit; ++i)
        {
            ct.ThrowIfCancellationRequested();
            if (rs.Full) break;
            string slotLabel  = $"[{i}]";
            string slotRel    = RelAddr(dataOff + i * ptr);   // reference elements → pointer stride
            string? elemColor = RecordColorFor(options, i);
            if (!slotDrill)
            {
                EmitLeaf(sb, elemIndent, rs, slotLabel,
                         vartype: PointerVartype(options), showAsHex: true, address: slotRel, offsets: null,
                         color: elemColor);
                continue;
            }
            OpenGroup(sb, elemIndent, rs, slotLabel, slotRel,
                      offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                      varType: null, showAsHex: true, color: elemColor);
            await EmitMetadataClassAsync(sb, elemIndent + "  ", rs, elemInfo, assemblyName,
                                         options, live, new HashSet<string>(), currentDepth + 2, ct)
                .ConfigureAwait(false);
            CloseGroup(sb, elemIndent);
        }

        if (isList) CloseGroup(sb, indent + "  ");
        CloseGroup(sb, indent);
    }

    /// <summary>Resolve a class layout across the same assembly candidates the live
    /// walk uses (owning assembly first, then well-known images by namespace).
    /// Returns null when nothing resolves. Soft-fails per candidate. A class without
    /// fields has no layout to show; <paramref name="allowNoFields"/> takes it all the
    /// same, for a caller that asks what kind of class it is.</summary>
    private static async Task<GetClassInfoResult?> ResolveClassInfoAsync(
        string? assemblyName, string ns, string name, ILiveExportSource live, CancellationToken ct,
        bool allowNoFields = false)
    {
        GetClassInfoResult? withoutFields = null;
        foreach (string asm in BuildExportAssemblyCandidates(assemblyName, ns))
        {
            GetClassInfoResult? info;
            try
            {
                ct.ThrowIfCancellationRequested();
                info = await live.GetClassInfoAsync(asm, ns, name, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { info = null; }
            if (info is null || !string.IsNullOrEmpty(info.Error)) continue;
            if (info.Fields is { Count: > 0 }) return info;
            withoutFields ??= info;
        }
        return allowNoFields ? withoutFields : null;
    }

    /// <summary><see cref="InstanceFieldClassifier.ArePointerSlotsAGuess"/>, after a look at the
    /// class itself: a DLL can leave the element class out of its walkArray reply and still
    /// find it by name.</summary>
    public static async Task<bool> ArePointerSlotsAGuessAsync(
        WalkArrayResult walk, string elementType, string? assemblyName, int pointerSize,
        ILiveExportSource live, CancellationToken ct)
    {
        if (!InstanceFieldClassifier.ArePointerSlotsAGuess(walk, elementType)) return false;
        if (walk.ElementIsValueType == true) return true;
        TemplateExportHelpers.TypeClass elemClass = await TemplateExportHelpers.ClassifyAsync(
            elementType, assemblyName, pointerSize,
            (ns, name, rct) => ResolveClassInfoAsync(assemblyName, ns, name, live, rct, allowNoFields: true),
            ct).ConfigureAwait(false);
        return !TemplateExportHelpers.HasPointerSlots(elemClass, elementType);
    }

    /// <summary>Discover the RICHEST concrete element type across a reference
    /// array's populated slots — the runtime class with the most fields (a Book
    /// among LibraryItemData). Header-walks each non-null slot (the concrete class
    /// is read from the object header), then resolves the winner's full metadata
    /// layout so every slot can be templated from it.
    /// <para/>
    /// Returns null (⇒ caller keeps the faithful per-slot walk) UNLESS the array
    /// shows actual TYPE VARIANCE — more than one distinct runtime type, or a
    /// runtime type different from the declared element type (a subclass). A
    /// monomorphic-exact array (every slot exactly the declared type) needs no
    /// normalization and keeps its per-slot live walk (which also preserves live
    /// values + resolves generic instantiations the metadata layer can't). The
    /// header walks are cheap (depth 1) and replace the per-slot DEEP walks the
    /// uniform template makes unnecessary.</summary>
    private static async Task<GetClassInfoResult?> DiscoverRichestElementAsync(
        List<WalkedArrayElement> elems,
        (string ns, string name) declared,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> visited, CancellationToken ct)
    {
        string? bestNs = null, bestName = null;
        int bestCount = -1;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool differsFromDeclared = false;
        // The fields of these walks are not followed, so no depth is left below them.
        SiblingWalks? walks = SiblingWalks.For(
            live, elems.Count,
            i => string.IsNullOrEmpty(elems[i].Ptr) || elems[i].Ptr == "0x0000000000000000"
                ? null
                : new PlannedWalk(WalkRequest.FromHeader(elems[i].Ptr!), int.MaxValue),
            assemblyName, options, visited);
        for (int slot = 0; slot < elems.Count; ++slot)
        {
            WalkedArrayElement e = elems[slot];
            if (string.IsNullOrEmpty(e.Ptr) || e.Ptr == "0x0000000000000000") continue;
            if (walks is not null) await walks.EnsureAsync(slot, ct).ConfigureAwait(false);
            WalkInstanceResult r;
            try
            {
                ct.ThrowIfCancellationRequested();
                r = await live.WalkInstanceFromHeaderAsync(e.Ptr!, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { continue; }
            if (!string.IsNullOrEmpty(r.Error) || string.IsNullOrEmpty(r.Name)) continue;
            string cns = r.Namespace ?? string.Empty;
            seen.Add($"{cns}.{r.Name}");
            if (!string.Equals(r.Name, declared.name, StringComparison.Ordinal)
                || !string.Equals(cns, declared.ns, StringComparison.Ordinal))
                differsFromDeclared = true;
            int c = r.Fields?.Count ?? 0;
            if (c > bestCount) { bestCount = c; bestNs = cns; bestName = r.Name; }
        }
        if (string.IsNullOrEmpty(bestName)) return null;
        // No variance (every populated slot is exactly the declared type) → no
        // normalization; the per-slot walk is already uniform and more faithful.
        if (seen.Count <= 1 && !differsFromDeclared) return null;
        GetClassInfoResult? richest = await ResolveClassInfoAsync(
            assemblyName, bestNs ?? string.Empty, bestName!, live, ct).ConfigureAwait(false);
        // Without a layout for each class of the template, the walks of the objects are
        // what is left.
        GetClassInfoResult? level = richest;
        for (int depth = 0; level is not null && depth < 32; ++depth)
        {
            if (TemplateExportHelpers.HasNoLayout(level)) return null;
            level = MetadataBase(level) is { } b
                ? await ResolveClassInfoAsync(assemblyName, b.Namespace ?? string.Empty, b.Name!, live, ct).ConfigureAwait(false)
                : null;
        }
        return richest;
    }

    /// <summary>The base class whose fields a metadata layout goes on with. Null at a framework
    /// or value-type base (System.Object / ValueType / Enum and any framework namespace).</summary>
    private static ClassRef? MetadataBase(GetClassInfoResult info)
        => info.Parent is { Name: { Length: > 0 } name } parent
           && !(parent.Namespace == "System" && name is "Object" or "ValueType" or "Enum")
           && !IsFrameworkReferenceType($"{parent.Namespace}.{name}")
            ? parent
            : null;

    /// <summary>
    /// Emit a class's field tree from METADATA (<c>getClassInfo</c>) rather than a
    /// live object — fills null pointer slots / empty collections so they
    /// carry the same structure a populated instance would. Resolves the class,
    /// then delegates to <see cref="EmitMetadataClassAsync"/>. Silent no-op when
    /// the class can't be resolved.
    /// </summary>
    private static async Task EmitMetadataBodyAsync(
        StringBuilder sb, string indent, RenderState rs,
        string? assemblyName, string ns, string name, ExportOptions options,
        ILiveExportSource live, HashSet<string> typeVisited, int currentDepth,
        CancellationToken ct, List<FieldEntry>? derived = null)
    {
        GetClassInfoResult? info = await ResolveClassInfoAsync(assemblyName, ns, name, live, ct)
            .ConfigureAwait(false);
        if (info is null) return;
        await EmitMetadataClassAsync(sb, indent, rs, info, assemblyName, options, live,
                                     typeVisited, currentDepth, ct, derived: derived).ConfigureAwait(false);
    }

    /// <summary>Emit an already-resolved class's inherited-then-declared fields.
    /// Walks the base-class chain first (mirrors the live inheritance-chain walk),
    /// bounded by a type-keyed visited set + <see cref="ExportOptions.DrilldownDepth"/>.
    /// Every field is addressed relative to the (deref'd) object, or to the inline
    /// struct when <paramref name="offsetAdjust"/> strips its boxed header.
    /// <paramref name="derived"/> holds the fields of the classes derived from this one.</summary>
    private static async Task EmitMetadataClassAsync(
        StringBuilder sb, string indent, RenderState rs, GetClassInfoResult info,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> typeVisited, int currentDepth, CancellationToken ct,
        int offsetAdjust = 0, List<FieldEntry>? derived = null)
    {
        string typeKey = $"{info.Namespace}.{info.Name}";
        if (!typeVisited.Add(typeKey)) return;   // self-referential type — stop
        try
        {
            // Its bases are ordinary classes again, so the walk up goes on.
            bool known = TemplateExportHelpers.ReportLayout(info, rs.Report);
            List<FieldEntry> layout = known ? TemplateExportHelpers.ChainFields(info, null) : new List<FieldEntry>();
            if (derived is not null) layout.AddRange(derived);
            // Inherited fields first.
            if (MetadataBase(info) is { } parent)
            {
                await EmitMetadataBodyAsync(sb, indent, rs, assemblyName,
                                            parent.Namespace ?? string.Empty, parent.Name!, options,
                                            live, typeVisited, currentDepth, ct, layout).ConfigureAwait(false);
            }
            if (known && info.Fields is { Count: > 0 } fields)
            {
                foreach (FieldEntry fld in fields)
                {
                    ct.ThrowIfCancellationRequested();
                    if (rs.Full) return;
                    if (fld.Static) continue;
                    await EmitMetadataFieldAsync(sb, indent, rs, fld, assemblyName,
                                                 options, live, typeVisited, currentDepth, ct,
                                                 offsetAdjust,
                                                 TemplateExportHelpers.RoomAt(layout, fld.Offset))
                        .ConfigureAwait(false);
                }
            }
        }
        finally { typeVisited.Remove(typeKey); }
    }

    /// <summary>One metadata field → CE entry. Known values → typed leaf; String →
    /// the standard deref group (no live length → fallback / MinStringChars floor).
    /// Any other type is classified from its class, since <see cref="UnityTypeMap"/>
    /// calls every unknown type a pointer: enum → inline leaf of its underlying
    /// width; value struct → inline group (NO deref) + recurse; game reference →
    /// pointer deref group + recurse. Collections, engine / framework references, an
    /// unresolvable type and a depth-capped reference are a watchable pointer leaf
    /// (a metadata layout has no live SZARRAY offset, so nested arrays are never
    /// fabricated). <paramref name="room"/> is the distance to the next field: no leaf
    /// whose width is a guess is wider.</summary>
    private static async Task EmitMetadataFieldAsync(
        StringBuilder sb, string indent, RenderState rs, FieldEntry fld,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        HashSet<string> typeVisited, int currentDepth, CancellationToken ct,
        int offsetAdjust, int room)
    {
        int ptr = TemplateExportHelpers.NormalizePointerSize(options.PointerSize);
        int offset = Math.Max(0, fld.Offset - offsetAdjust);
        string desc = FieldDesc(fld.Name, fld.Type, options, offset);
        string rel  = RelAddr(offset);
        ManagedTypeShape shape = UnityTypeMap.Resolve(fld.Type, ptr);

        if (!shape.IsPointer)
        {
            EmitTypedValue(sb, indent, rs, desc, fld.Type, rel, shape.SizeBytes, options);
            return;
        }
        if (IsManagedString(fld.Type))
        {
            EmitStringDerefGroup(sb, indent, rs, desc, rel, charLength: null, options);
            return;
        }
        if (!string.IsNullOrEmpty(fld.Type) && UnityTypeMap.IsCollectionType(fld.Type!))
        {
            EmitLeaf(sb, indent, rs, desc, vartype: PointerVartype(options),
                     showAsHex: true, address: rel, offsets: null);
            return;
        }

        TemplateExportHelpers.ClassResolver resolve =
            (cns, cname, rct) => ResolveClassInfoAsync(assemblyName, cns, cname, live, rct);
        TemplateExportHelpers.TypeClass tc = await TemplateExportHelpers.ClassifyFieldAsync(
            fld, assemblyName, ptr, resolve, ct).ConfigureAwait(false);

        if (tc.Category is TemplateExportHelpers.TypeCategory.Enum
                        or TemplateExportHelpers.TypeCategory.KnownValue)
        {
            int list = await EnumListForAsync(rs, tc, fld.Type, fld.EnumClass, options, ct).ConfigureAwait(false);
            EmitTypedValue(sb, indent, rs, desc, tc.ScalarType, rel, tc.SafeSize, options, enumList: list);
            return;
        }
        if (tc.Category == TemplateExportHelpers.TypeCategory.Unresolved) rs.Report.Unresolved(fld.Type);

        bool valueStruct = tc.Category == TemplateExportHelpers.TypeCategory.ValueStruct;
        bool drill = currentDepth < options.DrilldownDepth && tc.LayoutKnown
            && !IsEngineInternalType(fld.Type)
            && (valueStruct ? !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(fld.Type)
                            : tc.Category == TemplateExportHelpers.TypeCategory.Reference
                              && !IsFrameworkReferenceType(fld.Type));
        if (!drill)
        {
            if (currentDepth >= options.DrilldownDepth && tc.LayoutKnown
                && !TemplateExportHelpers.IsFrameworkOrEngineNamespace(fld.Type)
                && (valueStruct || tc.Category == TemplateExportHelpers.TypeCategory.Reference))
                rs.Report.DepthStops++;
            int size = valueStruct
                ? (await TemplateExportHelpers.LayoutOfAsync(
                    tc, assemblyName, ptr, resolve, ct).ConfigureAwait(false)).SafeSize
                : Math.Min(ptr, room);
            EmitTypedValue(sb, indent, rs, desc, null, rel, size, options);
            return;
        }

        // Value struct = inline group (NO Offsets — storage lives at parent+offset,
        // without the object header its class offsets include); reference = pointer
        // deref group (Offsets=[0]).
        OpenGroup(sb, indent, rs, desc, rel,
                  offsets: valueStruct ? null : new[] { 0 },
                  collapsed: options.CollapsePointerNodes, varType: null, showAsHex: true);
        await EmitMetadataClassAsync(sb, indent + "  ", rs, tc.Info!, assemblyName,
                                     options, live, typeVisited, currentDepth + 1, ct,
                                     valueStruct ? TemplateExportHelpers.ComputeValueTypeHeaderAdjust(tc.Info!, ptr) : 0)
            .ConfigureAwait(false);
        CloseGroup(sb, indent);
    }

    /// <summary>
    /// "Copy CE field" — render one or more selected Inspector field nodes, each
    /// as a STANDALONE subtree rooted at the address the caller gives it, with the
    /// same value decode + relative drilldown the in-place export uses (depth-bounded
    /// by <paramref name="options"/>). Several nodes go into a single
    /// CheatTable. A pointer / string / collection field expands here too.
    ///
    /// Each tuple is (field, rootAddress): the reconstructed
    /// <see cref="WalkedField"/> as the Inspector saw it, plus the address its TOP
    /// entry carries: the absolute one of the field's own storage, or its distance
    /// from the parent (<c>+28</c>), which resolves where the table is pasted directly
    /// UNDER that parent in CE. Children stay relative beneath it either way.
    ///
    /// <paramref name="within"/> has one item per node: the array a relative root counts
    /// from when that is not the parent's own object. Its group is written around the
    /// node, once for neighbours that share the same one.
    /// </summary>
    public static async Task<string> RenderFieldNodesLiveAsync(
        IReadOnlyList<(WalkedField field, string rootAddress)> nodes,
        string? assemblyName, ExportOptions options, ILiveExportSource live,
        CancellationToken ct = default, IProgress<int>? progress = null,
        ExportReport? report = null, IReadOnlyList<InnerArray?>? within = null)
    {
        var rs = new RenderState(options, live, assemblyName, report, progress, capacity: 2048);
        StringBuilder sb = rs.Sb;
        live = TemplateExportHelpers.Memoize(live);
        sb.Append("<CheatTable>\n");
        sb.Append("  <CheatEntries>\n");

        // NOTE: do NOT probe pointer size by header-walking a node's root here.
        // Unlike the full RenderLiveAsync path (whose root IS an object header),
        // a "Copy CE field" root is the field's own STORAGE address — for a
        // pointer / List / array field that storage holds an object pointer, so
        // WalkInstanceFromHeader read it AS a klass and the DLL dereferenced a
        // managed-object pointer as a class → CTD (the haluCircuitList crash).
        // The caller's options.PointerSize already comes from the authoritative
        // per-process backend detection (GamePointerSize), so there is nothing to
        // correct — use it directly.

        InnerArray? open = null;
        for (int i = 0; i < nodes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (rs.Full) break;
            (WalkedField field, string rootAddress) = nodes[i];
            InnerArray? inner = within?[i];
            if (!ReferenceEquals(inner, open))
            {
                if (open is not null) CloseGroup(sb, "    ");
                open = inner;
                if (inner is not null)
                    OpenGroup(sb, "    ", rs, FieldDesc(inner.Name, inner.Type, options), RelAddr(inner.Offset),
                              offsets: new[] { 0 }, collapsed: options.CollapsePointerNodes,
                              varType: null, showAsHex: true);
            }
            var visited = new HashSet<string>();
            await EmitWalkedFieldLiveAsync(sb, open is null ? "    " : "      ", rs, field, assemblyName,
                                           options, live, visited,
                                           currentDepth: 0, ct,
                                           addrOverride: rootAddress)
                .ConfigureAwait(false);
        }
        if (open is not null) CloseGroup(sb, "    ");

        rs.Enums.PlaceOwners("    ");
        sb.Append("  </CheatEntries>\n");
        sb.Append("</CheatTable>\n");
        return rs.Build();
    }

    // ---------- Relative-addressing helpers -------------------------------

    /// <summary>Format a managed field offset as a CE relative address
    /// (<c>+{hex}</c>). Negative offsets shouldn't occur for managed layouts;
    /// guarded to <c>+0</c> just in case.</summary>
    private static string RelAddr(int offset)
        => offset >= 0
            ? "+" + offset.ToString("X", CultureInfo.InvariantCulture)
            : "+0";

    /// <summary>True for a managed <c>System.String</c> field/element type.</summary>
    private static bool IsManagedString(string? type)
        => string.Equals(type, "System.String", StringComparison.Ordinal);

    /// <summary>
    /// Emit a managed-String value as a 2-level relative deref group, matching
    /// the canonical CE ".NET string dissect" shape:
    ///   group <Address>{rel}</Address> Offsets=[0]   (deref String object)
    ///     length (int32)  @ +2*ptr
    ///     chars  (String) @ +2*ptr+4   (Unicode, zero-terminated)
    /// <paramref name="rel"/> is the relative address of the String reference
    /// within its parent. Pointer size selects the header width (x64 → chars at
    /// +0x14, x86 → +0xC).
    ///
    /// The two child rows use NEUTRAL labels ("length (int32)" / "chars
    /// (UTF-16)") rather than concrete field names like <c>m_stringLength</c> /
    /// <c>_firstChar</c>: those are read from the String class's metadata and
    /// vary per game / runtime (m_length, m_firstChar, _stringLength, …). We
    /// don't resolve them here, so emitting a specific name would imply a
    /// metadata-sourced symbol we never read. The offsets are layout-fixed and
    /// correct regardless of what the game calls the fields.
    /// </summary>
    private static void EmitStringDerefGroup(
        StringBuilder sb, string indent, RenderState rs,
        string description, string rel, int? charLength, ExportOptions options,
        string? color = null)
    {
        int ptr = options.PointerSize == 4 ? 4 : 8;
        int lenOff   = 2 * ptr;          // int32 length
        int charsOff = 2 * ptr + 4;      // first UTF-16 char

        if (options.CollapseStrings)
        {
            EmitUnicodeStringRecord(sb, indent, rs, description, rel, new[] { charsOff }, charLength, options, color);
            return;
        }

        OpenGroup(sb, indent, rs, description, rel,
                  offsets: new[] { 0 }, collapsed: true,
                  varType: null, showAsHex: true, color: color);

        string childIndent = indent + "  ";
        EmitLeaf(sb, childIndent, rs, "length (int32)",
                 vartype: "4 Bytes", showAsHex: false, showAsSigned: false,
                 address: RelAddr(lenOff), offsets: null);

        EmitUnicodeStringRecord(sb, childIndent, rs, "chars (UTF-16)", RelAddr(charsOff), offsets: null,
                                charLength, options, color: null);

        CloseGroup(sb, indent);
    }

    /// <summary>A managed string's characters as one CE String record, read up to its
    /// terminator.</summary>
    private static void EmitUnicodeStringRecord(
        StringBuilder sb, string indent, RenderState rs, string description, string address,
        int[]? offsets, int? charLength, ExportOptions options, string? color)
    {
        sb.Append(indent).Append("<CheatEntry>\n");
        sb.Append(indent).Append("  <ID>").Append(rs.Next()).Append("</ID>\n");
        sb.Append(indent).Append("  <Description>\"").Append(XmlEscape(description)).Append("\"</Description>\n");
        if (color is not null)
            sb.Append(indent).Append("  <Color>").Append(color).Append("</Color>\n");
        sb.Append(indent).Append("  <ShowAsSigned>0</ShowAsSigned>\n");
        sb.Append(indent).Append("  <VariableType>String</VariableType>\n");
        sb.Append(indent).Append("  <Length>")
          .Append(TemplateExportHelpers.CeStringLength(charLength, options.MinStringChars).ToString(CultureInfo.InvariantCulture))
          .Append("</Length>\n");
        sb.Append(indent).Append("  <Unicode>1</Unicode>\n");
        sb.Append(indent).Append("  <CodePage>0</CodePage>\n");
        sb.Append(indent).Append("  <ZeroTerminate>1</ZeroTerminate>\n");
        if (!options.EditableStringRecords)
            sb.Append(indent).Append("  <DropDownList ReadOnly=\"1\">")
              .Append(XmlEscape(StringRecordReadOnlyList)).Append("</DropDownList>\n");
        sb.Append(indent).Append("  <Address>").Append(XmlEscape(address)).Append("</Address>\n");
        EmitOffsets(sb, indent + "  ", offsets);
        sb.Append(indent).Append("</CheatEntry>\n");
    }

    /// <summary>
    /// The drop-down list that makes a String record read-only in CE's value editor. CE writes a
    /// typed value whole plus its terminator whatever <c>&lt;Length&gt;</c> says (it grows Length to
    /// fit: cheat-engine 7.5 MemoryRecordUnit.pas, <c>TMemoryRecord.SetValue</c>), and a managed
    /// string is allocated at its exact length, so a longer value overwrites the next heap object.
    /// A record with a drop-down list gets no inline editor, and CE's list dialog, when user input
    /// is disallowed, offers only the listed items, drops a trailing <c>*</c> entry and writes
    /// nothing when none is picked; this list's one entry is that <c>*</c>. DisplayValueAsItem stays
    /// off, so the value column shows the live string.
    /// <para>CE still writes the record from a multi-record edit begun on another record, a parent
    /// that passes its value to its children, a hotkey, a freeze, or Lua's <c>memrec.Value</c>.</para>
    /// </summary>
    internal const string StringRecordReadOnlyList =
        "*:read-only -- CE would write a typed string whole, past the buffer the game allocated";
}
