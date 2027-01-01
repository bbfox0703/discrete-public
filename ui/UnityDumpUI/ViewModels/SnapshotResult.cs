// SnapshotResult.cs — ties what a tab shows to the snapshots it was computed from.

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityDumpUI.ViewModels;

/// <summary>One result on screen, emptied as soon as one of its snapshots leaves the list of
/// <see cref="SnapshotViewModel"/>: dropped, pruned, or saved in a DB that was closed. A snapshot
/// that was unloaded from memory is still in the list. UI thread.</summary>
internal sealed class SnapshotResult
{
    private readonly Action<string?> _clear;
    private IReadOnlyList<SnapshotEnvelope> _of = [];

    /// <param name="owner">Has the list of snapshots.</param>
    /// <param name="clear">Empties the screen. It gets <see cref="Status"/>, to leave a status
    /// line alone that says something else by then.</param>
    public SnapshotResult(SnapshotViewModel owner, Action<string?> clear)
    {
        _clear = clear;
        owner.Snapshots.CollectionChanged += (_, _) =>
        {
            if (_of.All(owner.Snapshots.Contains)) return;
            _of = [];
            string? status = Status;
            Status = null;
            _clear(status);
        };
    }

    /// <summary>The status text that describes the result.</summary>
    public string? Status { get; set; }

    /// <summary>To be called right before the result of a query replaces the one on screen.</summary>
    /// <exception cref="InvalidOperationException">One of the snapshots went while the query
    /// ran, so its result must not be shown.</exception>
    public void ShowOf(SnapshotLease lease)
    {
        lease.ThrowIfGone();
        _of = lease.Held;
        Status = null;
    }
}
