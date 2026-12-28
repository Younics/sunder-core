namespace Sunder.Runtime.Contracts;

// No origin, credential, URL, path, plan contents or capability grants are
// accepted from a companion. Tickets are opaque and scoped to one channel.
public sealed record RuntimeCompanionManagementRequest(
    Guid RuntimeInstanceId, string Operation, string? Id = null, string? Version = null,
    string? Query = null, int Page = 0, string? Sort = null, Guid? Ticket = null);

// The authenticated Supervisor alone supplies the channel and local grant.
public sealed record RuntimeCompanionManagementCall(
    Guid ConnectionId, bool ManagePackages, RuntimeCompanionManagementRequest? Request);

public sealed record RuntimeCompanionManagementItem(
    string Kind, string Id, string Name, string Description, string? Version = null);

// The requested page is a zero-based chunk number for icon reads. Recheck
// the complete file identity across chunks, including same-version reinstalls.
public sealed record RuntimeCompanionIcon(string Sha256, int Size, ReadOnlyMemory<byte> Bytes);

public sealed record RuntimeCompanionManagementResult(
    RuntimeCompanionManagementRequest Request, string State, string Title, string Description,
    IReadOnlyList<RuntimeCompanionManagementItem> Items, bool HasNext = false, Guid? Ticket = null,
    bool ManagePackages = false, RuntimeCompanionIcon? Icon = null)
{
    public const int PageSize = 6;
    public IReadOnlyList<RuntimeCompanionManagementItem> Items { get; }
        = RuntimeContractCollections.FreezeBounded(Items, PageSize);
}
