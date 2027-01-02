using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Package.Format;
using Sunder.Presentation;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;
using Xunit;

namespace Sunder.App.Tests;

public sealed class LocalPackageInstallConsentViewModelTests
{
    [Fact]
    public async Task ReviewSnapshot_RemainsBoundToCopiedBytesWhenSourceChanges()
    {
        var sourceDirectory = TestSupport.TestPaths.CreateTempDirectory();
        var sourcePath = Path.Combine(sourceDirectory, "sample.sunderpkg");
        await File.WriteAllBytesAsync(sourcePath, [1, 2, 3]);
        var snapshotPath = await PackageArchivePicker.CreateReviewSnapshotAsync(
            sourcePath,
            CancellationToken.None);
        try
        {
            await File.WriteAllBytesAsync(sourcePath, [9, 9, 9]);

            Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(snapshotPath));
        }
        finally
        {
            PackageArchivePicker.DeleteReviewSnapshot(snapshotPath);
        }
    }

    internal static SunderPackageArchiveValidationResult SampleArchive(string? workerRid = null)
    {
        var manifest = new SunderPackageManifest
        {
            ArchiveFormatVersion = SunderPackageFormat.CurrentArchiveFormatVersion,
            ManifestVersion = SunderPackageFormat.CurrentManifestVersion,
            Id = "sample.package",
            Name = "Sample Package",
            Version = "1.2.3",
            Summary = "A sample package.",
            DependsOn = [],
            Targets =
            [
                new SunderPackageTargetManifest
                {
                    Role = "runtime",
                    Kind = "worker",
                    Rid = workerRid ?? AppPackageTargetEnvironment.CurrentRid,
                    RequiredHostCapabilities = [SunderSdkCapabilities.DockerEnvironmentV1],
                },
                new SunderPackageTargetManifest { Role = "app", Rid = AppPackageTargetEnvironment.CurrentRid, RequiredHostCapabilities = ["core.v1"] },
            ],
            UsesContracts =
            [
                new SunderPackageContractUseManifest
                {
                    Role = SunderPackageFormat.RuntimeHostRole,
                    ContractId = "example.messages",
                    ContractVersion = "1.4.0+local",
                    AbiSha256 = new string('a', 64),
                    Required = true,
                    Actions = ["invoke", "discover"],
                },
            ],
            ContractBundles = [new SunderPackageContractBundleManifest { Source = "imported", ContractId = "example.messages", Version = "1.4.0+local", Exposure = "public" }],
            Provides = [],
        };
        return new SunderPackageArchiveValidationResult(manifest, [], [])
        {
            ContentIndex = new SunderPackageContentIndex(1,
            [
                new SunderPackageContentIndexEntry(
                    SunderPackageFormat.ManifestPath,
                    new string('b', 64),
                    42),
            ]),
        };
    }

    [Fact]
    public void Valid_ProjectsIdentityFeaturesAndDeclaredPublicServiceAccess()
    {
        var viewModel = LocalPackageInstallConsentViewModel.Valid("sample.sunderpkg", SampleArchive());

        Assert.True(viewModel.IsValid);
        Assert.Equal("sample.package  1.2.3", viewModel.PackageIdentity);
        Assert.Equal("Desktop UI + Background worker", viewModel.TargetText);
        Assert.True(viewModel.HasDockerEnvironmentAccess);
        Assert.Equal(new string('b', 64), viewModel.SensitiveCapabilityManifestSha256);
        var access = Assert.Single(viewModel.Information.ServiceAccess);
        Assert.Equal("Background worker", access.Scope);
        Assert.Equal("example.messages", access.ContractId);
        Assert.Equal("1.4.0+local", access.Version);
        Assert.Equal("Find services · Call services", access.Actions);
        Assert.True(Assert.Single(viewModel.Information.Features).IsSensitive);
    }

    [Fact]
    public void NativeReviewRequiresTheVerifiedReleaseAndOnlyInheritsAnIdenticalGrant()
    {
        const string native = SunderPackageFormat.NativeWorkerV1Capability;
        const string docker = SunderSdkCapabilities.DockerEnvironmentV1;
        var content = new string('c', 64);
        var archive = new SunderPackageArchiveValidationResult(new()
        {
            ManifestVersion = 3, Id = "sample.package", Name = "Sample", Version = "1.2.3", UsesContracts = [],
            Targets = [new() { Role = "runtime", Kind = "native-worker", Rid = AppPackageTargetEnvironment.CurrentRid,
                RequiredHostCapabilities = [native, docker] }],
        }, [], []) { ContentIndex = SampleArchive().ContentIndex };
        Assert.Throws<InvalidDataException>(() => LocalPackageInstallConsentViewModel.Valid("sample.sunderpkg", archive));
        var review = LocalPackageInstallConsentViewModel.Valid("sample.sunderpkg", archive with { SourceContentIdentity = content });
        Assert.True(review.HasNativeWorker);
        Assert.True(review.HasDockerEnvironmentAccess);
        Assert.Equal(content, review.NativeWorkerContentIdentity);
        Assert.Equal(new string('b', 64), review.SensitiveCapabilityManifestSha256);
        var installed = new InstalledPackageDescriptor("sample.package", "Sample", "1.2.3", PackageHostRoles.Runtime,
            null, null, true, [], default, null, GrantedSensitiveCapabilities: [native, docker]);
        foreach (var previous in new string?[] { null, new('d', 64), content })
        {
            var additional = LocalPackageConsent.Additional(review.CapabilityConsent, installed with { SourcePackageContentIdentity = previous });
            if (previous == content) Assert.Null(additional);
            else
            {
                Assert.Equal([native], additional!.Capabilities);
                Assert.Equal(content, additional.SourcePackageContentIdentity);
            }
        }
    }

    [Fact]
    public void Valid_DoesNotRequestDockerAccessForAnotherDevicesWorker()
    {
        var otherRid = SunderPackageFormat.SupportedRuntimeIdentifiers.First(rid => rid != AppPackageTargetEnvironment.CurrentRid);
        var review = LocalPackageInstallConsentViewModel.Valid("sample.sunderpkg", SampleArchive(otherRid));
        Assert.True(review.IsValid);
        Assert.False(review.HasDockerEnvironmentAccess);
        Assert.Null(review.CapabilityConsent);
    }

    [Fact]
    public void PortablePackageWithOnlyAForeignWorkerExplainsWhyInstallationIsBlocked()
    {
        var otherRid = SunderPackageFormat.SupportedRuntimeIdentifiers.First(rid => rid != AppPackageTargetEnvironment.CurrentRid);
        var manifest = new SunderPackageManifest
        {
            ManifestVersion = 3,
            Targets = [new SunderPackageTargetManifest { Role = "runtime", Kind = "worker", Rid = otherRid }],
        };
        var review = LocalPackageInstallConsentViewModel.Valid("sample.sunderpkg", new(manifest, [], []));
        Assert.True(review.IsInvalid);
        Assert.Contains(AppPackageTargetEnvironment.CurrentRid, review.ValidationMessage, StringComparison.Ordinal);
        Assert.Null(review.CapabilityConsent);
    }

    [Fact]
    public void Invalid_DisablesInstallPresentationAndIncludesValidationErrors()
    {
        var viewModel = LocalPackageInstallConsentViewModel.Invalid(
            "broken.sunderpkg",
            ["Manifest is missing.", "Content index is invalid."]);

        Assert.True(viewModel.IsInvalid);
        Assert.False(viewModel.Information.IsLoaded);
        Assert.Contains("Manifest is missing.", viewModel.ValidationMessage, StringComparison.Ordinal);
        Assert.Contains("Content index is invalid.", viewModel.ValidationMessage, StringComparison.Ordinal);
    }
}
