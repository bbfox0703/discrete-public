// TeleportViewModel.cs — Task 6 (Teleport wave 1). Thin Avalonia wrapper over
// the Core TeleportController: target selection, live pose display, 3 marker
// slots + one-way undo, explicit-coordinate + directional teleport, and
// copy-coordinates to the clipboard.
//
// Unity has no universal player chain, so the TARGET is user-picked: paste a
// managed instance address (from findInstances / Address Lookup / Inspector /
// Scene — every one of those already has a "copy address" affordance) into the
// target box and Set Target resolves its Transform. All engine calls run on
// the Unity main thread inside the Core service.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityDumpUI.Core;
using UnityDumpUI.Core.Services;
using UnityDumpUI.Services;

namespace UnityDumpUI.ViewModels;

public sealed partial class TeleportViewModel : ObservableObject
{
    private readonly BackendAdapter _backend;
    private readonly FileLogger     _logger;
    private readonly TeleportController _controller;
    private readonly GameTweaksService _tweaks;
    private bool _busy;
    private TeleportPose? _lastPose;

    // Active registrations + persisted bindings, keyed by action id ("save0",
    // "recall2", "undo", "forward", "back").
    private readonly Dictionary<string, IGlobalHotkeyRegistration> _hotkeyRegs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TeleportHotkeyBinding> _bindings       = new(StringComparer.Ordinal);
    private TeleportHotkeyRow? _capturingRow;

    // The saved bindings exist but could not be read, so _bindings lacks them and must
    // not be written over them. What the user changes meanwhile wins over the file later.
    private bool _savedHotkeysUnread;
    private readonly HashSet<string> _changedWhileUnread = new(StringComparer.Ordinal);
    private const string HotkeysUnreadText =
        "The saved hotkeys can't be read right now (is another program using the file?). "
        + "They are kept, but changes are not saved until the file can be read; the next change tries again.";

    /// <param name="connectedGamePid">The process id of the connected game; the
    /// adapter's own answer when null.</param>
    public TeleportViewModel(BackendAdapter backend, FileLogger logger, Func<uint?>? connectedGamePid = null)
    {
        _backend    = backend;
        _connectedGamePid = connectedGamePid ?? (() => backend.ConnectedGamePid);
        _logger     = logger;
        _controller = new TeleportController(new TeleportService(backend, logger: logger));
        _tweaks     = new GameTweaksService(backend, logger: logger);

        var rows = new List<TeleportMarkerRowViewModel>(TeleportMarkerStore.SlotCount);
        for (int i = 0; i < TeleportMarkerStore.SlotCount; i++)
            rows.Add(new TeleportMarkerRowViewModel(i, this));
        MarkerRows = rows;

        BuildHotkeyRows();
        SeedDefaultBindings();
    }

    /// <summary>Clipboard writer injected by MainWindow (Avalonia TopLevel.Clipboard).</summary>
    public Func<string, Task<bool>>? CopyToClipboardAsync { get; set; }

    /// <summary>Global-hotkey service, injected by MainWindow (Win32 impl). Null
    /// on non-Windows / when unset — the toggle then reports unavailable.</summary>
    public IGlobalHotkeyService? HotkeyService { get; set; }

    public IReadOnlyList<TeleportMarkerRowViewModel> MarkerRows { get; }

    // --- auto-detect (wave A) ---

    /// <summary>Ranked PlayerLocator candidates from the last Auto-detect run.</summary>
    public ObservableCollection<PlayerCandidateRowViewModel> AutoDetectCandidates { get; } = new();

    [ObservableProperty]
    private bool _autoDetecting;

    [ObservableProperty]
    private bool _hasAutoDetectResults;

    // --- detect-by-movement (wave B) ---

    /// <summary>Seconds to keep sampling while the user moves their character.</summary>
    [ObservableProperty]
    private double _movementSampleSeconds = 4.0;

    /// <summary>Countdown / prompt shown during the movement sample.</summary>
    [ObservableProperty]
    private string _movementStatus = string.Empty;

    [ObservableProperty]
    private bool _movementDetecting;

    // --- target ---

    /// <summary>Managed instance address (hex, 0x-optional) of the player object.</summary>
    [ObservableProperty]
    private string _targetAddressInput = string.Empty;

    /// <summary>True when the target is a GameObject (Scene handoff); false for a
    /// Component / MonoBehaviour / Transform instance (the findInstances case).</summary>
    [ObservableProperty]
    private bool _targetIsGameObject;

    [ObservableProperty]
    private bool _hasTarget;

    // --- live pose ---

    [ObservableProperty] private string _positionText = "—";   // em dash
    [ObservableProperty] private string _rotationText = "—";
    /// <summary>Movement driver of the resolved target (Transform / CharacterController).</summary>
    [ObservableProperty] private string _driverText = string.Empty;

    // --- explicit coordinates ---

    [ObservableProperty] private string _coordinateInput = string.Empty;

    // --- directional ---

    [ObservableProperty] private double _directionalDistance = 5.0;
    [ObservableProperty] private bool   _directionalHorizontal = true;

    // --- undo / status ---

    [ObservableProperty] private bool    _hasUndo;
    [ObservableProperty] private string? _statusMessage;

    // --- global hotkeys ---

    [ObservableProperty] private bool   _globalHotkeysEnabled;
    [ObservableProperty] private string _hotkeyStatus = "Off.";

    /// <summary>Per-action rebindable hotkey rows (Save/Recall/Undo/Forward/Back).</summary>
    public ObservableCollection<TeleportHotkeyRow> HotkeyRows { get; } = new();

    /// <summary>Binding persistence, injected by MainWindow. Null in tests /
    /// before wiring → default bindings live only in memory.</summary>
    public TeleportHotkeyStore? HotkeyStore { get; set; }

    /// <summary>True while a row is waiting for a key combo — the view's tunnel
    /// KeyDown handler routes the next press to <see cref="ApplyCapturedKey"/>.</summary>
    public bool IsCapturingHotkey => _capturingRow is not null;

    // --- keep-foreground (native run-in-background) ---

    /// <summary>Native "keep the game running when unfocused" Win32 hook
    /// (ForegroundHook in the DLL). Independent of the managed
    /// <c>Application.runInBackground</c> path, which IL2CPP strips on real
    /// games. Toggling drives <c>setKeepForeground</c> over the pipe.</summary>
    [ObservableProperty] private bool _keepForegroundEnabled;

