using Sunder.Companions;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sunder.App.Services;

// Only an explicit restart carries a selection. Ordinary launches always
// open the local Desktop without reading the companion store.
internal static class DesktopHostChoice
{
    internal const string Remote = "--remote";
    internal const string Local = "--local";

    // The opaque restart nonce is useful only to the immediately restarted Desktop.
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
        file.Commit(JsonSerializer.SerializeToUtf8Bytes(new Choice(1, false), CompanionStateFile.Options));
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
