-- ============================================================
-- utils.lua — helper utilities for Discrete CE Lua scripts
-- ============================================================
--
-- Loaded by `unity_dump.lua` etc. via `require 'utils'`. Mirrors the
-- pattern used by the UE5CEDumper sibling project so anyone familiar
-- with that repo recognises the verbs.

local M = {}

-- ---------- Logging ----------------------------------------------------
--
-- Convention (docs/lua-logging.md): CE routes print() to the Lua Engine form
-- and force-shows it on any output, so it covers CE's main window on every run.
-- To keep a normal run quiet we gate informational output behind a DEBUG flag
-- and only ever print unconditionally for errors.
--   * log()/dbg()/warn() print ONLY when DEBUG is on.
--   * err() ALWAYS prints and sets a sticky "this run failed" flag.
-- Combined with closeLuaEngineIfQuiet()/guard() below, a clean run finishes
-- silently and closes the Lua Engine; a failed run leaves it open with the
-- error visible.

local TAG = "[Discrete]"

-- Per-module debug flag. Default off. The global `DISCRETE_DEBUG = 1` (set
-- before running a script) also turns output on without editing this file.
M.DEBUG = false

local function debugOn()
    if M.DEBUG then return true end
    local g = rawget(_G, "DISCRETE_DEBUG")
    return g == 1 or g == true or g == "1"
end
M.debugOn = debugOn

-- Ceiling on how long a single DLL export call may freeze Cheat Engine.
-- See M.callDLL for why this must never be nil.
local kDllCallTimeoutMs = 10000

-- Named-pipe RPC defaults. Same finite-timeout discipline as callDLL:
-- AA {$lua} blocks run on CE's GUI thread, so pipe I/O must never block
-- indefinitely if the DLL handler stalls.
local PIPE_NAME             = "DiscreteBfx"
local PIPE_PATH             = [[\\.\pipe\DiscreteBfx]]
local kDefaultRpcTimeoutMs  = 10000
local kConnectRetryBudgetMs = 3000
M.PIPE_NAME            = PIPE_NAME
M.PIPE_PATH            = PIPE_PATH
M.kDefaultRpcTimeoutMs = kDefaultRpcTimeoutMs

--- Keep CE's window responsive while we block.
---
--- CE's Lua `sleep` is a bare Win32 Sleep — it pumps NOTHING. Any retry loop
--- that just sleeps freezes Cheat Engine for its whole duration, so every such
--- loop must call this alongside the sleep.
---
--- Prefers `processMessagesPaintOnly`: CE's own docs (celua.txt) label plain
--- `processMessages` "Warning, not recommended" because other Lua scripts and
--- timers run during it and can modify locals underneath us — and paint-only
--- ignores mouse/keyboard, so it cannot re-enter our own handlers. Feature-
--- tested rather than version-gated, since an undefined global is simply nil
--- in Lua rather than an error.
function M.pump()
    local f = rawget(_G, "processMessagesPaintOnly") or rawget(_G, "processMessages")
    if type(f) == "function" then pcall(f) end
end

