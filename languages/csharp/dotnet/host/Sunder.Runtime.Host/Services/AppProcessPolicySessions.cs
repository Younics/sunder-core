using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal sealed record AppPolicyLoadedPackage(RuntimePackagePolicySubject Package, string? RegistryOrigin, bool Development,
    string? ManifestSha256, IReadOnlyList<RuntimeRequiredProviderPredicate> RequiredProviders, IReadOnlyList<string> OwnerOnlyContracts,
    IReadOnlyList<RegistryPlatformCatalogIdentity> Platforms)
{
    public bool TrackedLiveness { get; init; }
}
internal sealed record AppPolicySessionFile(int SchemaVersion, string SessionId, RuntimeAppProcessIdentity Process, AppPolicyPeer Peer,
    string State, IReadOnlyList<AppPolicyLoadedPackage> Loaded, PolicyClockReading? ShutdownStarted, string? Cause)
{
    public IReadOnlyList<AppPolicyActivationRecord> Activations { get; init; } = [];
    // Legacy files were named after their first session. Keep that file through
    // readmission so a crash leaves exactly one complete record for the process.
    public string? DocumentId { get; init; }
    public string? PreviousSessionId { get; init; }
    // Still resident in the App, but never permission to use this Runtime.
    public IReadOnlyList<RuntimePackagePolicySubject> PreviouslyLoaded { get; init; } = [];
}
internal sealed record AppPolicyActivationPermit(string PermitId, RuntimePackagePolicySubject Package, PackageTargetDescriptor Target);
internal sealed record AppPolicyActivationRecord(Guid ActivationId, string State, IReadOnlyList<AppPolicyActivationPermit> Permits);

