using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;

namespace Sunder.Runtime.Host.Tests;

internal static class PortableTestPackage
{
    internal static string Standalone(string root, string id, string version, params string[] rids)
    {
        CanonicalPackageTestBuilder.WriteExplodedPackage(root, id, version, typeof(PortableTestPackage).Assembly.Location, roles: []);
        Directory.Delete(Path.Combine(root, "payload/shared/lib"), recursive: true);
        var path = Path.Combine(root, SunderPackageFormat.ManifestPath);
        var document = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        foreach (var rid in rids)
        {
            var image = Path.Combine(root, NativeWorkerProfile.PayloadPath(rid));
            Directory.CreateDirectory(Path.GetDirectoryName(image)!);
            File.WriteAllBytes(image, NativeWorkerImage.Inert(rid));
            document["targets"]!.AsArray().Add(new JsonObject
            {
                ["role"] = "runtime", ["kind"] = "native-worker", ["rid"] = rid, ["sdkVersion"] = "1.0.0",
                ["entryPoint"] = NativeWorkerProfile.EntryPoint(rid),
                ["requiredHostCapabilities"] = new JsonArray("core.v1", "native-worker.v1", "rpc.v1", "worker-protocol.v2"),
            });
        }
        File.WriteAllText(path, document.ToJsonString());
        Complete(root, ui: false);
        return root;
    }

    // Keep the normal Worker and contract fixtures. Only the declaration
    // and the independent portable layer differ from a native package.
    internal static void Complete(string root, bool ui, string? method = null, string? entry = null,
        Func<SunderUiDeclaration, SunderUiDeclaration>? configure = null)
    {
        var path = Path.Combine(root, SunderPackageFormat.ManifestPath);
        var document = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        document["manifestVersion"] = SunderPortableManifest.Version;
        if (ui)
        {
            Directory.CreateDirectory(Path.Combine(root, SunderUiInventory.ObjectRoot));
            var inventory = SunderUiInventory.Create("view.js",
                [("view.js", System.Text.Encoding.UTF8.GetBytes(entry ?? "export function mount(){return {dispose(){}}}"))],
                stageObject: (digest, content) => File.WriteAllBytes(Path.Combine(root, SunderUiInventory.ObjectRoot, digest), content.Span));
            File.WriteAllBytes(Path.Combine(root, SunderUiInventory.InventoryPath), inventory.ToCanonicalUtf8());
            var declaration = new SunderUiDeclaration(SunderUiInventory.Protocol, inventory.Sha256,
                method is null ? ["core.v1", "views.v1"] : ["core.v1", "rpc.v1", "views.v1"],
                [new(document["id"]!.GetValue<string>() + ".main", "Main", "/", "middle", true,
                    new(method is null ? [] : [method], [], [], []))], []);
            document["ui"] = JsonSerializer.SerializeToNode(configure?.Invoke(declaration) ?? declaration,
                SunderPortableManifest.Json.SunderUiDeclaration);
        }
        File.WriteAllText(path, document.ToJsonString());
        CanonicalPackageTestBuilder.WriteContentIndex(root);
    }
}
