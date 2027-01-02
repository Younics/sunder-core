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
        if (!ValidCapabilities(RequiredHostCapabilities))
            throw new InvalidDataException("Invalid portable UI requiredHostCapabilities.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commonMethods = new HashSet<string>(StringComparer.Ordinal);
        var desktopMethods = new HashSet<string>(StringComparer.Ordinal);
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
            commonMethods.UnionWith(access.RpcMethods);
            if (access.Desktop is { } desktop)
            {
                if (desktop.RpcMethods.IsEmpty && desktop.Settings.IsEmpty && desktop.CallbackHandlers is null
                    || !ValidList(desktop.RpcMethods, MaximumMethods - access.RpcMethods.Length, ValidMethod)
                    || !ValidList(desktop.Settings, MaximumSettings - access.Settings.Length, PackageStorageValidation.IsValidKey)
                    || desktop.Settings.Intersect(access.Settings, StringComparer.Ordinal).Any())
                    throw new InvalidDataException($"Invalid local Desktop access list for '{view.ViewId}'.");
                desktopMethods.UnionWith(desktop.RpcMethods);
                if (desktop.CallbackHandlers is { } handlers)
                {
                    if (handlers.IsEmpty || !ValidList(handlers, 16, ValidHandler)
                        || handlers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != handlers.Length)
                        throw new InvalidDataException("Invalid Desktop callback handler list.");
                    if (!Requires(SunderSdkCapabilities.CallbacksV1) || view.ShowInHotbar || view.ViewId != manifest.Id + ".settings"
                        || manifest.Targets is not { Count: > 0 } workers
                        || workers.Any(t => t?.RequiredHostCapabilities?.Contains(SunderSdkCapabilities.CallbacksV1, StringComparer.Ordinal) != true))
                        errors.Add("Desktop callbacks require the hidden settings view and callbacks.v1 on the UI and every Worker.");
                }
            }
            if (access.HasRpc && !Requires(SunderSdkCapabilities.RpcV1)
                || access.Resources.Length > 0 && !access.HasRpc)
                errors.Add($"UI view '{view.ViewId}' needs rpc.v1 and selected methods for RPC access.");
            if (access.HasSettings && (!Requires(SunderSdkCapabilities.SettingsV1)
                || view.ViewId != manifest.Id + ".settings" || view.ShowInHotbar))
                errors.Add("Only the package's hidden settings view may request settings with settings.v1.");
        }
        // A paired client may select any public view in this package.
        if (desktopMethods.Overlaps(commonMethods))
            throw new InvalidDataException("A local Desktop method cannot also be available to paired views.");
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
        static bool ValidHandler(string name) => name.Length is > 0 and <= 128
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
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
            ValidateMethods(manifest, view.Access.ForConnection(desktop: true).RpcMethods, Role, descriptors, selectors, errors);
    }

    private bool Requires(string capability) => RequiredHostCapabilities.Contains(capability, StringComparer.Ordinal);

    internal static ImmutableArray<string> SupportedCapabilities { get; } =
    [
        SunderSdkCapabilities.CoreV1, SunderSdkCapabilities.ViewsV1, SunderSdkCapabilities.SettingsV1,
        SunderSdkCapabilities.RpcV1, SunderSdkCapabilities.RpcConsumerRequirementsV1,
        SunderSdkCapabilities.RpcCallOwnershipV1, SunderSdkCapabilities.RpcExtendedDeadlineV1,
        SunderSdkCapabilities.PackageApiSelectionV1, SunderSdkCapabilities.CallbacksV1,
    ];

    internal static bool ValidCapabilities(IReadOnlyList<string> values)
        => ValidList(values, SunderPackageFormat.MaxHostCapabilities, SupportedCapabilities.Contains)
            && values.Contains(SunderSdkCapabilities.CoreV1, StringComparer.Ordinal)
            && values.Contains(SunderSdkCapabilities.ViewsV1, StringComparer.Ordinal);
}

internal sealed record SunderUiView(string ViewId, string DisplayName, string Route, string DefaultPlacement,
    bool ShowInHotbar, SunderUiAccess Access, string? Icon = null);

internal sealed record SunderUiAccess(ImmutableArray<string> RpcMethods, ImmutableArray<string> Settings,
    ImmutableArray<string> StackProviders, ImmutableArray<string> Resources, SunderUiDesktopAccess? Desktop = null)
{
    internal bool HasRpc => !RpcMethods.IsEmpty || Desktop is { RpcMethods.IsEmpty: false };
    internal bool HasSettings => !Settings.IsEmpty || Desktop is { Settings.IsEmpty: false };

    // Resolve once when opening a service surface. No request from a document
    // can subsequently change the selection or the connection's authority.
    internal SunderUiAccess ForConnection(bool desktop)
        => Desktop is null ? this : desktop
            ? new(RpcMethods.AddRange(Desktop.RpcMethods), Settings.AddRange(Desktop.Settings), StackProviders, Resources)
            : this with { Desktop = null };
}

internal sealed record SunderUiDesktopAccess(ImmutableArray<string> RpcMethods, ImmutableArray<string> Settings,
    ImmutableArray<string>? CallbackHandlers = null);

internal sealed record SunderUiLink(string FromPackage, string FromView, string ToPackage, string ToView,
    ImmutableArray<string> Parameters);
