using CommunityToolkit.Mvvm.ComponentModel;
using UnityDumpUI.Core.Platform;

namespace UnityDumpUI.Models;

/// <summary>
/// One leftover folder in the Proxy Deploy window. Kept apart from
/// <see cref="ProxyGameRow"/>: "Update all deployed" acts on every game row that
/// has a proxy, and would write a fresh one into the uninstalled game's folder.
/// </summary>
public sealed partial class ProxyLeftoverRow : ObservableObject
{
    public ProxyLeftoverRow(ProxyLeftover item) => Item = item;

    public ProxyLeftover Item { get; }

    /// <summary>Opt-in per row; nothing is ticked by the scan.</summary>
    [ObservableProperty] private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    private bool _isRemoved;

    /// <summary>Outcome of the last removal, or null.</summary>
    [ObservableProperty] private string? _resultText;

    public bool    CanSelect => Item.BlockedReason is null && !IsRemoved;
    public string  Folder    => Item.Folder;
    public string  FilesText => string.Join(", ", Item.FileNames) +
                                (Item.FileVersion is { Length: > 0 } v ? $"  ({v})" : string.Empty);
    public string  PlanText  => Item.BlockedReason is { } why ? $"Cannot be removed: {why}"
                              : Item.RemovesFolder            ? "The empty folder is removed too."
                              :                                 Item.Note ?? "The folder stays.";
}
