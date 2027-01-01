// UnsavedSnapshotsWindow.axaml.cs — asked when the program closes over unsaved snapshots.
// ShowDialog<bool> is true when the program may close. The save runs in here, so that its
// progress and its errors are seen; Esc and the title-bar X keep the program open.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using UnityDumpUI.ViewModels;

namespace UnityDumpUI.Views;

public partial class UnsavedSnapshotsWindow : Window
{
    private readonly SnapshotViewModel? _vm;
    private bool _saving;
    private IReadOnlyList<SnapshotEnvelope> _shown = Array.Empty<SnapshotEnvelope>();

    public UnsavedSnapshotsWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DialogWindowGeometry.Attach(this);
    }

    public UnsavedSnapshotsWindow(SnapshotViewModel vm) : this()
    {
        _vm = vm;
        DataContext = vm;
        ShowWhatIsLeft();
        vm.PropertyChanged += OnSnapshotsChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnSnapshotsChanged;
    }

    private void OnSnapshotsChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The save looks for new ones itself, at its end.
        if (e.PropertyName == nameof(SnapshotViewModel.IsCapturing) && !_saving) ShowNewOnes();
    }

    /// <summary>True when there is one that was not listed. A capture goes on while the
    /// question is open, and an answer covers what was listed.</summary>
    private bool ShowNewOnes()
    {
        if (!_vm!.GetUnsavedDirtySnapshots().Except(_shown).Any()) return false;
        ShowError("Another snapshot was captured meanwhile.");
        ShowWhatIsLeft();
        return true;
    }

    // A window asks the ones it owns first, so this holds back the main window too.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_saving)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(false);

    private void OnCloseClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && ShowNewOnes()) return;
        Close(true);
    }

    private async void OnSaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || _saving) return;
        SetSaving(true);
        string? problem;
        try { problem = await _vm.SaveAllUnsavedAsync().ConfigureAwait(true); }
        catch (Exception ex) { problem = $"{ex.GetType().Name}: {ex.Message}"; }
        SetSaving(false);
        if (problem is null)
        {
            Close(true);
            return;
        }
        ShowError(problem);
        ShowWhatIsLeft();
    }

    private void ShowError(string text)
    {
        var error = this.FindControl<TextBlock>("ErrorText")!;
        error.Text = text;
        error.IsVisible = true;
    }

    private void SetSaving(bool saving)
    {
        _saving = saving;
        this.FindControl<StackPanel>("SavingPanel")!.IsVisible = saving;
        if (saving) this.FindControl<TextBlock>("ErrorText")!.IsVisible = false;
        foreach (string name in new[] { "CancelButton", "DiscardButton", "SaveButton" })
            this.FindControl<Button>(name)!.IsEnabled = !saving;
    }

    private void ShowWhatIsLeft()
    {
        IReadOnlyList<SnapshotEnvelope> unsaved = _vm!.GetUnsavedDirtySnapshots();
        bool any = unsaved.Count > 0;
        _shown = unsaved;
        this.FindControl<ItemsControl>("RowsList")!.ItemsSource = unsaved;
        this.FindControl<TextBlock>("LeadText")!.IsVisible = any;
        this.FindControl<Button>("DiscardButton")!.IsVisible = any;
        this.FindControl<Button>("SaveButton")!.IsVisible = any;
        this.FindControl<Button>("CloseButton")!.IsVisible = !any;
    }
}
