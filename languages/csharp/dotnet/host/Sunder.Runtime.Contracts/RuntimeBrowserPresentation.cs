using System.Text.Json.Serialization;

namespace Sunder.Runtime.Contracts;

// The Host selects the presentation. No caller supplies a target path,
// download location, entry module or Registry authority.
public sealed record RuntimeBrowserPresentationKey(
    Guid RuntimeInstanceId, long SessionGeneration, string PackageId, string Version, string SourceContentIdentity);

public sealed record RuntimeBrowserPageRequest(RuntimeBrowserPresentationKey Key, string? ProjectionIdentity, int Page)
{
    // Only for a bound continuation after all view declarations have been read.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BatchFiles { get; init; }
}

public sealed record RuntimeBrowserView(string ViewId, string DisplayName, string Placement = "middle", bool ShowInHotbar = true);
public sealed record RuntimeBrowserFile(string Name, int Size, string Sha256);

// Page zero only. The optional links object comes from the inspected manifest,
// outside the module's asset namespace. A file cannot grant navigation.
public sealed record RuntimeBrowserUi(string Protocol, string Entry, RuntimeBrowserFile? Links = null)
{
    public const string ProtocolV1 = "sunder.ui.v1";
    public const string LinksName = "sunder-view-links.v1.txt";
    public const int MaxLinksBytes = 144 * 1024;
}

public sealed record RuntimeBrowserPage(
    RuntimeBrowserPresentationKey Key, string ProjectionIdentity, int Page,
    int TotalViews, int TotalFiles, IReadOnlyList<RuntimeBrowserView> Views, IReadOnlyList<RuntimeBrowserFile> Files)
{
    // Page always addresses an offset of Page * PageSize. Without view labels
    // even 80 maximum-length file names and digests fit in the 32 KiB reply.
    public const int PageSize = 8;
    public const int FileBatchSize = 10 * PageSize;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuntimeBrowserUi? Ui { get; init; }

    public IReadOnlyList<RuntimeBrowserView> Views { get; } = RuntimeContractCollections.FreezeBounded(Views, PageSize);
    public IReadOnlyList<RuntimeBrowserFile> Files { get; } = RuntimeContractCollections.FreezeBounded(
        Files, Page > 0 && Views.Count == 0 ? FileBatchSize : PageSize);
}

public sealed record RuntimeBrowserChunkRequest(
    RuntimeBrowserPresentationKey Key, string ProjectionIdentity, string FileSha256, int Offset)
{
    // Offsets always address the original file, including after a plain reply.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptZlib { get; init; }
}

public sealed record RuntimeBrowserChunk(RuntimeBrowserChunkRequest Request, int FileSize, ReadOnlyMemory<byte> Data)
{
    // Keep the base64 field and its entire request binding inside the 32 KiB envelope.
    public const int MaxBytes = 21 * 1024;
    public const int CompressedBlockBytes = 2 * MaxBytes;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Zlib { get; init; }
}
