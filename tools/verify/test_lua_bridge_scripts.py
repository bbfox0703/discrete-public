#!/usr/bin/env python3
"""Lua harness tests for the CE bridge scripts (utils / unity_invoke / unity_symbols).

    uv run python tools/verify/test_lua_bridge_scripts.py

Runs the real scripts on Cheat Engine's own Lua 5.3 VM (ce_lua53_host.py) under a
mocked CE API: executeCodeEx, connectToPipe, createThread, sleep, registerSymbol.
Covers:
  1. utils.callDLL reports a failed call (nil, reason) for EVERY return type,
     "void" included, and discreteShutdown therefore returns false.
  2. callMethod arguments reach the wire exactly: int64 / uint64 at their limits,
     doubles at full precision, -0.0, and NaN / Infinity as the tagged strings.
     A non-finite number anywhere else raises instead of becoming null.
  3. registerMethodSymbol counts only compiled matches when it decides whether a
     signature filter is ambiguous.
  4. The RPC wait polls at 1 ms first and backs off to 20 ms, in all three files.
  5. unity_dump reports a pipe-name conflict as an error, waits out a short one, and
     keeps quiet about it when the DLL cannot say.

Exit code: 0 passed, 2 no Cheat Engine install (skipped), anything else failed.
"""

from __future__ import annotations

import subprocess
import sys
import tempfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
import ce_lua53_host  # noqa: E402

