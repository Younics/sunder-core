using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Runtime.Contracts;

namespace Sunder.Companions;

internal interface ICompanionLayout
{
    string? Read(Guid device);
    void Write(Guid device, string? text);
    Task FlushAsync() => Task.CompletedTask;
    void IconFailed();
}

// A remembered pin is just a display preference. Resolve both names from
// this enrollment's current menu before offering any action.
internal sealed record CompanionPlacement(RuntimeShellView Key, string Region);
internal sealed record CompanionDimensions(double? Left = null, double? Right = null, double Height = .28, double Lower = .5);
internal sealed record CompanionLayout(string Name, RuntimeShellView[]? Pins, byte[]? Photo = null,
    CompanionPlacement[]? Positions = null, CompanionDimensions? Dimensions = null, bool ThisDevice = false,
    bool? LightTheme = null, bool ReduceMotion = false)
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
        if (value.Positions is { } positions && (positions.Length > MaxPins || positions.Any(p =>
                p?.Key is null || p.Region is not ("leftTop" or "middle" or "rightTop" or "leftBottom" or "rightBottom")
                || !CompanionPackageRules.Token(p.Key.PackageId, 256) || !CompanionPackageRules.Token(p.Key.ViewId, 256)
                || !p.Key.ViewId.StartsWith(p.Key.PackageId + ".", StringComparison.Ordinal))
            || positions.DistinctBy(p => p.Key).Count() != positions.Length)) return Empty;
        if (value.Dimensions is { } size && (size.Left is < 180 or > 32768 || size.Right is < 180 or > 32768
            || size.Height is < .1 or > .9 || size.Lower is < .08 or > .92)) return Empty;
        return value.Photo is { Length: > 0 and <= 20 * 1024 } ? value : value with { Photo = null };
    }

    internal string Serialize()
    {
        var text = JsonSerializer.Serialize(this, LayoutJson.Default.CompanionLayout);
        return text.Length <= 65536 ? text : throw new InvalidDataException();
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CompanionLayout))]
internal sealed partial class LayoutJson : JsonSerializerContext;
