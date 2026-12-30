using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionPackageRules;
using static Sunder.Companions.CompanionManagementRules;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Companions;

internal static class CompanionSettingRules
{
    private const int MaxGroups = CompanionMenuRules.MaxItems + CompanionFieldGrants.Limit;

    internal static bool Operation(string operation) => operation is "settings" or "setting" or "setting-save" or "setting-clear";

    internal static bool Valid(Request request)
    {
        if (request.SessionGeneration is not >= 0) return false;
        var simple = new Request(request.RuntimeInstanceId, request.Operation) { SessionGeneration = request.SessionGeneration };
        if (request.Operation == "settings")
            return request.Page <= (MaxGroups - 1) / Result.PageSize && request == simple with { Page = request.Page };
        if (!CompanionBrowserRules.Hash(request.Id)) return false;
        simple = simple with { Id = request.Id };
        if (request.Operation == "setting") return request == simple;
        if (request.Ticket is not { } ticket || ticket == Guid.Empty) return false;
        simple = simple with { Ticket = ticket };
        return request.Operation == "setting-clear" ? request == simple
            : request.Operation == "setting-save" && request.Answers is { Values.Count: 1 } answers
              && SingleLine(answers.Values[0]) && request == simple with { Answers = answers };
    }

    internal static bool Matches(Request request, Result reply)
    {
        if (reply.Form is not null || reply.Items.Count != 0 || reply.Icon is not null || reply.Description != "") return false;
        if (request.Operation == "settings")
        {
            if (reply.State != "settings" || reply.Editor is not null || reply.Ticket is not null
                || reply.Settings is not { Fields: { } fields, Groups: { } groups }) return false;
            var start = request.Page * Result.PageSize;
            var end = start + Math.Max(fields.Count, groups.Count);
            return (fields.Count == 0 ? request.Page != 0 || groups.Count == 0 : start + fields.Count <= CompanionFieldGrants.Limit)
                && end <= MaxGroups && (request.Page == 0 || end > start)
                && (!reply.HasNext || end == start + Result.PageSize && end < MaxGroups)
                && groups.All(group => Token(group.PackageId, RuntimeCompanionPackagePage.MaxIdLength)
                    && (group.ParentId is not { } parent || Token(parent, RuntimeCompanionPackagePage.MaxIdLength)
                        && !parent.Equals(group.PackageId, StringComparison.OrdinalIgnoreCase)))
                && fields.All(row => row?.Package is { Readiness: PackageReadinessState.Ready } package
                    && ValidPackage(package) && CompanionBrowserRules.Hash(row.Identity)
                    && Eligible(package, row.Kind) && Token(row.Key, 128) && Label(row.Label))
                && fields.DistinctBy(row => row.Identity).Count() == fields.Count;
        }
        if (reply.Settings is not null || reply.HasNext) return false;
        if (request.Operation != "setting")
            return reply.State == "done" && reply.Editor is null && reply.Ticket is null;
        return reply.State == "setting" && reply.Ticket.HasValue && reply.Editor is { Field: { } field } editor
            && ValidField(field)
            && (field.Kind == PackageSettingsFieldKind.Secret || !editor.Stored
                ? editor.Value is null : SingleLine(editor.Value));
    }

    private static bool Label(string? text) => !string.IsNullOrWhiteSpace(text) && ValidLabel(text);
    private static bool SingleLine(string? value) => Description(value, 2048, multiline: false);

    // App packages keep their own presentation policy for ordinary fields.
    // A secret is entered only into the shell, never the package's document.
    internal static bool Eligible(RuntimeCompanionPackage package, PackageSettingsFieldKind kind)
        => Enum.IsDefined(kind) && (!package.HasApp || kind == PackageSettingsFieldKind.Secret);

    internal static bool ValidField(PackageSettingsFieldDescriptor field)
        => Token(field.Key, 128) && Label(field.Label) && Enum.IsDefined(field.Kind)
            && (field.Description is null || Description(field.Description, 512, multiline: false))
            && (field.Placeholder is null || ValidLabel(field.Placeholder))
            && (field.DefaultValue is null || field.Kind != PackageSettingsFieldKind.Secret && SingleLine(field.DefaultValue))
            && (field.Kind != PackageSettingsFieldKind.Select ? field.Options.Count == 0
                : field.Options.Count is > 0 and <= 64 && field.Options.All(o => o is not null && Label(o.Label) && Label(o.Value))
                    && field.Options.DistinctBy(o => o.Value).Count() == field.Options.Count)
            // A 32 KiB reply must also fit a fully escaped 2,048-character
            // stored value (12 KiB) and the request identity and ticket.
            && JsonSerializer.SerializeToUtf8Bytes(field, FieldJson.Default.PackageSettingsFieldDescriptor).Length <= 18 * 1024;

    // The owner and Runtime derive the same ID from the exact installed build
    // and the entire declaration, including its type, defaults and choices.
    internal static string Identity(RuntimeCompanionPackage package, PackageSettingsFieldDescriptor field)
    {
        var input = new FieldIdentity("companion-worker-settings.v1", package.PackageId, package.Version,
            package.SourceContentIdentity, field);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, FieldJson.Default.FieldIdentity)));
    }
}

internal sealed record FieldIdentity(string Domain, string PackageId, string Version, string Content, PackageSettingsFieldDescriptor Field);

[JsonSerializable(typeof(FieldIdentity))]
internal sealed partial class FieldJson : JsonSerializerContext;
