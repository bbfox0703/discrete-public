// RecordColorPick.cs — an RRGGBB record colour as a colour picker sees it.
//
// A picker always shows some colour, but an empty record colour means "no colour, CE's theme".
// An empty value shows as Unset, and that same colour handed back leaves the value empty, so a
// picker that only opens, or echoes the colour it was given, does not set a colour nobody chose.

using System.Globalization;
using Avalonia.Media;

namespace UnityDumpUI.Services;

internal static class RecordColorPick
{
    /// <summary>What a picker shows for an empty or unreadable colour.</summary>
    internal static readonly Color Unset = Color.FromRgb(0x80, 0x80, 0x80);

    /// <summary>The colour <paramref name="hex"/> names, or <see cref="Unset"/>.</summary>
    internal static Color ToColor(string? hex) => TryParse(hex, out Color c) ? c : Unset;

    /// <summary>The RRGGBB text for <paramref name="picked"/>, or null when it is the colour
    /// <paramref name="current"/> already shows (nothing to change). Alpha is ignored: CE
    /// record colours have none.</summary>
    internal static string? FromColor(string? current, Color picked)
    {
        Color shown = ToColor(current);
        if (picked.R == shown.R && picked.G == shown.G && picked.B == shown.B) return null;
        return string.Create(CultureInfo.InvariantCulture, $"{picked.R:X2}{picked.G:X2}{picked.B:X2}");
    }

    /// <summary>Reads "RRGGBB", with or without a leading '#'.</summary>
    internal static bool TryParse(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length != 6
            || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }
}
