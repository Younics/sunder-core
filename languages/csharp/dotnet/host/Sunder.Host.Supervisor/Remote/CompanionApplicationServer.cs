using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using Sunder.Companions;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.LocalState;
using static Sunder.Companions.CompanionMessage;

namespace Sunder.Host.Supervisor;

// One reader owns the call table. Cancellation is a separate message so a
// pending observation need not hold up an edit or another device's revocation.
internal sealed class CompanionApplicationServer(CompanionSession session, IRuntimeWorkerConnectionSource workers,
    Func<RuntimeIpcEndpoint, HttpMessageHandler>? createHandler = null, bool desktop = false)
{
    private readonly SemaphoreSlim _writer = new(1);
    // The first application frame fixes the worker generation. Only the
    // coordinator owns the connection and can supply current IPC credentials.
    private readonly long? _epoch = workers.GetWorkerConnection()?.WorkerEpoch;
    private RuntimeClientTransport? _transport;
    private readonly Guid _connectionId = Guid.NewGuid();
    private bool _usedServices;
    private bool _usedManagement;

    private sealed class Call(byte group, CancellationToken token) : IDisposable
    {
        internal byte Group => group;
        internal readonly CancellationTokenSource Deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal Task Completion = Task.CompletedTask;
        internal volatile bool Sending;
        public void Dispose() => Deadline.Dispose();
    }

    internal async Task RunAsync(byte[] first)
    {
        var calls = new Dictionary<uint, Call>();
        uint last = 0;
        try
        {
            while (true)
            {
                var request = await CompanionMessage.ReadAsync(first, true, session.ReadAsync, session.Lifetime)
                    .ConfigureAwait(false);
                if (request.Code == Cancel)
                {
                    if (request.Id > last) throw InvalidMessage();
                    // A cancellation can cross a completed response. Never
                    // allow the same number to address a different operation.
                    if (calls.TryGetValue(request.Id, out var active) && !active.Sending)
                        await active.Deadline.CancelAsync().ConfigureAwait(false);
                }
                else
                {
                    if (request.Id != checked(last + 1)) throw InvalidMessage();
                    last = request.Id;
                    // A peer may have received the reply just before the
                    // corresponding local write continuation ran.
                    var (group, limit) = Capacity(request.Code);
                    if (calls.Values.Count(c => c.Group == group && !c.Completion.IsCompleted) >= limit)
                    {
                        var sending = calls.Values.FirstOrDefault(c => c.Group == group && c.Sending && !c.Completion.IsCompleted);
                        if (sending is not null) await sending.Completion.ConfigureAwait(false);
                    }
                    foreach (var (id, prior) in calls.Where(p => p.Value.Completion.IsCompleted).ToArray())
                    {
                        await prior.Completion.ConfigureAwait(false);
                        calls.Remove(id);
                        prior.Dispose();
                    }
                    if (calls.Values.Count(c => c.Group == group) >= limit) throw InvalidMessage();
                    var call = new Call(group, session.Lifetime);
                    calls.Add(request.Id, call);
                    call.Deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    call.Completion = RespondAsync(request, call);
                }
                first = await session.ReadAsync(session.Lifetime).ConfigureAwait(false);
            }
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
            try { await Task.WhenAll(calls.Values.Select(c => c.Completion)).ConfigureAwait(false); }
            finally
            {
                foreach (var call in calls.Values) call.Dispose();
                _transport?.Dispose();
                _writer.Dispose();
                await Task.WhenAll(
                    _usedManagement ? RetireServicesAsync(true) : Task.CompletedTask,
                    _usedServices ? RetireServicesAsync(false) : Task.CompletedTask).ConfigureAwait(false);
            }
        }
    }

    // The normal dispatch guard quite deliberately rejects calls after
    // revocation. Teardown may only retire this channel on its original worker.
    private async Task RetireServicesAsync(bool management)
    {
        if (workers.GetWorkerConnection() is not { } worker || worker.WorkerEpoch != _epoch) return;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var client = new RuntimeManagementClient(() => worker.ConnectionInfo,
                new DispatchGuard(() => worker.ConnectionInfo,
                    (createHandler ?? RuntimeIpcHttpMessageHandlerFactory.Create)(worker.Endpoint), desktop));
            if (management)
                await client.ManageCompanionAsync(new(_connectionId, false, null),
                    deadline.Token, () => worker.ConnectionInfo).ConfigureAwait(false);
            else
                await client.ExchangeBrowserServiceAsync(new(_connectionId, new(Guid.Empty, "retire", 0, default)),
                    deadline.Token, () => worker.ConnectionInfo).ConfigureAwait(false);
        }
        catch (Exception error) when (error is RuntimeClientException or RuntimeProtocolException or OperationCanceledException
            or IOException or HttpRequestException or InvalidDataException or ObjectDisposedException or TimeoutException)
        {
            // The Runtime also expires an abandoned channel independently.
        }
    }

    private async Task RespondAsync(CompanionMessage request, Call call)
    {
        try
        {
            var reply = await DispatchAsync(request, call.Deadline.Token).ConfigureAwait(false);
            await _writer.WaitAsync(session.Lifetime).ConfigureAwait(false);
            try
            {
                call.Sending = true;
                session.EnsureActive();
                if (call.Deadline.IsCancellationRequested) reply = new(Cancelled, request.Id, []);
                else if (_epoch is not null && workers.GetWorkerConnection()?.WorkerEpoch != _epoch)
                    reply = new(Stale, request.Id, []);
                await reply.WriteAsync(session.WriteAsync, session.Lifetime).ConfigureAwait(false);
            }
            finally { _writer.Release(); }
        }
        catch
        {
            // A partial write or a failed session guard invalidates the stream.
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<CompanionMessage> DispatchAsync(CompanionMessage request, CancellationToken token)
    {
        RuntimeShellNavigationUpdate? update = null;
        RuntimeCompanionMenuRequest? menu = null;
        RuntimeCompanionManagementRequest? management = null;
        RuntimeBrowserPageRequest? browserPage = null;
        RuntimeBrowserChunkRequest? browserChunk = null;
        RuntimeBrowserServiceFrame? service = null;
        try
        {
            switch (request.Code)
            {
                case UpdateNavigation:
                    update = JsonSerializer.Deserialize(request.Body, CompanionJson.Strict.RuntimeShellNavigationUpdate);
                    if (update is null || update.RuntimeInstanceId == Guid.Empty || update.MutationId == Guid.Empty
                        || update.ExpectedRevision < 0 || update.Navigation is null)
                        return new(Invalid, request.Id, []);
                    break;
                case Manage:
                    management = JsonSerializer.Deserialize(request.Body, CompanionJson.Strict.RuntimeCompanionManagementRequest);
                    if (!CompanionManagementRules.Valid(management)) return new(Invalid, request.Id, []);
                    if (!CompanionManagementRules.Allowed(management!.Operation, session.Device.ManagePackages,
                        session.Device.ManageStacks, session.Device.WorkerSettings is not null))
                        return new(Unsupported, request.Id, []);
                    break;
                case ReadMenu:
                    menu = JsonSerializer.Deserialize(request.Body, CompanionJson.Strict.RuntimeCompanionMenuRequest);
                    if (!CompanionMenuRules.Valid(menu)) return new(Invalid, request.Id, []);
                    break;
                case ReadBrowserPage:
                    browserPage = JsonSerializer.Deserialize(request.Body, CompanionJson.Strict.RuntimeBrowserPageRequest);
                    if (!CompanionBrowserRules.Valid(browserPage)) return new(Invalid, request.Id, []);
                    break;
                case ReadBrowserChunk:
                    browserChunk = JsonSerializer.Deserialize(request.Body, CompanionJson.Strict.RuntimeBrowserChunkRequest);
                    if (!CompanionBrowserRules.Valid(browserChunk)) return new(Invalid, request.Id, []);
                    break;
                case BrowserService:
                    service = JsonSerializer.Deserialize(request.Body, CompanionJson.Strict.RuntimeBrowserServiceFrame);
                    if (!CompanionBrowserRules.Valid(service) || service!.Kind == "observe") return new(Invalid, request.Id, []);
                    break;
                case ObserveBrowserService:
                    service = new(new Guid(request.Body, bigEndian: true), "observe", 0, default);
                    if (!CompanionBrowserRules.Valid(service)) return new(Invalid, request.Id, []);
                    break;
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return new(Invalid, request.Id, []); }
        finally { if (request.Code == Manage) Array.Clear(request.Body); }
        try
        {
            session.EnsureActive();
            if (_epoch is null) return new(Unavailable, request.Id, []);
            _transport ??= new RuntimeClientTransport(RequireWorker,
                new DispatchGuard(RequireWorker, (createHandler ?? RuntimeIpcHttpMessageHandlerFactory.Create)(CurrentWorker().Endpoint), desktop),
                new RuntimeClientPolicyOptions
                {
                    MaxJsonRequestBytes = MaxBytes, MaxJsonResponseBytes = MaxBytes, MaxErrorResponseBytes = MaxBytes,
                    MaxStreamEventBytes = 64 * 1024,
                });
            var handshake = await _transport.NegotiateAsync(token).ConfigureAwait(false);
            var packages = request.Code is ReadPackages or WaitPackages;
            var feature = request.Code switch
            {
                ReadBrowserPage or ReadBrowserChunk => RuntimeProtocolFeatures.CompanionBrowserV1,
                BrowserService or ObserveBrowserService => RuntimeProtocolFeatures.CompanionServicesV1,
                ReadPackages or WaitPackages => RuntimeProtocolFeatures.CompanionPackagesV1,
                ReadMenu => RuntimeProtocolFeatures.CompanionMenuV1,
                Manage => RuntimeProtocolFeatures.CompanionManagementV1,
                _ => RuntimeProtocolFeatures.ShellNavigationV1,
            };
            if (!handshake.SupportedFeatures.Contains(feature, StringComparer.Ordinal))
                return new(Unsupported, request.Id, []);
            var instance = handshake.RuntimeInstanceId;
            using var client = new RuntimeManagementClient(_transport);
            byte[] body;
            if (management is not null)
            {
                if (management.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                var supportsStacks = handshake.SupportedFeatures.Contains(RuntimeProtocolFeatures.CompanionStacksV1, StringComparer.Ordinal);
                if (!supportsStacks && CompanionManagementRules.Stack(management.Operation)) return new(Unsupported, request.Id, []);
                var stacks = supportsStacks && session.Device.ManageStacks;
                var fields = CompanionSettingRules.Operation(management.Operation);
                if (fields && !handshake.SupportedFeatures.Contains(RuntimeProtocolFeatures.CompanionWorkerSettingsV1, StringComparer.Ordinal))
                    return new(Unsupported, request.Id, []);
                var grants = fields ? session.Device.WorkerSettings!.Split(' ') : null;
                if (grants is not null && management.Id is { } id && !grants.Contains(id, StringComparer.Ordinal))
                    return new(Unsupported, request.Id, []);
                if (!CompanionManagementRules.Browse(management.Operation)) _usedManagement = true;
                var result = await client.ManageCompanionAsync(new(_connectionId, session.Device.ManagePackages, management)
                    { ManageStacks = stacks, WorkerSettings = fields ? session.Device.WorkerSettings : null },
                    token, RequireWorker).ConfigureAwait(false);
                if (result.ManagePackages != session.Device.ManagePackages || result.ManageStacks != stacks
                    || !CompanionManagementRules.Matches(management, result)
                    || result.Settings?.Fields.Any(row => !grants!.Contains(row.Identity, StringComparer.Ordinal)) == true)
                    return new(Unavailable, request.Id, []);
                body = JsonSerializer.SerializeToUtf8Bytes(result, CompanionJson.Strict.RuntimeCompanionManagementResult);
            }
            else if (service is not null)
            {
                if (service.Presentation is { } page && page.Key.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                if (service.Kind != "preload") _usedServices = true;
                var result = await client.ExchangeBrowserServiceAsync(new(_connectionId, service), token, RequireWorker)
                    .ConfigureAwait(false);
                if (!CompanionBrowserRules.Matches(service, result) || result.Kind == "launch" && !desktop)
                    return new(Unavailable, request.Id, []);
                body = JsonSerializer.SerializeToUtf8Bytes(result, CompanionJson.Strict.RuntimeBrowserServiceFrame);
            }
            else if (menu is not null)
            {
                if (menu.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                var result = await client.ReadCompanionMenuAsync(menu, token, RequireWorker).ConfigureAwait(false);
                if (!CompanionMenuRules.Matches(menu, result)) return new(Unavailable, request.Id, []);
                body = JsonSerializer.SerializeToUtf8Bytes(result, CompanionJson.Strict.RuntimeCompanionMenuPage);
            }
            else if (browserPage is not null)
            {
                if (browserPage.Key.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                var result = await client.ReadBrowserPageAsync(browserPage, token, RequireWorker).ConfigureAwait(false);
                if (!CompanionBrowserRules.Matches(browserPage, result)) return new(Unavailable, request.Id, []);
                body = JsonSerializer.SerializeToUtf8Bytes(result, CompanionJson.Strict.RuntimeBrowserPage);
            }
            else if (browserChunk is not null)
            {
                if (browserChunk.Key.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                var result = await client.ReadBrowserChunkAsync(browserChunk, token, RequireWorker).ConfigureAwait(false);
                if (!CompanionBrowserRules.Matches(browserChunk, result)) return new(Unavailable, request.Id, []);
                body = JsonSerializer.SerializeToUtf8Bytes(result, CompanionJson.Strict.RuntimeBrowserChunk);
            }
            else if (update is not null)
            {
                if (update.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                var commit = await client.UpdateShellNavigationAsync(update, token, RequireWorker).ConfigureAwait(false);
                if (commit.Current.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                body = JsonSerializer.SerializeToUtf8Bytes(commit, CompanionJson.Strict.RuntimeShellNavigationCommit);
            }
            else
            {
                if ((packages || request.Code == WaitNavigation)
                    && new Guid(request.Body.AsSpan(0, 16), bigEndian: true) != instance)
                    return new(Stale, request.Id, []);
                var page = packages ? BinaryPrimitives.ReadInt32BigEndian(request.Body.AsSpan(^4)) : 0;
                if (page < 0) return new(Invalid, request.Id, []);
                long cursor = 0;
                if (request.Code is WaitNavigation or WaitPackages)
                {
                    cursor = BinaryPrimitives.ReadInt64BigEndian(request.Body.AsSpan(16));
                    if (cursor < 0) return new(Invalid, request.Id, []);
                    await WaitForChangeAsync(client, instance, cursor, packages, token).ConfigureAwait(false);
                }
                if (packages)
                {
                    var result = await client.GetCompanionPackagesAsync(page, token, RequireWorker).ConfigureAwait(false);
                    if (result.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                    if (result.SequenceId < cursor || !CompanionPackageRules.ValidPage(result, page))
                        return new(Unavailable, request.Id, []);
                    body = JsonSerializer.SerializeToUtf8Bytes(result, CompanionJson.Strict.RuntimeCompanionPackagePage);
                }
                else
                {
                    var snapshot = await client.GetShellNavigationAsync(token, RequireWorker).ConfigureAwait(false);
                    if (snapshot.RuntimeInstanceId != instance) return new(Stale, request.Id, []);
                    body = JsonSerializer.SerializeToUtf8Bytes(snapshot, CompanionJson.Strict.RuntimeShellNavigationSnapshot);
                }
            }
            return body.Length <= MaxBytes ? new(Ok, request.Id, body) : new(Unavailable, request.Id, []);
        }
        catch (WorkerChangedException) { return new(Stale, request.Id, []); }
        catch (RuntimeProtocolException) { return new(Unsupported, request.Id, []); }
        catch (RuntimeClientException error)
        {
            // Never forward backend problems, local URLs, headers or logs.
            var code = error.StatusCode switch
            {
                HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge => Invalid,
                HttpStatusCode.Conflict when error.ErrorCode == "runtime.v1.stale-generation" => Stale,
                HttpStatusCode.Conflict => Conflict,
                _ => Unavailable,
            };
            return new(code, request.Id, []);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or HttpRequestException
            or IOException or InvalidDataException or JsonException or ObjectDisposedException or ArgumentException)
        {
            return new(token.IsCancellationRequested ? Cancelled : Unavailable, request.Id, []);
        }
    }

    private static async Task WaitForChangeAsync(RuntimeManagementClient client, Guid instance, long cursor, bool packages,
        CancellationToken token)
    {
        // The Runtime owns replay and gap detection. Only return a fresh
        // projection; unrelated events and diagnostic payloads stay on the Host.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await foreach (var item in client.StreamRuntimeEventsAsync(cursor, wait.Token).ConfigureAwait(false))
            {
                if (item.RuntimeInstanceId != instance) throw new WorkerChangedException();
                if (item.Kind == RuntimeEventKind.Snapshot || item.SequenceId != cursor + 1) return;
                if (packages ? item.Kind is RuntimeEventKind.SessionGenerationChanged or RuntimeEventKind.BootstrapStateChanged
                    or RuntimeEventKind.OperationPhaseChanged or RuntimeEventKind.SnapshotMetadataChanged
                    or RuntimeEventKind.PackageRecoveryStarted or RuntimeEventKind.PackageRecoverySucceeded
                    or RuntimeEventKind.PackageRecoverySuspended : item.Kind == RuntimeEventKind.ShellNavigationChanged) return;
                cursor = item.SequenceId;
            }
            throw new EndOfStreamException();
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !token.IsCancellationRequested) { }
    }

    private RuntimeWorkerConnection CurrentWorker()
    {
        session.EnsureActive();
        var current = workers.GetWorkerConnection();
        if (current is null || current.WorkerEpoch != _epoch) throw new WorkerChangedException();
        return current;
    }

    private RuntimeConnectionInfo RequireWorker() => CurrentWorker().ConnectionInfo;

    private sealed class WorkerChangedException : Exception;

    private sealed class DispatchGuard(Func<RuntimeConnectionInfo> check, HttpMessageHandler inner, bool desktop) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            check();
            if (desktop) request.Headers.Add(CompanionPackageRules.DesktopHeader, "1");
            return base.SendAsync(request, token);
        }
    }
}
