using System.Security.Cryptography;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

// This is the Host's source of verified files. Opening a source does not
// authorize a caller or establish a package session.
internal sealed class BrowserPresentationSource(RuntimePackagePaths paths, InstalledPackageStore store)
{
    internal static readonly SunderPackageTargetKey Target = new(SunderPackageFormat.AppHostRole, SunderPackageFormat.BrowserRid);
    // Allow the three bounded metadata documents and ZIP overhead.
    internal const long MaxArchiveBytes = SunderPackageFormat.MaxBrowserPayloadBytes + 4L * 1024 * 1024;

    internal async Task<SunderUiInventory> InventoryAsync(CompanionBrowserAccess.Admission package, SunderUiDeclaration ui,
        CancellationToken token)
    {
        var files = package.Installed is { } installed
            ? installed.ContentInventory.Select(row => new SunderPackageContentIndexEntry(row.Path, row.Sha256, row.Size))
            : package.Source.ContentIndex!.Files!;
        var rows = SunderUiInventory.ValidateIndex(ui.InventorySha256,
            files.Where(row => row.Path!.StartsWith("ui/", StringComparison.Ordinal)), token);
        var size = checked((int)rows[SunderUiInventory.InventoryPath].Size);
        var bytes = await ReadVerifiedAsync(package, SunderUiInventory.InventoryPath, size, ui.InventorySha256, token);
        return SunderUiInventory.FromIndex(bytes, rows);
    }

    internal Task<byte[]> ObjectAsync(CompanionBrowserAccess.Admission package, RuntimeBrowserFile file, CancellationToken token)
    {
        if (!PackageSensitiveCapabilityPolicy.IsSha256(file.Sha256) || file.Size <= 0 || file.Size > SunderPackageFormat.MaxBrowserFileBytes)
            throw new InvalidDataException("Invalid portable UI object.");
        return ReadVerifiedAsync(package, SunderUiInventory.ObjectRoot + file.Sha256, file.Size, file.Sha256, token);
    }

    // The selected logical name never becomes a path. Hold a shared catalog
    // lease only during the file read; the caller checks admission again
    // before sharing these immutable bytes with any client.
    private async Task<byte[]> ReadVerifiedAsync(CompanionBrowserAccess.Admission package, string relative, int size,
        string digest, CancellationToken token)
    {
        byte[] bytes;
        using (package.Installed is null ? null : await store.OpenReadAsync(token))
        {
            await using var input = OpenSource();
            if (input.Length != size) throw new InvalidDataException("Portable UI object size changed.");
            bytes = new byte[size];
            await input.ReadExactlyAsync(bytes, token);
            if (input.Length != size) throw new InvalidDataException("Portable UI object changed during transfer.");
        }
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
            throw new InvalidDataException("Portable UI object failed verification.");
        return bytes;

        FileStream OpenSource()
        {
            if (package.Installed is { } installed && relative != SunderUiInventory.InventoryPath)
            {
                if (!installed.ContentInventory.Contains(new InstalledPackageContentRecord(relative, digest, size)))
                    throw new InvalidDataException("The selected release does not contain this UI object.");
                return LocalBrowserProjectionStore.OpenObject(paths, digest);
            }
            // Inventories stay with the release. Development snapshots keep
            // their own objects in the pinned session directory.
            var root = package.Installed?.InstallPath ?? package.Source.SnapshotFolder ?? throw CompanionBrowserAccess.Stale();
            var path = ArchiveRelativePath.Parse(relative).ToPlatformPath(root);
            PackageStorePathGuard.EnsureSafe(path, package.Installed is null ? root : paths.RootPath);
            PackageStoreFileSystem.EnsureRegularFile(path);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
    }

    internal async Task<SunderBrowserProjection> OpenAsync(InstalledPackageRecord expected, CancellationToken token)
    {
        await RequireCurrentAsync(expected, token);
        var manifest = await store.VerifyRetainedManifestAsync(expected, token);
        if (manifest.ManifestVersion != SunderPackageFormat.BrowserManifestVersion
            || !SunderPackageTargetResolver.TryResolveTarget(manifest, Target, out var target)
            || target?.Kind != SunderPackageFormat.BrowserTargetKind)
            throw new InvalidDataException("The installed package has no Browser presentation.");

        var directory = paths.CreateStagingPath();
        PackageStorePathGuard.EnsureSafe(directory, paths.RootPath);
        RuntimeOwnedFileSystem.CreateDirectory(directory);
        try
        {
            var copy = Path.Combine(directory, "verified.zip");
            if (expected.Provenance.SourceKind is not (InstalledPackageSourceKind.LocalArchive or InstalledPackageSourceKind.Registry))
                throw new InvalidDataException("Unsupported Browser presentation source.");
            var projection = await LocalBrowserProjectionStore.ReadAsync(paths, store, expected, copy, token);
            var descriptor = projection.Descriptor;
            if (descriptor.PackageId != expected.PackageId || descriptor.PackageVersion != expected.Version
                || descriptor.ManifestSha256 != PackageSensitiveCapabilityPolicy.GetManifestSha256(expected))
                throw new InvalidDataException("The Browser projection does not match the installed package.");

            await RequireCurrentAsync(expected, token);
            return projection;
        }
        finally
        {
            PackageStoreFileSystem.TryDeleteDirectory(directory);
        }
    }

    private async Task RequireCurrentAsync(InstalledPackageRecord expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // CatalogBindingsEqual deliberately ignores renewable policy. A denial
        // can arrive without a version change or a change to IsEnabled.
        if (!expected.IsEnabled || expected.AcquiredTargets is null || expected.Policy?.IsBlocked == true
            || await store.GetAsync(expected.PackageId, token) is not { } current
            || current.Policy?.IsBlocked == true
            || !PackageStorePolicy.CatalogBindingsEqual([expected], [current]))
            throw new InvalidDataException("The installed package is unavailable or has changed.");
    }

    // Keep the private copy open from the digest check through the last ZIP
    // read so a replacement at either path cannot change the bytes in use.
    internal static FileStream CreateCopy(string path)
        => RuntimeOwnedFileSystem.CreateFile(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous);

    internal static async Task CopyVerifiedAsync(string source, FileStream output, string expectedHash, CancellationToken token)
    {
        PackageStoreFileSystem.EnsureRegularFile(source);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = input.Length;
        if (length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("Invalid Browser projection archive size.");
        var buffer = new byte[81920];
        while (output.Position < length)
        {
            var chunk = buffer.AsMemory(0, (int)Math.Min(length - output.Position, buffer.Length));
            await input.ReadExactlyAsync(chunk, token);
            await output.WriteAsync(chunk, token);
        }
        output.Position = 0;
        if (input.Length != length || Convert.ToHexStringLower(await SHA256.HashDataAsync(output, token)) != expectedHash)
            throw new InvalidDataException("Staged Browser projection changed before use.");
        output.Position = 0;
    }

    internal static async Task<SunderBrowserProjection> InspectAsync(
        string archivePath, string expectedHash, string copy, CancellationToken token)
    {
        await using var stream = CreateCopy(copy);
        await CopyVerifiedAsync(archivePath, stream, expectedHash, token);
        return await SunderPackageProjectionArchiveInspector.ReadBrowserAsync(stream, token);
    }
}
