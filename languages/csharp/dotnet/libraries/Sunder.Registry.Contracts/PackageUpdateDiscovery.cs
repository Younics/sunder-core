using System.Text.Json.Serialization;

namespace Sunder.Registry.Contracts;

// A selected pin is observed individually. All other pins at this origin
// must keep their installed versions, even when required as dependencies.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RegistryDiscoverPackageUpdatesRequest(
    [property: JsonRequired] RegistryResolvePackageChangesRequest Selection,
    IReadOnlyList<string> PinnedPackageIds)
{
    public const int MaximumRoots = 32;
    private IReadOnlyList<string> _pinnedPackageIds = PolicyCollections.FreezeBounded(PinnedPackageIds);
    [JsonRequired] public IReadOnlyList<string> PinnedPackageIds
    {
        get => _pinnedPackageIds;
        init => _pinnedPackageIds = PolicyCollections.FreezeBounded(value);
    }
}

public sealed record RegistryPackageUpdateObservation(
    string PackageId, string CurrentVersion, string? AvailableVersion, string? Error, bool BulkEligible = false);
