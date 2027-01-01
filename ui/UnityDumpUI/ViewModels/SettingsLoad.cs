// SettingsLoad.cs — loads the settings at start, and again when they could not be read then.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.ViewModels;

/// <summary>Defaults in the place of the user's settings look like lost snapshots, because the
/// snapshot folder is a setting. So a file that was not loaded is said in the error banner, as
/// long as that is true. One that is damaged is replaced by the next save, which keeps it as a
/// backup. One that cannot be read is good: nothing is saved over it, and it is taken over when
/// it can be read, except for what the user has changed since.</summary>
internal sealed class SettingsLoad : IDisposable
{
    private const int RetryMs = 2000;

    private readonly UserSettingsStore    _store;
    private readonly Func<UserSettings>   _current;
    private readonly Action<UserSettings> _apply;
    private readonly Action               _save;
    private readonly Func<string?>        _otherFolder;
    private readonly OwnMessage           _message;
    private readonly OwnMessage           _folderMessage;
    private readonly int                  _retryMs;

    private readonly CancellationTokenSource _closing = new();
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private bool _settled;
    private bool _fileInUse;
    private SettingsLoadProblem _saidProblem;

    /// <summary>The settings in use are final: the file's, or the defaults for good.</summary>
    public event Action? Settled;

    /// <param name="current">The settings in use, with the values the tabs hold.</param>
    /// <param name="otherFolder">The open snapshot folder when the settings name another one.</param>
    public SettingsLoad(UserSettingsStore store, Func<UserSettings> current, Action<UserSettings> apply, Action save,
                        Func<string?> otherFolder, Func<string?> shownError, Action<string?> showError,
                        int retryMs = RetryMs)
    {
        _store       = store;
        _current     = current;
        _apply       = apply;
        _save        = save;
        _otherFolder = otherFolder;
        _message       = new OwnMessage(shownError, showError);
        _folderMessage = new OwnMessage(shownError, showError);
        _retryMs     = retryMs;
        store.Saved += OnSaved;
    }

    /// <summary>A save would be refused now; what the user changes is saved after the file is read.</summary>
    public bool HoldsSaves => _store.LoadProblem == SettingsLoadProblem.Unreadable;

    // Null when nothing is wrong with the settings file.
    private string? ProblemText => _store.LoadProblem switch
    {
        SettingsLoadProblem.Damaged =>
            $"The settings file {_store.SettingsPath} is damaged and was not loaded ({Reason}). The defaults are in use. "
            + $"{SetAgain()} The next change of a setting writes a new file and keeps this one as {_store.SettingsPath}.bak.",
        SettingsLoadProblem.Unreadable =>
            $"The settings file {_store.SettingsPath} cannot be read now ({Reason}). The defaults are in use, so snapshots "
            + "in a folder you had chosen are not listed. The file is not written over; the program tries to read it every "
            + "few seconds, and saves what you change until then when that works.",
        SettingsLoadProblem.Gone =>
            $"The settings file {_store.SettingsPath} could not be read at the start and is gone now. The defaults are in use, "
            + $"with what you changed since. {SetAgain()}",
        _ => null,
    };

    // What the user still has to do because the defaults stand in for their file; empty when nothing.
    private string SetAgain()
    {
        UserSettings now = _current();
        return ((string.IsNullOrWhiteSpace(now.SnapshotDbDirectory)
                    ? "If you had chosen a folder for the snapshots, they are still there: choose it again in the Snapshot settings. "
                    : string.Empty)
              + (now.AutoPruneThresholdBytes == 0
                    ? "The size limit that deletes old snapshots is off until you set it in the Snapshot settings."
                    : string.Empty)).TrimEnd();
    }

    private string Reason => _store.LoadProblemReason.TrimEnd('.');

