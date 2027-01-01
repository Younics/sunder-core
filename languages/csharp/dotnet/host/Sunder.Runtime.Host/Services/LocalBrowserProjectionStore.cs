using System.Security.Cryptography;
using Sunder.Package.Format;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

// Uploads expire after installation. Retain V2 projection archives and V3
// objects outside the native package tree. Only the installed catalog keeps
// files alive, including for disabled packages.
internal static class LocalBrowserProjectionStore
{
    private const string StagedFile = "browser.zip";

    internal static async Task<string> StageRegistryAsync(RuntimePackagePaths paths, string directory,
        RegistryBrowserInput browser, CancellationToken token)
    {
        PackageStorePathGuard.EnsureSafe(directory, paths.StagingRootPath);
        RuntimeOwnedFileSystem.CreateDirectory(directory);
        await using var output = BrowserPresentationSource.CreateCopy(Path.Combine(directory, StagedFile));
        await BrowserPresentationSource.CopyVerifiedAsync(browser.Upload.FilePath, output, browser.Artifact.Sha256, token);
        return browser.Artifact.Sha256;
    }

    internal static async Task<string> StageAsync(
        RuntimePackagePaths paths,
        string directory,
        string sourceDirectory,
        SunderPackageManifest manifest,
        SunderPackageContentIndex index,
        string sourceArchiveSha256,
        CancellationToken token)
    {
        PackageStorePathGuard.EnsureSafe(directory, paths.StagingRootPath);
        RuntimeOwnedFileSystem.CreateDirectory(directory);
        var file = Path.Combine(directory, StagedFile);
        await SunderPackageProjectionArchiveWriter.WriteAsync(
            sourceDirectory, manifest, index, sourceArchiveSha256,
            SunderPackageProjectionKey.App(SunderPackageFormat.BrowserRid), file, token);
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }

    internal static async Task PublishAsync(RuntimePackagePaths paths, PreparedPackageArchiveMutation archive)
    {
        if (archive.Manifest.Ui is not null)
        {
            await PublishObjectsAsync(paths, archive);
            return;
        }
        var hash = archive.InstalledRecord.LocalBrowserArchiveSha256;
        if (hash is null && archive.BrowserStagingDirectory is null) return;
        if (!PackageSensitiveCapabilityPolicy.IsSha256(hash) || archive.BrowserStagingDirectory is null)
            throw new InvalidDataException("Incomplete staged Browser projection.");

        var staged = Path.Combine(archive.BrowserStagingDirectory, StagedFile);
        PackageStorePathGuard.EnsureSafe(staged, paths.StagingRootPath);
        var verified = Path.Combine(archive.BrowserStagingDirectory, "verified.zip");
        await using (var output = BrowserPresentationSource.CreateCopy(verified))
        {
            await BrowserPresentationSource.CopyVerifiedAsync(staged, output, hash!, CancellationToken.None);
            output.Flush(flushToDisk: true);
        }

        var root = paths.LocalBrowserProjectionRootPath;
        var destination = Path.Combine(root, hash + ".zip");
        PackageStorePathGuard.EnsureSafe(destination, paths.RootPath);
        DurableJsonDocument.CreateDirectory(root);
        // Reinstalling identical verified bytes can also repair a damaged file.
        // The catalog writer holds the exclusive store lease through this move.
        DurableJsonDocument.MoveFile(verified, destination, overwrite: true);
        DurableJsonDocument.SyncDirectory(root);
        DurableJsonDocument.SyncDirectory(archive.BrowserStagingDirectory);
    }

    internal static IEnumerable<InstalledPackageContentRecord> Objects(InstalledPackageRecord package)
        => package.ContentInventory.Where(row => row.Path == SunderUiInventory.ObjectRoot + row.Sha256);

    internal static void StageObject(RuntimePackagePaths paths, string directory, string digest, ReadOnlyMemory<byte> bytes)
    {
        if (!PackageSensitiveCapabilityPolicy.IsSha256(digest))
            throw new InvalidDataException("Invalid staged UI object identity.");
        PackageStorePathGuard.EnsureSafe(directory, paths.StagingRootPath);
        if (!Directory.Exists(directory)) RuntimeOwnedFileSystem.CreateDirectory(directory);
        using var output = RuntimeOwnedFileSystem.CreateFile(Path.Combine(directory, digest), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan);
        output.Write(bytes.Span);
    }

    internal static string ObjectPath(RuntimePackagePaths paths, string digest)
    {
        if (!PackageSensitiveCapabilityPolicy.IsSha256(digest))
            throw new InvalidDataException("Invalid portable UI object identity.");
        var file = Path.Combine(paths.LocalBrowserProjectionRootPath, digest + ".ui");
        PackageStorePathGuard.EnsureSafe(file, paths.RootPath);
        return file;
    }

    internal static FileStream OpenObject(RuntimePackagePaths paths, string digest)
        => OpenFile(paths, ObjectPath(paths, digest));

