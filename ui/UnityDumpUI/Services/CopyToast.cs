// CopyToast.cs — a short "Copied" notice for a clipboard write that worked.
//
// Most copy actions report only a failure, so a successful copy looked the same
// as a click that did nothing.

using System;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;

namespace UnityDumpUI.Services;

internal sealed class CopyToast
{
    internal const int PreviewMaxChars = 80;
    private static readonly TimeSpan Shown = TimeSpan.FromSeconds(2);

    private readonly WindowNotificationManager _manager;

    internal CopyToast(TopLevel host)
    {
        _manager = new WindowNotificationManager(host)
        {
            Position = NotificationPosition.BottomRight,
            MaxItems = 1,
        };
    }

    internal void Show(string text) =>
        _manager.Show(new Notification("Copied", Preview(text), NotificationType.Success, Shown));

    /// <summary>The first line, cut to <see cref="PreviewMaxChars"/>, and how many
    /// lines there were when there was more than one.</summary>
    internal static string Preview(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "(empty)";
        int lines = 1;
        foreach (char c in text) if (c == '\n') lines++;
        if (text.EndsWith('\n')) lines--;

        int end = text.IndexOfAny(['\r', '\n']);
        string first = (end < 0 ? text : text[..end]).Trim();
        if (first.Length > PreviewMaxChars) first = first[..PreviewMaxChars] + "…";
        return lines > 1 ? $"{first} ({lines:N0} lines)" : first;
    }
}
