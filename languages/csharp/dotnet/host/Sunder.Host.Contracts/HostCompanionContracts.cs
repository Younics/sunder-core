namespace Sunder.Host.Contracts;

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
    public const string PrepareRecovery = "prepare-recovery";
    public const string Recover = "recover";
}

public sealed record HostCompanionIdentity(string Fingerprint, string Route);

public sealed record HostCompanionDevice(Guid DeviceId, string Name, string Fingerprint, DateTimeOffset PairedAt,
    bool ManagePackages = false);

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
    public string? RelayOrigin { get; init; }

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

public sealed record HostCompanionCommand(
    Guid HostId, Guid ExpectedOwnerRevision, string Action, HostCompanionClaim? Approval = null,
    Guid? DeviceId = null, Guid? RecoveryChallengeId = null, bool ManagePackages = false)
{
    public override string ToString() => $"Host companion command (revision {ExpectedOwnerRevision})";
}

// Only the original invite response carries the secret. It must not appear in
// status, URLs of management requests, activity logs or diagnostic formatting.
public sealed record HostCompanionReply(HostCompanionStatus Status, string? InvitationLink, HostCompanionRecovery? Recovery = null)
{
    public override string ToString() => $"Host companion reply (revision {Status.OwnerRevision})";
}
