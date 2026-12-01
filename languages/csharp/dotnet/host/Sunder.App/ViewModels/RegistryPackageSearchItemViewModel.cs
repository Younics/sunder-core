using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Registry.Contracts;

namespace Sunder.App.ViewModels;

public sealed partial class RegistryPackageSearchItemViewModel : PackageIconItemViewModel, IPackageOperationStateViewModel
{
    private readonly Func<RegistryPackageSearchItemViewModel, Task> _onSelectAsync;

    public RegistryPackageSearchItemViewModel(
        RegistryPackageSummary package,
        string? installedVersion,
        RegistryPackageUpdate? update,
        Func<RegistryPackageSearchItemViewModel, Task> onSelectAsync,
        bool loadIcon = true,
        Uri? registryOrigin = null,
        RemoteImageService? remoteImageService = null,
        bool deferIcon = false)
        : base(
            TryCreateIconUri(package.IconUrl, registryOrigin),
            loadIcon: loadIcon,
            iconTransport: PackageIconTransport.Registry,
            registryOrigin: registryOrigin,
            remoteImageService: remoteImageService, deferIcon: deferIcon)
    {
        PackageId = package.PackageId;
        Name = package.Name;
        Glyph = ToGlyph(package.Name);
        Summary = package.Summary;
        LatestVersion = package.LatestVersion;
        DeviceCompatibility = package.DeviceCompatibility;
        IsYanked = package.IsYanked;
        Stats = package.Stats;
        InstalledVersion = installedVersion;
        Update = update;
        _onSelectAsync = onSelectAsync;
    }

    public string PackageId { get; }

    public string Name { get; }

    public string Glyph { get; }

    public bool ShowOperationStatus => HasActiveOperation;

    public string? Summary { get; }

    public string? LatestVersion { get; }

    public bool IsYanked { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoCompatibleVersion), nameof(RowStatus))]
    private RegistryPackageDeviceCompatibility? _deviceCompatibility;

    public bool HasNoCompatibleVersion => DeviceCompatibility is { RecommendedVersion: null };

    [ObservableProperty]
    private RegistryPackageStats? _stats;

    public string LatestVersionText => LatestVersion ?? "No latest";

    public string InstalledVersionText => InstalledVersion is null ? "Not installed" : $"Installed {InstalledVersion}";

    public bool IsInstalled => InstalledVersion is not null;

    public string RowStatus
    {
        get
        {
            if (HasNoCompatibleVersion) return IsInstalled ? $"{InstalledVersionText} · No compatible version" : "No compatible version";
            if (IsInstalled) return InstalledVersionText;
            if (IsYanked) return "Withdrawn";
            return DeviceCompatibility?.RecommendedVersion is { } version ? $"{version} · Compatible" : $"{LatestVersionText} · Compatibility unknown";
        }
    }

    public bool HasUpdate => Update is not null;

    public string ActionText => HasUpdate ? $"Update {Update!.AvailableVersion}" : InstalledVersion is null ? "Install" : "Installed";

    [ObservableProperty]
    private string? _installedVersion;

    [ObservableProperty]
    private RegistryPackageUpdate? _update;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _hasActiveOperation;

    [ObservableProperty]
    private bool _operationCanCancel;

    [ObservableProperty]
    private bool _operationIsIndeterminate = true;

    [ObservableProperty]
    private double _operationProgressPercent;

    [ObservableProperty]
    private string _operationStatusText = string.Empty;

    partial void OnInstalledVersionChanged(string? value)
    {
        OnPropertyChanged(nameof(InstalledVersionText));
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(RowStatus));
        OnPropertyChanged(nameof(ActionText));
    }

    partial void OnUpdateChanged(RegistryPackageUpdate? value)
    {
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(ActionText));
    }

    partial void OnHasActiveOperationChanged(bool value)
        => OnPropertyChanged(nameof(ShowOperationStatus));

    [RelayCommand]
    private async Task SelectAsync() => await _onSelectAsync(this);

    private static Uri? TryCreateIconUri(string? iconUrl, Uri? registryOrigin)
    {
        if (registryOrigin is not null)
        {
            return RemoteImageService.TryResolveRegistryImageUri(
                registryOrigin,
                iconUrl,
                out var registryIconUri)
                ? registryIconUri
                : null;
        }

        if (!Uri.TryCreate(iconUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        return HttpMediaUriValidator.IsValid(uri) ? uri : null;
    }

    private static string ToGlyph(string name)
        => string.IsNullOrWhiteSpace(name)
            ? "?"
            : name.Trim()[0].ToString().ToUpperInvariant();
}
