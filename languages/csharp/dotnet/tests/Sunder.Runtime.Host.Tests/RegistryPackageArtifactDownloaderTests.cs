using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed partial class RegistryPackageArtifactDownloaderTests
{
    private const string Origin = "https://registry.example/";
    private const string PackageId = "test.projection.composition";
    private const string Version = "1.0.0";

    [Fact]
    public async Task ImportedContracts_RetainSourceGraphAndStillRequireCompleteGraphAuthority()
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(
                root, "imported", new string('a', 64), "imported authority",
                includeContractUses: true, importContract: true);
            await using var provider = CreateProvider(root, fixture.ContentByUrl);

            var upload = await provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                new Uri(Origin),
                CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets),
                RuntimeSelection(), [], CancellationToken.None);
            var transfers = provider.GetRequiredService<RuntimeContentTransferStore>();
            var sessions = provider.GetRequiredService<PackageSessionLifecycleService>();
            var lease = transfers.AcquireUpload(upload.UploadId, RuntimeUploadKind.Package, sessions.Generation, consume: false);
            Assert.NotNull(lease);
            var composed = await SunderPackageArchiveInspector.ExtractAndValidateProjectionSetAsync(lease.FilePath, Path.Combine(root, "composed"), RuntimeKeys());
            Assert.True(composed.Success, string.Join(" | ", composed.Errors));
            var imported = Assert.Single(composed.Manifest!.PackageApiImports!);
            Assert.Equal(new[] { "app", "runtime" }, imported!.UseRefs!.Select(use => use!.Role));
            Assert.Equal(new[] { "app", "runtime" }, composed.Manifest.UsesContracts!.Select(use => use!.Role));
            Assert.Equal("other.package", Assert.Single(composed.Manifest.PackageArtifactImports!)!.PackageId);
            Assert.Equal(new string('c', 64), Assert.Single(composed.Manifest.PackageArtifactImports!)!.PublicInventorySha256);
            Assert.Equal("imported", Assert.Single(composed.Manifest.ContractBundles!)!.Source);
            Assert.Contains(PackagePolicyErrorCodes.PolicyRequired, Assert.Throws<InvalidDataException>(() =>
                PackageCompatibilityAuthority.ValidateGraph([new(PackageId, PackageSourceKind.Installed, Path.Combine(root, "composed"),
                    ContentIdentity: new string('a', 64), Manifest: composed.Manifest)])).Message);

            var source = Path.Combine(root, "artifacts", "imported", "source");
            var original = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(source);
            var projected = await PackageProjectionMaterializer.MaterializeCurrentRidInstallPackageAsync(source,
                Path.Combine(root, "local-projection"), original.Manifest!, original.ContentIndex!,
                RuntimeInformation.RuntimeIdentifier, CancellationToken.None);
            Assert.True(projected.Success, string.Join(" | ", projected.Errors));
            Assert.Equal(2, Assert.Single(projected.Manifest!.PackageApiImports!)!.UseRefs!.Count);
            Assert.Equal(imported.BundleRefs!.Count, Assert.Single(projected.Manifest.PackageApiImports!)!.BundleRefs!.Count);

            var archivePath = Path.Combine(root, "imported.sunderpkg");
            ZipFile.CreateFromDirectory(source, archivePath);
            var paths = new RuntimePackagePaths(Path.Combine(root, "store"));
            var coordinator = new PackageStoreCoordinator(paths, new(paths), new(paths),
                packagePolicies: new(paths, new PolicyContinuousClock()));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => coordinator.PrepareStageAsync(
                [new PackageStoreMutation(PackageStoreMutationKind.Install, ArchiveFilePath: archivePath)]));
            Assert.Contains("rpc-authoring.hash-mismatch", error.Message);
            Assert.False(coordinator.HasPreparedStages);
            Assert.False(Directory.Exists(paths.GetInstalledPackagePath(PackageId, Version)));
            transfers.DiscardUpload(upload.UploadId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAsync_PreservesCompleteManifestWhileAcquiringOnlySelectedPayloads()
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(
                root,
                "role-filtering",
                sourceArchiveSha256: new string('a', 64),
                summary: "same source",
                includeContractUses: true);
            await using var provider = CreateProvider(root, fixture.ContentByUrl);

            var upload = await provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                new Uri(Origin),
                CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets),
                RuntimeSelection(),
                [],
                CancellationToken.None);

            var transfers = provider.GetRequiredService<RuntimeContentTransferStore>();
            var sessions = provider.GetRequiredService<PackageSessionLifecycleService>();
            var lease = transfers.AcquireUpload(
                upload.UploadId,
                RuntimeUploadKind.Package,
                sessions.Generation,
                consume: false);
            Assert.NotNull(lease);
            var validation = await SunderPackageArchiveInspector.ExtractAndValidateProjectionSetAsync(
                lease!.FilePath,
                Path.Combine(root, "composed"), RuntimeKeys());

            Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
            Assert.Equal(2, fixture.Targets.Count);
            Assert.Equal(2, validation.Manifest!.Targets!.Count);
            Assert.Equal(2, validation.Manifest.UsesContracts!.Count);
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(root, "artifacts", "role-filtering", "source", SunderPackageFormat.ManifestPath)),
                await File.ReadAllBytesAsync(Path.Combine(root, "composed", SunderPackageFormat.ManifestPath)));
            Assert.NotNull(validation.Manifest.PackageArtifactImports);
            Assert.NotNull(validation.Manifest.PackageApiImports);
            Assert.NotNull(validation.Manifest.ProviderImports);
            Assert.NotNull(validation.Manifest.PlatformImports);
            transfers.DiscardUpload(upload.UploadId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAsync_AcceptsCompleteSixRidInventoryAndSelectsOnlyCurrentRidProjection()
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(
                root,
                "universal",
                sourceArchiveSha256: new string('a', 64),
                summary: "universal",
                roles: [SunderPackageFormat.RuntimeHostRole],
                runtimeIdentifiers: SunderPackageFormat.SupportedRuntimeIdentifiers);
            await using var provider = CreateProvider(root, fixture.ContentByUrl);

            var upload = await provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                new Uri(Origin),
                CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets),
                RuntimeSelection(),
                [],
                CancellationToken.None);

            Assert.Equal(SunderPackageFormat.SupportedRuntimeIdentifiers.Count, fixture.Targets.Count);
            var transfers = provider.GetRequiredService<RuntimeContentTransferStore>();
            var sessions = provider.GetRequiredService<PackageSessionLifecycleService>();
            var lease = transfers.AcquireUpload(
                upload.UploadId,
                RuntimeUploadKind.Package,
                sessions.Generation,
                consume: false);
            Assert.NotNull(lease);
            var validation = await SunderPackageArchiveInspector.ExtractAndValidateProjectionSetAsync(
                lease!.FilePath,
                Path.Combine(root, "universal-composed"), RuntimeKeys());

            Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
            Assert.Equal(SunderPackageFormat.SupportedRuntimeIdentifiers.Count, validation.Manifest!.Targets!.Count);
            Assert.All(validation.ContentIndex!.Files!.Where(file => file!.Path!.StartsWith("payload/runtime/", StringComparison.Ordinal)),
                file => Assert.StartsWith($"payload/runtime/{RuntimeInformation.RuntimeIdentifier}/", file!.Path));
            Assert.False((await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(Path.Combine(root, "universal-composed"))).Success);
            transfers.DiscardUpload(upload.UploadId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "sourceArchiveSha256")]
    [InlineData(true, "manifestSha256")]
    public async Task DownloadAsync_RejectsMixedProjectionSourceIdentity(
        bool mixManifest,
        string expectedIdentity)
    {
        var root = CreateTempDirectory();
        try
        {
            var first = await CreateProjectionFixtureAsync(
                root,
                "first",
                sourceArchiveSha256: new string('a', 64),
                summary: mixManifest ? "first manifest" : "same manifest");
            var second = await CreateProjectionFixtureAsync(
                root,
                "second",
                sourceArchiveSha256: mixManifest ? new string('a', 64) : new string('b', 64),
                summary: mixManifest ? "second manifest" : "same manifest");
            var contentByUrl = first.ContentByUrl
                .Concat(second.ContentByUrl)
                .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
            await using var provider = CreateProvider(root, contentByUrl);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                    new Uri(Origin),
                    CreatePlanItem(first.SharedArtifact, second.RuntimeArtifact, second.Targets),
                    RuntimeSelection(),
                    [],
                    CancellationToken.None));

            Assert.Contains(expectedIdentity, exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("wrong-rid")]
    public async Task DownloadAsync_RejectsArtifactInventoryThatDoesNotExactlyMatchCurrentRidTargets(
        string mismatch)
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(
                root,
                "inventory",
                sourceArchiveSha256: new string('a', 64),
                summary: "inventory");
            var item = CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets);
            item = mismatch switch
            {
                "missing" => item with { Artifacts = [fixture.SharedArtifact] },
                "extra" => item with { Artifacts = [fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.RuntimeArtifact] },
                _ => item with
                {
                    Artifacts =
                    [
                        fixture.SharedArtifact,
                        fixture.RuntimeArtifact with { Rid = AlternateRid() },
                    ],
                },
            };
            await using var provider = CreateProvider(root, fixture.ContentByUrl);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                    new Uri(Origin),
                    item,
                    RuntimeSelection(),
                    [],
                    CancellationToken.None));

            Assert.Contains("install-plan", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAsync_RejectsPlanTargetMetadataThatDiffersFromProjectionManifest()
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(
                root,
                "target-metadata",
                sourceArchiveSha256: new string('a', 64),
                summary: "target metadata");
            var item = CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets) with
            {
                Targets = fixture.Targets.Select(target =>
                    target.Role == SunderPackageFormat.RuntimeHostRole
                    && target.Rid == RuntimeInformation.RuntimeIdentifier
                        ? target with { EntryPoint = "lib/not-the-worker" }
                        : target).ToArray(),
            };
            await using var provider = CreateProvider(root, fixture.ContentByUrl);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                    new Uri(Origin),
                    item,
                    RuntimeSelection(),
                    [],
                    CancellationToken.None));

            Assert.Contains("does not exactly match", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAsync_RejectsIncompletePlanTargetMetadataInventory()
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(
                root,
                "incomplete-target-inventory",
                sourceArchiveSha256: new string('a', 64),
                summary: "incomplete target inventory");
            var item = CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets) with
            {
                Targets = fixture.Targets
                    .Where(target => target.Role == SunderPackageFormat.RuntimeHostRole)
                    .ToArray(),
            };
            await using var provider = CreateProvider(root, fixture.ContentByUrl);

            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                provider.GetRequiredService<RegistryPackageArtifactDownloader>().DownloadAsync(
                    new Uri(Origin),
                    item,
                    RuntimeSelection(),
                    [],
                    CancellationToken.None));

            Assert.Contains("target inventory", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ProjectionFixture> CreateProjectionFixtureAsync(
        string root,
        string name,
        string sourceArchiveSha256,
        string summary,
        bool includeContractUses = false,
        IReadOnlyList<string>? roles = null,
        IReadOnlyList<string>? runtimeIdentifiers = null,
        bool importContract = false,
        Action<JsonObject, SunderRpcContractDescriptor>? configureManifest = null)
    {
        var artifactRoot = Path.Combine(root, "artifacts", name);
        var sourceRoot = Path.Combine(artifactRoot, "source");
        var contract = SunderRpcContractDescriptor.Parse(CreateContractDescriptor());
        var contractBundle = new SunderPackageContractBundleManifest
        {
            Source = importContract ? "imported" : "owned",
            AuthorityKind = "package",
            AuthorityId = importContract ? "other.package" : PackageId,
            SelectedAuthorityRelease = importContract ? "1.0.0" : null,
            SelectedAuthorityContentIdentity = importContract ? new string('b', 64) : null,
            ContractId = contract.ContractId,
            Version = contract.Version,
            DescriptorPath = "contracts/example.json",
            DescriptorSha256 = contract.Sha256,
            AbiSha256 = contract.AbiSha256,
            Exposure = SunderPackageFormat.PublicContractExposure,
        };
        var uses = includeContractUses
            ? new SunderPackageContractUseManifest?[]
            {
                CreateContractUse(SunderPackageFormat.AppHostRole, contract),
                CreateContractUse(SunderPackageFormat.RuntimeHostRole, contract),
            }
            : [];
        CanonicalPackageTestBuilder.WriteExplodedPackage(
            sourceRoot,
            PackageId,
            Version,
            typeof(RegistryPackageArtifactDownloaderTests).Assembly.Location,
            roles: roles,
            dependencies: importContract ? [new InstalledPackageDependencyRecord("other.package", ">=1.0.0")] : null,
            runtimeIdentifiers: runtimeIdentifiers,
            contractBundles: [contractBundle],
            usesContracts: uses);

        var manifestPath = Path.Combine(sourceRoot, "manifest", "sunder-package.json");
        var manifestJson = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!.AsObject();
        manifestJson["summary"] = summary;
        if (importContract)
        {
            manifestJson["packageArtifactImports"] = JsonSerializer.SerializeToNode(new[]
            {
                new SunderPackageArtifactImportManifest
                {
                    PackageId = "other.package",
                    RequestedVersionRange = ">=1.0.0",
                    IncludePrerelease = false,
                    SelectedPackageVersion = "1.0.0",
                    SelectedPackageContentIdentity = new string('b', 64),
                    PublicContractCount = 1,
                    PublicInventorySha256 = new string('c', 64),
                    AuthorityConstraints =
                    [
                        new SunderPackageAuthorityConstraintManifest
                        {
                            AuthorityKind = "package",
                            AuthorityId = "other.package",
                            SelectedAuthorityRelease = "1.0.0",
                            SelectedAuthorityContentIdentity = new string('b', 64),
                        },
                    ],
                },
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            manifestJson["packageApiImports"] = JsonSerializer.SerializeToNode(new[]
            {
                new SunderPackageApiImportManifest
                {
                    PackageId = "other.package",
                    Presence = "required",
                    BundleRefs =
                    [
                        new SunderPackageContractReferenceManifest
                        {
                            ContractId = contract.ContractId,
                            ContractVersion = contract.Version,
                        },
                    ],
                    UseRefs = uses.Select(use => new SunderPackageContractUseReferenceManifest
                    {
                        Role = use!.Role,
                        ContractId = use.ContractId,
                        ContractVersion = use.ContractVersion,
                    }).ToArray(),
                },
            });
        }
        configureManifest?.Invoke(manifestJson, contract);
        await File.WriteAllTextAsync(
            manifestPath,
            manifestJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var contractPath = Path.Combine(sourceRoot, "payload", "shared", "contracts", "example.json");
        Directory.CreateDirectory(Path.GetDirectoryName(contractPath)!);
        await File.WriteAllBytesAsync(contractPath, contract.GetCanonicalUtf8());
        CanonicalPackageTestBuilder.WriteContentIndex(sourceRoot);

        var validation = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(sourceRoot);
        Assert.True(validation.Success, string.Join(Environment.NewLine, validation.Errors));
        var shared = await WriteProjectionAsync(
            artifactRoot,
            name,
            sourceRoot,
            validation,
            sourceArchiveSha256,
            SunderPackageProjectionKey.Shared);
        var runtime = await WriteProjectionAsync(
            artifactRoot,
            name,
            sourceRoot,
            validation,
            sourceArchiveSha256,
            SunderPackageProjectionKey.Runtime(RuntimeInformation.RuntimeIdentifier));
        var targets = validation.Manifest!.Targets!
            .Where(static target => target is not null)
            .Select(static target => ToRegistryTarget(target!))
            .OrderBy(static target => ProjectionOrder(target.Role))
            .ThenBy(static target => target.Rid, StringComparer.Ordinal)
            .ToArray();
        var content = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [shared.Artifact.DownloadUrl] = shared.Content,
            [runtime.Artifact.DownloadUrl] = runtime.Content,
        };
        RegistryPackageProjectionArtifact? app = null;
        if (validation.Manifest.Targets!.Any(target => target!.Role == "app" && target.Rid == RuntimeInformation.RuntimeIdentifier))
        {
            var projection = await WriteProjectionAsync(artifactRoot, name, sourceRoot, validation, sourceArchiveSha256, SunderPackageProjectionKey.App(RuntimeInformation.RuntimeIdentifier));
            app = projection.Artifact;
            content.Add(app.DownloadUrl, projection.Content);
        }
        return new ProjectionFixture(
            shared.Artifact,
            runtime.Artifact,
            targets,
            content) { AppArtifact = app };
    }

    private static async Task<(RegistryPackageProjectionArtifact Artifact, byte[] Content)> WriteProjectionAsync(
        string artifactRoot,
        string name,
        string sourceRoot,
        SunderPackageArchiveValidationResult validation,
        string sourceArchiveSha256,
        SunderPackageProjectionKey key)
    {
        var path = Path.Combine(artifactRoot, $"{key.Kind}-{key.Rid ?? "none"}.sunderprojection");
        var descriptor = await SunderPackageProjectionArchiveWriter.WriteAsync(
            sourceRoot,
            validation.Manifest!,
            validation.ContentIndex!,
            sourceArchiveSha256,
            key,
            path);
        var content = await File.ReadAllBytesAsync(path);
        var downloadUrl = new Uri(
            new Uri(Origin),
            $"artifacts/{name}-{key.Kind}-{key.Rid ?? "none"}.sunderprojection").AbsoluteUri;
        return (
            new RegistryPackageProjectionArtifact(
                key.Kind,
                key.Rid,
                Hash(content),
                content.LongLength,
                downloadUrl,
                descriptor.SourceArchiveSha256!,
                descriptor.ManifestSha256!,
                descriptor.ProjectionSha256!,
                descriptor.ProjectionFormatVersion),
            content);
    }

    private static SunderPackageContractUseManifest CreateContractUse(
        string role,
        SunderRpcContractDescriptor contract)
        => new()
        {
            Role = role,
            ContractId = contract.ContractId,
            ContractVersion = contract.Version,
            AbiSha256 = contract.AbiSha256,
            Required = true,
            Actions = [SunderPackageFormat.DiscoverContractAction, SunderPackageFormat.InvokeContractAction],
        };

    private static RegistryPackageInstallPlanItem CreatePlanItem(
        RegistryPackageProjectionArtifact shared,
        RegistryPackageProjectionArtifact runtime,
        IReadOnlyList<RegistryPackageTarget> targets)
        => new(
             PackageId,
             CurrentVersion: null,
             Version,
             PackageContentIdentity: new string('a', 64),
             ActionKind: RegistryPackageActionKinds.PackageInstall,
            DeprecatedMessage: null,
            DependsOn: [],
            Targets: targets,
            Artifacts: [shared, runtime]);

    private static IReadOnlyList<RegistryPackageTargetRequest> RuntimeSelection()
        => [new(SunderPackageFormat.RuntimeHostRole, RuntimeInformation.RuntimeIdentifier)];

    private static IReadOnlyList<SunderPackageTargetKey> RuntimeKeys()
        => [new(SunderPackageFormat.RuntimeHostRole, RuntimeInformation.RuntimeIdentifier)];

    private static RegistryPackageTarget ToRegistryTarget(SunderPackageTargetManifest target)
        => new(
            target.Role!,
            target.Rid!,
            target.Kind!,
            target.EntryPoint!,
            target.TargetFramework,
            target.SdkVersion,
            (target.RequiredHostCapabilities ?? []).Select(static capability => capability!).ToArray(),
             (target.Views ?? []).Where(static view => view is not null).Select(static view => new RegistryPackageWebView(
                 view!.ViewId!,
                view.DisplayName!,
                view.Route!,
                 view.Icon,
                 view.DefaultPlacement!,
                 view.ShowInHotbar!.Value)).ToArray(),
              ExecutionRuntime: target.ExecutionRuntime is { } requirement
                  ? new(requirement.Id!, requirement.VersionRange!, requirement.ModuleAbi!) : null,
              AvaloniaVersion: target.AvaloniaVersion);

    private static string AlternateRid()
        => SunderPackageFormat.SupportedRuntimeIdentifiers.First(rid =>
            !string.Equals(rid, RuntimeInformation.RuntimeIdentifier, StringComparison.Ordinal));

    private static int ProjectionOrder(string role)
        => role == SunderPackageFormat.RuntimeHostRole ? 0 : 1;

    [Fact]
    public async Task BatchRejectsOversizedProjectionMetadataBeforeSchedulingTransfers()
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(root, "oversized-batch", new('a', 64), "oversized-batch");
            var item = CreatePlanItem(fixture.SharedArtifact with { Size = long.MaxValue }, fixture.RuntimeArtifact, fixture.Targets);
            await using var provider = CreateProvider(root, fixture.ContentByUrl,
                (_, _) => throw new InvalidOperationException("An oversized plan must not send any requests."));
            await Assert.ThrowsAsync<RegistryArtifactTooLargeException>(() => provider.GetRequiredService<RegistryPackageArtifactDownloader>()
                .DownloadBatchAsync([new(new(Origin), item, RuntimeSelection(), [])], Guid.Empty, null, default));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchOverlapsPackagesUnderOneTransferLimitAndReleasesAllHandles(bool cancel)
    {
        var root = CreateTempDirectory();
        try
        {
            var fixture = await CreateProjectionFixtureAsync(root, "batch", new('a', 64), "batch");
            var item = CreatePlanItem(fixture.SharedArtifact, fixture.RuntimeArtifact, fixture.Targets);
            var batch = Enumerable.Repeat(new RegistryArtifactAcquisition(new(Origin), item, RuntimeSelection(), []), 6).ToArray();
            var saturated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var active = 0;
            await using var provider = CreateProvider(root, fixture.ContentByUrl, async (_, token) =>
            {
                var count = Interlocked.Increment(ref active);
                Assert.InRange(count, 1, 6);
                if (count == 6) saturated.TrySetResult();
                try { await release.Task.WaitAsync(token); }
                finally { Interlocked.Decrement(ref active); }
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var events = new RuntimeEventStreamService();
            var id = Guid.NewGuid();
            var pending = provider.GetRequiredService<RegistryPackageArtifactDownloader>()
                .DownloadBatchAsync(batch, id, events, timeout.Token);
            await saturated.Task.WaitAsync(timeout.Token);
            if (cancel)
            {
                timeout.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            else
            {
                release.SetResult();
                var uploads = await pending;
                Assert.Equal(batch.Length, uploads.Select(upload => upload.UploadId).Distinct().Count());
                var packageBytes = item.Artifacts.Sum(a => a.Size);
                var total = batch.Length * packageBytes;
                var reports = events.GetSnapshot().Events.Select(row => row.DownloadProgress).OfType<RuntimePackageDownloadProgress>().ToArray();
                Assert.All(reports, progress => Assert.Equal(id, progress.ProgressId));
                Assert.True(reports.Count(progress => progress.Package is
                    { Phase: RuntimePackageArtifactPhase.Downloading, ReceivedBytes: > 0 }) >= batch.Length);
                Assert.Equal(new RuntimePackageDownloadProgress(id, total, total, batch.Length, batch.Length)
                {
                    Package = new(item.PackageId, RuntimePackageArtifactPhase.Ready, packageBytes, packageBytes),
                }, reports[^1]);
                Assert.Equal(batch.Length, reports.Count(progress => progress.Package?.Phase == RuntimePackageArtifactPhase.Verifying));
                foreach (var upload in uploads)
                    provider.GetRequiredService<RuntimeContentTransferStore>().DiscardUpload(upload.UploadId);
            }
            Assert.Equal(0, active);
            var directory = new RuntimePackagePaths(root).TransferRootPath;
            if (Directory.Exists(directory)) Assert.Empty(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ServiceProvider CreateProvider(
        string root,
        IReadOnlyDictionary<string, byte[]> contentByUrl,
        Func<HttpRequestMessage, CancellationToken, Task>? beforeResponse = null)
    {
        var services = new ServiceCollection();
        services.AddRuntimeHostServices(
            new RuntimePackagePaths(root),
            new RuntimeBearerTokenValidator("test-runtime-token"));
        services.AddHttpClient("registry").ConfigurePrimaryHttpMessageHandler(
            () => new ArtifactHandler(contentByUrl, beforeResponse));
        return services.BuildServiceProvider();
    }

    private static byte[] CreateContractDescriptor()
        => Encoding.UTF8.GetBytes("""
            {
              "descriptorVersion": 1,
              "schemaProfile": "sunder.rpc.values.v1",
              "contractId": "example.projection",
              "version": "1.0.0",
              "errors": {},
              "services": {
                "service": {
                  "methods": {
                    "call": {
                      "kind": "unary",
                      "idempotency": "none",
                      "errors": [],
                      "requestSchema": { "$ref": "#/$defs/Request" },
                      "responseSchema": { "$ref": "#/$defs/Response" }
                    }
                  }
                }
              },
              "$defs": {
                "Request": {
                  "type": "object",
                  "properties": {},
                  "required": [],
                  "additionalProperties": false
                },
                "Response": {
                  "type": "object",
                  "properties": {},
                  "required": [],
                  "additionalProperties": false
                }
              }
            }
            """);

    private static string Hash(byte[] content)
        => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "sunder-projection-composition-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class ArtifactHandler(IReadOnlyDictionary<string, byte[]> contentByUrl,
        Func<HttpRequestMessage, CancellationToken, Task>? beforeResponse) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri is null
                || !contentByUrl.TryGetValue(request.RequestUri.AbsoluteUri, out var content))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (beforeResponse is not null) await beforeResponse(request, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content),
                RequestMessage = request,
            };
        }
    }

    private sealed record ProjectionFixture(
        RegistryPackageProjectionArtifact SharedArtifact,
        RegistryPackageProjectionArtifact RuntimeArtifact,
        IReadOnlyList<RegistryPackageTarget> Targets,
        IReadOnlyDictionary<string, byte[]> ContentByUrl)
    {
        internal RegistryPackageProjectionArtifact? AppArtifact { get; init; }
    }
}
