using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionPackageRules;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.Companions;

internal static class CompanionManagementRules
{
    internal static bool Browse(string operation)
        => operation is "installed" or "packages" or "package" or "details" or "stacks" or "stack"
            or "installed-icon" or "package-icon" or "stack-library" or "stack-entry";

    internal static bool Stack(string operation) => operation.StartsWith("stack-", StringComparison.Ordinal);

    internal static bool Allowed(string operation, bool packages, bool stacks, bool fields = false)
        => CompanionSettingRules.Operation(operation) ? fields
            : Stack(operation) ? stacks && (operation != "stack-packages" || packages) : packages || Browse(operation);

    internal static bool StackId(string? id) => Identifier(id, stack: true);

    private static bool Identifier(string? id, bool stack = false)
    {
        if (string.IsNullOrEmpty(id) || id.Length > (stack ? MaxIdLength : 128)) return false;
        var separator = true;
        foreach (var c in id)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') separator = false;
            else if (!separator && (c == '.' || stack && c == '-')) separator = true;
            else return false;
        }
        return !separator;
    }

    internal static bool Version(string? value)
        => Token(value, 256) && !value!.Contains('_') && char.IsAsciiDigit(value[0]);

    internal static bool Valid(RuntimeCompanionManagementRequest? request)
    {
        if (request is null || request.Operation is null || request.RuntimeInstanceId == Guid.Empty || request.Page is < 0 or > 10000)
            return false;
        if (CompanionSettingRules.Operation(request.Operation)) return CompanionSettingRules.Valid(request);
        if (request.SessionGeneration is not null || request.Answers is not null && request.Operation != "stack-step") return false;
        var (instance, operation, id, version, query, page, sort, ticket) = request;
        var simple = new RuntimeCompanionManagementRequest(instance, operation);
        return operation switch
        {
            "packages" or "stacks" or "installed" => id is null && version is null && ticket is null
                && (query is null || ValidLabel(query))
                && (sort is null || operation != "installed" && sort is "downloads" or "updated" or "stars"),
            "details" => Identifier(id) && request == simple with { Id = id },
            "installed-icon" or "package-icon" => Identifier(id) && Version(version)
                && page * RuntimeBrowserChunk.MaxBytes < RuntimeCompanionMenuPage.MaxIconBytes
                && request == simple with { Id = id, Version = version, Page = page },
            "package" or "stack" => Identifier(id, operation == "stack") && request == simple with { Id = id, Page = page },
            "stack-library" => (query is null || ValidLabel(query)) && request == simple with { Query = query, Page = page },
            "stack-entry" => StackId(id) && request == simple with { Id = id, Page = page },
            "stack-save" or "stack-remove" or "stack-packages" or "stack-import" => StackId(id) && request == simple with { Id = id },
            "stack-export" => request == simple,
            "stack-step" => ticket is not null && ticket != Guid.Empty && request.Answers is { Values.Count: > 0 } answers
                && answers.Values.All(v => Description(v, 2048, multiline: false)) && answers.Values.Sum(v => v.Length) <= 3072
                && request == simple with { Ticket = ticket, Answers = answers },
            "install" or "track" or "enable" or "disable" or "uninstall" or "update" or "adopt"
                => Identifier(id) && Version(version) && request == simple with { Id = id, Version = version },
            "update-all" => request == simple,
            "confirm" or "status" or "discard" or "stack-confirm" or "stack-status" or "stack-discard" => ticket is not null && ticket != Guid.Empty
                && request == simple with { Ticket = ticket },
            _ => false,
        };
    }

    internal static bool Matches(RuntimeCompanionManagementRequest request, RuntimeCompanionManagementResult reply)
    {
        if (request with { Answers = null } != reply.Request || string.IsNullOrWhiteSpace(reply.Title) || !ValidLabel(reply.Title)
            || !Description(reply.Description, 20000, multiline: true)
            || reply.Form is not null && reply.State != "form" || reply.Ticket == Guid.Empty) return false;
        if (CompanionSettingRules.Operation(request.Operation)) return CompanionSettingRules.Matches(request, reply);
        if (reply.Settings is not null || reply.Editor is not null
            || !Allowed(request.Operation, reply.ManagePackages, reply.ManageStacks)) return false;
        if (request.Operation is "installed-icon" or "package-icon")
        {
            if (reply.State != "icon" || reply.Ticket is not null || reply.HasNext || reply.Items.Count != 0
                || reply.Description != "") return false;
            if (reply.Icon is not { } icon) return request.Page == 0;
            var offset = request.Page * RuntimeBrowserChunk.MaxBytes;
            return CompanionBrowserRules.Hash(icon.Sha256) && icon.Size is > 0 and <= RuntimeCompanionMenuPage.MaxIconBytes
                && offset < icon.Size && icon.Bytes.Length == Math.Min(RuntimeBrowserChunk.MaxBytes, icon.Size - offset);
        }
        if (reply.Icon is not null) return false;
        if (reply.State != "page")
            return !Browse(request.Operation) && !reply.HasNext && reply.Items.Count == 0 && reply.State switch
            {
                "form" => request.Operation is "stack-export" or "stack-import" or "stack-step" or "stack-status"
                    && reply.Ticket.HasValue && reply.Ticket != request.Ticket && ValidForm(reply.Form),
                "review" => request.Operation is not ("confirm" or "discard" or "stack-confirm" or "stack-discard") && reply.Ticket.HasValue
                    && reply.Ticket != request.Ticket && !string.IsNullOrWhiteSpace(reply.Description),
                "working" => request.Operation is not ("discard" or "stack-discard") && reply.Ticket.HasValue
                    && (request.Operation is "status" or "stack-status" ? reply.Ticket == request.Ticket : reply.Ticket != request.Ticket),
                "done" or "error" => reply.Ticket is null,
                _ => false,
            };
        return Browse(request.Operation) && reply.Ticket is null
            && (!reply.HasNext || request.Operation != "details" && reply.Items.Count == RuntimeCompanionManagementResult.PageSize)
            && reply.Items.All(i => i is not null && Identifier(i.Id, request.Operation is "stacks" or "stack-library")
                && !string.IsNullOrWhiteSpace(i.Name) && ValidLabel(i.Name)
                && Description(i.Description, 512, multiline: false) && (i.Version is null || Version(i.Version))
                && request.Operation switch
                {
                    "packages" => i.Kind == "package",
                    "stacks" => i.Kind == "stack" && i.Version is null,
                    "stack-library" => i.Kind == "stack-entry" && i.Version is null,
                    "installed" => i.Kind is "enabled" or "disabled" && i.Version is not null,
                    "package" => i.Id == request.Id && i.Version is not null && i.Kind is "track" or "install" or "incompatible",
                    "details" => i.Id == request.Id && i.Version is not null && i.Kind is "enable" or "disable" or "uninstall" or "update" or "adopt" or "versions",
                    "stack" or "stack-entry" => i.Kind == "requirement" && i.Version is null,
                    _ => false,
                })
            && reply.Items.DistinctBy(i => request.Operation switch
            {
                "package" => i.Version, "details" => i.Kind, _ => i.Id,
            }).Count() == reply.Items.Count
            && (request.Operation != "details" || reply.Items.Select(i => i.Version).Distinct().Count() == 1
                && reply.Items.Count(i => i.Kind is "enable" or "disable") == 1);
    }

    internal static bool ValidForm(RuntimeCompanionStackForm? form)
        => form is { Fields.Count: > 0 } && form.Fields.All(field => ValidLabel(field.Label)
            && !string.IsNullOrWhiteSpace(field.Label) && Description(field.Description, 512, multiline: false)
            && field.Kind switch
            {
                "option" => !field.Required && field.Initial is "0" or "1",
                "secret" => field.Initial == "",
                "text" => Description(field.Initial, 2048, multiline: false),
                _ => false,
            });

    internal static bool Description(string? text, int limit, bool multiline)
        => text is not null && text.Length <= limit && !text.Any(c => char.IsControl(c) && !(multiline && c == '\n')
            || c is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069');
}
