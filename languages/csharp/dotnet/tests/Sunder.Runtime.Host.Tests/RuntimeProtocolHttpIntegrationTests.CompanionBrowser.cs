using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Endpoints;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RuntimeProtocolHttpIntegrationTests
{
    [Fact]
    public Task CompanionBrowser_RechecksLiveAuthorityAndGenerationForCachedRanges()
        => CheckInstalledPresentationAsync(usesRpc: true);

    [Fact]
    public Task CompanionBrowser_VisualOnlyTargetCanReadItsViewButCannotOpenACaller()
        => CheckInstalledPresentationAsync(usesRpc: false);

    private static RuntimeRpcAppCallerSession PresentationCaller(RuntimeRpcBrokerFixture.RpcFixture fixture,
        string session, params string[] methods)
    {
        var native = fixture.AppSessions.GetRequired(session);
        var caller = new RuntimeRpcAppCallerSession(native.Source, native.PackageId, native.PackageVersion,
            native.ManifestSha256, native.RpcContractUses, native.RpcContracts, fixture.Owner.Generation, Guid.NewGuid(), methods)
        {
            SessionId = "companion_" + Guid.NewGuid().ToString("N"),
        };
        caller.BindSession(fixture.Owner.State.ActiveSession);
        return caller;
    }

    [Theory]
    [InlineData("rpc.invoke", "send", "example.rpc:messages:watch")]
    [InlineData("rpc.subscribe", "watch", "example.rpc:messages:send")]
    [InlineData("rpc.invoke", "send", "other.rpc:messages:send")]
    [InlineData("rpc.invoke", "send", "example.rpc:other:send")]
    [InlineData("rpc.invoke", "send", null)]
    [InlineData("rpc.invoke", "send", "example.rpc:messages:watch", true)]
    [InlineData("rpc.subscribe", "watch", "example.rpc:messages:send", true)]
    public async Task CompanionBrowser_MethodSelectionNarrowsExistingGrantsBeforeDispatch(
        string operation, string methodId, string? selection, bool owner = false)
    {
        await using var fixture = new RuntimeRpcBrokerFixture.RpcFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var calls = 0;
        await fixture.PublishAsync(new RuntimeRpcBrokerFixture.TestHandler
        {
            Unary = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(JsonSerializer.SerializeToElement(new { accepted = true }));
            },
            Stream = (_, _) => { Interlocked.Increment(ref calls); throw new InvalidOperationException(); },
        }, webCaller: !owner,
            providerAudience: owner ? SunderPackageFormat.OwnerProviderAudience : SunderPackageFormat.PublicProviderAudience,
            transform: package => owner && package.Source.PackageId == "provider.package"
                ? RuntimeRpcTestPackages.AddWebTarget(package, RuntimeRpcTestPackages.Contract(), true) : package);
        var packageId = owner ? "provider.package" : "caller.package";
        var (session, manifest, _) = await fixture.OpenAppCallerAsync(packageId);
        if (!owner)
            foreach (var action in new[] { "discover", "invoke", "subscribe" })
                await fixture.GrantAsync(packageId, manifest, action, SunderPackageFormat.AppHostRole);
        var native = fixture.AppSessions.GetRequired(session.SessionId);
        var endpoint = Assert.Single((await fixture.Broker.DiscoverAppAsync(session.SessionId, "example.rpc", token)).Providers).Endpoint;
        var key = new RuntimeBrowserPresentationKey(Guid.NewGuid(), fixture.Owner.Generation,
            native.PackageId, native.PackageVersion, new('a', 64));
        Assert.Throws<RuntimeValidationException>(() =>
            new CompanionServiceSurface(Guid.NewGuid(), key, native, fixture.Broker, token));
        var caller = PresentationCaller(fixture, session.SessionId, selection is null ? [] : [selection]);
        var surface = new CompanionServiceSurface(Guid.NewGuid(), key, caller, fixture.Broker, token);
        var request = new { message = "native only" };
        async Task<RuntimeBrowserServiceFrame> Send(int n, string op, object arguments, string? scope = null)
        {
            surface.Accept(new(surface.Id, "submit", n,
                JsonSerializer.SerializeToUtf8Bytes(new { operation = op, scope, arguments }, JsonSerializerOptions.Web)));
            return await surface.TakeAsync(token);
        }
        try
        {
            var catalog = await Send(1, "rpc.discover", new { contractId = "example.rpc" });
            Assert.Equal(caller.RpcContractUses.Count == 0 ? "error" : "value", catalog.Kind);
            var open = await Send(2, "rpc.scope", new { options = (object?)null, receiverOwned = true });
            var scope = JsonElement.Parse(open.Data.Span).GetProperty("id").GetString();
            var args = new { endpoint, serviceId = "messages", methodId, request, options = (object?)null,
                contractId = "other.rpc", role = "app", native = true };
            foreach (var denial in new[] { await Send(3, operation, args), await Send(4, operation, args, scope) })
            {
                Assert.Equal("error", denial.Kind);
                Assert.Equal("rpc.permission.denied", JsonElement.Parse(denial.Data.Span).GetProperty("error").GetProperty("code").GetString());
            }
            Assert.Equal(0, calls);
            await fixture.Broker.InvokeAppAsync(session.SessionId, endpoint, "messages", "send",
                JsonSerializer.SerializeToElement(request), null, token);
            Assert.Equal(1, calls);
        }
        finally { surface.Retire(); }
    }

    [Fact]
    public async Task CompanionBrowser_ContentUsesTheGrantedEndpointAndExactScopeInBothDirections()
    {
        const int capacity = RuntimeBrowserServiceFrame.MaxFragmentBytes + 53;
        await using var fixture = new RuntimeRpcBrokerFixture.RpcFixture(
            transportPolicy: new() { MaxRpcContentBytes = capacity });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = stop.Token;
        var bytes = Enumerable.Range(0, capacity).Select(i => (byte)(i % 251)).ToArray();
        SunderRpcContentReference? sent = null, received = null, retained = null;
        await fixture.PublishAsync(new RuntimeRpcBrokerFixture.TestHandler
        {
            UnaryWithContext = async (context, _, cancellation) =>
            {
                await using var input = await context.OpenContentAsync(sent!, cancellation);
                using var copy = new MemoryStream();
                await input.CopyToAsync(copy, cancellation);
                Assert.Equal(bytes, copy.ToArray());
                copy.Position = 0;
                received = await context.RegisterContentAsync(copy, new("application/octet-stream", "reply.bin", bytes.Length),
                    cancellation);
                copy.Position = 0;
                retained = await context.RegisterContentAsync(copy, new("application/octet-stream", "later.bin", bytes.Length),
                    cancellation);
                return JsonSerializer.SerializeToElement(new { accepted = true });
            },
        }, webCaller: true);
        var (session, manifest, _) = await fixture.OpenAppCallerAsync();
        var caller = PresentationCaller(fixture, session.SessionId, "example.rpc:messages:send");
        var id = Guid.NewGuid();
        var surface = new CompanionServiceSurface(id,
            new(Guid.NewGuid(), fixture.Owner.Generation, caller.PackageId, caller.PackageVersion, new('a', 64)),
            caller, fixture.Broker, token);
        var n = 0;
        int Submit(string operation, object? arguments, string? scope = null)
        {
            surface.Accept(new(id, "submit", ++n, JsonSerializer.SerializeToUtf8Bytes(
                new { operation, scope, arguments, content = true }, JsonSerializerOptions.Web)));
            return n;
        }

        async Task<JsonElement> Receive(int number, string kind)
        {
            var reply = await surface.TakeAsync(token);
            Assert.Equal((number, kind), (reply.Call, reply.Kind));
            return reply.Data.IsEmpty ? default : JsonElement.Parse(reply.Data.Span);
        }

        async Task<string> Open()
            => (await Receive(Submit("rpc.scope", new { options = (object?)null, receiverOwned = true }), "value"))
                .GetProperty("id").GetString()!;

        try
        {
            var profile = await Receive(Submit("rpc.profile", null), "value");
            var limit = profile.GetProperty("maximumContentReferenceBytes").GetInt32();
            Assert.Equal(capacity, limit);
            Assert.NotEqual(RuntimeRpcBroker.PresentationProfile(new()).EffectiveProfileHash,
                profile.GetProperty("effectiveProfileHash").GetString());
            var scope = await Open();
            var sibling = await Open();
            await fixture.GrantAsync("caller.package", manifest, "discover", SunderPackageFormat.AppHostRole);
            var endpoint = Assert.Single((await fixture.Broker.DiscoverAppAsync(session.SessionId, "example.rpc", token)).Providers).Endpoint;
            object Upload(long? length) => new { endpoint, options = new SunderRpcContentRegistrationOptions(
                "application/octet-stream", "request.bin", length) };

            await Receive(Submit("rpc.content.write", Upload(null)), "failed");
            await Receive(Submit("rpc.content.write", Upload(null), scope), "error");
            var denied = await Receive(Submit("rpc.invoke", new { endpoint, serviceId = "messages", methodId = "send",
                request = new { message = "selected but ungranted" }, options = (object?)null }, scope), "error");
            Assert.Equal("rpc.permission.denied", denied.GetProperty("error").GetProperty("code").GetString());
            await fixture.GrantAsync("caller.package", manifest, "invoke", SunderPackageFormat.AppHostRole);
            await Receive(Submit("rpc.content.write", new { endpoint, options = new { fileName = "test",
                mediaType = "text/plain", repeatability = 99 } }, scope), "failed");
            await Receive(Submit("rpc.content.write", Upload(limit + 1L), scope), "error");
            var truncated = Submit("rpc.content.write", Upload(3), scope);
            Assert.Equal(4, (await Receive(truncated, "item")).GetInt32());
            Assert.Throws<RuntimeValidationException>(() => surface.Accept(new(id, "advance", truncated, default)));
            Assert.Throws<RuntimeValidationException>(() => surface.Accept(new(id, "supply", truncated, new byte[5])));
            surface.Accept(new(id, "supply", truncated, default));
            await Receive(truncated, "failed");
            var overlong = Submit("rpc.content.write", Upload(0), scope);
            Assert.Equal(1, (await Receive(overlong, "item")).GetInt32());
            surface.Accept(new(id, "supply", overlong, new byte[1]));
            await Receive(overlong, "error");
            Assert.Empty(fixture.GetTransferFiles());
            var upload = Submit("rpc.content.write", Upload(bytes.Length), scope);
            for (int offset = 0; ;)
            {
                var size = (await Receive(upload, "item")).GetInt32();
                Assert.InRange(size, 1, RuntimeBrowserServiceFrame.MaxFragmentBytes);
                var count = Math.Min(size, bytes.Length - offset);
                surface.Accept(new(id, "supply", upload, bytes.AsMemory(offset, count)));
                if (count == 0) break;
                offset += count;
            }
            sent = (await Receive(upload, "value")).Deserialize<SunderRpcContentReference>(JsonSerializerOptions.Web);
            Assert.Equal(bytes.Length, sent!.Length);
            await Receive(Submit("rpc.invoke", new { endpoint, serviceId = "messages", methodId = "send",
                request = new { message = "content" }, options = (object?)null }, scope), "value");
            Assert.NotNull(received);
            var read = new { reference = received };
            await Receive(Submit("rpc.content.read", new { reference = received, filePath = "file.txt" }, scope), "failed");
            await Receive(Submit("rpc.content.read", read, sibling), "error");
            await Receive(Submit("rpc.content.read", new { reference = received with { Length = 1 } }, scope), "error");
            var download = Submit("rpc.content.read", read, scope);
            using var result = new MemoryStream();
            while (result.Length < bytes.Length)
            {
                var chunk = (await Receive(download, "item")).GetBytesFromBase64();
                Assert.InRange(chunk.Length, 1, RuntimeBrowserServiceFrame.MaxFragmentBytes);
                result.Write(chunk);
                surface.Accept(new(id, "advance", download, default));
            }
            await Receive(download, "end");
            Assert.Equal(bytes, result.ToArray());
            await Receive(Submit("rpc.content.read", read, scope), "error");

            // A completed invocation can leave a reference in the scope.
            // Restoring access must not revive bytes from the old grant.
            Assert.NotNull(retained);
            await fixture.RevokeAsync("invoke", manifest, SunderPackageFormat.AppHostRole);
            var later = new { reference = retained };
            await Receive(Submit("rpc.content.read", later, scope), "error");
            await fixture.GrantAsync("caller.package", manifest, "invoke", SunderPackageFormat.AppHostRole);
            await Receive(Submit("rpc.content.read", later, scope), "error");

            var pending = Submit("rpc.content.write", Upload(null), scope);
            await Receive(pending, "item");
            Assert.Contains(fixture.GetTransferFiles(), path => path.EndsWith(".partial", StringComparison.Ordinal));
            await Receive(Submit("rpc.close", null, scope), "value");
            // A paused sender must not hold a provider lease or partial file
            // until it next advances. Only the terminal reply waits for it.
            while (fixture.GetTransferFiles().Length > 0) await Task.Delay(10, token);
            surface.Accept(new(id, "supply", pending, default));
            await Receive(pending, "error");
            await Receive(Submit("rpc.close", null, sibling), "value");
            Assert.Empty(fixture.GetTransferFiles());
        }
        finally { surface.Retire(); }
    }

    [Fact]
    public async Task CompanionBrowser_PausedItemReleasesProviderOnScopeClosureWithoutBlockingOtherCalls()
    {
        await using var fixture = new RuntimeRpcBrokerFixture.RpcFixture();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<JsonElement> Messages(JsonElement request)
        {
            try
            {
                yield return JsonSerializer.SerializeToElement(new { accepted = true });
                await Task.Yield();
            }
            finally
            {
                if (request.GetProperty("message").GetString() == "paused") disposed.TrySetResult();
            }
        }
        await fixture.PublishAsync(new RuntimeRpcBrokerFixture.TestHandler
        {
            Stream = (request, _) => Messages(request),
            Unary = async (_, cancellation) =>
            {
                invoked.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
                finally { if (cancellation.IsCancellationRequested) cancelled.SetResult(); }
                throw new InvalidOperationException();
            },
        }, webCaller: true);
        var (session, manifest, _) = await fixture.OpenAppCallerAsync();
        foreach (var action in new[] { "discover", "invoke", "subscribe" })
            await fixture.GrantAsync("caller.package", manifest, action, SunderPackageFormat.AppHostRole);
        var caller = PresentationCaller(fixture, session.SessionId, "example.rpc:messages:send", "example.rpc:messages:watch");
        var catalog = await fixture.Broker.DiscoverAppAsync(session.SessionId, "example.rpc", token);
        var endpoint = Assert.Single(catalog.Providers).Endpoint;
        var id = Guid.NewGuid();
        var surface = new CompanionServiceSurface(id,
            new(Guid.NewGuid(), fixture.Owner.Generation, caller.PackageId, caller.PackageVersion, new('a', 64)),
            caller, fixture.Broker, token);
        void Submit(int call, string operation, object? arguments, string? scope = null)
            => surface.Accept(new(id, "submit", call, JsonSerializer.SerializeToUtf8Bytes(
                new { operation, scope, arguments }, JsonSerializerOptions.Web)));
        object Message(string methodId, string message)
            => new { endpoint, serviceId = "messages", methodId, request = new { message }, options = (object?)null };
        async Task<JsonElement> Receive(int number, string kind)
        {
            var reply = await surface.TakeAsync(token);
            Assert.Equal((number, kind), (reply.Call, reply.Kind));
            return reply.Data.IsEmpty ? default : JsonElement.Parse(reply.Data.Span);
        }
        try
        {
            Submit(1, "rpc.scope", new { options = (object?)null, receiverOwned = true });
            var scope = (await Receive(1, "value")).GetProperty("id").GetString();
            Submit(2, "rpc.subscribe", Message("watch", "paused"), scope);
            await Receive(2, "item");
            Submit(3, "rpc.invoke", Message("send", "cancel"));
            await invoked.Task.WaitAsync(token);
            Submit(4, "rpc.subscribe", Message("watch", "other"));
            await Receive(4, "item");
            surface.Accept(new(id, "cancel", 3, default));
            await cancelled.Task.WaitAsync(token);
            surface.Accept(new(id, "advance", 4, default));
            await Receive(4, "end");
            Assert.False(disposed.Task.IsCompleted);

            Submit(5, "rpc.close", null, scope);
            await Receive(5, "value");
            // The frame may never advance again. Release the provider now;
            // send the terminal reply only when the consumer asks for it.
            await disposed.Task.WaitAsync(token);
            surface.Accept(new(id, "advance", 2, default));
            await Receive(2, "failed");
        }
        finally { surface.Retire(); }
    }

    private static async Task CheckInstalledPresentationAsync(bool usesRpc)
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-companion-browser");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string id = "example.browser";
        const string version = "1.0.0";
        var source = CanonicalPackageTestBuilder.WriteExplodedPackage(temporary.GetPath("source"),
            id, version, typeof(RuntimeProtocolHttpIntegrationTests).Assembly.Location, roles: ["app"]);
        var path = Path.Combine(source, SunderPackageFormat.ManifestPath);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        CanonicalPackageTestBuilder.AddBrowserPresentation(source, manifest);
        var artwork = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAgH/VscvDQAAAABJRU5ErkJggg==");
        manifest["targets"]!.AsArray().Last()!["views"]![0]!["icon"] = "assets/home.png";
        foreach (var root in new[] { "shared", "app/browser-wasm" })
        {
            var assets = Directory.CreateDirectory(Path.Combine(source, "payload", root, "assets"));
            File.WriteAllBytes(Path.Combine(assets.FullName, "home.png"), artwork);
        }
        if (usesRpc) manifest["targets"]!.AsArray().Last()!["requiredHostCapabilities"]!.AsArray().Add("rpc.v1");
        File.WriteAllText(path, manifest.ToJsonString());
        var payload = Path.Combine(source, "payload", "app", "browser-wasm");
        var bytes = Enumerable.Range(0, RuntimeBrowserChunk.CompressedBlockBytes + 7).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(payload, "app.wasm"), bytes);
        var random = new byte[RuntimeBrowserChunk.CompressedBlockBytes];
        new Random(2471).NextBytes(random);
        File.WriteAllBytes(Path.Combine(payload, "binary.bin"), random);
        for (var i = 3; i < RuntimeBrowserPage.PageSize + RuntimeBrowserPage.FileBatchSize; ++i)
            File.WriteAllText(Path.Combine(payload, $"data-{i}.js"), $"/* {i} */");
        CanonicalPackageTestBuilder.WriteContentIndex(source);
        var archive = temporary.GetPath("presentation.sunderpkg");
        ZipFile.CreateFromDirectory(source, archive);
        var subject = new RegistryPackageVersionIdentity(id, version, PackageSessionPreparer.ComputeContentIdentity(source));

        await using var server = await PresentationServer(policy);
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        using var client = new RuntimeManagementClient(() => new(server.BaseUri, RuntimeHttpServer.Token), new HttpClientHandler());
        using var http = new HttpClient { BaseAddress = server.BaseUri };
        try
        {
            owner.MarkReady();
            var installed = await client.ApplyLocalPackageAsync(archive, id, false, false);
            Assert.True(installed.Success, installed.Message);
            File.Delete(archive);
            var catalog = await client.GetCompanionPackagesAsync(0);
            var package = Assert.Single(catalog.Packages);
            Assert.True(package.HasBrowserPresentation);
            var key = new RuntimeBrowserPresentationKey(catalog.RuntimeInstanceId, catalog.SessionGeneration,
                id, version, package.SourceContentIdentity);
            var request = new RuntimeBrowserPageRequest(key, null, 0);
            var menu = new RuntimeCompanionMenuRequest(key.RuntimeInstanceId, key.SessionGeneration, 0);
            var attempted = new RuntimeCompanionManagementCall(Guid.NewGuid(), true, new(key.RuntimeInstanceId, "installed"));
            Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ManageCompanionAsync(attempted, CancellationToken.None, () => new(server.BaseUri, RuntimeHttpServer.Token)))).StatusCode);
            using var privateMenu = await http.PostAsJsonAsync("api/v1/packages/companion/menu", menu);
            Assert.Equal(HttpStatusCode.Unauthorized, privateMenu.StatusCode);
            var menuPage = await client.ReadCompanionMenuAsync(menu);
            var contribution = Assert.Single(menuPage.Items);
            Assert.Equal(package, contribution.Package);
            Assert.Equal(id + ".main", contribution.View?.ViewId);
            Assert.Equal(artwork.Length, contribution.IconBytes);
            var grouped = menu with { IncludeSettingsGroups = true };
            var groupedPage = await client.ReadCompanionMenuAsync(grouped);
            Assert.Equal(grouped, groupedPage.Request);
            Assert.Equal(contribution, Assert.Single(groupedPage.Items));
            var icon = menu with { IconSha256 = contribution.IconSha256 };
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadCompanionMenuAsync(icon with { IncludeSettingsGroups = true }))).StatusCode);
            Assert.Equal(artwork, (await client.ReadCompanionMenuAsync(icon)).Icon.ToArray());
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadCompanionMenuAsync(icon with { IconSha256 = new string('d', 64) }))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadCompanionMenuAsync(menu with { Offset = 1 }))).StatusCode);
            const string endpoint = "api/v1/packages/companion/browser/page";
            using var anonymous = await http.PostAsJsonAsync(endpoint, request);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            var store = server.Services.GetRequiredService<InstalledPackageStore>();
            var record = Assert.Single(await store.ListAsync());
            Assert.Equal(subject, InstalledPackagePolicyRecord.Subject(record));
            Assert.Null(record.Policy);
            var local = await client.ReadBrowserPageAsync(request);
            Assert.Equal(id + ".main", Assert.Single(local.Views).ViewId);
            var services = server.Services.GetRequiredService<CompanionBrowserServices>();
            var service = new RuntimeBrowserServiceRequest(Guid.NewGuid(), new(Guid.NewGuid(), "open", 0, default,
                new(key, local.ProjectionIdentity, 0), id + ".main"));
            if (!usesRpc)
            {
                await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(service, default));
                var iconUri = client.CreatePackageAssetUri(id, "assets/home.png");
                using var denied = await http.GetAsync(iconUri);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RuntimeHttpServer.Token);
                using var image = await http.GetAsync(iconUri, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.OK, image.StatusCode);
                Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
                Assert.Equal(artwork.Length, image.Content.Headers.ContentLength);
                Assert.Equal(artwork, await image.Content.ReadAsByteArrayAsync());
                using var unsupported = await http.GetAsync(client.CreatePackageAssetUri(id, "assets/home.txt"));
                Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
                return;
            }
            await store.WriteAsync([record with { Policy = policy.Cache.CaptureInstalled(record) }]);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(request))).StatusCode);
            await policy.RefreshAsync([subject]);
            await store.WriteAsync([record with { Policy = policy.Cache.CaptureInstalled(record) }]);
            var first = await client.ReadBrowserPageAsync(request);
            Assert.Equal(local.ProjectionIdentity, first.ProjectionIdentity);
            Assert.Equal(id + ".main", Assert.Single(first.Views).ViewId);
            Assert.Equal(RuntimeBrowserPage.PageSize, first.Files.Count);
            var continuation = new RuntimeBrowserPageRequest(key, first.ProjectionIdentity, 1);
            var ordinary = await client.ReadBrowserPageAsync(continuation);
            Assert.Equal(RuntimeBrowserPage.PageSize, ordinary.Files.Count);
            var batch = continuation with { BatchFiles = true };
            var combined = await client.ReadBrowserPageAsync(batch);
            Assert.Empty(combined.Views);
            Assert.Equal(RuntimeBrowserPage.FileBatchSize, combined.Files.Count);
            Assert.Equal(ordinary.Files, combined.Files.Take(RuntimeBrowserPage.PageSize));
            var last = await client.ReadBrowserPageAsync(batch with { Page = 1 + combined.Files.Count / RuntimeBrowserPage.PageSize });
            Assert.Empty(last.Views);
            Assert.Equal("index.html", Assert.Single(last.Files).Name);
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(batch with { Page = 0 }))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(batch with { ProjectionIdentity = new string('0', 64) }))).StatusCode);
            var asset = first.Files[0];
            Assert.Equal("app.wasm", asset.Name);
            var range = new RuntimeBrowserChunkRequest(key, first.ProjectionIdentity, asset.Sha256, 0);
            var chunk = await client.ReadBrowserChunkAsync(range);
            Assert.Equal(range, chunk.Request);
            Assert.False(chunk.Zlib);
            Assert.Equal(bytes[..RuntimeBrowserChunk.MaxBytes], chunk.Data.ToArray());
            var compressed = range with { AcceptZlib = true };
            var block = await client.ReadBrowserChunkAsync(compressed);
            Assert.Equal(compressed, block.Request);
            Assert.True(block.Zlib);
            Assert.InRange(block.Data.Length, 1, RuntimeBrowserChunk.MaxBytes);
            Assert.Equal(0x78, block.Data.Span[0]);
            var decoded = new byte[RuntimeBrowserChunk.CompressedBlockBytes];
            Assert.True(ZLibDecoder.TryDecompress(block.Data.Span, decoded, out var written));
            Assert.Equal(decoded.Length, written);
            Assert.Equal(bytes[..written], decoded);
            var resume = compressed with { Offset = written };
            Assert.Equal(bytes[resume.Offset..], (await client.ReadBrowserChunkAsync(resume)).Data.ToArray());
            var binary = first.Files.Single(f => f.Name == "binary.bin");
            var fallback = await client.ReadBrowserChunkAsync(compressed with { FileSha256 = binary.Sha256 });
            Assert.False(fallback.Zlib);
            Assert.True(fallback.Request.AcceptZlib);
            Assert.Equal(random[..RuntimeBrowserChunk.MaxBytes], fallback.Data.ToArray());
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RuntimeHttpServer.Token);
            using var page = await http.PostAsJsonAsync(endpoint, request);
            using var raw = await http.PostAsJsonAsync("api/v1/packages/companion/browser/chunk", resume);
            Assert.True(page.IsSuccessStatusCode && page.Headers.CacheControl!.NoStore);
            Assert.True(raw.IsSuccessStatusCode && raw.Headers.CacheControl!.NoStore);
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(request with { Page = 1 }))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(range with { Offset = bytes.Length }))).StatusCode);
            // Only indexed payload digests are exposed. A client cannot request
            // the manifest, a path or a digest missing from this presentation.
            foreach (var unknown in new[] { SunderPackageFormat.ManifestPath, "../index.html",
                         PackageSensitiveCapabilityPolicy.GetManifestSha256(record), new string('0', 64) })
                Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                    client.ReadBrowserChunkAsync(range with { FileSha256 = unknown }))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(range with { ProjectionIdentity = new string('0', 64) }))).StatusCode);
            await CheckOpeningRetirementAsync(services, policy.Clock, service);
            await CheckPresentationCallerAsync(http, services, service);
            var take = service with { Frame = new(service.Frame.SurfaceId, "take", 0, default) };
            await services.ExchangeAsync(service, default);
            policy.Clock.Advance(TimeSpan.FromHours(25));
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(take, default));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(compressed))).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(batch))).StatusCode);
            await policy.RefreshAsync([subject]);
            Assert.Equal(bytes[resume.Offset..], (await client.ReadBrowserChunkAsync(resume)).Data.ToArray());
            // Renewing policy must not resurrect a caller. A new caller also
            // expires with its exact generation even if the version survives.
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(take, default));
            await services.ExchangeAsync(service, default);
            // Rebind the same verified files to a Registry installation in a
            // new generation. Cold reads must be local after lease expiry.
            const string origin = ActivePolicyTestContext.Origin + "/";
            var registry = record with
            {
                RegistryBrowserSourceArchiveSha256 = record.Provenance.SourceIdentity,
                Provenance = new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion,
                    origin, id, RequestedVersion: version, SourceIdentity: subject.PackageContentIdentity)
                    { ProjectionFingerprint = new('e', 64) },
            };
            await store.WriteAsync([registry]);
            var prior = owner.State.ActiveSession;
            var active = Assert.Single(prior.GetActivePackageSources()) with { RegistryPolicyOrigin = origin };
            await owner.PublishAsync(new ActivePackageSession(null, new Dictionary<string, ActiveLoadedPackage>(),
                prior.GetSessionPackages().ToDictionary(p => p.PackageId), readySources: [active]),
                owner.Sources.Snapshot(), [], [], owner.Generation);
            await Assert.ThrowsAnyAsync<RuntimeException>(() => services.ExchangeAsync(take, default));
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => services.ExchangeAsync(service, default));
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadCompanionMenuAsync(icon))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserChunkAsync(resume))).StatusCode);
            var current = key with { SessionGeneration = owner.Generation };
            var access = server.Services.GetRequiredService<CompanionBrowserAccess>();
            await access.RequireAsync(current, default);
            policy.Response = _ => throw new InvalidOperationException("Reading installed files cannot refresh the Registry.");
            policy.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal(bytes[resume.Offset..], (await client.ReadBrowserChunkAsync(resume with { Key = current })).Data.ToArray());
            Assert.Equal(first.ProjectionIdentity, (await client.ReadBrowserPageAsync(new(current, null, 0))).ProjectionIdentity);
            await policy.Cache.InvalidateClockAsync(ActivePolicyTestContext.Origin);
            var rebound = service with { Frame = service.Frame with { Presentation = new(current, first.ProjectionIdentity, 0) } };
            Assert.Equal("ack", (await services.ExchangeAsync(rebound, default)).Kind);
            await store.WriteAsync([registry with { Policy = new("PolicyBlocked", "blocked", ActivePolicyTestContext.Origin, subject, []) }]);
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => access.RequireAsync(current, default));
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(take, default));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<RuntimeClientException>(() =>
                client.ReadBrowserPageAsync(new(current, null, 0)))).StatusCode);
            await store.WriteAsync([registry with { LocalBrowserArchiveSha256 = null, RegistryBrowserSourceArchiveSha256 = null }]);
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => access.RequireAsync(current, default));
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }

    private static Task<RuntimeHttpServer> PresentationServer(ActivePolicyTestContext policy, bool testWorker = false,
        int? callbackPort = null)
        => RuntimeHttpServer.StartAsync(
            app => app.MapGroup("/api/v1").MapPackageSessionEndpoints().MapInstalledPackageEndpoints().MapContentTransferEndpoints(),
            services =>
            {
                services.AddRuntimeHostServices(policy.Paths, new RuntimeBearerTokenValidator(RuntimeHttpServer.Token));
                if (testWorker) services.UseTestExecutionRuntimeLaunchResolver();
                if (callbackPort is { } port)
                    services.AddSingleton(new RuntimeAuthPolicyOptions { PackageCallbackPort = port, PackageCallbackFallbackPort = port });
                services.AddSingleton(policy.Cache);
                services.AddSingleton(policy.Client);
                services.AddSingleton<IPolicyContinuousClock>(policy.Clock);
            });

    private static async Task CheckOpeningRetirementAsync(CompanionBrowserServices services,
        MutablePolicyClock clock, RuntimeBrowserServiceRequest open)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        var close = open with { Frame = new(open.Frame.SurfaceId, "close", 0, default) };
        foreach (var closing in new[] { close, open with { Frame = new(Guid.Empty, "retire", 0, default) } })
        {
            // Pause an authenticated, bound read after the opening is reserved.
            // Neither competing opens nor teardown should wait on policy I/O.
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            clock.ReadOverride = () =>
            {
                if (entered.TrySetResult()) release.Wait(token);
                return clock.Value;
            };
            var opening = Task.Run(() => services.ExchangeAsync(open, token), token);
            Task<RuntimeBrowserServiceFrame> replacement;
            try
            {
                await entered.Task.WaitAsync(token);
                await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(open, token));
                Assert.Equal("ack", (await services.ExchangeAsync(closing, token)).Kind);
                // Reuse the same ID before the first attempt finishes. The
                // original attempt must not release the new reservation.
                Assert.Equal(0, services.OpeningCount);
                replacement = Task.Run(() => services.ExchangeAsync(open, token), token);
                await Eventually.ObserveAsync(_ => ValueTask.FromResult(services.OpeningCount),
                    count => count == 1, TimeSpan.FromSeconds(5), cancellationToken: token);
            }
            finally
            {
                clock.ReadOverride = null;
                release.Set();
            }
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => opening);
            Assert.Equal("ack", (await replacement).Kind);
            Assert.Equal(0, services.OpeningCount);
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(open, token));
            await services.ExchangeAsync(close, token);
        }
    }

    private static async Task CheckPresentationCallerAsync(HttpClient http, CompanionBrowserServices services,
        RuntimeBrowserServiceRequest open)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        const string endpoint = "api/v1/packages/companion/browser/service";
        // Even an authenticated management client over HTTP is not a supervised IPC peer.
        using var denied = await http.PostAsJsonAsync(endpoint, open, token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.True(denied.Headers.CacheControl!.NoStore);
        var id = open.Frame.SurfaceId;
        var page = open.Frame.Presentation!;
        await Assert.ThrowsAsync<RuntimeValidationException>(() =>
            services.ExchangeAsync(open with { Frame = open.Frame with { ViewId = page.Key.PackageId + ".missing" } }, token));
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => services.ExchangeAsync(open with
        {
            Frame = open.Frame with { Presentation = page with { ProjectionIdentity = new('0', 64) } },
        }, token));
        var other = open with { ConnectionId = Guid.NewGuid() };
        var take = new RuntimeBrowserServiceFrame(id, "take", 0, default);
        Task<RuntimeBrowserServiceFrame> Send(RuntimeBrowserServiceFrame frame)
            => services.ExchangeAsync(open with { Frame = frame }, token);
        await Send(open.Frame);
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Send(open.Frame));
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(other with { Frame = take }, token));
        await services.ExchangeAsync(other, token);
        RuntimeBrowserServiceFrame Call(int n, string operation, object? arguments, string? scope = null)
            => new(id, "submit", n, JsonSerializer.SerializeToUtf8Bytes(new { operation, scope, arguments }));
        var begin = Call(1, "rpc.scope", new { options = (object?)null, receiverOwned = true });
        await Send(begin);
        var result = await Send(take);
        Assert.Equal("value", result.Kind);
        var scope = JsonElement.Parse(result.Data.Span).GetProperty("id").GetString();
        var close = Call(1, "rpc.close", null, scope);
        await services.ExchangeAsync(other with { Frame = close }, token);
        Assert.Equal("error", (await services.ExchangeAsync(other with { Frame = take }, token)).Kind);
        await Send(close with { Call = 2 });
        Assert.Equal("value", (await Send(take)).Kind);
        await Send(Call(3, "rpc.discover", new { contractId = "example.undeclared" }));
        var error = await Send(take);
        Assert.Equal("error", error.Kind);
        Assert.DoesNotContain("example.undeclared", JsonElement.Parse(error.Data.Span).ToString());
        await Send(Call(4, "rpc.content-file", new { filePath = "file.txt" }));
        Assert.Equal("failed", (await Send(take)).Kind);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(40);
        await Send(Call(5, "rpc.scope", new { options = new { deadlineUtc = deadline }, receiverOwned = true }));
        var bounded = await Send(take);
        Assert.Equal("value", bounded.Kind);
        Assert.Equal(deadline, JsonElement.Parse(bounded.Data.Span).GetProperty("deadlineUtc").GetDateTimeOffset());
        await Send(Call(6, "state.get", new { key = "unrelated-record" }));
        Assert.Equal("failed", (await Send(take)).Kind);
        await Send(Call(7, "rpc.profile", null));
        var report = await Send(take);
        Assert.Equal("value", report.Kind);
        var profile = JsonSerializer.Deserialize<Sunder.Sdk.Rpc.SunderRpcResourceProfile>(report.Data.Span, JsonSerializerOptions.Web)!;
        Assert.Equal(RuntimeBrowserServiceFrame.MaxMessageBytes - 16 * 1024, profile.MaximumRpcValueBytes);
        Assert.Equal(0, profile.MaximumContentReferenceBytes);
        // An idle pane must yield the shared read slot when a sibling opens
        // or receives a reply. Only the addressed pane may drain the reply.
        var second = open.Frame with { SurfaceId = Guid.NewGuid() };
        var waiting = Send(take);
        await Eventually.ObserveAsync(_ => ValueTask.FromResult(services.ReaderCount),
            count => count == 1, TimeSpan.FromSeconds(5), cancellationToken: token);
        // Even a collision of both Supervisor-assigned IDs cannot wake,
        // read or retire a different connection scope.
        await services.ExchangeAsync(open, token, desktop: true);
        var localRead = services.ExchangeAsync(open with { Frame = take }, token, desktop: true);
        await Eventually.ObserveAsync(_ => ValueTask.FromResult(services.ReaderCount),
            count => count == 2, TimeSpan.FromSeconds(5), cancellationToken: token);
        await services.ExchangeAsync(open with { Frame = begin }, token, desktop: true);
        Assert.Equal("value", (await localRead).Kind);
        await services.ExchangeAsync(open with { Frame = new(Guid.Empty, "retire", 0, default) }, token, desktop: true);
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() =>
            services.ExchangeAsync(open with { Frame = take }, token, desktop: true));
        Assert.False(waiting.IsCompleted);
        await Send(second);
        Assert.Equal("idle", (await waiting).Kind);
        waiting = Send(take);
        await Send(Call(1, "rpc.profile", null) with { SurfaceId = second.SurfaceId });
        Assert.Equal("idle", (await waiting).Kind);
        var sibling = await Send(take with { SurfaceId = second.SurfaceId });
        Assert.Equal(second.SurfaceId, sibling.SurfaceId);
        Assert.Equal("value", sibling.Kind);
        Assert.Equal(1, sibling.Call);
        // An independent read on a prepared view does not release or
        // consume a different view's pending reply.
        var observe = take with { Kind = "observe" };
        Assert.Equal("ack", (await Send(observe with { Kind = "preload", SurfaceId = Guid.NewGuid() })).Kind);
        var parked = Send(observe with { SurfaceId = second.SurfaceId });
        var foreground = Send(observe);
        await Send(Call(2, "rpc.profile", null) with { SurfaceId = second.SurfaceId });
        var separate = await parked;
        Assert.Equal((second.SurfaceId, "value", 2), (separate.SurfaceId, separate.Kind, separate.Call));
        Assert.False(foreground.IsCompleted);
        await Send(Call(report.Call + 1, "rpc.profile", null));
        Assert.Equal(id, (await foreground).SurfaceId);
        await Send(new(second.SurfaceId, "close", 0, default));
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Send(take with { SurfaceId = second.SurfaceId }));
        Assert.Equal(RuntimeRpcBroker.PresentationProfile(new()), profile);
        var custom = RuntimeRpcBroker.PresentationProfile(RuntimeRpcPolicyOptions.FromResourcePolicy(RuntimeResourcePolicies.CustomMinimums));
        Assert.Equal(RuntimeResourcePolicies.CustomMinimums.MaximumValueDepth, custom.MaximumValueDepth);
        Assert.Equal(RuntimeResourcePolicies.CustomMinimums.MaximumInlineDecodedBytes, custom.MaximumInlineDecodedBytes);
        Assert.NotEqual(profile.EffectiveProfileHash, custom.EffectiveProfileHash);
        // Reusing a call number is ambiguous and retires only that surface.
        await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(begin));
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Send(take));
        await Send(open.Frame);
        var part = new RuntimeBrowserServiceFrame(id, "part", 1, new byte[RuntimeBrowserServiceFrame.MaxFragmentBytes]);
        for (var n = 0; n < RuntimeBrowserServiceFrame.MaxMessageBytes / part.Data.Length; n++)
            await Send(part);
        await Assert.ThrowsAsync<RuntimeValidationException>(() => Send(part with { Kind = "submit" }));
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Send(take));
        await services.ExchangeAsync(other with { Frame = begin with { Call = 2 } }, token);
        Assert.Equal("value", (await services.ExchangeAsync(other with { Frame = take }, token)).Kind);
        var siblings = Enumerable.Range(0, 31).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var key in siblings)
            await services.ExchangeAsync(other with { Frame = second with { SurfaceId = key } }, token);
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(other with { Frame = second }, token));
        await services.ExchangeAsync(other with { Frame = new(Guid.Empty, "retire", 0, default) }, token);
        foreach (var key in siblings)
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() =>
                services.ExchangeAsync(other with { Frame = take with { SurfaceId = key } }, token));
        await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(other with { Frame = take }, token));
    }
}
