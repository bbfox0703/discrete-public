// AddressLookupAaScriptGenerator.cs — Address Lookup result → CE table.
//
// Wraps a WhatIsAtResult into a parent AA script plus child records. The user
// clicks "Send to CE Table" on a successful Address-Lookup result, the parent
// AA script registers the instance pointer as a CE symbol, and child
// memory records expose the resolved field at its offset.
//
// A System.String child needs a length, which CreateAAScriptWithRecords cannot
// carry: the record would be created and show nothing. Such a payload goes
// through the plugin's record tree, or to the clipboard as CE XML.
//
// What lands in CE's address list:
//
//   parent: "Discrete: PLY_WORK at 0x000002201761E3D0"  (vtAutoAssembler)
//     [ENABLE]
//       {$asm}  registersymbol(DiscreteAt_PLY_WORK_2201761E3D0_5C0A91F3)
//                DiscreteAt_PLY_WORK_2201761E3D0_5C0A91F3:
//                dq 2201761E3D0
//     [DISABLE]
//       {$asm}  unregistersymbol(DiscreteAt_PLY_WORK_2201761E3D0_5C0A91F3)
//
//   child: "HP @+0x10  (System.Int32, 4 bytes)"
//     address = "DiscreteAt_PLY_WORK_2201761E3D0_5C0A91F3"
//     offsets = [0x10]
//     valueType = Dword (mapped from System.Int32)
//
// The "address as a registered symbol + offsets[]" pattern is what
// CreateAAScriptWithRecords' offsets array represents, using CE's .CT
// offset order: offsets[0] maps to CE's Offset[0] (added LAST, closest
// to the value) and offsets[n-1] maps to Offset[n-1] (added FIRST right
// after dereferencing the symbol). With one offset `[f.Offset]` and a
// non-pointer value type CE displays the field at `[symbol] + f.Offset`;
// for managed System.String fields, `[charsOff, f.Offset]` dereferences
// `[[symbol] + f.Offset] + charsOff` to reach UTF-16 `_firstChar`.
//
// Why a fabricated symbol (DiscreteAt_<Cls>_<hex>_<random>): bare hex addresses
// in CE memory records get treated as immediate, but the "Address" cell
// also accepts symbol names. Wiring through a registersymbol means
// (a) the user can rename the symbol if they want, (b) future reloads
// of the CT can re-resolve it via a different scan, and (c) the child
// records' "Address" cell renders as a readable name instead of a raw
// 64-bit hex value.
//
// Why the random part: CE has one symbol per name, and unticking an entry
// removes it and frees its memory. A name shared with another entry on the
// same object would take that entry's records along.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace UnityDumpUI.Core.Services.Export;

/// <summary>
/// Inputs to <see cref="AddressLookupAaScriptGenerator.Build"/>. Mirrors
/// the subset of <c>WhatIsAtResult</c> fields the generator actually
/// uses — kept as a separate type so the generator stays in Core and
/// doesn't take a dependency on the wider ProtocolModels.cs surface.
/// </summary>
public sealed class AddressLookupRequest
{
    public required string  Instance     { get; init; }   // hex pointer ("0x...")
    public required string  ClassName    { get; init; }   // CLR class name
    public          string? Namespace    { get; init; }
    public          string? Assembly     { get; init; }
    /// <summary>Resolved field at the queried offset, when one exists.</summary>
    public          AddressLookupField? Field         { get; init; }
    /// <summary>Closest field below the queried offset (when no exact match).</summary>
    public          AddressLookupField? NearestField  { get; init; }
    /// <summary>
    /// Target game pointer size in bytes (8 for x64, 4 for x86; defaults to 8).
    /// Controls managed <c>System.String</c> character-data offset (<c>2 * ptr + 4</c>:
    /// <c>0x14</c> on x64, <c>0x0C</c> on x86) and pointer-sized CLR type widths
    /// (<c>IntPtr</c>/<c>UIntPtr</c>/reference fallback → <c>Qword</c> vs <c>Dword</c>).
    /// </summary>
    public          int                 PointerSize   { get; init; } = 8;
}

public sealed class AddressLookupField
{
    public required string  Name        { get; init; }
    public required string  Type        { get; init; }   // CLR type name, e.g. "System.Int32"
    public          int     Offset      { get; init; }   // bytes from instance base
    public          int     Size        { get; init; }
    /// <summary>Stored inline: <see cref="Size"/> is then the value's own.</summary>
    public          bool    IsValueType { get; init; }
    public          bool    IsEnum      { get; init; }
    public          string? UnderlyingType { get; init; } // for enums
}

