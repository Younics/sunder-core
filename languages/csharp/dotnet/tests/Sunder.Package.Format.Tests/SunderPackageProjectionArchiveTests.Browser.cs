using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Sunder.Package.Format;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Package.Format.Tests;

public sealed partial class SunderPackageProjectionArchiveTests
{
    private static async Task<SunderBrowserProjection> ReadBrowserAsync(string path, CancellationToken token = default)
    {
        await using var input = File.OpenRead(path);
        return await SunderPackageProjectionArchiveInspector.ReadBrowserAsync(input, token);
    }

    private static Task<PackageFixture> CreateBrowserPackageAsync(int extraAssets = 0)
    {
        var targets = new List<SunderPackageTargetManifest>();
        var files = new Dictionary<string, byte[]>
        {
            ["payload/shared/global.txt"] = [1],
            ["payload/app/shared/native.dll"] = [2],
            ["payload/app/browser-wasm/index.html"] = "<!doctype html>"u8.ToArray(),
            ["payload/app/browser-wasm/_framework/view.wasm"] = [0, 97, 115, 109, 1, 0, 0, 0],
            ["payload/app/browser-wasm/assets/icon.png"] = [3],
        };
        for (var i = 0; i < extraAssets; i++)
            files[$"payload/app/browser-wasm/assets/part-{i:D2}.dat"] = [(byte)i];
        foreach (var rid in SunderPackageFormat.SupportedRuntimeIdentifiers)
        {
            targets.Add(CreateTarget("app", rid, "avalonia", "app.dll"));
            targets.Add(CreateTarget("runtime", rid, "worker", "runtime.module"));
            files[$"payload/app/{rid}/app.dll"] = [4];
            files[$"payload/runtime/{rid}/runtime.module"] = [5];
        }
        targets.Add(new()
        {
            Role = "app", Rid = "browser-wasm", Kind = "browser", EntryPoint = "index.html",
            SdkVersion = "1.0.0", RequiredHostCapabilities = ["core.v1", "browser-bridge.v1"],
            Views = [new() { ViewId = "test.projection.main", DisplayName = "Main", Route = "/",
                Icon = "assets/icon.png", DefaultPlacement = "middle", ShowInHotbar = true }],
        });
        return CreatePackageAsync(CreateManifest(targets, manifestVersion: 2), files);
    }

