// UserSettingsStore.cs — JSON persistence for UserSettings.
//
// Atomic JSON persistence for UserSettings. Lives at
// %LOCALAPPDATA%\discrete\settings.json by default; callers can
// override the path for tests.
//
// Design choices:
//   * Atomic write: serialise → write to ".tmp" → File.Move(overwrite:true).
//     If the process dies mid-write we lose the new value but the old
//     settings.json stays intact.
//   * Load failures (file missing, malformed JSON, IO error) ALL fall
//     back to fresh defaults + log warning — settings corruption must
//     never block app startup. LoadProblem says what was wrong: a damaged
//     file is copied to ".bak" before the first save replaces it, and one
//     that cannot be read is good, so nothing is saved over it.
//   * The class is async-only at the public surface so it composes with
//     the existing async UI plumbing. Internal IO uses async APIs to
//     avoid blocking the UI thread on slow disks.

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>Why the settings in use are not those of the file.</summary>
public enum SettingsLoadProblem
{
    None,
    /// <summary>The file was read and is no settings file.</summary>
    Damaged,
    /// <summary>The file is there and cannot be read: held by another program, or no access.</summary>
    Unreadable,
    /// <summary>The file was not loaded for one of the other reasons, and then was not there any more.</summary>
    Gone,
}

/// <summary>What a try to read the settings file gave: its settings, or defaults and why.</summary>
public sealed record SettingsRead(UserSettings Settings, SettingsLoadProblem Problem, string Reason);

public sealed class UserSettingsStore
{
    private readonly string      _settingsPath;
    private readonly FileLogger? _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    // A virus scanner or a sync client holds the file for a moment.
    private const int OpenAttempts = 6;
    private const int OpenRetryMs  = 100;

    // A program that replaces the file can delete it first.
    private const int LoadsBeforeGone = 5;
    private int _missing;

    // What was read is no use until the settings in use are made of it: a save of the ones
    // before would put them over the file.
    private volatile bool _handingOver;
    private volatile int  _takeOvers;
    private int _refusedSave;

    /// <summary>What kept the file on disk from being loaded; None again once a load or a save worked.</summary>
    public SettingsLoadProblem LoadProblem { get; private set; }

    /// <summary>The system's words for <see cref="LoadProblem"/>.</summary>
    public string LoadProblemReason { get; private set; } = string.Empty;

    public const string LogCategory = "snapshot";

    /// <summary>The settings are on disk. Raised on the thread the save ended on.</summary>
    public event Action? Saved;

    /// <summary>Absolute path of the settings file this store reads from
    /// and writes to.</summary>
    public string SettingsPath => _settingsPath;

    public UserSettingsStore(string? settingsPathOverride = null, FileLogger? logger = null)
    {
        _settingsPath = settingsPathOverride ?? DefaultSettingsPath();
        _logger       = logger;
    }

    /// <summary>Standard location used when no override is passed:
    /// <c>%LOCALAPPDATA%\discrete\settings.json</c>. Sits in
    /// the same root as the FileLogger so a user inspecting one finds
    /// the other.</summary>
    public static string DefaultSettingsPath() => Path.Combine(AppDataPaths.AppFolder, "settings.json");

    /// <summary>Read the settings file. Returns fresh defaults if the
    /// file is missing, malformed, or unreadable for any reason — never
    /// throws. Failure modes are written to the snapshot log with a
    /// recovery hint; <see cref="LoadProblem"/> tells them apart.</summary>
    public async Task<UserSettings> LoadAsync(CancellationToken ct = default)
    {
        SettingsRead read = (await ReadAsync(again: false, ct).ConfigureAwait(false))!;
        TakenOver(read);
        return read.Settings;
    }

