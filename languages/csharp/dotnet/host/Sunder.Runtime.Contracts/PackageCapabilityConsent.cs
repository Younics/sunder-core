namespace Sunder.Runtime.Contracts;

public sealed record PackageCapabilityConsent(
    string PackageId,
    string PackageVersion,
    string ManifestSha256,
    IReadOnlyList<string> Capabilities,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? SourcePackageContentIdentity = null)
{
    public IReadOnlyList<string> Capabilities { get; }
        = RuntimeContractCollections.Freeze(Capabilities);
}
