// AaLuaLoader.cs — shared "self-load a bridge lua file from the CT" snippet
// for generated AA scripts.
//
// Action-driven model: each "Send to CE Table" / "Create AA" action embeds
// the one lua helper its generated AA needs (via InjectTableFile) and the AA
// self-loads it at runtime — instead of relying on a global bootstrap to
// pre-load every lua file. This factors the proven findTableFile + load +
// chunk pattern so every generator emits the same robust, idempotent loader.

using System.Collections.Generic;
using System.Text;

namespace UnityDumpUI.Core.Services.Export;

public static class AaLuaLoader
{
    /// <summary>
    /// Append a lua block that loads <paramref name="fileName"/> out of the cheat table
    /// and runs it (defining its globals) unless the globals are those of a copy with
    /// the same text. CE's Lua state outlives a table and a re-embedded file, so a
    /// helper that is already defined may be an older one, and a script that runs its
    /// own copy of the file later replaces the globals without telling anyone: the
    /// record holds the text AND the function it defined. A missing file is
    /// fatal only when its globals are missing too; an unparsable one always is. Both
    /// raise an error carrying a clear instruction, so CE does not tick the entry (emit
    /// this near the top, after the syntaxcheck guard).
    /// </summary>
    /// <param name="sb">Target builder (the [ENABLE] block being built).</param>
    /// <param name="fileName">CT table-file name, e.g. <c>unity_invoke.lua</c>.</param>
    /// <param name="sentinelGlobal">A global the file defines (e.g.
    /// <c>callUnityMethod</c>).</param>
    /// <param name="missingHint">What to do when the file is not in the table.</param>
    public static void AppendSelfLoad(
        StringBuilder sb,
        string fileName,
        string sentinelGlobal,
        string? missingHint = null)
    {
        string hint = string.IsNullOrEmpty(missingHint)
            ? "re-run the DiscreteUI action that pushed this entry."
            : missingHint!;
        string file = LuaText.Quoted(fileName);
        sb.AppendLine("do");
        sb.Append("  local f = findTableFile('").Append(file).AppendLine("')");
        sb.AppendLine("  if f then");
        sb.AppendLine("    local ss = createStringStream()");
        sb.AppendLine("    f.Stream.Position = 0");
        sb.AppendLine("    ss.copyFrom(f.Stream, f.Stream.Size)");
        sb.AppendLine("    local code = ss.DataString");
        sb.AppendLine("    ss.destroy()");
        sb.AppendLine("    _G.discrete_loadedFiles = _G.discrete_loadedFiles or {}");
        sb.Append("    local ran = _G.discrete_loadedFiles['").Append(file).AppendLine("']");
        sb.Append("    if type(ran) ~= 'table' or ran.code ~= code or ran.fn ~= _G.")
          .Append(sentinelGlobal).AppendLine(" then");
        sb.Append("      local chunk, err = load(code, '@").Append(file).AppendLine("')");
        sb.AppendLine("      if not chunk then");
        sb.AppendLine("        _G.DISCRETE_HAD_ERROR = true");
        sb.Append("        error('[Discrete] parse error in ").Append(file)
          .AppendLine(": ' .. tostring(err))");
        sb.AppendLine("      end");
        sb.AppendLine("      chunk()");
        sb.Append("      _G.discrete_loadedFiles['").Append(file)
          .Append("'] = { code = code, fn = _G.").Append(sentinelGlobal).AppendLine(" }");
        sb.AppendLine("    end");
        sb.Append("  elseif _G.").Append(sentinelGlobal).AppendLine(" == nil then");
        sb.AppendLine("    _G.DISCRETE_HAD_ERROR = true");
        sb.Append("    error('[Discrete] ").Append(file)
          .Append(" missing from CT — ").Append(LuaText.Quoted(hint)).AppendLine("')");
        sb.AppendLine("  end");
        sb.AppendLine("end");
    }

