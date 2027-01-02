// SetFieldValueParser.cs — parse a single user string into the typed wire value
// for setInstanceField, driven by an InspectorWriteTypeMap FieldWriteTypeInfo.
//
// A one-shot write and a freeze of the same text send the same bytes: what a field
// takes, and the reason for what it does not, is decided here and not in the editors.

using System;
using System.Globalization;
using System.Text.Json;

namespace UnityDumpUI.Core.Services;

/// <summary>Parses a single string into a typed setInstanceField wire value.</summary>
public static class SetFieldValueParser
{
    /// <summary>
    /// Read a typed <c>System.Char</c>: one character is that character, a digit too, and two
    /// or more digits are a UTF-16 code.
    /// </summary>
    public static bool TryParseChar(string? input, out char value)
    {
        string s = input ?? string.Empty;
        // Not trimmed first: a space is a character.
        if (s.Length != 1) s = s.Trim();
        if (s.Length == 1)
        {
            value = s[0];
            return true;
        }
        bool isCode = ushort.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ushort code);
        value = (char)code;
        return isCode;
    }

    /// <summary>
    /// The text <see cref="TryParseChar"/> reads back as <paramref name="value"/>: the character
    /// when it can be seen, otherwise its code, in at least two digits so that it is not taken
    /// for a digit.
    /// </summary>
    public static string FormatChar(char value) =>
        char.IsLetterOrDigit(value) || char.IsPunctuation(value) || char.IsSymbol(value)
            ? value.ToString()
            : ((int)value).ToString("D2", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parse <paramref name="input"/> per <paramref name="info"/>'s editor kind
    /// into a <see cref="JsonElement"/> for <c>setInstanceField</c>. Returns false
    /// with <paramref name="error"/> set on an unparseable / unsupported value.
    /// </summary>
    public static bool TryParse(FieldWriteTypeInfo info, string? input,
                                out JsonElement value, out string? error)
    {
        value = default;
        error = null;
        if (!info.Supported)
        {
            error = "field type is not writable";
            return false;
        }

        string s = (input ?? string.Empty).Trim();
        switch (info.EditorKind)
        {
            case FieldWriteEditorKind.Bool:
                if (bool.TryParse(s, out bool b)) { value = SetFieldValueFactory.Bool(b); return true; }
                if (s == "1") { value = SetFieldValueFactory.Bool(true);  return true; }
                if (s == "0") { value = SetFieldValueFactory.Bool(false); return true; }
                error = $"'{s}' is not a bool";
                return false;

            case FieldWriteEditorKind.Integer:
                if (!decimal.TryParse(s, NumberStyles.Integer | NumberStyles.AllowDecimalPoint,
                                      CultureInfo.InvariantCulture, out decimal number)
                    || decimal.Truncate(number) != number)
                {
                    error = $"'{s}' is not a whole number";
                    return false;
                }
                // Checked before the casts below, which throw outside their type.
                if (number < info.MinValue || number > info.MaxValue)
                {
                    error = string.Create(CultureInfo.InvariantCulture,
                        $"'{s}' is outside the range of the field ({info.MinValue} to {info.MaxValue})");
                    return false;
                }
                value = info.IsUnsigned ? SetFieldValueFactory.UInt((ulong)number) : SetFieldValueFactory.Int((long)number);
                return true;

            case FieldWriteEditorKind.Float:
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                {
                    error = $"'{s}' is not a number";
                    return false;
                }
                // JSON has no form for NaN or an infinity. A number too large for the
                // field becomes one: here for a double, in the game for a Single.
                if (!double.IsFinite(d) || (info.ByteSize == sizeof(float) && !float.IsFinite((float)d)))
                {
                    error = $"'{s}' is not a finite number the field can hold";
                    return false;
                }
                value = SetFieldValueFactory.Float(d);
                return true;

            case FieldWriteEditorKind.Address:
            {
                string h = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
                if (!ulong.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr))
                {
                    error = $"'{s}' is not a hex address";
                    return false;
                }
                value = SetFieldValueFactory.Address(addr);
                return true;
            }

            case FieldWriteEditorKind.Char:
                if (string.IsNullOrEmpty(input)) { error = "char cannot be empty"; return false; }
                if (!TryParseChar(input, out char c))
                {
                    error = $"'{s}' is not one character or a character code of two or more digits (up to 65535)";
                    return false;
                }
                value = SetFieldValueFactory.Char(c);
                return true;

            default:
                error = $"unsupported editor kind {info.EditorKind}";
                return false;
        }
    }
}
