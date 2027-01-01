using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;

namespace Sunder.Runtime.Host.Services;

internal sealed class InstalledPackageStore(RuntimePackagePaths paths) : IDisposable
{
    private const int CurrentSchemaVersion = 2;

    // The catalog and the directories it names change in one journaled operation.
    // On Windows even a read handle to a child can prevent its parent from moving.
    // A queued writer takes all permits before later readers can start. Keep leases
    // local to file access: never wait for a client, a Worker or the Registry here.
    private const int MaxReaders = 32;
    private readonly ConcurrencyLimiter _access = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = MaxReaders,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        QueueLimit = int.MaxValue,
    });

    public void Dispose() => _access.Dispose();

    internal async ValueTask<ReadLease> OpenReadAsync(CancellationToken token)
        => new(this, await AcquireAsync(1, token));

    internal async ValueTask<UpdateLease> OpenUpdateAsync(CancellationToken token)
        => new(this, await AcquireAsync(MaxReaders, token));

    private async ValueTask<RateLimitLease> AcquireAsync(int permits, CancellationToken token)
    {
        var lease = await _access.AcquireAsync(permits, token);
        if (lease.IsAcquired) return lease;
        lease.Dispose();
        throw new RuntimeUnavailableException("The installed package store is unavailable.");
    }

    internal class ReadLease(InstalledPackageStore store, RateLimitLease lease) : IDisposable
    {
        protected InstalledPackageStore Store { get; } = store;

        public void Dispose() => lease.Dispose();

        internal Task<IReadOnlyList<InstalledPackageRecord>> ListAsync(CancellationToken token)
            => Store.ReadCatalogAsync(token);

        internal async Task<InstalledPackageRecord?> GetAsync(string packageId, CancellationToken token)
            => (await ListAsync(token)).FirstOrDefault(package =>
                string.Equals(package.PackageId, packageId, StringComparison.OrdinalIgnoreCase));

        internal Task<InstalledPackageDescriptor> ToDescriptorAsync(InstalledPackageRecord package, CancellationToken token)
            => Store.ValidateDescriptorAsync(package, token);
    }

    internal sealed class UpdateLease(InstalledPackageStore store, RateLimitLease lease) : ReadLease(store, lease)
    {
        internal Task WriteAsync(IReadOnlyList<InstalledPackageRecord> packages, CancellationToken token)
            => Store.WriteCatalogAsync(packages, token);
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        WriteIndented = true,
    };

    public async Task<IReadOnlyList<InstalledPackageRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var read = await OpenReadAsync(cancellationToken);
        return await read.ListAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<InstalledPackageRecord>> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(paths.StateFilePath))
        {
            return [];
        }

        var json = await File.ReadAllTextAsync(paths.StateFilePath, cancellationToken);
        return ParseCatalog(json);
    }

    private IReadOnlyList<InstalledPackageRecord> ParseCatalog(string json)
    {
        int schemaVersion;
        try
        {
            schemaVersion = ReadSchemaVersion(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Installed package catalog '{paths.StateFilePath}' is invalid. Run 'sunder runtime reset --yes' to reset derived state while preserving package data.", ex);
        }

        if (schemaVersion is not (1 or CurrentSchemaVersion))
        {
            throw UnsupportedSchema(schemaVersion);
        }

        InstalledPackageStateFile? state;
        try
        {
            state = JsonSerializer.Deserialize<InstalledPackageStateFile>(
                json,
                JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Installed package catalog '{paths.StateFilePath}' is invalid. Run 'sunder runtime reset --yes' to reset derived state while preserving package data.", ex);
        }

        if (state?.SchemaVersion != schemaVersion)
        {
            throw UnsupportedSchema(state?.SchemaVersion ?? schemaVersion);
        }

        if (state.Packages is null)
        {
            throw new InvalidDataException($"Installed package catalog '{paths.StateFilePath}' is missing packages.");
        }
        ValidateCatalog(state.Packages);
        if (schemaVersion == 1 && state.Packages.Any(package => package.DependencySuspension is not null))
            throw new InvalidDataException("A dependency suspension requires installed catalog schema 2.");
        return state.Packages;
    }

    public async Task<InstalledPackageRecord?> GetAsync(string packageId, CancellationToken cancellationToken = default)
    {
        using var read = await OpenReadAsync(cancellationToken);
        return await read.GetAsync(packageId, cancellationToken);
    }

    internal async Task<SunderPackageManifest> VerifyRetainedManifestAsync(InstalledPackageRecord package, CancellationToken token,
        IReadOnlyDictionary<InstalledPackageContentRecord, string>? replacements = null)
    {
        using var read = await OpenReadAsync(token);
        return await InstalledPackageProjection.VerifyRetainedManifestAsync(paths, package, token, replacements);
    }

    internal async Task<bool> SharesDamagedObjectAsync(InstalledPackageRecord package, IEnumerable<InstalledPackageRecord> repairs,
        CancellationToken token)
    {
        using var read = await OpenReadAsync(token);
        foreach (var row in LocalBrowserProjectionStore.Objects(package).Intersect(repairs.SelectMany(LocalBrowserProjectionStore.Objects)))
            if (await LocalBrowserProjectionStore.IsDamagedAsync(paths, row, token)) return true;
        return false;
    }

    internal async Task<SunderPackageArchiveValidationResult> ValidateProjectionAsync(InstalledPackageRecord package, CancellationToken token)
    {
        using var read = await OpenReadAsync(token);
        return await InstalledPackageProjection.ValidateAsync(paths, package, token);
    }

    // A single presentation can require thousands of small reads. Reuse the
    // validated parse only for exactly identical catalog content. Do not infer
    // currency from timestamps, size, session generation or an earlier lease.
    private sealed record PresentationCatalog(ReadOnlyMemory<byte> Bytes, IReadOnlyList<InstalledPackageRecord> Records);
    private PresentationCatalog? _presentation;

    internal async Task<InstalledPackageRecord?> ReadForPresentationAsync(string packageId, CancellationToken token)
    {
        using var read = await AcquireAsync(1, token);
        if (!File.Exists(paths.StateFilePath)) return null;
        var parsed = await ReadPresentationCatalogAsync(token);
        return parsed.Records.FirstOrDefault(p => p.PackageId == packageId);
    }

    private async ValueTask<PresentationCatalog> ReadPresentationCatalogAsync(CancellationToken token)
    {
        using var contents = new MemoryStream();
        await using (var file = new FileStream(paths.StateFilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                         bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var parsed = Volatile.Read(ref _presentation);
            if (parsed is not null && await MatchesAsync(file, parsed.Bytes, token)) return parsed;

            // Read the same open file on a miss and close the handle before parsing.
            file.Position = 0;
            await file.CopyToAsync(contents, token);
        }

        // Preserve the normal reader's BOM handling and share only validated records.
        contents.Position = 0;
        using var reader = new StreamReader(contents);
        var records = ParseCatalog(await reader.ReadToEndAsync(token));
        var current = new PresentationCatalog(contents.GetBuffer().AsMemory(0, (int)contents.Length), records);
        Volatile.Write(ref _presentation, current);
        return current;
    }

    // Compare through EOF without allocating another catalog-sized string for
    // every service call or file range. Each concurrent reader owns its buffer.
    private static async ValueTask<bool> MatchesAsync(FileStream file, ReadOnlyMemory<byte> remaining, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(128 * 1024, remaining.Length));
        try
        {
            while (true)
            {
                var count = await file.ReadAsync(buffer.AsMemory(), token);
                if (count == 0) return remaining.IsEmpty;
                if (count > remaining.Length || !remaining.Span[..count].SequenceEqual(buffer.AsSpan(0, count))) return false;
                remaining = remaining[count..];
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal async Task WriteAsync(
        IReadOnlyList<InstalledPackageRecord> packages,
        CancellationToken cancellationToken = default)
    {
        using var update = await OpenUpdateAsync(cancellationToken);
        await update.WriteAsync(packages, cancellationToken);
    }

    private async Task WriteCatalogAsync(
        IReadOnlyList<InstalledPackageRecord> packages,
        CancellationToken cancellationToken)
    {
        if (File.Exists(paths.StateFilePath))
        {
            _ = await ReadCatalogAsync(cancellationToken);
        }

        ValidateCatalog(packages);
        Directory.CreateDirectory(paths.CatalogRootPath);
        var state = new InstalledPackageStateFile(
            CurrentSchemaVersion,
            packages.OrderBy(package => package.PackageId, StringComparer.OrdinalIgnoreCase).ToArray());
        await DurableJsonDocument.WriteAsync(paths.StateFilePath, state, JsonOptions, cancellationToken);
    }

    internal void ValidateCatalog(IReadOnlyList<InstalledPackageRecord> packages)
    {
        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            if (!PackageId.TryParse(package.PackageId, out _))
            {
                throw new InvalidDataException($"Installed package catalog contains invalid package id '{package.PackageId}'.");
            }

            if (!SemanticVersion.TryParse(package.Version, out _))
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' has invalid version '{package.Version}'.");
            }

            if (!packageIds.Add(package.PackageId))
            {
                throw new InvalidDataException($"Installed package catalog contains duplicate package id '{package.PackageId}'.");
            }

            ValidateProvenance(package);
            if (package.DependencySuspension is { } suspension && (package.IsEnabled || suspension.Blockers is not { Count: > 0 and <= 4096 }
                || suspension.Blockers.Any(id => !PackageId.TryParse(id, out _)) || suspension.Blockers.Distinct(StringComparer.Ordinal).Count() != suspension.Blockers.Count))
                throw new InvalidDataException($"Package '{package.PackageId}' has an invalid dependency suspension.");
            ValidateCapabilityGrants(package);
            ValidateExecutionRuntimeBindings(package);
            if (InstalledPackageProjection.Keys(package) is { } acquired
                && package.ExecutionRuntimeBindings.Any(binding => !InstalledPackageProjection.Includes(acquired, binding.Role, binding.Rid)))
                throw new InvalidDataException("Installed package acquisition scope is invalid or disagrees with its runtime bindings.");
            if (package.SourcePackageContentIdentity is not null && !IsCanonicalHash(package.SourcePackageContentIdentity))
                throw new InvalidDataException("Installed source package content identity is invalid.");
            if (package.LocalBrowserArchiveSha256 is { } hash
                && (!IsCanonicalHash(hash) || package.Provenance.SourceKind is not
                        (InstalledPackageSourceKind.LocalArchive or InstalledPackageSourceKind.Registry)
                    || package.SourcePackageContentIdentity is null || package.AcquiredTargets is null))
                throw new InvalidDataException("Invalid local Browser projection reference.");
            var registryBrowser = package.Provenance.SourceKind == InstalledPackageSourceKind.Registry
                && package.LocalBrowserArchiveSha256 is not null;
            if (registryBrowser != (package.RegistryBrowserSourceArchiveSha256 is not null)
                || registryBrowser && (!IsCanonicalHash(package.RegistryBrowserSourceArchiveSha256)
                    || !IsCanonicalHash(package.Provenance.ProjectionFingerprint)
                    || package.SourcePackageContentIdentity != package.Provenance.SourceIdentity
                    || !package.AcquiredTargets!.Any(target => target.Role == SunderPackageFormat.AppHostRole)))
                throw new InvalidDataException("Invalid Registry Browser projection reference.");
            package.Policy?.Validate(package);
            package.Compatibility?.Validate(package);

            if (!paths.IsCanonicalInstalledPath(package.PackageId, package.Version, package.InstallPath))
            {
                throw new InvalidDataException(
                    $"Installed package '{package.PackageId}' path '{package.InstallPath}' is outside its current versioned package root.");
            }

            var expectedManifestPath = Path.GetFullPath(Path.Combine(
                package.InstallPath,
                SunderPackageFormat.ManifestPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!PathsEqual(expectedManifestPath, package.ManifestPath))
            {
                throw new InvalidDataException(
                    $"Installed package '{package.PackageId}' manifest path '{package.ManifestPath}' is not canonical.");
            }
            if (!IsCanonicalHash(package.ContentIdentity))
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' has an invalid content identity.");
            }
            if (package.ContentInventory is null
                || package.ContentInventory.Count == 0
                || package.ContentInventory.Count > SunderPackageFormat.MaxContentIndexEntries)
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' has an invalid content inventory.");
            }
            var inventoryPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var content in package.ContentInventory)
            {
                if (content is null
                    || !ArchiveRelativePath.TryParse(
                        content.Path,
                        SunderPackageFormat.MaxArchivePathLength,
                        SunderPackageFormat.MaxArchivePathDepth,
                        out var contentPath,
                        out _)
                    || !SunderPackageFormat.IsAllowedArchivePath(contentPath.ToString())
                        && content.Path != SunderUiInventory.InventoryPath
                        && content.Path != SunderUiInventory.ObjectRoot + content.Sha256
                    || SunderPackageFormat.IsContentIndexPath(contentPath.ToString())
                    || !inventoryPaths.Add(contentPath.ToString())
                    || !IsCanonicalHash(content.Sha256)
                    || content.Size < 0)
                {
                    throw new InvalidDataException($"Installed package '{package.PackageId}' has an invalid content inventory entry.");
                }
            }
            if (!inventoryPaths.Contains(SunderPackageFormat.ManifestPath))
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' content inventory is missing its manifest.");
            }

            if (package.DependsOn is null)
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' is missing dependencies.");
            }
            foreach (var dependency in package.DependsOn)
            {
                if (!PackageId.TryParse(dependency.PackageId, out _)
                    || !PackageVersionRange.TryParse(dependency.VersionRange, out _))
                {
                    throw new InvalidDataException(
                        $"Installed package '{package.PackageId}' has invalid dependency '{dependency.PackageId}' range '{dependency.VersionRange}'.");
                }
            }
        }
    }

    internal async Task<IReadOnlyList<InstalledPackageDescriptor>> ListDescriptorsAsync(CancellationToken token)
    {
        using var read = await OpenReadAsync(token);
        var records = await read.ListAsync(token);
        var packages = new List<InstalledPackageDescriptor>(records.Count);
        foreach (var record in records.OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase))
        {
            try { packages.Add(await read.ToDescriptorAsync(record, token)); }
            catch (Exception error) when (error is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
            {
                // Management needs the validated catalog identity to offer
                // reinstall or removal. Never project roles, images, bindings
                // or service declarations from an invalid installation.
                token.ThrowIfCancellationRequested();
                packages.Add(new(record.PackageId, record.PackageId, record.Version, PackageHostRoles.None,
                    null, null, record.IsEnabled,
                    record.DependsOn.Select(edge => new PackageDependencyDescriptor(edge.PackageId, edge.VersionRange)).ToArray(),
                    record.InstalledAtUtc, "Package files failed verification. Reinstall or remove this package.",
                    Provenance: record.Provenance.ToDescriptor(),
                    GrantedSensitiveCapabilities: PackageSensitiveCapabilityPolicy.GetEffectiveCapabilities(record).Order(StringComparer.Ordinal).ToArray()));
            }
        }
        return packages;
    }

    public async Task<InstalledPackageDescriptor> ToDescriptorAsync(
        InstalledPackageRecord package, CancellationToken cancellationToken = default)
    {
        using var read = await OpenReadAsync(cancellationToken);
        return await read.ToDescriptorAsync(package, cancellationToken);
    }

    private async Task<InstalledPackageDescriptor> ValidateDescriptorAsync(
        InstalledPackageRecord package, CancellationToken cancellationToken)
    {
        var validation = await InstalledPackageProjection.ValidateAsync(paths, package, cancellationToken);
        if (!validation.Success || validation.Manifest is null)
        {
            throw new InvalidDataException(
                $"Installed package '{package.PackageId}' is invalid: {string.Join(" | ", validation.Errors)}");
        }
        var manifest = validation.Manifest;
        PackageManifestAdmissionPolicy.EnsureSupported(manifest);
        if (!string.Equals(manifest.Id, package.PackageId, StringComparison.Ordinal)
            || !string.Equals(manifest.Version, package.Version, StringComparison.Ordinal)
            || !string.Equals(manifest.Name, package.Name, StringComparison.Ordinal)
            || !string.Equals(manifest.Summary, package.Summary, StringComparison.Ordinal)
            || !string.Equals(manifest.Icon, package.Icon, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Installed package '{package.PackageId}' catalog identity does not match its strict manifest.");
        }
        if (validation.ContentIndex is null
            || !PackageSessionPreparer.InventoryMatches(validation.ContentIndex, package.ContentInventory)
            || !string.Equals(
                PackageSessionPreparer.ComputeContentIdentity(package.InstallPath),
                package.ContentIdentity,
                StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Installed package '{package.PackageId}' content identity or inventory does not match its strict package content.");
        }
        var icon = string.IsNullOrWhiteSpace(package.Icon)
            ? null
            : new PackageIconDescriptor(null, package.Icon);
        var dependencies = package.DependsOn
            .Select(dependency => new PackageDependencyDescriptor(dependency.PackageId, dependency.VersionRange))
            .ToArray();
        return new InstalledPackageDescriptor(
            package.PackageId,
            package.Name,
            package.Version,
            PackageTargetSelection.GetHostRoles(manifest, InstalledPackageProjection.Keys(package)),
            package.Summary,
            icon,
            package.IsEnabled,
            dependencies,
            package.InstalledAtUtc,
            package.DependencySuspension is { } suspended ? $"Disabled: requires a compatible, enabled {string.Join(", ", suspended.Blockers)}."
                : !package.IsEnabled ? "Disabled" : null,
            (manifest.UsesContracts ?? [])
                .Where(use => use is not null && (package.AcquiredTargets is null || package.AcquiredTargets.Any(target => target.Role == use.Role)
                    || use.Role == SunderUiDeclaration.Role && manifest.Ui is not null))
                .Select(static use => new PackageRpcContractUseDescriptor(
                    use!.Role!,
                    use.ContractId!,
                    use.ContractVersion!,
                    use.AbiSha256!,
                    use.Required!.Value,
                    (use.Actions ?? []).Where(static action => action is not null).Select(static action => action!).ToArray()))
                .ToArray(),
            package.Provenance.ToDescriptor(),
            PackageSensitiveCapabilityPolicy.GetEffectiveCapabilities(package)
                .Order(StringComparer.Ordinal)
                .ToArray(),
            ProjectExecutionRuntimeBindings(package, manifest))
        {
            DependencyBlockReason = package.DependencySuspension is not { } block ? null :
                $"Requires a compatible, enabled {string.Join(", ", block.Blockers)}. Update the dependent or restore a compatible dependency.",
        };
    }

    private static bool IsCanonicalHash(string? value)
        => value is { Length: 64 }
           && value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static int ReadSchemaVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Installed package catalog root must be an object.");
        }

        var schemaProperties = document.RootElement
            .EnumerateObject()
            .Where(static property => property.NameEquals("schemaVersion"))
            .ToArray();
        if (schemaProperties.Length != 1
            || schemaProperties[0].Value.ValueKind != JsonValueKind.Number
            || !schemaProperties[0].Value.TryGetInt32(out var schemaVersion))
        {
            throw new JsonException("Installed package catalog must contain one integer schemaVersion.");
        }

        return schemaVersion;
    }

    private InvalidDataException UnsupportedSchema(int schemaVersion)
        => new(
            $"Installed package catalog '{paths.StateFilePath}' uses unsupported pre-release schema version {schemaVersion}. "
            + "No migration or reinterpretation is supported. Stop the Runtime and run 'sunder runtime reset --yes'; "
            + "the data-safe reset preserves package data, settings, secrets, credentials, workspaces, and user files.");

    private static void ValidateProvenance(InstalledPackageRecord package)
    {
        var provenance = package.Provenance
            ?? throw new InvalidDataException($"Installed package '{package.PackageId}' is missing provenance.");
        if (!Enum.IsDefined(provenance.SourceKind) || !Enum.IsDefined(provenance.VersionPolicy))
        {
            throw new InvalidDataException($"Installed package '{package.PackageId}' has invalid provenance.");
        }

        if (provenance.SourceKind == InstalledPackageSourceKind.Registry)
        {
            Uri normalizedOrigin;
            try
            {
                normalizedOrigin = RegistryOrigin.Normalize(provenance.RegistryOrigin ?? string.Empty);
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' has an invalid Registry origin.", exception);
            }

            if (!string.Equals(normalizedOrigin.AbsoluteUri, provenance.RegistryOrigin, StringComparison.Ordinal)
                || !PackageId.TryParse(provenance.SourcePackageId, out _)
                || !string.Equals(provenance.SourcePackageId, package.PackageId, StringComparison.Ordinal)
                || !IsCanonicalHash(provenance.SourceIdentity)
                || provenance.VersionRange is not null && !PackageVersionRange.TryParse(provenance.VersionRange, out _))
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' has invalid Registry provenance.");
            }

            var validSelection = provenance.VersionPolicy switch
            {
                InstalledPackageVersionPolicy.FollowTag => !string.IsNullOrWhiteSpace(provenance.RequestedTag)
                    && provenance.RequestedVersion is null,
                InstalledPackageVersionPolicy.ExplicitVersion => SemanticVersion.TryParse(provenance.RequestedVersion, out _)
                    && provenance.RequestedTag is null
                    && provenance.VersionRange is null,
                InstalledPackageVersionPolicy.TransitiveDependency => provenance.RequestedTag is null
                    && provenance.RequestedVersion is null
                    && provenance.VersionRange is null
                    && !provenance.IncludePrerelease,
                _ => false,
            };
            if (!validSelection)
            {
                throw new InvalidDataException($"Installed package '{package.PackageId}' has an invalid Registry version policy.");
            }
            return;
        }

        if (provenance.VersionPolicy != InstalledPackageVersionPolicy.Unmanaged
            || provenance.RegistryOrigin is not null
            || provenance.SourcePackageId is not null
            || provenance.RequestedTag is not null
            || provenance.RequestedVersion is not null
            || provenance.VersionRange is not null
            || provenance.IncludePrerelease
            || provenance.SourceKind == InstalledPackageSourceKind.LocalArchive && !IsCanonicalHash(provenance.SourceIdentity)
            || provenance.SourceKind == InstalledPackageSourceKind.Unknown && provenance.SourceIdentity is not null
            || provenance.SourceKind == InstalledPackageSourceKind.Development && string.IsNullOrWhiteSpace(provenance.SourceIdentity))
        {
            throw new InvalidDataException($"Installed package '{package.PackageId}' has invalid unmanaged provenance.");
        }
    }

    private static void ValidateCapabilityGrants(InstalledPackageRecord package)
    {
        var grants = package.CapabilityGrants
                     ?? throw new InvalidDataException(
                         $"Installed package '{package.PackageId}' is missing capability grants.");
        var manifestSha256 = PackageSensitiveCapabilityPolicy.GetManifestSha256(package);
        var capabilities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var grant in grants)
        {
            if (grant is null
                || !PackageSensitiveCapabilityPolicy.IsSensitive(grant.Capability)
                || !capabilities.Add(grant.Capability)
                || !string.Equals(grant.PackageVersion, package.Version, StringComparison.Ordinal)
                || !string.Equals(grant.ManifestSha256, manifestSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Installed package '{package.PackageId}' contains an invalid sensitive capability grant.");
            }
        }
    }

    private static void ValidateExecutionRuntimeBindings(InstalledPackageRecord package)
    {
        var bindings = package.ExecutionRuntimeBindings
                       ?? throw new InvalidDataException(
                           $"Installed package '{package.PackageId}' is missing execution-runtime bindings.");
        if (bindings.Count > SunderPackageFormat.MaxTargets)
        {
            throw new InvalidDataException(
                $"Installed package '{package.PackageId}' contains too many execution-runtime bindings.");
        }

        var targetKeys = new HashSet<(string Role, string Rid)>();
        foreach (var binding in bindings)
        {
            if (binding is null
                || !string.Equals(binding.Role, SunderPackageFormat.RuntimeHostRole, StringComparison.Ordinal)
                || !SunderPackageFormat.IsRuntimeIdentifier(binding.Rid)
                || binding.Requirement is null || binding.Runtime is null || binding.InstalledArtifact is null
                || binding.Runtime.Rid != binding.Rid
                || !IsCanonicalUtc(binding.ResolvedAtUtc)
                || !targetKeys.Add((binding.Role, binding.Rid)))
            {
                throw new InvalidDataException(
                    $"Installed package '{package.PackageId}' contains an invalid execution-runtime binding.");
            }
            try
            {
                OfficialRuntimeSourcePolicy.ValidateRequirement(binding.Requirement);
                OfficialRuntimeSourcePolicy.ValidateInstalledArtifact(binding.Runtime, binding.InstalledArtifact);
                if (binding.Requirement.RuntimeId != binding.Runtime.RuntimeId || binding.Requirement.ModuleAbi != binding.Runtime.ModuleAbi
                    || !PackageVersionRange.IsSatisfiedBy(binding.Runtime.VendorVersion, binding.Requirement.VersionRange))
                    throw new InvalidDataException("The committed runtime does not satisfy its package requirement.");
            }
            catch (Exception error) when (error is ArgumentException or FormatException or RuntimeException or InvalidDataException)
            { throw new InvalidDataException($"Installed package '{package.PackageId}' contains invalid official runtime evidence.", error); }
        }
    }

    private static IReadOnlyList<PackageTargetExecutionRuntimeBinding> ProjectExecutionRuntimeBindings(
        InstalledPackageRecord package,
        SunderPackageManifest manifest)
        => package.ExecutionRuntimeBindings.Select(binding =>
        {
            var target = InstalledPackageProjection.Targets(package, manifest)
                .Where(static target => target is not null)
                .Select(static target => target!)
                .SingleOrDefault(target =>
                    string.Equals(target.Role, binding.Role, StringComparison.Ordinal)
                    && string.Equals(target.Rid, binding.Rid, StringComparison.Ordinal));
            var requirement = target?.ExecutionRuntime;
            if (requirement is null
                || binding.Requirement != new RuntimeExecutionRuntimeRequirement(requirement.Id!, requirement.VersionRange!, requirement.ModuleAbi!)
                || requirement.Id != binding.Runtime.RuntimeId || requirement.ModuleAbi != binding.Runtime.ModuleAbi
                || !PackageVersionRange.IsSatisfiedBy(binding.Runtime.VendorVersion, requirement.VersionRange!))
            {
                throw new InvalidDataException(
                    $"Installed package '{package.PackageId}' execution-runtime binding for target "
                    + $"'{binding.Role}/{binding.Rid}' does not match its strict manifest requirement.");
            }

            return new PackageTargetExecutionRuntimeBinding(
                binding.Role,
                binding.Rid,
                binding.Requirement,
                binding.Runtime,
                binding.InstalledArtifact,
                binding.ResolvedAtUtc);
        }).ToArray();

    private static bool IsCanonicalUtc(DateTimeOffset value)
        => value != default && value.Offset == TimeSpan.Zero;

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
