using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Presentation;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Infrastructure.Storage;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Services;

// This channel belongs to the shell. Package frames cannot use it, even if
// the local owner has given the device package or Stack management rights.
internal sealed class CompanionWorkerSettings(RuntimeSessionOwner sessions, InstalledPackageStore store,
    CompanionBrowserAccess policy, TimeProvider clock)
{
    private sealed record Edit(Guid Ticket, string Identity, long Generation, Guid Activation, long Revision, long Started);
    private sealed record Selection(RuntimeCompanionSetting Row, PackageSettingsFieldDescriptor Field,
        ActiveLoadedPackage Package, InstalledPackageRecord Record);
    private readonly Dictionary<Guid, Edit> _edits = [];

    internal void Retire(Guid connection)
    {
        lock (_edits) _edits.Remove(connection);
    }

    internal async Task<Result> ExchangeAsync(Guid connection, string grants, Request request, CancellationToken token)
    {
        var (snapshot, phase, inventory) = CompanionPackageCatalog.Capture(sessions);
        using var lease = sessions.State.AcquireLease();
        using var stop = lease.CreateLinkedCancellation(token);
        if (snapshot.RuntimeInstanceId != request.RuntimeInstanceId || snapshot.SessionGeneration != request.SessionGeneration
            || snapshot.BootstrapState != RuntimeBootstrapState.Ready || lease.Generation != snapshot.SessionGeneration
            || phase == RuntimeOperationPhase.PackageOperation) throw CompanionBrowserAccess.Stale();
        var allowed = grants.Split(' ').ToHashSet(StringComparer.Ordinal);
        if (request.Id is { } id && !allowed.Contains(id)) throw Invalid();
        var selections = new List<Selection>();
        var editors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (package, source) in inventory)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (package.Readiness != PackageReadinessState.Ready) continue;
            if (request.Operation == "settings" && package.HasBrowserPresentation && SunderPackageTargetResolver.TryResolveTarget(
                    source.Manifest!, BrowserPresentationSource.Target, out var browser)
                && browser?.Views?.Any(v => v is { ShowInHotbar: false } && v.ViewId == package.PackageId + ".settings") == true)
                editors.Add(package.PackageId);
            if ((source.HostRoles & PackageHostRoles.Runtime) == 0
                || sessions.State.GetLoadedPackage(lease, package.PackageId) is not { SettingsSchema: { } schema } active
                || schema.PackageId != package.PackageId || active.Descriptor.Version != package.Version
                || active.Source.Kind != PackageSourceKind.Installed || active.Source.ContentIdentity != package.SourceContentIdentity
                || active.CanonicalSettingsSchema is null) continue;
            InstalledPackageRecord? record = null;
            foreach (var field in schema.Sections.SelectMany(section => section.Fields))
            {
                if (!CompanionSettingRules.Eligible(package, field.Kind) || !CompanionSettingRules.ValidField(field)
                    || field.Kind != PackageSettingsFieldKind.Secret && source.Manifest!.Targets?.Any(t =>
                        t?.Role == SunderPackageFormat.AppHostRole) == true) continue;
                var identity = CompanionSettingRules.Identity(package, field);
                if (!allowed.Contains(identity) || request.Id is not null && request.Id != identity) continue;
                record ??= await RequireInstalledAsync(package, source, stop.Token);
                selections.Add(new(new(package, identity, field.Key, field.Label, field.Kind), field, active, record));
            }
        }
        stop.Token.ThrowIfCancellationRequested();
        if (!sessions.State.ExecuteIfCurrent(lease, () => true)) throw CompanionBrowserAccess.Stale();
        if (request.Operation == "settings")
        {
            var ids = inventory.Select(entry => entry.Package.PackageId).ToHashSet(StringComparer.Ordinal);
            var changes = GroupChanges(editors, selections.Select(s => s.Row.Package.PackageId),
                snapshot.SessionPackages.Where(p => ids.Contains(p.PackageId)));
            var offset = request.Page * Result.PageSize;
            var rows = selections.Skip(offset).Take(Result.PageSize).Select(s => s.Row).ToArray();
            var groups = changes.Skip(offset).Take(Result.PageSize).ToArray();
            return new(request, "settings", "Settings", "", [],
                offset + Result.PageSize < Math.Max(selections.Count, changes.Length)) { Settings = new(rows, groups) };
        }

        if (selections.Count != 1) throw Invalid();
        var (row, descriptor, loaded, installed) = selections[0];
        var canonical = loaded.CanonicalSettingsSchema!.Sections.SelectMany(section => section.Fields)
            .Single(field => field.Key == row.Key);
        var secret = descriptor.Kind == PackageSettingsFieldKind.Secret;
        if (secret != (canonical.Kind == Sunder.Sdk.Settings.PackageSettingsFieldKind.Secret)
            || loaded.Settings is not PackageSettings settings) throw Invalid();
        // Reserve a non-redeemable slot before touching storage. A retire,
        // another open, or expiry can invalidate even a blocked operation.
        Edit pending;
        lock (_edits)
        {
            stop.Token.ThrowIfCancellationRequested();
            foreach (var pair in _edits.Where(pair => Expired(pair.Value)).ToArray()) _edits.Remove(pair.Key);
            if (request.Operation == "setting")
            {
                if (_edits.Count >= 32 && !_edits.ContainsKey(connection)) throw Invalid();
                pending = new(Guid.Empty, row.Identity, lease.Generation, loaded.RuntimeActivationId, 0, clock.GetTimestamp());
            }
            else
            {
                if (!_edits.TryGetValue(connection, out var prior) || prior.Ticket != request.Ticket
                    || prior.Identity != row.Identity || prior.Generation != lease.Generation
                    || prior.Activation != loaded.RuntimeActivationId) throw Invalid();
                pending = prior with { Ticket = Guid.Empty };
            }
            _edits[connection] = pending;
        }
        void Commit(Action complete)
        {
            // Storage can wait on a concurrent writer. Recheck readiness and
            // the active policy lease before issuing a ticket or replacing a file.
            var (current, operation) = sessions.CaptureSnapshot();
            if (current.BootstrapState != RuntimeBootstrapState.Ready || current.SessionGeneration != lease.Generation
                || operation == RuntimeOperationPhase.PackageOperation) throw CompanionBrowserAccess.Stale();
            if (!sessions.State.ExecuteIfCurrent(lease, () =>
            {
                if (!lease.Session.TryGetSessionPackage(row.Package.PackageId, out var active)
                    || active is not { IsEnabled: true, Readiness: PackageReadinessState.Ready }
                    || active.Version != row.Package.Version
                    || !lease.Session.TryGetPackageSource(row.Package.PackageId, out var source)
                    || source is not { Kind: PackageSourceKind.Installed, Manifest: { } manifest }
                    || source.ContentIdentity != row.Package.SourceContentIdentity) throw CompanionBrowserAccess.Stale();
                policy.RequirePolicy(installed, source, manifest, beforeRefresh: false);
                lock (_edits)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(_edits.GetValueOrDefault(connection), pending) || Expired(pending)) throw Invalid();
                    complete();
                    return true;
                }
            })) throw CompanionBrowserAccess.Stale();
        }
        try
        {
            if (request.Operation == "setting")
            {
                var state = secret ? await loaded.SecretsStore.ReadPresenceAsync(row.Key, stop.Token)
                    : await settings.ReadFieldAsync(row.Key, stop.Token);
                var edit = pending with { Ticket = Guid.NewGuid(), Revision = state.Revision, Started = clock.GetTimestamp() };
                var reply = new Result(request, "setting", "Edit setting", "", [], Ticket: edit.Ticket)
                    { Editor = new(descriptor, state.Stored, state.Value) };
                // A local writer can store a longer or multiline value. Never
                // leave a live edit slot for a form the shell cannot receive.
                if (!CompanionSettingRules.Matches(request, reply)) throw Invalid();
                Commit(() => _edits[connection] = edit);
                return reply;
            }
            var value = request.Operation == "setting-clear" ? null : request.Answers!.Values[0];
            if (secret && value is not null && string.IsNullOrWhiteSpace(value)) throw Invalid();
            PackageSettingsService.ValidateValue(canonical, value);
            var saved = secret
                ? await loaded.SecretsStore.UpdateFieldAsync(row.Key, value, pending.Revision, Commit, stop.Token)
                : await settings.UpdateFieldAsync(row.Key, value, pending.Revision, Commit, stop.Token);
            if (!saved) throw CompanionBrowserAccess.Stale();
            return new(request with { Answers = null }, "done", "Settings saved", "", []);
        }
        finally
        {
            lock (_edits)
                if (ReferenceEquals(_edits.GetValueOrDefault(connection), pending)) _edits.Remove(connection);
        }
    }

    internal static RuntimeCompanionSettingsGroup[] GroupChanges(IReadOnlySet<string> browser, IEnumerable<string> shared,
        IEnumerable<SessionPackageDescriptor> packages)
    {
        var combined = browser.Union(shared, StringComparer.Ordinal).ToArray();
        if (combined.Length == browser.Count) return [];
        var graph = packages.ToArray();
        var before = PackageSettingsNavigation.Parents(browser, graph);
        var after = PackageSettingsNavigation.Parents(combined, graph);
        return combined.Where(id => before.GetValueOrDefault(id) != after.GetValueOrDefault(id))
            .Order(StringComparer.Ordinal).Select(id => new RuntimeCompanionSettingsGroup(id, after.GetValueOrDefault(id))).ToArray();
    }

    private async Task<InstalledPackageRecord> RequireInstalledAsync(RuntimeCompanionPackage package,
        RuntimePackageSource source, CancellationToken token)
    {
        var record = await store.ReadForPresentationAsync(package.PackageId, token);
        if (record is not { IsEnabled: true, DependencySuspension: null, AcquiredTargets: not null }
            || record.PackageId != package.PackageId || record.Version != package.Version || record.ContentIdentity != package.SourceContentIdentity
            || source.AcquiredTargets is null || !source.AcquiredTargets.SequenceEqual(InstalledPackageProjection.Keys(record)!)
            || !source.AcquiredTargets.Contains(new(SunderPackageFormat.RuntimeHostRole, PackageTargetSelection.GetCurrentRuntimeIdentifier()))
            || source.ContentIndex is not { } index
            || RuntimeRpcPackageMetadata.GetManifestSha256(index) != PackageSensitiveCapabilityPolicy.GetManifestSha256(record))
            throw CompanionBrowserAccess.Stale();
        policy.RequirePolicy(record, source, source.Manifest!, beforeRefresh: false);
        return record;
    }

    private bool Expired(Edit edit) => clock.GetElapsedTime(edit.Started) >= TimeSpan.FromMinutes(2);
    private static RuntimeValidationException Invalid() => new("This setting is unavailable or the edit expired.");
}
