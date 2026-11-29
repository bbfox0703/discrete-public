-- ============================================================
-- unity_dump.lua — main CE script: detect backend, inject DLL,
--                  start the JSON-RPC pipe server.
-- ============================================================
--
-- How to use:
--   1. Drop Discrete-Mono.dll + Discrete-IL2CPP.dll into
--      <CE-install>/discrete/  (alongside CE.exe), or run DiscreteUI.exe
--      once: it records where its own copies are.
--   2. In CE: File → Open Process → pick the Unity game.
--   3. Table → Show Cheat Table Lua Script (or Ctrl+Alt+L) → paste the
--      contents of this file → Execute Script.
--   4. Launch DiscreteUI.exe → Connect.
--
-- Banner output appears in CE's Lua console:
--   [Discrete] Backend: IL2CPP — DLL injected (build 99)
--   [Discrete] Pipe ready: \\.\pipe\DiscreteBfx_<pid>
-- Each game has a pipe of its own. A DLL from before that serves the legacy name
-- \\.\pipe\DiscreteBfx, and an error names the conflict when another process owns it.
--
-- The chunk RETURNS its outcome, for a caller that has to refuse a failed run:
--   { ok = bool, reason = string|nil, pid = int, backend = string|nil,
--     build = int|nil, started = bool }
-- `started` is true when this run brought the pipe server up (it injected the DLL,
-- or revived one that discreteShutdown() had parked), and stays true when a later
-- step failed.

-- discrete_utils.lua belongs to this file, so it is loaded from beside it: the
-- folder this chunk was loaded from, or the cheat table it came out of. Never
-- through require: CE's Lua state outlives a table, and package.loaded would hand
-- back the copy some earlier table brought along.
local UTILS = "discrete_utils.lua"

-- The chunk's own folder (the C runtime's encoding), or nil when it has no file:
-- pasted into the Lua Engine, or loaded out of a table under a bare name.
local function scriptDirectory()
    local src = debug and debug.getinfo and debug.getinfo(1, "S").source
    if type(src) ~= "string" or src:sub(1, 1) ~= "@" then return nil end
    return src:sub(2):match("(.*[\\/])")
end

local function utilsFromFile(dir)
    if dir == nil then return nil end
    local path = dir .. UTILS
    local f = io.open(path, "rb")
    if f == nil then return nil, "no file " .. path end
    f:close()
    return loadfile(path)
end

local function utilsFromTable()
    if type(findTableFile) ~= "function" then return nil, "no cheat table" end
    local f = findTableFile(UTILS)
    if f == nil then return nil, "no table file " .. UTILS end
    local ss = createStringStream()
    f.Stream.Position = 0
    ss.copyFrom(f.Stream, f.Stream.Size)
    local code = ss.DataString
    ss.destroy()
    return load(code, "@" .. UTILS)
end

local function ceDiscreteDir()
    if type(getCheatEngineDir) ~= "function" then return nil end
    local dir = getCheatEngineDir() .. "discrete\\"
    if not dir:find("[\128-\255]") then return dir end
    local ok, ansi = pcall(UTF8ToAnsi, dir)     -- io.open reads the ANSI code page
    return ok and ansi or dir
end

local thisDir = scriptDirectory()

