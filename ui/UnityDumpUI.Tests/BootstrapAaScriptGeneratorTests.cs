// BootstrapAaScriptGeneratorTests.cs — the bridge bootstrap AA script.
//
// Pin the structural contract of the generated AA script. Tests the
// production overload (hooked to BridgeLuaResources.LoadOrder) +
// the internal test-only overload (custom file lists).
//
// What the script does when it runs is tested on CE's own Lua VM, in
// CeLuaVmTests. Here we only pin its shape.

using System;
using System.Linq;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Core.Services.Export;
using Xunit;

namespace UnityDumpUI.Tests;

public class BootstrapAaScriptGeneratorTests
{
    [Fact]
    public void Build_HasEnableAndDisableBlocks()
    {
        string script = BootstrapAaScriptGenerator.Build();

        Assert.Contains("[ENABLE]", script);
        Assert.Contains("[DISABLE]", script);
        // ENABLE must come before DISABLE — CE parses sequentially.
        Assert.True(script.IndexOf("[ENABLE]", StringComparison.Ordinal)
                  < script.IndexOf("[DISABLE]", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_FlagHoldsTheVerifiedProcess_AndIsClearedInBothBlocks()
    {
        string script = BootstrapAaScriptGenerator.Build();
        Assert.Contains("_G.discrete_bridgeLoaded = outcome.pid", script);
        Assert.DoesNotContain("_G.discrete_bridgeLoaded = true", script);
        Assert.DoesNotContain("already loaded", script);
        Assert.Equal(2, CountOccurrences(script, "_G.discrete_bridgeLoaded = nil"));
    }

    [Fact]
    public void Build_UsesNoSharedModuleName()
    {
        // `utils` in package.preload / package.loaded belongs to whoever took it first.
        string script = BootstrapAaScriptGenerator.Build();
        Assert.DoesNotContain("package.", script);
        Assert.DoesNotContain("require", script);
    }

    [Fact]
    public void Build_UsesFindTableFileAndStreamCopyFrom()
    {
        // CE's documented pattern for reading a TableFile back out is
        // findTableFile + Stream.copyFrom(createStringStream) +
        // Stream.DataString. Direct findTableFile():getStream():read()
        // works on some CE builds but not others — the copyFrom dance
        // is the portable form.
        string script = BootstrapAaScriptGenerator.Build();
        Assert.Contains("findTableFile",        script);
        Assert.Contains("createStringStream",   script);
        Assert.Contains("ss.copyFrom",          script);
        Assert.Contains("ss.DataString",        script);
        Assert.Contains("ss.destroy",           script);
    }

    [Fact]
    public void Build_FileListMatchesBridgeLuaResourcesCoreFiles()
    {
        // The production bootstrap loads ONLY the core (utils + unity_dump =
        // inject DLL + pipe). Action helpers are embedded + self-loaded by
        // their own generated AAs, not the bootstrap.
        string script = BootstrapAaScriptGenerator.Build();
        foreach (var name in BridgeLuaResources.CoreFiles)
            Assert.Contains($"'{name}'", script);

        int listStart = script.IndexOf("local BRIDGE_FILES = {", StringComparison.Ordinal);
        Assert.True(listStart > 0);
        int listEnd = script.IndexOf('}', listStart);
        Assert.True(listEnd > listStart);
        string listLiteral = script.Substring(listStart, listEnd - listStart);

        int luaTokens = System.Text.RegularExpressions.Regex
            .Matches(listLiteral, @"'[^']+\.lua'").Count;
        Assert.Equal(BridgeLuaResources.CoreFiles.Count, luaTokens);
    }

    [Fact]
    public void Build_SubstitutesEntryDescriptionInLogLines()
    {
        string script = BootstrapAaScriptGenerator.Build();
        // No stray __ENTRY_DESCRIPTION__ placeholder left behind.
        Assert.DoesNotContain("__ENTRY_DESCRIPTION__", script);
        Assert.DoesNotContain("__BRIDGE_FILES_LIST__", script);
        Assert.Contains(BootstrapAaScriptGenerator.EntryDescription, script);
    }

    [Fact]
    public void Build_RejectsMissingUtilsInList()
    {
        // unity_dump.lua cannot start without it.
        var ex = Assert.Throws<ArgumentException>(
            () => BootstrapAaScriptGenerator.Build(new[] { "unity_dump.lua" }));
        Assert.Contains("discrete_utils.lua", ex.Message);
        Assert.Throws<ArgumentException>(
            () => BootstrapAaScriptGenerator.Build(new[] { "discrete_utils.lua" }));
    }

    [Fact]
    public void Build_RejectsEmptyList()
    {
        Assert.Throws<ArgumentException>(
            () => BootstrapAaScriptGenerator.Build(Array.Empty<string>()));
    }

    [Fact]
    public void Build_TestOverload_RoundTripsCustomList()
    {
        // The test-only overload lets us verify substitution mechanics
        // without depending on the production LoadOrder shape.
        string script = BootstrapAaScriptGenerator.Build(new[] { "discrete_utils.lua", "unity_dump.lua" });

        Assert.Contains("'discrete_utils.lua'", script);
        Assert.Contains("'unity_dump.lua'", script);
        // Production-only files must NOT appear in this build.
        Assert.DoesNotContain("'unity_scene.lua'",  script);
        Assert.DoesNotContain("'unity_invoke.lua'", script);
    }

    [Fact]
    public void EntryDescription_IsStable()
    {
        // Description is what AOBMaker's CreateAAScript will use as the
        // memory-record description. Keep it stable so future
        // duplicate-detection (when AOBMaker gains it) keys correctly
        // and so users can recognise the entry across CT versions.
        Assert.Equal("Load Discrete Bridge", BootstrapAaScriptGenerator.EntryDescription);
    }

    [Fact]
    public void Build_Disable_CallsDiscreteShutdown_ForDormantTeardown()
    {
        // The [DISABLE] block must trigger the dormant teardown (stop pipe +
        // remove hooks) via discreteShutdown(), not just clear the flag.
        // Guarded so an old CT without the global doesn't error.
        string script = BootstrapAaScriptGenerator.Build();
        int disableIdx = script.IndexOf("[DISABLE]", StringComparison.Ordinal);
        Assert.True(disableIdx > 0);
        string disableBlock = script.Substring(disableIdx);
        Assert.Contains("discreteShutdown", disableBlock);
        Assert.Contains("_G.discrete_bridgeLoaded = nil", disableBlock);
    }

    [Fact]
    public void Build_EmitsHadErrorReset_AndCloseLuaEngineTail_InBothBlocks()
    {
        // docs/lua-logging.md: both [ENABLE] and [DISABLE] {$lua} blocks reset
        // the shared did-anything-fail flag after the syntaxcheck guard and
        // close CE's Lua Engine on a clean run. Refusals + missing
        // discreteShutdown flag the error so the window stays up.
        string script = BootstrapAaScriptGenerator.Build();

        // Reset appears in BOTH blocks (ENABLE + DISABLE each run Lua statements).
        int resetCount = CountOccurrences(script, "_G.DISCRETE_HAD_ERROR = false");
        Assert.Equal(2, resetCount);

        // Close-tail appears in BOTH blocks.
        int tailCount = CountOccurrences(script,
            "synchronize(function() local e = getLuaEngine(); if e then e.Close() end end)");
        Assert.Equal(2, tailCount);
        Assert.Contains("if _G.DISCRETE_DEBUG ~= 1 and not _G.DISCRETE_HAD_ERROR then", script);

        // Failure paths flag the error.
        Assert.Contains("_G.DISCRETE_HAD_ERROR = true", script);

        // Close-tail in [ENABLE] runs after the bridge-loaded flag is set.
        int enableTail = script.IndexOf("if e then e.Close() end", StringComparison.Ordinal);
        int flagSet    = script.IndexOf("_G.discrete_bridgeLoaded = outcome.pid", StringComparison.Ordinal);
        Assert.True(flagSet >= 0 && enableTail > flagSet);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    [Fact]
    public void Build_HasNo_AdjacentSingleQuotes_LuaSyntaxTrap()
    {
        // C#-style apostrophe doubling in an emitted Lua string, e.g.
        //   print('[Discrete]   wait for CE''s symbolhandler ...')
        // is a trap: Lua reads `''` as
        //   "close string, immediately open new string"
        // and bails with `')' expected near "s symbolhandler..."`,
        // which fails the ENTIRE script parse, so the bridge never
        // loads at all (Lua chunks are parse-then-execute).
        //
        // The bug shape is specifically `word''word` — `''` surrounded
        // by alphanumerics, as in CE''s. A bare `''` substring can
        // legitimately appear in generated scripts (empty namespace
        // arg between commas, e.g. `, '', ` from CallMethod with no
        // namespace) — those are valid empty Lua strings. The regex
        // below threads that needle.
        string script = BootstrapAaScriptGenerator.Build();
        Assert.DoesNotMatch(@"\w''\w", script);
    }

    [Fact]
    public void Build_Disable_ChecksDiscreteShutdownReturnAndFlagsHadError()
    {
        // [DISABLE] must check pcall(discreteShutdown)'s ok and return value
        // and set _G.DISCRETE_HAD_ERROR = true on failure so Lua Engine stays open.
        string script = BootstrapAaScriptGenerator.Build();
        int disableIdx = script.IndexOf("[DISABLE]", StringComparison.Ordinal);
        string disableBlock = script.Substring(disableIdx);

        Assert.Contains("ok, res = pcall(discreteShutdown)", disableBlock);
        Assert.Contains("if not ok or res == false then", disableBlock);
        Assert.Contains("discreteShutdown() failed", disableBlock);
    }
}
