// FieldAcrossInstancesWindow.axaml.cs — modal dialog code-behind.
//
// Wires the VM clipboard delegate to Avalonia's clipboard, kicks off the
// initial RPC on Opened, and installs the per-column CustomSortComparer
// needed for AOT-safe DataGrid sort (see DataGridSortComparers.cs for the
// three-layer trap defeated by this pattern).

using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using UnityDumpUI.Core.Services;
using UnityDumpUI.ViewModels;

namespace UnityDumpUI.Views;

public partial class FieldAcrossInstancesWindow : Window
{
    private FieldAcrossInstancesViewModel? _vm;

    /// <summary>
    /// Set when the user double-clicks (or picks "Inspect this instance") on a
    /// row before the dialog closes. The owner reads it after
    /// <c>ShowDialog</c> returns and hands off to the Inspector tab. Null when
    /// the dialog was just closed without an inspect request.
    /// </summary>
    public InspectInstanceRequest? InspectRequest { get; private set; }

    public FieldAcrossInstancesWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DialogWindowGeometry.Attach(this);
    }

    /// <param name="vm">The field to list.</param>
    /// <param name="fieldTypeLabel">What the header names as the field's type: the
    /// view model lists an enum by its underlying type.</param>
    public FieldAcrossInstancesWindow(FieldAcrossInstancesViewModel vm, string fieldTypeLabel) : this()
    {
        _vm = vm;
        DataContext = vm;
        if (this.FindControl<TextBlock>("FieldTypeText") is { } typeText) typeText.Text = fieldTypeLabel;
        vm.CopyToClipboardAsync = CopyToClipboardAsync;

        // Capture the inspect handoff and close so the owner (MainWindow) can
        // route it to the Inspector tab after ShowDialog returns. Raised by
        // both the double-tap handler and the context-menu command.
        vm.InspectInstanceRequested += (_, req) =>
        {
            InspectRequest = req;
            Close();
        };

        // Detach the VM from the shared BulkOperationGate AND stop the class-wide
        // freeze loop when the dialog closes — the gate's PropertyChanged otherwise
        // roots every opened modal VM, and the freeze loop would keep writing to
        // the game after the window is gone.
        Closed += (_, _) => _vm?.Cleanup();

        // Loaded fires after the DataGrid materializes its column collection,
        // which is the safe time to assign CustomSortComparer per column.
        Loaded += OnLoaded;
        Opened += async (_, _) =>
        {
            try { await vm.RefreshCommand.ExecuteAsync(null); }
            catch { /* surfaced via VM */ }
        };
    }

    /// <summary>
    /// Double-click a row → jump back to the instance in the Inspector. The
    /// row under the pointer, not the selected one: a double-click on a header
    /// or a scroll bar raises this too, and closing the window ends a freeze.
    /// </summary>
    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataGridHit.Row<FieldAcrossInstanceRow>(e.Source) is not { } row) return;
        _vm?.InspectInstanceCommand.Execute(row);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        var grid = this.FindControl<DataGrid>("RowsGrid");
        grid?.WireSortComparers(SortComparers);
    }

    /// <summary>
    /// AOT-safe sort wiring — keyed by each column's SortMemberPath. Hex
    /// columns use numeric compare (so 0x100000000 doesn't sort before
    /// 0x80000000); Value is a heterogeneous int / float / "true" /
    /// quoted-string column, so it uses a numeric-or-string comparer that
    /// sorts numbers by value (Int32/Single fields) and ahead of text
    /// (strings, bools).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IComparer> SortComparers =
        new Dictionary<string, IComparer>
        {
            ["Instance"]     = DataGridSortComparers.Hex<FieldAcrossInstanceRow>(r => r.Instance),
            ["FieldAddress"] = DataGridSortComparers.Hex<FieldAcrossInstanceRow>(r => r.FieldAddress),
            ["Value"]        = DataGridSortComparers.NumericOrString<FieldAcrossInstanceRow>(r => r.Value),
        };

    private Task<bool> CopyToClipboardAsync(string text) =>
        ClipboardWriter.TrySetTextAsync(Clipboard, text, _copyToast ??= new Services.CopyToast(this));

    private Services.CopyToast? _copyToast;

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();
}
