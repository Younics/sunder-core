using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;

namespace Sunder.App.Views;

public partial class CompanionDrawer : UserControl
{
    public CompanionDrawer()
    {
        AvaloniaXamlLoader.Load(this);
        SizeChanged += (_, args) => Resize(args.NewSize);
    }

    internal void FocusMenu(bool sheet)
    {
        if (sheet) this.FindControl<ContentControl>("Devices")!.GetVisualChildren()
            .OfType<DevicePicker>().SingleOrDefault()?.FindControl<Button>("CloseButton")?.Focus();
        else this.FindControl<Button>("CloseMenu")!.Focus();
    }

    private void Resize(Size size)
    {
        var low = size.Height <= 485;
        var grid = this.FindControl<Grid>("Layout")!;
        grid.Classes.Set("short", size.Height <= 708);
        grid.Classes.Set("low", low);
        this.FindControl<UniformGrid>("SystemButtons")!.Columns = low ? 3 : 1;
        var identity = this.FindControl<Grid>("Identity")!;
        identity.ColumnDefinitions[0].Width = low ? new GridLength(42) : GridLength.Star;
        identity.ColumnDefinitions[1].Width = low ? GridLength.Star : new GridLength(0);
        var device = this.FindControl<Button>("DeviceButton")!;
        Grid.SetRow(device, low ? 0 : 1);
        Grid.SetColumn(device, low ? 1 : 0);
        this.FindControl<Border>("Sheet")!.Margin = new Thickness(8, 12, 8, low ? 66 : size.Height <= 708 ? 72 : 78);
    }
}
