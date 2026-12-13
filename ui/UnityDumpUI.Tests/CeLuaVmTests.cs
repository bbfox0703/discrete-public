// CeLuaVmTests.cs — the generated Auto Assembler scripts on Cheat Engine's own
// Lua VM.
//
// The host (out/ce_lua53/lua53ce.exe) is CE's lua53-64.dll behind a small driver,
// built by tools/verify/ce_lua53_host.py. build.cmd test builds it before the C#
// tests run; without a Cheat Engine install there is none, and these tests skip.
// They live here, not beside the Python Lua tests, because the generators are
// here: no exporter in between whose output could be stale.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using UnityDumpUI.ViewModels;
using Xunit;

namespace UnityDumpUI.Tests;

public class CeLuaVmTests
{
    /// <summary>Names an obfuscator may produce. Each has to leave the script what it is.</summary>
    private static readonly string[] HostileNames =
    {
        "Plain",
        "O'Brien \"quoted\" back\\slash\\",
        "line\nbreak\r\nand\ttab\rcr",
        "x\n[DISABLE]\n{$asm}\nhacked\n{$lua}\n[ENABLE]\n",
        "long]]bracket ]==] and ]=] trail]",
        "]]", "--[[", "]]--", "${x} %s %d %q {$lua} // ' {",
        "nul\0end 1\0" + "23",
        "漢字 é " + (char)0x2028 + (char)0x2029 + (char)0x85 + (char)0x7F,
        "<>c__DisplayClass1_0/<Run>b__0`2[[T]]",
        "') error('x') --",
    };

    private static IEnumerable<(string Name, string Script)> AllScripts()
    {
        yield return ("bootstrap", BootstrapAaScriptGenerator.Build());
        yield return ("find", CeFindScriptGenerator.Build());
        yield return ("bootstrap-all", BootstrapAaScriptGenerator.Build(BridgeLuaResources.LoadOrder));
        for (int i = 0; i < HostileNames.Length; i++)
        {
            string n = HostileNames[i];
            foreach ((string backend, string module) in new[] { ("mono", ""), ("il2cpp", "GameAssembly.dll") })
            {
                foreach (int offset in new[] { 0, 5 })
                {
                    AaScriptOverload ov = Overload(n, module, offset);
                    yield return ($"aob-{backend}-{offset}-{i}", AobAaScriptGenerator.Build(new[] { ov }));
                    yield return ($"aob-mixed-{backend}-{offset}-{i}",
                        AobAaScriptGenerator.Build(new[] { ov, Overload(n, "", 0), Overload("Other", "mono.dll", 3) }));
                }
                yield return ($"mono-register-{backend}-{i}",
                    MonoRegisterSymbolAaScriptGenerator.Build(new[] { Overload(n, module, 0), Overload(n, "", 0) }));
            }
            yield return ($"call-static-{i}", CallMethod(n, signature: null, instance: null));
            yield return ($"call-instance-{i}", CallMethod(n, signature: n, instance: "0x7FF612345678"));
            foreach (int ptr in new[] { 8, 4 })
            {
                yield return ($"address-{ptr}-{i}", AddressLookupAaScriptGenerator.Build(new AddressLookupRequest
                {
                    Instance = ptr == 8 ? "0x000002201761E3D0" : "0x1761E3D0",
                    ClassName = n, Namespace = n, Assembly = n, PointerSize = ptr,
                    Field = new AddressLookupField { Name = n, Type = "System.String", Offset = 0x10, Size = ptr },
                }).ParentScript);
            }
        }
    }

    private static AaScriptOverload Overload(string n, string module, int offset) => new()
    {
        MethodName = n, ClassName = n, Namespace = n, HumanSuffix = n,
        Signature = $"({n})", Pattern = "48 89 ?? ??", ModuleName = module,
        Address = "0x00007FF876123450", ModuleOffset = "0x1000", ReturnType = n, Assembly = n,
        DecoderBailed = offset != 0, AobIsUnique = offset != 0, AobInjectionOffset = offset,
        ParamTypes = new[] { n, "System.Int32[,]" },
    };

    private static string CallMethod(string n, string? signature, string? instance) =>
        CallMethodAaScriptGenerator.Build(n, n, n, n, signature, instance, new[]
        {
            new CallMethodArg { TypeName = "System.String", ValueText = n },
            new CallMethodArg { TypeName = "System.Single", ValueText = "-1.5E-07" },
            new CallMethodArg { TypeName = "System.Double", ValueText = "NaN" },
            new CallMethodArg { TypeName = "System.Int64", ValueText = "-9223372036854775808" },
            new CallMethodArg { TypeName = "System.UInt64", ValueText = "18446744073709551615" },
            new CallMethodArg { TypeName = "Some.Type", ValueText = n },
            new CallMethodArg { TypeName = "System.String", ValueText = "", IsNull = true },
        });