    private static FileStream OpenFile(RuntimePackagePaths paths, string file)
    {
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, file);
        return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    internal static IEnumerable<(string Sha256, long Size, Func<Stream> Open)> InstalledObjects(
        RuntimePackagePaths paths, InstalledPackageRecord package,
        IReadOnlyDictionary<InstalledPackageContentRecord, string>? replacements)
    {
        foreach (var row in Objects(package))
            yield return (row.Sha256, row.Size, () =>
            {
                if (replacements is null || !replacements.TryGetValue(row, out var file)) return OpenObject(paths, row.Sha256);
                PackageStorePathGuard.EnsureSafe(file, paths.StagingRootPath);
                return OpenFile(paths, file);
            });
    }

    internal static async Task<bool> IsDamagedAsync(RuntimePackagePaths paths, InstalledPackageContentRecord row,
        CancellationToken token)
    {
        var path = ObjectPath(paths, row.Sha256);
        if (!File.Exists(path)) return true;
        await using var file = OpenFile(paths, path);
        return !await MatchesAsync(file, row, token);
    }

    private static async Task<bool> MatchesAsync(FileStream file, InstalledPackageContentRecord row,
        CancellationToken token = default)
        => file.Length == row.Size && Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) == row.Sha256;

    // The catalog writer holds the exclusive store lease. Never change a
    // referenced object in place. A repair can replace a damaged copy only
    // with freshly verified bytes for that same digest.
    private static async Task PublishObjectsAsync(RuntimePackagePaths paths, PreparedPackageArchiveMutation archive)
    {
        var stage = archive.BrowserStagingDirectory ?? throw new InvalidDataException("Missing staged UI objects.");
        PackageStorePathGuard.EnsureSafe(stage, paths.StagingRootPath);
        var root = paths.LocalBrowserProjectionRootPath;
        PackageStorePathGuard.EnsureSafe(root, paths.RootPath);
        DurableJsonDocument.CreateDirectory(root);
        var rows = Objects(archive.InstalledRecord).ToArray();
        if (rows.Length == 0 || Directory.EnumerateFileSystemEntries(stage).Take(rows.Length + 1).Count() != rows.Length)
            throw new InvalidDataException("Staged UI object inventory changed.");
        foreach (var row in rows)
        {
            var destination = ObjectPath(paths, row.Sha256);
            var source = Path.Combine(stage, row.Sha256);
            PackageStorePathGuard.EnsureNotReparsePoint(source);
            RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, source);
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (!await MatchesAsync(input, row))
                    throw new InvalidDataException("Staged UI object changed before publication.");
                if (File.Exists(destination))
                {
                    await using var retained = OpenFile(paths, destination);
                    if (await MatchesAsync(retained, row)) continue;
                }
                input.Flush(flushToDisk: true);
            }
            DurableJsonDocument.MoveFile(source, destination, overwrite: true);
        }
        DurableJsonDocument.SyncDirectory(root);
        DurableJsonDocument.SyncDirectory(stage);
    }

    internal static async Task<SunderBrowserProjection> ReadAsync(
        RuntimePackagePaths paths, InstalledPackageStore store, InstalledPackageRecord package, string copy, CancellationToken token)
    {
        var hash = package.LocalBrowserArchiveSha256;
        if (!PackageSensitiveCapabilityPolicy.IsSha256(hash))
            throw new InvalidDataException("Reinstall the package to restore its Browser presentation.");
        var file = Path.Combine(paths.LocalBrowserProjectionRootPath, hash + ".zip");
        await using var stream = BrowserPresentationSource.CreateCopy(copy);
        // Windows cannot reliably replace a destination with open readers,
        // even with delete sharing. Release the lease before decoding the ZIP.
        using (await store.OpenReadAsync(token))
        {
            PackageStorePathGuard.EnsureSafe(file, paths.RootPath);
            if (!File.Exists(file))
                throw new InvalidDataException("Reinstall the package to restore its missing Browser presentation.");
            RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, file);
            await BrowserPresentationSource.CopyVerifiedAsync(file, stream, hash!, token);
        }
        var result = await SunderPackageProjectionArchiveInspector.ReadBrowserAsync(stream, token);
        var source = package.Provenance.SourceKind == Sunder.Runtime.Contracts.InstalledPackageSourceKind.Registry
            ? package.RegistryBrowserSourceArchiveSha256 : package.Provenance.SourceIdentity;
        if (result.Descriptor.SourceArchiveSha256 != source)
            throw new InvalidDataException("The Browser projection does not match the installed source archive.");
        return result;
    }

    internal static void CollectGarbage(
        RuntimePackagePaths paths, IReadOnlyList<InstalledPackageRecord> installed, CancellationToken token)
    {
        var root = paths.LocalBrowserProjectionRootPath;
        PackageStorePathGuard.EnsureSafe(root, paths.RootPath);
        if (!Directory.Exists(root)) return;
        var referenced = installed.Where(package => package.LocalBrowserArchiveSha256 is not null)
            .Select(package => package.LocalBrowserArchiveSha256 + ".zip").ToHashSet(StringComparer.Ordinal);
        referenced.UnionWith(installed.SelectMany(Objects).Select(row => row.Sha256 + ".ui"));
        foreach (var path in Directory.EnumerateFiles(root))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!RuntimeStateDescriptor.IsLocalBrowserProjectionFile(name) || referenced.Contains(name)) continue;
            PackageStorePathGuard.EnsureSafe(path, root);
            RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, path);
            try { DurableJsonDocument.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Retry unreferenced files at the next startup.
            }
        }
    }
}
