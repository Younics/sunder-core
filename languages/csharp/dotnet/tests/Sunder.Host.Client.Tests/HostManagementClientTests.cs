using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Host.Client.Tests;

public sealed class HostManagementClientTests
{
    [Fact]
    public async Task CompanionOwner_BindsLoopbackSessionInstanceAndCanonicalInvitation()
    {
        var host = new HostHandshakeResponse(HostProtocol.Identity, 1, 1, 1, Guid.NewGuid(), Guid.NewGuid(),
            [HostProtocolFeatures.CompanionManagementV1], new("Supervisor", "1", "1"));
        var local = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "local-owner");
        var selected = local;
        var origin = Environment.GetEnvironmentVariable("SUNDER_COMPANION_ORIGIN") ?? "https://companion.invalid";
        var initial = new HostCompanionStatus(host.HostId, host.SupervisorInstanceId, Guid.NewGuid(),
            new(new string('a', 64), new string('b', 32)), [], null, null) { RelayReady = true, RelayOrigin = origin };
        var link = $"{origin}/{initial.Identity!.Route}#pair-v1.{host.HostId:N}.{initial.Identity.Fingerprint}.{new string('c', 64)}";
        var issued = new HostCompanionReply(initial with
        {
            OwnerRevision = Guid.NewGuid(),
            InvitationExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
        }, link);
        var reply = issued;
        var command = new HostCompanionCommand(host.HostId, initial.OwnerRevision, HostCompanionActions.Invite);
        var calls = 0;
        var switchDuringRequest = false;
        using var client = new HostManagementClient(() => selected, new RecordingHandler(async request =>
        {
            calls++;
            Assert.Equal("Bearer local-owner", request.Headers.Authorization?.ToString());
            Assert.Equal($"http://127.0.0.1:5275/api/host/v1/companions/{host.SupervisorInstanceId:D}", request.RequestUri!.AbsoluteUri);
            if (switchDuringRequest) selected = local with { BearerToken = "replacement" };
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(initial) };
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(command, await request.Content!.ReadFromJsonAsync<HostCompanionCommand>());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply) };
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetCompanionStatusAsync(host with { SupportedFeatures = [] }));
        foreach (var url in new[] { "https://companion.invalid/", "http://localhost.example/", "http://127.0.0.1:5275/proxy/" })
        {
            selected = local with { RuntimeUrl = new Uri(url) };
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetCompanionStatusAsync(host));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(host, command));
        }
        selected = local;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(host,
            command with { Action = HostCompanionActions.LaunchBrowser }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(host,
            command with { Action = HostCompanionActions.EnableDirect, Direct = "100.64.1.2" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SubmitCompanionCommandAsync(host, command with { HostId = Guid.NewGuid() }));
        Assert.Equal(0, calls);
        var status = await client.GetCompanionStatusAsync(host);
        Assert.Equal(initial.OwnerRevision, status.OwnerRevision);
        Assert.True(status.RelayReady);
        var open = initial;
        initial = open with { Identity = null };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetCompanionStatusAsync(host));
        initial = open;
        Assert.Equal(link, (await client.SubmitCompanionCommandAsync(host, command)).InvitationLink);
        foreach (var changed in new[]
                 {
                     issued with { Status = issued.Status with { SupervisorInstanceId = Guid.NewGuid() } },
                     issued with { Status = issued.Status with { OwnerRevision = initial.OwnerRevision } },
                     issued with { Status = issued.Status with { RelayOrigin = null } },
                     issued with { Status = issued.Status with { RelayOrigin = origin.Insert("https://".Length, "other.") } },
                     issued with { InvitationLink = link.Insert("https://".Length, "other.") },
                     issued with { InvitationLink = link.Replace(host.HostId.ToString("N"), Guid.NewGuid().ToString("N")) },
                     issued with { InvitationLink = link.Replace(initial.Identity.Fingerprint, new string('d', 64)) },
                     issued with { InvitationLink = null },
                 })
        {
            Assert.NotEqual(issued, changed);
            reply = changed;
            await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        }
        switchDuringRequest = true;
        reply = issued;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        Assert.Equal(12, calls);
        host = host with { SupportedFeatures = [.. host.SupportedFeatures, HostProtocolFeatures.BrowserWorkspaceV1,
            HostProtocolFeatures.CompanionDirectV1] };
        switchDuringRequest = false;
        selected = local;
        command = command with { Action = HostCompanionActions.LaunchBrowser };
        var launch = $"{origin}/#local-v1.{host.HostId:N}.{host.SupervisorInstanceId:N}.{new string('a', 64)}.{new string('c', 64)}";
        reply = new(initial, null) { BrowserLink = launch };
        Assert.Equal(launch, (await client.SubmitCompanionCommandAsync(host, command)).BrowserLink);
        foreach (var invalid in new[] { launch.Replace(origin, "https://other.invalid"), launch + ".extra", link,
                     launch.Replace(host.SupervisorInstanceId.ToString("N"), Guid.NewGuid().ToString("N")) })
        {
            reply = reply with { BrowserLink = invalid };
            await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        }
        command = command with { Action = HostCompanionActions.LaunchDesktop };
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(host, command));
        host = host with { SupportedFeatures = [.. host.SupportedFeatures, HostProtocolFeatures.DesktopWorkspaceV1] };
        const string localOrigin = "http://127.0.0.1:49153";
        var desktop = launch.Replace(origin + "/#local-v1.", localOrigin + "/#desktop-v1.");
        reply = new(initial, null) { BrowserLink = desktop };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        reply = reply with { DesktopLaunchId = Guid.NewGuid() };
        Assert.Equal(desktop, (await client.SubmitCompanionCommandAsync(host, command)).BrowserLink);
        foreach (var invalid in new[] { launch, desktop.Replace("127.0.0.1", "localhost"), desktop.Replace(":49153", ":80"),
                     desktop.Replace("49153", "049153"), desktop.Replace("/#", "/path/../#"),
                     desktop.Replace("127.0.0.1", "127.0.0.1@other.invalid"), desktop.Replace("/#", "/?x#"),
                     desktop.Replace(host.SupervisorInstanceId.ToString("N"), Guid.NewGuid().ToString("N")) })
        {
            reply = reply with { BrowserLink = invalid };
            await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        }
        command = command with { Action = HostCompanionActions.EnableDirect, Direct = "100.64.1.2" };
        reply = new(initial with { OwnerRevision = Guid.NewGuid(), Direct = "100.64.1.3" }, null);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(host,
            command with { Direct = "127.0.0.1" }));
    }

    [Fact]
    public async Task DesktopAttachmentChecksLaunchAndLocalSelectionBeforeDispatchingWindows()
    {
        var host = new HostHandshakeResponse(HostProtocol.Identity, 1, 1, 1, Guid.NewGuid(), Guid.NewGuid(),
            [HostProtocolFeatures.CompanionManagementV1, HostProtocolFeatures.DesktopWorkspaceV1],
            new("Supervisor", "1", "1"));
        var launch = Guid.NewGuid();
        var local = new RuntimeConnectionInfo(new Uri("http://127.0.0.1:49153/"), "local-owner");
        var selected = local;
        var header = launch.ToByteArray(bigEndian: true);
        byte[] bytes = [];
        using var client = new HostManagementClient(() => selected, new RecordingHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/api/host/v1/companions/{host.SupervisorInstanceId:D}/desktop/{launch:D}", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer local-owner", request.Headers.Authorization?.ToString());
            Assert.Null(request.Content);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new("application/octet-stream");
            return Task.FromResult(response);
        }));
        var attachments = 0;
        var panels = new List<HostDesktopWindow>();
        Task Watch() => client.WatchDesktopAsync(host, launch, () => attachments++, panels.Add, CancellationToken.None);
        await Assert.ThrowsAsync<EndOfStreamException>(Watch);
        bytes = Guid.NewGuid().ToByteArray(bigEndian: true);
        await Assert.ThrowsAsync<InvalidDataException>(Watch);
        Assert.Equal(0, attachments);
        bytes = [.. header, 0, 1];
        await Assert.ThrowsAsync<InvalidDataException>(Watch);
        bytes = [.. header, 1, 2, 3];
        await Assert.ThrowsAsync<InvalidDataException>(() => client.WatchDesktopAsync(host, launch,
            () => selected = new(local.RuntimeUrl, "replacement"), panels.Add, CancellationToken.None));
        Assert.Empty(panels);
        selected = local;
        await Watch();
        Assert.Equal(2, attachments);
        Assert.Equal([HostDesktopWindow.Devices, HostDesktopWindow.RemoteAccess, HostDesktopWindow.Packages], panels);
    }

    [Fact]
    public async Task CompanionOwner_RequiresExactDeviceAndReviewedSettingsBeforeReportingSuccess()
    {
        var host = new HostHandshakeResponse(HostProtocol.Identity, 1, 1, 1, Guid.NewGuid(), Guid.NewGuid(),
            [HostProtocolFeatures.CompanionManagementV1, HostProtocolFeatures.CompanionWorkerSettingsV1],
            new("Supervisor", "1", "1"));
        var device = new HostCompanionDevice(Guid.NewGuid(), "Tablet", new('d', 64), DateTimeOffset.UtcNow);
        var grants = $"{new string('a', 64)} {new string('b', 64)}";
        var command = new HostCompanionCommand(host.HostId, Guid.NewGuid(), HostCompanionActions.SetWorkerSettings,
            DeviceId: device.DeviceId) { WorkerSettings = grants };
        var expected = command;
        var returned = device with { WorkerSettings = grants };
        var calls = 0;
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "local-owner"),
            new RecordingHandler(async request =>
            {
                calls++;
                Assert.Equal(expected, await request.Content!.ReadFromJsonAsync<HostCompanionCommand>());
                var status = new HostCompanionStatus(host.HostId, host.SupervisorInstanceId, Guid.NewGuid(),
                    new(new('a', 64), new('b', 32)), [returned], null, null);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostCompanionReply(status, null)) };
            }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(
            host with { SupportedFeatures = [HostProtocolFeatures.CompanionManagementV1] }, command));
        foreach (var invalid in new[]
                 {
                     command with { WorkerSettings = null }, command with { WorkerSettings = grants + " " },
                     command with { WorkerSettings = grants + " " + grants }, command with { DeviceId = null },
                     command with { ManagePackages = true }, command with { ManageStacks = true },
                     command with { Action = HostCompanionActions.Revoke },
                 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubmitCompanionCommandAsync(host, invalid));
        Assert.Equal(0, calls);
        var saved = await client.SubmitCompanionCommandAsync(host, command);
        Assert.Equal(returned, Assert.Single(saved.Status.Devices));
        returned = returned with { DeviceId = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        returned = device with { WorkerSettings = new('c', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitCompanionCommandAsync(host, command));
        expected = command with { ExpectedOwnerRevision = saved.Status.OwnerRevision, WorkerSettings = "" };
        returned = device;
        Assert.Null(Assert.Single((await client.SubmitCompanionCommandAsync(host, expected)).Status.Devices).WorkerSettings);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task PermissionChecksRequireACompatibleInstanceAndExactReply()
    {
        var host = new HostHandshakeResponse(HostProtocol.Identity, 1, 1, 1, Guid.NewGuid(), Guid.NewGuid(),
            [HostProtocolFeatures.RuntimeGatewayV1, HostProtocolFeatures.RuntimeLifecycleV1,
                HostProtocolFeatures.DurableOperationsV1, HostProtocolFeatures.RuntimeStartupDiagnosticsV1,
                HostProtocolFeatures.PermissionChecksV1], new("Supervisor", "1.2.7", "1.2.7"))
        { DeploymentIdentity = HostDeploymentIdentity.FromSha256(new string('b', 64)) };
        var expected = new HostPermissionCheck(host.SupervisorInstanceId, host.DeploymentIdentity, "Accessibility", true);
        var reply = expected;
        var count = 0;
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "client-token"),
            new RecordingHandler(request =>
            {
                Assert.Equal("Bearer client-token", request.Headers.Authorization?.ToString());
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal($"/api/host/v1/permissions/{host.SupervisorInstanceId:D}/Accessibility", request.RequestUri!.AbsolutePath);
                count++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply) });
            }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.CheckPermissionAsync(
            host with { SupportedFeatures = host.SupportedFeatures.SkipLast(1).ToArray() }, expected.Permission));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CheckPermissionAsync(host, "../status"));
        Assert.Equal(0, count);
        Assert.Equal(expected, await client.CheckPermissionAsync(host, expected.Permission));
        foreach (var changed in new[] { expected with { SupervisorInstanceId = Guid.NewGuid() },
            expected with { Permission = "InputMonitoring" }, expected with { DeploymentIdentity = null } })
        {
            reply = changed;
            await Assert.ThrowsAsync<InvalidDataException>(() => client.CheckPermissionAsync(host, expected.Permission));
        }
    }

    [Fact]
    public async Task ExpandedServerRange_PreservesV1RoutesAndRequiredFeatures()
    {
        var paths = new List<string>();
        var handshake = new HostHandshakeResponse(HostProtocol.Identity, 2, 1, 2,
            Guid.NewGuid(), Guid.NewGuid(), [HostProtocolFeatures.RuntimeGatewayV1],
            new HostProductVersionDiagnostics("Sunder.Host.Supervisor", "9.0.0", "9.0.0"));
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("https://host.example/"), "client-token"),
            new RecordingHandler(request =>
            {
                paths.Add(request.RequestUri!.AbsolutePath);
                Assert.Equal("Bearer client-token", request.Headers.Authorization?.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = request.RequestUri.AbsolutePath switch
                    {
                        "/api/host/handshake" => JsonContent.Create(handshake),
                        "/api/host/v1/status" => JsonContent.Create(CreateStatus()),
                        _ => throw new InvalidOperationException("The V1 client must not switch API routes."),
                    },
                });
            }));

        var received = await client.GetHandshakeAsync();
        Assert.Null(HostProtocolCompatibility.GetIncompatibility(received, HostProtocolFeatures.RuntimeGatewayV1));
        Assert.NotNull(HostProtocolCompatibility.GetManagedSupervisorIncompatibility(received));
        await client.GetStatusAsync();
        Assert.Equal(["/api/host/handshake", "/api/host/v1/status"], paths);
    }

    [Fact]
    public async Task Client_SubmitsAndPollsDurableLifecycleOperation()
    {
        var operationId = "11111111111111111111111111111111";
        var mutation = new HostLifecycleRequest(Guid.NewGuid(), 4);
        var accepted = CreateOperation(operationId, mutation, HostOperationState.Accepted);
        var succeeded = accepted with
        {
            State = HostOperationState.Succeeded,
            UpdatedAtUtc = accepted.UpdatedAtUtc.AddSeconds(1),
            Message = "Runtime worker is ready.",
        };
        var submission = new HostLifecycleSubmission(accepted);
        var requests = new List<(HttpMethod Method, string Uri, string? Authorization)>();
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("https://host.example:5275/"), "client-token"),
            new RecordingHandler(request =>
            {
                requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
                if (request.Method == HttpMethod.Post)
                {
                    var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = JsonContent.Create(submission),
                    };
                    response.Headers.Location = new Uri($"/api/host/v1/operations/{operationId}", UriKind.Relative);
                    return Task.FromResult(response);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(succeeded),
                });
            }));

        var response = await client.SubmitRestartRuntimeAsync(mutation);
        var completed = await client.WaitForOperationAsync(response.Operation);

        Assert.Equal(succeeded, completed);
        Assert.Equal(
            [
                (HttpMethod.Post, "https://host.example:5275/api/host/v1/runtime/restart", "Bearer client-token"),
                (HttpMethod.Get, $"https://host.example:5275/api/host/v1/operations/{operationId}", "Bearer client-token"),
            ],
            requests);
    }

    [Fact]
    public async Task Client_RejectsLifecycleSubmissionWithoutMatchingLocation()
    {
        var request = new HostLifecycleRequest(Guid.NewGuid(), 4);
        var operation = CreateOperation(
            "11111111111111111111111111111111",
            request,
            HostOperationState.Accepted) with
        { Kind = HostOperationKinds.RuntimeStart };
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("https://host.example:5275/"), "client-token"),
            new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = JsonContent.Create(new HostLifecycleSubmission(operation)),
            })));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.SubmitStartRuntimeAsync(request));
    }

    [Fact]
    public async Task Client_ShutsDownHostWithBearerAuthentication()
    {
        HttpRequestMessage? recorded = null;
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "client-token"),
            new RecordingHandler(request =>
            {
                recorded = request;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }));

        await client.ShutdownHostAsync();

        Assert.Equal(HttpMethod.Post, recorded!.Method);
        Assert.Equal("http://127.0.0.1:5275/api/host/v1/shutdown", recorded.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer client-token", recorded.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Client_RequestsBoundedShutdownForUninstall()
    {
        HttpRequestMessage? recorded = null;
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("http://127.0.0.1:5275/"), "client-token"),
            new RecordingHandler(request =>
            {
                recorded = request;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }));

        await client.ShutdownHostForUninstallAsync();

        Assert.Equal(HttpMethod.Post, recorded!.Method);
        Assert.Equal(
            "http://127.0.0.1:5275/api/host/v1/shutdown?mode=uninstall",
            recorded.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer client-token", recorded.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Client_StopsChunkedJsonAtLimitPlusOneAndDisposesResponseStream()
    {
        const int maximumBytes = 1024 * 1024;
        var body = new TrackingReadStream(new byte[maximumBytes + 128]);
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("https://host.example:5275/"), "client-token"),
            new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            })));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetStatusAsync());

        Assert.Contains("byte limit", exception.Message, StringComparison.Ordinal);
        Assert.Equal(maximumBytes + 1, body.BytesRead);
        Assert.True(body.IsDisposed);
    }

    [Fact]
    public async Task Client_AcceptsJsonAtExactResponseLimit()
    {
        const int maximumBytes = 1024 * 1024;
        var expected = CreateStatus();
        var json = JsonSerializer.SerializeToUtf8Bytes(expected);
        var payload = Enumerable.Repeat((byte)' ', maximumBytes).ToArray();
        json.CopyTo(payload, 0);
        var body = new TrackingReadStream(payload);
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("https://host.example:5275/"), "client-token"),
            new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(body),
            })));

        var actual = await client.GetStatusAsync();

        Assert.Equal(expected, actual);
        Assert.Equal(maximumBytes, body.BytesRead);
        Assert.True(body.IsDisposed);
    }

    [Fact]
    public async Task Client_RejectsResponseFromChangedOrigin()
    {
        using var client = new HostManagementClient(
            () => new RuntimeConnectionInfo(new Uri("https://host.example:5275/"), "client-token"),
            new RecordingHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.example/api/host/v1/status"),
                Content = JsonContent.Create(CreateStatus()),
            })));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetStatusAsync());

        Assert.Contains("untrusted origin", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compatibility_RequiresHostIdentityRangeAndRequestedFeatures()
    {
        var compatible = new HostHandshakeResponse(
            HostProtocol.Identity,
            HostProtocol.CurrentRevision,
            HostProtocol.MinimumSupportedRevision,
            HostProtocol.MaximumSupportedRevision,
            Guid.NewGuid(),
            Guid.NewGuid(),
            [HostProtocolFeatures.RuntimeGatewayV1],
            new HostProductVersionDiagnostics("Sunder.Host.Supervisor", "1.0.0", "1.0.0"));

        Assert.Null(HostProtocolCompatibility.GetIncompatibility(compatible));
        Assert.Null(HostProtocolCompatibility.GetIncompatibility(
            compatible,
            HostProtocolFeatures.RuntimeGatewayV1));
        Assert.NotNull(HostProtocolCompatibility.GetIncompatibility(
            compatible,
            HostProtocolFeatures.RuntimeLifecycleV1));
        Assert.NotNull(HostProtocolCompatibility.GetIncompatibility(compatible with { HostId = Guid.Empty }));
    }

    private static HostRuntimeStatus CreateStatus()
        => new(
            HostRuntimeDesiredState.Running,
            HostRuntimeState.Ready,
            4,
            Guid.NewGuid(),
            null,
            null,
            null);

    private static HostOperationDescriptor CreateOperation(
        string operationId,
        HostLifecycleRequest request,
        HostOperationState state)
        => new(
            operationId,
            request.MutationId,
            HostOperationKinds.RuntimeRestart,
            request.ExpectedDeploymentGeneration,
            state,
            DateTimeOffset.Parse("2026-07-20T12:00:00Z"),
            DateTimeOffset.Parse("2026-07-20T12:00:00Z"),
            null,
            null);

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => sendAsync(request);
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
