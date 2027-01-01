// CHeader.cs — what the C++ header exporters share: turning managed names into
// identifiers a compiler accepts, sizing a field, and laying one struct out so
// that every member sits at its annotated offset.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services.Export;

internal static class CHeader
{
    // ---------- Names -----------------------------------------------------

    private static readonly HashSet<string> s_mathTypes = new(StringComparer.Ordinal)
    {
        "Vector2", "Vector3", "Vector4", "Quaternion",
        "Color", "Color32", "Rect", "Bounds",
    };

    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        // C++20 keywords and alternative tokens.
        "alignas", "alignof", "and", "and_eq", "asm", "auto", "bitand", "bitor",
        "bool", "break", "case", "catch", "char", "char8_t", "char16_t", "char32_t",
        "class", "compl", "concept", "const", "consteval", "constexpr", "constinit",
        "const_cast", "continue", "co_await", "co_return", "co_yield", "decltype",
        "default", "delete", "do", "double", "dynamic_cast", "else", "enum", "explicit",
        "export", "extern", "false", "float", "for", "friend", "goto", "if", "inline",
        "int", "long", "mutable", "namespace", "new", "noexcept", "not", "not_eq",
        "nullptr", "operator", "or", "or_eq", "private", "protected", "public",
        "register", "reinterpret_cast", "requires", "return", "short", "signed",
        "sizeof", "static", "static_assert", "static_cast", "struct", "switch",
        "template", "this", "thread_local", "throw", "true", "try", "typedef",
        "typeid", "typename", "union", "unsigned", "using", "virtual", "void",
        "volatile", "wchar_t", "while", "xor", "xor_eq",
        // Compiler extensions that are keywords by default (MSVC, GNU).
        "__alignof", "__asm", "__assume", "__based", "__cdecl", "__clrcall", "__declspec",
        "__except", "__fastcall", "__finally", "__forceinline", "__if_exists", "__if_not_exists",
        "__inline", "__int8", "__int16", "__int32", "__int64", "__interface", "__leave",
        "__multiple_inheritance", "__ptr32", "__ptr64", "__restrict", "__single_inheritance",
        "__sptr", "__stdcall", "__super", "__thiscall", "__try", "__typeof__", "__unaligned", "__uptr",
        "__uuidof", "__vectorcall", "__virtual_inheritance", "__w64", "__wchar_t",
        "_alignof", "_asm", "_assume", "_based", "_cdecl", "_declspec", "_except", "_fastcall",
        "_finally", "_forceinline", "_if_exists", "_if_not_exists", "_inline", "_int8", "_int16",
        "_int32", "_int64", "_leave", "_multiple_inheritance", "_ptr32", "_ptr64", "_restrict",
        "_single_inheritance", "_sptr", "_stdcall", "_thiscall", "_try", "_typeof", "_unaligned", "_uptr",
        "_uuidof", "_vectorcall", "_virtual_inheritance", "_w64", "restrict", "typeof",
    };

    // Object-like macros of the C headers and <windows.h>, which a consumer of the
    // header may include first: each makes a declaration of that name something else.
    private static readonly HashSet<string> s_macros = new(StringComparer.Ordinal)
    {
        "NULL", "TRUE", "FALSE", "IN", "OUT", "OPTIONAL", "CONST", "VOID", "DELETE", "ERROR",
        "NO_ERROR", "EVENT_MAX", "IGNORE", "ABSOLUTE", "RELATIVE", "OPAQUE", "TRANSPARENT",
        "near", "far", "small", "interface", "errno", "EOF", "stdin", "stdout", "stderr",
        "SIZE_MAX", "WCHAR_MIN", "WCHAR_MAX", "WINT_MIN", "WINT_MAX", "PTRDIFF_MIN", "PTRDIFF_MAX",
        "SIG_ATOMIC_MIN", "SIG_ATOMIC_MAX", "unix", "linux",
    };

    /// <summary>A name the language or the C library owns: no type and no member may take it.</summary>
    public static bool IsReserved(string name)
        => s_keywords.Contains(name) || s_macros.Contains(name) || IsCLibraryName(name);

    /// <summary>A name no exported TYPE may take: reserved, or a type the header defines itself.</summary>
    public static bool IsReservedTypeName(string name)
        => IsReserved(name) || s_mathTypes.Contains(name);

    private static bool IsCLibraryName(string name)
    {
        switch (name)
        {
        case "size_t" or "rsize_t" or "ptrdiff_t" or "nullptr_t" or "max_align_t"
             or "intptr_t" or "uintptr_t" or "intmax_t" or "uintmax_t"
             or "wint_t" or "wctype_t" or "errno_t" or "time_t" or "va_list" or "std":
            return true;
        }
        // int8_t … uint_fast64_t, INT8_MIN … UINT_FAST64_MAX.
        ReadOnlySpan<char> s = name;
        if (s.EndsWith("_t", StringComparison.Ordinal)) s = s[..^2];
        else if (s.EndsWith("_MIN", StringComparison.Ordinal) || s.EndsWith("_MAX", StringComparison.Ordinal)) s = s[..^4];
        else return false;
        if (s.StartsWith("u", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        if (!s.StartsWith("int", StringComparison.OrdinalIgnoreCase)) return false;
        s = s[3..];
        if (s.StartsWith("_least", StringComparison.OrdinalIgnoreCase)) s = s[6..];
        else if (s.StartsWith("_fast", StringComparison.OrdinalIgnoreCase)) s = s[5..];
        return s is "8" or "16" or "32" or "64" || s.Equals("ptr", StringComparison.OrdinalIgnoreCase)
            || s.Equals("max", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replace characters that aren't valid in a C identifier with underscores;
    /// prefix a leading digit with `_`. The nested-type name `Outer/Inner` becomes
    /// `Outer_Inner`.
    /// </summary>
    public static string SanitizeIdentifier(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "_";
        var sb = new StringBuilder(raw.Length + 1);
        foreach (char c in raw)
        {
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')
                   || (c >= '0' && c <= '9') || c == '_';
            sb.Append(ok ? c : '_');
        }
        if (sb[0] >= '0' && sb[0] <= '9') sb.Insert(0, '_');
        return sb.ToString();
    }

    /// <summary>Text safe at the end of a <c>//</c> comment line: control characters and
    /// backslashes are escaped (a line break ends the comment, a trailing backslash joins the
    /// next line to it), and text ending outside ASCII gets a space, so a compiler that reads
    /// the file in a double-byte code page does not take the line break for a trail byte.</summary>
    public static string CommentText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length + 1);
        foreach (char c in s)
        {
            if (c < 0x20 || c is '\\' or (char)0x7F or (char)0x85 or (char)0x2028 or (char)0x2029)
                sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else
                sb.Append(c);
        }
        if (sb[^1] > 0x7F) sb.Append(' ');
        return sb.ToString();
    }

    /// <summary>A member name not in <paramref name="usedNames"/>, which the caller seeds with
    /// every type name the struct spells: a member named like one hides it from the members
    /// declared after it.</summary>
    private static string AllocateMemberName(
        string baseName, string? declaringShortName, int offset, HashSet<string> usedNames)
    {
        if (usedNames.Add(baseName))
            return baseName;

        if (!string.IsNullOrEmpty(declaringShortName))
        {
            string qualified = $"{baseName}_{SanitizeIdentifier(declaringShortName)}";
            if (usedNames.Add(qualified))
                return qualified;
            baseName = qualified;
        }

        string withOffset = $"{baseName}_0x{offset.ToString("X", CultureInfo.InvariantCulture)}";
        if (usedNames.Add(withOffset))
            return withOffset;

        for (int n = 2; ; ++n)
        {
            string numbered = $"{withOffset}_{n.ToString(CultureInfo.InvariantCulture)}";
            if (usedNames.Add(numbered))
                return numbered;
        }
    }

    public static string MemberIdentifier(string? raw)
    {
        string id = SanitizeIdentifier(raw);
        return IsReserved(id) ? id + "_" : id;
    }

    // ---------- Built-in value types --------------------------------------

    /// <summary>The guarded definitions of the Unity math types a member may be declared with.</summary>
    public static void EmitUnityMathDefinitions(StringBuilder sb)
    {
        sb.Append("#ifndef DISCRETE_UNITY_MATH_TYPES\n");
        sb.Append("#define DISCRETE_UNITY_MATH_TYPES\n");
        sb.Append("#pragma pack(push, 1)\n");
        sb.Append("struct Vector2    { float x, y; };\n");
        sb.Append("struct Vector3    { float x, y, z; };\n");
        sb.Append("struct Vector4    { float x, y, z, w; };\n");
        sb.Append("struct Quaternion { float x, y, z, w; };\n");
        sb.Append("struct Color      { float r, g, b, a; };\n");
        sb.Append("struct Color32    { uint8_t r, g, b, a; };\n");
        sb.Append("struct Rect       { float x, y, width, height; };\n");
        sb.Append("struct Bounds     { Vector3 center; Vector3 extents; };\n");
        sb.Append("#pragma pack(pop)\n");
        sb.Append("#endif // DISCRETE_UNITY_MATH_TYPES\n\n");
    }

    /// <summary>Engine value types of fixed layout that a lookup without the engine assemblies
    /// cannot resolve.</summary>
    private static readonly Dictionary<string, int> s_engineValueSizes = new(StringComparer.Ordinal)
    {
        ["UnityEngine.LayerMask"] = 4,
        ["UnityEngine.Vector2Int"] = 8, ["UnityEngine.Vector3Int"] = 12,
        ["UnityEngine.RectInt"] = 16, ["UnityEngine.BoundsInt"] = 24, ["UnityEngine.RangeInt"] = 8,
        ["UnityEngine.Matrix4x4"] = 64, ["UnityEngine.Plane"] = 16,
        ["UnityEngine.Ray"] = 24, ["UnityEngine.Ray2D"] = 16, ["UnityEngine.Hash128"] = 16,
        ["Unity.Mathematics.float2"] = 8, ["Unity.Mathematics.float3"] = 12, ["Unity.Mathematics.float4"] = 16,
        ["Unity.Mathematics.int2"] = 8, ["Unity.Mathematics.int3"] = 12, ["Unity.Mathematics.int4"] = 16,
        ["Unity.Mathematics.uint2"] = 8, ["Unity.Mathematics.uint3"] = 12, ["Unity.Mathematics.uint4"] = 16,
        ["Unity.Mathematics.quaternion"] = 16,
        ["Unity.Mathematics.float2x2"] = 16, ["Unity.Mathematics.float3x3"] = 36, ["Unity.Mathematics.float4x4"] = 64,
    };

    // ---------- Field resolution ------------------------------------------

    /// <param name="Field">The wire field.</param>
    /// <param name="Offset">Where the struct has it.</param>
    /// <param name="DeclaringLabel">Full name of the declaring class, for the section comments.</param>
    /// <param name="DeclaringShortName">Its short name, for telling shadowed members apart.</param>
    /// <param name="IsInherited">Declared by a base of the exported class.</param>
    public readonly record struct HeaderField(
        FieldEntry Field, int Offset, string DeclaringLabel, string DeclaringShortName, bool IsInherited);

    public readonly record struct ResolvedField(
        string? CType,            // null => comment-only (unknown value-type size)
        int     ByteSize,         // 0 when comment-only
        bool    IsByteArray,      // true => emit `uint8_t name[0xNN];`
        bool    UsesUnityMath,    // true => emit guarded Unity math structs
        string  TypeNote);        // trailing comment text

    /// <summary>The C++ type name and size of an enum / value struct the header defines, or null
    /// when it defines none.</summary>
    public delegate (string Name, int Size)? ValueTypeNamer(TemplateExportHelpers.TypeClass type);

    /// <summary>Decide how each of <paramref name="sorted"/> (by offset) is declared.</summary>
    /// <param name="valueSize">For a value type: its size, the upper bound of one, or 0 when
    /// neither is known. Null for a class. It bounds the last member, which nothing follows.</param>
    public static async Task<ResolvedField[]> ResolveAsync(
        IReadOnlyList<HeaderField> sorted, string? assemblyName, int ptr,
        TemplateExportHelpers.ClassResolver? resolve, ValueTypeNamer? namer, CancellationToken ct,
        int? valueSize = null)
    {
        var resolved = new ResolvedField[sorted.Count];
        for (int i = 0; i < sorted.Count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            int room = -1;
            for (int j = i + 1; j < sorted.Count && room < 0; ++j)
                if (sorted[j].Offset > sorted[i].Offset) room = sorted[j].Offset - sorted[i].Offset;
            if (room < 0 && valueSize is int total) room = Math.Max(total - sorted[i].Offset, 1);
            resolved[i] = await ResolveFieldAsync(
                sorted[i].Field, room, assemblyName, ptr, resolve, namer, ct).ConfigureAwait(false);
        }
        return resolved;
    }

    // room: bytes to the next member or the end of the value type, -1 when unbounded.
    private static async Task<ResolvedField> ResolveFieldAsync(
        FieldEntry f, int room, string? assemblyName, int ptr,
        TemplateExportHelpers.ClassResolver? resolve, ValueTypeNamer? namer, CancellationToken ct)
    {
        string typeText = f.Type ?? string.Empty;
        ManagedTypeShape shape = UnityTypeMap.Resolve(typeText, ptr);
        string ptrType  = ptr == 4 ? "uint32_t" : "void*";
        string ptrSuffix = ptr == 4 ? " (x86 ptr)" : string.Empty;

        static ResolvedField Bytes(int size, string note) => new("uint8_t", size, IsByteArray: true, UsesUnityMath: false, note);

        // 1. Built-in value type (primitive, IntPtr/UIntPtr, Unity math struct).
        if (!shape.IsPointer)
        {
            if (TemplateExportHelpers.IsNativeIntType(typeText))
            {
                string nativeType = typeText == "System.IntPtr"
                    ? (ptr == 4 ? "int32_t"  : "int64_t")
                    : (ptr == 4 ? "uint32_t" : "uint64_t");
                return new ResolvedField(nativeType, ptr, IsByteArray: false, UsesUnityMath: false, typeText);
            }

            bool isMath = s_mathTypes.Contains(shape.CHeaderType);
            return new ResolvedField(shape.CHeaderType, shape.SizeBytes, IsByteArray: false, UsesUnityMath: isMath, typeText);
        }

        // 2. Known reference/pointer types (blank, array T[], String, BCL collections).
        if (IsKnownManagedPointerType(typeText))
        {
            string note = string.IsNullOrEmpty(typeText) ? "pointer" : typeText + ptrSuffix;
            return new ResolvedField(ptrType, ptr, IsByteArray: false, UsesUnityMath: false, note);
        }

        // 3. Unknown type — classify via metadata lookup when available so enums
        //    and value types get their true C type / byte width.
        TemplateExportHelpers.TypeClass tc = await TemplateExportHelpers.ClassifyFieldAsync(
            f, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
        switch (tc.Category)
        {
        case TemplateExportHelpers.TypeCategory.Enum:
        {
            if (tc.ScalarType is null) return Bytes(tc.Size, $"{typeText} (enum, {tc.Size}B)");
            ManagedTypeShape us = UnityTypeMap.Resolve(tc.ScalarType, ptr);
            return new ResolvedField(
                namer?.Invoke(tc)?.Name ?? us.CHeaderType, us.SizeBytes,
                IsByteArray: false, UsesUnityMath: false,
                $"{typeText} (enum : {tc.ScalarType})");
        }
        case TemplateExportHelpers.TypeCategory.KnownValue:
        case TemplateExportHelpers.TypeCategory.ValueStruct:
        {
            // A reported size is the field's own, whatever lies inside it (an explicit layout).
            bool reported = f.ValueSize is > 0;
            TemplateExportHelpers.InlineLayout il = await TemplateExportHelpers.LayoutOfAsync(
                tc, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
            int sz = il.Size;
            if (tc.Category == TemplateExportHelpers.TypeCategory.ValueStruct && tc.LayoutKnown
                && namer?.Invoke(tc) is { } named)
            {
                if (reported ? named.Size == sz : room < 0 || named.Size <= room)
                    return new ResolvedField(named.Name, named.Size, IsByteArray: false, UsesUnityMath: false, typeText);
                if (!reported) sz = named.Size;
            }
            if (sz > 0 && (reported || room < 0 || sz <= room))
                return Bytes(sz, $"{typeText} (value type, {sz}B)");
            // Computed larger than its room (a Pack nobody sends): the room it has.
            if (sz > 0)
                return Bytes(room, $"{typeText} (value type, at most {room}B)");
            return new ResolvedField(
                CType: null, ByteSize: 0,
                IsByteArray: false, UsesUnityMath: false,
                $"{typeText}, value type — unknown size; omitted");
        }
        case TemplateExportHelpers.TypeCategory.Reference:
            return new ResolvedField(ptrType, ptr, IsByteArray: false, UsesUnityMath: false, typeText + ptrSuffix);
        }

        // 4. Unresolved. An engine value type of known size, or a slot too small for a
        //    pointer (an enum or a small struct), is opaque bytes so the next member
        //    stays at its runtime offset and the struct no larger than it is. Anything
        //    else is taken for a reference.
        if (s_engineValueSizes.TryGetValue(typeText, out int engineSize) && (room < 0 || engineSize <= room))
            return Bytes(engineSize, $"{typeText} (value type, {engineSize}B)");
        if (room > 0 && room < ptr)
            return Bytes(room, $"{typeText} (value type / enum, inferred {room}B)");
        return new ResolvedField(ptrType, ptr, IsByteArray: false, UsesUnityMath: false, typeText + ptrSuffix);
    }

    private static bool IsKnownManagedPointerType(string typeText)
    {
        if (string.IsNullOrWhiteSpace(typeText)) return true;
        if (string.Equals(typeText, "System.String", StringComparison.Ordinal)) return true;
        if (string.Equals(typeText, "System.Object", StringComparison.Ordinal)) return true;
        if (InstanceFieldClassifier.TryParseCollectionType(typeText, out _, out _)) return true;
        if (TemplateExportHelpers.IsNonArrayCollectionType(typeText)) return true;

        int lt = typeText.IndexOf('<');
        string root = lt > 0 ? typeText.Substring(0, lt) : typeText;
        return root.EndsWith("[]", StringComparison.Ordinal);
    }

    // ---------- Struct body -----------------------------------------------

    /// <summary>What a struct says in place of the members of <paramref name="definition"/>, a
    /// generic definition without a layout: why there are none, and which fields it declares.</summary>
    public static string WithoutOffsets(GetClassInfoResult definition)
    {
        var sb = new StringBuilder(256);
        sb.Append("    // A generic definition: IL2CPP gives the fields it declares no offsets.\n");
        foreach (FieldEntry f in definition.Fields ?? new List<FieldEntry>())
        {
            if (f.Static) continue;
            sb.Append("    //   ").Append(CommentText(string.IsNullOrEmpty(f.Type) ? "?" : f.Type))
              .Append(' ').Append(CommentText(f.Name)).Append('\n');
        }
        return sb.ToString();
    }

    /// <param name="Text">The member declarations.</param>
    /// <param name="Size">sizeof of the struct they make up (with 1-byte packing).</param>
    /// <param name="Members">Declared members and their offsets, padding excluded.</param>
    /// <param name="UsesUnityMath">A member is declared with a Unity math type.</param>
    public sealed record StructBody(
        string Text, int Size, List<(string Member, int Offset)> Members, bool UsesUnityMath);

    /// <summary>
    /// Declare <paramref name="sorted"/> (by offset) for a struct with 1-byte packing, padded so
    /// that every member lands on its offset and the struct is at least
    /// <paramref name="minSize"/> bytes. A member that overlaps the one before it (an explicit
    /// layout) or has no known size is a comment.
    /// </summary>
    public static StructBody LayOut(
        IReadOnlyList<HeaderField> sorted, ResolvedField[] resolved, bool sections, int minSize = 0)
    {
        var body      = new StringBuilder(256);
        var members   = new List<(string Member, int Offset)>(sorted.Count);
        var usedNames = new HashSet<string>(StringComparer.Ordinal) { "uint8_t" };
        bool usesMath = false;
        foreach (ResolvedField rf in resolved)
        {
            if (rf.CType is not null) usedNames.Add(rf.CType);
            usesMath |= rf.UsesUnityMath;
        }

        int cursor = 0;
        string? lastDeclaring = null;

        void Pad(int upTo, string note)
        {
            string padName = AllocateMemberName($"_pad_{cursor:X4}", null, cursor, usedNames);
            body.Append("    uint8_t ").Append(padName)
                .Append("[0x").Append((upTo - cursor).ToString("X", CultureInfo.InvariantCulture))
                .Append("];    // +0x").Append(cursor.ToString("X", CultureInfo.InvariantCulture))
                .Append("  ").Append(note).Append('\n');
            cursor = upTo;
        }

        for (int i = 0; i < sorted.Count; ++i)
        {
            HeaderField   hf = sorted[i];
            ResolvedField rf = resolved[i];
            FieldEntry    f  = hf.Field;
            string offsetHex = hf.Offset.ToString("X", CultureInfo.InvariantCulture);

            if (hf.Offset < cursor)
            {
                body.Append("    // +0x").Append(offsetHex)
                    .Append("  [overlaps prior member ending at +0x")
                    .Append(cursor.ToString("X", CultureInfo.InvariantCulture))
                    .Append("] ")
                    .Append(CommentText(string.IsNullOrEmpty(f.Type) ? "?" : f.Type))
                    .Append(' ')
                    .Append(CommentText(f.Name))
                    .Append('\n');
                continue;
            }

            if (hf.Offset > cursor)
                Pad(hf.Offset, cursor == 0 ? "object header / padding" : "padding");

            if (sections && !string.Equals(lastDeclaring, hf.DeclaringLabel, StringComparison.Ordinal))
            {
                if (lastDeclaring is not null)
                    body.Append('\n');
                body.Append(hf.IsInherited ? "    /* inherited from " : "    /* declared on ")
                    .Append(CommentText(hf.DeclaringLabel)).Append(" */\n");
                lastDeclaring = hf.DeclaringLabel;
            }

            if (rf.CType is null || rf.ByteSize <= 0)
            {
                body.Append("    // +0x").Append(offsetHex)
                    .Append("  ").Append(CommentText(f.Name))
                    .Append("  (").Append(CommentText(rf.TypeNote)).Append(")\n");
                continue;
            }

            string member = AllocateMemberName(MemberIdentifier(f.Name), hf.DeclaringShortName, hf.Offset, usedNames);
            body.Append("    ").Append(rf.CType).Append(' ').Append(member);
            if (rf.IsByteArray)
                body.Append("[0x").Append(rf.ByteSize.ToString("X", CultureInfo.InvariantCulture)).Append(']');
            body.Append(";    // +0x").Append(offsetHex);
            if (!string.IsNullOrEmpty(rf.TypeNote))
                body.Append("  ").Append(CommentText(rf.TypeNote));
            if (member != f.Name)
                body.Append("  [name: ").Append(CommentText(f.Name)).Append(']');
            body.Append('\n');

            members.Add((member, hf.Offset));
            cursor += rf.ByteSize;
        }

        if (cursor < minSize)
            Pad(minSize, sorted.Count == 0 ? "opaque" : "trailing padding");

        return new StructBody(body.ToString(), Math.Max(cursor, 1), members, usesMath);
    }
}