/// <summary>
/// What <see cref="AddressLookupAaScriptGenerator.Build"/> returns.
/// </summary>
public sealed class AddressLookupAaPayload
{
    public required string                            ParentDescription { get; init; }
    public required string                            ParentScript      { get; init; }
    public required IReadOnlyList<AaScriptChildRecord> ChildRecords      { get; init; }

    /// <summary>True when a child needs a string length, so
    /// <c>CreateAAScriptWithRecords</c> cannot build it.</summary>
    public bool NeedsRecordTree => ChildRecords.Any(c => c.StringLength is not null);

    /// <summary>True when the record tree shows a child whole, and
    /// <c>CreateAAScriptWithRecords</c> only its first bytes.</summary>
    public bool PrefersRecordTree => NeedsRecordTree || ChildRecords.Any(c => c.ByteLength is not null);

    /// <summary>The same table as a record tree: the script, then its children.</summary>
    public IReadOnlyList<CeRecordNode> ToRecordTree()
    {
        var nodes = new List<CeRecordNode>(ChildRecords.Count + 1)
        {
            new() { Description = ParentDescription, Script = ParentScript, Collapsed = true },
        };
        foreach (AaScriptChildRecord c in ChildRecords)
        {
            nodes.Add(new CeRecordNode
            {
                Parent      = 0,
                Description = c.Description,
                NoteWithoutDropDown = StringNote(c),
                DropDown            = c.StringLength is null ? null : CeXmlExporter.StringRecordReadOnlyList,
                DropDownReadOnly    = c.StringLength is not null,
                Address     = c.Address,
                Offsets     = c.Offsets,
                IsSigned    = c.IsSigned,
                Type        = c.StringLength is not null ? "String"
                            : c.ByteLength is not null ? "Array of byte" : CeTypeName(c.ValueType),
                Length      = c.StringLength,
                ByteLength  = c.ByteLength,
                ScalarType  = c.ByteLength is null ? null : CeTypeName(c.ValueType),
                Unicode     = c.StringLength is not null,
            });
        }
        return nodes;
    }

    /// <summary>The same table as CE XML, for pasting into CE's address list.</summary>
    public string ToCeXml()
    {
        var sb = new StringBuilder(1024);
        sb.Append("<CheatTable>\n  <CheatEntries>\n    <CheatEntry>\n");
        Element(sb, "      ", "ID", "0");
        Element(sb, "      ", "Description", "\"" + ParentDescription + "\"");
        sb.Append("      <Options moHideChildren=\"1\" moDeactivateChildrenAsWell=\"1\"/>\n");
        Element(sb, "      ", "VariableType", "Auto Assembler Script");
        Element(sb, "      ", "AssemblerScript", ParentScript);
        sb.Append("      <CheatEntries>\n");
        for (int i = 0; i < ChildRecords.Count; ++i) AppendChild(sb, ChildRecords[i], i + 1);
        sb.Append("      </CheatEntries>\n    </CheatEntry>\n  </CheatEntries>\n</CheatTable>\n");
        return sb.ToString();
    }

    private static string? StringNote(AaScriptChildRecord c) =>
        c.StringLength is null ? null : CeTableImportPlan.StringWriteWarning;

    private static void AppendChild(StringBuilder sb, AaScriptChildRecord c, int id)
    {
        const string pad = "          ";
        sb.Append("        <CheatEntry>\n");
        Element(sb, pad, "ID", id.ToString(CultureInfo.InvariantCulture));
        Element(sb, pad, "Description", "\"" + c.Description + StringNote(c) + "\"");
        if (c.ByteLength is not null) Element(sb, pad, "ShowAsHex", "1");
        Element(sb, pad, "ShowAsSigned", c.IsSigned ? "1" : "0");
        if (c.StringLength is { } chars)
        {
            Element(sb, pad, "VariableType", "String");
            Element(sb, pad, "Length", chars.ToString(CultureInfo.InvariantCulture));
            Element(sb, pad, "Unicode", "1");
            Element(sb, pad, "CodePage", "0");
            Element(sb, pad, "ZeroTerminate", "1");
            // CE writes a typed value whole, plus its terminator, whatever Length
            // says, and a managed string has no spare room behind it. A locked list
            // whose one entry is CE's "*" leaves the value editor nothing to write.
            sb.Append(pad).Append("<DropDownList ReadOnly=\"1\">")
              .Append(TemplateExportHelpers.XmlEscape(CeXmlExporter.StringRecordReadOnlyList))
              .Append("</DropDownList>\n");
        }
        else if (c.ByteLength is { } bytes)
        {
            Element(sb, pad, "VariableType", "Array of byte");
            Element(sb, pad, "ByteLength", bytes.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            Element(sb, pad, "VariableType", CeTypeName(c.ValueType));
        }
        Element(sb, pad, "Address", c.Address);
        if (c.Offsets is { Count: > 0 })
        {
            sb.Append(pad).Append("<Offsets>\n");
            foreach (int o in c.Offsets)
                Element(sb, pad + "  ", "Offset", o.ToString("X", CultureInfo.InvariantCulture));
            sb.Append(pad).Append("</Offsets>\n");
        }
        sb.Append("        </CheatEntry>\n");
    }

    private static string CeTypeName(CeValueType t) => t switch
    {
        CeValueType.Byte   => "Byte",
        CeValueType.Word   => "2 Bytes",
        CeValueType.Qword  => "8 Bytes",
        CeValueType.Single => "Float",
        CeValueType.Double => "Double",
        _                  => "4 Bytes",
    };

    private static void Element(StringBuilder sb, string pad, string name, string text) =>
        sb.Append(pad).Append('<').Append(name).Append('>')
          .Append(TemplateExportHelpers.XmlEscape(text))
          .Append("</").Append(name).Append(">\n");
}

public static class AddressLookupAaScriptGenerator
{
    /// <summary>Characters a string record reads. The lookup does not read the
    /// string, so its own length is not known; CE stops at the terminator.</summary>
    internal const int StringRecordLength = 64;

