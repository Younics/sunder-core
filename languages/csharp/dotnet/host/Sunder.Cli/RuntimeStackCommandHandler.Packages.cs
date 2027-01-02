using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Cli;

internal sealed partial class RuntimeStackCommandHandler
{
    private async Task<(int ExitCode, object? Preflight)> PreparePackageRequirementsAsync(SunderStackManifest manifest, ImportStackCommand command, CancellationToken token)
    {
        if (command.NativeWorkerApprovals is { Count: > 0 } && (manifest.Packages is not { Count: > 0 } || options.RegistryApiUrl is null))
        {
            output.Error("Native approval requires a Stack package installation plan.", "runtime.registry.consent_required");
            return (CliExitCodes.Conflict, null);
        }
        if ((manifest.Packages?.Count ?? 0) == 0) return (CliExitCodes.Success, null);
        if (options.RegistryApiUrl is null)
        {
            output.Info("No Registry is configured. Runtime will require the Stack packages to be active locally; no packages will be installed.");
            return (CliExitCodes.Success, null);
        }
        var request = new RuntimeRegistryPackageBatchRequest(options.RequireRegistryApiUrl().AbsoluteUri,
            manifest.Packages!.Select(package => new RuntimeRegistryPackageChangeRequest(package.PackageId!, null, [], package.InstallTag,
                string.IsNullOrWhiteSpace(package.MinimumVersion) ? ">=0.0.0-0" : $">={package.MinimumVersion}", package.Required != false)).ToArray());
        var plan = await packages.ResolveRegistryPackagePlanAsync(request, token).ConfigureAwait(false);
        if (plan.Success && (plan.ResolutionFingerprint is not { Length: 64 } fingerprint || !fingerprint.All(char.IsAsciiHexDigit)))
        {
            output.Error("Runtime did not return a valid Stack package plan fingerprint.", "runtime.stack.package_plan.invalid");
            return (CliExitCodes.Conflict, null);
        }
        var preflight = CliPackageChangePreflight.Create(plan);
        var data = CliJsonData.RegistryPackageExecution(preflight, command.DryRun, result: null);
        output.Data(data);
        var approved = CliPackageChangePreflight.Approved(preflight.RequiredCapabilityConsents, command.ApproveSensitiveCapabilities, command.NativeWorkerApprovals);
        var exit = CliRenderers.RegistryPackagePreflight(output, preflight, approved, null);
        if (exit != CliExitCodes.Success) return (exit, data);
        if (command.DryRun) return (CliExitCodes.Success, data);
        if (!approved)
        {
            output.Error("Review the Stack package content and required Worker approvals before using '--yes'.", "runtime.registry.consent_required");
            return (CliExitCodes.Conflict, data);
        }
        if (plan.Items.Count == 0) return (CliExitCodes.Success, data);
        var applied = await packages.ApplyRegistryPackagePlanAsync(request with
        {
            ExpectedResolutionFingerprint = plan.ResolutionFingerprint,
            CapabilityConsents = preflight.RequiredCapabilityConsents,
        }, token).ConfigureAwait(false);
        output.Data(CliJsonData.RegistryPackageExecution(preflight, command.DryRun, applied));
        return (CliRenderers.RegistryPackageChange(output, applied, includePlan: false, writeData: false),
            CliJsonData.RegistryPackageExecution(preflight, command.DryRun, applied));
    }
}
