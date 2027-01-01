using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Rpc;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class RuntimeRpcBroker
{
    private int PresentationContentBytes => _contentStore is null ? 0
        : checked((int)Math.Min(_transportPolicy.MaxRpcContentBytes, 32 * 1024 * 1024));

    // Leave room for the endpoint, scope, options and operation envelope.
    internal static SunderRpcResourceProfile PresentationProfile(RuntimeRpcPolicyOptions policy, int contentReferenceBytes = 0)
    {
        var valueBytes = Math.Min(policy.MaxPayloadBytes, RuntimeBrowserServiceFrame.MaxMessageBytes - 16 * 1024);
        var depth = Math.Min(policy.MaxPayloadDepth, 60);
        var inline = Math.Min(policy.MaxInlineDecodedBytes, valueBytes / 4 * 3);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = "companion-services.v1",
            rpcValueBytes = valueBytes, valueDepth = depth, valueNodes = policy.MaxPayloadNodes,
            objectMembers = policy.MaxObjectMembers, inlineDecodedBytes = inline, contentReferenceBytes,
        });
        return new(Convert.ToHexStringLower(SHA256.HashData(bytes)), valueBytes, depth,
            policy.MaxPayloadNodes, policy.MaxObjectMembers, inline, contentReferenceBytes);
    }

    // A deliberately small subset of the App bridge. Never dispatch a generic
    // Host operation, accept a caller stamp or resolve a path supplied by a view.
    internal async Task<JsonElement?> DispatchPresentationAsync(RuntimeRpcAppCallerSession caller, JsonElement request,
        Func<JsonElement, CancellationToken, Task> emit,
        Func<int, CancellationToken, Task<ReadOnlyMemory<byte>>> requestInput, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var operation = request.GetProperty("operation").GetString();
        if (operation is "rpc.content.write" or "rpc.content.read"
            && caller.BrowserResources is { } resources && !resources.Contains(operation))
            throw PermissionDenied(caller.PackageId, operation);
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
                // Older generated clients cannot open or supply content.
                return Encode(PresentationProfile(_policy, request.TryGetProperty("content", out var enabled)
                    && enabled.ValueKind == JsonValueKind.True && caller.BrowserResources is not { Count: 0 }
                    ? PresentationContentBytes : 0));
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
            case "rpc.content.write" when scope is not null && PresentationContentBytes > 0:
                if (arguments.EnumerateObject().Count() != 2) throw CompanionBrowserServices.Invalid();
                var registration = arguments.GetProperty("options").Deserialize<SunderRpcContentRegistrationOptions>(
                    JsonSerializerOptions.Web) ?? throw CompanionBrowserServices.Invalid();
                if (registration.Length < 0 || !Enum.IsDefined(registration.Repeatability))
                    throw CompanionBrowserServices.Invalid();
                if (registration.Length > PresentationContentBytes) throw ContentLimit();
                using (var upload = new PresentationUpload(requestInput, (int)(registration.Length ?? PresentationContentBytes)))
                    return Encode(await RegisterScopeContentAsync(scope, Endpoint(), upload, registration, token));
            case "rpc.content.read" when scope is not null && PresentationContentBytes > 0:
                if (arguments.EnumerateObject().Count() != 1) throw CompanionBrowserServices.Invalid();
                var reference = arguments.GetProperty("reference").Deserialize<SunderRpcContentReference>(
                    JsonSerializerOptions.Web) ?? throw CompanionBrowserServices.Invalid();
                if (reference.Length > PresentationContentBytes) throw ContentLimit();
                await ReadPresentationContentAsync(scope, reference, emit, token);
                return null;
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

    private static SunderRpcException ContentLimit()
        => ResourceExhausted("rpc.content.reference-byte-limit", "Content exceeds the presentation transfer limit.");

    private async Task ReadPresentationContentAsync(RuntimeRpcCallerScopeState scope, SunderRpcContentReference reference,
        Func<JsonElement, CancellationToken, Task> emit, CancellationToken token)
    {
        await using var stream = OpenScopeContent(scope, reference, token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, stream.RevocationToken);
        // Leave room for base64 and JSON within one outbound fragment.
        var buffer = new byte[12 * 1024];
        long length = 0;
        while (true)
        {
            var count = await stream.ReadAsync(buffer, lifetime.Token);
            if (count == 0) break;
            length += count;
            if (length > reference.Length) throw CompanionBrowserServices.Invalid();
            await emit(JsonSerializer.SerializeToElement(buffer.AsMemory(0, count)), lifetime.Token);
        }
        if (length != reference.Length) throw CompanionBrowserServices.Invalid();
    }

    // The content store pulls only after endpoint, permission and quota
    // admission. Its cancellation token includes the scope and both parties.
    private sealed class PresentationUpload(
        Func<int, CancellationToken, Task<ReadOnlyMemory<byte>>> requestInput, int limit) : Stream
    {
        private int _remaining = limit;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            var size = Math.Min(Math.Min(_remaining + 1, buffer.Length), RuntimeBrowserServiceFrame.MaxFragmentBytes);
            var data = await requestInput(size, cancellationToken);
            if (data.Length > _remaining) throw ContentLimit();
            data.CopyTo(buffer);
            _remaining -= data.Length;
            return data.Length;
        }
    }
}
