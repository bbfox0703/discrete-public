// AaLuaLoader.cs — shared "self-load a bridge lua file from the CT" snippet
// for generated AA scripts.
//
// Action-driven model: each "Send to CE Table" / "Create AA" action embeds
// the one lua helper its generated AA needs (via InjectTableFile) and the AA
// self-loads it at runtime — instead of relying on a global bootstrap to
// pre-load every lua file. This factors the proven findTableFile + load +
// chunk pattern (first used by MonoRegisterSymbolAaScriptGenerator) so every
// generator emits the same robust, idempotent loader.

using System.Collections.Generic;
using System.Text;

namespace UnityDumpUI.Core.Services.Export;

internal static class AaLuaLoader
{
    /// <summary>
    /// Append a lua block that lazy-loads <paramref name="fileName"/> out of
    /// the cheat table and runs it (defining its globals). Guarded on
    /// <paramref name="sentinelGlobal"/> being nil so it loads once per CT
    /// even across many AAs. A missing or unparsable file raises an error carrying a
    /// clear instruction, so CE does not tick the entry (emit this near the top,
    /// after the syntaxcheck guard).
    /// </summary>
    /// <param name="sb">Target builder (the [ENABLE] block being built).</param>
    /// <param name="fileName">CT table-file name, e.g. <c>unity_invoke.lua</c>.</param>
    /// <param name="sentinelGlobal">A global the file defines (e.g.
    /// <c>callUnityMethod</c>); when already present the load is skipped.</param>
    public static void AppendSelfLoad(
        StringBuilder sb,
        string fileName,
        string sentinelGlobal,
        string? missingHint = null)
    {
        string hint = string.IsNullOrEmpty(missingHint)
            ? "re-run the DiscreteUI action that pushed this entry."
            : missingHint!;
        sb.Append("if _G.").Append(sentinelGlobal).AppendLine(" == nil then");
        sb.Append("  local f = findTableFile('").Append(fileName).AppendLine("')");
        sb.AppendLine("  if not f then");
        sb.AppendLine("    _G.DISCRETE_HAD_ERROR = true");
        sb.Append("    error('[Discrete] ").Append(fileName)
          .Append(" missing from CT — ").Append(hint).AppendLine("')");
        sb.AppendLine("  end");
        sb.AppendLine("  local ss = createStringStream()");
        sb.AppendLine("  ss.copyFrom(f.Stream, f.Stream.Size)");
        sb.Append("  local chunk, err = load(ss.DataString, '@").Append(fileName).AppendLine("')");
        sb.AppendLine("  ss.destroy()");
        sb.AppendLine("  if not chunk then");
        sb.AppendLine("    _G.DISCRETE_HAD_ERROR = true");
        sb.Append("    error('[Discrete] parse error in ").Append(fileName)
          .AppendLine(": ' .. tostring(err))");
        sb.AppendLine("  end");
        sb.AppendLine("  chunk()");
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
        foreach (string s in symbolLiterals)
            sb.Append("  pcall(unregisterSymbol, '").Append(s).AppendLine("')");
        sb.AppendLine("  _G.DISCRETE_HAD_ERROR = true");
        sb.AppendLine("  error('[Discrete] a symbol could not be registered -- see the message above')");
        sb.AppendLine("end");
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
