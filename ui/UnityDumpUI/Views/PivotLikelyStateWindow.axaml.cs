// PivotLikelyStateWindow.axaml.cs — Class Pivot dialog code-behind.
using System.Collections;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;

namespace UnityDumpUI.Views;

public partial class PivotLikelyStateWindow : Window
{
    public PivotLikelyStateWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DialogWindowGeometry.Attach(this);
    }

    public PivotLikelyStateWindow(MainWindowViewModel vm) : this()
    {
        DataContext = vm;
        // Wire AOT-safe sort comparers once the grid materializes its columns
        // (the tab's WireSortComparersForAllGrids no longer reaches this grid —
        // it lives in the dialog now).
        Loaded += (_, _) =>
            this.FindControl<DataGrid>("PivotInterestGrid")?.WireSortComparers(SortComparers);
    }

    private static readonly IReadOnlyDictionary<string, IComparer> SortComparers =
        new Dictionary<string, IComparer>
        {
            ["ClassFqn"]      = DataGridSortComparers.Ordinal<ClassInterestRow>(r => r.ClassFqn),
            ["Assembly"]      = DataGridSortComparers.Ordinal<ClassInterestRow>(r => r.Assembly),
            ["InterestScore"] = DataGridSortComparers.Double <ClassInterestRow>(r => r.InterestScore),
            ["BestKeyScore"]  = DataGridSortComparers.Double <ClassInterestRow>(r => r.BestKeyScore),
            ["MaxVolatility"] = DataGridSortComparers.Double <ClassInterestRow>(r => r.MaxVolatility),
            ["KeyDisplay"]    = DataGridSortComparers.Ordinal<ClassInterestRow>(r => r.KeyDisplay),
            ["ValuesDisplay"] = DataGridSortComparers.Ordinal<ClassInterestRow>(r => r.ValuesDisplay),
        };

    private void OnPivotInterestDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (DataGridHit.Row<ClassInterestRow>(e.Source) is not { } row) return;
        vm.ClassPivot.UseInterestRow(row);
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();
}
