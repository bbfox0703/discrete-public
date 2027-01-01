#!/usr/bin/env python3
"""Lua harness tests for the CE bridge scripts (discrete_utils / unity_dump / unity_invoke /
unity_symbols / ce_table_bootstrap).

    uv run python tools/verify/test_lua_bridge_scripts.py

Runs the real scripts on Cheat Engine's own Lua 5.3 VM (ce_lua53_host.py) under a
mocked CE API: executeCodeEx, connectToPipe, createThread, sleep, registerSymbol.
Covers:
  1. utils.callDLL reports a failed call (nil, reason) for EVERY return type,
     "void" included, and discreteShutdown therefore returns false.
  2. callMethod arguments reach the wire exactly: int64 / uint64 at their limits,
     doubles at full precision, -0.0, and NaN / Infinity as the tagged strings.
     A non-finite number anywhere else raises instead of becoming null.
     The teleport helpers find the engine classes in a split and in a single engine DLL.
  3. registerMethodSymbol counts only compiled matches when it decides whether a
     signature filter is ambiguous.
  4. The RPC wait polls at 1 ms first and backs off to 20 ms, in all three files.
  5. unity_dump reports a pipe-name conflict as an error, waits out a short one, and
     keeps quiet about it when the DLL cannot say. It returns its outcome, and a
     handshake that answers for another process is a failure.
  6. JSON numbers survive a comma-decimal C locale, and cached state belongs to one
     process.
  7. A path is handed to injectDLL in the ANSI form or refused; the DLL is looked for
     where it can be trusted to belong, and every place tried is reported.
  8. What injectDLL returned is checked against the module list.
  9. ce_table_bootstrap extracts and injects nothing when the DLL is mapped, and raises
     when the bridge did not start.
 10. A request goes to the opened process's own pipe. The legacy name is used only when a
     handshake on the same connection shows that it leads to that process, and the three
     copies of the transport are one text. Without connectToPipe, io.open carries that
     handshake and the request on one connection to a real pipe.
 11. registerClassSymbols gives an overloaded name one symbol per overload on both
     backends, never the plain name, and counts what it registered.
 12. Overloads that share a suffix are numbered, in the same order whatever order the
     answer has, and the log tells them apart. A reply refused by the pipe server is
     reported with its message.

The generated AA scripts run on the same VM in CeLuaVmTests (C#).

Exit code: 0 passed, 2 no Cheat Engine install (skipped), anything else failed.
"""

from __future__ import annotations

import _winapi
import os
import subprocess
import sys
import tempfile
import threading
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
import ce_lua53_host  # noqa: E402

# ConnectNamedPipe's answer when the client came first: connected, not a failure.
ERROR_PIPE_CONNECTED = 535

HANDSHAKE_ANSWER = b'{"id":0,"result":{"backend":"IL2CPP","build":1500,"pid":77}}\n'
REQUEST_ANSWER = b'{"id":1,"result":{"matches":[{"compiled":true,"address":"0x10"}],"ok":true}}\n'

# One instance per connection the harness opens; one too few shows up as a failed send.
PIPE_INSTANCES = 4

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

