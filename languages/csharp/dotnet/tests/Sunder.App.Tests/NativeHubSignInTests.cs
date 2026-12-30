using System.Net;
using Sunder.App.Services;
using Sunder.Companions;
using Xunit;

namespace Sunder.App.Tests;

public sealed class NativeHubSignInTests
{
    [Theory]
    [InlineData("device")]
    [InlineData("pairings")]
    [InlineData("host")]
    public async Task OnlyThePendingReturnCanCompleteTheLoopbackHandoff(string purpose)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var challenge = new HubChallenge(purpose);
        var opened = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receive = NativeHubSignIn.ReceiveAsync(challenge, uri => Task.FromResult(opened.TrySetResult(uri)), stop.Token);
        var url = await opened.Task.WaitAsync(stop.Token);
        Assert.StartsWith(challenge.Address.AbsoluteUri + "&port=", url.AbsoluteUri);
        var port = int.Parse(url.Query.Split('=').Last());
        Assert.InRange(port, 1024, 65535);
        var origin = $"http://127.0.0.1:{port}";
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            { BaseAddress = new Uri(origin) };
        using var page = await client.GetAsync("/sunder-return", stop.Token);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.True(page.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", Assert.Single(page.Headers.GetValues("Referrer-Policy")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(page.Headers.GetValues("Content-Security-Policy")));
        var html = await page.Content.ReadAsStringAsync(stop.Token);
        Assert.DoesNotContain(challenge.Digest, html);
        Assert.Contains("history.replaceState", html);

        var approval = new string('a', 64);
        var prefix = $"#hub-v1.{challenge.Digest}.";
        var account = purpose == "host" ? "1234abcd5678" : null;
        var fragment = prefix + approval + (account is null ? "" : "." + account);
        async Task<HttpStatusCode> SendAsync(string value, string? from, string? host = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/sunder-return") { Content = new StringContent(value) };
            if (from is not null) request.Headers.Add("Origin", from);
            if (host is not null) request.Headers.Host = host;
            using var response = await client.SendAsync(request, stop.Token);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(fragment, null));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(fragment, "https://other.invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(fragment, origin, $"localhost:{port}"));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(fragment.PadRight(161, 'a'), origin));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(fragment.Replace(challenge.Digest, new string('b', 64)), origin));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(prefix + approval + (account is null ? ".1234abcd5678" : ""), origin));
        Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(prefix + "invalid", origin));
        Assert.False(receive.IsCompleted);
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(fragment, origin));
        var result = await receive;
        Assert.Equal(new HubReturn(approval, account), result);
        Assert.DoesNotContain(approval, result.ToString());
        challenge.Consume();
        Assert.Null(challenge.ReadReturn(fragment));
    }

    [Fact]
    public async Task ExpiryDuringLaunchStopsTheListenerAndCannotBeRestarted()
    {
        var clock = new Clock();
        using var challenge = new HubChallenge("device", clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var launches = 0;
        Task<bool> Launch(Uri _)
        {
            launches++;
            clock.Now += HubChallenge.Lifetime;
            return Task.FromResult(true);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeHubSignIn.ReceiveAsync(challenge, Launch, stop.Token));
        Assert.Null(challenge.ReadReturn($"#hub-v1.{challenge.Digest}.{new string('a', 64)}"));
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeHubSignIn.ReceiveAsync(challenge, Launch, stop.Token));
        Assert.Equal(1, launches);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task CancellationEndsTheListenerAndLaunchFailureNeverWaitsForAReturn()
    {
        using var challenge = new HubChallenge("device");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeHubSignIn.ReceiveAsync(challenge, _ => Task.FromResult(false), stop.Token));
        var receive = NativeHubSignIn.ReceiveAsync(challenge, _ => Task.FromResult(true), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
    }
}
