using System.Text.Json.Serialization;

namespace Sunder.Runtime.Contracts;

/// <summary>Verified Registry selections and their effects. Never an execution token.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RuntimeRegistryQueueReview(
    IReadOnlyList<RuntimeRegistryReviewedPackage> Packages, IReadOnlyList<RuntimeRegistryReviewImpact> Impacts)
{
    private IReadOnlyList<RuntimeRegistryReviewedPackage> _packages = RuntimeContractCollections.FreezeBounded(Packages, RuntimeExecutionRuntimeManagementLimits.MaximumItems);
    private IReadOnlyList<RuntimeRegistryReviewImpact> _impacts = RuntimeContractCollections.FreezeBounded(Impacts, RuntimeExecutionRuntimeManagementLimits.MaximumItems);
    [JsonRequired] public IReadOnlyList<RuntimeRegistryReviewedPackage> Packages
    {
        get => _packages;
        init => _packages = RuntimeContractCollections.FreezeBounded(value, RuntimeExecutionRuntimeManagementLimits.MaximumItems);
    }
    [JsonRequired] public IReadOnlyList<RuntimeRegistryReviewImpact> Impacts
    {
        get => _impacts;
        init => _impacts = RuntimeContractCollections.FreezeBounded(value, RuntimeExecutionRuntimeManagementLimits.MaximumItems);
    }
}

/// <summary>Acquisition binds the manifest, selected projections, grants and targets, including verified installed content for Keep.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RuntimeRegistryReviewedPackage(
    [property: JsonRequired] string PackageId,
    [property: JsonRequired] string RegistryOrigin,
    [property: JsonRequired] bool Requested,
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] string AcquisitionFingerprint);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RuntimeRegistryReviewImpact(
    [property: JsonRequired] string PackageId,
    [property: JsonRequired] string Description,
    [property: JsonRequired] string Identity);
