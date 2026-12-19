using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;

namespace Sunder.App.Services;

internal enum PackageOperationKind
{
    InstallMarketplace,
    UpdateMarketplace,
    AdoptRegistrySource,
    UpdateAll,
    InstallLocal,
    Enable,
    Disable,
    Uninstall,
}

internal sealed record PackageOperationMetadata(
    string? PackageId,
    PackageOperationKind Kind,
    string DisplayName)
{
    public IReadOnlyList<string> PackageIds { get; init; } = PackageId is null ? [] : [PackageId];
    private const string OperationMetadataKey = "sunder.packageOperation";
    private const string PackageIdMetadataKey = "packageId";
    private const string KindMetadataKey = "kind";
    private const string DisplayNameMetadataKey = "displayName";

    public static bool TryCreate(IReadOnlyDictionary<string, string> metadata, out PackageOperationMetadata operationMetadata)
    {
        if (metadata.TryGetValue(OperationMetadataKey, out var operationMarker)
            && bool.TryParse(operationMarker, out var isPackageOperation)
            && isPackageOperation
            && metadata.TryGetValue(KindMetadataKey, out var kindValue)
            && Enum.TryParse<PackageOperationKind>(kindValue, ignoreCase: true, out var kind)
            && metadata.TryGetValue(DisplayNameMetadataKey, out var displayName))
        {
            operationMetadata = new PackageOperationMetadata(
                metadata.TryGetValue(PackageIdMetadataKey, out var packageId) && !string.IsNullOrWhiteSpace(packageId) ? packageId : null,
                kind,
                displayName)
            {
                PackageIds = metadata.TryGetValue("sunder.installationMembers", out var members)
                    ? members.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    : metadata.TryGetValue(PackageIdMetadataKey, out var member) ? [member] : [],
            };
            return true;
        }

        operationMetadata = null!;
        return false;
    }

    public IReadOnlyDictionary<string, string> ToMetadata()
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [OperationMetadataKey] = bool.TrueString,
            [KindMetadataKey] = Kind.ToString(),
            [DisplayNameMetadataKey] = DisplayName,
            ["sunder.installationMembers"] = string.Join('\n', PackageIds),
        };

        if (!string.IsNullOrWhiteSpace(PackageId))
        {
            metadata[PackageIdMetadataKey] = PackageId;
        }
        return metadata;
    }
}

internal sealed class PackageOperationChangedEventArgs(BackgroundTaskSnapshot snapshot) : EventArgs
{
    public BackgroundTaskSnapshot Snapshot { get; } = snapshot;

    public PackageOperationMetadata Metadata => PackageOperationMetadata.TryCreate(Snapshot.Metadata, out var metadata)
        ? metadata
        : throw new InvalidOperationException("Background task is not a package operation.");
}

internal sealed partial class PackageOperationService : IPackageOperationExecutor, IDisposable
{
    public const string PackageStoreGroupKey = "package-store";
    private static readonly TimeSpan DefaultPresentationWaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CommitReconciliationTimeout = TimeSpan.FromSeconds(2);
    private readonly BackgroundTaskQueueService _backgroundTasks;
    private readonly IRuntimeApiClientFactory _runtimeApiClientFactory;
    private readonly Func<Uri, IRegistryClient> _createRegistryClient;
    private readonly RegistryPackageInstallService _registryInstallService;
    private readonly PackageOperationFinalizer _operationFinalizer;
    private readonly Func<Sunder.App.ViewModels.LocalPackageInstallConsentViewModel, CancellationToken, Task<bool>>? _confirmLocalPackage;
    private readonly Func<PackageUninstallPlan, CancellationToken, Task<bool>>? _confirmUninstall;
    private readonly object _operationGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly TimeProvider _uploadRetentionClock;
    private volatile bool _disposed;

