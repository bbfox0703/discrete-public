// CeXmlExporter.cs — emits a Cheat Engine cheat-table address-list XML
// (.CT-importable) describing a Unity managed class as a tree of
// <CheatEntry> / <CheatEntries>.
//
// Output shape (canonical, matches a CE "Save selected" round-trip):
//
//   <CheatTable>
//     <CheatEntries>
//       <CheatEntry>
//         <ID>0</ID>
//         <Description>"...root..."</Description>
//         <ShowAsHex>1</ShowAsHex>
//         <ShowAsSigned>0</ShowAsSigned>
//         <GroupHeader>1</GroupHeader>
//         <Address>{baseAddress}</Address>
//         <CheatEntries>
//           <CheatEntry> ... +0xNN scalar leaf ... </CheatEntry>
//           <CheatEntry GroupHeader=1 ... +0xNN pointer ... <Offsets><Offset>0</Offset></Offsets>
//             <CheatEntries>... drilldown ...</CheatEntries>
//           </CheatEntry>
//         </CheatEntries>
//       </CheatEntry>
//     </CheatEntries>
//   </CheatTable>
//
// Conventions:
//  - Scalar leaf: <Address>+{offset}</Address>, no <Offsets>.
//  - Pointer / array group: <Address>+{offset}</Address> + <Offsets><Offset>0</Offset></Offsets>
//    so CE dereferences the qword at offset before applying child offsets.
//  - Per-element array entries: <Address>+{i*elemSize}</Address>, no Offsets
//    (parent already dereferenced the data buffer).
//  - <Options moHideChildren="1" moDeactivateChildrenAsWell="1"/> on pointer/
//    array group nodes when ExportOptions.CollapsePointerNodes is true — CE
//    opens those branches collapsed, keeping the table clean for the user.
//
// Drilldown shares the IClassInfoLookup contract with CsxExporter.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Core.Services.Export;

public static partial class CeXmlExporter
{
    /// <summary>
    /// Render a CE table around <paramref name="self"/> rooted at
    /// <paramref name="baseAddress"/>. <paramref name="baseAddress"/> is
    /// emitted verbatim into the root entry's <c>&lt;Address&gt;</c>; CE
    /// accepts hex with or without "0x", a symbol, or an expression.
    /// </summary>
    public static async Task<string> RenderAsync(
        string             baseAddress,
        GetClassInfoResult self,
        IReadOnlyList<GetClassInfoResult>? ancestors,
        string?            assemblyName,
        ExportOptions      options,
        IClassInfoLookup?  lookup,
        CancellationToken  ct = default,
        IProgress<int>?    progress = null,
        ExportReport?      report = null)
    {
        ct.ThrowIfCancellationRequested();

        // Live mode: real instance address + ILiveExportSource hookup.
        // Falls through to template mode if either pre-condition is missing.
        if (options.LiveData
            && lookup is ILiveExportSource live
            && TryParseHexAddress(baseAddress, out ulong baseAbs))
        {
            return await RenderLiveAsync(
                baseAbs, self, assemblyName, options, live, ct, progress, report)
                .ConfigureAwait(false);
        }

        var rs = new RenderState(options, lookup, assemblyName, report, progress, capacity: 4096);
        StringBuilder sb = rs.Sb;
        lookup = TemplateExportHelpers.Memoize(lookup);
        ancestors = TemplateExportHelpers.WithKnownLayout(ancestors, rs.Report);
        self = TemplateExportHelpers.WithKnownLayout(self, rs.Report);
        var visited = new HashSet<string>();

        sb.Append("<CheatTable>\n");
        sb.Append("  <CheatEntries>\n");

        int ptr = TemplateExportHelpers.NormalizePointerSize(options.PointerSize);
        string layoutTag = ptr == 4 ? "x86 layout" : "x64 layout";
        string rootName  = $"{StructLabel(self, assemblyName, rs.NameMap)} ({layoutTag})";
        OpenGroup(sb, "    ", rs, rootName, baseAddress,
                  offsets: null, collapsed: options.CollapsePointerNodes,
                  varType: PointerVartype(options), showAsHex: true);

        // Inherited fields first, then self's declared fields.
        await EmitObjectFieldsAsync(sb, "      ", rs, self, ancestors,
                                    assemblyName, options, lookup, visited,
                                    currentDepth: 0, ct).ConfigureAwait(false);

        rs.Enums.PlaceOwners("      ");
        CloseGroup(sb, "    ");

        sb.Append("  </CheatEntries>\n");
        sb.Append("</CheatTable>\n");
        return rs.Build();
    }

    // ---------- Live-data mode -------------------------------------------

