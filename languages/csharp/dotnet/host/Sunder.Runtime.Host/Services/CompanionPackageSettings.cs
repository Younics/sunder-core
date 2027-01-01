using System.Text.Json;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;
using Sunder.Sdk.Storage;
using static Sunder.Runtime.Host.Services.CompanionBrowserServices;
using FieldKind = Sunder.Sdk.Settings.PackageSettingsFieldKind;

namespace Sunder.Runtime.Host.Services;

// The surface selects the package once. A request supplies only a field key
// and, for Set, a value. Secret fields remain behind the package's Worker.
internal sealed class CompanionPackageSettings(PackageSessionState sessions, RuntimeBrowserPresentationKey key,
    IReadOnlyList<string> settingsKeys, PackageSourceKind sourceKind = PackageSourceKind.Installed)
{
    private readonly HashSet<string> _allowed = settingsKeys.ToHashSet(StringComparer.Ordinal);

    internal static bool CanOpen(RuntimePackageSource source, SunderPackageTargetManifest browser, string viewId)
    {
        if (viewId != source.PackageId + ".settings"
            || browser.BrowserAccess?.Settings is not { Count: > 0 }
            || browser.Views?.Any(view => view is { ShowInHotbar: false } && view.ViewId == viewId) != true
            || browser.RequiredHostCapabilities?.Contains(SunderSdkCapabilities.SettingsV1, StringComparer.Ordinal) != true)
            return false;

        var app = new SunderPackageTargetKey(SunderPackageFormat.AppHostRole, PackageTargetSelection.GetCurrentRuntimeIdentifier());
        return source.AcquiredTargets?.Contains(app) == true && source.Manifest is { } manifest
            && SunderPackageTargetResolver.TryResolveTarget(manifest, app, out var target)
            && target is { Kind: SunderPackageFormat.AvaloniaTargetKind, RequiredHostCapabilities: { } capabilities }
            && capabilities.Contains(SunderSdkCapabilities.SettingsV1, StringComparer.Ordinal)
            && capabilities.Contains(SunderSdkCapabilities.SettingsViewsV1, StringComparer.Ordinal);
    }

    internal async Task<JsonElement> DispatchAsync(JsonElement request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = sessions.AcquireLease();
        if (lease.Generation != key.SessionGeneration
            || sessions.GetLoadedPackage(lease, key.PackageId) is not { } package
            || package.Source.Kind != sourceKind || package.Source.ContentIdentity != key.SourceContentIdentity
            || package.Descriptor.Version != key.Version || !sessions.ExecuteIfCurrent(lease, () => true))
            throw Unavailable();
        using var linked = lease.CreateLinkedCancellation(token);
        return await ApplyAsync(package, request, linked.Token);
    }

    private async Task<JsonElement> ApplyAsync(ActiveLoadedPackage package, JsonElement request, CancellationToken token)
    {
        var operation = request.GetProperty("operation").GetString();
        var args = request.GetProperty("arguments");
        if (request.GetProperty("scope").ValueKind != JsonValueKind.Null || request.EnumerateObject().Count() != 3
            || args.EnumerateObject().Count() != (operation == "settings.set" ? 2 : 1)
            || args.GetProperty("key").GetString() is not { } name || !_allowed.Contains(name) || !PackageStorageValidation.IsValidKey(name)
            || package.CanonicalSettingsSchema?.Sections.SelectMany(section => section.Fields)
                .SingleOrDefault(field => field.Key == name) is not { Kind: FieldKind.Text or FieldKind.Boolean or FieldKind.Select })
            throw Invalid();

        // Use the same validated document as native settings. Never route
        // through the management API's combined settings and secrets store.
        var settings = package.Settings;
        switch (operation)
        {
            case "settings.get": return JsonSerializer.SerializeToElement(await settings.GetValueAsync(name, token));
            case "settings.stored": return JsonSerializer.SerializeToElement(await settings.GetStoredValueAsync(name, token));
            case "settings.set":
                if (args.GetProperty("value").GetString() is not { } value || !PackageStorageValidation.IsValidValue(value))
                    throw Invalid();
                await settings.SetValueAsync(name, value, token);
                break;
            case "settings.delete":
                await settings.DeleteValueAsync(name, token);
                break;
            default: throw Invalid();
        }
        return JsonSerializer.SerializeToElement(true);
    }
}
