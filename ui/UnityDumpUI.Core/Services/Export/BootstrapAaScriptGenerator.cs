// BootstrapAaScriptGenerator.cs — the bridge bootstrap AA script.
//
// Builds the "Load Discrete Bridge" Auto-Assembler script that the
// "Inject Discrete Bridge" Tools-menu action pushes into CE via
// AobMakerBridge.CreateAAScriptAsync (after the InjectTableFile
// calls). End-users see a single checkbox in CE's
// address list — toggling it loads the entire Discrete bridge.
//
// The generated [ENABLE] block:
//   1. Reads each embedded file out of the CT via findTableFile +
//      Stream.copyFrom (the canonical CE pattern). A missing or unparsable
//      file refuses the enable.
//   2. Runs unity_dump.lua, which loads discrete_utils.lua from the table,
//      detects the backend, injects the DLL unless it is mapped, starts the
//      pipe, checks that the pipe answers for THIS game, and returns its
//      outcome.
//   3. Raises an error for a failed outcome, so CE does not tick the entry.
//   4. Sets _G.discrete_bridgeLoaded to the process id it verified. Every
//      enable runs the whole of it again: CE unticks all entries without
//      running [DISABLE] when it opens another process, so a remembered
//      "already loaded" proves nothing.
//
// The generated [DISABLE] block undoes only what this entry started:
// _G.discrete_bridgeOwners maps a process id to the memory record that brought
// the pipe up there (it injected the DLL or revived one discreteShutdown() had
// parked). When that is this record and this process, it calls
// discreteShutdown() (defined by unity_dump.lua), which stops the DLL's pipe
// server + removes its runtime_invoke hook, leaving the DLL dormant but still
// mapped. A DLL that DiscreteUI or a proxy brought along is left alone;
// discreteShutdown() from the Lua Engine stops that one. There is intentionally
// NO full-FreeLibrary "unload" entry: unmapping a DLL that hooks the
// per-frame runtime_invoke can't be made crash-safe, so dormant is the
// only teardown we expose.
//
// Why a const string template:
//   * The lua body is essentially fixed. Only the file list (LoadOrder)
//     varies, and even that we bake in via a Lua list literal at build
//     time so the lua side and BridgeLuaResources.LoadOrder stay in sync
//     automatically (test pins they match).
//   * No dynamic generation = trivial to AOT-publish, trivial to test
//     (string contains assertions, no full lua parser required).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UnityDumpUI.Core.Services.Export;

public static class BootstrapAaScriptGenerator
{
    /// <summary>
    /// CE memory-record description for the bootstrap entry, passed
    /// to <c>AobMakerBridge.CreateAAScriptAsync</c>.
    /// Stable string: AOBMaker's own duplicate check compares nothing but the
    /// description, so it cannot tell an outdated script from a current one and is
    /// not asked for here.
    /// </summary>
    public const string EntryDescription = "Load Discrete Bridge";

    /// <summary>
    /// Build the AA script using <see cref="BridgeLuaResources.CoreFiles"/>
    /// as the file list.
    /// </summary>
    public static string Build() => Build(BridgeLuaResources.CoreFiles);

    /// <summary>
    /// Build with a caller-supplied file list — used by the feature-picker
    /// flow to emit a bootstrap that loads only the selected subset (the
    /// output of <see cref="BridgeLuaResources.ResolveFiles"/>). The list
    /// MUST contain <c>discrete_utils.lua</c> and <c>unity_dump.lua</c>;
    /// <see cref="BridgeLuaResources.CoreFiles"/> guarantees this.
    /// </summary>
    public static string Build(IReadOnlyList<string> fileNames)
    {
        if (fileNames is null || fileNames.Count == 0)
            throw new ArgumentException("fileNames must contain at least one file", nameof(fileNames));

        foreach (string required in new[] { "discrete_utils.lua", "unity_dump.lua" })
        {
            if (!fileNames.Contains(required, StringComparer.Ordinal))
                throw new ArgumentException($"fileNames must contain '{required}'", nameof(fileNames));
        }

        // Build the Lua list literal: { 'discrete_utils.lua', 'unity_dump.lua', ... }.
        var listLua = new StringBuilder();
        listLua.Append("{ ");
        for (int i = 0; i < fileNames.Count; ++i)
        {
            if (i > 0) listLua.Append(", ");
            listLua.Append('\'').Append(LuaText.Quoted(fileNames[i])).Append('\'');
        }
        listLua.Append(" }");

        return Template
            .Replace("__BRIDGE_FILES_LIST__",      listLua.ToString())
            .Replace("__ENTRY_DESCRIPTION__",     EntryDescription);
    }

