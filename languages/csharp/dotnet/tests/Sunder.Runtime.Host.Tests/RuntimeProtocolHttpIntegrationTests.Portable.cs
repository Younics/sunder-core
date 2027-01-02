using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Companions;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RuntimeProtocolHttpIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true, false)]
    public async Task PortableWorker_RestrictsMethodsResourcesScopesAndSettingsToEachView(
        bool development, bool localOnly, bool ownerOnly = false, bool required = true)
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-portable-service");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string id = "example.messages", main = id + ".main", history = id + ".history", settings = id + ".settings";
        var source = temporary.GetPath("source");
        var contract = RuntimeRpcTestPackages.Contract();
        CanonicalPackageTestBuilder.WriteExplodedPackage(source, id, "1.0.0",
            typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, roles: ["runtime"],
            contractBundles: [new()
            {
                Source = "owned", AuthorityKind = "package", AuthorityId = id, ContractId = contract.ContractId,
                Version = contract.Version, DescriptorPath = "contracts/example.json", DescriptorSha256 = contract.Sha256,
                AbiSha256 = contract.AbiSha256, Exposure = ownerOnly ? "package" : "public",
            }], usesContracts: [new()
            {
                Role = "ui", ContractId = contract.ContractId, ContractVersion = contract.Version, AbiSha256 = contract.AbiSha256,
                Required = required, Actions = ["discover", "invoke", "subscribe"],
            }]);
        File.WriteAllBytes(Path.Combine(source, "payload/shared/contracts/example.json"), contract.GetCanonicalUtf8());
        File.WriteAllText(Path.Combine(source, "payload/shared/mode.txt"), "v2-settings-schema");
        var path = Path.Combine(source, SunderPackageFormat.ManifestPath);
        var manifest = JsonNode.Parse(File.ReadAllBytes(path))!;
        manifest["provides"] = JsonSerializer.SerializeToNode(new[] { new
        {
            role = "runtime", providerId = "example.provider", contractId = contract.ContractId,
            contractVersion = contract.Version, descriptorSha256 = contract.Sha256, abiSha256 = contract.AbiSha256,
            audience = ownerOnly ? "owner" : "public",
        } });
        File.WriteAllText(path, manifest.ToJsonString());
        const string write = "example.rpc:messages:send", watch = "example.rpc:messages:watch";
        PortableTestPackage.Complete(source, true, write, configure: ui => ui with
        {
            RequiredHostCapabilities = ["core.v1", "rpc.v1", "settings.v1", "views.v1"],
            Views = [localOnly ? ui.Views[0] with { Access = new([], [], [], [], new([write], [])) }
                    : required ? ui.Views[0] : ui.Views[0] with { Access = new([write], [], [], ["rpc.content.write"]) },
                new(history, "History", "/history", "middle", true, new([watch], [], [], ["rpc.content.read"])),
                new(settings, "Settings", "/settings", "middle", false, localOnly
                    ? new([watch], ["token"], [], [], new([write], ["enabled"]))
                    : new([], ["enabled", "token"], [], []))],
        });
        await using var server = await PresentationServer(policy, testWorker: true);
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        using var client = new RuntimeManagementClient(() => new(server.BaseUri, RuntimeHttpServer.Token), new HttpClientHandler());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = stop.Token;
        try
        {
            owner.MarkReady();
            const string secret = "owner-token-for-portable-desktop-only";
            var owners = server.Services.GetRequiredService<DevPackageOwnerLeaseService>();
            if (development)
            {
                await owners.ReplaceAsync("owner", new(owner.GetSnapshot().RuntimeInstanceId, secret, "load", 1, [new(source, false)]), token);
                Assert.Empty((await client.GetCompanionPackagesAsync(0)).Packages);
                // Subsequent view and service opens must use only the verified shadow.
                Directory.Delete(source, recursive: true);
            }
            else
            {
                var archive = temporary.GetPath("messages.sunderpkg");
                await SunderArchive.WriteDeterministicAsync(source, archive);
                var installed = await client.ApplyLocalPackageAsync(archive, id, false, false);
                Assert.True(installed.Success, installed.Message + " " + string.Join(" | ", installed.Errors));
                File.Delete(archive);
            }
            var worker = Assert.IsType<ProcessRuntimeWorker>(Assert.Single(owner.State.ActiveSession.LoadedPackageMap).Value.Worker);
            var catalog = development ? CompanionPackageCatalog.Read(owner, 0, desktop: true) : await client.GetCompanionPackagesAsync(0);
            var package = Assert.Single(catalog.Packages);
            var key = new RuntimeBrowserPresentationKey(catalog.RuntimeInstanceId, catalog.SessionGeneration,
                id, package.Version, package.SourceContentIdentity);
            var delivery = server.Services.GetRequiredService<CompanionBrowserDelivery>();
            var page = development ? await delivery.PageAsync(new(key, null, 0), token, desktop: true)
                : await client.ReadBrowserPageAsync(new(key, null, 0));
            var services = server.Services.GetRequiredService<CompanionBrowserServices>();
            var permissions = server.Services.GetRequiredService<RuntimeRpcPermissionService>();
            var grants = permissions.GetSnapshot().Permissions;
            Assert.Equal(3, grants.Count);
            Assert.All(grants, permission => Assert.True(permission.Effective && permission.Key.CallerRole == "ui"));
            var invoke = grants.Single(value => value.Key.Action == "invoke").Key;
            await Assert.ThrowsAsync<RuntimeValidationException>(() => permissions.SetAsync(
                new(invoke with { CallerRole = "app" }), RuntimeRpcPermissionState.Granted, token));
            var connection = Guid.NewGuid();
            var calls = new Dictionary<Guid, int>();
            var desktop = development || localOnly;
            Task<RuntimeBrowserServiceFrame> Exchange(RuntimeBrowserServiceFrame frame) =>
                services.ExchangeAsync(new(connection, frame), token, desktop);
            async Task<Guid> Open(string view)
            {
                var surface = Guid.NewGuid();
                Assert.Equal("ack", (await Exchange(new(surface, "open", 0, default, new(key, page.ProjectionIdentity, 0), view))).Kind);
                return surface;
            }
            async Task<int> Submit(Guid surface, string operation, object? arguments, string? scope)
            {
                var body = operation == "rpc.profile"
                    ? JsonSerializer.SerializeToUtf8Bytes(new { operation, scope, arguments, content = true }, JsonSerializerOptions.Web)
                    : JsonSerializer.SerializeToUtf8Bytes(new { operation, scope, arguments }, JsonSerializerOptions.Web);
                var count = calls[surface] = calls.GetValueOrDefault(surface) + 1;
                Assert.Equal("ack", (await Exchange(new(surface, "submit", count, body))).Kind);
                return count;
            }
            async Task<JsonElement> Call(Guid surface, string operation, object? arguments, string kind = "value", string? scope = null)
            {
                var count = await Submit(surface, operation, arguments, scope);
                var reply = await Exchange(new(surface, "observe", 0, default));
                Assert.Equal(count, reply.Call);
                Assert.Equal(kind, reply.Kind);
                if (kind == "failed") Assert.True(reply.Data.IsEmpty);
                return reply.Data.IsEmpty ? default : JsonElement.Parse(reply.Data.Span);
            }

            var writer = await Open(main);
            if (development)
            {
                await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => services.ExchangeAsync(new(connection,
                    new(Guid.NewGuid(), "open", 0, default, new(key, page.ProjectionIdentity, 0), main)), token));
                await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(new(connection,
                    new(writer, "observe", 0, default)), token));
            }
            var reader = await Open(history);
            var editor = await Open(settings);
            var field = new { key = "enabled" };
            await Call(writer, "settings.get", field, "failed");
            await Call(editor, "settings.get", new { key = "token" }, "failed");
            await Call(editor, "settings.set", new { key = "enabled", value = "false" });
            Assert.Equal("false", (await Call(editor, "settings.stored", field)).GetString());
            await Call(editor, "rpc.profile", null, localOnly ? "value" : "failed");
            Assert.Equal(!required, (await Call(writer, "rpc.profile", null)).GetProperty("maximumContentReferenceBytes").GetInt64() > 0);
            Assert.True((await Call(reader, "rpc.profile", null)).GetProperty("maximumContentReferenceBytes").GetInt64() > 0);
            var discovered = await Call(writer, "rpc.discover", new { contractId = contract.ContractId });
            var endpoint = discovered.GetProperty("providers")[0].GetProperty("endpoint");
            var scope = (await Call(writer, "rpc.scope", new { options = (object?)null, receiverOwned = true })).GetProperty("id").GetString();
            var send = new { endpoint, serviceId = "messages", methodId = "send", request = new { message = "hello" }, options = (object?)null };
            if (localOnly)
            {
                // The same installed bytes and even a reused Supervisor connection
                // ID must not convey local authority to a paired service surface.
                desktop = false;
                await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Open(main));
                await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Exchange(new(editor, "observe", 0, default)));
                var paired = await Open(settings);
                await Call(paired, "settings.get", field, "failed");
                await Call(paired, "settings.set", new { key = "enabled", value = "true" }, "failed");
                await Call(paired, "settings.delete", field, "failed");
                await Call(paired, "rpc.discover", new { contractId = contract.ContractId });
                var denied = await Call(paired, "rpc.invoke", send, "error");
                Assert.Equal("rpc.permission.denied", denied.GetProperty("error").GetProperty("code").GetString());
                await Exchange(new(Guid.Empty, "retire", 0, default));
                desktop = true;
                Assert.Equal("false", (await Call(editor, "settings.stored", field)).GetString());
                Assert.True((await Call(editor, "rpc.invoke", send)).GetProperty("accepted").GetBoolean());
            }
            await Call(reader, "rpc.close", null, "error", scope);
            foreach (var denied in new[] {
                await Call(reader, "rpc.invoke", send, "error"),
                await Call(writer, "rpc.subscribe", send with { methodId = "watch" }, "error", scope),
                await Call(writer, "rpc.content.read", new { }, "error", scope),
                await Call(reader, "rpc.content.write", new { }, "error"),
            }) Assert.Equal("rpc.permission.denied", denied.GetProperty("error").GetProperty("code").GetString());
            Assert.True((await Call(writer, "rpc.invoke", send, scope: scope)).GetProperty("accepted").GetBoolean());
            if (development)
            {
                await Assert.ThrowsAsync<RuntimeValidationException>(() =>
                    permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Granted, token));
                await owners.ReleaseAsync("owner", new(key.RuntimeInstanceId, secret), token);
                Assert.Empty(CompanionPackageCatalog.Read(owner, 0, desktop: true).Packages);
                foreach (var surface in calls.Keys)
                    await Assert.ThrowsAnyAsync<RuntimeException>(() => Exchange(new(surface, "observe", 0, default)));
                await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.PageAsync(new(key, null, 0), token, desktop: true));
                Assert.Empty(permissions.GetSnapshot().Permissions);
                return;
            }
            if (!required)
            {
                // Optional contracts keep a working surface after revocation. A
                // cached owner endpoint and an existing scope still need grants.
                var discover = grants.Single(value => value.Key.Action == "discover").Key;
                var upload = new { endpoint, options = new SunderRpcContentRegistrationOptions("text/plain", "input.txt", null) };
                var pending = await Submit(writer, "rpc.content.write", upload, scope);
                var requested = await Exchange(new(writer, "observe", 0, default));
                Assert.Equal((pending, "item"), (requested.Call, requested.Kind));
                await permissions.SetAsync(new(discover), RuntimeRpcPermissionState.Denied, token);
                await permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Denied, token);
                Assert.Equal(PackageReadinessState.Ready, Assert.Single(owner.State.ActiveSession.GetSessionPackages()).Readiness);
                Assert.Equal("ack", (await Exchange(new(writer, "supply", pending, default))).Kind);
                var stopped = await Exchange(new(writer, "observe", 0, default));
                Assert.Equal((pending, "error"), (stopped.Call, stopped.Kind));
                // This view cannot use the sibling's subscription permission
                // to continue uploading after losing its only selected action.
                foreach (var denied in new[] {
                    await Call(writer, "rpc.content.write", upload, "error", scope),
                    await Call(writer, "rpc.discover", new { contractId = contract.ContractId }, "error"),
                    await Call(writer, "rpc.provider", new { endpoint }, "error", scope),
                    await Call(writer, "rpc.watch", new { afterRevision = 0, afterSequence = 0 }, "error"),
                    await Call(writer, "rpc.invoke", send, "error", scope),
                }) Assert.Equal("rpc.permission.denied", denied.GetProperty("error").GetProperty("code").GetString());
                await permissions.SetAsync(new(discover), RuntimeRpcPermissionState.Granted, token);
                await permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Granted, token);
                Assert.True((await Call(writer, "rpc.invoke", send, scope: scope)).GetProperty("accepted").GetBoolean());
                await Exchange(new(Guid.Empty, "retire", 0, default));
                return;
            }
            // Revoke while an invocation is still in the Worker and a subscription
            // has no remaining credit. Neither may wait for another client read.
            async Task<string> WorkerId(string name)
            {
                var file = Path.Combine(worker.WorkerTemporaryPath, name + ".json");
                await Eventually.ObserveAsync(_ => ValueTask.FromResult(File.Exists(file)),
                    exists => exists, TimeSpan.FromSeconds(5), cancellationToken: token);
                return JsonElement.Parse(await File.ReadAllBytesAsync(file, token)).GetProperty("id").GetString()!;
            }
            var held = send with { request = new { message = "hold" } };
            await Submit(writer, "rpc.invoke", held, scope);
            var unaryId = await WorkerId("held-send");
            Assert.True((await Call(reader, "rpc.subscribe", held with { methodId = "watch" }, "item")).GetProperty("accepted").GetBoolean());
            var streamId = await WorkerId("held-watch");
            Assert.NotEqual(unaryId, streamId);
            var subscribe = grants.Single(value => value.Key.Action == "subscribe").Key;
            await permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Denied, token);
            Assert.Equal(unaryId, await WorkerId("cancelled-" + unaryId));
            await permissions.SetAsync(new(subscribe), RuntimeRpcPermissionState.Denied, token);
            Assert.Equal(streamId, await WorkerId("cancelled-" + streamId));
            Assert.Equal(PackageReadinessState.Degraded, Assert.Single(owner.State.ActiveSession.GetSessionPackages()).Readiness);
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Exchange(new(writer, "observe", 0, default)));
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Exchange(new(reader, "observe", 0, default)));
            using (var persisted = new RuntimeRpcPermissionStore(policy.Paths))
            {
                Assert.False(persisted.IsGranted(invoke));
                Assert.True(persisted.IsGranted(invoke with { Action = "discover" }));
            }
            await permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Granted, token);
            await permissions.SetAsync(new(subscribe), RuntimeRpcPermissionState.Granted, token);
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => Exchange(new(writer, "observe", 0, default)));
            var reopened = await Open(main);
            await Call(reopened, "rpc.close", null, "error", scope);
            Assert.True((await Call(reopened, "rpc.invoke", send)).GetProperty("accepted").GetBoolean());
            if (ownerOnly)
            {
                // Rebuild the installed session with a persisted UI denial. The
                // Worker still provides the contract, but neither client can open it.
                await permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Denied, token);
                var previous = owner.State.ActiveSession;
                var load = await server.Services.GetRequiredService<InstalledPackageLifecycleService>().LoadInstalledPackagesAsync(token);
                Assert.True(load.Success, load.Message);
                Assert.NotSame(previous, owner.State.ActiveSession);
                var restored = Assert.Single(owner.State.ActiveSession.LoadedPackageMap).Value;
                var readiness = server.Services.GetRequiredService<RuntimeRpcReadinessEvaluator>();
                Assert.True(readiness.AreRecoveryProvidersAvailable(owner.State.ActiveSession, restored));
                Assert.True(readiness.IsConsumerUnsatisfied(owner.State.ActiveSession, id, SunderUiDeclaration.Role));
                Assert.Equal(PackageReadinessState.Degraded, Assert.Single(owner.GetSnapshot().SessionPackages).Readiness);
                Assert.Equal(RuntimeRpcPermissionState.Denied, permissions.GetSnapshot().Permissions.Single(p => p.Key == invoke).State);
                var current = key with { SessionGeneration = owner.Generation };
                foreach (var local in new[] { false, true })
                    await Assert.ThrowsAsync<RuntimeUnavailableException>(() => delivery.PageAsync(new(current, null, 0), token, local));
                await permissions.SetAsync(new(invoke), RuntimeRpcPermissionState.Granted, token);
                Assert.Equal(PackageReadinessState.Ready, Assert.Single(owner.GetSnapshot().SessionPackages).Readiness);
                Assert.Equal(page.ProjectionIdentity, (await delivery.PageAsync(new(current, null, 0), token)).ProjectionIdentity);
            }
            Assert.True((await client.SetPackageEnabledAsync(id, false)).Success);
            await Assert.ThrowsAnyAsync<RuntimeException>(() => Exchange(new(reopened, "observe", 0, default)));
            Assert.Equal("ack", (await Exchange(new(Guid.Empty, "retire", 0, default))).Kind);
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }

    [Fact]
    public async Task PortableUiOnly_WatchedDesktopReadsVerifiedShadowsAndNeverSharesThemWithPairedOrForwardedClients()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-portable-watch");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string id = "example.notes", secret = "portable-ui-only-test-owner-credentials";
        const string first = "export function mount(){return {dispose(){}}}", next = first + " // next";
        var source = CanonicalPackageTestBuilder.WriteExplodedPackage(temporary.GetPath("source"),
            id, "1.0.0", typeof(PackageSessionOverlayTestPackageModule).Assembly.Location, roles: []);
        Directory.Delete(Path.Combine(source, "payload/shared/lib"), recursive: true);
        var icon = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAgH/VscvDQAAAABJRU5ErkJggg==");
        var art = Path.Combine(Directory.CreateDirectory(Path.Combine(source, "payload/shared/assets")).FullName, "notes.png");
        var objects = Path.Combine(source, SunderUiInventory.ObjectRoot);
        void Write(string entry)
        {
            File.WriteAllBytes(art, icon);
            PortableTestPackage.Complete(source, true, entry: entry,
                configure: ui => ui with { Views = [ui.Views[0] with { Icon = "assets/notes.png" }] });
        }
        Write(first);
        await using var server = await PresentationServer(policy);
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        var owners = server.Services.GetRequiredService<DevPackageOwnerLeaseService>();
        var events = server.Services.GetRequiredService<RuntimeEventStreamService>();
        var delivery = server.Services.GetRequiredService<CompanionBrowserDelivery>();
        var snapshots = server.Services.GetRequiredService<RuntimeSnapshotService>();
        using var http = new HttpClient { BaseAddress = server.BaseUri };
        http.DefaultRequestHeaders.Authorization = new("Bearer", RuntimeHttpServer.Token);
        http.DefaultRequestHeaders.Add(CompanionPackageRules.DesktopHeader, "1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        try
        {
            owner.MarkReady();
            var instance = owner.GetSnapshot().RuntimeInstanceId;
            var lease = await owners.ReplaceAsync("owner", new(instance, secret, "start", 1, [new(source, true)]), token);
            Assert.True(Assert.Single(lease.Packages).EffectiveWatch);
            Assert.Empty(owner.State.ActiveSession.LoadedPackageMap);
            var initial = Key();
            Assert.Empty(snapshots.GetCompanionPackages(0).Packages);
            Assert.Empty((await http.GetFromJsonAsync<RuntimeCompanionPackagePage>("api/v1/packages/companion/0", token))!.Packages);
            var menu = new RuntimeCompanionMenuRequest(instance, initial.SessionGeneration, 0);
            Assert.Empty((await snapshots.GetCompanionMenuAsync(menu, token)).Items);
            var view = Assert.Single((await snapshots.GetCompanionMenuAsync(menu, token, desktop: true)).Items);
            Assert.Equal(id + ".main", view.View!.ViewId);
            var artwork = menu with { IconSha256 = view.IconSha256 };
            await Publish(false, () =>
            {
                File.WriteAllBytes(art, new byte[icon.Length]);
                File.Delete(Assert.Single(Directory.GetFiles(objects)));
            });
            Assert.Equal(initial, Key());
            Assert.Equal(icon, (await snapshots.GetCompanionMenuAsync(artwork, token, desktop: true)).Icon.ToArray());
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => snapshots.GetCompanionMenuAsync(artwork, token));
            var page = await delivery.PageAsync(new(initial, null, 0), token, desktop: true);
            var range = new RuntimeBrowserChunkRequest(initial, page.ProjectionIdentity, Assert.Single(page.Files).Sha256, 0);
            var shadow = Assert.Single(owner.State.GetActivePackageSources()).EffectiveSnapshotFolder;
            var path = Path.Combine(shadow, SunderUiInventory.ObjectRoot, range.FileSha256);
            File.WriteAllBytes(path, new byte[first.Length]);
            await Assert.ThrowsAsync<InvalidDataException>(() => delivery.ChunkAsync(range, token, desktop: true));
            File.WriteAllText(path, first);
            Assert.Equal(first, Encoding.UTF8.GetString((await delivery.ChunkAsync(range, token, desktop: true)).Data.Span));
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.PageAsync(new(initial, null, 0), token));
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.ChunkAsync(range, token));
            await Publish(true, () => Write(next));
            var updated = Key();
            Assert.True(updated.SessionGeneration > initial.SessionGeneration);
            Assert.NotEqual(initial.SourceContentIdentity, updated.SourceContentIdentity);
            Assert.False(Directory.Exists(shadow));
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.ChunkAsync(range, token, desktop: true));
            var replacement = await delivery.PageAsync(new(updated, null, 0), token, desktop: true);
            var current = new RuntimeBrowserChunkRequest(updated, replacement.ProjectionIdentity, Assert.Single(replacement.Files).Sha256, 0);
            Assert.Equal(next, Encoding.UTF8.GetString((await delivery.ChunkAsync(current, token, desktop: true)).Data.Span));
            await owners.ReleaseAsync("owner", new(instance, secret), token);
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.ChunkAsync(current, token, desktop: true));

            RuntimeBrowserPresentationKey Key()
            {
                var catalog = snapshots.GetCompanionPackages(0, desktop: true);
                var package = Assert.Single(catalog.Packages);
                return new(instance, catalog.SessionGeneration, id, package.Version, package.SourceContentIdentity);
            }
            async Task Publish(bool success, Action edit)
            {
                await using var subscription = events.Subscribe(events.GetSnapshot().SequenceId);
                var journal = source + ".sunder-output-transaction.json";
                File.WriteAllText(journal, "writing");
                edit();
                File.Delete(journal);
                await foreach (var change in subscription.Reader.ReadAllAsync(token))
                {
                    if (change.Kind != RuntimeEventKind.DevReloadCompleted) continue;
                    Assert.Equal(success, change.Success);
                    return;
                }
                Assert.Fail("Missing UI-only reload result.");
            }
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }

    [Fact]
    public async Task PortableUiOnly_InstallsWithoutNativeRolesAndServesOnlyBoundObjectsAndDeclaredLinks()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-portable-release");
        using var policy = new ActivePolicyTestContext();
        RuntimeLocalState.EnsureInitialized(policy.Paths.RootPath);
        const string id = "example.notes";
        const string main = id + ".main", detail = id + ".detail";
        var source = temporary.GetPath("source");
        Directory.CreateDirectory(Path.Combine(source, "manifest"));
        Directory.CreateDirectory(Path.Combine(source, SunderUiInventory.ObjectRoot));
        var entry = "export function mount(){return {dispose(){}}}"u8.ToArray();
        var inventory = SunderUiInventory.Create("view.mjs", [
            ("view.mjs", entry), ("alias.js", entry), (RuntimeBrowserUi.LinksName, "untrusted"u8.ToArray()),
        ], stageObject: (digest, content) =>
            File.WriteAllBytes(Path.Combine(source, SunderUiInventory.ObjectRoot, digest), content.Span));
        File.WriteAllBytes(Path.Combine(source, SunderUiInventory.InventoryPath), inventory.ToCanonicalUtf8());
        var visual = new SunderUiAccess([], [], [], []);
        var ui = new SunderUiDeclaration(SunderUiInventory.Protocol, inventory.Sha256, ["core.v1", "views.v1"],
            [new(main, "Notes", "/notes", "middle", true, visual), new(detail, "Detail", "/detail", "rightTop", true, visual)],
            [new(id, main, id, detail, [])]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            archiveFormatVersion = 1, manifestVersion = 3, id, name = "Notes", version = "1.0.0",
            targets = Array.Empty<object>(), usesContracts = Array.Empty<object>(), provides = Array.Empty<object>(),
            ui = JsonSerializer.SerializeToElement(ui, SunderPortableManifest.Json.SunderUiDeclaration),
        });
        File.WriteAllBytes(Path.Combine(source, SunderPackageFormat.ManifestPath), bytes);
        CanonicalPackageTestBuilder.WriteDescriptorOnlyModelProjection(source, SunderPortableManifest.Parse(bytes).Package);
        CanonicalPackageTestBuilder.WriteContentIndex(source);
        var release = PackageSessionPreparer.ComputeContentIdentity(source);
        var archive = temporary.GetPath("notes.sunderpkg");
        await SunderArchive.WriteDeterministicAsync(source, archive);

        await using var server = await PresentationServer(policy);
        var owner = server.Services.GetRequiredService<RuntimeSessionOwner>();
        using var client = new RuntimeManagementClient(() => new(server.BaseUri, RuntimeHttpServer.Token), new HttpClientHandler());
        try
        {
            owner.MarkReady();
            var installed = await client.ApplyLocalPackageAsync(archive, id, false, false);
            Assert.True(installed.Success, installed.Message + " " + string.Join(" | ", installed.Errors));
            File.Delete(archive);
            var store = server.Services.GetRequiredService<InstalledPackageStore>();
            var record = Assert.Single(await store.ListAsync());
            Assert.Equal(release, record.SourcePackageContentIdentity);
            Assert.Equal(release, record.ContentIdentity);
            Assert.Empty(record.AcquiredTargets!);
            Assert.Null(record.LocalBrowserArchiveSha256);
            Assert.Equal(PackageHostRoles.Ui, (await store.ToDescriptorAsync(record)).HostRoles);
            Assert.Empty(owner.State.ActiveSession.LoadedPackageMap);
            Assert.Equal(PackageHostRoles.Ui, Assert.Single(owner.State.ActiveSession.GetSessionPackages()).HostRoles);
            var information = await server.Services.GetRequiredService<PackageInformationService>().GetAsync(id, default);
            Assert.Empty(information!.AcquiredTargets!);
            Assert.Empty(information.DeclaredTargets!);
            Assert.Equal(["core.v1", "views.v1"], information.Features.Select(f => f.Capability));
            Assert.All(information.Features, feature => Assert.Equal("ui", feature.Role));
            var catalog = await client.GetCompanionPackagesAsync(0);
            var package = Assert.Single(catalog.Packages);
            Assert.True(package.HasBrowserPresentation);
            var key = new RuntimeBrowserPresentationKey(catalog.RuntimeInstanceId, catalog.SessionGeneration,
                id, package.Version, release);
            var menu = await client.ReadCompanionMenuAsync(new(key.RuntimeInstanceId, key.SessionGeneration, 0));
            Assert.Equal([main, detail], menu.Items.Select(item => item.View!.ViewId));
            var page = await client.ReadBrowserPageAsync(new(key, null, 0));
            Assert.Equal([detail, main], page.Views.Select(view => view.ViewId));
            Assert.Equal("view.mjs", page.Ui!.Entry);
            Assert.Equal(RuntimeBrowserUi.ProtocolV1, page.Ui.Protocol);
            Assert.Equal(inventory.Sha256, page.ProjectionIdentity);
            Assert.Equal(3, page.Files.Count);
            var digest = Convert.ToHexStringLower(SHA256.HashData(entry));
            Assert.Equal(2, page.Files.Count(file => file.Sha256 == digest));
            var range = new RuntimeBrowserChunkRequest(key, inventory.Sha256, digest, 0);
            var links = page.Ui.Links!;
            Assert.NotEqual(links.Sha256, page.Files.Single(file => file.Name == RuntimeBrowserUi.LinksName).Sha256);
            Assert.Equal($"{id}:{main}:{id}:{detail}:",
                Encoding.UTF8.GetString((await client.ReadBrowserChunkAsync(range with { FileSha256 = links.Sha256 })).Data.Span));
            var delivery = server.Services.GetRequiredService<CompanionBrowserDelivery>();
            await Assert.ThrowsAsync<RuntimeValidationException>(() => delivery.ChunkAsync(range with
                { FileSha256 = PackageSensitiveCapabilityPolicy.GetManifestSha256(record) }, default));
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.ChunkAsync(
                range with { Key = key with { SourceContentIdentity = inventory.Sha256 } }, default));

            // Listing and link reads must not have pulled the executable object.
            var path = LocalBrowserProjectionStore.ObjectPath(server.Services.GetRequiredService<RuntimePackagePaths>(), digest);
            File.WriteAllBytes(path, new byte[entry.Length]);
            await Assert.ThrowsAsync<InvalidDataException>(() => delivery.ChunkAsync(range, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ToDescriptorAsync(record));
            var damaged = Assert.Single(await client.GetInstalledPackagesAsync());
            Assert.Equal(id, damaged.PackageId);
            Assert.Equal(PackageHostRoles.None, damaged.HostRoles);
            Assert.Contains("Reinstall", damaged.StatusMessage);
            Assert.Empty(damaged.RpcContractUses);
            Assert.Empty(damaged.ExecutionRuntimeBindings);
            Assert.Null(damaged.Icon);
            await SunderArchive.WriteDeterministicAsync(source, archive);
            var repaired = await client.ApplyLocalPackageAsync(archive, id, false, true);
            Assert.True(repaired.Success, repaired.Message + " " + string.Join(" | ", repaired.Errors));
            var restored = await client.GetCompanionPackagesAsync(0);
            Assert.True(restored.SessionGeneration > key.SessionGeneration);
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.ChunkAsync(range, default));
            key = key with { SessionGeneration = restored.SessionGeneration };
            range = range with { Key = key };
            Assert.Equal(release, Assert.Single(restored.Packages).SourceContentIdentity);
            Assert.Equal(PackageHostRoles.Ui, Assert.Single(await client.GetInstalledPackagesAsync()).HostRoles);
            Assert.Equal(entry, File.ReadAllBytes(path));
            Assert.Equal(entry, (await client.ReadBrowserChunkAsync(range)).Data.ToArray());
            var services = server.Services.GetRequiredService<CompanionBrowserServices>();
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => services.ExchangeAsync(new(Guid.NewGuid(),
                new(Guid.NewGuid(), "open", 0, default, new(key, inventory.Sha256, 0), main)), default));
            var disabled = await client.SetPackageEnabledAsync(id, false);
            Assert.True(disabled.Success, disabled.Message);
            await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => delivery.ChunkAsync(range, default));
        }
        finally { await owner.State.ClearActiveSessionAsync(); }
    }
}
