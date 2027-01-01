using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Package.Format;

namespace Sunder.Runtime.Host.Services;

internal static class DevelopmentWorkerContentIdentity
{
    // Only validated development shadows qualify. V3 UI bytes also change
    // the manifest's inventory digest. Compare the complete parsed declaration
    // except that digest, retaining every view, grant, link and Worker input.
    internal static string Create(SunderPackageContentIndex validatedIndex, SunderPackageManifest? manifest = null)
    {
        var ui = manifest?.Ui;
        var files = (validatedIndex.Files ?? throw new InvalidDataException("Missing validated package content index."))
            .Where(entry => ui is null || entry.Path is not (SunderPackageFormat.ManifestPath or SunderUiInventory.InventoryPath)
                && !entry.Path!.StartsWith(SunderUiInventory.ObjectRoot, StringComparison.Ordinal))
            .Where(entry => !SunderPackageFormat.TryClassifyPayloadPath(entry.Path!, out _, out var role, out _, out _)
                || role != SunderPackageFormat.AppHostRole)
            .OrderBy(entry => entry.Path, StringComparer.Ordinal)
            .ToArray();
        if (ui is not null)
            return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Domain = "sunder-development-portable-worker-v1",
                validatedIndex.SchemaVersion,
                Manifest = manifest,
                Ui = ui with { InventorySha256 = "" },
                Files = files,
            })));
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Domain = "sunder-development-worker-continuation-v1",
            validatedIndex.SchemaVersion,
            Files = files,
        })));
    }
}
