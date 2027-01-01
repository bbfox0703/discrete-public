-- ============================================================
-- unity_symbols.lua — batch-register CE symbols for a class's static
--                     fields and method addresses.
-- ============================================================
--
-- Run AFTER unity_dump.lua has injected the DLL. Adds CE symbols using the
-- Archiutecture.md naming convention so cheat tables
-- can reference fields by readable name (e.g. via
-- `[Unity:Assembly-CSharp:MainGame.PLY_WORK.HP] = 999`).
--
-- Usage from CE's Lua console:
--   dofile([[<CE-install>\discrete\unity_symbols.lua]])
--   registerClassSymbols("Assembly-CSharp", "MainGame", "PLY_WORK")
--   -- Mono targets: pass {compileMethods=false} to skip JIT-on-register
--   --   if you don't want unused methods compiled into the address space.
--   registerClassSymbols("Assembly-CSharp", "", "Player", {compileMethods=false})
--
--   -- Register every overload of a single method, with each
--   -- one disambiguated by its parameter types:
--   registerMethodOverloads("UnityEngine.CoreModule", "UnityEngine", "Vector3", "Set")
--   -- Optional sigFilter narrows on the rendered signature substring:
--   registerMethodOverloads("Assembly-CSharp", "", "Foo", "Bar", {sigFilter="Vector3"})
--
-- Naming convention (Archiutecture.md §"Symbol Registration Pattern"):
--   Unity:{Asm}:{Ns}.{Cls}.s_{Field}    -> static field absolute address
--   Unity:{Asm}:{Ns}.{Cls}.m_{Method}   -> method native address (when known)
--   Unity:{Asm}:{Ns}.{Cls}.m_{Method}__{HumanSuffix}
--                                       -> the same for an overloaded name, which
--                                          never gets the plain form: that would
--                                          name an arbitrary overload. Overloads
--                                          with the same suffix add _2, _3, ...
--
-- Method names use `.m_` and never `::`: CE's symbol resolver treats `::`
-- as ambiguous and falls through to a slow Mono-runtime enumeration that
-- can hang the UI for minutes. The `.m_` form mirrors `.s_` for static
-- fields and resolves through the fast local-symbol path.
--
-- Backend differences:
--   IL2CPP: every method has a baked-in address; getClassInfo returns it
--           directly. An overloaded name costs one findMethodInstances, which
--           knows the parameter types.
--   Mono:   methods are JIT-compiled on first call. We invoke
--           monoCompileMethod per method to force compilation and read
--           the returned native entry point (findMethodInstances per
--           overloaded name, which compiles each overload). This means a
--           `registerClassSymbols` call against a 50-method class triggers
--           50 JITs.
--           Override via opts.compileMethods=false to register only the
--           statics + already-JIT'd methods (m.address already populated).
--
-- Ships its own inline pipe transport + JSON parser (below) so the file
-- stays drop-in standalone — no extra require needed.

-- Logging convention (docs/lua-logging.md): log()/warn() print only when the
-- DEBUG flag (global DISCRETE_DEBUG == 1) is on, so routine symbol registration
-- stays quiet and doesn't pop CE's Lua Engine over its main window. err() always
-- prints and sets the shared _G.DISCRETE_HAD_ERROR flag so the generated AA block
-- that self-loads this file knows not to close the Lua Engine on a failed run.
local TAG = "[Discrete.symbols]"
local function _dbgOn() return (tonumber(rawget(_G, "DISCRETE_DEBUG")) or 0) >= 1 end
local function log(fmt, ...) if _dbgOn() then print(string.format(TAG .. " " .. fmt, ...)) end end
local function warn(fmt, ...) if _dbgOn() then print(string.format(TAG .. " WARN " .. fmt, ...)) end end
local function err(fmt, ...)
    rawset(_G, "DISCRETE_HAD_ERROR", true)
    print(string.format(TAG .. " ERROR " .. fmt, ...))
end

-- ---------- Pipe transport: BEGIN --------------------------------------
--
-- The same text in every bridge file that talks to the pipe, so that each stays a
-- drop-in file of its own (tools/verify/test_lua_bridge_scripts.py compares them).
--
-- Each game serves a pipe named after its process id. An older DLL serves only the
-- legacy name, which one game at a time can own, so there a request goes out only
-- after a handshake ON THE SAME CONNECTION has shown that it leads to the process
-- opened in CE. A connection never changes the process it leads to.

local kPipeRoot             = [[\\.\pipe\]]
local kOwnPipePrefix        = "DiscreteBfx_"
local kLegacyPipe           = "DiscreteBfx"
local kHandshakeRequest     = '{"id":0,"cmd":"handshake","args":{}}\n'

