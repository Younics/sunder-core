using System.Text.Json;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class AgentPackageReleaseSmokeTests
{
    // A real generated Maker Worker in the real Host, without any Agent package,
    // test tool provider, model call, page resolution or live user state.
    [ExternalArtifactFact("SUNDER_REQUIRE_MAKER_STANDALONE", "SUNDER_MAKER_PACKAGE_ARCHIVE", "SUNDER_MAKER_IMPORT_CANDIDATE", "SUNDER_MAKER_PLATFORM_CATALOG")]
    [Trait("Category", "ExternalArtifact")]
    public async Task MakerStandalone_CurrentArchiveActivatesAndRejectsInvalidArgumentsWithoutAgent()
    {
        const string makerId = "younics.sunder.package.maker";
        using var root = TemporaryDirectoryScope.Create("maker-standalone-host");
        var folder = root.GetPath("maker");
        var archive = await SunderPackageArchiveInspector.ExtractAndValidateAsync(
            Environment.GetEnvironmentVariable("SUNDER_MAKER_PACKAGE_ARCHIVE")!, folder);
        Assert.True(archive.Success, string.Join(Environment.NewLine, archive.Errors));
        Assert.Equal(makerId, archive.Manifest!.Id);
        var paths = new RuntimePackagePaths(root.GetPath("runtime"));
        var logger = new ReleaseSmokeLogger();
        var policy = new PackageLifecyclePolicyCache(paths, new MutablePolicyClock());
        var imports = new DevelopmentImportAuthorityStore(paths);
        // Local API evidence is required even when the corresponding package is
        // optional and absent. No Registry client or fallback is available here.
        var preparation = new DevelopmentImportAuthorityPreparation(null!, imports, null!, policy, TimeProvider.System);
        var host = new RuntimePackageSessionTestHost(logger, new InstalledPackageStore(paths), new SunderPackageArchiveInstaller(paths),
            developmentImports: imports);
        var observedProcesses = new HashSet<int>();
        try
        {
            await host.InitializeAsync();
            await preparation.PrepareAsync(new(folder)
            {
                CandidateArchives = [Environment.GetEnvironmentVariable("SUNDER_MAKER_IMPORT_CANDIDATE")!],
                PlatformCatalogPath = Environment.GetEnvironmentVariable("SUNDER_MAKER_PLATFORM_CATALOG"),
            }, default);
            var loaded = await host.LoadStartupDevPackagesAsync([folder]);
            Assert.True(loaded.Success, logger.Describe("Load Maker without Agent", loaded.Errors));
            Assert.Empty(await host.GetInstalledPackagesAsync());
            var package = Assert.Single(host.GetSessionPackages());
            Assert.Equal(makerId, package.PackageId);
            Assert.True(package.IsEnabled);
            Assert.Equal(PackageReadinessState.Ready, package.Readiness);
            Assert.Equal(makerId, Assert.Single(await host.GetActivePackageUiSnapshotsAsync()).PackageId);
            observedProcesses.UnionWith(GetWorkerProcessIds(host));
            Assert.Single(observedProcesses);

            var backend = Assert.Single(host.RpcCatalog.GetSnapshot().Providers);
            Assert.Equal((makerId, "builder.runtime", "younics.sunder.package.maker.runtime", SunderRpcProviderState.Active),
                (backend.PackageId, backend.ProviderId, backend.ContractId, backend.State));
            var activation = host.ActiveSession.LoadedPackageMap[makerId];
            Assert.True(activation.Source.DevelopmentImports!.IsLocal);
            Assert.Null(activation.Source.DevelopmentImports.RegistryOrigin);
            Assert.Contains(AgentPackageId, activation.Source.DevelopmentOmittedPackages);
            var rpc = new RuntimeRpcClient(host.RpcBroker, new(makerId, activation.RuntimeActivationId));
            var denied = await Assert.ThrowsAsync<SunderRpcException>(() => rpc.DiscoverAsync("younics.ai.agent.tool.source").AsTask());
            Assert.Equal(SunderRpcErrorKind.PermissionDenied, denied.Error.Kind);
            // Only the private backend is enabled without the optional owner.
            // Exercise the real Worker handler without inventing an App caller.
            var handler = Assert.Single(activation.RpcProviders.Values).Handler;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var invocation = new SunderRpcInvocationContext(makerId, package.Version, backend, DateTimeOffset.UtcNow.AddSeconds(5), 1, deadline.Token);
            var invalid = await Assert.ThrowsAsync<SunderRpcException>(() => handler.InvokeUnaryAsync(invocation,
                "builder-runtime", "inspect", JsonSerializer.SerializeToElement("relative.csproj"), deadline.Token).AsTask());
            Assert.Equal("agent.builder.invalid-request", invalid.Error.Code);
            Assert.Equal(backend.Endpoint, Assert.Single(host.RpcCatalog.GetSnapshot().Providers).Endpoint);
            Assert.False(activation.Worker.GenerationCompletion.IsCompleted);
            Assert.Single(host.GetSessionPackages());
        }
        finally
        {
            observedProcesses.UnionWith(GetWorkerProcessIds(host));
            await host.ShutdownAsync();
            await AssertProcessesStoppedAsync(observedProcesses);
        }
    }

    private static async Task VerifyMakerToolsWithAgentAsync(RuntimePackageSessionTestHost host, string root)
    {
        const string makerId = "younics.sunder.package.maker";
        const string contract = "younics.ai.agent.tool.source";
        var agent = host.ActiveSession.LoadedPackageMap[AgentPackageId];
        var rpc = new RuntimeRpcClient(host.RpcBroker, new(AgentPackageId, agent.RuntimeActivationId));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tools = Assert.Single((await rpc.DiscoverAsync(contract, deadline.Token)).Providers,
            provider => provider.PackageId == makerId && provider.ProviderId == "maker.tools");
        var description = await rpc.InvokeAsync(tools.Endpoint, "tool-source", "describe",
            JsonSerializer.SerializeToElement(new { }), cancellationToken: deadline.Token);
        Assert.Equal("package-maker", description.GetProperty("sourceId").GetString());
        var rejected = await rpc.InvokeAsync(tools.Endpoint, "tool-source", "validate-arguments", JsonSerializer.SerializeToElement(new
        {
            toolId = "maker_package",
            argumentsJson = JsonSerializer.Serialize(new { package = Path.Combine(root, "project/app/index.html") }),
        }), cancellationToken: deadline.Token);
        Assert.True(rejected.GetProperty("isError").GetBoolean());
        Assert.Equal("maker.invalid-request", rejected.GetProperty("errorCode").GetString());
        Assert.Equal(tools.Endpoint, Assert.Single((await rpc.DiscoverAsync(contract, deadline.Token)).Providers,
            provider => provider.PackageId == makerId && provider.ProviderId == tools.ProviderId).Endpoint);
        Assert.False(host.ActiveSession.LoadedPackageMap[makerId].Worker.GenerationCompletion.IsCompleted);
    }
}