-- Every name is served unless pipeServed says otherwise.
local sent, reply = {}, '{"id":1,"result":{}}'
local pipeServed = nil
connectToPipe = function(name)
  if pipeServed and not pipeServed(name) then return nil end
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
local U = dofile(dir .. "/discrete_utils.lua")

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
check(select(2, U.pipeRpcRaw('{"id":1}')):find("no process", 1, true) ~= nil, "nothing is sent without a process")
eq(#sent, 0, "at all")
getOpenedProcessID = function() return 4242 end
check(package.loaded["discrete_utils"] ~= nil and package.loaded["utils"] == nil,
      "unity_dump registers its module under its own name")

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

for name, make in pairs({ argByte = argByte, argInt8 = argInt8, argSByte = argSByte, argInt16 = argInt16,
                          argUInt16 = argUInt16, argInt32 = argInt32, argUInt32 = argUInt32 }) do
  eq(wire(make(7)), "7", name .. " of an integer")
  eq(wire(make(7.0)), "7", name .. " of an integral float")
  eq(wire(make("7")), "7", name .. " of a numeric string")
  check(not pcall(make, nil), name .. ": nil raises")
  check(not pcall(make, 1.5), name .. ": a fraction raises")
  check(not pcall(make, "abc"), name .. ": text raises")
end
eq(wire(argInt32(-7)), "-7", "a negative int32")
eq(wire(argUInt32(0xFFFFFFFF)), "4294967295", "uint32 max")
eq(wire(argBool(true)), "true", "argBool true")
eq(wire(argBool(1)), "true", "argBool 1")
eq(wire(argBool("true")), "true", "argBool 'true'")
eq(wire(argBool(false)), "false", "argBool false")
eq(wire(argBool(0)), "false", "argBool 0")
eq(wire(argBool("False")), "false", "argBool 'False'")
check(not pcall(argBool, nil), "a nil bool raises")
check(not pcall(argBool, "yes"), "an unreadable bool raises")
eq(wire(argChar("A")), "65", "argChar of a letter")
eq(wire(argChar(66)), "66", "argChar of a code unit")
eq(wire(argChar("\u{4E2D}")), '"\u{4E2D}"', "argChar of a character beyond ASCII")
check(not pcall(argChar, nil), "a nil char raises")
check(not pcall(argChar, ""), "an empty char raises")
check(not pcall(argString, nil), "a nil string raises")
eq(wire(argString("")), '""', "an empty string is a string")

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

-- The engine is one UnityEngine.dll before Unity 2017.2, and split into modules after. The
-- reply is the text the DLL uses, for the assembly that the request names.
local realWriter = connectToPipe
local function engineOf(images, result)
  sent = {}
  connectToPipe = function(name)
    local p = realWriter(name)
    local resp, pos = nil, 0
    p.writeString = function(s)
      sent[#sent + 1] = s
      local asm = s:match('"assembly":"([^"]*)"')
      resp = '{"id":1,"result":' .. (images[asm] and result or
             ('{"error":"assembly not found: ' .. tostring(asm) .. '"}')) .. '}\n'
      return #s
    end
    p.readByte = function() pos = pos + 1; return resp:byte(pos) end
    return p
  end
end
local function askedFor()
  local t = {}
  for i, s in ipairs(sent) do t[i] = s:match('"assembly":"([^"]*)"') end
  return table.concat(t, " ")
end
local BOTH = "UnityEngine.CoreModule UnityEngine"
local POSITION = '{"ok":true,"returnStructBytes":"0000803f0000004000004040"}'

engineOf({ ["UnityEngine"] = true }, '{"ok":true,"returnValue":"0x2000"}')
eq(unityResolveTransform("0x1000"), "0x2000", "one UnityEngine.dll: the transform")
eq(askedFor(), BOTH, "after the module that is not there")
engineOf({ ["UnityEngine"] = true }, POSITION)
local px, py, pz = unityGetPosition("0x2000")
eq(table.concat({ px, py, pz }, " "), "1.0 2.0 3.0", "one UnityEngine.dll: the position")
eq(select("#", unityGetPosition("0x2000")), 3, "a position is three values")
eq(select("#", decodeStructFloats({ returnStructBytes = "0000803f00000040" }, 1)), 1, "as many floats as asked for")
check(decodeStructFloats({ returnStructBytes = "0000803f" }, 3) == nil, "too few bytes are no position")
engineOf({ ["UnityEngine.CoreModule"] = true }, '{"ok":true,"returnValue":"0x2000",' .. POSITION:sub(2))
check(pcall(unityTeleportTo, "0x1000", unityGetPosition("0x3000")), "one object is moved to another's position")
check(sent[#sent]:find('"bytes":"0000803f0000004000004040"', 1, true) ~= nil, "the position that was read")
engineOf({ ["UnityEngine"] = true }, '{"ok":true,"returnValue":"0x2000"}')
eq(unityTeleportTo("0x1000", 1, 2, 3), true, "one UnityEngine.dll: the teleport")
eq(askedFor(), BOTH .. " " .. BOTH, "resolves the transform, then moves it")
check(sent[4]:find('"bytes":"0000803f0000004000004040"', 1, true) ~= nil, "to the position given")

engineOf({ ["UnityEngine.CoreModule"] = true, ["UnityEngine"] = true }, POSITION)
unityGetPosition("0x2000")
eq(askedFor(), "UnityEngine.CoreModule", "a split engine answers the first time")
engineOf({ ["UnityEngine.CoreModule"] = true, ["UnityEngine"] = true }, '{"error":"method_not_found"}')
check(not pcall(unitySetPosition, "0x2000", 1, 2, 3), "another error raises")
eq(askedFor(), "UnityEngine.CoreModule", "and is not asked again elsewhere")
engineOf({}, POSITION)
ok, r = pcall(unityResolveTransform, "0x1000")
check(not ok and tostring(r):find("assembly not found: UnityEngine.CoreModule", 1, true) ~= nil,
      "a missing module is reported by its name")
connectToPipe = realWriter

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
local ADDR = { Discrete_StartPipe = 1, Discrete_GetBuildNumber = 2, Discrete_IsPipeListening = 3,
               Discrete_Shutdown = 4 }
local OLD_DLL = { [4242] = true }   -- no pipe of its own, so no Discrete_IsLegacyPipeListening
local HANDSHAKE = '{"id":0,"result":{"backend":"IL2CPP","build":1590,"commands":["handshake"],' ..
                  '"game_module":"GameAssembly.dll","game_pointer_size":8}}'

-- `answers` lists what Discrete_IsPipeListening returns, call by call.
local startRet, lastOutcome = 0, nil
local function runDump(answers, hasExport, debug)
  reply = HANDSHAKE
  local asked, slept, calls = 0, 0, {}
  printed, DISCRETE_HAD_ERROR, DISCRETE_DEBUG = {}, false, debug
  getAddress = function(n)
    if n == "Discrete_IsPipeListening" and not hasExport then error("unknown symbol " .. n) end
    if n == "Discrete_IsLegacyPipeListening" then
      if OLD_DLL[getOpenedProcessID()] then error("unknown symbol " .. n) end
      return 5
    end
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
  lastOutcome = dofile(dir .. "/unity_dump.lua")
  sleep, DISCRETE_DEBUG = nil, nil
  return table.concat(printed, "\n"), asked, slept, calls
end

local text, asked, slept, order = runDump({ 1 }, true)
eq(asked, 2, "a listening pipe is asked before and after StartPipe")
eq(DISCRETE_HAD_ERROR, false, "and no error is flagged")
check(text:find("conflict", 1, true) == nil, "no conflict text")
eq(order[1], 3, "asked first")
eq(order[2], 1, "then StartPipe runs")
eq(order[#order], 3, "and it is asked last")
eq(lastOutcome.ok, true, "the outcome is ok")
eq(lastOutcome.pid, 4242, "for the opened process")
eq(lastOutcome.build, 1590, "with the DLL's build")
eq(lastOutcome.started, false, "a pipe that was serving already was not started here")
check(runDump({ 1 }, true, 1):find("Pipe ready", 1, true) ~= nil, "a debug run says the pipe is ready")

text, asked, slept = runDump({ 0 }, true)
check(text:find("Pipe name conflict", 1, true) ~= nil, "a lasting 0 is reported without DISCRETE_DEBUG")
check(text:find("another process", 1, true) ~= nil, "and names the cause")
check(text:find("DiscreteBfx", 1, true) ~= nil, "and the pipe")
eq(DISCRETE_HAD_ERROR, true, "as an error, so the Lua Engine stays open")
check(runDump({ 0 }, true, 1):find("Pipe ready", 1, true) == nil, "and no run claims the pipe is ready")
eq(asked, 5, "after asking again a few times")
check(slept <= 300 + 1000, "for about a second at most")
eq(lastOutcome.ok, false, "the outcome is a failure")
eq(lastOutcome.started, false, "a server that waits for the name may be somebody else's")
check(lastOutcome.reason:find("Pipe name conflict", 1, true) ~= nil, "with the reason")

OLD_DLL[4242] = nil
text = runDump({ 0 }, true)
check(text:find("DiscreteBfx_4242", 1, true) ~= nil, "a newer DLL's refused pipe is named: " .. text)
check(text:find("conflict", 1, true) == nil, "and is no conflict over the legacy name")
eq(lastOutcome.ok, false, "but a failure")
check(runDump({ 1 }, true, 1):find("pipe\\DiscreteBfx_4242", 1, true) ~= nil, "a debug run names the pipe that answered")
OLD_DLL[4242] = true

startRet = 1
text = runDump({ 0 }, true)
check(text:find("conflict", 1, true) == nil, "a server that did not start is not called a conflict")
check(text:find("did not start", 1, true) ~= nil, "but is reported")
eq(DISCRETE_HAD_ERROR, true, "as an error")
startRet = 0

text, asked = runDump({ 0, 0, 1 }, true)
eq(asked, 3, "a name freed meanwhile ends the questions")
eq(DISCRETE_HAD_ERROR, false, "and is no error")
eq(lastOutcome.started, false, "nor was that server started here")
discreteShutdown()
runDump({ 0, 1 }, true)
eq(lastOutcome.started, true, "a parked pipe that answers after StartPipe was revived here")
runDump({ 0, 1 }, true)
eq(lastOutcome.started, false, "once")
discreteShutdown()
runDump({ 1 }, true)
eq(lastOutcome.started, false, "a parked pipe that serves again was revived by somebody else")
runDump({ 0, 1 }, true)
eq(lastOutcome.started, false, "and stays theirs")
discreteShutdown()
runDump({ 0 }, true)
eq(lastOutcome.started, true, "a revived server is ours even while another process holds the name")

text, asked = runDump({ 0 }, false)
eq(asked, 0, "an older DLL is not asked")
eq(DISCRETE_HAD_ERROR, false, "and reports nothing new")
check(runDump({ 0 }, false, 1):find("Pipe ready", 1, true) ~= nil, "it keeps its banner")
eq(lastOutcome.started, false, "and nothing is claimed for it")

getOpenedProcessID = function() return 0 end
runDump({ 1 }, true)
eq(lastOutcome.ok, false, "no process is a failed outcome")
getOpenedProcessID = function() return 4242 end

-- A handshake is only proof when it fits the opened process.
targetIs64Bit = function() return true end
local good = HANDSHAKE
for what, bad in pairs({
  ["pid"]             = (good:gsub('"build"', '"pid":17,"build"')),
  ["pointer size"]    = (good:gsub("pointer_size\":8", 'pointer_size":4')),
  ["backend"]         = (good:gsub("IL2CPP", "Mono")),
  ["build"]           = (good:gsub("1590", "1500")),
  ["game module"]     = (good:gsub("GameAssembly.dll", "Other.exe")),
  ["no build"]        = (good:gsub('"build":1590,', "")),
  ["error"]           = '{"id":0,"error":{"code":-32603,"message":"boom"}}',
}) do
  HANDSHAKE = bad
  text = runDump({ 1 }, true)
  eq(lastOutcome.ok, false, "handshake with another " .. what .. " is refused")
  check(text:find("handshake failed", 1, true) ~= nil, "and reported")
end
HANDSHAKE = (good:gsub('"build"', '"pid":4242,"build"'):gsub("GameAssembly.dll", "gameassembly.DLL"))
runDump({ 1 }, true)
eq(lastOutcome.ok, true, "a matching pid and a module name in another case are fine")
HANDSHAKE = (good:gsub("GameAssembly.dll", "\\\\u6f22.exe"))
runDump({ 1 }, true)
eq(lastOutcome.ok, true, "an escaped module name is not compared")
-- A process id settles it: nothing else can refuse.
for what, odd in pairs({ pointer = (good:gsub("pointer_size\":8", 'pointer_size":4')),
                         backend = (good:gsub("IL2CPP", "Mono")),
                         build   = (good:gsub("1590", "1500")),
                         module  = (good:gsub("GameAssembly.dll", "")) }) do
  HANDSHAKE = (odd:gsub('"build"', '"pid":4242,"build"'))
  text = runDump({ 1 }, true)
  eq(lastOutcome.ok, true, "equal pid, another " .. what)
  eq(text, "", "quietly")
end
HANDSHAKE = (good:gsub("IL2CPP", "Mono"):gsub('"build"', '"pid":4242,"build"'))
check(runDump({ 1 }, true, 1):find("the DLL says Mono", 1, true) ~= nil, "a debug run says what differs")
HANDSHAKE, targetIs64Bit = good, nil

local realMods = enumModules
enumModules = function()
  return { { Name = "MonoBleedingEdge\\mono-2.0-bdwgc.dll", Address = 1 }, { Name = "GameAssembly.dll", Address = 2 } }
end
eq(U.detectBackend(), "IL2CPP", "IL2CPP wins over a mod loader's Mono")
enumModules = function() return { { Name = "mono-2.0-bdwgc.dll", Address = 1 } } end
eq(U.detectBackend(), "Mono", "Mono alone")
enumModules = realMods

-- ---------------------------------------------------------------- what a method returned
local function returned(type, rest)
  reply = '{"id":1,"result":{"ok":true,"returnType":"' .. type .. '",' .. rest .. '}}'
  local r = callUnityMethod("A", "N", "C", "M", {})
  printed = {}
  prettyPrint(r)
  return r.returnValue, table.concat(printed, "\\n")
end
local value, shown = returned("System.Single", '"returnValue":"Infinity"')
eq(value, math.huge, "an infinite float is a number")
check(shown:find("= Infinity ", 1, true) ~= nil, "and is shown: " .. shown)
eq(returned("System.Double", '"returnValue":"-Infinity"'), -math.huge, "a negative infinity")
value, shown = returned("System.Double", '"returnValue":"NaN"')
check(type(value) == "number" and value ~= value, "a NaN is a number")
check(shown:find("= NaN ", 1, true) ~= nil, "and is shown: " .. shown)
eq(returned("System.Single", '"returnValue":1.5'), 1.5, "an ordinary float")
eq(returned("System.String", '"returnValue":"NaN"'), "NaN", "a string of that text stays one")
value, shown = returned("System.String", '"returnValue":null')
eq(value, nil, "a null string is nil")
check(shown:find("(null)", 1, true) ~= nil, "and is shown: " .. shown)
value, shown = returned("System.String", '"returnValue":null,"note":"70000 characters"')
eq(value, nil, "a string that was not sent is nil")
check(shown:find("(null)", 1, true) == nil and shown:find("70000 characters", 1, true) ~= nil,
      "and is not shown as null: " .. shown)

-- ---------------------------------------------------------------- 6. locale, pid
eq(pcall(callUnityMethod, "A", "N", "C", "M", {}), true, "the helpers are still loaded")
local comma = os.setlocale("de-DE", "numeric") or os.setlocale("German", "numeric")
if comma then
  eq(tostring(0.5), "0,5", "the locale is in force")
  eq(wire(argDouble(0.1)), "0.10000000000000001", "a double is written with a dot")
  eq(wire(argFloat("1.5")), "1.5", "a numeric string is read with a dot")
  check(not pcall(argFloat, "1,5"), "a comma is no decimal point")
  check(not pcall(argFloat, "1,000"), "nor a thousands separator")
  eq(wire(argDouble(-0.0)), "-0.0", "negative zero")
  sent = {}
  setField("0x10", "float", "2.5")
  check(sent[1]:find('"value":2.5', 1, true) ~= nil, "setField")
  reply = '{"id":1,"result":{"ok":true,"returnValue":-3.25e2}}'
  eq(callUnityMethod("A", "N", "C", "M", {}).returnValue, -325.0, "a number is read with a dot")
  reply = '{"id":1,"result":{"count":30.0e-1,"matches":[]}}'
  printed, DISCRETE_DEBUG = {}, 1
  registerMethodOverloads("A", "", "C", "M")
  DISCRETE_DEBUG = nil
  check(printed[1]:find("Registering 3 overload", 1, true) ~= nil, "unity_symbols reads one too: " .. printed[1])
  os.setlocale("C", "numeric")
end

local asked6, pid6, backend6 = 0, 1, "Mono"
local realConnect6 = connectToPipe
connectToPipe = function(name)
  local p
  return {
    writeString = function(line)
      if line:find("handshake", 1, true) then
        asked6 = asked6 + 1
        reply = '{"id":1,"result":{"backend":"' .. backend6 .. '"}}'
      else
        reply = '{"id":1,"result":{"fields":[],"methods":[{"name":"M"}],"address":"0x10"}}'
      end
      p = realConnect6(name)
      return p.writeString(line)
    end,
    readByte = function() return p.readByte() end,
    destroy = function() end,
  }
end
getOpenedProcessID = function() return pid6 end
local function methods() return (select(2, registerClassSymbols("A", "N", "C"))) end
eq(methods(), 1, "Mono: the method is compiled")
eq(asked6, 1, "the backend is asked once")
methods()
eq(asked6, 1, "and remembered")
pid6, backend6 = 2, "IL2CPP"
eq(methods(), 0, "the next game is IL2CPP: nothing is compiled")
eq(asked6, 2, "because it was asked again")
connectToPipe = realConnect6
getOpenedProcessID = function() return 4242 end

-- ---------------------------------------------------------------- 11. overloads
-- `class` is what getClassInfo lists, `found` what findMethodInstances answers per name.
local class, found, cmds, calls11
local pid11 = 100
local function classSymbols(backend, opts)
  pid11, cmds, calls11 = pid11 + 1, {}, {}
  registered, printed, DISCRETE_HAD_ERROR = {}, {}, false
  registerSymbol = function(n, a) registered[n] = a; calls11[#calls11 + 1] = n end
  getOpenedProcessID = function() return pid11 end
  connectToPipe = function(name)
    local p
    return {
      writeString = function(line)
        local cmd, method = line:match('"cmd":"([^"]*)"'), line:match('"method":"([^"]*)"')
        cmds[#cmds + 1] = cmd .. (method and ":" .. method or "")
        local result
        if cmd == "handshake" then result = '{"backend":"' .. backend .. '"}'
        elseif cmd == "getClassInfo" then result = '{"fields":[],"methods":[' .. class .. ']}'
        elseif cmd == "findMethodInstances" then result = found[method]
        else
          local _, n = class:gsub('"name":"' .. method .. '"', "")
          result = n == 1 and '{"address":"0x99","ambiguous":false}' or '{"error":"ambiguous method","ambiguous":true}'
        end
        reply = '{"id":1,"result":' .. result .. '}'
        p = realConnect6(name)
        return p.writeString(line)
      end,
      readByte = function() return p.readByte() end,
      destroy = function() end,
    }
  end
  local _, n = registerClassSymbols("A", "N", "C", opts)
  return n
end
local function asked11(what)
  local n = 0
  for _, c in ipairs(cmds) do if c == what then n = n + 1 end end
  return n
end
local C11 = "Unity:A:N.C.m_"
local HIT = '{"compiled":true,"address":"0x10","humanSuffix":"int","signature":"(System.Int32)"},' ..
            '{"compiled":true,"address":"0x20","humanSuffix":"int_GameObject"},' ..
            '{"compiled":false,"humanSuffix":"string"}'

found = { Hit = '{"count":3,"matches":[' .. HIT .. ']}' }
for _, case in ipairs({
  { "Mono",   '{"name":"Hit"},{"name":"Bar"},{"name":"Hit"},{"name":"Hit"}' },
  { "IL2CPP", '{"name":"Hit","address":"0x10"},{"name":"Bar","address":"0x99"},' ..
              '{"name":"Hit","address":"0x20"},{"name":"Hit"}' },
}) do
  class = case[2]
  eq(classSymbols(case[1]), 3, case[1] .. ": two overloads with code and one unique name")
  eq(#calls11, 3, case[1] .. ": that many registrations")
  eq(registered[C11 .. "Hit__int"], 0x10, case[1] .. ": the first overload")
  eq(registered[C11 .. "Hit__int_GameObject"], 0x20, case[1] .. ": the second overload")
  eq(registered[C11 .. "Hit"], nil, case[1] .. ": the plain name would be an arbitrary one")
  eq(registered[C11 .. "Bar"], 0x99, case[1] .. ": a unique name keeps it")
  eq(asked11("findMethodInstances:Hit"), 1, case[1] .. ": one request per overloaded name")
  eq(asked11("findMethodInstances:Bar") + asked11("monoCompileMethod:Hit"), 0, case[1] .. ": and no needless one")
  eq(#printed, 0, case[1] .. ": quiet when nothing went wrong")
  eq(DISCRETE_HAD_ERROR, false, case[1] .. ": and no error")
end

eq(classSymbols("IL2CPP", { compileMethods = false }), 3, "IL2CPP compiles nothing, so it may always ask")
class = '{"name":"Hit"},{"name":"Bar"},{"name":"Hit"}'
eq(classSymbols("Mono", { compileMethods = false }), 0, "Mono without compiling has no address")
eq(asked11("findMethodInstances:Hit"), 0, "and does not ask, since the answer compiles")

for why, answer in pairs({ ["boom"] = '{"error":"boom"}', ["found no method"] = '{"count":0,"matches":[]}' }) do
  found.Hit = answer
  eq(classSymbols("Mono"), 1, why .. ": the unique name is still registered")
  eq(DISCRETE_HAD_ERROR, true, why .. ": flagged")
  check(#printed == 1 and printed[1]:find(why, 1, true) and printed[1]:find("m_Hit", 1, true),
        why .. ": printed once: " .. table.concat(printed, "\n"))
end

-- ---------------------------------------------------------------- 12. shared suffixes, pipe errors
do
  local function match(addr, suffix, more)
    return '{"compiled":true,"address":"' .. addr .. '","humanSuffix":"' .. suffix .. '"' .. (more or "") .. '}'
  end
  local function overloads(list, opts)
    found.Hit = '{"count":' .. #list .. ',"matches":[' .. table.concat(list, ",") .. ']}'
    registered, calls11, printed, DISCRETE_HAD_ERROR = {}, {}, {}, false
    return registerMethodOverloads("A", "N", "C", "Hit", opts)
  end
  local function names(want, msg)
    local n = 0
    for suffix, addr in pairs(want) do
      n = n + 1
      eq(registered[C11 .. "Hit__" .. suffix], addr, msg .. ": " .. suffix)
    end
    eq(#calls11, n, msg .. ": one registration per name")
  end

  -- Same parameters, another return type.
  local v3 = match("0x10", "Vector4", ',"token":11,"signature":"(E.Vector4)","returnType":"E.Vector3"')
  local v2 = match("0x20", "Vector4", ',"token":12,"signature":"(E.Vector4)","returnType":"E.Vector2"')
  local one = match("0x30", "int", ',"token":13,"signature":"(System.Int32)","returnType":"E.Vector4"')
  for label, list in pairs({ ["token order"] = { v3, v2, one }, ["another answer order"] = { one, v2, v3 } }) do
    eq(overloads(list), 3, label .. ": every overload counts")
    names({ Vector4 = 0x10, Vector4_2 = 0x20, int = 0x30 }, label)
    eq(#printed, 0, label .. ": nothing went wrong, so it is quiet")
    eq(DISCRETE_HAD_ERROR, false, label .. ": and no error")
  end

  DISCRETE_DEBUG = 1
  overloads({ v3, v2, one })
  DISCRETE_DEBUG = nil
  local text = table.concat(printed, "\n")
  check(text:find("Hit__Vector4 = 10  // E.Vector3 Hit(E.Vector4)", 1, true) and
        text:find("Hit__Vector4_2 = 20  // E.Vector2 Hit(E.Vector4)", 1, true), "the log tells them apart: " .. text)
  check(not text:find("Hit__int =", 1, true), "a name nobody shares is logged on request: " .. text)
  check(text:find("Done: 3 ", 1, true), "with the count: " .. text)

  -- A DLL that sends no token: the order of its answer.
  eq(overloads({ match("0x10", "List"), match("0x20", "List"), match("0x30", "List") }), 3, "no token")
  names({ List = 0x10, List_2 = 0x20, List_3 = 0x30 }, "no token")

  eq(overloads({ match("0x10", "List"), match("0x20", "List"), match("0x10", "List") }), 2, "one address is one symbol")
  names({ List = 0x10, List_2 = 0x20 }, "one address")

  eq(overloads({ match("0x10", "bool_object"), match("0x20", "bool_Object") }), 2, "CE names have no case")
  names({ bool_object = 0x10, bool_Object_2 = 0x20 }, "case")

  eq(overloads({ match("0x10", "Foo"), match("0x20", "Foo"), match("0x30", "foo_2") }), 3, "a number is no one's name")
  names({ Foo = 0x10, Foo_3 = 0x20, foo_2 = 0x30 }, "taken number")

  eq(overloads({ '{"compiled":false,"humanSuffix":"List","token":1}', match("0x20", "List", ',"token":2') }), 1,
     "an overload without code takes no name")
  names({ List = 0x20 }, "without code")

  class = '{"name":"Hit"},{"name":"Bar"},{"name":"Hit"}'
  found.Hit = '{"count":2,"matches":[' .. v2 .. "," .. v3 .. ']}'
  eq(classSymbols("Mono"), 3, "registerClassSymbols names and counts the same way")
  eq(registered[C11 .. "Hit__Vector4"], 0x10, "class: the first")
  eq(registered[C11 .. "Hit__Vector4_2"], 0x20, "class: the second")
end

-- An unknown command, or a handler that threw, is answered with an object.
do
  local serve = connectToPipe
  local refused
  connectToPipe = function(name)
    local p
    return {
      writeString = function(line)
        local cmd = line:match('"cmd":"([^"]*)"')
        local body = '"result":{"backend":"Mono"}'
        if cmd == "getClassInfo" then body = '"result":{"fields":[{"name":"F","static":true}],"methods":[]}' end
        if cmd == refused then body = '"error":{"code":-32601,"message":"unknown cmd: ' .. cmd .. '"}' end
        reply = '{"id":1,' .. body .. '}'
        p = realConnect6(name)
        return p.writeString(line)
      end,
      readByte = function() return p.readByte() end,
      destroy = function() end,
    }
  end
  local function says(cmd, call, flagged)
    refused, printed, DISCRETE_HAD_ERROR = cmd, {}, false
    call()
    local text = table.concat(printed, "\n")
    check(text:find("unknown cmd: " .. cmd, 1, true) and not text:find("table: ", 1, true),
          cmd .. ": the reason is printed: " .. text)
    eq(DISCRETE_HAD_ERROR, flagged, cmd .. ": flagged")
  end
  says("findMethodInstances", function() registerMethodOverloads("A", "N", "C", "Hit") end, true)
  says("findMethodInstances", function() registerMethodSymbol("s", "A", "N", "C", "Hit") end, true)
  says("getClassInfo", function() registerClassSymbols("A", "N", "C") end, true)
  DISCRETE_DEBUG = 1
  says("getStaticFieldData", function() registerClassSymbols("A", "N", "C") end, false)
  DISCRETE_DEBUG = nil
  connectToPipe = serve
end
connectToPipe = realConnect6
getOpenedProcessID = function() return 4242 end

-- ---------------------------------------------------------------- 7. paths
-- An ANSI code page that holds "tool" as one byte and best-fits e-acute to e.
local UTF, ANSI = "\229\183\165", "\164"
UTF8ToAnsi = function(s) return (s:gsub(UTF, ANSI):gsub("\195\169", "e"):gsub("[\196-\255][\128-\191]+", "?")) end
ansiToUTF8 = function(s) return (s:gsub(ANSI, UTF)) end
local a, u = U.pathForms("C:\\plain\\x.dll")
check(a == "C:\\plain\\x.dll" and u == a, "an ASCII path is itself in both")
a, u = U.pathForms("C:\\" .. UTF)
eq(a, "C:\\" .. ANSI, "the ANSI form")
eq(u, "C:\\" .. UTF, "the UTF-8 form")
a, u = U.pathForms("C:\\" .. ANSI, true)
eq(a, "C:\\" .. ANSI, "C runtime bytes are ANSI already")
eq(u, "C:\\" .. UTF, "and are shown as UTF-8")
eq((U.pathForms("C:\\caf\195\169")), nil, "a best-fit conversion names another folder")
eq((U.pathForms("C:\\\230\188\162")), nil, "a '?' names none")

-- A small file system: io.open takes ANSI, fileExists takes UTF-8.
local files, realOpen, realGetenv = {}, io.open, os.getenv
io.open = function(path, mode)
  local data = files[ansiToUTF8(path)]
  if data == nil then return nil, "no such file" end
  return { read = function() return data end, close = function() end, seek = function() return #data end,
           write = function() end }
end
fileExists = function(path) return files[path] ~= nil end
local env = { LOCALAPPDATA = "C:\\Users\\" .. ANSI .. "\\AppData\\Local" }
os.getenv = function(n) return env[n] end
getCheatEngineDir = function() return "C:\\CE\\" end
local dialogs = { OpenDialog1 = { FileName = "" }, SaveDialog1 = { FileName = "" } }
getMainForm = function() return dialogs end
local APP = "C:\\Users\\" .. UTF .. "\\AppData\\Local\\discrete\\"
-- CE lists folders and reads files in UTF-8.
local function dirList(dir)
  local seen9, list = {}, {}
  for path in pairs(files) do
    if path:sub(1, #dir) == dir then
      local child = path:sub(#dir + 1):match("^([^\\]+)\\")
      if child and not seen9[child] then seen9[child] = true; list[#list + 1] = dir .. child end
    end
  end
  return list
end
getDirectoryList = function(dir) return dirList(dir) end
getFileList = function(dir, mask)
  local list = {}
  for path in pairs(files) do
    if path:sub(1, #dir) == dir and not path:sub(#dir + 1):find("\\", 1, true) and path:lower():find("%.ct$") then
      list[#list + 1] = path
    end
  end
  return list
end
createMemoryStream = function()
  local ms = { Position = 0, Size = 0, destroy = function() end }
  ms.loadFromFileNoError = function(p)
    if not files[p] then return false, "no file" end
    ms.data, ms.Size, ms.Position = files[p], #files[p], #files[p]
    return true
  end
  return ms
end
createStringStream = function()
  local ss = { DataString = "", destroy = function() end }
  ss.copyFrom = function(ms, n) ss.DataString = ms.data:sub(ms.Position + 1, ms.Position + n) end
  return ss
end
local function found(backend)
  local dll, report = U.findDll(backend or "IL2CPP")
  return dll and dll.path, table.concat(report, "\n"), dll
end
local DLL = "Discrete-IL2CPP.dll"

local path, report = found()
eq(path, nil, "nothing anywhere")
for _, place in ipairs({ "folder CE was started with", "folder of this script", "open table", "recorded by DiscreteUI",
                         "C:\\CE\\discrete\\" .. DLL, "C:\\CE\\" .. DLL, APP .. DLL, "dll-dir.txt" }) do
  check(report:find(place, 1, true) ~= nil, "the report names " .. place .. " in:\n" .. report)
end

files["C:\\CE\\" .. DLL] = "x"
eq(found(), "C:\\CE\\" .. DLL, "CE's folder is searched")
files["C:\\CE\\discrete\\" .. DLL] = "x"
eq(found(), "C:\\CE\\discrete\\" .. DLL, "its discrete folder first")

files["D:\\other\\" .. DLL], files["D:\\other\\other.CT"] = "x", "<CheatTable/>"
dialogs.OpenDialog1.FileName = "D:\\other\\other.CT"
path, report = found()
eq(path, "C:\\CE\\discrete\\" .. DLL, "the folder of a table without the bridge is not used")
check(report:find("does not carry the Discrete bridge", 1, true) ~= nil, "and the report says so")
files["D:\\mine\\" .. DLL], files["D:\\mine\\mine.CT"] = "x", "<Files><unity_dump.lua/></Files>"
dialogs.OpenDialog1.FileName = "D:\\mine\\mine.CT"
eq(found(), "D:\\mine\\" .. DLL, "the folder of a table with the bridge is")
dialogs.OpenDialog1.FileName, dialogs.SaveDialog1.FileName = "Game", "D:\\mine\\mine.CT"
eq(found(), "D:\\mine\\" .. DLL, "an attach left a bare name in the Open dialog")
dialogs.OpenDialog1.FileName, dialogs.SaveDialog1.FileName = "D:\\other\\other.CT", "D:\\mine\\mine.CT"
path, report = found()
eq(path, "C:\\CE\\discrete\\" .. DLL, "a last saved table that is not the open one is not used")
check(report:find("is not the open table", 1, true) ~= nil, "and the report says so")

files[APP .. "dll-dir.txt"] = "\239\187\191relative\\dir\r\nD:\\" .. UTF .. "\r\n"
files["D:\\" .. UTF .. "\\" .. DLL] = "x"
local dll
path, report, dll = found()
eq(path, "D:\\" .. UTF .. "\\" .. DLL, "DiscreteUI's folder is read as UTF-8 and goes before CE's")
eq(dll.ansi, "D:\\" .. ANSI .. "\\" .. DLL, "with its ANSI form for injectDLL")
dialogs.OpenDialog1.FileName = "D:\\mine\\mine.CT"
eq(found(), "D:\\mine\\" .. DLL, "the open table's own folder goes before it")
dialogs.OpenDialog1.FileName = "D:\\tr\\x.CETRAINER"
files["D:\\tr\\x.CETRAINER"], files["D:\\tr\\" .. DLL] = "unity_dump", "x"
eq(found(), "D:\\" .. UTF .. "\\" .. DLL, "a table that cannot be checked goes after it")
files[APP .. "dll-dir.txt"] = nil
eq(found(), "D:\\tr\\" .. DLL, "but before CE's folder")
DISCRETE_DLL_PATH = "D:\\mine\\" .. DLL
eq(found(), "D:\\mine\\" .. DLL, "an explicit path wins")
DISCRETE_DLL_PATH = nil
-- TrainerOrigin: the folder of the table or trainer CE was started with, whatever
-- table is open now.
local CEDLL = "C:\\CE\\discrete\\" .. DLL
local function at(openName, saveName, origin)
  dialogs.OpenDialog1.FileName, dialogs.SaveDialog1.FileName, TrainerOrigin = openName, saveName, origin
  return found()
end
files["D:\\dl\\" .. DLL], files["D:\\dl\\a.CT"] = "x", "<CheatTable/>"
eq(at("", "D:\\dl\\a.CT", "D:\\dl\\"), CEDLL, "started with a table without the bridge")
eq(at("Game", "Game", "D:\\dl\\"), CEDLL, "also after an attach")
files["D:\\dl\\a.CT"] = "<Files><unity_dump.lua/></Files>"
eq(at("", "D:\\dl\\a.CT", "D:\\dl\\"), "D:\\dl\\" .. DLL, "started with a table that carries it")
eq(at("Game", "Game", "D:\\dl\\"), "D:\\dl\\" .. DLL, "after an attach it is the only pointer")
eq(at("D:\\mine\\mine.CT", "D:\\mine\\mine.CT", "D:\\dl\\"), "D:\\mine\\" .. DLL, "another table was opened later")
files["D:\\mine\\" .. DLL] = nil
eq(at("D:\\mine\\mine.CT", "D:\\mine\\mine.CT", "D:\\dl\\"), CEDLL, "and the leftover is not a fallback")
files["D:\\mine\\" .. DLL] = "x"
eq(at("", "C:\\Temp\\CET_TRAINER.CETRAINER", "D:\\dl\\"), "D:\\dl\\" .. DLL, "a trainer's own folder")
files["D:\\dl\\a.CT"] = nil
eq(at("Game", "Game", "D:\\dl\\"), "D:\\dl\\" .. DLL, "a trainer after an attach")
files[APP .. "dll-dir.txt"] = "D:\\" .. UTF .. "\r\n"
eq(at("Game", "Game", "D:\\dl\\"), "D:\\" .. UTF .. "\\" .. DLL, "goes after what DiscreteUI recorded")
files[APP .. "dll-dir.txt"] = nil

-- A profile folder the code page cannot hold, or only by best fit.
for shown, real in pairs({ ["?"] = "\230\188\162", ["Rene"] = "Ren\195\169" }) do
  local dirU = "C:\\Users\\" .. real .. "\\AppData\\Local\\"
  env.LOCALAPPDATA = "C:\\Users\\" .. shown .. "\\AppData\\Local"
  files["F:\\ui\\" .. DLL] = "x"
  files[dirU .. "discrete\\dll-dir.txt"] = "F:\\ui\n"
  eq(at("", "", nil), "F:\\ui\\" .. DLL, "profile " .. shown .. ": found through CE's folder list")
  local realList = getDirectoryList
  getDirectoryList = nil
  path, report = at("", "", nil)
  eq(path, CEDLL, "profile " .. shown .. ": no folder list")
  if shown == "?" then
    check(report:find("cannot hold", 1, true) ~= nil and report:find("dll-dir.txt", 1, true) == nil,
          "says that the path is not representable, not that the file is missing: " .. report)
  end
  getDirectoryList = realList
  files[dirU .. "discrete\\dll-dir.txt"] = nil
end
env.LOCALAPPDATA = "C:\\Users\\?\\AppData\\Local"
for _, name in ipairs({ "\230\188\162", "\229\173\151" }) do
  files["C:\\Users\\" .. name .. "\\AppData\\Local\\discrete\\dll-dir.txt"] = "F:\\ui"
end
path, report = at("", "", nil)
eq(path, CEDLL, "two profiles look the same: neither is taken")
check(report:find("several folders", 1, true) ~= nil, "and the report says so")
env.LOCALAPPDATA = "C:\\Users\\" .. ANSI .. "\\AppData\\Local"

-- A table in a folder the code page cannot hold is checked through CE's streams.
files["D:\\\230\188\162\\t.CT"], files["D:\\\230\188\162\\" .. DLL] = "unity_dump", "x"
local _, _, far = at("D:\\\230\188\162\\t.CT", "", nil)
eq(far.path, "D:\\\230\188\162\\" .. DLL, "such a table's folder is used")
eq(far.ansi, nil, "though injectDLL cannot take it")
at("D:\\tr\\x.CETRAINER", "Game", nil)

U.scriptDir = "E:\\" .. ANSI .. "\\"
files["E:\\" .. UTF .. "\\" .. DLL] = "x"
eq(found(), "E:\\" .. UTF .. "\\" .. DLL, "the script's own folder")
U.scriptDir = "c:\\ce\\discrete\\"
eq(found(), "D:\\tr\\" .. DLL, "unless it is CE's")
U.scriptDir = nil

targetIs64Bit = function() return false end
files["C:\\CE\\discrete\\x86\\Discrete-Mono.dll"] = "x"
eq(found("Mono"), "C:\\CE\\discrete\\x86\\Discrete-Mono.dll", "the x86 DLL of a dist folder")
files["C:\\CE\\discrete\\Discrete-Mono-x86.dll"] = "x"
eq(found("Mono"), "C:\\CE\\discrete\\Discrete-Mono-x86.dll", "and the renamed one")
targetIs64Bit = nil

-- ---------------------------------------------------------------- 8. injection
local mapped, mapAfter, injectedWith = false, nil, nil
local injectOk, injectWhy = true, nil
injectDLL = function(p) injectedWith = p; mapAfter = mapAfter and clock + mapAfter; return injectOk, injectWhy end
enumModules = function()
  local mods = { { Name = "GameAssembly.dll", Address = 1 } }
  if mapped or (mapAfter and clock >= mapAfter and injectedWith) then
    mods[2] = { Name = "Discrete-IL2CPP.dll", Address = 2 }
  end
  return mods
end
sleep = function(ms) clock = clock + ms end
local pipeUp = true
connectToPipe = function(...)
  if not pipeUp then clock = clock + 4000; return nil end
  return realConnect6(...)
end
local function inject(opts)
  mapped, mapAfter, injectedWith = opts.mapped or false, opts.after, nil
  injectOk, injectWhy, pipeUp = opts.ok, opts.why, opts.pipe or false
  reply = HANDSHAKE
  local began = clock
  local ok8, detail = U.injectDll(opts.dll or { path = "D:\\" .. UTF, ansi = "D:\\" .. ANSI }, { backend = "IL2CPP" })
  local lines = type(detail) == "table" and table.concat(detail, "\n") or tostring(detail)
  return ok8, lines, clock - began
end
local ok8, lines, took = inject({ ok = true, after = 0 })
eq(ok8, true, "a normal injection")
eq(injectedWith, "D:\\" .. ANSI, "injectDLL gets the ANSI bytes")
ok8, lines = inject({ ok = false, why = "timeout", after = 1500 })
eq(ok8, true, "false, but the module appears")
check(lines:find("is loaded although injectDLL returned false (timeout)", 1, true) ~= nil, "says what happened")
ok8, lines, took = inject({ ok = false, why = "denied" })
eq(ok8, false, "false and absent")
check(lines:find("denied", 1, true) ~= nil and lines:find("D:\\" .. UTF, 1, true) ~= nil, "names reason and path")
check(took <= 6000, "after a bounded wait, took " .. took)
ok8, lines = inject({ ok = true })
eq(ok8, false, "true and absent, no pipe")
check(lines:find("module list", 1, true) ~= nil and lines:find("Always force load modules", 1, true) ~= nil,
      "both explanations")
eq(rawget(_G, "discrete_manualMappedPid"), nil, "which does not settle it")
ok8, lines = inject({ ok = true, pipe = true })
eq(ok8, false, "true and absent, and the pipe answers as this game")
check(lines:find("mapped the DLL by hand", 1, true) ~= nil, "is a manual map")
ok8, lines = inject({ ok = true, after = 0 })
eq(ok8, false, "a second copy is refused")
eq(injectedWith, nil, "without calling injectDLL")
getOpenedProcessID = function() return 4243 end
eq((inject({ ok = true, after = 0 })), true, "in that process only")
getOpenedProcessID = function() return 4242 end
discrete_manualMappedPid = nil
ok8, lines = inject({ ok = true, dll = { path = "D:\\caf\195\169.dll", ansi = nil } })
eq(ok8, false, "a path without an ANSI form is refused")
eq(injectedWith, nil, "before injectDLL")
check(lines:find("LoadLibraryA", 1, true) ~= nil and lines:find("DiscreteUI", 1, true) ~= nil, "with reason and advice")

-- unity_dump reports every place when there is no DLL.
files, mapped, mapAfter = {}, false, nil
io.open = realOpen
os.getenv = function(n) return n == "LOCALAPPDATA" and "C:\no such folder" or realGetenv(n) end
local realFind = U.findDll
text = runDump({ 1 }, true)
eq(lastOutcome.ok, false, "no DLL is a failure")
check(text:find("Places tried", 1, true) ~= nil and text:find("C:\\CE\\discrete\\" .. DLL, 1, true) ~= nil,
      "that lists the places")
eq(injectedWith, nil, "and injects nothing")

-- ---------------------------------------------------------------- 9. Mode B bootstrap
dofile(dir .. "/ce_table_bootstrap.lua")
local saved, blobs = {}, { ["discrete_utils.lua"] = 1, ["unity_dump.lua"] = 1, ["Discrete-IL2CPP.dll"] = 1 }
findTableFile = function(name)
  if not blobs[name] then return nil end
  return { saveToFile = function(p) saved[name] = p end }
end
local probe = { write = function() end, close = function() end, seek = function() return 10 end }
io.open = function() return probe end
local realRemove, realDofile = os.remove, dofile
os.remove = function() end
env.TEMP = "C:\\" .. ANSI
os.getenv = function(n) return env[n] end
local dumpOutcome, sawDll, ranDump
dofile = function(p) ranDump = p; sawDll = rawget(_G, "DISCRETE_DLL_PATH"); return dumpOutcome end
-- FILES_TO_EXTRACT is the part a publisher edits: embed the DLL.
for i = 1, 20 do
  local n, v = debug.getupvalue(bootstrap, i)
  if n == "FILES_TO_EXTRACT" then v["Discrete-IL2CPP.dll"] = { kind = "dll-il2cpp-x64" } end
end
local function boot(outcome, isMapped)
  saved, ranDump, sawDll, dumpOutcome, mapped = {}, nil, nil, outcome, isMapped
  return pcall(bootstrap)
end
local ok9, e9 = boot({ ok = true }, false)
check(ok9, "bootstrap: " .. tostring(e9))
check(saved["Discrete-IL2CPP.dll"] ~= nil, "the DLL is extracted")
eq(saved["Discrete-IL2CPP.dll"], "C:\\" .. UTF .. "\\Discrete_Dumper\\default-table\\Discrete-IL2CPP.dll",
   "CE writes it through a UTF-8 path")
eq(sawDll, saved["Discrete-IL2CPP.dll"], "unity_dump is told which DLL")
check(ranDump:find("unity_dump.lua", 1, true) ~= nil, "and runs")
eq(rawget(_G, "DISCRETE_DLL_PATH"), nil, "the hint does not outlive the run")
local plainMods = enumModules
enumModules = function()
  local mods = plainMods()
  table.insert(mods, 1, { Name = "mono-2.0-bdwgc.dll", Address = 3 })
  return mods
end
ok9, e9 = boot({ ok = true }, false)
check(ok9, "IL2CPP wins over a mod loader's Mono: " .. tostring(e9))
enumModules = plainMods
ok9 = boot({ ok = true }, true)
check(ok9, "bootstrap with a mapped DLL")
eq(saved["Discrete-IL2CPP.dll"], nil, "does not touch the locked file")
check(saved["unity_dump.lua"] ~= nil, "but refreshes the scripts")
ok9, e9 = boot({ ok = false, reason = "no luck" }, false)
check(not ok9 and tostring(e9):find("no luck", 1, true), "a failed bridge raises with its reason")
eq(DISCRETE_HAD_ERROR, true, "and is flagged")
eq(boot(nil, false), false, "so does an old unity_dump.lua")
blobs["Discrete-IL2CPP.dll"] = nil
eq(boot({ ok = true }, false), false, "a missing embedded DLL raises")
eq(boot({ ok = true }, true), true, "unless it is not needed")
io.open, os.getenv, os.remove, dofile = realOpen, realGetenv, realRemove, realDofile

-- ---------------------------------------------------------------- 10. pipe names
enumModules = function() return { { Name = "Game.exe", Address = 1 }, { Name = "GameAssembly.dll", Address = 2 } } end
targetIs64Bit = function() return true end
sleep, createThread = nil, nil
getOpenedProcessID = function() return 77 end

-- What each name leads to: a function from a request line to an answer.
local servers, opened, log = {}, {}, {}
connectToPipe = function(name)
  local answer = servers[name]
  if answer == nil then clock = clock + 500; return nil end
  opened[name] = (opened[name] or 0) + 1
  local resp, pos, closed = "", 0, false
  return {
    writeString = function(line)
      if closed then return nil end
      log[#log + 1] = name .. ":" .. line:match('"cmd":"([^"]+)"')
      resp, pos = answer(line), 0
      return #line
    end,
    readByte = function()
      pos = pos + 1
      if pos > #resp then return nil end
      return resp:byte(pos)
    end,
    destroy = function() closed = true end,
  }
end
local function game(handshake)
  return function(line)
    if line:find('"handshake"', 1, true) then return '{"id":0,"result":' .. handshake .. '}\n' end
    return '{"id":1,"result":{"matches":[{"compiled":true,"address":"0x10"}],"ok":true}}\n'
  end
end
local OURS   = '{"backend":"IL2CPP","build":1500,"pid":77,"game_module":"Game.exe","game_pointer_size":8}'
local OTHERS = '{"backend":"IL2CPP","build":1500,"pid":78,"game_module":"Game.exe","game_pointer_size":8}'
local senders = {
  utils   = function() return (select(2, pcall(U.pipeRpcRaw, '{"id":1,"cmd":"ping"}'))) ~= nil end,
  invoke  = function() return (pcall(callUnityMethod, "A", "N", "C", "M", {})) end,
  symbols = function() return registerMethodSymbol("s", "A", "", "C", "M") end,
}
for name, send in pairs(senders) do
  local function try(what, serve, want)
    servers, opened, log, printed = serve, {}, {}, {}
    eq(send(), want, name .. ", " .. what)
  end
  -- Nothing but handshakes may ever reach a pipe that is not this game's.
  local function onlyHandshakes(pipe)
    for _, l in ipairs(log) do
      if l:sub(1, #pipe + 1) == pipe .. ":" then eq(l, pipe .. ":handshake", name .. ": leaked to " .. pipe) end
    end
  end

  try("the own pipe", { DiscreteBfx_77 = game(OURS), DiscreteBfx = game(OTHERS) }, true)
  eq(opened.DiscreteBfx, nil, name .. ": the legacy pipe is not even opened")
  eq(#log, 1, name .. ": one request, no handshake")

  try("an older DLL that sends its pid", { DiscreteBfx = game(OURS), DiscreteBfx_78 = game(OTHERS) }, true)
  eq(log[1], "DiscreteBfx:handshake", name .. ": proven first")
  eq(opened.DiscreteBfx, 1, name .. ": on the connection the request uses")
  eq(#log, 2, name .. ": then the request")

  try("an older DLL without one", { DiscreteBfx = game((OURS:gsub('"pid":77,', ""))) }, true)

  try("another game on the legacy name", { DiscreteBfx = game(OTHERS) }, false)
  onlyHandshakes("DiscreteBfx")
  eq(opened.DiscreteBfx, 1, name .. ": asked once")
  for what, odd in pairs({ module = OURS:gsub('"pid":77,', ""):gsub("Game.exe", "Other.exe"),
                           bitness = OURS:gsub('"pid":77,', ""):gsub("size\":8", 'size":4'),
                           rubbish = '{"hello":1}' }) do
    try("another " .. what, { DiscreteBfx = game(odd) }, false)
    onlyHandshakes("DiscreteBfx")
  end
  try("a legacy pipe that hangs up", { DiscreteBfx = function() return "" end }, false)
  onlyHandshakes("DiscreteBfx")

  try("no pipe at all", {}, false)
end
-- An own pipe that comes up while another game holds the legacy name.
servers, opened, log = { DiscreteBfx = game(OTHERS) }, {}, {}
sleep = function(ms) clock = clock + ms; servers.DiscreteBfx_77 = game(OURS) end
local line10, _, name10 = U.pipeRpcRaw('{"id":1,"cmd":"ping"}')
check(line10 ~= nil, "is waited for")
eq(name10, "DiscreteBfx_77", "and is the one that answers")
sleep = nil
-- Over the legacy name a handshake request is its own proof.
servers, opened, log = { DiscreteBfx = game(OURS) }, {}, {}
check(U.verifyHandshake({}), "an older DLL")
eq(#log, 1, "one handshake, not two")

-- The first handshake of an older DLL may be slow: both limits are the same, and one
-- that gets no answer is tried once more.
local ok10, why10
local limits, times = {}, {}
local function slow(answersAfter)
  local realConnect10 = connectToPipe
  connectToPipe = function(name, ms)
    local p = realConnect10(name, ms)
    if p == nil then return nil end
    local limit = ms
    local write = p.writeString
    local line10
    return setmetatable({
      writeString = function(l) line10 = l; return write(l) end,
      readByte = function()
        if line10:find('"handshake"', 1, true) and line10 ~= "" then
          limits[#limits + 1] = limit
          times[#times + 1] = clock
          line10 = ""
          local need = answersAfter(#limits)
          if need > limit then clock = clock + limit; return nil end
          clock = clock + need
        end
        return p.readByte()
      end,
      destroy = p.destroy,
    }, { __newindex = function(t, k, v) if k == "Timeout" then limit = v else rawset(t, k, v) end end })
  end
  servers, opened, log, limits, times = { DiscreteBfx = game(OURS) }, {}, {}, {}, {}
  local ok, why = U.verifyHandshake({})
  connectToPipe = realConnect10
  return ok, why
end
eq((slow(function() return 4500 end)), true, "4.5 s is within the limit")
eq(limits[1], 5000, "which is verifyHandshake's own")
eq((slow(function(n) return n == 1 and 60000 or 100 end)), true, "a missed first one is tried again")
eq(#limits, 2, "once")
ok10 = slow(function() return 60000 end)
eq(ok10, false, "a game that never answers is refused")
eq(#limits, 2, "after two tries")
-- A request with a short limit of its own does not shorten the proof.
local realSlow = U.verifyHandshake
U.verifyHandshake = function() return (U.pipeRpcRaw('{"id":1,"cmd":"ping"}', 500)) ~= nil end
eq((slow(function() return 4500 end)), true, "a short request still waits for its proof")
U.verifyHandshake = realSlow
-- Nor is the proof kept: the name may lead elsewhere the next time.
servers, opened, log = { DiscreteBfx = game(OURS) }, {}, {}
check(U.pipeRpcRaw('{"id":1,"cmd":"ping"}') ~= nil, "the game has the name")
servers.DiscreteBfx = game(OTHERS)
eq((U.pipeRpcRaw('{"id":1,"cmd":"ping"}')), nil, "another game has it now")
eq(log[#log], "DiscreteBfx:handshake", "and got the question only")

-- verifyHandshake says which pipe it was.
servers = { DiscreteBfx_77 = game(OURS) }
eq(select(2, U.verifyHandshake({})).pipe, "DiscreteBfx_77", "the own pipe")
servers = { DiscreteBfx = game(OURS) }
eq(select(2, U.verifyHandshake({})).pipe, "DiscreteBfx", "the legacy pipe")
servers = { DiscreteBfx = game(OTHERS) }
ok10, why10 = U.verifyHandshake({})
check(not ok10 and why10:find("another process", 1, true) ~= nil, "another game's: " .. tostring(why10))
-- A program that created this game's name first does not pass for the game.
servers = { DiscreteBfx_77 = game(OTHERS) }
eq((U.verifyHandshake({})), false, "a foreign server on the own name")
eq(U.pipeNameFor(77), "DiscreteBfx_77", "the name of a process")

-- io.open without CE's pipe client follows the same rules.
connectToPipe = nil
local opens = {}
io.open = function(path) opens[#opens + 1] = path; clock = clock + 1000; return nil, "no such file" end
eq((U.pipeRpcRaw('{"id":1,"cmd":"ping"}')), nil, "no pipe through io.open")
eq(opens[1], [[\\.\pipe\DiscreteBfx_77]], "the own name first")
eq(opens[2], [[\\.\pipe\DiscreteBfx]], "then the legacy one")
-- With a real pipe behind the legacy name, the proof and the request share its connection.
io.open = function(path, mode)
  if path ~= [[\\.\pipe\DiscreteBfx]] then clock = clock + 500; return nil, "no such file" end
  return realOpen(arg[2], mode)
end
for name, send in pairs(senders) do
  eq(send(), true, name .. ": two requests on one io.open connection")
end
local lineIo, whyIo, nameIo = U.pipeRpcRaw('{"id":1,"cmd":"ping"}')
eq(lineIo, '{"id":1,"result":{"matches":[{"compiled":true,"address":"0x10"}],"ok":true}}',
   "the second answer, whole (" .. tostring(whyIo) .. ")")
eq(nameIo, "DiscreteBfx", "over the legacy name")
io.open = realOpen

out(string.format("OK: %d Lua checks passed", passed))
'''


def serve_pipe(name: str) -> None:
    """Answer PIPE_INSTANCES clients on the named pipe, line by line, until each hangs up.

    A real pipe, because the rules for mixing reads and writes on one stream are the C
    runtime's: a Lua mock of io.open would accept what the runtime refuses."""
    def serve(handle: int) -> None:
        try:
            try:
                _winapi.ConnectNamedPipe(handle, False)
            except OSError as e:
                if e.winerror != ERROR_PIPE_CONNECTED:
                    raise
            pending = b""
            while True:
                pending += _winapi.ReadFile(handle, 4096)[0]
                while b"\n" in pending:
                    line, pending = pending.split(b"\n", 1)
                    _winapi.WriteFile(handle, HANDSHAKE_ANSWER if b'"handshake"' in line else REQUEST_ANSWER)
        except OSError:
            pass  # the client hung up
        finally:
            _winapi.CloseHandle(handle)

    for _ in range(PIPE_INSTANCES):
        handle = _winapi.CreateNamedPipe(name, _winapi.PIPE_ACCESS_DUPLEX, _winapi.PIPE_WAIT,
                                         PIPE_INSTANCES, 4096, 4096, 0, 0)
        threading.Thread(target=serve, args=(handle,), daemon=True).start()


def transport_of(name: str) -> str:
    text = (REPO_ROOT / "scripts" / name).read_text(encoding="utf-8")
    begin, end = text.index("-- ---------- Pipe transport: BEGIN"), text.index("-- ---------- Pipe transport: END")
    return text[begin:end]


def transports_differ() -> bool:
    copies = {name: transport_of(name) for name in ("discrete_utils.lua", "unity_invoke.lua", "unity_symbols.lua")}
    reference = copies["discrete_utils.lua"]
    for name, text in copies.items():
        if text != reference:
            print(f"FAIL: the pipe transport in {name} differs from discrete_utils.lua's", file=sys.stderr)
            return True
    return False


def main() -> int:
    if transports_differ():
        return 1
    lua_bin = ce_lua53_host.ready_host()
    if lua_bin is None:
        print("SKIP: no Cheat Engine install found, so there is no Lua 5.3 VM to run on", file=sys.stderr)
        return 2

    with tempfile.NamedTemporaryFile(mode="w", suffix=".lua", encoding="utf-8", delete=False) as tf:
        tf.write(LUA_HARNESS)
        harness_path = Path(tf.name)

    try:
        # A profile of its own: this machine's dll-dir.txt would answer the lookups.
        with tempfile.TemporaryDirectory() as profile:
            # Not the DLL's own name: a game may be serving that one.
            pipe = rf"\\.\pipe\discrete-lua-test-{os.getpid()}"
            serve_pipe(pipe)
            proc = subprocess.run(
                [str(lua_bin), str(harness_path), (REPO_ROOT / "scripts").as_posix(), pipe],
                env={**os.environ, "LOCALAPPDATA": profile},
                capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
                timeout=120,  # io.open has none, so an unanswered read would hang the build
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