    public static AddressLookupAaPayload Build(AddressLookupRequest req)
    {
        if (req is null)                            throw new ArgumentNullException(nameof(req));
        if (string.IsNullOrEmpty(req.Instance))     throw new ArgumentException("Instance required",  nameof(req));
        if (string.IsNullOrEmpty(req.ClassName))    throw new ArgumentException("ClassName required", nameof(req));

        // Normalise the address: strip "0x", uppercase. CE Auto-Assembler's
        // `dq <hex>` and registersymbol both want bare hex; the formatted
        // symbol name uses the same form.
        string bareHex = StripHexPrefix(req.Instance).Trim().ToUpperInvariant();
        string symbol  = $"DiscreteAt_{Sanitize(req.ClassName)}_{bareHex}_{RandomNumberGenerator.GetHexString(8)}";

        // ----- Parent AA script ----------------------------------------
        // Pure {$asm} (alloc / registersymbol / dq) does not depend on
        // the Lua bridge, so omit any bridge-loaded {$lua} check — works even
        // before "Load Discrete Bridge" is enabled and never pops Lua Engine.
        var sb = new StringBuilder(512);
        sb.AppendLine("[ENABLE]");
        sb.AppendLine("{$asm}");
        sb.Append("alloc(").Append(symbol).AppendLine(", 8)");
        sb.Append("registersymbol(").Append(symbol).AppendLine(")");
        sb.Append(symbol).AppendLine(":");
        sb.Append("dq 0x").AppendLine(bareHex);
        sb.AppendLine();
        sb.AppendLine("[DISABLE]");
        sb.AppendLine("{$asm}");
        sb.Append("unregistersymbol(").Append(symbol).AppendLine(")");
        sb.Append("dealloc(").Append(symbol).AppendLine(")");

        // ----- Child records -------------------------------------------
        int ptrSize = req.PointerSize == 4 ? 4 : 8;
        var children = new List<AaScriptChildRecord>(2);
        if (req.Field is { } f)
        {
            children.Add(BuildChild(symbol, f, exactMatch: true, ptrSize));
        }
        else if (req.NearestField is { } nf)
        {
            // No exact field at the queried offset; expose the nearest
            // one below as a hint with a clear "delta from query" label.
            children.Add(BuildChild(symbol, nf, exactMatch: false, ptrSize));
        }

        // ----- Description --------------------------------------------
        string ns = req.Namespace ?? string.Empty;
        string display = string.IsNullOrEmpty(ns)
            ? req.ClassName
            : $"{ns}.{req.ClassName}";
        string parentDesc = $"Discrete: {display} @ 0x{bareHex}";

        return new AddressLookupAaPayload
        {
            ParentDescription = parentDesc,
            ParentScript      = sb.ToString(),
            ChildRecords      = children,
        };
    }

    // ---------- Internals -----------------------------------------------