LUA_HARNESS = r'''
local dir = arg[1]
local out = print
local passed = 0
local function check(cond, msg)
  if not cond then out("FAIL: " .. tostring(msg)); os.exit(1) end
  passed = passed + 1
end
local function eq(got, want, msg)
  check(got == want, string.format("%s: got %s, want %s", msg, tostring(got), tostring(want)))
end

-- ---------------------------------------------------------------- mocks
local printed = {}
print = function(...)
  local t = {}
  for i = 1, select("#", ...) do t[i] = tostring((select(i, ...))) end
  printed[#printed + 1] = table.concat(t, "\t")
end

local clock = 0
getTickCount = function() return clock end

local sent, reply = {}, '{"id":1,"result":{}}'
connectToPipe = function()
  local resp, pos = reply .. "\n", 0
  return {
    writeString = function(s) sent[#sent + 1] = s; return #s end,
    readByte = function()
      pos = pos + 1
      if pos > #resp then return nil end
      return resp:byte(pos)
    end,
    destroy = function() end,
  }
end

-- ---------------------------------------------------------------- 1. callDLL
local U = dofile(dir .. "/utils.lua")
package.loaded["utils"] = U

getAddress = function() return 0x1000 end
for _, ret in ipairs({ "void", "bool", "int32", "uint64" }) do
  executeCodeEx = function() return nil, "Execution timeout" end
  local ok, e = pcall(U.callDLL, "Discrete_Shutdown", ret)
  check(not ok, ret .. ": a timed-out call must raise")
  check(tostring(e):find("Execution timeout", 1, true) ~= nil, ret .. ": reason is reported")
end
executeCodeEx = function() return 0 end
local ok, r = pcall(U.callDLL, "Discrete_Shutdown", "void")
check(ok and r == nil, "a void call that ran returns nil without raising")
eq(U.callDLL("X", "bool"), false, "bool 0")
executeCodeEx = function() return 7 end
eq(U.callDLL("X", "uint32"), 7, "uint32 passthrough")

-- unity_dump.lua runs main() on load; with no process attached it only reports.
getOpenedProcessID = function() return 0 end
dofile(dir .. "/unity_dump.lua")
executeCodeEx = function() return nil, "Execution timeout" end
eq(discreteShutdown(), false, "discreteShutdown reports a timeout")
executeCodeEx = function() return 0 end
eq(discreteShutdown(), true, "discreteShutdown succeeds when the call ran")

-- ---------------------------------------------------------------- 2. arguments
dofile(dir .. "/unity_invoke.lua")

local function wire(a)
  sent = {}
  callUnityMethod("A", "N", "C", "M", { a })
  eq(#sent, 1, "one request per call")
  return sent[1]:match('"value":([^,}]+)')
end

eq(wire(argUInt64(0xFFFFFFFFFFFFFFFF)), "18446744073709551615", "uint64 max, hex literal")
eq(wire(argUInt64("18446744073709551615")), "18446744073709551615", "uint64 max, decimal string")
eq(wire(argUInt64("0xFFFFFFFFFFFFFFFE")), "18446744073709551614", "uint64, hex string")
eq(wire(argUInt64(9223372036854775808.0)), "9223372036854775808", "uint64 2^63 from a float")
eq(wire(argUInt64(0x8000000000000001)), "9223372036854775809", "uint64 2^63+1")
eq(wire(argUInt64(42)), "42", "small uint64")
eq(wire(argUInt64("007")), "7", "leading zeros")
check(not pcall(argUInt64, "18446744073709551616"), "uint64 overflow raises")
check(not pcall(argUInt64, 1.5), "a fractional uint64 raises")
check(not pcall(argUInt64, -1.0), "a negative float uint64 raises")
check(not pcall(argUInt64, nil), "a nil uint64 raises")

eq(wire(argInt64(0x8000000000000000)), "-9223372036854775808", "int64 min, hex literal")
eq(wire(argInt64("-9223372036854775808")), "-9223372036854775808", "int64 min, decimal string")
eq(wire(argInt64("9223372036854775807")), "9223372036854775807", "int64 max, decimal string")
eq(wire(argInt64(9007199254740993)), "9007199254740993", "int64 beyond 2^53")
eq(wire(argInt64(5.0)), "5", "an integral float")
check(not pcall(argInt64, "9223372036854775808"), "int64 overflow raises")
check(not pcall(argInt64, 2^63), "int64 overflow from a float raises")

eq(tonumber(wire(argDouble(3.141592653589793))), 3.141592653589793, "double keeps every digit")
eq(tonumber(wire(argDouble(0.1))), 0.1, "0.1 round-trips")
eq(tonumber(wire(argDouble(1e300))), 1e300, "1e300 round-trips")
eq(wire(argDouble(-0.0)), "-0.0", "negative zero keeps its sign")
eq(wire(argFloat(1e6)), "1000000", "an integral float stays plain")
eq(wire(argFloat(1/0)), '"Infinity"', "Infinity is a tagged string")
eq(wire(argFloat(-1/0)), '"-Infinity"', "-Infinity is a tagged string")
eq(wire(argDouble(0/0)), '"NaN"', "NaN is a tagged string")
check(not pcall(argFloat, "abc"), "a non-numeric float raises")

printed = {}
prettyPrint({ returnValue = 0xFFFFFFFFFFFFFFFF, returnType = "System.UInt64" })
check(printed[1]:find("18446744073709551615", 1, true) ~= nil, "a UInt64 result prints unsigned")

sent = {}
check(not pcall(setField, "0x10", "float", 1/0), "a non-finite field value raises")
eq(#sent, 0, "and nothing is sent")
setField("0x10", "uint64", 0xFFFFFFFFFFFFFFFF)
check(sent[1]:find('"value":18446744073709551615', 1, true) ~= nil, "setField uint64 max")
setField("0x10", "System.Double", 3.141592653589793)
check(sent[2]:find('"value":3.1415926535897931', 1, true) ~= nil, "setField double")

-- ---------------------------------------------------------------- 3. ambiguity
dofile(dir .. "/unity_symbols.lua")
local registered = {}
registerSymbol = function(n, a) registered[n] = a end
local function find(matches)
  registered, printed = {}, {}
  DISCRETE_HAD_ERROR = false
  reply = '{"id":1,"result":{"count":2,"matches":[' .. matches .. ']}}'
  return registerMethodSymbol("sym", "A", "N", "C", "Load", "(System.String)")
end

eq(find('{"signature":"(System.String)","compiled":true,"address":"0x1000"},' ..
        '{"signature":"(System.String)","compiled":false}'), true, "an uncompiled generic sibling is no candidate")
eq(registered.sym, 0x1000, "the compiled overload is registered")
eq(DISCRETE_HAD_ERROR, false, "and no error is flagged")
eq(find('{"signature":"(System.String)","compiled":false},' ..
        '{"signature":"(System.String)","compiled":true,"address":"0x2000"}'), true, "order does not matter")
eq(registered.sym, 0x2000, "the compiled one again")
eq(find('{"compiled":true,"address":"0x1000"},{"compiled":true,"address":"0x2000"}'), false,
   "two compiled addresses are ambiguous")
eq(registered.sym, nil, "nothing is registered on ambiguity")
eq(DISCRETE_HAD_ERROR, true, "ambiguity flags an error")
eq(find('{"compiled":false},{"compiled":true,"address":"0x0"}'), false, "no usable match")
eq(registered.sym, nil, "nothing is registered")

-- A transport or protocol failure is a false, not a throw: the caller cleans up.
registered, printed, DISCRETE_HAD_ERROR = {}, {}, false
local realConnect = connectToPipe
connectToPipe = function() clock = clock + 1000; return nil end
eq(registerMethodSymbol("sym", "A", "N", "C", "Load", "(System.String)"), false, "no pipe")
connectToPipe = realConnect
eq(DISCRETE_HAD_ERROR, true, "flags an error")
reply = '{"id":1,"error":{"code":-32603,"message":"boom"}}'
printed = {}
eq(registerMethodSymbol("sym", "A", "N", "C", "Load"), false, "an error envelope")
check(printed[1]:find("boom", 1, true) ~= nil, "reports its message")

-- ---------------------------------------------------------------- 4. poll back-off
-- A worker that finishes once the clock reaches `doneAt`; every sleep advances it.
local function pollWith(doneAt, call)
  local steps, worker = {}, nil
  createThread = function(fn) worker = fn; return { terminate = function() end } end
  sleep = function(ms)
    steps[#steps + 1] = ms
    clock = clock + ms
    if worker and clock >= doneAt then local w = worker; worker = nil; w() end
  end
  clock = 0
  local ok2, e2 = pcall(call)
  createThread, sleep = nil, nil
  return steps, ok2, e2
end

local calls = {
  utils   = function() assert(U.pipeRpcRaw('{"id":1}', 5000)) end,
  invoke  = function() callUnityMethod("A", "N", "C", "M", {}) end,
  symbols = function()
    reply = '{"id":1,"result":{"matches":[{"compiled":true,"address":"0x1"}]}}'
    assert(registerMethodSymbol("s", "A", "", "C", "M"), "not registered")
  end,
}
for name, call in pairs(calls) do
  reply = '{"id":1,"result":{}}'
  local steps, ok3, e3 = pollWith(3, call)
  check(ok3, name .. ": " .. tostring(e3))
  eq(#steps, 3, name .. ": a 3 ms RPC waits 3 polls")
  eq(clock, 3, name .. ": and costs 3 ms")

  reply = '{"id":1,"result":{}}'
  steps, ok3, e3 = pollWith(200, call)
  check(ok3, name .. ": " .. tostring(e3))
  eq(steps[1], 1, name .. ": starts at 1 ms")
  eq(steps[50], 1, name .. ": stays there for the fast window")
  eq(steps[51], 20, name .. ": then backs off")
  eq(steps[#steps], 20, name .. ": and stays backed off")

  steps, ok3, e3 = pollWith(math.huge, call)
  check(not ok3, name .. ": a stalled handler still times out")
end

-- ---------------------------------------------------------------- 5. pipe conflict
getOpenedProcessID = function() return 4242 end
enumModules = function()
  return { { Name = "GameAssembly.dll", Address = 0x10000 },
           { Name = "Discrete-IL2CPP.dll", Address = 0x20000 } }
end
local ADDR = { Discrete_StartPipe = 1, Discrete_GetBuildNumber = 2, Discrete_IsPipeListening = 3 }

-- `answers` lists what Discrete_IsPipeListening returns, call by call.
local startRet = 0
local function runDump(answers, hasExport, debug)
  local asked, slept, calls = 0, 0, {}
  printed, DISCRETE_HAD_ERROR, DISCRETE_DEBUG = {}, false, debug
  getAddress = function(n)
    if n == "Discrete_IsPipeListening" and not hasExport then error("unknown symbol " .. n) end
    return ADDR[n]
  end
  executeCodeEx = function(_, _, addr)
    calls[#calls + 1] = addr
    if addr == 3 then
      asked = asked + 1
      return answers[asked] or answers[#answers]
    end
    return addr == 2 and 1590 or startRet
  end
  sleep = function(ms) slept = slept + ms end
  dofile(dir .. "/unity_dump.lua")
  sleep, DISCRETE_DEBUG = nil, nil
  return table.concat(printed, "\n"), asked, slept, calls
end

local text, asked, slept, order = runDump({ 1 }, true)
eq(asked, 1, "a listening pipe is asked once")
eq(DISCRETE_HAD_ERROR, false, "and no error is flagged")
check(text:find("conflict", 1, true) == nil, "no conflict text")
eq(order[1], 1, "StartPipe runs before the question")
eq(order[#order], 3, "which is asked last")
check(runDump({ 1 }, true, 1):find("Pipe ready", 1, true) ~= nil, "a debug run says the pipe is ready")

text, asked, slept = runDump({ 0 }, true)
check(text:find("Pipe name conflict", 1, true) ~= nil, "a lasting 0 is reported without DISCRETE_DEBUG")
check(text:find("another process", 1, true) ~= nil, "and names the cause")
check(text:find("DiscreteBfx", 1, true) ~= nil, "and the pipe")
eq(DISCRETE_HAD_ERROR, true, "as an error, so the Lua Engine stays open")
check(runDump({ 0 }, true, 1):find("Pipe ready", 1, true) == nil, "and no run claims the pipe is ready")
eq(asked, 4, "after asking again a few times")
check(slept <= 300 + 1000, "for about a second at most")

startRet = 1
text = runDump({ 0 }, true)
check(text:find("conflict", 1, true) == nil, "a server that did not start is not called a conflict")
check(text:find("did not start", 1, true) ~= nil, "but is reported")
eq(DISCRETE_HAD_ERROR, true, "as an error")
startRet = 0

text, asked = runDump({ 0, 0, 1 }, true)
eq(asked, 3, "a name freed meanwhile ends the questions")
eq(DISCRETE_HAD_ERROR, false, "and is no error")

text, asked = runDump({ 0 }, false)
eq(asked, 0, "an older DLL is not asked")
eq(DISCRETE_HAD_ERROR, false, "and reports nothing new")
check(runDump({ 0 }, false, 1):find("Pipe ready", 1, true) ~= nil, "it keeps its banner")

out(string.format("OK: %d Lua checks passed", passed))
'''


def main() -> int:
    lua_bin = ce_lua53_host.ready_host()
    if lua_bin is None:
        print("SKIP: no Cheat Engine install found, so there is no Lua 5.3 VM to run on", file=sys.stderr)
        return 2

    with tempfile.NamedTemporaryFile(mode="w", suffix=".lua", encoding="utf-8", delete=False) as tf:
        tf.write(LUA_HARNESS)
        harness_path = Path(tf.name)

    try:
        proc = subprocess.run(
            [str(lua_bin), str(harness_path), (REPO_ROOT / "scripts").as_posix()],
            capture_output=True, text=True, encoding="utf-8", check=False,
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
