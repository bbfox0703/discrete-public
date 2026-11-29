// CeXmlExporter.State.cs — what one render carries along: entry ids, the output bound, the
// report of what was left out, and the enum drop-down lists.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Core.Services.Export;

public static partial class CeXmlExporter
{
    private sealed class RenderState
    {
        private readonly int _maxChars;
        private readonly IProgress<int>? _progress;
        private int _nextId;
        private int _sinceReport;

        public RenderState(
            ExportOptions options, IClassInfoLookup? lookup, string? assemblyName,
            ExportReport? report, IProgress<int>? progress, int capacity)
        {
            Sb        = new StringBuilder(capacity);
            Report    = report ?? new ExportReport();
            Report.Begin(options);
            _maxChars = options.MaxOutputChars;
            _progress = progress;
            Enums     = new EnumLists(this, options.EnumDropDowns ? lookup as IEnumValuesSource : null, assemblyName);
        }

        public StringBuilder Sb { get; }
        public ExportReport  Report { get; }
        public EnumLists     Enums { get; }
        public ExportNameMap NameMap { get; } = new();

        /// <summary>The output reached its bound. Every loop that emits asks before its next
        /// entry and returns, so the groups that are open still get closed and the table
        /// loads.</summary>
        public bool Full
        {
            get
            {
                if (Sb.Length + Enums.PendingChars < _maxChars) return false;
                Report.Stop(_maxChars);
                return true;
            }
        }

        /// <summary>The next entry id. Each emitted entry takes one, so it also counts the rows
        /// for the (throttled) progress report.</summary>
        public int Next()
        {
            int id = _nextId++;
            if (_progress is not null && ++_sinceReport >= 256)
            {
                _sinceReport = 0;
                _progress.Report(_nextId);
            }
            return id;
        }

        /// <summary>The finished document: XML prolog, the editor-only comments (the demangle
        /// name map and what was left out; CE skips XML comments on load), then the table with
        /// the enum lists in place.</summary>
        public string Build()
        {
            List<(int Pos, string Text)> inserts = Enums.Finish();
            var head = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
            head.Append(NameMap.ToXmlComment());
            string left = Report.Summary;
            if (left.Length > 0)
                head.Append("<!-- discrete: left out: ").Append(TemplateExportHelpers.XmlCommentText(left)).Append(" -->\n");
            inserts.Insert(0, (0, head.ToString()));

            int total = Sb.Length;
            foreach ((_, string text) in inserts) total = checked(total + text.Length);
            return string.Create(total, (Sb, inserts), static (span, st) =>
            {
                int at = 0, next = 0, start = 0;
                foreach (ReadOnlyMemory<char> chunk in st.Sb.GetChunks())
                {
                    ReadOnlySpan<char> rest = chunk.Span;
                    while (next < st.inserts.Count && st.inserts[next].Pos <= start + rest.Length)
                    {
                        (int pos, string text) = st.inserts[next++];
                        int n = pos - start;
                        rest[..n].CopyTo(span[at..]);
                        at += n;
                        rest  = rest[n..];
                        start = pos;
                        text.CopyTo(span[at..]);
                        at += text.Length;
                    }
                    rest.CopyTo(span[at..]);
                    at    += rest.Length;
                    start += rest.Length;
                }
            });
        }
    }

    /// <summary>
    /// The enum drop-down lists of one render.
    /// <para>
    /// CE (7.5 MemoryRecordUnit.pas) splits a list into lines and a line at its first ':', and
    /// matches the left part against the text of the record's value, so a list belongs to one
    /// display form (width, sign, hex) of one enum. Without <c>ReadOnly</c> its value dialog
    /// takes typed text too, which is how a combination of [Flags] members, or a value the
    /// list does not hold, still goes in.
    /// </para>
    /// <para>
    /// A list one record uses is written into it. A list several use is written once, into a
    /// group row of its own at the end of the table, and the records carry a
    /// <c>DropDownListLink</c>. CE finds the owner by its description, case-insensitively, over
    /// the user's whole table, so the description names the enum and the display form: a second
    /// export pasted next to the first one resolves to an equal list. A link whose owner is gone
    /// leaves a plain editable value.
    /// </para>
    /// </summary>
    private sealed class EnumLists
    {
        /// <summary>Members listed; the rest is noted.</summary>
        internal const int MaxEntries = 512;
        /// <summary>Enum types asked for in one render.</summary>
        internal const int MaxTypes = 256;
        /// <summary>Characters all lists of one render may take.</summary>
        internal const int MaxChars = 1 << 20;
        /// <summary>Enums that fail before the render stops asking: a runtime that cannot list
        /// enum members answers that for every one.</summary>
        internal const int MaxFailures = 8;

        private const int MaxOwnerNameChars = 200;
        private const int LinkChars = 120;

        private sealed record EnumNames(int Width, List<(ulong Bits, string Name)> Members, int Total);

