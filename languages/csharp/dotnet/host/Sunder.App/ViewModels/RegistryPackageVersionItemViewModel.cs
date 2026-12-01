using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Registry.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.App.ViewModels;

public sealed partial class RegistryPackageVersionItemViewModel : ViewModelBase
{
    private readonly Action<RegistryPackageVersionItemViewModel> _onSelect;

    public RegistryPackageVersionItemViewModel(
        RegistryPackageVersionSummary version,
        Action<RegistryPackageVersionItemViewModel> onSelect,
        string? latestVersion = null)
    {
        Version = version.Version;
        IsYanked = version.IsYanked;
        IsLatest = version.Version == latestVersion;
        DeviceCompatibility = version.DeviceCompatibility;
        DeprecatedMessage = version.DeprecatedMessage;
        PublishedAtText = version.PublishedAtUtc.ToLocalTime().ToString("g");
        IsPrerelease = SemanticVersion.TryParse(Version, out var parsed) && parsed.Prerelease is not null;
        _onSelect = onSelect;
    }

    public string Version { get; }

    public bool IsYanked { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(FollowLatest))]
    private bool _isLatest;

    private bool IsPrerelease { get; }
    public bool FollowLatest => IsLatest && !IsPrerelease;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupported), nameof(CompatibilityNote))]
    private RegistryPackageVersionCompatibility? _deviceCompatibility;

    public bool IsUnsupported => DeviceCompatibility?.IsCompatible == false;
    public string? CompatibilityNote => DeviceCompatibility switch
    {
        { IsCompatible: true } => null,
        { Reason: { Length: > 0 } reason } => reason,
        null => "This Registry did not report device compatibility.",
        _ => "Incompatible with this Sunder.",
    };

    public string? DeprecatedMessage { get; }

    public string PublishedAtText { get; }

    public string StatusText
    {
        get
        {
            if (IsYanked) return "Yanked";
            if (!string.IsNullOrWhiteSpace(DeprecatedMessage)) return "Deprecated";
            if (IsLatest) return "Latest";
            return IsPrerelease ? "Prerelease" : string.Empty;
        }
    }

    [ObservableProperty]
    private bool _isSelected;

    [RelayCommand]
    private void Select() => _onSelect(this);
}