-- Sticky per-session error flag. err() sets it; guard()/closeLuaEngineIfQuiet()
-- read it to decide whether to close the Lua Engine. resetError() clears it at
-- the start of a guarded run. It is ALSO mirrored to the global
-- `_G.DISCRETE_HAD_ERROR` so standalone bridge scripts + generated AA {$lua}
-- blocks (which don't require 'utils') share one "did anything fail?" signal
-- when deciding whether to close the Lua Engine. See docs/lua-logging.md.
local hadError = false
function M.hadError()   return hadError end
function M.resetError()
    hadError = false
    rawset(_G, "DISCRETE_HAD_ERROR", false)
end

function M.log(fmt, ...)
    if debugOn() then print(string.format(TAG .. " " .. fmt, ...)) end
end

-- Alias for log(): use when you want the call site to read as "debug-only".
M.dbg = M.log

function M.warn(fmt, ...)
    if debugOn() then print(string.format(TAG .. " WARN " .. fmt, ...)) end
end

function M.err(fmt, ...)
    hadError = true
    rawset(_G, "DISCRETE_HAD_ERROR", true)  -- shared cross-script failure signal
    print(string.format(TAG .. " ERROR " .. fmt, ...))
end

function M.toHex(addr)
    return string.format("0x%X", addr or 0)
end

-- ---------- Lua Engine window + guarded run ---------------------------
--
-- CE's Lua Engine form pops on top of CE's main window whenever a script
-- prints. Close it on a clean run so it stops covering CE. See CE API notes in
-- docs/lua-logging.md — getLuaEngine()/synchronize() are verified CE functions;
-- form close is the published Pascal `Close()` (celua.txt also documents the
-- lowercase close()/hide()), so we try each in turn, all pcall-guarded.

--- Force-close the Lua Engine window (best-effort). Runs on the main thread
--- because form operations must. Never raises.
function M.closeLuaEngine()
    if synchronize == nil or getLuaEngine == nil then return end
    pcall(synchronize, function()
        local e = getLuaEngine()
        if e == nil then return end
        if not pcall(function() e.Close() end)
            and not pcall(function() e.close() end) then
            pcall(function() e.hide() end)
        end
    end)
end

--- Close the Lua Engine only on a "quiet" finish: no err() emitted and DEBUG
--- off. A debug run keeps the window (the user turned output on to read it);
--- an errored run keeps the window (so the error is seen). Returns true if it
--- closed the window.
function M.closeLuaEngineIfQuiet()
    if hadError or debugOn() then return false end
    M.closeLuaEngine()
    return true
end

--- Run an entry-point body under the logging/close convention. body() runs
--- inside pcall; a thrown error is reported via err() (always prints, keeps the
--- window open). On a clean run the Lua Engine is closed. Returns (ok, result)
--- where ok is false if body threw or emitted an err().
--- @param body function
function M.guard(body)
    M.resetError()
    local ok, result = pcall(body)
    if not ok then
        M.err("%s", tostring(result))
    end
    M.closeLuaEngineIfQuiet()
    return ok and not hadError, result
end

-- ---------- DLL function calls (CE Lua executeCodeEx wrapper) ----------

--- Call an exported function in the injected Discrete DLL by name.
--- @param funcName string  Symbol exported from Discrete-{Backend}.dll
--- @param retType  string  "bool" | "int32" | "uint32" | "uint64" | "void"
--- @param ...      any     Function arguments (CE handles primitive marshaling)
--- @return         any     Return value
function M.callDLL(funcName, retType, ...)
    local ok, fn = pcall(getAddress, funcName)
    if not ok or fn == nil or fn == 0 then
        error(TAG .. " export not found: " .. funcName ..
              " — symbolhandler may not have scanned the new DLL yet.")
    end

    -- CE signature (celua.txt): executeCodeEx(callmethod, timeout, address, ...)
    --   callmethod — 0 = stdcall, 1 = cdecl. Our exports are declared
    --     `extern "C" __declspec(dllexport)` with no explicit convention, so
    --     MSVC gives them __cdecl. This matters on the 32-bit Mono build;
    --     x64 has a single convention either way. It does NOT depend on the
    --     return type.
    --   address — must be the THIRD argument. Passing it second makes CE read
    --     the export address as a timeout and the first vararg as the address.
    --
    --   timeout — MUST BE FINITE. `nil` means INFINITE, not "use a default",
    --     and executeCodeEx blocks the CALLING thread in a WaitForSingleObject
    --     with nothing on that path pumping messages. Called from an AA
    --     {$lua} block that thread is CE's GUI thread, so a suspended target
    --     or a faulting stub freezes Cheat Engine outright with no UI-level
    --     recovery. A Lua-side pump cannot help — we are inside CE's call.
    --     This value is therefore the ceiling on how long CE can sit frozen.
    --     10 s because Discrete_Shutdown legitimately takes a few seconds:
    --     PipeServer::Stop waits up to ~2 s for the acceptor and ~2 s more to
    --     drain in-flight clients.
    local ret, why = executeCodeEx(1, kDllCallTimeoutMs, fn, ...)
    if ret == nil then
        -- CE hands back `nil, reason` whatever the export's return type is (a
        -- void call that ran still yields the result register), so this check
        -- comes before the "void" exit: a void call that timed out is a failure.
        error(TAG .. " " .. funcName .. " call failed: " .. tostring(why))
    end
    if retType == "void" then return nil end
    if retType == "bool" then return ret ~= 0 end
    return ret
end

