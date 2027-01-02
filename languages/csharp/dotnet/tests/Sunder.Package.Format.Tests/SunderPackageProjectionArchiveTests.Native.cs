using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Core.TestSupport;
using Xunit;
using static Sunder.Package.Format.SunderPackageFormat;

namespace Sunder.Package.Format.Tests;

public sealed partial class SunderPackageProjectionArchiveTests
{
    [Fact]
    public async Task NativeWorkerProjectionChecksEveryDeclaredPathAndOnlyAcquiredExecutableBytes()
    {
        var files = NativePackage();
        using var all = PortableZip(files);
        var full = await SunderPortableArchive.InspectAsync(all);
        Assert.Equal(SupportedRuntimeIdentifiers.Order(StringComparer.Ordinal), full.WorkerRids);
        Assert.All(full.Package.Targets!, target => Assert.Null(target!.ExecutionRuntime));
        var linux = new SunderPortableProjection(full.ContentIdentity, true, "linux-x64");
        using var partial = PortableZip(files.Where(item => !item.Key.StartsWith(RuntimePayloadRoot, StringComparison.Ordinal)
            || item.Key == NativeWorkerProfile.PayloadPath("linux-x64")));
        var selected = await SunderPortableArchive.InspectAsync(partial, linux);
        Assert.Equal(["linux-x64"], selected.WorkerRids);
        Assert.Equal(full.Inventory!.Sha256, selected.Inventory!.Sha256);

        files[NativeWorkerProfile.PayloadPath("win-arm64")] = files[NativeWorkerProfile.PayloadPath("win-x64")];
        IndexPortable(files);
        using var wrong = PortableZip(files);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(wrong));
        Assert.Contains("win-arm64", error.Message);
        files.Remove(NativeWorkerProfile.PayloadPath("win-arm64"));
        IndexPortable(files);
        var id = Hash([.. System.Security.Cryptography.SHA256.HashData(files[ManifestPath]),
            .. System.Security.Cryptography.SHA256.HashData(files[ContentIndexPath])]);
        using var omitted = PortableZip(files.Where(item => !item.Key.StartsWith(RuntimePayloadRoot, StringComparison.Ordinal)
            || item.Key == NativeWorkerProfile.PayloadPath("linux-x64")));
        error = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(omitted, linux with { ContentIdentity = id }));
        Assert.Contains("win-arm64", error.Message);
    }

    [Theory]
    [InlineData("missing-native", "native-worker.v1")]
    [InlineData("missing-core", "core.v1")]
    [InlineData("missing-protocol", "worker-protocol.v2")]
    [InlineData("execution-capability", "execution runtime")]
    [InlineData("framework", "targetFramework")]
    [InlineData("runtime", "executionRuntime")]
    [InlineData("alternate-entry", "entryPoint")]
    [InlineData("mixed", "must agree")]
    [InlineData("unequal-sdk", "must agree")]
    [InlineData("shared", "native Worker payload")]
    [InlineData("role-shared", "native Worker payload")]
    [InlineData("sibling", "native Worker payload")]
    [InlineData("module", "only a native Worker")]
    public async Task NativeWorkerTargetCannotBorrowAnotherLaunchProfile(string change, string expected)
    {
        var files = change == "module" ? PortablePackage() : NativePackage();
        var manifest = JsonNode.Parse(files[ManifestPath])!;
        var targets = manifest["targets"]!.AsArray();
        var first = targets[0]!;
        var capabilities = first["requiredHostCapabilities"]!.AsArray();
        switch (change)
        {
            case "missing-core": capabilities.RemoveAt(0); break;
            case "missing-native": capabilities.RemoveAt(1); break;
            case "missing-protocol": capabilities.RemoveAt(3); break;
            case "execution-capability": capabilities.Add(ExecutionRuntimeV1Capability); break;
            case "framework": first["targetFramework"] = "net11.0"; break;
            case "runtime": first["executionRuntime"] = Runtime(); break;
            case "alternate-entry": first["entryPoint"] = "bin/worker"; break;
            case "mixed": targets[0] = JsonNode.Parse(PortablePackage()[ManifestPath])!["targets"]![1]!.DeepClone(); break;
            case "unequal-sdk": first["sdkVersion"] = "1.1.0"; break;
            case "shared" or "role-shared":
                var name = NativeWorkerProfile.PayloadPath("win-x64");
                files[(change == "shared" ? SharedPayloadRoot : RuntimePayloadRoot + "shared/") + "bin/worker.exe"] = files[name];
                files.Remove(name);
                break;
            case "sibling": files["payload/runtime/win-x64/bin/other.dll"] = [42]; break;
            case "module": capabilities.Add(NativeWorkerV1Capability); break;
        }
        files[ManifestPath] = JsonSerializer.SerializeToUtf8Bytes(manifest);
        IndexPortable(files);
        using var archive = PortableZip(files);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => SunderPortableArchive.InspectAsync(archive));
        Assert.Contains(expected, error.Message);

        static JsonObject Runtime() => new()
        {
            ["id"] = NodeExecutionRuntimeId, ["versionRange"] = ">=24.0.0 <25.0.0", ["moduleAbi"] = NodeWorkerModuleAbi,
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void NativeWorkerRequiresThePortableReader(int version)
    {
        var legacy = JsonNode.Parse(NativePackage()[ManifestPath])!.AsObject();
        legacy.Remove("ui");
        legacy["manifestVersion"] = version;
        var errors = new List<string>();
        SunderPackageManifestValidator.ValidateManifestVersion(
            legacy.Deserialize(SunderPortableManifest.Json.SunderPackageManifest)!, "Package", errors);
        Assert.Contains(errors, error => error.Contains("native Workers require manifestVersion 3", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("linux-x64", "libc.so.6")]
    [InlineData("osx-arm64", "/usr/lib/libSystem.B.dylib")]
    [InlineData("win-arm64", "kernel32.dll")]
    public void NativeWorkerImagesRejectForeignDependenciesArchitecturesAndTruncation(string rid, string library)
    {
        var bytes = NativeWorkerImage.Inert(rid);
        void Check(byte[] data, string platform) => NativeWorkerProfile.ValidateExecutable(new MemoryStream(data), platform);
        Check(bytes, rid);
        Assert.Throws<InvalidDataException>(() => Check(bytes, rid.Split('-')[0] + (rid.EndsWith("arm64", StringComparison.Ordinal) ? "-x64" : "-arm64")));
        foreach (var size in new[] { 0, 7, 63, 64, 80, 120, 255, bytes.Length - 1 })
            Assert.Throws<InvalidDataException>(() => Check(bytes[..size], rid));
        bytes[bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(library))] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => Check(bytes, rid));
    }

    [Theory]
    [InlineData("win-x64", 104, 0)] // entry in the headers
    [InlineData("win-x64", 288, 1)] // bound imports
    [InlineData("win-x64", 304, 1)] // delay imports
    [InlineData("win-x64", 312, 1)] // managed CLR image
    [InlineData("win-x64", 588, 0x11ff)] // library name crosses a section
    [InlineData("linux-arm64", 256, 29)] // DT_RUNPATH
    [InlineData("linux-arm64", 280, uint.MaxValue)] // unmapped string table
    [InlineData("linux-arm64", 24, 1024)] // entry past the segment
    [InlineData("linux-arm64", 36, uint.MaxValue)] // overflowing program headers
    [InlineData("osx-x64", 224, 2)] // iOS
    [InlineData("osx-x64", 160, 0x8000001c)] // LC_RPATH
    [InlineData("osx-x64", 112, 16)] // entry in the load commands
    [InlineData("osx-x64", 36, uint.MaxValue)] // overflowing load commands
    public void NativeWorkerRejectsUnsupportedLoaderMetadata(string rid, int offset, uint value)
    {
        var image = NativeWorkerImage.Inert(rid);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);
        Assert.Throws<InvalidDataException>(() => NativeWorkerProfile.ValidateExecutable(new MemoryStream(image), rid));
    }

    private static Dictionary<string, byte[]> NativePackage()
    {
        var files = PortablePackage(worker: false, edit: manifest =>
        {
            foreach (var rid in SupportedRuntimeIdentifiers)
                manifest["targets"]!.AsArray().Add(new JsonObject
                {
                    ["role"] = RuntimeHostRole, ["rid"] = rid, ["kind"] = NativeWorkerTargetKind, ["sdkVersion"] = "1.0.0",
                    ["entryPoint"] = NativeWorkerProfile.EntryPoint(rid),
                    ["requiredHostCapabilities"] = new JsonArray("core.v1", NativeWorkerV1Capability, RpcV1Capability, WorkerProtocolV2Capability),
                });
        });
        foreach (var rid in SupportedRuntimeIdentifiers) files[NativeWorkerProfile.PayloadPath(rid)] = NativeWorkerImage.Inert(rid);
        IndexPortable(files);
        return files;
    }
}
