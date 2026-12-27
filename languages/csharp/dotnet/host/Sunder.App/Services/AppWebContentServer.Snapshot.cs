using System.Text;

namespace Sunder.App.Services;

internal sealed partial class AppWebContentServer
{
    private sealed record SnapshotFile(string MediaType, byte[] Bytes, string? DocumentPolicy = null);
    private readonly IReadOnlyDictionary<string, SnapshotFile>? _snapshot;

    // Snapshot requests never consult the file system or the package's web routes.
    // Keys are canonical escaped paths, compared literally with the HTTP request.
    internal static AppWebContentServer StartSnapshot(string entryPoint, IReadOnlyDictionary<string, string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var snapshot = new Dictionary<string, SnapshotFile>(StringComparer.Ordinal);
        var remaining = 1024 * 1024;
        var utf8 = new UTF8Encoding(false, true);
        foreach (var (path, value) in files)
        {
            if (snapshot.Count >= 25 || value is null || value.Length > remaining
                || (remaining -= utf8.GetByteCount(value)) < 0)
                throw new ArgumentException("A local tab accepts up to 25 files and 1 MiB of UTF-8 text.");
            var key = SnapshotPath(path);
            var mediaType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".html" or ".htm" => "text/html",
                ".js" or ".mjs" => "text/javascript",
                ".css" => "text/css",
                ".json" => "application/json",
                _ => throw new ArgumentException("Unsupported local tab file type."),
            };
            snapshot.Add(key, new(mediaType, utf8.GetBytes(value)));
        }
        var entry = SnapshotPath(entryPoint);
        if (!snapshot.TryGetValue(entry, out var file) || file.MediaType != "text/html")
            throw new ArgumentException("The entry point must be one of the supplied HTML files.");
        return Start(new Dictionary<string, ContentFile>(), new HashSet<string>(), entry, snapshot);
    }

    private static string SnapshotPath(string path)
    {
        if (path is not { Length: > 0 and <= 512 } || path.IndexOfAny(['\\', ':', '?', '#', '%']) >= 0
            || path.Any(char.IsControl) || path.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."))
            throw new ArgumentException("A local tab requires relative file names without traversal.");
        return string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
    }

    internal Uri SnapshotEntry => new(BaseUri, _entryPoint);

    internal bool ContainsSnapshotFile(Uri uri, bool document)
        => _snapshot is not null && Owns(uri) && uri.UserInfo.Length == 0 && uri.Query.Length == 0
            && _snapshot.TryGetValue(uri.AbsolutePath[BasePath.Length..], out var file)
            && (!document || file.MediaType == "text/html");

    private async Task WriteSnapshotAsync(Stream stream, string method, string rawTarget, CancellationToken token)
    {
        if (method != "GET" || !rawTarget.StartsWith(BasePath, StringComparison.Ordinal)
            || !_snapshot!.TryGetValue(rawTarget[BasePath.Length..], out var file))
        {
            await WriteStatusAsync(stream, 404, "Not Found", token).ConfigureAwait(false);
            return;
        }
        // The sandbox prohibits popups and the tab rejects new windows. Setting
        // COOP as well prevents WKWebView completing its neutral navigation.
        const string policy = "sandbox allow-scripts allow-same-origin; default-src 'none'; " +
            "script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
            "worker-src 'none'; connect-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        var response = "HTTP/1.1 200 OK\r\nConnection: close\r\n" +
            $"Content-Type: {file.MediaType}; charset=utf-8\r\nContent-Length: {file.Bytes.Length}\r\n" +
            "X-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
            "Cross-Origin-Resource-Policy: same-origin\r\n" +
            "X-DNS-Prefetch-Control: off\r\nPermissions-Policy: camera=(), microphone=(), geolocation=(), payment=(), usb=()\r\n" +
            $"Content-Security-Policy: {file.DocumentPolicy ?? policy}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
        await stream.WriteAsync(file.Bytes, token).ConfigureAwait(false);
    }
}
