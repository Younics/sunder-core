using System.Diagnostics;
using System.Text.Json.Nodes;
using Sunder.Core.TestSupport;
using Sunder.Package.Build.Rpc.Authoring;
using Sunder.Package.Format;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed partial class SunderRpcImportedBuildTests
{
    [ExternalArtifactFact("SUNDER_REQUIRE_NODE_OUTPUT_LOCK_INTEROP")]
    [Trait("Category", "ExternalArtifact")]
    [Trait("Prerequisite", "Node")]
    public async Task NodePackageApi_CandidateCliBuildPackAndRoleIsolationPassCanonicalInspection()
        => await VerifyNodeCandidateImportsAsync(provider: false);

    [ExternalArtifactFact("SUNDER_REQUIRE_NODE_OUTPUT_LOCK_INTEROP")]
    [Trait("Category", "ExternalArtifact")]
    [Trait("Prerequisite", "Node")]
    public async Task NodePackageApi_ProviderCandidateCliBuildPackAndRoleIsolationPassCanonicalInspection()
        => await VerifyNodeCandidateImportsAsync(provider: true);

    [ExternalArtifactFact("SUNDER_REQUIRE_NODE_OUTPUT_LOCK_INTEROP")]
    [Trait("Category", "ExternalArtifact")]
    [Trait("Prerequisite", "Node")]
    public async Task NodePackageApi_ScopedPreviewAndPackMatchCSharpLockAndRoleReceipt()
        => await VerifyNodeCandidateImportsAsync(provider: false, scoped: true);

    private async Task VerifyNodeCandidateImportsAsync(bool provider, bool scoped = false)
    {
        var candidate = await CreateLockedCandidateAsync();
        var cli = CanonicalInspectorCli();
        var helper = Path.Combine(RepositoryRoot(), "languages/typescript/node/packages/package-tool/dist-test/test/package-import-child.js");
        Assert.True(File.Exists(cli)); Assert.True(File.Exists(helper));
        var start = new ProcessStartInfo("node") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["SUNDER_CLI"] = cli;
        foreach (var argument in new[] { helper, _root, candidate, Path.Combine(_root, "node-import-cache"), "app" }) start.ArgumentList.Add(argument);
        if (provider) start.ArgumentList.Add("provider");
        if (scoped) start.ArgumentList.Add("scoped");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(4)); Assert.True(process.ExitCode == 0, await stdout + await stderr); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        var archive = Path.Combine(_root, "node-import/dist/example.owner.1.0.0.sunderpkg");
        var validation = await SunderPackageArchiveInspector.ExtractAndValidateAsync(archive, Path.Combine(_root, "node-import-verified"));
        Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
        var manifest = validation.Manifest!;
        Assert.Equal(2, manifest.Targets!.Count);
        Assert.Equal(provider ? "required" : "optional", Assert.Single(manifest.DependsOn!).Presence);
        Assert.Equal("imported", Assert.Single(manifest.ContractBundles!)!.Source);
        if (provider)
        {
            Assert.Empty(manifest.UsesContracts!);
            Assert.Empty(manifest.PackageApiImports!);
            Assert.Equal("runtime", Assert.Single(manifest.Provides!)!.Role);
            var imported = Assert.Single(manifest.ProviderImports!)!;
            Assert.Equal("extension", imported.Key);
            Assert.Equal(ContractId + ".provider", Assert.Single(imported.ProviderRefs!)!.ProviderId);
        }
        else
        {
            var roles = scoped ? new[] { "runtime" } : ["app", "runtime"];
            Assert.Equal(roles, manifest.UsesContracts!.Select(use => use!.Role).Order(StringComparer.Ordinal));
            Assert.All(manifest.UsesContracts!, use => Assert.False(use!.Required));
            Assert.Empty(manifest.Provides!);
            Assert.Empty(manifest.ProviderImports!);
            var import = Assert.Single(manifest.PackageApiImports!)!;
            Assert.Equal("optional", import.Presence);
            Assert.Equal(roles, import.UseRefs!.Select(use => use!.Role).Order(StringComparer.Ordinal));
            Assert.Equal(scoped ? "contracts" : null, import.Selection);
            if (scoped)
            {
                Assert.Equal(["discover"], Assert.Single(manifest.UsesContracts!)!.Actions);
                Assert.All(manifest.Targets!, target => Assert.Equal(target!.Role == "runtime",
                    target.RequiredHostCapabilities!.Contains("package-api.selection.v1")));
            }
        }
        var original = SunderRpcAuthoringDocuments.ReadContractLock(LockPath);
        var node = SunderRpcAuthoringDocuments.ReadContractLock(Path.Combine(_root, "node-import/sunder-contracts.lock.json"));
        if (!provider) Assert.Equal(scoped ? ["runtime"] : new[] { "app", "runtime" }, node.PackageImports[DependencyId].ConsumerRoles);
        Assert.Equal(SunderRpcAuthoringDocuments.ValidatePackagePublicInventory(original.PackageArtifacts[DependencyId]).ToCanonicalUtf8(),
            SunderRpcAuthoringDocuments.ValidatePackagePublicInventory(node.PackageArtifacts[DependencyId]).ToCanonicalUtf8());
        if (!scoped) return;

        File.Copy(Fixture("authoring/conformance/valid/minimal-contract-lock.json"), LockPath, overwrite: true);
        using var http = new HttpClient(new RestoreHandler(_ => throw new InvalidOperationException("Offline selection attempted HTTP.")));
        var request = new SunderRpcPackageApiRequest("Add", DependencyId, VersionRange: ">=1.0.0 <2.0.0",
            RegistryOrigin: "https://registry.example/", Presence: "optional", Candidate: candidate,
            ConsumerRoles: "runtime", Services: ContractId + ":discover");
        var selected = await new SunderRpcPackageApiCommands(new(http)).ExecuteAsync(LockPath, _cache, request);
        Assert.Equal(selected.ContractLock.ExactBytes, node.ExactBytes);
        var csharp = ReadJson(Assert.Single(Generate().AuthoringReceipts).ItemSpec);
        var typescript = ReadJson(Path.Combine(_root, "node-import/.sunder/generated/rpc/authoring-receipt.v1.json"));
        foreach (var field in new[] { "lockSha256", "packageArtifacts", "contracts", "bundles", "packageApiImports", "uses" })
            Assert.True(csharp[field] is not null && JsonNode.DeepEquals(csharp[field], typescript[field]), field);
    }
}