    /// <summary>Done when settings are in use, whether the file's or the defaults.</summary>
    public async Task RunAsync()
    {
        UserSettings defaults = _current().Clone();
        if (await _store.ReadAsync(again: false, _closing.Token).ConfigureAwait(true) is not { } read) return;
        bool changed = Use(read, defaults);
        if (HoldsSaves)
        {
            if (!changed) defaults = _current().Clone();
            else          defaults.AutoPruneThresholdBytes = read.Settings.AutoPruneThresholdBytes;
            _ = TakeOverLaterAsync(defaults);
            return;
        }
        if (changed) _save();
        Settle();
    }

    /// <summary>Say again what still holds, after something took it off the screen.</summary>
    public void TellAgain()
    {
        if (_store.LoadProblem != SettingsLoadProblem.None) SayProblem();
        OnFolderChanged();
    }

    /// <summary>Another snapshot folder may be open than before.</summary>
    public void OnFolderChanged()
    {
        if (!_fileInUse) return;
        string? text = _otherFolder() is { } folder
            ? $"The snapshots listed are those in {folder}, which is not the folder of your settings: press Save in the Snapshot "
              + "settings to open your own."
            : null;
        if (text is null)                 _folderMessage.Change(null);
        else if (!_folderMessage.IsShown) _folderMessage.Say(text);
    }

    public void Dispose()
    {
        _store.Saved -= OnSaved;
        _closing.Cancel();
    }

    private void OnSaved()
    {
        if (_ui is null) AfterSave();
        else             _ui.Post(static self => ((SettingsLoad)self!).AfterSave(), this);
    }

    // The new file is there. What is left to say is what the user has to set again.
    private void AfterSave()
    {
        if (_saidProblem == SettingsLoadProblem.None || _store.LoadProblem != SettingsLoadProblem.None) return;
        string left = SetAgain();
        _message.Change(left.Length == 0 ? null
            : (_saidProblem == SettingsLoadProblem.Damaged
                ? $"The settings file was damaged and is kept as {_store.SettingsPath}.bak."
                : $"The settings file {_store.SettingsPath} was gone, and a new one is written.")
              + $" The defaults are in use, with what you changed since. {left}");
    }

    private void SayProblem()
    {
        _saidProblem = _store.LoadProblem;
        _message.Say(ProblemText);
    }

    private void Settle()
    {
        if (_settled) return;
        _settled = true;
        Settled?.Invoke();
    }

    // Puts what was read into use, with what has changed since the defaults were. True when something has.
    private bool Use(SettingsRead read, UserSettings defaults)
    {
        UserSettings now = _current();
        bool changed = !now.SameAs(defaults);
        _store.TakenOver(read);
        _apply(changed ? read.Settings.WithChanges(defaults, now) : read.Settings);
        _fileInUse = read.Problem == SettingsLoadProblem.None;
        if (!_fileInUse) SayProblem();
        OnFolderChanged();
        return changed;
    }

    // A file that is gone is looked for as well: a sync client can bring it back at any time.
    private async Task TakeOverLaterAsync(UserSettings defaults)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_retryMs, _closing.Token).ConfigureAwait(true);
                // Reading refuses saves, and no file is no reason to.
                if (_store.LoadProblem == SettingsLoadProblem.Gone && !File.Exists(_store.SettingsPath)) continue;
                if (await _store.ReadAsync(again: true, _closing.Token).ConfigureAwait(true) is not { } read) break;
                if (read.Problem is SettingsLoadProblem.Unreadable or SettingsLoadProblem.Gone)
                {
                    bool news = read.Problem != _saidProblem;
                    _store.TakenOver(read);
                    if (!news) continue;
                    SayProblem();
                    if (!HoldsSaves && !_current().SameAs(defaults)) _save();
                    continue;
                }
                _saidProblem = SettingsLoadProblem.None;
                bool changed = Use(read, defaults);
                if (_fileInUse)
                    _message.Say(changed
                        ? "The settings file can be read again and your settings are in use; what you changed meanwhile is kept."
                        : null);
                // Also without a change: one that was refused and then undone is still said to be unsaved.
                _save();
                break;
            }
            Settle();
        }
        catch (OperationCanceledException) { /* the program closes */ }
    }
}
