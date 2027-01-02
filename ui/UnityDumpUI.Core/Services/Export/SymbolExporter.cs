// SymbolExporter.cs — render the IL2CPP symbol dump into label files that
// debuggers (x64dbg, Ghidra, IDA) can ingest. Mirrors the UE5CEDumper
// SymbolExportService surface but driven by Unity's
// dumpIl2cppSymbols RPC.
//
// Method rows only: they are code inside GameAssembly.dll. A class row is an
// Il2CppClass that the runtime allocated, so it has no place in the labels of
// that module and is skipped.
//
// Format briefs:
//
//  - **x64dbg `.dd64`** — JSON `{ labels: [...], comments: [...] }`. Each
//    label is `{ module, address, manual, text }`; address is module-
//    relative HEX with a `0x` prefix (x64dbg reads any other form as 0).
//
//  - **Ghidra** — text, one symbol per line: `LABEL ADDRESS TYPE`
//    (absolute hex with `0x`, type `f` for function, `l` for a further
//    name of the same address).
//    Compatible with Ghidra's `ImportSymbolsScript.py`.
//
//  - **IDA `.idc`** — IDC script calling `MakeName(addr, name)` and
//    optional `MakeComm(addr, comment)`. Addresses are absolute hex.
//
// Label naming convention (single source of truth for all three formats):
//   "<Namespace>_<Class>__<Method>[_<HumanSuffix>]"
// All identifiers are sanitised to `[A-Za-z0-9_]`: spaces, generic
// punctuation (`<>` / `` ` `` / `.` / `/`) collapse to `_`. The
// `humanSuffix` is what keeps overloads from colliding ("noargs" /
// "int" / "3float" / "string_Card_Point", same shape as
// findMethodInstances — see dll/src/shared/MethodSignatureFormat.h).
// A debugger keeps one address per name, so a label that stands for several
// addresses also says where each is from: see AssignLabels.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace UnityDumpUI.Core.Services.Export;

public static class SymbolExporter
{
    /// <summary>
    /// Render an x64dbg `.dd64` database (JSON). Addresses are
    /// module-relative hex with a "0x" prefix: x64dbg reads any other form
    /// as 0, and adds the module's base at load time. Set
    /// <paramref name="moduleName"/> to the file the debugger sees
    /// (typically "GameAssembly.dll").
    /// </summary>
    public static string RenderX64dbgDatabase(
        IReadOnlyList<SymbolDumpRow> rows,
        string                       moduleName,
        ulong                        moduleBase)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (string.IsNullOrEmpty(moduleName)) moduleName = "GameAssembly.dll";

        var labels   = new JsonArray();
        var comments = new JsonArray();

        foreach ((SymbolDumpRow row, ulong rva, string label) in AssignLabels(rows, moduleBase))
        {
            string relHex = "0x" + rva.ToString("X", CultureInfo.InvariantCulture);

            labels.Add((JsonNode)new JsonObject
            {
                ["module"]  = moduleName,
                ["address"] = relHex,
                ["manual"]  = true,
                ["text"]    = label,
            });

            // The label is underscore-flat: the comment shows the declaring
            // class as it is written.
            string comment = BuildClassQualifier(row);
            if (!string.IsNullOrEmpty(comment))
            {
                comments.Add((JsonNode)new JsonObject
                {
                    ["module"]  = moduleName,
                    ["address"] = relHex,
                    ["manual"]  = true,
                    ["text"]    = comment,
                });
            }
        }

