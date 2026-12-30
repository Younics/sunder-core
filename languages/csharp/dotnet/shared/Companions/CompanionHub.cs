using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sunder.Companions;

// This authority is independent of the package Registry a user browses, the
// current relay and any URL received in an invitation or directory response.
internal sealed class CompanionHub(Func<Uri, byte[], CancellationToken, Task<byte[]>>? send = null)
{
    internal const string Origin = "https://hub.sunderapp.io";
    private static readonly Lazy<HttpClient> Native = new(() =>
    {
        if (OperatingSystem.IsBrowser()) throw Invalid();
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            MaxResponseContentBufferSize = 32768,
            Timeout = TimeSpan.FromSeconds(12),
        };
    });
    internal static JsonSerializerOptions StrictJson() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6,
    };

    internal async Task<T> PostAsync<TRequest, T>(string action, TRequest request,
        JsonTypeInfo<TRequest> input, JsonTypeInfo<T> output, CancellationToken token) where T : class
    {
        if (action is not ("link" or "connect" or "check" or "pairings")) throw new ArgumentException(nameof(action));
        var url = new Uri($"{Origin}/api/v1/remote/{action}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(13));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, input);
        try
        {
            if (bytes.Length > (action == "pairings" ? 16384 : 8192)) throw Invalid();
            deadline.Token.ThrowIfCancellationRequested();
            var result = await (send ?? SendNativeAsync)(url, bytes, deadline.Token).ConfigureAwait(false);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (result.Length is 0 or > 32768) throw Invalid();
                return JsonSerializer.Deserialize(result, output) ?? throw Invalid();
            }
            finally { CryptographicOperations.ZeroMemory(result); }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException
            || e is OperationCanceledException && !token.IsCancellationRequested) { throw Invalid(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<byte[]> SendNativeAsync(Uri url, byte[] bytes, CancellationToken token)
    {
        if (OperatingSystem.IsBrowser()) throw Invalid();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        using var response = await Native.Value.PostAsync(url, content, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != url
            || response.Content.Headers.ContentType?.MediaType != "application/json") throw Invalid();
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    internal static InvalidDataException Invalid() => new("Hub could not verify remote access.");
}
