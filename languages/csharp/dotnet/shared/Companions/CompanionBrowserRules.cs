using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionPackageRules;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.Companions;

internal static class CompanionBrowserRules
{
    internal const int MaxFiles = 512;
    internal const int MaxViews = 32;
    internal const int MaxSurfaces = 32;
    internal const int MaxFileBytes = 32 * 1024 * 1024;
    internal const int MaxPayloadBytes = 64 * 1024 * 1024;

    internal static bool Hash(string? value)
        => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ValidKey(RuntimeBrowserPresentationKey? key)
        => key is not null && key.RuntimeInstanceId != Guid.Empty && key.SessionGeneration >= 0
           && Token(key.PackageId, MaxIdLength) && Token(key.Version, MaxVersionLength) && Hash(key.SourceContentIdentity);

    internal static bool Valid(RuntimeBrowserPageRequest? request)
        => request is not null && ValidKey(request.Key) && request.Page is >= 0 and < MaxFiles / RuntimeBrowserPage.PageSize
           && (!request.BatchFiles || request.Page > 0)
           && (request.ProjectionIdentity is null ? request.Page == 0 : Hash(request.ProjectionIdentity));

    internal static bool Valid(RuntimeBrowserChunkRequest? request)
        => request is not null && ValidKey(request.Key) && Hash(request.ProjectionIdentity)
           && Hash(request.FileSha256) && request.Offset is >= 0 and < MaxFileBytes;

    internal static bool Valid(RuntimeBrowserServiceFrame? frame)
    {
        if (frame is null || frame.SurfaceId == Guid.Empty) return false;
        if (frame.Kind == "open")
            return frame.Call == 0 && frame.Data.IsEmpty && frame.Presentation is { Page: 0, ProjectionIdentity: not null } page
                && Valid(page) && Token(frame.ViewId, MaxIdLength)
                && frame.ViewId!.StartsWith(page.Key.PackageId + ".", StringComparison.Ordinal);
        if (frame.Presentation is not null || frame.ViewId is not null) return false;
        return frame.Kind switch
        {
            "preload" or "take" or "observe" or "close" => frame.Call == 0 && frame.Data.IsEmpty,
            "cancel" or "advance" => frame.Call > 0 && frame.Data.IsEmpty,
            "supply" => frame.Call > 0 && frame.Data.Length <= RuntimeBrowserServiceFrame.MaxFragmentBytes,
            "part" => frame.Call > 0 && frame.Data.Length == RuntimeBrowserServiceFrame.MaxFragmentBytes,
            "submit" => frame.Call > 0 && frame.Data.Length is > 0 and <= RuntimeBrowserServiceFrame.MaxFragmentBytes,
            _ => false,
        };
    }

    internal static bool Matches(RuntimeBrowserServiceFrame request, RuntimeBrowserServiceFrame result)
    {
        if (result.SurfaceId != request.SurfaceId || result.ViewId is not null || result.Presentation is not null) return false;
        if (request.Kind is not ("take" or "observe"))
            return result.Kind == "ack" && result.Call == request.Call && result.Data.IsEmpty;
        return result.Kind switch
        {
            "idle" => result.Call == 0 && result.Data.IsEmpty,
            "end" or "failed" => result.Call > 0 && result.Data.IsEmpty,
            "part" => result.Call > 0 && result.Data.Length == RuntimeBrowserServiceFrame.MaxFragmentBytes,
            "value" or "item" or "error" or "launch" => result.Call > 0 && result.Data.Length is > 0 and <= RuntimeBrowserServiceFrame.MaxFragmentBytes,
            _ => false,
        };
    }

    internal static bool Matches(RuntimeBrowserChunkRequest request, RuntimeBrowserChunk chunk)
        => chunk.Request == request && chunk.FileSize is > 0 and <= MaxFileBytes && request.Offset < chunk.FileSize
           && (chunk.Zlib
               ? request.AcceptZlib && chunk.Data.Length is >= 8 and <= RuntimeBrowserChunk.MaxBytes
                 && chunk.Data.Length < chunk.FileSize - request.Offset
                 // RFC 1950: DEFLATE with a 32 KiB window, no preset dictionary.
                 && chunk.Data.Span[0] == 0x78 && (chunk.Data.Span[1] & 0x20) == 0
               : chunk.Data.Length == Math.Min(RuntimeBrowserChunk.MaxBytes, chunk.FileSize - request.Offset));

    internal static bool Matches(RuntimeBrowserPageRequest request, RuntimeBrowserPage page)
    {
        var start = request.Page * RuntimeBrowserPage.PageSize;
        var limit = request.BatchFiles ? RuntimeBrowserPage.FileBatchSize : RuntimeBrowserPage.PageSize;
        if (page.Key != request.Key || page.Page != request.Page || !Hash(page.ProjectionIdentity)
            || request.ProjectionIdentity is not null && page.ProjectionIdentity != request.ProjectionIdentity
            || page.TotalViews is < 1 or > MaxViews || page.TotalFiles is < 1 or > MaxFiles
            || request.BatchFiles && start < page.TotalViews
            || start >= Math.Max(page.TotalFiles, page.TotalViews)
            || page.Views.Count != Math.Clamp(page.TotalViews - start, 0, RuntimeBrowserPage.PageSize)
            || page.Files.Count != Math.Clamp(page.TotalFiles - start, 0, limit)) return false;
        if (page.Ui is { } ui && (start != 0 || ui.Protocol != RuntimeBrowserUi.ProtocolV1 || !AssetName(ui.Entry)
            || !ui.Entry.EndsWith(".js", StringComparison.Ordinal) && !ui.Entry.EndsWith(".mjs", StringComparison.Ordinal)
            || ui.Links is { } links && (links.Name != RuntimeBrowserUi.LinksName
                || links.Size is <= 0 or > RuntimeBrowserUi.MaxLinksBytes || !Hash(links.Sha256)))) return false;
        string? previous = null;
        foreach (var view in page.Views)
        {
            if (!ValidView(page.Key.PackageId, view) || string.CompareOrdinal(previous, view.ViewId) >= 0) return false;
            previous = view.ViewId;
        }
        previous = null;
        foreach (var file in page.Files)
        {
            if (!AssetName(file.Name) || file.Size is < 0 or > MaxFileBytes || !Hash(file.Sha256)
                || string.CompareOrdinal(previous, file.Name) >= 0) return false;
            previous = file.Name;
        }
        return true;
    }

    internal static bool ValidView(string packageId, RuntimeBrowserView view)
        => Token(view.ViewId, MaxIdLength) && view.ViewId.StartsWith(packageId + ".", StringComparison.Ordinal)
           && view.Placement is "leftTop" or "middle" or "rightTop" or "leftBottom" or "rightBottom"
           && ValidLabel(view.DisplayName);

    // Logical asset names only. They never address the device filesystem.
    private static bool AssetName(string? name)
        => name is { Length: > 0 and <= 200 }
           && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' or '/')
           && name.Count(c => c == '/') < 24 && name.Split('/').All(part => part.Length > 0 && !part.EndsWith('.'));
}
