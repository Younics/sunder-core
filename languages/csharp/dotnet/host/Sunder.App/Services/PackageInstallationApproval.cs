using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Abstractions;

namespace Sunder.App.Services;

internal sealed class PackageInstallationApproval(RuntimePackageRuntimePrerequisitePlan reviewed)
{
    public RuntimePackageRuntimePrerequisitePlan Reviewed { get; } = reviewed;
    public bool NeedsRuntimeInstallation => Reviewed.Requirements.Any(item => !item.Satisfied);

    public void Validate(RuntimePackageRuntimePrerequisitePlan current, bool requireReady = false)
    {
        if (!current.Success || current.SourceFingerprint != Reviewed.SourceFingerprint || current.Rid != Reviewed.Rid
            || RuntimeSemantics(current) != RuntimeSemantics(Reviewed))
            throw Changed();
        if (requireReady && (!current.Satisfied || current.Requirements.Any(item => !item.Satisfied)))
            throw new InvalidOperationException("A required runtime is not ready. Review and queue the installation again; the package was not changed.");
    }

    public async Task InstallRuntimesAsync(IRuntimePackageRuntimePrerequisiteClient client,
        Func<CancellationToken, Task<RuntimePackageRuntimePrerequisitePlan>> refresh,
        BackgroundTaskContext context)
    {
        var current = await refresh(context.CancellationToken).ConfigureAwait(false);
        Validate(current);
        foreach (var installation in current.Requirements.Where(item => !item.Satisfied)
                     .Select(item => item.Installation).OfType<RuntimeExecutionRuntimeInstallPlan>()
                     .DistinctBy(item => item.Resolution?.Artifact.Identity))
        {
            if (!installation.Success || installation.Plan is null || installation.Resolution is null || !installation.RetainUntilUninstall)
                throw new InvalidOperationException(installation.Message);
            context.ReportIndeterminate($"Downloading and installing {RuntimeManagementUi.Resolution(installation.Resolution)}…");
            var result = await client.ApplyExecutionRuntimeInstallAsync(RuntimeManagementUi.Confirm(installation.Plan), context.CancellationToken).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException(RuntimeManagementUi.Error(result.Message, result.ErrorCode));
        }
        context.CancellationToken.ThrowIfCancellationRequested();
        Validate(await refresh(context.CancellationToken).ConfigureAwait(false), requireReady: true);
        context.ReportProgress(100, "Package runtimes are ready.");
    }

    public static InvalidOperationException Changed()
        => new("The package, runtime, source, or permissions changed after approval. Review the installation again before applying changes.");

    // Only user-approved semantics are compared. New preview handles, expiry/observation times,
    // cached/download availability and transfer sizes do not authorize different bytes.
    private static string RuntimeSemantics(RuntimePackageRuntimePrerequisitePlan plan)
        => Hash(plan.Requirements.OrderBy(item => item.Package.PackageId, StringComparer.Ordinal)
            .ThenBy(item => item.Package.Role, StringComparer.Ordinal).ThenBy(item => item.Package.Rid, StringComparer.Ordinal)
            .Select(item => new
            {
                item.Package, item.ManifestSha256, item.Requirement,
                Identity = item.Installation?.Resolution?.Artifact.Identity ?? item.InstalledRuntime,
            }).ToArray());

    internal static void ValidatePackageChanges(RuntimeRegistryResolveInstallPlanResponse reviewed,
        RuntimeRegistryResolveInstallPlanResponse current, IReadOnlySet<string>? requestedPackages)
    {
        var kept = current.Items.Where(item => item.ActionKind == RegistryPackageActionKinds.Keep
                && item.Version is not null && item.CurrentVersion == item.Version && item.Artifacts.Count == 0)
            .Select(item => item.PackageId).ToHashSet(StringComparer.Ordinal);
        var reused = reviewed.Items.Where(item => requestedPackages is not null && !requestedPackages.Contains(item.PackageId)
                && kept.Contains(item.PackageId) && item.ActionKind == RegistryPackageActionKinds.PackageInstall
                && item.CurrentVersion is null && item.Artifacts.Count > 0)
            .Select(item => item.PackageId).ToHashSet(StringComparer.Ordinal);
        var expected = reviewed with
        {
            Items = reviewed.Items.Select(item => reused.Contains(item.PackageId)
                ? item with { CurrentVersion = item.Version, ActionKind = RegistryPackageActionKinds.Keep, Artifacts = [] } : item).ToArray(),
            RequiredCapabilityConsents = reviewed.RequiredCapabilityConsents.Where(item => !reused.Contains(item.PackageId)).ToArray(),
        };
        if (PackageSemantics(expected) != PackageSemantics(current)) throw Changed();
    }

    private static string PackageSemantics(RuntimeRegistryResolveInstallPlanResponse plan)
        => Hash(new
        {
            Origins = plan.TrustedArtifactOrigins.Order(StringComparer.Ordinal).ToArray(),
            Warnings = plan.Warnings.Order(StringComparer.Ordinal).ToArray(),
            Items = plan.Items.OrderBy(item => item.PackageId, StringComparer.Ordinal).Select(item => new
            {
                item.PackageId, item.CurrentVersion, item.Version, item.PackageContentIdentity, item.ActionKind,
                Dependencies = item.DependsOn.OrderBy(dependency => dependency.PackageId, StringComparer.Ordinal).ToArray(),
                Targets = item.Targets.OrderBy(target => target.Role, StringComparer.Ordinal).ThenBy(target => target.Rid, StringComparer.Ordinal).ToArray(),
                Artifacts = item.Artifacts.OrderBy(artifact => artifact.Kind, StringComparer.Ordinal).ThenBy(artifact => artifact.Rid, StringComparer.Ordinal)
                    .Select(artifact => new { artifact.Kind, artifact.Rid, artifact.Size, artifact.Sha256, artifact.SourceArchiveSha256,
                        artifact.ManifestSha256, artifact.ProjectionContentIdentity, artifact.ProjectionFormatVersion }).ToArray(),
            }).ToArray(),
            Consents = plan.RequiredCapabilityConsents.OrderBy(item => item.PackageId, StringComparer.Ordinal)
                .Select(item => new { item.PackageId, item.PackageVersion, item.ManifestSha256, item.SourcePackageContentIdentity,
                    Capabilities = item.Capabilities.Order(StringComparer.Ordinal).ToArray() }).ToArray(),
        });

    private static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
