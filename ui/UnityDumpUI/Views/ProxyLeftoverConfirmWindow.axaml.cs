// ProxyLeftoverConfirmWindow.axaml.cs — lists exactly what a leftover removal
// will touch. ShowDialog<bool> is true only for the explicit yes; Esc and the
// title-bar X are a no.

using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using UnityDumpUI.Models;

namespace UnityDumpUI.Views;

public partial class ProxyLeftoverConfirmWindow : Window
{
    public ProxyLeftoverConfirmWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DialogWindowGeometry.Attach(this);
    }

    public ProxyLeftoverConfirmWindow(IReadOnlyList<ProxyLeftoverRow> rows) : this()
    {
        this.FindControl<ItemsControl>("RowsList")!.ItemsSource = rows;
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(false);
    private void OnAcceptClicked(object? sender, RoutedEventArgs e) => Close(true);
}
