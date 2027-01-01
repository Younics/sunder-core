using System.Collections.Immutable;
using Sunder.Sdk.Compatibility;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Storage;
using static Sunder.Package.Format.PackageBrowserAccessValidator;

namespace Sunder.Package.Format;

// Each view has its own allowlists. A contract use in the package never grants
// a method, a content operation or a setting to all of its views.
internal sealed record SunderUiDeclaration(
    string Protocol, string InventorySha256, ImmutableArray<string> RequiredHostCapabilities,
    ImmutableArray<SunderUiView> Views, ImmutableArray<SunderUiLink> Links)
{
    internal const string Role = "ui";

    internal void Validate(SunderPackageManifest manifest, ICollection<string> errors)
    {
        if (Protocol != SunderUiInventory.Protocol || !PackageContentSignatureValidator.IsLowercaseSha256(InventorySha256))
            throw new InvalidDataException("Invalid portable UI protocol or inventory digest.");
        if (Views.Length is 0 or > SunderPackageFormat.MaxWebViewsPerTarget || Links.Length > 64)
            throw new InvalidDataException("A portable UI must declare 1–32 views and at most 64 links.");
        if (!ValidList(RequiredHostCapabilities, SunderPackageFormat.MaxHostCapabilities, SupportedCapability)
            || !Requires(SunderSdkCapabilities.CoreV1) || !Requires(SunderSdkCapabilities.ViewsV1))
            throw new InvalidDataException("Invalid portable UI requiredHostCapabilities.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = (manifest.Provides ?? []).Take(SunderPackageFormat.MaxProviders)
            .Where(p => p is { Role: SunderPackageFormat.RuntimeHostRole, ContractId: "sunder.stack.contributor" })
            .Select(p => p!.ProviderId).ToHashSet(StringComparer.Ordinal);
        foreach (var view in Views)
        {
            if (view is null) throw new InvalidDataException("Missing portable UI view.");
            PackageWebViewValidator.ValidateView(manifest.Id, Role, new()
            {
                ViewId = view.ViewId, DisplayName = view.DisplayName, Route = view.Route,
                Icon = view.Icon, DefaultPlacement = view.DefaultPlacement, ShowInHotbar = view.ShowInHotbar,
            }, ids, routes, errors, "Package");
            var access = view.Access;
            if (!ValidList(access.RpcMethods, MaximumMethods, ValidMethod)
                || !ValidList(access.Settings, MaximumSettings, PackageStorageValidation.IsValidKey)
                || !ValidList(access.StackProviders, SunderPackageFormat.MaxProviders, id => stack.Contains(id))
                || !ValidList(access.Resources, 2, value => value is "rpc.content.read" or "rpc.content.write"))
                throw new InvalidDataException($"Invalid portable UI access list for '{view.ViewId}'.");
            if (access.RpcMethods.Length > 0 && !Requires(SunderSdkCapabilities.RpcV1)
                || access.Resources.Length > 0 && access.RpcMethods.IsEmpty)
                errors.Add($"UI view '{view.ViewId}' needs rpc.v1 and selected methods for RPC access.");
            if (access.Settings.Length > 0 && (!Requires(SunderSdkCapabilities.SettingsV1)
                || view.ViewId != manifest.Id + ".settings" || view.ShowInHotbar))
                errors.Add("Only the package's hidden settings view may request settings with settings.v1.");
        }
        var targets = new HashSet<(string FromPackage, string FromView, string ToView)>();
        foreach (var link in Links)
        {
            if (link is null || !Endpoint(link.FromPackage, link.FromView) || !Endpoint(link.ToPackage, link.ToView)
                || link.FromPackage != manifest.Id && link.ToPackage != manifest.Id
                || link.FromView == link.ToView || !targets.Add((link.FromPackage, link.FromView, link.ToView))
                || !ValidList(link.Parameters, 16, Parameter)
                || link.Parameters.Distinct(StringComparer.OrdinalIgnoreCase).Count() != link.Parameters.Length)
                throw new InvalidDataException("Invalid or ambiguous portable UI view link.");
        }

        bool Endpoint(string package, string id) => PackageId.TryParse(package, out _) && PackageId.TryParse(id, out _)
            && id.StartsWith(package + ".", StringComparison.Ordinal) && id != package + ".settings"
            && (package == manifest.Id
                ? Views.Any(view => view.ViewId == id && view.ShowInHotbar)
                : !ids.Contains(id));
        static bool Parameter(string name) => name.Length is > 0 and <= 64 && char.IsAsciiLetter(name[0])
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    internal void ValidateContracts(SunderPackageManifest manifest,
        IReadOnlyDictionary<string, SunderRpcContractDescriptor> descriptors,
        IReadOnlyDictionary<string, SunderRpcConsumerRequirements> selectors, ICollection<string> errors)
    {
        if (SunderPackageApiImportManifest.ScopedRoles(manifest).Contains(Role)
            && !Requires(SunderSdkCapabilities.PackageApiSelectionV1))
            errors.Add("Scoped UI imports require package-api.selection.v1.");
        if (selectors.Count != 0 && !Requires(SunderSdkCapabilities.RpcConsumerRequirementsV1))
            errors.Add("UI consumer requirements require rpc.consumer-requirements.v1.");
        foreach (var view in Views)
            ValidateMethods(manifest, view.Access.RpcMethods, Role, descriptors, selectors, errors);
    }

    private bool Requires(string capability) => RequiredHostCapabilities.Contains(capability, StringComparer.Ordinal);

    private static bool SupportedCapability(string value) => value is
        SunderSdkCapabilities.CoreV1 or SunderSdkCapabilities.ViewsV1 or SunderSdkCapabilities.SettingsV1
        or SunderSdkCapabilities.RpcV1 or SunderSdkCapabilities.RpcConsumerRequirementsV1
        or SunderSdkCapabilities.RpcCallOwnershipV1 or SunderSdkCapabilities.RpcExtendedDeadlineV1
        or SunderSdkCapabilities.PackageApiSelectionV1;
}

internal sealed record SunderUiView(string ViewId, string DisplayName, string Route, string DefaultPlacement,
    bool ShowInHotbar, SunderUiAccess Access, string? Icon = null);

internal sealed record SunderUiAccess(ImmutableArray<string> RpcMethods, ImmutableArray<string> Settings,
    ImmutableArray<string> StackProviders, ImmutableArray<string> Resources);

internal sealed record SunderUiLink(string FromPackage, string FromView, string ToPackage, string ToView,
    ImmutableArray<string> Parameters);
