using System.Net;
using System.Text;
using Avalonia;
using Sunder.App.Services;
using Sunder.Package.Format;
using Xunit;

namespace Sunder.App.Tests;

public sealed class AppWebContentServerTests
{
    [Theory]
    [InlineData(300, 200, 18, 1)]
    [InlineData(300, 200, 18, 1.25)]
    [InlineData(300, 200, 18, 2)]
    [InlineData(80, 40, 18, 2)]
    [InlineData(500, 120, 30, 1.5)]
    public void NativeBrowserViewportRectangleFitsEveryRoundedCornerAndTranslatedBoundary(double width, double height, double radius, double scaling)
    {
        var boundary = new Rect(7.25, -3.5, width, height);
        var viewport = AppNativeWebViewViewport.ContainedRectangle(boundary, radius, scaling);
        Assert.True(viewport.Width > 0 && viewport.Height > 0);
        var inset = viewport.X - boundary.X;
        Assert.True(Math.Abs(inset * scaling - Math.Round(inset * scaling)) < 0.00001);
        foreach (var corner in new[] { viewport.TopLeft, viewport.TopRight, viewport.BottomLeft, viewport.BottomRight })
        {
            var center = new Point(corner.X < boundary.Center.X ? boundary.X + radius : boundary.Right - radius,
                corner.Y < boundary.Center.Y ? boundary.Y + radius : boundary.Bottom - radius);
            var delta = corner - center;
            Assert.True(delta.X * delta.X + delta.Y * delta.Y <= radius * radius,
                $"Native viewport corner {corner} escaped rounded boundary {boundary} at {scaling}x.");
        }
        var clipped = viewport.Intersect(new Rect(10, 0, 30, 20));
        Assert.True(viewport.Contains(clipped));
    }

    [Theory]
    [InlineData(0, 200)]
    [InlineData(200, 0)]
    [InlineData(8, 8)]
    public void NativeBrowserViewportCannotLeaveAOnePixelNativeSurfaceWhenTooSmall(double width, double height)
        => Assert.Equal(default, AppNativeWebViewViewport.ContainedRectangle(new Rect(0, 0, width, height), 18, 2));

    [Fact]
    public void SquareBrowserBoundaryDoesNotNeedAnInset()
    {
        var boundary = new Rect(4, 7, 100, 90);
        Assert.Equal(boundary, AppNativeWebViewViewport.ContainedRectangle(boundary, 0, 2));
    }

