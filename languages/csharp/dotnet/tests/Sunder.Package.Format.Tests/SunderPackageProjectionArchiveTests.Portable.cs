using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Sdk.Rpc;
using Xunit;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Package.Format.Tests;

public sealed partial class SunderPackageProjectionArchiveTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PortableDistributionPreservesReleaseBytesAndOnlyHandsOffVerifiedLayerFiles(bool ui, bool worker)
    {
        var root = CreateTempDirectory();
        try
        {
            var files = PortablePackage(ui, worker);
            files[ContentIndexPath] = [.. files[ContentIndexPath], 10];
            using var zip = PortableZip(files);
            var archive = Path.Combine(root, "full.sunderpkg");
            await File.WriteAllBytesAsync(archive, zip.ToArray());
            var extracted = Path.Combine(root, "release");
            var release = await SunderPackageArchiveInspector.ExtractAndInspectReleaseAsync(archive, extracted, default);
            Assert.True(release.Success, string.Join(" | ", release.Errors));
            var fixture = new PackageFixture(root, archive, extracted, Hash(zip.ToArray()), release);
            await Check(SunderPackageProjectionKey.Shared, "shared");
            if (worker) await Check(SunderPackageProjectionKey.Runtime("linux-x64"), "linux");

            async Task Check(SunderPackageProjectionKey key, string name)
            {
                var layer = await WriteProjectionAsync(fixture, key, name);
                var inspected = await InspectAsync(root, layer, name);
                AssertSuccess(inspected);
                Assert.Equal(2, inspected.Descriptor!.ProjectionFormatVersion);
                Assert.Equal(release.SourceContentIdentity, inspected.SourceContentIdentity);
                var output = inspected.ExtractedProjection!;
                Assert.Equal(key, output.Key);
                var expected = files.Keys.Where(path => key.Rid is null
                    ? path.StartsWith("payload/shared/", StringComparison.Ordinal) || path.StartsWith("ui/", StringComparison.Ordinal)
                    : path.StartsWith("payload/runtime/shared/", StringComparison.Ordinal)
                        || path.StartsWith("payload/runtime/linux-x64/", StringComparison.Ordinal)).ToHashSet();
                Assert.Equal(expected, output.PayloadPaths.Select(p => p.ToString()).ToHashSet());
                foreach (var member in expected.Append(ManifestPath).Append(ContentIndexPath))
                    Assert.Equal(files[member], await File.ReadAllBytesAsync(ToFilePath(output.RootPath, member)));

                var extra = key.Rid is null ? "payload/runtime/win-x64/start.cjs" : RpcModelProjectionPath;
                WriteFile(output.RootPath, extra, files.GetValueOrDefault(extra) ?? [1]);
                Assert.False((await SunderPackageProjectionArchiveInspector.ValidateExtractedProjectionAsync(output.RootPath)).Success);
                File.Delete(ToFilePath(output.RootPath, extra));
                File.Delete(ToFilePath(output.RootPath, expected.First()));
                Assert.False((await SunderPackageProjectionArchiveInspector.ValidateExtractedProjectionAsync(output.RootPath)).Success);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PortablePackageSeparatesUiFromExactPlatformWorkers(bool ui, bool worker)
    {
        var files = PortablePackage(ui, worker);
        using var archive = PortableZip(files);
        var result = await SunderPortableArchive.InspectAsync(archive);
        Assert.Equal("test.projection", result.Id);
        Assert.Equal("1.2.3", result.Version);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData([
            .. SHA256.HashData(files[ManifestPath]), .. SHA256.HashData(files[ContentIndexPath]),
        ])), result.ContentIdentity);
        Assert.Equal(worker ? ["linux-x64", "win-x64"] : Array.Empty<string>(), result.WorkerRids);
        if (ui)
        {
            Assert.Equal(result.Ui!.InventorySha256, result.Inventory!.Sha256);
            Assert.Equal("entry.mjs", result.Inventory.Entry);
            Assert.Equal("example.contract:service:call", Assert.Single(result.Ui.Views[0].Access.RpcMethods));
            Assert.Empty(result.Ui.Views[1].Access.RpcMethods);
            Assert.Equal("theme", Assert.Single(result.Ui.Views[1].Access.Settings));
            Assert.Equal("example.project", Assert.Single(result.Ui.Links).ToPackage);
            Assert.Throws<NotSupportedException>(() => ((IList<string>)result.Ui.Views[0].Access.RpcMethods).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<string>)result.Ui.Links[0].Parameters).Add("other"));
            Assert.Throws<NotSupportedException>(() => ((IList<SunderUiView>)result.Ui.Views).Clear());
        }
        else
        {
            Assert.Null(result.Ui);
            Assert.Null(result.Inventory);
        }
    }

    [Fact]
    public async Task LocalInspectionAndApiExportBindTheWholePortableRelease()
    {
        var root = Directory.CreateTempSubdirectory("portable-inspection-");
        try
        {
            var files = PortablePackage();
            var path = Path.Combine(root.FullName, "candidate.sunderpkg");
            using var full = PortableZip(files);
            File.WriteAllBytes(path, full.ToArray());
            var inspection = await SunderPackageArchiveInspector.InspectArchiveAsync(path);
            Assert.True(inspection.Success, string.Join(" | ", inspection.Errors));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(full.ToArray())), inspection.ArchiveSha256);
            Assert.Equal(2, inspection.Manifest!.Targets!.Count);
            Assert.NotNull(inspection.Manifest.Ui);
            var development = Path.Combine(root.FullName, "sunder-dev");
            ZipFile.ExtractToDirectory(path, development);
            var local = await SunderPackageArchiveInspector.InspectDevelopmentAsync(development);
            Assert.True(local.Success, string.Join(" | ", local.Errors));
            Assert.Equal(inspection.SourceContentIdentity, local.SourceContentIdentity);
            Assert.Null(local.ArchiveSha256);
            Assert.False((await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(development)).Success);
            var output = Path.Combine(root.FullName, "api");
            var result = await SunderPackagePublicApiInspection.ExportArchiveAsync(path, output);
            Assert.True(result.Success, string.Join(" | ", result.Errors));
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, SunderPackagePublicApiInspection.ReceiptFileName)));
            Assert.Equal(inspection.SourceContentIdentity, receipt.RootElement.GetProperty("inventory").GetProperty("packageContentIdentity").GetString());
            Assert.Equal(inspection.ArchiveSha256, receipt.RootElement.GetProperty("archiveSha256").GetString());

            foreach (var missing in new[] { "payload/runtime/linux-x64/start.cjs", SunderUiInventory.InventoryPath })
            {
                using var partial = PortableZip(files.Where(entry => entry.Key != missing));
                File.WriteAllBytes(path, partial.ToArray());
                var invalid = await SunderPackageArchiveInspector.InspectArchiveAsync(path);
                Assert.False(invalid.Success);
                Assert.Null(invalid.SourceContentIdentity);
                Assert.Null(invalid.ArchiveSha256);
                var member = Path.Combine(development, missing);
                File.Delete(member);
                var incomplete = await SunderPackageArchiveInspector.InspectDevelopmentAsync(development);
                Assert.False(incomplete.Success);
                Assert.Null(incomplete.SourceContentIdentity);
                File.WriteAllBytes(member, files[missing]);
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "linux-x64")]
    [InlineData(false, "win-x64")]
    public async Task PortableProjectionBindsTheOriginalReleaseAndOnlyTheRequestedLayers(bool ui, string? rid)
    {
        var files = PortablePackage();
        using var full = PortableZip(files);
        var release = await SunderPortableArchive.InspectAsync(full);
        var scope = new SunderPortableProjection(release.ContentIdentity, ui, rid);
        using var projection = PortableZip(files.Where(entry => entry.Key.StartsWith("ui/", StringComparison.Ordinal)
            ? ui : !entry.Key.StartsWith(RuntimePayloadRoot, StringComparison.Ordinal) || rid is not null &&
                (entry.Key.Contains("/shared/", StringComparison.Ordinal) || entry.Key.Contains($"/{rid}/", StringComparison.Ordinal))));
        var selected = await SunderPortableArchive.InspectAsync(projection, scope);
        Assert.Equal(release.ContentIdentity, selected.ContentIdentity);
        Assert.Equal(ui, selected.Ui is not null);
        Assert.Equal(ui, selected.Inventory is not null);
        Assert.Equal(rid is null ? [] : new[] { rid }, selected.WorkerRids);

        await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(projection));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(full, scope));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SunderPortableArchive.InspectAsync(projection, scope with { WorkerRid = "osx-x64" }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SunderPortableArchive.InspectAsync(projection, scope with { ContentIdentity = release.Inventory!.Sha256 }));

        // Same UI objects, different grant and source manifest, with a matching rebuilt index.
        var changed = PortablePackage(edit: doc => doc["ui"]!["views"]![0]!["access"]!["resources"] = new JsonArray());
        using var replacement = PortableZip(changed);
        var next = await SunderPortableArchive.InspectAsync(replacement);
        Assert.Equal(release.Inventory!.Sha256, next.Inventory!.Sha256);
        Assert.NotEqual(release.ContentIdentity, next.ContentIdentity);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SunderPortableArchive.InspectAsync(projection, scope with { ContentIdentity = next.ContentIdentity }));
    }

    [Theory]
    [InlineData("unknown", "metadata")]
    [InlineData("missing-access", "metadata")]
    [InlineData("duplicate", "metadata")]
    [InlineData("null-view", "metadata")]
    [InlineData("null-target-field", "metadata")]
    [InlineData("null-icon", "metadata")]
    [InlineData("null-grant", "metadata")]
    [InlineData("missing-views", "requiredHostCapabilities")]
    [InlineData("duplicate-grant", "access list")]
    [InlineData("desktop-missing-list", "metadata")]
    [InlineData("desktop-empty", "Desktop access list")]
    [InlineData("desktop-other-view", "paired views")]
    [InlineData("desktop-settings", "hidden settings view")]
    [InlineData("desktop-shared-setting", "Desktop access list")]
    [InlineData("desktop-method", "selected RPC methods")]
    [InlineData("callback-shared", "metadata")]
    [InlineData("callback-visible", "hidden settings view")]
    [InlineData("callback-ui", "callbacks.v1")]
    [InlineData("callback-worker", "every Worker")]
    [InlineData("callback-duplicate", "callback handler list")]
    [InlineData("callback-wildcard", "callback handler list")]
    [InlineData("cross-major", "ABI")]
    [InlineData("mixed-workers", "must agree")]
    [InlineData("malformed-selector", "consumer requirements")]
    [InlineData("unbound-selector", "contract id")]
    [InlineData("foreign-alias", "view link")]
    [InlineData("settings-link", "view link")]
    [InlineData("hidden-link", "view link")]
    [InlineData("duplicate-parameter", "view link")]
    [InlineData("wrong-version", "manifestVersion")]
    [InlineData("native-app", "Worker")]
    [InlineData("wrong-abi", "ABI")]
    [InlineData("wrong-runtime", "ABI")]
    [InlineData("wrong-rid", "Worker")]
    [InlineData("wrong-framework", "ABI")]
    [InlineData("old-role", "UI contract use")]
    [InlineData("method", "selected RPC methods")]
    [InlineData("action", "matching UI contract use")]
    [InlineData("resources", "access list")]
    [InlineData("stack", "access list")]
    [InlineData("settings", "hidden settings view")]
    [InlineData("unknown-view", "view link")]
    [InlineData("ambiguous", "view link")]
    [InlineData("icon", "icon")]
    [InlineData("inventory", "index")]
    public async Task PortableManifestRejectsInvalidAuthorityAndTargetMetadata(string change, string expected)
    {
        var files = PortablePackage(edit: doc =>
        {
            var ui = doc["ui"]!;
            var view = ui["views"]![0]!;
            var access = view["access"]!;
            var target = doc["targets"]![0]!;
            var use = doc["usesContracts"]![0]!;
            switch (change)
            {
                case "unknown": ui["permissions"] = "all"; break;
                case "missing-access": view.AsObject().Remove("access"); break;
                case "duplicate": break;
                case "null-view": ui["views"]![0] = null; break;
                case "null-target-field": target["views"] = null; break;
                case "null-icon": view["icon"] = null; break;
                case "null-grant": access["settings"]!.AsArray().Add((JsonNode?)null); break;
                case "missing-views": ui["requiredHostCapabilities"]!.AsArray().RemoveAt(3); break;
                case "duplicate-grant": access["rpcMethods"]!.AsArray().Add("example.contract:service:call"); break;
                case "desktop-missing-list": access["desktop"] = new JsonObject { ["settings"] = new JsonArray("theme") }; break;
                case "desktop-empty": access["desktop"] = Desktop(); break;
                case "desktop-other-view": ui["views"]![1]!["access"]!["desktop"] = Desktop("example.contract:service:call"); break;
                case "desktop-settings": access["desktop"] = Desktop(setting: "endpoint"); break;
                case "desktop-shared-setting": ui["views"]![1]!["access"]!["desktop"] = Desktop(setting: "theme"); break;
                case "desktop-method": access["desktop"] = Desktop("example.contract:service:missing"); break;
                case "callback-shared": access["callbackHandlers"] = new JsonArray("auth"); break;
                case "callback-visible" or "callback-ui" or "callback-worker" or "callback-duplicate" or "callback-wildcard":
                    var desktop = Desktop();
                    desktop["callbackHandlers"] = change switch
                    {
                        "callback-duplicate" => new JsonArray("AUTH", "auth"),
                        "callback-wildcard" => new JsonArray("*"),
                        _ => new JsonArray("auth"),
                    };
                    ui["views"]![change == "callback-visible" ? 0 : 1]!["access"]!["desktop"] = desktop;
                    if (change != "callback-ui") ui["requiredHostCapabilities"]!.AsArray().Insert(0, "callbacks.v1");
                    foreach (var t in doc["targets"]!.AsArray())
                        if (change != "callback-worker" || t != target)
                            t!["requiredHostCapabilities"]!.AsArray().Insert(0, "callbacks.v1");
                    break;
                case "cross-major":
                    foreach (var item in doc["targets"]!.AsArray())
                        item!["executionRuntime"]!["versionRange"] = ">=24.0.0 >=25.0.0 <26.0.0";
                    break;
                case "mixed-workers": target["sdkVersion"] = "2.0.0"; break;
                case "malformed-selector": use["consumerRequirements"] = new JsonObject(); break;
                case "unbound-selector":
                    use.AsObject().Remove("contractId");
                    use["consumerRequirements"] = new JsonObject();
                    break;
                case "foreign-alias":
                    ui["links"]![0]!["toPackage"] = "test";
                    ui["links"]![0]!["toView"] = "test.projection.settings";
                    break;
                case "settings-link": ui["links"]![0]!["fromView"] = "test.projection.settings"; break;
                case "hidden-link": view["showInHotbar"] = false; break;
                case "duplicate-parameter": ui["links"]![0]!["parameters"] = new JsonArray("ItemId", "itemId"); break;
                case "wrong-version": doc["manifestVersion"] = 2; break;
                case "native-app": target["role"] = "app"; break;
                case "wrong-abi": target["executionRuntime"]!["moduleAbi"] = DotNetWorkerModuleAbi; break;
                case "wrong-runtime": target["executionRuntime"]!["versionRange"] = ">=22.0.0 <23.0.0"; break;
                case "wrong-rid": target["rid"] = "browser-wasm"; break;
                case "wrong-framework": target["targetFramework"] = "node23"; break;
                case "old-role": use["role"] = "app"; break;
                case "method": access["rpcMethods"]![0] = "example.contract:service:other"; break;
                case "action": use["actions"] = new JsonArray("discover"); break;
                case "resources": access["resources"]![0] = "host.files"; break;
                case "stack": access["stackProviders"] = new JsonArray("other.provider"); break;
                case "settings": access["settings"] = new JsonArray("secret"); break;
                case "unknown-view": ui["links"]![0]!["fromView"] = "test.projection.unknown"; break;
                case "ambiguous": ui["links"]!.AsArray().Add(ui["links"]![0]!.DeepClone()); break;
                case "icon": view["icon"] = "missing.png"; break;
                case "inventory": ui["inventorySha256"] = new string('b', 64); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        }, duplicate: change == "duplicate");
        using var archive = PortableZip(files);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(archive));
        Assert.Contains(expected, failure.Message, StringComparison.OrdinalIgnoreCase);

        static JsonObject Desktop(string? method = null, string? setting = null) => new()
        {
            ["rpcMethods"] = method is null ? new JsonArray() : new JsonArray(method),
            ["settings"] = setting is null ? new JsonArray() : new JsonArray(setting),
        };
    }

    [Theory]
    [InlineData("complete", null)]
    [InlineData("scoped", null)]
    [InlineData("missing-capability", "package-api.selection.v1")]
    [InlineData("role", "role")]
    [InlineData("selected-owner", "conflicting selected authority")]
    [InlineData("dependency", "RPC dependency")]
    [InlineData("uncovered", "orphaned")]
    public async Task PortableUiImportsRequireAnExactRoleAndAuthorityClosure(string change, string? expectation)
    {
        var files = PortablePackage(worker: false, edit: doc =>
        {
            const string owner = "example.owner";
            const string range = ">=1.0.0 <2.0.0";
            var identity = new string('a', 64);
            var bundle = doc["contractBundles"]![0]!;
            bundle["source"] = "imported";
            bundle["authorityId"] = owner;
            bundle["selectedAuthorityRelease"] = "1.1.0";
            bundle["selectedAuthorityContentIdentity"] = change == "selected-owner" ? new string('c', 64) : identity;
            doc["packageArtifactImports"] = JsonSerializer.SerializeToNode(new[] { new
            {
                packageId = owner, requestedVersionRange = range, includePrerelease = false,
                selectedPackageVersion = "1.1.0", selectedPackageContentIdentity = identity,
                publicContractCount = 1, publicInventorySha256 = new string('b', 64),
                authorityConstraints = new[] { new
                {
                    authorityKind = "package", authorityId = owner, selectedAuthorityRelease = "1.1.0",
                    selectedAuthorityContentIdentity = identity,
                } },
            } });
            doc["dependsOn"] = JsonSerializer.SerializeToNode(new[] { new
            {
                packageId = owner, versionRange = range, presence = change == "dependency" ? "optional" : "required",
            } });
            if (change == "uncovered") return;
            const string contractId = "example.contract";
            const string contractVersion = "1.0.0";
            doc["packageApiImports"] = JsonSerializer.SerializeToNode(new[] { new
            {
                packageId = owner, presence = "required",
                bundleRefs = new[] { new { contractId, contractVersion } },
                useRefs = new[] { new { role = change == "role" ? "runtime" : "ui", contractId, contractVersion } },
            } });
            if (change is "scoped" or "missing-capability") doc["packageApiImports"]![0]!["selection"] = "contracts";
            if (change == "scoped") doc["ui"]!["requiredHostCapabilities"]!.AsArray().Insert(1, "package-api.selection.v1");
        });
        using var archive = PortableZip(files);
        if (expectation is null)
        {
            var result = await SunderPortableArchive.InspectAsync(archive);
            Assert.Empty(result.WorkerRids);
            Assert.Equal("example.contract:service:call", Assert.Single(result.Ui!.Views[0].Access.RpcMethods));
            Assert.Empty(result.Ui.Views[1].Access.RpcMethods);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(archive));
            Assert.Contains(expectation, failure.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task PortableArchiveRejectsMissingExtraChangedAndUnclaimedBytes()
    {
        var files = PortablePackage();
        var name = files.Keys.Single(path => path.StartsWith(SunderUiInventory.ObjectRoot, StringComparison.Ordinal));
        foreach (var path in new[] { name, "payload/runtime/linux-x64/start.cjs", ManifestPath, RpcModelProjectionPath })
        {
            using var missing = PortableZip(files.Where(item => item.Key != path));
            await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(missing));
            var copy = new Dictionary<string, byte[]>(files) { [path] = new byte[files[path].Length] };
            using var changed = PortableZip(copy);
            await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(changed));
        }
        using var extra = PortableZip(files.Append(new("ui/extra", [1])));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(extra));
        using var duplicate = PortableZip(files.Append(new(name, files[name])));
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(duplicate));
        files.Add("payload/runtime/osx-x64/start.cjs", [1]);
        IndexPortable(files);
        using var unclaimed = PortableZip(files);
        await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(unclaimed));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SunderPortableArchive.InspectAsync(unclaimed, token: cancelled.Token));
    }

    [Fact]
    public async Task PortableWorkerEntryMustBeNonemptyEvenWhenShared()
    {
        var files = PortablePackage(worker: true);
        foreach (var rid in new[] { "linux-x64", "win-x64" })
            files.Remove($"payload/runtime/{rid}/start.cjs");
        files.Add("payload/runtime/shared/start.cjs", []);
        IndexPortable(files);
        using var archive = PortableZip(files);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(archive));
        Assert.Contains("entry point", error.Message);
    }

    [Fact]
    public async Task PortableWorkerProjectionChecksOnlyTheAcquiredDotNetDependencyFiles()
    {
        var files = PortablePackage(worker: false, edit: doc =>
        {
            foreach (var rid in new[] { "linux-x64", "win-x64" })
                doc["targets"]!.AsArray().Add(JsonSerializer.SerializeToNode(
                    SunderPackageArchiveInspectorTests.CreateTarget(RuntimeHostRole, rid, WorkerTargetKind,
                        "lib/Test.Worker.dll", targetFramework: "net11.0"),
                    SunderPortableManifest.Json.SunderPackageTargetManifest));
        });
        foreach (var rid in new[] { "linux-x64", "win-x64" })
            foreach (var (name, data) in SunderPackageArchiveInspectorTests.CreateDotNetWorkerFiles(
                         $"payload/runtime/{rid}/lib", rid, "Test.Worker.dll", "Test.Dependency.dll"))
                files.Add(name, data);
        IndexPortable(files);
        using var full = PortableZip(files);
        var release = await SunderPortableArchive.InspectAsync(full);
        using var projection = PortableZip(files.Where(item => !item.Key.StartsWith("ui/", StringComparison.Ordinal)
            && !item.Key.StartsWith("payload/runtime/win-x64/", StringComparison.Ordinal)));
        var selected = await SunderPortableArchive.InspectAsync(projection, new(release.ContentIdentity, false, "linux-x64"));
        Assert.Equal("linux-x64", Assert.Single(selected.WorkerRids));
        Assert.Null(selected.Inventory);

        // A self-consistent content index alone cannot establish closure.
        files.Remove("payload/runtime/linux-x64/lib/Test.Dependency.dll");
        IndexPortable(files);
        using var incomplete = PortableZip(files);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(incomplete));
        Assert.Contains("Test.Dependency.dll", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PortableInspectionStopsAtCancellationDuringPayloadStagingAndLeavesInputOpen()
    {
        var files = PortablePackage();
        var data = new byte[256 * 1024];
        new Random(17).NextBytes(data);
        files["payload/shared/other.bin"] = data;
        IndexPortable(files);
        using var archive = PortableZip(files);
        using var stop = new CancellationTokenSource();
        using var stream = new CancelDuringPayload(archive.ToArray(), stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SunderPortableArchive.InspectAsync(stream, token: stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.True(stream.CanRead);
        Assert.InRange(stream.BytesRead, 81920, data.Length - 1);
    }

    private sealed class CancelDuringPayload(byte[] zip, CancellationTokenSource stop) : MemoryStream(zip)
    {
        public long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            if (BytesRead >= 81920) stop.Cancel();
            return read;
        }
    }

    private static Dictionary<string, byte[]> PortablePackage(bool ui = true, bool worker = true,
        Action<JsonObject>? edit = null, bool duplicate = false)
    {
        const string id = "test.projection";
        const string contractId = "example.contract";
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var targets = new List<SunderPackageTargetManifest>();
        if (worker)
        {
            files.Add("payload/runtime/shared/helper.cjs", "module.exports = {};"u8.ToArray());
            foreach (var rid in new[] { "linux-x64", "win-x64" })
            {
                files.Add($"payload/runtime/{rid}/start.cjs", "require('./helper.cjs');"u8.ToArray());
                targets.Add(new()
                {
                    Role = RuntimeHostRole, Rid = rid, Kind = WorkerTargetKind, EntryPoint = "start.cjs",
                    TargetFramework = "node24", SdkVersion = "1.0.0",
                    RequiredHostCapabilities = ["core.v1", "execution-runtime.v1", "rpc.v1", "worker-protocol.v2"],
                    ExecutionRuntime = new()
                    {
                        Id = NodeExecutionRuntimeId, VersionRange = ">=24.0.0 <25.0.0", ModuleAbi = NodeWorkerModuleAbi,
                    },
                });
            }
        }
        var descriptor = CreateContractDescriptor(contractId, "1.0.0");
        var parsed = SunderRpcContractDescriptor.Parse(descriptor);
        var manifest = CreateManifest(targets, ui ? [CreateContractBundle(descriptor, "contracts/service.json")] : [],
            ui ? [new() { Role = "ui", ContractId = contractId, ContractVersion = parsed.Version,
                AbiSha256 = parsed.AbiSha256, Required = true, Actions = ["discover", "invoke"] }] : [], manifestVersion: 3);
        var document = JsonSerializer.SerializeToNode(manifest, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        })!.AsObject();
        var sidecar = new SunderRpcModelProjectionDocument(1, id, manifest.Version!, ui ?
            [new(contractId, parsed.Version, parsed.Sha256, parsed.AbiSha256, SunderRpcModelProjection.Empty)] : []);
        files.Add(RpcModelProjectionPath, sidecar.ToCanonicalUtf8());
        if (ui)
        {
            files.Add("payload/shared/contracts/service.json", descriptor);
            var module = "export const mount = () => {};"u8.ToArray();
            var inventory = SunderUiInventory.Create("entry.mjs", [("entry.mjs", module)]);
            files.Add(SunderUiInventory.InventoryPath, inventory.ToCanonicalUtf8());
            files.Add(SunderUiInventory.ObjectRoot + Hash(module), module);
            var declaration = new SunderUiDeclaration("sunder.ui.v1", inventory.Sha256,
                ["core.v1", "rpc.v1", "settings.v1", "views.v1"],
                [
                    new(id + ".main", "Main", "/", "middle", true,
                        new(["example.contract:service:call"], [], [], ["rpc.content.read"])),
                    new(id + ".settings", "Settings", "/settings", "middle", false, new([], ["theme"], [], [])),
                ],
                [new(id, id + ".main", "example.project", "example.project.detail", ["itemId"])]);
            document["ui"] = JsonSerializer.SerializeToNode(declaration, SunderPortableManifest.Json.SunderUiDeclaration);
        }
        edit?.Invoke(document);
        var json = document.ToJsonString();
        if (duplicate) json = json.Replace("\"ui\":{", "\"ui\":{\"\\u0076iews\":[],", StringComparison.Ordinal);
        files[ManifestPath] = Encoding.UTF8.GetBytes(json);
        IndexPortable(files);
        return files;
    }

    private static void IndexPortable(Dictionary<string, byte[]> files)
    {
        var rows = files.Where(pair => pair.Key != ContentIndexPath).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new SunderPackageContentIndexEntry(pair.Key, Hash(pair.Value), pair.Value.Length)).ToArray();
        files[ContentIndexPath] = JsonSerializer.SerializeToUtf8Bytes(
            new SunderPackageContentIndex(1, rows), SunderPortableManifest.Json.SunderPackageContentIndex);
    }

    private static MemoryStream PortableZip(IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                using var output = archive.CreateEntry(name).Open();
                output.Write(bytes);
            }
        }
        buffer.Position = 0;
        return buffer;
    }
}