        private sealed class EnumList
        {
            public required string Type;
            public required string Form;
            public required string Body;
            public required int Listed;
            public required int Total;
            public int Uses;
        }

        private readonly RenderState _rs;
        private readonly IEnumValuesSource? _source;
        private readonly string? _assembly;
        private readonly Dictionary<string, EnumNames?> _names = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, string), int> _index = new();
        private readonly List<EnumList> _lists = new();
        private readonly List<(int Pos, string Indent, int List)> _marks = new();
        private int _ownersAt = -1;
        private string _ownersIndent = string.Empty;
        private int _chars;
        private int _failures;

        public EnumLists(RenderState rs, IEnumValuesSource? source, string? assembly)
        {
            _rs = rs;
            _source = source;
            _assembly = assembly;
        }

        /// <summary>Upper estimate of what <see cref="Finish"/> will insert.</summary>
        public int PendingChars => _chars + _marks.Count * LinkChars;

        /// <summary>The list for a record of CE type <paramref name="vartype"/> that shows a value
        /// of enum <paramref name="type"/>; -1 when there is none.</summary>
        public async Task<int> ForAsync(string? type, string vartype, bool hex, bool signed, CancellationToken ct)
        {
            if (_source is null || string.IsNullOrEmpty(type)) return -1;
            int width = vartype switch { "Byte" => 1, "2 Bytes" => 2, "4 Bytes" => 4, "8 Bytes" => 8, _ => 0 };
            if (width == 0) return -1;
            if (hex) signed = false;   // CE shows a hex value unsigned

            string form = $"{width} byte{(width == 1 ? "" : "s")}, {(hex ? "hex" : signed ? "signed" : "unsigned")}";
            if (_index.TryGetValue((type, form), out int known)) return known;

            EnumNames? names = await NamesAsync(type, ct).ConfigureAwait(false);
            int list = -1;
            // A record of another width than the enum's shows another number than the member's.
            if (names is not null && names.Width == width)
                list = Add(type, form, names, width, hex, signed);
            _index[(type, form)] = list;
            return list;
        }

        /// <summary>Attach <paramref name="list"/> to the entry being written at the current
        /// position.</summary>
        public void Mark(string indent, int list)
        {
            if (list < 0) return;
            _lists[list].Uses++;
            _marks.Add((_rs.Sb.Length, indent, list));
        }

        /// <summary>The shared lists go here: the end of a sibling list, after its last entry.</summary>
        public void PlaceOwners(string indent)
        {
            _ownersAt     = _rs.Sb.Length;
            _ownersIndent = indent;
        }

        private int Add(string type, string form, EnumNames names, int width, bool hex, bool signed)
        {
            var body = new StringBuilder();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int listed = 0, total = 0;
            foreach ((ulong bits, string name) in names.Members)
            {
                string value = ValueText(bits, width, hex, signed);
                if (!seen.Add(value)) continue;   // an alias; CE would pick one of them by position
                total++;
                if (listed >= MaxEntries) continue;
                listed++;
                if (body.Length > 0) body.Append('\n');
                body.Append(value).Append(':').Append(XmlEscape(OneLine(name)));
            }
            if (listed == 0) return -1;
            if (_chars + body.Length > MaxChars)
            {
                _rs.Report.EnumListsMissing++;
                return -1;
            }
            _chars += body.Length;
            total += names.Total - names.Members.Count;
            if (listed < total) _rs.Report.EnumListsShortened++;
            _lists.Add(new EnumList { Type = type, Form = form, Body = body.ToString(), Listed = listed, Total = total });
            return _lists.Count - 1;
        }

        private async Task<EnumNames?> NamesAsync(string type, CancellationToken ct)
        {
            if (_names.TryGetValue(type, out EnumNames? cached)) return cached;
            EnumNames? names = null;
            if (_names.Count < MaxTypes && _failures < MaxFailures)
            {
                names = await AskAsync(type, ct).ConfigureAwait(false);
                _failures = names is null ? _failures + 1 : 0;
            }
            if (names is null) _rs.Report.EnumListsMissing++;
            _names[type] = names;
            return names;
        }

        private async Task<EnumNames?> AskAsync(string type, CancellationToken ct)
        {
            foreach ((string ns, string name) in TemplateExportHelpers.ClassSpellings(type))
            {
                foreach (string asm in BuildExportAssemblyCandidates(_assembly, ns))
                {
                    if (asm.Length == 0) continue;
                    ct.ThrowIfCancellationRequested();
                    GetEnumValuesResult r;
                    try
                    {
                        r = await _source!.GetEnumValuesAsync(asm, ns, name, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex)) { return null; }
                    if (string.IsNullOrEmpty(r.Error)) return Parse(r);
                    if (!string.IsNullOrEmpty(r.Parent)) return null;   // found, and not an enum
                }
            }
            return null;
        }

