using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Build.Framework;
using Sunder.Package.Format;
using Sunder.Sdk.Compatibility;
using Sunder.Sdk.Rpc;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Package.Build.Tasks;

// The final aggregate owns a single UI, independent of the Worker RID count.
// Pack recomputes the declaration from the project and checks Worker contracts
// against their ordinary authoring evidence before publishing the archive.
internal static class PortablePackageWriter
{
    // The output manager also owns sibling journals, backups and stage
    // directories. Reject overlap before Build, Pack or Clean can recover them.
    internal static void RequireSeparateInputs(string project, string uiRoot, string assetsDirectory, params string[] outputRoots)
    {
        var assets = assetsDirectory.Length == 0 ? "Assets" : assetsDirectory;
        var outputs = outputRoots.Select(path => GeneratedOutputPathSafety.NormalizeTrustedSystemAliases(Path.GetFullPath(path, project))).ToArray();
        foreach (var output in outputs) GeneratedOutputPathSafety.EnsureSafeAncestors(output, true, "portable output");
        foreach (var path in uiRoot.Length == 0 ? [assets] : new[] { assets, uiRoot })
        {
            var input = GeneratedOutputPathSafety.NormalizeTrustedSystemAliases(Path.GetFullPath(path, project));
            GeneratedOutputPathSafety.EnsureSafeAncestors(input, true, "portable input");
            if (outputs.Any(output => Contains(input, output) || Contains(output, input)))
                throw new InvalidDataException("Portable UI and asset inputs must be separate from generated package outputs.");
        }
    }

    // Keep selections and native handoffs outside the archive's transaction
    // files, including orphan stages and backups cleaned up before writing.
    internal static void RequireSeparateWorkers(string archive, string selection, string[] leaves)
    {
        if (leaves.Any(leaf => Contains(Path.GetDirectoryName(leaf)!, archive))
            || leaves.Append(selection).Any(path => Contains(archive, path) || path.StartsWith(archive + ".", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The package archive must be separate from the selected Worker inputs.");
    }

    // Treat names as case-insensitive even on a case-sensitive build machine:
    // the same project can be cleaned on a case-insensitive volume.
    private static bool Contains(string root, string path) =>
        string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal sealed record Ui(string Root, string Entry, ImmutableArray<SunderUiView> Views,
        ImmutableArray<SunderUiLink> Links, ImmutableArray<string> Capabilities)
    {
        internal static Ui? FromProject(string project, string root, string entry, ITaskItem[] views, ITaskItem[] links,
            ITaskItem[] capabilities)
        {
            if (root.Length == 0 && entry.Length == 0 && views.Length == 0 && links.Length == 0 && capabilities.Length == 0) return null;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(entry) ||
                views.Length is 0 or > MaxWebViewsPerTarget || links.Length > 64)
                throw new InvalidDataException("Provide SunderUiRoot, SunderUiEntry, 1–32 SunderUiView items and at most 64 SunderUiLink items.");
            root = GeneratedOutputPathSafety.NormalizeTrustedSystemAliases(Path.GetFullPath(root, project));
            var declared = views.Select(View).ToImmutableArray();
            var required = new SortedSet<string>(StringComparer.Ordinal) { SunderSdkCapabilities.CoreV1, SunderSdkCapabilities.ViewsV1 };
            if (declared.Any(view => !view.Access.Settings.IsEmpty)) required.Add(SunderSdkCapabilities.SettingsV1);
            if (declared.Any(view => !view.Access.RpcMethods.IsEmpty)) required.Add(SunderSdkCapabilities.RpcV1);
            foreach (var item in capabilities)
                if (!required.Contains(SunderSdkCapabilities.RpcV1)
                    || item.ItemSpec is not (SunderSdkCapabilities.RpcCallOwnershipV1 or SunderSdkCapabilities.RpcExtendedDeadlineV1)
                    || !required.Add(item.ItemSpec))
                    throw new InvalidDataException($"Unsupported, inapplicable or duplicate SunderUiCapability '{item.ItemSpec}'.");
            return new(root, entry, declared, [.. links.Select(link =>
                new SunderUiLink(link.GetMetadata("FromPackage"), link.ItemSpec,
                    link.GetMetadata("ToPackage"), link.GetMetadata("ToView"), List(link, "Parameters")))], [.. required]);
        }

        internal SunderUiDeclaration Declare(SunderUiInventory inventory) =>
            new(SunderUiInventory.Protocol, inventory.Sha256, Capabilities, Views, Links);

        internal SunderUiInventory Inspect(CancellationToken token) =>
            SunderUiInventory.Create(Entry, ReadFiles(Root, token), token);

        internal void Verify(SunderUiInventory? expected, CancellationToken token)
        {
            if (expected is null || expected.Sha256 != Inspect(token).Sha256)
                throw new InvalidDataException("The portable UI input files or entry changed. Rebuild before packing.");
        }

        private static SunderUiView View(ITaskItem item)
        {
            if (!bool.TryParse(item.GetMetadata("ShowInHotbar"), out var hotbar))
                throw new InvalidDataException($"Specify ShowInHotbar as true or false on '{item.ItemSpec}'.");
            return new(item.ItemSpec, item.GetMetadata("DisplayName"), item.GetMetadata("Route"),
                item.GetMetadata("DefaultPlacement"), hotbar, new(List(item, "RpcMethods"), List(item, "Settings"),
                    List(item, "StackProviders"), List(item, "Resources")),
                item.GetMetadata("Icon") is { Length: > 0 } icon ? icon : null);
        }

        private static ImmutableArray<string> List(ITaskItem item, string name)
        {
            var text = item.GetMetadata(name);
            return text.Length == 0 ? [] : [.. text.Split(';', StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal)];
        }
    }

    // An RID may qualify the same portable UI as another RID. Bind its entry,
    // inventory, views and grants, without recording machine-local paths.
    internal static string Binding(SunderUiDeclaration? declaration) => declaration is null ? "headless"
        : Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(declaration,
            SunderPortableManifest.Json.SunderUiDeclaration)));

