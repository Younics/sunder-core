using Sunder.Runtime.Contracts;
using Sunder.Registry.Contracts;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Notifications;

namespace Sunder.App.Services;

public sealed class PackageUpdateStartupCheckService(
    IBackgroundTaskQueue backgroundTasks,
    IRuntimeApiClientFactory runtimeApiClientFactory,
    IPackageNotificationService notificationService,
    Func<Uri, IRegistryPackageBrowseClient>? createRegistryClient = null)
{
    internal const string GroupKey = "sunder.package-update-check";
    private const string SourceMetadataKey = "sunder.packageUpdateCheck";

    private readonly IBackgroundTaskQueue _backgroundTasks = backgroundTasks;
    private readonly IRuntimeApiClientFactory _runtimeApiClientFactory = runtimeApiClientFactory;
    private readonly IPackageNotificationService _notificationService = notificationService;
    private readonly Func<Uri, IRegistryPackageBrowseClient> _createRegistryClient = createRegistryClient ?? (origin => new RegistryApiClient(origin));
    internal event Action? ResultsChanged;
    private volatile RuntimePackageUpdateObservation[] _results = [];
    private long _lastCheckTicks;
    private long _catalogRevision;
    private readonly object _enqueueGate = new();
    internal string? LastError { get; private set; }

    internal IReadOnlyList<RuntimePackageUpdateObservation> ForInstalled(IReadOnlyList<InstalledPackageDescriptor> packages)
        => _results.Where(entry => packages.Any(package => package.PackageId == entry.PackageId
            && package.Version == entry.CurrentVersion && package.Provenance == entry.Provenance
            && package.InstalledAtUtc == entry.InstalledAtUtc)).ToArray();

    internal void CheckOnOpen()
    {
        if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastCheckTicks) > TimeSpan.FromMinutes(2).Ticks)
            EnqueueCheck(notify: false);
    }

    public BackgroundTaskSnapshot EnqueueStartupCheck()
        => EnqueueCheck(notify: true);

    internal BackgroundTaskSnapshot EnqueueCheck(bool notify)
        => EnqueueCheck(notify, invalidate: false);

    internal void CatalogChanged() => EnqueueCheck(notify: false, invalidate: true);

    private BackgroundTaskSnapshot EnqueueCheck(bool notify, bool invalidate)
    {
        lock (_enqueueGate)
        {
            var active = _backgroundTasks.ListTasks(GroupKey).Where(task => task.IsActive).ToArray();
            if (invalidate)
            {
                _catalogRevision++;
                _results = [];
                Interlocked.Exchange(ref _lastCheckTicks, 0);
            }
            // A running observation can precede a commit. Queue one successor;
            // multiple changes before it starts are covered by the same fresh read.
            var coalesced = active.FirstOrDefault(task => !invalidate || task.State == BackgroundTaskState.Queued);
            return coalesced ?? _backgroundTasks.Enqueue(new BackgroundTaskRequest(
                "Check package updates",
                GroupKey,
                BackgroundTaskIndicator.Hidden,
                BackgroundTaskConcurrencyMode.SequentialWithinGroup,
                CanCancel: false,
                context => CheckForPackageUpdatesAsync(context, notify),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [SourceMetadataKey] = bool.TrueString,
                }));
        }
    }

    private async Task CheckForPackageUpdatesAsync(BackgroundTaskContext context, bool notify)
    {
        long revision;
        lock (_enqueueGate) revision = _catalogRevision;
        try
        {
            context.ReportProgress(0, "Checking installed packages...");
            using var runtimeApiClient = _runtimeApiClientFactory.CreateClient<IRuntimePackageUpdateClient>();
            var host = await runtimeApiClient.DiscoverPackageUpdatesAsync(context.CancellationToken).ConfigureAwait(false);
            var results = host ?? await CheckLegacyHostAsync(runtimeApiClient, context.CancellationToken).ConfigureAwait(false);
            lock (_enqueueGate)
            {
                if (revision != _catalogRevision) return;
                _results = results.ToArray();
                LastError = null;
                Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            }
            ResultsChanged?.Invoke();
            var updateCount = results.Count(item => item.AvailableVersion is not null);
            if (notify && updateCount > 0)
            {
                await _notificationService.PublishAsync(
                    new PackageNotificationRequest("Package updates available", FormatUpdateNotificationMessage(updateCount),
                        PackageNotificationDisplayMode.ToastAndTray, PackageNotificationSeverity.Information), context.CancellationToken).ConfigureAwait(false);
            }
            context.ReportProgress(100, results.Count == 0 ? "No installed packages." : $"{updateCount} update(s) available. See individual packages for details.");
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppSessionLog.WriteError("Sunder startup package update check failed.", ex);
            lock (_enqueueGate)
            {
                if (revision != _catalogRevision) return;
                LastError = $"Could not check for updates: {ex.Message}";
                _results = [];
            }
            ResultsChanged?.Invoke();
            context.ReportProgress(100, LastError);
        }
    }

    private async Task<IReadOnlyList<RuntimePackageUpdateObservation>> CheckLegacyHostAsync(IRuntimePackageUpdateClient client, CancellationToken token)
    {
        var installedPackages = await client.GetInstalledPackagesAsync(token).ConfigureAwait(false);
        var observations = new List<RuntimePackageUpdateObservation>();
        await foreach (var request in InstalledPackageUpdateRequestBuilder.BuildAsync(installedPackages, _createRegistryClient, token).ConfigureAwait(false))
        {
            var plan = await client.ResolveRegistryPackagePlanAsync(request, token).ConfigureAwait(false);
            foreach (var root in request.Packages)
            {
                var package = installedPackages.Single(item => item.PackageId == root.PackageId);
                var target = plan.Success ? plan.Items.FirstOrDefault(item => item.PackageId == root.PackageId && item.CurrentVersion == package.Version
                    && item.ActionKind == RegistryPackageActionKinds.PackageUpdate && item.Version != package.Version)?.Version : null;
                observations.Add(new(package.PackageId, package.Version, package.InstalledAtUtc, package.Provenance, target,
                    target is not null && package.Provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag,
                    plan.Success ? target is null ? "Up to date." : "Update available." : "Could not check for updates."));
            }
        }
        return observations;
    }

    private static string FormatUpdateNotificationMessage(int updateCount)
        => updateCount == 1
            ? "1 installed package can be updated. Open Packages to review and update."
            : $"{updateCount} installed packages can be updated. Open Packages to review and update.";
}
