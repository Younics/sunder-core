using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed class ImportedPackageTransactionTests
{
    [Theory]
    [InlineData("compatible")]
    [InlineData("scoped")]
    [InlineData("descriptor")]
    [InlineData("range")]
    public async Task RegistryProvenanceSurvivesLocalCompatibleUpdatesWithoutPinningRestoreContent(string change)
    {
        using var fixture = new Fixture(scoped: change == "scoped");
        var owner = fixture.Archive("example.authority", "1.0.1");
        var consumer = fixture.Archive("example.consumer", "1.0.0", imported: true);
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, consumer.Identity]);
        var stage = await fixture.Coordinator.PrepareStageAsync([
            fixture.RegistryInstall(owner), fixture.RegistryInstall(consumer) with { ResolutionPolicy = fixture.Resolution },
        ]);
        Assert.True(stage.Success, stage.Failure?.Message);
        Assert.True((await fixture.Coordinator.CommitStageAsync(stage.Stage!.StageId)).Success);
        var installedConsumer = (await fixture.Store.ListAsync()).Single(package => package.PackageId == consumer.Identity.PackageId);
        Assert.Equal(fixture.RestoredContent, installedConsumer.Compatibility!.Resolution.RestoreProvenance.Single().Artifact.Inventory.PackageContentIdentity);
        Assert.NotEqual(fixture.RestoredContent, owner.Identity.PackageContentIdentity);
        var before = await File.ReadAllBytesAsync(fixture.Policy.Paths.StateFilePath);

        var replacement = fixture.Archive("example.authority", change == "range" ? "2.0.0" : "1.0.9", descriptorDrift: change == "descriptor");
        await fixture.Policy.RefreshAsync(packages: [replacement.Identity]);
        Task<PackageStoreStagePreparation> PrepareUpdate() => fixture.Coordinator.PrepareStageAsync([new PackageStoreMutation(PackageStoreMutationKind.Upgrade,
            "example.authority", replacement.Path)]);
        if (change is not ("compatible" or "scoped"))
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(PrepareUpdate);
            Assert.Contains(PackagePolicyErrorCodes.ContractAuthorityReleaseConflict, failure.Message);
            Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Policy.Paths.StateFilePath));
            Assert.False(fixture.Coordinator.HasPreparedStages);
            return;
        }
        var update = await PrepareUpdate();
        Assert.True(update.Success, update.Failure?.Message);
        Assert.True((await fixture.Coordinator.CommitStageAsync(update.Stage!.StageId)).Success);
        var packages = await fixture.Store.ListAsync();
        Assert.Equal("1.0.9", packages.Single(package => package.PackageId == "example.authority").Version);
        var retained = packages.Single(package => package.PackageId == "example.consumer").Compatibility!;
        Assert.Equal(fixture.RestoredContent, retained.Resolution.RestoreProvenance.Single().Artifact.Inventory.PackageContentIdentity);
        Assert.Equal(installedConsumer.ContentIdentity, packages.Single(package => package.PackageId == "example.consumer").ContentIdentity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedSuspensionMigratesCatalogAndAllowsExplicitEnableAfterAllBlockersClear(bool updateConsumer)
    {
        using var fixture = new Fixture();
        var owner = fixture.Archive("example.authority", "1.0.1");
        var support = fixture.Archive("example.support", "1.0.0");
        var consumer = fixture.Archive("example.consumer", "1.0.0", imported: true, supportRange: ">=1.0.0 <2.0.0");
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, support.Identity, consumer.Identity]);
        var first = await fixture.Coordinator.PrepareStageAsync([fixture.RegistryInstall(owner), fixture.RegistryInstall(support),
            fixture.RegistryInstall(consumer) with { ResolutionPolicy = fixture.Resolution }]);
        Assert.True((await fixture.Coordinator.CommitStageAsync(first.Stage!.StageId)).Success);
        var path = fixture.Policy.Paths.StateFilePath;
        var legacy = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        legacy["schemaVersion"] = 1;
        await File.WriteAllTextAsync(path, legacy.ToJsonString());
        var oldBytes = await File.ReadAllBytesAsync(path);
        var original = (await fixture.Store.ListAsync()).Single(value => value.PackageId == consumer.Identity.PackageId);
        var incompatible = fixture.Archive("example.authority", "1.5.0", descriptorDrift: true);
        var nextSupport = fixture.Archive("example.support", "2.0.0");
        await fixture.Policy.RefreshAsync(packages: [incompatible.Identity, nextSupport.Identity, consumer.Identity]);
        var update = fixture.RegistryInstall(incompatible) with { Kind = PackageStoreMutationKind.Upgrade, PackageId = owner.Identity.PackageId };
        var stage = await fixture.Coordinator.PrepareStageAsync([update, fixture.RegistryInstall(nextSupport) with
            { Kind = PackageStoreMutationKind.Upgrade, PackageId = support.Identity.PackageId }, new PackageRegistryMetadataMutation(original, original with
            { IsEnabled = false, DependencySuspension = new(true, [owner.Identity.PackageId, support.Identity.PackageId]) })]);
        Assert.True(stage.Success, stage.Failure?.Message);
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(path));
        Assert.True((await fixture.Coordinator.CommitStageAsync(stage.Stage!.StageId)).Success);
        Assert.Equal(2, JsonNode.Parse(await File.ReadAllTextAsync(path))!["schemaVersion"]!.GetValue<int>());
        var restarted = new InstalledPackageStore(fixture.Policy.Paths);
        var blocked = await restarted.GetAsync(original.PackageId);
        Assert.False(blocked!.IsEnabled);
        Assert.Equal([owner.Identity.PackageId, support.Identity.PackageId], blocked.DependencySuspension!.Blockers);
        Assert.Equal(original.Provenance, blocked.Provenance);
        Assert.Equal(original.ContentInventory, blocked.ContentInventory);
        Assert.Equal(original.InstalledAtUtc, blocked.InstalledAtUtc);
        var enable = new PackageStoreMutation(PackageStoreMutationKind.Enable, original.PackageId);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Coordinator.PrepareStageAsync([enable]));
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, nextSupport.Identity, consumer.Identity]);
        var partial = await fixture.Coordinator.PrepareStageAsync([fixture.RegistryInstall(owner) with
            { Kind = PackageStoreMutationKind.Upgrade, PackageId = owner.Identity.PackageId, AllowDowngrade = true }]);
        Assert.True((await fixture.Coordinator.CommitStageAsync(partial.Stage!.StageId)).Success);
        Assert.Equal([support.Identity.PackageId], (await restarted.GetAsync(original.PackageId))!.DependencySuspension!.Blockers);
        var replacement = updateConsumer
            ? fixture.Archive(original.PackageId, "1.1.0", imported: true, supportRange: ">=2.0.0")
            : support;
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, updateConsumer ? nextSupport.Identity : support.Identity,
            updateConsumer ? replacement.Identity : consumer.Identity]);
        var restore = await fixture.Coordinator.PrepareStageAsync([fixture.RegistryInstall(replacement) with
            { Kind = PackageStoreMutationKind.Upgrade, PackageId = replacement.Identity.PackageId, AllowDowngrade = !updateConsumer,
                ResolutionPolicy = updateConsumer ? fixture.Resolution : null }]);
        Assert.True(restore.Success, restore.Failure?.Message);
        Assert.True((await fixture.Coordinator.CommitStageAsync(restore.Stage!.StageId)).Success);
        var recovered = await restarted.GetAsync(original.PackageId);
        Assert.Null(recovered!.DependencySuspension);
        Assert.False(recovered.IsEnabled);
        var ready = await fixture.Coordinator.PrepareStageAsync([enable]);
        Assert.True((await fixture.Coordinator.CommitStageAsync(ready.Stage!.StageId)).Success);
        Assert.True((await restarted.GetAsync(original.PackageId))!.IsEnabled);
    }

    [Fact]
    public async Task OmittingAnIncompatibleOptionalImportKeepsTheConsumerEnabledAcrossRestart()
    {
        using var fixture = new Fixture();
        var owner = fixture.Archive("example.authority", "1.0.1");
        var consumer = fixture.Archive("example.consumer", "1.0.0", imported: true, optional: true);
        var included = new RegistryOptionalPackageDecision(consumer.Identity.PackageId, owner.Identity.PackageId, "included", owner.Identity, null);
        var originalPolicy = fixture.Resolution with { OptionalPackages = [included, included, included] };
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, consumer.Identity]);
        var initial = await fixture.Coordinator.PrepareStageAsync([fixture.RegistryInstall(owner),
            fixture.RegistryInstall(consumer) with { ResolutionPolicy = originalPolicy }]);
        Assert.True(initial.Success, initial.Failure?.Message);
        Assert.True((await fixture.Coordinator.CommitStageAsync(initial.Stage!.StageId)).Success);
        var original = (await fixture.Store.GetAsync(consumer.Identity.PackageId))!;
        Assert.Single(original.DependsOn);
        var replacement = fixture.Archive(owner.Identity.PackageId, "1.9.0", descriptorDrift: true);
        await fixture.Policy.RefreshAsync(packages: [replacement.Identity, consumer.Identity]);
        var omission = included with { Disposition = "omitted", SelectedPackage = null, ErrorCode = "package-api.package-unavailable" };
        var desired = original with { Compatibility = original.Compatibility! with { Resolution = originalPolicy with { OptionalPackages = [omission] } } };
        var transfers = new RuntimeContentTransferStore(fixture.Policy.Paths);
        var host = new RuntimePackageSessionTestHost(NullLogger<RuntimePackageSessionTestHost>.Instance, fixture.Store,
            new(fixture.Policy.Paths), packageStoreCoordinator: fixture.Coordinator, transferStore: transfers);
        try
        {
            var startup = await host.LoadStartupDevPackagesAsync([]);
            Assert.True(startup.Success, startup.Message);
            using var callers = new RuntimeRpcAppSessionManager(host.SessionOwner.State, new());
            var before = await OpenViewCallerAsync();
            Assert.Contains(callers.GetRequired(before.SessionId).RpcContractUses, use => use.ContractId == "example.api");
            await using var archive = File.OpenRead(replacement.Path);
            var upload = await transfers.CreateUploadAsync(RuntimeUploadKind.Package, archive, archive.Length, null, null, null,
                host.SessionGeneration, CancellationToken.None);
            using var zip = ZipFile.OpenRead(replacement.Path);
            using var manifest = zip.GetEntry(SunderPackageFormat.ManifestPath)!.Open();
            var metadata = new RegistryPackageUploadMetadata(fixture.RegistryInstall(replacement).Provenance!,
                Convert.ToHexStringLower(SHA256.HashData(manifest)), []);
            var stage = await host.InstalledLifecycle.StageRegistryAsync(new([new(PackageStoreMutationKind.Upgrade, owner.Identity.PackageId, upload.UploadId)]),
                new Dictionary<string, RegistryPackageUploadMetadata> { [upload.UploadId] = metadata }, await fixture.Store.ListAsync(),
                metadata: [new(original, desired)]);
            Assert.True(stage.Success, stage.OperationResult.Message);
            var published = await host.CommitPackageStoreStageAsync(stage.StageId!);
            Assert.True(published.Success && published.RuntimeSessionApplied, published.Message);
            var state = host.GetSessionPackages().Single(package => package.PackageId == original.PackageId);
            Assert.True(state.IsEnabled);
            Assert.Equal(PackageReadinessState.Ready, state.Readiness);
            Assert.Throws<SunderRpcException>(() => callers.GetRequired(before.SessionId));
            var after = await OpenViewCallerAsync();
            Assert.DoesNotContain(callers.GetRequired(after.SessionId).RpcContractUses, use => use.ContractId == "example.api");

            Task<RuntimeRpcAppSessionDescriptor> OpenViewCallerAsync()
            {
                var source = host.GetActiveRuntimePackageSources().Single(value => value.PackageId == original.PackageId);
                var target = source.Manifest!.Targets!.Single(value => value!.Role == "app")!;
                return callers.OpenAsync(new(original.PackageId, original.Version, RuntimeRpcPackageMetadata.GetManifestSha256(source.ContentIndex!),
                    PackageTargetSelection.ToDescriptor(target), host.SessionGeneration, Guid.NewGuid()), CancellationToken.None);
            }
        }
        finally { await host.ShutdownAsync(); }
        var retained = (await new InstalledPackageStore(fixture.Policy.Paths).GetAsync(consumer.Identity.PackageId))!;
        Assert.True(retained.IsEnabled);
        Assert.Null(retained.DependencySuspension);
        Assert.Empty(retained.DependsOn);
        Assert.Equal(original.ContentIdentity, retained.ContentIdentity);
        Assert.Equal(omission, Assert.Single(retained.Compatibility!.Resolution.OptionalPackages));
        var source = await PackageCompatibilityAuthority.ReadSourceAsync(retained, CancellationToken.None);
        Assert.False(PackageCompatibilityAuthority.DevelopmentUseEnabled(source, "app", "example.api", "1.0.0"));
    }

    [Fact]
    public async Task IncompleteRestoreInventoryCannotPrepareAnImportedInstallation()
    {
        using var fixture = new Fixture();
        var owner = fixture.Archive("example.authority", "1.0.1");
        var consumer = fixture.Archive("example.consumer", "1.0.0", imported: true);
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, consumer.Identity]);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Coordinator.PrepareStageAsync([fixture.RegistryInstall(owner), fixture.RegistryInstall(consumer) with
        { ResolutionPolicy = fixture.Resolution with { RestoreProvenance = [] } }]));
        Assert.Empty(await fixture.Store.ListAsync());
        Assert.False(fixture.Coordinator.HasPreparedStages);
    }

    [Theory]
    [InlineData("add-output", false, true)]
    [InlineData("unrelated-method", false, true)]
    [InlineData("remove-output-member", true, true)]
    [InlineData("remove-output-member", false, false)]
    [InlineData("required-method", false, false)]
    [InlineData("range", false, false)]
    public async Task UnchangedConsumerArchive_UpdatesProviderUsingRequiredSurfaceAndConsumerRange(string change, bool narrowView, bool compatible)
    {
        using var fixture = new Fixture();
        var owner = fixture.Archive("example.authority", "1.0.1");
        var consumer = fixture.Archive("example.consumer", "1.0.0", imported: true, consumerRequirements: true, narrowView: narrowView);
        var archiveBytes = await File.ReadAllBytesAsync(consumer.Path);
        await fixture.Policy.RefreshAsync(packages: [owner.Identity, consumer.Identity]);
        var stage = await fixture.Coordinator.PrepareStageAsync([fixture.RegistryInstall(owner), fixture.RegistryInstall(consumer) with { ResolutionPolicy = fixture.Resolution }]);
        Assert.True(stage.Success, stage.Failure?.Message);
        Assert.True((await fixture.Coordinator.CommitStageAsync(stage.Stage!.StageId)).Success);
        var original = (await fixture.Store.ListAsync()).Single(package => package.PackageId == consumer.Identity.PackageId);
        var replacement = fixture.Archive("example.authority", change == "range" ? "2.0.0" : "1.9.0", evolution: change);
        await fixture.Policy.RefreshAsync(packages: [replacement.Identity]);
        async Task<PackageStoreStagePreparation> Prepare() => await fixture.Coordinator.PrepareStageAsync([
            new PackageStoreMutation(PackageStoreMutationKind.Upgrade, "example.authority", replacement.Path)]);
        if (!compatible) await Assert.ThrowsAsync<InvalidDataException>(Prepare);
        else
        {
            var update = await Prepare();
            Assert.True(update.Success, update.Failure?.Message);
            Assert.True((await fixture.Coordinator.CommitStageAsync(update.Stage!.StageId)).Success);
            var retained = (await fixture.Store.ListAsync()).Single(package => package.PackageId == consumer.Identity.PackageId);
            Assert.Equal(original.ContentIdentity, retained.ContentIdentity);
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(original.Compatibility!.Resolution.RestoreProvenance),
                JsonSerializer.SerializeToUtf8Bytes(retained.Compatibility!.Resolution.RestoreProvenance));
        }
        Assert.Equal(archiveBytes, await File.ReadAllBytesAsync(consumer.Path));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TemporaryDirectoryScope _temporary = TemporaryDirectoryScope.Create("sunder-import-transactions");
        private readonly SunderRpcContractDescriptor _contract = SunderRpcContractDescriptor.Parse("""
            {"descriptorVersion":1,"schemaProfile":"sunder.rpc.values.v1","contractId":"example.api","version":"1.0.0","errors":{},
             "services":{"service":{"methods":{"call":{"kind":"unary","idempotency":"none","errors":[],"requestSchema":{"$ref":"#/$defs/Request"},"responseSchema":{"$ref":"#/$defs/Response"}},
             "other":{"kind":"unary","idempotency":"none","errors":[],"requestSchema":{"$ref":"#/$defs/Request"},"responseSchema":{"$ref":"#/$defs/Response"}}}}},
             "$defs":{"Request":{"type":"object","properties":{},"required":[],"additionalProperties":false},
             "Response":{"type":"object","properties":{"name":{"type":"string"},"unrelated":{"type":"string"}},"required":["name"],"additionalProperties":false}}}
            """u8.ToArray());
        private readonly RegistryPackagePublicApiInventoryResponseV1 _inventory;
        internal ActivePolicyTestContext Policy { get; } = new();
        internal InstalledPackageStore Store { get; }
        internal PackageStoreCoordinator Coordinator { get; }
        internal string RestoredContent { get; } = new('e', 64);
        internal RegistryPackageResolutionPolicy Resolution { get; }
        internal Fixture(bool scoped = false)
        {
            RuntimeLocalState.EnsureInitialized(Policy.Paths.RootPath);
            Store = new(Policy.Paths);
            Coordinator = new(Policy.Paths, Store, new(Policy.Paths), packagePolicies: Policy.Cache);
            var contracts = new List<RegistryPackagePublicApiContractV1>();
            void Add(SunderRpcContractDescriptor descriptor) => contracts.Add(new(descriptor.ContractId, descriptor.Version,
                descriptor.GetCanonicalUtf8().Length, descriptor.Sha256, descriptor.AbiSha256, "owned", "package", "example.authority", "1.0.0", RestoredContent));
            Add(_contract);
            if (scoped)
            {
                var other = JsonNode.Parse(_contract.GetCanonicalUtf8())!;
                other["contractId"] = "example.unused";
                Add(SunderRpcContractDescriptor.Parse(JsonSerializer.SerializeToUtf8Bytes(other)));
            }
            var inventory = new RegistryPackagePublicApiInventoryV1(1, "example.authority", "1.0.0", RestoredContent, contracts.Count, contracts);
            var hash = SunderPackagePublicApiInventory.Parse(JsonSerializer.SerializeToUtf8Bytes(inventory,
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })).PublicInventorySha256;
            _inventory = new(inventory, hash);
            Resolution = new(new(1, ActivePolicyTestContext.Hash("package-policy-1")), [],
                [new(ActivePolicyTestContext.Origin, _inventory, ">=1.0.0 <2.0.0", false, [])], [], []);
        }

        internal ArchiveInput Archive(string id, string version, bool imported = false, bool descriptorDrift = false,
            bool consumerRequirements = false, bool narrowView = false, string? evolution = null, bool optional = false,
            string? supportRange = null)
        {
            var root = _temporary.GetPath(id + "-" + version);
            var descriptor = _contract;
            if (evolution is not null)
            {
                var json = JsonNode.Parse(_contract.GetCanonicalUtf8())!;
                json["version"] = "2.0.0";
                var methods = json["services"]!["service"]!["methods"]!.AsObject();
                if (evolution == "unrelated-method") methods.Remove("other");
                else if (evolution == "required-method") methods.Remove("call");
                else if (evolution == "remove-output-member") json["$defs"]!["Response"]!["properties"]!.AsObject().Remove("unrelated");
                else json["$defs"]!["Response"]!["properties"]!["added"] = new JsonObject { ["type"] = "string" };
                descriptor = SunderRpcContractDescriptor.Parse(JsonSerializer.SerializeToUtf8Bytes(json));
            }
            if (descriptorDrift)
            {
                var json = JsonNode.Parse(_contract.GetCanonicalUtf8())!;
                json["$defs"]!["Request"]!["title"] = "Only an annotation changed";
                descriptor = SunderRpcContractDescriptor.Parse(JsonSerializer.SerializeToUtf8Bytes(json));
                Assert.Equal(_contract.AbiSha256, descriptor.AbiSha256);
                Assert.NotEqual(_contract.Sha256, descriptor.Sha256);
            }
            List<InstalledPackageDependencyRecord> dependencies = [];
            if (imported) dependencies.Add(new("example.authority", ">=1.0.0 <2.0.0"));
            if (supportRange is not null) dependencies.Add(new("example.support", supportRange));
            CanonicalPackageTestBuilder.WriteExplodedPackage(root, id, version, typeof(ImportedPackageTransactionTests).Assembly.Location,
                roles: ["app"], dependencies: dependencies, contractBundles: [new()
                {
                    Source = imported ? "imported" : "owned", AuthorityKind = "package", AuthorityId = imported ? "example.authority" : id,
                    SelectedAuthorityRelease = imported ? "1.0.0" : null, SelectedAuthorityContentIdentity = imported ? RestoredContent : null,
                    ContractId = descriptor.ContractId, Version = descriptor.Version, DescriptorPath = "contracts/api.json",
                    DescriptorSha256 = descriptor.Sha256, AbiSha256 = descriptor.AbiSha256, Exposure = "public",
                }], usesContracts: imported ? [new() { Role = "app", ContractId = descriptor.ContractId, ContractVersion = descriptor.Version,
                     AbiSha256 = descriptor.AbiSha256, Required = false, Actions = ["discover", "invoke"],
                     ConsumerRequirements = consumerRequirements ? JsonSerializer.SerializeToElement(new SunderRpcConsumerRequirements(_contract, [new("service", "call")],
                         narrowView ? new Dictionary<string, IReadOnlyList<string>> { ["Response"] = ["name"] } : null).ToJson()) : null }] : []);
            if (imported)
            {
                var path = Path.Combine(root, SunderPackageFormat.ManifestPath);
                var json = JsonNode.Parse(File.ReadAllText(path))!;
                if (optional) json["dependsOn"]![0]!["presence"] = "optional";
                var scoped = _inventory.Inventory.PublicContractCount > 1;
                if (scoped)
                {
                    foreach (var target in json["targets"]!.AsArray()) target!["requiredHostCapabilities"]!.AsArray().Add("package-api.selection.v1");
                    json["usesContracts"]![0]!["actions"] = new JsonArray("discover");
                }
                if (consumerRequirements)
                    foreach (var target in json["targets"]!.AsArray()) target!["requiredHostCapabilities"]!.AsArray().Add("rpc.consumer-requirements.v1");
                var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
                json["packageArtifactImports"] = JsonSerializer.SerializeToNode(new[] { new SunderPackageArtifactImportManifest
                {
                    PackageId = "example.authority", RequestedVersionRange = ">=1.0.0 <2.0.0", IncludePrerelease = false,
                    SelectedPackageVersion = "1.0.0", SelectedPackageContentIdentity = RestoredContent, PublicContractCount = _inventory.Inventory.PublicContractCount,
                    PublicInventorySha256 = _inventory.PublicInventorySha256, AuthorityConstraints = [new() { AuthorityKind = "package", AuthorityId = "example.authority",
                        SelectedAuthorityRelease = "1.0.0", SelectedAuthorityContentIdentity = RestoredContent }],
                } }, options);
                json["packageApiImports"] = JsonSerializer.SerializeToNode(new[] { new SunderPackageApiImportManifest
                {
                    PackageId = "example.authority", Presence = optional ? "optional" : "required", BundleRefs = [new() { ContractId = "example.api", ContractVersion = "1.0.0" }],
                    Selection = scoped ? "contracts" : null,
                    UseRefs = [new() { Role = "app", ContractId = "example.api", ContractVersion = "1.0.0" }],
                } }, options);
                File.WriteAllText(path, json.ToJsonString());
            }
            Directory.CreateDirectory(Path.Combine(root, "payload", "shared", "contracts"));
            File.WriteAllBytes(Path.Combine(root, "payload", "shared", "contracts", "api.json"), descriptor.GetCanonicalUtf8());
            CanonicalPackageTestBuilder.WriteContentIndex(root);
            var archive = root + ".sunderpkg";
            ZipFile.CreateFromDirectory(root, archive);
            return new(archive, new(id, version, PackageSessionPreparer.ComputeContentIdentity(root)));
        }

        internal PackageStoreMutation RegistryInstall(ArchiveInput archive) => new(PackageStoreMutationKind.Install, ArchiveFilePath: archive.Path,
            Provenance: new(InstalledPackageSourceKind.Registry, InstalledPackageVersionPolicy.ExplicitVersion, ActivePolicyTestContext.Origin + "/",
                archive.Identity.PackageId, RequestedVersion: archive.Identity.Version, SourceIdentity: archive.Identity.PackageContentIdentity));
        public void Dispose() { Policy.Dispose(); _temporary.Dispose(); }
    }
    private sealed record ArchiveInput(string Path, RegistryPackageVersionIdentity Identity);
}