        private static EnumNames? Parse(GetEnumValuesResult r)
        {
            if (!TemplateExportHelpers.IsIntegerType(r.UnderlyingType)) return null;
            var members = new List<(ulong, string)>(r.Values.Count);
            foreach (EnumValueEntry e in r.Values)
            {
                if (e.Value is not { } v) continue;
                if (v.ValueKind == System.Text.Json.JsonValueKind.True) members.Add((1, e.Name));
                else if (v.ValueKind == System.Text.Json.JsonValueKind.False) members.Add((0, e.Name));
                else if (v.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    if (v.TryGetInt64(out long l)) members.Add((unchecked((ulong)l), e.Name));
                    else if (v.TryGetUInt64(out ulong u)) members.Add((u, e.Name));
                }
            }
            return members.Count == 0
                ? null
                : new EnumNames(UnityTypeMap.Resolve(r.UnderlyingType).SizeBytes, members, r.Values.Count);
        }

        /// <summary>The text CE shows for <paramref name="bits"/> in a record of that form
        /// (<c>TMemoryRecord.GetValue</c>: <c>inttohex</c> pads to the width).</summary>
        private static string ValueText(ulong bits, int width, bool hex, bool signed)
        {
            int shift = 64 - 8 * width;
            if (signed) return ((long)(bits << shift) >> shift).ToString(CultureInfo.InvariantCulture);
            ulong u = bits << shift >> shift;
            return hex
                ? u.ToString("X" + (2 * width).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                : u.ToString(CultureInfo.InvariantCulture);
        }

        // A line break inside a name would start a list entry of its own.
        private static string OneLine(string s)
            => s.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

        /// <summary>What goes into the output, by position.</summary>
        public List<(int Pos, string Text)> Finish()
        {
            var inserts = new List<(int, string)>(_marks.Count + 2);
            var owners = new string?[_lists.Count];
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int shared = 0;
            for (int i = 0; i < _lists.Count; ++i)
            {
                EnumList l = _lists[i];
                if (l.Uses < 2) continue;
                owners[i] = OwnerName(l, taken);
                shared++;
            }
            foreach ((int pos, string indent, int i) in _marks)
            {
                inserts.Add((pos, owners[i] is { } owner
                    ? $"{indent}  <DropDownListLink>{XmlEscape(owner)}</DropDownListLink>\n"
                    : $"{indent}  {ListElement(_lists[i])}\n"));
            }
            if (shared == 0 || _ownersAt < 0) return inserts;

            string ind = _ownersIndent;
            var sb = new StringBuilder();
            OpenGroup(sb, ind, _rs, $"enum lists ({shared.ToString(CultureInfo.InvariantCulture)})", address: null,
                      offsets: null, collapsed: true, varType: null, showAsHex: false);
            for (int i = 0; i < _lists.Count; ++i)
            {
                if (owners[i] is not { } owner) continue;
                string own = ind + "    ";
                sb.Append(own).Append("<CheatEntry>\n");
                sb.Append(own).Append("  <ID>").Append(_rs.Next().ToString(CultureInfo.InvariantCulture)).Append("</ID>\n");
                sb.Append(own).Append("  <Description>\"").Append(XmlEscape(owner)).Append("\"</Description>\n");
                sb.Append(own).Append("  ").Append(ListElement(_lists[i])).Append('\n');
                sb.Append(own).Append("  <ShowAsSigned>0</ShowAsSigned>\n");
                sb.Append(own).Append("  <GroupHeader>1</GroupHeader>\n");
                sb.Append(own).Append("</CheatEntry>\n");
            }
            CloseGroup(sb, ind);
            inserts.Add((_ownersAt, sb.ToString()));
            return inserts;
        }

        // DisplayValueAsItem: the value column shows "2 : Sword" rather than "2".
        private static string ListElement(EnumList l)
            => $"<DropDownList DisplayValueAsItem=\"1\">{l.Body}</DropDownList>";

        // ASCII only, as CE converts the code page of a description but not of a link, and
        // compares without case.
        private static string OwnerName(EnumList l, HashSet<string> taken)
        {
            var sb = new StringBuilder("enum list: ");
            foreach (char c in l.Type)
            {
                if (sb.Length >= MaxOwnerNameChars) { sb.Append("..."); break; }
                if (c is > ' ' and < (char)0x7F and not ('"' or '\\')) sb.Append(c);
                else sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
            sb.Append(" (").Append(l.Form);
            if (l.Listed < l.Total)
                sb.Append(CultureInfo.InvariantCulture, $"; first {l.Listed} of {l.Total} values");
            sb.Append(')');
            string name = sb.ToString(), unique = name;
            for (int n = 2; !taken.Add(unique); ++n)
                unique = string.Create(CultureInfo.InvariantCulture, $"{name} #{n}");
            return unique;
        }
    }
}
