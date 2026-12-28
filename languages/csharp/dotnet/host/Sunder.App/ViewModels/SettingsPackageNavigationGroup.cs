using Sunder.Presentation;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

public sealed class SettingsPackageNavigationGroup : ViewModelBase
{
    private bool _isExpanded;

    internal SettingsPackageNavigationGroup(SettingsSectionItemViewModel root,
        IReadOnlyList<SettingsSectionItemViewModel> children)
    {
        Root = root;
        Children = children;
        foreach (var child in children)
        {
            child.NavigationTitle = PackageSettingsNavigation.ChildTitle(root.Title, child.Title);
        }
    }

    public SettingsSectionItemViewModel Root { get; }
    public IReadOnlyList<SettingsSectionItemViewModel> Children { get; }
    public bool HasChildren => Children.Count > 0;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ChevronAngle));
                OnPropertyChanged(nameof(ToggleDescription));
            }
        }
    }
    public double ChevronAngle => IsExpanded ? 90 : 0;
    public string ToggleDescription => $"{(IsExpanded ? "Collapse" : "Expand")} {Root.Title} dependent settings";
}

internal static class SettingsPackageNavigationProjector
{
    public static IReadOnlyList<SettingsPackageNavigationGroup> Project(
        IReadOnlyList<SettingsSectionItemViewModel> sections, IReadOnlyList<SessionPackageDescriptor> packages)
    {
        // Context is presentation-only. A package that becomes independent on a
        // subsequent projection must regain its full name without changing identity.
        foreach (var section in sections) section.NavigationTitle = section.Title;
        var parents = PackageSettingsNavigation.Parents(sections.Select(section => section.PackageId!), packages);
        var ordered = sections.OrderBy(section => section.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(section => section.PackageId, StringComparer.Ordinal).ToArray();
        var children = ordered.ToLookup(section => parents.GetValueOrDefault(section.PackageId!), StringComparer.OrdinalIgnoreCase);
        return children[null].Select(root => new SettingsPackageNavigationGroup(root, children[root.PackageId].ToArray())).ToArray();
    }
}
