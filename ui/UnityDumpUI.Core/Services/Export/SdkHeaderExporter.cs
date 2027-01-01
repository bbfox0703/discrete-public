// SdkHeaderExporter.cs — emits a compile-ready C/C++ header describing the
// memory layout of a Unity managed class. Mirror of docs/Archiutecture.md
// §"SDK Header (.h)".
//
// Layout guarantees:
//   * Instance fields across ancestors + self are sorted by runtime offset
//     and padded from offset 0 (`uint8_t _pad_XXXX[0xNN]`), covering both the
//     managed object header (0x10 on x64 / 0x08 on x86) and inter-field gaps.
//   * Built-in Unity math value types (Vector2/3/4, Quaternion, Color,
//     Color32, Rect, Bounds) get guarded `#ifndef DISCRETE_UNITY_MATH_TYPES`
//     POD definitions whenever referenced so the header compiles standalone.
//   * When an IClassInfoLookup is supplied (RenderAsync), custom enums unwrap
//     to their underlying integer C type and custom ValueType structs emit
//     `uint8_t name[0xNN]` (or a comment when size is unknown).
//   * Member names that repeat across inheritance, are C++ keywords, or name a
//     type the struct spells (`Color Color;`) are disambiguated
//     (`name_DeclaringClass` / `keyword_`).
//   * Every emitted member receives a compile-time
//     `static_assert(offsetof(Struct, member) == 0xNN, ...)` check.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services.Export;

public static class SdkHeaderExporter
{
    /// <summary>
    /// Synchronously render an SDK header for <paramref name="self"/> without
    /// metadata lookup RPCs. <paramref name="ancestors"/> is optional, ordered
    /// oldest-first (root → … → immediate parent).
    /// </summary>
    public static string Render(GetClassInfoResult self,
                                IReadOnlyList<GetClassInfoResult>? ancestors = null,
                                string? assemblyName = null,
                                int pointerSize = 8)
        => RenderCoreAsync(self, ancestors, assemblyName, pointerSize, lookup: null, CancellationToken.None, report: null)
            .GetAwaiter().GetResult();

    /// <summary>
    /// Render an SDK header for <paramref name="self"/>, optionally resolving
    /// custom enum underlying types and inline ValueType struct sizes via
    /// <paramref name="lookup"/>. Honors <see cref="ExportOptions.PointerSize"/>.
    /// </summary>
    public static Task<string> RenderAsync(GetClassInfoResult self,
                                           IReadOnlyList<GetClassInfoResult>? ancestors = null,
                                           string? assemblyName = null,
                                           ExportOptions? options = null,
                                           IClassInfoLookup? lookup = null,
                                           CancellationToken ct = default,
                                           ExportReport? report = null)
        => RenderCoreAsync(self, ancestors, assemblyName, options?.PointerSize ?? 8, lookup, ct, report);