    [Fact]
    public async Task LocalTabOnlyServesTheOriginalNamedFilesAndRejectsOtherPathsAndOrigins()
    {
        var files = new Dictionary<string, string>
        {
            ["home.htm"] = "<title>Local</title>",
            ["assets/a b.js"] = "window.loaded = true;",
        };
        await using var server = AppWebContentServer.StartSnapshot("home.htm", files);
        files["assets/a b.js"] = "changed";
        files["unlisted.html"] = "private";
        using var client = new HttpClient();
        using var page = await client.GetAsync(server.SnapshotEntry);
        Assert.Equal("<title>Local</title>", await page.Content.ReadAsStringAsync());
        var policy = Header(page, "Content-Security-Policy");
        Assert.Contains("sandbox allow-scripts", policy);
        Assert.Contains("connect-src 'none'", policy);
        Assert.Contains("worker-src 'none'", policy);
        Assert.Contains("form-action 'none'", policy);
        Assert.True(server.ContainsSnapshotFile(server.SnapshotEntry, document: true));
        var asset = new Uri(server.BaseUri, "assets/a%20b.js");
        Assert.False(server.ContainsSnapshotFile(asset, document: true));
        Assert.Equal("window.loaded = true;", await client.GetStringAsync(asset));
        foreach (var path in new[] { "unlisted.html", "home.htm?x=1", "HOME.HTM", "/home.htm", "assets%2Fa%20b.js" })
        {
            var uri = new Uri(server.BaseUri, path);
            Assert.False(server.ContainsSnapshotFile(uri, document: false));
            using var response = await client.GetAsync(uri);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.False(server.ContainsSnapshotFile(new UriBuilder(server.SnapshotEntry) { Host = "localhost" }.Uri, true));
        Assert.Throws<ArgumentException>(() => AppWebContentServer.StartSnapshot("home.htm", new Dictionary<string, string>(files) { ["../secret.js"] = "" }));
        Assert.Throws<ArgumentException>(() => AppWebContentServer.StartSnapshot("home.htm", new Dictionary<string, string>(files) { ["big.js"] = new string('x', 1024 * 1024) }));
    }

    [Fact]
    public async Task ServesOnlyHashedPackageOriginWithStrictHeadersRoutesAndMethods()
    {
        var root = CreateRoot();
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "index.html"),
            "<!doctype html><html><head></head><body>secure app</body></html>",
            Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(root, "assets", "app.js"), "export const ready = true;", Encoding.UTF8);
        try
        {
            await using var server = await AppWebContentServer.StartAsync(root, Target(), CancellationToken.None);
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });

            using var route = await client.GetAsync(server.GetRouteUri("/workspace"));
            var html = await route.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, route.StatusCode);
            Assert.Contains($"<base href=\"{server.BasePath}\">", html, StringComparison.Ordinal);
            var contentSecurityPolicy = Header(route, "Content-Security-Policy");
            Assert.Contains("default-src 'none'", contentSecurityPolicy, StringComparison.Ordinal);
            Assert.Contains("frame-ancestors 'none'", contentSecurityPolicy, StringComparison.Ordinal);
            Assert.Equal("nosniff", Header(route, "X-Content-Type-Options"));
            Assert.Equal("no-store", route.Headers.CacheControl?.ToString());

            using var asset = await client.GetAsync(new Uri(server.BaseUri, "assets/app.js"));
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Contains("immutable", asset.Headers.CacheControl?.ToString(), StringComparison.Ordinal);

            using var headRequest = new HttpRequestMessage(HttpMethod.Head, server.BaseUri);
            using var head = await client.SendAsync(headRequest);
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());

            using var post = await client.PostAsync(server.BaseUri, new StringContent("ignored"));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);

            using var wrongCase = await client.GetAsync(new Uri(server.BaseUri, "Assets/app.js"));
            Assert.Equal(HttpStatusCode.NotFound, wrongCase.StatusCode);
            using var query = await client.GetAsync(new Uri(server.BaseUri + "?leak=1"));
            Assert.Equal(HttpStatusCode.NotFound, query.StatusCode);

            using var forgedHostRequest = new HttpRequestMessage(HttpMethod.Get, server.BaseUri);
            forgedHostRequest.Headers.Host = $"localhost:{server.Origin.Port}";
            using var forgedHost = await client.SendAsync(forgedHostRequest);
            Assert.Equal((HttpStatusCode)421, forgedHost.StatusCode);

            await File.WriteAllTextAsync(Path.Combine(root, "assets", "app.js"), "export const changed = true;", Encoding.UTF8);
            using var changed = await client.GetAsync(new Uri(server.BaseUri, "assets/app.js"));
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static SunderPackageTargetManifest Target()
        => new()
        {
            Role = SunderPackageFormat.AppHostRole,
            Rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
            Kind = SunderPackageFormat.WebTargetKind,
            EntryPoint = "index.html",
            SdkVersion = "1.1.0",
            RequiredHostCapabilities = ["web-bridge.v1"],
            Views =
            [
                new SunderPackageWebViewManifest
                {
                    ViewId = "sample.web.main",
                    DisplayName = "Sample",
                    Route = "/",
                    DefaultPlacement = "middle",
                    ShowInHotbar = true,
                },
                new SunderPackageWebViewManifest
                {
                    ViewId = "sample.web.workspace",
                    DisplayName = "Workspace",
                    Route = "/workspace",
                    DefaultPlacement = "rightTop",
                    ShowInHotbar = false,
                },
            ],
        };

    private static string Header(HttpResponseMessage response, string name)
        => Assert.Single(response.Headers.GetValues(name));

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-app-web-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
