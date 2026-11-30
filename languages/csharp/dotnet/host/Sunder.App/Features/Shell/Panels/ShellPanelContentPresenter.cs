using Avalonia.Controls;
using Sunder.App.Features.Shell.State;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.App.Views.Controls;

namespace Sunder.App.Features.Shell.Panels;

internal sealed class ShellPanelContentPresenter(
    PackageViewHostService packageViewHostService,
    IReadOnlyList<string> startupWarnings,
    IReadOnlyList<string> startupErrors)
{
    public void Apply(
        ShellPanelViewModel panel,
        RailPlacement placement,
        string? viewId,
        IReadOnlyDictionary<string, ShellPackageView> viewsById,
        int middleBarItemCount,
        bool createHostedView)
    {
        panel.Lines.Clear();

        if (string.IsNullOrWhiteSpace(viewId))
        {
            ApplyEmptyPanelState(placement, panel, middleBarItemCount);
            return;
        }

        if (!viewsById.TryGetValue(viewId, out var packageView))
        {
            panel.ClearActiveView();
            panel.SetDockVisible(true);
            panel.Title = "VIEW UNAVAILABLE";
            panel.Subtitle = viewId;
            panel.Summary = "The saved package view is unavailable. Its placement and size are preserved.";
            panel.Lines.Add("It will reopen here when available, unless you select another view.");
            return;
        }

        ApplyPackageMetadata(panel, placement, packageView);
        if (!createHostedView)
        {
            panel.SetActiveView(viewId, hostedView: null);
            panel.Lines.Add("Package view is preparing.");
            return;
        }

        var control = packageViewHostService.GetOrCreateView(viewId);
        var hostedView = RetainPackageView(packageViewHostService, panel, packageView, control);
        if (hostedView is { IsFaulted: false } && (control is null || !hostedView.TryAttach(control)))
        {
            hostedView = null;
        }
        panel.SetActiveView(viewId, hostedView);
        if (hostedView is null)
        {
            panel.ShowViewUnavailable();
            return;
        }

        if (placement != RailPlacement.Middle)
        {
            return;
        }

        AddStartupLines(panel.Lines, noIssuesMessage: "Runtime composition completed without package load warnings.");
    }

    internal static HostedPackageViewBoundary? RetainPackageView(PackageViewHostService host, ShellPanelViewModel panel,
        ShellPackageView view, Control? control)
    {
        if (panel.GetRetainedView(view.ViewId) is HostedPackageViewBoundary retained)
        {
            if (host.IsCurrentBoundary(retained, control)) return retained;
            panel.RemoveHostedView(view.ViewId);
        }
        var boundary = host.CreateHostedViewBoundary(view.PackageId, view.ViewId, control);
        return boundary is null ? null : panel.RetainHostedView(view.ViewId, boundary) as HostedPackageViewBoundary;
    }

    public void RefreshMetadata(
        ShellPanelViewModel panel,
        RailPlacement placement,
        ShellPackageView packageView)
    {
        panel.Lines.Clear();
        ApplyPackageMetadata(panel, placement, packageView);
        if (panel.HostedView is null)
        {
            panel.ShowViewUnavailable();
        }
        else if (placement == RailPlacement.Middle)
        {
            AddStartupLines(panel.Lines, noIssuesMessage: "Runtime composition completed without package load warnings.");
        }
    }

    private void ApplyEmptyPanelState(RailPlacement placement, ShellPanelViewModel panel, int middleBarItemCount)
    {
        panel.SetDockVisible(false);
        panel.ClearActiveView();

        if (placement == RailPlacement.Middle)
        {
            var hasMiddlePackages = middleBarItemCount > 0;
            panel.Title = "WELCOME";
            panel.Subtitle = hasMiddlePackages
                ? "Middle package views are available."
                : "No packages are currently assigned to the middle bar.";
            panel.Summary = hasMiddlePackages
                ? "Click a package icon in the middle bar to open it here."
                : "Install a package or move one into the middle bar to make this workspace active.";

            AddStartupLines(
                panel.Lines,
                hasMiddlePackages
                    ? "The middle workspace is ready. Select a package icon to reopen a view."
                    : "Load a dev package or move a package view into the middle bar to get started.");
            return;
        }

        panel.Title = ShellPlacementCatalog.ToDisplayName(placement).ToUpperInvariant();
        panel.Subtitle = string.Empty;
        panel.Summary = $"Select a package icon to open the {ShellPlacementCatalog.ToDisplayName(placement)} panel.";
        panel.Lines.Add($"No package is currently open in {ShellPlacementCatalog.ToDisplayName(placement)}.");
    }

    private void AddStartupLines(ICollection<string> lines, string noIssuesMessage)
    {
        if (startupWarnings.Count == 0 && startupErrors.Count == 0)
        {
            lines.Add(noIssuesMessage);
            return;
        }

        foreach (var warning in startupWarnings)
        {
            lines.Add($"Warning: {warning}");
        }

        foreach (var error in startupErrors)
        {
            lines.Add($"Error: {error}");
        }
    }

    private static void AddCommonViewLines(ICollection<string> lines, ShellPackageView packageView)
    {
        lines.Add($"Package id: {packageView.PackageId}");
        lines.Add($"Version: {packageView.PackageVersion}");
        lines.Add($"Placement: {ShellPlacementCatalog.ToDisplayName(packageView.Placement)}");
        lines.Add($"Readiness: {ShellPlacementCatalog.ToReadinessDisplay(packageView.Readiness)}");
    }

    private static void ApplyPackageMetadata(
        ShellPanelViewModel panel,
        RailPlacement placement,
        ShellPackageView packageView)
    {
        panel.Title = packageView.Title.ToUpperInvariant();
        panel.SetDockVisible(true);
        panel.Subtitle = $"{packageView.PackageDisplayName} · {packageView.PackageId} · v{packageView.PackageVersion}";
        panel.Summary = packageView.Readiness == Sunder.Runtime.Contracts.PackageReadinessState.Ready
            ? $"{ShellPlacementCatalog.ToDisplayName(placement).ToUpperInvariant()} PACKAGE ACTIVE"
            : $"PACKAGE {packageView.Readiness.ToString().ToUpperInvariant()}";
        AddCommonViewLines(panel.Lines, packageView);
    }
}