    [Fact]
    public void EveryGeneratedScript_KeepsItsShape_WhateverTheNames()
    {
        // No Lua needed: CE finds the sections and blocks by whole lines.
        foreach ((string name, string script) in AllScripts())
        {
            string[] lines = CeLines(script);
            Assert.True(lines.Count(l => IsLine(l.Trim(), "[ENABLE]")) == 1, $"{name}: one [ENABLE]\n{script}");
            Assert.True(lines.Count(l => IsLine(l.Trim(), "[DISABLE]")) == 1, $"{name}: one [DISABLE]\n{script}");
            Assert.DoesNotContain('\0', script);
            // AOBMaker carries the whole script inside [==[ ... ]==].
            Assert.DoesNotContain("]==]", script);
            foreach (bool enable in new[] { true, false })
                foreach (string line in AsmLines(script, enable))
                    Assert.True(Regex.IsMatch(line.Trim(),
                        @"^($|//|(aobscanmodule|registersymbol|unregistersymbol|alloc|dealloc)\([^()]*\)$|[A-Za-z0-9_]+:$|dq 0x[0-9A-F]+$)"),
                        $"{name}: unexpected assembler line '{line}'");
        }
    }

    [Fact]
    public void EveryGeneratedLuaBlock_CompilesOnCeLua_AndDoesNothingInASyntaxCheck()
    {
        string host = RequireHost();
        using var dir = new TempDir();
        int n = 0;
        foreach ((string name, string script) in AllScripts())
            foreach (bool enable in new[] { true, false })
                foreach (string block in LuaBlocks(script, enable))
                    dir.Write($"{n++:D4}-{name}-{(enable ? "enable" : "disable")}.lua", ChunkAsCe(block));
        Assert.True(n > 200, $"only {n} blocks were generated");
        // A syntax check runs the block too, with syntaxcheck = true, in a state
        // where every CE function is missing: touching one would raise.
        dir.Write("driver.lua", """
            local bad = 0
            for line in io.lines(arg[1]) do
              local f = assert(io.open(line, "rb")); local src = f:read("*a"); f:close()
              local chunk, why = load(src, "=block")
              local ok = chunk ~= nil
              if ok then ok, why = pcall(chunk, true, nil) end
              if not ok then bad = bad + 1; print(line .. ": " .. tostring(why) .. "\n" .. src) end
            end
            if bad > 0 then os.exit(1) end
            """);
        dir.Write("list.txt", string.Join("\n", dir.Files("*-*.lua")) + "\n");
        RunHost(host, dir.PathOf("driver.lua"), dir.PathOf("list.txt"));
    }

    [Fact]
    public async Task RegisterSymbolClipboardScript_CompilesOnCeLua()
    {
        string host = RequireHost();
        using var dir = new TempDir();
        var list = new List<string>();
        foreach (string name in HostileNames)
        {
            string? copied = null;
            var vm = new MethodOverloadsViewModel(null!, null!, name, name, name, name)
            {
                CopyToClipboardAsync = text => { copied = text; return Task.FromResult(true); },
            };
            vm.Overloads.Add(new MethodOverloadRow(new MethodOverloadEntry
            {
                Name = name, Address = "0x00007FF876123450", Signature = $"({name})", HumanSuffix = "int32", Compiled = true,
            }) { IsSelected = true });
            await vm.CopyRegisterSymbolScriptAsync();
            Assert.NotNull(copied);
            // donotsave: a table saved while ticked must not keep the address.
            Assert.Matches(@"registerSymbol\(""[A-Za-z0-9_]+"", 0x00007FF876123450, true\)", copied!);
            foreach (bool enable in new[] { true, false })
                foreach (string block in LuaBlocks(copied!, enable))
                {
                    string file = $"b{list.Count}.lua";
                    dir.Write(file, ChunkAsCe(block));
                    list.Add(dir.PathOf(file));
                }
        }
        dir.Write("driver.lua", "for i = 1, #arg do assert(loadfile(arg[i])) end");
        RunHost(host, new[] { dir.PathOf("driver.lua") }.Concat(list).ToArray());
    }

