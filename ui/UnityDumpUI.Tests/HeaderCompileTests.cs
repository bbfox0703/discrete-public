// HeaderCompileTests.cs — the exported C++ headers over names and layouts a compiler
// would reject if they were copied through: checked structurally, and by cl.exe /Zs
// where a Visual Studio C++ toolset is installed (skipped otherwise).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class HeaderCompileTests
{
    private const string CSharp  = "Assembly-CSharp";
    private const string Plugins = "Plugins-é";

    private static FieldEntry F(string name, string type, int offset, bool isStatic = false)
        => new() { Name = name, Type = type, Offset = offset, Static = isStatic };

    private static DumpedClassRow C(string asm, string ns, string name, string parent, params FieldEntry[] fields)
        => new()
        {
            Assembly = asm, Namespace = ns, Name = name, Fields = fields.ToList(),
            Parent = new ClassRef { Namespace = "System", Name = parent },
            Methods = new List<MethodEntry> { new() { Name = "M\n}; int x;\\", Token = 1, Address = "0x00007FF600001000" } },
        };

    private static List<DumpedClassRow> NastyPool()
    {
        var rows = new List<DumpedClassRow>
        {
            // The same class in two assemblies, and classes whose flattened names meet.
            C(CSharp,  "Game", "Foo", "Object", F("a", "System.Int32", 0x10)),
            C(Plugins, "Game", "Foo", "Object", F("b", "System.Int64", 0x18)),
            C(CSharp, "A.B", "C",   "Object", F("x", "System.Int32", 0x10)),
            C(CSharp, "A",   "B/C", "Object", F("x", "System.Int32", 0x10)),
            C(CSharp, "A",   "B_C", "Object", F("x", "System.Int32", 0x10)),
            C(CSharp, "",    "A_B_C__2", "Object"),
            C(CSharp, "N.M", "T", "Object"),
            C(CSharp, "N_M", "T", "Object"),
            C(CSharp,  "", "<Module>", "Object"),
            C(Plugins, "", "<Module>", "Object"),
            C(CSharp, "", "ᄐ", "Object", F("ᄑ", "System.Int32", 0x10), F("ᄒ", "System.Int32", 0x14)),
            C(CSharp, "", "ᄑ", "Object", F("ᄑ", "ᄐ", 0x10)),
            C(CSharp, "", "1Digit", "Object", F("2d", "System.Int32", 0x10)),
            C(CSharp, "Game", "Gen`1/<>c__DisplayClass0_0", "Object", F("<>4__this", "Game.Gen<T>", 0x10)),

            // Names the language, the C library or the header itself owns.
            C(CSharp, "", "class",   "Object", F("namespace", "System.Int32", 0x10)),
            C(CSharp, "", "Color",   "Object", F("Color", "UnityEngine.Color", 0x10), F("tint", "UnityEngine.Color", 0x20)),
            C(CSharp, "", "Vector3", "ValueType", F("x", "System.Int32", 0x10)),
            C(CSharp, "", "int32_t", "Object"),
            C(CSharp, "", "NULL",    "Object"),
            C(CSharp, "", "__int64", "Object"),
            C(CSharp, "Game", "Keywords", "Object",
                F("class", "System.Int32", 0x10), F("class_", "System.Int32", 0x14), F("default", "System.Int32", 0x18),
                F("_leave", "System.Int32", 0x1C), F("_try", "System.Int32", 0x20), F("__finally", "System.Int32", 0x24),
                F("NULL", "System.Int32", 0x28), F("INT32_MAX", "System.Int32", 0x2C), F("small", "System.Int32", 0x30),
                F("int32_t", "System.Int32", 0x34), F("uint8_t", "System.Int32", 0x38), F("size_t", "System.Int32", 0x3C),
                F("and", "System.Int32", 0x40), F("asm", "System.Int32", 0x44), F("concept", "System.Int32", 0x48),
                F("near", "System.Int32", 0x4C), F("interface", "System.Int32", 0x50), F("float", "System.Single", 0x54)),
            C(CSharp, "Game", "Names", "Object",
                F("<HP>k__BackingField", "System.Int32", 0x10), F("_HP_k__BackingField", "System.Int32", 0x14),
                F("_HP_k__BackingField", "System.Int32", 0x18), F("_pad_0000", "System.Int32", 0x1C),
                F("_pad_0024", "System.Int32", 0x20), F("late", "System.Byte", 0x30), F("Game_Names", "System.Int32", 0x34),
                F("new\nline\\", "Bad\r\nType */ int y; /*\\", 0x38), F("", "System.Int32", 0x40),
                F("s_static", "System.Int32", 0, isStatic: true), F("tls", "System.Int32", -1)),

            // By-value members: defined later, in another assembly, nested, named like a member.
            C(CSharp, "Game", "Holder", "Object",
                F("head", "System.Byte", 0x10), F("stat", "Game.Stat", 0x14), F("Game_Stat", "Game.Stat", 0x24),
                F("kind", "Game.Kind", 0x34), F("Game_Kind", "Game.Kind", 0x36), F("far", "Game.Remote", 0x38),
                F("three", "Game.Outer.Three", 0x48), F("afterThree", "System.Byte", 0x4B),
                F("tight", "Game.Stat", 0x4C), F("cut", "System.Int32", 0x50),
                F("empty", "Game.Empty", 0x54), F("loop", "Game.Loop", 0x58), F("last", "Game.Stat", 0x68)),
            C(CSharp, "Game", "Stat", "ValueType",
                F("pos", "UnityEngine.Vector3", 0x10), F("kind", "Game.Kind", 0x1C), F("flag", "System.Boolean", 0x1D)),
            C(CSharp, "Game", "Kind", "Enum", F("value__", "System.Byte", 0x10)),
            C(CSharp, "Game", "Wide", "Enum", F("value__", "System.Int64", 0x10)),
            C(CSharp, "Game", "Outer/Three", "ValueType",
                F("a", "System.Byte", 0x10), F("b", "System.Byte", 0x11), F("c", "System.Byte", 0x12)),
            C(CSharp, "Game", "Empty", "ValueType"),
            C(CSharp, "Game", "Loop", "ValueType", F("self", "Game.Loop", 0x10), F("n", "System.Int64", 0x18)),
            C(CSharp, "Game", "Union", "ValueType",
                F("i", "System.Int32", 0x10), F("f", "System.Single", 0x10), F("hi", "System.Int16", 0x12), F("z", "System.Int32", 0x14)),
            C(CSharp, "Game", "Opens`1", "ValueType", F("v", "T", 0), F("w", "T", 0)),
            C(Plugins, "Game", "Remote", "ValueType", F("l", "System.Int64", 0x10), F("b", "System.Byte", 0x18)),
            C(CSharp, "Game", "Types", "Object",
                F("str", "System.String", 0x10), F("arr", "System.Int32[]", 0x18), F("list", "System.Collections.Generic.List<Game.Foo>", 0x20),
                F("money", "System.Decimal", 0x28), F("maybe", "System.Nullable<System.Int32>", 0x38), F("ptr", "System.IntPtr", 0x40),
                F("mask", "UnityEngine.LayerMask", 0x48), F("key", "UnityEngine.KeyCode", 0x4C), F("mat", "UnityEngine.Matrix4x4", 0x50),
                F("c32", "UnityEngine.Color32", 0x90), F("tr", "UnityEngine.Transform", 0x98), F("raw", "System.Int32*", 0xA0),
                F("foo", "Game.Foo", 0xA8), F("gen", "Game.Opens<System.Int32>", 0xB0), F("end", "System.Byte", 0xB4)),
        };
        return rows;
    }

    private static string Render(List<DumpedClassRow> rows)
        => Il2cppHeaderBatchExporter.RenderFromBulk(
            new[] { CSharp, Plugins }, new DumpClassInfoResult { Rows = rows }).Text;

    private static readonly Regex s_struct = new(
        @"^struct (\w+) \{\n(.*?)^\};$", RegexOptions.Multiline | RegexOptions.Singleline);
    private static readonly Regex s_member = new(
        @"^    ([\w\*]+) (\w+)(?:\[0x([0-9A-F]+)\])?;    // \+0x([0-9A-F]+)", RegexOptions.Multiline);

    private static string Body(string header, string structName)
        => s_struct.Matches(header).Single(m => m.Groups[1].Value == structName).Groups[2].Value;

    [Fact]
    public void Il2cppHeader_TypeNamesAreUnique_AndDoNotDependOnTheOrder()
    {
        List<DumpedClassRow> rows = NastyPool();
        static Dictionary<string, int> Names(string text)
            => Regex.Matches(text, @"^(?:struct|enum class) (\w+)[ {:]", RegexOptions.Multiline)
                    .Select(m => m.Groups[1].Value)
                    .Where(n => n is not ("Vector2" or "Vector4" or "Quaternion" or "Rect" or "Bounds"))
                    .GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());

        Dictionary<string, int> names = Names(Render(rows));
        Assert.All(names, n => Assert.True(n.Value == 1, n.Key));
        Assert.Equal(rows.Count + 3, names.Count);   // + the math block's Vector3, Color, Color32

        // The one class whose name is the identifier keeps it; the rest say where they are from.
        Assert.Contains("Game_Foo__Assembly_CSharp", names.Keys);
        Assert.Contains("Game_Foo__Plugins__", names.Keys);
        Assert.Contains("A_B_C_", names.Keys);
        Assert.Contains("Color_", names.Keys);
        Assert.Contains("class_", names.Keys);
        Assert.Contains("Vector3_", names.Keys);
        Assert.Contains("Game_Holder", names.Keys);

        static IEnumerable<string> ByClass(string text)
            => Regex.Matches(text, @"^// Class: (.*)\n(?:(?://|#).*\n)*(?:struct|enum class) (\w+)", RegexOptions.Multiline)
                    .Select(m => m.Groups[1].Value + " -> " + m.Groups[2].Value)
                    .OrderBy(n => n, StringComparer.Ordinal);
        List<string> byClass = ByClass(Render(rows)).ToList();
        Assert.Equal(rows.Count, byClass.Count);
        rows.Reverse();
        Assert.Equal(byClass, ByClass(Render(rows)));
        Assert.Equal(Render(NastyPool()), Render(NastyPool()));
    }

    [Fact]
    public void Il2cppHeader_EveryMemberIsUnique_AndSitsAtItsOffset()
    {
        string text = Render(NastyPool());
        Dictionary<string, int> sizes = SizesOf(text);
        MatchCollection structs = s_struct.Matches(text);
        Assert.True(structs.Count > 25);
        foreach (Match s in structs)
        {
            int cursor = 0;
            var seen = new HashSet<string>();
            foreach (Match m in s_member.Matches(s.Groups[2].Value))
            {
                Assert.True(seen.Add(m.Groups[2].Value), $"{s.Groups[1].Value}.{m.Groups[2].Value} twice");
                Assert.Equal(cursor, int.Parse(m.Groups[4].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                int count = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : 1;
                cursor += sizes[m.Groups[1].Value] * count;
            }
        }
    }

    // sizeof of every type the header defines or spells, in definition order.
    private static Dictionary<string, int> SizesOf(string text)
    {
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["uint8_t"] = 1, ["int8_t"] = 1, ["uint16_t"] = 2, ["int16_t"] = 2, ["uint32_t"] = 4, ["int32_t"] = 4,
            ["uint64_t"] = 8, ["int64_t"] = 8, ["float"] = 4, ["double"] = 8, ["void*"] = 8,
            ["Vector2"] = 8, ["Vector3"] = 12, ["Vector4"] = 16, ["Quaternion"] = 16, ["Color"] = 16,
            ["Color32"] = 4, ["Rect"] = 16, ["Bounds"] = 24,
        };
        foreach (Match d in Regex.Matches(text,
            @"^enum class (\w+) : (\w+) \{\};$|^struct (\w+) \{\n(.*?)^\};$", RegexOptions.Multiline | RegexOptions.Singleline))
        {
            if (d.Groups[1].Success) { sizes.Add(d.Groups[1].Value, sizes[d.Groups[2].Value]); continue; }
            int size = s_member.Matches(d.Groups[4].Value).Sum(m => sizes[m.Groups[1].Value]   // defined above, or this throws
                * (m.Groups[3].Success ? int.Parse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : 1));
            sizes.Add(d.Groups[3].Value, Math.Max(size, 1));
        }
        return sizes;
    }

    [Fact]
    public void Il2cppHeader_ValueTypesAreTheirInlineLayout_HeldByValue()
    {
        string text = Render(NastyPool());
        Dictionary<string, int> sizes = SizesOf(text);
        Assert.Equal(16, sizes["Game_Stat"]);
        Assert.Equal(1, sizes["Game_Kind"]);
        Assert.Equal(8, sizes["Game_Wide"]);
        Assert.Equal(3, sizes["Game_Outer_Three"]);
        Assert.Equal(1, sizes["Game_Empty"]);
        Assert.Equal(16, sizes["Game_Remote"]);   // trailing padding included
        Assert.Contains("enum class Game_Wide : int64_t {};", text);

        string stat = Body(text, "Game_Stat");
        Assert.Contains("    Vector3 pos;    // +0x0 ", stat);
        Assert.Contains("    Game_Kind kind;    // +0xC ", stat);

        string holder = Body(text, "Game_Holder");
        Assert.Contains("    Game_Stat stat;    // +0x14 ", holder);
        Assert.DoesNotContain(" Game_Stat;", holder);   // the member of that name is renamed
        Assert.Contains("[name: Game_Stat]", holder);
        Assert.Contains("    Game_Remote far_;    // +0x38 ", holder);
        Assert.Contains("    Game_Outer_Three three;    // +0x48 ", holder);
        Assert.Contains("    uint8_t tight[0x4];    // +0x4C  Game.Stat (value type, at most 4B)", holder);
        Assert.Contains("    int32_t cut;    // +0x50 ", holder);
        Assert.Contains("is defined above, before its first use by value. Class: Game.Stat", text);

        string types = Body(text, "Game_Types");
        Assert.Contains("    void* foo;    // +0xA8  Game.Foo", types);   // a class: a pointer
        Assert.Contains("    uint8_t mat[0x40];    // +0x50 ", types);
        Assert.Contains("    uint8_t key[0x4];    // +0x4C ", types);
        Assert.Contains("#define DISCRETE_UNITY_MATH_TYPES", text);
    }

    private static FieldEntry Shaped(string name, string type, int offset, int size, string? underlying = null)
        => new()
        {
            Name = name, Type = type, Offset = offset, IsValueType = true, ValueSize = size,
            IsEnum = underlying is not null, UnderlyingType = underlying,
        };

    private static DumpedClassRow Sized(int valueSize, DumpedClassRow row)
    {
        row.ValueSize = valueSize;
        return row;
    }

    // Structs whose members or packing the pool alone does not give the size of.
    private static List<DumpedClassRow> OutsideTypes() => new()
    {
        // StructLayout(Size = 12), reported for the class itself.
        Sized(12, C(CSharp, "Game", "Alone", "ValueType", F("a", "System.Int32", 0x10))),
        // An engine enum, without and with what the runtime says about it.
        C(CSharp, "Game", "Binding", "ValueType", F("id", "System.Int32", 0x10), F("key", "UnityEngine.KeyCode", 0x14)),
        C(CSharp, "Game", "Shaped", "ValueType",
            F("id", "System.Int16", 0x10), Shaped("key", "UnityEngine.KeyCode", 0x14, 4, "System.Int32"),
            Shaped("h", "UnityEngine.Handle", 0x18, 3)),
        // Held nowhere by value, so nothing bounds it.
        C(CSharp, "Game", "Loose", "ValueType", F("id", "System.Int32", 0x10), F("key", "UnityEngine.KeyCode", 0x14)),
        // Pack = 1, known only from the room its fields have.
        C(CSharp, "Game", "Packed", "ValueType", F("a", "System.Int32", 0x10), F("b", "System.Byte", 0x14)),
        // Pack = 1, reported.
        C(CSharp, "Game", "Reported", "ValueType", F("a", "System.Int64", 0x10), F("b", "System.Byte", 0x18)),
        C(CSharp, "Game", "Holder", "Object",
            F("bind", "Game.Binding", 0x10), F("binds", "Game.Binding[]", 0x18), F("shaped", "Game.Shaped", 0x20),
            F("pack", "Game.Packed", 0x30), F("tail", "System.Byte", 0x35), F("pack2", "Game.Packed", 0x38), F("z", "System.Int32", 0x40),
            Shaped("rep", "Game.Reported", 0x44, 9), F("after", "System.Byte", 0x4D),
            Shaped("gen", "Game.Opens<System.Int32>", 0x50, 24), F("end", "System.Byte", 0x68)),
        // An explicit layout: what lies inside `whole` is not a bound on it.
        C(CSharp, "Game", "Union", "Object",
            Shaped("whole", "Game.Binding", 0x10, 8), F("inner", "System.Byte", 0x11), F("next", "System.Int32", 0x18)),
    };

    [Fact]
    public void Il2cppHeader_AGuessNeverInflatesAStruct_NorCostsAHolderItsMembers()
    {
        string text = Render(OutsideTypes());
        Dictionary<string, int> sizes = SizesOf(text);
        Assert.Equal(12, sizes["Game_Alone"]);
        Assert.Equal(8, sizes["Game_Binding"]);
        Assert.Equal(8, sizes["Game_Loose"]);
        Assert.Equal(5, sizes["Game_Packed"]);
        Assert.Equal(9, sizes["Game_Reported"]);

        Assert.Contains("    int32_t key;    // +0x4 ", Body(text, "Game_Shaped"));
        Assert.Contains("    uint8_t h[0x3];    // +0x8 ", Body(text, "Game_Shaped"));
        string holder = Body(text, "Game_Holder");
        foreach (string member in new[]
                 {
                     "    Game_Binding bind;    // +0x10 ", "    Game_Shaped shaped;    // +0x20 ",
                     "    Game_Packed pack;    // +0x30 ", "    uint8_t tail;    // +0x35 ", "    Game_Packed pack2;    // +0x38 ",
                     "    Game_Reported rep;    // +0x44 ", "    uint8_t after;    // +0x4D ", "    uint8_t gen[0x18];    // +0x50 ",
                 })
            Assert.Contains(member, holder);
        Assert.DoesNotContain("omitted", holder);
        Assert.Contains("    Game_Binding whole;    // +0x10 ", Body(text, "Game_Union"));
    }

    [Fact]
    public void Il2cppHeader_CommentsCannotEndEarlyOrSwallowTheNextLine()
    {
        string[] lines = Render(NastyPool()).Split('\n');
        Assert.DoesNotContain(lines, l => l.EndsWith('\\'));
        Assert.DoesNotContain(lines, l => l.Contains('\r'));
        Assert.DoesNotContain(lines, l => l.Length > 0 && l[^1] > 0x7F);
        Assert.Contains(lines, l => l.StartsWith("//            M\\u000A}; int x;\\u005C", StringComparison.Ordinal));
    }

    [Fact]
    public void SdkHeader_MemberNamedLikeATypeItSpells_IsRenamed()
    {
        string h = SdkHeaderExporter.Render(new GetClassInfoResult
        {
            Namespace = "Game", Name = "Tints",
            Fields = new List<FieldEntry>
            {
                F("Color", "UnityEngine.Color", 0x10), F("tint", "UnityEngine.Color", 0x20),
                F("int32_t", "System.Int32", 0x30), F("uint8_t", "System.Single", 0x34),
            },
        });
        Assert.Contains("    Color Color_Tints;    // +0x10 ", h);
        Assert.Contains("    Color tint;    // +0x20 ", h);
        Assert.DoesNotContain(" Color;", h);
        Assert.DoesNotContain(" int32_t;", h);
        Assert.DoesNotContain(" uint8_t;", h);
        Assert.Contains("offsetof(Tints, Color_Tints) == 0x10", h);
        Assert.Contains("[name: Color]", h);

        // A class named like a math type the header defines.
        string color = SdkHeaderExporter.Render(new GetClassInfoResult
        {
            Namespace = "Game", Name = "Color", Fields = new List<FieldEntry> { F("c", "UnityEngine.Color", 0x10) },
        });
        Assert.Contains("struct Color_ {", color);
        Assert.Contains("    Color c;", color);
    }

    // ---- A real compiler -------------------------------------------------

    [Fact]
    public async Task ExportedHeaders_Compile()
    {
        string? cl = FindCl();
        Assert.SkipWhen(cl is null, "no MSVC x64 toolset (VCToolsInstallDir / vswhere)");

        string dir = Path.Combine(Path.GetTempPath(), "DiscreteHeaderCompile_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await WriteAsync(dir, "il2cpp.h", Render(NastyPool()));
            await WriteAsync(dir, "il2cpp2.h", Render(OutsideTypes()));
            var sources = new List<string> { "il2cpp", "il2cpp2" };

            // Each class of the pool as a single-class header.
            int n = 0;
            foreach (DumpedClassRow row in NastyPool().Concat(OutsideTypes()))
            {
                string h = SdkHeaderExporter.Render(new GetClassInfoResult
                {
                    Namespace = row.Namespace, Name = row.Name, Parent = row.Parent, Fields = row.Fields,
                }, assemblyName: row.Assembly);
                await WriteAsync(dir, $"sdk{n}.h", h);
                sources.Add($"sdk{n++}");
            }

            foreach (string s in sources)
            {
                string header = await File.ReadAllTextAsync(Path.Combine(dir, s + ".h"), TestContext.Current.CancellationToken);
                var cpp = new StringBuilder($"#include \"{s}.h\"\n#include <cstddef>\n");
                if (s.StartsWith("il2cpp", StringComparison.Ordinal))
                {
                    foreach (Match st in s_struct.Matches(header))
                        foreach (Match m in s_member.Matches(st.Groups[2].Value))
                            cpp.Append($"static_assert(offsetof({st.Groups[1].Value}, {m.Groups[2].Value}) == 0x{m.Groups[4].Value}, \"{st.Groups[1].Value}\");\n");
                    foreach ((string type, int size) in SizesOf(header).Where(t => Regex.IsMatch(header, $@"^(struct|enum class) {Regex.Escape(t.Key)}\b", RegexOptions.Multiline)))
                        cpp.Append($"static_assert(sizeof({type}) == {size}, \"{type}\");\n");
                }
                await WriteAsync(dir, s + ".cpp", cpp.ToString());
            }

            // Without the SDK's INCLUDE, stand-ins for the two C++ headers the exports use.
            bool sdk = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INCLUDE"));
            if (!sdk)
            {
                await WriteAsync(dir, "cstdint",
                    "#pragma once\ntypedef signed char int8_t; typedef unsigned char uint8_t; typedef short int16_t;\n" +
                    "typedef unsigned short uint16_t; typedef int int32_t; typedef unsigned int uint32_t;\n" +
                    "typedef long long int64_t; typedef unsigned long long uint64_t;\n");
                await WriteAsync(dir, "cstddef", "#pragma once\n#define NULL 0\n#define offsetof(s, m) __builtin_offsetof(s, m)\n");
            }

            foreach (string extra in new[] { "/std:c++14", "/std:c++20" })
            {
                var psi = new ProcessStartInfo(cl!)
                {
                    WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (string a in new[] { "/nologo", "/Zs", "/TP", "/permissive-", "/W3", "/EHsc", extra }) psi.ArgumentList.Add(a);
                if (!sdk) { psi.ArgumentList.Add("/I"); psi.ArgumentList.Add(dir); }
                foreach (string s in sources) psi.ArgumentList.Add(s + ".cpp");
                using Process p = Process.Start(psi)!;
                Task<string> stdout = p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
                string stderr = await p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
                await p.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.True(p.ExitCode == 0, $"cl {extra}:\n{await stdout}{stderr}");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static Task WriteAsync(string dir, string name, string text)
        => File.WriteAllTextAsync(Path.Combine(dir, name), text, TestContext.Current.CancellationToken);

    private static string? FindCl()
    {
        static string? In(string? tools)
        {
            if (string.IsNullOrEmpty(tools)) return null;
            string cl = Path.Combine(tools, "bin", "Hostx64", "x64", "cl.exe");
            return File.Exists(cl) ? cl : null;
        }

        if (In(Environment.GetEnvironmentVariable("VCToolsInstallDir")) is { } active) return active;
        string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                      "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return null;
        var psi = new ProcessStartInfo(vswhere) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-latest", "-products", "*", "-prerelease", "-requires",
                                     "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string install = p.StandardOutput.ReadToEnd().Split('\n')[0].Trim();
        p.WaitForExit();
        if (install.Length == 0) return null;
        string version = Path.Combine(install, "VC", "Auxiliary", "Build", "Microsoft.VCToolsVersion.default.txt");
        return File.Exists(version)
            ? In(Path.Combine(install, "VC", "Tools", "MSVC", File.ReadAllText(version).Trim()))
            : null;
    }
}
