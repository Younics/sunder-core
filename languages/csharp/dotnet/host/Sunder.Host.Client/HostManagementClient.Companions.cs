using System.Net;
using System.Net.Http.Json;
using Sunder.Companions;
using Sunder.Host.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.Host.Client;

public sealed partial class HostManagementClient
{
    public async Task<HostCompanionStatus> GetCompanionStatusAsync(
        HostHandshakeResponse host, CancellationToken cancellationToken = default)
    {
        var connection = RequireLocalOwner(host);
        using var request = CreateRequest(HttpMethod.Get, CompanionPath(host), connection);
        var status = await SendAsync(request, ReadOwnerResponseAsync<HostCompanionStatus>,
            cancellationToken).ConfigureAwait(false);
        CheckStatus(host, connection, status);
        return status;
    }

    public async Task<HostCompanionReply> SubmitCompanionCommandAsync(
        HostHandshakeResponse host, HostCompanionCommand command, CancellationToken cancellationToken = default)
    {
        var connection = RequireLocalOwner(host);
        if (command.HostId != host.HostId || command.ExpectedOwnerRevision == Guid.Empty)
            throw new ArgumentException("The command needs a current local Host selection.", nameof(command));
        var desktop = command.Action == HostCompanionActions.LaunchDesktop;
        if ((desktop || command.Action == HostCompanionActions.LaunchBrowser)
            && HostProtocolCompatibility.GetIncompatibility(host, desktop
                ? HostProtocolFeatures.DesktopWorkspaceV1 : HostProtocolFeatures.BrowserWorkspaceV1) is not null)
            throw new InvalidOperationException("This Host cannot open a local Browser workspace.");
        if (command.Action == HostCompanionActions.EnableDirect
            ? !CompanionDirect.Valid(command.Direct)
                || HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionDirectV1) is not null
            : command.Direct is not null)
            throw new InvalidOperationException("This Host cannot open the selected network addresses.");
        if (command.Action == HostCompanionActions.SetWorkerSettings
            ? command.DeviceId is null || command.DeviceId == Guid.Empty || command.Approval is not null
                || command.ManagePackages || command.ManageStacks || command.RecoveryChallengeId is not null
                || command.WorkerSettings != "" && !CompanionFieldGrants.Valid(command.WorkerSettings)
                || HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionWorkerSettingsV1) is not null
            : command.WorkerSettings is not null)
            throw new InvalidOperationException("This Host cannot change access to Worker settings.");
        if (command.ManageStacks && command.Action is not (HostCompanionActions.Approve or HostCompanionActions.SetStackManagement)
            || command.Action == HostCompanionActions.SetStackManagement && (command.DeviceId is null || command.DeviceId == Guid.Empty
                || command.Approval is not null || command.RecoveryChallengeId is not null || command.ManagePackages)
            || (command.ManageStacks || command.Action == HostCompanionActions.SetStackManagement)
                && HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionStacksV1) is not null)
            throw new InvalidOperationException("This Host cannot change the device’s Stack permissions.");
        if (command.Action == HostCompanionActions.SetPackageManagement &&
            (command.DeviceId is null || command.DeviceId == Guid.Empty || command.Approval is not null
                || command.RecoveryChallengeId is not null
                || HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionSyncV1) is not null))
            throw new InvalidOperationException("This Host cannot change the device's package permissions.");
        if ((command.HubLink is not null) != (command.Action == HostCompanionActions.LinkHub)
            || command.HubLink is { } linkRequest && (linkRequest.Origin != CompanionOrigin.Current
                || !CompanionHost.IsHex(linkRequest.Account, 12) || !CompanionHost.ValidName(linkRequest.Name)
                || !CompanionHost.IsHex(linkRequest.Verifier, 64) || !CompanionHost.IsHex(linkRequest.Approval, 64))
            || command.Action is HostCompanionActions.LinkHub or HostCompanionActions.UnlinkHub
                && HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionSyncV1) is not null)
            throw new InvalidOperationException("This Host cannot accept the Hub request.");
        using var request = CreateRequest(HttpMethod.Post, CompanionPath(host), connection);
        request.Content = JsonContent.Create(command);
        var reply = await SendAsync(request, ReadOwnerResponseAsync<HostCompanionReply>,
            cancellationToken).ConfigureAwait(false);
        var expected = CheckStatus(host, connection, reply.Status);
        if (desktop != reply.DesktopLaunchId.HasValue || reply.DesktopLaunchId == Guid.Empty)
            throw new InvalidDataException("Unexpected local Desktop handoff.");
        if (desktop || command.Action == HostCompanionActions.LaunchBrowser)
        {
            if (reply.InvitationLink is not null || reply.Recovery is not null || reply.BrowserLink is not { } address
                || reply.Status.OwnerRevision != command.ExpectedOwnerRevision || !desktop && reply.Status.RelayOrigin != CompanionOrigin.Current)
                throw new InvalidDataException("Unexpected local Browser workspace.");
            var workspace = desktop ? CompanionHost.ParseDesktop(address, out _, out _) : CompanionHost.ParseWorkspace(address, out _);
            if (workspace.Id != host.HostId
                || workspace.Route != host.SupervisorInstanceId.ToString("N"))
                throw new InvalidDataException("Unexpected local Browser workspace.");
            return reply;
        }
        var closed = command.Action is HostCompanionActions.Close or HostCompanionActions.PrepareRecovery
            or HostCompanionActions.Recover;
        if (reply.BrowserLink is not null || reply.Status.OwnerRevision == command.ExpectedOwnerRevision
            || closed != (expected is null)
            || (command.Action == HostCompanionActions.Invite) != (reply.InvitationLink is not null)
            || (command.Action == HostCompanionActions.PrepareRecovery) != (reply.Recovery is not null)
            || reply.Recovery is { } recovery && (recovery.ChallengeId == Guid.Empty || recovery.ExpiresAt == default)
            || command.Action == HostCompanionActions.Cancel && reply.Status.InvitationExpiresAt is not null
            || command.Action == HostCompanionActions.EnableDirect && reply.Status.Direct != command.Direct
            || command.Action == HostCompanionActions.LinkHub && (reply.Status.HubName != command.HubLink!.Name
                || reply.Status.HubAccount != command.HubLink.Account)
            || command.Action == HostCompanionActions.UnlinkHub && reply.Status.HubName is not null
            || command.Action == HostCompanionActions.Revoke && reply.Status.Devices.Any(d => d.DeviceId == command.DeviceId)
            || command.Action == HostCompanionActions.SetPackageManagement && !reply.Status.Devices.Any(
                d => d.DeviceId == command.DeviceId && d.ManagePackages == command.ManagePackages)
            || command.Action == HostCompanionActions.SetStackManagement && !reply.Status.Devices.Any(
                d => d.DeviceId == command.DeviceId && d.ManageStacks == command.ManageStacks)
            || command.Action == HostCompanionActions.SetWorkerSettings && !reply.Status.Devices.Any(
                d => d.DeviceId == command.DeviceId && (d.WorkerSettings ?? "") == command.WorkerSettings)
            || command.Action == HostCompanionActions.Approve && (command.Approval is not { } claim
                || claim.HostFingerprint != expected?.Fingerprint || reply.Status.InvitationExpiresAt is not null
                || !reply.Status.Devices.Any(d => d.Name == claim.DeviceName && d.Fingerprint == claim.DeviceFingerprint
                    && d.ManagePackages == command.ManagePackages && d.ManageStacks == command.ManageStacks && d.WorkerSettings is null)))
            throw new InvalidDataException("Unexpected companion command response.");
        if (reply.InvitationLink is { } link && (reply.Status.InvitationExpiresAt is null
            || reply.Status.RelayOrigin != CompanionOrigin.Current
            || CompanionHost.ParseLink(link, out _, out var direct) != expected || direct != reply.Status.Direct))
            throw new InvalidDataException("The invitation does not identify this Host.");
        return reply;
    }

    private static string CompanionPath(HostHandshakeResponse host) => $"v1/companions/{host.SupervisorInstanceId:D}";

    private RuntimeConnectionInfo RequireDesktop(HostHandshakeResponse host, Guid launchId)
    {
        var connection = RequireLocalOwner(host);
        if (launchId == Guid.Empty || HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.DesktopWorkspaceV1) is not null)
            throw new InvalidOperationException("This Host cannot confirm a Desktop launch.");
        return connection;
    }

    // The local launcher keeps this response open for the entire browser
    // lifetime. Never reconnect a lost attachment or follow another instance.
    public async Task WatchDesktopAsync(HostHandshakeResponse host, Guid launchId, Action attached,
        Action<HostDesktopWindow> show, CancellationToken cancellationToken)
    {
        var connection = RequireDesktop(host, launchId);
        using var request = CreateRequest(HttpMethod.Post, $"{CompanionPath(host)}/desktop/{launchId:D}", connection);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);
        EnsureResponseOrigin(request, response);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/octet-stream")
            throw new InvalidDataException("Invalid Desktop attachment.");
        var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        var header = new byte[16];
        await source.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
        deadline.Token.ThrowIfCancellationRequested();
        if (new Guid(header, bigEndian: true) != launchId || _getConnection() != connection)
            throw new InvalidDataException("The local Desktop launch changed.");
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        attached();
        var frame = header.AsMemory(0, 1);
        while (await source.ReadAsync(frame, cancellationToken).ConfigureAwait(false) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = (HostDesktopWindow)header[0];
            if (!Enum.IsDefined(window) || _getConnection() != connection)
                throw new InvalidDataException("Unexpected Desktop window request.");
            show(window);
        }
    }

    public async Task DesktopHandoffAsync(HostHandshakeResponse host, Guid launchId, bool abandon,
        CancellationToken cancellationToken)
    {
        var connection = RequireDesktop(host, launchId);
        using var request = CreateRequest(abandon ? HttpMethod.Delete : HttpMethod.Get,
            $"{CompanionPath(host)}/desktop/{launchId:D}", connection);
        var confirmed = await SendAsync(request, ReadOwnerResponseAsync<Guid>, cancellationToken).ConfigureAwait(false);
        if (_getConnection() != connection || confirmed != launchId)
            throw new InvalidDataException("The local Desktop launch changed.");
    }

    private RuntimeConnectionInfo RequireLocalOwner(HostHandshakeResponse host)
    {
        if (HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionManagementV1) is not null
            || _getConnection() is not { } connection || connection.RuntimeUrl is not { IsAbsoluteUri: true } uri
            || !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0 || uri.Query.Length != 0
            || (uri.Host != "localhost" && !(IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address))))
            throw new InvalidOperationException("Companion management requires a compatible local Supervisor.");
        return connection;
    }

    private CompanionHost? CheckStatus(HostHandshakeResponse host, RuntimeConnectionInfo connection, HostCompanionStatus status)
    {
        if (_getConnection() != connection || status is null || status.HostId != host.HostId
            || status.SupervisorInstanceId != host.SupervisorInstanceId || status.OwnerRevision == Guid.Empty
            || status.Direct is not null && (status.Identity is null || !CompanionDirect.Valid(status.Direct))
            || status.Devices.Count > 32 || (status.HubAccount is null) != (status.HubName is null)
            || status.HubName is not null && (!CompanionHost.ValidName(status.HubName)
                || !CompanionHost.IsHex(status.HubAccount, 12)))
            throw new InvalidDataException("The local companion management session changed.");
        if (status.RelayOrigin is { } origin) CompanionOrigin.Require(origin);
        if (status.Identity is not { } identity)
        {
            if (status.RelayReady || status.InvitationExpiresAt is not null || status.Pending is not null
                || status.Devices.Count != 0 || status.HubName is not null)
                throw new InvalidDataException("Inconsistent closed companion state.");
            return null;
        }
        var expected = new CompanionHost(host.HostId, identity.Fingerprint, identity.Route);
        expected.Validate();
        var ids = new HashSet<Guid> { Guid.Empty };
        var keys = new HashSet<string>(StringComparer.Ordinal) { expected.Fingerprint };
        foreach (var device in status.Devices)
        {
            if (device is null || device.Synced && status.HubName is null
                || device.WorkerSettings is not null && !CompanionFieldGrants.Valid(device.WorkerSettings)
                || !ids.Add(device.DeviceId) || !CompanionHost.ValidName(device.Name)
                || !CompanionHost.IsHex(device.Fingerprint, 64) || !keys.Add(device.Fingerprint)
                || device.PairedAt == default || device.PairedAt.Offset != TimeSpan.Zero)
                throw new InvalidDataException("Invalid companion device list.");
        }
        if (status.Pending is { } pending && (pending.HostId != expected.Id || pending.HostFingerprint != expected.Fingerprint
            || pending.RequestId == Guid.Empty || !CompanionHost.IsHex(pending.DeviceFingerprint, 64)
            || !CompanionHost.ValidName(pending.DeviceName) || keys.Contains(pending.DeviceFingerprint)
            || status.InvitationExpiresAt is null))
            throw new InvalidDataException("Unexpected companion approval request.");
        return expected;
    }

    private static Task<T> ReadOwnerResponseAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        return ReadRequiredJsonAsync<T>(response.Content, token);
    }
}