    private static AaScriptChildRecord BuildChild(string parentSymbol,
                                                  AddressLookupField f,
                                                  bool exactMatch,
                                                  int pointerSize)
    {
        (CeValueType ce, int? byteLength) = RecordShape(f, pointerSize);
        bool signed    = IsSignedClrType(f.IsEnum && f.UnderlyingType is { } u ? u : f.Type);

        // Description carries the offset + size + CLR type so the user
        // can read the row in CE's grid without back-referencing.
        // Non-exact matches get a "(closest below)" tag so the user
        // knows the offset they queried wasn't a known field.
        string desc = $"{f.Name} @+0x{f.Offset:X}  ({f.Type}, {f.Size}B)";
        if (!exactMatch) desc += "  [closest below]";

        // Managed System.String fields hold a pointer to the String object,
        // not inline UTF-16 bytes. Dereference through [symbol] + f.Offset
        // and then add the _firstChar offset (2*ptr + 4: 0x14 x64, 0x0C x86).
        // CE / AOBMaker Offsets[] uses .CT order (Offsets[0] = Offset[0] is
        // added LAST; Offsets[n-1] is added FIRST after dereferencing Address).
        bool isManagedString = !f.IsEnum
            && string.Equals(f.Type, "System.String", StringComparison.Ordinal);
        int[] offsets = isManagedString
            ? new[] { 2 * pointerSize + 4, f.Offset }
            : new[] { f.Offset };

        return new AaScriptChildRecord
        {
            Description  = desc,
            Address      = parentSymbol,
            ValueType    = ce,
            IsSigned     = signed,
            Offsets      = offsets,
            StringLength = isManagedString ? StringRecordLength : null,
            ByteLength   = byteLength,
        };
    }

    /// <summary>What a field's record is: a scalar of the field's own width, or an Array of
    /// byte, with the widest scalar inside it for a command that has no length. A value of
    /// unknown size is one byte. No record is wider than its field.</summary>
    private static (CeValueType Type, int? ByteLength) RecordShape(AddressLookupField f, int pointerSize)
    {
        string t = f.IsEnum && !string.IsNullOrEmpty(f.UnderlyingType) ? f.UnderlyingType! : f.Type;
        bool inline = f.IsEnum || f.IsValueType;
        if (!inline || IsMappedClrType(t))
            return (MapClrToCe(f.Type, f.IsEnum, f.UnderlyingType, pointerSize), null);

        int size = Math.Max(f.Size, 1);
        CeValueType scalar = TemplateExportHelpers.ScalarWidth(size) switch
        {
            8 => CeValueType.Qword,
            4 => CeValueType.Dword,
            2 => CeValueType.Word,
            _ => CeValueType.Byte,
        };
        return (scalar, size is 1 or 2 or 4 or 8 ? null : size);
    }

    private static bool IsMappedClrType(string t)
        => t is "System.Single" or "System.Double" or "System.String" || TemplateExportHelpers.IsIntegerType(t);

    /// <summary>
    /// Map a CLR primitive type name to CE's TVariableType. Anything else is a
    /// reference here: <see cref="CeValueType.Qword"/> (x64) or
    /// <see cref="CeValueType.Dword"/> (x86), the width of a managed pointer.
    /// </summary>
    internal static CeValueType MapClrToCe(string clrType, bool isEnum, string? underlying, int pointerSize = 8)
    {
        CeValueType ptrType = pointerSize == 4 ? CeValueType.Dword : CeValueType.Qword;
        // Unwrap enums to their underlying integer type.
        string t = (isEnum && !string.IsNullOrEmpty(underlying)) ? underlying! : clrType;
        return t switch
        {
            "System.Boolean" => CeValueType.Byte,
            "System.Byte"    => CeValueType.Byte,
            "System.SByte"   => CeValueType.Byte,
            "System.Int16"   => CeValueType.Word,
            "System.UInt16"  => CeValueType.Word,
            "System.Char"    => CeValueType.Word,
            "System.Int32"   => CeValueType.Dword,
            "System.UInt32"  => CeValueType.Dword,
            "System.Int64"   => CeValueType.Qword,
            "System.UInt64"  => CeValueType.Qword,
            "System.IntPtr"  => ptrType,
            "System.UIntPtr" => ptrType,
            "System.Single"  => CeValueType.Single,
            "System.Double"  => CeValueType.Double,
            "System.String"  => CeValueType.UnicodeString,
            _                => ptrType,
        };
    }

    private static bool IsSignedClrType(string t) => t switch
    {
        "System.SByte" or "System.Int16" or "System.Int32" or "System.Int64" => true,
        _ => false,
    };

    private static string StripHexPrefix(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.Substring(2) : s;
    }

    /// <summary>
    /// Replace any non-[A-Za-z0-9_] with '_'. CE Auto-Assembler symbols
    /// must match the C-identifier shape; class names with dots / slashes
    /// (nested types) would otherwise blow up the assemble step.
    /// </summary>
    internal static string Sanitize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "T";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') ||
                (c >= 'a' && c <= 'z') || c == '_')
                sb.Append(c);
            else
                sb.Append('_');
        }
        return sb.Length == 0 ? "T" : sb.ToString();
    }
}
