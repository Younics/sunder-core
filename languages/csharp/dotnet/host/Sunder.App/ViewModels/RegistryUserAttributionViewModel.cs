using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.App.Services;
using Sunder.Registry.Contracts;

namespace Sunder.App.ViewModels;

public sealed partial class RegistryUserAttributionViewModel(RegistryUserAttribution attribution, bool isCreator = false) : ViewModelBase, IDisposable
{
    private readonly OwnedTaskObserver _tasks = new(nameof(RegistryUserAttributionViewModel));
    [ObservableProperty] private IImage? _avatar;
    public string Role { get; } = isCreator ? "Creator" : attribution.IsOwner ? "Owner" : "Maintainer";

    public string DisplayName { get; } = !string.IsNullOrWhiteSpace(attribution.Username) ? $"@{attribution.Username}"
        : string.IsNullOrWhiteSpace(attribution.DisplayName) ? "Registry user" : attribution.DisplayName.Trim();

    public string? AvatarUrl { get; } = attribution.AvatarUrl;
    public string Initial => StringInfo.GetNextTextElement(DisplayName.TrimStart('@')).ToUpperInvariant();

    internal static IEnumerable<RegistryUserAttributionViewModel> People(
        RegistryUserAttribution? creator, IEnumerable<RegistryUserAttribution> maintainers, Uri? origin, RemoteImageService? images)
    {
        if (creator is not null) yield return Create(creator, true);
        foreach (var maintainer in maintainers)
        {
            if (creator == maintainer || (creator?.Username is { Length: > 0 } username
                && string.Equals(maintainer.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            yield return Create(maintainer, false);
        }
        RegistryUserAttributionViewModel Create(RegistryUserAttribution user, bool isCreator)
        {
            var row = new RegistryUserAttributionViewModel(user, isCreator);
            if (images is not null && origin is not null && Uri.TryCreate(user.AvatarUrl, UriKind.Absolute, out var uri))
                row._tasks.Run(token => row.LoadAvatarAsync(images, origin, uri, token), "loading Registry attribution avatar");
            return row;
        }
    }

    private async Task LoadAvatarAsync(RemoteImageService images, Uri origin, Uri uri, CancellationToken token)
    {
        var result = await images.LoadAvatarAsync(origin, uri, token).ConfigureAwait(false);
        await AvaloniaUiDispatcher.Instance.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested) PackageIconImageViewModelLoader.DisposeImage(result.Image);
            else Avatar = result.Image;
        });
    }

    public void Dispose()
    {
        _tasks.Dispose();
        PackageIconImageViewModelLoader.DisposeImage(Avatar);
        Avatar = null;
    }
}
