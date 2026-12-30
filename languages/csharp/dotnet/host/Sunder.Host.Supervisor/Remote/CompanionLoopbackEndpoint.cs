using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

internal static class CompanionLoopbackEndpoint
{
    internal static void UseCompanionLoopback(this WebApplication app)
    {
        // This branch terminates here for every request, including invalid
        // upgrades. It has no continuation into the owner or Runtime APIs.
        app.MapWhen(context => context.Request.Path.Value == CompanionLoopback.Path, branch =>
        {
            branch.UseWebSockets();
            branch.Run(async context =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (Valid(context) && context.RequestServices.GetRequiredService<CompanionOwner>()
                    .TryServeBrowser((listener, tunnel) => ServeAsync(context, listener, tunnel,
                        app.Lifetime.ApplicationStopping)) is { } handler)
                {
                    await handler;
                    return;
                }
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            });
        });
    }

    private static bool Valid(HttpContext context)
    {
        var request = context.Request;
        var connection = context.Connection;
        return request.Method == "GET" && request.Protocol == "HTTP/1.1"
            && context.Features.Get<IHttpRequestFeature>()?.RawTarget == CompanionLoopback.Path
            && IPAddress.Loopback.Equals(connection.LocalIpAddress)
            && IPAddress.Loopback.Equals(connection.RemoteIpAddress)
            && request.Host.Value == $"127.0.0.1:{connection.LocalPort}"
            && request.Headers.Origin is [var origin] && origin == CompanionOrigin.Current
            && !request.Headers.ContainsKey("Authorization") && !request.Headers.ContainsKey("Cookie")
            && request.ContentLength is null or 0 && !request.Headers.ContainsKey("Transfer-Encoding")
            && context.WebSockets.IsWebSocketRequest
            && context.WebSockets.WebSocketRequestedProtocols is [CompanionLoopback.Protocol];
    }

    private static async Task ServeAsync(HttpContext context, CompanionListener listener, CompanionTunnel tunnel,
        CancellationToken stopping)
    {
        // Never perform network I/O under the owner gate.
        await Task.Yield();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            listener.Lifetime, stopping, context.RequestAborted);
        using var abort = lifetime.Token.Register(context.Abort);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            var socket = await context.WebSockets.AcceptWebSocketAsync(CompanionLoopback.Protocol);
            await tunnel.ServeAsync(listener, socket, lifetime.Token);
        }
        catch (Exception)
        {
            // An interrupted upgrade affects only its own request. In particular,
            // it must not fault a concurrent close or log peer-supplied headers.
            context.Abort();
        }
    }
}