    /// <summary>
    /// Live render: every entry uses an absolute address, no <c>+offset</c>
    /// chains, no <c>&lt;Offsets&gt;</c> dereferences. For pointer fields the
    /// exporter <c>readMemory</c>s the qword and recurses into the pointed-to
    /// object; for collection fields it <c>walkArray</c>s and emits one
    /// concrete-rooted child per slot. Caller is responsible for keeping
    /// the game running while the export executes — every node on the wire
    /// becomes one or two pipe RPCs.
    /// </summary>
    private static async Task<string> RenderLiveAsync(
        ulong              baseAbs,
        GetClassInfoResult self,
        string?            assemblyName,
        ExportOptions      options,
        ILiveExportSource  live,
        CancellationToken  ct,
        IProgress<int>?    progress,
        ExportReport?      report)
    {
        var rs = new RenderState(options, live, assemblyName, report, progress, capacity: 8192);
        StringBuilder sb = rs.Sb;
        live = TemplateExportHelpers.Memoize(live);
        // The root is on the page already: a pointer back to it is a cycle like any other.
        // The key is the DLL's own spelling of a pointer.
        var visited = new HashSet<string> { $"0x{baseAbs:X16}" };

        sb.Append("<CheatTable>\n");
        sb.Append("  <CheatEntries>\n");

        // walkInstance walks the FULL inheritance chain and returns
        // pre-classified, pre-decoded fields (enum / string / value-type flags
        // + real addresses), so the named root walk already includes inherited
        // members. This is the same path the Inspector grid uses, so the CE table
        // matches what the user sees.
        // Done BEFORE OpenGroup so the DLL-reported pointer size can correct
        // `options` for the whole emit (see below).
        // A failed root walk leaves nothing to export, so it fails the export
        // instead of producing a table that holds the root group only.
        ct.ThrowIfCancellationRequested();
        WalkInstanceResult root = await live.WalkInstanceAsync(
            $"0x{baseAbs:X16}", assemblyName ?? string.Empty,
            self.Namespace, self.Name ?? string.Empty, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(root.Error))
            throw new InvalidOperationException($"walkInstance failed at 0x{baseAbs:X16}: {root.Error}");

        // Prefer the DLL's authoritative pointer size over the caller-supplied
        // one (the UI's handshake-cached GamePointerSize can be 0/stale at
        // export time → x64 String offsets + a broken List._items deref on a
        // 32-bit target). 4 or 8 only; ignore 0 / garbage.
        if (root.PointerSize == 4 || root.PointerSize == 8)
            options = options with { PointerSize = root.PointerSize };

        string rootName  = $"{StructLabel(self, assemblyName, rs.NameMap)} @ 0x{baseAbs:X16}";
        OpenGroup(sb, "    ", rs, rootName, $"0x{baseAbs:X16}",
                  offsets: null, collapsed: options.CollapsePointerNodes,
                  varType: PointerVartype(options), showAsHex: true);

        if (root.Fields is { Count: > 0 } rootFields)
        {
            await EmitWalkedFieldsLiveAsync(sb, "      ", rs, rootFields, assemblyName,
                                            options, live, visited, depth: 0, ct).ConfigureAwait(false);
        }

        rs.Enums.PlaceOwners("      ");
        CloseGroup(sb, "    ");
        sb.Append("  </CheatEntries>\n");
        sb.Append("</CheatTable>\n");
        return rs.Build();
    }

    // ---------- Hex / type helpers ---------------------------------------

    /// <summary>Try to parse an address argument as a real hex pointer (0x... or bare hex).</summary>
    private static bool TryParseHexAddress(string? input, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return ulong.TryParse(s, NumberStyles.HexNumber,
                              CultureInfo.InvariantCulture, out value);
    }

