// TeleportController.cs — Task 4 (Teleport wave 1). Stateful action layer: owns
// a marker store + a resolved-target Transform and turns UI intents (save /
// recall / undo / coords / directional) into TeleportService calls. Every jump
// (recall / coords / directional) first auto-saves the current pose into the
// one-way "last" slot so a bad teleport is undoable; RecallLast does NOT
// re-save, so repeated undo always returns to the same pre-jump spot.
//
// The resolved Transform pointer is cached (Unity has no stable re-resolution
// chain — the user-picked target IS the anchor). If the target moves in memory
// or despawns, re-run SetTargetAsync to re-resolve. A target belongs to the
// connection it was resolved over. The TeleportViewModel (Task 6) is a thin
// Avalonia wrapper over this controller.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

/// <summary>
/// Coordinates a <see cref="TeleportMarkerStore"/> and a resolved-target
/// Transform against a <see cref="TeleportService"/>. All action methods return
/// null on success or a human-readable error string.
/// </summary>
public sealed class TeleportController
{
    private readonly TeleportService _service;
    private readonly TeleportMarkerStore _markers = new();
    private string? _resolvedTransform;
    private int _targetConnection;
    private MovementDriver _driver = MovementDriver.Transform;

    // Null once the connection changed: the address means nothing in another process.
    private string? CurrentTransform =>
        _targetConnection == _service.ConnectionId ? _resolvedTransform : null;

    public TeleportController(TeleportService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public TeleportMarkerStore Markers => _markers;

    public bool HasTarget => !string.IsNullOrEmpty(CurrentTransform);

    /// <summary>The resolved movement driver of the current target (Transform /
    /// CharacterController). Drives which write path teleports take + the UI note.</summary>
    public MovementDriver Driver => _driver;

    /// <summary>Human-readable outcome of the last driver detection (how/where a
    /// CharacterController was found, or why the plain Transform path was used).
    /// Null until the first SetTarget with detection.</summary>
    public string? LastDriverNote { get; private set; }

    /// <summary>
    /// Resolve + cache the picked target's Transform, then detect its movement
    /// driver (a CharacterController re-targets to its own transform + brackets
    /// writes with disable/enable). Returns null on success, or an error string
    /// (target cleared on failure).
    /// </summary>
    public async Task<string?> SetTargetAsync(
        string targetAddress, bool targetIsGameObject, CancellationToken ct = default,
        bool detectDriver = true)
    {
        int connection = _service.ConnectionId;
        (string? transform, string? error) = await _service
            .ResolveTransformAsync(targetAddress, targetIsGameObject, ct).ConfigureAwait(false);
        if (transform is null)
        {
            ClearTarget();
            return error;
        }

        if (!detectDriver)
        {
            SetResolved(transform, connection, MovementDriver.Transform, note: null);
            return error;
        }

        (MovementDriver driver, string effective, string? note) = await _service
            .DetectMovementDriverAsync(transform, ct).ConfigureAwait(false);
        SetResolved(effective, connection, driver, note);
        return error;
    }

    private void SetResolved(string transform, int connection, MovementDriver driver, string? note)
    {
        // The undo pose belongs to the object that jumped; on another one it is a jump of its own.
        if (!string.Equals(transform, CurrentTransform, StringComparison.OrdinalIgnoreCase)) _markers.ClearLast();
        _resolvedTransform = transform;
        _targetConnection = connection;
        _driver = driver;
        LastDriverNote = note;
    }

    /// <summary>Forget the target and the undo pose that goes with it. The marker slots
    /// are coordinates and stay.</summary>
    public void ClearTarget()
    {
        _markers.ClearLast();
        _resolvedTransform = null;
        _driver = MovementDriver.Transform;
        LastDriverNote = null;
    }

    /// <summary>Read the live pose of the resolved target.</summary>
    public Task<TeleportPose> ReadPoseAsync(CancellationToken ct = default) =>
        CurrentTransform is not { } transform
            ? Task.FromResult(new TeleportPose { Ok = false, Error = "no target resolved" })
            : _service.ReadPoseAsync(transform, ct);

    /// <summary>Save the current pose into a marker slot.</summary>
    public async Task<string?> SaveMarkerAsync(int slot, CancellationToken ct = default)
    {
        if (CurrentTransform is not { } transform) return "no target resolved";
        TeleportPose pose = await _service.ReadPoseAsync(transform, ct).ConfigureAwait(false);
        if (!pose.Ok) return pose.Error ?? "read failed";
        _markers.Save(slot, TeleportMarker.From(pose));
        return null;
    }

    /// <summary>Recall a marker slot (auto-saves the pre-jump pose for undo).</summary>
    public async Task<string?> RecallMarkerAsync(int slot, CancellationToken ct = default)
    {
        if (CurrentTransform is not { } transform) return "no target resolved";
        TeleportMarker m = _markers.Get(slot);
        if (!m.Valid) return "marker slot is empty";
        await SaveLastAsync(transform, ct).ConfigureAwait(false);
        return await WriteMarkerAsync(transform, m, ct).ConfigureAwait(false);
    }

    /// <summary>One-way undo: return to the pre-jump pose. Never overwrites the
    /// "last" slot, so repeated undo lands on the same spot.</summary>
    public async Task<string?> RecallLastAsync(CancellationToken ct = default)
    {
        if (CurrentTransform is not { } transform) return "no target resolved";
        TeleportMarker m = _markers.Last;
        if (!m.Valid) return "nothing to undo";
        return await WriteMarkerAsync(transform, m, ct).ConfigureAwait(false);
    }

    /// <summary>Force-teleport to explicit world coordinates (auto-saves undo).</summary>
    public async Task<string?> TeleportToCoordsAsync(
        double x, double y, double z, (double x, double y, double z)? euler = null,
        CancellationToken ct = default)
    {
        if (CurrentTransform is not { } transform) return "no target resolved";
        await SaveLastAsync(transform, ct).ConfigureAwait(false);
        (bool ok, string? error) = await _service
            .WritePoseAsync(transform, x, y, z, euler, _driver, ct).ConfigureAwait(false);
        return ok ? null : error;
    }

    /// <summary>Teleport along the facing direction (auto-saves undo).</summary>
    public async Task<string?> TeleportDirectionalAsync(
        double distance, bool horizontal, CancellationToken ct = default)
    {
        if (CurrentTransform is not { } transform) return "no target resolved";
        await SaveLastAsync(transform, ct).ConfigureAwait(false);
        (bool ok, string? error) = await _service
            .TeleportDirectionalAsync(transform, distance, horizontal, _driver, ct).ConfigureAwait(false);
        return ok ? null : error;
    }

    public void ClearMarker(int slot) => _markers.Clear(slot);

    private async Task SaveLastAsync(string transform, CancellationToken ct)
    {
        TeleportPose pose = await _service.ReadPoseAsync(transform, ct).ConfigureAwait(false);
        // The target can be cleared while the pose is read.
        if (pose.Ok && transform == CurrentTransform) _markers.SetLast(TeleportMarker.From(pose));
    }

    private async Task<string?> WriteMarkerAsync(string transform, TeleportMarker m, CancellationToken ct)
    {
        (double x, double y, double z)? euler =
            m.HasRotation ? (m.EulerX, m.EulerY, m.EulerZ) : null;
        (bool ok, string? error) = await _service
            .WritePoseAsync(transform, m.X, m.Y, m.Z, euler, _driver, ct).ConfigureAwait(false);
        return ok ? null : error;
    }
}
