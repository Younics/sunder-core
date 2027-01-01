namespace Sunder.Host.Contracts;

// Requests to bring an existing trusted surface forward. No arguments,
// enrollment, installation, or confirmation can travel on this stream.
public enum HostDesktopWindow : byte
{
    Devices = 1,
    RemoteAccess = 2,
    Packages = 3,
}

// Local Supervisor control only. The encrypted companion channel never accepts
// these commands and carries no Supervisor management credentials.
public static class HostCompanionActions
{
    public const string Provision = "provision";
    public const string Open = "open";
    public const string Close = "close";
    public const string Invite = "invite";
    public const string Cancel = "cancel";
    public const string Approve = "approve";
    public const string Revoke = "revoke";
    public const string SetPackageManagement = "set-package-management";
    public const string SetStackManagement = "set-stack-management";
    public const string SetWorkerSettings = "set-worker-settings";
    public const string PrepareRecovery = "prepare-recovery";
    public const string Recover = "recover";
    public const string LinkHub = "link-hub";
    public const string UnlinkHub = "unlink-hub";
    public const string EnableDirect = "enable-direct";
    public const string LaunchBrowser = "launch-browser";
    public const string LaunchDesktop = "launch-desktop";
}

public sealed record HostCompanionIdentity(string Fingerprint, string Route);

public sealed record HostCompanionDevice(Guid DeviceId, string Name, string Fingerprint, DateTimeOffset PairedAt,
    bool ManagePackages = false)
{
    public bool Synced { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManageStacks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkerSettings { get; init; }
}

public sealed record HostCompanionClaim(
    Guid RequestId, Guid HostId, string HostFingerprint, string DeviceName, string DeviceFingerprint);

public sealed record HostCompanionStatus(
    Guid HostId,
    Guid SupervisorInstanceId,
    Guid OwnerRevision,
    HostCompanionIdentity? Identity,
    IReadOnlyList<HostCompanionDevice> Devices,
    DateTimeOffset? InvitationExpiresAt,
    HostCompanionClaim? Pending)
{
    private IReadOnlyList<HostCompanionDevice> _devices = Array.AsReadOnly(Devices.ToArray());
    public bool RelayReady { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Direct { get; init; }
    public string? RelayOrigin { get; init; }
    public string? HubName { get; init; }
    public string? HubAccount { get; init; }

    public IReadOnlyList<HostCompanionDevice> Devices
    {
        get => _devices;
        init => _devices = Array.AsReadOnly(value.ToArray());
    }
}

public sealed record HostCompanionRecovery(Guid ChallengeId, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"Companion recovery expires at {ExpiresAt:O}";
}

public sealed record HostCompanionLink(string Name, string Origin, string Approval, string Verifier, string Account)
{
    public override string ToString() => "Host link approval";
}

public sealed record HostCompanionCommand(
    Guid HostId, Guid ExpectedOwnerRevision, string Action, HostCompanionClaim? Approval = null,
    Guid? DeviceId = null, Guid? RecoveryChallengeId = null, bool ManagePackages = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HostCompanionLink? HubLink { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Direct { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManageStacks { get; init; }
    // Only SetWorkerSettings accepts this field. An empty string revokes all.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkerSettings { get; init; }

    public override string ToString() => $"Host companion command (revision {ExpectedOwnerRevision})";
}

// Only the original invite response carries the secret. It must not appear in
// status, URLs of management requests, activity logs or diagnostic formatting.
public sealed record HostCompanionReply(HostCompanionStatus Status, string? InvitationLink, HostCompanionRecovery? Recovery = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BrowserLink { get; init; }
    // Owner-only correlation for waiting on, or abandoning, one handoff.
    // This identifier cannot authorize a connection to the workspace.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DesktopLaunchId { get; init; }
    public override string ToString() => $"Host companion reply (revision {Status.OwnerRevision})";
}