    public PackageOperationService(
        BackgroundTaskQueueService backgroundTasks,
        IRuntimeApiClientFactory runtimeApiClientFactory,
        Func<RuntimePackageStamp, CancellationToken, Task> waitUntilPresentationAppliedAsync,
        NotificationCenterService notificationCenter,
        RegistryPackageInstallService? registryInstallService = null,
        Func<Uri, IRegistryClient>? registryClientFactory = null,
        Func<RuntimePackageStamp, CancellationToken, Task<PackagePresentationResult>>? waitForPresentationAsync = null,
        TimeSpan? presentationWaitTimeout = null,
        Func<Sunder.App.ViewModels.LocalPackageInstallConsentViewModel, CancellationToken, Task<bool>>? confirmLocalPackage = null,
        TimeProvider? uploadRetentionClock = null,
        Func<PackageUninstallPlan, CancellationToken, Task<bool>>? confirmUninstall = null)
    {
        _backgroundTasks = backgroundTasks;
        _lifetimeToken = _lifetime.Token;
        _uploadRetentionClock = uploadRetentionClock ?? TimeProvider.System;
        _confirmLocalPackage = confirmLocalPackage;
        _confirmUninstall = confirmUninstall;
        _runtimeApiClientFactory = runtimeApiClientFactory;
        _operationFinalizer = new PackageOperationFinalizer(
            waitForPresentationAsync ?? (async (stamp, cancellationToken) =>
            {
                try
                {
                    await waitUntilPresentationAppliedAsync(stamp, cancellationToken).ConfigureAwait(false);
                    return PackagePresentationResult.Applied;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return PackagePresentationResult.Failed(ex.Message, ex);
                }
            }),
            notificationCenter,
            presentationWaitTimeout ?? DefaultPresentationWaitTimeout);
        _registryInstallService = registryInstallService ?? new RegistryPackageInstallService(backgroundTasks: backgroundTasks);
        _createRegistryClient = registryClientFactory ?? (registryUrl => new RegistryApiClient(registryUrl));
        _backgroundTasks.TaskChanged += BackgroundTasks_OnTaskChanged;
    }

    public event EventHandler<PackageOperationChangedEventArgs>? OperationChanged;

