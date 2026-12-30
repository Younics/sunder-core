namespace Sunder.Runtime.Contracts;

public enum RuntimeEventKind
{
    Snapshot = 0,
    SessionGenerationChanged = 1,
    OperationPhaseChanged = 2,
    DevReloadCompleted = 3,
    BootstrapStateChanged = 4,
    SnapshotDiagnosticsChanged = 5,
    SnapshotMetadataChanged = 6,
    PackageRecoveryStarted = 7,
    PackageRecoverySucceeded = 8,
    PackageRecoverySuspended = 9,
    ExecutionRuntimesChanged = 10,
    PackageDownloadProgress = 11,
    ShellNavigationChanged = 12,
}

public sealed record RuntimePackageDownloadProgress(
    Guid ProgressId, long ReceivedBytes, long TotalBytes, int PreparedPackages, int TotalPackages)
{
    public RuntimePackageArtifactProgress? Package { get; init; }
    public bool CommitStarted { get; init; }
}

public enum RuntimePackageArtifactPhase
{
    Downloading,
    Verifying,
    Ready,
}

public sealed record RuntimePackageArtifactProgress(
    string PackageId, RuntimePackageArtifactPhase Phase, long ReceivedBytes, long TotalBytes);

public enum RuntimeOperationPhase
{
    Idle = 0,
    DevReloadDebounce = 1,
    DevReloadStabilityCheck = 2,
    DevReloading = 3,
    PackageOperation = 4,
    ShuttingDown = 5,
}

public sealed record RuntimeEventDescriptor(
    Guid RuntimeInstanceId,
    long SequenceId,
    DateTimeOffset Timestamp,
    RuntimeEventKind Kind,
    long SessionGeneration,
    RuntimeOperationPhase OperationPhase,
    RuntimeBootstrapState BootstrapState,
    IReadOnlyList<string> PackageIds,
    bool? Success = null,
    string? Message = null)
{
    public IReadOnlyList<string> PackageIds { get; } = RuntimeContractCollections.Freeze(PackageIds);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RuntimePackageDownloadProgress? DownloadProgress { get; init; }
}

public sealed record RuntimeEventSnapshot(
    Guid RuntimeInstanceId,
    long SequenceId,
    long SessionGeneration,
    RuntimeOperationPhase OperationPhase,
    RuntimeBootstrapState BootstrapState,
    IReadOnlyList<string> ActivePackageIds,
    IReadOnlyList<RuntimeEventDescriptor> Events,
    bool HistoryGap)
{
    public IReadOnlyList<string> ActivePackageIds { get; }
        = RuntimeContractCollections.Freeze(ActivePackageIds);

    public IReadOnlyList<RuntimeEventDescriptor> Events { get; }
        = RuntimeContractCollections.Freeze(Events);
}
