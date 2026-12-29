// UnsavedCloseGate.cs — asks before a window closes over work that is not saved.
//
// A window's closing event has to be answered at once, and the question takes as long as
// the user does. So the close is refused, the question is asked, and the window is closed
// again when the answer allows it. Free of Avalonia types, so it is unit-tested.

using System;
using System.Threading.Tasks;

namespace UnityDumpUI.Services;

/// <param name="hasUnsaved">Is there anything to ask about?</param>
/// <param name="ask">Ask the user; true = close.</param>
/// <param name="close">Close the window; comes back through <see cref="OnClosing"/>.</param>
/// <param name="report">Tell the user that the question could not be asked.</param>
public sealed class UnsavedCloseGate(
    Func<bool> hasUnsaved, Func<Task<bool>> ask, Action close, Action<Exception> report)
{
    private bool _asking;
    // For one close: what is captured after it has to be asked about again.
    private bool _agreed;

    /// <summary>Call when the window is about to close. True = refuse this close.</summary>
    public bool OnClosing()
    {
        if (_agreed)
        {
            _agreed = false;
            return false;
        }
        if (_asking) return true;
        if (!hasUnsaved()) return false;
        _asking = true;
        _ = AskAsync();
        return true;
    }

    private async Task AskAsync()
    {
        try
        {
            // The close message must return first: Windows waits for it at sign-out.
            await Task.Yield();
            if (!await ask().ConfigureAwait(true)) return;
            // The answer can arrive inside the dialog's own Closed event.
            await Task.Yield();
            _agreed = true;
            close();
            _agreed = false;   // another window may have refused the close
        }
        catch (Exception ex)
        {
            // A question that cannot be shown must not make the window impossible to close.
            _agreed = true;
            report(ex);
        }
        finally
        {
            _asking = false;
        }
    }
}
