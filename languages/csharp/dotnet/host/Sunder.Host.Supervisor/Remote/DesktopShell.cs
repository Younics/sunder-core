using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.Host.Supervisor;

// Each owner launch gets a different origin, TLS identity and session lifetime.
// The only application route on this server is the pinned workspace channel.
internal sealed class DesktopShell : IAsyncDisposable
{
    private readonly BrowserWorkspace _workspace;
    private readonly Launcher _launcher;
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _shutdown;
    private readonly int _port;

    private DesktopShell(WebApplication app, BrowserWorkspace workspace, int port, Launcher launcher)
    {
        _workspace = workspace;
        _launcher = launcher;
        _port = port;
        _shutdown = CloseAsync(app);
    }

    internal string Launch() => _workspace.Launch(_port);
    internal Guid Id { get; } = Guid.NewGuid();
    internal Task<bool> Authenticated => _workspace.Authenticated;
    internal bool Retired => _stop.Task.IsCompleted || _workspace.Idle.IsCompleted;

    // The launcher attaches before starting the process. Losing that exact
    // owner's connection (including a crash) retires only this launch.
    internal async Task AttachAsync(Stream output, CancellationToken token)
    {
        if (Retired || !_launcher.Attach()) throw new CompanionControlConflictException();
        try
        {
            await output.WriteAsync(Id.ToByteArray(true), token);
            await output.FlushAsync(token);
            await foreach (var panel in _launcher.Panels.Reader.ReadAllAsync(token))
            {
                if (Retired) break;
                await output.WriteAsync(new byte[] { (byte)panel }, token);
                await output.FlushAsync(token);
            }
        }
        finally { await DisposeAsync(); }
    }

    private sealed class Launcher(TimeProvider clock)
    {
        internal readonly Channel<HostDesktopWindow> Panels = Channel.CreateBounded<HostDesktopWindow>(1);
        private int _attached;
        private long? _last;

        internal bool Attach() => Interlocked.Exchange(ref _attached, 1) == 0;

        internal bool Show(HostDesktopWindow panel)
        {
            lock (Panels)
            {
                if (Volatile.Read(ref _attached) == 0 ||
                    _last is { } last && clock.GetElapsedTime(last) < TimeSpan.FromSeconds(1) ||
                    !Panels.Writer.TryWrite(panel)) return false;
                _last = clock.GetTimestamp();
                return true;
            }
        }
    }

    internal static async Task<DesktopShell> StartAsync(DesktopAssets assets, Guid host, Guid instance,
        TimeProvider clock, RuntimeWorkerCoordinator? worker, DesktopPreferenceStore? preferences, CancellationToken token)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 32;
            server.Limits.MaxConcurrentUpgradedConnections = CompanionRelayProtocol.MaxAdmissions;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            server.Limits.MaxRequestBodySize = 0;
            server.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        var workspace = new BrowserWorkspace(host, instance, clock, desktop: true);
        try
        {
            app.UseWebSockets();
            var launcher = new Launcher(clock);
            var desktop = new DesktopConnection(worker, preferences, launcher.Show);
            app.Run(context => HandleAsync(context, assets, workspace.Listener, desktop));
            await app.StartAsync(token).ConfigureAwait(false);
            var port = new Uri(app.Urls.Single()).Port;
            _ = CompanionHost.DesktopOrigin(port);
            return new(app, workspace, port, launcher);
        }
        catch
        {
            await workspace.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task HandleAsync(HttpContext context, DesktopAssets assets,
        CompanionListener listener, DesktopConnection desktop)
    {
        var request = context.Request;
        var connection = context.Connection;
        var response = context.Response;
        var headers = response.Headers;
        var path = request.Path.Value;
        var origin = CompanionHost.DesktopOrigin(connection.LocalPort);
        response.StatusCode = StatusCodes.Status404NotFound;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        if (listener.Lifetime.IsCancellationRequested || request.Method != "GET" || request.Protocol != "HTTP/1.1"
            || !IPAddress.Loopback.Equals(connection.LocalIpAddress) || !IPAddress.Loopback.Equals(connection.RemoteIpAddress)
            || request.Host.Value != $"127.0.0.1:{connection.LocalPort}"
            || path is null || context.Features.Get<IHttpRequestFeature>()?.RawTarget != path
            || request.Headers.ContainsKey("Authorization") || request.Headers.ContainsKey("Cookie")
            || request.ContentLength is not (null or 0) || request.Headers.ContainsKey("Transfer-Encoding")
            || request.Headers.ContainsKey("Origin") && request.Headers.Origin is not [var _]
            || request.Headers.Origin is [var source] && source != origin)
            return;

        if (path == CompanionLoopback.DesktopPath)
        {
            if (request.Headers.Origin.Count != 1 || !context.WebSockets.IsWebSocketRequest
                || context.WebSockets.WebSocketRequestedProtocols is not [CompanionLoopback.DesktopProtocol]) return;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(listener.Lifetime, context.RequestAborted);
            using var abort = lifetime.Token.Register(context.Abort);
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync(CompanionLoopback.DesktopProtocol);
                await using var session = await listener.AcceptAsync(socket, lifetime.Token);
                await desktop.ServeAsync(session, lifetime.Token);
            }
            catch (Exception) { context.Abort(); }
            return;
        }

        if (request.Headers.ContainsKey("Upgrade") || request.Headers.ContainsKey("Service-Worker")
            || request.Headers["Sec-Fetch-Dest"] is ["serviceworker" or "worker" or "sharedworker"]) return;
        using var asset = assets.Open(path);
        if (asset is null) return;
        if (path == "/presentation.html")
        {
            // This resource has its own restrictive meta CSP. Also force an
            // opaque document if a browser navigates to it directly.
            headers.ContentSecurityPolicy = "sandbox allow-scripts; frame-ancestors 'self'; connect-src 'none'";
        }
        else
        {
            headers.ContentSecurityPolicy = "default-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; " +
                "script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:; " +
                "font-src 'self' blob: data:; frame-src 'self'; worker-src 'none'; " +
                $"connect-src 'self' ws://127.0.0.1:{connection.LocalPort}{CompanionLoopback.DesktopPath}";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
        }
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = Path.GetExtension(path) switch
        {
            ".js" => "text/javascript; charset=utf-8",
            ".wasm" => "application/wasm",
            ".css" => "text/css; charset=utf-8",
            ".png" => "image/png",
            ".dat" => "application/octet-stream",
            _ => "text/html; charset=utf-8",
        };
        response.ContentLength = asset.Length;
        await asset.CopyToAsync(response.Body, context.RequestAborted);
    }