-- ---------- Bounded-timeout named-pipe RPC ------------------------------
--
-- Sends one NDJSON request line to `\\.\pipe\DiscreteBfx` and reads back one
-- newline-terminated JSON response line with a finite wall-clock ceiling.
--
-- Prefers CE's built-in `connectToPipe(name, timeoutMs)` (LuaPipeClient:
-- FILE_FLAG_OVERLAPPED + WaitForSingleObject + CancelIo + OnTimeout) inside
-- `createThread`, while the calling GUI thread polls with `sleep` + `pump()`
-- so Cheat Engine stays responsive and never freezes indefinitely if the DLL
-- handler stalls. Falls back to `io.open` only when `connectToPipe` is absent.
local function _nowMs()
    local tc = rawget(_G, "getTickCount")
    if type(tc) == "function" then
        local ok, v = pcall(tc)
        if ok and type(v) == "number" then return v end
    end
    return math.floor(os.clock() * 1000)
end

local function _elapsedMs(startMs, fallbackMs)
    local cur = _nowMs()
    if cur >= startMs then return cur - startMs end
    return fallbackMs
end

-- Poll interval while a worker owns the pipe. Most RPCs answer within a few
-- milliseconds, so the first 50 ms poll at 1 ms and a batch of hundreds of RPCs
-- is not paced by a fixed interval; a handler that takes longer is polled at
-- 20 ms so a long wait does not spin CE's GUI thread.
local kPollFastWindowMs = 50
local kPollFastMs       = 1
local kPollSlowMs       = 20
local function _pollIntervalMs(elapsedMs)
    if elapsedMs < kPollFastWindowMs then return kPollFastMs end
    return kPollSlowMs
end

local function _closePipeOnce(state)
    local p = state.pipe
    state.pipe = nil
    if p ~= nil then
        pcall(function() p.destroy() end)
    end
end

--- Send one raw JSON line over the Discrete pipe and return `(respLine, nil)`
--- or `(nil, errMsg)` on connect failure, timeout, or truncated read.
--- @param line      string
--- @param timeoutMs number|nil  Finite timeout in ms (default 10000, clamped [500, 120000])
function M.pipeRpcRaw(line, timeoutMs)
    local budget = tonumber(timeoutMs) or kDefaultRpcTimeoutMs
    if budget < 500 then budget = 500 elseif budget > 120000 then budget = 120000 end
    local payload = tostring(line) .. "\n"

    local ceConnect = rawget(_G, "connectToPipe")
    local ceThread  = rawget(_G, "createThread")
    local ceSleep   = rawget(_G, "sleep")

    local function transactCePipe(state)
        local pipe = nil
        local cStart = _nowMs()
        local cElapsed = 0
        while not state.aborted do
            local okC, p = pcall(ceConnect, PIPE_NAME, budget)
            if okC and p ~= nil then
                pipe = p
                break
            end
            if _elapsedMs(cStart, cElapsed) >= kConnectRetryBudgetMs then break end
            if type(ceSleep) == "function" then ceSleep(200) end
            cElapsed = cElapsed + 200
            if not state.inWorker then M.pump() end
        end
        if pipe == nil then
            return nil, "cannot open pipe " .. PIPE_PATH
        end
        state.pipe = pipe
        if state.aborted then
            _closePipeOnce(state)
            return nil, "pipe RPC timed out after " .. tostring(budget) .. " ms"
        end

        local timedOut = false
        pcall(function()
            pipe.OnTimeout = function() timedOut = true end
        end)

        local okW, written = pcall(function() return pipe.writeString(payload, false) end)
        if not okW or written == nil then
            _closePipeOnce(state)
            if timedOut or state.aborted then
                return nil, "pipe RPC timed out after " .. tostring(budget) .. " ms"
            end
            return nil, "pipe write failed"
        end

        local bytes = {}
        local n = 0
        local gotNewline = false
        while not state.aborted do
            local okR, b = pcall(function() return pipe.readByte() end)
            if not okR or b == nil then
                break
            end
            if b == 10 then
                gotNewline = true
                break
            end
            if b ~= 13 then
                n = n + 1
                bytes[n] = string.char(b)
            end
        end

        _closePipeOnce(state)
        if timedOut or state.aborted then
            return nil, "pipe RPC timed out after " .. tostring(budget) .. " ms"
        end
        if not gotNewline or n == 0 then
            return nil, "empty or truncated pipe response"
        end
        return table.concat(bytes), nil
    end

    local function transactStdIo(state)
        local f, fe
        local cStart = _nowMs()
        local cElapsed = 0
        while not state.aborted do
            f, fe = io.open(PIPE_PATH, "r+b")
            if f ~= nil then break end
            if _elapsedMs(cStart, cElapsed) >= kConnectRetryBudgetMs then break end
            if type(ceSleep) == "function" then ceSleep(200) end
            cElapsed = cElapsed + 200
            if not state.inWorker then M.pump() end
        end
        if f == nil then
            return nil, "cannot open pipe " .. PIPE_PATH .. ": " .. tostring(fe)
        end
        local okW, wErr = f:write(payload)
        if not okW then
            pcall(function() f:close() end)
            return nil, "pipe write failed: " .. tostring(wErr)
        end
        f:flush()
        local resp = f:read("*l")
        pcall(function() f:close() end)
        if resp == nil then
            return nil, "empty pipe response"
        end
        return resp, nil
    end

    local runner = (type(ceConnect) == "function") and transactCePipe or transactStdIo

    if type(ceThread) == "function" and type(ceSleep) == "function" then
        local state = { done = false, aborted = false, inWorker = true,
                        resp = nil, err = nil, pipe = nil }
        local okT, th = pcall(ceThread, function()
            local okCall, r, e = pcall(runner, state)
            if okCall then
                state.resp = r
                state.err  = e
            else
                state.err  = tostring(r)
            end
            state.done = true
        end)
        if okT and th ~= nil then
            local totalDeadline = budget + kConnectRetryBudgetMs
            local tStart = _nowMs()
            local tElapsed = 0
            while not state.done do
                local waited = _elapsedMs(tStart, tElapsed)
                if waited >= totalDeadline then
                    state.aborted = true
                    _closePipeOnce(state)
                    pcall(function() th.terminate() end)
                    return nil, "pipe RPC timed out after " .. tostring(budget) .. " ms"
                end
                local step = _pollIntervalMs(waited)
                ceSleep(step)
                tElapsed = tElapsed + step
                M.pump()
            end
            return state.resp, state.err
        end
    end

    local state = { done = false, aborted = false, inWorker = false, pipe = nil }
    return runner(state)
