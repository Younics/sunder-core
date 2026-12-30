namespace Sunder.Runtime.Contracts;

public sealed record RuntimeStackLibraryItem(string Id, string Name, Guid Revision, string Sha256, long Bytes,
    int Packages, int Fragments, long? MarketplaceRevision);

public sealed record RuntimeStackLibrarySnapshot(Guid RuntimeInstanceId, IReadOnlyList<RuntimeStackLibraryItem> Items)
{
    public const int MaximumItems = 128;
    public const long MaximumArchiveBytes = RuntimeRequestSizeLimits.StackUploadMaxRequestBodyBytes;
    public IReadOnlyList<RuntimeStackLibraryItem> Items { get; } = RuntimeContractCollections.FreezeBounded(Items, MaximumItems);
}

public sealed record RuntimeStackLibrarySave(Guid RuntimeInstanceId, string Id, string UploadId, string Sha256);
public sealed record RuntimeStackLibrarySelection(Guid RuntimeInstanceId, string Id, Guid Revision);