-- AA {$lua} blocks run on CE's GUI thread, so pipe I/O must never block for good
-- when the DLL's handler stalls.
local kDefaultRpcTimeoutMs  = 10000
local kConnectRetryBudgetMs = 3000
-- For a handshake: the DLL's first one detects the runtime and may take seconds.
local kHandshakeTimeoutMs   = 5000
local kProofAttempts        = 2

-- Keep CE's window responsive while we block.
--
-- CE's Lua `sleep` is a bare Win32 Sleep and pumps NOTHING, so every sleep in a
-- retry loop must be paired with this or Cheat Engine freezes for the loop's whole
-- duration.
--
-- Prefers processMessagesPaintOnly: celua.txt labels plain processMessages
-- "Warning, not recommended" (other Lua scripts and timers run during it and can
-- modify locals underneath us), and paint-only ignores mouse/keyboard so it cannot
-- re-enter our own handlers. Feature-tested, not version-gated: an undefined global
-- is nil in Lua, not an error.
local function pump()
    local f = rawget(_G, "processMessagesPaintOnly") or rawget(_G, "processMessages")
    if type(f) == "function" then pcall(f) end
end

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

local function _openedPid()
    local f = rawget(_G, "getOpenedProcessID")
    local pid = type(f) == "function" and f() or 0
    return math.tointeger(pid) or 0
end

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

-- Does this handshake answer come from the opened process? `true`, or `false, why`.
-- A process id settles it. A DLL too old to send one is believed unless something
-- it does send belongs to another process.
local function _answersFor(resp, pid)
    local function int(key)
        return math.tointeger(tonumber(resp:match('"' .. key .. '"%s*:%s*(%d+)')))
    end
    if int("build") == nil or resp:match('"backend"%s*:%s*"([^"]+)"') == nil then
        return false, "unexpected handshake answer: " .. resp:sub(1, 200)
    end
    local function other(what, got, want)
        return false, string.format("the pipe answers for another process (%s is %s there, %s here)",
                                    what, tostring(got), tostring(want))
    end
    local itsPid = int("pid")
    if itsPid ~= nil then
        if itsPid ~= pid then return other("the process id", itsPid, pid) end
        return true
    end
    local ptr = int("game_pointer_size")
    if ptr ~= nil and targetIs64Bit then
        local want = targetIs64Bit() and 8 or 4
        if ptr ~= want then return other("the pointer size", ptr, want) end
    end
    -- A JSON escape or a non-ASCII name is spelled differently by the two sides.
    local exe = resp:match('"game_module"%s*:%s*"([^"]+)"')
    if exe ~= nil and not exe:find("[\\\128-\255]") and _hasModule(exe) == false then
        return false, "the pipe answers for another process (" .. exe .. ")"
    end
    return true
end

-- One connection: request(payload, timeoutMs, state) -> line | nil, why, and close().
-- CE's connectToPipe does overlapped I/O with a timeout of its own.
local function _connectCe(name, timeoutMs)
    local ok, pipe = pcall(rawget(_G, "connectToPipe"), name, timeoutMs)
    if not ok or pipe == nil then return nil end
    local conn, timedOut = {}, false
    pcall(function() pipe.OnTimeout = function() timedOut = true end end)
    function conn.close()
        local p = pipe
        pipe = nil
        if p ~= nil then pcall(function() p.destroy() end) end
    end
    function conn.request(payload, ms, state)
        local function failed(why)
            if timedOut or state.aborted then
                return nil, "pipe RPC timed out after " .. tostring(ms) .. " ms"
            end
            return nil, why
        end
        pcall(function() pipe.Timeout = ms end)
        local okW, written = pcall(function() return pipe.writeString(payload, false) end)
        if not okW or written == nil then return failed("pipe write failed") end
        local bytes, n, gotNewline = {}, 0, false
        while not state.aborted do
            local okR, b = pcall(function() return pipe.readByte() end)
            if not okR or b == nil then break end
            if b == 10 then gotNewline = true; break end
            if b ~= 13 then
                n = n + 1
                bytes[n] = string.char(b)
            end
        end
        if timedOut or state.aborted or not gotNewline or n == 0 then
            return failed("empty or truncated pipe response")
        end
        return table.concat(bytes)
    end
    return conn
end

-- Without connectToPipe (a very old CE). No timeout there.
local function _connectStdIo(name)
    local f = io.open(kPipeRoot .. name, "r+b")
    if f == nil then return nil end
    local conn = {}
    function conn.close() pcall(function() f:close() end) end
    function conn.request(payload)
        -- C stdio takes a write after a read once the stream is repositioned; a flush does
        -- not count. No answer is lost: each is one line, read whole.
        f:seek("set")
        local okW, why = f:write(payload)
        if not okW then return nil, "pipe write failed: " .. tostring(why) end
        f:flush()
        local resp = f:read("*l")
        if resp == nil then return nil, "empty pipe response" end
        return resp
    end
    return conn
