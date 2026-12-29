-- find_in_node.lua — the Find entry of a CE XML export (CeFindScriptGenerator) on a model
-- of CE's address list, on Cheat Engine's Lua VM. Started by CeLuaVmTests:
--
--   find_in_node.lua <the script's file>
--
-- The model has what the script touches: a memory record's Value, Type, Count, Child[],
-- Parent, IsGroupHeader, drop-down list, Active and Collapsed, and the address list's
-- selection and tree view.

local path = arg[1]
local out = print
local passed = 0
local function check(cond, msg)
  if not cond then out("FAIL: " .. tostring(msg) .. "\n" .. debug.traceback()); os.exit(1) end
  passed = passed + 1
end
local function eq(got, want, msg)
  check(got == want, string.format("%s: got %s, want %s", msg, tostring(got), tostring(want)))
end

local f = assert(io.open(path, "rb")); local text = f:read("*a"); f:close()

-- The [ENABLE] {$lua} block, as CE hands it over.
local function enableBlock(s)
  local lines, inEnable, inLua = {}, false, false
  for line in (s .. "\n"):gmatch("(.-)\r?\n") do
    local l = line:match("^%s*(.-)%s*$")
    if l:upper() == "[ENABLE]" then inEnable = true
    elseif l:upper() == "[DISABLE]" then inEnable = false
    elseif inEnable and l:lower() == "{$lua}" then inLua = true
    elseif inEnable and l:lower() == "{$asm}" then inLua = false
    elseif inEnable and inLua then lines[#lines + 1] = line end
  end
  return "local syntaxcheck,memrec=...\n" .. table.concat(lines, "\n")
end
local chunk = assert(load(enableBlock(text), "=find"))

-- ---------------------------------------------------------------- CE model
local printed, engineClosed, messages, answers, queried = {}, 0, {}, {}, 0
print = function(...)
  local t = {}
  for i = 1, select("#", ...) do t[i] = tostring((select(i, ...))) end
  printed[#printed + 1] = table.concat(t, "\t")
end
getLuaEngine = function() return { Close = function() engineClosed = engineClosed + 1 end } end
synchronize = function(fn) return fn() end
showMessage = function(m) messages[#messages + 1] = m end
inputQuery = function(caption, prompt, initial)
  queried = queried + 1
  return table.remove(answers, 1)
end
vtAutoAssembler = 11

local objects, nextObject = {}, 0x1000
userDataToInteger = function(u) return objects[u] end

local timers = {}
local pump
createTimer = function(_, enabled)
  local t = { Enabled = enabled ~= false, Interval = 1000 }
  t.destroy = function() t.dead = true end
  timers[#timers + 1] = t
  return t
end
pump = function()
  for _, t in ipairs({ table.unpack(timers) }) do
    if not t.dead and t.Enabled and t.OnTimer then t.OnTimer(t) end
  end
end

local all, selected, shownNode, nextId = {}, nil, nil, 1
local function record(desc, props)
  local r = props or {}
  r.Description, r.ID, r.Type = desc, nextId, r.Type or 0
  r.Active, r.Collapsed, r.IsGroupHeader = false, true, r.IsGroupHeader or false
  r.kids = {}
  r.Child = setmetatable({}, { __index = function(_, i) return r.kids[i + 1] end })
  nextId = nextId + 1
  objects[r] = nextObject; nextObject = nextObject + 0x10
  all[#all + 1] = r
  return setmetatable(r, { __index = function(t, k)
    if k == "Count" then return #rawget(t, "kids") end
    return nil
  end })
end
local function add(parent, child) child.Parent = parent; parent.kids[#parent.kids + 1] = child; return child end
local function group(desc) return record(desc, { IsGroupHeader = true }) end
local function leaf(desc, value, extra)
  local r = record(desc, extra)
  r.Value = value
  return r
end
local function dropDown(r, pairs)
  local values, names = {}, {}
  for i, p in ipairs(pairs) do values[i - 1], names[i - 1] = p[1], p[2] end
  r.DropDownCount, r.DropDownValue, r.DropDownDescription = #pairs, values, names
  return r
end

local list = {
  setSelectedRecord = function(r) selected = r end,
  getMemoryRecordByID = function(id) for _, r in ipairs(all) do if r.ID == id then return r end end end,
  List = {},
}
setmetatable(list.List, { __index = function(_, k)
  if k == "Selected" and selected ~= nil then
    return { makeVisible = function() shownNode = selected end }
  end
end })
getAddressList = function() return list end

-- ---------------------------------------------------------------- the table
local outer = group("ToolLiquids")
local root = add(outer, group("savedData"))
add(root, leaf("_size", "3"))
local find = add(root, record("Find", { Type = vtAutoAssembler, Script = text }))
local items = add(root, group("_items"))
local s0 = add(items, group("[0]"))
add(s0, record("inner Find", { Type = vtAutoAssembler, Value = "Bonetown" }))
local s0name = add(s0, leaf("Name", "Bonetown"))
local s0kind = add(s0, dropDown(leaf("Kind", "0"), { { "0", "HeartPiece" }, { "1", "Silk" } }))
local s1 = add(items, group("[1]"))
local s1name = add(s1, leaf("Name", "テスト村"))
local s1note = add(s1, leaf("Note", "漢字 Note"))
add(s1, group("empty group"))
local s2 = add(items, group("[2]"))
add(s2, leaf("Name", "??"))

local function reset()
  printed, engineClosed, messages, selected, shownNode, queried = {}, 0, {}, nil, nil, 0
  timers = {}
  for _, r in ipairs(all) do r.Active, r.Collapsed = false, true end
end

-- A tick with the mouse: CE runs the script inside the mouse-down, and the tree view then
-- selects the clicked row. Timers run after that. `selected` is nil when the click's own
-- selection is still the last one.
local function run(answer, self)
  reset()
  answers = { answer }
  local ok, why = pcall(chunk, false, self or find)
  check(ok, "the script raised: " .. tostring(why))
  selected, shownNode = self or find, nil
  selected.Active = true
  pump()
  if selected == (self or find) then selected = nil end
end

-- ---------------------------------------------------------------- cases
run("bone")
eq(selected, s0name, "a part of a value finds the first record holding it")
eq(shownNode, s0name, "the list scrolls to it")
check(root.Active and items.Active and s0.Active, "every group from the collection down to it is ticked")
check(not root.Collapsed and not items.Collapsed and not s0.Collapsed, "and open")
check(not s1.Active, "a group not on the way stays as it was")
check(not outer.Active, "nothing above the collection is touched")
eq(queried, 1, "the text is asked for once")
eq(#messages, 0, "a hit shows no message")
eq(engineClosed, 1, "a clean run closes the Lua Engine")
eq(_G.DISCRETE_FIND_LAST, "bone", "the text is offered again next time")

run("BONETOWN")
eq(selected, s0name, "case does not matter")

run("heartpiece")
eq(selected, s0kind, "a drop-down item's name is part of the value")

run("テスト")
eq(selected, s1name, "Japanese text matches as typed")
run("漢字")
eq(selected, s1note, "Chinese text matches as typed")
run("note")
eq(selected, s1note, "the ASCII part of mixed text matches without case")

run("3")
eq(selected, nil, "the counter before the entry is not searched")
eq(#messages, 1, "a miss says so")
check(messages[1]:find("savedData", 1, true) and messages[1]:find('"3"', 1, true), "naming the collection and the text")
eq(engineClosed, 1, "a miss is no error")

run("?")
eq(selected, nil, "an unreadable value is not searched")

run(nil)
eq(selected, nil, "a cancelled dialog searches nothing")
eq(#messages, 0, "and says nothing")
run("")
eq(selected, nil, "nor does an empty text")

-- The game reallocated the list. CE has each group's address as it last computed it, and
-- reading CurrentAddress computes it from the parent's.
do
  local fresh = {}
  local path = { outer, root, items, s0 }
  for i, r in ipairs(path) do
    getmetatable(r).__index = function(t, k)
      if k == "Count" then return #rawget(t, "kids") end
      if k == "CurrentAddress" then
        if i == 1 or fresh[path[i - 1]] then fresh[r] = true end
        return 0
      end
    end
  end
  rawset(s0name, "Value", nil)
  getmetatable(s0name).__index = function(t, k)
    if k == "Count" then return 0 end
    if k == "Value" then return fresh[s0] and "Moss Grotto" or "Bonetown" end
  end
  run("grotto")
  eq(selected, s0name, "every group on the way is recomputed, from the top, before its values are read")
  rawset(s0name, "Value", "Bonetown")
end

-- The record is deleted before the timer runs.
do
  local set = list.setSelectedRecord
  list.setSelectedRecord = function() error("access violation") end
  run("bone")
  eq(engineClosed, 1, "a hit that is gone by then is no error")
  list.setSelectedRecord = set
end

-- Moved out of every collection.
local loose = record("Find", { Type = vtAutoAssembler, Script = text })
run("bone", loose)
eq(queried, 0, "an entry with nothing to search asks for nothing")
eq(_G.DISCRETE_HAD_ERROR, true, "and fails")
check(printed[1] and printed[1]:find("Find:", 1, true), "printing why")
eq(engineClosed, 0, "keeping the Lua Engine open")

-- The shared functions: defined once, again by a newer entry.
local mine = function() return s1name end
_G.DiscreteFindAfter = mine
run("bone")
eq(selected, s1name, "a defined current version is not defined again")
_G.DISCRETE_FIND_V = 0
run("bone")
eq(selected, s0name, "an older version is replaced")
check(_G.DiscreteFindAfter ~= mine, "by the entry's own")

-- The entry unticks itself so it can be ticked again.
find.Active = true
run("bone")
eq(find.Active, false, "the entry unticks itself")
for _, t in ipairs(timers) do check(t.dead, "no timer is left behind") end

out("OK: " .. passed .. " checks")
