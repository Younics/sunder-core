using Sunder.App.Models;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Features.Shell.State;

internal static class ShellNavigationProjection
{
    public static RuntimeShellNavigation Capture(ShellState state, IReadOnlyDictionary<string, ShellPackageView> views)
    {
        RuntimeShellView? Resolve(string? id) => id is not null && views.TryGetValue(id, out var view)
            ? new(view.PackageId, view.ViewId) : null;

        return new(Resolve(state.SelectedLeftTopViewId), Resolve(state.SelectedMiddleViewId),
            Resolve(state.SelectedRightTopViewId), Resolve(state.SelectedLeftBottomViewId),
            Resolve(state.SelectedRightBottomViewId), Resolve(state.ClosedMiddleViewId));
    }

    // Only replace panels the user changed. Another device may be showing a
    // view that has no presentation on this device or is temporarily unavailable.
    public static RuntimeShellNavigation Edit(RuntimeShellNavigation shared, RuntimeShellNavigation before,
        RuntimeShellNavigation after, string? focus = null)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? opened = null;
        foreach (var placement in ShellPlacementCatalog.All)
        {
            if (Get(after, placement) is { } view && Get(before, placement) != view)
            {
                selected.Add(view.ViewId);
                opened ??= view.ViewId;
            }
        }
        if (after.ClosedMiddle is { } closed && closed != before.ClosedMiddle) selected.Add(closed.ViewId);

        RuntimeShellView? Keep(RuntimeShellView? view) => view is not null && selected.Contains(view.ViewId) ? null : view;
        RuntimeShellView? Panel(RailPlacement placement) => Get(before, placement) == Get(after, placement)
            ? Keep(Get(shared, placement)) : Get(after, placement);
        var middleChanged = before.Middle != after.Middle || before.ClosedMiddle != after.ClosedMiddle;
        var result = new RuntimeShellNavigation(
            Panel(RailPlacement.LeftTop), middleChanged ? after.Middle : Keep(shared.Middle),
            Panel(RailPlacement.RightTop), Panel(RailPlacement.LeftBottom), Panel(RailPlacement.RightBottom),
            middleChanged ? after.ClosedMiddle : Keep(shared.ClosedMiddle));
        var preferred = focus ?? opened ?? shared.PrimaryViewId;
        var open = ShellPlacementCatalog.All.Select(p => Get(result, p)?.ViewId).OfType<string>().ToArray();
        return result with
        {
            PrimaryViewId = open.FirstOrDefault(id => StringComparer.OrdinalIgnoreCase.Equals(id, preferred))
                ?? result.Middle?.ViewId ?? open.FirstOrDefault()
        };
    }

    public static ShellSnapshot Apply(ShellSnapshot snapshot, RuntimeShellNavigation navigation)
    {
        var views = snapshot.PackageViews.ToDictionary(v => v.ViewId, StringComparer.OrdinalIgnoreCase);
        Apply(snapshot.State, views, navigation);
        return snapshot with { PackageViews = snapshot.PackageViews.Select(view => views[view.ViewId]).ToArray() };
    }

    public static HashSet<RailPlacement> Apply(ShellState state, Dictionary<string, ShellPackageView> views,
        RuntimeShellNavigation navigation)
    {
        var changed = new HashSet<RailPlacement>();
        foreach (var placement in ShellPlacementCatalog.All)
        {
            // Never turn an opaque ID into a registration, or use a new owner
            // of a remembered ID as a substitute for the original package.
            var registered = Resolve(Get(navigation, placement));
            var closed = placement == RailPlacement.Middle && registered is null
                ? Resolve(navigation.ClosedMiddle) : null;
            if ((registered ?? closed) is { } view)
            {
                if (view.Placement != placement)
                {
                    changed.Add(view.Placement);
                    changed.Add(placement);
                    views[view.ViewId] = view with { Placement = placement };
                    state.ViewPlacements[view.ViewId] = placement;
                }
                if (state.HiddenHotbarViewIds.Remove(view.ViewId)) changed.Add(placement);
            }
            if (ShellSelectionState.GetSelectedViewId(state, placement) != registered?.ViewId
                || placement == RailPlacement.Middle && state.ClosedMiddleViewId != closed?.ViewId)
            {
                changed.Add(placement);
                ShellSelectionState.SetSelectedViewId(state, placement, registered?.ViewId);
                if (placement == RailPlacement.Middle) state.ClosedMiddleViewId = closed?.ViewId;
            }
        }
        return changed;

        ShellPackageView? Resolve(RuntimeShellView? saved)
            => saved is { ViewId: not null } && views.TryGetValue(saved.ViewId, out var view)
                && StringComparer.OrdinalIgnoreCase.Equals(view.PackageId, saved.PackageId) ? view : null;
    }

    private static RuntimeShellView? Get(RuntimeShellNavigation navigation, RailPlacement placement)
        => placement switch
        {
            RailPlacement.LeftTop => navigation.LeftTop,
            RailPlacement.Middle => navigation.Middle,
            RailPlacement.RightTop => navigation.RightTop,
            RailPlacement.LeftBottom => navigation.LeftBottom,
            RailPlacement.RightBottom => navigation.RightBottom,
            _ => throw new ArgumentOutOfRangeException(nameof(placement))
        };
}
