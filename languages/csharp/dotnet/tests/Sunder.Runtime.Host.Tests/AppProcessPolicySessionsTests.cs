using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Companions;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.Host.Endpoints;
using Sunder.Runtime.LocalState;
using Xunit;
using static Sunder.Runtime.Host.TestSupport.ActivePolicyTestContext;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class AppProcessPolicySessionsTests
{
    [Fact]
    public void AppIdentityAcceptsOnlyOneAssemblyInTheLaunchersOwnBundle()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var contents = root.CreateSubdirectory("Renamed Sunder.app/Contents");
            var launcher = Path.Combine(contents.CreateSubdirectory("MacOS").FullName, "Sunder.App");
            var adjacent = launcher + ".dll";
            var managed = Path.Combine(contents.CreateSubdirectory("Resources").FullName, "Sunder.App.dll");
            File.WriteAllText(adjacent, "legacy");
            Assert.Equal(adjacent, AppPolicyProcessController.ResolveAppAssembly(launcher, macOS: true));
            File.WriteAllText(managed, "bundled");
            Assert.Throws<InvalidDataException>(() => AppPolicyProcessController.ResolveAppAssembly(launcher, macOS: true));
            Assert.Equal(adjacent, AppPolicyProcessController.ResolveAppAssembly(launcher, macOS: false));
            File.Delete(adjacent);
            Assert.Equal(managed, AppPolicyProcessController.ResolveAppAssembly(launcher, macOS: true));
            var flat = Path.Combine(contents.CreateSubdirectory("bin").FullName, "Sunder.App");
            Assert.Equal(flat + ".dll", AppPolicyProcessController.ResolveAppAssembly(flat, macOS: true));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task RegistryInstalledAppBindsItsLocalPermitToTheNormalizedSourceOrigin()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        // Registry install provenance stores the normalized base URI, including
        // its root slash. The policy record and cache key store an HTTPS origin.
        fixture.Snapshots.Source = fixture.Snapshots.Source! with { RegistryPolicyOrigin = new Uri(Origin).AbsoluteUri };
        var session = await fixture.OpenAsync();
        var permit = await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        Assert.True(permit.Allowed);
        Assert.Null(permit.Lease);
        Assert.Equal(permit.Package, Assert.Single(fixture.Sessions.GetLoadedPackages()));
        fixture.Sessions.RequireLoaded(fixture.Peer, fixture.Snapshots.Source);
        fixture.Sessions.RequireLoaded(fixture.Peer, fixture.Snapshots.Source with { RegistryPolicyOrigin = Origin + ":443/" });
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireLoaded(fixture.Peer,
            fixture.Snapshots.Source with { RegistryPolicyOrigin = "https://another.example/" }));
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireLoaded(fixture.Peer,
            fixture.Snapshots.Source with { RegistryPolicyOrigin = Origin + ":8443/" }));
        using var reopened = fixture.CreateSessions(new RuntimeProtocolDescriptor());
        await reopened.InitializeAsync(default);
        Assert.Equal(permit.Package, Assert.Single(reopened.GetLoadedPackages()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpublishedAppDoesNotRequireARegistryLease(bool local)
    {
        using var fixture = new Fixture();
        if (!local) await fixture.Policy.RefreshAsync(packages: [], platforms: [Platform]);
        var source = fixture.Snapshots.Source!;
        var manifest = new Sunder.Package.Format.SunderPackageManifest
        {
            Id = source.PackageId, Version = source.Manifest!.Version,
            PackageArtifactImports = [new() { AuthorityConstraints = [new() { AuthorityKind = "platform", AuthorityId = Platform.AuthorityId,
                SelectedAuthorityRelease = Platform.ReleaseVersion, SelectedAuthorityContentIdentity = Platform.CatalogSha256 }] }],
        };
        fixture.Snapshots.Source = source with { Kind = PackageSourceKind.Dev, Manifest = manifest,
            DevelopmentImports = new(1, local ? "local" : "registry", source.PackageId, manifest.Version!, Hash("manifest"), local ? null : Origin, [], []) };
        var session = await fixture.OpenAsync();
        var permit = await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        Assert.True(permit.Development);
        Assert.Null(permit.Lease);
        Assert.Equal(permit.Package, Assert.Single(fixture.Sessions.GetLoadedPackages()));
        fixture.Snapshots.Source = null;
        fixture.Policy.Clock.Advance(TimeSpan.FromHours(24));
        Assert.False((await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default)).ShutdownRequired);
        fixture.Policy.Clock.Advance(TimeSpan.FromSeconds(5)); await fixture.Sessions.EnforceAsync(default); Assert.Equal(0, fixture.Process.Terminations);
    }

    [Theory]
    [Trait("Capability", "Process")]
    [InlineData("alive")]
    [InlineData("unproven")]
    [InlineData("exited")]
    public async Task PermitIsRecordedDurablyBeforeReturningAndSurvivesHostRestart(string processState)
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        var permit = await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        Assert.True(permit.Allowed);
        var status = await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default);
        Assert.Single(status.LoadedPackages);
        var directory = Path.Combine(fixture.Policy.Paths.RootPath, RuntimeStateDescriptor.AppPolicySessionsDirectory);
        var path = Assert.Single(Directory.EnumerateFiles(directory, "*.json"));
        fixture.Process.State = processState switch
        {
            "alive" => AppPolicyProcessState.Alive,
            "unproven" => AppPolicyProcessState.Unproven,
            _ => AppPolicyProcessState.ExitProven,
        };
        var protocol = new RuntimeProtocolDescriptor();
        using var restarted = fixture.CreateSessions(protocol);
        await restarted.InitializeAsync(default);
        if (processState == "exited")
        {
            Assert.Empty(restarted.GetLoadedPackages());
            Assert.Empty(Directory.EnumerateFiles(directory));
            fixture.Process.State = AppPolicyProcessState.Alive;
            var replacement = await restarted.OpenAsync(new(fixture.Identity with { RuntimeInstanceId = protocol.RuntimeInstanceId }), fixture.Peer, default);
            Assert.NotEqual(session.SessionId, replacement.SessionId);
            Assert.Equal(0, fixture.Process.Terminations);
            return;
        }
        using var persisted = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        Assert.Equal(RuntimeAppPolicySessionStates.Closed, persisted.RootElement.GetProperty("state").GetString());
        Assert.Single(restarted.GetLoadedPackages());
        Assert.False((await restarted.GetStatusAsync(session.SessionId, fixture.Peer, default)).ShutdownRequired);
        fixture.Policy.Clock.Advance(TimeSpan.FromSeconds(60));
        await restarted.EnforceAsync(default);
        Assert.Equal(0, fixture.Process.Terminations);
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => restarted.HeartbeatAsync(fixture.Session(session), fixture.Peer, default));
        Assert.Throws<PackagePolicyDeniedException>(() => restarted.RequireLoaded(fixture.Peer, fixture.Snapshots.Source!));
        var reopen = new RuntimeAppPolicySessionOpenRequest(fixture.Identity with { RuntimeInstanceId = protocol.RuntimeInstanceId })
            { ReconnectRecordId = session.SessionId, PreviousSessionId = session.SessionId };
        if (processState == "unproven")
        {
            await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => restarted.OpenAsync(reopen, fixture.Peer, default));
            fixture.Process.State = AppPolicyProcessState.Alive;
        }
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => restarted.OpenAsync(reopen with { ReconnectRecordId = null }, fixture.Peer, default));
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => restarted.OpenAsync(reopen with { PreviousSessionId = Guid.NewGuid().ToString("N") }, fixture.Peer, default));
        var admitted = await restarted.OpenAsync(reopen, fixture.Peer, default);
        Assert.NotEqual(session.SessionId, admitted.SessionId);
        Assert.Equal(admitted, await restarted.OpenAsync(reopen, fixture.Peer, default)); // Lost open reply.
        Assert.Throws<PackagePolicyDeniedException>(() => restarted.RequireLoaded(fixture.Peer, fixture.Snapshots.Source!));
        Assert.True((await restarted.PermitAsync(fixture.Request(admitted), fixture.Peer, default)).Allowed);
        restarted.RequireLoaded(fixture.Peer, fixture.Snapshots.Source!);
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory, "*.json")));
    }

    [Theory]
    [InlineData("pid")]
    [InlineData("generation")]
    [InlineData("runtime")]
    [InlineData("snapshot")]
    [InlineData("content")]
    public async Task ForgedPermitAuthorityIsRejectedBeforeRecording(string mismatch)
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        var request = fixture.Request(session);
        var peer = fixture.Peer;
        switch (mismatch)
        {
            case "pid": peer = peer with { ProcessId = 999 }; break;
            case "generation": request = request with { Session = request.Session with { AppGenerationId = Guid.NewGuid() } }; break;
            case "runtime": request = request with { Session = request.Session with { RuntimeInstanceId = Guid.NewGuid() } }; break;
            case "snapshot": request = request with { SnapshotId = new('f', 32) }; break;
            case "content": request = request with { Package = request.Package with { PackageContentIdentity = Hash("other") } }; break;
        }
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.PermitAsync(request, peer, default));
        Assert.Empty((await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default)).LoadedPackages);
    }

    [Fact]
    public async Task OpenBindsTheClaimedPidToTheKernelPeer()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.OpenAsync(new(fixture.Identity with { ProcessId = 456 }), fixture.Peer, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DistributionDenialOrExpiryLeavesLocalProcessAndPermitsLive(bool expired)
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        if (expired) fixture.Policy.Clock.Advance(TimeSpan.FromHours(24));
        else
        {
            fixture.Policy.Response = request => Allowed(request, 2) with
            { Packages = [new(ActivePolicyTestContext.Package, "SecurityBlocked", "Listed", "Denied", PackagePolicyErrorCodes.SecurityBlocked, "Blocked", [])] };
            await fixture.Policy.RefreshAsync();
        }
        await fixture.Sessions.EnforceAsync(default);
        var status = await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default);
        Assert.False(status.ShutdownRequired);
        Assert.True((await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default)).Allowed);
        Assert.Equal(0, fixture.Process.Terminations);
    }

    [Fact]
    public async Task OwnerYankDoesNotTerminateAnExistingAllowedBinding()
    {
        using var fixture = new Fixture();
        fixture.Policy.Response = request => Allowed(request) with { Packages = [new(ActivePolicyTestContext.Package, "Active", "Yanked", "Allowed", null, null, [])] };
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        await fixture.Sessions.EnforceAsync(default);
        Assert.False((await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default)).ShutdownRequired);
    }

    [Fact]
    public async Task WithdrawalOfOnePackageDoesNotInterruptAnUnrelatedLocalLoad()
    {
        using var fixture = new Fixture();
        var second = new RegistryPackageVersionIdentity("example.second", "1.0.0", Hash("second"));
        await fixture.Policy.RefreshAsync(packages: [ActivePolicyTestContext.Package, second]);
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        var loadedSource = fixture.Snapshots.Source!;
        fixture.Snapshots.Source = loadedSource with { PackageId = second.PackageId, ContentIdentity = second.PackageContentIdentity,
            Manifest = new() { Id = second.PackageId, Version = second.Version } };
        fixture.Policy.Response = request => Allowed(request, 2) with
        {
            Packages = request.Packages.Select(package => package == ActivePolicyTestContext.Package
                ? new RegistryPackagePolicyDecision(package, "SecurityBlocked", "Listed", "Denied", PackagePolicyErrorCodes.SecurityBlocked, "Blocked", [])
                : new(package, "Active", "Listed", "Allowed", null, null, [])).ToArray(),
        };
        await fixture.Policy.RefreshAsync(packages: [ActivePolicyTestContext.Package, second]);

        fixture.Sessions.RequireLoaded(fixture.Peer, loadedSource);
        var next = fixture.Request(session) with { Package = new(second.PackageId, second.Version, second.PackageContentIdentity) };
        Assert.True((await fixture.Sessions.PermitAsync(next, fixture.Peer, default)).Allowed);
        var status = await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default);
        Assert.False(status.ShutdownRequired);
        Assert.Equal(2, status.LoadedPackages.Count);
        Assert.Equal(0, fixture.Process.Terminations);
    }

    [Fact]
    public async Task HeartbeatKeepsLocalProcessProofAfterThreeMonthsOffline()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        fixture.Policy.Clock.Advance(TimeSpan.FromDays(91));
        Assert.False((await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default)).ShutdownRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameContentCannotReuseAPermitFromAnotherDevelopmentOrOriginContext(bool firstDevelopment)
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        fixture.Snapshots.Source = fixture.Snapshots.Source! with { Kind = firstDevelopment ? PackageSourceKind.Dev : PackageSourceKind.Installed };
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        fixture.Snapshots.Source = fixture.Snapshots.Source with { Kind = firstDevelopment ? PackageSourceKind.Installed : PackageSourceKind.Dev };
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default));
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireLoaded(fixture.Peer, fixture.Snapshots.Source));
    }

    [Fact]
    public async Task LoadedProcessIdentitySurvivesSnapshotRemovalWithoutAnExecutionPolicyService()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        fixture.Snapshots.Source = null;
        var services = new ServiceCollection();
        services.AddRuntimeHostServices(fixture.Policy.Paths, new RuntimeBearerTokenValidator("test-token"));
        services.AddSingleton(fixture.Sessions);
        await using var provider = services.BuildServiceProvider();
        Assert.Empty(await provider.GetRequiredService<InstalledPackageStore>().ListAsync());
        Assert.False((await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default)).ShutdownRequired);
        using var recovered = fixture.CreateSessions(new RuntimeProtocolDescriptor());
        await recovered.InitializeAsync(default);
        Assert.Equal(RuntimeAppPolicySessionStates.Closed, (await recovered.GetStatusAsync(session.SessionId, fixture.Peer, default)).State);
        Assert.Single(recovered.GetLoadedPackages());
    }

    [Fact]
    public async Task UnprovenExitNeverCompletesBlockAndRetriesAfterVerificationWindow()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(session), fixture.Peer, default);
        await fixture.Sessions.ShutdownAsync(fixture.Session(session), fixture.Peer, default);
        Assert.DoesNotContain(fixture.Logs.Entries, entry => entry.Level >= LogLevel.Warning);
        fixture.Policy.Clock.Advance(TimeSpan.FromSeconds(5));
        await fixture.Sessions.EnforceAsync(default);
        fixture.Policy.Clock.Advance(TimeSpan.FromSeconds(14));
        await fixture.Sessions.EnforceAsync(default);
        Assert.Equal(1, fixture.Process.Terminations);
        fixture.Policy.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Sessions.EnforceAsync(default);
        Assert.Equal(2, fixture.Process.Terminations);
        var forced = Assert.Single(fixture.Logs.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Equal(session.SessionId, forced.Properties["PolicySessionId"]);
        Assert.Equal(fixture.Peer.ProcessId, forced.Properties["ProcessId"]);
        Assert.True((await fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default)).ShutdownRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmissionObservesThePreviousAppExitBeforeTheNextEnforcementTick(bool openingSession)
    {
        using var fixture = new Fixture();
        var previous = await fixture.OpenAsync();
        await fixture.Sessions.PermitAsync(fixture.Request(previous), fixture.Peer, default);
        var peer = new AppPolicyPeer(456, null);
        var open = new RuntimeAppPolicySessionOpenRequest(fixture.Identity with { ProcessId = peer.ProcessId, AppGenerationId = Guid.NewGuid() });
        var existing = openingSession ? null : await fixture.Sessions.OpenAsync(open, peer, default);
        await fixture.Sessions.ShutdownAsync(fixture.Session(previous), fixture.Peer, default);

        async Task AdmitAsync()
        {
            if (existing is null)
                Assert.Equal(RuntimeAppPolicySessionStates.Active, (await fixture.Sessions.OpenAsync(open, peer, default)).State);
            else
                Assert.True((await fixture.Sessions.PermitAsync(fixture.Request(existing), peer, default)).Allowed);
        }

        foreach (var state in new[] { AppPolicyProcessState.Alive, AppPolicyProcessState.Unproven })
        {
            fixture.Process.State = state;
            var denied = await Assert.ThrowsAsync<PackagePolicyDeniedException>(AdmitAsync);
            Assert.Equal(PackagePolicyErrorCodes.AppProcessTerminationRequired, denied.Code);
            Assert.Single(fixture.Sessions.GetLoadedPackages());
        }

        fixture.Process.State = AppPolicyProcessState.ExitProven;
        await AdmitAsync();
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.GetStatusAsync(previous.SessionId, fixture.Peer, default));
        var oldRecord = Path.Combine(fixture.Policy.Paths.RootPath, RuntimeStateDescriptor.AppPolicySessionsDirectory, previous.SessionId + ".json");
        Assert.False(File.Exists(oldRecord));
        Assert.Equal(0, fixture.Process.Terminations);
    }

    [Fact]
    public void TcpConnectionCannotClaimLocalProcessAuthority()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[CompanionPackageRules.DesktopHeader] = "1";
        Assert.Throws<PackagePolicyDeniedException>(() => AppPolicyPeerIdentity.Read(context));
        Assert.False(new CompanionServicePeer(Environment.ProcessId).IsDesktop(context));
    }

    [UnixFact]
    public async Task KestrelPreservesKernelPeerIdentityThroughLocalHttp()
    {
        var address = "/tmp/sap-http-" + Guid.NewGuid().ToString("N");
        using var fixture = new Fixture(new(Environment.ProcessId, OperatingSystem.IsMacOS() ? RuntimeProcessIdentity.CurrentAuditToken() : null));
        await fixture.Policy.RefreshAsync();
        var session = await fixture.OpenAsync();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(fixture.Sessions);
        builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(address));
        await using var app = builder.Build();
        app.MapGet("/peer", (HttpContext context) => AppPolicyPeerIdentity.Read(context).ProcessId);
        app.MapGroup("/api/v1").MapAppPolicyEndpoints();
        await app.StartAsync();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(address), token); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                },
            };
            using var client = new HttpClient(handler);
            Assert.Equal(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), await client.GetStringAsync("http://localhost/peer"));
            using var statusResponse = await client.GetAsync($"http://localhost/api/v1/app-policy-sessions/{session.SessionId}");
            Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
            Assert.True(statusResponse.Headers.CacheControl?.NoStore);
            var status = await statusResponse.Content.ReadFromJsonAsync<RuntimeAppPolicySessionStatus>();
            Assert.Equal(RuntimeAppPolicySessionStates.Active, status!.State);
            var forgedExit = JsonSerializer.SerializeToNode(fixture.Session(session))!.AsObject();
            forgedExit["state"] = RuntimeAppPolicySessionStates.ExitProven;
            using var rejected = await client.PostAsJsonAsync($"http://localhost/api/v1/app-policy-sessions/{session.SessionId}/shutdown", forgedExit);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.False((await fixture.Sessions.GetStatusAsync(session.SessionId, fixture.Peer, default)).ShutdownRequired);
            await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.GetStatusAsync(session.SessionId, new(999, null), default));
        }
        finally { await app.StopAsync(); File.Delete(address); }
    }

    [Fact]
    public async Task NativePeerIdentityAndStableTerminationTargetAnActualChildProcess()
    {
        using var scope = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-app-peer");
        var address = OperatingSystem.IsWindows() ? "sunder-app-peer-" + Guid.NewGuid().ToString("N") : "/tmp/sap-" + Guid.NewGuid().ToString("N");
        using var pipe = OperatingSystem.IsWindows() ? new NamedPipeServerStream(address, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly) : null;
        using var listener = OperatingSystem.IsWindows() ? null : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener?.Bind(new UnixDomainSocketEndPoint(address)); listener?.Listen(1);
        var start = TestWorkerFixture.CreateProcessStartInfo(scope.RootPath);
        start.ArgumentList.Add("--sunder-test-policy-peer"); start.ArgumentList.Add(address);
        using var child = Process.Start(start)!;
        try
        {
            var context = new DefaultHttpContext();
            using var accepted = listener is null ? null : await listener.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (pipe is not null)
            {
                await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
                // Windows impersonates the sender of the last message read, not
                // merely the connected endpoint. Match the HTTP server boundary.
                var ready = new byte[1];
                await pipe.ReadExactlyAsync(ready).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(1, ready[0]);
                context.Features.Set<IConnectionNamedPipeFeature>(new PipeFeature(pipe));
            }
            else context.Features.Set<IConnectionSocketFeature>(new SocketFeature(accepted!));
            var peer = AppPolicyPeerIdentity.Read(context);
            Assert.Equal(child.Id, peer.ProcessId);
            var supervisor = new CompanionServicePeer(child.Id);
            Assert.False(supervisor.IsDesktop(context));
            context.Request.Headers[CompanionPackageRules.DesktopHeader] = "1";
            Assert.True(supervisor.IsDesktop(context));
            Assert.False(new CompanionServicePeer(Environment.ProcessId).IsDesktop(context));
            context.Request.Headers["X-Sunder-Host-Forwarded"] = "1";
            Assert.False(supervisor.IsDesktop(context));
            context.Request.Headers.Remove("X-Sunder-Host-Forwarded");
            context.Request.Headers[CompanionPackageRules.DesktopHeader] = new[] { "1", "1" };
            Assert.False(supervisor.IsDesktop(context));
            var identity = new RuntimeAppProcessIdentity(child.Id, RuntimeProcessIdentity.Birth(child, peer.AuditToken), RuntimeProcessIdentity.ExecutableHash(child), "native-fixture", Guid.NewGuid(), Guid.NewGuid());
            using var process = new AppPolicyNativeProcess(identity, peer);
            Assert.Equal(AppPolicyProcessState.Alive, process.Probe());
            using var wrongBirth = new AppPolicyNativeProcess(identity with { ProcessBirthIdentity = identity.ProcessBirthIdentity + "-different" }, peer);
            wrongBirth.Terminate();
            Assert.False(child.HasExited);
            process.Terminate();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(AppPolicyProcessState.ExitProven, process.Probe());
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
            if (!OperatingSystem.IsWindows()) File.Delete(address);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly FakeController _processes = new();
        internal RecordingLogSink Logs { get; } = new();
        internal ActivePolicyTestContext Policy { get; } = new();
        internal RuntimeProtocolDescriptor Protocol { get; } = new();
        internal AppPolicyPeer Peer { get; }
        internal RuntimeAppProcessIdentity Identity { get; }
        internal FakeProcess Process => _processes.For(Peer.ProcessId);
        internal FakeSnapshots Snapshots { get; }
        internal AppProcessPolicySessions Sessions { get; }
        internal Fixture(AppPolicyPeer? peer = null)
        {
            Peer = peer ?? new(123, null);
            Identity = new(Peer.ProcessId, "test-birth", Hash("app"), "test-build", Guid.NewGuid(), Protocol.RuntimeInstanceId);
            Snapshots = new(new(ActivePolicyTestContext.Package.PackageId, PackageSourceKind.Installed, Policy.Paths.RootPath,
                ContentIdentity: ActivePolicyTestContext.Package.PackageContentIdentity,
                Manifest: new() { Id = ActivePolicyTestContext.Package.PackageId, Version = "1.0.0" }) { RegistryPolicyOrigin = Origin });
            Sessions = CreateSessions(Protocol);
        }
        internal AppProcessPolicySessions CreateSessions(RuntimeProtocolDescriptor protocol) => new(Policy.Paths, protocol, Snapshots,
            Policy.Clock, Policy.Time, _processes, Logs.CreateLogger<AppProcessPolicySessions>());
        internal Task<RuntimeAppPolicySessionDescriptor> OpenAsync() => Sessions.OpenAsync(new(Identity), Peer, default);
        internal RuntimeAppPolicySessionRequest Session(RuntimeAppPolicySessionDescriptor value) => new(value.SessionId, value.Process.AppGenerationId, value.Process.RuntimeInstanceId);
        internal RuntimeAppPackageLoadPermitRequest Request(RuntimeAppPolicySessionDescriptor value) => new(Session(value), new(ActivePolicyTestContext.Package.PackageId, "1.0.0", ActivePolicyTestContext.Package.PackageContentIdentity)) { SnapshotId = new('a', 32) };
        public void Dispose() { Sessions.Dispose(); Policy.Dispose(); }
    }
    private sealed class FakeSnapshots(RuntimePackageSource source) : IAppPolicySnapshotSource
    {
        internal RuntimePackageSource? Source { get; set; } = source;
        public RuntimePackageSource? PolicySource(string id) => id == new string('a', 32) ? Source : null;
    }
    private sealed class FakeController : IAppPolicyProcessController
    {
        private readonly ConcurrentDictionary<int, FakeProcess> _processes = new();
        internal FakeProcess For(int pid) => _processes.GetOrAdd(pid, static _ => new());
        public IAppPolicyProcessHandle Attach(RuntimeAppProcessIdentity identity, AppPolicyPeer peer, bool recovery) => For(peer.ProcessId);
    }
    private sealed class FakeProcess : IAppPolicyProcessHandle
    {
        internal AppPolicyProcessState State = AppPolicyProcessState.Alive;
        internal int Terminations;
        internal Action? NextProbe;
        public AppPolicyProcessState Probe() { Interlocked.Exchange(ref NextProbe, null)?.Invoke(); return State; }
        public void Terminate() => Terminations++;
        public void Dispose() { }
    }
    private sealed class SocketFeature(Socket socket) : IConnectionSocketFeature { public Socket Socket => socket; }
    private sealed class PipeFeature(NamedPipeServerStream pipe) : IConnectionNamedPipeFeature { public NamedPipeServerStream NamedPipe => pipe; }
}