    public void Dispose()
    {
        lock (_operationGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
        _backgroundTasks.TaskChanged -= BackgroundTasks_OnTaskChanged;
        GC.SuppressFinalize(this);
    }

    public IReadOnlyList<BackgroundTaskSnapshot> ListOperations()
    {
        ThrowIfDisposed();
        return ListOperationsCore();
    }

    public BackgroundTaskSnapshot? GetActiveOperationForPackage(string packageId)
    {
        ThrowIfDisposed();
        var operation = GetActiveOperationForPackageCore(packageId);
        if (operation is not { State: BackgroundTaskState.Running }
            || operation.Metadata.GetValueOrDefault("sunder.installationPhase") != "package"
            || !PackageOperationMetadata.TryCreate(operation.Metadata, out var metadata)
            || metadata.Kind == PackageOperationKind.InstallLocal) return operation;

        var (batch, package) = _backgroundTasks.ReadRegistryProgress(operation.TaskId, packageId);
        if (batch?.CommitStarted == true)
            return operation with { StatusText = "Finishing…", ProgressPercent = null, CanCancel = false };
        if (batch is { TotalPackages: > 0 } && batch.PreparedPackages == batch.TotalPackages)
            return operation with { StatusText = "Installing", ProgressPercent = null };

        return package switch
        {
            { Phase: RuntimePackageArtifactPhase.Downloading } => operation with
            {
                StatusText = "Downloading",
                ProgressPercent = package.TotalBytes > 0 ? Math.Clamp(100d * package.ReceivedBytes / package.TotalBytes, 0, 100) : null,
            },
            { Phase: RuntimePackageArtifactPhase.Verifying } => operation with { StatusText = "Verifying", ProgressPercent = null },
            { Phase: RuntimePackageArtifactPhase.Ready } => operation with { StatusText = "Ready", ProgressPercent = 100 },
            _ => operation with
            {
                StatusText = batch is { TotalBytes: > 0, Package: null } ? "Downloading" : batch is null ? "Preparing" : "Queued",
                ProgressPercent = null,
            },
        };
    }

    public BackgroundTaskSnapshot? GetActivePackageStoreOperation()
    {
        ThrowIfDisposed();
        return ListOperationsCore().FirstOrDefault(snapshot => snapshot.IsActive);
    }

    public bool CancelOperation(Guid processId)
    {
        ThrowIfDisposed();
        var snapshot = _backgroundTasks.GetTask(processId);
        return snapshot is not null
               && IsPackageOperation(snapshot)
               && _backgroundTasks.Cancel(processId);
    }

    public bool CancelActiveOperationForPackage(string packageId)
    {
        ThrowIfDisposed();
        var operation = GetActiveOperationForPackageCore(packageId);
        return operation is not null && _backgroundTasks.Cancel(operation.TaskId);
    }

    public Task<BackgroundTaskSnapshot?> EnqueueMarketplaceInstallAsync(
        string packageId,
        string displayName,
        Uri registryUrl,
        string? version = null,
        string? tag = "latest",
        CancellationToken cancellationToken = default,
        string? displayedVersion = null, bool allowDowngrade = false, InstalledPackageDescriptor? current = null)
    {
        var kind = current is null ? PackageOperationKind.InstallMarketplace : PackageOperationKind.UpdateMarketplace;
        var action = current is null ? "Install" : allowDowngrade ? "Downgrade" : "Update";
        return QueueRegistryInstallationAsync(packageId, displayName, kind, $"{action} {displayName}", async (client, token) =>
            {
                using var registryClient = _createRegistryClient(registryUrl);
                return await _registryInstallService.PreparePackageAsync(packageId, version, tag, allowDowngrade, false,
                    registryClient, client, token, displayedVersion, current).ConfigureAwait(false);
            }, cancellationToken);
    }

    public Task<BackgroundTaskSnapshot?> EnqueueLocalInstallAsync(
        string packagePath,
        string expectedSha256,
        bool deleteAfterUse)
        => EnqueueLocalInstallAsync(
            packagePath,
            expectedSha256,
            deleteAfterUse,
            capabilityConsent: null);

    public Task<BackgroundTaskSnapshot?> EnqueueLocalInstallAsync(
        string packagePath,
        string expectedSha256,
        bool deleteAfterUse,
        PackageCapabilityConsent? capabilityConsent)
        => EnqueueLocalInstallAsync(new PackageArchiveSelection(packagePath, expectedSha256, deleteAfterUse, capabilityConsent));

    public Task<BackgroundTaskSnapshot?> EnqueueMarketplaceUpdateAsync(
        string packageId,
        string displayName,
        string version,
        CancellationToken cancellationToken = default)
    {
        return QueueRegistryInstallationAsync(packageId, displayName, PackageOperationKind.UpdateMarketplace,
            $"Update {displayName}", (client, token) => _registryInstallService.PrepareUpdateAsync(packageId, client, token, version), cancellationToken);
    }

    public Task<BackgroundTaskSnapshot?> EnqueueRegistrySourceAdoptionAsync(
        string packageId,
        string displayName,
        Uri registryUrl,
        CancellationToken cancellationToken = default)
    {
        return QueueRegistryInstallationAsync(packageId, displayName, PackageOperationKind.AdoptRegistrySource,
            $"Adopt Registry source for {displayName}", (client, token) => _registryInstallService.PrepareAdoptionAsync(packageId, registryUrl, client, token), cancellationToken);
    }

    private async Task<BackgroundTaskSnapshot?> QueueRegistryInstallationAsync(string? packageId, string displayName,
        PackageOperationKind kind, string title,
        Func<IRuntimePackageChangeClient, CancellationToken, Task<PreparedRegistryPackageInstallation?>> prepare,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (packageId is not null && GetActiveOperationForPackageCore(packageId) is { } existing) return existing;
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        var client = _runtimeApiClientFactory.CreateClient<IRuntimePackageChangeClient>();
        var enqueued = false;
        try
        {
            var approved = await prepare(client, preparation.Token).ConfigureAwait(false);
            if (approved is null) return null;
            preparation.Token.ThrowIfCancellationRequested();
            var installation = _registryInstallService.EnqueuePrepared(approved, title, new(packageId, kind, displayName),
                _lifetimeToken, () => { client.Dispose(); return ValueTask.CompletedTask; },
                (context, result) => _operationFinalizer.FinishRegistryOperationAsync(context, result, "Package changes applied", result.Message));
            enqueued = true;
            return installation.PackageJob;
        }
        finally { if (!enqueued) client.Dispose(); }
    }

    public BackgroundTaskSnapshot EnqueueEnable(string packageId, string displayName)
    {
        return EnqueuePackageStoreOperation(
            packageId,
            displayName,
            PackageOperationKind.Enable,
            $"Enable {displayName}",
            canCancel: false,
            async context =>
            {
                context.ReportIndeterminate($"Enabling {displayName}...");
                using var runtimeApiClient = _runtimeApiClientFactory.CreateClient<IRuntimePackageChangeClient>();
                var result = await StageCommitPackageStoreAsync(
                    runtimeApiClient,
                    new PackageStoreStageRequest([new PackageStoreMutationRequest(PackageStoreMutationKind.Enable, packageId)]),
                    context.CancellationToken).ConfigureAwait(false);
                await _operationFinalizer.FinishLocalOperationAsync(context, result, "Package enabled", $"{packageId} was enabled.").ConfigureAwait(false);
            });
    }

    public BackgroundTaskSnapshot EnqueueDisable(string packageId, string displayName)
    {
        return EnqueuePackageStoreOperation(
            packageId,
            displayName,
            PackageOperationKind.Disable,
            $"Disable {displayName}",
            canCancel: false,
            async context =>
            {
                context.ReportIndeterminate($"Disabling {displayName}...");
                using var runtimeApiClient = _runtimeApiClientFactory.CreateClient<IRuntimePackageChangeClient>();
                var result = await StageCommitPackageStoreAsync(
                    runtimeApiClient,
                    new PackageStoreStageRequest([new PackageStoreMutationRequest(PackageStoreMutationKind.Disable, packageId)]),
                    context.CancellationToken).ConfigureAwait(false);
                await _operationFinalizer.FinishLocalOperationAsync(context, result, "Package disabled", $"{packageId} was disabled.").ConfigureAwait(false);
            });
    }

    public async Task<BackgroundTaskSnapshot?> EnqueueUninstallAsync(
        string packageId,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (GetActiveOperationForPackageCore(packageId) is { } existing) return existing;
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        using var client = _runtimeApiClientFactory.CreateClient<IRuntimePackageChangeClient>();
        var plan = await client.GetPackageUninstallPlanAsync(packageId, preparation.Token).ConfigureAwait(false);
        if (_confirmUninstall is null)
            throw new InvalidOperationException("Open Packages to review the removal before uninstalling.");
        if (!await _confirmUninstall(plan, preparation.Token).WaitAsync(preparation.Token).ConfigureAwait(false)) return null;
        preparation.Token.ThrowIfCancellationRequested();
        return EnqueuePackageStoreOperation(
            packageId,
            displayName,
            PackageOperationKind.Uninstall,
            $"Uninstall {displayName}",
            canCancel: false,
            async context =>
            {
                context.ReportIndeterminate($"Uninstalling {displayName}...");
                using var runtimeApiClient = _runtimeApiClientFactory.CreateClient<IRuntimePackageChangeClient>();
                var result = await StageCommitPackageStoreAsync(
                    runtimeApiClient,
                    new PackageStoreStageRequest([new PackageStoreMutationRequest(
                        PackageStoreMutationKind.Uninstall,
                        packageId,
                        AllowCascade: plan.RequiresCascadeConsent,
                        ConfirmationToken: plan.ConfirmationToken)]),
                    context.CancellationToken).ConfigureAwait(false);
                await _operationFinalizer.FinishLocalOperationAsync(context, result, "Package uninstalled", $"{packageId} was uninstalled.").ConfigureAwait(false);
            },
            plan.ExpectedRemovalPackageIds);
    }

    public Task<BackgroundTaskSnapshot?> EnqueueUpdateAllAsync(CancellationToken cancellationToken = default)
        => QueueRegistryInstallationAsync(null, "All packages", PackageOperationKind.UpdateAll, "Update all packages",
            (client, token) => _registryInstallService.PrepareUpdateAsync(null, client, token), cancellationToken);

    public async Task CancelAllAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        _registryInstallService.CancelQueuedReviews();
        await _backgroundTasks.CancelMatchingAsync(IsPackageOperation, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PackageOperationResult> StageCommitPackageStoreAsync(
        IRuntimePackageStoreClient runtimeApiClient,
        PackageStoreStageRequest request,
        CancellationToken cancellationToken)
    {
        var stage = await runtimeApiClient.StagePackageStoreChangesAsync(request, cancellationToken).ConfigureAwait(false);
        if (!stage.Success || stage.StageId is null)
        {
            return stage.OperationResult;
        }

        var committed = false;
        try
        {
            var commit = await runtimeApiClient.CommitPackageStoreStageAsync(stage.StageId, cancellationToken).ConfigureAwait(false);
            committed = true;
            return commit;
        }
        catch (OperationCanceledException ex)
        {
            var reconciliation = await ReconcileAmbiguousCommitAsync(
                runtimeApiClient,
                stage,
                ex).ConfigureAwait(false);
            if (reconciliation.Result is not null)
            {
                return reconciliation.Result;
            }
            if (!committed && reconciliation.CanDiscard)
            {
                await TryDiscardStageAsync(runtimeApiClient, stage.StageId, ex).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            var reconciliation = await ReconcileAmbiguousCommitAsync(
                runtimeApiClient,
                stage,
                ex).ConfigureAwait(false);
            if (reconciliation.Result is not null)
            {
                return reconciliation.Result;
            }
            if (!committed && reconciliation.CanDiscard)
            {
                await TryDiscardStageAsync(runtimeApiClient, stage.StageId, ex).ConfigureAwait(false);
            }

            return new PackageOperationResult(false, ex.Message, RuntimeSessionApplied: false, RequiresAppRestart: false, stage.Warnings, [ex.Message])
            {
                ImpactedPackageIds = stage.ImpactedPackageIds,
            };
        }
    }

    private static async Task<CommitReconciliation> ReconcileAmbiguousCommitAsync(
        IRuntimePackageStoreClient runtimeApiClient,
        PackageStoreStageResult stage,
        Exception primaryException)
    {
        try
        {
            using var deadline = new CancellationTokenSource(CommitReconciliationTimeout);
            var status = await runtimeApiClient.GetPackageStoreStageStatusAsync(
                stage.StageId!,
                deadline.Token).ConfigureAwait(false);
            if (status.Kind != RuntimePackageStageKind.PackageStore)
            {
                return CommitReconciliation.NotDiscardable;
            }
            if (status.State == RuntimePackageStageState.Committed)
            {
                return new CommitReconciliation(
                    stage.OperationResult with
                    {
                        Success = true,
                        Message = status.Message ?? stage.OperationResult.Message,
                        RuntimeSessionApplied = status.RuntimeSessionApplied,
                        RequiresAppRestart = false,
                        Errors = [],
                        CommittedStamp = status.CommittedStamp,
                        StoreCommitted = true,
                        RuntimeSessionReconciliationPending = status.ReconciliationPending,
                    },
                    CanDiscard: false);
            }

            return status.State == RuntimePackageStageState.Pending
                ? CommitReconciliation.Discardable
                : CommitReconciliation.NotDiscardable;
        }
        catch (Exception reconciliationException)
        {
            AppSessionLog.WriteError(
                $"Could not reconcile package store stage '{stage.StageId}' after ambiguous commit failure '{primaryException.Message}'. The stage was left intact.",
                reconciliationException);
            return CommitReconciliation.NotDiscardable;
        }
    }

    private static async Task TryDiscardStageAsync(
        IRuntimePackageStoreClient runtimeApiClient,
        string stageId,
        Exception primaryException)
    {
        try
        {
            await runtimeApiClient.DiscardPackageStoreStageAsync(stageId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception discardException)
        {
            AppSessionLog.WriteError(
                $"Failed to discard package store stage '{stageId}' after '{primaryException.Message}'. The primary operation failure is preserved.",
                discardException);
        }
    }

    private BackgroundTaskSnapshot EnqueuePackageStoreOperation(
        string? packageId,
        string displayName,
        PackageOperationKind kind,
        string title,
        bool canCancel,
        Func<BackgroundTaskContext, Task> executeAsync,
        IReadOnlyList<string>? packageIds = null)
    {
        lock (_operationGate)
        {
            ThrowIfDisposed();

            if (!string.IsNullOrWhiteSpace(packageId)
                && GetActiveOperationForPackageCore(packageId) is { } packageOperation)
            {
                return packageOperation;
            }

            if (kind == PackageOperationKind.UpdateAll
                && GetActiveUpdateAllOperationCore() is { } updateAllOperation)
            {
                return updateAllOperation;
            }

            return _backgroundTasks.Enqueue(new BackgroundTaskRequest(
                title,
                PackageStoreGroupKey,
                BackgroundTaskIndicator.Packages,
                BackgroundTaskConcurrencyMode.SequentialWithinGroup,
                canCancel,
                executeAsync,
                new PackageOperationMetadata(packageId, kind, displayName)
                {
                    PackageIds = packageIds ?? (packageId is null ? [] : [packageId]),
                }.ToMetadata()));
        }
    }

    private IReadOnlyList<BackgroundTaskSnapshot> ListOperationsCore()
        => _backgroundTasks.ListTasks()
            .Where(IsPackageOperation)
            .ToArray();

    private BackgroundTaskSnapshot? GetActiveOperationForPackageCore(string packageId)
        => ListOperationsCore()
            .Where(snapshot => snapshot.IsActive)
            .OrderBy(snapshot => snapshot.Metadata.GetValueOrDefault("sunder.installationPhase") == "runtime" ? 1 : 0)
            .FirstOrDefault(snapshot => PackageOperationMetadata.TryCreate(snapshot.Metadata, out var metadata)
                                        && metadata.PackageIds.Contains(packageId, StringComparer.OrdinalIgnoreCase));

    private BackgroundTaskSnapshot? GetActiveUpdateAllOperationCore()
        => ListOperationsCore().FirstOrDefault(snapshot => snapshot.IsActive
            && PackageOperationMetadata.TryCreate(snapshot.Metadata, out var metadata)
            && metadata.Kind == PackageOperationKind.UpdateAll);

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    private void BackgroundTasks_OnTaskChanged(object? sender, BackgroundTaskChangedEventArgs e)
    {
        if (!_disposed && IsPackageOperation(e.Snapshot))
        {
            OperationChanged?.Invoke(this, new PackageOperationChangedEventArgs(e.Snapshot));
        }
    }

    private static bool IsPackageOperation(BackgroundTaskSnapshot snapshot)
        => PackageOperationMetadata.TryCreate(snapshot.Metadata, out _);

    private sealed record CommitReconciliation(PackageOperationResult? Result, bool CanDiscard)
    {
        public static CommitReconciliation Discardable { get; } = new(null, true);
        public static CommitReconciliation NotDiscardable { get; } = new(null, false);
    }
}
