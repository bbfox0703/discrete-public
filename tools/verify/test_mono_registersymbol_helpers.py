#!/usr/bin/env python3
"""Live Lua harness test for scripts/mono_registersymbol_helpers.lua.

Executes the actual Lua script under a mocked Cheat Engine `mono_*` environment
on Cheat Engine's own Lua 5.3 VM (ce_lua53_host.py) to verify:
  1. Mono shorthand primitive aliases (`int`, `single`, `string`, `bool`, ...)
     match CLR `System.*` names in both `mono_method_get_parameters` and
     `mono_method_getSignature` fallback paths.
  2. Exact parameter order (`(Int32, String)` vs `(String, Int32)`) and exact
     parameter count (`(Int32)` vs `(Int32, Int32)`).
  3. Suffix sensitivity (`System.Int32` does NOT match `System.Int32[]` or
     `int[]` or `int&`; `System.Int32[]` matches `int[]`; `System.Int32&`
     matches `int&`).
  4. Namespace tail-match (`FindObjectsInactive` <-> `UnityEngine.FindObjectsInactive`)
     without `Int32` matching `UInt32`.
  5. Fallback to positional `mono_method_getSignature` when
     `mono_method_get_parameters` throws or returns nil typenames.
  6. Multi-dimensional arrays & generic commas in signatures
     (`Dictionary<string,int>,int[,]`).
  7. Ambiguity rejection (`eprint`, `_G.DISCRETE_HAD_ERROR = true`, returns
     `false`, does NOT register any symbol) in BOTH `discrete_mono_registerSymbolEx`
     and `discrete_mono_registerSymbolBySignatureMatch`.
  8. Generic instantiations and nested types match across Mono's two renderings
     (`List<System.Int32>` <-> `List`1<int>`, `Outer.Inner` <-> `Outer/Inner`).
  9. Open generic siblings and candidates without an address never make a match
     ambiguous and are never handed to `mono_compile_method`.
 10. Every symbol is registered with donotsave, so a saved table keeps no address.
 11. A collector that did not connect is reported, by both register layers.
 12. A re-load replaces this file's own public functions, never a user's.
 13. The public `mono_registerSymbolEx` finds a method with parameters when the
     parameter records carry no typename, as CE's own do.
 14. A compile request that failed (nil) or found no code (0) is an error: false, a
     message and no symbol, from every register function.
"""

from __future__ import annotations

import subprocess
import sys
import tempfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
import ce_lua53_host  # noqa: E402

HELPER_LUA = REPO_ROOT / "scripts" / "mono_registersymbol_helpers.lua"

