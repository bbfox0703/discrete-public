// LuaText.cs — put foreign text (class, method and type names, user input) into a
// generated AA script without changing what the script is.
//
// Three readers see the text: CE splits an AA script into lines before it looks
// for [ENABLE] / {$lua} / {$asm}, hands each {$lua} block to Lua as a
// NUL-terminated string, and AOBMaker's plugin carries the whole script inside a
// Lua long bracket. An obfuscated name may hold a newline, a NUL, a quote or a
// closing long bracket.

using System.Globalization;
using System.Text;

namespace UnityDumpUI.Core.Services.Export;

public static class LuaText
{
    /// <summary>
    /// Escape for a Lua quoted literal of either kind (<c>'…'</c> or <c>"…"</c>). The
    /// literal's value is exactly <paramref name="s"/>, and the source text holds no
    /// control character, no U+FFFE / U+FFFF (CE cannot load a table back that holds
    /// one) and no closing long bracket of any level.
    /// </summary>
    public static string Quoted(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '"':  sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case ']' when ClosesLongBracket(s, i): AppendByte(sb, c); break;
                case '\uFFFE' or '\uFFFF':
                    sb.Append("\\u{").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)).Append('}');
                    break;
                default:
                    if (c < 0x20 || c == 0x7F) AppendByte(sb, c);
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Make text fit a one-line comment, Lua's (<c>-- …</c>) or the Auto Assembler's
    /// (<c>// …</c>): every control character, Unicode line break and U+FFFE / U+FFFF
    /// becomes a space, and a closing long bracket is split. Lossy by design: comments
    /// are for reading.
    /// </summary>
    public static string Comment(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool breaksLine = char.IsControl(c) || c == (char)0x2028 || c == (char)0x2029
                              || c == (char)0xFFFE || c == (char)0xFFFF;
            sb.Append(breaksLine ? ' ' : c);
            if (c == ']' && ClosesLongBracket(s, i)) sb.Append(' ');
        }
        return sb.ToString();
    }

    private static bool ClosesLongBracket(string s, int i)
    {
        int j = i + 1;
        while (j < s.Length && s[j] == '=') j++;
        return j < s.Length && s[j] == ']';
    }

    // Three digits: a shorter \ddd would take a following digit into the escape.
    private static void AppendByte(StringBuilder sb, char c) =>
        sb.Append('\\').Append(((int)c).ToString("D3", CultureInfo.InvariantCulture));
}
