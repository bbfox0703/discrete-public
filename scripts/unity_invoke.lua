-- ============================================================
-- unity_invoke.lua — call managed Unity methods via the DLL pipe.
-- ============================================================
--
-- Sibling of `unity_symbols.lua`: invoke managed methods (Mono JIT or
-- IL2CPP AOT) from CE Lua with marshaled args + typed return values +
-- managed-exception capture.
--
-- Wire spec: docs/lua-invoke.md. Talks to the opened game's own pipe, as the
-- sibling scripts do; assumes the DLL is already injected (run
-- `unity_dump.lua` first, or have DiscreteUI.exe / a deployed proxy
-- inject it).
--
-- Quick start
-- -----------
-- dofile([[<CE-install>\discrete\unity_invoke.lua]])
--
-- -- Static call (Mathf.Abs):
-- local r = callUnityMethod(
--     "UnityEngine.CoreModule", "UnityEngine", "Mathf", "Abs",
--     { argInt32(-7) },
--     { signatureMatch = "(System.Int32)" })
-- print(r.ok, r.returnValue, r.returnType)  -- true, 7, System.Int32
--
-- -- Static call with a string arg + string return (String.Concat):
-- local r = callUnityMethod(
--     "mscorlib", "System", "String", "Concat",
--     { argString("Hello, "), argString("World") },
--     { signatureMatch = "(System.String, System.String)" })
-- print(r.returnValue)  -- "Hello, World"
--
-- -- Instance call (no args, returns uint):
-- local r = callUnityMethod(
--     "Assembly-CSharp", "", "ItemBundle", "get_numberOfItems",
--     {},
--     { instance = "0x16F8CEA0BE0", signatureMatch = "()" })
-- print(r.returnValue)  -- 1
--
-- -- Managed exception (Convert.ToByte(-1)):
-- local r = callUnityMethod(
--     "mscorlib", "System", "Convert", "ToByte",
--     { argInt32(-1) },
--     { signatureMatch = "(System.Int32)" })
-- print(r.ok, r.exception)
-- --> false, "System.OverflowException: Value was either too large or too..."
--
-- API
-- ---
--   callUnityMethod(asm, ns, class, method, args, opts) -> result
--       opts = { instance = "0x...", signatureMatch = "(System.Int32)" }
--       result = { ok, returnType, returnValue, exception, error, note,
--                  elapsedMs, method = { address, signature, humanSuffix } }
--       returnValue is nil for a null string; with a note, the method returned
--       something that could not be sent, and the note says why.
--
--   pcallUnityMethod(...)  -> ok, result    -- never throws; ok=false on RPC error
--
--   findOverloads(asm, ns, class, method, sigMatch?) -> { matches[], count }
--       wraps findMethodInstances; useful to prep a signatureMatch.
--
--   -- Inspector field write-back (primitives + raw address).
--   setField(fieldAddr, wireType, value)                     -> result
--   setInstanceField(instanceAddr, fieldOffset, wireType, value) -> result
--       result = { ok, address, fieldOffset, fieldAddress, type, written, error, ... }
--
-- Arg builders (pass these inside the `args` table):
--   argNull()             argBool(b)         argInt8(v)   argByte(v)
--   argInt16(v)           argUInt16(v)       argInt32(v)  argUInt32(v)
--   argInt64(v)           argUInt64(v)       argFloat(v)  argDouble(v)
--   argChar(c)            argString(s)       argAddress(hexStringOrNumber)
--
-- Result helpers:
--   asAddress(v)   "0x..." | number -> Lua number
--   prettyPrint(r) log a one-paragraph human-readable summary
--
-- See docs/lua-invoke.md for the full type-tag table, error-code list,
-- GC-root caveat, and the marshaling convention shared with the UI /
-- PowerShell smoke.

-- Logging convention (docs/lua-logging.md): log()/warn() print only when the
-- DEBUG flag (global DISCRETE_DEBUG == 1) is on. prettyPrint's success summary
-- rides log(), so a routine call is quiet unless you opt into output; managed
-- exceptions / pipe errors ride err(), which ALWAYS prints and sets the shared
-- _G.DISCRETE_HAD_ERROR flag so the generated AA that self-loads this file keeps
-- the Lua Engine open on a failed call.
local TAG = "[Discrete.invoke]"
local function _dbgOn() return (tonumber(rawget(_G, "DISCRETE_DEBUG")) or 0) >= 1 end
local function log (fmt, ...) if _dbgOn() then print(string.format(TAG .. " "      .. fmt, ...)) end end
local function warn(fmt, ...) if _dbgOn() then print(string.format(TAG .. " WARN " .. fmt, ...)) end end
local function err (fmt, ...)
    rawset(_G, "DISCRETE_HAD_ERROR", true)
    print(string.format(TAG .. " ERROR " .. fmt, ...))
