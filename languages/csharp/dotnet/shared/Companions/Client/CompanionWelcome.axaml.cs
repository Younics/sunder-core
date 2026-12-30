using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;

namespace Sunder.App.Views;

public partial class CompanionWelcome : UserControl
{
    public CompanionWelcome()
    {
        AvaloniaXamlLoader.Load(this);
        var actions = this.FindControl<StackPanel>("Browse")!;
        SizeChanged += (_, e) => actions.Orientation = e.NewSize.Width < 400 ? Orientation.Vertical : Orientation.Horizontal;
    }
}
