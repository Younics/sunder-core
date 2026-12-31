using Sunder.App.Features.Shell.State;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

public partial class MainWindowViewModel
{
    private readonly RuntimeConnectionState _connections;
    private readonly IRuntimeApiClientFactory _clients;
    private readonly ShellStateService _layoutStore;
    private RuntimeEventSubscriptionService? _navigationEvents;
    private volatile ShellNavigationSession? _navigation;
    private bool _applyingSelection;
    private volatile bool _navigationStopped;

    private bool IsCatalogCurrent() => !_navigationStopped && _navigation?.IsCurrent != false;

    internal void ConnectNavigation(RuntimeEventSubscriptionService events, ShellNavigationSession? initial)
    {
        _navigationEvents = events;
        _navigation = initial;
        if (_shellRevealed) StartNavigation();
    }

    private void StartNavigation()
    {
        if (!_shellRevealed || _navigationStopped || _navigationEvents is null || _navigation is null) return;
        _navigationEvents.ShellNavigationInvalidated += _navigation.Invalidate;
        _navigation.Start(CaptureSelection, ApplySelection);
    }

    internal void StopNavigation()
    {
        // Shutdown can start off the dispatcher. Cancel I/O immediately; the UI
        // owns subscription changes and detaches the session during disposal.
        _navigationStopped = true;
        _navigation?.Dispose();
    }

    private void DisconnectNavigation()
    {
        if (_navigation is null) return;
        if (_navigationEvents is not null) _navigationEvents.ShellNavigationInvalidated -= _navigation.Invalidate;
        _navigation.Dispose();
        _navigation = null;
    }

    private RuntimeShellNavigation? PrepareCatalogNavigation(
        ShellState projected, RuntimeConnectionState.HostSession host, Guid runtimeId, ShellNavigationSession? candidate)
    {
        if (_navigationEvents is null) return null;
        _connections.EnsureCurrent(host);
        if (_navigation?.Matches(runtimeId) == true) return _navigation.Selection;
        if (candidate?.Matches(runtimeId) != true)
            throw new InvalidOperationException("The package catalog changed while preparing the shell selection.");
        // Never stabilize a new catalog using an old Host's remembered views.
        var remote = !host.CanManageLocalHost;
        if (_navigation is { IsCurrent: false } || projected.IsRemoteProjection != remote)
        {
            var layout = remote ? new ShellState { IsRemoteProjection = true } : _layoutStore.Load();
            ShellStateSnapshotFactory.ApplyPackageLayout(layout, projected);
            if (projected.IsDesktopManagement) ShellStateSnapshotFactory.BeginDesktopManagement(projected);
        }
        return candidate.Selection;
    }

    private bool CommitCatalogNavigation(RuntimeConnectionState.HostSession host, Guid runtimeId, ShellNavigationSession? candidate)
    {
        if (_disposed || _navigationStopped || _navigationEvents is null || host != _connections.CurrentSession) return false;
        if (_navigation?.Matches(runtimeId) != true)
        {
            if (candidate?.Matches(runtimeId) != true) return false;
            DisconnectNavigation();
            _navigation = candidate;
            StartNavigation();
            return true;
        }

        // A selection can arrive while another generation is being prepared.
        if (_navigation.Selection is { } current) ApplySelection(current);
        _navigation.CatalogChanged(CaptureSelection());
        return false;
    }

    private RuntimeShellNavigation CaptureSelection() => ShellNavigationProjection.Capture(_shellState, _viewsById);

    private void PersistSelection()
    {
        PersistShellState();
        if (!_applyingSelection && _shellRevealed) _navigation?.LocalSelectionChanged(CaptureSelection());
    }

    private void ApplySelection(RuntimeShellNavigation navigation)
    {
        if (_disposed || _navigationStopped || _navigation?.IsCurrent != true) return;
        _applyingSelection = true;
        try
        {
            var changed = ShellNavigationProjection.Apply(_shellState, _viewsById, navigation);
            if (changed.Count == 0) return;
            foreach (var placement in changed) _packageViewPresentationCoordinator.SupersedeSelection(placement);
            UpdateRailCollections(changed, new HashSet<string>(), createHostedViews: false);
            PersistShellState();
            foreach (var placement in changed)
            {
                if (ShellSelectionState.GetSelectedViewId(_shellState, placement) is { } id
                    && GetPanel(placement).HostedView is null)
                    ObserveViewNavigation(id);
            }
        }
        finally { _applyingSelection = false; }
    }
}
