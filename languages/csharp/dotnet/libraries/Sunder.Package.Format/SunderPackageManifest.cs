using System.Text.Json.Serialization;

namespace Sunder.Package.Format;

public sealed class SunderPackageManifest
{
    // Only the strict V3 reader attaches this declaration. Keep it out of
    // generic serialization and the V1/V2 reader's accepted JSON properties.
    internal SunderUiDeclaration? Ui { get; set; }

    [JsonPropertyName("archiveFormatVersion")]
    public int? ArchiveFormatVersion { get; init; }

    [JsonPropertyName("manifestVersion")]
    public int? ManifestVersion { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("icon")]
    public string? Icon { get; init; }

    [JsonPropertyName("dependsOn")]
    public IReadOnlyList<SunderPackageDependencyManifest>? DependsOn { get; init; }

    [JsonPropertyName("targets")]
    public IReadOnlyList<SunderPackageTargetManifest?>? Targets { get; init; }

    [JsonPropertyName("contractBundles")]
    public IReadOnlyList<SunderPackageContractBundleManifest?>? ContractBundles { get; init; }

    [JsonPropertyName("usesContracts")]
    public IReadOnlyList<SunderPackageContractUseManifest?>? UsesContracts { get; init; }

    [JsonPropertyName("provides")]
    public IReadOnlyList<SunderPackageProviderManifest?>? Provides { get; init; }

    [JsonPropertyName("packageArtifactImports")]
    public IReadOnlyList<SunderPackageArtifactImportManifest?>? PackageArtifactImports { get; init; }

    [JsonPropertyName("packageApiImports")]
    public IReadOnlyList<SunderPackageApiImportManifest?>? PackageApiImports { get; init; }

    [JsonPropertyName("providerImports")]
    public IReadOnlyList<SunderPackageProviderImportManifest?>? ProviderImports { get; init; }

    [JsonPropertyName("platformImports")]
    public IReadOnlyList<SunderPackagePlatformImportManifest?>? PlatformImports { get; init; }
}

public sealed class SunderPackageDependencyManifest
{
    [JsonPropertyName("packageId")]
    public string? PackageId { get; init; }

    [JsonPropertyName("versionRange")]
    public string? VersionRange { get; init; }

    [JsonPropertyName("presence")]
    public string? Presence { get; init; }
}

public sealed class SunderPackageTargetManifest
{
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("rid")]
    public string? Rid { get; init; }

    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("entryPoint")]
    public string? EntryPoint { get; init; }

    [JsonPropertyName("targetFramework")]
    public string? TargetFramework { get; init; }

    [JsonPropertyName("sdkVersion")]
    public string? SdkVersion { get; init; }

    [JsonPropertyName("avaloniaVersion")]
    public string? AvaloniaVersion { get; init; }

    [JsonPropertyName("requiredHostCapabilities")]
    public IReadOnlyList<string?>? RequiredHostCapabilities { get; init; }

    [JsonPropertyName("executionRuntime")]
    public SunderPackageExecutionRuntimeManifest? ExecutionRuntime { get; init; }

    [JsonPropertyName("views")]
    public IReadOnlyList<SunderPackageWebViewManifest?>? Views { get; init; }

    [JsonPropertyName("browserAccess")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SunderPackageBrowserAccessManifest? BrowserAccess
    {
        get;
        init => field = value ?? throw new System.Text.Json.JsonException("browserAccess cannot be null.");
    }
}

// An additional restriction on App authority. Omission selects no methods or fields.
public sealed record SunderPackageBrowserAccessManifest(
    [property: JsonPropertyName("rpcMethods")] IReadOnlyList<string> RpcMethods,
    [property: JsonPropertyName("settings")] IReadOnlyList<string> Settings)
{
    // Host-mediated Stack operations are independent of App RPC permission.
    [JsonPropertyName("stackProviders")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? StackProviders
    {
        get;
        init => field = value ?? throw new System.Text.Json.JsonException("stackProviders cannot be null.");
    }
}

public sealed record SunderPackageExecutionRuntimeManifest
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("versionRange")]
    public string? VersionRange { get; init; }

    [JsonPropertyName("moduleAbi")]
    public string? ModuleAbi { get; init; }
}

public sealed class SunderPackageWebViewManifest
{
    [JsonPropertyName("viewId")]
    public string? ViewId { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("route")]
    public string? Route { get; init; }

    [JsonPropertyName("icon")]
    public string? Icon { get; init; }

    [JsonPropertyName("defaultPlacement")]
    public string? DefaultPlacement { get; init; }

    [JsonPropertyName("showInHotbar")]
    public bool? ShowInHotbar { get; init; }
}

public sealed class SunderPackageContractBundleManifest
{
    [JsonPropertyName("source")]
    public string? Source { get; init; }

    [JsonPropertyName("authorityKind")]
    public string? AuthorityKind { get; init; }

    [JsonPropertyName("authorityId")]
    public string? AuthorityId { get; init; }

    [JsonPropertyName("selectedAuthorityRelease")]
    public string? SelectedAuthorityRelease { get; init; }

    [JsonPropertyName("selectedAuthorityContentIdentity")]
    public string? SelectedAuthorityContentIdentity { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("descriptorPath")]
    public string? DescriptorPath { get; init; }

    [JsonPropertyName("descriptorSha256")]
    public string? DescriptorSha256 { get; init; }

    [JsonPropertyName("abiSha256")]
    public string? AbiSha256 { get; init; }

    [JsonPropertyName("exposure")]
    public string? Exposure { get; init; }
}

public sealed class SunderPackageContractUseManifest
{
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }

    [JsonPropertyName("abiSha256")]
    public string? AbiSha256 { get; init; }

    [JsonPropertyName("required")]
    public bool? Required { get; init; }

    [JsonPropertyName("actions")]
    public IReadOnlyList<string?>? Actions { get; init; }

    // Selectors over this use's exact local bundle. Absence retains exact matching.
    [JsonPropertyName("consumerRequirements")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? ConsumerRequirements { get; init; }
}

public sealed class SunderPackageProviderManifest
{
    [JsonPropertyName("providerId")]
    public string? ProviderId { get; init; }

    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("contractId")]
    public string? ContractId { get; init; }

    [JsonPropertyName("contractVersion")]
    public string? ContractVersion { get; init; }

    [JsonPropertyName("descriptorSha256")]
    public string? DescriptorSha256 { get; init; }

    [JsonPropertyName("abiSha256")]
    public string? AbiSha256 { get; init; }

    [JsonPropertyName("audience")]
    public string? Audience { get; init; }
}
