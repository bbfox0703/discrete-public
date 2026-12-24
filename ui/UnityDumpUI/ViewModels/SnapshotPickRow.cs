// SnapshotPickRow.cs — what the snapshot pickers of the multi-snapshot tabs share.

using CommunityToolkit.Mvvm.ComponentModel;

namespace UnityDumpUI.ViewModels;

/// <summary>One snapshot in a picker grid, with its Include tick. A snapshot of
/// another game starts unticked and is unticked when it becomes one: a query over
/// two games finds next to nothing. The user can still tick it.</summary>
public abstract partial class SnapshotPickRow : ObservableObject
{
    private readonly SnapshotEnvelope _snapshot = null!;
    private bool _includeWhenCurrent;

    public required SnapshotEnvelope Snapshot
    {
        get => _snapshot;
        init
        {
            _snapshot = value;
            _includeWhenCurrent = true;
            Include = !value.IsStale;
            value.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SnapshotEnvelope.IsStale)) OnStaleChanged();
            };
        }
    }

    [ObservableProperty] private int  _index;
    [ObservableProperty] private bool _include;

    /// <summary>UI label for the snapshot — mirrors
    /// <see cref="SnapshotEnvelope.DisplayName"/> but adds the index so
    /// the user sees the capture order at a glance.</summary>
    public string DisplayLabel => $"[{Index}] {Snapshot.DisplayName}";

    private void OnStaleChanged()
    {
        if (Snapshot.IsStale)
        {
            _includeWhenCurrent = Include;
            Include = false;
        }
        else if (_includeWhenCurrent)
        {
            Include = true;
        }
        OnPropertyChanged(nameof(DisplayLabel));
    }
}
