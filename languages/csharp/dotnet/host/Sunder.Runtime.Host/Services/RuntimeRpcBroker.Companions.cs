using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Rpc;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RuntimeRpcBroker
{
    // Leave room for the endpoint, scope, options and operation envelope.
    // Content references require a separate transfer channel, unavailable here.
    internal static SunderRpcResourceProfile PresentationProfile(RuntimeRpcPolicyOptions policy)
    {
        var valueBytes = Math.Min(policy.MaxPayloadBytes, RuntimeBrowserServiceFrame.MaxMessageBytes - 16 * 1024);
        var depth = Math.Min(policy.MaxPayloadDepth, 60);
        var inline = Math.Min(policy.MaxInlineDecodedBytes, valueBytes / 4 * 3);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = "companion-services.v1",
            rpcValueBytes = valueBytes, valueDepth = depth, valueNodes = policy.MaxPayloadNodes,
            objectMembers = policy.MaxObjectMembers, inlineDecodedBytes = inline, contentReferenceBytes = 0,
        });
        return new(Convert.ToHexStringLower(SHA256.HashData(bytes)), valueBytes, depth,
            policy.MaxPayloadNodes, policy.MaxObjectMembers, inline, 0);
    }

    // A deliberately small subset of the App bridge. Never dispatch a generic
    // Host operation, accept a caller stamp or resolve a path supplied by a view.
    internal async Task<JsonElement?> DispatchPresentationAsync(RuntimeRpcAppCallerSession caller, JsonElement request,
        Func<JsonElement, CancellationToken, Task> emit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var operation = request.GetProperty("operation").GetString();
        var arguments = request.GetProperty("arguments");
        var scopeId = request.GetProperty("scope").GetString();
        var scope = scopeId is null ? null : GetScope(caller, scopeId);
        // Flow control pauses the iterator at yield. Its actual broker lease
        // must still be able to release the provider while the client is idle.
        var streamLifetime = token;
        void ObserveLifetime(CancellationToken lifetime) => streamLifetime = lifetime;
        string Text(string name) => arguments.GetProperty(name).GetString() is { Length: > 0 and <= 512 } text
            ? text : throw CompanionBrowserServices.Invalid();
        SunderRpcEndpointReference Endpoint() => arguments.GetProperty("endpoint")
            .Deserialize<SunderRpcEndpointReference>(JsonSerializerOptions.Web) ?? throw CompanionBrowserServices.Invalid();
        SunderRpcCallOptions? Options() => arguments.GetProperty("options").Deserialize<SunderRpcCallOptions>(JsonSerializerOptions.Web);
        static JsonElement Encode<T>(T value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

        switch (operation)
        {
            case "rpc.profile" when scope is null && arguments.ValueKind == JsonValueKind.Null:
                return Encode(PresentationProfile(_policy));
            case "rpc.scope" when scope is null:
                var options = Options();
                if (options?.DeadlineUtc is null &&
                    (arguments.TryGetProperty("receiverOwned", out var receiver) ? receiver.GetBoolean() : options is null))
                    options = new() { ReceiverOwnedScope = true };
                var opened = CreateCallScope(caller, options, requirePermission: true, token);
                return Encode(new { opened.Id, opened.DeadlineUtc });
            case "rpc.close" when scope is not null:
                await CloseCallScopeAsync(scope);
                return Encode(true);
            case "rpc.discover":
                return Encode(await DiscoverCoreAsync(caller, Text("contractId"), true, token, scope));
            case "rpc.provider":
                return Encode(await GetProviderCoreAsync(caller, Endpoint(), true, token, scope));
            case "rpc.invoke":
                return await InvokeCoreAsync(caller, Endpoint(), Text("serviceId"), Text("methodId"),
                    arguments.GetProperty("request"), Options(), requirePermission: true, token, scope);
            case "rpc.watch":
                await foreach (var item in WatchCoreAsync(caller, arguments.GetProperty("afterRevision").GetInt64(),
                                   arguments.GetProperty("afterSequence").GetInt64(), token, scope, ObserveLifetime))
                    await emit(Encode(item), streamLifetime);
                return null;
            case "rpc.subscribe":
                await foreach (var item in SubscribeCoreAsync(caller, Endpoint(), Text("serviceId"), Text("methodId"),
                                   arguments.GetProperty("request"), Options(), token, scope, ObserveLifetime))
                    await emit(item, streamLifetime);
                return null;
            default:
                throw CompanionBrowserServices.Invalid();
        }
    }
}