LUA_HARNESS = r'''
local helperPath = arg[1]
assert(helperPath, "missing helper path")

-- Mock CE globals
local registered = {}
local errors = {}

local _origPrint = print
_G.print = function(msg)
  errors[#errors + 1] = tostring(msg)
end
_G.getOpenedProcessID = function() return 1234 end
_G.monopipe = {}
_G.LaunchMonoDataCollector = function() return true end
local savedSymbols = 0
_G.registerSymbol = function(name, addr, donotsave)
  registered[name] = addr
  if donotsave ~= true then savedSymbols = savedSymbols + 1 end
end

local currentMethods = {}
local currentParams = {}
local currentSigs = {}
local currentAddrs = {}

_G.mono_findClass = function(ns, cls) return 1 end
_G.mono_class_enumMethods = function(cls) return currentMethods end
_G.mono_method_get_parameters = function(m)
  local p = currentParams[m]
  if type(p) == "function" then return p() end
  return p
end
_G.mono_method_getSignature = function(m)
  local s = currentSigs[m]
  if type(s) == "function" then return s() end
  return s
end
local compiled = {}
_G.mono_compile_method = function(m)
  compiled[m] = true
  local a = currentAddrs[m]
  if type(a) == "function" then return a() end
  return a or 0
end
local currentFull = {}
_G.mono_method_getFullName = function(m) return currentFull[m] or "" end

-- Load the real helper script
dofile(helperPath)

local function reset(spec)
  registered = {}
  errors = {}
  rawset(_G, "DISCRETE_HAD_ERROR", false)
  currentMethods = {}
  currentParams = {}
  currentSigs = {}
  currentAddrs = {}
  currentFull = {}
  compiled = {}
  for idx, item in ipairs(spec) do
    local id = idx * 10
    currentMethods[#currentMethods + 1] = { name = item.name, method = id }
    currentParams[id] = item.params
    currentSigs[id] = item.sig
    currentAddrs[id] = item.addr
    currentFull[id] = item.full
  end
end

local passed = 0
local function check(cond, msg)
  if not cond then
    _origPrint("FAIL: " .. tostring(msg))
    os.exit(1)
  end
  passed = passed + 1
end

-- 1. Swapped order + repeated count + array/byref + zero-arg (via signature fallback with nil typenames & Mono shorthands)
reset({
  { name = "Set", params = { parameters = {} }, sig = "", addr = 0x1001 },
  { name = "Set", params = { parameters = { { typename = nil } } }, sig = "int", addr = 0x1002 },
  { name = "Set", params = { parameters = { { typename = nil }, { typename = nil } } }, sig = "int,int", addr = 0x1003 },
  { name = "Set", params = { parameters = { { typename = nil }, { typename = nil } } }, sig = "int,string", addr = 0x1004 },
  { name = "Set", params = { parameters = { { typename = nil }, { typename = nil } } }, sig = "string,int", addr = 0x1005 },
  { name = "Set", params = { parameters = { { typename = nil } } }, sig = "int[]", addr = 0x1006 },
  { name = "Set", params = { parameters = { { typename = nil } } }, sig = "int&", addr = 0x1007 },
  { name = "Set", params = { parameters = { { typename = nil } } }, sig = "uint", addr = 0x1008 },
})

check(_G.discrete_mono_registerSymbolEx("sym_zero", "", "Foo", "Set", {}) == true, "zero-arg match")
check(registered["sym_zero"] == 0x1001, "zero-arg addr")

check(_G.discrete_mono_registerSymbolEx("sym_1int", "", "Foo", "Set", { "System.Int32" }) == true, "1-int match")
check(registered["sym_1int"] == 0x1002, "1-int must not hit int,int or int[] or int& or uint")

check(_G.discrete_mono_registerSymbolEx("sym_2int", "", "Foo", "Set", { "System.Int32", "System.Int32" }) == true, "2-int match")
check(registered["sym_2int"] == 0x1003, "2-int addr")

check(_G.discrete_mono_registerSymbolEx("sym_int_str", "", "Foo", "Set", { "System.Int32", "System.String" }) == true, "int,str match")
check(registered["sym_int_str"] == 0x1004, "int,str addr")

check(_G.discrete_mono_registerSymbolEx("sym_str_int", "", "Foo", "Set", { "System.String", "System.Int32" }) == true, "str,int match")
check(registered["sym_str_int"] == 0x1005, "str,int addr")

check(_G.discrete_mono_registerSymbolEx("sym_arr", "", "Foo", "Set", { "System.Int32[]" }) == true, "int[] match")
check(registered["sym_arr"] == 0x1006, "int[] addr")

check(_G.discrete_mono_registerSymbolEx("sym_ref", "", "Foo", "Set", { "System.Int32&" }) == true, "int& match")
check(registered["sym_ref"] == 0x1007, "int& addr")

check(_G.discrete_mono_registerSymbolEx("sym_uint", "", "Foo", "Set", { "System.UInt32" }) == true, "uint match")
check(registered["sym_uint"] == 0x1008, "uint addr")
check(rawget(_G, "DISCRETE_HAD_ERROR") == false, "no errors on clean matches")

-- 2. Mono shorthand primitives + namespace tail-match + generic/multi-dim commas + get_parameters throwing
reset({
  {
    name = "Apply",
    params = function() error("generic introspection fail") end,
    sig = "(single, bool, long, Dictionary<string,int>, int[,], FindObjectsInactive)",
    addr = 0x2001,
  },
})

check(_G.discrete_mono_registerSymbolEx("sym_apply", "Game", "C", "Apply", {
  "System.Single",
  "System.Boolean",
  "System.Int64",
  "Dictionary<string,int>",
  "System.Int32[,]",
  "UnityEngine.FindObjectsInactive",
}) == true, "Mono shorthand + tail-match + throwing get_parameters fallback")
check(registered["sym_apply"] == 0x2001, "Apply addr")

-- 3. Ambiguity rejection in discrete_mono_registerSymbolBySignatureMatch
reset({
  { name = "Pair", params = nil, sig = "int,string", addr = 0x3001 },
  { name = "Pair", params = nil, sig = "string,int", addr = 0x3002 },
})

local okAmb = _G.discrete_mono_registerSymbolBySignatureMatch(
  "sym_amb", "", "Foo", "Pair", { "System.Int32", "System.String" }, {})
check(okAmb == false, "BySignatureMatch must reject ambiguous multi-overload match")
check(registered["sym_amb"] == nil, "BySignatureMatch must not register symbol on ambiguity")
check(rawget(_G, "DISCRETE_HAD_ERROR") == true, "BySignatureMatch must set DISCRETE_HAD_ERROR on ambiguity")

-- 4. BySignatureMatch must NOT match System.Int32 against System.Int32[]
reset({
  { name = "OnlyArr", params = nil, sig = "System.Int32[]", addr = 0x4001 },
})
local okArr = _G.discrete_mono_registerSymbolBySignatureMatch(
  "sym_no_arr", "", "Foo", "OnlyArr", { "System.Int32" }, {})
check(okArr == false, "BySignatureMatch must not substring-match Int32 against Int32[]")
check(registered["sym_no_arr"] == nil, "no symbol registered")

-- 5. Ambiguity rejection in discrete_mono_registerSymbolEx (identical duplicate overloads)
reset({
  { name = "Dup", params = { parameters = { { typename = "System.Int32" } } }, sig = "int", addr = 0x5001 },
  { name = "Dup", params = { parameters = { { typename = "int" } } }, sig = "int", addr = 0x5002 },
})
local okDup = _G.discrete_mono_registerSymbolEx("sym_dup", "", "Foo", "Dup", { "System.Int32" })
check(okDup == false, "registerSymbolEx must reject ambiguous duplicate matches")
check(registered["sym_dup"] == nil, "registerSymbolEx must not register on ambiguity")
check(rawget(_G, "DISCRETE_HAD_ERROR") == true, "registerSymbolEx must set DISCRETE_HAD_ERROR on ambiguity")

-- 6. Typename path exact order (when typenames are populated, no signature needed)
reset({
  { name = "Ord", params = { parameters = { { typename = "System.Int32" }, { typename = "System.String" } } }, sig = nil, addr = 0x6001 },
  { name = "Ord", params = { parameters = { { typename = "System.String" }, { typename = "System.Int32" } } }, sig = nil, addr = 0x6002 },
})
check(_G.discrete_mono_registerSymbolEx("sym_ord2", "", "Foo", "Ord", { "System.String", "System.Int32" }) == true, "typename order")
check(registered["sym_ord2"] == 0x6002, "typename order addr")

-- 7. Generic instantiations: the UI sends mono_type_get_name text, CE renders mono_signature_get_desc text
reset({
  { name = "Add", params = { parameters = { {} } }, sig = "System.Collections.Generic.List`1<int>", addr = 0x7001 },
  { name = "Add", params = { parameters = { {} } }, sig = "System.Collections.Generic.List`1<uint>", addr = 0x7002 },
  { name = "Add", params = { parameters = { {} } }, sig = "System.Collections.Generic.List`1<int>[]", addr = 0x7003 },
  { name = "Add", params = { parameters = { {} } }, sig = "System.Collections.Generic.HashSet`1<int>", addr = 0x7004 },
  { name = "Add", params = { parameters = { {} } },
    sig = "System.Collections.Generic.Dictionary`2<string, System.Collections.Generic.List`1<Game.Outer/Inner>>", addr = 0x7005 },
  { name = "Add", params = { parameters = { {} } }, sig = "Game.Outer/Inner&", addr = 0x7006 },
})
local function ex(sym, types)
  return _G.discrete_mono_registerSymbolEx(sym, "", "Foo", "Add", types)
end
check(ex("g_int", { "System.Collections.Generic.List<System.Int32>" }) == true, "List<Int32> matches List`1<int>")
check(registered["g_int"] == 0x7001, "List<int> addr")
check(ex("g_il", { "System.Collections.Generic.List`1<System.UInt32>" }) == true, "IL-form arity matches too")
check(registered["g_il"] == 0x7002, "List<uint> is not List<int>")
check(ex("g_arr", { "System.Collections.Generic.List<System.Int32>[]" }) == true, "List<int>[]")
check(registered["g_arr"] == 0x7003, "List<int>[] addr")
check(ex("g_set", { "System.Collections.Generic.HashSet<System.Int32>" }) == true, "HashSet<int>")
check(registered["g_set"] == 0x7004, "HashSet<int> addr")
check(ex("g_dict", { "System.Collections.Generic.Dictionary<System.String,System.Collections.Generic.List<Game.Outer.Inner>>" }) == true,
      "nested generic arguments")
check(registered["g_dict"] == 0x7005, "Dictionary addr")
check(ex("g_nested", { "Game.Outer.Inner&" }) == true, "nested type, byref")
check(registered["g_nested"] == 0x7006, "nested type addr")
check(rawget(_G, "DISCRETE_HAD_ERROR") == false, "no errors on generic matches")
check(ex("g_none", { "System.Collections.Generic.List<System.Int64>" }) == false, "List<long> matches nothing")
check(registered["g_none"] == nil, "and registers nothing")

-- 8. Load(string) + Load<T>(string): the generic definition is no candidate and is never compiled
local loadPair = {
  { name = "Load", params = nil, sig = "string", addr = 0x8001, full = "UnityEngine.Resources:Load (string)" },
  { name = "Load", params = nil, sig = "string", addr = 0x8002, full = "UnityEngine.Resources:Load<T> (string)" },
}
reset(loadPair)
check(_G.discrete_mono_registerSymbolEx("s_load", "UnityEngine", "Resources", "Load", { "System.String" }) == true,
      "an open generic sibling does not make Ex ambiguous")
check(registered["s_load"] == 0x8001, "the non-generic overload is registered")
check(compiled[20] == nil, "the generic definition is never compiled")
reset(loadPair)
check(_G.discrete_mono_registerSymbolBySignatureMatch("s_load2", "UnityEngine", "Resources", "Load", { "System.String" }, {}) == true,
      "nor BySignatureMatch")
check(registered["s_load2"] == 0x8001 and compiled[20] == nil, "same outcome")

-- 9. A candidate that yields no address (0, nil, or a throw) drops out
reset({
  { name = "Run", params = nil, sig = "int", addr = 0 },
  { name = "Run", params = nil, sig = "int", addr = 0x9001 },
  { name = "Run", params = nil, sig = "int", addr = function() error("pipe gone") end },
  { name = "Run", params = nil, sig = "int", addr = 0x9001 },
})
check(_G.discrete_mono_registerSymbolEx("s_run", "", "Foo", "Run", { "System.Int32" }) == true, "one distinct address")
check(registered["s_run"] == 0x9001, "its address")

-- 10. Only generic definitions match, or nothing compiles: refuse with an error
reset({ { name = "Gen", params = nil, sig = "int", addr = 0xA001, full = "Foo:Gen<T> (int)" } })
check(_G.discrete_mono_registerSymbolEx("s_gen", "", "Foo", "Gen", { "System.Int32" }) == false, "only generic")
check(registered["s_gen"] == nil and rawget(_G, "DISCRETE_HAD_ERROR") == true, "refused with an error")
reset({ { name = "Abs", params = nil, sig = "int", addr = 0 } })
check(_G.discrete_mono_registerSymbolEx("s_abs", "", "Foo", "Abs", { "System.Int32" }) == false, "abstract")
check(registered["s_abs"] == nil and rawget(_G, "DISCRETE_HAD_ERROR") == true, "refused with an error")

-- 11. A compiler-generated name that starts with '<' is not an argument list
reset({ { name = "Cg", params = nil, sig = "Foo/<Bar>d__1", addr = 0xB001 } })
check(_G.discrete_mono_registerSymbolEx("s_cg", "", "Foo", "Cg", { "Foo.<Bar>d__1" }) == true, "compiler-generated name")

-- 12. The public helpers register with donotsave too
reset({ { name = "Pub", params = { parameters = { { typename = "System.Int32" } } }, sig = "int", addr = 0xC001 } })
_G.mono_findMethod = function() return 10 end
check(_G.mono_registerSymbol("p1", "", "Foo", "Pub") == true, "mono_registerSymbol")
check(_G.mono_registerSymbolEx("p2", "", "Foo", "Pub", { "System.Int32" }) == true, "mono_registerSymbolEx")
check(_G.mono_registerSymbolBySignatureMatch("p3", "", "Foo", "Pub", { "int" }) == true, "mono_...BySignatureMatch")
check(_G.discrete_mono_registerSymbol("p4", "", "Foo", "Pub") == true, "discrete_mono_registerSymbol")
check(savedSymbols == 0, "no symbol is saved with the table, got " .. savedSymbols)

-- 13. The collector does not come up: both layers say so and stay unattached
for _, call in ipairs({
  function() return _G.discrete_mono_registerSymbolEx("s", "", "Foo", "Pub", { "System.Int32" }) end,
  function() return _G.mono_registerSymbolEx("s", "", "Foo", "Pub", { "System.Int32" }) end,
}) do
  reset({ { name = "Pub", params = { parameters = { { typename = "System.Int32" } } }, sig = "int", addr = 0xD001 } })
  _G.monopipe, _G.lastMonoPID = nil, nil
  _G.LaunchMonoDataCollector = function() return nil, "No mono library loaded yet" end
  check(call() == false, "no collector: refused")
  check(rawget(_G, "DISCRETE_HAD_ERROR") == true, "no collector: flagged")
  check(table.concat(errors, "\n"):find("No mono library loaded yet", 1, true) ~= nil, "no collector: CE's reason")
  check(_G.lastMonoPID ~= 1234, "no collector: not remembered as attached")
  _G.LaunchMonoDataCollector = function() return nil end
  errors = {}
  check(call() == false and #errors > 0, "no collector, no reason: still a message")
  _G.LaunchMonoDataCollector = function() error("boom") end
  errors = {}
  check(call() == false and table.concat(errors):find("boom", 1, true) ~= nil, "a throwing collector")
  _G.LaunchMonoDataCollector = function() _G.monopipe = {}; return true end
  check(call() == true, "it comes up on the next try")
end

-- 14. Re-loading the file
local oldEx, oldPublic = _G.discrete_mono_registerSymbolEx, _G.mono_registerSymbolEx
local theirs = function() return "theirs" end
_G.mono_registerSymbol = theirs
dofile(helperPath)
check(_G.discrete_mono_registerSymbolEx ~= oldEx, "the private function is replaced")
check(_G.mono_registerSymbolEx ~= oldPublic, "so is the public one this file defined")
check(_G.mono_registerSymbol == theirs, "a user's own function stays")

-- 15. The public Ex on parameter records shaped like CE's: name, monotype and type, no typename
local function ceParam(name) return { name = name, monotype = 0x7FF0, type = 8 } end
reset({
  { name = "TakeDamage", params = { parameters = {} }, sig = "", addr = 0xF001 },
  { name = "TakeDamage", params = { parameters = { ceParam("n") } }, sig = "uint", addr = 0xF002 },
  { name = "TakeDamage", params = { parameters = { ceParam("n") } }, sig = "int", addr = 0xF003 },
  { name = "TakeDamage", params = { parameters = { ceParam("n"), ceParam("by") } }, sig = "int,string", addr = 0xF004 },
})
check(_G.mono_registerSymbolEx("e1", "Game", "Player", "TakeDamage", { "System.Int32" }) == true,
      "the public Ex matches a one-parameter method")
check(registered["e1"] == 0xF003, "the int overload's address")
check(_G.mono_registerSymbolEx("e2", "Game", "Player", "TakeDamage", { "System.Int32", "System.String" }) == true,
      "the public Ex matches a two-parameter method")
check(registered["e2"] == 0xF004, "the int,string overload's address")
check(_G.mono_registerSymbolEx("e0", "Game", "Player", "TakeDamage", {}) == true, "and a parameterless one")
check(registered["e0"] == 0xF001, "the parameterless overload's address")
check(rawget(_G, "DISCRETE_HAD_ERROR") == false, "no errors on the public matches")
check(_G.mono_registerSymbolEx("e3", "Game", "Player", "TakeDamage", { "System.String" }) == false, "no such overload")
check(registered["e3"] == nil and rawget(_G, "DISCRETE_HAD_ERROR") == true, "refused with an error")

-- 16. mono_compile_method answers nil when its request failed, 0 when there is no code
_G.mono_registerSymbol = nil
dofile(helperPath)
for label, addr in pairs({ ["nil"] = function() return nil end, ["0"] = 0 }) do
  for name, sig in pairs({
    mono_registerSymbol = false,
    mono_registerSymbolBySignatureMatch = { "int" },
    discrete_mono_registerSymbol = false,
    mono_registerSymbolEx = { "System.Int32" },
    discrete_mono_registerSymbolBySignatureMatch = { "System.Int32" },
  }) do
    reset({ { name = "Pub", params = nil, sig = "int", addr = addr } })
    local calls = 0
    local register = _G.registerSymbol
    _G.registerSymbol = function() calls = calls + 1 end
    local ran, res = pcall(_G[name], "n", "", "Foo", "Pub", sig or nil)
    _G.registerSymbol = register
    check(ran and res == false, name .. ", address " .. label .. ": returns false, got " .. tostring(res))
    check(calls == 0, name .. ", address " .. label .. ": registers nothing")
    check(rawget(_G, "DISCRETE_HAD_ERROR") == true and table.concat(errors, "\n"):find("compile", 1, true) ~= nil,
          name .. ", address " .. label .. ": says what failed")
  end
end

_origPrint(string.format("OK: %d Lua checks passed", passed))
'''


def main() -> int:
    lua_bin = ce_lua53_host.ready_host()
    if lua_bin is None:
        print("SKIP: no Cheat Engine install found, so there is no Lua 5.3 VM to run on", file=sys.stderr)
        return 2

    with tempfile.NamedTemporaryFile(
        mode="w", suffix=".lua", encoding="utf-8", delete=False
    ) as tf:
        tf.write(LUA_HARNESS)
        harness_path = Path(tf.name)

    try:
        proc = subprocess.run(
            [str(lua_bin), str(harness_path), str(HELPER_LUA)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
        )
        if proc.stdout:
            print(proc.stdout.strip())
        if proc.stderr:
            print(proc.stderr.strip(), file=sys.stderr)
        return proc.returncode
    finally:
        harness_path.unlink(missing_ok=True)


if __name__ == "__main__":
    raise SystemExit(main())
