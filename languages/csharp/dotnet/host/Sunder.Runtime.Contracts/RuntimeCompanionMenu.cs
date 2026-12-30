using System.Text.Json.Serialization;

namespace Sunder.Runtime.Contracts;

// The menu describes installed contributions, never a grant to open a view.
// An icon request addresses one declared view by identity, never by path.
public sealed record RuntimeCompanionMenuRequest(
    Guid RuntimeInstanceId, long SessionGeneration, int Page, string? IconSha256 = null, int Offset = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeSettingsGroups { get; init; }
}

public sealed record RuntimeCompanionMenuItem(
    RuntimeCompanionPackage Package, RuntimeBrowserView? View, bool StackContributor,
    string? IconSha256 = null, int IconBytes = 0)
{
    // Points only to another Settings row in this menu generation.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettingsParentId { get; init; }
}

public sealed record RuntimeCompanionMenuPage(
    RuntimeCompanionMenuRequest Request, int TotalItems, IReadOnlyList<RuntimeCompanionMenuItem> Items,
    ReadOnlyMemory<byte> Icon)
{
    public const int PageSize = 8;
    public const int MaxIconBytes = 1024 * 1024;
    public IReadOnlyList<RuntimeCompanionMenuItem> Items { get; } = RuntimeContractCollections.FreezeBounded(Items, PageSize);
}