    [Fact]
    public void CallMethodBlock_PassesEveryNameThroughUnchanged()
    {
        string host = RequireHost();
        using var dir = new TempDir();
        var lua = new StringBuilder("""
            local function unhex(h) return (h:gsub("..", function(b) return string.char(tonumber(b, 16)) end)) end
            discrete_bridgeLoaded = 7
            function getOpenedProcessID() return 7 end
            function findTableFile() return nil end
            for _, n in ipairs({ "argInt64", "argUInt64", "argFloat", "argDouble", "argAddress", "argString" }) do
              _G[n] = function(v) return v end
            end
            function argNull() return nil end
            function prettyPrint() end
            local got
            function callUnityMethod(asm, ns, cls, method, args, opts) got = { asm, ns, cls, method, args[1], opts.signatureMatch } end
            local function check(file, want)
              assert(loadfile(file))(false)
              for i = 1, 6 do assert(got[i] == want, file .. " #" .. i) end
            end

            """);
        for (int i = 0; i < HostileNames.Length; i++)
        {
            string block = Assert.Single(LuaBlocks(CallMethod(HostileNames[i], HostileNames[i], "0x10"), enable: true));
            dir.Write($"c{i}.lua", ChunkAsCe(block));
            lua.Append("check([==[").Append(dir.PathOf($"c{i}.lua")).Append("]==], unhex('")
               .Append(Convert.ToHexString(Encoding.UTF8.GetBytes(HostileNames[i]))).Append("'))\n");
        }
        dir.Write("driver.lua", lua.ToString());
        RunHost(host, dir.PathOf("driver.lua"));
    }

    [Fact]
    public void BridgeEntryAndDependentRows_BehaveOnCeLua()
    {
        string host = RequireHost();
        string repo = RepoRoot();
        using var dir = new TempDir();
        string bootstrap = BootstrapAaScriptGenerator.Build();
        dir.Write("bootstrap.enable.lua", Assert.Single(LuaBlocks(bootstrap, enable: true)));
        dir.Write("bootstrap.disable.lua", Assert.Single(LuaBlocks(bootstrap, enable: false)));
        dir.Write("call.enable.lua", Assert.Single(LuaBlocks(
            CallMethodAaScriptGenerator.Build("A", "", "C", "M", null, null, Array.Empty<CallMethodArg>()), enable: true)));
        dir.Write("monojit.enable.lua", LuaBlocks(
            AobAaScriptGenerator.Build(new[] { Overload("Load", "", 0) }), enable: true).Last());
        dir.Write("register.enable.lua", Assert.Single(LuaBlocks(
            MonoRegisterSymbolAaScriptGenerator.Build(new[] { Overload("Load", "", 0) }), enable: true)));
        string output = RunHost(host, Path.Combine(repo, "tools", "verify", "lua", "bridge_entries.lua"),
                                Path.Combine(repo, "scripts"), dir.Root);
        Assert.Contains("OK:", output);
    }

    [Fact]
    public async Task EntriesInAnAddressList_ShareSymbols_AndMomentaryOnesUntick()
    {
        string host = RequireHost();
        using var dir = new TempDir();
        AaScriptOverload plain = Overload("Load", "", 0);
        AaScriptOverload second = new()
        {
            MethodName = "Save", ClassName = "Load", Namespace = "", HumanSuffix = "noargs", Signature = "()",
            Pattern = "", ModuleName = "", Address = "0x1", ModuleOffset = "",
        };
        string symbol = AobAaScriptGenerator.MakeSymbolName(plain, new HashSet<string>());
        dir.Write("symbol.txt", symbol);
        dir.Write("symbol2.txt", AobAaScriptGenerator.MakeSymbolName(second, new HashSet<string>()));
        dir.Write("mono.cea", MonoRegisterSymbolAaScriptGenerator.Build(new[] { plain }));
        dir.Write("mono_two.cea", MonoRegisterSymbolAaScriptGenerator.Build(new[] { plain, second }));
        dir.Write("jit.cea", AobAaScriptGenerator.Build(new[] { plain }));
        dir.Write("aob.cea", AobAaScriptGenerator.Build(new[] { Overload("Load", "GameAssembly.dll", 0) }));
        dir.Write("aob_offset.cea", AobAaScriptGenerator.Build(new[] { Overload("Load", "GameAssembly.dll", 5) }));
        dir.Write("call.cea", CallMethodAaScriptGenerator.Build("A", "", "C", "M", null, null, Array.Empty<CallMethodArg>()));
        string? copied = null;
        var vm = new MethodOverloadsViewModel(null!, null!, "Load", "Load", "Load", "Load")
        {
            CopyToClipboardAsync = text => { copied = text; return Task.FromResult(true); },
        };
        vm.Overloads.Add(new MethodOverloadRow(new MethodOverloadEntry
        {
            Name = "Load", Address = "0x00007FF876123450", Signature = "(Load)", HumanSuffix = "Load", Compiled = true,
        }) { IsSelected = true });
        await vm.CopyRegisterSymbolScriptAsync();
        dir.Write("clipboard.cea", copied!);
        string output = RunHost(host, Path.Combine(RepoRoot(), "tools", "verify", "lua", "address_list.lua"), dir.Root);
        Assert.Contains("OK:", output);
    }

