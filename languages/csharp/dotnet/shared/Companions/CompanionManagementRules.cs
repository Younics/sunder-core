using Sunder.Runtime.Contracts;
using static Sunder.Companions.CompanionPackageRules;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.Companions;

internal static class CompanionManagementRules
{
    internal static bool Browse(string operation)
        => operation is "installed" or "packages" or "package" or "details" or "stacks" or "stack"
            or "installed-icon" or "package-icon";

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
        if (request is null || request.RuntimeInstanceId == Guid.Empty || request.Page is < 0 or > 10000) return false;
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
            "install" or "track" or "enable" or "disable" or "uninstall" or "update" or "adopt"
                => Identifier(id) && Version(version) && request == simple with { Id = id, Version = version },
            "update-all" => request == simple,
            "confirm" or "status" or "discard" => ticket is not null && ticket != Guid.Empty
                && request == simple with { Ticket = ticket },
            _ => false,
        };
    }

    internal static bool Matches(RuntimeCompanionManagementRequest request, RuntimeCompanionManagementResult reply)
    {
        if (request != reply.Request || string.IsNullOrWhiteSpace(reply.Title) || !ValidLabel(reply.Title)
            || !Description(reply.Description, 20000, multiline: true)
            || reply.Ticket == Guid.Empty) return false;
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
            return !Browse(request.Operation) && reply.ManagePackages && !reply.HasNext && reply.Items.Count == 0 && reply.State switch
            {
                "review" => request.Operation is not ("confirm" or "discard") && reply.Ticket.HasValue
                    && reply.Ticket != request.Ticket && !string.IsNullOrWhiteSpace(reply.Description),
                "working" => request.Operation != "discard" && reply.Ticket.HasValue
                    && (request.Operation == "status" ? reply.Ticket == request.Ticket : reply.Ticket != request.Ticket),
                "done" or "error" => reply.Ticket is null,
                _ => false,
            };
        return Browse(request.Operation) && reply.Ticket is null
            && (!reply.HasNext || request.Operation != "details" && reply.Items.Count == RuntimeCompanionManagementResult.PageSize)
            && reply.Items.All(i => i is not null && Identifier(i.Id, request.Operation == "stacks")
                && !string.IsNullOrWhiteSpace(i.Name) && ValidLabel(i.Name)
                && Description(i.Description, 512, multiline: false) && (i.Version is null || Version(i.Version))
                && request.Operation switch
                {
                    "packages" => i.Kind == "package",
                    "stacks" => i.Kind == "stack" && i.Version is null,
                    "installed" => i.Kind is "enabled" or "disabled" && i.Version is not null,
                    "package" => i.Id == request.Id && i.Version is not null && i.Kind is "track" or "install" or "incompatible",
                    "details" => i.Id == request.Id && i.Version is not null && i.Kind is "enable" or "disable" or "uninstall" or "update" or "adopt" or "versions",
                    "stack" => i.Kind == "requirement" && i.Version is null,
                    _ => false,
                })
            && reply.Items.DistinctBy(i => request.Operation switch
            {
                "package" => i.Version, "details" => i.Kind, _ => i.Id,
            }).Count() == reply.Items.Count
            && (request.Operation != "details" || reply.Items.Select(i => i.Version).Distinct().Count() == 1
                && reply.Items.Count(i => i.Kind is "enable" or "disable") == 1);
    }

    private static bool Description(string? text, int limit, bool multiline)
        => text is not null && text.Length <= limit && !text.Any(c => char.IsControl(c) && !(multiline && c == '\n')
            || c is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069');
}
