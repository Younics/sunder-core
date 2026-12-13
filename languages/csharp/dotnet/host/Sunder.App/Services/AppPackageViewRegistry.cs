using Avalonia.Controls;
using Sunder.Sdk.Abstractions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

internal readonly record struct AppPackageViewUnregistrationResult(
    IReadOnlyList<string> RemovedViewIds,
    bool CleanupProven);

internal sealed class AppPackageViewRegistry
{
    private readonly Dictionary<string, AppPackageViewRegistry> _retained = new(StringComparer.OrdinalIgnoreCase);
    internal void RetainPackage(string packageId, AppPackageViewRegistry owner)
    {
        lock (_syncRoot) _retained.Add(packageId, owner);
    }
    internal void DetachRetainedPackages() { lock (_syncRoot) _retained.Clear(); }
    private AppPackageViewRegistry? RetainedPackage(string packageId)
    {
        lock (_syncRoot) return _retained.GetValueOrDefault(packageId);
    }
    private AppPackageViewRegistry? RetainedView(string viewId)
    {
        lock (_syncRoot) return _retained.FirstOrDefault(pair => pair.Value.GetPackageId(viewId) == pair.Key).Value;
    }
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, AppRegisteredPackageView> _registeredViews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppRegisteredSettingsView> _registeredSettingsViews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Control> _viewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Control> _settingsViewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<AppPackageSettingsViewCandidate> _settingsCandidates = [];
    private readonly Dictionary<string, AppPackageViewCleanup> _cleanup = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _quarantinedViewIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageSettingsViewDescriptor> _settingsViewPackagesById;
    private readonly Dictionary<string, List<string>> _viewIdsByPackageId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Guid? _appGenerationId;
    private IUiDispatcher _uiDispatcher;

    public AppPackageViewRegistry(IUiDispatcher? uiDispatcher = null)
        : this(new Dictionary<string, PackageSettingsViewDescriptor>(StringComparer.OrdinalIgnoreCase), uiDispatcher)
    {
    }

    public AppPackageViewRegistry(
        IDictionary<string, PackageSettingsViewDescriptor> settingsViewPackagesById,
        IUiDispatcher? uiDispatcher = null)
    {
        _settingsViewPackagesById = new Dictionary<string, PackageSettingsViewDescriptor>(settingsViewPackagesById, StringComparer.OrdinalIgnoreCase);
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
    }

    internal AppPackageViewRegistry(Guid appGenerationId, IUiDispatcher uiDispatcher)
        : this(new Dictionary<string, PackageSettingsViewDescriptor>(StringComparer.OrdinalIgnoreCase), uiDispatcher)
    {
        if (appGenerationId == Guid.Empty)
        {
            throw new ArgumentException("App generation id is required.", nameof(appGenerationId));
        }
        _appGenerationId = appGenerationId;
    }

