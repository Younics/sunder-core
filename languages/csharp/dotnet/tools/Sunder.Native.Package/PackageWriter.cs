using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Native.Package;

internal static class PackageWriter
{
    internal static void Stage(NativeProject project, Images binaries, string stage, CancellationToken token)
    {
        var package = project.Package;
        void Write(string name, ReadOnlyMemory<byte> data)
        {
            token.ThrowIfCancellationRequested();
            var path = ArchiveRelativePath.Parse(name, MaxArchivePathLength, MaxArchivePathDepth).ToPlatformPath(stage);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            stream.Write(data.Span);
        }

        Write(NativeWorkerProfile.PayloadPath(Tool.Rid), binaries.Worker);
        foreach (var file in SunderArchiveFileSystem.EnumerateFiles(project.File("assets"), MaxContentIndexEntries, token))
            Write(SharedPayloadRoot + "assets/" + file.Path, Builder.Read(file.FullPath, 32 << 20));
        foreach (var service in project.Services)
            Write(SharedPayloadRoot + DescriptorPath(service), service.Descriptor.GetCanonicalUtf8());
        var projection = new SunderRpcModelProjectionDocument(1, package.Id, package.Version, []);
        Write(RpcModelProjectionPath, projection.ToCanonicalUtf8());

        SunderUiInventory? inventory = null;
        if (binaries.View is not null)
        {
            inventory = SunderUiInventory.Create("view.mjs",
                [("view.mjs", Tool.Resource("browser/view.mjs")), ("view.css", Tool.Resource("browser/view.css")),
                    ("bindings.json", project.ViewMetadata()), ("panel.wasm", binaries.View)], token,
                (digest, bytes) => Write(SunderUiInventory.ObjectRoot + digest, bytes));
            Write(SunderUiInventory.InventoryPath, inventory.ToCanonicalUtf8());
        }
        Write(ManifestPath, Manifest(project, inventory));
        PackageContentIndexer.Write(stage, inventory);
    }

    private static string DescriptorPath(Service service) => $"contracts/{service.Name}.rpc.json";

    private static byte[] Manifest(NativeProject project, SunderUiInventory? inventory)
    {
        var package = project.Package;
        var view = package.Id + ".main";
        var empty = Array.Empty<string>();
        return Json.Bytes(new
        {
            archiveFormatVersion = CurrentArchiveFormatVersion, manifestVersion = SunderPortableManifest.Version,
            package.Id, package.Name, package.Summary, package.Version,
            dependsOn = empty, providerImports = empty, packageApiImports = empty, packageArtifactImports = empty,
            platformImports = empty,
            contractBundles = project.Services.Select(s => new
            {
                s.Descriptor.ContractId, s.Descriptor.Version, exposure = PackageContractExposure, source = "owned",
                authorityId = package.Id, authorityKind = "package", descriptorPath = DescriptorPath(s),
                descriptorSha256 = s.Descriptor.Sha256, s.Descriptor.AbiSha256,
            }),
            provides = project.Services.Select(s => new
            {
                providerId = s.Provider, s.Descriptor.ContractId, contractVersion = s.Descriptor.Version,
                descriptorSha256 = s.Descriptor.Sha256, s.Descriptor.AbiSha256, role = RuntimeHostRole,
                audience = OwnerProviderAudience,
            }),
            usesContracts = project.Bindings.Select(b => b.Service).Distinct().Select(s => new
            {
                role = SunderUiDeclaration.Role, s.Descriptor.ContractId, contractVersion = s.Descriptor.Version,
                s.Descriptor.AbiSha256, actions = new[] { DiscoverContractAction, InvokeContractAction }, required = true,
            }),
            targets = new[] { new
            {
                role = RuntimeHostRole, kind = NativeWorkerTargetKind, rid = Tool.Rid,
                entryPoint = NativeWorkerProfile.EntryPoint(Tool.Rid), sdkVersion = Tool.Sdk(package.Worker),
                requiredHostCapabilities = new[] { "core.v1", NativeWorkerV1Capability, RpcV1Capability, WorkerProtocolV2Capability },
            } },
            ui = inventory is null ? null : new
            {
                protocol = SunderUiInventory.Protocol, inventorySha256 = inventory.Sha256,
                requiredHostCapabilities = new[] { "core.v1", RpcV1Capability, "views.v1" }, links = empty,
                views = new[] { new
                {
                    viewId = view, route = "/" + view, displayName = package.Name, icon = "assets/icon.png",
                    defaultPlacement = "middle", showInHotbar = true, access = new
                    {
                        rpcMethods = project.Bindings.Select(b => b.Service.Permission(b.Method)),
                        resources = empty, settings = empty, stackProviders = empty,
                    },
                } },
            },
        });
    }
}
