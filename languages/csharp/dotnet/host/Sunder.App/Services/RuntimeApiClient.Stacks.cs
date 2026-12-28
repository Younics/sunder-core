using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

internal interface IRuntimeStackLibraryClient : IRuntimeStacksClient
{
    Task<RuntimeStackLibrarySnapshot> ListStackLibraryAsync(CancellationToken token);
    Task<RuntimeStackLibraryItem> ShareStackAsync(Guid instance, string id, string sha256, string path, CancellationToken token);
    Task<ContentDownloadDescriptor> OpenStackAsync(RuntimeStackLibrarySelection request, CancellationToken token);
    Task<RuntimeStackLibraryItem> RemoveStackAsync(RuntimeStackLibrarySelection request, CancellationToken token);
}

// A review can outlive the request that displayed it. Keep the Host selection
// across those requests without holding a transport open for every listed row.
internal sealed class StackLibrarySession(Func<IRuntimeStackLibraryClient> create)
{
    internal IRuntimeStackLibraryClient Open() => create();

    internal static StackLibrarySession Bind(RuntimeConnectionState state, Func<HttpMessageHandler>? handler = null)
    {
        var session = state.CurrentSession;
        var connection = state.GetConnectionInfo(session) ?? throw new InvalidOperationException("No connected Host.");
        RuntimeConnectionInfo Current() => state.GetConnectionInfo(session) == connection
            ? connection : throw new InvalidOperationException("The selected Host changed. Refresh the Stack library.");
        return new(() => new RuntimeApiClient(Current, new ReviewHandler(Current,
            handler?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false })));
    }

    private sealed class ReviewHandler(Func<RuntimeConnectionInfo> current, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // A switch can also happen while the transport negotiates the
            // protocol. Check again before sending any archive or form data.
            current();
            return base.SendAsync(request, cancellationToken);
        }
    }
}

public sealed partial class RuntimeApiClient : IRuntimeStackLibraryClient
{
    Task<RuntimeStackLibrarySnapshot> IRuntimeStackLibraryClient.ListStackLibraryAsync(CancellationToken token)
        => _management.ListStackLibraryAsync(token);

    Task<RuntimeStackLibraryItem> IRuntimeStackLibraryClient.ShareStackAsync(Guid instance, string id, string sha256, string path, CancellationToken token)
        => _management.ShareStackAsync(instance, id, sha256, path, token);

    Task<ContentDownloadDescriptor> IRuntimeStackLibraryClient.OpenStackAsync(RuntimeStackLibrarySelection request, CancellationToken token)
        => _management.OpenStackAsync(request, token);

    Task<RuntimeStackLibraryItem> IRuntimeStackLibraryClient.RemoveStackAsync(RuntimeStackLibrarySelection request, CancellationToken token)
        => _management.RemoveStackAsync(request, token);

    public Task<RuntimeStackExportDiscoveryResponse> ListStackExportItemsAsync(CancellationToken cancellationToken = default)
        => _management.ListStackExportItemsAsync(cancellationToken);

    public Task<RuntimeStackExportResponse> ExportStackAsync(RuntimeStackExportRequest request, CancellationToken cancellationToken = default)
        => _management.ExportStackAsync(request, cancellationToken);

    public Task<RuntimeStackImportPreviewResponse> PreviewStackImportAsync(RuntimeStackImportPreviewRequest request, CancellationToken cancellationToken = default)
        => _management.PreviewStackImportAsync(request, cancellationToken);

    public Task<RuntimeStackImportResponse> ImportStackAsync(RuntimeStackImportRequest request, CancellationToken cancellationToken = default)
        => _management.ImportStackAsync(request, cancellationToken);

    public Task DiscardStackImportPlanAsync(string planId, CancellationToken cancellationToken = default)
        => _management.DiscardStackImportPlanAsync(planId, cancellationToken);
}