end

-- A connection that leads to process `pid`, its pipe name and, for a legacy one, the
-- handshake answer that proved it; else `nil, why`. Called in a loop: a legacy pipe that
-- belongs to another process is asked once (`state.legacyRefused`), one that does not
-- answer is asked kProofAttempts times. `state.proofMs` adds up the time that may take.
local function _connectTo(pid, timeoutMs, state)
    local connect = type(rawget(_G, "connectToPipe")) == "function" and _connectCe or _connectStdIo
    local own = kOwnPipePrefix .. tostring(pid)
    local conn = connect(own, timeoutMs)
    if conn ~= nil then
        state.conn = conn
        return conn, own
    end
    local why = "cannot open pipe " .. kPipeRoot .. own
    if state.legacyRefused then return nil, why .. "; " .. state.legacyRefused end
    conn = connect(kLegacyPipe, timeoutMs)
    if conn == nil then return nil, why end
    state.conn = conn
    state.proofMs = (state.proofMs or 0) + kHandshakeTimeoutMs
    local resp, problem = conn.request(kHandshakeRequest, kHandshakeTimeoutMs, state)
    local proven = false
    if resp ~= nil then proven, problem = _answersFor(resp, pid) end
    if proven then return conn, kLegacyPipe, resp end
    conn.close()
    problem = kPipeRoot .. kLegacyPipe .. ": " .. tostring(problem)
    state.unanswered = (state.unanswered or 0) + (resp == nil and 1 or 0)
    if resp ~= nil or state.unanswered >= kProofAttempts then state.legacyRefused = problem end
    return nil, why .. "; " .. problem
end

local function _transact(payload, pid, timeoutMs, state)
    local start, slept = _nowMs(), 0
    local conn, name, proof
    while not state.aborted do
        conn, name, proof = _connectTo(pid, timeoutMs, state)
        local budget = kConnectRetryBudgetMs + (state.proofMs or 0)
        if conn ~= nil or _elapsedMs(start, slept) >= budget then break end
        if type(sleep) == "function" then sleep(200) end
        slept = slept + 200
        if not state.inWorker then pump() end
    end
    if state.aborted or conn == nil then
        if conn ~= nil then conn.close() end
        return nil, name or "pipe RPC aborted"
    end
    if proof ~= nil and payload == kHandshakeRequest then
        conn.close()
        return proof, nil, name
    end
    local resp, why = conn.request(payload, timeoutMs, state)
    conn.close()
    return resp, why, name
end

-- Send one NDJSON request line to the opened process's pipe. Returns the answer's
-- line, nil and the name of the pipe that gave it; or `nil, why`. The wait is bounded
-- (default 10000 ms, clamped to [500, 120000]).
--
-- Over the legacy name every request costs a handshake first. The proof is not kept for
-- the next request: that is another connection, and by then the name may lead to another
-- game; a pid proven once says nothing about who answers now.
--
-- The exchange runs in a worker thread while the calling GUI thread polls with
-- `sleep` + pump(), so CE never freezes on a stalled DLL handler.
local function pipeTransact(line, timeoutMs)
    local budget = tonumber(timeoutMs) or kDefaultRpcTimeoutMs
    if budget < 500 then budget = 500 elseif budget > 120000 then budget = 120000 end
    local payload = tostring(line) .. "\n"
    local pid = _openedPid()
    if pid == 0 then return nil, "no process is opened in Cheat Engine" end

    if type(createThread) == "function" and type(sleep) == "function" then
        local state = { done = false, aborted = false, inWorker = true }
        local okT, th = pcall(createThread, function()
            local okCall, r, e, n = pcall(_transact, payload, pid, budget, state)
            if okCall then
                state.resp, state.err, state.name = r, e, n
            else
                state.err = tostring(r)
            end
            state.done = true
        end)
        if okT and th ~= nil then
            local tStart, tElapsed = _nowMs(), 0
            while not state.done do
                local waited = _elapsedMs(tStart, tElapsed)
                if waited >= budget + kConnectRetryBudgetMs + (state.proofMs or 0) then
                    state.aborted = true
                    if state.conn ~= nil then state.conn.close() end
                    pcall(function() th.terminate() end)
                    return nil, "pipe RPC timed out after " .. tostring(budget) .. " ms"
                end
                local step = _pollIntervalMs(waited)
                sleep(step)
                tElapsed = tElapsed + step
                pump()
            end
            return state.resp, state.err, state.name
        end
    end

    -- No worker thread: the transaction blocks this thread, so give CE's message
    -- queue a timeslice to refill first.
    if type(sleep) == "function" then sleep(1) end
    return _transact(payload, pid, budget, { done = false, aborted = false, inWorker = false })
