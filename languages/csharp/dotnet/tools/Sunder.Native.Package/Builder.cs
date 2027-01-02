using System.Security.Cryptography;
using System.Text;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Sunder.Sdk.Packaging;
using static Sunder.Package.Build.Tasks.GeneratedOutputPathSafety;
using static Sunder.Package.Build.Tasks.GeneratedOutputTransaction;

namespace Sunder.Native.Package;

internal sealed record BuildResult(string Id, string Version, string Rid, string Bindings, string? Development = null,
    string? SourcePackageContentIdentity = null, int? TestsPassed = null, string? Archive = null, string? ArchiveSha256 = null)
{
    public override string ToString()
    {
        var result = new StringBuilder($"Generated bindings: {Bindings}\n");
        if (TestsPassed is not null) result.AppendLine($"Passed {TestsPassed} Worker tests.");
        if (Development is not null) result.AppendLine($"Development package ({Rid}): {Development}");
        if (Archive is not null) result.AppendLine($"Archive: {Archive}\nSHA-256: {ArchiveSha256}");
        if (SourcePackageContentIdentity is not null) result.AppendLine($"Content identity: {SourcePackageContentIdentity}");
        return result.ToString().TrimEnd();
    }
}

internal static class Builder
{
    private const string Marker = "sunder-native generated output v1\n";

