using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class CompanionFieldEditor : UserControl
{
    public CompanionFieldEditor()
    {
        AvaloniaXamlLoader.Load(this);
        var page = this.FindControl<ScrollViewer>("Page")!;
        CompanionFieldPage? current = null;
        DataContextChanged += (_, _) =>
        {
            if (current is not null) current.PropertyChanged -= Changed;
            current = DataContext as CompanionFieldPage;
            if (current is not null) current.PropertyChanged += Changed;
            page.Offset = default;
        };
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(CompanionFieldPage.Editor)) page.Offset = default;
        }
    }
}
