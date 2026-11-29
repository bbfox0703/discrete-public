// DataGridHit.cs - what a pointer event on a DataGrid landed on.

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace UnityDumpUI.Views;

internal static class DataGridHit
{
    /// <summary>The item of the row under the event's source. Null on a header, a scroll bar
    /// or the empty area, where the grid's selection may still be some other row.</summary>
    public static T? Row<T>(object? source) where T : class
        => (source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as T;
}
