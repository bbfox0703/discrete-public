// ClipboardCopy.cs — clipboard writes that say whether the clipboard took them.
//
// Another process can hold the clipboard (a clipboard manager, a remote desktop
// session). The old content then stays, so a status that claims "copied" makes
// the user paste something else.

using System;
using System.Threading.Tasks;

namespace UnityDumpUI.Services;

internal static class ClipboardCopy
{
    internal const string FailedText =
        "Copy failed: the clipboard still holds the previous content. "
        + "Another program may be using it — copy again before you paste.";

    private const int Attempts = 3;
    private const int RetryDelayMs = 80;

    /// <summary>Run <paramref name="write"/> until it succeeds, a bounded number of
    /// times. False = the clipboard did not take the text.</summary>
    /// <param name="write">The write; null when there is no clipboard.</param>
    internal static async Task<bool> WriteAsync(Func<Task>? write, int retryDelayMs = RetryDelayMs)
    {
        if (write is null) return false;
        for (int attempt = 1; ; ++attempt)
        {
            try
            {
                await write().ConfigureAwait(true);
                return true;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                if (attempt == Attempts) return false;
            }
            await Task.Delay(retryDelayMs).ConfigureAwait(true);
        }
    }

    /// <summary>Copy, and put <see cref="FailedText"/> into an error line when that
    /// failed. A later successful copy takes that text away again, and only that text.</summary>
    internal static async Task<bool> ReportAsync(Func<string, Task<bool>>? copy, string text,
                                                 Func<string?> currentError, Action<string?> setError)
    {
        if (copy is null) return false;
        bool ok = await copy(text).ConfigureAwait(true);
        if (!ok) setError(FailedText);
        else if (currentError() == FailedText) setError(null);
        return ok;
    }
}
