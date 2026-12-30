using System.Text.Json;
using Sunder.Registry.Contracts;

namespace Sunder.Package.Hosting;

// The native and paired marketplaces must ask about the same device. The RID
// and implementation profiles always describe the machine running the Host.
internal static class RegistryBrowse
{
    public const string OriginVariable = "SUNDER_HOST_MARKETPLACE_ORIGIN";

    internal static string Search(string? query, int skip, int take, RegistrySearchSort sort, string? packageRid)
    {
        var target = packageRid is null ? RegistryApiRoutes.Stacks : RegistryApiRoutes.Packages;
        var order = sort switch { RegistrySearchSort.Downloads => "downloads", RegistrySearchSort.Stars => "stars", _ => "updated" };
        var path = $"{RegistryApiRoutes.ToHttpClientRelativePath(target)}?skip={skip}&take={Math.Clamp(take, 1, 100)}&sort={order}";
        if (packageRid is not null) path += "&thumbnails=true";
        if (!string.IsNullOrWhiteSpace(query)) path += $"&query={Uri.EscapeDataString(query.Trim())}";
        return packageRid is null ? path : $"{path}&{DeviceProfileQuery(packageRid)}";
    }

    internal static string Package(string id, string rid, string? version = null)
    {
        var path = RegistryApiRoutes.ToHttpClientRelativePath(RegistryApiRoutes.Package(id)) + "?" + DeviceProfileQuery(rid);
        return version is null ? path : path + $"&version={Uri.EscapeDataString(version)}";
    }

    private static string DeviceProfileQuery(string rid)
    {
        var device = PackageHostCompatibility.CreateRegistryProfile(rid);
        var profiles = device.Profiles.Select(profile => RegistryClientCompatibilityProfile.ProfilesQueryParameter
            + "=" + Uri.EscapeDataString(JsonSerializer.Serialize(profile, JsonSerializerOptions.Web)));
        return RegistryClientCompatibilityProfile.RidQueryParameter + "=" + Uri.EscapeDataString(device.Rid) + "&" + string.Join('&', profiles);
    }
}