internal sealed partial class AppProcessPolicySessions(RuntimePackagePaths paths, RuntimeProtocolDescriptor protocol, IAppPolicySnapshotSource snapshots,
    IPolicyContinuousClock clock, TimeProvider time,
    IAppPolicyProcessController processes, ILogger<AppProcessPolicySessions> logger,
    PackageSessionState? runtimeSessions = null, RuntimeRpcReadinessEvaluator? readiness = null,
    IHostApplicationLifetime? hostLifetime = null) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(RegistryActivePolicyClient.Json) { IncludeFields = true };
    private readonly SemaphoreSlim _gate = new(1);
    private readonly ConcurrentDictionary<int, Session> _sessions = new();
    private volatile bool _initialized;
    private volatile bool _failed;
    private const int MaximumSessions = 32;
    private const int MaximumLoaded = 128;

    public override async Task StartAsync(CancellationToken token)
    {
        await InitializeAsync(token);
        await base.StartAsync(token);
    }

    internal async Task InitializeAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_initialized) return;
            var root = Root();
            var files = Directory.EnumerateFiles(root, "*.json").Take(MaximumSessions + 1).ToArray();
            if (files.Length > MaximumSessions) throw Required();
            foreach (var file in files)
            {
                PackageStorePathGuard.EnsureSafe(file, paths.RootPath);
                AppPolicySessionFile record;
                await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (stream.Length is <= 0 or > 1024 * 1024) throw Required();
                    var bytes = new byte[(int)stream.Length]; await stream.ReadExactlyAsync(bytes, token);
                    if (stream.ReadByte() != -1) throw Required();
                    record = JsonSerializer.Deserialize<AppPolicySessionFile>(bytes, Json) ?? throw Required();
                }
                // Recovery can replace or delete this document. Windows replacement
                // requires its read handle to be closed, even with FileShare.Delete.
                ValidateRecord(record);
                if (file != PathFor(record.DocumentId ?? record.SessionId)) throw Required();
                IAppPolicyProcessHandle? process = null;
                try { process = processes.Attach(record.Process, record.Peer, recovery: true); }
                catch (Exception error) { logger.LogWarning("App supervision recovery cannot attach a process ({FailureType}).", error.GetType().Name); }
                var entry = new Session(record, process);
                if (!_sessions.TryAdd(record.Peer.ProcessId, entry)) throw Required();
                if (process?.Probe() == AppPolicyProcessState.ExitProven) await RecordExitAsync(entry);
                else if (record.State == RuntimeAppPolicySessionStates.Active && record.Process.RuntimeInstanceId != protocol.RuntimeInstanceId)
                {
                    // A replacement Runtime has no live RPC clients or permits from its
                    // predecessor. Keep the resident-code inventory until authenticated
                    // readmission or proven exit, including records from older Apps.
                    entry.Record = record with { State = RuntimeAppPolicySessionStates.Closed,
                        PreviouslyLoaded = ResidentSubjects(record), Loaded = [], Activations = [] };
                    await PersistAsync(entry.Record);
                }
            }
            _initialized = true;
        }
        catch { _failed = true; throw; }
        finally { _gate.Release(); }
    }

    internal async Task<RuntimeAppPolicySessionDescriptor> OpenAsync(RuntimeAppPolicySessionOpenRequest request, AppPolicyPeer peer, CancellationToken token)
    {
        await InitializeAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            EnsureAvailable();
            if (request.Process.RuntimeInstanceId != protocol.RuntimeInstanceId || request.Process.ProcessId != peer.ProcessId) throw Required();
            await VerifyPendingExitsAsync();
            _sessions.TryGetValue(peer.ProcessId, out var existing);
            if ((request.ReconnectRecordId is null) != (request.PreviousSessionId is null)
                || request.PreviousSessionId is not null && !Guid.TryParseExact(request.PreviousSessionId, "N", out _)) throw Required();
            if (request.ReconnectRecordId is not null && (existing is null
                || request.ReconnectRecordId != (existing.Record.DocumentId ?? existing.Record.SessionId))) throw Required();
            if (existing is not null)
            {
                if (!PeerMatches(existing.Record.Peer, peer)
                    || existing.Record.Process with { RuntimeInstanceId = request.Process.RuntimeInstanceId } != request.Process)
                    throw Required();
                if (existing.Record.State == RuntimeAppPolicySessionStates.Active)
                {
                    if (existing.Record.Process != request.Process || existing.Process?.Probe() != AppPolicyProcessState.Alive) throw Required();
                    if (request.PreviousSessionId is null || request.PreviousSessionId == existing.Record.PreviousSessionId)
                    {
                        if (existing.ReconnectDrain is not null) throw Required();
                        return new(existing.Record.SessionId, existing.Record.Process, existing.Record.State);
                    }
                    if (request.PreviousSessionId != existing.Record.SessionId
                        || existing.Record.Loaded.Any(package => !package.TrackedLiveness)
                        || PendingRetirements(existing.Record.SessionId).Count != 0 || UnavailableRetirements(existing.Record).Count != 0)
                        throw Required();
                    // Fence old callers immediately. A slow call can finish draining
                    // outside the policy lock; the next open checks the same task.
                    existing.ReconnectDrain ??= Task.WhenAll(existing.Activations.Values.Select(value => value.RetireAsync()));
                    if (!existing.ReconnectDrain.IsCompleted) throw new RuntimeUnavailableException("The previous App connection is still draining.");
                    await existing.ReconnectDrain;
                }
                else if (existing.Record.State != RuntimeAppPolicySessionStates.Closed || request.ReconnectRecordId is null
                    || request.PreviousSessionId != existing.Record.SessionId && request.PreviousSessionId != existing.Record.PreviousSessionId)
                    throw Required();
            }
            else if (_sessions.Count >= MaximumSessions) throw Required();
            var process = processes.Attach(request.Process, peer, recovery: false);
            var record = new AppPolicySessionFile(1, Guid.NewGuid().ToString("N"), request.Process, peer, RuntimeAppPolicySessionStates.Active, [], null, null)
            {
                DocumentId = existing?.Record.DocumentId ?? existing?.Record.SessionId,
                PreviousSessionId = request.PreviousSessionId,
                PreviouslyLoaded = existing is null ? [] : ResidentSubjects(existing.Record),
            };
            try
            {
                if (process.Probe() != AppPolicyProcessState.Alive) throw Required();
                await PersistAsync(record);
                // The policy gate serializes writers. Readers always see one complete
                // process record, including its resident inventory, during replacement.
                _sessions[peer.ProcessId] = new(record, process);
            }
            catch { process.Dispose(); throw; }
            existing?.Process?.Dispose();
            return new(record.SessionId, record.Process, record.State);
        }
        finally { _gate.Release(); }
    }

    internal async Task<RuntimeAppPolicySessionStatus> HeartbeatAsync(RuntimeAppPolicySessionRequest request, AppPolicyPeer peer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ObserveActiveStatus(Get(request, peer)) is { } active) { token.ThrowIfCancellationRequested(); return active; }
        await _gate.WaitAsync(token);
        try
        {
            var entry = Get(request, peer);
            return await ObserveStatusAsync(entry);
        }
        finally { _gate.Release(); }
    }

    internal async Task<RuntimeAppPolicySessionStatus> GetStatusAsync(string sessionId, AppPolicyPeer peer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureAvailable();
        if (!_sessions.TryGetValue(peer.ProcessId, out var observed) || observed.Record.SessionId != sessionId || !PeerMatches(observed.Record.Peer, peer)) throw Required();
        if (ObserveActiveStatus(observed) is { } active) { token.ThrowIfCancellationRequested(); return active; }
        await _gate.WaitAsync(token);
        try
        {
            EnsureAvailable();
            if (!_sessions.TryGetValue(peer.ProcessId, out var entry) || entry.Record.SessionId != sessionId || !PeerMatches(entry.Record.Peer, peer)) throw Required();
            return await ObserveStatusAsync(entry);
        }
        finally { _gate.Release(); }
    }

    private RuntimeAppPolicySessionStatus? ObserveActiveStatus(Session entry)
    {
        // Provider availability and retirement are checked in EnforceAsync. A healthy
        // heartbeat must not queue behind publication, persistence or cleanup.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var record = entry.Record;
            if (record.State != RuntimeAppPolicySessionStates.Active
                || entry.Process?.Probe() != AppPolicyProcessState.Alive) return null;
            var status = Status(record);
            EnsureAvailable();
            if (ReferenceEquals(record, entry.Record)
                && _sessions.TryGetValue(record.Peer.ProcessId, out var current) && ReferenceEquals(entry, current)) return status;
        }
        // Never grant proof against a record superseded during validation, nor
        // spin indefinitely under lifecycle pressure. The caller may retry.
        throw new RuntimeUnavailableException("The App policy session changed during heartbeat validation. Retry with the current session.");
    }

    private async Task<RuntimeAppPolicySessionStatus> ObserveStatusAsync(Session entry)
    {
        var probe = entry.Process?.Probe() ?? AppPolicyProcessState.Unproven;
        if (probe == AppPolicyProcessState.ExitProven) await RecordExitAsync(entry);
        else if (probe == AppPolicyProcessState.Unproven && entry.Record.State == RuntimeAppPolicySessionStates.Active)
            throw Required();
        return Status(entry.Record);
    }

    internal async Task<RuntimeAppPackageLoadPermitResult> PermitAsync(RuntimeAppPackageLoadPermitRequest request, AppPolicyPeer peer, CancellationToken token)
    {
        if (request.SnapshotId is not { Length: 32 } id || snapshots.PolicySource(id) is not { } source
            || PackageUiSnapshotStore.PolicySubject(source) != request.Package) throw Required();
        await _gate.WaitAsync(token);
        try
        {
            var entry = Get(request.Session, peer);
            await VerifyPendingExitsAsync();
            if (entry.Record.State != RuntimeAppPolicySessionStates.Active || entry.ReconnectDrain is not null || entry.Process?.Probe() != AppPolicyProcessState.Alive
                || !ReferenceEquals(source, snapshots.PolicySource(id))) throw Required();
            if (Volatile.Read(ref _publicationFences) > 0)
                return new(false, RuntimeAppPackageLoadPermitResult.PublicationPending, null, request.Session, request.Package, null)
                { AppActivationId = request.AppActivationId };
            ValidateTrackedRequest(request, source, entry);
            var development = source.Kind == PackageSourceKind.Dev;
            var developmentPlatforms = DevelopmentPolicyPlatforms(source);
            var origin = SourceOrigin(source);
            var requiredProviders = RuntimeRpcReadinessEvaluator.AppPredicates(source);
            var ownerOnly = RuntimeRpcReadinessEvaluator.AppOwnerOnlyContracts(source);
            var manifestHash = source.ContentIndex is null ? null : RuntimeRpcPackageMetadata.GetManifestSha256(source.ContentIndex);
            // Loaded security survives snapshot removal. Tracked activation
            // liveness ends only after the independent Host drain acknowledgement.
            if (requiredProviders.Count > 0 && (!snapshots.IsPublished(id)
                || requiredProviders.Any(predicate => !PackageCompatibilityAuthority.DevelopmentUseEnabled(source,
                    predicate.ConsumerRole, predicate.Contract.ContractId, predicate.Contract.ContractVersion))
                || !PredicatesSatisfied(request.Package.Version, development, manifestHash, requiredProviders, ownerOnly)))
                throw new RuntimeRequiredProviderException(RpcReadinessErrorCodes.RequiredProviderUnsatisfied, [request.Package.PackageId], requiredProviders);
            var existing = entry.Record.Loaded.SingleOrDefault(value => value.Package == request.Package);
            if (existing is not null && (existing.Development != development || existing.RegistryOrigin != origin || existing.ManifestSha256 != manifestHash))
                throw Required();
            if (existing is null)
            {
                if (entry.Record.Loaded.Count >= MaximumLoaded) throw Required();
                var platforms = development ? developmentPlatforms : PackagePolicyAdmission.Platforms(source.Manifest!);
                var next = entry.Record with { Loaded = [.. entry.Record.Loaded, new(request.Package, origin, development, manifestHash, requiredProviders, ownerOnly, platforms)
                    { TrackedLiveness = request.AppActivationId.HasValue }] };
                await PersistAsync(next);
                entry.Record = next;
            }
            else if (existing.TrackedLiveness && request.AppActivationId is null)
            {
                // An untracked load can never borrow a later tracked retirement.
                var next = entry.Record with { Loaded = entry.Record.Loaded.Select(value => value == existing ? value with { TrackedLiveness = false } : value).ToArray() };
                await PersistAsync(next);
                entry.Record = next;
            }
            var permitId = await RecordTrackedPermitAsync(entry, request);
            // Recording may yield to snapshot retirement. Never issue an obsolete permit.
            if (entry.Process?.Probe() != AppPolicyProcessState.Alive || !ReferenceEquals(source, snapshots.PolicySource(id))) throw Required();
            return new(true, null, permitId, request.Session, request.Package, null) { Development = development, AppActivationId = request.AppActivationId };
        }
        finally { _gate.Release(); }
    }

    internal async Task<RuntimeAppPolicySessionStatus> ShutdownAsync(RuntimeAppPolicySessionRequest request, AppPolicyPeer peer, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var entry = Get(request, peer);
            await RequestShutdownAsync(entry);
            return Status(entry.Record);
        }
        finally { _gate.Release(); }
    }

    internal async Task EnforceAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            foreach (var entry in _sessions.Values.ToArray())
            {
                var probe = entry.Process?.Probe() ?? AppPolicyProcessState.Unproven;
                if (probe == AppPolicyProcessState.ExitProven) { await RecordExitAsync(entry); continue; }
                if (probe == AppPolicyProcessState.Unproven && !NeedsExit(entry.Record)) continue;
                if (entry.Record.State == RuntimeAppPolicySessionStates.Active)
                {
                    await RetireUnavailableActivationsAsync(entry);
                }
                if (!NeedsExit(entry.Record)) continue;
                PolicyClockReading? now = null;
                try { now = clock.Read(); } catch { }
                var since = entry.Record.ShutdownStarted;
                if (now is not null && since is not null && now.SameEpoch(since) && now.Ticks >= since.Ticks
                    && now.Ticks - since.Ticks < (Int128)now.Frequency * RuntimePolicyTiming.AppGracefulShutdownSeconds) continue;
                if (entry.Record.State != RuntimeAppPolicySessionStates.TerminationRequired)
                {
                    entry.Record = entry.Record with { State = RuntimeAppPolicySessionStates.TerminationRequired };
                    await PersistEnforcementAsync(entry.Record);
                    logger.LogWarning("App process {ProcessId} exit remains unconfirmed; enforcing termination for policy session {PolicySessionId}, Runtime instance {RuntimeInstanceId}.",
                        entry.Record.Process.ProcessId, entry.Record.SessionId, protocol.RuntimeInstanceId);
                }
                if (now is not null && entry.NextAttempt is { } next && now.SameEpoch(next) && now.Ticks < next.Ticks) continue;
                try { entry.Process?.Terminate(); }
                catch (Exception error) { logger.LogWarning("App process termination remains unproven ({FailureType}).", error.GetType().Name); }
                var delay = entry.Attempted ? RuntimePolicyTiming.AppForcedExitRetrySeconds
                    : RuntimePolicyTiming.AppForcedExitVerificationSeconds + RuntimePolicyTiming.AppForcedExitRetrySeconds;
                entry.Attempted = true;
                entry.NextAttempt = now is null ? null : now with { Ticks = checked(now.Ticks + now.Frequency * delay) };
                if (entry.Process?.Probe() == AppPolicyProcessState.ExitProven) await RecordExitAsync(entry);
            }
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await EnforceAsync(stoppingToken); }
            catch (Exception error) when (error is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            { _failed = true; logger.LogError("App policy supervision failed closed ({FailureType}).", error.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(1), time, stoppingToken);
        }
    }

    private Session Get(RuntimeAppPolicySessionRequest request, AppPolicyPeer peer)
    {
        EnsureAvailable();
        if (request.RuntimeInstanceId != protocol.RuntimeInstanceId || !_sessions.TryGetValue(peer.ProcessId, out var entry) || entry.Record.SessionId != request.SessionId
            || entry.Record.Process.RuntimeInstanceId != request.RuntimeInstanceId
            || request.AppGenerationId != entry.Record.Process.AppGenerationId || !PeerMatches(entry.Record.Peer, peer)) throw Required();
        return entry;
    }
    private static bool PeerMatches(AppPolicyPeer expected, AppPolicyPeer actual) => expected.ProcessId == actual.ProcessId
        && (expected.AuditToken is null && actual.AuditToken is null || expected.AuditToken is { } left && actual.AuditToken is { } right
            && left.ProcessId == right.ProcessId && left.ProcessVersion == right.ProcessVersion && left.EffectiveUserId == right.EffectiveUserId);
    private async Task RequestShutdownAsync(Session entry)
    {
        if (NeedsExit(entry.Record)) return;
        PolicyClockReading? now = null;
        try { now = clock.Read(); } catch { }
        entry.Record = entry.Record with { State = RuntimeAppPolicySessionStates.ShutdownRequested, ShutdownStarted = now,
            Cause = PackagePolicyErrorCodes.AppProcessTerminationRequired };
        await PersistEnforcementAsync(entry.Record);
        logger.LogInformation("App process {ProcessId} requested shutdown for policy session {PolicySessionId}, Runtime instance {RuntimeInstanceId}.",
            entry.Record.Process.ProcessId, entry.Record.SessionId, protocol.RuntimeInstanceId);
    }
    private async Task VerifyPendingExitsAsync()
    {
        // A desktop can relaunch after its predecessor exits but before the next
        // enforcement tick. Only the previous process's own handle can prove exit.
        foreach (var entry in _sessions.Values)
        {
            if (!NeedsExit(entry.Record)) continue;
            if (entry.Process?.Probe() != AppPolicyProcessState.ExitProven) throw TerminationRequired();
            await RecordExitAsync(entry);
        }
    }

    private async Task RecordExitAsync(Session entry)
    {
        entry.Record = entry.Record with { State = RuntimeAppPolicySessionStates.ExitProven };
        await PersistAsync(entry.Record);
        entry.Process?.Dispose();
        _sessions.TryRemove(entry.Record.Peer.ProcessId, out _);
        DurableJsonDocument.Delete(PathFor(entry.Record.DocumentId ?? entry.Record.SessionId));
    }
    private static bool NeedsExit(AppPolicySessionFile record) => record.State is RuntimeAppPolicySessionStates.ShutdownRequested or RuntimeAppPolicySessionStates.TerminationRequired;
    private static RuntimePackagePolicySubject[] ResidentSubjects(AppPolicySessionFile record)
        => record.PreviouslyLoaded.Concat(record.Loaded.Select(loaded => loaded.Package)).Distinct().ToArray();

    internal IReadOnlyList<RuntimePackagePolicySubject> GetLoadedPackages() =>
        _sessions.Values.SelectMany(entry => ResidentSubjects(entry.Record)).Distinct().ToArray();

    internal void RequireLoaded(AppPolicyPeer peer, RuntimePackageSource source)
        => GetLoadedSession(peer, source);

    private Session GetLoadedSession(AppPolicyPeer peer, RuntimePackageSource source)
    {
        EnsureAvailable();
        if (!_sessions.TryGetValue(peer.ProcessId, out var entry) || !PeerMatches(entry.Record.Peer, peer)
            || entry.Record.State == RuntimeAppPolicySessionStates.Closed) throw Required();
        var record = entry.Record;
        if (record.State != RuntimeAppPolicySessionStates.Active) throw TerminationRequired();
        if (entry.ReconnectDrain is not null || entry.Process?.Probe() != AppPolicyProcessState.Alive) throw Required();
        var package = PackageUiSnapshotStore.PolicySubject(source) ?? throw Required();
        var loaded = record.Loaded.SingleOrDefault(value => value.Package == package) ?? throw Required();
        if (!MatchesLoadedSource(source, loaded)) throw Required();
        if (!PredicatesSatisfied(loaded.Package.Version, loaded.Development, loaded.ManifestSha256, loaded.RequiredProviders, loaded.OwnerOnlyContracts))
            throw new RuntimeUnavailableException($"Package '{loaded.Package.PackageId}' is unavailable because a required RPC provider is not ready. Other packages remain available; retry after the provider recovers.");
        return entry;
    }
    private bool MatchesLoadedSource(RuntimePackageSource source, AppPolicyLoadedPackage loaded)
        => PackageUiSnapshotStore.PolicySubject(source) == loaded.Package
            && (source.Kind == PackageSourceKind.Dev) == loaded.Development
            && loaded.ManifestSha256 == (source.ContentIndex is null ? null : RuntimeRpcPackageMetadata.GetManifestSha256(source.ContentIndex))
            && loaded.RegistryOrigin == SourceOrigin(source);

    private static RegistryPlatformCatalogIdentity[] DevelopmentPolicyPlatforms(RuntimePackageSource source)
        => source.Kind == PackageSourceKind.Dev && source.DevelopmentImports is not { IsLocal: true } && source.Manifest is { } manifest
            ? DevelopmentImportAuthorityStore.Platforms(manifest) : [];

    private static string? SourceOrigin(RuntimePackageSource source)
    {
        var origin = source.Kind == PackageSourceKind.Dev ? source.DevelopmentImports?.RegistryOrigin : source.RegistryPolicyOrigin;
        return origin is null ? null : RegistryActivePolicyClient.Origin(origin);
    }
    private bool PredicatesSatisfied(string version, bool development, string? manifestHash, IReadOnlyList<RuntimeRequiredProviderPredicate> predicates, IReadOnlyList<string> ownerOnly)
        => predicates.Count == 0 || readiness is not null && runtimeSessions is not null
            && runtimeSessions.AppPredicatesSatisfied(readiness, version, development, manifestHash, predicates, ownerOnly);
    private RuntimeAppPolicySessionStatus Status(AppPolicySessionFile record) => new(record.SessionId, record.State,
        NeedsExit(record) ? PackagePolicyErrorCodes.AppProcessTerminationRequired : null, NeedsExit(record), record.Loaded.Select(value => value.Package).ToArray())
        { Retirements = PendingRetirements(record.SessionId).Concat(UnavailableRetirements(record)).DistinctBy(value => value.AppActivationId).ToArray() };
    private void EnsureAvailable() { if (!_initialized || _failed) throw Required(); }
    private string Root()
    {
        var root = Path.Combine(paths.RootPath, RuntimeStateDescriptor.AppPolicySessionsDirectory);
        PackageStorePathGuard.EnsureSafe(root, paths.RootPath); Directory.CreateDirectory(root); return root;
    }
    private string PathFor(string id) => Guid.TryParseExact(id, "N", out _) ? Path.Combine(Root(), id + ".json") : throw Required();
    private async Task PersistAsync(AppPolicySessionFile record)
    {
        ValidateRecord(record);
        if (JsonSerializer.SerializeToUtf8Bytes(record, Json).Length > 1024 * 1024 - 2) throw Required();
        try { await DurableJsonDocument.WriteAsync(PathFor(record.DocumentId ?? record.SessionId), record, Json, CancellationToken.None); }
        catch { _failed = true; throw; }
    }
    private async Task PersistEnforcementAsync(AppPolicySessionFile record)
    {
        try { await PersistAsync(record); }
        catch (Exception error) { logger.LogError("App shutdown evidence could not be persisted ({FailureType}); termination continues.", error.GetType().Name); }
    }
    private static void ValidateRecord(AppPolicySessionFile record)
    {
        if (record.SchemaVersion != 1 || !Guid.TryParseExact(record.SessionId, "N", out _) || record.Process.ProcessId != record.Peer.ProcessId
            || record.Process.ProcessId <= 0 || record.Process.AppGenerationId == Guid.Empty || record.Process.RuntimeInstanceId == Guid.Empty
            || !RegistryActivePolicyClient.Hash(record.Process.ExecutableSha256) || record.Loaded.Count > MaximumLoaded
            || record.Loaded.DistinctBy(value => value.Package).Count() != record.Loaded.Count
             || record.DocumentId is not null && !Guid.TryParseExact(record.DocumentId, "N", out _)
             || record.PreviousSessionId is not null && !Guid.TryParseExact(record.PreviousSessionId, "N", out _)
            || record.PreviouslyLoaded.Count > MaximumLoaded || ResidentSubjects(record).Length > MaximumLoaded
            || record.PreviouslyLoaded.Any(subject => string.IsNullOrWhiteSpace(subject.PackageId) || string.IsNullOrWhiteSpace(subject.Version)
                || !RegistryActivePolicyClient.Hash(subject.PackageContentIdentity))
            || record.State == RuntimeAppPolicySessionStates.Closed && (record.Loaded.Count != 0 || record.Activations.Count != 0)
            || record.State is not (RuntimeAppPolicySessionStates.Active or RuntimeAppPolicySessionStates.Closed or RuntimeAppPolicySessionStates.ShutdownRequested or RuntimeAppPolicySessionStates.TerminationRequired or RuntimeAppPolicySessionStates.ExitProven)) throw Required();
        foreach (var loaded in record.Loaded)
        {
            if (!RegistryActivePolicyClient.Hash(loaded.Package.PackageContentIdentity)
                || loaded.RegistryOrigin is not null && loaded.RegistryOrigin != RegistryActivePolicyClient.Origin(loaded.RegistryOrigin)
                || loaded.Platforms.Count > RegistryPolicyLimits.MaximumPlatformSubjects
                || loaded.Platforms.Any(platform => platform.AuthorityId != "sunder.core" || !Sunder.Sdk.Packaging.SemanticVersion.TryParse(platform.ReleaseVersion, out _) || !RegistryActivePolicyClient.Hash(platform.CatalogSha256))
                || loaded.RequiredProviders.Count > 128 || loaded.OwnerOnlyContracts.Count > 128 || loaded.RequiredProviders.Any(predicate => predicate.ConsumerPackageId != loaded.Package.PackageId
                    || predicate.ConsumerRole != "app" || !RegistryActivePolicyClient.Hash(predicate.Contract.DescriptorSha256) || !RegistryActivePolicyClient.Hash(predicate.Contract.AbiSha256))) throw Required();
        }
        ValidateActivations(record);
    }
    private static PackagePolicyDeniedException Required() => new(PackagePolicyErrorCodes.AppProcessSupervisionRequired);
    private static PackagePolicyDeniedException TerminationRequired() => new(PackagePolicyErrorCodes.AppProcessTerminationRequired);
    public override void Dispose() { _failed = true; foreach (var entry in _sessions.Values) entry.Process?.Dispose(); _gate.Dispose(); base.Dispose(); }
    private sealed class Session(AppPolicySessionFile record, IAppPolicyProcessHandle? process)
    {
        internal volatile AppPolicySessionFile Record = record;
        internal volatile Task? ReconnectDrain;
        internal IAppPolicyProcessHandle? Process { get; } = process;
        internal PolicyClockReading? NextAttempt;
        internal bool Attempted;
        internal ConcurrentDictionary<Guid, AppPolicyActivationAuthority> Activations { get; } = new();
        internal ConcurrentDictionary<Guid, RuntimeAppActivationRetirementRequirement> UnavailableActivations { get; } = new();
    }
}