end

-- ---------- Backend detection (which DLL to inject) -------------------

--- Determine which Unity scripting backend the *currently-attached* CE
--- target process uses. We prefer `enumModules()` (queries the OS module
--- table directly) over `getModule()` (which reads CE's symbolhandler
--- list — that one lags behind the OS right after attach, before symbol
--- loading finishes, and was the cause of false-negative detections on
--- IL2CPP titles like SaGa F2R).
--- Returns "IL2CPP" / "Mono" / nil. Backend nil means we couldn't find
--- a recognised module — caller should bail with a helpful message.
function M.detectBackend()
    -- Known module names per backend, lowercased for matching.
    local IL2CPP_NAMES = {
        ["gameassembly.dll"] = true,
        ["userassembly.dll"] = true, -- some Unity titles ship under this name
    }
    local MONO_NAMES = {
        ["mono-2.0-bdwgc.dll"] = true,
        ["mono-2.0-sgen.dll"]  = true,
        ["mono-2.0-boehm.dll"] = true,
        ["mono.dll"]           = true,
    }

    -- Primary path: enumModules() — direct OS query, no symbolhandler lag.
    -- CE's symbolhandler can be stale right after attach; force a refresh
    -- before enumerating, otherwise we miss freshly-loaded Unity DLLs.
    if reinitializeSymbolhandler ~= nil then
        pcall(reinitializeSymbolhandler)
    end
    if enumModules ~= nil then
        local mods = enumModules()
        if mods then
            for _, m in ipairs(mods) do
                -- Some CE builds expose .Name, others .name; some return
                -- the full path. Normalise both.
                local raw = m.Name or m.name or ""
                local base = raw:match("([^\\/]+)$") or raw
                local name = base:lower()
                if IL2CPP_NAMES[name] then return "IL2CPP" end
                if MONO_NAMES[name]   then return "Mono"   end
            end
        end
    end

    -- Fallback: getModule() if enumModules isn't available (very old CE).
    if getModule ~= nil then
        if getModule("GameAssembly.dll")     ~= nil then return "IL2CPP" end
        if getModule("UserAssembly.dll")     ~= nil then return "IL2CPP" end
        if getModule("mono-2.0-bdwgc.dll")   ~= nil then return "Mono"   end
        if getModule("mono-2.0-sgen.dll")    ~= nil then return "Mono"   end
        if getModule("mono-2.0-boehm.dll")   ~= nil then return "Mono"   end
        if getModule("mono.dll")             ~= nil then return "Mono"   end
    end
    return nil
