using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal sealed class ShellNavigationStore(RuntimePackagePaths paths, RuntimeEventStreamService events) : IDisposable
{
    private const int FormatVersion = 1;
    private const int RetryWindow = 64;
    // Both API requests and stored selections use the same closed schema.
    // In particular, an omitted expectedRevision must never initialize a profile.
    internal const int MaxBytes = 32 * 1024;
    internal static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8,
    };
    private readonly string _path = Path.Combine(paths.RootPath, RuntimeStateDescriptor.ShellNavigationFile);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<RuntimeShellNavigationUpdate> _recent = [];
    private Document? _state;

    public async Task<RuntimeShellNavigationSnapshot> GetAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            return Snapshot(_state ??= Load());
        }
        finally { _gate.Release(); }
    }

    public async Task<RuntimeShellNavigationCommit> UpdateAsync(RuntimeShellNavigationUpdate update, CancellationToken token)
    {
        if (update.RuntimeInstanceId == Guid.Empty || update.ExpectedRevision < 0
            || update.MutationId == Guid.Empty || !IsValid(update.Navigation))
            throw new RuntimeValidationException("Invalid shell navigation update.");

        await _gate.WaitAsync(token);
        try
        {
            var current = _state ??= Load();
            if (update.RuntimeInstanceId != events.RuntimeInstanceId)
                throw new RuntimeStaleGenerationException("Read shell navigation from the current Runtime before updating it.");

            // Only this Runtime accepts its updates. Once a receipt expires, its
            // original expected revision still prevents the change being applied twice.
            var prior = _recent.FirstOrDefault(item => item.MutationId == update.MutationId);
            if (prior is not null)
            {
                if (prior != update) throw new Conflict(Snapshot(current));
                return new(update.MutationId, prior.ExpectedRevision + 1, Snapshot(current));
            }
            if (update.ExpectedRevision != current.Revision || update.MutationId == current.LastMutationId)
                throw new Conflict(Snapshot(current));

            if (current.Revision == long.MaxValue)
                throw new RuntimeUnavailableException("Shell navigation has exhausted its revision range.");
            var next = new Document(FormatVersion, current.Revision + 1, update.MutationId, update.Navigation);
            RuntimeOwnedFileSystem.ValidateNoReparsePointAncestors(_path);
            RuntimeOwnedFileSystem.CreateDirectory(paths.CatalogRootPath);
            RuntimeOwnedFileSystem.ValidateMutableDirectory(paths.RootPath, paths.CatalogRootPath);
            try
            {
                await DurableJsonDocument.WriteAsync(_path, next, Json, token);
            }
            catch (DurableWriteIndeterminateException exception)
            {
                // Rename succeeded. Force a fresh read even though durability
                // couldn't be confirmed; never overwrite it from the old revision.
                _state = null;
                events.PublishShellNavigationChanged();
                throw new RuntimeUnavailableException("Read shell navigation again to reconcile the update.", exception);
            }

            _state = next;
            if (_recent.Count == RetryWindow) _recent.Dequeue();
            _recent.Enqueue(update);
            events.PublishShellNavigationChanged();
            return new(update.MutationId, next.Revision, Snapshot(next));
        }
        finally { _gate.Release(); }
    }

    // Called under the writer gate: the cursor cannot skip a subsequent commit.
    private RuntimeShellNavigationSnapshot Snapshot(Document state)
        => events.Capture(sequence => new RuntimeShellNavigationSnapshot(
            events.RuntimeInstanceId, sequence, state.Revision, state.LastMutationId, state.Navigation));

    private Document Load()
    {
        RuntimeOwnedFileSystem.ValidateNoReparsePointAncestors(_path);
        // Only an absent document is an empty profile. Access failures or a
        // damaged document must not let a writer silently start from zero.
        try { _ = File.GetAttributes(_path); }
        catch (FileNotFoundException) { return Empty(); }
        catch (DirectoryNotFoundException) { return Empty(); }
        try
        {
            RuntimeOwnedFileSystem.ValidateMutableRegularFile(paths.RootPath, _path);
            using var file = File.OpenRead(_path);
            if (file.Length <= MaxBytes
                && JsonSerializer.Deserialize<Document>(file, Json) is
                    { Version: FormatVersion, Revision: > 0, LastMutationId: { } id } state
                && id != Guid.Empty && IsValid(state.Navigation))
                return state;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Invalid shell navigation document.", exception);
        }
        throw new InvalidDataException("Unsupported shell navigation document.");
    }

    private static Document Empty() => new(FormatVersion, 0, null, new());

    private static bool IsValid(RuntimeShellNavigation? navigation)
    {
        if (navigation is null || navigation is { Middle: not null, ClosedMiddle: not null }) return false;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { navigation.LeftTop, navigation.Middle, navigation.RightTop,
                                     navigation.LeftBottom, navigation.RightBottom })
        {
            if (view is not null && (!ValidView(view) || !ids.Add(view.ViewId))) return false;
        }
        return (navigation.PrimaryViewId is null || ids.Contains(navigation.PrimaryViewId))
            && (navigation.ClosedMiddle is not { } closed || ValidView(closed) && !ids.Contains(closed.ViewId));

        static bool ValidView(RuntimeShellView view) => ValidId(view.PackageId) && ValidId(view.ViewId);
        static bool ValidId(string? id) => id is { Length: > 0 and <= 256 }
            && id.Trim() == id && !id.Any(char.IsControl);
    }

    public void Dispose() => _gate.Dispose();

    private sealed record Document(int Version, long Revision, Guid? LastMutationId, RuntimeShellNavigation Navigation);

    private sealed class Conflict(RuntimeShellNavigationSnapshot current)
        : RuntimeConflictException("Shell navigation changed. Reconcile with the current selection before updating it.")
    {
        public override object Details => current;
    }
}