    private static async Task<string> RenderCoreAsync(
        GetClassInfoResult self,
        IReadOnlyList<GetClassInfoResult>? ancestors,
        string? assemblyName,
        int pointerSize,
        IClassInfoLookup? lookup,
        CancellationToken ct,
        ExportReport? report)
    {
        ArgumentNullException.ThrowIfNull(self);
        ct.ThrowIfCancellationRequested();

        int ptr = TemplateExportHelpers.NormalizePointerSize(pointerSize);
        lookup = TemplateExportHelpers.Memoize(lookup);
        ancestors = TemplateExportHelpers.WithKnownLayout(ancestors, report);
        GetClassInfoResult placed = TemplateExportHelpers.WithKnownLayout(self, report);

        string ns   = self.Namespace ?? string.Empty;
        string nm   = self.Name      ?? "Unknown";
        string full = string.IsNullOrEmpty(ns) ? nm : $"{ns}.{nm}";
        string structName = CHeader.SanitizeIdentifier(nm);
        if (CHeader.IsReservedTypeName(structName)) structName += "_";

        // Collect all non-static fields from ancestors (oldest-first) + self.
        var validFields   = new List<CHeader.HeaderField>();
        var invalidFields = new List<CHeader.HeaderField>();

        if (ancestors is { Count: > 0 })
        {
            foreach (GetClassInfoResult anc in ancestors)
                CollectFields(anc, isInherited: true, validFields, invalidFields);
        }
        CollectFields(placed, isInherited: false, validFields, invalidFields);

        // Stable sort by runtime byte offset so padding + offsetof match memory.
        var sorted = validFields.OrderBy(x => x.Offset).ToList();
        CHeader.ResolvedField[] resolved = await CHeader.ResolveAsync(
            sorted, assemblyName, ptr, TemplateExportHelpers.ResolverFor(lookup, assemblyName),
            namer: null, ct).ConfigureAwait(false);
        for (int i = 0; i < resolved.Length; ++i)
            if (resolved[i].CType is null) report?.Unresolved(sorted[i].Field.Type);   // a comment, no member
        CHeader.StructBody layout = CHeader.LayOut(sorted, resolved, sections: ancestors is { Count: > 0 });

        var body = new StringBuilder(layout.Text);
        if (!ReferenceEquals(placed, self))
            body.Append(CHeader.WithoutOffsets(self));
        if (invalidFields.Count > 0)
        {
            if (body.Length > 0) body.Append('\n');
            body.Append("    /* skipped fields with non-instance / invalid offsets */\n");
            foreach (CHeader.HeaderField hf in invalidFields)
            {
                body.Append("    // ")
                    .Append(CHeader.CommentText(string.IsNullOrEmpty(hf.Field.Type) ? "?" : hf.Field.Type))
                    .Append(' ').Append(CHeader.CommentText(hf.Field.Name))
                    .Append(" (offset=").Append(hf.Offset.ToString(CultureInfo.InvariantCulture))
                    .Append(")\n");
            }
        }

        // Assemble final header.
        var sb = new StringBuilder(body.Length + 1024);
        sb.Append("// Generated by Discrete — SDK header\n");
        if (!string.IsNullOrEmpty(assemblyName))
            sb.Append("// Assembly: ").Append(CHeader.CommentText(assemblyName)).Append('\n');
        sb.Append("// Class:    ").Append(CHeader.CommentText(full)).Append('\n');
        if (self.Parent is { Name: { Length: > 0 } pn })
        {
            string pns = self.Parent.Namespace ?? string.Empty;
            sb.Append("// Parent:   ").Append(CHeader.CommentText(string.IsNullOrEmpty(pns) ? pn : $"{pns}.{pn}")).Append('\n');
        }
        sb.Append("// Arch:     ").Append(ptr == 4 ? "x86 (4-byte pointers)" : "x64 (8-byte pointers)").Append('\n');
        sb.Append("// Note:     offsets reflect the instance layout reported by the runtime.\n");
        sb.Append("//           Static / literal / thread-static fields are omitted from the struct body.\n\n");

        sb.Append("#pragma once\n");
        sb.Append("#include <cstddef>\n");
        sb.Append("#include <cstdint>\n\n");

        if (layout.UsesUnityMath)
            CHeader.EmitUnityMathDefinitions(sb);

        sb.Append("#pragma pack(push, 1)\n");
        sb.Append("struct ").Append(structName).Append(" {\n");
        sb.Append(body);
        sb.Append("};\n");
        sb.Append("#pragma pack(pop)\n");

        if (layout.Members.Count > 0)
        {
            sb.Append('\n');
            foreach ((string member, int offset) in layout.Members)
            {
                string hex = offset.ToString("X", CultureInfo.InvariantCulture);
                sb.Append("static_assert(offsetof(").Append(structName).Append(", ").Append(member)
                  .Append(") == 0x").Append(hex)
                  .Append(", \"").Append(structName).Append("::").Append(member)
                  .Append(" offset mismatch\");\n");
            }
        }

        return sb.ToString();
    }

    private static void CollectFields(
        GetClassInfoResult info,
        bool isInherited,
        List<CHeader.HeaderField> valid,
        List<CHeader.HeaderField> invalid)
    {
        if (info.Fields is not { Count: > 0 } fields) return;
        string shortName = string.IsNullOrEmpty(info.Name) ? "Base" : info.Name!;
        string label     = string.IsNullOrEmpty(info.Namespace) ? shortName : $"{info.Namespace}.{shortName}";

        foreach (FieldEntry f in fields)
        {
            if (f.Static) continue;
            var hf = new CHeader.HeaderField(f, f.Offset, label, shortName, isInherited);
            (f.Offset < 0 ? invalid : valid).Add(hf);
        }
    }
}
