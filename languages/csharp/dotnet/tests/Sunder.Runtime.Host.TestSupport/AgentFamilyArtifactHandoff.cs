using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;
using Xunit;

namespace Sunder.Runtime.Host.TestSupport;

internal sealed record AgentFamilyArchiveInput(string PackageId, string FileName, long Length, string Sha256)
{
    internal static AgentFamilyArchiveInput Read(string packageId, string path)
    {
        using var input = File.OpenRead(path);
        return new(packageId, Path.GetFileName(path), input.Length, Convert.ToHexStringLower(SHA256.HashData(input)));
    }
}

// The extensions can select an earlier Agent than the one activated in the family.
// Keep that exact archive outside the set to install and let Host verify its inventory.
internal sealed record AgentFamilyImports(string Candidate, string Catalog)
{
    internal static AgentFamilyImports Load() => new(
        Path.GetFullPath(Environment.GetEnvironmentVariable("SUNDER_AGENT_IMPORT_CANDIDATE")!),
        Path.GetFullPath(Environment.GetEnvironmentVariable("SUNDER_AGENT_PLATFORM_CATALOG")!));

    internal async Task<SunderPackageManifest> PrepareAsync(DevelopmentImportAuthorityPreparation preparation,
        string packageId, string archive, string folder, CancellationToken token)
    {
        var validation = await SunderPackageArchiveInspector.ExtractAndValidateAsync(archive, folder, token);
        Assert.True(validation.Success, string.Join(" | ", validation.Errors));
        var manifest = validation.Manifest!;
        Assert.Equal(packageId, manifest.Id);
        const string agent = "younics.ai.agent";
        var imports = manifest.PackageArtifactImports ?? [];
        if (packageId == agent) Assert.Empty(imports);
        else Assert.Equal(agent, Assert.Single(imports)!.PackageId);
        var receipt = await preparation.PrepareAsync(new(folder)
        {
            CandidateArchives = imports.Count == 0 ? [] : [Candidate],
            PlatformCatalogPath = Catalog,
        }, token);
        Assert.Equal(packageId, receipt.PackageId);
        Assert.Equal(manifest.Version, receipt.Version);
        Assert.Equal(RuntimeRpcPackageMetadata.GetManifestSha256(validation.ContentIndex!), receipt.ManifestSha256);
        Assert.Equal(imports.Count, receipt.PackageArtifacts);
        Assert.Equal(1, receipt.PlatformCatalogs);
        return manifest;
    }
}

internal sealed record AgentFamilyArtifactHandoff(int SchemaVersion, string Profile, bool InstalledAcceptance,
    ActivePackageDescriptor Package, PackageUiSnapshotDescriptor Snapshot, string InventorySha256, string ContractsSha256,
    string CatalogSha256, string ImportCandidateSha256, IReadOnlyList<AgentFamilyArchiveInput> Archives)
{
    internal const int CurrentSchema = 3;
    internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
    internal const string DevelopmentProfile = "unpublished-development-import";

    internal void VerifyInputs(IReadOnlyDictionary<string, string> archives, AgentFamilyImports imports, string inventorySha256, string contractsSha256)
    {
        Assert.Equal(CurrentSchema, SchemaVersion);
        Assert.Equal(DevelopmentProfile, Profile);
        Assert.False(InstalledAcceptance);
        Assert.Equal(inventorySha256, InventorySha256);
        Assert.Equal(contractsSha256, ContractsSha256);
        Assert.Equal(Hash(imports.Catalog), CatalogSha256);
        Assert.Equal(Hash(imports.Candidate), ImportCandidateSha256);
        Assert.Equal(archives.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => AgentFamilyArchiveInput.Read(pair.Key, pair.Value)), Archives);
        Assert.Equal(PackageSourceKind.Dev, Snapshot.SourceKind);
        Assert.Equal(Package.PackageId, Snapshot.PackageId);
        Assert.Null(Snapshot.ProjectionReference);
    }

    internal static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }
}
