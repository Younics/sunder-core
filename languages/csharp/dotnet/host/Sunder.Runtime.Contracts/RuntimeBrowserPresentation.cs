namespace Sunder.Runtime.Contracts;

// CompanionBrowserV1 selects exactly app/browser-wasm with browser-bridge.v1.
// No caller supplies a target path, download location or Registry authority.
public sealed record RuntimeBrowserPresentationKey(
    Guid RuntimeInstanceId, long SessionGeneration, string PackageId, string Version, string SourceContentIdentity);

public sealed record RuntimeBrowserPageRequest(RuntimeBrowserPresentationKey Key, string? ProjectionIdentity, int Page);

public sealed record RuntimeBrowserView(string ViewId, string DisplayName, string Placement = "middle", bool ShowInHotbar = true);
public sealed record RuntimeBrowserFile(string Name, int Size, string Sha256);

public sealed record RuntimeBrowserPage(
    RuntimeBrowserPresentationKey Key, string ProjectionIdentity, int Page,
    int TotalViews, int TotalFiles, IReadOnlyList<RuntimeBrowserView> Views, IReadOnlyList<RuntimeBrowserFile> Files)
{
    // Both lists advance by PageSize. The shorter one can end first.
    public const int PageSize = 8;
    public IReadOnlyList<RuntimeBrowserView> Views { get; } = RuntimeContractCollections.FreezeBounded(Views, PageSize);
    public IReadOnlyList<RuntimeBrowserFile> Files { get; } = RuntimeContractCollections.FreezeBounded(Files, PageSize);
}

public sealed record RuntimeBrowserChunkRequest(
    RuntimeBrowserPresentationKey Key, string ProjectionIdentity, string FileSha256, int Offset);

public sealed record RuntimeBrowserChunk(RuntimeBrowserChunkRequest Request, int FileSize, ReadOnlyMemory<byte> Data)
{
    // Keep the base64 field and its entire request binding inside the 32 KiB envelope.
    public const int MaxBytes = 21 * 1024;
}
