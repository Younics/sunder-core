using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Runtime.Contracts;

namespace Sunder.Companions;

internal interface ICompanionLayout
{
    string? Read(Guid device);
    void Write(Guid device, string? text);
    void IconFailed();
}

// A remembered pin is just a display preference. Resolve both names from
// this enrollment's current menu before offering any action.
internal sealed record CompanionLayout(string Name, RuntimeShellView[]? Pins, byte[]? Photo = null)
{
    internal const int MaxPins = 64;
    internal static CompanionLayout Empty { get; } = new("", null);

    internal static CompanionLayout Parse(string? text)
    {
        if (text is not { Length: > 0 and <= 65536 }) return Empty;
        CompanionLayout? value;
        try { value = JsonSerializer.Deserialize(text, LayoutJson.Default.CompanionLayout); }
        catch (JsonException) { return Empty; }
        if (value is not { Name: not null } || value.Name != "" && !CompanionHost.ValidName(value.Name)) return Empty;
        if (value.Pins is { } pins && (pins.Length > MaxPins || pins.Any(p => p is null
            || !CompanionPackageRules.Token(p.PackageId, 256) || !CompanionPackageRules.Token(p.ViewId, 256)
            || !p.ViewId.StartsWith(p.PackageId + ".", StringComparison.Ordinal)) || pins.Distinct().Count() != pins.Length))
            return Empty;
        return value.Photo is { Length: > 0 and <= 20 * 1024 } ? value : value with { Photo = null };
    }

    internal string Serialize() => JsonSerializer.Serialize(this, LayoutJson.Default.CompanionLayout);
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CompanionLayout))]
internal sealed partial class LayoutJson : JsonSerializerContext;
