using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Sunder.App.ViewModels;

namespace Sunder.App.Views;

public partial class CompanionHome : UserControl
{
    public CompanionHome() => AvaloniaXamlLoader.Load(this);

    internal void ScrollToTop() => this.FindControl<ScrollViewer>("Page")!.Offset = default;

    private async void ChoosePhoto(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RemoteHostsViewModel model || TopLevel.GetTopLevel(this) is not { } root) return;
        await model.ChoosePhotoAsync(async () =>
        {
            var files = await root.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose profile photo",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Profile photo")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg"], MimeTypes = ["image/png", "image/jpeg"],
                }],
            });
            if (files.Count == 0) return null;
            using var file = files[0];
            await using var input = await file.OpenReadAsync();
            const int limit = 8 * 1024 * 1024;
            using var output = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (await input.ReadAsync(buffer) is > 0 and var count)
            {
                if (output.Length + count > limit) throw new InvalidDataException();
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        });
    }
}
