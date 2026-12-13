using System.Security.Cryptography;
using System.Text;
using Sunder.App.Models;
using Sunder.Host.Client;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

// Only a new desktop process can start without the failed activation. This hint
// never stands in for its retirement, a package plan, or permission to commit.
internal sealed class InstalledPackageUiRecovery
{
    private readonly ShellStateService _store;
    private readonly ShellState _state;
    private readonly RuntimeConnectionState _connection;
    private readonly Dictionary<string, FailedStage> _failures = new(StringComparer.Ordinal);
    private PackageUiRecoveryHint? _launch;

    private sealed record FailedStage(string Profile)
    {
        internal HashSet<RuntimePackagePolicySubject> Packages { get; } = [];
    }

    internal InstalledPackageUiRecovery(ShellStateService store, ShellState state, RuntimeConnectionState connection)
    {
        _store = store;
        _state = state;
        _connection = connection;
        if (state.PackageUiRecovery is not { } hint) return;

        // Consume before building any candidate. Startup retries in this process
        // use the same hint; a second normal launch always restores the UI.
        try
        {
            store.Update(state, value => value.PackageUiRecovery = null);
            // Startup applies the saved Runtime URL after constructing this service.
            if (IsFresh(hint)) _launch = hint;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            AppSessionLog.WriteError("Could not clear the previous package UI recovery request.", error);
        }
    }

    // Match the same discovery profile across a cold Supervisor/Runtime restart.
    // Neither connection credentials nor local paths belong in the hint.
    private string Profile => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{HostConnectionInfoStore.GetDefaultPath()}\0{RuntimeConnectionInfoStore.GetDefaultPath()}\0{_connection.RuntimeUrl.AbsoluteUri}")));

    internal Uri RuntimeUrl => _connection.RuntimeUrl;
    internal string[] PendingIds => _state.PackageUiRecovery is { } hint && hint.Profile == Profile && IsFresh(hint)
        ? hint.Packages.Select(package => package.PackageId).ToArray() : [];

    private static bool IsFresh(PackageUiRecoveryHint hint)
    {
        var age = DateTimeOffset.UtcNow - hint.CreatedAtUtc;
        return age >= TimeSpan.Zero && age < TimeSpan.FromDays(1)
            && hint.Packages is { Length: > 0 } && hint.Packages.All(subject => subject is not null);
    }

    internal string[] Match(IReadOnlyList<PackageUiSnapshotDescriptor> sources)
    {
        if (_launch is not { } launch || launch.Profile != Profile) return [];
        return sources.Where(source => source.SourceKind == PackageSourceKind.Installed
                && source.PolicySubject is { } subject && source.PackageId == subject.PackageId && launch.Packages.Contains(subject))
            .Select(source => source.PackageId).ToArray();
    }

    // A rejected candidate must never consume the exclusion for a live build.
    internal void OnPublished(IReadOnlyList<string> matchingIds)
    {
        if (_launch is not { } launch) return;
        _launch = matchingIds.Count == 0 ? null : launch with
        {
            Packages = launch.Packages.Where(subject => matchingIds.Contains(subject.PackageId)).ToArray()
        };
    }

    internal void RecordFailure(string stageId, RuntimePackagePolicySubject package)
    {
        var profile = Profile;
        lock (_failures)
        {
            if (!_failures.TryGetValue(stageId, out var stage)) _failures.Add(stageId, stage = new(profile));
            if (stage.Profile == profile) stage.Packages.Add(package);
        }
    }

    // Called on the shell dispatcher only after the Host's exact discard receipt.
    internal void CompleteStage(RuntimePackageStageStatus receipt)
    {
        FailedStage? failed;
        lock (_failures)
        {
            if (!_failures.Remove(receipt.StageId, out failed)) return;
        }
        if (receipt is not { Kind: RuntimePackageStageKind.PackageStore, State: RuntimePackageStageState.Discarded,
            CommittedStamp: null, RuntimeSessionApplied: false, ReconciliationPending: false }) return;
        if (failed.Profile != Profile) return;
        var subjects = _state.PackageUiRecovery is { } previous && previous.Profile == failed.Profile && IsFresh(previous)
            ? previous.Packages : [];
        var packages = failed.Packages.Concat(subjects).DistinctBy(package => package.PackageId).ToArray();
        var hint = new PackageUiRecoveryHint(failed.Profile, DateTimeOffset.UtcNow, packages);
        _store.Update(_state, state => state.PackageUiRecovery = hint);
    }
}