    /// <summary>Reads the file and refuses every save until <see cref="TakenOver"/>.</summary>
    /// <param name="again">It is another try after a <see cref="LoadProblem"/>. Null when there
    /// is none any more: a save has written the settings in use.</param>
    public async Task<SettingsRead?> ReadAsync(bool again, CancellationToken ct = default)
    {
        // Nothing may be saved before the first read, also not by a save that gets the lock first.
        if (!again) _handingOver = true;
        SettingsRead? read = null;
        try
        {
            await _ioLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (again && LoadProblem == SettingsLoadProblem.None) return null;
                _handingOver = true;
                return read = await ReadLockedAsync(ct).ConfigureAwait(false);
            }
            finally { _ioLock.Release(); }
        }
        finally
        {
            if (read is null) _handingOver = false;
        }
    }

    /// <summary>Was a save refused since the last call, because the file is to be read first?</summary>
    public bool TakeRefusedSave() => Interlocked.Exchange(ref _refusedSave, 0) != 0;

    /// <summary>The settings in use are made of what was read. Saves asked for before stay refused.</summary>
    public void TakenOver(SettingsRead read)
    {
        LoadProblem       = read.Problem;
        LoadProblemReason = read.Reason;
        _takeOvers++;
        _handingOver      = false;
    }

    private async Task<SettingsRead> ReadLockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_settingsPath))
        {
            if (LoadProblem != SettingsLoadProblem.None)
            {
                if (++_missing >= LoadsBeforeGone) return Defaults(SettingsLoadProblem.Gone, "it is not there any more");
                return Defaults(LoadProblem, LoadProblem == SettingsLoadProblem.Damaged ? LoadProblemReason : "it is not there any more");
            }
            Log($"Settings file not found at {_settingsPath}; using defaults.");
            return new SettingsRead(new UserSettings(), SettingsLoadProblem.None, string.Empty);
        }

        _missing = 0;
        try
        {
            await using FileStream fs = await OpenForReadAsync(ct).ConfigureAwait(false);
            var parsed = await JsonSerializer.DeserializeAsync(
                fs, UserSettingsJsonContext.Default.UserSettings, ct).ConfigureAwait(false)
                ?? throw new JsonException("it holds no settings");
            Log($"Settings loaded from {_settingsPath}.");
            return new SettingsRead(parsed, SettingsLoadProblem.None, string.Empty);
        }
        catch (JsonException jx)
        {
            // The caller may ask again and again.
            if (LoadProblem != SettingsLoadProblem.Damaged || LoadProblemReason != jx.Message)
                Log($"Settings file at {_settingsPath} is corrupt ({jx.Message}); using defaults. " +
                    $"To recover, delete the file — a fresh one will be written on next Save.");
            return Defaults(SettingsLoadProblem.Damaged, jx.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (LoadProblem != SettingsLoadProblem.Unreadable || LoadProblemReason != ex.Message)
                Log($"Settings file at {_settingsPath} unreadable ({ex.Message}); using defaults, and it is not written over.");
            return Defaults(SettingsLoadProblem.Unreadable, ex.Message);
        }
    }

    // The size limit deletes saved snapshots, and the one in the user's file may be higher or off.
    private static SettingsRead Defaults(SettingsLoadProblem problem, string reason) =>
        new(new UserSettings { AutoPruneThresholdBytes = 0 }, problem, reason);

    private async Task<FileStream> OpenForReadAsync(CancellationToken ct)
    {
        for (int attempt = 1; ; ++attempt)
        {
            try
            {
                return new FileStream(_settingsPath, FileMode.Open, FileAccess.Read,
                                      FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
            }
            catch (IOException ex) when (attempt < OpenAttempts && ex is not FileNotFoundException)
            {
                await Task.Delay(OpenRetryMs, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Persist the given settings atomically. Writes to a
    /// sibling <c>.tmp</c> file then <see cref="File.Move(string, string, bool)"/>
    /// with overwrite — either the new content lands intact or the old
    /// content stays intact. Refused when the file on disk is not loaded and may be
    /// good, and when it is or was read since the call: these settings are not made
    /// of it.</summary>
    public async Task SaveAsync(UserSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int takeOvers = _takeOvers;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_handingOver || takeOvers != _takeOvers || await IsToBeReadFirstAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _refusedSave, 1);
                throw new IOException("the settings file has to be read first, and is not written over; "
                    + "the change is saved after that");
            }

            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (LoadProblem == SettingsLoadProblem.Damaged && File.Exists(_settingsPath))
            {
                File.Copy(_settingsPath, _settingsPath + ".bak", overwrite: true);
                Log($"The settings file that could not be loaded is kept as {_settingsPath}.bak.");
            }

            string tmpPath = _settingsPath + ".tmp";
            try
            {
                await using (var fs = new FileStream(
                    tmpPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, useAsync: true))
                {
                    await JsonSerializer.SerializeAsync(
                        fs, settings, UserSettingsJsonContext.Default.UserSettings, ct).ConfigureAwait(false);
                    await fs.FlushAsync(ct).ConfigureAwait(false);
                }

                // File.Move with overwrite is atomic on NTFS for same-volume
                // moves (which .tmp adjacent to target always is).
                File.Move(tmpPath, _settingsPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmpPath); } catch { /* the next save overwrites it */ }
                throw;
            }
            LoadProblem = SettingsLoadProblem.None;
            Log($"Settings saved to {_settingsPath}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Settings save FAILED ({ex.GetType().Name}: {ex.Message}); " +
                $"in-memory values stay but next launch will see stale disk state.");
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
        Saved?.Invoke();
    }

    // A file read as damaged can have been half written then, and be whole now. One that is
    // missing since a moment ago can be on its way back.
    private async Task<bool> IsToBeReadFirstAsync(CancellationToken ct) => LoadProblem switch
    {
        SettingsLoadProblem.Unreadable => true,
        SettingsLoadProblem.Gone       => File.Exists(_settingsPath),
        SettingsLoadProblem.Damaged    => !File.Exists(_settingsPath)
            || (await ReadLockedAsync(ct).ConfigureAwait(false)).Problem is SettingsLoadProblem.None or SettingsLoadProblem.Unreadable,
        _ => false,
    };

    private void Log(string msg) =>
        _logger?.Write(LogCategory, $"UserSettings: {msg}");
}
