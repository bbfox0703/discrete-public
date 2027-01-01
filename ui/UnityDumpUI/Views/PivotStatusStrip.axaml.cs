// PivotStatusStrip.axaml.cs — the busy / error / status lines of the Class Pivot dialogs.
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace UnityDumpUI.Views;

public partial class PivotStatusStrip : UserControl
{
    public PivotStatusStrip() => AvaloniaXamlLoader.Load(this);
}
