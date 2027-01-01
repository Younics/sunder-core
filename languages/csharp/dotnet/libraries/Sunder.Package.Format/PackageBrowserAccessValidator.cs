using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Storage;

namespace Sunder.Package.Format;

internal static class PackageBrowserAccessValidator
{
    internal const int MaximumMethods = 512;
    internal const int MaximumSettings = 256;

    internal static void ValidateTarget(SunderPackageTargetManifest target, IReadOnlySet<string> capabilities,
        ICollection<string> errors)
    {
        if (target.BrowserAccess is not { } access) return;
        if (target.Kind != SunderPackageFormat.BrowserTargetKind || target.Rid != SunderPackageFormat.BrowserRid)
        {
            errors.Add("Only a Browser target can declare browserAccess.");
            return;
        }
        if (!ValidList(access.RpcMethods, MaximumMethods, ValidMethod))
            errors.Add("Browser rpcMethods must be an ordered list of up to 512 distinct contract:service:method identifiers.");
        else if (access.RpcMethods.Count > 0 && !capabilities.Contains(SunderPackageFormat.RpcV1Capability))
            errors.Add("Browser rpcMethods require rpc.v1.");
        if (!ValidList(access.Settings, MaximumSettings, PackageStorageValidation.IsValidKey))
            errors.Add("Browser settings must be an ordered list of up to 256 distinct settings keys.");
        else if (access.Settings.Count > 0 && !capabilities.Contains("settings.v1"))
            errors.Add("Browser settings require settings.v1.");
        if (access.StackProviders is { } providers &&
            !ValidList(providers, SunderPackageFormat.MaxProviders, id => PackageId.TryParse(id, out _)))
            errors.Add("Browser stackProviders must be an ordered list of distinct provider IDs within the package limit.");
    }

    internal static bool ValidList(IReadOnlyList<string>? entries, int maximum, Func<string, bool> valid)
    {
        if (entries is null || entries.Count > maximum) return false;
        string? previous = null;
        foreach (var entry in entries)
        {
            if (entry is null || string.CompareOrdinal(previous, entry) >= 0 || !valid(entry)) return false;
            previous = entry;
        }
        return true;
    }

    internal static bool ValidMethod(string name)
    {
        static bool Member(string id) => id.Length is > 0 and <= 128
            && char.IsAsciiLetterOrDigit(id[0]) && char.IsAsciiLetterOrDigit(id[^1])
            && id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_');
        return name.Length <= 386 && name.Split(':') is [var contract, var service, var method]
            && PackageId.TryParse(contract, out _) && Member(service) && Member(method);
    }

    internal static void ValidateContracts(SunderPackageManifest manifest,
        IReadOnlyDictionary<string, SunderRpcContractDescriptor>? descriptors,
        IReadOnlyDictionary<string, SunderRpcConsumerRequirements> selectors, ICollection<string> errors)
    {
        if (manifest.ManifestVersion != SunderPackageFormat.BrowserManifestVersion) return;
        var target = (manifest.Targets ?? []).Take(SunderPackageFormat.TargetLimit(manifest))
            .FirstOrDefault(target => target?.Rid == SunderPackageFormat.BrowserRid);
        if (target?.BrowserAccess is not { } access) return;
        if (access.Settings is { Count: > 0 } && target.Views?.Take(32).Any(view =>
                view is { ShowInHotbar: false } && view.ViewId == manifest.Id + ".settings") != true)
            errors.Add("Browser settings require the package's own settings view.");
        if (access.StackProviders is { Count: > 0 and <= SunderPackageFormat.MaxProviders } selectedProviders)
        {
            var stack = (manifest.Provides ?? []).Take(SunderPackageFormat.MaxProviders)
                .Where(p => p is { Role: SunderPackageFormat.RuntimeHostRole, ContractId: "sunder.stack.contributor" })
                .Select(p => p!.ProviderId).ToHashSet(StringComparer.Ordinal);
            if (selectedProviders.Any(id => !stack.Contains(id)))
                errors.Add("Each Browser stackProviders entry must identify a Runtime Stack provider in this package.");
        }
        ValidateMethods(manifest, access.RpcMethods, SunderPackageFormat.AppHostRole, descriptors, selectors, errors);
    }

    internal static void ValidateMethods(SunderPackageManifest manifest, IReadOnlyList<string>? methods, string role,
        IReadOnlyDictionary<string, SunderRpcContractDescriptor>? descriptors,
        IReadOnlyDictionary<string, SunderRpcConsumerRequirements> selectors, ICollection<string> errors)
    {
        if (methods is not { Count: > 0 and <= MaximumMethods }) return;
        var caller = role == SunderPackageFormat.AppHostRole ? "App" : "UI";
        var uses = (manifest.UsesContracts ?? []).Take(SunderPackageFormat.MaxContractUses)
            .OfType<SunderPackageContractUseManifest>().Where(use => use.Role == role).ToArray();
        foreach (var name in methods)
        {
            if (name is null || !ValidMethod(name)) continue; // Reported during target validation.
            var parts = name.Split(':');
            var use = uses.FirstOrDefault(use => use.ContractId == parts[0]);
            if (use?.Actions is not { Count: <= 3 } actions || !actions.Any(action => action is "invoke" or "subscribe"))
            {
                errors.Add($"Browser method '{name}' requires a matching {caller} contract use.");
                continue;
            }
            // A role projection may lack the shared descriptors. Check the exact
            // method, action and consumer selection wherever that layer is present.
            if (descriptors is null) continue;
            var method = descriptors.GetValueOrDefault(parts[0])?.FindService(parts[1])?.FindMethod(parts[2]);
            if (method is null || !actions.Contains(method.Kind == SunderRpcMethodKind.Unary ? "invoke" : "subscribe")
                || selectors.TryGetValue(parts[0], out var selected) && !selected.Methods.Contains(new(parts[1], parts[2])))
                errors.Add($"Browser method '{name}' is outside the {caller}'s selected RPC methods.");
        }
    }
}
