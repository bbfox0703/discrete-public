--[[
ce_table_bootstrap.lua — Mode B deployment reference for CE-table publishers.

The "Mode B" pattern lets you ship a single .CT file to end users with
zero external dependencies — no DiscreteUI.exe, no manual DLL copy
into Cheat Engine's install dir, no proxy `version.dll` next to the
game. Everything (backend DLL + Lua bridges) is embedded inside the
.CT, extracted to %TEMP% on table-activate, then loaded.

================================================================
How to embed files in your .CT
================================================================

1. In Cheat Engine: Table menu → Add file… → pick the file from the
   dist/ folder of the discrete repo. Repeat for each file you need:

   Required:
     Discrete-Mono.dll      OR  Discrete-IL2CPP.dll
     (whichever backend your target game uses; embed BOTH if your .CT
      targets a multi-backend game like Farthest Frontier)

     discrete_utils.lua
     unity_dump.lua            (the bridge itself — see note below: it runs
                                on dofile(), there is no inject() to call)

   If targeting 32-bit games:
     Discrete-Mono.dll      (x86 build from dist/x86/; embed under
                                a distinct table-file name like
                                "Discrete-Mono-x86.dll" to avoid
                                colliding with the x64 entry)

   Optional, based on which RPCs your table actually uses:
     unity_symbols.lua         (registersymbol bulk loader)
     unity_invoke.lua          (callMethod from Lua)
     mono_registersymbol_helpers.lua  (DLL-free Mono register path)

2. Copy this file's `bootstrap()` function into your .CT's autorun
   Lua script. Customise `FILES_TO_EXTRACT` for the files you
   embedded. Call `bootstrap()` from your [ENABLE] / activation
   script.

================================================================
What this script does on table-activate
================================================================

  1. Decide TEMP target dir = %TEMP%\Discrete_Dumper\<table-id>\
  2. Detect the target process's backend (Mono / IL2CPP) + bitness
  3. Extract the embedded Lua files, and the matching backend DLL unless
     the game has one loaded already (its file would be locked)
  4. dofile() unity_dump.lua, which injects that DLL, starts the pipe and
     checks that the pipe answers for this game. It does its work AT LOAD
     TIME and returns the outcome — there is no inject() to call
     afterwards; calling one gives "attempt to call a nil value"
  5. dofile() the helper bridges, which define globals (callUnityMethod etc.)

A step that fails raises an error, so CE does not tick the entry.

================================================================
]]--

-- Per-CT identifier so multiple Mode-B tables on the same machine
-- don't stomp on each other's extracted files. Change this PER TABLE
-- (use the game name or a uuid) so concurrent table opens stay isolated.
local TABLE_ID = "default-table"

-- Files this CT embeds. Edit to match what you actually embedded.
-- Keys are the table-file names (Table menu → Add file… → "Save as");
-- values describe what to do with each on extract.
--   kind = "dll-mono-x64"   → 64-bit Mono backend
--   kind = "dll-mono-x86"   → 32-bit Mono backend
--   kind = "dll-il2cpp-x64" → 64-bit IL2CPP backend
--   kind = "lua-main"       → The main bridge (must be unity_dump.lua). NOTE: it
--                             has NO inject() function — dofile()ing it runs the
--                             whole thing and returns the outcome.
--   kind = "lua-utils"      → Shared utilities (discrete_utils.lua) — needed by unity_dump.lua
--   kind = "lua-helper"     → Other optional bridges (unity_invoke / unity_symbols / etc.)
local FILES_TO_EXTRACT = {
    -- ----- Backend DLLs (embed only the ones your target needs) ----
    -- ["Discrete-Mono.dll"]      = { kind = "dll-mono-x64"   },
    -- ["Discrete-IL2CPP.dll"]    = { kind = "dll-il2cpp-x64" },
    -- ["Discrete-Mono-x86.dll"]  = { kind = "dll-mono-x86"   },

    -- ----- Required Lua --------------------------------------------
    ["discrete_utils.lua"] = { kind = "lua-utils" },
    ["unity_dump.lua"]     = { kind = "lua-main"  },

    -- ----- Optional Lua (uncomment as needed) ----------------------
    -- ["unity_invoke.lua"]               = { kind = "lua-helper" },
    -- ["unity_symbols.lua"]              = { kind = "lua-helper" },
    -- ["mono_registersymbol_helpers.lua"] = { kind = "lua-helper" },
}

