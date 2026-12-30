using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;

namespace Sunder.Runtime.Host.TestSupport;

internal static class CanonicalPackageTestBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string WriteExplodedPackage(
        string root,
        string packageId,
        string version,
        string entryAssemblySource,
        IReadOnlyList<string>? roles = null,
        IReadOnlyList<InstalledPackageDependencyRecord>? dependencies = null,
        IReadOnlyList<string>? runtimeIdentifiers = null,
        string appTargetKind = SunderPackageFormat.AvaloniaTargetKind,
        string runtimeTargetKind = SunderPackageFormat.WorkerTargetKind,
        string? appEntryPoint = null,
        string? runtimeEntryPoint = null,
        IReadOnlyList<SunderPackageWebViewManifest?>? appViews = null,
        IReadOnlyList<SunderPackageContractBundleManifest?>? contractBundles = null,
        IReadOnlyList<SunderPackageContractUseManifest?>? usesContracts = null,
        IReadOnlyList<string>? runtimeRequiredHostCapabilities = null,
        int dotNetMajor = 11)
    {
        roles ??= [SunderPackageFormat.AppHostRole, SunderPackageFormat.RuntimeHostRole];
        runtimeIdentifiers ??= [RuntimeInformation.RuntimeIdentifier];
        Directory.CreateDirectory(Path.Combine(root, "manifest"));
        var libraryFolder = Path.Combine(root, "payload", "shared", "lib");
        Directory.CreateDirectory(libraryFolder);
        var entryAssemblyName = Path.GetFileName(entryAssemblySource);
        File.Copy(entryAssemblySource, Path.Combine(libraryFolder, entryAssemblyName), overwrite: true);

        if (roles.Contains(SunderPackageFormat.RuntimeHostRole, StringComparer.Ordinal))
        {
            foreach (var rid in runtimeIdentifiers)
            {
                var workerFolder = Path.Combine(root, "payload", SunderPackageFormat.RuntimeHostRole, rid, "lib");
                TestWorkerFixture.CopyPayload(workerFolder, rid, dotNetMajor);
            }
        }

        var targets = roles
            .SelectMany(role => runtimeIdentifiers.Select(rid => new SunderPackageTargetManifest
            {
                Role = role,
                Rid = rid,
                Kind = role == SunderPackageFormat.AppHostRole
                    ? appTargetKind
                    : runtimeTargetKind,
                EntryPoint = role == SunderPackageFormat.AppHostRole
                    ? appEntryPoint ?? $"lib/{entryAssemblyName}"
                    : runtimeEntryPoint ?? "lib/Sunder.Runtime.Host.TestWorker.dll",
                TargetFramework = $"net{dotNetMajor}.0",
                SdkVersion = "1.0.0",
                AvaloniaVersion = role == "app" && appTargetKind == "avalonia" ? "12.2.2" : null,
                RequiredHostCapabilities = role == SunderPackageFormat.RuntimeHostRole
                    ? CreateRuntimeRequiredHostCapabilities(
                        runtimeRequiredHostCapabilities,
                        runtimeTargetKind)
                    : [appTargetKind == "web" ? "web-bridge.v1" : "app-bridge.v1", "core.v1"],
                ExecutionRuntime = role == SunderPackageFormat.RuntimeHostRole
                                   && runtimeTargetKind == SunderPackageFormat.WorkerTargetKind
                    ? new SunderPackageExecutionRuntimeManifest
                    {
                        Id = SunderPackageFormat.DotNetExecutionRuntimeId,
                        VersionRange = $">={dotNetMajor}.0.0 <{dotNetMajor + 1}.0.0",
                        ModuleAbi = SunderPackageFormat.DotNetWorkerModuleAbi,
                    }
                    : null,
                Views = role == SunderPackageFormat.AppHostRole ? appViews : null,
            }))
            .Cast<SunderPackageTargetManifest?>()
            .ToArray();
        var manifest = new SunderPackageManifest
        {
            ArchiveFormatVersion = SunderPackageFormat.CurrentArchiveFormatVersion,
            ManifestVersion = SunderPackageFormat.CurrentManifestVersion,
            Id = packageId,
            Name = packageId,
            Version = version,
            DependsOn = (dependencies ?? [])
                .Select(dependency => new SunderPackageDependencyManifest
                {
                    PackageId = dependency.PackageId,
                    VersionRange = dependency.VersionRange,
                    Presence = "required",
                })
                .ToArray(),
            ContractBundles = contractBundles ?? [],
            PackageArtifactImports = [],
            PackageApiImports = [],
            ProviderImports = [],
            PlatformImports = [],
            UsesContracts = usesContracts ?? [],
            Targets = targets,
        };
        var manifestPath = Path.Combine(root, "manifest", "sunder-package.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
        WriteDescriptorOnlyModelProjection(root, manifest);
        WriteContentIndex(root);
        return root;
    }

    public static InstalledPackageRecord CreateInstalledRecord(
        string root,
        string packageId,
        string version,
        bool isEnabled = true,
        IReadOnlyList<InstalledPackageDependencyRecord>? dependencies = null,
        IReadOnlyList<InstalledPackageExecutionRuntimeBindingRecord>? executionRuntimeBindings = null)
    {
        var validation = SunderPackageArchiveInspector.ValidateExtractedPackageAsync(root)
            .GetAwaiter()
            .GetResult();
        if (!validation.Success || validation.Manifest is null || validation.ContentIndex?.Files is null)
        {
            throw new InvalidDataException(string.Join(" | ", validation.Errors));
        }
        return new InstalledPackageRecord(
            packageId,
            validation.Manifest.Name!,
            validation.Manifest.Summary,
            version,
            validation.Manifest.Icon,
            root,
            Path.Combine(root, "manifest", "sunder-package.json"),
            ComputeContentIdentity(root),
            validation.ContentIndex.Files
                .Select(entry => new InstalledPackageContentRecord(entry!.Path!, entry.Sha256!, entry.Size))
                .OrderBy(static entry => entry.Path, StringComparer.Ordinal)
                .ToArray(),
            dependencies ?? [],
            isEnabled,
            DateTimeOffset.UtcNow,
            InstalledPackageProvenanceRecord.Unknown,
            [],
            executionRuntimeBindings ?? CreateExecutionRuntimeBindings(validation.Manifest));
    }

    public static async Task<string> CreateArchiveAsync(string sourceRoot)
    {
        var archivePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sunderpkg");
        await Task.Run(() => ZipFile.CreateFromDirectory(sourceRoot, archivePath));
        return archivePath;
    }

    public static RuntimePackageTargetSource CreateTargetSource(
        string root,
        PackageSourceKind sourceKind,
        string role = SunderPackageFormat.AppHostRole,
        string? rid = null)
    {
        var manifest = JsonSerializer.Deserialize<SunderPackageManifest>(
                           File.ReadAllText(Path.Combine(root, "manifest", "sunder-package.json")))
                       ?? throw new InvalidDataException("Test package manifest could not be read.");
        var contentIndex = JsonSerializer.Deserialize<SunderPackageContentIndex>(
                               File.ReadAllText(Path.Combine(root, "manifest", "content-index.json")))
                           ?? throw new InvalidDataException("Test package content index could not be read.");
        var key = new SunderPackageTargetKey(role, rid ?? RuntimeInformation.RuntimeIdentifier);
        if (!SunderPackageTargetResolver.TryResolveTarget(manifest, key, out var target))
        {
            throw new InvalidDataException($"Test package does not declare target '{key}'.");
        }

        var source = new RuntimePackageSource(
            manifest.Id!,
            sourceKind,
            root,
            root,
            role == SunderPackageFormat.AppHostRole ? PackageHostRoles.App : PackageHostRoles.Runtime,
            ContentIdentity: sourceKind == PackageSourceKind.Installed ? ComputeContentIdentity(root) : null,
            Manifest: manifest,
            ContentIndex: contentIndex,
            SelectedTargetKey: key,
            SelectedTarget: target);
        return new RuntimePackageTargetSource(source, key, target!);
    }

    internal static void WriteDescriptorOnlyModelProjection(string root, SunderPackageManifest manifest)
    {
        // This builder authors transport-only test descriptors, without source models.
        // Keep raw claims so intentionally invalid manifests still reach Format validation.
        var contracts = new JsonArray();
        foreach (var bundle in (manifest.ContractBundles ?? []).Where(bundle => bundle?.Exposure == SunderPackageFormat.PublicContractExposure)
                     .OrderBy(bundle => bundle!.ContractId, StringComparer.Ordinal).ThenBy(bundle => bundle!.Version, StringComparer.Ordinal))
            contracts.Add(new JsonObject
            {
                ["contractId"] = bundle!.ContractId, ["contractVersion"] = bundle.Version,
                ["descriptorSha256"] = bundle.DescriptorSha256, ["abiSha256"] = bundle.AbiSha256,
                ["modelProjection"] = new JsonObject { ["models"] = new JsonObject(), ["serviceReferences"] = new JsonObject() },
            });
        var path = Path.Combine(root, SunderPackageFormat.RpcModelProjectionPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, SunderRpcModelProjectionJson.Write(new JsonObject
        {
            ["schemaVersion"] = 1, ["packageId"] = manifest.Id, ["packageVersion"] = manifest.Version, ["contracts"] = contracts,
        }));
    }

    public static void AddBrowserPresentation(string root, JsonObject manifest)
    {
        manifest["manifestVersion"] = 2;
        manifest["targets"]!.AsArray().Add(new JsonObject
        {
            ["role"] = "app", ["rid"] = "browser-wasm", ["kind"] = "browser",
            ["entryPoint"] = "index.html", ["sdkVersion"] = "1.0.0",
            ["requiredHostCapabilities"] = new JsonArray("core.v1", "browser-bridge.v1"),
            ["views"] = new JsonArray(new JsonObject
            {
                ["viewId"] = manifest["id"]!.GetValue<string>() + ".main", ["displayName"] = "Main", ["route"] = "/",
                ["defaultPlacement"] = "middle", ["showInHotbar"] = true,
            }),
        });
        var publication = Path.Combine(root, "payload", "app", "browser-wasm");
        Directory.CreateDirectory(publication);
        File.WriteAllText(Path.Combine(publication, "index.html"), "<!doctype html>");
    }

    public static void WriteContentIndex(string root)
    {
        var indexPath = Path.Combine(root, "manifest", "content-index.json");
        var entries = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !PathsEqual(path, indexPath))
            .Select(path =>
            {
                using var stream = File.OpenRead(path);
                return new SunderPackageContentIndexEntry(
                    Path.GetRelativePath(root, path).Replace('\\', '/'),
                    Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(),
                    stream.Length);
            })
            .OrderBy(static entry => entry.Path, StringComparer.Ordinal)
            .ToArray();
        File.WriteAllText(
            indexPath,
            JsonSerializer.Serialize(
                new SunderPackageContentIndex(SunderPackageFormat.CurrentContentIndexVersion, entries),
                JsonOptions));
    }

    private static string ComputeContentIdentity(string root)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in new[]
                 {
                     Path.Combine(root, "manifest", "sunder-package.json"),
                     Path.Combine(root, "manifest", "content-index.json"),
                 })
        {
            using var stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static IReadOnlyList<InstalledPackageExecutionRuntimeBindingRecord> CreateExecutionRuntimeBindings(
        SunderPackageManifest manifest)
    {
        var resolvedAtUtc = DateTimeOffset.Parse("2026-07-11T10:01:00Z");
        return (manifest.Targets ?? [])
            .Where(target => target is
            {
                Role: SunderPackageFormat.RuntimeHostRole,
                Kind: SunderPackageFormat.WorkerTargetKind,
                ExecutionRuntime: not null,
            })
            .Select(target =>
            {
                var requirement = new RuntimeExecutionRuntimeRequirement(
                    target!.ExecutionRuntime!.Id!,
                    target.ExecutionRuntime.VersionRange!,
                    target.ExecutionRuntime.ModuleAbi!);
                var major = OfficialRuntimeSourcePolicy.RequirementMajor(requirement);
                var version = $"{major}.0.1";
                var identity = new RuntimeExecutionRuntimeIdentity(
                    ConfiguredOfficialSourceId.DotNet,
                    requirement.RuntimeId,
                    version,
                    target.Rid!,
                    requirement.ModuleAbi,
                    RuntimeExecutionRuntimeChecksumAlgorithm.Sha512,
                    new string('a', 128));
                var distribution = new RuntimeExecutionRuntimeDistribution(
                    $"https://builds.dotnet.microsoft.com/dotnet/Runtime/{version}/"
                        + OfficialRuntimeSourcePolicy.ArchiveName(ConfiguredOfficialSourceId.DotNet, version, target.Rid!),
                    OfficialRuntimeSourcePolicy.MetadataUri(ConfiguredOfficialSourceId.DotNet, major).AbsoluteUri,
                    new string('b', 64),
                    null,
                    null,
                    target.Rid!.StartsWith("win-", StringComparison.Ordinal)
                        ? RuntimeExecutionRuntimeArchiveFormat.Zip : RuntimeExecutionRuntimeArchiveFormat.TarGzip,
                    OfficialRuntimeSourcePolicy.Profile(ConfiguredOfficialSourceId.DotNet, version),
                    104857600);
                return new InstalledPackageExecutionRuntimeBindingRecord(
                    target.Role!,
                    target.Rid!,
                    requirement,
                    identity,
                    new RuntimeExecutionRuntimeInstalledArtifact(
                        new string('c', 64),
                        104857600,
                        new string('d', 64),
                        new RuntimeExecutionRuntimeProvenance(distribution, distribution.DownloadUrl, resolvedAtUtc)),
                    resolvedAtUtc);
            })
            .ToArray();
    }

    private static IReadOnlyList<string> CreateRuntimeRequiredHostCapabilities(
        IReadOnlyList<string>? requiredHostCapabilities,
        string runtimeTargetKind)
    {
        var capabilities = requiredHostCapabilities
                           ?? ["core.v1", "execution-runtime.v1", "rpc.v1", "worker-protocol.v2"];
        if (runtimeTargetKind != SunderPackageFormat.WorkerTargetKind
            || capabilities.Contains(SunderPackageFormat.ExecutionRuntimeV1Capability, StringComparer.Ordinal))
        {
            return capabilities;
        }

        return [.. capabilities, SunderPackageFormat.ExecutionRuntimeV1Capability];
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