    // The AA script template. Placeholders:
    //   __BRIDGE_FILES_LIST__   — Lua list literal of filenames to load.
    //   __ENTRY_DESCRIPTION__   — used in log lines for self-identification.
    //
    // Kept as a verbatim string (@"…") so the lua reads the same in
    // source as it does in the generated AA script.
    private const string Template = @"[ENABLE]
{$lua}
if syntaxcheck then return end
-- Reset the shared did-anything-fail flag so the close-tail below judges THIS
-- run (docs/lua-logging.md). Any failure path sets it true again.
_G.DISCRETE_HAD_ERROR = false

-- What an earlier run recorded counts only for its own process: CE unticks every
-- entry WITHOUT running [DISABLE] when it opens another one.
_G.discrete_bridgeLoaded = nil

-- Who started the pipe, per process: this table may hold several bridge entries,
-- and CE may switch between games that are both alive. A record is known by its ID
-- and its object, because IDs repeat from table to table.
local row = 'no record'
if memrec ~= nil then
  local ok, object = pcall(userDataToInteger, memrec)
  row = tostring(memrec.ID) .. ':' .. (ok and tostring(object) or '?')
end
if type(_G.discrete_bridgeOwners) ~= 'table' then _G.discrete_bridgeOwners = {} end

local BRIDGE_FILES = __BRIDGE_FILES_LIST__

-- An error makes CE refuse the tick and keeps the Lua Engine open.
local function refuse(why)
  _G.DISCRETE_HAD_ERROR = true
  error('[Discrete] __ENTRY_DESCRIPTION__: ' .. tostring(why), 0)
end

-- Read one CT-embedded file and return it as a parsed-but-not-yet-executed chunk.
local function loadEmbeddedChunk(name)
  local f = findTableFile(name)
  if not f then
    refuse('missing embedded file ' .. name ..
           ' -- re-run ""Inject Discrete Bridge into CE Table"" from DiscreteUI')
  end
  local ss = createStringStream()
  f.Stream.Position = 0
  ss.copyFrom(f.Stream, f.Stream.Size)
  local code = ss.DataString
  ss.destroy()
  local fn, err = load(code, '@' .. name)
  if not fn then refuse('parse error in ' .. name .. ': ' .. tostring(err)) end
  return fn
end

-- unity_dump.lua runs the whole bridge start and returns its outcome. It loads
-- discrete_utils.lua out of the table itself, so that file is only checked here.
local outcome
for _, name in ipairs(BRIDGE_FILES) do
  local chunk = loadEmbeddedChunk(name)
  if name == 'unity_dump.lua' then
    outcome = chunk()
    if type(outcome) ~= 'table' then refuse('unity_dump.lua in this table is out of date') end
    -- Remembered even for a run that fails later: the pipe it started is up.
    if outcome.started then _G.discrete_bridgeOwners[outcome.pid] = row end
    if not outcome.ok then refuse(outcome.reason) end
  elseif name ~= 'discrete_utils.lua' then
    chunk()
  end
end

_G.discrete_bridgeLoaded = outcome.pid

-- Success is progress output: gated behind DEBUG so a clean load stays quiet.
if _G.DISCRETE_DEBUG == 1 then
  print(string.format('[Discrete] __ENTRY_DESCRIPTION__: ready -- %s / DLL build %s',
                      tostring(outcome.backend), tostring(outcome.build)))
end

-- Close CE's Lua Engine on a clean run so it stops covering CE (docs/lua-logging.md).
if _G.DISCRETE_DEBUG ~= 1 and not _G.DISCRETE_HAD_ERROR then
  synchronize(function() local e = getLuaEngine(); if e then e.Close() end end)
end

[DISABLE]
{$lua}
if syntaxcheck then return end
-- Reset the shared did-anything-fail flag so the close-tail below judges THIS
-- run (docs/lua-logging.md).
_G.DISCRETE_HAD_ERROR = false
local row = 'no record'
if memrec ~= nil then
  local ok, object = pcall(userDataToInteger, memrec)
  row = tostring(memrec.ID) .. ':' .. (ok and tostring(object) or '?')
end
local owners, pid = _G.discrete_bridgeOwners, getOpenedProcessID()
local owner = type(owners) == 'table' and owners[pid] or nil
-- Another entry that started this pipe still stands for it.
if owner == nil or owner == row then _G.discrete_bridgeLoaded = nil end
if owner == row then
  -- This entry brought the pipe up in this process, so it takes it down again:
  -- the DLL stays MAPPED but dormant (a full FreeLibrary unload of a DLL that
  -- hooks the per-frame runtime_invoke can't be made crash-safe). Re-enabling
  -- restarts the pipe without injecting again.
  local ok, res = false, 'discreteShutdown() is not defined'
  if type(discreteShutdown) == 'function' then ok, res = pcall(discreteShutdown) end
  if not ok or res == false then
    _G.DISCRETE_HAD_ERROR = true
    print('[Discrete] __ENTRY_DESCRIPTION__: discreteShutdown() failed -- '
          .. tostring(ok and 'DLL teardown returned false' or res))
  else
    owners[pid] = nil
    if _G.DISCRETE_DEBUG == 1 then
      print('[Discrete] __ENTRY_DESCRIPTION__: teardown -- pipe stopped, ready for reload')
    end
  end
elseif _G.DISCRETE_DEBUG == 1 then
  print('[Discrete] __ENTRY_DESCRIPTION__: the pipe was not started by this entry and keeps running; '
        .. 'discreteShutdown() stops it')
end

-- Close CE's Lua Engine on a clean run so it stops covering CE (docs/lua-logging.md).
if _G.DISCRETE_DEBUG ~= 1 and not _G.DISCRETE_HAD_ERROR then
  synchronize(function() local e = getLuaEngine(); if e then e.Close() end end)
end
";
}