    [Fact]
    public async Task BrowserAccess_SurvivesProjectionAndRequiresTheExactSelectedAppMethod()
    {
        const string id = "example.projection.rpc";
        const string name = id + ":service:call";
        var descriptor = CreateContractDescriptor(id, "1.0.0");
        var parsed = SunderRpcContractDescriptor.Parse(descriptor);
        var fixture = await CreatePackageAsync(CreateManifest(
            [
                CreateTarget("app", "win-x64", "avalonia", "bin/app.dll"),
                new()
                {
                    Role = "app", Rid = "browser-wasm", Kind = "browser", EntryPoint = "index.html",
                    SdkVersion = "1.0.0", RequiredHostCapabilities = ["browser-bridge.v1", "rpc.v1", "settings.v1"],
                    Views = [new() { ViewId = "test.projection.settings", DisplayName = "Settings", Route = "/",
                        DefaultPlacement = "middle", ShowInHotbar = false }],
                    BrowserAccess = new([name], ["display.mode"]),
                },
            ],
            [CreateContractBundle(descriptor, "contracts/rpc.json")],
            [new() { Role = "app", ContractId = id, ContractVersion = parsed.Version, AbiSha256 = parsed.AbiSha256,
                Required = true, Actions = ["discover", "invoke"] }], manifestVersion: 2),
            new Dictionary<string, byte[]>
            {
                ["payload/shared/contracts/rpc.json"] = descriptor,
                ["payload/app/win-x64/bin/app.dll"] = [1],
                ["payload/app/browser-wasm/index.html"] = [2],
            });
        try
        {
            foreach (var key in new[] { SunderPackageProjectionKey.App("browser-wasm"), SunderPackageProjectionKey.Shared })
            {
                var path = await WriteProjectionAsync(fixture, key, key.Kind);
                AssertSuccess(await InspectAsync(fixture.Root, path, key.Kind + "-inspected"));
            }
            var root = fixture.ExtractedPath;
            foreach (var change in new[] { "missing", "wrong-service", "wrong-contract", "discovery" })
            {
                MutateJson(root, SunderPackageFormat.ManifestPath, manifest =>
                {
                    manifest["targets"]![1]!["browserAccess"]!["rpcMethods"] = new JsonArray(change switch
                    {
                        "missing" => id + ":service:other",
                        "wrong-service" => id + ":other:call",
                        "wrong-contract" => "other.contract:service:call",
                        _ => name,
                    });
                    if (change == "discovery") manifest["usesContracts"]![0]!["actions"] = new JsonArray("discover");
                });
                RewriteInstalledIndex(root);
                var result = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(root);
                Assert.Contains(result.Errors, error => error.StartsWith("Browser method", StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Fact]
    public async Task BrowserProjection_ReportsAllStagedFileFailuresInIndexOrder()
    {
        var fixture = await CreateBrowserPackageAsync(extraAssets: 17);
        try
        {
            var archive = await WriteProjectionAsync(fixture, SunderPackageProjectionKey.App("browser-wasm"), "browser");
            var staging = Path.Combine(fixture.Root, "staged");
            SunderArchive.ExtractAtomic(archive, staging);
            const string prefix = "payload/app/browser-wasm/assets/part-";
            WriteFile(staging, prefix + "00.dat", [42]);
            File.Delete(ToFilePath(staging, prefix + "07.dat"));
            WriteFile(staging, prefix + "08.dat", [42, 43]);
            WriteFile(staging, prefix + "16.dat", [42]);
            MutateJson(staging, SunderPackageProjectionFormat.ContentIndexPath, json =>
            {
                var entry = json["files"]!.AsArray().Single(node => node!["path"]!.GetValue<string>() == prefix + "09.dat")!;
                entry["sha256"] = "invalid";
            });

            var result = await SunderPackageProjectionArchiveInspector.ValidateExtractedProjectionAsync(staging);

            Assert.Null(result.ExtractedProjection);
            Assert.Equal([
                "Projection content identity does not match projectionSha256.",
                $"Projection payload file '{prefix}00.dat' SHA-256 mismatch.",
                $"Projection content index references missing payload file '{prefix}07.dat'.",
                $"Projection payload file '{prefix}08.dat' size mismatch.",
                $"Projection payload file '{prefix}08.dat' SHA-256 mismatch.",
                $"Projection content index path '{prefix}09.dat' must declare a lowercase SHA-256 hash.",
                $"Projection payload file '{prefix}16.dat' SHA-256 mismatch.",
            ], result.Errors);
            var damaged = Path.Combine(fixture.Root, "damaged.zip");
            await SunderArchive.WriteDeterministicAsync(staging, damaged);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(damaged));
            Assert.Equal(string.Join(" | ", result.Errors), error.Message);
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Fact]
    public async Task BrowserProjection_IsSelfContainedAlongsideEveryNativePair()
    {
        var fixture = await CreateBrowserPackageAsync();
        try
        {
            const string rid = "browser-wasm";
            Assert.False(SunderPackageFormat.IsRuntimeIdentifier(rid));
            Assert.False(SunderPackageTargetKey.TryCreate("runtime", rid, out _));
            Assert.False(SunderPackageProjectionKey.TryCreate("runtime", rid, out _));
            Assert.False(SunderPackageFormat.IsAllowedArchivePath("payload/runtime/browser-wasm/worker.dll"));
            var manifest = fixture.Validation.Manifest!;
            Assert.Equal(13, SunderPackageTargetResolver.EnumerateTargets(manifest).Count);
            var browser = new SunderPackageTargetKey("app", rid);
            var plan = SunderPackageTargetResolver.CreateProjectionPlan(manifest, fixture.Validation.ContentIndex!, browser);
            Assert.Equal(["_framework/view.wasm", "assets/icon.png", "index.html"],
                plan.Files.Select(file => file.LogicalPath.ToString()));
            var path = await WriteProjectionAsync(fixture, SunderPackageProjectionKey.App(rid), "browser");
            var inspected = await InspectAsync(fixture.Root, path, "published");
            AssertSuccess(inspected);
            Assert.Equal(fixture.SourceArchiveSha256, inspected.Descriptor!.SourceArchiveSha256);
            Assert.Equal(plan.Files.Select(file => file.PhysicalPath), inspected.ExtractedProjection!.PayloadPaths);
            var loaded = await ReadBrowserAsync(path);
            Assert.Equal(inspected.Descriptor, loaded.Descriptor);
            Assert.Equal(plan.Files.Select(file => file.LogicalPath.ToString()), loaded.Files.Select(file => file.Name));
            foreach (var (asset, file) in loaded.Files.Zip(plan.Files))
            {
                var original = File.ReadAllBytes(ToFilePath(fixture.ExtractedPath, file.PhysicalPath.ToString()));
                Assert.Equal(original, asset.Bytes.ToArray());
                Assert.Equal(Hash(original), asset.Sha256);
            }
            var injected = await MutateProjectionAsync(fixture.Root, path, "extra",
                root => WriteFile(root, "payload/app/shared/native.dll", [2]));
            var bad = await InspectAsync(fixture.Root, injected, "injected");
            Assert.Contains(bad.Errors, e => e.Contains("outside its declared payload layers", StringComparison.Ordinal));
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(injected));
            var missing = await MutateProjectionAsync(fixture.Root, path, "missing", root =>
            {
                File.Delete(ToFilePath(root, "payload/app/browser-wasm/index.html"));
                File.Delete(ToFilePath(root, "payload/app/browser-wasm/assets/icon.png"));
            });
            var incomplete = await InspectAsync(fixture.Root, missing, "incomplete");
            Assert.Contains("Browser projection is missing index.html.", incomplete.Errors);
            Assert.Contains(incomplete.Errors, e => e.Contains("icon 'assets/icon.png' does not resolve", StringComparison.Ordinal));
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(missing));

            var native = await WriteProjectionAsync(fixture, SunderPackageProjectionKey.App("win-x64"), "native");
            var desktop = await InspectAsync(fixture.Root, native, "desktop");
            AssertSuccess(desktop);
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(native));
            Assert.Equal(["payload/app/shared/native.dll", "payload/app/win-x64/app.dll"],
                desktop.ExtractedProjection!.PayloadPaths.Select(p => p.ToString()));
            KeepOnlyWindowsAppPayload(fixture.ExtractedPath);
            // The fixture removed the Browser files but left their directories.
            var empty = await SunderPackageArchiveInspector.ValidateExtractedProjectionSetAsync(
                fixture.ExtractedPath, [new("app", "win-x64")]);
            Assert.Contains(empty.Errors, error => error.Contains("outside canonical roots", StringComparison.Ordinal));
            Directory.Delete(ToFilePath(fixture.ExtractedPath, "payload/app/browser-wasm"), recursive: true);
            var local = await SunderPackageArchiveInspector.ValidateExtractedProjectionSetAsync(
                fixture.ExtractedPath, [new("app", "win-x64")]);
            Assert.True(local.Success, string.Join(" | ", local.Errors));
            Assert.True(SunderPackageTargetResolver.TryResolveTarget(local.Manifest!, browser, out _));
            var invalid = await SunderPackageArchiveInspector.ValidateExtractedProjectionSetAsync(fixture.ExtractedPath, [browser]);
            Assert.Contains("Installed projection acquisition targets are invalid or duplicated.", invalid.Errors);
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Fact]
    public async Task BrowserProjection_ReadRejectsUnsafeEntriesAndEnforcesItsOwnBudgetBeforeServingFiles()
    {
        var fixture = await CreateBrowserPackageAsync();
        try
        {
            var path = await WriteProjectionAsync(fixture, SunderPackageProjectionKey.App("browser-wasm"), "browser");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadBrowserAsync(path, new CancellationToken(true)));
            const string root = "payload/app/browser-wasm/";
            foreach (var (name, entry) in new[]
            {
                ("alias", root + "%69ndex.html"),
                ("traversal", root + "../index.html"),
                ("unindexed", root + "other.dat"),
                ("duplicate", root + "index.html"),
                ("case", root + "INDEX.html"),
                ("directory", "payload/app/shared/"),
            })
            {
                var edited = Path.Combine(fixture.Root, name + ".zip");
                RewriteZip(path, edited, addEntry: (entry, []));
                await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(edited));
            }
            var linked = Path.Combine(fixture.Root, "linked.zip");
            RewriteZip(path, linked, (name, entry) =>
            {
                if (name == root + "index.html") entry.ExternalAttributes = (int)FileAttributes.ReparsePoint;
            });
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(linked));
            var duplicate = await MutateProjectionAsync(fixture.Root, path, "repeated-property", directory =>
            {
                var descriptor = ToFilePath(directory, SunderPackageProjectionFormat.DescriptorPath);
                File.WriteAllText(descriptor, File.ReadAllText(descriptor).Insert(1, "\"kind\":\"app\","));
            });
            var metadataError = await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(duplicate));
            Assert.IsType<System.Text.Json.JsonException>(metadataError.InnerException);

