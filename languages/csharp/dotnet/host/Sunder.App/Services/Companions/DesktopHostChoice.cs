using Sunder.App.Models;
using Sunder.Companions;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sunder.App.Services;

// Remember the chooser independently of the local layout. Opening the chooser
// does not contact any Host or unlock any credentials.
internal static class DesktopHostChoice
{
    internal const string Remote = "--remote";
    internal const string Local = "--local";

    internal static bool UseRemote(string root, AppStartupOptions options)
    {
        if (options.RemoteHosts is { } selected) return selected;
        // Explicit development launches and the independent background service
        // take priority. Inherited environment variables cannot change modes.
        if (options.Login == LoginMode.Background || options.HasLocalLaunchArguments) return false;
        try
        {
            // Don't create a companion directory or lease for local-only use.
            if (!Path.Exists(Path.Combine(root, "companions"))) return false;
            using var file = new CompanionStateFile(root, "desktop");
            return file.Read<Choice>() is { RemoteHosts: true } or { Version: not 1 };
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // An unreadable preference must not silently launch a local Host.
            return true;
        }
    }

    internal static void Save(string root, bool remote) => Save(root, remote, null, false);

    // The opaque restart nonce is useful only to the immediately restarted
    // Desktop. An ordinary --remote launch still opens the chooser.
    internal static Guid? Save(string root, bool remote, RememberedHost? target, bool add, bool signIn = false)
    {
        if ((!remote || target is not null) && (add || signIn) || add && signIn || !remote && target is not null)
            throw new ArgumentException();
        var pending = target is null && !add && !signIn ? null : new Pending(Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddMinutes(2), target is null ? null : Identity(target), signIn);
        using var file = new CompanionStateFile(root, "desktop");
        file.Commit(JsonSerializer.SerializeToUtf8Bytes(new Choice(1, remote, pending), CompanionStateFile.Options));
        return pending?.Ticket;
    }

    internal static (RememberedHost? Host, bool Add, bool SignIn) Consume(string root, Guid ticket, IEnumerable<RememberedHost> saved)
    {
        using var file = new CompanionStateFile(root, "desktop");
        if (ticket == Guid.Empty || file.Read<Choice>() is not { Version: 1, RemoteHosts: true, Pending: { } pending }
            || ticket != pending.Ticket) return default;
        file.Commit(JsonSerializer.SerializeToUtf8Bytes(new Choice(1, true), CompanionStateFile.Options));
        if (pending.Expires <= DateTimeOffset.UtcNow) return default;
        if (pending.Identity is null) return (null, !pending.SignIn, pending.SignIn);
        if (pending.SignIn) return default;
        return (saved.SingleOrDefault(h => Identity(h) == pending.Identity), false, false);
    }

    private static string Identity(RememberedHost host) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { Origin = CompanionOrigin.Current, Host = host })));

    private sealed record Pending(Guid Ticket, DateTimeOffset Expires, string? Identity, bool SignIn = false);
    private sealed record Choice(int Version, bool RemoteHosts, Pending? Pending = null);
}