    /// <summary>Badge text reflecting the DLL hook state.</summary>
    [ObservableProperty] private string _keepForegroundStatus = string.Empty;

    // Set while we sync the toggle to the DLL's actual state (connect-time or a
    // revert) so the [ObservableProperty] change handler doesn't re-send a
    // command / recurse.
    private bool _syncingKeepForeground;

    partial void OnKeepForegroundEnabledChanged(bool value)
    {
        if (_syncingKeepForeground) return;
        _ = ApplyKeepForegroundAsync(value);
    }

    private async Task ApplyKeepForegroundAsync(bool enable)
    {
        // A check box does not listen while it hands over the value that was clicked, and
        // would miss a revert made before that is done.
        await Task.Yield();
        if (!_backend.IsConnected)
        {
            KeepForegroundStatus = "Not connected — connect to a running game first.";
            SetKeepForegroundToggle(false);   // revert without re-triggering
            return;
        }
        try
        {
            KeepForegroundResult r = await _backend.SetKeepForegroundAsync(enable).ConfigureAwait(true);
            ApplyKeepForegroundState(r.State);
            if (r.Error is { Length: > 0 } err)
                _logger.Write("Teleport", $"setKeepForeground({enable}) error: {err}");
        }
        catch (Exception ex)
        {
            // Nothing answered for the new state, so the box shows the one before the click;
            // without a game there is no hook.
            SetKeepForegroundToggle(_backend.IsConnected && !enable);
            KeepForegroundStatus = DescribeFailure("Keep-foreground", ex);
        }
    }

    /// <summary>Map the DLL state (1 = on, 0 = off, negative = hook error) to the
    /// checkbox + badge without re-triggering the change handler.</summary>
    private void ApplyKeepForegroundState(int state)
    {
        SetKeepForegroundToggle(state == 1);
        KeepForegroundStatus = state switch
        {
            1 => "On — the game keeps running while unfocused.",
            0 => "Off.",
            _ => "Hook error — the DLL couldn't install the foreground hook.",
        };
    }

    private void SetKeepForegroundToggle(bool value)
    {
        _syncingKeepForeground = true;
        KeepForegroundEnabled = value;
        _syncingKeepForeground = false;
    }

    /// <summary>Sync the toggle to the DLL's actual hook state. Called on connect
    /// so a hook left enabled across a UI reconnect is reflected. Soft — does
    /// nothing if disconnected or the backend doesn't answer.</summary>
    public async Task SyncKeepForegroundStateAsync()
    {
        if (!_backend.IsConnected) return;
        try
        {
            KeepForegroundResult? r = await _backend.GetKeepForegroundAsync().ConfigureAwait(true);
            if (r is not null) ApplyKeepForegroundState(r.State);
        }
        catch { /* soft — connect-time nicety */ }
    }

    // --- world tweaks: universal speed (Time.timeScale) + gravity (Physics.gravity) ---

    /// <summary>Game speed multiplier for <c>Time.timeScale</c> (1 = normal,
    /// 0 = paused, &gt;1 = faster). Universal — a static engine setter, no
    /// per-game target.</summary>
    [ObservableProperty] private double _timeScaleInput = 1.0;
    [ObservableProperty] private string _timeScaleStatus = string.Empty;

    /// <summary>Gravity multiplier applied to the game's captured base
    /// <c>Physics.gravity</c> (1 = normal, 0 = zero-G, &lt;1 = low-gravity).</summary>
    [ObservableProperty] private double _gravityScaleInput = 1.0;
    [ObservableProperty] private string _gravityStatus = string.Empty;

    /// <summary>The gravity a game had before our first change to it, so the scale is
    /// relative to the real starting value (survives repeated Apply).
    /// <c>IsGamesOwn</c> is false when that value is not known and Unity's default
    /// stands in.</summary>
    private sealed record BaseGravity(uint? Pid, int Connection, float X, float Y, float Z, bool IsGamesOwn);

    private readonly Func<uint?> _connectedGamePid;
    private BaseGravity? _baseGravity;

    // One gravity command at a time: a read behind another command's pending write
    // returns our own value and not the game's.
    private readonly SemaphoreSlim _gravityGate = new(1, 1);

    // Null when the kept one is another game's. It outlives a reconnect to the same
    // process, where the gravity is still the one we set. The connection decides
    // when a process id is not known.
    private BaseGravity? CurrentBaseGravity
    {
        get
        {
            if (_baseGravity is not { } b) return null;
            bool sameGame = b.Pid is { } pid && _connectedGamePid() is { } now
                ? pid == now
                : b.Connection == _backend.ConnectionId;
            return sameGame ? b : null;
        }
    }

    [RelayCommand]
    private Task ApplyTimeScaleAsync() => ApplyTimeScaleCoreAsync(ClampScale(TimeScaleInput, 100.0));

    [RelayCommand]
    private Task ResetTimeScaleAsync()
    {
        TimeScaleInput = 1.0;
        return ApplyTimeScaleCoreAsync(1.0f);
    }

    [RelayCommand]
    private Task ApplyTimeScalePresetAsync(string? value)
    {
        if (!TryParseInvariant(value, out double s)) return Task.CompletedTask;
        TimeScaleInput = s;
        return ApplyTimeScaleCoreAsync(ClampScale(s, 100.0));
    }

    private async Task ApplyTimeScaleCoreAsync(float scale)
    {
        if (!_backend.IsConnected) { TimeScaleStatus = "Not connected — connect to a running game first."; return; }
        try
        {
            (bool ok, string? error) = await _tweaks.SetTimeScaleAsync(scale).ConfigureAwait(true);
            TimeScaleStatus = ok
                ? $"Time scale = {scale:0.###}× ({DescribeSpeed(scale)})."
                : $"Failed: {error ?? "unknown error"}";
        }
        catch (Exception ex) { TimeScaleStatus = DescribeFailure("Time scale", ex); }
    }

