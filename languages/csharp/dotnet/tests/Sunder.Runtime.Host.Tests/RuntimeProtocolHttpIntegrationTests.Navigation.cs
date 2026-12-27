using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Core.TestSupport;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Endpoints;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RuntimeProtocolHttpIntegrationTests
{
    [Fact]
    public async Task ShellNavigation_TwoClientsCanResumeAfterAnUpdateBetweenSnapshotAndSubscription()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-navigation");
        await using var server = await NavigationServer(temporary.RootPath);
        var connection = new RuntimeConnectionInfo(server.BaseUri, RuntimeHttpServer.Token);
        using var desktop = new RuntimeManagementClient(() => connection, new HttpClientHandler());
        using var phone = new RuntimeManagementClient(() => connection, new HttpClientHandler());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var start = await desktop.GetShellNavigationAsync(token);
        Assert.Equal(0, start.Revision);
        Assert.Null(start.LastMutationId);
        var chat = new RuntimeShellView("example.agent", "chat");
        var selection = new RuntimeShellNavigation(LeftTop: new("example.agent", "workspaces"),
            Middle: chat, PrimaryViewId: chat.ViewId);
        var request = new RuntimeShellNavigationUpdate(start.RuntimeInstanceId, start.Revision, Guid.NewGuid(), selection);
        // Other users of the shared event stream can advance the cursor without
        // changing the navigation revision or invalidating this update.
        server.Services.GetRequiredService<RuntimeEventStreamService>().PublishExecutionRuntimesChanged();
        var first = await phone.UpdateShellNavigationAsync(request, token);
        Assert.Equal(1, first.AcceptedRevision);
        Assert.Equal(request.MutationId, first.Current.LastMutationId);

        await using (var stream = desktop.StreamRuntimeEventsAsync(start.SequenceId, token).GetAsyncEnumerator(token))
        {
            do { Assert.True(await stream.MoveNextAsync()); }
            while (stream.Current.Kind != RuntimeEventKind.ShellNavigationChanged);
            Assert.Equal(start.RuntimeInstanceId, stream.Current.RuntimeInstanceId);
            Assert.InRange(stream.Current.SequenceId, start.SequenceId + 1, first.Current.SequenceId);
        }
        var shared = await desktop.GetShellNavigationAsync(token);
        AssertSelection(first.Current, shared);
        Assert.Equal(selection, shared.Navigation);
        var stale = await Assert.ThrowsAsync<RuntimeClientException>(() => desktop.UpdateShellNavigationAsync(
            request with { MutationId = Guid.NewGuid(), Navigation = new() }, token));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        AssertSelection(shared, stale.Details?.Deserialize<RuntimeShellNavigationSnapshot>(JsonSerializerOptions.Web));
        var closed = selection with { Middle = null, ClosedMiddle = chat, PrimaryViewId = "workspaces" };
        var second = await desktop.UpdateShellNavigationAsync(
            new(shared.RuntimeInstanceId, shared.Revision, Guid.NewGuid(), closed), token);
        var retry = await phone.UpdateShellNavigationAsync(request, token);
        Assert.Equal(first.AcceptedRevision, retry.AcceptedRevision);
        AssertSelection(second.Current, retry.Current);
        Assert.Equal(closed, retry.Current.Navigation);
        var reused = request with { ExpectedRevision = second.AcceptedRevision, Navigation = new() };
        var error = await Assert.ThrowsAsync<RuntimeClientException>(() => phone.UpdateShellNavigationAsync(reused, token));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        AssertSelection(second.Current, error.Details?.Deserialize<RuntimeShellNavigationSnapshot>(JsonSerializerOptions.Web));
        Assert.DoesNotContain((await desktop.GetRuntimeEventSnapshotAsync(second.Current.SequenceId, token)).Events,
            item => item.Kind == RuntimeEventKind.ShellNavigationChanged);
    }

    [Fact]
    public async Task ShellNavigation_ConcurrentWritersHaveOneWinnerAndOldRuntimeCannotModifyRestoredState()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-navigation-race");
        var paths = new RuntimePackagePaths(temporary.RootPath);
        var events = new RuntimeEventStreamService();
        var update = new RuntimeShellNavigationUpdate(events.RuntimeInstanceId, 0, Guid.NewGuid(),
            new(Middle: new("example.agent", "chat")));
        RuntimeShellNavigationSnapshot after;
        using (var store = new ShellNavigationStore(paths, events))
        {
            var other = update with { MutationId = Guid.NewGuid(), Navigation = new(RightTop: new("example.tools", "files")) };
            var writes = new[] { store.UpdateAsync(update, default), store.UpdateAsync(other, default) };
            await Assert.ThrowsAnyAsync<RuntimeConflictException>(() => Task.WhenAll(writes));
            after = (await Assert.Single(writes, task => task.IsCompletedSuccessfully)).Current;
            Assert.Equal(1, after.Revision);
            Assert.Single(events.GetSnapshot().Events);
        }
        using var replacement = new ShellNavigationStore(paths, new RuntimeEventStreamService());
        var restored = await replacement.GetAsync(default);
        Assert.NotEqual(after.RuntimeInstanceId, restored.RuntimeInstanceId);
        Assert.Equal(0, restored.SequenceId);
        Assert.Equal(after.Revision, restored.Revision);
        Assert.Equal(after.Navigation, restored.Navigation);
        Assert.Equal(after.LastMutationId, restored.LastMutationId);
        await Assert.ThrowsAsync<RuntimeStaleGenerationException>(() => replacement.UpdateAsync(
            update with { ExpectedRevision = restored.Revision, MutationId = Guid.NewGuid() }, default));
        Assert.Equal(restored, await replacement.GetAsync(default));
    }

    [Fact]
    public async Task ShellNavigation_RejectsAnonymousInvalidAndDeviceSpecificWritesBeforeCommit()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-navigation-request");
        await using var server = await NavigationServer(temporary.RootPath);
        using var client = new HttpClient { BaseAddress = server.BaseUri };
        const string path = "api/v1/shell/navigation";
        using var denied = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var deniedWrite = await client.PostAsJsonAsync(path, new { });
        Assert.Equal(HttpStatusCode.Unauthorized, deniedWrite.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RuntimeHttpServer.Token);
        var snapshot = await client.GetFromJsonAsync<RuntimeShellNavigationSnapshot>(path);
        Assert.NotNull(snapshot);
        var runtimeInstanceId = snapshot.RuntimeInstanceId;
        var mutationId = Guid.NewGuid();
        var chat = new RuntimeShellView("example.agent", "chat");
        foreach (var body in new object[]
        {
            new { runtimeInstanceId, mutationId, navigation = new { } },
            new { runtimeInstanceId, mutationId, expectedRevision = "0", navigation = new { } },
            new { runtimeInstanceId, mutationId, expectedRevision = 0, navigation = new { preferredRuntimeUrl = "http://localhost" } },
            new { runtimeInstanceId, mutationId, expectedRevision = 0, navigation = new { leftPanelWidth = 320 } },
            new { runtimeInstanceId, mutationId, expectedRevision = 0, navigation = new { middle = chat, closedMiddle = chat } },
            new { runtimeInstanceId, mutationId, expectedRevision = 0, navigation = new { middle = chat, leftTop = chat with { ViewId = "CHAT" } } },
            new { runtimeInstanceId, mutationId, expectedRevision = 0, navigation = new { middle = chat, primaryViewId = "other" } },
            new { runtimeInstanceId, mutationId, expectedRevision = 0, navigation = new { middle = chat with { PackageId = "" } } },
        })
        {
            using var invalid = await client.PostAsJsonAsync(path, body);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var duplicateBody = new StringContent(
            $$$"""{"runtimeInstanceId":"{{{runtimeInstanceId}}}","mutationId":"{{{mutationId}}}","expectedRevision":1,"expectedRevision":0,"navigation":{}}""",
            System.Text.Encoding.UTF8, "application/json");
        using var duplicate = await client.PostAsync(path, duplicateBody);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        using var oversized = await client.PostAsJsonAsync(path, new
        {
            runtimeInstanceId, mutationId, expectedRevision = 0,
            navigation = new { middle = chat with { ViewId = new string('x', 33 * 1024) } }
        });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        AssertSelection(snapshot, await client.GetFromJsonAsync<RuntimeShellNavigationSnapshot>(path));
        Assert.False(File.Exists(temporary.GetPath(RuntimeStateDescriptor.ShellNavigationFile)));
    }

    [Fact]
    public async Task ShellNavigation_CancellationAndCorruptStateNeverReplaceTheSelectionOrPublish()
    {
        using var temporary = TemporaryDirectoryScope.Create("sunder-navigation-recovery");
        var paths = new RuntimePackagePaths(temporary.RootPath);
        var events = new RuntimeEventStreamService();
        using var store = new ShellNavigationStore(paths, events);
        var request = new RuntimeShellNavigationUpdate(events.RuntimeInstanceId, 0, Guid.NewGuid(), new());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.UpdateAsync(request, new CancellationToken(true)));
        Directory.CreateDirectory(paths.CatalogRootPath);
        var path = temporary.GetPath(RuntimeStateDescriptor.ShellNavigationFile);
        File.WriteAllText(path, "{");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.UpdateAsync(request, default));
        Assert.Equal("{", File.ReadAllText(path));
        Assert.Empty(events.GetSnapshot().Events);
    }

    private static void AssertSelection(RuntimeShellNavigationSnapshot expected, RuntimeShellNavigationSnapshot? actual)
    {
        Assert.NotNull(actual);
        Assert.True(actual.SequenceId >= expected.SequenceId);
        Assert.Equal(expected with { SequenceId = actual.SequenceId }, actual);
    }

    private static Task<RuntimeHttpServer> NavigationServer(string root)
        => RuntimeHttpServer.StartAsync(
            app => app.MapGroup("/api/v1").MapShellNavigationEndpoints().MapRuntimeStreamEndpoints(),
            services => services.AddRuntimeHostServices(new RuntimePackagePaths(root), new RuntimeBearerTokenValidator(RuntimeHttpServer.Token)));
}
