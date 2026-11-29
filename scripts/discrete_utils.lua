-- ============================================================
-- discrete_utils.lua — helper utilities for Discrete CE Lua scripts
-- ============================================================
--
-- unity_dump.lua loads this from beside itself (folder or cheat table) on every
-- run and registers it as package.loaded['discrete_utils'], so a script that runs
-- later can `require 'discrete_utils'`. CE keeps one Lua state for the whole
-- session: a plain `utils` name there belongs to whoever took it first.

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
            -- IL2CPP wins when both are loaded, as in the DLL: a mod loader may
            -- host a Mono of its own inside an IL2CPP game.
            local mono = false
            for _, m in ipairs(mods) do
                -- Some CE builds expose .Name, others .name; some return
                -- the full path. Normalise both.
                local raw = m.Name or m.name or ""
                local base = raw:match("([^\\/]+)$") or raw
                local name = base:lower()
                if IL2CPP_NAMES[name] then return "IL2CPP" end
                if MONO_NAMES[name]   then mono = true end
            end
            if mono then return "Mono" end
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

-- ---------- Path encodings ---------------------------------------------
--
-- CE's Lua speaks two encodings. GUI text, the file dialogs, getCheatEngineDir
-- and fileExists are UTF-8. Lua's own io.* and os.getenv are the C runtime's, so
-- they read and return the ANSI code page, and injectDLL hands its string to
-- LoadLibraryA in the target, which reads the ANSI code page too.

