using System.Net.WebSockets;
using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.Host.Supervisor;

// A relay connection can only submit sockets to the exact activation it was
// given. It has no handle to the local management methods or a later activation.
internal sealed record CompanionListener(
    CompanionHost Host, CancellationToken Lifetime, Func<WebSocket, CancellationToken, Task<CompanionSession>> AcceptAsync);

internal sealed class CompanionControlConflictException : Exception;

internal sealed class CompanionOwner(Guid hostId, Guid instanceId, Func<CompanionIdentityStore> identity,
    TimeProvider? clock = null, CompanionTunnel? tunnel = null, bool localBrowser = false,
    DesktopAssets? desktopAssets = null, RuntimeWorkerCoordinator? desktopWorker = null,
    DesktopPreferenceStore? desktopPreferences = null) : IAsyncDisposable
{
    private sealed record Recovery(HostCompanionRecovery Challenge, long Started, CompanionIdentityStore.RecoveryState State);
    private static readonly TimeSpan RecoveryLifetime = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Task> _localConnections = [];
    private readonly List<Task> _workspaceConnections = [];
    private BrowserWorkspace? _workspace;
    private DesktopShell? _desktop;
    private Guid _revision = Guid.NewGuid();
    private CompanionAccess? _access;
    private CompanionNetwork? _network;
    private Recovery? _recovery;
    private bool _disposed;

    internal HostCompanionStatus Status()
    {
        Enter();
        try { return Snapshot(); }
        finally { _gate.Release(); }
    }

    internal Task AttachDesktopAsync(Guid launch, Stream response, CancellationToken token)
    {
        DesktopShell current;
        Enter();
        try
        {
            if (_desktop is null || _desktop.Id != launch) throw new CompanionControlConflictException();
            current = _desktop;
        }
        finally { _gate.Release(); }
        return current.AttachAsync(response, token);
    }

    internal async Task DesktopHandoffAsync(Guid launch, bool abandon, CancellationToken token)
    {
        DesktopShell current;
        Enter();
        try
        {
            if (_desktop is null || _desktop.Id != launch) throw new CompanionControlConflictException();
            current = _desktop;
            if (abandon) _desktop = null;
        }
        finally { _gate.Release(); }
        // Never hold the owner lock while waiting for a browser process.
        if (abandon)
        {
            await current.DisposeAsync().ConfigureAwait(false);
            return;
        }
        if (!await current.Authenticated.WaitAsync(token).ConfigureAwait(false))
            throw new CompanionControlConflictException();
        Enter();
        try
        {
            if (_desktop != current || current.Retired) throw new CompanionControlConflictException();
        }
        finally { _gate.Release(); }
    }

    internal CompanionListener? CaptureListener()
    {
        Enter();
        try { return _access?.Listener; }
        finally { _gate.Release(); }
    }

    // Capture and register the handler together. A close cancels pending
    // upgrades and joins this activation's handlers before reopening the vault.
    internal Task? TryServeBrowser(Func<CompanionListener, CompanionTunnel, Task> serve, bool workspace = false)
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            if (_disposed || tunnel is null) return null;
            if (workspace)
            {
                if (_workspace is null) return null;
                _workspaceConnections.RemoveAll(t => t.IsCompleted);
                if (_workspaceConnections.Count >= 2 * CompanionRelayProtocol.MaxAdmissions) return null;
                var task = serve(_workspace.Listener, tunnel);
                _workspaceConnections.Add(task);
                return task;
            }
            if (_access is not { Closed: false }) return null;
            _localConnections.RemoveAll(t => t.IsCompleted);
            if (_localConnections.Count >= CompanionRelayProtocol.MaxAdmissions + CompanionRelayProtocol.MaxSessions)
                return null;
            var handler = serve(_access.Listener, tunnel);
            _localConnections.Add(handler);
            return handler;
        }
        finally { _gate.Release(); }
    }

    private HostCompanionStatus Snapshot() => (_access?.Describe(instanceId, _revision)
        ?? new(hostId, instanceId, _revision, null, [], null, null)) with
        { RelayOrigin = CompanionOrigin.ForStatus, Direct = _network?.Addresses };

    // Never queue an owner action behind vault UI, revocation or shutdown.
    // A competing caller must get fresh status before making a new decision.
    private void Enter()
    {
        if (!_gate.Wait(0)) throw new CompanionControlConflictException();
        if (!_disposed) return;
        _gate.Release();
        throw new ObjectDisposedException(nameof(CompanionOwner));
    }

    internal static bool Valid(HostCompanionCommand command)
        => command.HostId != Guid.Empty && command.ExpectedOwnerRevision != Guid.Empty
            && (command.Action is HostCompanionActions.LaunchDesktop or HostCompanionActions.Close
                || CompanionOrigin.ForStatus is not null)
            && (!command.ManagePackages || command.Action is HostCompanionActions.Approve or HostCompanionActions.SetPackageManagement)
            && (!command.ManageStacks || command.Action is HostCompanionActions.Approve or HostCompanionActions.SetStackManagement)
            && (command.Action == HostCompanionActions.SetWorkerSettings
                ? command.WorkerSettings == "" || CompanionFieldGrants.Valid(command.WorkerSettings)
                : command.WorkerSettings is null)
            && (command.Action == HostCompanionActions.LinkHub) == (command.HubLink is not null)
            && (command.Action == HostCompanionActions.EnableDirect
                ? CompanionDirect.Valid(command.Direct) : command.Direct is null)
            && (command.Action == HostCompanionActions.Recover) == (command.RecoveryChallengeId is not null)
            && command.Action switch
            {
                HostCompanionActions.Provision or HostCompanionActions.Open or HostCompanionActions.Close
                    or HostCompanionActions.Invite or HostCompanionActions.Cancel or HostCompanionActions.PrepareRecovery
                    or HostCompanionActions.UnlinkHub or HostCompanionActions.EnableDirect or HostCompanionActions.LaunchBrowser
                    or HostCompanionActions.LaunchDesktop
                    => command.Approval is null && command.DeviceId is null,
                HostCompanionActions.LinkHub => command.Approval is null && command.DeviceId is null
                    && command.HubLink is { } link && CompanionHost.ValidName(link.Name)
                    && CompanionHost.IsHex(link.Account, 12)
                    && CompanionHost.IsHex(link.Approval, 64) && CompanionHost.IsHex(link.Verifier, 64)
                    && link.Origin == CompanionOrigin.Current,
                HostCompanionActions.Recover => command.Approval is null && command.DeviceId is null
                    && command.RecoveryChallengeId != Guid.Empty,
                HostCompanionActions.Approve => command.DeviceId is null && command.Approval is { } claim
                    && claim.RequestId != Guid.Empty && claim.HostId == command.HostId
                    && CompanionHost.IsHex(claim.HostFingerprint, 64) && CompanionHost.IsHex(claim.DeviceFingerprint, 64)
                    && CompanionPairing.ValidName(claim.DeviceName),
                HostCompanionActions.Revoke or HostCompanionActions.SetPackageManagement or HostCompanionActions.SetStackManagement
                    or HostCompanionActions.SetWorkerSettings
                    => command.Approval is null && command.DeviceId is { } id && id != Guid.Empty,
                _ => false,
            };

    internal async Task<HostCompanionReply> ApplyAsync(HostCompanionCommand command, CancellationToken token)
    {
        if (!Valid(command)) throw new ArgumentException("Invalid companion command.", nameof(command));
        Enter();
        try
        {
            token.ThrowIfCancellationRequested();
            if (command.HostId != hostId || command.ExpectedOwnerRevision != _revision)
                throw new CompanionControlConflictException();
            if (command.Action == HostCompanionActions.LaunchDesktop)
            {
                if (desktopAssets is null) throw new CompanionControlConflictException();
                var next = await DesktopShell.StartAsync(desktopAssets, hostId, instanceId, _clock, desktopWorker,
                    desktopPreferences, token).ConfigureAwait(false);
                try
                {
                    if (_desktop is not null) await _desktop.DisposeAsync().ConfigureAwait(false);
                    if (_workspace is not null)
                    {
                        await _workspace.DisposeAsync().ConfigureAwait(false);
                        _workspace = null;
                        await Task.WhenAll(_workspaceConnections).ConfigureAwait(false);
                        _workspaceConnections.Clear();
                    }
                    token.ThrowIfCancellationRequested();
                    _desktop = next;
                    return new(Snapshot(), null) { BrowserLink = next.Launch(), DesktopLaunchId = next.Id };
                }
                catch
                {
                    await next.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            if (command.Action == HostCompanionActions.LaunchBrowser)
            {
                if (!localBrowser || tunnel is null) throw new CompanionControlConflictException();
                if (_desktop is not null)
                {
                    await _desktop.DisposeAsync().ConfigureAwait(false);
                    _desktop = null;
                }
                _workspace ??= new BrowserWorkspace(hostId, instanceId, _clock);
                return new(Snapshot(), null) { BrowserLink = _workspace.Launch() };
            }

            string? link = null;
            var recovery = _recovery;
            _recovery = null;
            switch (command.Action)
            {
                case HostCompanionActions.PrepareRecovery when _access is null:
                    var state = identity().PrepareRecovery();
                    _recovery = new(new(Guid.NewGuid(), _clock.GetUtcNow() + RecoveryLifetime), _clock.GetTimestamp(), state);
                    break;
                case HostCompanionActions.Recover when _access is null:
                    if (recovery is null || recovery.Challenge.ChallengeId != command.RecoveryChallengeId
                        || _clock.GetElapsedTime(recovery.Started) >= RecoveryLifetime
                        || _clock.GetUtcNow() >= recovery.Challenge.ExpiresAt)
                        throw new CompanionControlConflictException();
                    // Invalidate the revision even on an uncertain storage result.
                    _revision = Guid.NewGuid();
                    identity().Recover(recovery.State, token);
                    break;
                case HostCompanionActions.Provision or HostCompanionActions.Open when _access is null:
                    var store = identity();
                    if (command.Action == HostCompanionActions.Provision) store.Provision(token);
                    token.ThrowIfCancellationRequested();
                    var access = store.Open();
                    if (token.IsCancellationRequested || access.Listener.Host.Id != hostId)
                    {
                        await access.DisposeAsync().ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        throw CompanionKeyVault.Invalid();
                    }
                    _access = access;
                    if (tunnel is not null) access.Start(tunnel);
                    break;
                case HostCompanionActions.Close when _access is not null:
                    await CloseAsync().ConfigureAwait(false);
                    break;
                case HostCompanionActions.LinkHub when _access is not null:
                    _revision = Guid.NewGuid();
                    await _access.LinkAsync(command.HubLink!, token).ConfigureAwait(false);
                    break;
                case HostCompanionActions.UnlinkHub when _access is not null:
                    _revision = Guid.NewGuid();
                    await _access.UnlinkAsync().ConfigureAwait(false);
                    break;
                case HostCompanionActions.EnableDirect when _access is not null && tunnel is not null
                    && _network is null && Snapshot().InvitationExpiresAt is null:
                    _network = await CompanionNetwork.OpenAsync(command.Direct!, _access.Listener, tunnel, token)
                        .ConfigureAwait(false);
                    break;
                case HostCompanionActions.Invite when _access is not null:
                    var (invitation, _) = _access.Invite(_network?.Addresses);
                    using (invitation) link = invitation.CreateLink();
                    break;
                case HostCompanionActions.Cancel when _access is not null:
                    _access.CancelInvitation();
                    break;
                case HostCompanionActions.Approve when _access is not null:
                    await _access.ApproveAsync(command.Approval!, command.ManagePackages, command.ManageStacks).ConfigureAwait(false);
                    break;
                case HostCompanionActions.SetWorkerSettings when _access is not null:
                    if (!await _access.SetWorkerSettingsAsync(command.DeviceId!.Value, command.WorkerSettings!).ConfigureAwait(false))
                        throw new CompanionControlConflictException();
                    break;
                case HostCompanionActions.SetStackManagement when _access is not null:
                    if (!await _access.SetStackManagementAsync(command.DeviceId!.Value, command.ManageStacks).ConfigureAwait(false))
                        throw new CompanionControlConflictException();
                    break;
                case HostCompanionActions.SetPackageManagement when _access is not null:
                    if (!await _access.SetPackageManagementAsync(command.DeviceId!.Value, command.ManagePackages).ConfigureAwait(false))
                        throw new CompanionControlConflictException();
                    break;
                case HostCompanionActions.Revoke when _access is not null:
                    if (!await _access.RevokeAsync(command.DeviceId!.Value).ConfigureAwait(false))
                        throw new CompanionControlConflictException();
                    break;
                default:
                    throw new CompanionControlConflictException();
            }

            if (_revision == command.ExpectedOwnerRevision) _revision = Guid.NewGuid();
            return new(Snapshot(), link, _recovery?.Challenge);
        }
        catch (Exception error) when (_access is { Closed: true })
        {
            // A write may have reached disk. Make the closed state observable
            // and require a new explicit open instead of retrying the mutation.
            _revision = Guid.NewGuid();
            await CloseAsync().ConfigureAwait(false);
            throw new IOException("Companion state needs to be reopened.", error);
        }
        catch (UnauthorizedAccessException) when (_access is not null)
        {
            throw new CompanionControlConflictException();
        }
        finally { _gate.Release(); }
    }

    private async ValueTask CloseAsync()
    {
        var previous = _access;
        _access = null;
        if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
        if (_network is { } network)
        {
            _network = null;
            await network.DisposeAsync().ConfigureAwait(false);
        }
        await Task.WhenAll(_localConnections).ConfigureAwait(false);
        _localConnections.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _recovery = null;
            if (_desktop is not null) await _desktop.DisposeAsync().ConfigureAwait(false);
            if (_workspace is not null) await _workspace.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(_workspaceConnections).ConfigureAwait(false);
            await CloseAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
