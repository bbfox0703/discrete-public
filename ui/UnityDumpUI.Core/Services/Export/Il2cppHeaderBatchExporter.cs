// Il2cppHeaderBatchExporter.cs — whole-game `il2cpp.h` generator: every class of
// every user assembly in one C++ header, plus a trailing `// Methods:` block per
// class with native AOT addresses — IL2CPP only, since Mono's JIT addresses don't
// survive a restart. A field is sized and laid out by the same code as the
// single-class SdkHeaderExporter (CHeader).
//
// The header compiles as it stands:
//   * every struct name is unique across the whole pool, whatever assembly,
//     nesting or obfuscation produced it, and is never a keyword or a type the
//     header defines itself (Il2cppHeaderNames);
//   * members sit at their annotated offsets: 1-byte packing plus explicit padding;
//   * an enum is a scoped enum of its underlying type, a value struct is its
//     inline (unboxed) layout, and either is defined before the first struct that
//     holds it by value;
//   * the Unity math types a member is declared with are defined at the top.
//
// Inheritance is not flattened: a struct declares its own fields, padded past the
// inherited ones, under a `// inherits <Parent>` banner. This keeps the file
// linear and avoids an inheritance walk per class.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services.Export;

public static class Il2cppHeaderBatchExporter
{
    /// <summary>Per-export tally returned to the caller — used by the
    /// ViewModel for status / log lines.</summary>
    public sealed record class BatchStats(
        int AssembliesScanned,
        int ClassesEmitted,
        int ClassesFailed,
        int MethodsEmitted,
        int FieldsEmitted);

    // One assembly's part of the file: an error, or its classes in walked order.
    private sealed record Section(string Assembly, string? Error, int ClassCount, List<Row> Rows);

    // A class, or the reason there is none. Entry is its index in the class pool.
    private sealed record Row(string Fqn, string? Skipped, int Entry);

    /// <summary>
    /// Render the whole-game header from a single `dumpClassInfo` round-trip. Pass
    /// the same `assemblyNames` order you sent to
    /// <see cref="BackendAdapter.DumpClassInfoAsync"/>; the renderer uses it to emit
    /// per-assembly banners in input order.
    /// </summary>
    public static (string Text, BatchStats Stats) RenderFromBulk(
        IReadOnlyList<string>             assemblyNames,
        DumpClassInfoResult               bulkResult,
        int                               pointerSize = 8)
    {
        ArgumentNullException.ThrowIfNull(assemblyNames);
        ArgumentNullException.ThrowIfNull(bulkResult);

        // Group rows by assembly preserving input order. Server returns
        // rows in walked order (per assembly, per class) — but defensive
        // grouping makes the renderer order-independent.
        var rowsByAssembly = new Dictionary<string, List<DumpedClassRow>>(StringComparer.Ordinal);
        foreach (DumpedClassRow row in bulkResult.Rows)
        {
            if (!rowsByAssembly.TryGetValue(row.Assembly, out List<DumpedClassRow>? list))
                rowsByAssembly[row.Assembly] = list = new List<DumpedClassRow>();
            list.Add(row);
        }

        var renderer = new Renderer(TemplateExportHelpers.NormalizePointerSize(pointerSize));
        foreach (string assemblyName in assemblyNames)
        {
            // No rows: the image is not loaded, which MissingAssemblies reports.
            if (!rowsByAssembly.TryGetValue(assemblyName, out List<DumpedClassRow>? rows)) continue;

            renderer.OpenAssembly(assemblyName, rows.Count);
            foreach (DumpedClassRow row in rows)
            {
                if (!string.IsNullOrEmpty(row.Error))
                    renderer.AddSkipped(row.Namespace, row.Name, row.Error!);
                else
                    renderer.AddClass(row.Namespace, row.Name, new GetClassInfoResult
                    {
                        Namespace = row.Namespace ?? string.Empty,
                        Name      = row.Name,
                        Parent    = row.Parent,
                        Fields    = row.Fields,
                        Methods   = row.Methods,
                        ValueSize = row.ValueSize,
                    });
            }
        }
        return renderer.Render(assemblyNames.Count, CancellationToken.None);
    }

