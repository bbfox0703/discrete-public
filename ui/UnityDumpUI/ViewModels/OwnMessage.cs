// OwnMessage.cs — one owner's part of an error text that several owners write to.

using System;

namespace UnityDumpUI.ViewModels;

/// <summary>Says, changes and takes back one message, and leaves what others have put beside
/// it. The text is the only record of who said what, so the own part is found by its words.</summary>
internal sealed class OwnMessage(Func<string?> shown, Action<string?> show)
{
    private string? _told;

    /// <summary>It was said, and nothing else has taken it off the screen.</summary>
    public bool IsShown => _told is not null && (shown() ?? string.Empty).Contains(_told, StringComparison.Ordinal);

    /// <summary>Null takes the message back.</summary>
    public void Say(string? text)
    {
        string other = shown() ?? string.Empty;
        if (_told is not null)
            other = other.Replace(_told, string.Empty, StringComparison.Ordinal)
                         .Replace("\n\n", "\n", StringComparison.Ordinal).Trim();
        show(other.Length == 0 ? text : text is null ? other : $"{other}\n{text}");
        _told = text;
    }

    /// <summary>Says it in the place of the message on screen; one that was taken off stays off.</summary>
    public void Change(string? text)
    {
        if (IsShown) Say(text);
        else         _told = null;
    }
}
