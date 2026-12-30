using Sunder.Companions;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Host.Services.CompanionMarketplace;
using Field = Sunder.Runtime.Contracts.RuntimeCompanionStackField;
using Preview = Sunder.Runtime.Contracts.RuntimeStackImportPreviewResponse;

namespace Sunder.Runtime.Host.Services;

// Only the ready installed sources in the companion catalog may participate.
// Check inside the Runtime lease as well as at every review boundary.
internal sealed record CompanionStackScope(long Generation, IReadOnlySet<string> Packages,
    IReadOnlySet<(string Package, string Provider)> Providers)
{
    internal IReadOnlyList<RuntimeStackExportItemDescriptor> Reviewed { get; init; } = [];

    internal void Check(long generation)
    {
        if (generation != Generation) throw new InvalidDataException("Stack contributors changed.");
    }

    internal void CheckExport(RuntimeStackExportItemDescriptor current)
    {
        var prior = Reviewed.Single(i => i.OwnerPackageId == current.OwnerPackageId
            && i.ContributorId == current.ContributorId && i.ItemId == current.ItemId);
        if (prior.DisplayName != current.DisplayName || prior.Kind != current.Kind || prior.Description != current.Description
            || prior.DefaultSelected != current.DefaultSelected || !(prior.Details ?? []).SequenceEqual(current.Details ?? []))
            throw new InvalidDataException("The selected export item changed.");
    }
}