    [RelayCommand]
    private async Task ApplyGravityAsync()
    {
        if (!_backend.IsConnected) { GravityStatus = "Not connected — connect to a running game first."; return; }
        float s = ClampScale(GravityScaleInput, 20.0);
        await RunGravityCommandAsync(async () =>
        {
            BaseGravity b = CurrentBaseGravity ?? await ReadBaseGravityAsync().ConfigureAwait(true);
            (bool ok, string? error) = await WriteGravityAsync(b, s).ConfigureAwait(true);
            GravityStatus = ok
                ? $"Gravity = {s:0.###}× {(b.IsGamesOwn ? "base" : "Unity's default, the game's own is not known")} (Y {b.Y * s:0.##})."
                : $"Failed: {error ?? "unknown error"}";
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ResetGravityAsync()
    {
        GravityScaleInput = 1.0;
        if (!_backend.IsConnected) { GravityStatus = "Not connected."; return; }
        await RunGravityCommandAsync(async () =>
        {
            BaseGravity b = CurrentBaseGravity ?? DefaultGravity(_connectedGamePid(), _backend.ConnectionId);
            (bool ok, string? error) = await WriteGravityAsync(b, 1f).ConfigureAwait(true);
            GravityStatus = !ok ? $"Failed: {error ?? "unknown error"}"
                : b.IsGamesOwn ? "Gravity restored to base."
                : $"Gravity set to Unity's default (Y {b.Y:0.##}); the game's own value is not known.";
        }).ConfigureAwait(true);
    }

    private async Task RunGravityCommandAsync(Func<Task> command)
    {
        int connection = _backend.ConnectionId;
        await _gravityGate.WaitAsync().ConfigureAwait(true);
        try
        {
            // It was meant for the game that was connected when it was pressed.
            if (connection == _backend.ConnectionId) await command().ConfigureAwait(true);
        }
        catch (Exception ex) { GravityStatus = DescribeFailure("Gravity", ex); }
        finally { _gravityGate.Release(); }
    }

    // The base is kept before the write is sent: a write whose answer is lost can have
    // reached the game, and from then on a read returns our own value. Only a refusal
    // takes a stand-in back.
    private async Task<(bool Ok, string? Error)> WriteGravityAsync(BaseGravity b, float scale)
    {
        BaseGravity? before = _baseGravity;
        _baseGravity = b;
        (bool ok, string? error) = await _tweaks.SetGravityAsync(b.X * scale, b.Y * scale, b.Z * scale)
            .ConfigureAwait(true);
        if (!ok && !b.IsGamesOwn) _baseGravity = before;
        return (ok, error);
    }

    private async Task<BaseGravity> ReadBaseGravityAsync()
    {
        uint? pid = _connectedGamePid();
        int connection = _backend.ConnectionId;
        return await _tweaks.GetGravityAsync().ConfigureAwait(true) is { } g
            ? new BaseGravity(pid, connection, g.X, g.Y, g.Z, IsGamesOwn: true)
            : DefaultGravity(pid, connection);
    }

    [RelayCommand]
    private Task ApplyGravityPresetAsync(string? value)
    {
        if (!TryParseInvariant(value, out double s)) return Task.CompletedTask;
        GravityScaleInput = s;
        return ApplyGravityAsync();
    }

    private static BaseGravity DefaultGravity(uint? pid, int connection)
        => new(pid, connection, 0f, -9.81f, 0f, IsGamesOwn: false);

    private static float ClampScale(double v, double max) => (float)Math.Clamp(v, 0.0, max);

    private static string DescribeSpeed(float scale) =>
        scale == 0f ? "paused" : scale < 1f ? "slow-mo" : scale > 1f ? "fast" : "normal";

    private static bool TryParseInvariant(string? value, out double result) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out result);

    /// <summary>Drop what belongs to the game that was connected: the target, its pose,
    /// its undo and the detected candidates. Saved markers are coordinates and stay.</summary>
    public void ResetForNewConnection()
    {
        _controller.ClearTarget();
        RefreshMarkerRows();
        HasTarget = false;
        ClearPose();
        DriverText = string.Empty;
        TargetAddressInput = string.Empty;
        TargetIsGameObject = false;
        AutoDetectCandidates.Clear();
        HasAutoDetectResults = false;
        GravityStatus = string.Empty;
        TimeScaleStatus = string.Empty;
        StatusMessage = null;
    }

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------

    [RelayCommand]
    private async Task AutoDetectAsync()
    {
        if (_busy) return;
        if (!_backend.IsConnected) { StatusMessage = "Not connected — connect to a running game first."; return; }

        _busy = true;
        AutoDetecting = true;
        try
        {
            StatusMessage = "Auto-detecting player candidates (camera chain / tag / "
                + "CharacterController / common names / player-ish classes)…";
            AutoDetectCandidates.Clear();
            HasAutoDetectResults = false;

            // A fresh locator per run — its engine-assembly cache must not
            // outlive a reconnect to a different game.
            int connection = _backend.ConnectionId;
            var locator = new PlayerLocator(_backend, _logger);
            PlayerLocateResult r = await locator.LocateAsync().ConfigureAwait(true);
            if (_backend.ConnectionId != connection)
            {
                StatusMessage = PlayerLocator.ConnectionChangedHint;
                return;
            }
            if (!r.Ok)
            {
                StatusMessage = r.Error ?? "Auto-detect failed.";
                return;
            }

            foreach (PlayerCandidate c in r.Candidates)
                AutoDetectCandidates.Add(new PlayerCandidateRowViewModel(c, this));
            HasAutoDetectResults = AutoDetectCandidates.Count > 0;

            if (r.Candidates.Count == 0)
            {
                StatusMessage = "No candidates found. Try \"Detect by movement\", or paste the "
                    + "player's instance address manually (findInstances / Address Lookup / Scene / Inspector).";
            }
            else if (r.TopConfidence == PlayerConfidence.Low)
            {
                // The camera-was-the-only-hit case — don't pretend we found the player.
                StatusMessage = PlayerLocator.LowConfidenceHint;
            }
            else if (r.TopConfidence == PlayerConfidence.Medium)
            {
                StatusMessage = $"Found {r.Candidates.Count} candidate(s) — the top one matches by name only and may "
                    + "not be the player. Click Use, then verify with Refresh (position should change as you move in-game); "
                    + "if it doesn't, try \"Detect by movement\".";
            }
            else
            {
                StatusMessage = $"Found {r.Candidates.Count} candidate(s) — best guess is on top. "
                    + "Click Use, then verify with Refresh (position should change as you move in-game).";
            }
        }
        catch (Exception ex) { Fail("Auto-detect", ex); }
        finally { _busy = false; AutoDetecting = false; }
    }

    [RelayCommand]
    private async Task DetectByMovementAsync()
    {
        if (_busy) return;
        if (!_backend.IsConnected) { StatusMessage = "Not connected — connect to a running game first."; return; }

        _busy = true;
        MovementDetecting = true;
        try
        {
            AutoDetectCandidates.Clear();
            HasAutoDetectResults = false;

            int connection = _backend.ConnectionId;
            var locator = new PlayerLocator(_backend, _logger);

            MovementStatus = "Building the object pool…";
            StatusMessage  = "Detect by movement: get ready to move your character.";
            MovementSample sample = await locator.BeginMovementSampleAsync().ConfigureAwait(true);
            if (!sample.Ok)
            {
                StatusMessage = sample.Error ?? "Movement sampling failed to start.";
                return;
            }
            if (sample.Tracks.Count == 0)
            {
                StatusMessage = "Movement detection found no transforms to sample.";
                return;
            }

            // Countdown while the user moves. The sample already captured start
            // positions; we just wait, then capture the end positions.
            int seconds = Math.Clamp((int)Math.Round(MovementSampleSeconds), 2, 20);
            for (int s = seconds; s > 0 && _backend.ConnectionId == connection; s--)
            {
                string trunc = sample.Truncated
                    ? $" (sampling {sample.Tracks.Count} of {sample.SceneTransformTotal} objects)"
                    : $" (tracking {sample.Tracks.Count} objects)";
                MovementStatus = $"MOVE YOUR CHARACTER NOW — {s}s left{trunc}";
                await Task.Delay(1000).ConfigureAwait(true);
            }
            MovementStatus = "Measuring who moved…";

            PlayerLocateResult r = await locator.FinishMovementSampleAsync(sample).ConfigureAwait(true);
            if (_backend.ConnectionId != connection)
            {
                StatusMessage = PlayerLocator.ConnectionChangedHint;
                return;
            }
            if (!r.Ok)
            {
                StatusMessage = r.Error ?? "Movement detection failed.";
                return;
            }

            foreach (PlayerCandidate c in r.Candidates)
                AutoDetectCandidates.Add(new PlayerCandidateRowViewModel(c, this));
            HasAutoDetectResults = AutoDetectCandidates.Count > 0;

            StatusMessage = r.Candidates.Count == 0
                ? (sample.Truncated
                    ? $"Nothing moved among the {sample.Tracks.Count} sampled objects. The player may be "
                      + $"outside the sample ({sample.SceneTransformTotal} total) — raise the sample cap, or "
                      + "move a larger distance, then retry."
                    : "Nothing moved. Move your character during the countdown, then retry.")
                : "Top row is the resolved character root (Use it, then Refresh). If the character "
                  + "teleports oddly — camera doesn't follow, moves too fast — Use the next row down "
                  + "(the model root) or its parent instead; games nest several controllers.";
        }
        catch (Exception ex) { Fail("Detect by movement", ex); }
        finally { _busy = false; MovementDetecting = false; MovementStatus = string.Empty; }
    }

    internal async Task UseCandidateAsync(PlayerCandidateRowViewModel row)
    {
        // Feed the resolved Transform through the normal Set Target path —
        // Component.get_transform on a Transform returns itself, so this
        // revalidates the pointer for free.
        TargetAddressInput = row.TransformAddress;
        TargetIsGameObject = false;
        await SetTargetAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SetTargetAsync()
    {
        if (_busy) return;
        if (!_backend.IsConnected) { StatusMessage = "Not connected — connect to a running game first."; return; }
        string addr = (TargetAddressInput ?? string.Empty).Trim();
        if (addr.Length == 0) { StatusMessage = "Enter a target instance address."; return; }

        _busy = true;
        try
        {
            string? err = await _controller.SetTargetAsync(addr, TargetIsGameObject).ConfigureAwait(true);
            RefreshMarkerRows();   // another target has nothing to undo
            if (err is not null)
            {
                HasTarget = false;
                ClearPose();
                DriverText = string.Empty;
                StatusMessage = $"Set target failed: {err}";
                return;
            }
            HasTarget = _controller.HasTarget;
            MovementDriver driver = _controller.Driver;
            _logger.Write("Teleport", $"SetTarget driver={driver.Label}: {_controller.LastDriverNote ?? "(none)"}");
            if (driver.IsCharacterController)
            {
                DriverText = "Driver: CharacterController (teleport disables it during the write)";
                StatusMessage = "Target resolved — CharacterController-driven, so teleports "
                    + "disable the controller during the write (retargeted to its own transform).";
            }
            else
            {
                DriverText = "Driver: Transform (direct write)";
                StatusMessage = "Target resolved (plain Transform write). "
                    + "If the character orbits / won't move, it may be physics-driven "
                    + "(CharacterController not found on it or its ancestors).";
            }
            if (await RefreshPoseInternalAsync().ConfigureAwait(true) is { } readErr) StatusMessage = readErr;
        }
        catch (Exception ex) { Fail("Set target", ex); }
        finally { _busy = false; }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_busy) return;
        if (!Guard()) return;
        _busy = true;
        try
        {
            if (await RefreshPoseInternalAsync().ConfigureAwait(true) is { } readErr) StatusMessage = readErr;
            RefreshMarkerRows();
        }
        catch (Exception ex) { Fail("Refresh", ex); }
        finally { _busy = false; }
    }

    [RelayCommand]
    private Task UndoAsync() => RecallLastAsync();

    internal Task RecallLastAsync() =>
        RunActionAsync(() => _controller.RecallLastAsync(), "Undo");

    [RelayCommand]
    private Task TeleportToCoordsAsync()
    {
        ParsedCoordinates parsed = TeleportCoordinateParser.Parse(CoordinateInput);
        if (!parsed.Ok) { StatusMessage = $"Bad coordinates: {parsed.Error}"; return Task.CompletedTask; }
        (double x, double y, double z)? euler =
            parsed.HasRotation ? (parsed.EulerX, parsed.EulerY, parsed.EulerZ) : null;
        return RunActionAsync(
            () => _controller.TeleportToCoordsAsync(parsed.X, parsed.Y, parsed.Z, euler),
            "Teleport to coordinates");
    }

    [RelayCommand]
    private Task TeleportForwardAsync() =>
        RunActionAsync(() => _controller.TeleportDirectionalAsync(DirectionalDistance, DirectionalHorizontal),
                       "Move forward");

    [RelayCommand]
    private Task TeleportBackwardAsync() =>
        RunActionAsync(() => _controller.TeleportDirectionalAsync(-DirectionalDistance, DirectionalHorizontal),
                       "Move back");

    [RelayCommand]
    private async Task CopyCoordsAsync()
    {
        if (CopyToClipboardAsync is not { } copy || _lastPose is not { } p)
        {
            StatusMessage = "No pose to copy — set a target and refresh first.";
            return;
        }
        string text = p.HasRotation
            ? TeleportCoordinateParser.FormatExact(p.X, p.Y, p.Z, p.EulerX, p.EulerY, p.EulerZ)
            : TeleportCoordinateParser.FormatExact(p.X, p.Y, p.Z);
        StatusMessage = await copy(text).ConfigureAwait(true)
            ? "Copied coordinates to clipboard."
            : ClipboardCopy.FailedText;
    }

    // ------------------------------------------------------------------
    // Called by the marker rows
    // ------------------------------------------------------------------

    internal Task SaveMarkerAsync(int slot) =>
        RunActionAsync(() => _controller.SaveMarkerAsync(slot), $"Save slot {slot + 1}");

    internal Task RecallMarkerAsync(int slot) =>
        RunActionAsync(() => _controller.RecallMarkerAsync(slot), $"Recall slot {slot + 1}");

    internal void ClearMarker(int slot)
    {
        _controller.ClearMarker(slot);
        RefreshMarkerRows();
        StatusMessage = $"Cleared slot {slot + 1}.";
    }

    // ------------------------------------------------------------------
    // Internals
    // ------------------------------------------------------------------

    // Shared runner for teleport actions: connect/target guard + re-entrancy,
    // then re-read the pose + markers so the display reflects the outcome.
    private async Task RunActionAsync(Func<Task<string?>> action, string label)
    {
        if (_busy) return;
        if (!Guard()) return;
        _busy = true;
        string? outcome = null;
        try
        {
            string? err = await action().ConfigureAwait(true);
            StatusMessage = outcome = err is null ? $"{label}: OK." : $"{label} failed: {err}";
            if (await RefreshPoseInternalAsync().ConfigureAwait(true) is { } readErr)
                StatusMessage = $"{outcome} ({readErr})";
        }
        catch (Exception ex)
        {
            // The outcome can be a warning the user has to act on: the re-read never replaces it.
            StatusMessage = outcome is null
                ? DescribeFailure(label, ex)
                : $"{outcome} ({DescribeFailure("Read pose", ex)})";
        }
        finally
        {
            RefreshMarkerRows();   // the undo is saved before the jump, which can fail
            _busy = false;
        }
    }

    private bool Guard()
    {
        if (!_backend.IsConnected) { StatusMessage = "Not connected — connect to a running game first."; return false; }
        if (!HasTarget)            { StatusMessage = "Set a target first."; return false; }
        return true;
    }

    // Null on success, else the error for a status line.
    private async Task<string?> RefreshPoseInternalAsync()
    {
        TeleportPose pose = await _controller.ReadPoseAsync().ConfigureAwait(true);
        if (!pose.Ok)
        {
            ClearPose();
            return $"Read pose failed: {pose.Error}";
        }
        _lastPose = pose;
        PositionText = TeleportCoordinateParser.Format(pose.X, pose.Y, pose.Z);
        RotationText = pose.HasRotation
            ? TeleportCoordinateParser.Format(pose.EulerX, pose.EulerY, pose.EulerZ)
            : "(rotation unavailable)";
        return null;
    }

    private void RefreshMarkerRows()
    {
        for (int i = 0; i < MarkerRows.Count; i++)
            MarkerRows[i].Update(_controller.Markers.Get(i));
        HasUndo = _controller.Markers.Last.Valid;
    }

    private void ClearPose()
    {
        _lastPose = null;
        PositionText = "—";
        RotationText = "—";
    }

    private void Fail(string label, Exception ex)
    {
        StatusMessage = DescribeFailure(label, ex);
    }

    // Logs the exception and words it for a status line. A connection that ended is the
    // user's own Disconnect or the game closing, which is no error of the command.
    private string DescribeFailure(string label, Exception ex)
    {
        _logger.Write("Teleport", $"{label}: {ex}");
        if (ex is OperationCanceledException) return $"{label}: cancelled.";
        return ex is PipeDisconnectedException || !_backend.IsConnected
            ? $"{label}: disconnected from the game before it answered."
            : $"{label} error: {ex.Message}";
    }

    // ------------------------------------------------------------------
    // Global hotkeys (fire while the game window is focused) — rebindable
    // ------------------------------------------------------------------

    // Bindable actions. Ids are digit-suffixed for markers ("save0".."save2",
    // "recall0".."recall2") plus "undo" / "forward" / "back".
    private static readonly (string Id, string Name, string Hint)[] HotkeyActionDefs =
    {
        ("save0",   "Save marker 1",    "Store the current pose in slot 1."),
        ("save1",   "Save marker 2",    "Store the current pose in slot 2."),
        ("save2",   "Save marker 3",    "Store the current pose in slot 3."),
        ("recall0", "Recall marker 1",  "Teleport to slot 1 (auto-saves undo)."),
        ("recall1", "Recall marker 2",  "Teleport to slot 2 (auto-saves undo)."),
        ("recall2", "Recall marker 3",  "Teleport to slot 3 (auto-saves undo)."),
        ("undo",    "Undo last jump",   "Return to the pre-jump pose."),
        ("forward", "Teleport forward", "Move along facing by the directional distance."),
        ("back",    "Teleport back",    "Move opposite facing by the directional distance."),
    };

    private void BuildHotkeyRows()
    {
        foreach ((string id, string name, string hint) in HotkeyActionDefs)
            HotkeyRows.Add(new TeleportHotkeyRow(this, id, name, hint));
    }

    // First-run defaults: the pre-rebinding numpad scheme (Ctrl/Alt+Num, which
    // dodges the Ctrl+1..3 skill binds most ARPGs use). Forward/back start
    // unbound. A persisted config overrides these via LoadHotkeys().
    private void SeedDefaultBindings()
    {
        Bind("save0",   HotkeyModifiers.Control, 0x61);   // Ctrl+Num1
        Bind("save1",   HotkeyModifiers.Control, 0x62);   // Ctrl+Num2
        Bind("save2",   HotkeyModifiers.Control, 0x63);   // Ctrl+Num3
        Bind("recall0", HotkeyModifiers.Alt,     0x61);   // Alt+Num1
        Bind("recall1", HotkeyModifiers.Alt,     0x62);   // Alt+Num2
        Bind("recall2", HotkeyModifiers.Alt,     0x63);   // Alt+Num3
        Bind("undo",    HotkeyModifiers.Control, 0x60);   // Ctrl+Num0

        void Bind(string id, uint mod, uint vk)
        {
            var b = new TeleportHotkeyBinding(mod, vk);
            _bindings[id] = b;
            SetRowLabel(id, b.Label);
        }
    }

    /// <summary>Load persisted bindings (called by MainWindow once the store is
    /// injected). An existing file — even an empty one — is respected verbatim
    /// (the user may have cleared everything); when neither it nor its backup is there, the seeded
    /// defaults stay and are written out, and an UNREADABLE one keeps them until it
    /// can be read.</summary>
    public void LoadHotkeys()
    {
        if (HotkeyStore is not { } store) return;
        _changedWhileUnread.Clear();
        _savedHotkeysUnread = true;
        ReadSavedHotkeys();
        if (!_savedHotkeysUnread && !store.Exists) store.Save(_bindings);   // persist the first-run defaults
        if (HotkeyFileNote() is { Length: > 0 } note) HotkeyStatus = note.TrimStart();
        if (GlobalHotkeysEnabled) RegisterAllHotkeys();
    }

    // Take over the saved bindings if that is still to be done; true when it was done now.
    private bool ReadSavedHotkeys()
    {
        if (!_savedHotkeysUnread || HotkeyStore is not { } store) return false;
        if (store.Exists)
        {
            if (store.Load() is not { } saved) return false;
            foreach (TeleportHotkeyRow row in HotkeyRows)
            {
                if (_changedWhileUnread.Contains(row.ActionId)) continue;
                if (saved.TryGetValue(row.ActionId, out TeleportHotkeyBinding b)) _bindings[row.ActionId] = b;
                else                                                              _bindings.Remove(row.ActionId);
                row.Label = b.Vk != 0 ? b.Label : string.Empty;
            }
        }
        _savedHotkeysUnread = false;
        if (_changedWhileUnread.Count > 0) store.Save(_bindings);   // the user was told they are not saved yet
        _changedWhileUnread.Clear();
        return true;
    }

    // Persist a change to one action; the returned note goes behind the status text.
    private string SaveHotkeys(string actionId)
    {
        if (_savedHotkeysUnread) _changedWhileUnread.Add(actionId);
        else                     HotkeyStore?.Save(_bindings);
        return HotkeyFileNote();
    }

    // What is wrong with the binding file, to go behind a status text; empty when nothing is.
    private string HotkeyFileNote() =>
        _savedHotkeysUnread ? " " + HotkeysUnreadText
        : HotkeyStore?.SaveError is { } why
            ? $" The hotkeys could not be saved ({why.TrimEnd('.')}). They stay until the program closes; the next change to them tries again."
        : string.Empty;

    private void SetRowLabel(string actionId, string label)
    {
        foreach (TeleportHotkeyRow row in HotkeyRows)
            if (row.ActionId == actionId) { row.Label = label; return; }
    }

    partial void OnGlobalHotkeysEnabledChanged(bool value)
    {
        if (value) { ReadSavedHotkeys(); RegisterAllHotkeys(); return; }
        UnregisterAllHotkeys();
        // No registrations left → no combo can be "in use", so drop any stale ⚠
        // badges (they'd otherwise imply a broken binding while the feature is off).
        foreach (TeleportHotkeyRow row in HotkeyRows) row.Conflicted = false;
        HotkeyStatus = "Off.";
    }

    /// <summary>How a hotkey callback gets to the UI thread. Test seam.</summary>
    internal Action<Action> PostToUi { get; set; } = action => Dispatcher.UIThread.Post(action);

    // Register every bound row. Hotkey callbacks fire on a BACKGROUND thread, so
    // marshal to the UI thread before touching VM state; the actions self-guard
    // on connection / target.
    private void RegisterAllHotkeys()
    {
        UnregisterAllHotkeys();
        if (HotkeyService is null)
        {
            HotkeyStatus = "Global hotkeys are unavailable on this platform.";
            return;
        }

        var conflicts = new List<string>();
        foreach (TeleportHotkeyRow row in HotkeyRows)
        {
            if (!_bindings.TryGetValue(row.ActionId, out TeleportHotkeyBinding b)) continue;
            bool ok = TryRegister(row.ActionId, b);
            row.Conflicted = !ok;
            if (!ok) conflicts.Add(b.Label);
        }
        UpdateHotkeyStatus(conflicts);
    }

    private void UnregisterAllHotkeys()
    {
        foreach (IGlobalHotkeyRegistration r in _hotkeyRegs.Values)
        {
            try { r.Dispose(); } catch { /* best-effort unregister */ }
        }
        _hotkeyRegs.Clear();
    }

    // Register one action's hotkey. The prior registration for the same action
    // is kept UNTIL the new one succeeds, so a rebind that hits an OS-taken combo
    // doesn't strand the working binding. False = combo already claimed elsewhere
    // / no service (in which case any stale registration IS dropped).
    private bool TryRegister(string actionId, TeleportHotkeyBinding b)
    {
        if (HotkeyService is not { } svc)
        {
            if (_hotkeyRegs.Remove(actionId, out IGlobalHotkeyRegistration? stale))
                try { stale.Dispose(); } catch { /* best-effort */ }
            return false;
        }
        IGlobalHotkeyRegistration? reg = svc.RegisterSpecific(
            b.WinMods, b.Vk, b.Label, () =>
            {
                // What the press was for is settled when it happens, not when the UI
                // thread gets to it: a capture can begin or end in between.
                TeleportHotkeyRow? capturing = Volatile.Read(ref _capturingRow);
                PostToUi(() => OnHotkeyPressed(actionId, b, capturing));
            });
        if (reg is null) return false;   // combo taken → leave the old binding live
        if (_hotkeyRegs.Remove(actionId, out IGlobalHotkeyRegistration? old))
            try { old.Dispose(); } catch { /* best-effort */ }
        _hotkeyRegs[actionId] = reg;
        return true;
    }

    private void UpdateHotkeyStatus(IReadOnlyList<string> conflicts)
    {
        string status = $"On — {_hotkeyRegs.Count} of {_bindings.Count} bound hotkey(s) active.";
        if (conflicts.Count > 0)
            status += $" In use elsewhere: {string.Join(", ", conflicts)}.";
        if (AnyNumpadBinding())
            status += " (Numpad combos need NumLock ON.)";
        HotkeyStatus = status + HotkeyFileNote();
    }

    private bool AnyNumpadBinding()
    {
        foreach (TeleportHotkeyBinding b in _bindings.Values)
            if (b.Vk >= 0x60 && b.Vk <= 0x69) return true;
        return false;
    }

    // --- rebinding (driven by the view's tunnel KeyDown capture) ---

    /// <summary>Begin (or cancel) capturing a key combo for a row. The view's
    /// tunnel KeyDown handler routes the next press to <see cref="ApplyCapturedKey"/>.
    /// Called by the row's Set button.</summary>
    internal void BeginCaptureHotkey(TeleportHotkeyRow row)
    {
        if (ReferenceEquals(_capturingRow, row)) { CancelCapture(); HotkeyStatus = "Rebind cancelled."; return; }
        if (_capturingRow is not null) _capturingRow.IsCapturing = false;
        _capturingRow = row;
        row.IsCapturing = true;
        OnPropertyChanged(nameof(IsCapturingHotkey));
        HotkeyStatus = $"Press a key or combo for '{row.DisplayName}' (Esc to cancel)…";
    }

    /// <summary>Remove a row's binding (unregister + persist). Called by the
    /// row's Clear button.</summary>
    internal void ClearHotkey(TeleportHotkeyRow row)
    {
        if (ReferenceEquals(_capturingRow, row)) CancelCapture();
        if (ReadSavedHotkeys() && GlobalHotkeysEnabled) RegisterAllHotkeys();
        if (_hotkeyRegs.Remove(row.ActionId, out IGlobalHotkeyRegistration? reg))
        {
            try { reg.Dispose(); } catch { /* best-effort */ }
        }
        _bindings.Remove(row.ActionId);
        row.Label = string.Empty;
        row.Conflicted = false;
        string note = SaveHotkeys(row.ActionId);
        if (GlobalHotkeysEnabled) UpdateHotkeyStatus(Array.Empty<string>());
        else HotkeyStatus = $"Cleared {row.DisplayName}." + note;
    }

    private void CancelCapture()
    {
        if (_capturingRow is not null) _capturingRow.IsCapturing = false;
        _capturingRow = null;
        OnPropertyChanged(nameof(IsCapturingHotkey));
    }

    /// <summary>
    /// Handle a key press captured while a row is in capture mode. Returns true
    /// when the press was consumed (bound, cancelled, or a rejected combo),
    /// false when not capturing (let the event pass through). A modifier-only
    /// press keeps capturing (returns true, no bind) so "hold Ctrl then press F7"
    /// works.
    /// </summary>
    public bool ApplyCapturedKey(Key key, KeyModifiers mods)
    {
        if (_capturingRow is not { } row) return false;
        if (key == Key.Escape) { CancelCapture(); HotkeyStatus = "Rebind cancelled."; return true; }

        // Modifier-only press → keep listening (don't end capture).
        if (!HotkeyKeyMap.TryConvert(key, mods, out uint winMods, out uint vk, out string label))
            return true;

        // A bare (modifier-less) TYPING key would be claimed OS-wide and stop the
        // user typing that character anywhere — keep listening for a safer combo.
        // Bare F-keys / navigation keys are exempt (games rarely use them and they
        // don't block typing).
        if (winMods == 0 && RequiresModifier(vk))
        {
            HotkeyStatus = $"'{label}' needs a modifier (Ctrl/Alt/Shift) — or use an F-key. Still listening…";
            return true;
        }

        BindCaptured(row, new TeleportHotkeyBinding(winMods, vk), label);
        return true;
    }

    // End the capture with a combo for its row.
    private void BindCaptured(TeleportHotkeyRow row, TeleportHotkeyBinding binding, string label)
    {
        CancelCapture();
        if (ReadSavedHotkeys() && GlobalHotkeysEnabled) RegisterAllHotkeys();

        // Re-binding to the combo this action ALREADY holds is a no-op — skip
        // re-registration (RegisterHotKey would reject our own still-live
        // registration as a duplicate and falsely cry "conflict"). A combo that
        // could not be claimed is not live, and is tried again.
        bool live = !GlobalHotkeysEnabled || HotkeyService is null || _hotkeyRegs.ContainsKey(row.ActionId);
        if (live && _bindings.TryGetValue(row.ActionId, out TeleportHotkeyBinding cur) && cur == binding)
        {
            row.Label = label;
            HotkeyStatus = $"{row.DisplayName} is already {label}."
                + (HotkeyFileNote().Length > 0 ? SaveHotkeys(row.ActionId) : string.Empty);
            return;
        }

        // If hotkeys are live, claim the combo NOW so a conflict is caught
        // immediately.
        if (GlobalHotkeysEnabled && HotkeyService is not null && !TryRegister(row.ActionId, binding))
        {
            // The attempted combo is taken (another app, or another teleport
            // action). The OLD binding is untouched, so leave the row showing it,
            // flagged only if it is not live either.
            row.Conflicted = row.HasBinding && !_hotkeyRegs.ContainsKey(row.ActionId);
            HotkeyStatus = $"'{label}' is already in use (another app, or another teleport action) — pick a different combo." + HotkeyFileNote();
            return;
        }

        _bindings[row.ActionId] = binding;
        row.Label = label;
        row.Conflicted = false;
        string note = SaveHotkeys(row.ActionId);
        HotkeyStatus = (GlobalHotkeysEnabled
            ? $"Bound {row.DisplayName} → {label}."
            : $"Bound {row.DisplayName} → {label} (enable hotkeys to activate).") + note;
    }

    // True for a "typing" virtual-key whose modifier-less global registration
    // would swallow that character system-wide (letters, digits, numpad digits /
    // operators, space, the -/= OEM keys). F-keys and navigation keys are safe bare.
    private static bool RequiresModifier(uint vk) =>
        (vk >= 0x30 && vk <= 0x39) ||   // 0-9
        (vk >= 0x41 && vk <= 0x5A) ||   // A-Z
        (vk >= 0x60 && vk <= 0x69) ||   // Num0-9
        (vk >= 0x6A && vk <= 0x6F) ||   // Num * + - . /
        vk == 0x20 || vk == 0xBB || vk == 0xBD;   // Space, =, -

    /// <summary>Cancel any in-progress hotkey capture. The view calls this on
    /// window-deactivate / click-away so an armed capture can't hijack an
    /// unrelated keystroke (e.g. a movement key pressed after alt-tabbing to the
    /// game).</summary>
    public void CancelActiveCapture()
    {
        if (_capturingRow is null) return;
        CancelCapture();
        HotkeyStatus = "Rebind cancelled.";
    }

    // Dispatch a fired hotkey to its teleport action (already on the UI thread).
    // Each action self-guards on connection / target via RunActionAsync.
    private void OnHotkeyPressed(string actionId, TeleportHotkeyBinding pressed, TeleportHotkeyRow? capturing)
    {
        // Windows gives a claimed combo to its registration and no key press to the
        // window, so a capture gets to see it here.
        if (capturing is not null)
        {
            if (ReferenceEquals(capturing, _capturingRow)) BindCaptured(capturing, pressed, pressed.Label);
            return;
        }
        switch (actionId)
        {
            case "save0":   _ = SaveMarkerAsync(0);      break;
            case "save1":   _ = SaveMarkerAsync(1);      break;
            case "save2":   _ = SaveMarkerAsync(2);      break;
            case "recall0": _ = RecallMarkerAsync(0);    break;
            case "recall1": _ = RecallMarkerAsync(1);    break;
            case "recall2": _ = RecallMarkerAsync(2);    break;
            case "undo":    _ = RecallLastAsync();       break;
            case "forward": _ = TeleportForwardAsync();  break;
            case "back":    _ = TeleportBackwardAsync(); break;
        }
    }
}

/// <summary>One auto-detect candidate row (immutable display strings + a Use
/// button that delegates back to the parent <see cref="TeleportViewModel"/>).</summary>
public sealed partial class PlayerCandidateRowViewModel : ObservableObject
{
    private readonly TeleportViewModel _parent;

    public PlayerCandidateRowViewModel(PlayerCandidate candidate, TeleportViewModel parent)
    {
        _parent          = parent;
        TransformAddress = candidate.TransformAddress;
        Score            = candidate.Score.ToString(CultureInfo.InvariantCulture);
        Name             = string.IsNullOrEmpty(candidate.Name) ? "<no name>" : candidate.Name;
        ClassName        = candidate.ClassName ?? string.Empty;
        Confidence       = candidate.Confidence switch
        {
            PlayerConfidence.High   => "High",
            PlayerConfidence.Medium => "Medium",
            _                       => "Low",
        };
        // Movement runs report displacement; static runs report camera distance.
        Distance = candidate.MovedDistance is { } moved
            ? "moved " + moved.ToString("0.0", CultureInfo.InvariantCulture) + " m"
            : candidate.DistanceToCamera is { } d
                ? d.ToString("0.0", CultureInfo.InvariantCulture) + " m"
                : "—";
        Sources = string.Join(" + ", candidate.Sources);
    }

    public string TransformAddress { get; }
    public string Score            { get; }
    public string Name             { get; }
    public string ClassName        { get; }
    public string Confidence       { get; }
    public string Distance         { get; }
    public string Sources          { get; }

    [RelayCommand] private Task Use() => _parent.UseCandidateAsync(this);
}

/// <summary>One marker slot row: display + Save / Recall / Clear buttons that
/// delegate back to the parent <see cref="TeleportViewModel"/>.</summary>
public sealed partial class TeleportMarkerRowViewModel : ObservableObject
{
    private readonly TeleportViewModel _parent;

    public TeleportMarkerRowViewModel(int slot, TeleportViewModel parent)
    {
        Slot      = slot;
        _parent   = parent;
        SlotLabel = $"Slot {slot + 1}";
    }

    public int    Slot      { get; }
    public string SlotLabel { get; }

    [ObservableProperty] private string _display = "empty";
    [ObservableProperty] private bool   _hasMarker;

    [RelayCommand] private Task Save()   => _parent.SaveMarkerAsync(Slot);
    [RelayCommand] private Task Recall() => _parent.RecallMarkerAsync(Slot);
    [RelayCommand] private void Clear()  => _parent.ClearMarker(Slot);

    public void Update(TeleportMarker m)
    {
        HasMarker = m.Valid;
        Display   = m.Valid ? TeleportCoordinateParser.Format(m.X, m.Y, m.Z) : "empty";
    }
}

/// <summary>One rebindable teleport-hotkey row: the action name, its current
/// combo, and capture/conflict state. Set / Clear delegate back to the parent
/// <see cref="TeleportViewModel"/> (same pattern as the marker rows).</summary>
public sealed partial class TeleportHotkeyRow : ObservableObject
{
    private readonly TeleportViewModel _parent;

    public TeleportHotkeyRow(TeleportViewModel parent, string actionId, string displayName, string hint)
    {
        _parent     = parent;
        ActionId    = actionId;
        DisplayName = displayName;
        Hint        = hint;
    }

    public string ActionId    { get; }
    public string DisplayName { get; }
    public string Hint        { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel), nameof(HasBinding))]
    private string _label = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel), nameof(CaptureButtonText))]
    private bool _isCapturing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    private bool _conflicted;

    public bool HasBinding => !string.IsNullOrEmpty(Label);

    /// <summary>What the combo cell shows: the prompt while capturing, the combo
    /// (with a ⚠ when it couldn't be claimed), or an em dash when unbound.</summary>
    public string DisplayLabel =>
        IsCapturing ? "Press keys…"
        : HasBinding ? (Conflicted ? $"{Label} ⚠" : Label)
        : "—";

    /// <summary>Capture-button text — flips to "Cancel" mid-capture.</summary>
    public string CaptureButtonText => IsCapturing ? "Cancel" : "Set";

    [RelayCommand] private void BeginCapture() => _parent.BeginCaptureHotkey(this);
    [RelayCommand] private void Clear()        => _parent.ClearHotkey(this);
}
