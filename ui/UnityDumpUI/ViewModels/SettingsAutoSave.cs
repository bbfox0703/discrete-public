// SettingsAutoSave.cs — saves the settings that have no Apply button of their own.

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

/// <summary>Saves a moment after the last change, so that a burst (a NumericUpDown reports
/// every step) is one write. A save that fails is told to the user: the values stay in
/// memory, and nothing else shows that the next launch will not have them.</summary>
internal sealed class SettingsAutoSave : IDisposable
{
    private const int DelayMs = 400;

    private readonly UserSettingsStore   _store;
    private readonly Func<UserSettings>  _settings;
    private readonly OwnMessage          _message;
    private readonly FileLogger          _logger;

    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;

    private CancellationTokenSource? _pending;

    /// <param name="settings">Gives the live settings object, asked when the save runs:
    /// another save can have replaced the object since the change.</param>
    /// <param name="shownError">The error text on screen; only this class's own is taken away.</param>
    public SettingsAutoSave(UserSettingsStore store, Func<UserSettings> settings,
                            Func<string?> shownError, Action<string?> showError, FileLogger logger)
    {
        _store      = store;
        _settings   = settings;
        _message    = new OwnMessage(shownError, showError);
        _logger     = logger;
        store.Saved += OnSaved;
    }

    public void Schedule()
    {
        DropPending();
        var cts = new CancellationTokenSource();
        _pending = cts;
        _ = SaveAsync(cts.Token);
    }

    /// <summary>Drops the save that is waiting: a change of the last moment before the program
    /// closes is a preference that is easily set again.</summary>
    public void Dispose()
    {
        _store.Saved -= OnSaved;
        DropPending();
    }

    private void DropPending()
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = null;
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(DelayMs, ct).ConfigureAwait(true);
            await _store.SaveAsync(_settings(), ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { /* superseded by a newer change */ }
        catch (Exception ex)
        {
            _logger.Write(UnityDumpUI.Core.Constants.LogCategoryInit, $"Settings auto-save failed: {ex.Message}");
            _message.Say($"The settings could not be saved ({ex.Message.TrimEnd('.')}). They stay as they are until the program closes; the next change to them tries again.");
        }
    }

    // The settings are one object, so a save that something else asked for has written them too.
    private void OnSaved()
    {
        if (_ui is null) _message.Change(null);
        else             _ui.Post(static self => ((SettingsAutoSave)self!)._message.Change(null), this);
    }
}
