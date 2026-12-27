namespace Sunder.Runtime.Contracts;

// A page is a complete observation of this range, never a grant for loading
// code. A change in generation can replace a package without changing its ID.
public sealed record RuntimeCompanionPackage(
    string PackageId,
    string DisplayName,
    string Version,
    string SourceContentIdentity,
    PackageReadinessState Readiness,
    bool HasApp,
    bool HasBrowserPresentation = false);

public sealed record RuntimeCompanionPackagePage(
    Guid RuntimeInstanceId,
    long SessionGeneration,
    long SequenceId,
    RuntimeBootstrapState BootstrapState,
    bool PackageOperationActive,
    int Page,
    int TotalPackages,
    IReadOnlyList<RuntimeCompanionPackage> Packages)
{
    // Keep each page within 32 KiB even with fully escaped JSON strings.
    public const int PageSize = 8;
    public const int MaxIdLength = 256;
    public const int MaxNameLength = 128;
    public const int MaxVersionLength = 128;

    public IReadOnlyList<RuntimeCompanionPackage> Packages { get; } = RuntimeContractCollections.FreezeBounded(Packages, PageSize);
}
