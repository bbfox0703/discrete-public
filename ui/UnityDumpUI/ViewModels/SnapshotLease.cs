// SnapshotLease.cs — keeps snapshots in memory for the length of one query.
//
// Diff, the group searches, SPC and Class Pivot share the same envelopes and can
// run at the same time from different tabs, so none of them can tell on its own
// what to unload when it ends. A lease counts the users of an envelope: the last
// one to finish drops what was loaded for a query, and nothing is dropped under a
// query that still reads it.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace UnityDumpUI.ViewModels;

/// <summary>Hold on a set of envelopes, taken with
/// <see cref="SnapshotViewModel.LeaseEnvelopes"/>. UI thread; the engines that run
/// off it read envelopes that a lease keeps loaded.</summary>
public sealed class SnapshotLease : IDisposable
{
    private readonly SnapshotViewModel      _owner;
    private readonly List<SnapshotEnvelope> _held = new();
    private bool _released;

    internal IReadOnlyList<SnapshotEnvelope> Held => _held;

    internal SnapshotLease(SnapshotViewModel owner, IEnumerable<SnapshotEnvelope> envelopes)
    {
        _owner = owner;
        var seen = new HashSet<SnapshotEnvelope>();
        foreach (SnapshotEnvelope env in envelopes)
        {
            if (!seen.Add(env)) continue;
            env.LeaseCount++;
            _held.Add(env);
        }
    }

    /// <summary>Load every held envelope, and build its field index when
    /// <paramref name="withIndex"/> is set. What this adds is dropped again with the
    /// last lease, unless <paramref name="keep"/> says the caller wants it to stay
    /// (the active A/B pair).</summary>
    /// <exception cref="InvalidOperationException">The snapshot can no longer be
    /// read: its DB was closed. A query over it would find nothing and look like an
    /// answer.</exception>
    public async Task HydrateAsync(bool withIndex = false, bool keep = false)
    {
        foreach (SnapshotEnvelope env in _held)
        {
            if (!env.ClassesLoaded)
            {
                // Its row id means nothing once the DB it came from is closed.
                if (env.PersistedId is null || !_owner.Snapshots.Contains(env)) throw NoLongerThere(env);
                env.UnloadOnRelease = true;
                await _owner.EnsureLoadedAsync(env).ConfigureAwait(true);
                // The game can change while it loads: then nobody asks about this one.
                if (!env.ClassesLoaded || !_owner.Snapshots.Contains(env)) throw NoLongerThere(env);
            }
            if (withIndex && !env.FieldIndexBuilt)
            {
                env.ReleaseIndexOnRelease = true;
                await env.EnsureFieldIndexAsync().ConfigureAwait(true);
                if (!env.FieldIndexBuilt) throw NoLongerThere(env);
            }
            if (keep)
            {
                env.UnloadOnRelease       = false;
                env.ReleaseIndexOnRelease = false;
            }
        }
    }

    /// <summary>What a query found in a snapshot that went while it ran is of no use.</summary>
    /// <exception cref="InvalidOperationException">A held snapshot is not in the list any more.</exception>
    internal void ThrowIfGone()
    {
        foreach (SnapshotEnvelope env in _held)
            if (!_owner.Snapshots.Contains(env)) throw NoLongerThere(env);
    }

    private static InvalidOperationException NoLongerThere(SnapshotEnvelope env)
        => new($"Snapshot {env.ShortLabel} is no longer available: it was deleted, or its database was closed.");

    /// <summary>End the hold. Returns how many envelopes were unloaded, which is
    /// fewer than were loaded when another query still reads some.</summary>
    public int Release()
    {
        if (_released) return 0;
        _released = true;
        int unloaded = 0;
        bool changed = false;
        foreach (SnapshotEnvelope env in _held)
        {
            if (--env.LeaseCount > 0) continue;
            bool unload = env.UnloadOnRelease, dropIndex = env.ReleaseIndexOnRelease;
            env.UnloadOnRelease       = false;
            env.ReleaseIndexOnRelease = false;
            if (unload && env.ClassesLoaded && env.PersistedId is not null)
            {
                env.Unload();
                unloaded++;
                changed = true;
            }
            else if (dropIndex && env.FieldIndexBuilt)
            {
                env.ReleaseFieldIndex();
                changed = true;
            }
        }
        if (changed) _owner.NotifySnapshotMemoryChanged();
        return unloaded;
    }

    public void Dispose() => Release();
}