    /// <summary>
    /// Emit the check that the bridge is up for the process CE has open now, raising an
    /// error otherwise. The flag holds the process id the bridge was verified for: CE
    /// unticks every entry without running [DISABLE] when it opens another process, so a
    /// bare "loaded" would outlive the game. A bridge entry saved by an older DiscreteUI
    /// sets <c>true</c>, which names no process and is accepted.
    /// </summary>
    /// <param name="sb">Target builder (the [ENABLE] block being built).</param>
    /// <param name="reason">Optional clause appended to the message, in parentheses.</param>
    public static void AppendBridgeGuard(StringBuilder sb, string? reason = null)
    {
        sb.AppendLine("if _G.discrete_bridgeLoaded ~= true and _G.discrete_bridgeLoaded ~= getOpenedProcessID() then");
        sb.AppendLine("  _G.DISCRETE_HAD_ERROR = true");
        sb.Append("  error('[Discrete] Enable \"Load Discrete Bridge\" first");
        if (!string.IsNullOrEmpty(reason)) sb.Append(" (").Append(LuaText.Quoted(reason)).Append(')');
        sb.AppendLine("')");
        sb.AppendLine("end");
    }

    /// <summary>
    /// Emit the shared "reset the did-anything-fail flag" line at the start of
    /// a generated AA {$lua} entry point (right after the syntaxcheck guard).
    /// See docs/lua-logging.md — every [ENABLE]/[DISABLE] block clears
    /// <c>_G.DISCRETE_HAD_ERROR</c> so the close-tail decides on THIS run's
    /// outcome, not a prior one's.
    /// </summary>
    public static void AppendHadErrorReset(StringBuilder sb)
    {
        sb.AppendLine("_G.DISCRETE_HAD_ERROR = false");
    }

    /// <summary>
    /// Emit the end of a run of symbol registrations that collected their outcome in
    /// the Lua local <c>registered</c>: when one failed, undo the others and raise an
    /// error, so CE does not tick an entry that lacks a symbol (its [DISABLE] would
    /// never run). The helper already printed why.
    /// </summary>
    /// <param name="sb">Target builder (the [ENABLE] block being built).</param>
    /// <param name="symbolLiterals">The symbols, already escaped for a single-quoted
    /// Lua literal.</param>
    public static void AppendRegistrationCheck(StringBuilder sb, IEnumerable<string> symbolLiterals)
    {
        sb.AppendLine("if not registered then");
        AppendReleaseSymbols(sb, symbolLiterals);
        sb.AppendLine("  _G.DISCRETE_HAD_ERROR = true");
        sb.AppendLine("  error('[Discrete] a symbol could not be registered -- see the message above')");
        sb.AppendLine("end");
    }

    /// <summary>
    /// Emit the removal of this entry's symbols, except one that another ticked entry
    /// registers too: the same method pushed twice gives two entries with one symbol.
    /// Who else holds a symbol is read from CE's address list, whose ticks are what is
    /// true: CE unticks entries without running [DISABLE] when it opens another process,
    /// and drops them when it opens another table, so a count kept in Lua would drift. An
    /// entry counts as a holder when its script calls anything named
    /// <c>…register…symbol…</c> with the symbol first, the assembler's
    /// <c>registersymbol(a b)</c> included, so entries of older tables and hand-written
    /// ones count as well. The scan is linear in the script whatever it holds (the word
    /// is anchored at its start, so a long run of word characters is walked once), because
    /// it runs on CE's GUI thread.
    /// </summary>
    /// <param name="sb">Target builder: a {$lua} block where <c>memrec</c> is in scope.</param>
    /// <param name="symbolLiterals">The symbols, already escaped for a single-quoted
    /// Lua literal.</param>
    public static void AppendReleaseSymbols(StringBuilder sb, IEnumerable<string> symbolLiterals)
    {
        sb.AppendLine("do");
        sb.AppendLine("  -- A symbol that another ticked entry registers too stays.");
        sb.Append("  local names, held = { ");
        bool first = true;
        foreach (string s in symbolLiterals)
        {
            if (!first) sb.Append(", ");
            sb.Append('\'').Append(s).Append('\'');
            first = false;
        }
        sb.AppendLine(" }, {}");
        sb.AppendLine("  pcall(synchronize, function()");
        sb.AppendLine("    local list, own = getAddressList(), memrec and memrec.ID");
        sb.AppendLine("    local function names_one(text)");
        sb.AppendLine("      for _, name in ipairs(names) do");
        sb.AppendLine("        if text:find(name:lower(), 1, true) then return true end");
        sb.AppendLine("      end");
        sb.AppendLine("      return false");
        sb.AppendLine("    end");
        sb.AppendLine("    for i = 0, list.Count - 1 do");
        sb.AppendLine("      local r = list.getMemoryRecord(i)");
        sb.AppendLine("      local text = r.Type == vtAutoAssembler and r.Active and r.ID ~= own and r.Script:lower() or ''");
        sb.AppendLine("      if names_one(text) and text:find('register', 1, true) and text:find('symbol', 1, true) then");
        sb.AppendLine("        for call, at in text:gmatch('%f[%w_]([%w_]+)%s*%(()') do");
        sb.AppendLine("          local verb = call:find('register', 1, true)");
        sb.AppendLine("          if verb and call:find('symbol', verb, true) and not call:find('unregister', 1, true) then");
        sb.AppendLine("            local args = text:match('^%s*[\"\\']?([%w_,%s]*)', at)");
        sb.AppendLine("            for name in args:gmatch('[%w_]+') do held[name] = true end");
        sb.AppendLine("          end");
        sb.AppendLine("        end");
        sb.AppendLine("      end");
        sb.AppendLine("    end");
        sb.AppendLine("  end)");
        sb.AppendLine("  for _, name in ipairs(names) do");
        sb.AppendLine("    if not held[name:lower()] then pcall(unregisterSymbol, name) end");
        sb.AppendLine("  end");
        sb.AppendLine("end");
    }

