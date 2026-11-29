// CePushWarningBar.axaml.cs — the strip for a push held by CePushGuard.

using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace UnityDumpUI.Views;

public partial class CePushWarningBar : UserControl
{
    public CePushWarningBar() => AvaloniaXamlLoader.Load(this);
}
