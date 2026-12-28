using Sunder.Package.Build.Authoring;
using Sunder.Package.Build.Tasks;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Compatibility;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed class WorkerExecutionObservationCapabilityTests
{
    [Theory]
    [InlineData(nameof(IPackageWorkerExecutionObservations))]
    [InlineData(nameof(PackageWorkerExecutionReference))]
    [InlineData(nameof(PackageWorkerExecutionObservation))]
    [InlineData(nameof(PackageWorkerExecutionState))]
    public void MetadataCatalogResolvesNewObservationContracts(string name)
    {
        var diagnostics = new List<string>();
        var catalog = SdkCapabilityCatalog.Create([typeof(IPackageContext).Assembly.Location], diagnostics);
        var result = catalog.ResolveType("Sunder.Sdk", "Sunder.Sdk.Abstractions", name);
        Assert.Empty(diagnostics);
        Assert.True(result.IsResolved);
        Assert.Equal([SunderSdkCapabilities.WorkerExecutionObservationsV1], result.DeclaredCapabilities);
    }

    [Fact]
    public void ExistingDevelopmentServiceDoesNotAcquireNewObservationRequirements()
    {
        var diagnostics = new List<string>();
        var catalog = SdkCapabilityCatalog.Create([typeof(IPackageContext).Assembly.Location], diagnostics);
        var result = catalog.ResolveType("Sunder.Sdk", "Sunder.Sdk.Abstractions", nameof(IPackageDevelopmentService));
        Assert.Empty(diagnostics);
        Assert.Equal([SunderSdkCapabilities.PackageDevelopmentV1], result.DeclaredCapabilities);
    }

    [Theory]
    [InlineData("Services", "SunderContent", "ReadAllBytesAsync")]
    [InlineData("Rpc", "SunderRpcException", "get_IsAppStopping")]
    [InlineData("Rpc", "SunderRpcException", "get_IsBindingRetired")]
    [InlineData("Rpc", "SunderRpcException", "get_IsHandlerFailure")]
    public void OnlyNewManagedClientMembersRequireTheirHostImplementation(string area, string type, string member)
    {
        var diagnostics = new List<string>();
        var catalog = SdkCapabilityCatalog.Create([typeof(IPackageContext).Assembly.Location], diagnostics);
        var ns = "Sunder.Sdk." + area;
        var result = catalog.ResolveMember("Sunder.Sdk", ns, type, member);
        Assert.Empty(diagnostics);
        Assert.True(result.IsResolved);
        Assert.Contains(SunderSdkCapabilities.ManagedRpcClientV1, result.DeclaredCapabilities);
        Assert.DoesNotContain(SunderSdkCapabilities.ManagedRpcClientV1, catalog.ResolveType("Sunder.Sdk", ns, type).DeclaredCapabilities);
    }

    [Theory]
    [InlineData(nameof(PackageDevelopmentStatus), "get_RuntimeRevision", SunderSdkCapabilities.PackageDevelopmentRevisionsV1)]
    [InlineData(nameof(PackageDevelopmentStatus), "get_AppliedRevision", SunderSdkCapabilities.PackageDevelopmentRevisionsV1)]
    [InlineData(nameof(IPackageDevelopmentSession), "ReloadAsync", SunderSdkCapabilities.PackageDevelopmentReloadV1)]
    public void DevelopmentAnnotationsAreReadAtMemberScope(string type, string member, string capability)
    {
        // The coordinating draft owns these additive members. This test deliberately
        // checks their metadata instead of adding or redefining the revision DTO here.
        var diagnostics = new List<string>();
        var catalog = SdkCapabilityCatalog.Create([typeof(IPackageContext).Assembly.Location], diagnostics);
        var result = catalog.ResolveMember("Sunder.Sdk", "Sunder.Sdk.Abstractions", type, member);
        Assert.Empty(diagnostics);
        Assert.True(result.IsResolved);
        Assert.Contains(capability, result.DeclaredCapabilities);
        Assert.DoesNotContain(SunderSdkCapabilities.WorkerExecutionObservationsV1, result.DeclaredCapabilities);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CompositionAcceptsAppObservationInjectionAndRejectsWorkerInjection(bool nullable, bool optional)
    {
        var parameter = $"Sunder.Sdk.Abstractions.IPackageWorkerExecutionObservations{(nullable ? "?" : "")} observations{(optional ? " = null" : "")}";
        var app = SunderPackageCompositionPlannerTests.Analyze(Source + $$"""
            [Sunder.Sdk.Packaging.SunderPackageView("example.view", "View", ViewModel = typeof(ViewModel))]
            public sealed class View : Avalonia.Controls.UserControl;
            public sealed class ViewModel({{parameter}})
            { public object? Observations => observations; }
            """);
        Assert.True(app.Success, string.Join(Environment.NewLine, app.RolePlan.Diagnostics.Select(error => error.Message)));
        var construction = Assert.Single(app.Composition!.App, entry => entry.Type.Name == "ViewModel");
        Assert.Equal("IPackageWorkerExecutionObservations", Assert.Single(construction.Arguments).ServiceType.Name);
        Assert.Contains("dependencies.GetRequiredService<global::Sunder.Sdk.Abstractions.IPackageWorkerExecutionObservations>()",
            SunderPackageCompositionEmitter.EmitApp(app).Text, StringComparison.Ordinal);

        var worker = SunderPackageCompositionPlannerTests.Analyze(Source.Replace("CounterService()",
            $"CounterService({parameter})", StringComparison.Ordinal));
        // Even a defaulted parameter leaves a reference to the App-only type in
        // Worker metadata. Verify composition independently of that earlier error.
        Assert.False(worker.Success);
        var diagnostic = Assert.Single(worker.RolePlan.Diagnostics);
        Assert.Equal("package-authoring.unsupported-capability", diagnostic.Id);
        Assert.Contains(SunderSdkCapabilities.WorkerExecutionObservationsV1, diagnostic.Message);
        var plan = SunderPackageCompositionPlanner.Plan(worker);
        if (optional)
        {
            Assert.Empty(plan.Diagnostics);
            Assert.Empty(Assert.Single(plan.Worker, entry => entry.Type.Name == "CounterService").Arguments);
            Assert.Throws<InvalidOperationException>(() => SunderPackageCompositionEmitter.EmitWorker(worker with { Composition = plan }));
        }
        else Assert.Contains(plan.Diagnostics, error => error.Id == "package-authoring.di-unresolved");
    }

    private const string Source = """
        using System.Threading.Tasks;
        using Sunder.Sdk.Services;
        namespace Example;
        [SunderService]
        public sealed partial class CounterService()
        {
            public Task<long> GetAsync() => Task.FromResult(1L);
        }
        """;
}
