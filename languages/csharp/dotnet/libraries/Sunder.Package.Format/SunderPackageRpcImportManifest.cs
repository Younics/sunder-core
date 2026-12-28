using System.Text.Json.Serialization;

namespace Sunder.Package.Format;

public sealed class SunderPackageArtifactImportManifest
{
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    [JsonPropertyName("requestedVersionRange")]
    public string? RequestedVersionRange { get; init; }

    [JsonPropertyName("includePrerelease")]
    public bool? IncludePrerelease { get; init; }

    [JsonPropertyName("selectedPackageVersion")]
    public string? SelectedPackageVersion { get; init; }

    [JsonPropertyName("selectedPackageContentIdentity")]
    public string? SelectedPackageContentIdentity { get; init; }

    [JsonPropertyName("publicContractCount")]
    public int? PublicContractCount { get; init; }

    [JsonPropertyName("publicInventorySha256")]
    public string? PublicInventorySha256 { get; init; }

    [JsonPropertyName("authorityConstraints")]
    public IReadOnlyList<SunderPackageAuthorityConstraintManifest?>? AuthorityConstraints { get; init; }
}

public sealed class SunderPackageApiImportManifest
{
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    [JsonPropertyName("presence")]
    public string? Presence { get; init; }

    [JsonPropertyName("bundleRefs")]
    public IReadOnlyList<SunderPackageContractReferenceManifest?>? BundleRefs { get; init; }

    [JsonPropertyName("useRefs")]
    public IReadOnlyList<SunderPackageContractUseReferenceManifest?>? UseRefs { get; init; }

    /// <summary>Absent for complete API imports. "contracts" selects explicit roots and their reference metadata.</summary>
    [JsonPropertyName("selection")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Selection { get; init; }

    /// <summary>Checks exact membership against an independently authenticated package-authority inventory.</summary>
    internal bool MatchesInventory(IEnumerable<(string Id, string Version)> packageContracts)
    {
        if (BundleRefs is not { Count: > 0 } || Selection is not (null or "contracts")) return false;
        var remaining = packageContracts.ToHashSet();
        foreach (var reference in BundleRefs)
            if (reference?.ContractId is not { } id || reference.ContractVersion is not { } version || !remaining.Remove((id, version)))
                return false;
        return Selection == "contracts" || remaining.Count == 0;
    }

    internal static IReadOnlySet<string> ScopedRoles(SunderPackageManifest manifest) =>
        (manifest.PackageApiImports ?? []).Take(SunderPackageFormat.MaxContractUses)
            .Where(import => import?.Selection == "contracts")
            .SelectMany(import => (import!.UseRefs ?? []).Take(SunderPackageFormat.MaxContractUses))
            .Select(reference => reference?.Role).OfType<string>().ToHashSet(StringComparer.Ordinal);

    internal static IEnumerable<string> ReferenceClosure(IEnumerable<string> roots, IReadOnlyDictionary<string, SunderRpcModelProjection> projections)
    {
        var visited = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(roots);
        while (pending.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            if (!projections.TryGetValue(id, out var projection))
                throw new InvalidDataException($"rpc-authoring.evidence-mismatch: Missing projection for '{id}'.");
            foreach (var reference in projection.ServiceReferences.Values) pending.Enqueue(reference.ContractId);
        }
        return visited;
    }

    internal void ValidateClosure(IReadOnlyDictionary<string, SunderRpcModelProjection> projections)
    {
        if (UseRefs is not { Count: > 0 and <= SunderPackageFormat.MaxContractUses }
            || BundleRefs is not { Count: > 0 and <= SunderPackageFormat.MaxContractUses }
            || UseRefs.Any(reference => reference?.ContractId is null)
            || !ReferenceClosure(UseRefs.Select(reference => reference!.ContractId!), projections)
                .SequenceEqual(BundleRefs.Select(reference => reference?.ContractId), StringComparer.Ordinal))
            throw new InvalidDataException("rpc-authoring.evidence-mismatch: Package API bundles must exactly cover the selected reference closure.");
    }
}

public sealed class SunderPackageProviderImportManifest
{
    [JsonPropertyName("key")]
    public string? Key { get; init; }

    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    /// <summary>Optional installation presence. Absent on existing required provider imports.</summary>
    [JsonPropertyName("presence")]
    public string? Presence { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }

    [JsonPropertyName("bundleRef")]
    public SunderPackageContractReferenceManifest? BundleRef { get; init; }

    [JsonPropertyName("providerRefs")]
    public IReadOnlyList<SunderPackageProviderReferenceManifest?>? ProviderRefs { get; init; }
}

public sealed class SunderPackagePlatformImportManifest
{
    [JsonPropertyName("key")]
    public string? Key { get; init; }

    [JsonPropertyName("authorityKind")]
    public string? AuthorityKind { get; init; }

    [JsonPropertyName("authorityId")]
    public string? AuthorityId { get; init; }

    [JsonPropertyName("authorityReleaseRange")]
    public string? AuthorityReleaseRange { get; init; }

    [JsonPropertyName("includePrerelease")]
    public bool? IncludePrerelease { get; init; }

    [JsonPropertyName("selectedAuthorityRelease")]
    public string? SelectedAuthorityRelease { get; init; }

    [JsonPropertyName("selectedAuthorityContentIdentity")]
    public string? SelectedAuthorityContentIdentity { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }

    [JsonPropertyName("bundleRef")]
    public SunderPackageContractReferenceManifest? BundleRef { get; init; }

    [JsonPropertyName("providerRefs")]
    public IReadOnlyList<SunderPackageProviderReferenceManifest?>? ProviderRefs { get; init; }
}

public sealed class SunderPackageAuthorityConstraintManifest
{
    [JsonPropertyName("authorityKind")]
    public string? AuthorityKind { get; init; }

    [JsonPropertyName("authorityId")]
    public string? AuthorityId { get; init; }

    [JsonPropertyName("selectedAuthorityRelease")]
    public string? SelectedAuthorityRelease { get; init; }

    [JsonPropertyName("selectedAuthorityContentIdentity")]
    public string? SelectedAuthorityContentIdentity { get; init; }

}

public sealed class SunderPackageContractReferenceManifest
{
    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }
}

public sealed class SunderPackageContractUseReferenceManifest
{
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }
}

public sealed class SunderPackageProviderReferenceManifest
{
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("providerId")]
    public string? ProviderId { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }
}
