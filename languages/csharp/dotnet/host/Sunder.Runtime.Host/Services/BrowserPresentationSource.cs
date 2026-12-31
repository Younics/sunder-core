using System.Security.Cryptography;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

// This is the Host's source of verified files. Opening a source does not
// authorize a caller or establish a package session.
internal sealed class BrowserPresentationSource(
    RuntimePackagePaths paths, InstalledPackageStore store, RegistryPackageArtifactDownloader registry)
{
    internal static readonly SunderPackageTargetKey Target = new(SunderPackageFormat.AppHostRole, SunderPackageFormat.BrowserRid);
    // Allow the three bounded metadata documents and ZIP overhead.
    internal const long MaxArchiveBytes = SunderPackageFormat.MaxBrowserPayloadBytes + 4L * 1024 * 1024;

    internal async Task<SunderBrowserProjection> OpenAsync(InstalledPackageRecord expected, CancellationToken token)
    {
        await RequireCurrentAsync(expected, token);
        var manifest = await InstalledPackageProjection.VerifyRetainedManifestAsync(expected, token);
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
            var projection = expected.Provenance.SourceKind switch
            {
                InstalledPackageSourceKind.LocalArchive => await LocalBrowserProjectionStore.ReadAsync(paths, expected, copy, token),
                InstalledPackageSourceKind.Registry => await registry.ReadBrowserAsync(expected, manifest, copy, token),
                _ => throw new InvalidDataException("Unsupported Browser presentation source."),
            };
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
        await using var input = File.OpenRead(source);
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
