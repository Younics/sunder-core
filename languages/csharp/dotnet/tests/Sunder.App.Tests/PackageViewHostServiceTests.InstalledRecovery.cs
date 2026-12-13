using Sunder.App.Services;
using Sunder.Runtime.Contracts;
using Xunit;

namespace Sunder.App.Tests;

public sealed partial class PackageViewHostServiceTests
{
    [Fact]
    public Task DiscardedInstalledBuildStaysPausedUntilReplacementEvenWithIdenticalAppProjection()
        => RunPackageTestAsync("app-recover-installed", async temporary =>
    {
        var runtimeRoot = temporary.GetPath("runtime");
        var source = await InstalledSnapshotAsync(CreateAppPackageSource(temporary.GetPath("agent"), "agent"), runtimeRoot);
        var subject = new RuntimePackagePolicySubject("agent", "1.0.0", new('b', 64));
        source = source with { PolicySubject = subject };
        var sibling = CreateActivePackage("project") with { Views = [] };
        var siblingFolder = CreateAppPackageSource(temporary.GetPath("project"), "project");
        File.WriteAllText(Path.Combine(siblingFolder, ShellLifecycleTestPackageModule.SkipViewMarkerFileName), "");
        var siblingSource = RuntimeContractTestData.Snapshot("project", PackageSourceKind.Dev, siblingFolder)
            with { ActivationFingerprint = new('d', 64) };
        var agent = CreateActiveAgentPackage();
        var connection = new RuntimeConnectionState(new Uri("http://runtime.test/"), _ => null);
        using var shell = new ShellStateService(temporary.GetPath("shell-state.json"));
        var prior = new InstalledPackageUiRecovery(shell, shell.Load(), connection);
        prior.RecordFailure("failed", subject);
        prior.CompleteStage(new("failed", RuntimePackageStageKind.PackageStore, RuntimePackageStageState.Discarded,
            DateTimeOffset.UtcNow, null, false, false, null));
        Assert.Empty(prior.Match([source]));
        var recovery = new InstalledPackageUiRecovery(shell, shell.Load(), connection);
        Assert.Null(shell.Load().PackageUiRecovery);
        Assert.Empty(recovery.Match([source with { SourceKind = PackageSourceKind.Dev }]));
        Assert.Empty(recovery.Match([source with { PolicySubject = subject with { Version = "1.0.1" } }]));
        connection.RuntimeUrl = new Uri("http://another.test/");
        Assert.Empty(recovery.Match([source]));
        connection.RuntimeUrl = new Uri("http://runtime.test/");

        await using var host = new PackageViewHostService(new(), [], [], [], temporary.GetPath("session"),
            uiDispatcher: TestUiDispatcher, packagePolicy: TestAppPackagePolicy.Instance,
            downloadPackageUiSnapshotAsync: RuntimeContractTestData.DownloadSnapshotAsync,
            runtimeStateRootPath: runtimeRoot, recovery: recovery);
        await host.ApplyPackageDeltaAsync([agent, sibling], [source, siblingSource]);
        Assert.Equal("agent", Assert.Single(host.RecoveringPackageIds));
        var healthy = RetentionGeneration(host).State.GetLoadedPackage("project")!;
        await host.ApplyPackageDeltaAsync([agent, sibling], [source, siblingSource], ["agent"]);
        Assert.Null(host.GetOrCreateView("agent.chat"));
        Assert.Null(RetentionGeneration(host).State.GetLoadedPackage("agent"));
        var replacement = source with { PolicySubject = subject with { PackageContentIdentity = new('e', 64) } };
        await host.ApplyPackageDeltaAsync([agent, sibling], [replacement, siblingSource]);
        Assert.Empty(host.RecoveringPackageIds);
        Assert.NotNull(host.GetOrCreateView("agent.chat"));
        Assert.Same(healthy.ServiceProvider, RetentionGeneration(host).State.GetLoadedPackage("project")!.ServiceProvider);
        Assert.Empty(recovery.Match([source]));
    });

    [Fact]
    public Task OnlyAnExactDiscardedStoreReceiptCanScheduleOneFreshLaunch()
        => RunPackageTestAsync("app-recovery-receipt", temporary =>
    {
        var connection = new RuntimeConnectionState(new Uri("http://runtime.test/"), _ => null);
        using var shell = new ShellStateService(temporary.GetPath("shell-state.json"));
        var session = new InstalledPackageUiRecovery(shell, shell.Load(), connection);
        var subject = new RuntimePackagePolicySubject("agent", "1.0.0", new('b', 64));
        var receipt = new RuntimePackageStageStatus("test", RuntimePackageStageKind.PackageStore,
            RuntimePackageStageState.Discarded, DateTimeOffset.UtcNow, null, false, false, null);
        foreach (var invalid in new[] { receipt with { Kind = RuntimePackageStageKind.PackageSession },
            receipt with { State = RuntimePackageStageState.Committed }, receipt with { State = RuntimePackageStageState.Failed },
            receipt with { ReconciliationPending = true }, receipt with { RuntimeSessionApplied = true } })
        {
            session.RecordFailure("test", subject);
            session.CompleteStage(invalid);
            Assert.Null(shell.Load().PackageUiRecovery);
        }
        session.RecordFailure("test", subject);
        connection.RuntimeUrl = new Uri("http://another.test/");
        session.CompleteStage(receipt);
        Assert.Null(shell.Load().PackageUiRecovery);
        connection.RuntimeUrl = new Uri("http://runtime.test/");
        session.RecordFailure("test", subject);
        session.RecordFailure("test", subject with { PackageId = "project" });
        session.CompleteStage(receipt);
        Assert.Equal(2, session.PendingIds.Length);
        var state = shell.Load();
        state.PackageUiRecovery = state.PackageUiRecovery! with { CreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) };
        shell.Save(state);
        var expired = new InstalledPackageUiRecovery(shell, shell.Load(), connection);
        var source = RuntimeContractTestData.Snapshot("agent", PackageSourceKind.Dev,
            CreateAppPackageSource(temporary.RootPath, "agent")) with { SourceKind = PackageSourceKind.Installed, PolicySubject = subject };
        Assert.Empty(expired.Match([source]));
        Assert.Null(shell.Load().PackageUiRecovery);
        return Task.CompletedTask;
    });
}
