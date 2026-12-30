using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Field = Sunder.Runtime.Contracts.RuntimeCompanionStackField;
using Item = Sunder.Runtime.Contracts.RuntimeStackExportItemDescriptor;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class CompanionStackSetup
{
    internal async Task<CompanionDecision> ExportAsync(CompanionStackScope scope, CancellationToken token)
    {
        var available = await exports.ListItemsAsync(token, scope);
        if (available.Errors.Count != 0)
            return Error("A package couldn’t list its setup items. Check the active packages on this Host.");
        var packages = scope.Packages.Order(StringComparer.Ordinal).ToArray();
        if (packages.Length == 0) return Error("Enable packages on the Host to create a Stack.");
        List<Field> fields =
        [
            new("text", "Stack ID", "Use lowercase letters, numbers, dots and hyphens. Example: my.workspace", "", true),
            new("text", "Name", "Shown in the Host library.", "", true),
            new("text", "Summary", "Describe what this Stack sets up.", ""),
        ];
        fields.AddRange(packages.Select(id => Option(id, "Include a package requirement", false)));
        fields.AddRange(available.Items.Select((item, i) => Option(item.DisplayName, ItemIdentity(item, i), item.DefaultSelected)));
        return Form("Create a Stack", "Select packages and setup items to save on this Host. Setup items include their package requirements.",
            fields, async (answers, ct) =>
            {
                scope.Check(sessions.Generation);
                var id = answers[0].Trim();
                var name = answers[1].Trim();
                var summary = answers[2].Trim();
                if (!CompanionManagementRules.StackId(id) || !CompanionPackageRules.ValidLabel(name)
                    || string.IsNullOrWhiteSpace(name) || summary.Length > 384)
                    return Error("Check the Stack ID, name (up to 128 characters) and summary (up to 384 characters).");
                if ((await library.ListAsync(ct)).Any(s => s.Id == id)) return Error("That Stack ID is already in the Host library.");
                var requirements = packages.Where((_, i) => answers[3 + i] == "1").ToArray();
                var selected = Enumerable.Range(0, available.Items.Count).Where(i => answers[3 + packages.Length + i] == "1").ToArray();
                if (requirements.Length + selected.Length == 0) return Error("Select a package or setup item.");
                return Details(scope with { Reviewed = selected.Select(i => available.Items[i]).ToArray() },
                    id, name, summary, requirements, selected);
            });
    }

    private static string ItemIdentity(Item item, int index)
        => $"{item.OwnerPackageId} · Item {index + 1}";

    private CompanionDecision Details(CompanionStackScope scope, string id, string name, string summary, string[] packages, int[] selectedItems)
    {
        // Some providers use the value itself as the detail ID. Keep both
        // on the Host and distinguish repeated labels by position.
        var fields = new List<Field>();
        foreach (var (item, position) in scope.Reviewed.Zip(selectedItems))
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var detail in item.Details ?? [])
            {
                if (string.IsNullOrWhiteSpace(detail.DetailId) || !ids.Add(detail.DetailId))
                    return Error("This package has ambiguous export fields. Review them on the local Desktop.");
                var suffix = detail.Sensitivity == "Secret" ? " · Ask on import" : "";
                fields.Add(Option(detail.Label, $"{item.DisplayName} · {ItemIdentity(item, position)} · Field {ids.Count}{suffix}",
                    detail.DefaultSelected));
            }
        }
        if (fields.Count == 0) return Review([]);
        return Form("Choose details", "Include only the fields you want saved in this Stack.", fields,
            (answers, _) => Task.FromResult(Review(answers)));

        CompanionDecision Review(IReadOnlyList<string> answers)
        {
            scope.Check(sessions.Generation);
            var lines = new List<string> { name, id, summary, "" };
            lines.AddRange(packages.Select(p => $"Package: {p}"));
            var selections = new List<RuntimeStackExportSelection>();
            var index = 0;
            foreach (var (item, position) in scope.Reviewed.Zip(selectedItems))
            {
                lines.Add($"Setup: {item.DisplayName}\n{ItemIdentity(item, position)}");
                var details = new List<RuntimeStackExportDetailSelection>();
                foreach (var detail in item.Details ?? [])
                {
                    // Omission asks the provider to use its default, which
                    // could silently restore a field the user unchecked.
                    var selected = answers[index++] == "1";
                    details.Add(new(detail.DetailId!, selected));
                    if (selected)
                        lines.Add($"  • {detail.Label} · Field {details.Count}" + (detail.Sensitivity == "Secret" ? " · Ask on import" : ""));
                }
                if (details.Count > 0 && !details.Any(d => d.IsSelected))
                    return Error("Choose at least one detail for each selected setup item.");
                selections.Add(new(item.OwnerPackageId, item.ContributorId, item.ItemId, details));
            }
            lines.Add("\nThis saves package data in the Host library. Devices with Stack access can use it. Nothing is published.");
            var request = new RuntimeStackExportRequest(id, name, summary, selections, SelectedPackages: packages);
            return new("Save this export?", string.Join('\n', lines), ct => SaveExportAsync(request, scope, ct));
        }
    }

    private async Task<CompanionDecision> SaveExportAsync(RuntimeStackExportRequest request, CompanionStackScope scope,
        CancellationToken token)
    {
        var result = await exports.ExportAsync(request, token, scope);
        if (result.Response is not { Success: true, Download: { } download })
            return Error("The Host couldn’t export the selected items. Review the current package data and try again.");
        var lease = transfers.AcquireDownload(download.DownloadId, scope.Generation) ?? throw new InvalidDataException();
        try
        {
            scope.Check(sessions.Generation);
            await library.SaveAsync(lease, request.StackId, null, token);
            return new("Stack created", $"Saved {request.StackId} in the Host library.");
        }
        finally { transfers.ReleaseUpload(lease); }
    }
}
