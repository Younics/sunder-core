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

    internal async Task<BrowserPresentation> OpenAsync(InstalledPackageRecord expected, CancellationToken token)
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
            var destination = Path.Combine(directory, "projection");
            var inspection = expected.Provenance.SourceKind switch
            {
                InstalledPackageSourceKind.LocalArchive => await LocalBrowserProjectionStore.ExtractAsync(paths, expected, destination, token),
                InstalledPackageSourceKind.Registry => await registry.ExtractBrowserAsync(expected, manifest, destination, token),
                _ => throw new InvalidDataException("Unsupported Browser presentation source."),
            };
            if (!inspection.Success || inspection.Descriptor is not { } descriptor
                || inspection.ExtractedProjection?.Key != SunderPackageProjectionKey.App(Target.Rid)
                || descriptor.PackageId != expected.PackageId || descriptor.PackageVersion != expected.Version
                || descriptor.ManifestSha256 != PackageSensitiveCapabilityPolicy.GetManifestSha256(expected))
                throw new InvalidDataException("The Browser projection does not match the installed package.");

            await RequireCurrentAsync(expected, token);
            return new BrowserPresentation(directory, target, inspection);
        }
        catch
        {
            PackageStoreFileSystem.TryDeleteDirectory(directory);
            throw;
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

    // Bind extraction and publication to a bounded private copy. Reopening a
    // mutable source by name after checking its digest could select other bytes.
    internal static async Task CopyVerifiedAsync(string source, string destination, string expectedHash,
        bool durable, CancellationToken token)
    {
        PackageStoreFileSystem.EnsureRegularFile(source);
        await using var input = File.OpenRead(source);
        var length = input.Length;
        if (length is <= 0 or > MaxArchiveBytes)
            throw new InvalidDataException("Invalid Browser projection archive size.");
        await using var output = RuntimeOwnedFileSystem.CreateFile(destination, FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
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
        if (durable) output.Flush(flushToDisk: true);
    }

    internal static async Task<SunderPackageProjectionArchiveValidationResult> InspectAsync(
        string archivePath, string expectedHash, string destination, CancellationToken token)
    {
        var copy = Path.Combine(Path.GetDirectoryName(destination)!, "verified.zip");
        await CopyVerifiedAsync(archivePath, copy, expectedHash, durable: false, token);
        try
        {
            return await SunderPackageProjectionArchiveInspector.ExtractAndValidateAsync(
                copy, destination, SunderArchiveExtractionOptions.Default with
                {
                    MaxEntryUncompressedBytes = SunderPackageFormat.MaxBrowserFileBytes,
                    MaxTotalUncompressedBytes = SunderPackageFormat.MaxBrowserPayloadBytes
                        + 3L * SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes,
                    CancellationToken = token,
                });
        }
        finally
        {
            File.Delete(copy);
        }
    }
}

internal sealed record BrowserPresentationFile(string Name, long Size, string Sha256);

internal sealed class BrowserPresentation : IDisposable
{
    private readonly string _directory;
    private readonly Dictionary<string, (ArchiveRelativePath Path, BrowserPresentationFile File)> _payload = new(StringComparer.Ordinal);
    private bool _disposed;

    internal BrowserPresentation(string directory, SunderPackageTargetManifest target, SunderPackageProjectionArchiveValidationResult inspection)
    {
        _directory = directory;
        Target = target;
        Identity = inspection.Descriptor!.ProjectionSha256!;
        var index = inspection.ContentIndex!.Files!.ToDictionary(entry => entry!.Path!, StringComparer.Ordinal);
        var plan = SunderPackageTargetResolver.CreateProjectionPlan(BrowserPresentationSource.Target, inspection.ExtractedProjection!.PayloadPaths);
        foreach (var file in plan.Files)
        {
            var entry = index[file.PhysicalPath.ToString()]!;
            var name = file.LogicalPath.ToString();
            _payload.Add(name, (file.PhysicalPath, new(name, entry.Size, entry.Sha256!)));
        }
        Files = Array.AsReadOnly(_payload.Values.Select(value => value.File).ToArray());
    }

    internal string Identity { get; }
    internal SunderPackageTargetManifest Target { get; }
    internal IReadOnlyList<BrowserPresentationFile> Files { get; }

    // Resolve only logical names in the verified Browser plan. Never interpret
    // a caller's input as a filesystem path or expose archive metadata.
    internal async Task<byte[]> ReadAsync(string name, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        if (!_payload.TryGetValue(name, out var item))
            throw new InvalidDataException("Unknown Browser presentation file.");
        var path = item.Path.ToPlatformPath(Path.Combine(_directory, "projection"));
        PackageStorePathGuard.EnsureSafe(path, _directory);
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(_directory, path);
        await using var stream = File.OpenRead(path);
        if (stream.Length != item.File.Size || stream.Length > SunderPackageFormat.MaxBrowserFileBytes)
            throw new InvalidDataException("Unexpected Browser file length.");
        var bytes = new byte[checked((int)item.File.Size)];
        await stream.ReadExactlyAsync(bytes, token);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != item.File.Sha256)
            throw new InvalidDataException("Browser file verification failed.");
        return bytes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PackageStoreFileSystem.TryDeleteDirectory(_directory);
    }
}