internal sealed partial class CompanionStackSetup(RuntimeSessionOwner sessions, RuntimeStackLibrary library,
    RuntimeContentTransferStore transfers, RuntimeStackImportService imports, RuntimeStackExportService exports)
{
    private static CompanionDecision Form(string title, string description, IReadOnlyList<Field> fields,
        Func<IReadOnlyList<string>, CancellationToken, Task<CompanionDecision>> next)
        => new(title, description) { Form = new(fields), Next = next };

    private static Field Option(string label, string description, bool selected)
        => new("option", label, description, selected ? "1" : "0");

    private static CompanionDecision Error(string message) => new("Check Stack setup", message, Failed: true);

    internal async Task<CompanionDecision> ImportAsync(SavedStack item, CompanionStackScope scope, CancellationToken token)
    {
        var manifest = await library.InspectAsync(item, scope.Generation, token);
        scope.Check(sessions.Generation);
        if ((manifest.Packages ?? []).Any(p => p.Required != false && !scope.Packages.Contains(p.PackageId!)))
            return Error("Install or enable the required packages on this Host before applying setup.");
        if (manifest.Fragments is not { Count: > 0 } fragments)
            return new("Packages only", "This Stack has no setup items. Use Review packages to check installation.");
        return Form("Choose setup items", $"{item.Id}\nSelect the items to preview with the active packages on this Host.",
            fragments.Select((f, index) => Option(f.DisplayName!, $"{f.OwnerPackageId} · Item {index + 1}",
                f.DefaultSelected != false)).ToArray(), async (answers, ct) =>
            {
                var selected = fragments.Where((_, i) => answers[i] == "1").ToArray();
                if (selected.Length == 0) return Error("Choose at least one setup item.");
                if (selected.Any(f => !scope.Providers.Any(p => p.Package == f.OwnerPackageId)))
                    return Error("A selected package is inactive or requires local setup. Check the package or use the local Desktop.");
                return await ActionsAsync(item, scope, selected.Select(f => f.FragmentId!).ToArray(), ct);
            });
    }

    private async Task<Preview> PreviewAsync(SavedStack item, CompanionStackScope scope, string[] fragments,
        Dictionary<string, string> inputs, CancellationToken token)
    {
        scope.Check(sessions.Generation);
        var upload = await library.UploadAsync(item, scope.Generation, token);
        try
        {
            var operation = await imports.PreviewAsync(new(upload.UploadId, fragments, inputs, new Dictionary<string, string>())
                { UseDefaultFragments = false }, token, scope);
            return operation.Response;
        }
        finally { transfers.DiscardUpload(upload.UploadId); }
    }

    private async Task<CompanionDecision> ActionsAsync(SavedStack item, CompanionStackScope scope,
        string[] fragments, CancellationToken token)
    {
        var initial = await PreviewAsync(item, scope, fragments, [], token);
        if (!initial.Success || initial.PlanId is null)
            return Error("Setup could not be previewed. Check package versions, active contributors and conflicts on the Host.");
        // Do not hold an archive lease or an actionable plan during input.
        imports.DiscardPlan(initial.PlanId);
        if (initial.Actions.Count == 0) return new("No changes", "The selected setup items have no actions.");
        // A contributor can use a value as an ID. Identify choices by their
        // position in this single-use form, including on the final review.
        var fields = initial.Actions.Select((a, index) => Option(a.DisplayName,
            $"{a.OwnerPackageId} · {a.Kind} · Action {index + 1}", a.DefaultSelected)).ToList();
        for (var i = 0; i < initial.RequiredInputs.Count; i++)
        {
            var input = initial.RequiredInputs[i];
            var secret = input.Sensitivity == RuntimeStackInputSensitivity.Secret;
            fields.Add(new(secret ? "secret" : "text", input.Label,
                $"{input.OwnerPackageId} · Input {i + 1}",
                secret ? "" : input.DefaultValue ?? "", input.Required));
        }
        var notices = string.Join('\n', initial.Warnings.Select(w => $"Warning: {Text(w, int.MaxValue)}")
            .Concat(initial.Conflicts.Select(c => $"Conflict: {c.OwnerPackageId} · {Text(c.Message, int.MaxValue)}")));
        var instructions = initial.RequiredInputs.Count == 0
            ? "Select the changes to review before applying them on this Host."
            : "Inputs go to the named packages on the Host for preview. Only enter values you trust those packages to receive. You’ll confirm changes separately.";
        return Form("Choose actions", $"{item.Name}\n{instructions}\n{notices}".TrimEnd(), fields,
            (answers, ct) => ReviewAsync(item, scope, fragments, initial, notices, answers, ct));
    }

    private async Task<CompanionDecision> ReviewAsync(SavedStack item, CompanionStackScope scope, string[] fragments,
        Preview initial, string notices, IReadOnlyList<string> answers, CancellationToken token)
    {
        var selected = Enumerable.Range(0, initial.Actions.Count).Where(i => answers[i] == "1").ToArray();
        var actions = selected.Select(i => initial.Actions[i]).ToArray();
        if (actions.Length == 0) return Error("Choose at least one action.");
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < initial.RequiredInputs.Count; i++)
        {
            var field = initial.RequiredInputs[i];
            if (!actions.Any(a => a.OwnerPackageId == field.OwnerPackageId && a.ContributorId == field.ContributorId)) continue;
            var value = answers[initial.Actions.Count + i];
            if (!string.IsNullOrWhiteSpace(value)) values.Add(field.InputId, value);
            else if (field.Required) return Error("A selected action is missing a required input.");
        }
        var bound = await PreviewAsync(item, scope, fragments, values, token);
        if (!bound.Success || bound.PlanId is not { } id) return Error("The Host couldn’t validate the chosen setup and inputs.");
        var retained = false;
        try
        {
            // Responses after supplying inputs can contain those inputs. Show
            // only pre-input metadata, and never approve a changed plan.
            if (!initial.Actions.SequenceEqual(bound.Actions) || !initial.RequiredInputs.SequenceEqual(bound.RequiredInputs)
                || !initial.Warnings.SequenceEqual(bound.Warnings) || !initial.Conflicts.SequenceEqual(bound.Conflicts))
                return Error("The preview changed after entering inputs. Review setup on the local Desktop.");
            var request = new RuntimeStackImportRequest(id, fragments, actions.Select(a => a.ActionId).ToArray());
            var summary = string.Join("\n\n", actions.Zip(selected, (a, i) =>
                $"{i + 1}. {a.DisplayName}\n{a.OwnerPackageId} · {a.Kind}\n{Text(a.Description, int.MaxValue)}".TrimEnd()));
            var supplied = values.Count == 0 ? "" : $"\n\nInputs supplied: {values.Count}";
            var decision = new CompanionDecision("Apply setup on this Host?",
                $"{item.Name} · {item.Id}\n\n{summary}{supplied}\n{notices}".TrimEnd(),
                async ct =>
                {
                    scope.Check(sessions.Generation);
                    if (await library.FindAsync(item.Id, ct) != item) return Error("The saved Stack changed. Review it again.");
                    var outcome = await imports.ImportAsync(request, ct);
                    return outcome.Outcome switch
                    {
                        RuntimeStackImportOutcome.Completed => new("Setup applied", $"The Host imported {outcome.ImportedItems.Count} items."),
                        RuntimeStackImportOutcome.Partial => Error("Some changes were applied. Check the affected packages before trying again."),
                        _ => Error("Setup failed or the preview expired. Check the affected packages before trying again."),
                    };
                }) { Release = () => imports.DiscardPlan(id) };
            retained = true;
            return decision;
        }
        finally { if (!retained) imports.DiscardPlan(id); }
    }
}
