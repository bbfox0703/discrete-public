// ClipboardWriter.cs — the Avalonia half of ClipboardCopy.

using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Input.Platform;
using UnityDumpUI.Services;

namespace UnityDumpUI.Views;

internal static class ClipboardWriter
{
    /// <summary>Put <paramref name="text"/> on the clipboard. False = the clipboard
    /// kept its previous content. Never throws for a busy clipboard, so an
    /// <c>async void</c> handler can await it.</summary>
    internal static Task<bool> TrySetTextAsync(IClipboard? clipboard, string text) =>
        ClipboardCopy.WriteAsync(clipboard is null ? null : () =>
        {
            // IClipboard's one writer takes a data transfer; a fresh one per attempt,
            // because a failed attempt may have disposed the one it was given.
            var item = new DataTransferItem();
            item.Set(DataFormat.Text, text);
            var transfer = new DataTransfer();
            transfer.Add(item);
            return clipboard.SetDataAsync(transfer);
        });

    /// <summary>As above, and shows <paramref name="toast"/> when the clipboard took
    /// the text.</summary>
    internal static async Task<bool> TrySetTextAsync(IClipboard? clipboard, string text, CopyToast toast)
    {
        bool ok = await TrySetTextAsync(clipboard, text).ConfigureAwait(true);
        if (ok) toast.Show(text);
        return ok;
    }
}
