using Sunder.Companions;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Host.Services.CompanionMarketplace;
using Item = Sunder.Runtime.Contracts.RuntimeCompanionManagementItem;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Services;

internal sealed class CompanionStacks(RuntimeSessionOwner sessions, CompanionMarketplace marketplace,
    CompanionMarketplaceOrigin origin, RuntimeContentTransferStore transfers, RuntimeStackLibrary library,
    CompanionPackageChanges packages, CompanionStackSetup setup)
{
    internal async Task<Result> ReadAsync(Request request, CancellationToken token)
    {
        var skip = request.Page * Result.PageSize;
        if (request.Operation == "stack-library")
        {
            var items = await library.ListAsync(token);
            return Page(request, "Host library", "Saved on the connected Host.", items.Where(s =>
                    string.IsNullOrEmpty(request.Query) || s.Name.Contains(request.Query, StringComparison.OrdinalIgnoreCase)
                    || s.Id.Contains(request.Query, StringComparison.OrdinalIgnoreCase))
                .Skip(skip).Select(s => new Item("stack-entry", s.Id, s.Name, Summary(s))));
        }
        if (request.Operation != "stack-entry") throw new InvalidDataException();
        var saved = await library.FindAsync(request.Id!, token);
        var manifest = await library.InspectAsync(saved, sessions.Generation, token);
        return Page(request, saved.Name, $"{saved.Id}\n{Summary(saved)}\n{Text(manifest.Summary)}",
            (manifest.Packages ?? []).Skip(skip).Select(p => new Item("requirement", p.PackageId!, Name(null, p.PackageId!),
                Text($"{(p.Required == false ? "Optional" : "Required")} · {p.InstallTag} {p.MinimumVersion}"))));
    }

    private static string Summary(SavedStack stack)
        => $"{stack.Packages} packages · {stack.Fragments} setup items · " +
            (stack.MarketplaceRevision is { } number ? $"Marketplace revision {number}" : "Saved on this Host");

    internal async Task<CompanionDecision> PreviewAsync(Request request, CancellationToken token)
    {
        if (request.Operation == "stack-export") return await setup.ExportAsync(CompanionPackageCatalog.StackScope(sessions), token);
        if (request.Operation == "stack-save") return await SaveAsync(request.Id!, token);
        var item = await library.FindAsync(request.Id!, token);
        return request.Operation switch
        {
            "stack-remove" => new("Remove saved Stack?", $"{item.Name}\n{item.Id}\n{Summary(item)}\n\n" +
                "This removes the archive from this Host for all devices. Installed packages and applied setup stay in place.",
                async ct =>
                {
                    await library.RemoveAsync(item, ct);
                    return new("Stack removed", "Removed the archive from the Host library.");
                }),
            "stack-packages" => await packages.StackAsync(item, library, token),
            "stack-import" => await setup.ImportAsync(item, CompanionPackageCatalog.StackScope(sessions), token),
            _ => throw new InvalidDataException(),
        };
    }

    private async Task<CompanionDecision> SaveAsync(string id, CancellationToken token)
    {
        if ((await library.ListAsync(token)).Any(s => s.Id == id))
            return new("Already saved", "Open the Host library to use this Stack. Remove the saved copy before saving a different revision.");
        var stack = await marketplace.StackAsync(id, token);
        var (identity, bytes) = Selection(stack);
        var stamp = sessions.Stamp;
        return new("Save Stack to Host?", $"{Name(stack.Name, id)}\n{id} · revision {identity.Revision}\n" +
            $"{origin.Address.AbsoluteUri}\n{bytes:N0} bytes\nSHA-256: {identity.ArtifactSha256}\n\n" +
            "Saving downloads and validates the archive. Installing packages and applying setup require separate reviews.",
            async ct =>
            {
                if (sessions.Stamp != stamp || Selection(await marketplace.StackAsync(id, ct)) != (identity, bytes)) throw Changed();
                var upload = await marketplace.DownloadStackAsync(identity, bytes, transfers, stamp.SessionGeneration, ct);
                var lease = transfers.AcquireUpload(upload.UploadId, RuntimeUploadKind.Stack, stamp.SessionGeneration, consume: true)
                    ?? throw Changed();
                try
                {
                    if (Selection(await marketplace.StackAsync(id, ct)) != (identity, bytes) || sessions.Stamp != stamp) throw Changed();
                    await library.SaveAsync(lease, id, identity.Revision, ct);
                    return new("Stack saved", "Open the Host library to review packages and setup.");
                }
                finally { transfers.ReleaseUpload(lease); }
            });
    }

    private static (RegistryStackRevisionIdentity Identity, long Bytes) Selection(RegistryStackDetails stack)
    {
        if (stack.Policy is not { Visibility: RegistryStackVisibilityStates.Listed, CurrentRevision: { Revision: > 0 } identity } policy
            || policy.StackId != stack.StackId || identity.StackId != stack.StackId || !CompanionBrowserRules.Hash(identity.ArtifactSha256)
            || stack.Artifact.Sha256 != identity.ArtifactSha256 || stack.Artifact.Size is not { } bytes
            || bytes is <= 0 or > RuntimeContentTransferStore.MaxStackUploadBytes
            || stack.Compatibility is { } format && (!SunderStackFormat.SupportsSchemaVersion(format.SchemaVersion)
                || format.MinReaderVersion > SunderStackFormat.CurrentReaderVersion
                || !format.RequiredFeatures.All(SunderStackFormat.SupportedFeatures.Contains)))
            throw Changed();
        return (identity, bytes);
    }

    private static InvalidDataException Changed() => new("The Stack is unavailable or has changed.");
}
