using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

public sealed partial class PackageViewHostService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> _cooperativelyRetired = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, ActivationRegistration> _activations = new();

    // Retirement authority must outlive presentation replacement and GC. Keep
    // the actual owner until its exact local drain and Host ack are proven.
    private sealed record ActivationRegistration(AppPackageGeneration Group, RuntimePackagePolicySubject? InstalledSubject, Task Ready)
    {
        internal SemaphoreSlim RetirementGate { get; } = new(1, 1);
    }

    private void RegisterActivation(AppPackageGeneration group, PackageUiSnapshotDescriptor source, Task ready)
    {
        foreach (var prior in _activations)
            if (prior.Value.Ready.IsCompletedSuccessfully && prior.Value.Group.ActivePackages is [var package]
                && prior.Value.Group.Composition.HasAcknowledgedRetirement(package.PackageId))
            {
                _cooperativelyRetired.TryAdd(prior.Key, package.PackageId);
                _activations.TryRemove(prior);
            }
        // The loaded handle can already be gone when a cancelled caller rejoins
        // the drain. Installed activations can only be retained for this subject.
        var installed = source.SourceKind == PackageSourceKind.Installed ? source.PolicySubject : null;
        if (!_activations.TryAdd(group.Composition.ActivationOwnerId, new(group, installed, ready)))
            throw new InvalidOperationException("An App activation owner was reused.");
    }

    // The caller may be a package owner's DI disposer while the generation gate is
    // held. Exact activation retirement joins the activation's own drain instead of
    // re-entering presentation publication. Host commit remains the graph authority.
    internal async Task RetireActivationsAsync(IReadOnlyList<RuntimeAppActivationRetirementRequirement> requirements, CancellationToken token)
    {
        var local = requirements.Where(_packagePolicy.OwnsRetirement).DistinctBy(item => item.AppActivationId).ToArray();
        foreach (var requirement in local)
            AppPackageLoadAdmission.RequireOutsideCleanup(requirement.AppActivationId);

        AppPackageActivationCleanupUnprovenException? failure = null;
        foreach (var requirement in local)
        {
            token.ThrowIfCancellationRequested();
            if (_packagePolicy.HasRetiredActivation(requirement)) continue;
            _activations.TryGetValue(requirement.AppActivationId, out var registration);
            if (_cooperativelyRetired.TryGetValue(requirement.AppActivationId, out var retiredPackage))
            {
                if (retiredPackage != requirement.Package.PackageId) throw new InvalidDataException("Retirement package identity differs.");
                continue;
            }
            if (registration is null)
                throw new InvalidOperationException("The requested App activation has no local retirement proof.");
            if (registration.Group.ActivePackages is not [var owner] || owner.PackageId != requirement.Package.PackageId)
                throw new InvalidOperationException("The requested App activation has no matching local owner.");
            await registration.RetirementGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_cooperativelyRetired.ContainsKey(requirement.AppActivationId)) continue;
                if (_unprovenRetirements.ContainsKey(requirement.AppActivationId))
                {
                    failure ??= new(requirement.Package.PackageId);
                    continue;
                }
                await registration.Ready.WaitAsync(token).ConfigureAwait(false);
                if (_packagePolicy.HasRetiredActivation(requirement)) continue;
                await RetireActivationAsync(registration.Group, requirement, token).ConfigureAwait(false);
                _cooperativelyRetired.TryAdd(requirement.AppActivationId, requirement.Package.PackageId);
                _activations.TryRemove(requirement.AppActivationId, out _);
                AppSessionLog.WriteInfo($"Retired App activation '{requirement.AppActivationId}' for '{owner.PackageId}' "
                    + $"({(requirement.StageId is { } stageId ? $"package stage '{stageId}'" : "required provider unavailable")}, cleanup and Host acknowledgement confirmed).",
                    visibleInDeveloperLog: false);
            }
            catch (AppPackageActivationCleanupUnprovenException error)
            {
                failure ??= error;
                if (_unprovenRetirements.TryAdd(requirement.AppActivationId, requirement.Package.PackageId))
                    await _uiDispatcher.InvokeAsync(() => ReportUnprovenRetirement(requirement, error)).ConfigureAwait(false);
            }
            finally { registration.RetirementGate.Release(); }
        }
        if (failure is not null) throw failure;
    }

    private async Task RetireActivationAsync(AppPackageGeneration group, RuntimeAppActivationRetirementRequirement requirement, CancellationToken token)
    {
        var packageId = requirement.Package.PackageId;
        using var stateHandoff = group.Composition.BeginDataHandoff();
        try { await stateHandoff.Drained.WaitAsync(AppShutdownBudgets.GenerationRetirement, token).ConfigureAwait(false); }
        catch (Exception error) when (stateHandoff.Drained.IsFaulted && AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // A completed but unacknowledged write cannot be handed to a replacement.
            await FenceAndDetachAsync().ConfigureAwait(false);
            throw new AppPackageActivationCleanupUnprovenException(packageId, error);
        }
        await FenceAndDetachAsync().ConfigureAwait(false);
        stateHandoff.Commit();
        await group.Composition.ViewFacade.CancelPackageViewOperationsAsync(packageId).WaitAsync(token).ConfigureAwait(false);
        await group.Composition.RetireForOwnerReleaseAsync(packageId, token).ConfigureAwait(false);

        Task FenceAndDetachAsync() => _uiDispatcher.InvokeAsync(() => _generationPublisher.FenceActivationForRetirement(group, () =>
        {
            bool detached = true;
            foreach (var boundary in SnapshotActivationBoundaries(requirement.AppActivationId))
            {
                boundary.Release();
                detached &= boundary.CleanupOutcome == AppPackageUiCleanupOutcome.Proven;
            }
            if (!detached) throw new AppPackageActivationCleanupUnprovenException(packageId);
        }), token);
    }

    private Sunder.App.Views.Controls.HostedPackageViewBoundary[] SnapshotActivationBoundaries(Guid activationId)
    {
        lock (_boundarySyncRoot)
        {
            // Select inside the publication fence: presentation generations may have
            // changed while this exact activation's preparation/drain was awaited.
            return _boundariesByGeneration.Values.SelectMany(items => items)
                .Select(reference => reference.TryGetTarget(out var boundary) ? boundary : null)
                .OfType<Sunder.App.Views.Controls.HostedPackageViewBoundary>()
                .Where(boundary => boundary.ActivationOwnerId == activationId).Distinct().ToArray();
        }
    }
}