    internal static async Task<BuildResult> RunAsync(string root, string command, bool locked, CancellationToken token)
    {
        EnsureRegularFile(Path.Combine(root, NativeProject.FileName), "project file");
        var build = Path.Combine(root, "build");
        EnsureSafeAncestors(build, true, "build directory");
        Directory.CreateDirectory(build);
        var path = Path.Combine(build, ".sunder-native.lock");
        EnsureSafeAncestors(path, true, "build lock");
        // The OS releases this lock on process death. Never unlink the inode
        // while another process could be trying to open it.
        using var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        // Keep the parsed definitions and their input fingerprints in the same
        // synchronous read pass, before any compiler or package manager runs.
        NativeProject project;
        Dictionary<string, byte[]> generated;
        string? before;
        using (var pass = new SunderBuildReadSnapshot(token))
        {
            project = NativeProject.Load(root);
            generated = WorkerBindings.Generate(project);
            before = command == "generate" ? null : Inputs(project, token);
        }
        var package = project.Package;
        WriteBindings(project, generated, token);
        var result = new BuildResult(package.Id, package.Version, Tool.Rid, project.Generated);
        if (command == "generate") return result;

        var dev = Path.Combine(project.Distribution, DevelopmentDirectory);
        var marker = dev + DevelopmentMarker;
        var archive = Path.Combine(project.Distribution, $"{package.Id}.{package.Version}.sunderpkg");
        EnsureSafeAncestors(project.Distribution, true, "distribution directory");
        Directory.CreateDirectory(project.Distribution);
        // A previous Pack may have been interrupted between the development
        // and archive renames. Recover both before any compiler runs.
        Prepare(dev, archive);
        if (PathExists(dev + SunderPackageFormat.DevelopmentImportsSuffix))
            throw new InvalidDataException("Unexpected development imports beside this native output.");
        if (command == "pack") CheckOwned(archive, file: true);
        var compiler = new Compiler(project, token);
        await compiler.PrepareAsync(locked);
        var images = await compiler.CompileAsync();
        EnsureRegularDirectory(project.Distribution, "distribution directory");
        var stage = dev + ".stage-" + Guid.NewGuid().ToString("N");
        var compressed = archive + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(stage);
            PackageWriter.Stage(project, images, stage, token);
            var inspection = await SunderPackageArchiveInspector.InspectDevelopmentAsync(stage, token);
            RequireValid(inspection);
            result = result with { Development = dev, SourcePackageContentIdentity = inspection.SourceContentIdentity };
            if (command == "test")
            {
                var passed = await ServiceTests.RunAsync(project, images.Worker, token);
                result = result with { TestsPassed = passed };
            }
            if (command == "pack")
            {
                await SunderArchive.WriteDeterministicAsync(stage, compressed, token);
                var packed = await SunderPackageArchiveInspector.InspectArchiveAsync(compressed, token);
                RequireValid(packed);
                if (packed.SourceContentIdentity != inspection.SourceContentIdentity)
                    throw new InvalidDataException("The packed archive differs from the verified development package.");
                result = result with { Archive = archive, ArchiveSha256 = packed.ArchiveSha256 };
            }
            if (before != Inputs(project, token) || !compiler.LockUnchanged() || !Matches(project.Generated, generated))
                throw new IOException("Project inputs changed during the build. Retry using the new sources.");
            // Tests can take time. Recheck ownership before replacing any output.
            CheckOwned(dev);
            if (PathExists(dev + SunderPackageFormat.DevelopmentImportsSuffix))
                throw new IOException("Development imports changed during the build.");
            token.ThrowIfCancellationRequested();
            File.WriteAllText(stage + DevelopmentMarker, Marker);
            var outputs = new List<StagedOutput> { new(dev, stage), new(marker, stage + DevelopmentMarker) };
            if (command == "pack")
            {
                CheckOwned(archive, file: true);
                File.WriteAllText(compressed + DevelopmentMarker, Marker);
                outputs.Add(new(archive, compressed));
                outputs.Add(new(archive + DevelopmentMarker, compressed + DevelopmentMarker));
            }
            Commit([.. outputs]);
            return result;
        }
        finally
        {
            DiscardStages(dev, stage, stage + DevelopmentMarker, compressed, compressed + DevelopmentMarker);
        }
    }

    private static void RequireValid(SunderPackageArchiveValidationResult result)
    {
        if (!result.Success || result.SourceContentIdentity is null)
            throw new InvalidDataException("Package verification failed: " + string.Join(" ", result.Errors));
    }

    private static void Prepare(string path, string? archive = null)
    {
        string[] paths = archive is null ? [path, path + DevelopmentMarker]
            : [path, path + DevelopmentMarker, archive, archive + DevelopmentMarker];
        foreach (var target in paths) EnsureSafeAncestors(target, true, "generated output");
        RecoverAndCleanup(paths, entries =>
        {
            // The common journal format also supports unrelated generators.
            // Only recover complete native output/marker pairs in this project.
            if (entries.Count is not (2 or 4) || entries.Count > paths.Length)
                throw new InvalidDataException("Incomplete native output transaction.");
            for (var i = 0; i < entries.Count; i += 2)
            {
                var output = entries[i];
                var marker = entries[i + 1];
                if (!(i == 0 ? PathsEqual(output.FinalPath, path) : IsArchive(output.FinalPath)) ||
                    !PathsEqual(marker.FinalPath, output.FinalPath + DevelopmentMarker) ||
                    !PathsEqual(marker.StagedPath, output.StagedPath + DevelopmentMarker) ||
                    output.Existed && !marker.Existed)
                    throw new InvalidDataException("Invalid native output transaction paths.");
                foreach (var candidate in new[] { output.StagedPath, output.FinalPath, output.BackupPath })
                {
                    if (!PathExists(candidate)) continue;
                    if (i == 0) EnsureRegularDirectory(candidate, "generated output");
                    else EnsureRegularFile(candidate, "package archive");
                }
                foreach (var candidate in new[] { marker.StagedPath, marker.FinalPath, marker.BackupPath })
                {
                    if (!PathExists(candidate)) continue;
                    CheckMarker(candidate);
                }
                if (!PathExists(marker.FinalPath) && !PathExists(marker.BackupPath) &&
                    (marker.Existed || !PathExists(marker.StagedPath)) &&
                    (PathExists(output.FinalPath) || PathExists(output.BackupPath)))
                    throw new IOException($"Refusing to recover unowned output '{output.FinalPath}'.");
            }
        }, candidate => archive is not null && IsArchive(candidate.EndsWith(DevelopmentMarker, StringComparison.Ordinal)
            ? candidate[..^DevelopmentMarker.Length] : candidate));
        CheckOwned(path);

        // A project may have changed identity since an interrupted Pack.
        // Recovery still requires an owned, versioned sibling of sunder-dev.
        bool IsArchive(string candidate)
        {
            if (!PathsEqual(Path.GetDirectoryName(candidate)!, Path.GetDirectoryName(path)!) ||
                !candidate.EndsWith(SunderPackageFormat.Extension, StringComparison.Ordinal)) return false;
            var stem = Path.GetFileNameWithoutExtension(candidate);
            if (!ArchiveRelativePath.TryParse(stem, 255, 1, out _, out _)) return false;
            for (var dot = stem.IndexOf('.'); dot >= 0; dot = stem.IndexOf('.', dot + 1))
                if (SunderPackageNames.IsCanonicalId(stem[..dot]) && SemanticVersion.TryParse(stem[(dot + 1)..], out _))
                    return true;
            return false;
        }
    }

    private static void CheckMarker(string path)
    {
        if (!Read(path, 128).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Marker)))
            throw new IOException($"Unrecognized ownership marker: {path}");
    }

    private static void CheckOwned(string path, bool file = false)
    {
        var marker = path + DevelopmentMarker;
        EnsureSafeAncestors(path, true, "generated output");
        if (PathExists(marker)) CheckMarker(marker);
        if (!PathExists(path)) return;
        if (file) EnsureRegularFile(path, "package archive");
        else EnsureRegularDirectory(path, "generated output");
        if (!PathExists(marker)) throw new IOException($"Refusing to replace '{path}' without a sunder-native ownership marker.");
    }

    private static void WriteBindings(NativeProject project, Dictionary<string, byte[]> files, CancellationToken token)
    {
        var path = project.Generated;
        Prepare(path);
        if (Matches(path, files)) return;
        var stage = path + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(stage);
            foreach (var (name, bytes) in files)
            {
                token.ThrowIfCancellationRequested();
                File.WriteAllBytes(Path.Combine(stage, name), bytes);
            }
            File.WriteAllText(stage + DevelopmentMarker, Marker);
            CheckOwned(path);
            token.ThrowIfCancellationRequested();
            Commit(new StagedOutput(path, stage), new StagedOutput(path + DevelopmentMarker, stage + DevelopmentMarker));
        }
        finally
        {
            DiscardStages(path, stage, stage + DevelopmentMarker);
        }
    }

    private static bool Matches(string path, Dictionary<string, byte[]> files)
    {
        if (!Directory.Exists(path)) return false;
        var seen = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            EnsureRegularFile(entry, "generated binding");
            if (!files.TryGetValue(Path.GetFileName(entry), out var bytes) || new FileInfo(entry).Length != bytes.Length ||
                !Read(entry, bytes.Length).AsSpan().SequenceEqual(bytes)) return false;
            seen++;
        }
        return seen == files.Count;
    }

    internal static byte[] Read(string path, int limit) =>
        SunderRpcDescriptorFileReader.ReadStableBytes(path, limit, "native package input");

    // Compilers still own dependency discovery and incremental compilation.
    // Cargo.lock is checked separately because the first build may create it.
    private static string Inputs(NativeProject project, CancellationToken token)
    {
        var files = new List<string> { project.File(NativeProject.FileName) };
        if (project.Package.UsesRust)
        {
            files.Add(project.File("Cargo.toml"));
            foreach (var optional in new[] { "build.rs", ".cargo/config", ".cargo/config.toml" })
                if (PathExists(project.File(optional))) files.Add(project.File(optional));
        }
        if (project.Package.Worker != "rust") files.Add(project.File("CMakeLists.txt"));
        foreach (var source in new[] { "src", "tests", "assets" })
        {
            var folder = project.File(source);
            if (source == "tests" && !PathExists(folder)) continue;
            EnsureRegularDirectory(folder, "package source");
            files.AddRange(SunderArchiveFileSystem.EnumerateFiles(folder, 4096, token).Select(file => file.FullPath));
        }
        var services = project.File("src/services");
        var declarations = files.Where(path => Path.GetDirectoryName(path) == services
            && path.EndsWith(".sunder.json", StringComparison.Ordinal));
        if (!declarations.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal).SetEquals(
                project.Services.Select(service => service.Name + ".sunder.json")))
            throw new IOException("Service declarations changed during the build.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
            hash.AppendData(SHA256.HashData(Read(path, 32 << 20)));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