    internal void SetUiDispatcher(IUiDispatcher uiDispatcher)
        => _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));

    internal Guid? AppGenerationId => _appGenerationId;

    internal void RegisterPackageView(
        string packageId,
        PackageViewRegistration registration,
        Func<Control> factory,
        bool isWebView = false)
    {
        ArgumentNullException.ThrowIfNull(factory);
        RegisterPackageViewFactory(packageId, registration, factory, isWebView);
    }

    internal string? GetPackageId(string viewId)
    {
        lock (_syncRoot)
        {
            return _registeredViews.TryGetValue(viewId, out var registration)
                ? registration.PackageId
                : _retained.FirstOrDefault(pair => pair.Value.GetPackageId(viewId) == pair.Key).Key;
        }
    }

    private void RegisterPackageViewFactory(
        string packageId,
        PackageViewRegistration registration,
        Func<Control> factory,
        bool isWebView = false)
    {
        var viewId = registration.Id;
        if (RetainedView(viewId) is { } retained)
            throw new InvalidOperationException($"Package view id '{viewId}' is already registered by package '{retained.GetPackageId(viewId)}'.");
        lock (_syncRoot)
        {
            if (_registeredViews.TryGetValue(viewId, out var existingRegistration)
                && !string.Equals(existingRegistration.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Package view id '{viewId}' is already registered by package '{existingRegistration.PackageId}'.");
            }

            _registeredViews[viewId] = new AppRegisteredPackageView(factory, packageId, registration, isWebView);
            TrackPackageViewId(packageId, viewId);
        }
    }

    public IReadOnlyList<PackageViewDescriptor> GetPackageViewDescriptors(string packageId)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.GetPackageViewDescriptors(packageId);
        lock (_syncRoot)
        {
            return _registeredViews.Values
                .Where(view => string.Equals(view.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                .Select(view => new PackageViewDescriptor(
                    view.Registration.Id,
                    packageId,
                    view.Registration.Name,
                    string.IsNullOrWhiteSpace(view.Registration.IconAssetPath) ? null : new PackageIconDescriptor(null, view.Registration.IconAssetPath),
                    view.Registration.DefaultPlacement.ToString(),
                    view.Registration.ShowInHotbarByDefault))
                .ToArray();
        }
    }

    internal Control? GetCachedPackageView(string packageId, string viewId)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.GetCachedPackageView(packageId, viewId);
        lock (_syncRoot)
        {
            return !_quarantinedViewIds.Contains(viewId) && _registeredViews.TryGetValue(viewId, out var registration)
                && string.Equals(registration.PackageId, packageId, StringComparison.Ordinal)
                && string.Equals(registration.Registration.Id, viewId, StringComparison.Ordinal)
                ? _viewCache.GetValueOrDefault(viewId) : null;
        }
    }

    internal void RegisterSettingsView(string packageId, Func<Control> factory)
    {
        lock (_syncRoot)
        {
            _registeredSettingsViews[packageId] = new AppRegisteredSettingsView(factory, packageId);
        }
    }

    public Control? GetOrCreateView(
        string viewId,
        Func<string, bool> isPackageDisabled,
        Action<string, string, Exception> reportFailure)
        => GetOrCreateView(
            viewId,
            isPackageDisabled,
            (packageId, failedViewId, exception) =>
            {
                reportFailure(
                    packageId,
                    $"Failed to create package view '{failedViewId}': {exception.Message}",
                    exception);
                return true;
            });

    internal Control? GetOrCreateView(
        string viewId,
        Func<string, bool> isPackageDisabled,
        Func<string, string, Exception, bool> reportFailure)
    {
        if (RetainedView(viewId) is { } retained) return retained.GetOrCreateView(viewId, isPackageDisabled, reportFailure);
        AppRegisteredPackageView registration;
        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId)
                || !_registeredViews.TryGetValue(viewId, out var foundRegistration))
            {
                return null;
            }
            registration = foundRegistration;
        }

        if (isPackageDisabled(registration.PackageId))
        {
            return null;
        }

        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId))
            {
                return null;
            }
            if (_viewCache.TryGetValue(viewId, out var cachedView))
            {
                return cachedView;
            }
        }

        var cleanup = Cleanup(registration.PackageId);
        using var change = cleanup.BeginChange();
        Control control;
        var startupTrace = AppStartupTrace.BeginPackageViewConstruction(
            registration.PackageId,
            viewId,
            _appGenerationId);
        try
        {
            control = registration.Factory();
            startupTrace?.Complete();
        }
        catch (Exception ex)
        {
            startupTrace?.Fail(ex);
            if (!AppPackageUiFaultPolicy.IsRecoverable(ex)
                || !reportFailure(registration.PackageId, viewId, ex))
            {
                throw;
            }
            return null;
        }

        Control? unusedControl = null;
        Control? result = null;
        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId)
                || !_registeredViews.TryGetValue(viewId, out var currentRegistration)
                || currentRegistration != registration)
            {
                unusedControl = control;
            }
            else if (_viewCache.TryGetValue(viewId, out var cachedView))
            {
                unusedControl = control;
                result = cachedView;
            }
            else
            {
                _viewCache[viewId] = control;
                result = control;
            }
        }

        if (unusedControl is not null) cleanup.ReleaseAsync(unusedControl);
        return result;
    }

    public bool HasSettingsView(string packageId)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.HasSettingsView(packageId);
        lock (_syncRoot)
        {
            return _registeredSettingsViews.ContainsKey(packageId);
        }
    }

    public void SetSettingsViewPackage(PackageSettingsViewDescriptor descriptor)
    {
        lock (_syncRoot)
        {
            _settingsViewPackagesById[descriptor.PackageId] = descriptor;
        }
    }

    public IReadOnlyList<string> ListPackageViewIds(string packageId)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.ListPackageViewIds(packageId);
        lock (_syncRoot)
        {
            return _viewIdsByPackageId.TryGetValue(packageId, out var viewIds) ? viewIds.ToArray() : [];
        }
    }

    public IReadOnlyList<PackageSettingsViewDescriptor> ListSettingsViewPackages(Func<string, bool> isPackageDisabled)
    {
        PackageSettingsViewDescriptor[] descriptors;
        lock (_syncRoot)
        {
            descriptors = _registeredSettingsViews.Keys
                .Select(packageId => _settingsViewPackagesById.TryGetValue(packageId, out var descriptor)
                    ? descriptor
                    : new PackageSettingsViewDescriptor(packageId, packageId, $"Configure {packageId}."))
                .OrderBy(package => package.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Concat(_retained.SelectMany(pair => pair.Value.ListSettingsViewPackages(isPackageDisabled).Where(item => item.PackageId == pair.Key)))
                .ToArray();
        }

        return descriptors
            .Where(package => !isPackageDisabled(package.PackageId))
            .ToArray();
    }

    public Control? GetOrCreateSettingsView(
        string packageId,
        Func<string, bool> isPackageDisabled,
        Action<string, string, Exception> reportFailure)
        => GetOrCreateSettingsView(
            packageId,
            isPackageDisabled,
            (reportedPackageId, _, exception) =>
            {
                reportFailure(
                    reportedPackageId,
                    $"Failed to create package settings view for '{reportedPackageId}': {exception.Message}",
                    exception);
                return true;
            });

    internal Control? GetOrCreateSettingsView(
        string packageId,
        Func<string, bool> isPackageDisabled,
        Func<string, string, Exception, bool> reportFailure)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.GetOrCreateSettingsView(packageId, isPackageDisabled, reportFailure);
        var viewId = GetSettingsViewId(packageId);
        AppRegisteredSettingsView registration;
        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId)
                || !_registeredSettingsViews.TryGetValue(packageId, out var foundRegistration))
            {
                return null;
            }
            registration = foundRegistration;
        }

        if (isPackageDisabled(registration.PackageId))
        {
            return null;
        }

        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId))
            {
                return null;
            }
            if (_settingsViewCache.TryGetValue(packageId, out var cachedView))
            {
                return cachedView;
            }
        }

        var cleanup = Cleanup(packageId);
        using var change = cleanup.BeginChange();
        Control control;
        var startupTrace = AppStartupTrace.BeginPackageViewConstruction(
            registration.PackageId,
            viewId,
            _appGenerationId);
        try
        {
            control = registration.Factory();
            startupTrace?.Complete();
        }
        catch (Exception ex)
        {
            startupTrace?.Fail(ex);
            if (!AppPackageUiFaultPolicy.IsRecoverable(ex)
                || !reportFailure(registration.PackageId, viewId, ex))
            {
                throw;
            }
            return null;
        }

        Control? unusedControl = null;
        Control? result = null;
        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId)
                || !_registeredSettingsViews.TryGetValue(packageId, out var currentRegistration)
                || currentRegistration != registration)
            {
                unusedControl = control;
            }
            else if (_settingsViewCache.TryGetValue(packageId, out var cachedView))
            {
                unusedControl = control;
                result = cachedView;
            }
            else
            {
                _settingsViewCache[packageId] = control;
                result = control;
            }
        }

        if (unusedControl is not null) cleanup.ReleaseAsync(unusedControl);
        return result;
    }

    public AppPackageSettingsViewNavigationTarget? GetSettingsViewForNavigation(
        string packageId,
        bool requireReplacement,
        Func<string, bool> isPackageDisabled,
        Action<string, string, Exception> reportFailure)
        => GetSettingsViewForNavigation(
            packageId,
            requireReplacement,
            isPackageDisabled,
            (reportedPackageId, _, exception) =>
            {
                reportFailure(
                    reportedPackageId,
                    $"Failed to create package settings view for '{reportedPackageId}': {exception.Message}",
                    exception);
                return true;
            });

    internal AppPackageSettingsViewNavigationTarget? GetSettingsViewForNavigation(
        string packageId,
        bool requireReplacement,
        Func<string, bool> isPackageDisabled,
        Func<string, string, Exception, bool> reportFailure)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.GetSettingsViewForNavigation(packageId, requireReplacement, isPackageDisabled, reportFailure);
        var viewId = GetSettingsViewId(packageId);
        AppRegisteredSettingsView registration;
        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId)
                || !_registeredSettingsViews.TryGetValue(packageId, out var foundRegistration))
            {
                return null;
            }
            registration = foundRegistration;
        }

        if (isPackageDisabled(registration.PackageId))
        {
            return null;
        }

        lock (_syncRoot)
        {
            if (_quarantinedViewIds.Contains(viewId)
                || !_registeredSettingsViews.TryGetValue(packageId, out var currentRegistration)
                || currentRegistration != registration)
            {
                return null;
            }
            if (!requireReplacement && _settingsViewCache.TryGetValue(packageId, out var cachedView))
            {
                return new AppPackageSettingsViewNavigationTarget(cachedView, Candidate: null);
            }
        }

        var cleanup = Cleanup(packageId);
        using var change = cleanup.BeginChange();
        Control control;
        var startupTrace = AppStartupTrace.BeginPackageViewConstruction(
            registration.PackageId,
            viewId,
            _appGenerationId);
        try
        {
            control = registration.Factory();
            startupTrace?.Complete();
        }
        catch (Exception ex)
        {
            startupTrace?.Fail(ex);
            if (!AppPackageUiFaultPolicy.IsRecoverable(ex)
                || !reportFailure(registration.PackageId, viewId, ex))
            {
                throw;
            }
            return null;
        }

        lock (_syncRoot)
        {
            if (!_quarantinedViewIds.Contains(viewId)
                && _registeredSettingsViews.TryGetValue(packageId, out var currentRegistration)
                && currentRegistration == registration)
            {
                var candidate = new AppPackageSettingsViewCandidate(this, packageId, registration, control, isPackageDisabled);
                _settingsCandidates.Add(candidate);
                return new AppPackageSettingsViewNavigationTarget(control, candidate);
            }
        }
        cleanup.ReleaseAsync(control);
        return null;
    }

    internal bool PromoteSettingsViewCandidate(AppPackageSettingsViewCandidate candidate)
    {
        if (!ReferenceEquals(candidate.Owner, this)
            || candidate.IsPackageDisabled(candidate.PackageId))
        {
            return false;
        }

        lock (_syncRoot)
        {
            if (candidate.IsCompleted
                || candidate.IsPromoted
                || _quarantinedViewIds.Contains(GetSettingsViewId(candidate.PackageId))
                || !_registeredSettingsViews.TryGetValue(candidate.PackageId, out var registration)
                || !Equals(registration, candidate.Registration))
            {
                return false;
            }

            _settingsViewCache.Remove(candidate.PackageId, out var displacedView);
            _settingsViewCache[candidate.PackageId] = candidate.View;
            candidate.MarkPromoted(displacedView);
            return true;
        }
    }

    internal Task ReleaseSettingsViewCandidateAsync(AppPackageSettingsViewCandidate candidate)
        => _uiDispatcher.CheckAccess() ? ReleaseCandidate(candidate) : _uiDispatcher.InvokeAsync(() => ReleaseCandidate(candidate));

    private Task ReleaseCandidate(AppPackageSettingsViewCandidate candidate)
    {
        Control? controlToDispose;
        lock (_syncRoot)
        {
            if (!_settingsCandidates.Remove(candidate) || !candidate.TryComplete(out controlToDispose))
                return Task.CompletedTask;
        }
        if (controlToDispose is null) return Task.CompletedTask;
        var cleanup = Cleanup(candidate.PackageId);
        using var change = cleanup.BeginChange();
        return cleanup.ReleaseAsync(controlToDispose);
    }

    internal bool TryQuarantineView(
        string packageId,
        string viewId,
        out bool newlyQuarantined)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.TryQuarantineView(packageId, viewId, out newlyQuarantined);
        lock (_syncRoot)
        {
            var isRegisteredView = _registeredViews.TryGetValue(viewId, out var registeredView)
                && string.Equals(
                    registeredView.PackageId,
                    packageId,
                    StringComparison.OrdinalIgnoreCase);
            var isRegisteredSettingsView = string.Equals(
                    viewId,
                    GetSettingsViewId(packageId),
                    StringComparison.OrdinalIgnoreCase)
                && _registeredSettingsViews.ContainsKey(packageId);
            if (!isRegisteredView && !isRegisteredSettingsView)
            {
                newlyQuarantined = false;
                return false;
            }

            newlyQuarantined = _quarantinedViewIds.Add(viewId);
            return true;
        }
    }

    internal bool IsViewQuarantined(string packageId, string viewId)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.IsViewQuarantined(packageId, viewId);
        lock (_syncRoot)
        {
            if (!_quarantinedViewIds.Contains(viewId))
            {
                return false;
            }

            return _registeredViews.TryGetValue(viewId, out var registeredView)
                    && string.Equals(
                        registeredView.PackageId,
                        packageId,
                        StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    viewId,
                    GetSettingsViewId(packageId),
                    StringComparison.OrdinalIgnoreCase)
                    && _registeredSettingsViews.ContainsKey(packageId);
        }
    }

    public void RemoveCachedViews(string packageId)
    {
        if (RetainedPackage(packageId) is { } retained) retained.RemoveCachedViews(packageId);
        else ReleasePackageViews(packageId, unregister: false);
    }

    public async Task<bool> RemoveCachedViewsAsync(
        string packageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (RetainedPackage(packageId) is { } retained) return await retained.RemoveCachedViewsAsync(packageId, cancellationToken);
        return (await ReleasePackageViewsAsync(packageId, unregister: false)).CleanupProven;
    }

    public bool RemoveCachedView(string viewId)
    {
        if (RetainedView(viewId) is { } retained) return retained.RemoveCachedView(viewId);
        return GetPackageId(viewId) is { } packageId && RemoveCachedView(packageId, viewId);
    }

    internal bool IsWebView(string viewId)
    {
        if (RetainedView(viewId) is { } retained) return retained.IsWebView(viewId);
        lock (_syncRoot) return _registeredViews.TryGetValue(viewId, out var view) && view.IsWebView;
    }

    internal async Task<bool> RemoveCachedViewAndDrainAsync(string viewId)
    {
        if (RetainedView(viewId) is { } retained) return await retained.RemoveCachedViewAndDrainAsync(viewId);
        if (GetPackageId(viewId) is not { } packageId) return false;
        AppWebPackageViewControl? web;
        lock (_syncRoot) web = _viewCache.GetValueOrDefault(viewId) as AppWebPackageViewControl;
        var removed = await RemoveCachedViewAsync(packageId, viewId, CancellationToken.None);
        if (web is not null) await web.DisposeAsync();
        return removed;
    }

    internal bool RemoveCachedView(string packageId, string viewId)
    {
        if (RetainedPackage(packageId) is { } retained) return retained.RemoveCachedView(packageId, viewId);
        var removed = new List<Control>();
        lock (_syncRoot)
        {
            if (_registeredViews.TryGetValue(viewId, out var registeredView)
                && string.Equals(
                    registeredView.PackageId,
                    packageId,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (_viewCache.Remove(viewId, out var view)) removed.Add(view);
            }
            else if (string.Equals(
                    viewId,
                    GetSettingsViewId(packageId),
                    StringComparison.OrdinalIgnoreCase)
                && _registeredSettingsViews.ContainsKey(packageId))
            {
                TakeSettingsViews(packageId, removed);
            }
            else
            {
                return false;
            }
        }

        ReleaseViews(packageId, removed);
        return removed.Count > 0;
    }

    internal async Task<bool> RemoveCachedViewAsync(
        string packageId,
        string viewId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (RetainedPackage(packageId) is { } retained) return await retained.RemoveCachedViewAsync(packageId, viewId, cancellationToken);
        return _uiDispatcher.CheckAccess() ? await RemoveAsync() : await _uiDispatcher.InvokeAsync(RemoveAsync);

        async Task<bool> RemoveAsync()
        {
            var removed = RemoveCachedView(packageId, viewId);
            await DrainAsync(packageId);
            return removed;
        }
    }

    public IReadOnlyList<string> UnregisterPackage(string packageId)
        => RetainedPackage(packageId) is { } retained ? retained.UnregisterPackage(packageId)
            : ReleasePackageViews(packageId, unregister: true);

    // Include unpromoted candidates and displaced settings controls still owned
    // by a navigation. Its finally block may run after the package retires.
    private void TakeSettingsViews(string packageId, List<Control> removed)
    {
        if (_settingsViewCache.Remove(packageId, out var cached)) removed.Add(cached);
        foreach (var candidate in _settingsCandidates.Where(item => string.Equals(item.PackageId, packageId, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _settingsCandidates.Remove(candidate);
            if (candidate.TryComplete(out var view) && view is not null) removed.Add(view);
        }
    }

    private string[] ReleasePackageViews(string packageId, bool unregister)
    {
        var controlsToDispose = new List<Control>();
        string[] removedViewIds;
        lock (_syncRoot)
        {
            removedViewIds = _viewIdsByPackageId.TryGetValue(packageId, out var viewIds) ? viewIds.ToArray() : [];
            foreach (var viewId in removedViewIds)
            {
                if (unregister)
                {
                    _registeredViews.Remove(viewId);
                    _quarantinedViewIds.Remove(viewId);
                }
                if (_viewCache.Remove(viewId, out var cachedView))
                {
                    controlsToDispose.Add(cachedView);
                }
            }

            TakeSettingsViews(packageId, controlsToDispose);
            if (unregister)
            {
                _registeredSettingsViews.Remove(packageId);
                _settingsViewPackagesById.Remove(packageId);
                _viewIdsByPackageId.Remove(packageId);
                _quarantinedViewIds.Remove(GetSettingsViewId(packageId));
            }
        }

        // The view registration itself is gone. Notify its lease before the
        // ordinary control disposer submits a reset for a possible reopen.
        if (unregister)
        {
            foreach (var view in controlsToDispose.OfType<AppWebPackageViewControl>()) view.Browser.PreventReuse();
        }
        ReleaseViews(packageId, controlsToDispose);
        return removedViewIds;
    }

    public async Task<IReadOnlyList<string>> UnregisterPackageAsync(string packageId, CancellationToken cancellationToken)
        => (await UnregisterPackageWithOutcomeAsync(packageId, cancellationToken)
            .ConfigureAwait(false)).RemovedViewIds;

    internal async Task<AppPackageViewUnregistrationResult> UnregisterPackageWithOutcomeAsync(
        string packageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (RetainedPackage(packageId) is { } retained) return await retained.UnregisterPackageWithOutcomeAsync(packageId, cancellationToken);
        return await ReleasePackageViewsAsync(packageId, unregister: true);
    }

    private Task<AppPackageViewUnregistrationResult> ReleasePackageViewsAsync(string packageId, bool unregister)
    {
        return _uiDispatcher.CheckAccess() ? ReleaseAsync() : _uiDispatcher.InvokeAsync(ReleaseAsync);

        async Task<AppPackageViewUnregistrationResult> ReleaseAsync()
        {
            var ids = ReleasePackageViews(packageId, unregister);
            return new(ids, await DrainAsync(packageId));
        }
    }

    private void TrackPackageViewId(string packageId, string viewId)
    {
        if (!_viewIdsByPackageId.TryGetValue(packageId, out var viewIds))
        {
            viewIds = [];
            _viewIdsByPackageId[packageId] = viewIds;
        }

        if (!viewIds.Contains(viewId, StringComparer.OrdinalIgnoreCase))
        {
            viewIds.Add(viewId);
        }
    }

    private static string GetSettingsViewId(string packageId) => $"settings:{packageId}";

    private void ReleaseViews(string packageId, List<Control> controls)
    {
        if (controls.Count == 0) return;
        var cleanup = Cleanup(packageId);
        using var change = cleanup.BeginChange();
        foreach (var control in controls) cleanup.ReleaseAsync(control);
    }

    private AppPackageViewCleanup Cleanup(string packageId)
    {
        if (!_cleanup.TryGetValue(packageId, out var cleanup))
            _cleanup.Add(packageId, cleanup = new());
        return cleanup;
    }

    private Task<bool> DrainAsync(string packageId)
        => _cleanup.GetValueOrDefault(packageId)?.DrainAsync() ?? Task.FromResult(true);

    private sealed record AppRegisteredPackageView(
        Func<Control> Factory,
        string PackageId,
        PackageViewRegistration Registration,
        bool IsWebView = false);

    private sealed record AppRegisteredSettingsView(Func<Control> Factory, string PackageId);
}

internal sealed record AppPackageSettingsViewNavigationTarget(
    Control View,
    AppPackageSettingsViewCandidate? Candidate);

internal sealed class AppPackageSettingsViewCandidate(
    AppPackageViewRegistry owner,
    string packageId,
    object registration,
    Control view,
    Func<string, bool> isPackageDisabled) : IAsyncDisposable
{
    private Control? _displacedView;
    private bool _promoted;
    private bool _completed;

    internal AppPackageViewRegistry Owner { get; } = owner;
    internal string PackageId { get; } = packageId;
    internal object Registration { get; } = registration;
    internal Control View { get; } = view;
    internal Func<string, bool> IsPackageDisabled { get; } = isPackageDisabled;
    internal bool IsCompleted => _completed;
    internal bool IsPromoted => _promoted;

    public bool Promote() => Owner.PromoteSettingsViewCandidate(this);

    internal void MarkPromoted(Control? displacedView)
    {
        _promoted = true;
        _displacedView = displacedView;
    }

    internal bool TryComplete(out Control? controlToDispose)
    {
        if (_completed)
        {
            controlToDispose = null;
            return false;
        }

        _completed = true;
        controlToDispose = _promoted ? _displacedView : View;
        _displacedView = null;
        return true;
    }

    public ValueTask DisposeAsync() => new(Owner.ReleaseSettingsViewCandidateAsync(this));
}