end
-- ---------- Pipe transport: END ----------------------------------------

local nextId = 0

local escapeMap = {
    ['\\'] = '\\\\', ['"']  = '\\"',  ['\n'] = '\\n',
    ['\r'] = '\\r',  ['\t'] = '\\t',  ['\b'] = '\\b',
    ['\f'] = '\\f',
}

local function escapeStr(s)
    local out = tostring(s):gsub('[\\"%c]', function(c)
        local m = escapeMap[c]
        if m then return m end
        return string.format('\\u%04X', string.byte(c))
    end)
    return '"' .. out .. '"'
end

-- Numbers are written and read with a dot whatever C numeric locale another
-- script of this CE session has set: string.format and tonumber both follow it.
local function localePoint()
    return string.format("%.1f", 0.5):match("^0(.-)5$") or "."
end
local function formatFloat(v)
    local s, dp = string.format("%.17g", v), localePoint()
    local i, j = s:find(dp, 1, true)
    if dp ~= "." and i then s = s:sub(1, i - 1) .. "." .. s:sub(j + 1) end
    return s
end
-- Text that already holds a decimal point other than the dot is no number, so
-- "1,000" is never 1.
local function parseNumber(v)
    if type(v) ~= "string" then return tonumber(v) end
    local dp = localePoint()
    if dp == "." then return tonumber(v) end
    if v:find(dp, 1, true) then return nil end
    return tonumber(v) or tonumber((v:gsub("%.", function() return dp end)))
end

