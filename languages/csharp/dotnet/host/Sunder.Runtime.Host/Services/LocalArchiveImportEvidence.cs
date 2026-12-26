using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Stacks;

namespace Sunder.Runtime.Host.Services;

internal static class LocalArchiveImportEvidence
{
    // A disk install approves the consumer's bytes, not arbitrary contracts from a
    // similarly named provider. Reconstruct the *complete* inventory pinned by the
    // manifest, then run the same hash, authority, ABI and graph checks as a dev import.
    internal static async Task<DevelopmentImportAuthority> ReadAsync(RuntimePackageSource consumer,
        IReadOnlyDictionary<string, RuntimePackageSource> graph, RuntimePackagePaths paths, CancellationToken token)
    {
        var manifest = consumer.Manifest!;
        var hash = RuntimeRpcPackageMetadata.GetManifestSha256(consumer.ContentIndex!);
        var preparedPath = new DevelopmentImportAuthorityStore(paths).PathFor(hash);
        if (File.Exists(preparedPath))
        {
            var bytes = await DevelopmentImportAuthorityStore.ReadAsync(preparedPath, DevelopmentImportAuthorityStore.MaximumReceiptBytes, token);
            var prepared = StrictJsonSerializer.Deserialize<DevelopmentImportAuthority>(bytes, DevelopmentImportAuthorityStore.Json)
                ?? throw new InvalidDataException("The retained local import inventory is empty.");
            DevelopmentImportAuthorityStore.Validate(prepared, manifest, hash);
            return prepared;
        }

        var artifacts = (manifest.PackageArtifactImports ?? []).OfType<SunderPackageArtifactImportManifest>()
            .ToDictionary(value => value.PackageId!, StringComparer.Ordinal);
        var platforms = DevelopmentImportAuthorityStore.Platforms(manifest);
        var inventories = new List<DevelopmentPackageImport>();
        var catalogSources = new List<RuntimePackageSource> { consumer };
        foreach (var artifact in artifacts.Values)
        {
            token.ThrowIfCancellationRequested();
            var exact = graph.GetValueOrDefault(artifact.PackageId!);
            var fromProvider = exact is not null && exact.Manifest!.Version == artifact.SelectedPackageVersion
                && (exact.RegistryPolicyContentIdentity ?? exact.ContentIdentity) == artifact.SelectedPackageContentIdentity;
            var source = fromProvider ? exact! : consumer;
            if (fromProvider) catalogSources.Add(source);
            var bundles = fromProvider
                ? (source.Manifest!.ContractBundles ?? []).OfType<SunderPackageContractBundleManifest>().Where(bundle => bundle.Exposure == "public")
                : ReferencedBundles(manifest, artifact.PackageId!);
            var contracts = bundles.OrderBy(bundle => bundle.ContractId, StringComparer.Ordinal).Select(bundle =>
            {
                var owned = bundle.AuthorityKind == "package" && bundle.AuthorityId == artifact.PackageId;
                var descriptor = PackageCompatibilityAuthority.ReadContract(source, bundle);
                return new RegistryPackagePublicApiContractV1(bundle.ContractId!, bundle.Version!, descriptor.GetCanonicalUtf8().Length,
                    descriptor.Sha256, descriptor.AbiSha256, owned ? "owned" : "imported", bundle.AuthorityKind!, bundle.AuthorityId!,
                    owned ? artifact.SelectedPackageVersion! : bundle.SelectedAuthorityRelease!,
                    owned ? artifact.SelectedPackageContentIdentity! : bundle.SelectedAuthorityContentIdentity!);
            }).ToArray();
            // A selection can intentionally omit contracts. Only a complete inventory can
            // be checked against the digest, even when the dependency itself is optional.
            if (!fromProvider && contracts.Length < artifact.PublicContractCount)
            {
                var catalog = platforms.Length == 0 ? "" : " --platform-catalog <file-or-directory>";
                throw new InvalidDataException($"{PackagePolicyErrorCodes.PolicyRequired}: '{consumer.PackageId}' includes "
                    + $"{contracts.Length} of {artifact.PublicContractCount} public contracts from '{artifact.PackageId}' {artifact.SelectedPackageVersion}. "
                    + $"Run 'sunder dev package prepare-imports <extracted-consumer-folder> --candidate <archive>{catalog}' "
                    + "with the exact archive for each selected package import, then retry installation.");
            }
            var inventory = new RegistryPackagePublicApiInventoryV1(1, artifact.PackageId!, artifact.SelectedPackageVersion!,
                artifact.SelectedPackageContentIdentity!, contracts.Length, contracts);
            var response = new RegistryPackagePublicApiInventoryResponseV1(inventory, artifact.PublicInventorySha256!);
            DevelopmentImportAuthorityStore.ValidateInventory(artifact, response);
            var authorities = contracts.Where(contract => contract.AuthorityKind == "package" && contract.AuthorityId != artifact.PackageId)
                .Select(contract => contract.AuthorityId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(id => artifacts.TryGetValue(id, out var owner)
                    ? new RegistryPackageAuthorityRequirement(id, owner.RequestedVersionRange!, owner.IncludePrerelease!.Value)
                    : throw DevelopmentImportAuthorityStore.Invalid($"Missing reviewed authority '{id}'.")).ToArray();
            inventories.Add(new(response, artifact.RequestedVersionRange!, artifact.IncludePrerelease!.Value, authorities));
        }
        // The consumer may omit a platform descriptor re-exported by its selected
        // provider. Use only descriptors naming this exact catalog; the full catalog
        // hash must match even when a package supplies all of the input descriptors.
        var catalogs = platforms.Select(subject =>
        {
            var descriptors = new Dictionary<string, SunderRpcContractDescriptor>(StringComparer.Ordinal);
            foreach (var source in catalogSources)
            {
                foreach (var bundle in (source.Manifest!.ContractBundles ?? []).OfType<SunderPackageContractBundleManifest>())
                {
                    if (bundle.AuthorityKind == "platform" && bundle.AuthorityId == subject.AuthorityId
                        && bundle.SelectedAuthorityRelease == subject.ReleaseVersion && bundle.SelectedAuthorityContentIdentity == subject.CatalogSha256)
                        descriptors.TryAdd(bundle.ContractId!, PackageCompatibilityAuthority.ReadContract(source, bundle));
                }
            }
            descriptors.TryAdd(SunderStackContributorRpc.Descriptor.ContractId, SunderStackContributorRpc.Descriptor);
            var bytes = SunderPlatformContractCatalog.Create(subject.ReleaseVersion, descriptors.Values.ToArray());
            SunderPlatformContractCatalog.ValidateCacheOwnership(bytes, subject.CatalogSha256);
            return Convert.ToBase64String(bytes);
        }).ToArray();
        var result = new DevelopmentImportAuthority(1, "local", consumer.PackageId, manifest.Version!, hash, null, inventories, catalogs);
        DevelopmentImportAuthorityStore.Validate(result, manifest, hash);
        return result;
    }

    private static IEnumerable<SunderPackageContractBundleManifest> ReferencedBundles(SunderPackageManifest manifest, string packageId)
    {
        var references = (manifest.PackageApiImports ?? []).OfType<SunderPackageApiImportManifest>()
            .Where(import => import.PackageId == packageId).SelectMany(import => import.BundleRefs ?? [])
            .Concat((manifest.ProviderImports ?? []).OfType<SunderPackageProviderImportManifest>()
                .Where(import => import.PackageId == packageId).Select(import => import.BundleRef))
            .OfType<SunderPackageContractReferenceManifest>().Select(reference => (reference.ContractId, reference.ContractVersion)).ToHashSet();
        return (manifest.ContractBundles ?? []).OfType<SunderPackageContractBundleManifest>()
            .Where(bundle => references.Contains((bundle.ContractId, bundle.Version)));
    }
}
