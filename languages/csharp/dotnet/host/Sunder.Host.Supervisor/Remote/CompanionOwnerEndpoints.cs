using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Host.Contracts;

namespace Sunder.Host.Supervisor;

internal static class CompanionOwnerEndpoints
{
    private const int MaxCommandBytes = 4096;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 4,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    // Mapped only in the local Supervisor, behind HostBearerTokenValidator.
    // This is not a Runtime gateway route or a companion application operation.
    internal static void MapCompanionOwner(this WebApplication app, Guid instanceId)
    {
        const string route = "/api/host/v1/companions/{instance:guid}";
        app.MapGet(route, (Guid instance, HttpContext context, CompanionOwner owner) =>
            HandleAsync(context, instance == instanceId, owner, write: false));
        app.MapPost(route, (Guid instance, HttpContext context, CompanionOwner owner) =>
            HandleAsync(context, instance == instanceId, owner, write: true));
        app.MapMethods(route + "/desktop/{launch:guid}", ["GET", "DELETE", "POST"],
            (Guid instance, Guid launch, HttpContext context, CompanionOwner owner) =>
                HandleAsync(context, instance == instanceId, owner, HttpMethods.IsDelete(context.Request.Method), launch));
    }

    private static async Task<IResult> HandleAsync(HttpContext context, bool current, CompanionOwner owner, bool write,
        Guid? launch = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)
            || context.Request.Headers.ContainsKey("Origin"))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!current) return Results.Conflict();
        if (context.Request.QueryString.HasValue) return Results.BadRequest();

        try
        {
            if (launch is { } id)
            {
                if (id == Guid.Empty || context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
                    return Results.BadRequest();
                if (HttpMethods.IsPost(context.Request.Method))
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
                        context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
                    context.Response.ContentType = "application/octet-stream";
                    try { await owner.AttachDesktopAsync(id, context.Response.Body, stop.Token); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (IOException) when (context.Response.HasStarted) { context.Abort(); }
                    return Results.Empty;
                }
                await owner.DesktopHandoffAsync(id, abandon: write, context.RequestAborted);
                return Results.Ok(id);
            }
            if (!write) return Results.Ok(owner.Status());
            var request = context.Request;
            if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            if (request.ContentLength > MaxCommandBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            // Enforce the same pre-dispatch bound for chunked commands. Never
            // execute a valid JSON prefix followed by an oversized suffix.
            var buffer = new byte[MaxCommandBytes + 1];
            var size = await request.Body.ReadAtLeastAsync(buffer, buffer.Length,
                throwOnEndOfStream: false, context.RequestAborted);
            if (size > MaxCommandBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var command = JsonSerializer.Deserialize<HostCompanionCommand>(buffer.AsSpan(0, size), Options);
            if (command is null || !CompanionOwner.Valid(command)) return Results.BadRequest();
            return Results.Ok(await owner.ApplyAsync(command, context.RequestAborted));
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (BadHttpRequestException error) { return Results.StatusCode(error.StatusCode); }
        catch (Exception error) when (error is CompanionControlConflictException or InvalidOperationException)
        {
            return Results.Conflict();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or CryptographicException or PlatformNotSupportedException)
        {
            // No local paths, credential provider diagnostics or private data.
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Companion storage is unavailable. Check the local identity and key store.");
        }
    }
}