    internal static SunderPackageManifest UiOnly(string id, string name, string summary, string version, string icon)
    {
        var package = new SunderPackageManifest
        {
            ArchiveFormatVersion = CurrentArchiveFormatVersion, ManifestVersion = SunderPortableManifest.Version, Id = id, Name = name,
            Summary = summary.Length == 0 ? null : summary, Version = version, Icon = icon.Length == 0 ? null : icon,
            Targets = [], UsesContracts = [], Provides = [],
        };
        var errors = new List<string>();
        SunderPackageManifestValidator.ValidateIdentity(package, "portable UI", errors);
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));
        return package;
    }

    // A standalone UI has no Worker leaf to contribute shared icons. Include
    // only the declared files, independently of the executable module tree.
    internal static void Icons(string project, string assetsDirectory, SunderPackageManifest package, Ui? ui,
        SunderRpcInputSnapshot inputs, string? staging = null, SunderPackageContentIndex? index = null)
    {
        var assets = Path.GetFullPath(assetsDirectory.Length == 0 ? "Assets" : assetsDirectory, project);
        const string prefix = "assets/";
        foreach (var name in (ui?.Views ?? []).Select(view => view.Icon).Append(package.Icon).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("A portable icon must use an assets/ path.");
            var source = ArchiveRelativePath.Parse(name[prefix.Length..]).ToPlatformPath(assets);
            var bytes = inputs.Read(source, (int)MaxIconBytes, "portable icon");
            var path = SharedPayloadRoot + name;
            if (staging is not null)
            {
                var destination = ArchiveRelativePath.Parse(path).ToPlatformPath(staging);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(bytes);
            }
            else if (index!.Files!.Single(row => row.Path == path).Sha256 != inputs.CapturedSha256(source))
                throw new InvalidDataException("A portable icon changed. Rebuild before packing.");
        }
    }

    internal static SunderUiInventory? Write(string staging, SunderPackageManifest package, Ui? ui,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SunderUiInventory? inventory = null;
        if (ui is not null)
        {
            var objects = Path.Combine(staging, SunderUiInventory.ObjectRoot);
            Directory.CreateDirectory(objects);
            inventory = SunderUiInventory.Create(ui.Entry, ReadFiles(ui.Root, token), token,
                (digest, content) => File.WriteAllBytes(Path.Combine(objects, digest), content.Span));
            File.WriteAllBytes(Path.Combine(staging, SunderUiInventory.InventoryPath), inventory.ToCanonicalUtf8());
        }
        var path = Path.Combine(staging, ManifestPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Manifest(staging, package, ui, inventory));
        return inventory;
    }

    internal static void VerifyManifest(string root, SunderPackageManifest source, Ui? ui, SunderPortableInspection package)
    {
        var bytes = Manifest(root, source, ui, package.Inventory);
        var expected = package.Index.Files!.Single(row => row.Path == ManifestPath);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected.Sha256)
            throw new InvalidDataException("The portable package manifest differs from the project. Rebuild before packing.");
    }

    private static byte[] Manifest(string root, SunderPackageManifest package, Ui? ui, SunderUiInventory? inventory)
    {
        if (package.Targets is null || package.Targets.Any(t => t?.Role != RuntimeHostRole))
            throw new InvalidDataException("A portable build accepts Worker targets only. Supply the UI separately.");
        if (package.Targets.Count == 0 && ui is null)
            throw new InvalidDataException("A portable package requires a UI or a Worker.");
        if ((ui is null) != (inventory is null))
            throw new InvalidDataException("Portable UI declaration and inventory disagree.");
        var types = SunderPortableManifest.Json;
        var manifest = JsonSerializer.SerializeToNode(package, types.SunderPackageManifest)!.AsObject();
        manifest["manifestVersion"] = SunderPortableManifest.Version;
        // Worker leaves encode an empty views array. V3 reserves all view
        // declarations for the UI, so omit only that empty default.
        foreach (var target in manifest["targets"]!.AsArray())
            if (target!["views"] is System.Text.Json.Nodes.JsonArray { Count: 0 })
                target.AsObject().Remove("views");
        if (ui is not null)
        {
            var declaration = ui.Declare(inventory!);
            var errors = new List<string>();
            declaration.Validate(package, errors);
            if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));
            manifest["ui"] = JsonSerializer.SerializeToNode(declaration, types.SunderUiDeclaration);
            foreach (var use in LocalUses(package, root, ui))
                manifest["usesContracts"]!.AsArray().Add(JsonSerializer.SerializeToNode(use, types.SunderPackageContractUseManifest));
        }
        return Encoding.UTF8.GetBytes(manifest.ToJsonString() + "\n");
    }

    private static IEnumerable<(string Path, ReadOnlyMemory<byte> Bytes)> ReadFiles(string root, CancellationToken token)
    {
        GeneratedOutputPathSafety.EnsureRegularDirectory(root, "portable UI root");
        var files = SunderArchiveFileSystem.EnumerateFiles(root, MaxBrowserFiles, token);
        var remaining = MaxBrowserPayloadBytes;
        foreach (var (path, file) in files)
        {
            token.ThrowIfCancellationRequested();
            var content = SunderRpcDescriptorFileReader.ReadStableBytes(file,
                checked((int)Math.Min(remaining, MaxBrowserFileBytes)), "portable UI file");
            remaining -= content.Length;
            yield return (path.ToString(), content);
        }
    }

    // A view selects exact methods. Only this package's own Runtime provider
    // can supply an implicit use; imported services require a locked UI use.
    private static IEnumerable<SunderPackageContractUseManifest> LocalUses(
        SunderPackageManifest package, string staging, Ui ui)
    {
        var methods = ui.Views.SelectMany(v => v.Access.RpcMethods).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Select(name => name.Split(':'));
        foreach (var group in methods.GroupBy(parts => parts[0], StringComparer.Ordinal))
        {
            var bundle = (package.ContractBundles ?? []).SingleOrDefault(b => b?.ContractId == group.Key);
            if (bundle is not { Source: "owned", DescriptorPath: { } path } ||
                !(package.Provides ?? []).Any(p => p is { Role: RuntimeHostRole } && p.ContractId == group.Key))
                throw new InvalidDataException($"UI service '{group.Key}' requires an owned Worker provider.");
            var descriptor = SunderRpcDescriptorFileReader.Read(
                ArchiveRelativePath.Parse(SharedPayloadRoot + path).ToPlatformPath(staging), "portable UI service").Descriptor;
            if (descriptor.Sha256 != bundle.DescriptorSha256)
                throw new InvalidDataException($"The portable UI descriptor for '{group.Key}' changed.");
            var actions = new SortedSet<string>(StringComparer.Ordinal) { DiscoverContractAction };
            foreach (var parts in group)
            {
                var method = descriptor.FindService(parts[1])?.FindMethod(parts[2])
                    ?? throw new InvalidDataException($"Unknown UI service method '{string.Join(':', parts)}'.");
                actions.Add(method.Kind == SunderRpcMethodKind.Unary ? InvokeContractAction : SubscribeContractAction);
            }
            yield return new()
            {
                Role = SunderUiDeclaration.Role, ContractId = descriptor.ContractId, ContractVersion = descriptor.Version,
                Required = true, AbiSha256 = descriptor.AbiSha256, Actions = [.. actions],
            };
        }
    }
}