    /// <summary>
    /// Render the whole-game il2cpp.h class by class. <paramref name="getClasses"/> /
    /// <paramref name="getClassInfo"/> are the only backend hooks — wire
    /// them to <see cref="BackendAdapter.GetClassesAsync"/> /
    /// <see cref="BackendAdapter.GetClassInfoAsync"/> from the call site.
    /// </summary>
    /// <param name="assemblyNames">Filtered user-assembly list (caller
    /// is expected to have already passed it through
    /// <see cref="SystemAssemblyFilter.SelectUserAssemblies"/>).</param>
    /// <param name="progress">Optional progress callback fired once per
    /// class. Args: (assembly, classQualifiedName, classIndex, totalSoFar).
    /// Useful for surfacing live counts in the UI without blocking the
    /// pipe loop.</param>
    public static async Task<(string Text, BatchStats Stats)> ExportAsync(
        IReadOnlyList<string>                                                            assemblyNames,
        Func<string, CancellationToken, Task<GetClassesResult>>                          getClasses,
        Func<string, string?, string, CancellationToken, Task<GetClassInfoResult?>>      getClassInfo,
        Action<string /*assembly*/, string /*classFqn*/, int /*assemblyClassIndex*/, int /*totalEmitted*/>? progress = null,
        CancellationToken                                                                ct = default,
        int                                                                              pointerSize = 8)
    {
        ArgumentNullException.ThrowIfNull(assemblyNames);
        ArgumentNullException.ThrowIfNull(getClasses);
        ArgumentNullException.ThrowIfNull(getClassInfo);

        var renderer = new Renderer(TemplateExportHelpers.NormalizePointerSize(pointerSize));
        int collected = 0;

        foreach (string assemblyName in assemblyNames)
        {
            ct.ThrowIfCancellationRequested();

            GetClassesResult classesResult;
            try
            {
                classesResult = await getClasses(assemblyName, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex))
            {
                renderer.AddFailedAssembly(assemblyName, "getClasses failed: " + ex.Message);
                continue;
            }
            if (!string.IsNullOrEmpty(classesResult.Error))
            {
                renderer.AddFailedAssembly(assemblyName, classesResult.Error!);
                continue;
            }

            renderer.OpenAssembly(assemblyName, classesResult.Count);
            int idxInAsm = 0;
            foreach (ClassEntry ce in classesResult.Classes)
            {
                ct.ThrowIfCancellationRequested();

                GetClassInfoResult? info;
                try
                {
                    info = await getClassInfo(assemblyName, ce.Namespace ?? string.Empty, ce.Name, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (TemplateExportHelpers.IsTolerable(ex))
                {
                    info = null;
                }

                ++idxInAsm;
                if (info is null)
                {
                    renderer.AddSkipped(ce.Namespace, ce.Name, "getClassInfo failed");
                    continue;
                }
                string fqn = renderer.AddClass(ce.Namespace, ce.Name, info);
                progress?.Invoke(assemblyName, fqn, idxInAsm, ++collected);
            }
        }

        return renderer.Render(assemblyNames.Count, ct);
    }

    /// <summary>
    /// The struct identifier of a class before collisions are resolved:
    /// <c>Namespace_Class</c>. Mirrors the debugger-symbol label convention from
    /// <see cref="SymbolExporter.BuildLabel"/> so a user can cross-reference
    /// the .h and the .dd64 / .idc / .py output.
    /// </summary>
    public static string BuildStructName(string? @namespace, string? name)
    {
        string leaf = string.IsNullOrEmpty(name) ? "Anon" : name;
        return CHeader.SanitizeIdentifier(string.IsNullOrEmpty(@namespace) ? leaf : $"{@namespace}_{leaf}");
    }

    /// <summary>Collects the classes, then writes them: a name is unique, and a by-value
    /// member's type is known, only against the whole pool.</summary>
    private sealed class Renderer
    {
        private enum State { Pending, InProgress, Done }

        private readonly int _ptr;
        private readonly List<Section> _sections = new();
        private readonly List<(string Assembly, string Fqn, GetClassInfoResult Info)> _pool = new();
        // Class key -> pool entries of that name.
        private readonly Dictionary<string, List<int>> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<GetClassInfoResult, int> _byInfo = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, TemplateExportHelpers.ClassResolver> _resolvers = new(StringComparer.Ordinal);

        private string[] _names = Array.Empty<string>();
        private State[] _state = Array.Empty<State>();
        private int[] _size = Array.Empty<int>();
        // Per value type without a reported size: the rooms the fields of it have.
        private readonly Dictionary<int, HashSet<int>> _rooms = new();

        private readonly StringBuilder _body = new(64 * 1024);
        private bool _usesMath;
        private int _methods, _fields;

        public Renderer(int ptr) => _ptr = ptr;

        public void OpenAssembly(string assembly, int classCount)
            => _sections.Add(new Section(assembly, null, classCount, new List<Row>()));

        public void AddFailedAssembly(string assembly, string error)
            => _sections.Add(new Section(assembly, error, 0, new List<Row>()));

        public void AddSkipped(string? ns, string name, string reason)
            => _sections[^1].Rows.Add(new Row(Fqn(ns, name), reason, -1));

        public string AddClass(string? ns, string name, GetClassInfoResult info)
        {
            string fqn = Fqn(ns, name);
            int entry = _pool.Count;
            // The pool's own copy: its identity stands for this entry.
            info = new GetClassInfoResult
            {
                Namespace = ns ?? string.Empty, Name = name,
                Parent = info.Parent, Fields = info.Fields, Methods = info.Methods,
                ValueSize = info.ValueSize,
            };
            _pool.Add((_sections[^1].Assembly, fqn, info));
            _byInfo[info] = entry;
            string key = Key(ns, name);
            if (!_byKey.TryGetValue(key, out List<int>? list)) _byKey[key] = list = new List<int>();
            list.Add(entry);
            _sections[^1].Rows.Add(new Row(fqn, null, entry));
            return fqn;
        }

        public (string Text, BatchStats Stats) Render(int assembliesScanned, CancellationToken ct)
        {
            _names = Il2cppHeaderNames.Assign(
                _pool.Select(p => new Il2cppHeaderNames.Entry(p.Assembly, p.Info.Namespace, p.Info.Name)).ToList());
            _state = new State[_pool.Count];
            _size  = new int[_pool.Count];
            MeasureRooms();

            int failed = 0;
            foreach (Section s in _sections)
            {
                _body.Append("// ============================================================\n");
                _body.Append("// Assembly: ").Append(CHeader.CommentText(s.Assembly));
                if (s.Error is null)
                    _body.Append("  (").Append(s.ClassCount.ToString(CultureInfo.InvariantCulture)).Append(" classes)");
                _body.Append('\n');
                if (s.Error is not null)
                    _body.Append("// ERROR: ").Append(CHeader.CommentText(s.Error)).Append('\n');
                _body.Append("// ============================================================\n\n");

                foreach (Row row in s.Rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (row.Skipped is not null)
                    {
                        _body.Append("// SKIPPED ").Append(CHeader.CommentText(row.Fqn))
                             .Append(" — ").Append(CHeader.CommentText(row.Skipped)).Append("\n\n");
                        ++failed;
                    }
                    else if (_state[row.Entry] == State.Done)
                    {
                        _body.Append("// ").Append(_names[row.Entry])
                             .Append(" is defined above, before its first use by value. Class: ")
                             .Append(CHeader.CommentText(row.Fqn)).Append("\n\n");
                    }
                    else
                    {
                        Emit(row.Entry, s.Assembly, ct);
                    }
                }
            }

            var text = new StringBuilder(_body.Length + 4096);
            WriteFileHeader(text);
            if (_usesMath) CHeader.EmitUnityMathDefinitions(text);
            text.Append(_body);
            return (text.ToString(),
                    new BatchStats(assembliesScanned, _pool.Count, failed, _methods, _fields));
        }

        // What the holders of a value type say about its size: the field's reported size, else
        // the room it has.
        private void MeasureRooms()
        {
            foreach ((string assembly, _, GetClassInfoResult info) in _pool)
            {
                if (info.Fields is not { Count: > 0 } all) continue;
                List<FieldEntry> fields = all.Where(f => !f.Static && f.Offset >= 0).OrderBy(f => f.Offset).ToList();
                for (int i = 0; i < fields.Count; ++i)
                {
                    FieldEntry f = fields[i];
                    if (string.IsNullOrEmpty(f.Type) || Find(assembly, string.Empty, f.Type) is not { } type
                        || type.ValueSize is > 0 || !TemplateExportHelpers.IsValueTypeClass(type)) continue;
                    if (f.ValueSize is > 0) { type.ValueSize = f.ValueSize; continue; }
                    int j = i + 1;
                    while (j < fields.Count && fields[j].Offset == f.Offset) ++j;
                    if (j == fields.Count) continue;
                    int entry = _byInfo[type];
                    if (!_rooms.TryGetValue(entry, out HashSet<int>? rooms)) _rooms[entry] = rooms = new HashSet<int>();
                    rooms.Add(fields[j].Offset - f.Offset);
                }
            }
        }

        // Write entry's definition, its by-value members' definitions first.
        private void Emit(int entry, string sectionAssembly, CancellationToken ct)
        {
            (string assembly, string fqn, GetClassInfoResult info) = _pool[entry];
            _state[entry] = State.InProgress;

            bool isEnum  = TemplateExportHelpers.IsEnumClass(info);
            bool isValue = !isEnum && TemplateExportHelpers.IsValueTypeClass(info);
            // An enum is its underlying type, which needs no offset.
            bool unplaced = !isEnum && TemplateExportHelpers.HasNoLayout(info);
            string? declaration = null;
            CHeader.StructBody? layout = null;
            int headerAdj = 0;
            int invalid = 0;

            if (isEnum)
            {
                ManagedTypeShape underlying = UnityTypeMap.Resolve(
                    TemplateExportHelpers.ResolveEnumUnderlyingType(info), _ptr);
                declaration = $"enum class {_names[entry]} : {underlying.CHeaderType} {{}};\n";
                _size[entry] = underlying.SizeBytes;
            }
            else
            {
                if (isValue) headerAdj = TemplateExportHelpers.ComputeValueTypeHeaderAdjust(info, _ptr);
                List<FieldEntry> instance = unplaced
                    ? new List<FieldEntry>()
                    : info.Fields?.Where(f => !f.Static).ToList() ?? new List<FieldEntry>();
                List<CHeader.HeaderField> sorted = instance
                    .Where(f => f.Offset >= headerAdj)
                    .Select(f => new CHeader.HeaderField(f, f.Offset - headerAdj, fqn, info.Name ?? string.Empty, false))
                    .OrderBy(f => f.Offset).ToList();
                invalid = instance.Count - sorted.Count;

                TemplateExportHelpers.ClassResolver resolve = ResolverFor(assembly);
                // Every class is in memory, so these complete synchronously. The size of a value
                // type nobody reported is that of its members, resolved ones only: a guess would
                // push the members of every struct that holds it.
                int size = 0;
                int? limit = null;
                if (isValue && !unplaced)
                {
                    TemplateExportHelpers.InlineLayout il = TemplateExportHelpers
                        .ComputeInlineStructLayoutAsync(info, assembly, _ptr, resolve, ct).GetAwaiter().GetResult();
                    size = info.ValueSize is int vs and > 0 ? vs
                        : TemplateExportHelpers.AlignUp(il.SafeSize, il.SafeAlign);
                    limit = size;
                    // A room smaller than the members is an overlap in the holder, not a bound.
                    if (info.ValueSize is not > 0 && _rooms.TryGetValue(entry, out HashSet<int>? rooms)
                        && rooms.Where(r => r >= il.SafeSize).DefaultIfEmpty(0).Min() is > 0 and int bound)
                    {
                        size  = Math.Min(size, bound);
                        limit = bound;
                    }
                }
                CHeader.ResolvedField[] resolved = CHeader.ResolveAsync(
                    sorted, assembly, _ptr, resolve, tc => NameValueType(tc, sectionAssembly, ct), ct, limit)
                    .GetAwaiter().GetResult();
                layout = CHeader.LayOut(sorted, resolved, sections: false, minSize: size);
                _size[entry] = layout.Size;
                _usesMath |= layout.UsesUnityMath;
                _fields += layout.Members.Count;
            }

            _body.Append("// Class: ").Append(CHeader.CommentText(fqn)).Append('\n');
            if (assembly != sectionAssembly)
                _body.Append("// from ").Append(CHeader.CommentText(assembly)).Append('\n');
            if (info.Parent is { Name: { Length: > 0 } pn })
                _body.Append("// inherits ").Append(CHeader.CommentText(Fqn(info.Parent.Namespace, pn))).Append('\n');

            if (declaration is not null)
            {
                _body.Append(declaration);
            }
            else
            {
                if (headerAdj > 0)
                    _body.Append("// value type: inline layout; a boxed instance has it at +0x")
                         .Append(headerAdj.ToString("X", CultureInfo.InvariantCulture)).Append('\n');
                _body.Append("#pragma pack(push, 1)\n");
                _body.Append("struct ").Append(_names[entry]).Append(" {\n");
                if (unplaced)
                    _body.Append(CHeader.WithoutOffsets(info));
                else if (layout!.Text.Length == 0)
                    _body.Append("    // (no instance fields declared on this class)\n");
                _body.Append(layout!.Text);
                if (invalid > 0)
                    _body.Append("    // (").Append(invalid.ToString(CultureInfo.InvariantCulture))
                         .Append(" field(s) without an instance offset omitted)\n");
                _body.Append("};\n");
                _body.Append("#pragma pack(pop)\n");
            }
            WriteMethods(info);
            _body.Append('\n');
            _state[entry] = State.Done;
        }

        private void WriteMethods(GetClassInfoResult info)
        {
            List<MethodEntry> withAddr = info.Methods?
                .Where(m => !string.IsNullOrEmpty(m.Address)).ToList() ?? new List<MethodEntry>();
            if (withAddr.Count == 0) return;
            _body.Append("// Methods (AOT entry points, GameAssembly.dll absolute):\n");
            foreach (MethodEntry m in withAddr)
            {
                _body.Append("//   ");
                _body.Append(m.Static ? "[static] " : "         ");
                _body.Append(CHeader.CommentText(m.Name));
                _body.Append("    @ ").Append(CHeader.CommentText(m.Address));
                _body.Append("    token=0x").Append(m.Token.ToString("X8", CultureInfo.InvariantCulture));
                _body.Append('\n');
                ++_methods;
            }
        }

        // The definition a by-value member is declared with, written now when it is
        // still pending. Null for a type that is being written: it cannot hold itself.
        private (string Name, int Size)? NameValueType(
            TemplateExportHelpers.TypeClass tc, string sectionAssembly, CancellationToken ct)
        {
            if (tc.Info is null || !tc.LayoutKnown || !_byInfo.TryGetValue(tc.Info, out int entry)) return null;
            if (_state[entry] == State.InProgress) return null;
            if (_state[entry] == State.Pending) Emit(entry, sectionAssembly, ct);
            return (_names[entry], _size[entry]);
        }

        private TemplateExportHelpers.ClassResolver ResolverFor(string assembly)
        {
            if (!_resolvers.TryGetValue(assembly, out TemplateExportHelpers.ClassResolver? r))
                _resolvers[assembly] = r = (ns, name, _) => Task.FromResult(Find(assembly, ns, name));
            return r;
        }

        // A field names its type without the assembly: the referring assembly's own
        // class, else the only one of that name.
        private GetClassInfoResult? Find(string assembly, string ns, string name)
        {
            if (!_byKey.TryGetValue(Key(ns, name), out List<int>? entries)) return null;
            if (entries.Count == 1) return _pool[entries[0]].Info;
            int own = -1;
            foreach (int e in entries)
            {
                if (_pool[e].Assembly != assembly) continue;
                if (own >= 0) return null;
                own = e;
            }
            return own >= 0 ? _pool[own].Info : null;
        }

        private static string Fqn(string? ns, string name)
            => string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";

        // A nested class is "Outer/Inner" as a class and "Outer.Inner" as a field type.
        private static string Key(string? ns, string name)
            => Fqn(ns, name).Replace('/', '.').Replace('+', '.');
    }

    private static void WriteFileHeader(StringBuilder sb)
    {
        sb.Append("// auto-generated by Discrete — whole-game IL2CPP header (C++)\n");
        sb.Append("// Source: live IL2CPP process (Tools → Export il2cpp.h…)\n");
        sb.Append("// Conventions:\n");
        sb.Append("//   * Struct names are fully qualified: Namespace_Class. A name that\n");
        sb.Append("//     several classes would share gets a suffix; the `// Class:` line\n");
        sb.Append("//     above a struct is the class it stands for.\n");
        sb.Append("//   * Each struct declares ONLY its own instance fields, padded to\n");
        sb.Append("//     their offsets. Inheritance is not flattened — follow the\n");
        sb.Append("//     `// inherits <Parent>` banner to walk the chain.\n");
        sb.Append("//   * A value type is its inline (unboxed) layout.\n");
        sb.Append("//   * Static / literal fields are omitted from the struct body.\n");
        sb.Append("//   * A generic definition (`Pool_1`) has no layout in IL2CPP: its fields\n");
        sb.Append("//     are listed in a comment.\n");
        sb.Append("//   * Method AOT addresses (IL2CPP only) trail each struct.\n\n");
        sb.Append("#pragma once\n");
        sb.Append("#include <cstdint>\n\n");
    }
}

/// <summary>
/// Unique C++ type names for a pool of classes. <see cref="Il2cppHeaderBatchExporter.BuildStructName"/>
/// maps many classes to one identifier: the same class in two assemblies, <c>A.B</c> + <c>C</c>
/// and <c>A</c> + <c>B_C</c>, names an obfuscator built from characters an identifier cannot hold.
/// A name depends on the set of classes and never on their order.
/// </summary>
internal static class Il2cppHeaderNames
{
    public readonly record struct Entry(string Assembly, string? Namespace, string? Name);

    /// <summary>The name of each entry, in order.</summary>
    public static string[] Assign(IReadOnlyList<Entry> entries)
    {
        var names  = new string[entries.Count];
        var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Count; ++i)
        {
            string plain = Il2cppHeaderBatchExporter.BuildStructName(entries[i].Namespace, entries[i].Name);
            if (!groups.TryGetValue(plain, out List<int>? g)) groups[plain] = g = new List<int>();
            g.Add(i);
        }

        // A plain name belongs to its own group: no suffixed name may take one.
        var taken = new HashSet<string>(groups.Keys, StringComparer.Ordinal);
        foreach (string plain in groups.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            List<int> group = groups[plain];
            bool reserved = CHeader.IsReservedTypeName(plain);
            if (group.Count == 1 && !reserved)
            {
                names[group[0]] = plain;
                continue;
            }

            // The one class whose name needed no replacing keeps the plain name.
            List<int> clean = group.Where(i => IsClean(entries[i], plain)).ToList();
            int keeper = clean.Count == 1 && !reserved ? clean[0] : -1;
            bool oneAssembly = group.All(i => entries[i].Assembly == entries[group[0]].Assembly);
            foreach (int i in group.OrderBy(i => entries[i].Assembly, StringComparer.Ordinal)
                                   .ThenBy(i => entries[i].Namespace ?? string.Empty, StringComparer.Ordinal)
                                   .ThenBy(i => entries[i].Name ?? string.Empty, StringComparer.Ordinal))
            {
                if (i == keeper) { names[i] = plain; continue; }
                string stem = oneAssembly ? plain : $"{plain}__{CHeader.SanitizeIdentifier(entries[i].Assembly)}";
                string candidate = oneAssembly ? stem + "_" : stem;
                for (int n = 2; CHeader.IsReservedTypeName(candidate) || !taken.Add(candidate); ++n)
                    candidate = $"{stem}_{n.ToString(CultureInfo.InvariantCulture)}";
                names[i] = candidate;
            }
        }
        return names;
    }

    // Only the separators were replaced: dots of the namespace, '/' of a nested class.
    private static bool IsClean(Entry e, string plain)
    {
        string leaf = (e.Name ?? string.Empty).Replace('/', '_');
        string ns   = (e.Namespace ?? string.Empty).Replace('.', '_');
        return (ns.Length == 0 ? leaf : $"{ns}_{leaf}") == plain;
    }
}
