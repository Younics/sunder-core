using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Sunder.App.Views;

public partial class DevicePicker : UserControl
{
    public DevicePicker() => AvaloniaXamlLoader.Load(this);

    internal void SetLocalContent(Control? content) => this.FindControl<ContentControl>("LocalContent")!.Content = content;
}
