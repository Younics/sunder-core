using System.Text.Json;
using Sunder.Companions;

namespace Sunder.Host.Supervisor;

// Only the Supervisor selects the file and Host. A stale or unreadable
// snapshot must never be replaced with this window's defaults.
internal sealed class DesktopPreferenceStore(string root, Guid host)
{
    private sealed record Stored(Guid HostId, Guid Revision, CompanionLayout Layout);
    // The Host envelope adds a level above Positions[].Key.PackageId.
    private static readonly JsonSerializerOptions Options = new(CompanionStateFile.Options) { MaxDepth = 6 };

    internal DesktopPreferences? Load()
    {
        try
        {
            using var file = new CompanionStateFile(root, "layout");
            return Read(file);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or PlatformNotSupportedException or JsonException)
        {
            // Local launch remains available with session-only preferences.
            return null;
        }
    }

    private DesktopPreferences Read(CompanionStateFile file)
    {
        if (file.Contents is null) return new(Guid.Empty, CompanionLayout.Empty.Serialize());
        Stored? stored;
        try { stored = JsonSerializer.Deserialize<Stored>(file.Contents, Options); }
        catch (JsonException) { throw new InvalidDataException(); }
        if (stored is null || stored.HostId != host || stored.Revision == Guid.Empty || stored.Layout is null)
            throw new InvalidDataException();
        var text = stored.Layout.Serialize();
        if (CompanionLayout.Parse(text).Serialize() != text) throw new InvalidDataException();
        return new(stored.Revision, text);
    }

    internal Guid Save(DesktopPreferences update, Action ensureActive)
    {
        var value = CompanionLayout.Parse(update.Layout);
        if (value.Serialize() != update.Layout) throw new InvalidDataException();
        using var file = new CompanionStateFile(root, "layout");
        if (Read(file).Revision != update.Revision) throw new InvalidDataException();
        var revision = Guid.NewGuid();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Stored(host, revision, value), Options);
        ensureActive();
        file.Commit(bytes);
        return revision;
    }
}
