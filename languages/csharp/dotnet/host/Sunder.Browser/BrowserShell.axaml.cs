using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Sunder.Browser;

public partial class BrowserShell : UserControl
{
    public BrowserShell() => AvaloniaXamlLoader.Load(this);
}
