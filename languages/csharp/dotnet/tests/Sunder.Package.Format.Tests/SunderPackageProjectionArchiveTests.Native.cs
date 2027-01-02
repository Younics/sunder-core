using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        var bytes = Image(rid);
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
        var image = Image(rid);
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
        foreach (var rid in SupportedRuntimeIdentifiers) files[NativeWorkerProfile.PayloadPath(rid)] = Image(rid);
        IndexPortable(files);
        return files;
    }

    // Inert loader tables. Actual compiler outputs run in the SDK consumer lane.
    private static byte[] Image(string rid)
    {
        var bytes = new byte[1024];
        void U16(int position, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(position), value);
        void U32(int position, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(position), value);
        void Name(int position, string value) => Encoding.ASCII.GetBytes(value, bytes.AsSpan(position));
        var arm = rid.EndsWith("-arm64", StringComparison.Ordinal);
        if (rid.StartsWith("win-", StringComparison.Ordinal))
        {
            Name(0, "MZ"); U32(60, 64); Name(64, "PE");
            U16(68, arm ? (ushort)0xaa64 : (ushort)0x8664); U16(70, 1); U16(84, 240); U16(86, 2);
            U16(88, 0x20b); U32(104, 0x1000); U16(156, 3); U32(196, 16);
            U32(208, 0x1040); U32(212, 40);
            U32(144, 0x2000); U32(148, 512);
            U32(336, 512); U32(340, 0x1000); U32(344, 512); U32(348, 512); U32(364, 0x20000000);
            U32(588, 0x1080); U32(592, 0x10a0); Name(640, "kernel32.dll");
        }
        else if (rid.StartsWith("linux-", StringComparison.Ordinal))
        {
            Name(0, "\u007fELF\u0002\u0001\u0001"); U16(16, 3); U16(18, arm ? (ushort)183 : (ushort)62);
            U32(20, 1); U32(24, 768); U32(32, 64); U16(52, 64); U16(54, 56); U16(56, 3);
            U32(64, 1); U32(68, 5); U32(96, 1024); U32(104, 1024);
            U32(120, 2); U32(128, 256); U32(136, 256); U32(152, 64);
            var loader = arm ? "/lib/ld-linux-aarch64.so.1" : "/lib64/ld-linux-x86-64.so.2";
            U32(176, 3); U32(184, 384); U32(208, (uint)loader.Length + 1); Name(384, loader);
            U32(256, 1); U32(272, 5); U32(280, 512); U32(288, 10); U32(296, 10); Name(512, "libc.so.6");
        }
        else
        {
            U32(0, 0xfeedfacf); U32(4, arm ? 0x100000cu : 0x1000007u);
            U32(12, 2); U32(16, 5); U32(20, 208);
            U32(32, 0x19); U32(36, 72); U32(64, 1024); U32(80, 1024); U32(92, 5);
            U32(104, 0x80000028); U32(108, 24); U32(112, 512);
            U32(128, 0xe); U32(132, 32); U32(136, 12); Name(140, "/usr/lib/dyld");
            U32(160, 0xc); U32(164, 56); U32(168, 24); Name(184, "/usr/lib/libSystem.B.dylib");
            U32(216, 0x32); U32(220, 24); U32(224, 1);
        }
        return bytes;
    }
}