    private static ulong ParseHexLoose(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        string t = s.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t.Substring(2);
        return ulong.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong v) ? v : 0;
    }

    /// <summary>Reorder a little-endian hex blob (<paramref name="byteCount"/> bytes:
    /// 4 on x86 or 8 on x64) into a host-order pointer value. Returns 0 on truncated
    /// or invalid hex input.</summary>
    private static ulong ParseLePointer(string leHex, int byteCount)
    {
        if (byteCount is < 1 or > 8) return 0;
        int hexLen = byteCount * 2;
        if (leHex.Length < hexLen) return 0;
        Span<byte> bytes = stackalloc byte[8];
        for (int i = 0; i < byteCount; ++i)
        {
            if (!byte.TryParse(leHex.AsSpan(i * 2, 2), NumberStyles.HexNumber,
                               CultureInfo.InvariantCulture, out bytes[i]))
                return 0;
        }
        ulong v = 0;
        for (int i = byteCount - 1; i >= 0; --i) v = (v << 8) | bytes[i];
        return v;
    }

    // List<T> reaches the exporter in two wire forms: the IL-form
    // "System.Collections.Generic.List`1<T>" (offline metadata) and the
    // demangled "System.Collections.Generic.List<T>" (live runtime
    // resolver). Strip whichever is present and return the inner element
    // type so live List<T> fields drill per-slot instead of being mistaken
    // for a pointer-to-element.
    private static bool TryStripListGeneric(string t, out string inner)
    {
        inner = string.Empty;
        if (!t.EndsWith(">", StringComparison.Ordinal)) return false;
        int lt = t.IndexOf('<');
        if (lt <= 0) return false;
        string outer = t.Substring(0, lt);
        if (outer != "System.Collections.Generic.List`1" &&
            outer != "System.Collections.Generic.List")
            return false;
        inner = t.Substring(lt + 1, t.Length - lt - 2).Trim();
        return true;
    }

    /// <summary>The class of the slots of an array or <c>List&lt;T&gt;</c> whose element type is
    /// <paramref name="elementType"/>. Null when a slot holds another array or list: it is a pointer
    /// to that object, and the class further in would give it a wrong stride and wrong fields.</summary>
    private static (string ns, string name)? SplitElementClass(string? elementType)
    {
        if (string.IsNullOrEmpty(elementType)) return null;
        string t = elementType;
        if (t.EndsWith(']') || TryStripListGeneric(t, out _)) return null;
        if (t.StartsWith("System.", StringComparison.Ordinal)) return null; // primitives — let DLL table handle
        if (t.IndexOf('.') < 0) return (string.Empty, t);
        int dot = t.LastIndexOf('.');
        return (t.Substring(0, dot), t.Substring(dot + 1));
    }

    /// <summary>CE VariableType for a raw pointer-sized slot (IntPtr / object
    /// reference / List/array handle): "4 Bytes" on x86, "8 Bytes" on x64.
    /// A managed reference is sizeof(void*), so a 32-bit target MUST emit
    /// "4 Bytes" or CE reads 8 and the next field overlaps.</summary>
    private static string PointerVartype(ExportOptions options)
        => options.PointerSize == 4 ? "4 Bytes" : "8 Bytes";

    /// <summary>
    /// Single-field "pointer chain" export with optional drilldown — emits a
    /// CE table containing one root entry rooted at <paramref name="baseAddress"/>
    /// for the given field. Honors <paramref name="options"/> the same way the
    /// full export does, so a depth=1 ArrayLimit=8 export of a class-pointer
    /// field will resolve to the same nested structure shown in the full
    /// table. Useful for "right-click on field → Copy CE field" workflows
    /// where the user only wants one record pasted into CE.
    /// </summary>
    public static Task<string> RenderFieldAsync(
        string             baseAddress,
        FieldEntry         field,
        GetClassInfoResult declaringClass,
        string?            assemblyName,
        ExportOptions      options,
        IClassInfoLookup?  lookup,
        CancellationToken  ct = default,
        IReadOnlyList<FieldEntry>? layout = null,
        ExportReport?      report = null)
        => RenderFieldsAsync(baseAddress, new[] { field }, declaringClass,
                             assemblyName, options, lookup, ct, layout, report);

    /// <summary>
    /// Multi-field variant of <see cref="RenderFieldAsync"/> — emits one
    /// <c>&lt;CheatEntry&gt;</c> per supplied field, all wrapped in a single
    /// declaring-class GroupHeader rooted at <paramref name="baseAddress"/>.
    /// Drives the Fields-tab "Copy CE field" right-click when the user has
    /// multi-selected rows (Ctrl/Shift-click); single-element input matches
    /// the single-field shape byte-for-byte so the legacy path is unaffected.
    /// </summary>
    /// <param name="layout">The fields of every class of the object, where the caller has
    /// them: what bounds a field of unknown width.</param>
    public static async Task<string> RenderFieldsAsync(
        string                     baseAddress,
        IReadOnlyList<FieldEntry>  fields,
        GetClassInfoResult         declaringClass,
        string?                    assemblyName,
        ExportOptions              options,
        IClassInfoLookup?          lookup,
        CancellationToken          ct = default,
        IReadOnlyList<FieldEntry>? layout = null,
        ExportReport?              report = null)
    {
        if (fields is null || fields.Count == 0)
            throw new ArgumentException("at least one field required", nameof(fields));
        ct.ThrowIfCancellationRequested();

        var rs = new RenderState(options, lookup, assemblyName, report, progress: null, capacity: 1024);
        StringBuilder sb = rs.Sb;
        lookup = TemplateExportHelpers.Memoize(lookup);
        var visited = new HashSet<string>();

        sb.Append("<CheatTable>\n");
        sb.Append("  <CheatEntries>\n");

        // Single-row preserves the historical "Class.field" label so existing
        // exports and the unit-test snapshot don't churn. Multi-row uses the
        // bare class label because the entries underneath have different
        // names — putting any one of them in the header would mislead.
        string rootName = fields.Count == 1
            ? $"{StructLabel(declaringClass, assemblyName, rs.NameMap)}.{fields[0].Name}"
            : StructLabel(declaringClass, assemblyName, rs.NameMap);
        // Wrap in a base-address group so each field's relative +0xNN address
        // resolves correctly without polluting the user's existing CE table.
        OpenGroup(sb, "    ", rs, rootName, baseAddress,
                  offsets: null, collapsed: false, varType: PointerVartype(options), showAsHex: true);
        List<FieldEntry> known = TemplateExportHelpers.ChainFields(declaringClass, null);
        known.AddRange(fields);
        if (layout is not null) known.AddRange(layout);
        foreach (FieldEntry field in fields)
        {
            if (LeaveOutWithoutOffset(field, declaringClass, rs.Report)) continue;
            await EmitOneFieldAsync(sb, "      ", rs, field,
                                    isInherited: false, assemblyName,
                                    options, lookup, visited,
                                    currentDepth: 0, ct,
                                    room: TemplateExportHelpers.RoomAt(known, field.Offset))
                .ConfigureAwait(false);
        }
        rs.Enums.PlaceOwners("      ");
        CloseGroup(sb, "    ");

        sb.Append("  </CheatEntries>\n");
        sb.Append("</CheatTable>\n");
        return rs.Build();
    }

    /// <summary>Whether <paramref name="field"/> belongs to a generic definition without a layout,
    /// which <paramref name="report"/> is told. A field that <paramref name="declaringClass"/> does
    /// not declare comes from another class of the same object: its offset alone tells, because an
    /// object starts with its header.</summary>
    private static bool LeaveOutWithoutOffset(
        FieldEntry field, GetClassInfoResult declaringClass, ExportReport report)
    {
        if (field.Static || field.Offset > 0) return false;
        if (declaringClass.Fields is not { } own || own.Contains(field))
            return !TemplateExportHelpers.ReportLayout(declaringClass, report);
        if (TemplateExportHelpers.IsValueTypeClass(declaringClass)) return false;
        report.WithoutOffset(field.Name);
        return true;
    }

    // ---------- Field emission -------------------------------------------

    /// <summary>The fields of a whole object, inherited ones first.</summary>
    private static async Task EmitObjectFieldsAsync(
        StringBuilder sb, string indent, RenderState rs,
        GetClassInfoResult info, IReadOnlyList<GetClassInfoResult>? ancestors,
        string? assemblyName, ExportOptions options,
        IClassInfoLookup? lookup, HashSet<string> visited,
        int currentDepth, CancellationToken ct)
    {
        List<FieldEntry> layout = TemplateExportHelpers.ChainFields(info, ancestors);
        if (ancestors is { Count: > 0 })
        {
            foreach (GetClassInfoResult anc in ancestors)
                await EmitFieldsAsync(sb, indent, rs, anc, isInherited: true,
                                      assemblyName, options, lookup, visited,
                                      currentDepth, ct, layout: layout).ConfigureAwait(false);
        }
        await EmitFieldsAsync(sb, indent, rs, info, isInherited: false,
                              assemblyName, options, lookup, visited,
                              currentDepth, ct, layout: layout).ConfigureAwait(false);
    }

    private static async Task EmitFieldsAsync(
        StringBuilder sb, string indent, RenderState rs,
        GetClassInfoResult info, bool isInherited,
        string? assemblyName, ExportOptions options,
        IClassInfoLookup? lookup, HashSet<string> visited,
        int currentDepth, CancellationToken ct, int offsetAdjust = 0,
        IReadOnlyList<FieldEntry>? layout = null)
    {
        if (info.Fields is not { Count: > 0 } fields) return;
        // The rest of the inheritance chain, where it is known: a derived class's first field
        // follows its base's last one.
        layout ??= fields;
        foreach (FieldEntry f in fields.Where(x => !x.Static))
        {
            ct.ThrowIfCancellationRequested();
            if (rs.Full) return;
            await EmitOneFieldAsync(sb, indent, rs, f, isInherited,
                                    assemblyName, options, lookup, visited,
                                    currentDepth, ct, offsetAdjust,
                                    TemplateExportHelpers.RoomAt(layout, f.Offset)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Per-field template emit. Resolves unknown types via
    /// <paramref name="lookup"/> to distinguish <c>System.Enum</c> (inline
    /// scalar leaf), <c>System.ValueType</c> (inline non-deref group), and
    /// reference classes (<c>Offsets=[0]</c> deref group). Contiguous
    /// collections (<c>T[]</c> and <c>List&lt;T&gt;</c>) emit proper
    /// SZARRAY (<c>4*ptr</c>) and <c>_items</c> (<c>2*ptr</c>) pointer chains.
    /// <paramref name="room"/> is the distance to the next field: no leaf whose width is a
    /// guess is wider.
    /// </summary>
    private static async Task EmitOneFieldAsync(
        StringBuilder sb, string indent, RenderState rs,
        FieldEntry f, bool isInherited,
        string? assemblyName, ExportOptions options,
        IClassInfoLookup? lookup, HashSet<string> visited,
        int currentDepth, CancellationToken ct, int offsetAdjust = 0, int room = int.MaxValue)
    {
        int ptr = TemplateExportHelpers.NormalizePointerSize(options.PointerSize);
        int fieldOffset = Math.Max(0, f.Offset - offsetAdjust);
        ManagedTypeShape shape = UnityTypeMap.Resolve(f.Type);
        string desc = FieldDesc(f.Name, f.Type, options, options.DescShowOffset ? fieldOffset : null);
        if (isInherited && options.VerboseDescription) desc += "  (inherited)";
        string addr = RelAddr(fieldOffset);

        if (!shape.IsPointer)
        {
            EmitTypedValue(sb, indent, rs, desc, f.Type, addr, shape.SizeBytes, options);
            return;
        }

        // Contiguous collection: T[] or List<T> (known SZARRAY / _items layout).
        if (!string.IsNullOrEmpty(f.Type)
            && InstanceFieldClassifier.TryParseCollectionType(f.Type, out string elementType, out bool isList))
        {
            await EmitTemplateCollectionAsync(
                sb, indent, rs, desc, addr, elementType, f.EnumClass, isList, ptr,
                assemblyName, options, lookup, visited, currentDepth, ct).ConfigureAwait(false);
            return;
        }

        // Non-array collections (HashSet, IList, IEnumerable, Dictionary, ...)
        // do NOT have a flat SZARRAY layout — emit a watchable pointer leaf
        // instead of fabricating array slots or treating the container as T.
        if (TemplateExportHelpers.IsNonArrayCollectionType(f.Type))
        {
            EmitLeaf(sb, indent, rs, desc,
                     vartype: PointerVartype(options),
                     showAsHex: true, showAsSigned: false,
                     address: addr, offsets: null);
            return;
        }

        // Managed System.String: expand into length/chars deref group when
        // depth allows; at depth 0 keep a single-entry group for compact
        // single/multi-field copy parity.
        if (IsManagedString(f.Type))
        {
            if (currentDepth < options.DrilldownDepth)
            {
                EmitStringDerefGroup(sb, indent, rs, desc, addr, charLength: null, options);
            }
            else
            {
                OpenGroup(sb, indent, rs, desc, addr,
                          offsets: new[] { 0 },
                          collapsed: options.CollapsePointerNodes,
                          varType: null, showAsHex: true);
                CloseGroup(sb, indent);
            }
            return;
        }

        // Ambiguous type: classify via lookup even at the depth cap and whatever the
        // namespace, so an enum or ValueType struct is never mis-emitted as a deref.
        TemplateExportHelpers.TypeClass tc = await TemplateExportHelpers.ClassifyFieldAsync(
            f, assemblyName, ptr,
            TemplateExportHelpers.ResolverFor(lookup, assemblyName), ct).ConfigureAwait(false);

        if (tc.Category == TemplateExportHelpers.TypeCategory.Unresolved) rs.Report.Unresolved(f.Type);
        switch (tc.Category)
        {
        case TemplateExportHelpers.TypeCategory.Enum:
        case TemplateExportHelpers.TypeCategory.KnownValue:
            int list = await EnumListForAsync(rs, tc, f.Type, f.EnumClass, options, ct).ConfigureAwait(false);
            EmitTypedValue(sb, indent, rs, desc, tc.ScalarType, addr, tc.SafeSize, options, enumList: list);
            return;

        case TemplateExportHelpers.TypeCategory.ValueStruct:
            if (currentDepth < options.DrilldownDepth && tc.LayoutKnown
                && !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(f.Type)
                && visited.Add(tc.CycleKey!))
            {
                try
                {
                    int headerAdj = TemplateExportHelpers.ComputeValueTypeHeaderAdjust(tc.Info!, ptr);
                    OpenGroup(sb, indent, rs, desc, addr,
                              offsets: null,
                              collapsed: options.CollapsePointerNodes,
                              varType: null, showAsHex: true);
                    await EmitFieldsAsync(sb, indent + "  ", rs, tc.Info!,
                                          isInherited: false, assemblyName,
                                          options, lookup, visited,
                                          currentDepth + 1, ct, offsetAdjust: headerAdj).ConfigureAwait(false);
                    CloseGroup(sb, indent);
                }
                finally { visited.Remove(tc.CycleKey!); }
            }
            else
            {
                if (currentDepth >= options.DrilldownDepth && tc.LayoutKnown
                    && !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(f.Type))
                    rs.Report.DepthStops++;
                // Not expanded: an inline leaf of the struct's own size (NO Offsets=[0]).
                int size = (await MeasureStructAsync(tc, assemblyName, ptr, lookup, ct).ConfigureAwait(false)).SafeSize;
                EmitTypedValue(sb, indent, rs, desc, null, addr, size, options);
            }
            return;

        // A framework type nothing is known about may be a value, so it is not
        // dereferenced; its group would have no children anyway. Neither is a type
        // that has less room than a pointer takes.
        case TemplateExportHelpers.TypeCategory.Unresolved
            when room < ptr || TemplateExportHelpers.IsFrameworkOrEngineNamespace(f.Type):
            EmitTypedValue(sb, indent, rs, desc, null, addr, Math.Min(ptr, room), options);
            return;
        }

        // Reference class (resolved or unresolved) — pointer deref group.
        OpenGroup(sb, indent, rs, desc, addr,
                  offsets: new[] { 0 },
                  collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true);

        bool expandable = tc.Category == TemplateExportHelpers.TypeCategory.Reference
            && tc.LayoutKnown
            && !TemplateExportHelpers.IsFrameworkOrEngineNamespace(f.Type);
        if (expandable && currentDepth >= options.DrilldownDepth)
        {
            rs.Report.DepthStops++;
        }
        else if (expandable && !visited.Add(tc.CycleKey!))
        {
            rs.Report.Cycles++;
        }
        else if (expandable)
        {
            try
            {
                List<GetClassInfoResult> bases = await TemplateExportHelpers.ResolveAncestorsAsync(
                    tc.Info!, TemplateExportHelpers.ResolverFor(lookup, assemblyName), rs.Report, ct).ConfigureAwait(false);
                await EmitObjectFieldsAsync(sb, indent + "  ", rs, tc.Info!, bases, assemblyName,
                                            options, lookup, visited,
                                            currentDepth + 1, ct).ConfigureAwait(false);
            }
            finally { visited.Remove(tc.CycleKey!); }
        }

        CloseGroup(sb, indent);
    }

    private static Task<TemplateExportHelpers.InlineLayout> MeasureStructAsync(
        TemplateExportHelpers.TypeClass tc, string? assemblyName, int ptr,
        IClassInfoLookup? lookup, CancellationToken ct)
        => TemplateExportHelpers.LayoutOfAsync(
            tc, assemblyName, ptr, TemplateExportHelpers.ResolverFor(lookup, assemblyName), ct);

    private static async Task EmitTemplateCollectionAsync(
        StringBuilder sb, string indent, RenderState rs,
        string desc, string addr, string elementType, EnumClassRef? elementEnum, bool isList, int ptr,
        string? assemblyName, ExportOptions options,
        IClassInfoLookup? lookup, HashSet<string> visited,
        int currentDepth, CancellationToken ct)
    {
        int itemsOff = 2 * ptr; // List<T>._items: +0x10 (x64) / +0x08 (x86)
        int dataOff  = 4 * ptr; // SZARRAY data:   +0x20 (x64) / +0x10 (x86)

        OpenGroup(sb, indent, rs, desc, addr,
                  offsets: new[] { 0 },
                  collapsed: options.CollapsePointerNodes,
                  varType: null, showAsHex: true);

        if (currentDepth >= options.DrilldownDepth)
        {
            rs.Report.DepthStops++;
        }
        else if (options.ArrayLimit <= 0)
        {
            rs.Report.ArraysOff++;
        }
        else
        {
            rs.Report.TemplateArrays++;
            string elemIndent = indent + "  ";
            if (isList)
            {
                OpenGroup(sb, elemIndent, rs,
                          FieldDesc("_items", elementType + "[]", options),
                          RelAddr(itemsOff),
                          offsets: new[] { 0 },
                          collapsed: options.CollapsePointerNodes,
                          varType: null, showAsHex: true);
                elemIndent += "  ";
            }

            ManagedTypeShape elemShape = UnityTypeMap.Resolve(elementType);
            if (!elemShape.IsPointer)
            {
                int stride = TemplateExportHelpers.IsNativeIntType(elementType) ? ptr : elemShape.SizeBytes;
                EmitTypedSlots(sb, elemIndent, rs, elementType, dataOff, stride, stride, options, ct);
            }
            else if (IsManagedString(elementType))
            {
                for (int i = 0; i < options.ArrayLimit; ++i)
                {
                    ct.ThrowIfCancellationRequested();
                    if (rs.Full) break;
                    EmitStringDerefGroup(sb, elemIndent, rs, $"[{i}]",
                                         RelAddr(dataOff + i * ptr), charLength: null, options,
                                         color: RecordColorFor(options, i));
                }
            }
            else
            {
                TemplateExportHelpers.TypeClass tc = await TemplateExportHelpers.ClassifyAsync(
                    elementType, assemblyName, ptr,
                    TemplateExportHelpers.ResolverFor(lookup, assemblyName), ct).ConfigureAwait(false);

                if (tc.Category is TemplateExportHelpers.TypeCategory.Enum
                                or TemplateExportHelpers.TypeCategory.KnownValue)
                {
                    int list = await EnumListForAsync(rs, tc, elementType, elementEnum, options, ct).ConfigureAwait(false);
                    EmitTypedSlots(sb, elemIndent, rs, tc.ScalarType, dataOff, tc.Size, tc.SafeSize, options, ct, list);
                }
                else if (tc.Category == TemplateExportHelpers.TypeCategory.ValueStruct)
                {
                    // Without a size there is no stride, so no slot can be addressed.
                    TemplateExportHelpers.InlineLayout layout =
                        await MeasureStructAsync(tc, assemblyName, ptr, lookup, ct).ConfigureAwait(false);
                    int elemSize = layout.Size;
                    if (elemSize > 0
                        && !TemplateExportHelpers.IsOpaqueFrameworkValueStruct(elementType)
                        && visited.Add(tc.CycleKey!))
                    {
                        int headerAdj = TemplateExportHelpers.ComputeValueTypeHeaderAdjust(tc.Info!, ptr);
                        try
                        {
                            for (int i = 0; i < options.ArrayLimit; ++i)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (rs.Full) break;
                                OpenGroup(sb, elemIndent, rs, $"[{i}]",
                                          RelAddr(dataOff + i * elemSize),
                                          offsets: null,
                                          collapsed: options.CollapsePointerNodes,
                                          varType: null, showAsHex: true,
                                          color: RecordColorFor(options, i));
                                await EmitFieldsAsync(sb, elemIndent + "  ", rs, tc.Info!,
                                                      isInherited: false, assemblyName,
                                                      options, lookup, visited,
                                                      currentDepth + 1, ct, offsetAdjust: headerAdj).ConfigureAwait(false);
                                CloseGroup(sb, elemIndent);
                            }
                        }
                        finally { visited.Remove(tc.CycleKey!); }
                    }
                    else if (elemSize <= 0)
                    {
                        rs.Report.Unresolved(elementType);
                    }
                    else
                    {
                        EmitTypedSlots(sb, elemIndent, rs, null, dataOff, elemSize, layout.SafeSize, options, ct);
                    }
                }
                else if (tc.Category == TemplateExportHelpers.TypeCategory.Reference
                         && tc.LayoutKnown
                         && !TemplateExportHelpers.IsFrameworkOrEngineNamespace(elementType)
                         && visited.Add(tc.CycleKey!))
                {
                    // Reference-type element slots: pointer stride at dataOff + i*ptr,
                    // each slot dereferenced with Offsets=[0].
                    try
                    {
                        List<GetClassInfoResult> bases = await TemplateExportHelpers.ResolveAncestorsAsync(
                            tc.Info!, TemplateExportHelpers.ResolverFor(lookup, assemblyName), rs.Report, ct).ConfigureAwait(false);
                        for (int i = 0; i < options.ArrayLimit; ++i)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (rs.Full) break;
                            OpenGroup(sb, elemIndent, rs, $"[{i}]",
                                      RelAddr(dataOff + i * ptr),
                                      offsets: new[] { 0 },
                                      collapsed: options.CollapsePointerNodes,
                                      varType: null, showAsHex: true,
                                      color: RecordColorFor(options, i));
                            await EmitObjectFieldsAsync(sb, elemIndent + "  ", rs, tc.Info!, bases, assemblyName,
                                                        options, lookup, visited,
                                                        currentDepth + 1, ct).ConfigureAwait(false);
                            CloseGroup(sb, elemIndent);
                        }
                    }
                    finally { visited.Remove(tc.CycleKey!); }
                }
                else if (TemplateExportHelpers.HasPointerSlots(tc, elementType))
                {
                    // A reference that is not expanded: pointer-strided leaves.
                    EmitTypedSlots(sb, elemIndent, rs, null, dataOff, ptr, ptr, options, ct);
                }
                else
                {
                    // It may be a struct: without a stride no slot can be addressed.
                    rs.Report.Unresolved(elementType);
                }
            }

            if (isList) CloseGroup(sb, indent + "  ");
        }

        CloseGroup(sb, indent);
    }

    // ---------- Typed value emission -------------------------------------

    /// <summary>Emit one inline value of CLR type <paramref name="type"/>: a built-in
    /// Unity math struct as a group of its components, a primitive as a typed leaf.
    /// A null or non-primitive type is an opaque value of <paramref name="size"/>
    /// bytes. When its size is not known (0) it is one Byte, the least a value takes,
    /// so editing the record cannot reach the next field.</summary>
    private static void EmitTypedValue(
        StringBuilder sb, string indent, RenderState rs, string desc, string? type,
        string addr, int size, ExportOptions options, string? color = null, int[]? offsets = null,
        int enumList = -1)
    {
        if (UnityTypeMap.TryGetKnownMathComponents(type) is { } comps)
        {
            OpenGroup(sb, indent, rs, desc, addr,
                      offsets: offsets,
                      collapsed: options.CollapsePointerNodes,
                      varType: null, showAsHex: false, color: color);
            foreach (UnityTypeMap.MathComponent comp in comps)
                EmitTypedValue(sb, indent + "  ", rs,
                               FieldDesc(comp.Name, comp.ClrType, options,
                                         options.DescShowOffset ? comp.Offset : null),
                               comp.ClrType, RelAddr(comp.Offset), 0, options);
            CloseGroup(sb, indent);
            return;
        }

        ManagedTypeShape shape = UnityTypeMap.Resolve(type, options.PointerSize);
        if (shape.IsPointer)
        {
            if (size <= 0)
            {
                size = 1;
                if (options.VerboseDescription) desc += "  (size unknown)";
            }
            EmitLeaf(sb, indent, rs, desc, vartype: TemplateExportHelpers.OpaqueVartype(size),
                     showAsHex: true, address: addr, offsets: offsets,
                     color: color, byteLength: size, enumList: enumList);
            return;
        }
        (bool hex, bool signed) = UnityTypeMap.CeDisplay(type);
        EmitLeaf(sb, indent, rs, desc, vartype: shape.CeTypeKeyword,
                 showAsHex: hex, showAsSigned: signed, address: addr, offsets: offsets,
                 color: color, byteLength: shape.SizeBytes, enumList: enumList);
    }

    /// <summary>The drop-down list of a classified enum value that
    /// <see cref="EmitTypedValue"/> is going to write; -1 when it is none.</summary>
    private static Task<int> EnumListForAsync(
        RenderState rs, TemplateExportHelpers.TypeClass tc, string? enumType, EnumClassRef? exact,
        ExportOptions options, CancellationToken ct)
        => tc.Category == TemplateExportHelpers.TypeCategory.Enum
            ? EnumListForAsync(rs, enumType, exact, tc.ScalarType, tc.SafeSize, options, ct)
            : Task.FromResult(-1);

    private static Task<int> EnumListForAsync(
        RenderState rs, string? enumType, EnumClassRef? exact, string? scalarType, int size,
        ExportOptions options, CancellationToken ct)
    {
        ManagedTypeShape shape = UnityTypeMap.Resolve(scalarType, options.PointerSize);
        if (shape.IsPointer)   // an opaque value: hex, unsigned
            return rs.Enums.ForAsync(enumType, exact, TemplateExportHelpers.OpaqueVartype(size), hex: true, signed: false, ct);
        (bool hex, bool signed) = UnityTypeMap.CeDisplay(scalarType);
        return rs.Enums.ForAsync(enumType, exact, shape.CeTypeKeyword, hex, signed, ct);
    }

    /// <summary>Emit <see cref="ExportOptions.ArrayLimit"/> contiguous inline slots
    /// through <see cref="EmitTypedValue"/>, each <paramref name="size"/> bytes wide.</summary>
    private static void EmitTypedSlots(
        StringBuilder sb, string indent, RenderState rs, string? type,
        int dataOff, int stride, int size, ExportOptions options, CancellationToken ct, int enumList = -1)
    {
        for (int i = 0; i < options.ArrayLimit; ++i)
        {
            ct.ThrowIfCancellationRequested();
            if (rs.Full) return;
            EmitTypedValue(sb, indent, rs, $"[{i}]", type,
                           RelAddr(dataOff + i * stride), size, options,
                           RecordColorFor(options, i), enumList: enumList);
        }
    }

    // ---------- Emission primitives --------------------------------------

    private static void OpenGroup(
        StringBuilder sb, string indent, RenderState rs,
        string description, string? address,
        int[]? offsets, bool collapsed, string? varType, bool showAsHex,
        string? color = null)
    {
        sb.Append(indent).Append("<CheatEntry>\n");
        sb.Append(indent).Append("  <ID>").Append(rs.Next()).Append("</ID>\n");
        sb.Append(indent).Append("  <Description>\"").Append(XmlEscape(description)).Append("\"</Description>\n");
        if (color is not null)
            sb.Append(indent).Append("  <Color>").Append(color).Append("</Color>\n");
        // <Options moHideChildren=...> goes on every collapsed group node
        // regardless of addressing mode — CE keys off the GroupHeader, not
        // off the Offsets chain. Previous version restricted this to
        // relative+offset entries and silently dropped it in live mode.
        if (collapsed)
            sb.Append(indent).Append("  <Options moHideChildren=\"1\" moDeactivateChildrenAsWell=\"1\"/>\n");
        if (showAsHex)
            sb.Append(indent).Append("  <ShowAsHex>1</ShowAsHex>\n");
        sb.Append(indent).Append("  <ShowAsSigned>0</ShowAsSigned>\n");
        sb.Append(indent).Append("  <GroupHeader>1</GroupHeader>\n");
        if (varType is not null)
            sb.Append(indent).Append("  <VariableType>").Append(varType).Append("</VariableType>\n");
        if (address is not null)
            sb.Append(indent).Append("  <Address>").Append(XmlEscape(address)).Append("</Address>\n");
        EmitOffsets(sb, indent + "  ", offsets);
        sb.Append(indent).Append("  <CheatEntries>\n");
    }

    private static void CloseGroup(StringBuilder sb, string indent)
    {
        sb.Append(indent).Append("  </CheatEntries>\n");
        sb.Append(indent).Append("</CheatEntry>\n");
    }

    private static void EmitLeaf(
        StringBuilder sb, string indent, RenderState rs,
        string description, string vartype, bool showAsHex,
        string address, int[]? offsets, bool showAsSigned = false,
        string? color = null, int? byteLength = null, int enumList = -1)
    {
        sb.Append(indent).Append("<CheatEntry>\n");
        sb.Append(indent).Append("  <ID>").Append(rs.Next()).Append("</ID>\n");
        sb.Append(indent).Append("  <Description>\"").Append(XmlEscape(description)).Append("\"</Description>\n");
        if (color is not null)
            sb.Append(indent).Append("  <Color>").Append(color).Append("</Color>\n");
        rs.Enums.Mark(indent, enumList);
        if (showAsHex)
            sb.Append(indent).Append("  <ShowAsHex>1</ShowAsHex>\n");
        sb.Append(indent).Append("  <ShowAsSigned>").Append(showAsSigned ? '1' : '0').Append("</ShowAsSigned>\n");
        sb.Append(indent).Append("  <VariableType>").Append(vartype).Append("</VariableType>\n");
        if (byteLength is > 0 && string.Equals(vartype, "Array of byte", StringComparison.Ordinal))
            sb.Append(indent).Append("  <ByteLength>").Append(byteLength.Value.ToString(CultureInfo.InvariantCulture)).Append("</ByteLength>\n");
        sb.Append(indent).Append("  <Address>").Append(XmlEscape(address)).Append("</Address>\n");
        EmitOffsets(sb, indent + "  ", offsets);
        sb.Append(indent).Append("</CheatEntry>\n");
    }

    private static void EmitOffsets(StringBuilder sb, string indent, int[]? offsets)
    {
        if (offsets is null || offsets.Length == 0) return;
        sb.Append(indent).Append("<Offsets>\n");
        foreach (int off in offsets)
            sb.Append(indent).Append("  <Offset>").Append(off.ToString("X", CultureInfo.InvariantCulture)).Append("</Offset>\n");
        sb.Append(indent).Append("</Offsets>\n");
    }

    // ---------- Helpers ---------------------------------------------------

    private static string StructLabel(GetClassInfoResult info, string? assemblyName,
                                      ExportNameMap? nameMap = null)
    {
        string ns = info.Namespace ?? string.Empty;
        string nm = info.Name      ?? "Unknown";
        // Demangle compiler-generated nested-class paths so the CE address
        // list shows "Outer / Async [async 41]" instead of the raw
        // "Outer/<Async>d__41". When a NameMap is provided, register the
        // pair so the export prepends a comment block letting the reader
        // recover the canonical runtime name.
        string friendly = nameMap is null
            ? CompilerNameDemangler.DemangleClassPath(nm)
            : nameMap.Register(nm);
        string full = string.IsNullOrEmpty(ns) ? friendly : $"{ns}.{friendly}";
        return string.IsNullOrEmpty(assemblyName) ? full : $"{assemblyName}!{full}";
    }

    /// <summary>
    /// CE <c>&lt;Description&gt;</c> label for a single field. Verbose mode
    /// (default) yields the self-documenting <c>"name : Type"</c>; compact mode
    /// (<see cref="ExportOptions.VerboseDescription"/> = false) yields the bare
    /// field <c>name</c> so the CE table stays terse. Callers append value /
    /// state suffixes (= "...", &lt;null&gt;, [N of T]) only in verbose mode.
    /// </summary>
    private static string FieldDesc(string name, string? type, ExportOptions options,
                                    int? offset = null)
    {
        string desc = options.VerboseDescription ? $"{name} : {type ?? "?"}" : name;
        // DescShowOffset appends the field's offset-within-parent so the user
        // can cross-check the CE address against the dumper grid. Shown as the
        // real offset (not the cloaked one); the live exporter emits raw
        // offsets too, so the two always agree on a clean build.
        if (options.DescShowOffset && offset is int off)
            desc += $" (+{off:X})";
        return desc;
    }

    /// <summary>CE <c>&lt;Color&gt;</c> (BBGGRR) for the alternating record-colour
    /// feature: even indices use <see cref="ExportOptions.RecordColorEven"/>,
    /// odd use <see cref="ExportOptions.RecordColorOdd"/>. Null (→ no colour
    /// element, CE keeps its theme) when the feature is off or that parity is
    /// unset / malformed.</summary>
    private static string? RecordColorFor(ExportOptions options, int index)
    {
        if (!options.RecordColors) return null;
        return RgbToCeColor((index & 1) == 0 ? options.RecordColorEven : options.RecordColorOdd);
    }

    /// <summary>Convert a UI RGB hex string ("RRGGBB", optional '#') to a CE
    /// COLORREF hex ("BBGGRR"), or null when empty / malformed. CE stores a
    /// Win32 COLORREF (0x00BBGGRR), so the byte order is reversed from RGB:
    /// "0080FF" (azure) → "FF8000".</summary>
    private static string? RgbToCeColor(string? rgb)
    {
        if (string.IsNullOrWhiteSpace(rgb)) return null;
        string s = rgb.Trim().TrimStart('#');
        if (s.Length != 6) return null;
        foreach (char c in s)
            if (!Uri.IsHexDigit(c)) return null;
        return (s.Substring(4, 2) + s.Substring(2, 2) + s.Substring(0, 2)).ToUpperInvariant();
    }

    private static string XmlEscape(string s) => TemplateExportHelpers.XmlEscape(s);
}