    /// <summary>
    /// Emit the untick of a momentary entry, as the last thing its [ENABLE] block does.
    /// CE sets Active only after the block has run, so clearing it there changes nothing:
    /// it has to wait for a timer. The record may be gone by then and another may have its
    /// ID, so it is looked up again and taken only when it is the same object with the same
    /// script. An asynchronous record is waited for, because CE ignores the untick while it
    /// is being processed.
    /// </summary>
    public static void AppendDeferredUntick(StringBuilder sb)
    {
        sb.AppendLine("-- A momentary entry: it unticks itself, so ticking it again repeats the call.");
        sb.AppendLine("pcall(function()");
        sb.AppendLine("  local id, script, object = memrec.ID, memrec.Script, userDataToInteger(memrec)");
        sb.AppendLine("  synchronize(function()");
        sb.AppendLine("    local tries = 0");
        sb.AppendLine("    local t = createTimer(nil, false)");
        sb.AppendLine("    t.Interval = 50");
        sb.AppendLine("    t.OnTimer = function(timer)");
        sb.AppendLine("      tries = tries + 1");
        sb.AppendLine("      local entry = nil");
        sb.AppendLine("      pcall(function()");
        sb.AppendLine("        local r = getAddressList().getMemoryRecordByID(id)");
        sb.AppendLine("        if r ~= nil and userDataToInteger(r) == object and r.Script == script then entry = r end");
        sb.AppendLine("      end)");
        sb.AppendLine("      if entry ~= nil and entry.AsyncProcessing and tries < 200 then return end");
        sb.AppendLine("      timer.destroy()");
        sb.AppendLine("      if entry ~= nil then entry.Active = false end");
        sb.AppendLine("    end");
        sb.AppendLine("    t.Enabled = true");
        sb.AppendLine("  end)");
        sb.AppendLine("end)");
    }

    /// <summary>
    /// Emit the shared "close CE's Lua Engine on a clean run" tail as the last
    /// statements of a generated AA {$lua} block. Closes the engine only when
    /// DEBUG is off and no error was flagged, so a quiet success stops covering
    /// CE while a failed / debug run leaves the window up. See docs/lua-logging.md.
    /// </summary>
    public static void AppendCloseLuaEngineTail(StringBuilder sb)
    {
        sb.AppendLine("-- Close CE's Lua Engine on a clean run so it stops covering CE (docs/lua-logging.md).");
        sb.AppendLine("if _G.DISCRETE_DEBUG ~= 1 and not _G.DISCRETE_HAD_ERROR then");
        sb.AppendLine("  synchronize(function() local e = getLuaEngine(); if e then e.Close() end end)");
        sb.AppendLine("end");
    }
}
