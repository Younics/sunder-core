using Avalonia;
using Sunder.App.Models;
using Sunder.App.Themes;

namespace Sunder.App.Services;

public sealed class ThemeManager(Application application, ShellState? shellState = null) : IThemeManager
{
    private readonly SunderThemeResources _resources = new(application);

    public IReadOnlyList<SunderThemeDefinition> AvailableThemes { get; } =
    [
        SunderThemeDefinition.GraphiteDark,
        SunderThemeDefinition.GraphiteLight,
    ];

    public SunderThemeDefinition ActiveTheme { get; private set; } = SunderThemeDefinition.GraphiteDark;

    public void Initialize() => ApplyTheme(shellState?.ThemeId ?? SunderThemeDefinition.GraphiteDark.Id);

    public void ApplyTheme(string themeId)
    {
        ActiveTheme = AvailableThemes.FirstOrDefault(x => x.Id == themeId) ?? SunderThemeDefinition.GraphiteDark;
        _resources.Apply(ActiveTheme);
    }
}
