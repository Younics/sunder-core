using System.Text.Json.Serialization;

namespace Sunder.Runtime.Contracts;

// No origin, credential, URL, path, plan contents or capability grants are
// accepted from a companion. Tickets are opaque and scoped to one channel.
public sealed record RuntimeCompanionManagementRequest(
    Guid RuntimeInstanceId, string Operation, string? Id = null, string? Version = null,
    string? Query = null, int Page = 0, string? Sort = null, Guid? Ticket = null)
{
    // Values are positional, bound to the Host's single-use form ticket.
    // A reply echoes only the request identity, never these values.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuntimeCompanionStackAnswers? Answers { get; init; }
    public override string ToString() => $"Companion operation: {Operation}";
}

public sealed record RuntimeCompanionStackAnswers(IReadOnlyList<string> Values)
{
    public IReadOnlyList<string> Values { get; } = RuntimeContractCollections.FreezeBounded(Values, RuntimeCompanionStackForm.MaxFields);
    public override string ToString() => "Stack answers";
}

public sealed record RuntimeCompanionStackField(string Kind, string Label, string Description, string Initial, bool Required = false);

public sealed record RuntimeCompanionStackForm(IReadOnlyList<RuntimeCompanionStackField> Fields)
{
    public const int MaxFields = 80;
    public IReadOnlyList<RuntimeCompanionStackField> Fields { get; } = RuntimeContractCollections.FreezeBounded(Fields, MaxFields);
}

// The authenticated Supervisor alone supplies the channel and local grant.
public sealed record RuntimeCompanionManagementCall(
    Guid ConnectionId, bool ManagePackages, RuntimeCompanionManagementRequest? Request)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManageStacks { get; init; }
}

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManageStacks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuntimeCompanionStackForm? Form { get; init; }
    public IReadOnlyList<RuntimeCompanionManagementItem> Items { get; }
        = RuntimeContractCollections.FreezeBounded(Items, PageSize);
}
