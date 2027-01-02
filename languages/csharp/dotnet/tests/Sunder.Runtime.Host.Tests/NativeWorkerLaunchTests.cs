using System.Diagnostics;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Package.Projections;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed class NativeWorkerLaunchTests
{
    [Theory]
    [InlineData("changed-image")]
    [InlineData("arguments")]
    [InlineData("raw-arguments")]
    [InlineData("missing-protocol")]
    [InlineData("canceled")]
    [InlineData("missing-projection")]
    [InlineData("another-host")]
    [InlineData("verified")]
    public async Task DevelopmentLaunchRequiresTheOriginalReviewedImageAndLiveLease(string scenario)
    {
        await using var folder = TemporaryDirectoryScope.Create(nameof(NativeWorkerLaunchTests));
        var state = folder.GetPath("state");
        RuntimeLocalState.EnsureInitialized(state);
        var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var source = PortableTestPackage.Standalone(folder.GetPath("dev"), "test.native", "1.0.0", rid);
        var approval = PackageSessionPreparer.ComputeContentIdentity(source);
        var guard = new RefuseStart();
        var store = new ExecutionRuntimeStore(new ExecutionRuntimeStoreLayout(state),
            new TestExecutionRuntimeGarbageCollectionAuthority(), containmentController: guard);
        await store.InitializeAsync();
        var resolver = new ExecutionRuntimeLaunchResolver(store, TimeProvider.System);
        var cache = new PackageProjectionCache(state);
        var preparer = new PackageSessionPreparer(projectionCache: cache,
            hostInstanceId: scenario == "another-host" ? Guid.NewGuid() : store.HostInstanceId);
        var errors = new List<string>();
        var package = await preparer.PrepareDevPackageAsync(0, source, folder.GetPath("session"), errors, default,
            approvedNativeContentIdentity: approval);
        Assert.True(package is not null, string.Join("; ", errors));
        await using var prepared = package.PackageProjectionLease!;
        Assert.Null(package.Source.DevelopmentWorkerContentIdentity);
        Assert.Null(package.ExecutionRuntimeBinding);
        Assert.NotEqual(source, package.ShadowFolder);
        Assert.Equal(PackageProjectionCache.GetRuntimeProjectionRoot(state, prepared.CurrentReference!.CacheKey), package.ShadowFolder);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            resolver.ResolveAsync(package with { ApprovedSensitiveCapabilities = [] }, Guid.NewGuid(), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            resolver.ResolveAsync(package with { ShadowFolder = source }, Guid.NewGuid(), default));
        await using var launch = await resolver.ResolveAsync(package, Guid.NewGuid(), default);
        Assert.Empty(launch.ArgumentTokens);
        Assert.Null(launch.Identity);
        Assert.Equal(package.EntryAssemblyPath, launch.LauncherPath);
        var registry = new ExecutionRuntimeLeaseRegistry(store.Layout, store.HostInstanceId, TimeProvider.System);
        var reservation = Assert.Single(await registry.ReadLeasesUnderFenceAsync(default));
        Assert.Equal(approval, reservation.ContentIdentity);
        Assert.Equal(prepared.CurrentReference.CacheKey, reservation.NativeProjectionKey);
        Assert.Empty(await registry.ReadActiveContentIdentitiesUnderFenceAsync(default));
        Assert.False(registry.HasActiveLeaseUnderFence(approval));
        await using var acquisition = prepared.Take()!;
        Assert.True(Assert.Single(acquisition.Receipt.Inventory, f => f.Path == NativeWorkerProfile.EntryPoint(rid)).IsExecutable);
        var start = new ProcessStartInfo(launch.LauncherPath) { WorkingDirectory = launch.RuntimeRootPath };
        start.Environment.Clear();
        if (scenario != "missing-protocol") start.Environment["SUNDER_WORKER_PROTOCOL"] = SunderWorkerProtocol.Name;
        if (scenario == "arguments") start.ArgumentList.Add("unexpected");
        if (scenario == "raw-arguments") start.Arguments = "unexpected";
        if (scenario == "changed-image") ChangeImage(launch.LauncherPath);
        await using var lease = launch.TransferLease();
        if (scenario == "canceled")
        {
            using var cancel = new CancellationTokenSource();
            guard.OnStart = cancel.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lease.LaunchAsync(start, cancel.Token, acquisition));
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => lease.LaunchAsync(start,
                packageProjection: scenario == "missing-projection" ? null : acquisition));
            if (scenario == "changed-image") Assert.Contains("bytes changed", error.Message);
        }
        Assert.Equal(scenario is "verified" or "canceled", guard.Reached);
        await lease.DisposeAsync();
        Assert.Empty(await registry.ReadLeasesUnderFenceAsync(default));
        await acquisition.DisposeAsync();
        Assert.Equal(0, (await cache.CollectGarbageAsync(new HashSet<string>(), default)).ActiveLeaseCount);
    }

    [Fact]
    public async Task DevelopmentApprovalExpiresOnRebuildEvenWhenManifestIsUnchanged()
    {
        await using var folder = TemporaryDirectoryScope.Create(nameof(NativeWorkerLaunchTests));
        var rid = PackageTargetSelection.GetCurrentRuntimeIdentifier();
        var source = PortableTestPackage.Standalone(folder.GetPath("dev"), "test.native", "1.0.0", rid);
        var preparer = new PackageSessionPreparer();
        var approval = PackageSessionPreparer.ComputeContentIdentity(source);
        var errors = new List<string>();
        Assert.Null(await preparer.PrepareDevPackageAsync(0, source, folder.GetPath("one"), errors, default));
        Assert.Contains("--approve-native-worker " + approval, Assert.Single(errors));
        ChangeImage(Path.Combine(source, NativeWorkerProfile.PayloadPath(rid)));
        CanonicalPackageTestBuilder.WriteContentIndex(source);
        Assert.NotEqual(approval, PackageSessionPreparer.ComputeContentIdentity(source));
        errors.Clear();
        Assert.Null(await preparer.PrepareDevPackageAsync(0, source, folder.GetPath("two"), errors, default,
            approvedNativeContentIdentity: approval));
        Assert.Contains("does not match", Assert.Single(errors));
    }

    private static void ChangeImage(string path)
    {
        var attributes = File.GetAttributes(path);
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(path);
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, FileAttributes.Normal);
        else File.SetUnixFileMode(path, mode | UnixFileMode.UserWrite);
        var bytes = File.ReadAllBytes(path);
        bytes[^1]++;
        File.WriteAllBytes(path, bytes);
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, attributes);
        else File.SetUnixFileMode(path, mode);
    }

    // The test executable contains inert loader tables. Never run it, even on an unexpected path.
    private sealed class RefuseStart : IExecutionRuntimeProcessContainmentController
    {
        internal bool Reached { get; private set; }
        internal Action? OnStart { get; set; }
        public Task<IExecutionRuntimePendingContainedProcess> StartAsync(string leaseId, Guid generation,
            ProcessStartInfo payloadStartInfo, string payloadReportPath, CancellationToken cancellationToken)
        {
            Reached = true;
            OnStart?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("Test stopped before process creation.");
        }

        public ExecutionRuntimeContainmentProbe Probe(ExecutionRuntimeProcessLeaseV1 lease) => throw new NotSupportedException();
        public Task<bool> TerminateAndDrainAsync(ExecutionRuntimeProcessLeaseV1 lease, CancellationToken token) => throw new NotSupportedException();
    }
}
