using Sunder.Runtime.LocalState;

namespace Sunder.Companions;

internal sealed partial class NativeCompanionProfiles
{
    private readonly SemaphoreSlim _assetWrites = new(1, 1);

    // The profile directory is already private to this user. Never turn a
    // manifest path into a path on the companion or load code from this tree.
    private string AssetDirectory(RememberedHost host)
    {
        var path = Path.Combine(appRoot, "companions", $"views-{host.Profile.Host.Id:N}-{host.Profile.DeviceId:N}");
        RuntimeOwnedFileSystem.ValidateNoReparsePointAncestors(path);
        return path;
    }

    public Task<byte[]?> ReadAsync(RememberedHost host, string digest, int size, CancellationToken token)
        => Task.Run<byte[]?>(() =>
        {
            if (!CompanionBrowserRules.Hash(digest) || size is < 0 or > CompanionBrowserRules.MaxFileBytes) return null;
            var directory = AssetDirectory(host);
            var path = Path.Combine(directory, digest);
            if (!File.Exists(path)) return null;
            RuntimeOwnedFileSystem.ValidateMutableDirectory(appRoot, directory);
            RuntimeOwnedFileSystem.ValidateMutableRegularFile(directory, path);
            using var input = File.OpenRead(path);
            if (input.Length != size) return null;
            var bytes = new byte[size];
            input.ReadExactly(bytes);
            return bytes;
        }, token);

    public async Task SaveAsync(RememberedHost host, string digest, byte[] data, CancellationToken token)
    {
        // Menu artwork and presentation downloads run concurrently. Queue their
        // writes here: the exclusive profile lease rejects competing opens.
        await _assetWrites.WaitAsync(token).ConfigureAwait(false);
        try { await SaveFileAsync(host, digest, data, token).ConfigureAwait(false); }
        finally { _assetWrites.Release(); }
    }

    private Task SaveFileAsync(RememberedHost host, string digest, byte[] data, CancellationToken token)
        => Task.Run(() =>
        {
            if (!CompanionBrowserRules.Hash(digest) || data.Length > CompanionBrowserRules.MaxFileBytes) return;
            var directory = AssetDirectory(host);
            RuntimeOwnedFileSystem.CreateDirectory(directory);
            RuntimeOwnedFileSystem.ValidateMutableDirectory(appRoot, directory);
            var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            using (var stream = RuntimeOwnedFileSystem.CreateFile(temp, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
            {
                try { stream.Write(data); }
                catch { stream.Dispose(); File.Delete(temp); throw; }
            }
            try
            {
                token.ThrowIfCancellationRequested();
                // Serialize publication with forgetting this pairing. Don't
                // hold the profile lease while copying large files.
                using var file = new CompanionStateFile(appRoot, "profiles");
                Find(Read(file), host);
                var entries = new DirectoryInfo(directory).EnumerateFiles()
                    .Where(f => f.Name != digest && CompanionBrowserRules.Hash(f.Name))
                    .Take(ICompanionAssetStore.MaxEntries + 1).OrderBy(f => f.LastWriteTimeUtc).ToArray();
                if (entries.Length > ICompanionAssetStore.MaxEntries) return;
                var total = entries.Sum(f => f.Length) + data.Length;
                for (var i = 0; entries.Length - i >= ICompanionAssetStore.MaxEntries || total > ICompanionAssetStore.MaxBytes; i++)
                {
                    var oldest = entries[i];
                    RuntimeOwnedFileSystem.ValidateMutableRegularFile(directory, oldest.FullName);
                    total -= oldest.Length;
                    oldest.Delete();
                }
                RuntimeOwnedFileSystem.ValidateMutableRegularFile(directory, temp);
                File.Move(temp, Path.Combine(directory, digest), overwrite: true);
            }
            finally { File.Delete(temp); }
        }, token);

    private void ForgetAssets(RememberedHost host)
    {
        try
        {
            var directory = AssetDirectory(host);
            if (!Directory.Exists(directory)) return;
            RuntimeOwnedFileSystem.ValidateMutableDirectory(appRoot, directory);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                RuntimeOwnedFileSystem.ValidateMutableRegularFile(directory, file);
                File.Delete(file);
            }
            Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A locked cache file must not prevent removing a saved key.
        }
    }
}