            // The ZIP central directory is the source of the allocation sizes.
            // Neither a short stream nor a stream with excess bytes can be served.
            var bytes = await File.ReadAllBytesAsync(path);
            var header = bytes.AsSpan().LastIndexOf("payload/app/browser-wasm/index.html"u8) - 46;
            Assert.True(header > 0 && bytes.AsSpan(header, 4).SequenceEqual("PK\u0001\u0002"u8));
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(header + 24));
            Assert.Equal("<!doctype html>"u8.Length, size);
            foreach (var declared in new[] { size - 1, size + 1 })
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(header + 24), declared);
                using var input = new MemoryStream(bytes, writable: false);
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    SunderPackageProjectionArchiveInspector.ReadBrowserAsync(input, default));
            }
            var oversized = await MutateProjectionAsync(fixture.Root, path, "many", directory =>
            {
                for (var i = 0; i < SunderPackageFormat.MaxBrowserFiles - 2; i++)
                    WriteFile(directory, root + $"extra-{i}", []);
            });
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadBrowserAsync(oversized));
            Assert.Contains("Browser payload exceeds", error.Message);

            // Exercise the exact bounds before allocating the payload buffers.
            var limit = SunderPackageFormat.MaxBrowserFileBytes;
            bool Allowed(long first, long second, long third)
                => PackageContentIndexValidator.ValidateBrowserPayload<long>(
                    [(ArchiveRelativePath.Parse(root + "a"), first), (ArchiveRelativePath.Parse(root + "b"), second),
                        (ArchiveRelativePath.Parse(root + "index.html"), third)], static length => length, []);
            Assert.True(Allowed(limit, limit - 1, 1));
            Assert.False(Allowed(limit, limit, 1));
            Assert.False(Allowed(limit + 1, 1, 1));
            Assert.False(Allowed(1, 1, 0));
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Theory]
    [InlineData("downgrade", "manifestVersion 2")]
    [InlineData("native-rid", "kind 'browser'")]
    [InlineData("web", "kind 'web'")]
    [InlineData("bridge", "must require 'browser-bridge.v1'")]
    [InlineData("worker", "cannot require 'worker-protocol.v2'")]
    [InlineData("permissions", "cannot require 'system-permissions.v1'")]
    [InlineData("framework", "cannot require a Host targetFramework")]
    [InlineData("null-framework", "targetFramework")]
    [InlineData("null-avalonia", "avaloniaVersion")]
    [InlineData("null-runtime", "executionRuntime")]
    [InlineData("entry", "requires index.html")]
    [InlineData("views", "must declare at least one view")]
    [InlineData("outside", "does not resolve")]
    [InlineData("missing-desktop", "requires a native App target")]
    [InlineData("native-access", "Only a Browser target")]
    [InlineData("fields", "require settings.v1")]
    [InlineData("no-settings-view", "own settings view")]
    [InlineData("unordered", "ordered list")]
    [InlineData("duplicate", "distinct")]
    [InlineData("wildcard", "contract:service:method")]
    [InlineData("no-rpc", "require rpc.v1")]
    [InlineData("null-access", "browserAccess cannot be null")]
    [InlineData("null-method", "ordered list")]
    [InlineData("null-settings", "ordered list")]
    [InlineData("missing-array", "ordered list")]
    [InlineData("too-many", "up to 512")]
    [InlineData("too-many-settings", "up to 256")]
    [InlineData("stack-unknown", "Runtime Stack provider")]
    [InlineData("stack-null", "stackProviders cannot be null")]
    [InlineData("stack-wildcard", "ordered list")]
    [InlineData("stack-duplicate", "ordered list")]
    [InlineData("stack-order", "ordered list")]
    public async Task BrowserProjection_RejectsInvalidDeclarationsEvenWhenResourcesAreShared(string change, string expected)
    {
        var fixture = await CreateBrowserPackageAsync();
        try
        {
            var root = fixture.ExtractedPath;
            MutateJson(root, SunderPackageFormat.ManifestPath, manifest =>
            {
                var targets = manifest["targets"]!.AsArray();
                var browser = targets[^1]!;
                JsonObject Access(JsonArray methods, JsonArray settings) => new() { ["rpcMethods"] = methods, ["settings"] = settings };
                switch (change)
                {
                    case "stack-unknown" or "stack-null" or "stack-wildcard" or "stack-duplicate" or "stack-order":
                        browser["browserAccess"] = Access([], []);
                        browser["browserAccess"]!["stackProviders"] = change switch
                        {
                            "stack-null" => null,
                            "stack-wildcard" => new JsonArray("example.*"),
                            "stack-duplicate" => new JsonArray("example.other", "example.other"),
                            "stack-order" => new JsonArray("example.z", "example.a"),
                            _ => new JsonArray("example.other"),
                        };
                        break;
                    case "native-access": targets[0]!["browserAccess"] = Access([], []); break;
                    case "fields": browser["browserAccess"] = Access([], new("mode")); break;
                    case "no-settings-view":
                        browser["requiredHostCapabilities"]!.AsArray().Add("settings.v1");
                        browser["browserAccess"] = Access([], new("mode")); break;
                    case "unordered": browser["browserAccess"] = Access([], new("theme", "mode")); break;
                    case "duplicate": browser["browserAccess"] = Access(new("a:b:c", "a:b:c"), []); break;
                    case "wildcard": browser["browserAccess"] = Access(new("a:b:*"), []); break;
                    case "no-rpc": browser["browserAccess"] = Access(new("example.api:b:c"), []); break;
                    case "null-access": browser["browserAccess"] = null; break;
                    case "null-method": browser["browserAccess"] = Access([null], []); break;
                    case "null-settings": browser["browserAccess"] = new JsonObject { ["rpcMethods"] = new JsonArray(), ["settings"] = null }; break;
                    case "missing-array": browser["browserAccess"] = new JsonObject { ["settings"] = new JsonArray() }; break;
                    case "too-many":
                        browser["browserAccess"] = Access(new(Enumerable.Range(0, 513).Select(i => JsonValue.Create($"a:b:c{i:D3}")).ToArray()), []);
                        break;
                    case "too-many-settings":
                        browser["browserAccess"] = Access([], new(Enumerable.Range(0, 257).Select(i => JsonValue.Create($"k{i:D3}")).ToArray()));
                        break;
                    case "downgrade": manifest["manifestVersion"] = 1; break;
                    case "native-rid": browser["rid"] = "win-x64"; break;
                    case "web": browser["kind"] = "web"; break;
                    case "bridge": browser["requiredHostCapabilities"] = new JsonArray("core.v1"); break;
                    case "worker": browser["requiredHostCapabilities"]!.AsArray().Add("worker-protocol.v2"); break;
                    case "permissions": browser["requiredHostCapabilities"]!.AsArray().Add("system-permissions.v1"); break;
                    case "framework": browser["targetFramework"] = "net11.0"; break;
                    case "null-framework": browser["targetFramework"] = null; break;
                    case "null-avalonia": browser["avaloniaVersion"] = null; break;
                    case "null-runtime":
                        // Member order must not let a native field precede the Browser discriminator.
                        browser["executionRuntime"] = null;
                        browser.AsObject().Remove("kind");
                        browser["kind"] = "browser";
                        break;
                    case "entry": browser["entryPoint"] = "other.html"; break;
                    case "views": browser["views"] = new JsonArray(); break;
                    case "missing-desktop":
                        foreach (var item in targets.Where(t => t!["kind"]!.GetValue<string>() == "avalonia").ToArray())
                            targets.Remove(item);
                        break;
                }
            });
            if (change == "outside")
            {
                File.Delete(ToFilePath(root, "payload/app/browser-wasm/index.html"));
                WriteFile(root, "payload/app/shared/index.html", "<!doctype html>"u8.ToArray());
            }
            RewriteInstalledIndex(root);
            var result = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(root);
            Assert.False(result.Success);
            Assert.Contains(result.Errors, e => e.Contains(expected, StringComparison.Ordinal));
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Fact]
    public async Task BrowserProjection_PreservesOptionalNullsOnAdjacentNativeTargets()
    {
        var fixture = await CreateBrowserPackageAsync();
        try
        {
            var root = fixture.ExtractedPath;
            MutateJson(root, SunderPackageFormat.ManifestPath, manifest =>
            {
                var targets = manifest["targets"]!.AsArray();
                targets[^2]!["avaloniaVersion"] = null;
                var app = targets[0]!;
                app["executionRuntime"] = null;
                targets.RemoveAt(0);
                targets.Add(app);
            });
            RewriteInstalledIndex(root);
            var result = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(root);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Errors));
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }

    [Fact]
    public async Task BrowserProjection_EnforcesCanonicalPathsAndTransferBudgetOnExtractedBytes()
    {
        var fixture = await CreateBrowserPackageAsync();
        try
        {
            var root = fixture.ExtractedPath;
            const string alias = "payload/app/browser-wasm/%69ndex.html";
            WriteFile(root, alias, [1]);
            RewriteInstalledIndex(root);
            var invalidPath = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(root);
            Assert.Contains(invalidPath.Errors, e => e.Contains("canonical asset path", StringComparison.Ordinal));
            File.Delete(ToFilePath(root, alias));

            var wasm = ToFilePath(root, "payload/app/browser-wasm/_framework/view.wasm");
            using (var file = File.OpenWrite(wasm))
                file.SetLength(SunderPackageFormat.MaxBrowserFileBytes + 1);
            var oversized = await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(root);
            Assert.Contains(oversized.Errors, e => e.StartsWith("Browser payload exceeds", StringComparison.Ordinal));
        }
        finally { Directory.Delete(fixture.Root, recursive: true); }
    }
}
