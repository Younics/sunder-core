using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

// Separate server, configuration and services. The Supervisor's owner API
// and Runtime gateway must never be reachable on a LAN or VPN interface.
internal sealed class CompanionNetwork : IAsyncDisposable
{
    private readonly WebApplication _app;
    internal string Addresses { get; }

    private CompanionNetwork(WebApplication app, string addresses) => (_app, Addresses) = (app, addresses);

    internal static async Task<CompanionNetwork> OpenAsync(string addresses, CompanionListener listener,
        CompanionTunnel transport, CancellationToken token)
    {
        var targets = CompanionDirect.Parse(addresses);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = CompanionRelayProtocol.MaxAdmissions;
            options.Limits.MaxConcurrentUpgradedConnections = CompanionRelayProtocol.MaxAdmissions + CompanionRelayProtocol.MaxSessions;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.MaxRequestBodySize = 0;
            foreach (var ip in targets)
                options.Listen(ip, CompanionDirect.Port, listen => listen.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        try
        {
            app.UseWebSockets();
            app.Run(context => HandleAsync(context, listener, transport));
            await app.StartAsync(token).ConfigureAwait(false);
            return new(app, addresses);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static bool Valid(HttpContext context)
    {
        var connection = context.Connection;
        var request = context.Request;
        var local = connection.LocalIpAddress;
        return CompanionDirect.Private(local) && CompanionDirect.Private(connection.RemoteIpAddress)
            && connection.LocalPort == CompanionDirect.Port
            && request.Host.Value == new IPEndPoint(local!, connection.LocalPort).ToString()
            && request.Method == "GET" && request.Protocol == "HTTP/1.1"
            && context.Features.Get<IHttpRequestFeature>()?.RawTarget == CompanionDirect.Path
            && (!request.Headers.ContainsKey("Origin") || request.Headers.Origin is [var origin] && origin == CompanionOrigin.Current)
            && !request.Headers.ContainsKey("Authorization") && !request.Headers.ContainsKey("Cookie")
            && request.ContentLength is null or 0 && !request.Headers.ContainsKey("Transfer-Encoding");
    }

    private static async Task HandleAsync(HttpContext context, CompanionListener listener, CompanionTunnel transport)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (listener.Lifetime.IsCancellationRequested || !Valid(context) || !context.WebSockets.IsWebSocketRequest
            || context.WebSockets.WebSocketRequestedProtocols is not [CompanionDirect.Protocol])
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(listener.Lifetime, context.RequestAborted);
        using var abort = lifetime.Token.Register(context.Abort);
        try
        {
            // The outer WebSocket carries only the existing mutually authenticated
            // TLS stream. Even the invitation secret is sent after checking the pin.
            var socket = await context.WebSockets.AcceptWebSocketAsync(CompanionDirect.Protocol);
            await transport.ServeAsync(listener, socket, lifetime.Token);
        }
        catch (Exception) { context.Abort(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        finally { await _app.DisposeAsync().ConfigureAwait(false); }
    }
}