--- One path in both encodings: `ansi, utf8`. Pass fromAnsi when the bytes came
--- from the C runtime (os.getenv, debug.getinfo of a dofile'd chunk).
--- `ansi` is nil when the code page cannot hold the path: the bytes must convert
--- back to the same text, or they would name another folder (best fit turns an
--- accented letter into a plain one) or none at all ('?').
function M.pathForms(p, fromAnsi)
    if type(p) ~= "string" or p == "" then return nil, nil end
    if not p:find("[\128-\255]") then return p, p end
    if fromAnsi then
        local ok, u = pcall(ansiToUTF8, p)
        if ok and type(u) == "string" and u ~= "" then return p, u end
        return p, p
    end
    local ok, a = pcall(UTF8ToAnsi, p)
    if not ok or type(a) ~= "string" or a == "" then return nil, p end
    local okBack, back = pcall(ansiToUTF8, a)
    if not okBack or back ~= p then return nil, p end
    return a, p
end

--- Does a file exist at this UTF-8 path?
function M.fileExists(path)
    local ansi = M.pathForms(path)
    if ansi ~= nil then
        local f = io.open(ansi, "rb")
        if f ~= nil then f:close(); return true end
    end
    local ceExists = rawget(_G, "fileExists")
    if type(ceExists) ~= "function" then return false end
    local ok, hit = pcall(ceExists, path)
    return ok and hit == true
end

--- The whole file at this UTF-8 path, or nil. A path the code page cannot hold is
--- read through CE's own streams, which take UTF-8.
local function _readFile(path)
    local ansi = M.pathForms(path)
    if ansi ~= nil then
        local f = io.open(ansi, "rb")
        if f == nil then return nil end
        local data = f:read("*a")
        f:close()
        return data
    end
    if not M.fileExists(path) then return nil end
    local ok, data = pcall(function()
        local ms, ss = createMemoryStream(), createStringStream()
        local text = nil
        if ms.loadFromFileNoError(path) then
            ms.Position = 0
            ss.copyFrom(ms, ms.Size)
            text = ss.DataString
        end
        ms.destroy()
        ss.destroy()
        return text
    end)
    return ok and data or nil
end

--- Folders (UTF-8) whose ANSI view is this path. The C runtime's view of a name
--- the code page cannot hold is lossy: '?' or a best-fit letter. CE lists folders
--- in UTF-8, so each component is looked up by converting the real names.
local function _dirsBehindAnsi(ansiPath)
    local drive, rest = ansiPath:match("^(%a:\\)(.*)$")
    if drive == nil or type(rawget(_G, "getDirectoryList")) ~= "function" then return {} end
    local found = { drive }
    for part in rest:gmatch("[^\\]+") do
        local next_ = {}
        for _, dir in ipairs(found) do
            local ok, list = pcall(getDirectoryList, dir, false)
            for _, entry in ipairs(ok and list or {}) do
                local name = entry:match("([^\\/]+)[\\/]?$") or entry
                local okA, ansi = pcall(UTF8ToAnsi, name)
                if okA and type(ansi) == "string" and ansi:lower() == part:lower() then
                    next_[#next_ + 1] = dir .. name .. "\\"
                end
            end
        end
        found = next_
    end
    return found
end

-- ---------- DLL location ----------------------------------------------

-- File under %LOCALAPPDATA%\discrete that DiscreteUI writes at startup: the
-- folder its own backend DLLs are in, UTF-8, an absolute path on its own line.
local kBreadcrumbFile = "dll-dir.txt"

--- Set by a script that is loaded from disk: its own folder, in the C runtime's
--- encoding. nil for a chunk that came out of a table.
M.scriptDir = nil

--- File names that hold the DLL for a backend, relative to a searched folder.
--- The x86 Mono build is Discrete-Mono-x86.dll beside a .CT (so it does not
--- collide with the x64 one) and x86\Discrete-Mono.dll in a dist folder.
local function _dllNames(backend)
    -- CE's bitness query is `targetIs64Bit()`; there is no `is32bitProcess`.
    -- (`targetIsX86()` is the architecture family — true for x64 too — so it
    -- cannot answer this.) Missing query = very old CE: assume x64.
    local x86 = (targetIs64Bit and not targetIs64Bit()) or false
    if backend == "Mono" and x86 then
        return { "Discrete-Mono-x86.dll", "x86\\Discrete-Mono.dll" }
    end
    return { "Discrete-" .. backend .. ".dll" }
end

--- Directory of a file path (keeps the trailing slash), or nil.
local function _dirOf(path)
    if type(path) ~= "string" then return nil end
    return path:match("(.*[\\/])")
end

--- The table file one of CE's dialogs names, or nil. A dialog holds the last
--- table opened or saved, or just the process name after an attach.
local function _dialogTable(dialog)
    local path = nil
    pcall(function() path = getMainForm()[dialog].FileName end)
    if type(path) ~= "string" or _dirOf(path) == nil then return nil end
    local low = path:lower()
    if low:find("%.ct$") or low:find("%.cetrainer$") then return path end
    return nil
end

--- `file, dir` of DiscreteUI's breadcrumb as UTF-8, where dir is the app-data
--- folder it is under; or `nil, dir|nil, why`.
local function _findBreadcrumb()
    local raw = os.getenv("LOCALAPPDATA")
    if raw == nil or raw == "" then return nil, nil, "LOCALAPPDATA is not set" end
    local tail = "discrete\\" .. kBreadcrumbFile
    local _, dir = M.pathForms(raw, true)
    dir = dir .. "\\"
    if M.fileExists(dir .. tail) then return dir .. tail, dir end

    local real = {}
    for _, d in ipairs(_dirsBehindAnsi(raw)) do
        if M.fileExists(d .. tail) then real[#real + 1] = d end
    end
    if #real == 1 then return real[1] .. tail, real[1] end
    if #real > 1 then
        return nil, nil, "several folders look like " .. dir .. " in the Windows ANSI code page"
    end
    if raw:find("?", 1, true) then
        return nil, nil, "the app-data folder has characters the Windows ANSI code page cannot hold (" .. dir .. ")"
    end
    return nil, dir, "no file at " .. dir .. tail
end

-- Does this table file (UTF-8 path) carry the bridge? nil = cannot be checked: a
-- trainer is encoded.
local function _carriesBridge(tablePath)
    if tablePath:lower():find("%.cetrainer$") then return nil end
    local text = _readFile(tablePath)
    if text == nil then return nil end
    return text:find("unity_dump", 1, true) ~= nil
end

-- The places to look in, most trustworthy first. A slot without `dir` is kept
-- too, so the report can say why that place was not searched.
--
-- CE cannot say which file the open table came from. Its dialogs keep the last
-- table of the session, or just the process name after an attach. TrainerOrigin is
-- the folder of whatever table or trainer CE was STARTED with, and stays that when
-- another table is opened. So a table's folder counts only when a table there
-- carries this bridge, and what cannot be checked ranks below the folder
-- DiscreteUI recorded.
local function _dllSlots()
    local slots, seen = {}, {}
    local function add(label, dir, note, fromAnsi)
        if type(dir) == "string" and dir ~= "" then
            local _, u8 = M.pathForms(dir, fromAnsi)
            if not u8:find("[\\/]$") then u8 = u8 .. "\\" end
            local key = u8:lower():gsub("/", "\\")
            if not seen[key] then
                seen[key] = true
                slots[#slots + 1] = { label = label, dir = u8 }
                return
            end
            note = "same folder as a place above"
        end
        slots[#slots + 1] = { label = label, note = note }
    end

    local ceDir = ""
    if getCheatEngineDir then
        local ok, d = pcall(getCheatEngineDir)
        if ok and type(d) == "string" then ceDir = d end
    end

    -- A script inside CE's own folder says nothing a later slot does not.
    local scriptDir = M.scriptDir
    local _, scriptU8 = M.pathForms(scriptDir, true)
    if scriptU8 and ceDir ~= "" and scriptU8:lower():sub(1, #ceDir) == ceDir:lower() then
        scriptDir = nil
    end
    add("folder of this script", scriptDir, "not run from a file of its own", true)

    local opened, saved = _dialogTable("OpenDialog1"), _dialogTable("SaveDialog1")
    local tablePath = opened or saved
    local unchecked = nil
    if tablePath == nil then
        add("folder of the open table", nil, "CE does not name a table file")
    else
        local carries = _carriesBridge(tablePath)
        if carries then
            add("folder of the open table", _dirOf(tablePath))
        elseif carries == nil then
            unchecked = _dirOf(tablePath)
            add("folder of the open table", nil, "could not check " .. tablePath .. ", see below")
        else
            add("folder of the open table", nil, tablePath .. " does not carry the Discrete bridge")
        end
        if opened and saved and _dirOf(opened) ~= _dirOf(saved) then
            add("folder of the last saved table", nil, saved .. " is not the open table")
        end
    end

    local crumbFile, appDir, why = _findBreadcrumb()
    local any = false
    if crumbFile ~= nil then
        for line in (_readFile(crumbFile) or ""):gsub("^\239\187\191", ""):gmatch("[^\r\n]+") do
            local dir = line:match("^%s*(.-)%s*$")
            if dir:find("^%a:[\\/]") or dir:find("^\\\\") then
                add("folder recorded by DiscreteUI", dir)
                any = true
            end
        end
        why = crumbFile .. " names no folder"
    end
    if not any then add("folder recorded by DiscreteUI", nil, why) end

    if unchecked then add("folder of the open table (not checked)", unchecked) end

    local origin, label = _dirOf(rawget(_G, "TrainerOrigin")), "folder CE was started with"
    if origin == nil then
        add(label, nil, "CE was not started with a table or a trainer")
    elseif tablePath ~= nil and tablePath:lower():find("%.cetrainer$") then
        add(label, origin)          -- a trainer unpacks its table elsewhere
    elseif tablePath ~= nil then
        -- The open table had its verdict above; a leftover says nothing more.
        add(label, nil, origin .. ": the open table is " .. tablePath)
    else
        local ok, list = pcall(getFileList, origin, "*.ct", false)
        local tables, good = 0, false
        for _, entry in ipairs(ok and list or {}) do
            local path = entry:find("[\\/]") and entry or (origin .. entry)
            if path:lower():find("%.ct$") then
                tables = tables + 1
                good = good or _carriesBridge(path) == true
            end
        end
        if good or tables == 0 then
            add(label, origin)
        else
            add(label, nil, "no table in " .. origin .. " carries the Discrete bridge")
        end
    end

    if ceDir ~= "" then
        add("Cheat Engine folder, discrete\\", ceDir .. "discrete\\")
        add("Cheat Engine folder", ceDir)
    end
    if appDir ~= nil then
        add("app-data folder", appDir .. "discrete\\")
        add("legacy app-data folder", appDir .. "Discrete_Dumper\\")
    end
    return slots
end

--- Find the backend DLL for the current target. Returns
--- `{ path = utf8, ansi = string|nil, label }, report`, or `nil, report`. The
--- report has a line per place, searched or not.
--- A global DISCRETE_DLL_PATH (a UTF-8 path) is taken before any place.
function M.findDll(backend)
    local report = {}
    local explicit = rawget(_G, "DISCRETE_DLL_PATH")
    if type(explicit) == "string" and explicit ~= "" then
        if M.fileExists(explicit) then
            report[1] = "DISCRETE_DLL_PATH: " .. explicit
            return { path = explicit, ansi = (M.pathForms(explicit)), label = "DISCRETE_DLL_PATH" }, report
        end
        report[1] = "DISCRETE_DLL_PATH: no file at " .. explicit
    end
    local names = _dllNames(backend)
    for _, slot in ipairs(_dllSlots()) do
        if slot.dir == nil then
            report[#report + 1] = slot.label .. ": not searched (" .. tostring(slot.note) .. ")"
        else
            for _, name in ipairs(names) do
                local path = slot.dir .. name
                if M.fileExists(path) then
                    report[#report + 1] = slot.label .. ": " .. path
                    return { path = path, ansi = (M.pathForms(path)), label = slot.label }, report
                end
                report[#report + 1] = slot.label .. ": no file at " .. path
            end
        end
    end
    return nil, report
end

-- ---------- Injection ---------------------------------------------------

--- `base, name` of the Discrete backend DLL in the target (any variant), or nil.
function M.findDiscreteModule()
    if enumModules == nil then return nil end
    local mods = enumModules()
    if not mods then return nil end
    for _, m in ipairs(mods) do
        local raw  = m.Name or m.name or ""
        local base = (raw:match("([^\\/]+)$") or raw):lower()
        if base:match("^discrete%-.*%.dll$") then
            return (m.Address or m.address), raw
        end
    end
    return nil
end

-- How long a module may take to show up after injectDLL returned. A "false" can
-- mean that CE stopped waiting for a loader that is still running.
local kModuleWaitOkMs   = 2000
local kModuleWaitFailMs = 5000

local function _waitForModule(budgetMs)
    local start, slept = _nowMs(), 0
    while true do
        local base, name = M.findDiscreteModule()
        if base ~= nil then return base, name end
        if type(sleep) ~= "function" or slept >= budgetMs
           or _elapsedMs(start, slept) >= budgetMs then return nil end
        sleep(100)
        slept = slept + 100
        M.pump()
    end
end

--- Inject a DLL found by findDll and report what is true afterwards: `true, note`
--- when the module is in the target's list, else `false, lines`.
--- injectDLL's own result does not say that. It is false when CE gave up on a load
--- that then finished, and true when CE mapped the image by hand ("Always force
--- load modules", or its fallback), which the module list never shows.
function M.injectDll(dll, expect)
    if injectDLL == nil then
        return false, { "injectDLL is not available in this CE build." }
    end
    if dll.ansi == nil then
        return false, {
            "Cheat Engine cannot load " .. dll.path,
            "injectDLL passes the path to LoadLibraryA, and the Windows ANSI code page cannot hold it.",
            "Move the DLL to a folder with a plain English path, or inject with DiscreteUI " ..
            "(Pick & inject), which does not go through Cheat Engine.",
        }
    end
    local pid = getOpenedProcessID and getOpenedProcessID() or 0
    if pid ~= 0 and rawget(_G, "discrete_manualMappedPid") == pid then
        return false, {
            "Cheat Engine mapped the DLL into this process by hand earlier; a second copy would break it.",
            "Untick Settings -> \"Always force load modules\", restart the game, then try again.",
        }
    end

    local ok, why = injectDLL(dll.ansi)
    if enumModules == nil then
        if ok then return true end
        return false, { "injectDLL failed: " .. tostring(why or ok) }
    end

    local base, name = _waitForModule(ok and kModuleWaitOkMs or kModuleWaitFailMs)
    if base ~= nil then
        if ok then return true end
        return true, string.format("%s is loaded although injectDLL returned %s (%s)",
                                   tostring(name), tostring(ok), tostring(why))
    end
    if not ok then
        return false, {
            "injectDLL failed (" .. tostring(why or ok) .. ") and the DLL is not in the process.",
            "Tried: " .. dll.path,
            "Usual causes: the process is gone or protected, or CE must run as administrator.",
            "Check %LOCALAPPDATA%\\discrete\\Logs\\<pid>\\init\\current.log",
        }
    end
    -- A hand-mapped copy runs its DllMain and opens the pipe, so an answer that
    -- fits this game tells it apart from a load that failed.
    if M.verifyHandshake(expect or {}) then
        rawset(_G, "discrete_manualMappedPid", pid)
        return false, {
            "Cheat Engine mapped the DLL by hand instead of loading it: it is not in the module list.",
            "Such a copy cannot handle exceptions, so the game is likely to crash.",
            "Untick Settings -> \"Always force load modules\", restart the game, then try again.",
        }
    end
    return false, {
        "injectDLL reported success, but the DLL is not in the process's module list.",
        "Either the load failed (protection software, CE not running as administrator), or CE mapped " ..
        "it by hand (Settings -> \"Always force load modules\").",
        "Tried: " .. dll.path,
        "Untick that setting if it is on, restart the game, then try again.",
    }
end

-- ---------- Is the pipe this game's? --------------------------------------

local kHandshakeTimeoutMs = 5000

-- Is an executable of this name loaded in the opened process? nil = unknown.
local function _hasModule(exe)
    if enumModules == nil then return nil end
    local ok, mods = pcall(enumModules)
    if not ok or type(mods) ~= "table" or #mods == 0 then return nil end
    for _, m in ipairs(mods) do
        local raw = m.Name or m.name or ""
        if (raw:match("([^\\/]+)$") or raw):lower() == exe:lower() then return true end
    end
    return false
end

--- Ask the pipe who it is and compare the answer with the opened process.
--- `expect`: { backend = "Mono"|"IL2CPP"|nil, build = integer|nil }.
--- Returns `true, { build, backend, note }` or `false, reason`. The pipe name is
--- global, so an answer alone proves nothing: it may come from another game. A
--- process id in the answer settles whose it is, and `note` then says what else
--- differs; without one (an older DLL) every difference counts.
function M.verifyHandshake(expect)
    local resp, why = M.pipeRpcRaw('{"id":0,"cmd":"handshake","args":{}}', kHandshakeTimeoutMs)
    if resp == nil then return false, "the pipe does not answer (" .. tostring(why) .. ")" end
    local function int(key)
        return math.tointeger(tonumber(resp:match('"' .. key .. '"%s*:%s*(%d+)')))
    end
    local build   = int("build")
    local backend = resp:match('"backend"%s*:%s*"([^"]+)"')
    if build == nil or backend == nil then
        return false, "unexpected handshake answer: " .. resp:sub(1, 200)
    end

    local function other(what, got, want)
        return false, string.format("the pipe answers for another process (%s is %s there, %s here)",
                                    what, tostring(got), tostring(want))
    end
    local pid = getOpenedProcessID and getOpenedProcessID() or 0
    local itsPid = int("pid")
    if itsPid ~= nil then
        if itsPid ~= pid then return other("the process id", itsPid, pid) end
        local note = nil
        if expect.backend ~= nil and backend ~= expect.backend then
            note = string.format("the DLL says %s, the module list says %s", backend, expect.backend)
        elseif expect.build ~= nil and build ~= expect.build then
            note = string.format("the pipe is served by build %d, the export says %d", build, expect.build)
        end
        return true, { build = build, backend = backend, note = note }
    end
    local ptr = int("game_pointer_size")
    if ptr ~= nil and targetIs64Bit then
        local want = targetIs64Bit() and 8 or 4
        if ptr ~= want then return other("the pointer size", ptr, want) end
    end
    if expect.backend ~= nil and backend ~= expect.backend
       and (backend == "Mono" or backend == "IL2CPP") then
        return other("the backend", backend, expect.backend)
    end
    if expect.build ~= nil and build ~= expect.build then
        return other("the DLL build", build, expect.build)
    end
    -- A JSON escape or a non-ASCII name is spelled differently by the two sides.
    local exe = resp:match('"game_module"%s*:%s*"([^"]+)"')
    if exe ~= nil and not exe:find("[\\\128-\255]") and _hasModule(exe) == false then
        return false, "the pipe answers for another process (" .. exe .. ")"
    end
    return true, { build = build, backend = backend }
end

return M
