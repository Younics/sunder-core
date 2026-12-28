using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Sunder.Companions;

namespace Sunder.App.Services;

// A single, temporary IPv4 loopback receiver for the system browser. The
// fragment never goes through the HTTP request line, history or referrer.
internal static class NativeHubSignIn
{
    internal static async Task<HubReturn> ReceiveAsync(HubChallenge challenge, Func<Uri, Task<bool>> launch,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HubChallenge.Lifetime);
        token = deadline.Token;
        token.ThrowIfCancellationRequested();
        if (challenge.Expired) throw CompanionHub.Invalid();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var authority = $"127.0.0.1:{port}";
        if (!await launch(new Uri($"{challenge.Address}&port={port}")).WaitAsync(token)) throw CompanionHub.Invalid();
        while (!challenge.Expired)
        {
            using var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            request.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var result = await HandleAsync(client.GetStream(), challenge, authority, request.Token).ConfigureAwait(false);
                if (result is not null) return result;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        throw CompanionHub.Invalid();
    }

    private static async Task<HubReturn?> HandleAsync(NetworkStream stream, HubChallenge challenge, string authority,
        CancellationToken token)
    {
        var header = await AppWebContentServer.ReadHeaderAsync(stream, token).ConfigureAwait(false);
        if (header is null) return null;
        var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon < 1 || char.IsWhiteSpace(line[0]) || char.IsWhiteSpace(line[colon - 1])
                || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim())) return null;
        }
        if (lines.Length == 0 || headers.ContainsKey("Transfer-Encoding")) return null;
        var local = headers.GetValueOrDefault("Host") == authority;
        HubReturn? result = null;
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var status = "400 Bad Request";
        var body = "";
        if (local && lines[0] == "GET /sunder-return HTTP/1.1" && !headers.ContainsKey("Content-Length"))
        {
            status = "200 OK";
            body = $$"""
                <!doctype html><html lang="en"><meta charset="utf-8"><title>Sunder</title>
                <meta name="color-scheme" content="dark light">
                <body><h1>Sunder</h1><p>Returning to Sunder Desktop…</p>
                <script nonce="{{nonce}}">
                (() => {
                  const response = location.hash;
                  history.replaceState(null, "", "/sunder-return");
                  const message = document.querySelector("p");
                  message.textContent = "Sign-in was interrupted. Start again in Sunder Desktop.";
                  if (top !== window || response.length > 160) return;
                  fetch("/sunder-return", {method:"POST", body:response, credentials:"omit", mode:"same-origin",
                      referrerPolicy:"no-referrer", cache:"no-store", redirect:"error"})
                    .then(r => { if (r.ok) message.textContent = "Return to Sunder Desktop. You can close this tab."; })
                    .catch(() => {});
                })();
                </script></body></html>
                """;
        }
        else if (local && lines[0] == "POST /sunder-return HTTP/1.1"
            && headers.GetValueOrDefault("Origin") == "http://" + authority
            && int.TryParse(headers.GetValueOrDefault("Content-Length"), out var length) && length is > 0 and <= 160)
        {
            var content = new byte[length];
            await stream.ReadExactlyAsync(content, token).ConfigureAwait(false);
            result = challenge.ReadReturn(Encoding.ASCII.GetString(content));
            if (result is not null) status = "204 No Content";
        }
        var reply = $"HTTP/1.1 {status}\r\nConnection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n"
            + $"Content-Security-Policy: default-src 'none'; base-uri 'none'; frame-ancestors 'none'; connect-src 'self'; script-src 'nonce-{nonce}'\r\n"
            + "Content-Type: text/html; charset=utf-8\r\n"
            + (result is null ? $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" : "") + "\r\n" + body;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), token).ConfigureAwait(false);
        return result;
    }
}
