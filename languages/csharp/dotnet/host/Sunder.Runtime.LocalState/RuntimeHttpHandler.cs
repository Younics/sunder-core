namespace Sunder.Runtime.LocalState;

// Host and Runtime clients can outlive a change of address. Route each
// authenticated request by its validated destination. A loopback bearer
// token must never reach a proxy, even if NO_PROXY is empty.
internal sealed class RuntimeHttpHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker _local = new(CreateLocal());
    private readonly HttpMessageInvoker _remote = new(new HttpClientHandler { AllowAutoRedirect = false });

    internal static HttpClientHandler CreateLocal() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => (request.RequestUri!.IsLoopback ? _local : _remote).SendAsync(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _local.Dispose();
            _remote.Dispose();
        }
        base.Dispose(disposing);
    }
}
