using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sunder.App.Services;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed class RuntimeApiClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StackReviewCannotSendInputsAfterHostReplacementOrReselection(bool returnToOriginal)
    {
        var original = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "first-host");
        var state = new RuntimeConnectionState(original.RuntimeUrl, _ => null);
        state.SetConnection(original);
        var handshake = CreateHandshake();
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new RuntimeStackLibrarySnapshot(handshake.RuntimeInstanceId, [])),
        })
        {
            Handshake = handshake with { SupportedFeatures = [.. handshake.SupportedFeatures, RuntimeProtocolFeatures.StackLibraryV1] },
        };
        var session = StackLibrarySession.Bind(state, () => handler);
        using var review = session.Open();
        await review.ListStackLibraryAsync(default);
        Assert.Equal(2, handler.Requests.Count);
        state.SetConnection(new RuntimeConnectionInfo(returnToOriginal ? new Uri("http://127.0.0.1:5276/") : original.RuntimeUrl, "second-host"));
        if (returnToOriginal) state.SetConnection(original);

        await Assert.ThrowsAsync<InvalidOperationException>(() => review.PreviewStackImportAsync(
            new("upload", [], new Dictionary<string, string> { ["test"] = "private" }, new Dictionary<string, string>())));
        await Assert.ThrowsAsync<InvalidOperationException>(() => review.DiscardStackImportPlanAsync("plan"));
        using var confirmation = session.Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => confirmation.ShareStackAsync(
            handshake.RuntimeInstanceId, "notes", new string('c', 64), "private.sunderstack", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => confirmation.RemoveStackAsync(
            new(handshake.RuntimeInstanceId, "notes", Guid.NewGuid()), default));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task StackReviewRechecksHostAfterNegotiationBeforeSendingThePreview()
    {
        var original = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "first-host");
        var state = new RuntimeConnectionState(original.RuntimeUrl, _ => null);
        state.SetConnection(original);
        var handler = new RecordingHttpMessageHandler(_ => throw new InvalidDataException("Stale preview sent."))
        {
            OnHandshake = () => state.SetConnection(new RuntimeConnectionInfo(original.RuntimeUrl, "replacement")),
        };
        using var client = StackLibrarySession.Bind(state, () => handler).Open();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PreviewStackImportAsync(
            new("upload", [], new Dictionary<string, string> { ["test"] = "private" }, new Dictionary<string, string>())));
        Assert.Equal("/api/handshake", Assert.Single(handler.Requests).RequestUri?.AbsolutePath);
    }

    [Fact]
    public async Task GetSystemStatusAsync_UsesInjectedHttpClientAndRuntimeBaseUri()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new SystemStatusResponse("Runtime", "1.0.0", true, DateTimeOffset.UtcNow)),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "test-runtime-token");
        using var runtimeApiClient = new RuntimeApiClient(() => connection, handler);

        var status = await runtimeApiClient.GetSystemStatusAsync();

        Assert.NotNull(status);
        Assert.Equal("Runtime", status.Name);
        Assert.Equal("/api/handshake", handler.Requests[0].RequestUri?.AbsolutePath);
        var request = handler.Requests[1];
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("http://127.0.0.1:5275/api/v1/system"), request.RequestUri);
        Assert.Equal("Bearer", request.AuthorizationScheme);
        Assert.True(request.HasAuthorizationParameter);
    }

    [Fact]
    public async Task GetRuntimePackageSnapshotAsync_ReturnsGenerationFenceAndRuntimeIdentity()
    {
        var runtimeInstanceId = Guid.NewGuid();
        var snapshot = new RuntimePackageSnapshot(
            runtimeInstanceId,
            SessionGeneration: 4,
            EventSequence: 9,
            RuntimeBootstrapState.Ready,
            [],
            [],
            [],
            []);
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(snapshot),
        })
        {
            Handshake = CreateHandshake() with { RuntimeInstanceId = runtimeInstanceId },
        };
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "test-runtime-token");
        using var runtimeApiClient = new RuntimeApiClient(() => connection, handler);

        var received = await runtimeApiClient.GetRuntimePackageSnapshotAsync();

        Assert.Equal(runtimeInstanceId, received.RuntimeInstanceId);
        Assert.Equal(4, received.SessionGeneration);
        Assert.Equal("/api/v1/packages/snapshot", handler.Requests[1].RequestUri?.AbsolutePath);
    }

    [Fact]
    public async Task Request_WhenConnectionIsMissing_FailsBeforeSending()
    {
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var runtimeApiClient = new RuntimeApiClient(() => null, handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtimeApiClient.GetSystemStatusAsync());

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task VersionedRequest_UsesV1WhenTheServerStillSupportsIt(int minimum, bool compatible)
    {
        var handler = new RecordingHttpMessageHandler(request =>
        {
            Assert.True(compatible, "An incompatible server must be rejected before the operation.");
            Assert.Equal("/api/v1/system", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new SystemStatusResponse("Runtime", "9.0.0", true, DateTimeOffset.UtcNow)),
            };
        })
        {
            Handshake = CreateHandshake() with
            {
                ProtocolRevision = 2,
                MinimumSupportedRevision = minimum,
                MaximumSupportedRevision = 2,
            },
        };
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "test-runtime-token");
        using var runtimeApiClient = new RuntimeApiClient(() => connection, handler);

        if (compatible) Assert.Equal("9.0.0", (await runtimeApiClient.GetSystemStatusAsync())?.Version);
        else await Assert.ThrowsAsync<RuntimeProtocolException>(() => runtimeApiClient.GetSystemStatusAsync());
        Assert.Equal(compatible ? 2 : 1, handler.Requests.Count);
        Assert.Equal("/api/handshake", handler.Requests[0].RequestUri?.AbsolutePath);
    }

    [Fact]
    public async Task StreamRuntimeEventsAsync_ParsesSseAndSendsReconnectSequence()
    {
        var runtimeEvent = new RuntimeEventDescriptor(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            43,
            DateTimeOffset.UtcNow,
            RuntimeEventKind.SessionGenerationChanged,
            8,
            RuntimeOperationPhase.Idle,
            RuntimeBootstrapState.Ready,
            ["test.package"]);
        var content = $"id: 43\nevent: runtime\ndata: {JsonSerializer.Serialize(runtimeEvent, new JsonSerializerOptions(JsonSerializerDefaults.Web))}\n\n";
        var handler = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content),
        });
        var connection = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "test-runtime-token");
        using var runtimeApiClient = new RuntimeApiClient(() => connection, handler);

        var received = new List<RuntimeEventDescriptor>();
        await foreach (var streamedEvent in runtimeApiClient.StreamRuntimeEventsAsync(42))
        {
            received.Add(streamedEvent);
        }

        var receivedEvent = Assert.Single(received);
        Assert.Equal(43, receivedEvent.SequenceId);
        Assert.Equal(8, receivedEvent.SessionGeneration);
        Assert.Equal("/api/handshake", handler.Requests[0].RequestUri?.AbsolutePath);
        var request = handler.Requests[1];
        Assert.Equal("42", request.LastEventId);
        Assert.Equal("Bearer", request.AuthorizationScheme);
    }

    private sealed class RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

        public RuntimeHandshakeResponse Handshake { get; init; } = CreateHandshake();
        public Action? OnHandshake { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                !string.IsNullOrWhiteSpace(request.Headers.Authorization?.Parameter),
                request.Headers.TryGetValues("Last-Event-ID", out var values) ? values.SingleOrDefault() : null));
            if (request.RequestUri?.AbsolutePath != "/api/handshake") return Task.FromResult(send(request));
            OnHandshake?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Handshake) });
        }
    }

    private static RuntimeHandshakeResponse CreateHandshake()
        => new(
            RuntimeProtocol.Identity,
            RuntimeProtocol.CurrentRevision,
            RuntimeProtocol.MinimumSupportedRevision,
            RuntimeProtocol.MaximumSupportedRevision,
            Guid.NewGuid(),
            [RuntimeProtocolFeatures.VersionedApiV1, RuntimeProtocolFeatures.OfficialRuntimeDownloadsV1, RuntimeProtocolFeatures.AtomicPackageSnapshotV1],
            new RuntimeProductVersionDiagnostics("Sunder.Runtime.Host", "Development", "Development"));

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri? RequestUri,
        string? AuthorizationScheme,
        bool HasAuthorizationParameter,
        string? LastEventId);
}
