// GamePickerWindow.axaml.cs — code-behind for the "Choose a game" dialog.
//
// Returns the chosen PipeTarget (or null on cancel) via Window.Close(result).
// Caller awaits ShowDialog<PipeTarget?>(owner).

using System.Collections;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;

namespace UnityDumpUI.Views;

public partial class GamePickerWindow : Window
{
    public GamePickerWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DialogWindowGeometry.Attach(this);
        // AOT-safe DataGrid sort — see DataGridSortComparers.cs.
        Loaded += (_, _) =>
            this.FindControl<DataGrid>("GamesGrid")?.WireSortComparers(SortComparers);
    }

    public GamePickerWindow(GamePickerViewModel vm) : this()
    {
        DataContext = vm;
    }

    private static readonly IReadOnlyDictionary<string, IComparer> SortComparers =
        new Dictionary<string, IComparer>
        {
            ["Pid"]   = DataGridSortComparers.Number <GamePickerRow>(r => r.Pid),
            ["Game"]  = DataGridSortComparers.Ordinal<GamePickerRow>(r => r.Game),
            ["Title"] = DataGridSortComparers.Ordinal<GamePickerRow>(r => r.Title),
        };

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(null);

    private void OnAcceptClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GamePickerViewModel { Selected: { } row }) Close(row.Target);
    }

    private void OnGameRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataGridHit.Row<GamePickerRow>(e.Source) is { } row) Close(row.Target);
    }
}
