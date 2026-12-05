using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Runtime.Host.Services;

internal sealed class LocalExecutionRuntimeBindingSnapshot(
    LocalExecutionRuntimeBindingResolver owner,
    IReadOnlyList<ExecutionRuntimeReceiptV1> receipts,
    DateTimeOffset capturedAtUtc) : IAsyncDisposable
{
    private readonly object _sync = new();
    private List<IAsyncDisposable>? _retentions = [];

    internal IReadOnlyList<ExecutionRuntimeReceiptV1> Receipts => receipts;
    internal DateTimeOffset CapturedAtUtc => capturedAtUtc;

    public Task<IReadOnlyList<InstalledPackageExecutionRuntimeBindingRecord>> ResolveInstalledAsync(
        SunderPackageManifest manifest,
        CancellationToken cancellationToken,
        IReadOnlyList<SunderPackageTargetKey>? acquiredTargets = null)
        => owner.ResolveInstalledAsync(this, manifest, receipts, capturedAtUtc, cancellationToken, acquiredTargets);

    internal void Adopt(ResolvedEphemeralExecutionRuntimeBinding binding)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_retentions is null, this);
            _retentions.Add(binding);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<IAsyncDisposable>? retained;
        lock (_sync)
        {
            retained = _retentions;
            _retentions = null;
        }
        if (retained is null)
        {
            return;
        }
        for (var index = retained.Count - 1; index >= 0; index--)
        {
            await retained[index].DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class LocalExecutionRuntimeBindingResolver(
    ExecutionRuntimeStore store,
    TimeProvider timeProvider) : IEphemeralExecutionRuntimeBindingResolver
{
    internal async Task<ExecutionRuntimeReceiptV1> VerifyKeptBindingAsync(
        InstalledPackageExecutionRuntimeBindingRecord binding, CancellationToken token)
    {
        var identity = ExecutionRuntimeIdentity.FromContract(binding.Runtime);
        var receipt = await store.GetReceiptAsync(identity, token).ConfigureAwait(false);
        if (receipt is null || !RuntimePackageExecutionRuntimeBinding.FromInstalled(binding).MatchesReceipt(receipt)
            || !(await store.VerifyAsync(identity, false, token).ConfigureAwait(false)).Healthy)
            throw new RuntimeExecutionRuntimeException(ExecutionRuntimeErrorCodes.Unhealthy,
                "Repair the exact committed runtime of the kept package before continuing.");
        return receipt;
    }

    internal async Task<ExecutionRuntimeReceiptV1?> FindHealthyAsync(
        RuntimeExecutionRuntimeRequirement requirement,
        string rid,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        ArgumentException.ThrowIfNullOrWhiteSpace(rid);
        var receipts = await store.ListReceiptsAsync(cancellationToken).ConfigureAwait(false);
        return await FindHealthyAsync(requirement, rid, receipts, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<InstalledNodeLauncher?> ReserveInstalledNodeAsync(
        ExecutionRuntimeLeaseOwner owner, string rid, CancellationToken cancellationToken)
    {
        var receipts = await store.ListReceiptsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var major in SunderToolchainPolicy.NodeRuntimeMajors.OrderDescending())
        {
            var requirement = new RuntimeExecutionRuntimeRequirement(SunderPackageFormat.NodeExecutionRuntimeId,
                $">={major}.0.0 <{major + 1}.0.0", SunderPackageFormat.NodeWorkerModuleAbi);
            foreach (var candidate in MatchingReceipts(requirement, rid, receipts))
            {
                // Bridge verification to the durable, content-specific reservation. GC may have
                // removed this receipt since enumeration; never hand a Worker the stale path.
                await using var pin = await store.RetainAsync(new(Identity: candidate.Identity), cancellationToken)
                    .ConfigureAwait(false);
                var current = await store.GetReceiptAsync(candidate.Identity, cancellationToken).ConfigureAwait(false);
                if (current?.ContentIdentity != candidate.ContentIdentity
                    || !(await store.VerifyAsync(candidate.Identity, deep: false, cancellationToken).ConfigureAwait(false)).Healthy)
                    continue;

                var (root, launcher) = store.Layout.GetLaunchPaths(candidate);
                var lease = await store.ReserveProcessLeaseAsync(owner, candidate.ContentIdentity, root, launcher,
                    candidate.Identity, cancellationToken).ConfigureAwait(false);
                return new InstalledNodeLauncher(launcher, lease);
            }
        }
        return null;
    }

    internal async Task<ResolvedEphemeralExecutionRuntimeBinding> ResolveInstallationRequirementAsync(
        SunderPackageTargetKey target,
        SunderPackageExecutionRuntimeManifest requirement,
        CancellationToken token)
    {
        await using var snapshot = await CaptureAsync(token).ConfigureAwait(false);
        return await ResolveTargetAsync(target, requirement, snapshot.Receipts, snapshot.CapturedAtUtc, token)
            .ConfigureAwait(false);
    }

    public async Task<LocalExecutionRuntimeBindingSnapshot> CaptureAsync(
        CancellationToken cancellationToken = default)
    {
        var receipts = await store.ListReceiptsAsync(cancellationToken).ConfigureAwait(false);
        return new LocalExecutionRuntimeBindingSnapshot(
            this,
            receipts,
            timeProvider.GetUtcNow().ToUniversalTime());
    }

    public async Task<ResolvedEphemeralExecutionRuntimeBinding> ResolveEphemeralBindingAsync(
        SunderPackageTargetKey targetKey,
        SunderPackageTargetManifest target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        await using var snapshot = await CaptureAsync(cancellationToken).ConfigureAwait(false);
        return await ResolveTargetAsync(
                targetKey,
                target.ExecutionRuntime
                ?? throw new InvalidDataException(
                    $"Development target '{targetKey}' does not declare an execution-runtime requirement."),
                snapshot.Receipts,
                snapshot.CapturedAtUtc,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<InstalledPackageExecutionRuntimeBindingRecord>> ResolveInstalledAsync(
        LocalExecutionRuntimeBindingSnapshot snapshot,
        SunderPackageManifest manifest,
        IReadOnlyList<ExecutionRuntimeReceiptV1> receipts,
        DateTimeOffset resolvedAtUtc,
        CancellationToken cancellationToken,
        IReadOnlyList<SunderPackageTargetKey>? acquiredTargets = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(manifest);
        var currentRid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var targets = (manifest.Targets ?? [])
            .Where(target => target?.ExecutionRuntime is not null
                             && string.Equals(target.Rid, currentRid, StringComparison.Ordinal)
                             && InstalledPackageProjection.Includes(acquiredTargets, target.Role, target.Rid))
            .Select(static target => target!)
            .OrderBy(static target => target.Role, StringComparer.Ordinal)
            .ThenBy(static target => target.Rid, StringComparer.Ordinal)
            .ToArray();
        var bindings = new List<InstalledPackageExecutionRuntimeBindingRecord>(targets.Length);
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetKey = new SunderPackageTargetKey(target.Role!, target.Rid!);
            var resolved = await ResolveTargetAsync(
                    targetKey,
                    target.ExecutionRuntime!,
                    receipts,
                    resolvedAtUtc,
                    cancellationToken)
                .ConfigureAwait(false);
            try
            {
                snapshot.Adopt(resolved);
            }
            catch
            {
                await resolved.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var binding = resolved.Binding;
            bindings.Add(new InstalledPackageExecutionRuntimeBindingRecord(
                binding.Role,
                binding.Rid,
                binding.Requirement,
                binding.Runtime,
                binding.InstalledArtifact,
                binding.ResolvedAtUtc));
        }
        return Array.AsReadOnly(bindings.ToArray());
    }

    private async Task<ExecutionRuntimeReceiptV1?> FindHealthyAsync(
        RuntimeExecutionRuntimeRequirement requirement,
        string rid,
        IReadOnlyList<ExecutionRuntimeReceiptV1> receipts,
        CancellationToken cancellationToken)
    {
        foreach (var receipt in MatchingReceipts(requirement, rid, receipts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var verification = await store.VerifyAsync(receipt.Identity, deep: false, cancellationToken).ConfigureAwait(false);
            if (verification.Healthy)
            {
                return receipt;
            }
        }

        return null;
    }

    private static IEnumerable<ExecutionRuntimeReceiptV1> MatchingReceipts(
        RuntimeExecutionRuntimeRequirement requirement, string rid, IReadOnlyList<ExecutionRuntimeReceiptV1> receipts)
        => receipts
            .Where(receipt => string.Equals(receipt.Identity.RuntimeId, requirement.RuntimeId, StringComparison.Ordinal)
                              && OfficialRuntimeSourcePolicy.EligibleVersion(receipt.Identity.SourceId, receipt.Identity.VendorVersion)
                              && string.Equals(receipt.Identity.Rid, rid, StringComparison.Ordinal)
                              && string.Equals(receipt.Identity.ModuleAbi, requirement.ModuleAbi, StringComparison.Ordinal)
                              && PackageVersionRange.IsSatisfiedBy(receipt.Identity.VendorVersion, requirement.VersionRange))
            .OrderByDescending(static receipt => SemanticVersion.Parse(receipt.Identity.VendorVersion))
            .ThenBy(static receipt => receipt.Identity.VendorChecksumDigest, StringComparer.Ordinal);

    private async Task<ResolvedEphemeralExecutionRuntimeBinding> ResolveTargetAsync(
        SunderPackageTargetKey targetKey,
        SunderPackageExecutionRuntimeManifest requirement,
        IReadOnlyList<ExecutionRuntimeReceiptV1> receipts,
        DateTimeOffset resolvedAtUtc,
        CancellationToken cancellationToken)
    {
        var contractRequirement = new RuntimeExecutionRuntimeRequirement(
            requirement.Id!,
            requirement.VersionRange!,
            requirement.ModuleAbi!);
        var receipt = await FindHealthyAsync(contractRequirement, targetKey.Rid, receipts, cancellationToken)
            .ConfigureAwait(false);
        if (receipt is null)
        {
            var requirementText = $"{requirement.Id} {requirement.VersionRange} {requirement.ModuleAbi}";
            var ensureCommand = $"sunder runtime ensure {requirement.Id} '{requirement.VersionRange}' {requirement.ModuleAbi}";
            throw new InvalidDataException(
                $"{ExecutionRuntimeErrorCodes.Missing}: no healthy installed official execution runtime satisfies target '{targetKey}' requirement '{requirementText}'. Run \"{ensureCommand}\", then retry.");
        }

        var retention = await store.RetainAsync(
                new ExecutionRuntimeRetention(Identity: receipt.Identity),
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return new ResolvedEphemeralExecutionRuntimeBinding(
                new RuntimePackageExecutionRuntimeBinding(
                    targetKey.Role,
                    targetKey.Rid,
                    contractRequirement,
                    receipt.Identity.ToContract(),
                    receipt.InstalledArtifact,
                    resolvedAtUtc),
                retention);
        }
        catch
        {
            await retention.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