    private async Task CloseAsync(WebApplication app)
    {
        await Task.WhenAny(_workspace.Idle, _stop.Task).ConfigureAwait(false);
        _launcher.Panels.Writer.TryComplete();
        try
        {
            await _workspace.DisposeAsync().ConfigureAwait(false);
            await app.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally { await app.DisposeAsync().ConfigureAwait(false); }
    }

    public ValueTask DisposeAsync()
    {
        _stop.TrySetResult();
        return new(_shutdown);
    }
}

internal sealed class DesktopAssets
{
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Func<string, Stream?> _read;

    internal static DesktopAssets? Installed()
    {
        var assembly = typeof(DesktopAssets).Assembly;
        var names = assembly.GetManifestResourceNames().Where(n => n.StartsWith("Desktop/", StringComparison.Ordinal)).ToArray();
        return names.Length == 0 ? null : new(names, assembly.GetManifestResourceStream);
    }

    internal DesktopAssets(IEnumerable<string> names, Func<string, Stream?> read)
    {
        _read = read;
        string[] required = ["index.html", "desktop.js", "launch.js", "profiles.js", "surface.js", "scanner.js",
            "presentation.html", "shell.css", "icons/192.png", "_content/Avalonia.Browser/avalonia.js",
            "_content/Avalonia.Browser/storage.js", "_framework/dotnet.js"];
        foreach (var name in names)
        {
            if (!name.StartsWith("Desktop/", StringComparison.Ordinal)) throw new InvalidDataException();
            var relative = name["Desktop/".Length..];
            if (!required.Contains(relative) && !Framework(relative)) throw new InvalidDataException();
            _paths.Add(relative == "index.html" ? "/" : "/" + relative, name);
        }
        if (required.Any(file => !_paths.ContainsValue("Desktop/" + file))) throw new InvalidDataException();
    }

    private static bool Framework(string relative)
    {
        if (!relative.StartsWith("_framework/", StringComparison.Ordinal)) return false;
        var file = relative["_framework/".Length..];
        if (file.Length is 0 or > 200 || !char.IsAsciiLetterOrDigit(file[0])
            || file.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))) return false;
        return Path.GetExtension(file) == ".wasm" || Path.GetExtension(file) == ".dat" && file.StartsWith("icudt", StringComparison.Ordinal)
            || Path.GetExtension(file) == ".js" && (file.StartsWith("dotnet.runtime.", StringComparison.Ordinal)
                || file.StartsWith("dotnet.native.", StringComparison.Ordinal));
    }

    internal Stream? Open(string path) => _paths.TryGetValue(path, out var name) ? _read(name) : null;
}
