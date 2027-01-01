using System.Text.Json;
using Sunder.Sdk.Packaging;

namespace Sunder.Companions;

// A frame can ask to follow a declared link or show a package editor. The
// shell supplies the caller, resolves the destination and owns all placement.
internal sealed record CompanionViewRequest(string? SettingsPackage, BrowserViewLink? Link, string Parameters)
{
    internal const int MaxLength = 8192;

    internal static CompanionViewRequest? Parse(string body, string package, string view, BrowserViewLink[] links)
    {
        if (body.Length is 0 or > MaxLength) return null;
        using var data = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 3, AllowDuplicateProperties = false });
        var args = data.RootElement;
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Count() != 2
            || !args.TryGetProperty("parameters", out var parameters)) return null;

        if (args.TryGetProperty("packageId", out var owner))
        {
            if (!(parameters.ValueKind == JsonValueKind.Null
                    || parameters.ValueKind == JsonValueKind.Object && !parameters.EnumerateObject().Any())
                || owner.ValueKind != JsonValueKind.String
                || !PackageId.TryParse(owner.GetString(), out _)) return null;
            return new(owner.GetString(), null, "");
        }

        if (!args.TryGetProperty("viewId", out var id) || id.ValueKind != JsonValueKind.String
            || parameters.ValueKind != JsonValueKind.Object) return null;
        var link = links.SingleOrDefault(item => item.FromPackage == package && item.FromView == view && item.ToView == id.GetString());
        if (link is null) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in parameters.EnumerateObject())
        {
            if (!names.Add(pair.Name) || names.Count > 16) return null;
            if (pair.Value.ValueKind == JsonValueKind.Null) continue;
            if (pair.Value.ValueKind != JsonValueKind.String || pair.Value.GetString() is not { Length: <= 512 } value
                || value.Any(char.IsControl)) return null;
        }
        return (names.Count > 0 || link.Keys.Length == 0) && link.Allows(names) ? new(null, link, parameters.GetRawText()) : null;
    }
}
