-- address_list.lua — generated cheat-table entries on a model of CE's address list,
-- on Cheat Engine's Lua VM. Started by CeLuaVmTests:
--
--   address_list.lua <dir holding the scripts>
--
-- The model follows TMemoryRecord.setActive of CE 7.5 (MemoryRecordUnit.pas):
--   if state = fActive then exit            an untick from inside [ENABLE] ends here
--   if processingThread <> nil then exit    so does one while an async entry runs
--   if autoassemble(script, ...) then fActive := state
-- and what drops entries without running [DISABLE]: opening another process
-- (disableAllWithoutExecute), opening another table, deleting an entry.

local dir = arg[1]
local out = print
local passed = 0
local function check(cond, msg)
  if not cond then out("FAIL: " .. tostring(msg) .. "\n" .. debug.traceback()); os.exit(1) end
  passed = passed + 1
end
local function eq(got, want, msg)
  check(got == want, string.format("%s: got %s, want %s", msg, tostring(got), tostring(want)))
end
local function script(name)
  local f = assert(io.open(dir .. "/" .. name, "rb"), name)
  local s = f:read("*a"); f:close(); return s
end

-- ---------------------------------------------------------------- CE model
local printed, engineClosed = {}, 0
print = function(...)
  local t = {}
  for i = 1, select("#", ...) do t[i] = tostring((select(i, ...))) end
  printed[#printed + 1] = table.concat(t, "\t")
end
getLuaEngine = function() return { Close = function() engineClosed = engineClosed + 1 end } end
synchronize = function(fn) return fn() end
vtAutoAssembler = 11
findTableFile = function() return nil end

-- User-defined symbols. Names are compared without case, and Lua and the assembler
-- share one list.
local symbols = {}
registerSymbol = function(n, a, donotsave)
  check(donotsave == true, "a symbol is not saved into the table")
  symbols[n:lower()] = a
  return true
end
unregisterSymbol = function(n) symbols[n:lower()] = nil end
getAddressSafe = function(n) return symbols[n:lower()] end

local timers = {}
createTimer = function(_, enabled)
  local t = { Enabled = enabled ~= false, Interval = 1000 }
  t.destroy = function() t.dead = true end
  timers[#timers + 1] = t
  return t
end
local function liveTimers()
  local n = 0
  for _, t in ipairs(timers) do if not t.dead then n = n + 1 end end
  return n
end
local function pump()
  for _, t in ipairs({ table.unpack(timers) }) do
    if not t.dead and t.Enabled and t.OnTimer then t.OnTimer(t) end
  end
end

local records, nextObject = {}, 0x1000
local running = nil        -- set while an async entry's worker is "still there"
local aobFound = true
local address = 0x10000

-- What CE runs of a script for one direction: {$lua} chunks, then the assembler's
-- symbol directives, removals first.
local function autoassemble(rec, text, enable)
  local section, lua, asm, blocks, inLua = "both", nil, {}, {}, false
  for line in (text .. "\n"):gmatch("(.-)\r?\n") do
    local l = line:match("^%s*(.-)%s*$")
    if l:upper() == "[ENABLE]" then section, inLua = "enable", false
    elseif l:upper() == "[DISABLE]" then section, inLua = "disable", false
    elseif section == "both" or section == (enable and "enable" or "disable") then
      if l:lower() == "{$lua}" then inLua = true; blocks[#blocks + 1] = {}
      elseif l:lower() == "{$asm}" then inLua = false
      elseif inLua then table.insert(blocks[#blocks], line)
      else asm[#asm + 1] = l end
    end
  end
  for _, b in ipairs(blocks) do
    local chunk = assert(load("local syntaxcheck,memrec=...\n" .. table.concat(b, "\n"), "=entry"))
    local ok, e = pcall(chunk, false, rec)
    if not ok then printed[#printed + 1] = tostring(e); return false end
  end
  local scanned, add = {}, {}
  for _, l in ipairs(asm) do
    local name = l:match("^aobscanmodule%(([%w_]+),")
    if name then
      if not aobFound then return false end
      address = address + 0x100
      scanned[name] = address
    end
    local args = l:match("^registersymbol%(([^)]*)%)")
    if args then for n in args:gmatch("[%w_]+") do add[#add + 1] = n end end
    args = l:match("^unregistersymbol%(([^)]*)%)")
    if args then for n in args:gmatch("[%w_]+") do unregisterSymbol(n) end end
  end
  for _, n in ipairs(add) do symbols[n:lower()] = scanned[n] or 0x1 end
  return true
end

local state = {}    -- by record: what CE keeps behind its properties
local function newRecord(text, opts)
  opts = opts or {}
  local rec = {}
  local s = { active = false, ID = opts.id or (#records + 1), object = opts.object or nextObject, Script = text,
              Type = opts.type or vtAutoAssembler, async = opts.async }
  nextObject = nextObject + 0x100
  state[rec] = s
  setmetatable(rec, {
    __index = function(_, k)
      if s.freed then error("access to a freed record") end
      if k == "Active" then return s.active end
      if k == "AsyncProcessing" then return s.processing == true end
      return s[k]
    end,
    __newindex = function(_, k, v)
      if s.freed then error("access to a freed record") end
      check(k == "Active", "only Active is written")
      if v == s.active or s.processing then return end
      s.running = true
      if s.async then s.processing = true end
      local ok = autoassemble(rec, s.Script, v)
      if ok then s.active = v end
      if s.async and not s.slow then s.processing = false end
    end,
  })
  records[#records + 1] = rec
  return rec
end
userDataToInteger = function(r) return state[r].object end
getAddressList = function()
  return {
    Count = #records,
    getMemoryRecord = function(i) return records[i + 1] end,
    getMemoryRecordByID = function(id)
      for _, r in ipairs(records) do if state[r].ID == id then return r end end
      return nil
    end,
  }
end
local pid = 100
getOpenedProcessID = function() return pid end

local function drop(rec)
  for i, r in ipairs(records) do if r == rec then table.remove(records, i) end end
  state[rec].freed = true
end
local function openTable() while #records > 0 do drop(records[1]) end end
local function openProcess(newPid)
  pid = newPid
  for _, r in ipairs(records) do state[r].active = false end
end
local function fresh()
  openTable()
  symbols, timers, printed, engineClosed, aobFound, running, pid = {}, {}, {}, 0, true, nil, 100
  DISCRETE_HAD_ERROR = nil
  discrete_bridgeLoaded = pid
end

local refuse = {}
local function registrar(sym)
  if refuse[sym] then return false end
  return registerSymbol(sym, 0x7000, true)
end
discrete_mono_registerSymbolEx = registrar
registerMethodSymbol = registrar

-- ---------------------------------------------------------------- symbols of two entries
local SYM = script("symbol.txt")
local kinds = {}
for _, k in ipairs({ "mono", "jit", "aob", "aob_offset", "clipboard" }) do kinds[k] = script(k .. ".cea") end
-- What older versions wrote: they remove their symbol whoever else has it.
kinds.old_mono = "[ENABLE]\n{$lua}\nif syntaxcheck then return end\n_G.discrete_mono_registerSymbolEx('" .. SYM ..
                 "', '', 'C', 'M', {})\n[DISABLE]\n{$lua}\npcall(unregisterSymbol, '" .. SYM .. "')\n"
kinds.old_aob  = "[ENABLE]\n{$asm}\naobscanmodule(" .. SYM .. ", Game.dll, 48)\nregistersymbol(" .. SYM ..
                 ")\n[DISABLE]\n{$asm}\nunregistersymbol(" .. SYM .. ")\n"
kinds.old_list = (kinds.old_aob:gsub("registersymbol%(" .. SYM .. "%)", "registersymbol(other, " .. SYM .. " third)"))
local isOld = { old_mono = true, old_aob = true, old_list = true }

local function tick(rec, why)
  rec.Active = true
  check(rec.Active, (why or "tick") .. ": ticked; printed: " .. table.concat(printed, " | "))
  pump()
end
local function untick(rec) rec.Active = false; check(not rec.Active, "unticked") end
local function has(sym) return symbols[(sym or SYM):lower()] ~= nil end
local function leftovers()
  local names = {}
  for n in pairs(symbols) do names[#names + 1] = n end
  table.sort(names)
  return table.concat(names, ",")
end

for name, text in pairs(kinds) do
  fresh()
  local r = newRecord(text)
  tick(r, name)
  check(has(), name .. ": registers")
  untick(r)
  check(not has(), name .. ": removes it")
  if not isOld[name] then eq(leftovers(), "", name .. ": leaves nothing behind") end
end

for a, textA in pairs(kinds) do
  for b, textB in pairs(kinds) do
    if not isOld[a] then
      local why = a .. " unticked beside " .. b
      fresh()
      local ra, rb = newRecord(textA), newRecord(textB)
      tick(ra); tick(rb)
      untick(ra)
      check(has(), why .. ": the symbol stays")
      untick(rb)
      check(not has(), why .. ": and goes with the last entry")
      -- In the other order of ticking.
      fresh()
      ra, rb = newRecord(textA), newRecord(textB)
      tick(rb); tick(ra)
      untick(ra)
      check(has(), why .. ", ticked later: the symbol stays")
      untick(rb)
      check(not has(), why .. ", ticked later: and goes")
    end
  end
end

-- An anchor is shared like any symbol.
fresh()
local r1, r2 = newRecord(kinds.aob_offset), newRecord(kinds.aob_offset)
tick(r1); tick(r2); untick(r1)
check(has(SYM .. "_aob"), "the anchor stays")
untick(r2)
eq(leftovers(), "", "and goes")

-- Three entries, one of them with a second symbol of its own.
fresh()
r1, r2 = newRecord(script("mono_two.cea")), newRecord(kinds.mono)
local r3 = newRecord(kinds.aob)
tick(r1); tick(r2); tick(r3)
local second = script("symbol2.txt")
check(has(second), "its own symbol")
untick(r1)
check(not has(second), "goes with it")
check(has(), "the shared one does not")
untick(r3); check(has(), "nor with the next"); untick(r2); check(not has(), "but with the last")

-- An entry that is ticked twice and unticked twice.
fresh()
r1, r2 = newRecord(kinds.mono), newRecord(kinds.mono)
tick(r1); untick(r1); tick(r1); tick(r2); untick(r1); untick(r2)
check(not has(), "ticks do not add up")

-- CE drops entries without [DISABLE].
fresh()
r1, r2 = newRecord(kinds.mono), newRecord(kinds.aob)
tick(r1); tick(r2)
openProcess(200)
discrete_bridgeLoaded = 200
tick(r1)
untick(r1)
check(not has(), "another process: what it unticked holds nothing")

fresh()
r1, r2 = newRecord(kinds.mono), newRecord(kinds.mono)
tick(r1); tick(r2)
drop(r2)
untick(r1)
check(not has(), "a deleted entry holds nothing")

fresh()
r1 = newRecord(kinds.mono)
tick(r1)
openTable()
r2 = newRecord(kinds.mono)
tick(r2); untick(r2)
check(not has(), "an entry of the table before holds nothing")

-- Only a ticked auto-assembler entry that registers the symbol counts.
for what, other in pairs({
  ["a hook at the symbol"]     = { "[ENABLE]\n" .. SYM .. "+3:\njmp newmem\n[DISABLE]\n" },
  ["an entry that removes it"] = { "[ENABLE]\n[DISABLE]\nunregistersymbol(" .. SYM .. ")\n" },
  ["a similar symbol"]         = { "[ENABLE]\nregistersymbol(" .. SYM .. "_2)\n[DISABLE]\n" },
  ["another verb"]             = { "[ENABLE]\nsymbolregister(" .. SYM .. ")\n[DISABLE]\n" },
  ["a value"]                  = { "registersymbol(" .. SYM .. ")", { type = 2 } },
}) do
  fresh()
  r1 = newRecord(kinds.aob)
  r2 = newRecord(other[1], other[2])
  state[r2].active = true
  tick(r1); untick(r1)
  check(not has(), what .. " does not hold it")
end
fresh()
r1 = newRecord(kinds.aob)
r2 = newRecord("[ENABLE]\nREGISTERSYMBOL( " .. SYM:upper() .. " )\n[DISABLE]\n")
state[r2].active = true
tick(r1); untick(r1)
check(has(), "case and spaces do not matter")

-- What an entry may look like, and what is found in it.
for what, other in pairs({
  ["a list"]               = "[ENABLE]\nregistersymbol(a, b\t" .. SYM .. " c)\n[DISABLE]\n",
  ["a nested call"]        = "[ENABLE]\n{$lua}\nprint(registerSymbol('" .. SYM .. "', 1, true))\n[DISABLE]\n",
  ["a call in a call"]     = "[ENABLE]\n{$lua}\nif ok(registerSymbol(\"" .. SYM .. "\", 1)) then end\n[DISABLE]\n",
  ["a member"]             = "[ENABLE]\n{$lua}\nmy.mono_registerSymbolEx( '" .. SYM .. "', '', '(' )\n[DISABLE]\n",
  ["a second registration"] = "[ENABLE]\nregistersymbol(x)\nregistersymbol(" .. SYM .. ")\n[DISABLE]\n",
}) do
  fresh()
  r1 = newRecord(kinds.aob)
  r2 = newRecord(other)
  state[r2].active = true
  tick(r1); untick(r1)
  check(has(), what .. " holds it")
end

-- The untick runs on CE's GUI thread: whatever the other entries hold, it is quick. The
-- mildest comes first, so that a scan that is not linear fails here and does not hang.
local K = 1024
for _, case in ipairs({
  { "a long word", "register symbol " .. ("a"):rep(24 * K) },
  { "a long word of the verb", ("register"):rep(3 * K) },
  { "verb and noun repeated", ("registersymbol"):rep(2 * K) },
  { "hex", "registersymbol" .. ("0123456789abcdef"):rep(2 * K) },
  { "blanks", "registersymbol" .. (" "):rep(24 * K) },
  { "words and blanks", ("register symbol  "):rep(2 * K) },
  { "open brackets", ("registersymbol("):rep(2 * K) },
  { "lists", ("registersymbol(a, b, c "):rep(1 * K) },
  { "quotes", ("registersymbol('"):rep(2 * K) },
  { "a long list", "registersymbol(" .. ("ab, "):rep(6 * K) },
  { "without the symbol", false },
}) do
  local what, filler = table.unpack(case)
  fresh()
  r1 = newRecord(kinds.aob)
  for _ = 1, 3 do
    r2 = newRecord(filler and filler .. "\n" .. SYM or ("registersymbol"):rep(2 * K))
    state[r2].active = true
  end
  tick(r1)
  local began = os.clock()
  untick(r1)
  local took = os.clock() - began
  check(took < 0.5, string.format("%s: three entries of 24 KB take %.2f s", what, took))
end

-- A registration that fails undoes its own, not another entry's.
fresh()
r1, r2 = newRecord(kinds.mono), newRecord(script("mono_two.cea"))
tick(r1)
refuse[second] = true
r2.Active = true
eq(r2.Active, false, "a failed registration refuses the tick")
check(has(), "and leaves the other entry's symbol")
refuse = {}
fresh()
refuse[second] = true
r2 = newRecord(script("mono_two.cea"))
r2.Active = true
check(not has(), "alone, it undoes what it registered")
refuse = {}

-- No record (the script editor's own run), and a CE without the list.
fresh()
check(autoassemble(nil, kinds.mono, true), "run without a record")
check(has(), "registers")
check(autoassemble(nil, kinds.mono, false), "disabled without a record")
check(not has(), "and removes")
fresh()
r1 = newRecord(kinds.mono)
tick(r1)
local realList = getAddressList
getAddressList = nil
untick(r1)
check(not has(), "without an address list the symbol is removed")
getAddressList = realList

-- ---------------------------------------------------------------- momentary entry
local CALL = script("call.cea")
local calls, result, raise, duringCall = 0, {}, nil, nil
callUnityMethod = function()
  calls = calls + 1
  if duringCall then duringCall() end
  if raise then error(raise) end
  return result
end
prettyPrint = function(r)
  if r.error then DISCRETE_HAD_ERROR = true; print("ERROR call failed: " .. r.error) else print("result") end
end
local function freshCall()
  fresh()
  calls, result, raise, duringCall = 0, {}, nil, nil
end

-- The reason for the timer: an untick from inside [ENABLE] changes nothing.
freshCall()
r1 = newRecord("[ENABLE]\n{$lua}\nmemrec.Active = false\n[DISABLE]\n")
r1.Active = true
eq(r1.Active, true, "an untick from inside [ENABLE] is ignored")

freshCall()
r1 = newRecord(CALL)
for round = 1, 3 do
  r1.Active = true
  eq(calls, round, "tick " .. round .. " makes the call")
  eq(r1.Active, true, "ticked by CE after the block")
  pump()
  eq(r1.Active, false, "then it unticks itself")
  eq(liveTimers(), 0, "once")
  pump()
  eq(calls, round, "which makes no call")
end
eq(engineClosed, 0, "the Lua Engine keeps the results")
eq(#printed, 3, "one line each")

-- A call that raises refuses the tick; one that reports an error unticks too.
freshCall()
r1 = newRecord(CALL)
raise = "pipe gone"
r1.Active = true
eq(r1.Active, false, "a call that raises leaves it unticked")
check(table.concat(printed, "\n"):find("pipe gone", 1, true) ~= nil, "with its message")
eq(liveTimers(), 0, "and nothing scheduled")
raise, result = nil, { error = "class not found" }
r1.Active = true
pump()
eq(r1.Active, false, "a call the game refused unticks")
check(table.concat(printed, "\n"):find("class not found", 1, true) ~= nil, "with its message")
eq(engineClosed, 0, "which stays visible")
eq(DISCRETE_HAD_ERROR, true, "and flagged")

-- Timers that run during the call cannot spend the untick.
freshCall()
r1 = newRecord(CALL)
duringCall = pump
r1.Active = true
pump()
eq(r1.Active, false, "message pumping during the call")

-- Another entry of the kind is not touched.
freshCall()
r1, r2 = newRecord(CALL), newRecord(CALL)
r1.Active = true
state[r2].active = true
pump()
eq(r1.Active, false, "this one")
eq(r2.Active, true, "not that one")

-- The user was faster.
freshCall()
r1 = newRecord(CALL)
r1.Active = true
r1.Active = false
pump()
eq(r1.Active, false, "unticked by hand")
eq(liveTimers(), 0, "and done")

-- The entry is gone when the timer fires, and another one has its ID, or even its place.
freshCall()
r1 = newRecord(CALL, { id = 7 })
r1.Active = true
drop(r1)
pump()
eq(liveTimers(), 0, "a deleted entry")
for what, opts in pairs({ ["another object"] = { CALL, { id = 7 } },
                          ["the same place"] = { kinds.mono, { id = 7, object = 0xABC0 } } }) do
  freshCall()
  r1 = newRecord(CALL, { id = 7, object = 0xABC0 })
  r1.Active = true
  openTable()
  r2 = newRecord(opts[1], opts[2])
  state[r2].active = true
  pump()
  eq(r2.Active, true, "a new entry with the ID, " .. what .. ", keeps its tick")
  eq(liveTimers(), 0, "and the timer is gone")
end

-- An async entry is still being processed when the timer fires first.
freshCall()
r1 = newRecord(CALL, { async = true })
state[r1].slow = true
r1.Active = true
pump(); pump()
eq(r1.Active, true, "CE ignores an untick while it processes")
eq(liveTimers(), 1, "so it waits")
state[r1].processing, state[r1].slow = false, false
pump()
eq(r1.Active, false, "and unticks afterwards")
eq(liveTimers(), 0, "once")
freshCall()
r1 = newRecord(CALL, { async = true })
state[r1].slow = true
r1.Active = true
for _ = 1, 500 do pump() end
eq(liveTimers(), 0, "but not for ever")

-- Without a record there is nothing to untick.
freshCall()
check(autoassemble(nil, CALL, true), "run without a record")
eq(calls, 1, "makes the call")
eq(liveTimers(), 0, "and schedules nothing")

out(string.format("OK: %d checks passed", passed))
