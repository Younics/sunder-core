using System.Net.Http.Json;

namespace Sunder.Runtime.Client;

public sealed partial class RuntimeManagementClient : IDisposable
{
    private readonly RuntimeClientTransport _transport;
    private readonly bool _ownsTransport;
    private readonly RuntimeHttpResponseReader _responses;

    private async Task<T> GetRequiredAsync<T>(string path, CancellationToken token)
    {
        using var response = await _transport.GetAsync(CreateUri(path), cancellationToken: token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<T>(response, token).ConfigureAwait(false);
    }

    private async Task<T> GetRequiredAsync<T>(string path, string requiredFeature, CancellationToken token,
        Func<RuntimeConnectionInfo>? expectedConnection = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CreateUri(path));
        if (expectedConnection is not null)
            request.Options.Set(RuntimeAuthenticatedHttpMessageHandler.ExpectedConnectionKey, expectedConnection);
        request.Options.Set(
            RuntimeAuthenticatedHttpMessageHandler.RequiredFeaturesKey,
            new[] { requiredFeature });
        using var response = await _transport.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<T>(response, token).ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest request, CancellationToken token)
    {
        using var response = await _transport.PostAsJsonAsync(CreateUri(path), request, token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<TResponse>(response, token).ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest request,
        string requiredFeature,
        CancellationToken token,
        Func<RuntimeConnectionInfo>? expectedConnection = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, CreateUri(path))
        {
            Content = JsonContent.Create(request),
        };
        if (expectedConnection is not null)
            message.Options.Set(RuntimeAuthenticatedHttpMessageHandler.ExpectedConnectionKey, expectedConnection);
        message.Options.Set(
            RuntimeAuthenticatedHttpMessageHandler.RequiredFeaturesKey,
            new[] { requiredFeature });
        using var response = await _transport.SendAsync(message, cancellationToken: token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<TResponse>(response, token).ConfigureAwait(false);
    }

    private Uri CreateUri(string path) => _transport.CreateRequestUri(path);

}
