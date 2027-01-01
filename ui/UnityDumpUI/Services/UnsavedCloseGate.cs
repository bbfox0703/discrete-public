// UnsavedCloseGate.cs — asks before a window closes over work that is not saved, and stops
// the capture that runs when it does close.
//
// A window's closing event has to be answered at once, and the question takes as long as
// the user does. So the close is refused, the question is asked, and the window is closed
// again when the answer allows it. Free of Avalonia types, so it is unit-tested.

using System;
using System.Threading.Tasks;

namespace UnityDumpUI.Services;

/// <param name="hasUnsaved">Is there anything to ask about?</param>
/// <param name="ask">Ask the user; true = close.</param>
/// <param name="isCapturing">Is there a capture to stop?</param>
/// <param name="stopCapture">Cancel it and let it clean up. Must end by itself, whatever the
/// game does: the window stays open until then.</param>
/// <param name="close">Close the window; comes back through <see cref="OnClosing"/>.</param>
/// <param name="report">Tell the user that the question could not be asked.</param>
public sealed class UnsavedCloseGate(
    Func<bool> hasUnsaved, Func<Task<bool>> ask,
    Func<bool> isCapturing, Func<Task> stopCapture,
    Action close, Action<Exception> report)
{
    private bool _handling;
    private bool _agreed;       // the answer is in, or none was needed
    private bool _letThrough;
    // For one close: what is captured after it has to be asked about again.
    private bool _cannotAsk;

    /// <summary>Call when the window is about to close. True = refuse this close.</summary>
    /// <param name="sessionEnds">Windows signs out or shuts down. A refusal stops that, so
    /// only the question is a reason for one.</param>
    public bool OnClosing(bool sessionEnds = false)
    {
        if (_letThrough) return false;
        if (_handling) return !(sessionEnds && _agreed);

        bool mayAsk = !_cannotAsk;
        _cannotAsk = false;
        if (!(mayAsk && hasUnsaved()))
        {
            if (!isCapturing()) return false;
            if (sessionEnds)
            {
                _ = StopCaptureAsync();
                return false;
            }
        }
        _handling = true;
        _ = HandleAsync(mayAsk);
        return true;
    }

    private async Task HandleAsync(bool mayAsk)
    {
        try
        {
            // The close message must return first: Windows waits for it at sign-out.
            await Task.Yield();
            if (mayAsk && hasUnsaved() && !await ask().ConfigureAwait(true)) return;
            _agreed = true;
            // Nothing is awaited between the answer and the cancel: a capture that finished
            // there would be lost without a question.
            if (isCapturing()) await StopCaptureAsync().ConfigureAwait(true);
            // The answer can arrive inside the dialog's own Closed event.
            await Task.Yield();
            _letThrough = true;
            close();   // another window may refuse it
        }
        catch (Exception ex)
        {
            // A question that cannot be shown must not make the window impossible to close.
            _cannotAsk = true;
            report(ex);
        }
        finally
        {
            _handling = _agreed = _letThrough = false;
        }
    }

    private async Task StopCaptureAsync()
    {
        try { await stopCapture().ConfigureAwait(true); }
        catch (Exception) { /* the window closes either way */ }
    }
}
