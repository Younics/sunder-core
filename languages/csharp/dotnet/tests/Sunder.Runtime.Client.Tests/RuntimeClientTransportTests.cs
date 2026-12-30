using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Sunder.Core.TestSupport;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Client.Tests;

public sealed class RuntimeClientTransportTests
{
    [Theory]
    [InlineData(1, 1, 1, true)]
    [InlineData(2, 1, 2, true)]
    [InlineData(1, 1, 2, true)]
    [InlineData(2, 2, 2, false)]
    [InlineData(0, 0, 1, false)]
    [InlineData(1, 2, 1, false)]
    [InlineData(3, 1, 2, false)]
    [InlineData(0, 1, 2, false)]
    public async Task Negotiation_UsesV1OnlyWhenTheValidServerRangeIncludesIt(int revision, int minimum, int maximum, bool compatible)
    {
        var handshake = CreateHandshake(revision, minimum, maximum);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(handshake),
            "/api/v1/system" => Json(new SystemStatusResponse("Runtime", "9.0.0", true, DateTimeOffset.UtcNow)),
            _ => throw new InvalidOperationException("The V1 client must not switch API routes."),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"), handler);

        if (compatible)
        {
            Assert.Equal("9.0.0", (await client.GetSystemStatusAsync()).Version);
            Assert.Equal(["/api/handshake", "/api/v1/system"], handler.Paths);
        }
        else
        {
            await Assert.ThrowsAsync<RuntimeProtocolException>(() => client.GetSystemStatusAsync());
            Assert.Equal(["/api/handshake"], handler.Paths);
        }
        Assert.All(handler.Authorizations, authorization => Assert.Equal("Bearer secret", authorization));
        Assert.NotNull(RuntimeProtocolCompatibility.GetIncompatibility(handshake, "missing-feature.v1"));
        Assert.NotNull(RuntimeProtocolCompatibility.GetIncompatibility(handshake with { ProtocolIdentity = "other" }));
        Assert.NotNull(RuntimeProtocolCompatibility.GetIncompatibility(handshake with { RuntimeInstanceId = Guid.Empty }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DevelopmentImportPreparationRequiresItsAdvertisedFeature(bool supported)
    {
        var expected = new RuntimeDevPackageImportsPrepared("example.local", "1.0.0", new string('a', 64), 1, 0);
        var requests = 0;
        var handshake = CreateHandshake();
        if (supported) handshake = handshake with { SupportedFeatures = [.. handshake.SupportedFeatures, RuntimeProtocolFeatures.DevPackageImportsV1] };
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/handshake") return Json(handshake);
            Assert.Equal("/api/v1/dev-packages/prepare-imports", request.RequestUri.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method); requests++; return Json(expected);
        });
        using var client = new RuntimeManagementClient(() => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"), handler);
        var operation = () => client.PrepareDevPackageImportsAsync(new("/local/package", "https://registry.example/"));
        if (supported) { Assert.Equal(expected, await operation()); Assert.Equal(1, requests); }
        else { await Assert.ThrowsAnyAsync<Exception>(operation); Assert.Equal(0, requests); }
    }

    [Fact]
    public async Task SwitchingHostsDuringNegotiationPreventsDispatchOfThePendingSelection()
    {
        var original = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        var selected = original;
        var handshake = CreateHandshake();
        var handler = new RecordingHandler(_ =>
        {
            selected = new RuntimeConnectionInfo(new Uri("http://other.test/"), "other");
            return Json(handshake with { SupportedFeatures = [.. handshake.SupportedFeatures, RuntimeProtocolFeatures.ShellNavigationV1] });
        });
        using var client = new RuntimeManagementClient(() => original, handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UpdateShellNavigationAsync(
            new(handshake.RuntimeInstanceId, 0, Guid.NewGuid(), new(Middle: new("example.agent", "chat"))),
            expectedConnection: () => selected));
        Assert.Equal(["/api/handshake"], handler.Paths);
    }

    [Fact]
    public async Task StackLibrarySharesOnlyTheReviewedFileWithTheOriginalHost()
    {
        using var temp = TemporaryDirectoryScope.Create("stack-share");
        var path = temp.GetPath("private-name.sunderstack");
        byte[] bytes = [1, 2, 3];
        await File.WriteAllBytesAsync(path, bytes);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var original = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        var selected = original;
        var handshake = CreateHandshake();
        var instance = handshake.RuntimeInstanceId;
        var item = new RuntimeStackLibraryItem("shared", "Shared", Guid.NewGuid(), sha, bytes.Length, 1, 0, null);
        var changeHost = false;
        var afterUpload = false;
        var duplicate = false;
        var uploads = 0;
        var saves = 0;
        var handler = new RecordingHandler(request =>
        {
            Assert.Equal("runtime.test", request.RequestUri!.Host);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/handshake": return Json(handshake);
                case "/api/v1/stacks/library":
                    if (changeHost) selected = new(new Uri("http://other.test/"), "other");
                    return Json(new RuntimeStackLibrarySnapshot(instance, duplicate ? [item] : []));
                case "/api/v1/uploads/stacks":
                    uploads++;
                    Assert.Equal("shared.sunderstack", request.Content!.Headers.ContentDisposition!.FileNameStar);
                    Assert.Equal(sha, Assert.Single(request.Content.Headers.GetValues("X-Content-SHA256")));
                    if (afterUpload) selected = new(new Uri("http://other.test/"), "other");
                    return Json(new ContentUploadDescriptor(Guid.NewGuid().ToString("N"), sha, 3, "shared.sunderstack", "application/vnd.sunder.stack"));
                case "/api/v1/stacks/library/save":
                    saves++;
                    return Json(item);
                default: throw new InvalidDataException();
            }
        });
        var legacyHandler = new RecordingHandler(_ => Json(handshake));
        using (var older = new RuntimeManagementClient(() => selected, legacyHandler))
        {
            await Assert.ThrowsAsync<RuntimeProtocolException>(() => older.ShareStackAsync(instance, item.Id, sha, path));
            Assert.Equal(["/api/handshake"], legacyHandler.Paths);
        }
        handshake = handshake with { SupportedFeatures = [.. handshake.SupportedFeatures, RuntimeProtocolFeatures.StackLibraryV1] };
        using var client = new RuntimeManagementClient(() => selected, handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ShareStackAsync(Guid.NewGuid(), item.Id, sha, path));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ShareStackAsync(instance, item.Id, new('a', 64), path));
        duplicate = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ShareStackAsync(instance, item.Id, sha, path));
        duplicate = false;
        changeHost = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ShareStackAsync(instance, item.Id, sha, path));
        Assert.Equal(0, uploads);
        selected = original;
        changeHost = false;
        afterUpload = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ShareStackAsync(instance, item.Id, sha, path));
        Assert.Equal(1, uploads);
        Assert.Equal(0, saves);
        selected = original;
        afterUpload = false;
        Assert.Equal(item, await client.ShareStackAsync(instance, item.Id, sha, path));
        Assert.Equal(2, uploads);
        Assert.Equal(1, saves);
    }

    [Fact]
    public async Task OlderHostReceivesNoShellSelectionsWithoutNegotiatedNavigation()
    {
        var handshake = CreateHandshake();
        var handler = new RecordingHandler(_ => Json(handshake));
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"), handler);
        await Assert.ThrowsAsync<RuntimeProtocolException>(() => client.GetShellNavigationAsync());
        await Assert.ThrowsAsync<RuntimeProtocolException>(() => client.UpdateShellNavigationAsync(
            new(handshake.RuntimeInstanceId, 0, Guid.NewGuid(), new(Middle: new("example.agent", "chat")))));
        Assert.Equal(["/api/handshake"], handler.Paths);
    }

    [Fact]
    public async Task OlderHostCannotReceiveAReleaseStageThatRequiresAppCyclePreflight()
    {
        var handshake = CreateHandshake();
        handshake = handshake with { SupportedFeatures = [.. handshake.SupportedFeatures, RuntimeProtocolFeatures.DevPackageOwnerLeasesV1] };
        var handler = new RecordingHandler(_ => Json(handshake));
        using var client = new RuntimeManagementClient(() => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"), handler);
        var request = new DevPackageOwnerReleaseStageRequest(handshake.RuntimeInstanceId, "owner-token", 1, "release")
            { AwaitingAppActivations = [Guid.NewGuid()] };
        await Assert.ThrowsAsync<RuntimeProtocolException>(() => client.StageDevPackageOwnerReleaseAsync("maker", request));
        Assert.Equal(["/api/handshake"], handler.Paths);
    }

    [Fact]
    public async Task AppCallScopeOpen_ReturnsTypedRpcErrorResult()
    {
        var expected = new RuntimeRpcErrorDescriptor(
            RuntimeRpcErrorKind.Unavailable,
            "rpc.app-session.retired",
            "The App RPC caller session is unavailable or retired.",
            RuntimeRpcDispatchState.NotDispatched,
            RuntimeRpcRetrySafety.Safe);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateResourceHandshake(RuntimeResourcePolicies.Standard)),
            "/api/v1/rpc/app/call-scopes/open" => new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = JsonContent.Create(expected),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var result = await client.OpenAppRpcCallScopeAsync(
            new RuntimeRpcAppCallScopeOpenRequest("retired-session", null));

        Assert.Null(result.Scope);
        Assert.Equal(expected, result.Error);
    }

    [Fact]
    public async Task AppCallScopeOpen_DoesNotDecodeProblemDetailsAsRpcError()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateResourceHandshake(RuntimeResourcePolicies.Standard)),
            "/api/v1/rpc/app/call-scopes/open" => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(
                    "{\"title\":\"Internal Runtime error\",\"code\":\"runtime.v1.internal\"}",
                    Encoding.UTF8,
                    "application/problem+json"),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var exception = await Assert.ThrowsAsync<RuntimeClientException>(() =>
            client.OpenAppRpcCallScopeAsync(
                new RuntimeRpcAppCallScopeOpenRequest("app-session", null)));

        Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);
        Assert.Equal("runtime.v1.internal", exception.ErrorCode);
    }

    [Fact]
    public async Task SharedFacades_NegotiateOnceForOneConnectionIdentity()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => Json(new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow)),
            "/api/v1/packages/demo/data/state/key" => Json(new PackageDataValueResponse(true, "value")),
            "/api/v1/packages/demo/callbacks/sessions/session" => Json(new PackageCallbackSessionResponse(
                "demo",
                "callback",
                "session",
                PackageCallbackSessionState.Pending,
                "Pending",
                LaunchUri: null,
                DateTimeOffset.UtcNow.AddMinutes(1))),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var transport = new RuntimeClientTransport(() => connection, handler);
        using var management = new RuntimeManagementClient(transport);
        using var data = new RuntimePackageDataClient(transport);
        using var callbacks = new RuntimePackageCallbackClient(transport);

        await management.GetSystemStatusAsync();
        management.Dispose();
        await data.GetStateAsync("demo", "key");
        await callbacks.GetStatusAsync("demo", "session");

        Assert.Equal(1, handler.Paths.Count(path => path == "/api/handshake"));
        Assert.All(handler.Authorizations, authorization => Assert.Equal("Bearer secret", authorization));
    }

    [Theory]
    [InlineData("package-data")]
    [InlineData("callback")]
    public async Task SharedFacades_BoundChunkedJsonBeforeBuffering(string facade)
    {
        var body = new TrackingReadStream(new byte[128]);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            },
        });
        using var transport = new RuntimeClientTransport(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler,
            new RuntimeClientPolicyOptions { MaxJsonResponseBytes = 8 });
        using var data = new RuntimePackageDataClient(transport);
        using var callbacks = new RuntimePackageCallbackClient(transport);

        Task request = facade == "package-data"
            ? data.GetStateAsync("demo", "key")
            : callbacks.GetStatusAsync("demo", "session");
        await Assert.ThrowsAsync<InvalidDataException>(() => request);

        Assert.Equal(9, body.BytesRead);
        Assert.True(body.IsDisposed);
    }

    [Fact]
    public async Task ConnectionIdentityChange_NegotiatesAgainAndNeverSendsBearerToAnotherOrigin()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => Json(new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "first");
        using var transport = new RuntimeClientTransport(() => connection, handler);
        using var management = new RuntimeManagementClient(transport);

        await management.GetSystemStatusAsync();
        connection = connection with { BearerToken = "second" };
        await management.GetSystemStatusAsync();

        Assert.Equal(2, handler.Paths.Count(path => path == "/api/handshake"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.GetAsync(
            new Uri("https://registry.example/media/icon.png"),
            HttpCompletionOption.ResponseHeadersRead));
        Assert.DoesNotContain(handler.Paths, path => path.Contains("media/icon.png", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProbeHandshakeAsync_IsUncachedAndReturnsIncompatibleRuntimeDetails()
    {
        var incompatible = CreateHandshake(
            revision: RuntimeProtocol.MinimumSupportedRevision - 1,
            minimum: RuntimeProtocol.MinimumSupportedRevision - 1,
            maximum: RuntimeProtocol.MinimumSupportedRevision - 1);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(incompatible),
            "/api/v1/system/shutdown" => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var transport = new RuntimeClientTransport(() => connection, handler);

        var first = await transport.ProbeHandshakeAsync();
        var second = await transport.ProbeHandshakeAsync();

        Assert.Equal(incompatible.ProtocolIdentity, first.ProtocolIdentity);
        Assert.Equal(incompatible.ProtocolRevision, first.ProtocolRevision);
        Assert.Equal(incompatible.RuntimeInstanceId, first.RuntimeInstanceId);
        Assert.Equal(first.RuntimeInstanceId, second.RuntimeInstanceId);
        Assert.Equal(2, handler.Paths.Count(path => path == "/api/handshake"));
        await Assert.ThrowsAsync<RuntimeProtocolException>(() => transport.NegotiateAsync());
        Assert.Equal(3, handler.Paths.Count(path => path == "/api/handshake"));

        await transport.ShutdownWithoutProtocolNegotiationAsync();

        Assert.Equal(3, handler.Paths.Count(path => path == "/api/handshake"));
        Assert.Equal("/api/v1/system/shutdown", handler.Paths[^1]);
    }

    [Fact]
    public async Task ResetControlCalls_BypassRuntimeHandshakeAndRemainAuthenticated()
    {
        RuntimeResetConfirmRequest? confirmation = null;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/system/reset/prepare" => Json(new RuntimeResetChallengeResponse(
                "one-time",
                DateTimeOffset.UtcNow.AddSeconds(30))),
            "/api/v1/system/reset/drain" => Json(new RuntimeResetDrainResponse([])),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/system/reset/drain")
            {
                confirmation = request.Content!.ReadFromJsonAsync<RuntimeResetConfirmRequest>()
                    .GetAwaiter()
                    .GetResult();
            }
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);

        var challenge = await management.PrepareResetAsync();
        await management.DrainForResetAsync(challenge.Challenge);

        Assert.Equal(
            ["/api/v1/system/reset/prepare", "/api/v1/system/reset/drain"],
            handler.Paths);
        Assert.All(handler.Authorizations, authorization => Assert.Equal("Bearer secret", authorization));
        Assert.Equal("one-time", confirmation?.Challenge);
        Assert.False(confirmation?.RequireBoundStateRoot);
        Assert.False(confirmation?.RequireHostExecutedReset);
        Assert.False(confirmation?.StartupCacheOnly);
    }

    [Fact]
    public async Task BoundReset_RejectsUnsupportedHostBeforeDrain()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:6123/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);
        var challenge = new RuntimeResetChallengeResponse(
            "one-time",
            DateTimeOffset.UtcNow.AddSeconds(30));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            management.DrainAndResetLocalStateAsync(challenge, TimeSpan.Zero));

        Assert.Contains("does not support", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task BoundReset_RejectsHostWithoutManagedResetExecutionBeforeDrain()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:6123/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);
        var challenge = new RuntimeResetChallengeResponse(
            "one-time",
            DateTimeOffset.UtcNow.AddSeconds(30))
        {
            SupportsBoundStateRoot = true,
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            management.DrainAndResetLocalStateAsync(challenge, TimeSpan.Zero));

        Assert.Contains("lifecycle ownership", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task BoundReset_RejectsNonLoopbackConnectionBeforeDrain()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var connection = new RuntimeConnectionInfo(new Uri("https://runtime.example.test/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);
        var challenge = new RuntimeResetChallengeResponse(
            "one-time",
            DateTimeOffset.UtcNow.AddSeconds(30))
        {
            SupportsBoundStateRoot = true,
            SupportsHostExecutedReset = true,
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            management.DrainAndResetLocalStateAsync(challenge, TimeSpan.Zero));

        Assert.Contains("loopback", exception.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task BoundReset_UsesHostExecutedResultWithoutDeletingLocally()
    {
        var root = Path.Combine(
            ResolvePhysicalDirectory(Path.GetTempPath()),
            $"sunder-bound-reset-{Guid.NewGuid():N}");
        RuntimeLocalState.EnsureInitialized(root);
        var retainedPath = Path.Combine(root, RuntimeStateDescriptor.PackageUiSnapshotCacheDirectory, "keep.json");
        Directory.CreateDirectory(Path.GetDirectoryName(retainedPath)!);
        File.WriteAllText(retainedPath, "keep");
        var receiptPath = Path.Combine(root, "reset-receipts", "test.json");
        Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);
        File.WriteAllText(receiptPath, "{}");
        RuntimeResetConfirmRequest? confirmation = null;
        var response = new RuntimeResetDrainResponse(
            RuntimeStateDescriptor.ResetCategories.Select(static category => category.Id).ToArray())
        {
            CategoryResults =
            [
                new RuntimeResetCategoryResult(
                    RuntimeStateDescriptor.StartupCacheResetCategory.Id,
                    "already-empty",
                    RuntimeStateDescriptor.StartupCacheResetCategory.RelativePaths),
            ],
            HostExecutedReset = true,
            ReceiptRelativePath = "reset-receipts/test.json",
            RuntimeStateRootPath = root,
            RuntimeStateRootIdentity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(root),
        };
        var handler = new RecordingHandler(
            request => request.RequestUri!.AbsolutePath == "/api/v1/system/reset/drain"
                ? Json(response)
                : new HttpResponseMessage(HttpStatusCode.NotFound),
            request =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/v1/system/reset/drain")
                {
                    confirmation = request.Content!.ReadFromJsonAsync<RuntimeResetConfirmRequest>()
                        .GetAwaiter()
                        .GetResult();
                }
            });
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:6123/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);
        var challenge = new RuntimeResetChallengeResponse(
            "one-time",
            DateTimeOffset.UtcNow.AddSeconds(30))
        {
            SupportsBoundStateRoot = true,
            SupportsHostExecutedReset = true,
        };
        try
        {
            var result = await management.DrainAndResetStartupCacheAsync(
                challenge,
                TimeSpan.Zero);

            Assert.True(confirmation?.RequireBoundStateRoot);
            Assert.True(confirmation?.RequireHostExecutedReset);
            Assert.True(confirmation?.StartupCacheOnly);
            Assert.True(result.Success);
            Assert.Equal("reset-receipts/test.json", result.ReceiptRelativePath);
            Assert.Equal("keep", File.ReadAllText(retainedPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BoundReset_RejectsMalformedReturnedRootWithoutDeletion()
    {
        var response = new RuntimeResetDrainResponse(
            RuntimeStateDescriptor.ResetCategories.Select(static category => category.Id).ToArray())
        {
            CategoryResults = RuntimeStateDescriptor.ResetCategories.Select(static category =>
                new RuntimeResetCategoryResult(category.Id, "already-empty", category.RelativePaths)).ToArray(),
            HostExecutedReset = true,
            ReceiptRelativePath = "reset-receipts/test.json",
            RuntimeStateRootPath = "relative/runtime-root",
            RuntimeStateRootIdentity = "test-root-identity",
        };
        var handler = new RecordingHandler(_ => Json(response));
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:6123/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);
        var challenge = new RuntimeResetChallengeResponse(
            "one-time",
            DateTimeOffset.UtcNow.AddSeconds(30))
        {
            SupportsBoundStateRoot = true,
            SupportsHostExecutedReset = true,
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            management.DrainAndResetLocalStateAsync(challenge, TimeSpan.Zero));
    }

    [Fact]
    public async Task RegistrySourceAdoption_UsesDedicatedRuntimeEndpointAndPreservesSafetyMode()
    {
        RuntimeRegistrySourceAdoptionRequest? captured = null;
        var expectedConflict = new RuntimeRegistryPackageInstallPlanConflict(
            "demo",
            "1.0.0",
            ">=2.0.0",
            "dependent",
            Message: "Package requirement conflict.");
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/registry/packages/adopt-source" => Json(new RuntimeRegistryPackageChangeResult(
                true,
                RuntimeRegistryErrorCode.None,
                "Previewed.",
                false,
                false,
                [],
                [],
                [],
                [])
            {
                Conflicts = [expectedConflict],
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/registry/packages/adopt-source")
            {
                captured = request.Content!.ReadFromJsonAsync<RuntimeRegistrySourceAdoptionRequest>()
                    .GetAwaiter()
                    .GetResult();
            }
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var result = await client.AdoptRegistryPackageSourceAsync(new RuntimeRegistrySourceAdoptionRequest(
            "demo",
            "https://registry.test/",
            Tag: "latest",
            Confirm: true,
            ExpectedResolutionFingerprint: new string('a', 64)));

        Assert.Equal(
            ["/api/handshake", "/api/v1/registry/packages/adopt-source"],
            handler.Paths);
        Assert.Equal("demo", captured?.PackageId);
        Assert.False(captured?.DryRun);
        Assert.True(captured?.Confirm);
        Assert.Equal(new string('a', 64), captured?.ExpectedResolutionFingerprint);
        Assert.Equal(expectedConflict, Assert.Single(result.Conflicts));
    }

    [Fact]
    public async Task RefreshHandshakeAsync_ReplacesCachedWorkerInstance()
    {
        var first = CreateHandshake();
        var second = CreateHandshake();
        var current = first;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(current),
            "/api/v1/system" => Json(new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var transport = new RuntimeClientTransport(() => connection, handler);
        using var management = new RuntimeManagementClient(transport);

        Assert.Equal(first.RuntimeInstanceId, (await transport.NegotiateAsync()).RuntimeInstanceId);
        current = second;
        Assert.Equal(second.RuntimeInstanceId, (await transport.RefreshHandshakeAsync()).RuntimeInstanceId);
        await management.GetSystemStatusAsync();

        Assert.Equal(2, handler.Paths.Count(path => path == "/api/handshake"));
    }

    [Fact]
    public async Task FailedRefreshHandshakeAsync_RemovesStaleCachedWorker()
    {
        var first = CreateHandshake();
        var incompatible = CreateHandshake(
            revision: RuntimeProtocol.MinimumSupportedRevision - 1,
            minimum: RuntimeProtocol.MinimumSupportedRevision - 1,
            maximum: RuntimeProtocol.MinimumSupportedRevision - 1);
        var replacement = CreateHandshake();
        var current = first;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(current),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var transport = new RuntimeClientTransport(() => connection, handler);

        Assert.Equal(first.RuntimeInstanceId, (await transport.NegotiateAsync()).RuntimeInstanceId);
        current = incompatible;
        await Assert.ThrowsAsync<RuntimeProtocolException>(() => transport.RefreshHandshakeAsync());
        current = replacement;

        Assert.Equal(replacement.RuntimeInstanceId, (await transport.NegotiateAsync()).RuntimeInstanceId);
        Assert.Equal(3, handler.Paths.Count(path => path == "/api/handshake"));
    }

    [Fact]
    public async Task ResourceProfile_RefreshesWithReplacementRuntimeInstance()
    {
        var first = CreateResourceHandshake(RuntimeResourcePolicies.Standard);
        var second = CreateResourceHandshake(RuntimeResourcePolicies.Large);
        var current = first;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(current),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var transport = new RuntimeClientTransport(() => connection, handler);

        await transport.NegotiateAsync();

        Assert.Equal(first.RuntimeInstanceId, transport.CurrentResourceProfile?.RuntimeInstanceId);
        Assert.Equal(32 * RuntimeResourcePolicies.Mebibyte, transport.ResourceLimits.EffectivePolicy.MaximumRpcValueBytes);
        Assert.Equal(first.ResourceProfile!.EffectiveProfileHash, transport.CurrentResourceProfile?.EffectiveProfileHash);

        current = second;
        await transport.RefreshHandshakeAsync();

        Assert.Equal(second.RuntimeInstanceId, transport.CurrentResourceProfile?.RuntimeInstanceId);
        Assert.Equal(64 * RuntimeResourcePolicies.Mebibyte, transport.ResourceLimits.EffectivePolicy.MaximumRpcValueBytes);
        Assert.Equal(second.ResourceProfile!.EffectiveProfileHash, transport.CurrentResourceProfile?.EffectiveProfileHash);
    }

    [Fact]
    public async Task ResourceProfile_RequiresClosedDescriptorAndMatchingHash()
    {
        var valid = CreateResourceHandshake(RuntimeResourcePolicies.Standard);
        var currentJson = JsonSerializer.Serialize(valid with
        {
            ResourceProfile = valid.ResourceProfile! with { EffectiveProfileHash = new string('0', 64) },
        });
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(currentJson, Encoding.UTF8, "application/json"),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var transport = new RuntimeClientTransport(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        await Assert.ThrowsAsync<RuntimeProtocolException>(() => transport.NegotiateAsync());
        Assert.Null(transport.CurrentResourceProfile);

        currentJson = JsonSerializer.Serialize(valid).Replace(
            $"\"maximumContentReferenceBytes\":{RuntimeResourcePolicies.Standard.MaximumContentReferenceBytes}",
            $"\"maximumContentReferenceBytes\":{RuntimeResourcePolicies.Standard.MaximumContentReferenceBytes},\"extra\":true",
            StringComparison.Ordinal);
        await Assert.ThrowsAsync<RuntimeProtocolException>(() => transport.NegotiateAsync());
        Assert.Null(transport.CurrentResourceProfile);
    }

    [Fact]
    public async Task RpcRequestPreflight_UsesExactFinalUtf8ValueBytesEscapingAndDepth()
    {
        var policy = CreateResourcePolicy(RuntimeResourcePolicies.Mebibyte, maximumValueDepth: 16);
        var handshake = CreateResourceHandshake(policy);
        var capturedValues = new List<JsonElement>();
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(handshake),
            "/api/v1/rpc/app/invoke" => Json(new RuntimeRpcAppInvokeResponse(
                JsonSerializer.SerializeToElement(true),
                null)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v1/rpc/app/invoke") return;
            var body = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(body);
            capturedValues.Add(document.RootElement.GetProperty("request").Clone());
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        await client.InvokeAppRpcAsync(Invocation(StringWithSerializedSize(
            policy.MaximumRpcValueBytes,
            escapedQuotes: false)));
        await client.InvokeAppRpcAsync(Invocation(StringWithSerializedSize(
            policy.MaximumRpcValueBytes,
            escapedQuotes: true)));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.InvokeAppRpcAsync(Invocation(
            StringWithSerializedSize(policy.MaximumRpcValueBytes + 1, escapedQuotes: false))));
        await client.InvokeAppRpcAsync(Invocation(NestedArray(depth: policy.MaximumValueDepth)));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InvokeAppRpcAsync(
            Invocation(NestedArray(depth: policy.MaximumValueDepth + 1))));

        Assert.Equal(3, capturedValues.Count);
        Assert.Equal(
            policy.MaximumRpcValueBytes,
            Encoding.UTF8.GetByteCount(capturedValues[0].GetRawText()));
        Assert.Equal(
            policy.MaximumRpcValueBytes,
            Encoding.UTF8.GetByteCount(capturedValues[1].GetRawText()));
    }

    [Fact]
    public async Task RpcRequestAndResult_AllowNegotiatedDepth64AndRejectValueDepth65()
    {
        var responseDepth = 64;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateResourceHandshake(RuntimeResourcePolicies.Standard)),
            "/api/v1/rpc/app/invoke" => RawInvokeResponse(NestedArray(responseDepth)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var exact = await client.InvokeAppRpcAsync(Invocation(NestedArray(depth: 64)));

        Assert.NotNull(exact.Value);
        responseDepth = 65;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InvokeAppRpcAsync(
            Invocation(JsonSerializer.SerializeToElement(true))));
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 12)]
    public async Task RpcResponse_AllowsReportedStandardAndLargeValuesBeyondLegacyParserCap(
        bool large,
        int payloadMebibytes)
    {
        var policy = large ? RuntimeResourcePolicies.Large : RuntimeResourcePolicies.Standard;
        var value = StringWithSerializedSize(
            payloadMebibytes * RuntimeResourcePolicies.Mebibyte,
            escapedQuotes: false);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateResourceHandshake(policy)),
            "/api/v1/rpc/app/invoke" => Json(new RuntimeRpcAppInvokeResponse(value, null)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var response = await client.InvokeAppRpcAsync(Invocation(JsonSerializer.SerializeToElement(true)));

        Assert.Equal(
            payloadMebibytes * RuntimeResourcePolicies.Mebibyte,
            Encoding.UTF8.GetByteCount(response.Value!.Value.GetRawText()));
    }

    [Fact]
    public async Task RpcResponseAndNdjson_EnforceValueAndEnvelopeParserCaps()
    {
        var policy = CreateResourcePolicy(RuntimeResourcePolicies.Mebibyte, maximumValueDepth: 16);
        var handshake = CreateResourceHandshake(policy);
        var responseValue = StringWithSerializedSize(policy.MaximumRpcValueBytes + 1, escapedQuotes: false);
        var oversizedBody = new byte[policy.MaximumRpcValueBytes
                                     + RuntimeClientResourceLimits.EnvelopeByteOverhead
                                     + 1];
        Array.Fill(oversizedBody, (byte)'x');
        var oversizedLine = new byte[policy.MaximumRpcValueBytes
                                     + RuntimeClientResourceLimits.EnvelopeByteOverhead
                                     + 2];
        Array.Fill(oversizedLine, (byte)'x');
        oversizedLine[^1] = (byte)'\n';
        var returnOversizedBody = false;
        var returnOversizedLine = false;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(handshake),
            "/api/v1/rpc/app/invoke" when returnOversizedBody => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(oversizedBody),
            },
            "/api/v1/rpc/app/invoke" => Json(new RuntimeRpcAppInvokeResponse(responseValue, null)),
            "/api/v1/rpc/app/subscribe" when returnOversizedLine => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(oversizedLine, writable: false)),
            },
            "/api/v1/rpc/app/subscribe" => Ndjson(
                new RuntimeRpcAppSubscriptionFrame(
                    RuntimeRpcAppStreamFrameTypes.Event,
                    StringWithSerializedSize(policy.MaximumRpcValueBytes, escapedQuotes: false),
                    null),
                new RuntimeRpcAppSubscriptionFrame(RuntimeRpcAppStreamFrameTypes.Completed, null, null)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.InvokeAppRpcAsync(
            Invocation(JsonSerializer.SerializeToElement(true))));
        returnOversizedBody = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.InvokeAppRpcAsync(
            Invocation(JsonSerializer.SerializeToElement(true))));
        returnOversizedBody = false;

        var frames = new List<RuntimeRpcAppSubscriptionFrame>();
        await foreach (var frame in client.SubscribeAppRpcAsync(
                           Invocation(JsonSerializer.SerializeToElement(true))))
        {
            frames.Add(frame);
        }
        Assert.Equal(2, frames.Count);
        Assert.Equal(
            policy.MaximumRpcValueBytes,
            Encoding.UTF8.GetByteCount(frames[0].Event!.Value.GetRawText()));

        returnOversizedLine = true;
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.SubscribeAppRpcAsync(
                               Invocation(JsonSerializer.SerializeToElement(true))))
            {
            }
        });
    }

    [Fact]
    public async Task Handshake_RemainsUnderFixedParserCapBeforeResourceProfileExists()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[64 * 1024 + 1]),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var transport = new RuntimeClientTransport(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => transport.NegotiateAsync());

        Assert.Null(transport.CurrentResourceProfile);
        Assert.Equal(
            RuntimeResourcePolicies.Standard.MaximumRpcValueBytes,
            transport.ResourceLimits.EffectivePolicy.MaximumRpcValueBytes);
    }

    [Fact]
    public async Task ResponseHeadersRead_ContentRetainsTransportDeadlineWhileRpcSubscriptionFollowsItsReceiver()
    {
        var blockingBody = new CancellationBlockingStream();
        var subscriptionBody = new CancellationBlockingStream();
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateResourceHandshake(RuntimeResourcePolicies.Standard)),
            "/api/v1/rpc/app/subscribe" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(subscriptionBody) },
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(blockingBody),
            },
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var transport = new RuntimeClientTransport(
            () => connection,
            handler,
            new RuntimeClientPolicyOptions { RequestTimeout = TimeSpan.FromSeconds(1) });
        await transport.NegotiateAsync();
        Assert.Equal(["/api/handshake"], handler.Paths);

        using var client = new RuntimeManagementClient(transport);
        using var receiver = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var subscription = client.SubscribeAppRpcAsync(Invocation(JsonSerializer.SerializeToElement(true)), receiver.Token).GetAsyncEnumerator();
        var next = subscription.MoveNextAsync().AsTask();
        await subscriptionBody.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        using var response = await transport.GetAsync(
            transport.CreateRequestUri("content"),
            HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        var read = stream.ReadAsync(new byte[1], CancellationToken.None).AsTask();

        await blockingBody.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var completed = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3)));

        Assert.Same(read, completed);
        await Assert.ThrowsAsync<TimeoutException>(() => read);
        Assert.False(next.IsCompleted);
        receiver.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        Assert.Equal(["/api/handshake", "/api/v1/rpc/app/subscribe", "/api/v1/content"], handler.Paths);
    }

    [Fact]
    [Trait("Category", "Component")]
    [Trait("Capability", "LoopbackNetwork")]
    [Trait("Size", "Medium")]
    public async Task ResponseHeadersRead_LoopbackChunkBarrierRetainsTransportDeadline()
    {
        var bodyGate = new ObservableGate();
        var handshake = LoopbackHttpResponse.Json(
            JsonSerializer.Serialize(CreateHandshake(), JsonSerializerOptions.Web));
        var streaming = new LoopbackHttpResponse(
            200,
            [new LoopbackHttpChunk([0x2a], bodyGate)],
            declaredContentLength: 1);
        await using var server = LoopbackStreamingHttpServer.Start(handshake, streaming);
        var connection = new RuntimeConnectionInfo(server.BaseAddress, "secret");
        // The request deadline also covers connecting and receiving the headers.
        // Keep the body gated so a slow connection still exercises the read.
        var watchdog = TimeSpan.FromSeconds(10);
        using var transport = new RuntimeClientTransport(
            () => connection,
            policy: new RuntimeClientPolicyOptions { RequestTimeout = TimeSpan.FromSeconds(2) });

        try
        {
            await transport.NegotiateAsync();
            using var response = await transport.GetAsync(
                transport.CreateRequestUri("content"),
                HttpCompletionOption.ResponseHeadersRead);
            await streaming.HeadersSent.WaitAsync(watchdog);
            await bodyGate.Entered.WaitAsync(watchdog);
            await using var stream = await response.Content.ReadAsStreamAsync();
            var read = stream.ReadAsync(new byte[1], CancellationToken.None).AsTask();
            Assert.False(read.IsCompleted);

            // Only the transport's timeout can satisfy the assertion.
            var error = await Assert.ThrowsAsync<TimeoutException>(() => read).WaitAsync(watchdog);
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            Assert.Equal(["/api/handshake", "/api/v1/content"], server.Requests.Select(request => request.PathAndQuery));
        }
        finally
        {
            bodyGate.Release();
        }
    }

    [Fact]
    public async Task BoundedJsonResponse_StopsAtLimitPlusOneAndDisposesChunkedStream()
    {
        var body = new TrackingReadStream(Enumerable.Repeat((byte)'x', 128).ToArray());
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler,
            new RuntimeClientPolicyOptions { MaxJsonResponseBytes = 8 });

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetSystemStatusAsync());

        Assert.Contains("8 byte limit", exception.Message, StringComparison.Ordinal);
        Assert.Equal(9, body.BytesRead);
        Assert.True(body.IsDisposed);
    }

    [Fact]
    public async Task BoundedJsonResponse_AcceptsExactLimitAndDisposesStream()
    {
        var expected = new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow);
        var payload = JsonSerializer.SerializeToUtf8Bytes(expected);
        var body = new TrackingReadStream(payload);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler,
            new RuntimeClientPolicyOptions { MaxJsonResponseBytes = payload.Length });

        var actual = await client.GetSystemStatusAsync();

        Assert.Equal(expected, actual);
        Assert.Equal(payload.Length, body.BytesRead);
        Assert.True(body.IsDisposed);
    }

    [Theory]
    [InlineData("json", "caller")]
    [InlineData("memory", "caller")]
    [InlineData("array", "caller")]
    [InlineData("json", "foreign")]
    [InlineData("memory", "foreign")]
    [InlineData("array", "foreign")]
    [InlineData("json", "tokenless")]
    public async Task ResponseBody_CancellationPreservesProvenanceAndDisposesStream(string readMode, string provenance)
    {
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var failure = provenance switch
        {
            "foreign" => new OperationCanceledException(foreign.Token),
            "tokenless" => new OperationCanceledException(),
            _ => null,
        };
        var body = new CancellationBlockingStream { ReadFailure = failure };
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var transport = new RuntimeClientTransport(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);
        using var client = new RuntimeManagementClient(transport);
        using var cancellation = new CancellationTokenSource();

        using var response = readMode == "json" ? null : await transport.GetAsync(
            transport.CreateRequestUri("system"), cancellationToken: cancellation.Token);
        await using var stream = response is null ? null : await response.Content.ReadAsStreamAsync(cancellation.Token);
        Task pending = readMode switch
        {
            "json" => client.GetSystemStatusAsync(cancellation.Token),
            "memory" => stream!.ReadAsync(new byte[1], cancellation.Token).AsTask(),
            _ => stream!.ReadAsync(new byte[1], 0, 1, cancellation.Token),
        };
        await body.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();

        var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        if (failure is not null) Assert.Same(failure, observed);
        else Assert.Equal(cancellation.Token, observed.CancellationToken);
        if (stream is not null) await stream.DisposeAsync();
        Assert.True(body.IsDisposed);
        Assert.Equal(["/api/handshake", "/api/v1/system"], handler.Paths);
    }

    [Fact]
    public async Task BoundedJsonResponse_TransportTimeoutIsDeterministicAndDisposesStream()
    {
        var body = new CancellationBlockingStream();
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler,
            new RuntimeClientPolicyOptions { RequestTimeout = TimeSpan.FromMilliseconds(30) });

        var exception = await Assert.ThrowsAsync<TimeoutException>(() => client.GetSystemStatusAsync());

        Assert.Contains("timeout", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(body.IsDisposed);
    }

    [Fact]
    public async Task RuntimeResponse_RejectsChangedOrigin()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/system" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.example/api/v1/system"),
                Content = JsonContent.Create(new SystemStatusResponse(
                    "Runtime",
                    "1.0.0",
                    true,
                    DateTimeOffset.UtcNow)),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetSystemStatusAsync());

        Assert.Contains("untrusted origin", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RpcContentStream_AcceptsExactLengthAndStopsOneByteOver(bool oversized)
    {
        const int expectedLength = 4;
        var body = new TrackingReadStream(new byte[oversized ? 32 : expectedLength]);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateResourceHandshake(RuntimeResourcePolicies.Standard)),
            "/api/v1/rpc/app/call-scopes/content/open" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);
        var reference = new RuntimeRpcContentReferenceDescriptor(
            "content-id",
            expectedLength,
            new string('a', 64),
            "application/octet-stream",
            "content.bin",
            DateTimeOffset.UtcNow.AddMinutes(1),
            RuntimeRpcContentRepeatability.Repeatable);
        var result = await client.OpenAppRpcContentAsync(
            new RuntimeRpcAppContentOpenRequest("session", "scope", reference));
        await using var content = Assert.IsAssignableFrom<Stream>(result.Content);

        if (oversized)
        {
            using var destination = new MemoryStream();
            var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await content.CopyToAsync(destination));
            Assert.Contains("4 byte limit", exception.Message, StringComparison.Ordinal);
            Assert.Equal(expectedLength + 1, body.BytesRead);
        }
        else
        {
            using var destination = new MemoryStream();
            await content.CopyToAsync(destination);
            Assert.Equal(expectedLength, destination.Length);
            Assert.Equal(expectedLength, body.BytesRead);
        }
    }

    [Fact]
    public async Task PackageUiSnapshotRequests_IncludeExactAppRidAndEscapedStageId()
    {
        var handshake = CreateHandshake() with
        {
            SupportedFeatures =
            [
                RuntimeProtocolFeatures.VersionedApiV1,
                RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
                RuntimeProtocolFeatures.TargetAwarePackageSnapshotsV1,
            ],
        };
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(handshake),
            "/api/v1/packages/ui-snapshots" => Json(Array.Empty<PackageUiSnapshotDescriptor>()),
            "/api/v1/packages/session/stage/stage%20one/ui-snapshots" => Json(Array.Empty<PackageUiSnapshotDescriptor>()),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var management = new RuntimeManagementClient(() => connection, handler);

        await management.GetActivePackageUiSnapshotsAsync("linux-arm64");
        await management.GetStagedPackageUiSnapshotsAsync("stage one", "osx-x64");

        Assert.Equal(
            "/api/v1/packages/ui-snapshots?appRid=linux-arm64",
            handler.PathAndQueries[1]);
        Assert.Equal(
            "/api/v1/packages/session/stage/stage%20one/ui-snapshots?appRid=osx-x64",
            handler.PathAndQueries[2]);
    }

    [Fact]
    public async Task InstalledPackageUiProjection_CannotBeDownloaded()
    {
        var transportCalled = false;
        var handler = new RecordingHandler(_ =>
        {
            transportCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var management = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);
        var cacheKey = new string('a', 64);
        var snapshot = new PackageUiSnapshotDescriptor(
            "test.package",
            PackageSourceKind.Installed,
            1,
            new PackageTargetDescriptor(
                "app",
                "osx-arm64",
                "avalonia",
                "lib/test.dll",
                "net11.0",
                "1.0.0",
                []),
            cacheKey,
            "snapshot",
            string.Empty)
        {
            ProjectionReference = new PackageUiProjectionReferenceDescriptor(
                1,
                cacheKey,
                "app",
                new string('b', 64),
                "rules",
                ["app/osx-arm64"]),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => management.DownloadPackageUiSnapshotAsync(
            snapshot,
            new MemoryStream(),
            1024));

        Assert.False(transportCalled);
    }

    [Fact]
    public async Task RpcManagement_QueriesCatalogAndManagesPermissions()
    {
        var handshake = CreateHandshake() with
        {
            SupportedFeatures =
            [
                RuntimeProtocolFeatures.VersionedApiV1,
                RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
                RuntimeProtocolFeatures.SchemaFirstRpcV1,
                RuntimeProtocolFeatures.RpcPermissionsV1,
            ],
        };
        var key = new RuntimeRpcPermissionKey(
            "caller.package",
            "1.0.0",
            new string('a', 64),
            "runtime",
            "example.rpc",
            "1.0.0",
            new string('b', 64),
            "invoke");
        var permission = new RuntimeRpcPermissionDescriptor(
            key,
            Requested: true,
            RuntimeRpcPermissionState.Granted,
            Effective: true,
            DateTimeOffset.UtcNow);
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(handshake),
            "/api/v1/rpc/catalog" => Json(new RuntimeRpcCatalogSnapshot(2, 3, [], false)),
            "/api/v1/rpc/catalog/events" => Json(new RuntimeRpcCatalogEventPage(2, 3, [], false)),
            "/api/v1/rpc/permissions" => Json(new RuntimeRpcPermissionSnapshot(4, [permission])),
            "/api/v1/rpc/permissions/grant" => Json(new RuntimeRpcPermissionSnapshot(5, [permission])),
            "/api/v1/rpc/permissions/revoke" => Json(new RuntimeRpcPermissionSnapshot(6, [permission with
            {
                State = RuntimeRpcPermissionState.Denied,
                Effective = false,
            }])),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret");
        using var client = new RuntimeManagementClient(() => connection, handler);

        Assert.Equal(2, (await client.GetRpcCatalogAsync()).Revision);
        Assert.Equal(3, (await client.GetRpcCatalogEventsAsync(2, 1)).Sequence);
        Assert.True(Assert.Single((await client.GetRpcPermissionsAsync()).Permissions).Effective);
        Assert.Equal(5, (await client.GrantRpcPermissionAsync(key)).Revision);
        Assert.Equal(6, (await client.RevokeRpcPermissionAsync(key)).Revision);
        Assert.Contains(handler.PathAndQueries, path =>
            path.EndsWith("afterRevision=2&afterSequence=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppRpcInvariantReport_PostsTypedExactEndpointRequest()
    {
        RuntimeRpcAppInvariantViolationRequest? captured = null;
        var handshake = CreateHandshake() with
        {
            SupportedFeatures =
            [
                RuntimeProtocolFeatures.VersionedApiV1,
                RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
                RuntimeProtocolFeatures.AppWebRpcV1,
            ],
        };
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(handshake),
            "/api/v1/rpc/app/invariant-violation" => Json(
                new RuntimeRpcAppInvariantViolationResponse(true, null)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/rpc/app/invariant-violation")
            {
                captured = request.Content!.ReadFromJsonAsync<RuntimeRpcAppInvariantViolationRequest>()
                    .GetAwaiter()
                    .GetResult();
            }
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);
        var request = new RuntimeRpcAppInvariantViolationRequest(
            "app-session",
            "rpc1_exact_provider",
            "line one\r\nline two " + new string('x', 600),
            "scope-one");

        var result = await client.TryReportAppRpcInvariantViolationAsync(request);

        Assert.True(result.Accepted);
        Assert.NotNull(captured);
        Assert.Equal(request.SessionId, captured.SessionId);
        Assert.Equal(request.EndpointReference, captured.EndpointReference);
        Assert.Equal(request.CallScopeId, captured.CallScopeId);
        Assert.Equal(512, captured.ExceptionMessage.Length);
        Assert.DoesNotContain('\r', captured.ExceptionMessage);
        Assert.DoesNotContain('\n', captured.ExceptionMessage);
        Assert.Equal(
            ["/api/handshake", "/api/v1/rpc/app/invariant-violation"],
            handler.Paths);
    }

    [Fact]
    public async Task UninstallClient_PreflightsAndCommitsExactPlanToken()
    {
        var changeSet = new PackageLifecycleChangeSet(["demo package"], ["demo package"], ["demo package"], ["demo package"], false);
        var plan = new PackageUninstallPlan(
            "demo package",
            [new PackageUninstallPlanPackage("demo package", "Demo", "1.0.0")],
            [],
            ["demo package"],
            changeSet,
            PackageUninstallDataBehavior.Retain,
            ["demo package"],
            new string('a', 64));
        PackageUninstallRequest? posted = null;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/packages/demo%20package/uninstall-plan" => Json(plan),
            "/api/v1/packages/demo%20package/uninstall" => Json(new PackageOperationResult(
                true,
                "Uninstalled.",
                true,
                false,
                [],
                [])
            {
                ChangeSet = changeSet,
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, request =>
        {
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith("/uninstall", StringComparison.Ordinal))
            {
                posted = request.Content!.ReadFromJsonAsync<PackageUninstallRequest>()
                    .GetAwaiter()
                    .GetResult();
            }
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var receivedPlan = await client.GetPackageUninstallPlanAsync("demo package");
        var result = await client.UninstallPackageAsync(
            "demo package",
            new PackageUninstallRequest(false, receivedPlan.ConfirmationToken));

        Assert.True(result.Success);
        Assert.Equal(receivedPlan.ConfirmationToken, posted?.ConfirmationToken);
        Assert.False(posted?.AllowCascade);
        Assert.Equal(
            [
                "/api/handshake",
                "/api/v1/packages/demo%20package/uninstall-plan",
                "/api/v1/packages/demo%20package/uninstall",
            ],
            handler.Paths);
    }

    [Fact]
    public async Task PackageSettingsClient_UsesTypedEscapedValueEndpoints()
    {
        SetPackageSettingValueRequest? posted = null;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/packages/demo%20package/settings/api%20key" when request.Method == HttpMethod.Get
                => Json(new PackageSettingValueResponse(true, "stored", "effective")),
            "/api/v1/packages/demo%20package/settings/api%20key" => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                posted = request.Content!.ReadFromJsonAsync<SetPackageSettingValueRequest>()
                    .GetAwaiter()
                    .GetResult();
            }
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        var value = await client.GetPackageSettingValueAsync("demo package", "api key");
        await client.SetPackageSettingValueAsync("demo package", "api key", "new-value");
        await client.DeletePackageSettingValueAsync("demo package", "api key");

        Assert.True(value.IsStored);
        Assert.Equal("new-value", posted?.Value);
        Assert.Equal(
            [
                "/api/handshake",
                "/api/v1/packages/demo%20package/settings/api%20key",
                "/api/v1/packages/demo%20package/settings/api%20key",
                "/api/v1/packages/demo%20package/settings/api%20key",
            ],
            handler.Paths);
    }

    [Fact]
    public async Task StackImportPlanDiscard_IsEscapedAndIdempotentForMissingPlans()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/stacks/import/plans/plan%20one" => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        await client.DiscardStackImportPlanAsync("plan one");

        Assert.Equal(
            ["/api/handshake", "/api/v1/stacks/import/plans/plan%20one"],
            handler.Paths);
    }

    [Fact]
    public async Task PackageAuthSessionCancel_UsesTheBoundedCallbackSessionEndpoint()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/handshake" => Json(CreateHandshake()),
            "/api/v1/packages/demo%20package/callbacks/sessions/auth%20one" => Json(true),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new RuntimeManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://runtime.test/"), "secret"),
            handler);

        Assert.True(await client.CancelPackageAuthSessionAsync("demo package", "auth one"));
        Assert.Equal(
            ["/api/handshake", "/api/v1/packages/demo%20package/callbacks/sessions/auth%20one"],
            handler.Paths);
    }

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static HttpResponseMessage Ndjson(params object[] frames)
    {
        var payload = string.Join(
            '\n',
            frames.Select(static frame => JsonSerializer.Serialize(frame, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
            + "\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload)),
        };
    }

    private static HttpResponseMessage RawInvokeResponse(JsonElement value)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(
                $"{{\"value\":{value.GetRawText()},\"error\":null}}")),
        };

    private static RuntimeRpcAppInvokeRequest Invocation(JsonElement request)
        => new(
            "app-session",
            "rpc1_provider",
            "example",
            "invoke",
            request,
            DeadlineUtc: null);

    private static string ResolvePhysicalDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            current = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
        }
        return current;
    }

    private static JsonElement StringWithSerializedSize(int byteCount, bool escapedQuotes)
    {
        if (byteCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }
        var escapedCharacterBytes = JsonSerializer.SerializeToUtf8Bytes("\"").Length - 2;
        var escapedCharacters = escapedQuotes ? 1 : 0;
        var plainCharacters = byteCount - 2 - escapedCharacters * escapedCharacterBytes;
        if (plainCharacters < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }
        var value = JsonSerializer.SerializeToElement(
            (escapedQuotes ? "\"" : string.Empty) + new string('x', plainCharacters));
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) != byteCount)
        {
            throw new InvalidOperationException("The test RPC value did not serialize to the requested size.");
        }
        return value;
    }

    private static JsonElement NestedArray(int depth)
    {
        if (depth < 1 || depth > 72)
        {
            throw new ArgumentOutOfRangeException(nameof(depth));
        }
        using var document = JsonDocument.Parse(
            new string('[', depth - 1) + "0" + new string(']', depth - 1),
            new JsonDocumentOptions { MaxDepth = 72 });
        return document.RootElement.Clone();
    }

    private static RuntimeResourcePolicy CreateResourcePolicy(
        int maximumRpcValueBytes,
        int maximumValueDepth)
        => new(
            maximumRpcValueBytes,
            maximumValueDepth,
            RuntimeResourcePolicies.CustomMinimums.MaximumValueNodes,
            RuntimeResourcePolicies.CustomMinimums.MaximumObjectMembers,
            RuntimeResourcePolicies.CustomMinimums.MaximumInlineDecodedBytes,
            RuntimeResourcePolicies.CustomMinimums.MaximumContentReferenceBytes);

    private static RuntimeHandshakeResponse CreateResourceHandshake(RuntimeResourcePolicy policy)
    {
        var hash = RuntimeResourcePolicyContract.GetEffectiveProfileHash(policy);
        return new RuntimeHandshakeResponse(
            RuntimeProtocol.Identity,
            RuntimeProtocol.CurrentRevision,
            RuntimeProtocol.MinimumSupportedRevision,
            RuntimeProtocol.MaximumSupportedRevision,
            Guid.NewGuid(),
            [
                RuntimeProtocolFeatures.VersionedApiV1,
                RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1,
                RuntimeProtocolFeatures.AppWebRpcV1,
                RuntimeProtocolFeatures.RuntimeResourcePolicyV1,
            ],
            new RuntimeProductVersionDiagnostics("Sunder.Runtime.Host", "Development", "Development"),
            new RuntimeResourceProfileDescriptor(
                hash,
                policy.MaximumRpcValueBytes,
                policy.MaximumValueDepth,
                policy.MaximumValueNodes,
                policy.MaximumObjectMembers,
                policy.MaximumInlineDecodedBytes,
                policy.MaximumContentReferenceBytes));
    }

    private static RuntimeHandshakeResponse CreateHandshake(
        int revision = RuntimeProtocol.CurrentRevision,
        int minimum = RuntimeProtocol.MinimumSupportedRevision,
        int maximum = RuntimeProtocol.MaximumSupportedRevision)
        => new(
            RuntimeProtocol.Identity,
            revision,
            minimum,
            maximum,
            Guid.NewGuid(),
            [RuntimeProtocolFeatures.VersionedApiV1, RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1],
            new RuntimeProductVersionDiagnostics("Sunder.Runtime.Host", "Development", "Development"));

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, HttpResponseMessage> send,
        Action<HttpRequestMessage>? observe = null) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string> PathAndQueries { get; } = [];
        public List<string?> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            PathAndQueries.Add(request.RequestUri.PathAndQuery);
            Authorizations.Add(request.Headers.Authorization?.ToString());
            observe?.Invoke(request);
            return Task.FromResult(send(request));
        }
    }

    private sealed class CancellationBlockingStream : Stream
    {
        private int _disposed;
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public OperationCanceledException? ReadFailure { get; init; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (ReadFailure is not null) { throw ReadFailure; }
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) Volatile.Write(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingReadStream(byte[] content) : Stream
    {
        private int _offset;
        private int _disposed;
        public int BytesRead => Volatile.Read(ref _offset);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, content.Length - _offset);
            content.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) Volatile.Write(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }
}
