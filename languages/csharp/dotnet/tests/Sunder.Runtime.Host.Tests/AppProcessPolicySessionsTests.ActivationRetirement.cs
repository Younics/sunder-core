using System.Text.Json.Nodes;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Rpc;
using Xunit;
using static Sunder.Runtime.Host.TestSupport.ActivePolicyTestContext;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class AppProcessPolicySessionsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RetiredManagedAndWebActivationsCannotReusePermitsButDoNotTerminateTheProcess(bool development, bool web)
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        var target = SetTrackedTarget(fixture, development, web);
        var session = await fixture.OpenAsync();
        var request = fixture.Request(session) with { AppActivationId = Guid.NewGuid(), AppTarget = target };
        var permit = await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        Assert.Equal(permit.PermitId, (await fixture.Sessions.PermitAsync(request, fixture.Peer, default)).PermitId);
        var retired = new RuntimeAppActivationRetirementRequest(request.Session, request.AppActivationId.Value, permit.PermitId!);
        Assert.Equal("retired", (await fixture.Sessions.RetireActivationAsync(retired, fixture.Peer, default)).State);
        Assert.Equal("retired", (await fixture.Sessions.RetireActivationAsync(retired, fixture.Peer, default)).State);
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.PermitAsync(request, fixture.Peer, default));
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, request.AppActivationId.Value, permit.PermitId, target));
        fixture.Snapshots.Source = null;
        Assert.Equal(request.Package, Assert.Single(fixture.Sessions.GetLoadedPackages()));
        fixture.Policy.Response = sync => Allowed(sync, 2) with
        {
            Packages = sync.Packages.Select(package => new RegistryPackagePolicyDecision(package, "SecurityBlocked", "Listed", "Denied", PackagePolicyErrorCodes.SecurityBlocked, "blocked", [Platform])).ToArray(),
            PlatformCatalogs = sync.PlatformCatalogs.Select(platform => new RegistryPlatformPolicyDecision(platform, "Revoked", "Denied", PackagePolicyErrorCodes.ContractAuthorityRevoked, ObservedAt)).ToArray(),
        };
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        Assert.False((await fixture.Sessions.HeartbeatAsync(request.Session, fixture.Peer, default)).ShutdownRequired);
        Assert.Equal("retired", (await fixture.Sessions.RetireActivationAsync(retired, fixture.Peer, default)).State);
        fixture.Policy.Clock.Advance(TimeSpan.FromDays(91)); await fixture.Sessions.EnforceAsync(default); Assert.Equal(0, fixture.Process.Terminations);
        Assert.Single((await fixture.Sessions.HeartbeatAsync(request.Session, fixture.Peer, default)).LoadedPackages);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("session")]
    [InlineData("process-generation")]
    [InlineData("runtime")]
    [InlineData("activation")]
    [InlineData("permit")]
    public async Task RetirementRejectsForgedAuthorityWithoutRevokingTheOwnedActivation(string mismatch)
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        var target = SetTrackedTarget(fixture, development: true, web: true);
        var session = await fixture.OpenAsync();
        var request = fixture.Request(session) with { AppActivationId = Guid.NewGuid(), AppTarget = target };
        var permit = await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        var retire = new RuntimeAppActivationRetirementRequest(request.Session, request.AppActivationId.Value, permit.PermitId!);
        var peer = fixture.Peer;
        switch (mismatch)
        {
            case "peer": peer = peer with { ProcessId = 456 }; break;
            case "session": retire = retire with { Session = retire.Session with { SessionId = new('f', 32) } }; break;
            case "process-generation": retire = retire with { Session = retire.Session with { AppGenerationId = Guid.NewGuid() } }; break;
            case "runtime": retire = retire with { Session = retire.Session with { RuntimeInstanceId = Guid.NewGuid() } }; break;
            case "activation": retire = retire with { AppActivationId = Guid.NewGuid() }; break;
            case "permit": retire = retire with { LoadPermitId = new('f', 32) }; break;
        }
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.RetireActivationAsync(retire, peer, default));
        Assert.True(fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, request.AppActivationId.Value, permit.PermitId, target)!.IsActive);
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, request.AppActivationId.Value, null, target));
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, request.AppActivationId.Value, permit.PermitId, target with { EntryPoint = "other.html" }));
    }

    [Fact]
    public async Task CancelledRetirementKeepsTerminalAdmissionFenceAndWaitsForOpeningWork()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        var target = SetTrackedTarget(fixture, development: true, web: false);
        var session = await fixture.OpenAsync();
        var request = fixture.Request(session) with { AppActivationId = Guid.NewGuid(), AppTarget = target };
        var permit = await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        var authority = fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, request.AppActivationId.Value, permit.PermitId, target)!;
        using var opening = authority.Acquire();
        using var cancel = new CancellationTokenSource();
        var retire = new RuntimeAppActivationRetirementRequest(request.Session, request.AppActivationId.Value, permit.PermitId!);
        var pending = fixture.Sessions.RetireActivationAsync(retire, fixture.Peer, cancel.Token);
        await WaitUntilAsync(() => authority.RetirementToken.IsCancellationRequested);
        Assert.False(pending.IsCompleted);
        Assert.Throws<SunderRpcException>(() => authority.Acquire());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.PermitAsync(request, fixture.Peer, default));
        Assert.False((await fixture.Sessions.HeartbeatAsync(request.Session, fixture.Peer, default)).ShutdownRequired);
        opening.Dispose();
        Assert.Equal("retired", (await fixture.Sessions.RetireActivationAsync(retire, fixture.Peer, default)).State);
        var replacement = await fixture.Sessions.PermitAsync(request with { AppActivationId = Guid.NewGuid() }, fixture.Peer, default);
        Assert.NotEqual(permit.PermitId, replacement.PermitId);
    }

    [Fact]
    public async Task OriginalPermitAnchorRetiresEverySourcePermitOfTheSameActualActivation()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        var target = SetTrackedTarget(fixture, development: true, web: false);
        var session = await fixture.OpenAsync();
        var request = fixture.Request(session) with { AppActivationId = Guid.NewGuid(), AppTarget = target };
        var original = await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        var source = fixture.Snapshots.Source!;
        fixture.Snapshots.Source = source with { ContentIdentity = Hash("replacement-source") };
        var replacementRequest = request with { Package = request.Package with { PackageContentIdentity = fixture.Snapshots.Source.ContentIdentity! } };
        var replacement = await fixture.Sessions.PermitAsync(replacementRequest, fixture.Peer, default);
        Assert.NotEqual(original.PermitId, replacement.PermitId);
        var first = fixture.Sessions.RequireCallerPermit(fixture.Peer, source, request.AppActivationId!.Value, original.PermitId, target)!;
        var second = fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source, request.AppActivationId.Value, replacement.PermitId, target)!;
        Assert.Same(first, second);
        await fixture.Sessions.RetireActivationAsync(new(request.Session, request.AppActivationId.Value, original.PermitId!), fixture.Peer, default);
        Assert.False(second.IsActive);
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source, request.AppActivationId.Value, replacement.PermitId, target));
        Assert.Equal(2, (await fixture.Sessions.HeartbeatAsync(request.Session, fixture.Peer, default)).LoadedPackages.Count);
        Assert.Equal("retired", (await fixture.Sessions.RetireActivationAsync(new(request.Session, request.AppActivationId.Value, replacement.PermitId!), fixture.Peer, default)).State);
    }

    [Fact]
    public async Task LegacyResidentRecordSurvivesReadmissionWithoutReactivatingItsOldPermit()
    {
        using var fixture = new Fixture();
        var target = SetTrackedTarget(fixture, development: false, web: false);
        var source = fixture.Snapshots.Source!;
        var session = await fixture.OpenAsync();
        var activation = Guid.NewGuid();
        var request = fixture.Request(session) with { AppActivationId = activation, AppTarget = target };
        var previous = await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        var directory = Path.Combine(fixture.Policy.Paths.RootPath, RuntimeStateDescriptor.AppPolicySessionsDirectory);
        var path = Assert.Single(Directory.EnumerateFiles(directory, "*.json"));
        // App 1.2.3 used the first session id as its filename and had no reconnect fields.
        var legacy = JsonNode.Parse(await File.ReadAllBytesAsync(path))!.AsObject();
        legacy.Remove("documentId");
        legacy.Remove("previousSessionId");
        legacy.Remove("previouslyLoaded");
        await File.WriteAllTextAsync(path, legacy.ToJsonString());

        var protocol = new RuntimeProtocolDescriptor();
        using var restarted = fixture.CreateSessions(protocol);
        var open = new RuntimeAppPolicySessionOpenRequest(fixture.Identity with { RuntimeInstanceId = protocol.RuntimeInstanceId })
            { ReconnectRecordId = session.SessionId, PreviousSessionId = session.SessionId };
        var admitted = await restarted.OpenAsync(open, fixture.Peer, default);
        Assert.Equal(request.Package, Assert.Single(restarted.GetLoadedPackages()));
        Assert.Empty((await restarted.HeartbeatAsync(fixture.Session(admitted), fixture.Peer, default)).LoadedPackages);
        Assert.Throws<PackagePolicyDeniedException>(() => restarted.RequireCallerPermit(fixture.Peer, source, activation, previous.PermitId, target));
        var renewed = await restarted.PermitAsync(request with { Session = fixture.Session(admitted) }, fixture.Peer, default);
        Assert.NotEqual(previous.PermitId, renewed.PermitId);
        Assert.True(restarted.RequireCallerPermit(fixture.Peer, source, activation, renewed.PermitId, target)!.IsActive);
        Assert.Throws<PackagePolicyDeniedException>(() => restarted.RequireCallerPermit(fixture.Peer, source, activation, previous.PermitId, target));
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => restarted.RetireActivationAsync(
            new(fixture.Session(admitted), activation, previous.PermitId!), fixture.Peer, default));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory, "*.json")));
        using var next = fixture.CreateSessions(new RuntimeProtocolDescriptor());
        await next.InitializeAsync(default);
        Assert.Equal(request.Package, Assert.Single(next.GetLoadedPackages()));
        Assert.Throws<PackagePolicyDeniedException>(() => next.RequireCallerPermit(fixture.Peer, source, activation, renewed.PermitId, target));
    }

    [Fact]
    public async Task SameRuntimeReadmissionDrainsTheOldActivationBeforeIssuingANewSession()
    {
        using var fixture = new Fixture();
        var target = SetTrackedTarget(fixture, development: false, web: true);
        var session = await fixture.OpenAsync();
        var activation = Guid.NewGuid();
        var request = fixture.Request(session) with { AppActivationId = activation, AppTarget = target };
        var permit = await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        var authority = fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, activation, permit.PermitId, target)!;
        var open = new RuntimeAppPolicySessionOpenRequest(fixture.Identity) { ReconnectRecordId = session.SessionId, PreviousSessionId = session.SessionId };
        using (authority.Acquire())
        {
            await Assert.ThrowsAsync<RuntimeUnavailableException>(() => fixture.Sessions.OpenAsync(open, fixture.Peer, default));
            Assert.False(authority.IsActive);
            await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.PermitAsync(request, fixture.Peer, default));
        }
        await authority.RetireAsync();
        var replacement = await fixture.Sessions.OpenAsync(open, fixture.Peer, default);
        Assert.NotEqual(session.SessionId, replacement.SessionId);
        Assert.Equal(replacement, await fixture.Sessions.OpenAsync(open, fixture.Peer, default));
        await Assert.ThrowsAsync<PackagePolicyDeniedException>(() => fixture.Sessions.HeartbeatAsync(fixture.Session(session), fixture.Peer, default));
        var renewed = await fixture.Sessions.PermitAsync(request with { Session = fixture.Session(replacement) }, fixture.Peer, default);
        Assert.NotEqual(permit.PermitId, renewed.PermitId);
        Assert.Throws<PackagePolicyDeniedException>(() => fixture.Sessions.RequireCallerPermit(fixture.Peer, fixture.Snapshots.Source!, activation, permit.PermitId, target));
    }

    [Fact]
    public async Task PublicationFenceBlocksNewPermitsWithoutTerminatingHealthyProcess()
    {
        using var fixture = new Fixture();
        await fixture.Policy.RefreshAsync(platforms: [Platform]);
        var target = SetTrackedTarget(fixture, development: true, web: true);
        var session = await fixture.OpenAsync();
        var request = fixture.Request(session) with { AppActivationId = Guid.NewGuid(), AppTarget = target };
        await fixture.Sessions.PermitAsync(request, fixture.Peer, default);
        using var fence = await fixture.Sessions.FencePublicationAsync(ActivePackageSession.CreateEmpty(), default);
        var waiting = await fixture.Sessions.PermitAsync(request with { AppActivationId = Guid.NewGuid() }, fixture.Peer, default);
        Assert.False(waiting.Allowed);
        Assert.Null(waiting.PermitId);
        Assert.Equal(RuntimeAppPackageLoadPermitResult.PublicationPending, waiting.ErrorCode);
        fixture.Policy.Clock.Advance(TimeSpan.FromHours(24));
        Assert.False((await fixture.Sessions.HeartbeatAsync(request.Session, fixture.Peer, default)).ShutdownRequired);
        fixture.Policy.Clock.Advance(TimeSpan.FromSeconds(5));
        await fixture.Sessions.EnforceAsync(default);
        Assert.Equal(0, fixture.Process.Terminations);
    }

    private static PackageTargetDescriptor SetTrackedTarget(Fixture fixture, bool development, bool web)
    {
        var source = fixture.Snapshots.Source!;
        var target = new SunderPackageTargetManifest { Role = "app", Rid = "osx-arm64", Kind = web ? "web" : "avalonia", EntryPoint = web ? "index.html" : "lib/App.dll", TargetFramework = web ? null : "net10.0", SdkVersion = "1.1.0", RequiredHostCapabilities = [] };
        fixture.Snapshots.Source = source with
        {
            Kind = development ? PackageSourceKind.Dev : PackageSourceKind.Installed,
            Manifest = new() { Id = source.PackageId, Version = source.Manifest!.Version, Targets = [target],
                PackageArtifactImports = development ? [new() { AuthorityConstraints = [new() { AuthorityKind = "platform", AuthorityId = Platform.AuthorityId, SelectedAuthorityRelease = Platform.ReleaseVersion, SelectedAuthorityContentIdentity = Platform.CatalogSha256 }] }] : [] },
            DevelopmentImports = development ? new(1, "registry", source.PackageId, "1.0.0", Hash("manifest"), Origin, [], []) : null,
        };
        return PackageTargetSelection.ToDescriptor(target);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(1, timeout.Token);
    }
}
