using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Rpc;

namespace Sunder.Runtime.Host.Endpoints;

internal static class RuntimeRpcEndpoints
{
    private static readonly byte[] NewLine = "\n"u8.ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = RuntimeResourcePolicies.ProtocolCeilings.MaximumValueDepth + 8,
    };
    private static readonly long MaxRequestBodyBytes = checked(
        6L * RuntimeResourcePolicies.ProtocolCeilings.MaximumRpcValueBytes + 64 * 1024);
    private static readonly long MaxContentBodyBytes =
        RuntimeResourcePolicies.ProtocolCeilings.MaximumContentReferenceBytes;
    private const string ContentMetadataHeader = "X-Sunder-Rpc-Content-Metadata";

    public static IEndpointRouteBuilder MapRuntimeRpcEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var rpc = endpoints.MapGroup("/rpc");
        rpc.MapWorkerExecutionObservationEndpoints();
        rpc.MapGet("catalog", (RuntimeRpcCatalog catalog) =>
        {
            var snapshot = catalog.GetSnapshot();
            return Results.Ok(new RuntimeRpcCatalogSnapshot(
                snapshot.Revision,
                snapshot.Sequence,
                snapshot.Providers.Select(RuntimeRpcContractMapper.ToProtocol).ToArray(),
                snapshot.ResetRequired));
        });
        rpc.MapGet("catalog/events", (
            long? afterRevision,
            long? afterSequence,
            RuntimeRpcCatalog catalog) =>
        {
            if (afterRevision is < 0 || afterSequence is < 0)
            {
                throw new RuntimeValidationException("RPC catalog revisions and sequences cannot be negative.");
            }
            return Results.Ok(catalog.GetEventPage(afterRevision ?? 0, afterSequence ?? 0));
        });
        rpc.MapGet("permissions", (RuntimeRpcPermissionService permissions) =>
            Results.Ok(permissions.GetSnapshot()));
        rpc.MapPost("permissions/grant", (
            RuntimeRpcPermissionUpdateRequest request,
            RuntimeRpcPermissionService permissions,
            CancellationToken cancellationToken) =>
            permissions.SetAsync(request, RuntimeRpcPermissionState.Granted, cancellationToken))
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("permissions/revoke", (
            RuntimeRpcPermissionUpdateRequest request,
            RuntimeRpcPermissionService permissions,
            CancellationToken cancellationToken) =>
            permissions.SetAsync(request, RuntimeRpcPermissionState.Denied, cancellationToken))
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app-sessions/open", OpenAppSessionAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app-sessions/close", (
            RuntimeRpcAppSessionCloseRequest request,
            HttpContext context) =>
        {
            context.RequestServices.GetRequiredService<RuntimeRpcAppSessionManager>().Close(request.SessionId);
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/call-scopes/open", OpenAppCallScopeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/call-scopes/close", CloseAppCallScopeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/call-scopes/content/register", RegisterAppCallScopeContentAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxContentBodyBytes));
        rpc.MapPost("app/call-scopes/content/open", OpenAppCallScopeContentAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/discover", DiscoverAppAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/provider", GetAppProviderAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/invariant-violation", ReportAppInvariantViolationAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/watch", WatchAppAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/invoke", InvokeAppAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        rpc.MapPost("app/subscribe", SubscribeAppAsync)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
        return endpoints;
    }

    private static Task<RuntimeRpcAppSessionDescriptor> OpenAppSessionAsync(
        RuntimeRpcAppSessionOpenRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var manager = context.RequestServices.GetRequiredService<RuntimeRpcAppSessionManager>();
        try { return manager.OpenAsync(request, cancellationToken, manager.RequiresProcessSupervision ? AppPolicyPeerIdentity.Read(context) : null); }
        catch (PackagePolicyDeniedException error) { throw new RuntimeAppPolicyException(error.Code); }
    }

    private static IResult OpenAppCallScopeAsync(
        RuntimeRpcAppCallScopeOpenRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var scope = context.RequestServices.GetRequiredService<RuntimeRpcBroker>()
                .CreateAppCallScope(
                    request.SessionId,
                    new SunderRpcCallOptions(request.DeadlineUtc) { ReceiverOwnedScope = request.ReceiverOwned },
                    cancellationToken);
            return Results.Ok(new RuntimeRpcAppCallScopeDescriptor(scope.Id, scope.DeadlineUtc));
        }
        catch (SunderRpcException exception)
        {
            return Results.Json(
                ToProtocol(exception.Error),
                statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> CloseAppCallScopeAsync(
        RuntimeRpcAppCallScopeCloseRequest request,
        HttpContext context)
    {
        try
        {
            await context.RequestServices.GetRequiredService<RuntimeRpcBroker>()
                .CloseAppCallScopeAsync(request.SessionId, request.CallScopeId).ConfigureAwait(false);
            return Results.NoContent();
        }
        catch (SunderRpcException exception)
        {
            return Results.Json(ToProtocol(exception.Error), statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> DiscoverAppAsync(
        RuntimeRpcAppDiscoverRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        try
        {
            var snapshot = request.CallScopeId is null
                ? await broker.DiscoverAppAsync(
                    request.SessionId,
                    request.ContractId,
                    cancellationToken).ConfigureAwait(false)
                : await broker.DiscoverScopeAsync(
                    broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                    request.ContractId,
                    cancellationToken).ConfigureAwait(false);
            return Results.Ok(new RuntimeRpcAppDiscoverResponse(
                new RuntimeRpcCatalogSnapshot(
                    snapshot.Revision,
                    snapshot.Sequence,
                    snapshot.Providers.Select(RuntimeRpcContractMapper.ToProtocol).ToArray(),
                    snapshot.ResetRequired),
                null));
        }
        catch (SunderRpcException exception)
        {
            return Results.Ok(new RuntimeRpcAppDiscoverResponse(null, ToProtocol(exception.Error)));
        }
    }

    private static async Task<IResult> InvokeAppAsync(
        RuntimeRpcAppInvokeRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        try
        {
            var response = request.CallScopeId is null
                ? await broker.InvokeAppAsync(
                    request.SessionId,
                    Endpoint(request.EndpointReference),
                    request.ServiceId,
                    request.MethodId,
                    request.Request,
                    new SunderRpcCallOptions(request.DeadlineUtc),
                    cancellationToken).ConfigureAwait(false)
                : await broker.InvokeScopeAsync(
                    broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                    Endpoint(request.EndpointReference),
                    request.ServiceId,
                    request.MethodId,
                    request.Request,
                    new SunderRpcCallOptions(request.DeadlineUtc),
                    cancellationToken).ConfigureAwait(false);
            return Results.Ok(new RuntimeRpcAppInvokeResponse(response, null));
        }
        catch (SunderRpcException exception)
        {
            return Results.Ok(new RuntimeRpcAppInvokeResponse(null, ToProtocol(exception.Error)));
        }
    }

    private static async Task<IResult> GetAppProviderAsync(
        RuntimeRpcAppProviderRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        try
        {
            var provider = request.CallScopeId is null
                ? await broker.GetProviderAppAsync(
                    request.SessionId,
                    Endpoint(request.EndpointReference),
                    cancellationToken).ConfigureAwait(false)
                : await broker.GetProviderScopeAsync(
                    broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                    Endpoint(request.EndpointReference),
                    cancellationToken).ConfigureAwait(false);
            return Results.Ok(new RuntimeRpcAppProviderResponse(
                provider is null ? null : RuntimeRpcContractMapper.ToProtocol(provider),
                null));
        }
        catch (SunderRpcException exception)
        {
            return Results.Ok(new RuntimeRpcAppProviderResponse(null, ToProtocol(exception.Error)));
        }
    }

    private static async Task<IResult> ReportAppInvariantViolationAsync(
        RuntimeRpcAppInvariantViolationRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        try
        {
            var accepted = request.CallScopeId is null
                ? await broker.TryReportInvariantViolationAppAsync(
                    request.SessionId,
                    Endpoint(request.EndpointReference),
                    request.ExceptionMessage,
                    cancellationToken).ConfigureAwait(false)
                : await broker.TryReportInvariantViolationScopeAsync(
                    broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                    Endpoint(request.EndpointReference),
                    new InvalidOperationException(request.ExceptionMessage),
                    cancellationToken).ConfigureAwait(false);
            return Results.Ok(new RuntimeRpcAppInvariantViolationResponse(accepted, null));
        }
        catch (SunderRpcException exception)
        {
            return Results.Ok(new RuntimeRpcAppInvariantViolationResponse(false, ToProtocol(exception.Error)));
        }
    }

    private static async Task WatchAppAsync(
        RuntimeRpcAppWatchRequest request,
        HttpContext context,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        await FlushObservationHeadersAsync(response, cancellationToken);
        try
        {
            var items = request.CallScopeId is null
                ? broker.WatchAppAsync(
                    request.SessionId,
                    request.AfterRevision,
                    request.AfterSequence,
                    cancellationToken)
                : broker.WatchScopeAsync(
                    broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                    request.AfterRevision,
                    request.AfterSequence,
                    cancellationToken);
            await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await WriteFrameAsync(
                    response,
                    new RuntimeRpcAppCatalogFrame(
                        RuntimeRpcAppStreamFrameTypes.Event,
                        RuntimeRpcContractMapper.ToProtocol(item),
                        null),
                    cancellationToken).ConfigureAwait(false);
            }
            await WriteFrameAsync(
                response,
                new RuntimeRpcAppCatalogFrame(RuntimeRpcAppStreamFrameTypes.Completed, null, null),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await WriteFrameAsync(
                response,
                new RuntimeRpcAppCatalogFrame(
                    RuntimeRpcAppStreamFrameTypes.Error,
                    null,
                    ToProtocol(exception)),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task SubscribeAppAsync(
        RuntimeRpcAppInvokeRequest request,
        HttpContext context,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        await FlushObservationHeadersAsync(response, cancellationToken);
        try
        {
            var items = request.CallScopeId is null
                ? broker.SubscribeAppAsync(
                    request.SessionId,
                    Endpoint(request.EndpointReference),
                    request.ServiceId,
                    request.MethodId,
                    request.Request,
                    new SunderRpcCallOptions(request.DeadlineUtc),
                    cancellationToken)
                : broker.SubscribeScopeAsync(
                    broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                    Endpoint(request.EndpointReference),
                    request.ServiceId,
                    request.MethodId,
                    request.Request,
                    new SunderRpcCallOptions(request.DeadlineUtc),
                    cancellationToken);
            await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await WriteFrameAsync(
                    response,
                    new RuntimeRpcAppSubscriptionFrame(
                        RuntimeRpcAppStreamFrameTypes.Event,
                        item,
                        null),
                    cancellationToken).ConfigureAwait(false);
            }
            await WriteFrameAsync(
                response,
                new RuntimeRpcAppSubscriptionFrame(RuntimeRpcAppStreamFrameTypes.Completed, null, null),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await WriteFrameAsync(
                response,
                new RuntimeRpcAppSubscriptionFrame(
                    RuntimeRpcAppStreamFrameTypes.Error,
                    null,
                    ToProtocol(exception)),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IResult> RegisterAppCallScopeContentAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        try
        {
            var metadata = ReadContentMetadata(context.Request);
            var content = await broker.RegisterScopeContentAsync(
                broker.GetAppCallScope(metadata.SessionId, metadata.CallScopeId),
                Endpoint(metadata.EndpointReference),
                context.Request.Body,
                new SunderRpcContentRegistrationOptions(
                    metadata.MediaType,
                    metadata.FileName,
                    metadata.Length,
                    metadata.ExpiresAtUtc,
                    metadata.Repeatability == RuntimeRpcContentRepeatability.SingleUse
                        ? SunderRpcContentRepeatability.SingleUse
                        : SunderRpcContentRepeatability.Repeatable,
                    metadata.MaximumUses),
                cancellationToken).ConfigureAwait(false);
            return Results.Ok(new RuntimeRpcAppContentRegisterResponse(ToProtocol(content), null));
        }
        catch (SunderRpcException exception)
        {
            return Results.Ok(new RuntimeRpcAppContentRegisterResponse(null, ToProtocol(exception.Error)));
        }
    }

    private static async Task<IResult> OpenAppCallScopeContentAsync(
        RuntimeRpcAppContentOpenRequest request,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var broker = context.RequestServices.GetRequiredService<RuntimeRpcBroker>();
        try
        {
            var reference = FromProtocol(request.Reference);
            var stream = await broker.OpenScopeContentAsync(
                broker.GetAppCallScope(request.SessionId, request.CallScopeId),
                reference,
                cancellationToken).ConfigureAwait(false);
            context.Response.RegisterForDispose(stream);
            return Results.Stream(
                stream,
                reference.MediaType,
                reference.FileName,
                enableRangeProcessing: false);
        }
        catch (SunderRpcException exception)
        {
            return Results.Json(ToProtocol(exception.Error), statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static RuntimeRpcAppContentRegisterMetadata ReadContentMetadata(HttpRequest request)
    {
        var encoded = request.Headers[ContentMetadataHeader].ToString();
        if (encoded.Length is <= 0 or > 8192)
        {
            throw new RuntimeValidationException("RPC content metadata is missing or too large.");
        }
        try
        {
            return JsonSerializer.Deserialize<RuntimeRpcAppContentRegisterMetadata>(
                       Convert.FromBase64String(encoded),
                       JsonOptions)
                   ?? throw new RuntimeValidationException("RPC content metadata is empty.");
        }
        catch (FormatException)
        {
            throw new RuntimeValidationException("RPC content metadata encoding is invalid.");
        }
        catch (JsonException)
        {
            throw new RuntimeValidationException("RPC content metadata JSON is invalid.");
        }
    }

    private static RuntimeRpcContentReferenceDescriptor ToProtocol(SunderRpcContentReference reference)
        => new(
            reference.Id,
            reference.Length,
            reference.Sha256,
            reference.MediaType,
            reference.FileName,
            reference.ExpiresAtUtc,
            reference.Repeatability == SunderRpcContentRepeatability.SingleUse
                ? RuntimeRpcContentRepeatability.SingleUse
                : RuntimeRpcContentRepeatability.Repeatable);

    private static SunderRpcContentReference FromProtocol(RuntimeRpcContentReferenceDescriptor reference)
        => new(
            reference.Id,
            reference.Length,
            reference.Sha256,
            reference.MediaType,
            reference.FileName,
            reference.ExpiresAtUtc,
            reference.Repeatability == RuntimeRpcContentRepeatability.SingleUse
                ? SunderRpcContentRepeatability.SingleUse
                : SunderRpcContentRepeatability.Repeatable);

    private static SunderRpcEndpointReference Endpoint(string value)
    {
        try
        {
            return new SunderRpcEndpointReference(value);
        }
        catch (ArgumentException)
        {
            throw new SunderRpcException(new SunderRpcError(
                SunderRpcErrorKind.Validation,
                "rpc.endpoint.invalid",
                "The RPC endpoint reference is invalid."));
        }
    }

    private static RuntimeRpcErrorDescriptor ToProtocol(Exception exception)
        => exception is SunderRpcException rpcException
            ? ToProtocol(rpcException.Error)
            : exception is OperationCanceledException
                ? new RuntimeRpcErrorDescriptor(
                    RuntimeRpcErrorKind.Cancelled,
                    "rpc.call.cancelled",
                    "The RPC call was cancelled.")
                : new RuntimeRpcErrorDescriptor(
                    RuntimeRpcErrorKind.Unavailable,
                    "rpc.transport.unavailable",
                    "The Runtime RPC request could not be completed.");

    private static RuntimeRpcErrorDescriptor ToProtocol(SunderRpcError error)
        => new(
            error.Kind switch
            {
                SunderRpcErrorKind.Domain => RuntimeRpcErrorKind.Domain,
                SunderRpcErrorKind.PermissionDenied => RuntimeRpcErrorKind.PermissionDenied,
                SunderRpcErrorKind.NotFound => RuntimeRpcErrorKind.NotFound,
                SunderRpcErrorKind.StaleEndpoint => RuntimeRpcErrorKind.StaleEndpoint,
                SunderRpcErrorKind.Validation => RuntimeRpcErrorKind.Validation,
                SunderRpcErrorKind.DeadlineExceeded => RuntimeRpcErrorKind.DeadlineExceeded,
                SunderRpcErrorKind.Cancelled => RuntimeRpcErrorKind.Cancelled,
                SunderRpcErrorKind.ResourceExhausted => RuntimeRpcErrorKind.ResourceExhausted,
                SunderRpcErrorKind.Unavailable => RuntimeRpcErrorKind.Unavailable,
                SunderRpcErrorKind.ProviderFaulted => RuntimeRpcErrorKind.ProviderFaulted,
                _ => RuntimeRpcErrorKind.Protocol,
            },
            error.Code,
            error.Message,
            error.DispatchState == SunderRpcDispatchState.NotDispatched
                ? RuntimeRpcDispatchState.NotDispatched
                : RuntimeRpcDispatchState.PossiblyDispatched,
            error.RetrySafety == SunderRpcRetrySafety.Safe
                ? RuntimeRpcRetrySafety.Safe
                : RuntimeRpcRetrySafety.Unsafe,
            error.Details);

    private static Task FlushObservationHeadersAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        response.ContentType = "application/x-ndjson; charset=utf-8";
        // An idle observation may never produce a first frame. Send the headers
        // now so the client's connection/setup deadline ends at establishment.
        return response.Body.FlushAsync(cancellationToken);
    }

    private static async Task WriteFrameAsync<T>(
        HttpResponse response,
        T frame,
        CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, JsonOptions);
        await response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await response.Body.WriteAsync(NewLine, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
