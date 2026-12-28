namespace Sunder.Runtime.Contracts;

/// <summary>Selected-source declaration facts. Absence is unknown, not an empty declaration.</summary>
public sealed record PackageInformationDescriptor(
    string PackageId,
    string Version,
    string ContentIdentity,
    PackageSourceKind SourceKind,
    IReadOnlyList<PackageFeatureDescriptor> Features,
    IReadOnlyList<PackageRelationshipDescriptor> Dependencies,
    IReadOnlyList<PackagePublicBindingDescriptor> PublicBindings,
    IReadOnlyList<PackagePublicUseDescriptor> PublicUses)
{
    public string? Summary { get; init; }
    /// <summary>Targets present in this exact local source. Older Hosts omit this field.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackagePlatformTargetDescriptor>? AcquiredTargets { get; init; }
    private IReadOnlyList<PackagePlatformTargetDescriptor>? _declaredTargets;
    /// <summary>All role/RID declarations in this source version, not acquired or authorized targets. Null means unavailable.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackagePlatformTargetDescriptor>? DeclaredTargets
    {
        get => _declaredTargets;
        init
        {
            // Six native RIDs per role, plus the optional V2 Browser presentation.
            var targets = value is null ? null : RuntimeContractCollections.FreezeBounded(value, 13);
            if (targets is { Count: 13 } && targets.Count(t => t is { Role: "app", Rid: "browser-wasm" }) != 1)
                throw new ArgumentException("A thirteenth target requires one Browser presentation.", nameof(value));
            _declaredTargets = targets;
        }
    }
    public IReadOnlyList<PackageFeatureDescriptor> Features { get; } = RuntimeContractCollections.FreezeBounded(Features, 4096);
    public IReadOnlyList<PackageRelationshipDescriptor> Dependencies { get; } = RuntimeContractCollections.FreezeBounded(Dependencies, 128);
    public IReadOnlyList<PackagePublicBindingDescriptor> PublicBindings { get; } = RuntimeContractCollections.FreezeBounded(PublicBindings, 128);
    public IReadOnlyList<PackagePublicUseDescriptor> PublicUses { get; } = RuntimeContractCollections.FreezeBounded(PublicUses, 128);
}

public sealed record PackagePlatformTargetDescriptor(string Role, string Rid);
public sealed record PackageFeatureDescriptor(string Role, string Rid, string Capability);
public sealed record PackageIntegrationDescriptor(string Role, string ContractId, string Version, string Kind);
public sealed record PackageRelationshipDescriptor(string PackageId, string VersionRange, string Presence, IReadOnlyList<PackageIntegrationDescriptor> Bindings)
{
    public IReadOnlyList<PackageIntegrationDescriptor> Bindings { get; } = RuntimeContractCollections.FreezeBounded(Bindings, 256);
}
public sealed record PackagePublicProviderDescriptor(string Role, string ProviderId);
public sealed record PackagePublicBindingDescriptor(string ContractId, string Version, string Kind, IReadOnlyList<PackagePublicProviderDescriptor> Providers)
{
    public IReadOnlyList<PackagePublicProviderDescriptor> Providers { get; } = RuntimeContractCollections.FreezeBounded(Providers, 128);
}
public sealed record PackagePublicUseDescriptor(string Role, string ContractId, string Version, bool Required, IReadOnlyList<string> Actions)
{
    public IReadOnlyList<string> Actions { get; } = RuntimeContractCollections.FreezeBounded(Actions, 3);
}
