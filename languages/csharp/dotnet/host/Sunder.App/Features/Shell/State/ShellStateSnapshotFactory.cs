using Sunder.App.Models;

namespace Sunder.App.Features.Shell.State;

internal static class ShellStateSnapshotFactory
{
    public static ShellState Clone(ShellState state)
        => new()
        {
            Revision = state.Revision,
            LayoutVersion = state.LayoutVersion,
            HasInitializedLayout = state.HasInitializedLayout,
            IsRemoteProjection = state.IsRemoteProjection,
            IsDesktopManagement = state.IsDesktopManagement,
            ViewPlacements = new Dictionary<string, RailPlacement>(state.ViewPlacements, StringComparer.OrdinalIgnoreCase),
            ViewPackageIds = new Dictionary<string, string>(state.ViewPackageIds, StringComparer.OrdinalIgnoreCase),
            ViewOrder = new Dictionary<string, int>(state.ViewOrder, StringComparer.OrdinalIgnoreCase),
            HiddenHotbarViewIds = new HashSet<string>(state.HiddenHotbarViewIds, StringComparer.OrdinalIgnoreCase),
            SelectedLeftTopViewId = state.SelectedLeftTopViewId,
            SelectedMiddleViewId = state.SelectedMiddleViewId,
            ClosedMiddleViewId = state.ClosedMiddleViewId,
            SelectedRightTopViewId = state.SelectedRightTopViewId,
            SelectedLeftBottomViewId = state.SelectedLeftBottomViewId,
            SelectedRightBottomViewId = state.SelectedRightBottomViewId,
            LeftPanelWidth = state.LeftPanelWidth,
            RightPanelWidth = state.RightPanelWidth,
            TopRowHeightRatio = state.TopRowHeightRatio,
            BottomSplitRatio = state.BottomSplitRatio,
            SettingsSidebarWidth = state.SettingsSidebarWidth,
            PackagesSidebarWidth = state.PackagesSidebarWidth,
            StacksSidebarWidth = state.StacksSidebarWidth,
            BackgroundTaskPopoverWidth = state.BackgroundTaskPopoverWidth,
            BackgroundTaskPopoverHeight = state.BackgroundTaskPopoverHeight,
            MainWindowPlacement = ClonePlacement(state.MainWindowPlacement),
            SettingsWindowPlacement = ClonePlacement(state.SettingsWindowPlacement),
            PackagesWindowPlacement = ClonePlacement(state.PackagesWindowPlacement),
            StacksWindowPlacement = ClonePlacement(state.StacksWindowPlacement),
            CreateStackWizardWindowPlacement = ClonePlacement(state.CreateStackWizardWindowPlacement),
            UseStackWizardWindowPlacement = ClonePlacement(state.UseStackWizardWindowPlacement),
            ThemeId = state.ThemeId,
            PreferredRuntimeUrl = state.PreferredRuntimeUrl,
            PackageUiRecovery = state.PackageUiRecovery,
        };

    public static void ApplyPackageLayout(ShellState projection, ShellState target)
    {
        target.IsRemoteProjection = projection.IsRemoteProjection;
        target.ViewPlacements = projection.ViewPlacements;
        target.ViewPackageIds = projection.ViewPackageIds;
        target.ViewOrder = projection.ViewOrder;
        target.HiddenHotbarViewIds = projection.HiddenHotbarViewIds;
        ApplySelection(projection, target);
    }

    internal static void BeginDesktopManagement(ShellState state)
    {
        state.IsDesktopManagement = true;
        foreach (var placement in ShellPlacementCatalog.All)
            ShellSelectionState.SetSelectedViewId(state, placement, null);
    }

    internal static void ApplySelection(ShellState projection, ShellState target)
    {
        target.SelectedLeftTopViewId = projection.SelectedLeftTopViewId;
        target.SelectedMiddleViewId = projection.SelectedMiddleViewId;
        target.ClosedMiddleViewId = projection.ClosedMiddleViewId;
        target.SelectedRightTopViewId = projection.SelectedRightTopViewId;
        target.SelectedLeftBottomViewId = projection.SelectedLeftBottomViewId;
        target.SelectedRightBottomViewId = projection.SelectedRightBottomViewId;
    }

    private static ShellWindowPlacement? ClonePlacement(ShellWindowPlacement? placement)
        => placement is null
            ? null
            : new ShellWindowPlacement
            {
                X = placement.X,
                Y = placement.Y,
                Width = placement.Width,
                Height = placement.Height,
                IsMaximized = placement.IsMaximized,
                IsFullScreen = placement.IsFullScreen,
            };
}
