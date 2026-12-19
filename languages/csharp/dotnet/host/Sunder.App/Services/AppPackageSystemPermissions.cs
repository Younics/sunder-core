using Avalonia.Controls;
using Sunder.App.Views;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Compatibility;

namespace Sunder.App.Services;

internal sealed class AppPackageSystemPermissions(
    string packageId, Guid activation, AppPackageGenerationPublication publication,
    SystemPermissionCoordinator coordinator, Control? webControl = null) : IPackageSystemPermissions
{
    internal AppPackageSystemPermissions ForWebInput(Control control) =>
        new(packageId, activation, publication, coordinator, control);

    private CancellationTokenSource Begin(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        publication.RevocationToken.ThrowIfCancellationRequested();
        publication.RequirePublished(SunderSdkCapabilities.SystemPermissionsV1);
        return CancellationTokenSource.CreateLinkedTokenSource(token, publication.RevocationToken);
    }

    public async ValueTask<SystemPermissionResult> CheckAsync(SystemPermissionTarget target, CancellationToken cancellationToken = default)
    {
        using var lifetime = Begin(cancellationToken);
        return await coordinator.CheckAsync(target, lifetime.Token).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<SystemPermissionResult>> RequestAsync(IReadOnlyList<SystemPermissionTarget> targets,
        bool afterAccessDenied = false, CancellationToken cancellationToken = default)
    {
        using var lifetime = Begin(cancellationToken);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count is 0 or > 12) throw new ArgumentOutOfRangeException(nameof(targets));
        var snapshot = targets.ToArray();
        foreach (var target in snapshot) SystemPermissionPlatform.Validate(target);
        if (snapshot.Distinct().Count() != snapshot.Length)
            throw new ArgumentException("Each permission and owner pair must be unique.", nameof(targets));
        return await coordinator.RequestAsync(packageId, activation, webControl, snapshot, afterAccessDenied, lifetime.Token).ConfigureAwait(false);
    }

    public async ValueTask<bool> OpenSettingsAsync(SystemPermissionTarget target, CancellationToken cancellationToken = default)
    {
        using var lifetime = Begin(cancellationToken);
        return await coordinator.OpenSettingsAsync(packageId, activation, webControl, target, lifetime.Token).ConfigureAwait(false);
    }
}

// One per desktop session. Checks work without a visible window; an interactive
// request must originate in the current package view. Never defer a prompt to
// the next reveal, activation or user interaction.
internal sealed class SystemPermissionCoordinator(IUiDispatcher dispatcher)
{
    private volatile SystemPermissionPlatform? _platform;
    private Func<string, Guid, Control?, Func<bool>?>? _takeInput;
    private long _presentation;
    private readonly List<PermissionPresentation> _requests = [];
    internal SystemPermissionsWindow? Window { get; private set; }

    internal void Attach(SystemPermissionPlatform platform, Func<string, Guid, Control?, Func<bool>?> takeInput)
    {
        _platform = platform;
        _takeInput = takeInput;
    }

    internal void Close(bool shutdown = false)
    {
        _presentation++;
        if (shutdown) _takeInput = null;
        Window?.Close();
    }

    internal Task<SystemPermissionResult> CheckAsync(SystemPermissionTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SystemPermissionPlatform.Validate(target);
        return _platform?.CheckAsync(target, token) ??
            Task.FromResult(new SystemPermissionResult(target, SystemPermissionStatus.Unavailable, false, false));
    }

    // Claim the original input before any asynchronous OS checks. A later
    // click or a hide/reveal must never make a background request interactive.
    private Task<Func<bool>?> TakeInputAsync(string packageId, Guid activation, Control? webControl, CancellationToken token)
    {
        // Managed view handlers enter on the UI thread. Web calls already carry
        // their document's single-use interaction across asynchronous dispatch.
        if (webControl is null && !dispatcher.CheckAccess()) return Task.FromResult<Func<bool>?>(null);
        var presentation = Volatile.Read(ref _presentation);
        return dispatcher.InvokeAsync<Func<bool>?>(() =>
        {
            if (_presentation != presentation) return null;
            var current = _takeInput?.Invoke(packageId, activation, webControl);
            return current is null ? null : () => _presentation == presentation && current();
        }, token);
    }

    internal async Task<bool> OpenSettingsAsync(string packageId, Guid activation, Control? webControl,
        SystemPermissionTarget target, CancellationToken token)
    {
        SystemPermissionPlatform.Validate(target);
        var current = await TakeInputAsync(packageId, activation, webControl, token).ConfigureAwait(false);
        if (current is null || !(await CheckAsync(target, token).ConfigureAwait(false)).CanOpenSettings) return false;
        return await dispatcher.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            return current() && await _platform!.OpenAsync(target, token);
        }).ConfigureAwait(false);
    }

    internal async Task<SystemPermissionResult[]> RequestAsync(string packageId, Guid activation, Control? webControl,
        SystemPermissionTarget[] targets, bool afterAccessDenied, CancellationToken token)
    {
        Task<SystemPermissionResult[]> CheckAll() => Task.WhenAll(targets.Select(target => CheckAsync(target, token)));
        var current = await TakeInputAsync(packageId, activation, webControl, token).ConfigureAwait(false);
        var results = await CheckAll().ConfigureAwait(false);
        if (current is null) return results;
        var missing = results.Where(result => result.CanOpenSettings && result.Status != SystemPermissionStatus.Granted
            && (!result.SetupAcknowledged || afterAccessDenied)).ToArray();
        if (missing.Length == 0) return results;
        return await dispatcher.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!current()) return results;
            foreach (var result in missing.Where(item => item.SetupAcknowledged))
                _platform!.SetAcknowledged(result.Target, false);
            // Keep completed rows in a mixed request so one glance accounts for
            // every applicable control. A fully satisfied request stays silent.
            var request = new PermissionPresentation(packageId, results.Where(item => item.CanOpenSettings)
                .Select(item => afterAccessDenied ? item with { SetupAcknowledged = false } : item).ToArray(), token);
            var window = Present(request);
            try { await window.Dismissed.WaitAsync(token); }
            finally
            {
                if (Window == window && _requests.Remove(request))
                {
                    if (_requests.Count == 0) window.Close();
                    else window.UpdateRequests(_requests);
                }
            }
            return await CheckAll();
        }).ConfigureAwait(false);
    }

    internal void ShowAppManagement()
    {
        if (_platform?.Supervisor is null || _takeInput is null) return;
        if (Window is { } window && _requests.Any(request => request.PackageId is null))
        {
            window.Activate();
            return;
        }
        Present(new(null, [new(SystemPermissionPlatform.AppManagementTarget, SystemPermissionStatus.Unknown, false, true)], default));
    }

    private SystemPermissionsWindow Present(PermissionPresentation request)
    {
        var window = Window;
        _requests.Add(request);
        if (window is null)
        {
            Window = window = new SystemPermissionsWindow(_platform!);
            window.Closed += (_, _) => { Window = null; _requests.Clear(); };
            window.UpdateRequests(_requests);
            // An owned window would raise the entire shell over System Settings during a drag.
            window.Show();
        }
        else
        {
            window.UpdateRequests(_requests);
            window.Activate();
        }
        return window;
    }
}

internal sealed record PermissionPresentation(string? PackageId, SystemPermissionResult[] Items, CancellationToken Token);