end
-- Always-print (bypasses the DEBUG gate): prettyPrint is an explicit "show me
-- the result" call, so its output must appear even with DISCRETE_DEBUG off. The
-- CallMethod AA that emits prettyPrint(r) intentionally does NOT close the Lua
-- Engine (docs/lua-logging.md), so the result stays visible.
local function emit(fmt, ...) print(string.format(TAG .. " " .. fmt, ...)) end

-- ---------- Tiny JSON parser (response-shape-specific) ------------------
-- Minimal standalone parser (kept inline so this file stays drop-in).
-- Handles the response shapes
-- callMethod / findMethodInstances emit: top-level objects with string
-- keys, primitive / nested object / array values, basic escapes.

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

local function parseValue(s, i)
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
                    -- Decode \uXXXX (and UTF-16 surrogate pairs \uD800-\uDBFF
                    -- + \uDC00-\uDFFF) to valid UTF-8 (never CESU-8).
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
            elseif ch == '"' then
                return table.concat(out), j + 1
            else
                out[#out + 1] = ch; j = j + 1
            end
        end
        error("unterminated string at " .. i)
    elseif c == '{' then
        local t, j = {}, i + 1
        j = j + #(s:sub(j):match("^%s*") or "")
        if s:sub(j, j) == '}' then return t, j + 1 end
        while true do
            j = j + #(s:sub(j):match("^%s*") or "")
            local key; key, j = parseValue(s, j)
            j = j + #(s:sub(j):match("^%s*:%s*") or "")
            local val; val, j = parseValue(s, j); t[key] = val
            j = j + #(s:sub(j):match("^%s*") or "")
            local sep = s:sub(j, j)
            if     sep == ',' then j = j + 1
            elseif sep == '}' then return t, j + 1
            else error("expected , or } at " .. j) end
        end
    elseif c == '[' then
        local t, j = {}, i + 1
        j = j + #(s:sub(j):match("^%s*") or "")
        if s:sub(j, j) == ']' then return t, j + 1 end
        while true do
            j = j + #(s:sub(j):match("^%s*") or "")
            local val; val, j = parseValue(s, j); t[#t + 1] = val
            j = j + #(s:sub(j):match("^%s*") or "")
            local sep = s:sub(j, j)
            if     sep == ',' then j = j + 1
            elseif sep == ']' then return t, j + 1
            else error("expected , or ] at " .. j) end
        end
    elseif c == 't' then return true,  i + 4
    elseif c == 'f' then return false, i + 5
    elseif c == 'n' then return nil,   i + 4
    else
        local m = s:match("^%-?%d+%.?%d*[eE]?[%+%-]?%d*", i)
        if m == nil then error("bad value at " .. i) end
        return parseNumber(m), i + #m
    end
end

local function parseJson(s)
    s = s:match("^%s*(.-)%s*$")
    return (parseValue(s, 1))
end

-- ---------- JSON serializer (callMethod has nested args array) ----------
-- Sibling scripts only send flat key-value request args, so they get away
-- with hand-built `{"k":v}` strings. callMethod's `args` is an array of
-- {type, value} objects, so we need a real serializer that handles arrays
-- vs objects + nested values. Kept tiny and request-shape-specific —
-- doesn't try to handle every JSON edge case the parser does.

local escapeMap = {
    ['\\'] = '\\\\', ['"']  = '\\"',  ['\n'] = '\\n',
    ['\r'] = '\\r',  ['\t'] = '\\t',  ['\b'] = '\\b',
    ['\f'] = '\\f',
}

local function escapeStr(s)
    local out = s:gsub('[\\"%c]', function(c)
        local m = escapeMap[c]
        if m then return m end
        return string.format('\\u%04X', string.byte(c))
    end)
    return '"' .. out .. '"'
end

local serialize  -- fwd-decl

-- A table with this metatable is an already-rendered JSON token: serialize()
-- emits its `token` verbatim. It carries values a Lua number cannot hold, such
-- as the upper half of the UInt64 range.
local RAW_JSON = {}
local function rawJson(token) return setmetatable({ token = token }, RAW_JSON) end

-- Render a Lua number as a JSON number that reads back bit-identical: integers
-- through %d, floats through %.17g (tostring keeps 14 digits only). NaN and
-- Infinity have no JSON number form and raise, so a caller never sends a value
-- the DLL would read as something else.
local function numberToJson(v)
    if math.type(v) == "integer" then return string.format("%d", v) end
    if v ~= v or v == math.huge or v == -math.huge then
        error(TAG .. " cannot serialize a non-finite number (" .. tostring(v) .. ")")
    end
    if v == 0 and 1 / v < 0 then return "-0.0" end
    if v == math.floor(v) and math.abs(v) < 1e15 then
        return string.format("%d", v)
    end
    return formatFloat(v)
end

-- Detect "array-shaped" Lua tables: 1..#t with no string keys. Empty
-- table is treated as object {}; callers needing an empty array build
-- it explicitly via `{ [0]=true }` workaround — but in practice we never
-- send an empty array (empty `args` is omitted entirely).
local function isArray(t)
    local n = 0
    for k, _ in pairs(t) do
        if type(k) ~= "number" then return false end
        if k > n then n = k end
    end
    return n == #t
end

serialize = function(v)
    local ty = type(v)
    if v == nil           then return "null" end
    if ty == "boolean"    then return v and "true" or "false" end
    if ty == "number"     then return numberToJson(v) end
    if ty == "string"     then return escapeStr(v) end
    if ty == "table" then
        if getmetatable(v) == RAW_JSON then return v.token end
        if next(v) == nil then return "{}" end
        if isArray(v) then
            local parts = {}
            for i = 1, #v do parts[i] = serialize(v[i]) end
            return "[" .. table.concat(parts, ",") .. "]"
        end
        local parts = {}
        for k, val in pairs(v) do
            parts[#parts + 1] = escapeStr(tostring(k)) .. ":" .. serialize(val)
        end
        return "{" .. table.concat(parts, ",") .. "}"
    end
    error(TAG .. " cannot serialize " .. ty)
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

local function rpc(cmd, args, timeoutMs)
    pump()
    nextId = nextId + 1
    local id = nextId

    local argsJson = (args == nil or next(args) == nil) and "{}" or serialize(args)
    local line = string.format('{"id":%d,"cmd":%s,"args":%s}',
                               id, escapeStr(cmd), argsJson)

    local resp, rerr = pipeTransact(line, timeoutMs)
    if resp == nil then
        error(TAG .. " " .. tostring(cmd) .. ": " .. tostring(rerr))
    end
    return parseJson(resp)
end

-- ---------- Arg builders ------------------------------------------------
-- One per wire `type` tag from docs/lua-invoke.md. These keep callers from
-- hand-typing `{type="int32", value=...}` for every arg — both clearer at
-- the call site and harder to typo.

-- 64-bit integers must reach the wire exactly. A Lua 5.3 integer is signed 64
-- bit, and a decimal literal or tonumber() beyond its range does not keep its
-- value (it wraps or becomes a float, depending on the 5.3 release), so these
-- range-check decimal strings as text. They accept an integer (for uint64 a negative one is the two's-complement bit
-- pattern of a hex literal such as 0xFFFFFFFFFFFFFFFF), a decimal or 0x string,
-- or a float that holds an exact integer, and raise on anything else.
local kU64MaxText    = "18446744073709551615"
local kI64MaxText    = "9223372036854775807"
local kI64MinAbsText = "9223372036854775808"

-- True when the digit string is <= the limit, both without leading zeros.
local function digitsWithin(s, limit)
    return #s < #limit or (#s == #limit and s <= limit)
end

-- Decimal text of an integer's bit pattern read as unsigned.
local function uint64Text(n)
    if n >= 0 then return string.format("%d", n) end
    local tens = (n >> 1) // 5      -- unsigned n // 10
    return string.format("%d%d", tens, n - tens * 10)
end

local function hexStringToInt(s)
    local hex = s:match("^0[xX](%x+)$")
    if hex == nil then return nil end
    hex = hex:gsub("^0+", "")
    if #hex > 16 then return nil end
    return tonumber("0x" .. (hex == "" and "0" or hex))
end

local function int64Value(v, label)
    local n = v
    if type(v) == "string" then
        local s = v:match("^%s*(.-)%s*$")
        local sign, digits = s:match("^([+-]?)(%d+)$")
        if digits ~= nil then
            digits = digits:gsub("^0+(%d)", "%1")
            if not digitsWithin(digits, sign == "-" and kI64MinAbsText or kI64MaxText) then
                n = nil
            elseif digits == kI64MinAbsText then
                n = math.mininteger
            else
                n = tonumber(digits)
                if sign == "-" then n = -n end
            end
        else
            n = hexStringToInt(s)
        end
    end
    if math.type(n) == "float" and n >= -2^63 and n < 2^63 then n = math.tointeger(n) end
    if math.type(n) ~= "integer" then
        error(TAG .. " " .. label .. ": not an exact 64-bit integer: " .. tostring(v))
    end
    return n
end

local function uint64Value(v, label)
    local n = v
    if type(v) == "string" then
        local s = v:match("^%s*(.-)%s*$")
        if s:match("^%d+$") then
            s = s:gsub("^0+(%d)", "%1")
            if digitsWithin(s, kU64MaxText) then return rawJson(s) end
            n = nil
        else
            n = hexStringToInt(s)
        end
    end
    if math.type(n) == "float" then
        if n >= 0 and n < 2^63 then         n = math.tointeger(n)
        elseif n >= 2^63 and n < 2^64 then  n = math.tointeger(n - 2^64)
        end
    end
    if math.type(n) ~= "integer" then
        error(TAG .. " " .. label .. ": not an exact unsigned 64-bit integer: " .. tostring(v))
    end
    if n >= 0 then return n end
    return rawJson(uint64Text(n))
end

-- JSON has no NaN / Infinity; the DLL reads these tags for float / double args.
local function floatValue(v, label)
    local n = parseNumber(v)
    if n == nil then
        error(TAG .. " " .. label .. ": expected a number, got " .. tostring(v))
    end
    if n ~= n then return "NaN" end
    if n == math.huge then return "Infinity" end
    if n == -math.huge then return "-Infinity" end
    return n
end

-- Lua counts 0 and "false" as true, which a caller handing over a flag never means.
local function boolValue(v, label)
    if type(v) == "boolean" then return v end
    if type(v) == "number"  then return v ~= 0 end
    if type(v) == "string"  then
        local s = v:lower()
        if s == "true"  or s == "1" then return true  end
        if s == "false" or s == "0" then return false end
    end
    error(TAG .. " " .. label .. ": bad bool value: " .. tostring(v))
end

-- A nil value would leave its key out of the JSON, so every builder refuses one.
function argNull()                  return { type = "null"   } end
function argBool(v)                 return { type = "bool",   value = boolValue(v, "argBool") } end
function argByte(v)                 return { type = "byte",   value = int64Value(v, "argByte") } end
function argInt8(v)                 return { type = "sbyte",  value = int64Value(v, "argInt8") } end  -- alias for clarity
function argSByte(v)                return { type = "sbyte",  value = int64Value(v, "argSByte") } end
function argInt16(v)                return { type = "int16",  value = int64Value(v, "argInt16") } end
function argUInt16(v)               return { type = "uint16", value = int64Value(v, "argUInt16") } end
function argInt32(v)                return { type = "int32",  value = int64Value(v, "argInt32") } end
function argUInt32(v)               return { type = "uint32", value = int64Value(v, "argUInt32") } end
function argInt64(v)                return { type = "int64",  value = int64Value(v, "argInt64") } end
function argUInt64(v)               return { type = "uint64", value = uint64Value(v, "argUInt64") } end
function argFloat(v)                return { type = "float",  value = floatValue(v, "argFloat") } end
function argDouble(v)               return { type = "double", value = floatValue(v, "argDouble") } end
function argChar(v)
    -- Accept either a 1-char string or a numeric code-unit. The DLL handler
    -- accepts both forms, but normalising on the Lua side keeps the JSON
    -- compact and removes one source of "char came through as 0".
    if type(v) == "string" and #v == 1 then
        return { type = "char", value = string.byte(v) }
    end
    if type(v) == "string" and v ~= "" then return { type = "char", value = v } end
    if type(v) == "string" then error(TAG .. " argChar: an empty string has no character") end
    return { type = "char", value = int64Value(v, "argChar") }
end
function argString(s)
    if s == nil then error(TAG .. " argString: nil is no string (a null reference is argNull())") end
    return { type = "string", value = tostring(s) }
end

-- Address arg — accepts a hex string ("0x..." or bare hex) or a Lua
-- number. Internally normalised to "0x..." per the DLL's parseAddr
-- preference.
function argAddress(v)
    local s
    if     type(v) == "number" then s = string.format("0x%X", v)
    elseif type(v) == "string" then
        v = v:gsub("%s", "")
        if v:sub(1, 2):lower() == "0x" then s = v
        else                                 s = "0x" .. v end
    else
        error(TAG .. " argAddress: expected number or hex string, got " .. type(v))
    end
    return { type = "address", value = s }
end

-- Value-struct arg (Vector3 / Quaternion / user struct). `bytes` is the
-- struct's raw little-endian memory image as a hex string; the DLL points the
-- runtime_invoke param slot at these bytes (value-type marshaling convention).
-- See argVector3 / argQuaternion for the common cases.
function argValueStruct(bytesHex)
    return { type = "value-struct", bytes = bytesHex }
end

-- Pack N Lua numbers as little-endian 32-bit floats → hex string. Requires
-- Lua 5.3+ (Cheat Engine 7.5+) for string.pack — value-struct args are gated
-- on that anyway.
local function floatsToHex(...)
    if not string.pack then
        error(TAG .. " value-struct args need Lua 5.3+ (Cheat Engine 7.5+)")
    end
    local raw = string.pack("<" .. string.rep("f", select("#", ...)), ...)
    return (raw:gsub(".", function(c) return string.format("%02x", string.byte(c)) end))
end

--- UnityEngine.Vector3 arg (3 contiguous little-endian floats).
function argVector3(x, y, z)     return argValueStruct(floatsToHex(x, y, z))    end
--- UnityEngine.Quaternion arg (4 little-endian floats, x/y/z/w).
function argQuaternion(x, y, z, w) return argValueStruct(floatsToHex(x, y, z, w)) end

-- ---------- Public API --------------------------------------------------

-- A float reply that JSON has no number for comes as the tag that an argument takes.
local NON_FINITE = { ["NaN"] = 0/0, ["Infinity"] = math.huge, ["-Infinity"] = -math.huge }

--- Invoke a managed method. Returns the parsed result table; throws on
--- pipe / dispatch errors (use `pcallUnityMethod` for non-throwing form).
---
--- @param assembly       string            e.g. "Assembly-CSharp"
--- @param namespace      string            e.g. "MainGame" (empty for global)
--- @param class          string            e.g. "PLY_WORK"
--- @param method         string            e.g. "AddGrowHpMax"
--- @param args           table             array of arg* builders' tables
--- @param opts           table?            { instance = "0x...", signatureMatch = "..." }
--- @return               table             { ok, returnType, returnValue, exception, error, elapsedMs, method }
function callUnityMethod(assembly, namespace, class, method, args, opts)
    if assembly == nil or class == nil or method == nil then
        error(TAG .. " callUnityMethod: assembly, class, method are required")
    end
    if args ~= nil and type(args) ~= "table" then
        error(TAG .. " callUnityMethod: args must be a table (or nil)")
    end
    opts = opts or {}

    local body = {
        assembly  = assembly,
        ["namespace"] = namespace or "",
        name      = class,
        method    = method,
        args      = args or {},
    }
    if opts.signatureMatch and opts.signatureMatch ~= "" then
        body.signatureMatch = opts.signatureMatch
    end
    if opts.instance and opts.instance ~= "" then
        -- Accept number too — normalise to hex string.
        if type(opts.instance) == "number" then
            body.instance = string.format("0x%X", opts.instance)
        else
            body.instance = tostring(opts.instance)
        end
    end
    -- Run on the Unity main thread (required for engine methods
    -- that touch the scene graph, e.g. Transform.set_position).
    local rpcTimeoutMs = tonumber(opts.rpcTimeoutMs)
    if opts.mainThread then
        body.main_thread = true
        local mt = tonumber(opts.mainThreadTimeoutMs)
        if mt ~= nil then
            if mt < 1 then mt = 1 elseif mt > 60000 then mt = 60000 end
            body.main_thread_timeout_ms = mt
        end
        if rpcTimeoutMs == nil then
            rpcTimeoutMs = math.max(kDefaultRpcTimeoutMs, (mt or 5000) + 5000)
        end
    end
    -- Opt into value-type-by-value return decode (get_position et al) — the DLL
    -- echoes the struct bytes in result.returnStructBytes (decode via
    -- decodeStructFloats). returnStructSize is a fallback for the byte count.
    if opts.returnStruct then
        body.returnStruct = true
        if opts.returnStructSize then body.returnStructSize = opts.returnStructSize end
    end

    local resp = rpc("callMethod", body, rpcTimeoutMs)
    if resp.error then
        error(TAG .. " pipe error " .. tostring(resp.error.code or "?") ..
              ": " .. tostring(resp.error.message or "?"))
    end
    local result = resp.result or {}
    if result.returnType == "System.Single" or result.returnType == "System.Double" then
        result.returnValue = NON_FINITE[result.returnValue] or result.returnValue
    end
    return result
end

-- ---------- Teleport helpers (wave 1) -----------------------------------
-- Unity has no universal player chain, so YOU identify the player object
-- (e.g. via findInstances) and pass its managed instance address here. All
-- Transform calls run on the Unity main thread. Requires Lua 5.3+ (CE 7.5+)
-- for the value-struct float packing.

local function hexToRaw(hex)
    return (hex:gsub("..", function(cc) return string.char(tonumber(cc, 16)) end))
end

--- Decode a value-struct return (result.returnStructBytes) into `count`
--- little-endian floats. Returns nil when the field is absent or too short.
function decodeStructFloats(result, count)
    if not result or not result.returnStructBytes then return nil end
    local raw = hexToRaw(result.returnStructBytes)
    if #raw < 4 * count then return nil end
    -- string.unpack returns the position after the last float too.
    local floats = { string.unpack("<" .. string.rep("f", count), raw) }
    return table.unpack(floats, 1, count)
end

-- UnityEngine engine types live in UnityEngine.CoreModule (modular Unity) or
-- the monolithic UnityEngine assembly. Try CoreModule first, and the other one
-- when the game has no such assembly or no such class in it.
local ENGINE_ASMS = { "UnityEngine.CoreModule", "UnityEngine" }

local function isNotHere(e)
    e = tostring(e or "")
    return e:find("assembly not found", 1, true) ~= nil or e:find("class not found", 1, true) ~= nil
end

local function callEngine(class, method, instance, args, o)
    o = o or {}
    local last
    for _, asm in ipairs(ENGINE_ASMS) do
        local r = callUnityMethod(asm, "UnityEngine", class, method, args or {}, {
            instance         = instance,
            mainThread       = true,
            signatureMatch   = o.signatureMatch,
            returnStruct     = o.returnStruct,
            returnStructSize = o.returnStructSize,
        })
        if not isNotHere(r.error) then return r end
        -- A game without the module has no single DLL either: keep the miss that names the module.
        if not (last and r.error:find("assembly not found", 1, true)) then last = r end
    end
    return last
end

--- Resolve the UnityEngine.Transform of a target instance (hex string).
--- Pass isGameObject=true when the address is a GameObject.
function unityResolveTransform(instance, isGameObject)
    local r = callEngine(isGameObject and "GameObject" or "Component",
                         "get_transform", instance, {})
    if r.error then error(TAG .. " resolve transform: " .. tostring(r.error)) end
    if not r.ok then error(TAG .. " resolve transform failed: " .. tostring(r.exception)) end
    return r.returnValue
end

--- Read a Transform's world position → x, y, z (nil on failure).
function unityGetPosition(transformAddr)
    local r = callEngine("Transform", "get_position", transformAddr, {},
                        { returnStruct = true, returnStructSize = 12 })
    if r.error or not r.ok then return nil end
    return decodeStructFloats(r, 3)
end

--- Write a Transform's world position to (x, y, z).
function unitySetPosition(transformAddr, x, y, z)
    local r = callEngine("Transform", "set_position", transformAddr,
                        { argVector3(x, y, z) }, { signatureMatch = "Vector3" })
    if r.error then error(TAG .. " set_position: " .. tostring(r.error)) end
    if not r.ok then error(TAG .. " set_position failed: " .. tostring(r.exception)) end
    return true
end

--- One-shot teleport: resolve the target's Transform and move it to (x,y,z).
--- @param opts table?  { isGameObject = false }
function unityTeleportTo(instance, x, y, z, opts)
    opts = opts or {}
    return unitySetPosition(unityResolveTransform(instance, opts.isGameObject), x, y, z)
end

--- Non-throwing wrapper. Returns (true, result) on success, (false,
--- errMessage) on pipe / dispatch failure. Managed exceptions still come
--- back as ok=true with `result.ok=false, result.exception="Type: msg"`.
function pcallUnityMethod(assembly, namespace, class, method, args, opts)
    local ok, r = pcall(callUnityMethod, assembly, namespace, class, method, args, opts)
    if not ok then return false, r end
    return true, r
end

--- Wrap `findMethodInstances` so users can prep a signatureMatch from CE
--- Lua before calling. Returns the parsed `{matches, count, error}`
--- payload. Useful when an overload disambiguation isn't obvious — e.g.
--- `Mathf.Abs` has 6 overloads; this lets you list them and pick.
function findOverloads(assembly, namespace, class, method, sigMatch)
    if assembly == nil or class == nil or method == nil then
        error(TAG .. " findOverloads: assembly, class, method are required")
    end
    local body = {
        assembly  = assembly,
        ["namespace"] = namespace or "",
        name      = class,
        method    = method,
    }
    if sigMatch and sigMatch ~= "" then body.signatureMatch = sigMatch end
    local resp = rpc("findMethodInstances", body)
    if resp.error then
        error(TAG .. " pipe error: " .. tostring(resp.error.message or "?"))
    end
    return resp.result or {}
end

-- ---------- Result helpers ---------------------------------------------

--- Convert a returnValue (or an arg) that's an address to a Lua number.
--- Accepts a "0x..." hex string, bare hex string, or already-a-number.
--- Returns nil for null / empty / unparseable input.
function asAddress(v)
    if type(v) == "number" then return v end
    if type(v) == "string" then
        if v == "" then return nil end
        if v:sub(1, 2):lower() == "0x" then return tonumber(v:sub(3), 16) end
        return tonumber(v, 16)
    end
    return nil
end

--- Pretty-print a callUnityMethod result to CE's Lua console. Returns
--- the same table so callers can `prettyPrint(callUnityMethod(...))`.
function prettyPrint(r)
    if r == nil then emit("(no result)"); return r end
    if r.error and r.error ~= "" then
        err("call failed: %s", tostring(r.error))
        return r
    end
    local m = r.method or {}
    local addr = m.address or "?"
    local sig  = m.signature or "?"
    if r.exception and r.exception ~= "" then
        err("managed exception @ %s%s  (%sms)", addr, sig, tostring(r.elapsedMs or 0))
        err("  %s", r.exception)
        return r
    end

    local rv = r.returnValue
    local rt = r.returnType or "?"
    local rendered
    if rv == nil then
        rendered = (r.note and r.note ~= "") and "(not shown, see the note)" or "(null)"
    elseif type(rv) == "number" then
        if rt == "System.UInt64" and math.type(rv) == "integer" then
            rendered = uint64Text(rv)
        elseif rv == math.floor(rv) and math.abs(rv) < 1e15 then
            rendered = string.format("%d", rv)
        else
            -- floatValue: how Lua spells a NaN is up to the C library.
            rendered = tostring(floatValue(rv, "returnValue"))
        end
    elseif type(rv) == "boolean" then
        rendered = rv and "true" or "false"
    else
        rendered = tostring(rv)
    end

    emit("%s%s -> %s = %s  (%sms)",
        m.humanSuffix or "?",
        sig,
        rt,
        rendered,
        tostring(r.elapsedMs or 0))
    if r.note and r.note ~= "" then emit("note: %s", r.note) end
    return r
end

-- ---------- Inspector field write-back ---------------------
--
-- setField / setInstanceField wrap the setInstanceField pipe RPC
-- (spec: docs/pipe-protocol.md §"setInstanceField"). Inverse of the
-- per-field read in walkInstance — given a field's storage address +
-- wire type + a typed value, writes sizeof(type) bytes through the DLL's
-- SEH-protected SafeWriteBytes.
--
-- Writable types: primitives (bool / int8..int64 / uint8..uint64 / float /
-- double / char) plus raw address. Reference types (System.String, object
-- pointer) are not: they need mono_string_new / il2cpp_string_new plus
-- proper GC-root marshaling.
--
-- The DLL accepts both shortform wire tags ("int32") and CLR-style names
-- ("System.Int32") — pass whatever the walkInstance row gave you.
--
-- Quick start:
--   -- Write 999 into a field at +0x28 of an instance:
--   local r = setInstanceField("0x1F8CEA0BE0", 0x28, "int32", 999)
--   if r.ok then log("wrote %d bytes", r.written)
--   else      err("write failed: %s", r.error or "?") end
--
--   -- When you already have the field's storage address (e.g. from a
--   -- walkInstance row's `address`), use setField(addr, type, value):
--   local r = setField("0x1F8CEA0C08", "float", 3.14)
--
--   -- Boolean: 0/1, true/false, "true"/"false" all accepted:
--   setField("0x1234", "bool", true)
--
--   -- Address (raw 8-byte pointer write):
--   setField("0x1234", "address", "0x00007FFE12345678")
--
-- API
-- ---
--   setField(fieldAddr, type, value)                        -> result
--   setInstanceField(instanceAddr, fieldOffset, type, value) -> result
--
-- result = { ok, address, fieldOffset, fieldAddress, type, written, error, size, hint }
--   - ok        true on success, false otherwise
--   - written   bytes actually written on success
--   - error     soft-error message ("memory not writable" / "'value' out
--               of range for ..." / "unsupported type '...'"). Pipe-level
--               errors throw via the underlying rpc() call; managed
--               exceptions don't apply (no managed code runs).

--- Normalise an address argument to the "0x..." hex string the DLL
--- expects. Accepts a hex string (with or without 0x prefix) or a Lua
--- number.
local function _normalizeAddr(v, label)
    if type(v) == "number" then return string.format("0x%X", v) end
    if type(v) == "string" then
        v = v:gsub("%s", "")
        if v:sub(1, 2):lower() == "0x" then return v end
        return "0x" .. v
    end
    error(TAG .. " " .. label .. ": expected address (number or hex string), got " .. type(v))
end

--- Normalise the JSON value sent over the wire based on the wire type.
--- Same per-type rules as the DLL handler's marshaling — keeping the
--- conversion on the Lua side means error messages surface immediately
--- instead of round-tripping through a "memory not writable" reply.
local function _wireValueFor(wireType, v)
    if type(wireType) ~= "string" then
        error(TAG .. " setField: 'type' must be a string, got " .. type(wireType))
    end
    local t = wireType:lower()
    if t == "bool" or t == "boolean" or t == "system.boolean" then
        return boolValue(v, "setField")
    end
    if t == "int64"  or t == "long"   or t == "system.int64"  then
        return int64Value(v, "setField")
    end
    if t == "uint64" or t == "ulong"  or t == "system.uint64" then
        return uint64Value(v, "setField")
    end
    -- Numeric primitives — pass the Lua number through; the DLL clamps
    -- to the type's range and returns a soft error if out-of-range.
    if t == "byte"   or t == "uint8"  or t == "system.byte"
    or t == "sbyte"  or t == "int8"   or t == "system.sbyte"
    or t == "int16"  or t == "short"  or t == "system.int16"
    or t == "uint16" or t == "ushort" or t == "system.uint16"
    or t == "int32"  or t == "int"    or t == "system.int32"
    or t == "uint32" or t == "uint"   or t == "system.uint32"
    or t == "float"  or t == "single" or t == "system.single"
    or t == "double" or t == "system.double" then
        if type(v) ~= "number" then
            -- Tolerate a numeric string ("999"). Reject anything else.
            local n = parseNumber(v)
            if n == nil then
                error(TAG .. " setField: value for " .. wireType .. " must be a number, got " .. type(v))
            end
            return n
        end
        return v
    end
    if t == "char" or t == "system.char" then
        if type(v) == "string" and #v == 1 then return string.byte(v) end
        if type(v) == "number" then return v end
        error(TAG .. " setField: char value must be a single-char string or numeric code unit")
    end
    if t == "address" or t == "intptr" or t == "uintptr" or t == "ptr"
    or t == "system.intptr" or t == "system.uintptr" then
        return _normalizeAddr(v, "setField address value")
    end
    -- Unknown type — let the DLL reject it; caller still gets a soft
    -- error rather than a Lua throw, matching the rest of this script.
    return v
end

--- Write a primitive value to an instance field. Combines the
--- `instanceAddress + fieldOffset = fieldAddress` indirection that
--- mirrors the wire RPC shape — pass either form (set offset=0 if the
--- address you already have IS the field storage).
---
--- @param instanceAddr  number|string  instance start address
--- @param fieldOffset   integer        cumulative bytes from the instance base (0 if pre-computed)
--- @param wireType      string         "int32" / "float" / "bool" / "address" / ...
--- @param value         any            typed per the wireType (see _wireValueFor)
--- @return              table          { ok, address, fieldOffset, fieldAddress, type, written, error, ... }
function setInstanceField(instanceAddr, fieldOffset, wireType, value)
    if instanceAddr == nil then
        error(TAG .. " setInstanceField: instanceAddr is required")
    end
    if type(fieldOffset) ~= "number" then
        error(TAG .. " setInstanceField: fieldOffset must be a number")
    end
    local body = {
        address     = _normalizeAddr(instanceAddr, "setInstanceField address"),
        fieldOffset = fieldOffset,
        type        = wireType,
        value       = _wireValueFor(wireType, value),
    }
    local resp = rpc("setInstanceField", body)
    if resp.error then
        error(TAG .. " pipe error " .. tostring(resp.error.code or "?") ..
              ": " .. tostring(resp.error.message or "?"))
    end
    return resp.result or {}
end

--- Convenience wrapper for the "I already have the field's storage
--- address" path — pass fieldOffset=0 implicitly. Most CE Lua callers
--- will use this form because the inspector / address-finder hand them
--- the exact field address.
---
--- @param fieldAddr  number|string  storage address of the field
--- @param wireType   string         "int32" / "float" / "bool" / "address" / ...
--- @param value      any            typed per the wireType
--- @return           table          same as setInstanceField
function setField(fieldAddr, wireType, value)
    return setInstanceField(fieldAddr, 0, wireType, value)
end

log("Loaded. callUnityMethod(asm, ns, class, method, args, opts) — see header comment for examples.")
