using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

public sealed partial class PackageViewHostService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _availabilityNotices = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _unprovenRetirements = new();
    internal IReadOnlyCollection<string> UnprovenRetirementPackages => _unprovenRetirements.Values.ToArray();

    private void ReportUnprovenRetirement(RuntimeAppActivationRetirementRequirement requirement, Exception error)
    {
        var packageId = requirement.Package.PackageId;
        var displayName = CurrentGeneration.ActivePackages.FirstOrDefault(item => item.PackageId == packageId)?.DisplayName ?? packageId;
        var message = $"{displayName} could not finish closing. Its views are unavailable for this App session. Other packages remain available. See the package’s developer logs for details.";
        AppSessionLog.WriteError($"Stage '{requirement.StageId}': App activation '{requirement.AppActivationId}' remains quarantined without a retirement acknowledgement.",
            error, developerLogScope: DeveloperLogEntryScope.Package, developerLogSource: packageId);
        var notice = _faultNoticeCoordinator.Register(new(packageId, displayName, ContentHash: null, GenerationId: requirement.AppActivationId),
            AppPackageFaultNoticeKind.Package, null, $"{displayName}: cleanup incomplete", message, requirement.AppActivationId.ToString("N"), deferNotification: false);
        if (notice.ShouldPublishImmediately) notice.Incident.Publish();
    }

    internal async Task RetireRequestedActivationsAsync(
        IReadOnlyList<RuntimeAppActivationRetirementRequirement> requirements,
        IAppPackageDevelopmentBackend? developerServices, CancellationToken token)
    {
        foreach (var stage in requirements.Where(_packagePolicy.OwnsRetirement).GroupBy(item => item.StageId, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(stage.Key))
                await _uiDispatcher.InvokeAsync(() =>
                {
                    foreach (var requirement in stage)
                    {
                        if (!_availabilityNotices.TryAdd(requirement.AppActivationId, 0)) continue;
                        var packageId = requirement.Package.PackageId;
                        var displayName = CurrentGeneration.ActivePackages.FirstOrDefault(item => item.PackageId == packageId)?.DisplayName ?? packageId;
                        var reference = Guid.NewGuid().ToString("N");
                        var message = $"{displayName} lost a required Runtime provider. Its UI is being isolated; other packages remain available. "
                            + $"Inspect this package's developer logs and retry after the provider recovers. Reference: {reference}.";
                        AppSessionLog.WriteError(message, developerLogScope: DeveloperLogEntryScope.Package, developerLogSource: packageId);
                        // Availability incidents belong to an activation, not forever
                        // to its unchanged bytes: a later recovered owner may fail anew.
                        var notice = _faultNoticeCoordinator.Register(new(packageId, displayName,
                            ContentHash: null, GenerationId: requirement.AppActivationId), AppPackageFaultNoticeKind.Package,
                            null, $"{displayName}: Runtime provider unavailable", message, reference, deferNotification: false);
                        if (notice.ShouldPublishImmediately) notice.Incident.Publish();
                    }
                }, token).ConfigureAwait(false);
            var cleanupFailed = false;
            try { await RetireActivationsAsync(stage.ToArray(), token).ConfigureAwait(false); }
            catch (AppPackageActivationCleanupUnprovenException)
            {
                // The failed activation stays quarantined and cannot acknowledge this stage.
                cleanupFailed = true;
                if (!string.IsNullOrWhiteSpace(stage.Key) && Recovery is not null)
                {
                    foreach (var request in stage)
                        if (_unprovenRetirements.ContainsKey(request.AppActivationId)
                            && _activations.TryGetValue(request.AppActivationId, out var owner)
                            && owner.InstalledSubject == request.Package)
                            Recovery.RecordFailure(stage.Key, request.Package);
                }
            }
            // Other Apps may still owe this stage an acknowledgement. The shell owns
            // its terminal-status wait; it must not block later retirement requests.
            if (!string.IsNullOrWhiteSpace(stage.Key)) developerServices?.QueueRetirementReconciliation(stage.Key, cleanupFailed);
            else foreach (var requirement in stage.DistinctBy(item => item.AppActivationId))
                developerServices?.QueueAvailabilityReconciliation(requirement.AppActivationId);
        }
    }
}
