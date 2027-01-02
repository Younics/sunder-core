using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal sealed class RuntimePackagePaths
{
    public RuntimePackagePaths()
        : this(RuntimeLocalState.GetRootPath())
    {
    }

    public RuntimePackagePaths(string rootPath)
    {
        RootPath = Path.GetFullPath(rootPath);
        CatalogRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.CatalogDirectory);
        LocalBrowserProjectionRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.LocalBrowserProjectionDirectory);
        InstalledRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.InstalledDirectory);
        StagingRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.StagingDirectory);
        TransactionRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.TransactionsDirectory);
        TombstoneRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.TombstonesDirectory);
        TransferRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.TransfersDirectory);
        CacheRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.CacheDirectory);
        // Both vendor runtimes and standalone Workers need the physical
        // prefix reported by macOS after exec. Catalogs and transaction
        // journals keep the originally configured root.
        var executionRoot = ExecutionStateRootPath = RuntimeOwnedFileSystem.ExpandMacOsSystemAlias(RootPath);
        ExecutionRuntimeStoreRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimesDirectory);
        ExecutionRuntimeArtifactRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeArtifactSha256Directory);
        ExecutionRuntimeRootsPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeRootSha256Directory);
        ExecutionRuntimeReceiptRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeReceiptsDirectory);
        ExecutionRuntimeHealthRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeHealthDirectory);
        ExecutionRuntimeStagingRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeStagingDirectory);
        ExecutionRuntimeTransactionRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeTransactionsDirectory);
        ExecutionRuntimeQuarantineRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeQuarantineDirectory);
        ExecutionRuntimeLeaseRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeLeasesDirectory);
        ExecutionRuntimeTombstoneRootPath = Path.Combine(executionRoot, RuntimeStateDescriptor.ExecutionRuntimeTombstonesDirectory);
        PackageDataRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.PackageDataDirectory);
        RegistryCredentialRootPath = Path.Combine(RootPath, RuntimeStateDescriptor.RegistryCredentialsDirectory);
        RegistryCredentialFilePath = Path.Combine(RegistryCredentialRootPath, RuntimeStateDescriptor.RegistryCredentialFile);
        StateFilePath = Path.Combine(RootPath, RuntimeStateDescriptor.InstalledPackageCatalogFile);
        RpcPermissionFilePath = Path.Combine(RootPath, RuntimeStateDescriptor.RpcPermissionFile);
        SchemaFilePath = Path.Combine(RootPath, RuntimeLocalState.SchemaFileName);
        LeaseFilePath = Path.Combine(RootPath, RuntimeLocalState.LeaseFileName);
        ConnectionInfoFilePath = Path.Combine(RootPath, "connection.json");
    }

    public string RootPath { get; }

    public string ExecutionStateRootPath { get; }

    public string CatalogRootPath { get; }

    public string LocalBrowserProjectionRootPath { get; }

    public string InstalledRootPath { get; }

    public string StagingRootPath { get; }

    public string TransactionRootPath { get; }

    public string TombstoneRootPath { get; }

    public string TransferRootPath { get; }

    public string CacheRootPath { get; }

    public string ExecutionRuntimeStoreRootPath { get; }

    public string ExecutionRuntimeArtifactRootPath { get; }

    public string ExecutionRuntimeRootsPath { get; }

    public string ExecutionRuntimeReceiptRootPath { get; }

    public string ExecutionRuntimeHealthRootPath { get; }

    public string ExecutionRuntimeStagingRootPath { get; }

    public string ExecutionRuntimeTransactionRootPath { get; }

    public string ExecutionRuntimeQuarantineRootPath { get; }

    public string ExecutionRuntimeLeaseRootPath { get; }

    public string ExecutionRuntimeTombstoneRootPath { get; }

    public string PackageDataRootPath { get; }

    public string RegistryCredentialRootPath { get; }

    public string RegistryCredentialFilePath { get; }

    public string StateFilePath { get; }

    public string RpcPermissionFilePath { get; }

    public string SchemaFilePath { get; }

    public string LeaseFilePath { get; }

    public string ConnectionInfoFilePath { get; }

    public string CreateStagingPath() => Path.Combine(StagingRootPath, Guid.NewGuid().ToString("N"));

    public string GetInstalledPackagePath(string packageId, string version)
        => Path.Combine(InstalledRootPath, packageId, version);

    public bool IsCanonicalInstalledPath(string packageId, string version, string path)
    {
        var expected = Path.GetFullPath(GetInstalledPackagePath(packageId, version));
        var candidate = Path.GetFullPath(path);
        return string.Equals(expected, candidate, PathComparison);
    }

    public bool IsWithinPackageRoot(string path)
    {
        var root = RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(path);
        return candidate.StartsWith(root, PathComparison);
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

}
