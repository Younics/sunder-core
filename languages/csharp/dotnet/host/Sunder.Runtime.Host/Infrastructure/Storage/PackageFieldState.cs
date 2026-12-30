namespace Sunder.Runtime.Host.Infrastructure.Storage;

// A ticket is based on the document revision observed under the same lock
// as its value. A concurrent Desktop, CLI or Worker edit invalidates it.
internal readonly record struct PackageFieldState(long Revision, bool Stored, string? Value)
{
    internal static bool Update(PackageValuesDocument document, string key, string? value,
        long revision, Action<Dictionary<string, string>, long> save)
    {
        if (document.Revision != revision) return false;
        if (value is null) document.Values.Remove(key);
        else document.Values[key] = value;
        save(document.Values, checked(revision + 1));
        return true;
    }
}

internal sealed partial class JsonPackageKeyValueStore
{
    internal Task<PackageFieldState> ReadFieldAsync(string key, CancellationToken token)
    {
        PackageStorageGuards.Key(key, nameof(key));
        return _document.ExecuteAsync(transaction =>
        {
            var doc = Load(transaction);
            return new PackageFieldState(doc.Revision, doc.Values.TryGetValue(key, out var value), value);
        }, token);
    }

    internal Task<bool> UpdateFieldAsync(string key, string? value, long revision, Action<Action> commit, CancellationToken token)
    {
        PackageStorageGuards.Key(key, nameof(key));
        if (value is not null) PackageStorageGuards.Value(value, nameof(value));
        return _document.ExecuteAsync(transaction => PackageFieldState.Update(Load(transaction), key, value, revision,
            (values, next) => Save(transaction, values, next, commit)), token);
    }
}

internal sealed partial class JsonPackageSecretsStore
{
    internal Task<PackageFieldState> ReadPresenceAsync(string key, CancellationToken token)
    {
        ValidateKey(key);
        return _document.ExecuteAsync(transaction =>
        {
            var doc = Load(transaction);
            return new PackageFieldState(doc.Revision, doc.Values.ContainsKey(key), null);
        }, token);
    }

    internal Task<bool> UpdateFieldAsync(string key, string? value, long revision, Action<Action> commit, CancellationToken token)
    {
        ValidateKey(key);
        if (value is not null) PackageStorageGuards.Value(value, nameof(value));
        return _document.ExecuteAsync(transaction => PackageFieldState.Update(Load(transaction), key, value, revision,
            (values, next) => Save(transaction, values, next, commit)), token);
    }
}