--------------------------------------------------------------------
-- Implementation. Edit only if you need behavioural changes; the
-- normal customisation surface is the FILES_TO_EXTRACT table above.
--------------------------------------------------------------------

-- Logging convention (docs/lua-logging.md): _msg() is progress output, gated
-- behind the DEBUG flag (global DISCRETE_DEBUG == 1) so a normal table-activate
-- stays quiet. Failures below use error() (which keeps CE's Lua Engine visible).
local function _dbgOn() return (tonumber(rawget(_G, "DISCRETE_DEBUG")) or 0) >= 1 end
local function _msg(fmt, ...) if _dbgOn() then print("[bootstrap] " .. string.format(fmt, ...)) end end

-- Close CE's Lua Engine on a clean run so it stops covering CE's main window.
-- bootstrap()/teardown() error() out on failure, so reaching their end means
-- success; skip the close under DEBUG or if something set the shared error flag.
-- ⚠️ Closing the Lua Engine from a script that is ITSELF running in the Lua
-- Engine (the Execute-script button) makes CE 7.7 raise
-- `[TCustomForm.SetFocus] frmLuaEngine … Can not focus (EInvalidOperation)` and
-- auto-save the table to ExceptionAutoSave_*.ct. The real distribution path — an
-- AA `{$lua}` block or the table's Lua script — is unaffected, so this only bites
-- while developing by hand. Verified on CE 7.7, 2026-08-13.
local function _closeLuaEngineIfQuiet()
    if _dbgOn() or rawget(_G, "DISCRETE_HAD_ERROR") then return end
    if synchronize == nil or getLuaEngine == nil then return end
    pcall(synchronize, function()
        local e = getLuaEngine()
        if e and not pcall(function() e.Close() end)
            and not pcall(function() e.close() end) then pcall(function() e.hide() end) end
    end)
end

local function _extractDirPath()
    local tempRoot = os.getenv("TEMP") or os.getenv("TMP") or os.getenv("LOCALAPPDATA")
    if not tempRoot or #tempRoot == 0 then
        error("[bootstrap] no TEMP / TMP / LOCALAPPDATA env var — can't pick extract dir")
    end
    local parent = tempRoot .. "\\Discrete_Dumper"
    local dir    = parent .. "\\" .. TABLE_ID .. "\\"
    return dir, parent
end

local function _dirWritable(dir)
    local probe = dir .. ".discrete_probe"
    local f = io.open(probe, "wb")
    if f then
        f:close()
        os.remove(probe)
        return true
    end
    return false
end

local function _ensureDir(dir, parent)
    -- Skip shelling out (and flashing a console window) when the target dir
    -- already exists from an earlier activation.
    if _dirWritable(dir) then return end
    if createDir ~= nil then
        pcall(createDir, parent)
        pcall(createDir, dir:gsub("\\$", ""))
        if _dirWritable(dir) then return end
    end
    -- Fallback when CE doesn't expose createDir: shell out once to mkdir.
    os.execute('mkdir "' .. dir .. '" 2>nul')
end

-- os.getenv, io.* and os.execute use the ANSI code page; CE's own file API and
-- the DISCRETE_DLL_PATH global are UTF-8.
local function _utf8(ansiPath)
    if not ansiPath:find("[\128-\255]") then return ansiPath end
    local ok, u = pcall(ansiToUTF8, ansiPath)
    return (ok and type(u) == "string" and u ~= "") and u or ansiPath
end

local function _extractOne(tableFileName, outPath)
    local tf = findTableFile(tableFileName)
    if tf == nil then
        error("[bootstrap] table file not found in this .CT: " .. tableFileName
              .. " (did you add it via Table menu → Add file…?)")
    end

    -- ⚠️ CE's Lua class methods are bound closures that take their documented
    -- arguments and NOTHING ELSE — there is no implicit self. So `obj:method(x)`
    -- passes the object itself as the FIRST documented argument and silently
    -- misbehaves. Verified on CE 7.7: `tf.Stream:read(16)` returns **nil**,
    -- while `tf.Stream.read(16)` returns the 16-byte bytetable. Every CE object
    -- call in this file therefore uses DOT syntax. (Plain Lua `io` handles are
    -- different — `f:write(...)` below is real Lua and correct.)
    --
    -- Route 1 is TableFile.saveToFile (celua.txt: "saveToFile(filename)"): CE
    -- writes the blob itself, so there is no read, no bytetable and no chunking.
    local okSave = pcall(function() return tf.saveToFile(_utf8(outPath)) end)
    if okSave then
        local chk = io.open(outPath, "rb")
        if chk then
            local n = chk:seek("end")
            chk:close()
            if n and n > 0 then return end
        end
    end

    -- Route 2 (older CE builds without TableFile.saveToFile): read the stream
    -- ourselves. `read(count)` hands back a BYTETABLE, not a string
    -- (celua.txt: "read(count): bytetable"), and string.char(table.unpack(t))
    -- in one shot blows the Lua stack (unpack is bounded by LUAI_MAXSTACK) on
    -- the multi-MB DLL blobs — so convert in chunks.
    local stream = tf.Stream
    local size   = stream.Size
    stream.Position = 0
    local bytes = stream.read(size)
    local f, err = io.open(outPath, "wb")
    if not f then
        error("[bootstrap] cannot open " .. outPath .. " for write: " .. tostring(err))
    end
    if type(bytes) == "string" then
        f:write(bytes)                      -- future-proof if CE ever changes it
    elseif type(bytes) == "table" then
        local CHUNK = 4096
        local n = #bytes
        for i = 1, n, CHUNK do
            local j = math.min(i + CHUNK - 1, n)
            f:write(string.char(table.unpack(bytes, i, j)))
        end
    else
        f:close()
        error("[bootstrap] Stream.read gave " .. type(bytes)
              .. " — if this says nil, something re-introduced colon syntax")
    end
    f:close()
end

local function _detectBackendInTarget()
    local pid = getOpenedProcessID()
    if pid == nil or pid == 0 then
        return nil, "no opened process — open the game first"
    end

    -- Known module names per backend, kept in sync with discrete_utils.lua M.detectBackend().
    local IL2CPP_NAMES = {
        ["gameassembly.dll"] = true,
        ["userassembly.dll"] = true,
    }
    local MONO_NAMES = {
        ["mono-2.0-bdwgc.dll"] = true,
        ["mono-2.0-sgen.dll"]  = true,
        ["mono-2.0-boehm.dll"] = true,
        ["mono.dll"]           = true,
    }

    if reinitializeSymbolhandler ~= nil then
        pcall(reinitializeSymbolhandler)
    end
    if enumModules ~= nil then
        local mods = enumModules(pid)
        if mods then
            local mono = false      -- IL2CPP wins when both are loaded
            for _, m in ipairs(mods) do
                -- Some CE builds expose .Name, others .name; some return full paths.
                local raw  = m.Name or m.name or ""
                local base = raw:match("([^\\/]+)$") or raw
                local name = base:lower()
                if IL2CPP_NAMES[name] then return "IL2CPP" end
                if MONO_NAMES[name]   then mono = true end
            end
            if mono then return "Mono" end
        end
    end

    -- Fallback: getModule() if enumModules isn't available or returned nil.
    if getModule ~= nil then
        if getModule("GameAssembly.dll")   ~= nil then return "IL2CPP" end
        if getModule("UserAssembly.dll")   ~= nil then return "IL2CPP" end
        if getModule("mono-2.0-bdwgc.dll") ~= nil then return "Mono"   end
        if getModule("mono-2.0-sgen.dll")  ~= nil then return "Mono"   end
        if getModule("mono-2.0-boehm.dll") ~= nil then return "Mono"   end
        if getModule("mono.dll")           ~= nil then return "Mono"   end
    end
    return nil, "no GameAssembly.dll / UserAssembly.dll / mono*.dll found among modules"
end

local function _is32bit()
    -- CE's bitness query is `targetIs64Bit()` — there is no `is32bitProcess`
    -- on any CE version. (`targetIsX86()` is the architecture family and is
    -- true for x64 targets too, so it cannot answer this.)
    if targetIs64Bit then return not targetIs64Bit() end
    -- Query missing (very old CE): assume 64-bit, the modern Unity default.
    return false
end

-- Name of the Discrete backend DLL the game has loaded (by an earlier
-- activation, DiscreteUI or a proxy DLL), or nil.
local function _mappedDll()
    if enumModules == nil then return nil end
    for _, m in ipairs(enumModules() or {}) do
        local raw  = m.Name or m.name or ""
        local base = (raw:match("([^\\/]+)$") or raw):lower()
        if base:match("^discrete%-.*%.dll$") then return raw end
    end
    return nil
end

local function _dllKind(backend, x86)
    if backend == "IL2CPP" and x86 then
        error("[bootstrap] target is 32-bit IL2CPP — not supported (no shipping IL2CPP target is x86 in modern Unity)")
    end
    if backend == "IL2CPP" then return "dll-il2cpp-x64" end
    return x86 and "dll-mono-x86" or "dll-mono-x64"
end

--- Public entry point. Call from your CT's [ENABLE] script.
function bootstrap()
    rawset(_G, "DISCRETE_HAD_ERROR", false)

    -- 1. Detect backend + bitness.
    local backend, err = _detectBackendInTarget()
    if not backend then error("[bootstrap] backend detect failed: " .. tostring(err)) end
    local x86 = _is32bit()
    _msg("target = %s %s", backend, x86 and "x86" or "x64")
    local dllKind = _dllKind(backend, x86)

    -- 2. Extract the Lua files, and this target's DLL when it is needed.
    local extractDir, parentDir = _extractDirPath()
    _ensureDir(extractDir, parentDir)
    _msg("extract dir = %s", extractDir)
    local mapped = _mappedDll()
    if mapped then _msg("%s is loaded already; its DLL is neither extracted nor injected", mapped) end

    local extracted = {}  -- kind → absolute path
    for tableName, meta in pairs(FILES_TO_EXTRACT) do
        local isDll = meta.kind:sub(1, 4) == "dll-"
        if not isDll or (meta.kind == dllKind and not mapped) then
            local outPath = extractDir .. tableName
            _extractOne(tableName, outPath)
            extracted[meta.kind] = extracted[meta.kind] or {}
            table.insert(extracted[meta.kind], outPath)
            _msg("extracted %s → %s", tableName, outPath)
        end
    end
    local dllPath = (extracted[dllKind] or {})[1]
    if not mapped and dllPath == nil then
        error("[bootstrap] no embedded " .. dllKind
              .. " — embed the matching DLL via Table menu → Add file…")
    end
    if #(extracted["lua-utils"] or {}) == 0 or #(extracted["lua-main"] or {}) == 0 then
        error("[bootstrap] embed discrete_utils.lua and unity_dump.lua — they inject the DLL and start the pipe")
    end

    -- 3. unity_dump.lua loads discrete_utils.lua from beside itself, injects the
    --    DLL named here and reports what happened.
    local before = rawget(_G, "DISCRETE_DLL_PATH")
    rawset(_G, "DISCRETE_DLL_PATH", dllPath and _utf8(dllPath) or nil)
    local ran, outcome = pcall(dofile, extracted["lua-main"][1])
    rawset(_G, "DISCRETE_DLL_PATH", before)
    if not ran then error("[bootstrap] unity_dump.lua failed: " .. tostring(outcome)) end
    if type(outcome) ~= "table" or not outcome.ok then
        rawset(_G, "DISCRETE_HAD_ERROR", true)
        error("[bootstrap] the bridge did not start: "
              .. tostring(type(outcome) == "table" and outcome.reason or "unity_dump.lua is out of date"))
    end

    -- 4. The optional bridges.
    for _, p in ipairs(extracted["lua-helper"] or {}) do
        dofile(p)
        _msg("loaded lua-helper %s", p)
    end

    _msg("bootstrap done — use callUnityMethod etc. from your AA-script Lua blocks")
    _closeLuaEngineIfQuiet()
end

--- Optional companion: tear down on table disable. Worth calling so a
--- next-launch fresh start doesn't pile up old extracts. Idempotent.
function teardown()
    rawset(_G, "DISCRETE_HAD_ERROR", false)
    local extractDir = _extractDirPath()
    _msg("teardown — leaving extracted files in %s (no-op cleanup; OS reclaims TEMP eventually)", extractDir)
    -- We intentionally don't rmdir here because (a) the DLL is still
    -- loaded in the game process so its file handle is held, and (b)
    -- TEMP gets cleaned by Windows Disk Cleanup / aggressive users.
    -- If you want hard cleanup, do it from the user's [DISABLE]
    -- script AFTER the game process exits.
    _closeLuaEngineIfQuiet()
end
