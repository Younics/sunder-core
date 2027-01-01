using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    public sealed class PackageRow(RuntimeCompanionPackage package)
    {
        internal RuntimeCompanionPackage Package => package;
        public bool CanOpen => package.HasBrowserPresentation && package.Readiness == PackageReadinessState.Ready;
        public string Availability => !package.HasApp ? "Host service"
            : package.HasBrowserPresentation ? "Remote views" : "Local Desktop UI";
        public string Name => string.IsNullOrWhiteSpace(package.DisplayName) ? package.PackageId : package.DisplayName;
        public CompanionPackageIcon Artwork { get; } = new(
            string.IsNullOrWhiteSpace(package.DisplayName) ? package.PackageId : package.DisplayName,
            package.PackageId, package.Version);
        public string Summary => $"{Availability} · {package.Version} · {Status}";
        public string Details => Name == package.PackageId ? package.Version : $"{package.PackageId} · {package.Version}";
        public string Status => package.Readiness switch
        {
            PackageReadinessState.Ready => "Ready",
            PackageReadinessState.NeedsConfiguration => "Needs configuration",
            PackageReadinessState.Degraded => "Limited functionality",
            PackageReadinessState.Failed => "Failed to start",
            _ => "Checking readiness…",
        };
    }

    public sealed class PackagePage(RuntimeCompanionPackagePage page)
    {
        public string CountLabel => page.TotalPackages == 1 ? "1 package active" : $"{page.TotalPackages} packages active";
        public string RuntimeLabel => page.BootstrapState == RuntimeBootstrapState.Ready ? "Runtime ready" : Activity;
        public IReadOnlyList<PackageRow> Rows { get; } = page.Packages.Select(p => new PackageRow(p)).ToArray();
        public bool HasPrevious => page.Page > 0;
        public bool HasNext => page.Page < (page.TotalPackages - 1) / PageSize;
        public bool MultiplePages => page.TotalPackages > PageSize;
        public string Range => page.TotalPackages == 0 ? "No enabled packages to show."
            : $"{page.Page * PageSize + 1}–{page.Page * PageSize + Rows.Count} of {page.TotalPackages}";
        public string Activity => page.BootstrapState switch
        {
            RuntimeBootstrapState.Starting => "The Host is starting…",
            RuntimeBootstrapState.Failed => "The Host couldn’t start its packages.",
            RuntimeBootstrapState.ShuttingDown => "The Host is shutting down…",
            _ when page.PackageOperationActive => "The Host is updating packages…",
            _ => "",
        };
    }

    internal event Action? HomeScrollRequested;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Market))] private CompanionMarketViewModel? _packagesMarket;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Market))] private CompanionMarketViewModel? _stacksMarket;
    public CompanionMarketViewModel? Market => OnPackages ? PackagesMarket : OnStacks ? StacksMarket : null;
    [ObservableProperty] private PackagePage? _catalog;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHome), nameof(ShowStandard), nameof(ModalOpen),
        nameof(PackagesSelected))] private bool _showingPackages;
    [ObservableProperty] private bool _changingPage;

    [RelayCommand]
    internal void ShowPackages()
    {
        if (!Connected) return;
        _selection?.Link?.Stop.Cancel();
        Destination = "packages";
        ShowingPackages = true;
    }

    [RelayCommand]
    internal void ShowViews()
    {
        if (OnSettings) CloseDetail();
        if (CompactConnected && !ShowingPresentation)
        {
            _follow = true;
            MoveToCompact();
        }
        ShowingPackages = false;
        Destination = "packages";
        WideDialog = false;
        if (CompactConnected && !ShowingPresentation) FollowPrimary();
    }

    [RelayCommand]
    internal Task PreviousPageAsync(PackagePage? page)
        => page is { HasPrevious: true } ? ChangePageAsync(page, -1) : Task.CompletedTask;

    [RelayCommand]
    internal Task NextPageAsync(PackagePage? page)
        => page is { HasNext: true } ? ChangePageAsync(page, 1) : Task.CompletedTask;

    private async Task ChangePageAsync(PackagePage shown, int direction)
    {
        if (!(ShowingPackages || CompactConnected && OnPackages) || ShowingPresentation || ChangingPage || Catalog != shown
            || _selection is not { Connection: { } connection, Packages: { } current, PageStop: { } stop } attempt) return;
        ChangingPage = true;
        try
        {
            // Drain the old long poll before using its call slot for the next
            // range. An edit and the navigation observer can remain in flight.
            await stop.CancelAsync();
            await attempt.PageObservation;
            if (_selection != attempt) return;
            var page = current.Page + direction;
            var result = await connection.ReadPackagesAsync(current.RuntimeInstanceId, page, attempt.Stop.Token);
            if (_selection != attempt) return;
            ApplyPackages(attempt, result, page);
            attempt.PageObservation = ObservePackagesAsync(attempt, connection);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await ConnectionLostAsync(attempt, error);
        }
        finally { if (_selection == attempt) ChangingPage = false; }
    }

    private async Task ObservePackagesAsync(Selection attempt, IRemoteSession connection)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token);
        attempt.PageStop = stop;
        try
        {
            while (_selection == attempt && !stop.IsCancellationRequested)
            {
                var current = attempt.Packages!;
                var result = await connection.WaitPackagesAsync(current, stop.Token);
                if (_selection == attempt && !stop.IsCancellationRequested) ApplyPackages(attempt, result, current.Page);
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!stop.IsCancellationRequested) await ConnectionLostAsync(attempt, error);
        }
        finally { attempt.PageStop = null; }
    }

    private void ApplyPackages(Selection attempt, RuntimeCompanionPackagePage result, int requested)
    {
        var prior = attempt.Packages;
        if (result.RuntimeInstanceId != attempt.Current!.RuntimeInstanceId || !CompanionPackageRules.ValidPage(result, requested)
            || prior is not null && (result.SequenceId < prior.SequenceId || result.SessionGeneration < prior.SessionGeneration))
            throw new InvalidDataException();
        attempt.Packages = result;
        if (result.PackageOperationActive)
        {
            ClearLastFrames();
            attempt.Link?.Stop.Cancel();
        }
        // Heartbeats and unrelated events can advance the cursor without
        // changing anything visible. Preserve item identity and keyboard focus.
        if (prior is not null && prior.Page == result.Page && prior.TotalPackages == result.TotalPackages
            && prior.BootstrapState == result.BootstrapState && prior.PackageOperationActive == result.PackageOperationActive
            && prior.SessionGeneration == result.SessionGeneration && prior.Packages.SequenceEqual(result.Packages)) return;
        if (_opening is { } opening && (prior?.SessionGeneration != result.SessionGeneration
            || result.BootstrapState != RuntimeBootstrapState.Ready
            || (prior?.Packages.Contains(opening.Row.Package) == true
                || result.Packages.Any(p => p.PackageId == opening.Row.Package.PackageId))
                && !result.Packages.Contains(opening.Row.Package)))
        {
            _ = CloseViewAsync();
            Notice = "The package changed on the Host. Choose a view again.";
        }
        Catalog = new(result);
        if (prior is not null && prior.SessionGeneration != result.SessionGeneration)
            PackagesMarket?.ChangedOnHost();
        if (Connected && (prior?.SessionGeneration != result.SessionGeneration
            || prior.BootstrapState != result.BootstrapState || prior.TotalPackages != result.TotalPackages
            || prior.Page == result.Page && !prior.Packages.SequenceEqual(result.Packages)))
        {
            ClearLastFrames();
            RefreshMenu(attempt);
        }
        else if (Connected && prior?.PackageOperationActive != result.PackageOperationActive)
            RefreshFields(attempt);
    }
}
