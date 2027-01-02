using System.Text.Json;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Callbacks;
using static Sunder.Runtime.Host.Services.CompanionBrowserServices;
using SessionState = Sunder.Runtime.Contracts.PackageCallbackSessionState;

namespace Sunder.Runtime.Host.Services;

// Only a Desktop settings surface can hold this service. The document sees a
// ticket, never the loopback callback ID, OAuth state or provider launch URL.
internal sealed class CompanionPackageCallbacks(RuntimeSessionOwner owner, PackageCallbackServer server,
    RuntimeBrowserPresentationKey key, PackageSourceKind sourceKind, IReadOnlyList<string> handlers)
{
    private const string Prefix = "sunder-callback:";

    internal static bool ValidLaunchUri(string value)
    {
        if (value.Length is 0 or > 4096 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '#')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || uri.Scheme is not ("https" or "http") || uri.Host.Length == 0 || uri.UserInfo.Length != 0) return false;
        // Check the actual authority too: URL parsers normalize alternate IPv4
        // spellings and discard empty user information.
        var authority = value.AsSpan(uri.Scheme.Length + 3);
        var end = authority.IndexOfAny('/', '?');
        if (end >= 0) authority = authority[..end];
        if (authority.Contains('@')) return false;
        if (uri.Scheme == "https") return true;
        return uri.Host is "localhost" or "127.0.0.1" or "[::1]"
            && authority.StartsWith(uri.Host, StringComparison.OrdinalIgnoreCase)
            && (authority.Length == uri.Host.Length || authority[uri.Host.Length] == ':');
    }

    internal void Retire(CancellationToken lifetime, int? startCall = null) => owner.Callbacks.RetirePresentation(lifetime, startCall);

    internal async Task<JsonElement> DispatchAsync(int call, JsonElement request, CancellationToken lifetime, CancellationToken token)
    {
        lifetime.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        if (!lifetime.CanBeCanceled || request.GetProperty("scope").ValueKind != JsonValueKind.Null
            || request.EnumerateObject().Count() != 3) throw Invalid();
        using var lease = owner.State.AcquireLease();
        if (lease.Generation != key.SessionGeneration || owner.State.GetLoadedPackage(lease, key.PackageId) is not { } package
            || package.Source.Kind != sourceKind || package.Source.ContentIdentity != key.SourceContentIdentity
            || package.Descriptor.Version != key.Version || !owner.State.ExecuteIfCurrent(lease, () => true))
            throw Unavailable();

        var operation = request.GetProperty("operation").GetString();
        var args = request.GetProperty("arguments");
        var callbacks = owner.Callbacks;
        if (operation == "callbacks.start")
        {
            if (args.EnumerateObject().Count() != 2 || args.GetProperty("callbackHandlerId").GetString() is not { } handler
                || !handlers.Contains(handler, StringComparer.Ordinal)) throw Invalid();
            var parameters = args.GetProperty("parameters");
            if (parameters.ValueKind != JsonValueKind.Null && parameters.EnumerateObject().Count() > PackageCallbackParameters.MaximumCount)
                throw Invalid();
            using var linked = lease.CreateLinkedCancellation(token, lifetime);
            var started = await callbacks.StartAsync(lease, key.PackageId, handler,
                parameters.Deserialize<Dictionary<string, string>>(), server, linked.Token, lifetime, call) ?? throw Unavailable();
            if (linked.IsCancellationRequested)
            {
                callbacks.Cancel(lease, key.PackageId, started.CallbackSessionId, lifetime);
                linked.Token.ThrowIfCancellationRequested();
            }
            return Status(started);
        }

        if (args.EnumerateObject().Count() != 1) throw Invalid();
        if (operation == "callbacks.launch")
        {
            if (args.GetProperty("launchUri").GetString() is not { } handle || !handle.StartsWith(Prefix, StringComparison.Ordinal)
                || !Guid.TryParseExact(handle.AsSpan(Prefix.Length), "N", out _)) throw Invalid();
            var pending = callbacks.GetStatus(lease, key.PackageId, handle[Prefix.Length..], claimLaunch: true, lifetime)
                ?? throw Unavailable();
            // A distinct response kind is consumed by the trusted shell only.
            return JsonSerializer.SerializeToElement(new { uri = pending.LaunchUri, expires = pending.ExpiresAtUtc.ToUnixTimeMilliseconds() });
        }
        if (args.GetProperty("callbackSessionId").GetString() is not { } id || !Guid.TryParseExact(id, "N", out _))
            throw Invalid();
        return operation switch
        {
            "callbacks.status" => Status(callbacks.GetStatus(lease, key.PackageId, id, presentation: lifetime) ?? throw Unavailable()),
            "callbacks.cancel" => JsonSerializer.SerializeToElement(callbacks.Cancel(lease, key.PackageId, id, lifetime)),
            _ => throw Invalid(),
        };
    }

    private static JsonElement Status(PackageCallbackSessionResponse status)
        => JsonSerializer.SerializeToElement(status with
        {
            // Worker messages can contain provider details or exception text.
            Message = string.Empty,
            LaunchUri = status.State == SessionState.Pending ? Prefix + status.CallbackSessionId : null,
        }, JsonSerializerOptions.Web);
}