end

-- ---------- DLL location ----------------------------------------------

--- Pick the on-disk DLL *file name* for a backend + the target's bitness.
--- The x86 Mono build ships as Discrete-Mono-x86.dll (renamed from the
--- x64 build's Discrete-Mono.dll) so both can sit in one folder beside the
--- .CT without colliding. IL2CPP has no 32-bit build, so it's always x64.
local function _dllName(backend)
    if backend == "IL2CPP" then
        return "Discrete-IL2CPP.dll"  -- x64 only — no shipping 32-bit IL2CPP
    end
    -- CE's bitness query is `targetIs64Bit()`; there is no `is32bitProcess`.
    -- (`targetIsX86()` is the architecture family — true for x64 too — so it
    -- cannot answer this.) Missing query = very old CE: assume x64.
    local x86 = (targetIs64Bit and not targetIs64Bit()) or false
    if backend == "Mono" and x86 then
        return "Discrete-Mono-x86.dll"
    end
    return "Discrete-" .. backend .. ".dll"  -- Discrete-Mono.dll (x64)
end

--- Directory of a file path (keeps the trailing slash), or nil.
local function _dirOf(path)
    if not path or #path == 0 then return nil end
    return path:match("(.*[\\/])")
end

--- Candidate directories to search for the backend DLL, in priority order.
--- Per the "DLL beside the .CT" distribution model, the table's own folder
--- comes FIRST. CE doesn't expose the loaded table path directly, so we
--- approximate it from the Open/Save dialog file names + TrainerOrigin
--- (these hold the last .CT path), then fall back to CE-install locations.
--- We verify each with fileExists rather than trusting any single one —
--- CE dialog paths can be stale (cached from a previous session).
local function _dllCandidateDirs()
    local dirs = {}
    local seen = {}
    local function add(d)
        if d and #d > 0 and not seen[d] then
            seen[d] = true
            dirs[#dirs + 1] = d
        end
    end

    -- 1. The .CT's folder (best guess at "beside the table"): CE dialog
    --    FileNames + trainer origin. Order: Save, Open, Trainer.
    if getMainForm and getMainForm() then
        local mf = getMainForm()
        if mf.SaveDialog1 then add(_dirOf(mf.SaveDialog1.FileName)) end
        if mf.OpenDialog1 then add(_dirOf(mf.OpenDialog1.FileName)) end
    end
    if TrainerOrigin and #TrainerOrigin > 0 then
        add(_dirOf(TrainerOrigin))
    end

    -- 2. CE install dir + its discrete\ subfolder (legacy convention).
    if getCheatEngineDir then
        local ce = getCheatEngineDir()
        add(ce .. "discrete\\")
        add(ce)
    end

    -- 3. Known app-data drop location (current name first, then the
    --    pre-2026-11 folder in case the UI has not migrated it yet).
    local appData = os.getenv("LOCALAPPDATA")
    if appData and #appData > 0 then
        add(appData .. "\\discrete\\")
        add(appData .. "\\Discrete_Dumper\\")
    end

    return dirs
end

--- Resolve the on-disk path to the backend DLL for the current target.
--- Searches the .CT folder first (then CE-install / app-data), picking the
--- first directory that actually contains the right-bitness DLL. Falls back
--- to the bare file name (PATH / cwd) when nothing resolves.
function M.dllPath(backend)
    local dllName = _dllName(backend)
    local dirs    = _dllCandidateDirs()

    for _, dir in ipairs(dirs) do
        local p = dir .. dllName
        if fileExists and fileExists(p) then
            return p
        end
    end

    -- Nothing matched (or fileExists unavailable on an old CE build).
    -- Prefer the highest-priority candidate dir so the .CT folder still
    -- wins; otherwise relies on PATH / cwd.
    if #dirs > 0 then
        return dirs[1] .. dllName
    end
    return dllName
end

-- ---------- File existence (CE doesn't always expose this) ------------

if fileExists == nil then
    function fileExists(p)
        local f = io.open(p, "rb")
        if f == nil then return false end
        f:close()
        return true
    end
end

return M