        var root = new JsonObject
        {
            ["labels"]   = labels,
            ["comments"] = comments,
        };
        return root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        });
    }

    /// <summary>
    /// Render a Ghidra-importable symbol text file. One symbol per line in
    /// "LABEL ADDRESS TYPE" form, for Ghidra's `ImportSymbolsScript.py`, which reads
    /// every line as a symbol: the file has no comment line.
    /// Type `f` names the function at the address and replaces the name it has, so the
    /// first method of an address gets it and each further one is a label, `l`.
    /// <paramref name="moduleBase"/> goes into labels alone; the addresses stay absolute.
    /// </summary>
    public static string RenderGhidraSymbols(IReadOnlyList<SymbolDumpRow> rows, ulong moduleBase)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var sb = new StringBuilder(rows.Count * 80);
        var named = new HashSet<ulong>();
        foreach ((SymbolDumpRow row, ulong rva, string label) in AssignLabels(rows, moduleBase))
        {
            sb.Append(label);
            sb.Append(' ');
            sb.Append(row.Address);   // absolute hex with 0x — Ghidra accepts that shape
            sb.AppendLine(named.Add(rva) ? " f" : " l");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Render an IDA `.idc` script that names every method and comments it
    /// with its declaring class. Run via IDA's
    /// "File → Script file…" once the GameAssembly.dll image is loaded.
    /// <paramref name="moduleBase"/> goes into labels alone; the addresses stay absolute.
    /// </summary>
    public static string RenderIdaScript(IReadOnlyList<SymbolDumpRow> rows, ulong moduleBase)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var sb = new StringBuilder(rows.Count * 100);
        sb.AppendLine("#include <idc.idc>");
        sb.AppendLine();
        sb.AppendLine("// Generated by Discrete — IDA Symbol Import");
        sb.AppendLine("static main() {");
        foreach ((SymbolDumpRow row, _, string label) in AssignLabels(rows, moduleBase))
        {
            string addr = row.Address;
            sb.Append("    MakeName(");
            sb.Append(addr);
            sb.Append(", \"");
            sb.Append(EscapeIdcString(label));
            sb.AppendLine("\");");

            string comment = BuildClassQualifier(row);
            if (!string.IsNullOrEmpty(comment))
            {
                sb.Append("    MakeComm(");
                sb.Append(addr);
                sb.Append(", \"");
                sb.Append(EscapeIdcString(comment));
                sb.AppendLine("\");");
            }
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ---- helpers ----------------------------------------------------------

    private const string MethodKind = "method";

    /// <summary>
    /// The method rows that have an address, each with its offset in the module and its label.
    /// A label that stands for several addresses gets the assembly of each row, and the
    /// offset where that is not enough; a label without a rival stays as it is, and so does
    /// one whose rows share an address (the linker folds equal code). The labels do not
    /// depend on the order of the rows. AssignLabels in tools/metadata-cli/SymbolPipeline.cpp
    /// follows the same rules.
    /// </summary>
    internal static IReadOnlyList<(SymbolDumpRow Row, ulong Rva, string Label)> AssignLabels(
        IReadOnlyList<SymbolDumpRow> rows, ulong moduleBase)
    {
        var all = new List<(SymbolDumpRow Row, ulong Rva, string Label)>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Kind != MethodKind || !TryParseHex(row.Address, out ulong address)) continue;
            // Without the module's base the address stands for itself: the symbols
            // still load, just without rebase support.
            ulong rva = moduleBase != 0 && address >= moduleBase ? address - moduleBase : address;
            all.Add((row, rva, BuildLabel(row)));
        }

        HashSet<string> shared = LabelsOfSeveralAddresses(all, null);
        if (shared.Count == 0) return all;

        // A name given below must not be one that is in use already.
        var taken  = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var rivals = new List<int>();
        for (int i = 0; i < all.Count; i++)
        {
            if (shared.Contains(all[i].Label)) rivals.Add(i);
            else taken[all[i].Label] = all[i].Rva;
        }

        foreach (int i in rivals)
            all[i] = all[i] with { Label = $"{all[i].Label}_{SanitizeLabel(WithoutDllSuffix(all[i].Row.Assembly))}" };
        shared = LabelsOfSeveralAddresses(all, rivals);
        bool InUse(string label, ulong rva) => taken.TryGetValue(label, out ulong other) && other != rva;
        List<int> open = rivals.FindAll(i => shared.Contains(all[i].Label) || InUse(all[i].Label, all[i].Rva));
        foreach (int i in rivals.Except(open)) taken[all[i].Label] = all[i].Rva;

        foreach (int i in open)
        {
            string label = all[i].Label;
            do label += "_rva" + all[i].Rva.ToString("X", CultureInfo.InvariantCulture);
            while (InUse(label, all[i].Rva));
            all[i] = all[i] with { Label = label };
        }
        return all;
    }

    /// <summary>Of the rows at <paramref name="which"/>, or of all.</summary>
    private static HashSet<string> LabelsOfSeveralAddresses(
        List<(SymbolDumpRow Row, ulong Rva, string Label)> all, List<int>? which)
    {
        var addressOf = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var shared    = new HashSet<string>(StringComparer.Ordinal);
        foreach ((_, ulong rva, string label) in which is null ? all : which.Select(i => all[i]))
        {
            if (!addressOf.TryAdd(label, rva) && addressOf[label] != rva) shared.Add(label);
        }
        return shared;
    }

    private static string WithoutDllSuffix(string? assembly)
        => assembly is null ? string.Empty
         : assembly.EndsWith(".dll", StringComparison.Ordinal) ? assembly[..^4] : assembly;

    /// <summary>
    /// Build a debugger-safe label from a method row, before rivals are told apart:
    /// "<ns>_<class>__<method>[_<humanSuffix>]". All non-alnum/underscore
    /// characters collapse to '_'. Public for unit testing.
    /// </summary>
    public static string BuildLabel(SymbolDumpRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var sb = new StringBuilder(64);
        AppendQualified(sb, row.Namespace, row.Class);
        sb.Append("__");
        sb.Append(string.IsNullOrEmpty(row.Name) ? "Anon" : row.Name);
        if (!string.IsNullOrEmpty(row.HumanSuffix))
        {
            sb.Append('_');
            sb.Append(row.HumanSuffix);
        }
        return SanitizeLabel(sb.ToString());
    }

    private static void AppendQualified(StringBuilder sb, string @namespace, string @class)
    {
        if (!string.IsNullOrEmpty(@namespace))
        {
            sb.Append(@namespace);
            sb.Append('_');
        }
        sb.Append(string.IsNullOrEmpty(@class) ? "Anon" : @class);
    }

    /// <summary>
    /// Format `<assembly>:<ns>.<class>` for use as a debugger comment.
    /// Returns empty string when there's nothing meaningful to qualify.
    /// </summary>
    private static string BuildClassQualifier(SymbolDumpRow row)
    {
        if (string.IsNullOrEmpty(row.Class)) return string.Empty;
        var sb = new StringBuilder(48);
        if (!string.IsNullOrEmpty(row.Assembly))
        {
            sb.Append(row.Assembly);
            sb.Append(':');
        }
        if (!string.IsNullOrEmpty(row.Namespace))
        {
            sb.Append(row.Namespace);
            sb.Append('.');
        }
        sb.Append(row.Class);
        return sb.ToString();
    }

    /// <summary>
    /// Collapse anything outside [A-Za-z0-9_] to '_'. Empty input → "unknown".
    /// Public so tests can pin the contract.
    /// </summary>
    public static string SanitizeLabel(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "unknown";
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            bool ok = (c >= '0' && c <= '9')
                   || (c >= 'A' && c <= 'Z')
                   || (c >= 'a' && c <= 'z')
                   || c == '_';
            sb.Append(ok ? c : '_');
        }
        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    /// <summary>The inside of an IDC string literal. An obfuscated name can hold a line break,
    /// which would end the literal and fail the whole script: control characters become spaces.</summary>
    private static string EscapeIdcString(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is '\\' or '"') sb.Append('\\').Append(c);
            else sb.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c);
        }
        return sb.ToString();
    }

    private static bool TryParseHex(string? addr, out ulong value)
    {
        value = 0;
        if (string.IsNullOrEmpty(addr)) return false;
        ReadOnlySpan<char> span = addr;
        if (span.Length >= 2 && span[0] == '0' && (span[1] == 'x' || span[1] == 'X'))
        {
            span = span[2..];
        }
        return ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