    [Fact]
    public void FindEntry_SelectsTheFirstValueHoldingTheText_OnCeLua()
    {
        string host = RequireHost();
        using var dir = new TempDir();
        dir.Write("find.cea", CeFindScriptGenerator.Build());
        string output = RunHost(host, Path.Combine(RepoRoot(), "tools", "verify", "lua", "find_in_node.lua"),
                                dir.PathOf("find.cea"));
        Assert.Contains("OK:", output);
    }

    // ---- CE's view of an AA script -----------------------------------------

    private static string[] CeLines(string script) =>
        script.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static bool IsLine(string line, string what) =>
        string.Equals(line, what, StringComparison.OrdinalIgnoreCase);

    /// <summary>The lines CE runs for one direction: that section plus anything outside both.</summary>
    private static List<string> Section(string script, bool enable)
    {
        bool inEnable = false, inDisable = false;
        var lines = new List<string>();
        foreach (string line in CeLines(script))
        {
            if (IsLine(line.Trim(), "[ENABLE]")) { inEnable = true; inDisable = false; continue; }
            if (IsLine(line.Trim(), "[DISABLE]")) { inEnable = false; inDisable = true; continue; }
            if (inEnable ? enable : !inDisable || !enable) lines.Add(line);
        }
        return lines;
    }

    private static IEnumerable<string> LuaBlocks(string script, bool enable)
    {
        List<string>? block = null;
        foreach (string line in Section(script, enable))
        {
            if (block is null)
            {
                if (IsLine(line.TrimEnd(), "{$lua}")) block = new List<string>();
            }
            else if (IsLine(line.TrimEnd(), "{$asm}"))
            {
                yield return string.Join("\n", block);
                block = null;
            }
            else block.Add(line);
        }
        if (block is not null) yield return string.Join("\n", block);
    }

    private static IEnumerable<string> AsmLines(string script, bool enable)
    {
        bool lua = false;
        foreach (string line in Section(script, enable))
        {
            if (IsLine(line.TrimEnd(), "{$lua}")) lua = true;
            else if (IsLine(line.TrimEnd(), "{$asm}")) lua = false;
            else if (!lua) yield return line;
        }
    }

    /// <summary>CE hands the block to Lua as a C string behind this first line.</summary>
    private static string ChunkAsCe(string block)
    {
        string chunk = "local syntaxcheck,memrec=...\n" + block;
        int nul = chunk.IndexOf('\0');
        return nul < 0 ? chunk : chunk[..nul];
    }

    // ---- host ----------------------------------------------------------------

    private static string RepoRoot()
    {
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "tools", "verify", "ce_lua53_host.py"))) return d.FullName;
        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }

    private static string RequireHost()
    {
        string exe = Path.Combine(RepoRoot(), "out", "ce_lua53", "lua53ce.exe");
        Assert.SkipUnless(File.Exists(exe),
            "no CE Lua host: run tools/verify/ce_lua53_host.py --build-only (needs a Cheat Engine install)");
        return exe;
    }

    private static string RunHost(string host, params string[] args)
    {
        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // A profile that does not exist: this machine's dll-dir.txt would answer the lookups.
        psi.Environment["LOCALAPPDATA"] = Path.Combine(Path.GetTempPath(), "discrete-no-profile");
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        Task<string> err = p.StandardError.ReadToEndAsync();
        string text = p.StandardOutput.ReadToEnd() + err.Result;
        Assert.True(p.WaitForExit(60_000), "the Lua host did not exit");
        Assert.True(p.ExitCode == 0, text);
        return text;
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("discrete-lua-").FullName;
        public string PathOf(string name) => Path.Combine(Root, name).Replace('\\', '/');
        public void Write(string name, string text) =>
            File.WriteAllText(Path.Combine(Root, name), text, new UTF8Encoding(false));
        public IEnumerable<string> Files(string pattern) =>
            Directory.GetFiles(Root, pattern).OrderBy(f => f, StringComparer.Ordinal).Select(f => f.Replace('\\', '/'));
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
