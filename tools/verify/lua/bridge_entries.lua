-- bridge_entries.lua — runs generated cheat-table entries (the "Load Discrete
-- Bridge" AA and the rows that depend on it) with the real scripts/*.lua on Cheat
-- Engine's Lua VM, under a mocked CE API. Started by CeLuaVmTests, which splits
-- the generated AA scripts into {$lua} blocks the way CE does:
--
--   bridge_entries.lua <scripts dir> <dir holding the blocks>
--
-- Block files: bootstrap.enable.lua / bootstrap.disable.lua / call.enable.lua /
-- monojit.enable.lua / register.enable.lua

local scriptsDir, blockDir = arg[1], arg[2]
local out = print
local passed = 0
local function check(cond, msg)
  if not cond then out("FAIL: " .. tostring(msg) .. "\n" .. debug.traceback()); os.exit(1) end
  passed = passed + 1
end
local function eq(got, want, msg)
  check(got == want, string.format("%s: got %s, want %s", msg, tostring(got), tostring(want)))
end
local function readFile(path)
  local f = assert(io.open(path, "rb"), path)
  local s = f:read("*a"); f:close(); return s
end

-- ---------------------------------------------------------------- CE mocks
local printed = {}
print = function(...)
  local t = {}
  for i = 1, select("#", ...) do t[i] = tostring((select(i, ...))) end
  printed[#printed + 1] = table.concat(t, "\t")
end
local engineClosed = 0
getLuaEngine = function() return { Close = function() engineClosed = engineClosed + 1 end } end
synchronize = function(fn) return fn() end
local clock = 0
getTickCount = function() return clock end
sleep = function(ms) clock = clock + ms end

-- Table files. A stream keeps its position between reads, as CE's does.
local tableFiles = {}
findTableFile = function(name)
  local data = tableFiles[name]
  if data == nil then return nil end
  local f = tableFiles["\0" .. name]
  if f == nil or f.data ~= data then
    f = { data = data, Stream = { Size = #data, Position = 0, data = data } }
    tableFiles["\0" .. name] = f
  end
  return f
end
createStringStream = function()
  local ss = { DataString = "" }
  ss.copyFrom = function(stream, n)
    if stream.Position + n > stream.Size then error("Stream read error") end
    ss.DataString = ss.DataString .. stream.data:sub(stream.Position + 1, stream.Position + n)
    stream.Position = stream.Position + n
  end
  ss.destroy = function() end
  return ss
end

-- One opened process and what its DLL and the pipe say.
local ADDR = { Discrete_StartPipe = 1, Discrete_GetBuildNumber = 2, Discrete_IsPipeListening = 3,
               Discrete_Shutdown = 4, Discrete_IsLegacyPipeListening = 5 }
local P          -- the opened process
local procs = {} -- every process of a test, by id
local pipeOwner  -- the process the legacy pipe name leads to, or nil
local injected, injectResult
-- `old`: a DLL that has no pipe of its own and sends no process id.
-- `ownTaken`: another program created this process's own pipe name first.
local function process(pid, opts)
  local p = { pid = pid, exe = "Game" .. pid .. ".exe", backend = "IL2CPP", build = 1600, ptr = 8,
              mapped = false, running = false, shutdowns = 0 }
  for k, v in pairs(opts or {}) do p[k] = v end
  procs[pid] = procs[pid] or p
  return p
end
getOpenedProcessID = function() return P and P.pid or 0 end
targetIs64Bit = function() return P.ptr == 8 end
getCheatEngineDir = function() return "C:\\CE\\" end
enumModules = function()
  if P == nil then return {} end
  local mods = { { Name = P.exe, Address = 0x400000 } }
  mods[#mods + 1] = { Name = P.backend == "IL2CPP" and "GameAssembly.dll" or "mono-2.0-bdwgc.dll", Address = 1 }
  if P.mapped then mods[#mods + 1] = { Name = "Discrete-" .. P.backend .. ".dll", Address = 2 } end
  return mods
end
fileExists = function(path) return path:find("Discrete-", 1, true) ~= nil end
injectDLL = function()
  injected = injected + 1
  if injectResult == false then return false, "no access" end
  P.mapped = true
  P.running = true
  if pipeOwner == nil then pipeOwner = P end
  return true
end
getAddress = function(n)
  if not (P and P.mapped) then error("unknown symbol " .. n) end
  if n == "Discrete_IsLegacyPipeListening" and P.old then error("unknown symbol " .. n) end
  return ADDR[n]
end
executeCodeEx = function(_, _, addr)
  if addr == 1 then
    P.running = true
    if pipeOwner == nil then pipeOwner = P end
    return 0
  elseif addr == 2 then return P.build
  elseif addr == 3 then
    if P.old then return (P.running and pipeOwner == P) and 1 or 0 end
    return (P.running and not P.ownTaken) and 1 or 0
  elseif addr == 5 then return (P.running and pipeOwner == P) and 1 or 0
  elseif addr == 4 then
    P.shutdowns = P.shutdowns + 1
    P.running = false
    if pipeOwner == P then pipeOwner = nil end
    return 0
  end
end
local deafPipe = false
local legacyOpened = 0
connectToPipe = function(name)
  local q = nil
  if name == "DiscreteBfx" then
    q = pipeOwner
  else
    q = procs[tonumber(name:match("^DiscreteBfx_(%d+)$"))]
    if q ~= nil and (q.old or not q.running or q.ownTaken) then q = nil end
  end
  if q == nil or deafPipe then clock = clock + 4000; return nil end
  if name == "DiscreteBfx" then legacyOpened = legacyOpened + 1 end
  local pos = 0
  local resp = string.format('{"id":0,"result":{"assemblies_count":5,"backend":"%s","build":%d,"commands":["a"],' ..
    '"game_build_id":"x","game_module":"%s","game_pointer_size":%d,%s"protocol":1}}\n', q.backend, q.build, q.exe, q.ptr,
    q.old and "" or '"pid":' .. q.pid .. ',')
  return {
    writeString = function(s) pos = 0; return #s end,
    readByte = function() pos = pos + 1; if pos > #resp then return nil end; return resp:byte(pos) end,
    destroy = function() end,
  }
end

-- Run one block as CE does: a chunk of its own, called with (syntaxcheck, memrec).
local function block(name)
  local src = readFile(blockDir .. "/" .. name)
  return assert(load("local syntaxcheck,memrec=...\n" .. src, "=" .. name))
end
local ROW1, ROW2 = { ID = 1 }, { ID = 2 }
local objects = { [ROW1] = 0x1000, [ROW2] = 0x2000 }
userDataToInteger = function(o) return objects[o] end
local function run(name, memrec)
  printed, engineClosed = {}, 0
  local ok, e = pcall(block(name), false, memrec or ROW1)
  return ok, ok and "" or tostring(e), table.concat(printed, "\n")
end
local function fresh()
  for _, g in ipairs({ "discrete_bridgeLoaded", "discrete_bridgeOwners", "discrete_parked", "discrete_loadedFiles",
                       "discrete_manualMappedPid", "discreteShutdown", "callUnityMethod", "registerMethodSymbol",
                       "discrete_mono_registerSymbolEx", "DISCRETE_HAD_ERROR", "DISCRETE_DEBUG" }) do
    rawset(_G, g, nil)
  end
  tableFiles = { ["discrete_utils.lua"] = readFile(scriptsDir .. "/discrete_utils.lua"),
                 ["unity_dump.lua"]     = readFile(scriptsDir .. "/unity_dump.lua") }
  P, pipeOwner, injected, injectResult, deafPipe = nil, nil, 0, true, false
  procs, legacyOpened = {}, 0
end
local function refused(why, ...)
  local ok, e, text = run("bootstrap.enable.lua")
  eq(ok, false, why .. ": the enable is refused")
  eq(rawget(_G, "discrete_bridgeLoaded"), nil, why .. ": the flag is not set")
  eq(rawget(_G, "DISCRETE_HAD_ERROR"), true, why .. ": an error is flagged")
  eq(engineClosed, 0, why .. ": the Lua Engine stays open")
  for _, want in ipairs({ ... }) do
    check((e .. "\n" .. text):find(want, 1, true) ~= nil, why .. ": says '" .. want .. "' in: " .. e .. "\n" .. text)
  end
end
local function owned(pid) return (discrete_bridgeOwners or {})[pid] ~= nil end
local function enabled(why, memrec)
  local ok, e, text = run("bootstrap.enable.lua", memrec)
  check(ok, why .. ": " .. e .. "\n" .. text)
  eq(rawget(_G, "discrete_bridgeLoaded"), P.pid, why .. ": the flag names the process")
  eq(text, "", why .. ": quiet")
  check(engineClosed > 0, why .. ": the Lua Engine is closed")
end

-- ---------------------------------------------------------------- bridge entry
fresh()
refused("no process", "No process attached")

fresh()
P = process(10)
enabled("fresh inject")
eq(injected, 1, "fresh inject: one injection")
check(owned(10), "fresh inject: the entry owns the pipe")
enabled("tick again in the same process")
eq(injected, 1, "tick again: no second injection")
check(owned(10), "tick again: still the owner")
check((run("bootstrap.disable.lua")), "untick")
eq(P.shutdowns, 1, "untick: the owner stops the pipe")
check(not owned(10), "untick: ownership ends")
eq(discrete_bridgeLoaded, nil, "untick: the flag is cleared")
check((run("bootstrap.disable.lua")), "untick twice")
eq(P.shutdowns, 1, "untick twice: nothing more to stop")
enabled("tick after untick")
eq(injected, 1, "tick after untick: the mapped DLL is revived, not injected")
check(owned(10), "tick after untick: the reviver owns the pipe")

-- CE unticks without [DISABLE] when another process is opened.
pipeOwner = nil
P = process(11)
enabled("the game was restarted")
eq(injected, 2, "the game was restarted: the DLL is injected again")
check(owned(11), "the game was restarted: new owner")

-- The flag must not outlive a process either when the new one cannot be served.
P = process(12)
pipeOwner = nil
injectResult = false
refused("restart, injection fails", "injectDLL failed", "no access")
check(not owned(12), "restart, injection fails: nothing is owned")

fresh()
P = process(20, { mapped = true, running = true })
pipeOwner = P
enabled("a proxy brought the DLL")
eq(injected, 0, "a proxy brought the DLL: no injection")
check(not owned(20), "a proxy brought the DLL: not the owner")
check((run("bootstrap.disable.lua")), "untick beside a proxy")
eq(P.shutdowns, 0, "untick beside a proxy: the pipe is left alone")
eq(DISCRETE_HAD_ERROR, false, "untick beside a proxy: no error")
eq(discreteShutdown(), true, "discreteShutdown() stops it")
eq(P.shutdowns, 1, "explicitly")

-- A stopped pipe that somebody else starts is not ours any more.
fresh()
P = process(21)
enabled("own pipe")
eq(discreteShutdown(), true, "explicit stop")
check(not owned(21), "explicit stop ends ownership")
P.running, pipeOwner = true, P
enabled("someone else restarted the pipe")
check((run("bootstrap.disable.lua")), "untick")
eq(P.shutdowns, 1, "their pipe is left alone")

-- Two bridge entries in one table.
fresh()
P = process(24)
enabled("first entry", ROW1)
enabled("second entry", ROW2)
check((run("bootstrap.disable.lua", ROW2)), "untick the second")
eq(P.shutdowns, 0, "untick the second: the first one's pipe is left alone")
eq(discrete_bridgeLoaded, 24, "untick the second: and stays usable for the rows")
check((run("bootstrap.disable.lua", ROW1)), "untick the first")
eq(P.shutdowns, 1, "untick the first: its own pipe is stopped")

-- The same ID in another table is another entry.
fresh()
P = process(25)
enabled("an entry", ROW1)
local sameId = { ID = 1 }
objects[sameId] = 0x3000
enabled("an entry of another table", sameId)
check((run("bootstrap.disable.lua", sameId)), "untick it")
eq(P.shutdowns, 0, "untick it: the first table's pipe is left alone")

-- Two games that are both alive: switching back keeps what each one's entry started.
fresh()
local gameA, gameB = process(26), process(27)
P = gameA
enabled("game A")
pipeOwner = nil
P = gameB
enabled("game B")
pipeOwner = gameA
P = gameA
enabled("back to game A")
check((run("bootstrap.disable.lua")), "untick in game A")
eq(gameA.shutdowns, 1, "untick in game A: its pipe is stopped")
eq(gameB.shutdowns, 0, "untick in game A: not game B's")
P = gameB
check((run("bootstrap.disable.lua")), "untick in game B")
eq(gameB.shutdowns, 1, "untick in game B: its own")

-- A proxy's server that does not hold the name yet (still starting, or waiting for
-- another game) is not started by this entry.
for what, isRunning in pairs({ ["still starting"] = false, ["waiting for the name"] = true }) do
  fresh()
  P = process(28, { mapped = true, running = isRunning })
  P.old = true
  if isRunning then
    local other, exec, asked = process(98, { old = true }), executeCodeEx, 0
    pipeOwner = other
    executeCodeEx = function(a, b, addr)
      if addr == 3 then
        asked = asked + 1
        if asked == 6 or asked == 2 then pipeOwner = P end
      end
      return exec(a, b, addr)
    end
    enabled("a proxy's server " .. what)
    executeCodeEx = exec
  else
    enabled("a proxy's server " .. what)
  end
  check(not owned(28), "a proxy's server " .. what .. ": not owned")
  check((run("bootstrap.disable.lua")), "untick")
  eq(P.shutdowns, 0, "a proxy's server " .. what .. ": left alone")
end

-- Unticking with another process open must not touch that one.
fresh()
P = process(22)
enabled("first game")
local first = P
P = process(23, { mapped = true, running = true })
check((run("bootstrap.disable.lua")), "untick after a switch")
eq(P.shutdowns + first.shutdowns, 0, "untick after a switch: nothing is stopped")

fresh()
P = process(30)
injectResult = false
refused("injection failed", "injectDLL failed")
check(not owned(30), "injection failed: nothing is owned")

fresh()
P = process(31, { old = true })
pipeOwner = process(99, { old = true, running = true })
refused("another game owns the pipe", "Pipe name conflict")

-- With a pipe of its own, a game does not care who has the legacy name.
for what, opts in pairs({ ["an older game"] = { old = true }, ["a newer game"] = {} }) do
  fresh()
  P = process(35)
  opts.running = true
  pipeOwner = process(99, opts)
  enabled(what .. " owns the legacy name")
  eq(legacyOpened, 0, what .. " owns the legacy name: which is not opened")
  check(owned(35), what .. " owns the legacy name: the entry owns its pipe")
  check((run("bootstrap.disable.lua")), "untick")
  eq(P.shutdowns, 1, "untick: its own pipe is stopped")
  eq(pipeOwner.shutdowns, 0, "untick: not the other game's")
end

fresh()
P = process(36, { ownTaken = true })
refused("a foreign server on the own name", "DiscreteBfx_36", "held by another process")

-- An old DLL from before the pipe per process keeps working alone.
fresh()
P = process(37, { old = true })
enabled("an older DLL alone")
check(legacyOpened > 0, "an older DLL alone: over the legacy name")

-- The DLL cannot say whose pipe it is: the handshake has to.
for what, other in pairs({ ["another game"]    = { exe = "Other.exe" },
                           ["another backend"] = { backend = "Mono" },
                           ["another bitness"] = { ptr = 4 },
                           ["another build"]   = { build = 1500 } }) do
  fresh()
  P = process(32, { old = true })
  local q = process(32, { old = true })
  for k, v in pairs(other) do q[k] = v end
  pipeOwner = q
  local realExec = executeCodeEx
  executeCodeEx = function(a, b, addr)
    if addr == 3 then return nil, "no export" end
    return realExec(a, b, addr)
  end
  refused("handshake from " .. what, "another process")
  executeCodeEx = realExec
end

fresh()
P = process(33)
deafPipe = true
refused("the pipe does not answer", "handshake failed")
check(owned(33), "the pipe does not answer: what was started is remembered")
deafPipe = false
enabled("it answers now")
check((run("bootstrap.disable.lua")), "untick")
eq(P.shutdowns, 1, "and is stopped by the entry that started it")

fresh()
P = process(34)
tableFiles["unity_dump.lua"] = "-- an old one\n"
refused("an old unity_dump.lua", "out of date")
tableFiles["unity_dump.lua"] = nil
refused("a missing file", "missing embedded file unity_dump.lua")
tableFiles["unity_dump.lua"] = "this is not lua"
refused("a broken file", "parse error in unity_dump.lua")

-- Another script's `utils`, and the copy an earlier table left behind.
fresh()
P = process(40)
local foreign = { theirs = true }
package.loaded["utils"] = foreign
package.preload["utils"] = function() error("must not run") end
package.loaded["discrete_utils"] = { stale = true }
enabled("a foreign utils module")
eq(package.loaded["utils"], foreign, "it is left alone")
eq(package.loaded["discrete_utils"].stale, nil, "our module is the embedded one")
package.preload["utils"] = nil

-- A bridge entry saved by an older DiscreteUI preloads 'utils' from its own table
-- file and runs the re-embedded unity_dump.lua.
fresh()
P = process(41)
tableFiles["utils.lua"] = "return { old = true }"
package.preload["utils"] = load(tableFiles["utils.lua"])
local outcome = load(tableFiles["unity_dump.lua"], "@unity_dump.lua")()
eq(outcome.ok, true, "an older bridge entry with the new unity_dump.lua")
package.preload["utils"] = nil

-- ---------------------------------------------------------------- dependent rows
createTimer = function() return { destroy = function() end } end
local HELPER = "_G.loads = (_G.loads or 0) + 1\n" ..
               "function callUnityMethod() return %d end\n" ..
               "function prettyPrint(r) _G.shown = r end\n" ..
               "function argString(s) return s end\n"
local function call()
  return run("call.enable.lua")
end
fresh()
P = process(50)
tableFiles["unity_invoke.lua"] = HELPER:format(1)
local ok, e = call()
check(not ok and e:find("Load Discrete Bridge", 1, true), "no bridge: refused")
discrete_bridgeLoaded = 49
ok, e = call()
check(not ok and e:find("Load Discrete Bridge", 1, true), "a bridge of another process: refused")
eq(DISCRETE_HAD_ERROR, true, "and flagged")
discrete_bridgeLoaded = 50
check(call(), "this process's bridge: runs")
eq(shown, 1, "the helper ran")
discrete_bridgeLoaded = true
check(call(), "an older bridge entry's flag is accepted")
eq(loads, 1, "an unchanged helper is loaded once")

tableFiles["unity_invoke.lua"] = HELPER:format(2)
check(call(), "a re-embedded helper")
eq(shown, 2, "replaces the loaded one")
eq(loads, 2, "by loading it once more")
discrete_loadedFiles = nil
function callUnityMethod() return 0 end
check(call(), "a helper nobody recorded (an older loader's)")
eq(shown, 2, "is replaced")
-- A script that runs its own older copy replaces the globals without a record.
load(HELPER:format(1))()
check(call(), "a copy somebody else ran later")
eq(shown, 2, "is replaced again")
tableFiles["unity_invoke.lua"] = nil
check(call(), "the file is gone but its functions are there")
callUnityMethod = nil
ok, e = call()
check(not ok and e:find("unity_invoke.lua missing from CT", 1, true), "the file is gone and so are they")
tableFiles["unity_invoke.lua"] = "syntax error here"
ok, e = call()
check(not ok and e:find("parse error in unity_invoke.lua", 1, true), "an unparsable file")

fresh()
P = process(51)
tableFiles["unity_symbols.lua"] = "function registerMethodSymbol(s) _G.regs = (_G.regs or 0) + 1; return true end"
ok, e = run("monojit.enable.lua")
check(not ok and e:find("Load Discrete Bridge", 1, true), "Mono JIT row without a bridge: refused")
discrete_bridgeLoaded = 51
check(run("monojit.enable.lua"), "Mono JIT row with the bridge")
check(regs > 0, "registers its symbols")

fresh()
P = process(52)
tableFiles["mono_registersymbol_helpers.lua"] =
  "function discrete_mono_registerSymbolEx() return false end\nprint_ = 1"
unregisterSymbol = function() end
ok = run("register.enable.lua")
eq(ok, false, "a failed registration refuses the row")

out(string.format("OK: %d checks passed", passed))