local function loadUtils()
    local sources = { function() return utilsFromFile(thisDir) end, utilsFromTable,
                      function() return utilsFromFile(ceDiscreteDir()) end }
    local problems = {}
    for _, source in ipairs(sources) do
        local chunk, why = source()
        if chunk ~= nil then
            local ok, m = pcall(chunk)
            if ok and type(m) == "table" then return m end
            why = tostring(m)
        end
        if why ~= nil then problems[#problems + 1] = why end
    end
    return nil, problems
end

local U, loadProblems = loadUtils()
if U == nil then
    rawset(_G, "DISCRETE_HAD_ERROR", true)
    print("[Discrete] FATAL: " .. UTILS .. " not found alongside this script")
    for _, p in ipairs(loadProblems) do print("[Discrete]   " .. tostring(p)) end
    return { ok = false, reason = UTILS .. " not found", started = false }
end
U.scriptDir = thisDir
package.loaded["discrete_utils"] = U

-- ============================================================
-- Teardown
-- ============================================================

-- Process ids whose DLL discreteShutdown() parked in this CE session. The DLL
-- cannot say whether a server that does not hold the pipe name is stopped or still
-- starting, so only a server known to be stopped counts as revived by StartPipe.
local function parked()
    local t = rawget(_G, "discrete_parked")
    if type(t) ~= "table" then
        t = {}
        rawset(_G, "discrete_parked", t)
    end
    return t
end

--- Stop the DLL's pipe server + remove its runtime_invoke hook so the DLL
--- goes dormant, whoever started it. It STAYS mapped; re-enabling the bridge
--- restarts the pipe (main() detects the mapped module and just calls
--- StartPipe). This is the ONLY teardown we expose: a full FreeLibrary unload
--- of a DLL that hooks the per-frame runtime_invoke can't be made crash-safe
--- (the game main thread is almost always inside the detour at unmap time), so
--- we don't. Discrete_Shutdown internally stops + joins the pipe thread and
--- removes the MinHook detour, so one call is the whole teardown. Idempotent.
function discreteShutdown()
    local ok, err = pcall(function()
        U.callDLL("Discrete_Shutdown", "void")
    end)
    if ok then
        local pid = getOpenedProcessID and getOpenedProcessID() or 0
        parked()[pid] = true
        local owners = rawget(_G, "discrete_bridgeOwners")
        if type(owners) == "table" then owners[pid] = nil end
        if rawget(_G, "discrete_bridgeLoaded") == pid then rawset(_G, "discrete_bridgeLoaded", nil) end
        U.log("DLL shut down — pipe stopped, hooks removed (still mapped).")
        return true
    end
    U.err("discreteShutdown failed: %s", tostring(err))
    return false
end

--- true / false from the DLL; nil when it lacks Discrete_IsPipeListening or the
--- call failed.
local function isListening()
    local ok, listening = pcall(function()
        return U.callDLL("Discrete_IsPipeListening", "int32")
    end)
    if not ok or type(listening) ~= "number" then return nil end
    return listening ~= 0
end

--- The same, once settled: a legacy name held by a process on its way out is free
--- again within a second, so a "no" is asked again before it is believed.
local function pipeIsOurs()
    for attempt = 1, 4 do
        local listening = isListening()
        if listening ~= false then return listening end
        if attempt < 4 and sleep then
            sleep(250)
            U.pump()
        end
    end
    return false
end

-- Does this DLL serve a pipe of the process's own? An older one has only the legacy
-- name, and Discrete_IsPipeListening then speaks of that one.
local function servesOwnPipe()
    local ok, addr = pcall(getAddress, "Discrete_IsLegacyPipeListening")
    return ok and addr ~= nil and addr ~= 0
end

-- CE resolves the DLL's exports only after it scanned the module; before that
-- getAddress returns garbage (often 0 or stale) and executeCodeEx returns nil.
local function refreshSymbols()
    if reinitializeSymbolhandler ~= nil then
        pcall(reinitializeSymbolhandler)
    end
end

local outcome = { ok = false, started = false }

-- Report a failure, all lines of it; the first becomes outcome.reason.
local function fail(first, ...)
    outcome.reason = outcome.reason or first
    U.err("%s", first)
    for _, line in ipairs({ ... }) do U.err("%s", line) end
end

local function reportNoBackend()
    fail("No Unity backend detected.",
         "Looked for: GameAssembly.dll / UserAssembly.dll (IL2CPP),",
         "            mono-2.0-bdwgc.dll / mono-2.0-sgen.dll / mono-2.0-boehm.dll / mono.dll (Mono).",
         "Wait for the game to finish loading, then re-run.")
    -- Diagnostic: dump every module CE *did* see so we can spot the
    -- real Unity DLL name (or confirm enumeration came back empty).
    if enumModules == nil then return end
    local mods = enumModules() or {}
    U.err("enumModules() returned %d entries. Suspect candidates:", #mods)
    local hits = 0
    for _, m in ipairs(mods) do
        local raw = m.Name or m.name or ""
        local low = raw:lower()
        if low:find("mono") or low:find("il2cpp")
           or low:find("unity") or low:find("assembly") then
            print(string.format("  %s", raw))
            hits = hits + 1
        end
    end
    if hits == 0 then
        U.err("(no module names contained mono/il2cpp/unity/assembly —")
        U.err(" enumeration likely returned the wrong process or is empty)")
    end
end

local function main()
    -- 1. Sanity: a process must be open in CE for any of this to work.
    local pid = getOpenedProcessID and getOpenedProcessID() or 0
    outcome.pid = pid
    if pid == 0 then
        return fail("No process attached. File → Open Process first.")
    end
    U.log("Attached PID: %d", pid)

    -- 2. Detect backend by inspecting loaded modules.
    local backend = U.detectBackend()
    if backend == nil then return reportNoBackend() end
    outcome.backend = backend
    U.log("Backend detected: %s", backend)

    -- 3. Inject the matching DLL into the *target* process — UNLESS it's
    --    already mapped (a previous [ENABLE], DiscreteUI, or a proxy).
    --    Re-injecting just bumps the refcount and complicates a later
    --    unload, so when the module is present we skip injection and fall
    --    through to StartPipe (step 4), which revives a pipe that a
    --    discreteShutdown() parked. This makes enable/disable reversible
    --    without leaking refcounts.
    local mappedBase, mappedName = U.findDiscreteModule()
    if mappedBase ~= nil then
        U.log("DLL already mapped (%s) — skipping inject, (re)starting pipe.", mappedName or "?")
        refreshSymbols()
        if isListening() then parked()[pid] = nil end   -- somebody else revived it
    else
        parked()[pid] = nil
        local dll, report = U.findDll(backend)
        if dll == nil then
            fail("The Discrete backend DLL for this game was not found. Places tried:",
                 table.unpack(report))
            fail("Put the DLL beside your .CT or in <CE>\\discrete\\, or run DiscreteUI once.")
            return
        end
        U.log("DLL path: %s (%s)", dll.path, dll.label)

        local injected, detail = U.injectDll(dll, { backend = backend })
        if not injected then return fail(table.unpack(detail)) end
        if detail then U.warn("%s", detail) end
        outcome.started = true
    end

    -- DllMain auto-runs Discrete_Init + Discrete_StartPipe, so the
    -- pipe is usually up by the time injectDLL returns. Give it a beat
    -- to settle and to flush the init log line.
    if sleep then sleep(300) end
    refreshSymbols()

    -- 4. Explicitly call StartPipe + GetBuildNumber. Both are nice-to-haves —
    --    DllMain has already started the pipe, and CE's executeCodeEx sometimes
    --    cannot run an export that works — so a failed call is a soft warn and
    --    step 6 decides.
    local startRet
    local ok2, err = pcall(function()
        startRet = U.callDLL("Discrete_StartPipe", "int32")
        if startRet ~= nil and startRet ~= 0 then
            U.warn("Discrete_StartPipe returned %d (non-zero); pipe may still be running from auto-start.", startRet)
        end
    end)
    if not ok2 then
        U.warn("Skipping explicit StartPipe call: %s", tostring(err))
    end

    local buildOk, build = pcall(function()
        return U.callDLL("Discrete_GetBuildNumber", "uint32")
    end)
    if buildOk and type(build) == "number" then
        outcome.build = build
        U.log("Backend: %s — DLL injected (build %d)", backend, build)
    else
        U.log("Backend: %s — DLL injected (build unknown — symbol not yet resolvable)", backend)
    end

    -- 5. Does the pipe really lead to this game? false = another process owns the
    --    name, nil = this DLL is too old to say. The DLL keeps trying on its own.
    local ours = pipeIsOurs()
    if parked()[pid] and (startRet == 0 or ours) then
        parked()[pid] = nil
        outcome.started = true
    end
    if ours == false and startRet ~= 0 then
        -- The server is not running here, so no conflict explains the silence.
        return fail(string.format("The pipe server did not start (Discrete_StartPipe returned %s).",
                                  tostring(startRet)),
                    "Check %LOCALAPPDATA%\\discrete\\Logs\\<pid>\\init\\current.log, then restart the game and re-run.")
    end
    if ours == false and servesOwnPipe() then
        return fail(string.format("This game's own pipe, \\\\.\\pipe\\%s, is held by another process.",
                                  U.pipeNameFor(pid)),
                    "Close the program that created it; the DLL takes the name over by itself.")
    end
    if ours == false then
        return fail("Pipe name conflict: \\\\.\\pipe\\DiscreteBfx belongs to another process " ..
                    "(another game with Discrete loaded, or a previous run still exiting).",
                    "The DLL in this game is an older one that has no pipe of its own: update it and restart " ..
                    "the game, or close the other process (this game takes the name over by itself).")
    end
    -- 6. And does it answer as this game?
    local answered, detail = U.verifyHandshake({ backend = backend, build = outcome.build })
    if not answered then
        return fail("Pipe handshake failed: " .. tostring(detail),
                    "If the DLL was only just loaded, wait a moment and try again.")
    end
    if detail.note then U.warn("%s", detail.note) end
    outcome.build = detail.build
    outcome.ok = true
    U.log("Pipe ready: \\\\.\\pipe\\%s", tostring(detail.pipe))
    U.log("Launch DiscreteUI.exe and click Connect.")
end

-- Surface the teardown verb in CE's Lua editor highlighter (best-effort).
if registerLuaFunctionHighlight ~= nil then
    pcall(registerLuaFunctionHighlight, "discreteShutdown")
end

-- Run main() under the logging/close convention (docs/lua-logging.md): on a
-- clean run (no U.err(), DISCRETE_DEBUG off) U.guard closes the Lua Engine so
-- it stops covering CE's main window; any error (thrown, or the non-throwing
-- U.err()+return paths in main() like "no process attached") leaves the window
-- open with the message visible. Set DISCRETE_DEBUG = 1 to see the banners.
local ranClean, thrown = U.guard(main)
if not ranClean then
    outcome.ok = false
    outcome.reason = outcome.reason or tostring(thrown)
end
return outcome
