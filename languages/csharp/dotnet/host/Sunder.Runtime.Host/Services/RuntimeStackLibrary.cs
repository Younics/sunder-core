using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using static Sunder.Runtime.Host.Services.RuntimeStackImportSupport;

namespace Sunder.Runtime.Host.Services;

// The index is for browsing. Setup always goes through a new hash-checked
// transfer and the same archive reader as a local Stack import.
internal sealed record SavedStack(string Id, string Name, string Sha256, long Bytes, Guid Revision,
    int Packages, int Fragments, long? MarketplaceRevision);

internal sealed class RuntimeStackLibrary(RuntimePackagePaths paths, RuntimeContentTransferStore transfers) : IDisposable
{
    private const int MaxEntries = RuntimeStackLibrarySnapshot.MaximumItems;
    private const long MaxBytes = 1024L * 1024 * 1024;
    private readonly string _root = Path.Combine(paths.RootPath, RuntimeStateDescriptor.StackLibraryDirectory);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed record Inventory(int Version, SavedStack[] Items);
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 5,
    };

    private string Index => Path.Combine(_root, "index.json");
    private string FilePath(SavedStack item) => Path.Combine(_root, item.Sha256 + SunderStackFormat.Extension);

    internal async Task<SavedStack[]> ListAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await ReadAsync(token); }
        finally { _gate.Release(); }
    }

    private async Task<SavedStack[]> ReadAsync(CancellationToken token)
    {
        PackageStorePathGuard.EnsureSafe(Index, paths.RootPath);
        if (!Directory.Exists(_root)) return [];
        RuntimeOwnedFileSystem.ValidateMutableDirectory(paths.RootPath, _root);
        if (!File.Exists(Index)) return [];
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, Index);
        await using var file = File.OpenRead(Index);
        if (file.Length is <= 0 or > 512 * 1024) throw Invalid();
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        if (JsonSerializer.Deserialize<Inventory>(bytes, Json) is not { Version: 1, Items: { Length: <= MaxEntries } items }
            || items.Any(s => s is null || !CompanionManagementRules.StackId(s.Id) || !CompanionBrowserRules.Hash(s.Sha256)
                || !CompanionPackageRules.ValidLabel(s.Name) || string.IsNullOrWhiteSpace(s.Name) || s.Revision == Guid.Empty
                || s.Bytes is <= 0 or > RuntimeContentTransferStore.MaxStackUploadBytes
                || s.Packages < 0 || s.Fragments < 0 || s.MarketplaceRevision <= 0)
            || items.Sum(s => s.Bytes) > MaxBytes || items.DistinctBy(s => s.Id).Count() != items.Length
            || items.DistinctBy(s => s.Sha256).Count() != items.Length)
            throw Invalid();
        return items;
    }

    internal async Task<SavedStack> FindAsync(string id, CancellationToken token)
        => (await ListAsync(token)).SingleOrDefault(s => s.Id == id) ?? throw Invalid();

    private async Task CheckAsync(SavedStack expected, CancellationToken token)
    {
        if (!(await ReadAsync(token)).Contains(expected)) throw Invalid();
        var file = FilePath(expected);
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, file);
        if (new FileInfo(file).Length != expected.Bytes) throw Invalid();
    }

    internal async Task<ContentUploadDescriptor> UploadAsync(SavedStack expected, long generation, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await CheckAsync(expected, token);
            await using var source = File.OpenRead(FilePath(expected));
            var upload = await transfers.CreateUploadAsync(RuntimeUploadKind.Stack, source, expected.Bytes, expected.Sha256,
                null, "application/vnd.sunder.stack", generation, token);
            if (upload.Length == expected.Bytes) return upload;
            transfers.DiscardUpload(upload.UploadId);
            throw Invalid();
        }
        finally { _gate.Release(); }
    }

    internal async Task<SunderStackManifest> InspectAsync(SavedStack expected, long generation, CancellationToken token)
    {
        var upload = await UploadAsync(expected, generation, token);
        var lease = transfers.AcquireUpload(upload.UploadId, RuntimeUploadKind.Stack, generation, consume: true) ?? throw Invalid();
        try { return await InspectAsync(lease, expected.Id, token); }
        finally { transfers.ReleaseUpload(lease); }
    }

    private static async Task<SunderStackManifest> InspectAsync(RuntimeUploadLease lease, string id, CancellationToken token)
    {
        var staging = CreateStagingPath();
        try
        {
            var result = await SunderStackArchiveInspector.ExtractAndValidateAsync(lease.FilePath, staging, token);
            if (!result.Success || result.Manifest is not { } manifest || manifest.StackId != id) throw Invalid();
            return manifest;
        }
        catch (InvalidDataException) { throw Invalid(); }
        finally { TryDeleteDirectory(staging); }
    }

    // Only a consumed Runtime transfer can be published. Do not replace an
    // existing Stack on a stale review or on a concurrent same-ID export.
    internal async Task<SavedStack> SaveAsync(RuntimeUploadLease lease, string id, long? marketplaceRevision, CancellationToken token)
    {
        if (!CompanionManagementRules.StackId(id) || !CompanionBrowserRules.Hash(lease.ContentHash)
            || lease.Length is <= 0 or > RuntimeContentTransferStore.MaxStackUploadBytes || marketplaceRevision <= 0) throw Invalid();
        PackageStorePathGuard.EnsureSafe(lease.FilePath, paths.TransferRootPath);
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, lease.FilePath);
        await _gate.WaitAsync(token);
        try
        {
            var items = await ReadAsync(token);
            if (items.Length >= MaxEntries || items.Any(s => s.Id == id) || items.Sum(s => s.Bytes) + lease.Length > MaxBytes)
                throw Invalid();
            var manifest = await InspectAsync(lease, id, token);
            var item = new SavedStack(id, CompanionMarketplace.Name(manifest.Name, id), lease.ContentHash, lease.Length,
                Guid.NewGuid(), manifest.Packages?.Count ?? 0, manifest.Fragments?.Count ?? 0, marketplaceRevision);
            if (!Directory.Exists(_root)) DurableJsonDocument.CreateDirectory(_root);
            RuntimeOwnedFileSystem.ValidateMutableDirectory(paths.RootPath, _root);
            var destination = FilePath(item);
            PackageStorePathGuard.EnsureSafe(destination, _root);
            // A crash before committing the index can leave this exact object.
            if (File.Exists(destination)) await VerifyAsync(item, destination, token);
            else
            {
                await VerifyAsync(item, lease.FilePath, token);
                token.ThrowIfCancellationRequested();
                DurableJsonDocument.MoveFile(lease.FilePath, destination, overwrite: false);
            }
            DurableJsonDocument.SyncDirectory(_root);
            await DurableJsonDocument.WriteAsync(Index, new Inventory(1, [item, .. items]), Json, CancellationToken.None);
            return item;
        }
        finally { _gate.Release(); }
    }

    internal async Task RemoveAsync(SavedStack expected, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var items = await ReadAsync(token);
            if (!items.Contains(expected)) throw Invalid();
            var file = FilePath(expected);
            await VerifyAsync(expected, file, token);
            await DurableJsonDocument.WriteAsync(Index, new Inventory(1, items.Where(s => s != expected).ToArray()), Json, token);
            DurableJsonDocument.Delete(file);
        }
        finally { _gate.Release(); }
    }

    private async Task VerifyAsync(SavedStack expected, string path, CancellationToken token)
    {
        RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, path);
        if (new FileInfo(path).Length != expected.Bytes || await ComputeHashAsync(path, token) != expected.Sha256) throw Invalid();
    }

    public void Dispose() => _gate.Dispose();
    private static RuntimeConflictException Invalid() => new("The Stack library or selected archive has changed.");
}
