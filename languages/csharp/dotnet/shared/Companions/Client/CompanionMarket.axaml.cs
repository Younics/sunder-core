using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class CompanionMarket : UserControl
{
    public CompanionMarket() => AvaloniaXamlLoader.Load(this);

    private void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not CompanionMarketViewModel model || model.Busy) return;
        e.Handled = true;
        model.SearchCommand.Execute(null);
    }
}
