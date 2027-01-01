using System.Security.Cryptography;
using Sunder.Package.Format;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

// Uploads expire after installation. Keep the Browser projection outside the
// native package tree. The installed catalog is the sole reference.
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