-- Full JSON value parser with proper escape decoding (\n/\r/\t/\b/\f/
-- \uXXXX including UTF-16 surrogate pairs to valid UTF-8) and strict error
-- reporting on malformed tokens instead of `#m` on nil.
local function parseValue(s, i)
    if type(s) ~= "string" then error("expected JSON string") end
    local c = s:sub(i, i)
    if c == '"' then
        local out, j = {}, i + 1
        while j <= #s do
            local ch = s:sub(j, j)
            if ch == '\\' then
                local nx = s:sub(j + 1, j + 1)
                if     nx == '"' or nx == '\\' or nx == '/' then out[#out + 1] = nx
                elseif nx == 'n' then out[#out + 1] = '\n'
                elseif nx == 'r' then out[#out + 1] = '\r'
                elseif nx == 't' then out[#out + 1] = '\t'
                elseif nx == 'b' then out[#out + 1] = '\b'
                elseif nx == 'f' then out[#out + 1] = '\f'
                elseif nx == 'u' then
                    local hex = s:sub(j + 2, j + 5)
                    local cp = tonumber(hex, 16) or 0xFFFD
                    if cp >= 0xD800 and cp <= 0xDBFF and s:sub(j + 6, j + 7) == '\\u' then
                        local low = tonumber(s:sub(j + 8, j + 11), 16)
                        if low and low >= 0xDC00 and low <= 0xDFFF then
                            cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00)
                            j = j + 6
                        end
                    end
                    if     cp < 0x80 then
                        out[#out + 1] = string.char(cp)
                    elseif cp < 0x800 then
                        out[#out + 1] = string.char(
                            0xC0 + (cp >> 6),
                            0x80 + (cp & 0x3F))
                    elseif cp < 0x10000 then
                        out[#out + 1] = string.char(
                            0xE0 + (cp >> 12),
                            0x80 + ((cp >> 6) & 0x3F),
                            0x80 + (cp & 0x3F))
                    else
                        out[#out + 1] = string.char(
                            0xF0 + (cp >> 18),
                            0x80 + ((cp >> 12) & 0x3F),
                            0x80 + ((cp >> 6) & 0x3F),
                            0x80 + (cp & 0x3F))
                    end
                    j = j + 4
                else                  out[#out + 1] = nx end
                j = j + 2
            elseif ch == '"' then return table.concat(out), j + 1
            else out[#out + 1] = ch; j = j + 1 end
        end
        error("unterminated string at " .. tostring(i))
    elseif c == '{' then
        local t, j = {}, i + 1
        j = j + #(s:sub(j):match("^%s*") or "")
        if s:sub(j, j) == '}' then return t, j + 1 end
        while true do
            j = j + #(s:sub(j):match("^%s*") or "")
            local k; k, j = parseValue(s, j)
            j = j + #(s:sub(j):match("^%s*:%s*") or "")
            local v; v, j = parseValue(s, j); t[k] = v
            j = j + #(s:sub(j):match("^%s*") or "")
            local sep = s:sub(j, j)
            if sep == ',' then j = j + 1
            elseif sep == '}' then return t, j + 1
            else error("expected , or } at " .. tostring(j)) end
        end
    elseif c == '[' then
        local t, j = {}, i + 1
        j = j + #(s:sub(j):match("^%s*") or "")
        if s:sub(j, j) == ']' then return t, j + 1 end
        while true do
            j = j + #(s:sub(j):match("^%s*") or "")
            local v; v, j = parseValue(s, j); t[#t + 1] = v
            j = j + #(s:sub(j):match("^%s*") or "")
            local sep = s:sub(j, j)
            if sep == ',' then j = j + 1
            elseif sep == ']' then return t, j + 1
            else error("expected , or ] at " .. tostring(j)) end
        end
    elseif c == 't' then return true,  i + 4
    elseif c == 'f' then return false, i + 5
    elseif c == 'n' then return nil,   i + 4
    else
        local m = s:match("^%-?%d+%.?%d*[eE]?[%+%-]?%d*", i)
        if m == nil then error("bad value at " .. tostring(i)) end
        return parseNumber(m), i + #m
    end
end

local function rpc(cmd, args, timeoutMs)
    -- Drain CE's Windows message queue every RPC. registerClassSymbols on a
    -- 300+ method class issues that many back-to-back pipe round-trips on CE's
    -- main thread; without this CE appears hung for the duration of the loop.
    -- The timeslice that lets the queue refill comes from pipeTransact's wait,
    -- whose shortest poll is one sleep(1) -- up to one Windows timer tick.
    pump()
    nextId = nextId + 1
    local parts = {}
    for k, v in pairs(args or {}) do
        local val
        if type(v) == "number" then
            if math.type(v) == "integer" then val = string.format("%d", v)
            elseif v ~= v or v == math.huge or v == -math.huge then
                error(TAG .. " rpc(" .. tostring(cmd) .. "): '" .. tostring(k) ..
                      "' is a non-finite number")
            else val = formatFloat(v) end
        elseif type(v) == "boolean" then
            val = v and "true" or "false"
        else
            val = escapeStr(v)
        end
        parts[#parts + 1] = escapeStr(k) .. ":" .. val
    end
    local argsJson = next(parts) and ("{" .. table.concat(parts, ",") .. "}") or "{}"
    local line = string.format('{"id":%d,"cmd":%s,"args":%s}', nextId, escapeStr(cmd), argsJson)
    local resp, rerr = pipeTransact(line, timeoutMs)
    if resp == nil or resp == "" then
        error(TAG .. " rpc(" .. tostring(cmd) .. "): " .. tostring(rerr or "empty response"))
    end
    local trimmed = resp:match("^%s*(.-)%s*$")
    local okP, parsed = pcall(parseValue, trimmed, 1)
    if not okP then
        error(TAG .. " rpc(" .. tostring(cmd) .. ") JSON parse error: " .. tostring(parsed))
    end
    return parsed
end

-- ---------- Symbol registration ---------------------------------------

-- Backend per opened process: this chunk outlives a game, and the next one may
-- use the other backend. An answer without a backend is asked for again.
local cachedBackend = {}

local function detectBackend()
    local pid = getOpenedProcessID and getOpenedProcessID() or 0
    if cachedBackend[pid] ~= nil then return cachedBackend[pid] end
    local hs = rpc("handshake", {})
    local backend = hs.result and hs.result.backend
    if backend == nil then return "?" end
    cachedBackend = { [pid] = backend }
    return backend
end

-- Why a reply carries no usable result, as text; nil when it reports no error.
-- The pipe server answers an unknown command or a handler that threw with an
-- object {code, message}, a handler's own refusal is a string in `result`.
local function errText(resp)
    local e = resp.error or (resp.result and resp.result.error)
    if type(e) == "table" then e = e.message or e.code or "unspecified error" end
    if e then return tostring(e) end
    return nil
end

-- Registers every overload with code that `args` (of findMethodInstances) selects.
-- Two overloads can share a human suffix: it drops namespaces, and the return type
-- is no part of it. The first keeps the name, the next ones get _2, _3 and so on,
-- in metadata-token order, which is the same in every run of one game build. A
-- number never takes the name another overload has by itself. Two overloads that
-- share suffix and address are one symbol. Returns the symbols registered, the
-- overloads without code and the overloads seen, or nil after an error.
local function registerOverloads(args, verbose)
    local method = args.method
    local prefix = string.format("Unity:%s:%s%s.m_%s", args.assembly,
        (args.namespace ~= "" and (args.namespace .. ".") or ""), args.name, method)

    local resp = rpc("findMethodInstances", args)
    local r = resp.result
    local why = errText(resp)
    if why == nil and (r == nil or r.matches == nil) then why = "no result" end
    if why then
        err("%s: findMethodInstances failed: %s", prefix, why)
        return nil
    end
    log("Registering %d overload(s) under '%s__*' (sigFilter=%s)",
        tonumber(r.count) or 0, prefix, tostring(args.signatureMatch or "—"))

    -- CE symbol names have no case: "object" is "Object".
    local usable, taken, skipped = {}, {}, 0
    for i, m in ipairs(r.matches) do
        local addrInt = m.compiled and m.address and tonumber((m.address:gsub("^0x", "")), 16) or 0
        if addrInt == 0 then
            skipped = skipped + 1
            if verbose then warn("skip uncompiled overload: %s%s", method, m.signature or "") end
        else
            local suffix = m.humanSuffix or ("ovl" .. tostring(i))
            usable[#usable + 1] = { suffix = suffix, address = addrInt, match = m, index = i,
                                    token = tonumber(m.token) or 0 }
            taken[suffix:upper()] = true
        end
    end
    table.sort(usable, function(a, b)
        if a.token ~= b.token then return a.token < b.token end
        return a.index < b.index
    end)

    local registered, bySuffix = 0, {}
    for _, u in ipairs(usable) do
        local key = u.suffix:upper()
        local names = bySuffix[key]   -- address -> symbol
        local shared = names ~= nil
        if names == nil then
            names = {}
            bySuffix[key] = names
        end
        local sym = names[u.address]
        if sym == nil then
            local name = u.suffix
            if shared then
                local n = 2
                while taken[(u.suffix .. "_" .. n):upper()] do n = n + 1 end
                name = u.suffix .. "_" .. n
                taken[name:upper()] = true
            end
            sym = prefix .. "__" .. name
            names[u.address] = sym
            if registerSymbol then
                registerSymbol(sym, u.address, true)
                registered = registered + 1
            end
        end
        u.sym = sym
    end

    for _, u in ipairs(usable) do
        local names = bySuffix[u.suffix:upper()]
        if verbose or next(names, next(names)) ~= nil then
            log("  %s = %X  // %s %s%s", u.sym, u.address, u.match.returnType or "?", method,
                u.match.signature or "")
        end
    end
    return registered, skipped, #r.matches
end

--- Register CE symbols for every static field and method of the given
--- class. A method whose name is unique in the class is `.m_{Method}`; an
--- overloaded one is `.m_{Method}__{HumanSuffix}` per overload, as
--- registerMethodOverloads names it. Returns the number of static-field and
--- of method symbols registered.
---
--- @param assembly string
--- @param ns       string|nil  Namespace ("" if top-level)
--- @param name     string      Class name
--- @param opts     table|nil   {compileMethods=true|false, verbose=false}
function registerClassSymbols(assembly, ns, name, opts)
    opts = opts or {}
    local compileMethods = opts.compileMethods
    if compileMethods == nil then compileMethods = true end
    local verbose = opts.verbose == true

    local backend = detectBackend()
    local isMono  = backend == "Mono"

    local clsResp = rpc("getClassInfo",
                        { assembly = assembly, namespace = ns or "", name = name })
    local why = errText(clsResp)
    if why then
        err("getClassInfo failed: %s", why)
        return 0, 0
    end
    local info = clsResp.result
    if info == nil then err("no result"); return 0, 0 end

    local prefix = string.format("Unity:%s:%s%s%s",
        assembly, (ns and ns ~= "" and (ns .. ".") or ""), name, "")
    log("Registering symbols under '%s.*' (backend=%s)", prefix, backend)

    local statics, methods, methodFails = 0, 0, 0

    -- 1. Static fields — query the DLL for each field's runtime address.
    for _, f in ipairs(info.fields or {}) do
        if f["static"] then
            local sd = rpc("getStaticFieldData",
                           { assembly = assembly, namespace = ns or "", name = name, field = f.name })
            local addr = sd.result and sd.result.address
            if addr and #addr > 0 then
                local sym = prefix .. ".s_" .. f.name
                local addrInt = tonumber(addr:gsub("^0x", ""), 16)
                if registerSymbol then
                    registerSymbol(sym, addrInt, true)
                    statics = statics + 1
                end
            else
                warn("static field %s: no address (%s)", f.name, errText(sd) or "?")
            end
        end
    end

    -- 2. Overloaded names — neither getClassInfo nor monoCompileMethod tells two
    --    overloads apart, so each such name is asked for once, with signatures.
    --    On Mono that compiles, which compileMethods=false forbids.
    local sameName, methodList, overloadedNames = {}, {}, {}
    for _, m in ipairs(info.methods or {}) do sameName[m.name] = (sameName[m.name] or 0) + 1 end
    for _, m in ipairs(info.methods or {}) do
        if sameName[m.name] == 1 then
            methodList[#methodList + 1] = m
        elseif sameName[m.name] > 1 then
            overloadedNames[#overloadedNames + 1] = m.name
            sameName[m.name] = 0
        end
    end
    if compileMethods or backend == "IL2CPP" then
        for _, method in ipairs(overloadedNames) do
            local got, without, seen = registerOverloads(
                { assembly = assembly, namespace = ns or "", name = name, method = method }, verbose)
            if seen == 0 then
                err("%s.m_%s is overloaded, but findMethodInstances found no method", prefix, method)
            end
            methods = methods + (got or 0)
            methodFails = methodFails + (without or 0)
        end
    end

    -- 3. Methods with a name of their own — IL2CPP returns the address baked
    --    into the metadata via getClassInfo. Mono only knows the address after JIT compile, so
    --    we issue monoCompileMethod per method to force compilation. The
    --    address-already-populated check still runs first because Mono
    --    can pre-JIT some methods (e.g. ones called during scene load).
    --
    -- IMPORTANT: large classes (300+ methods) issue hundreds of back-to-back
    -- pipe RPCs, which starves CE's main-thread message pump and makes CE
    -- *appear* hung even though Lua is making forward progress. The progress
    -- log every 25 methods is a yield point — print writes to CE's console
    -- widget and lets CE service paint/input events between batches.
    local methodTotal = #methodList
    for i, m in ipairs(methodList) do
        if i % 25 == 0 then log("  progress: %d / %d methods", i, methodTotal) end
        local addr = m.address
        if (not addr or addr == "0x0" or addr == "") and isMono and compileMethods then
            if verbose then log("  JIT: %s", m.name) end
            local cm = rpc("monoCompileMethod",
                { assembly = assembly, namespace = ns or "", name = name, method = m.name })
            if cm.result and cm.result.address and #cm.result.address > 0 then
                addr = cm.result.address
            else
                -- Compile failures are common: abstract methods, generic
                -- definitions without instantiation, methods that touch
                -- unresolved AOT slots. Tally them but don't bail.
                methodFails = methodFails + 1
            end
        end
        if addr and addr ~= "0x0" and addr ~= "" then
            local addrInt = tonumber(addr:gsub("^0x", ""), 16)
            if addrInt and addrInt ~= 0 and registerSymbol then
                local sym = prefix .. ".m_" .. m.name
                registerSymbol(sym, addrInt, true)
                methods = methods + 1
            end
        end
    end

    if methodFails > 0 then
        log("Done: %d static-field + %d method symbols (%d methods without code).",
            statics, methods, methodFails)
    else
        log("Done: %d static-field + %d method symbols.", statics, methods)
    end
    return statics, methods
end

--- Register CE symbols for every overload of a single method, with each
--- overload disambiguated by its parameter-type suffix: the symbols that
--- `registerClassSymbols` registers for an overloaded name, without the rest
--- of the class.
---
--- Backend differences:
---   IL2CPP: addresses come from the AOT MethodInfo->methodPointer field —
---           every overload has a real address.
---   Mono:   the DLL JIT-compiles each match server-side via
---           mono_compile_method as part of findMethodInstances. Abstract
---           methods / generic definitions without instantiation come back
---           with compiled=false and are skipped here (matching the same
---           rule registerClassSymbols already applies).
---
--- Symbol shape:
---   Unity:{Asm}:{Ns}.{Cls}.m_{Method}__{HumanSuffix}
---
--- HumanSuffix is the symbol-safe parameter-type fingerprint emitted by
--- the DLL's MethodSignatureFormat.h. Same convention the
--- DiscreteUI overload picker uses for AA-script symbols, e.g.:
---   Vector3.Set(float, float, float)   → __3float
---   Vector3.Set(Vector3)               → __Vector3
---   Foo.Bar()                          → __noargs
---   Foo.Bar(string, Card, Point)       → __string_Card_Point
---
--- Overloads that share a HumanSuffix are numbered: the first keeps the name,
--- the next ones are __{HumanSuffix}_2, _3 and so on. They are numbered among the
--- overloads this call registers, so a sigFilter that leaves one of them gives it
--- the plain suffix. With DISCRETE_DEBUG = 1 the log shows the return type and
--- signature behind each of these names.
---
--- @param assembly  string
--- @param ns        string|nil   Namespace ("" if top-level)
--- @param name      string       Class name
--- @param method    string       Method name to enumerate overloads for
--- @param opts      table|nil    {sigFilter=string, verbose=bool}
---                               sigFilter narrows on the rendered signature
---                               substring (e.g. "Vector3" picks only the
---                               Vector3-arg overload).
--- @return integer  Number of symbols actually registered.
function registerMethodOverloads(assembly, ns, name, method, opts)
    opts = opts or {}
    local sigFilter = opts.sigFilter
    local verbose   = opts.verbose == true

    local args = { assembly = assembly, namespace = ns or "", name = name, method = method }
    if sigFilter and sigFilter ~= "" then args.signatureMatch = sigFilter end

    local registered, skipped = registerOverloads(args, verbose)
    if registered == nil then return 0 end

    if skipped > 0 then
        log("Done: %d overload symbol(s) registered, %d skipped (abstract / uncompilable).",
            registered, skipped)
    else
        log("Done: %d overload symbol(s) registered.", registered)
    end
    return registered
end

--- Register ONE specific overload under a caller-chosen short symbol name.
--- Same DLL path as registerMethodOverloads
--- (findMethodInstances → mono_compile_method server-side / AOT
--- pointer for IL2CPP) but trims the result to the first match
--- against `sigFilter` and uses the caller's name verbatim instead of
--- the long Unity:Asm:Ns.Cls.m_Method__suffix shape.
---
--- Designed as the runtime target for AA scripts produced by
--- Discrete's UI right-click "Create AA in CE" / "Send AA script to
--- CE Table" when the backend is Mono (no module → AOB scan would be
--- unstable across the JIT's multiple instantiations of the same
--- source method; calling back through the DLL is server-authoritative
--- and overload-precise).
---
--- @param symbolName string  CE symbol name to register under (e.g. "Mathf_Abs_int32").
--- @param assembly   string  Assembly name (e.g. "UnityEngine.CoreModule").
--- @param ns         string  Namespace ("" if global).
--- @param className  string  Class name.
--- @param methodName string  Method name.
--- @param sigFilter  string|nil  Optional substring of the rendered signature to
---                              disambiguate overloads (e.g. "(System.Int32)"
---                              vs "(System.Single)"). Pass nil/empty when
---                              there's only one overload — first compiled
---                              match wins.
--- @return boolean  true on success (symbol registered to a valid JIT address).
function registerMethodSymbol(symbolName, assembly, ns, className, methodName, sigFilter)
    if not symbolName or symbolName == "" then
        err("registerMethodSymbol: symbolName required"); return false
    end
    local args = {
        assembly  = assembly,
        namespace = ns or "",
        name      = className,
        method    = methodName,
    }
    if sigFilter and sigFilter ~= "" then args.signatureMatch = sigFilter end

    local okRpc, resp = pcall(rpc, "findMethodInstances", args)
    if not okRpc then
        err("%s: %s", symbolName, tostring(resp))
        return false
    end
    local why = errText(resp)
    if why then
        err("findMethodInstances failed for %s: %s", symbolName, why)
        return false
    end
    local r = resp.result
    if r == nil or r.matches == nil or #r.matches == 0 then
        err("%s: no overload matched (sigFilter=%s)", symbolName, tostring(sigFilter or "—"))
        return false
    end

    -- Only a compiled match has an address to register. Abstract methods and
    -- open generic definitions come back with compiled=false (Foo<T>(string)
    -- renders the same signature as its sibling Foo(string)), so they are not
    -- candidates and cannot make the filter ambiguous.
    local usable = {}
    for _, m in ipairs(r.matches) do
        local addr = m.address
        if m.compiled and addr and addr ~= "" then
            local addrInt = tonumber((addr:gsub("^0x", "")), 16)
            if addrInt and addrInt ~= 0 then
                usable[#usable + 1] = { match = m, address = addrInt }
            end
        end
    end
    if #usable == 0 then
        err("%s: all matched overloads were uncompiled/abstract", symbolName)
        return false
    end

    -- A non-empty sigFilter that leaves two addresses is ambiguous: refuse
    -- instead of silently picking one. With no filter, the first compiled match
    -- is by design.
    if sigFilter and sigFilter ~= "" then
        for i = 2, #usable do
            if usable[i].address ~= usable[1].address then
                err("%s: sigFilter '%s' is ambiguous — matched %d overloads (refusing to pick first):",
                    symbolName, sigFilter, #usable)
                for n, u in ipairs(usable) do
                    err("  [%d] %s%s  @ %s", n, methodName,
                        u.match.signature or "", tostring(u.match.address))
                end
                return false
            end
        end
    end

    local hit = usable[1]
    registerSymbol(symbolName, hit.address, true)
    log("%s = %X  // %s%s", symbolName, hit.address, methodName, hit.match.signature or "")
    return true
end

log("Loaded. registerClassSymbols(asm, ns, cls) — bulk class symbols.")
log("        registerMethodOverloads(asm, ns, cls, method [, {sigFilter=...}]) — overload-disambiguated symbols.")
log("        registerMethodSymbol(symName, asm, ns, cls, method [, sigFilter]) — single overload under chosen short name.")
