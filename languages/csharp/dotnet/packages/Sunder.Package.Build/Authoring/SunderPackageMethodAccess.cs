using Microsoft.CodeAnalysis;
using Sunder.Package.Build.Rpc.Authoring;
using Sunder.Package.Build.Rpc.Authoring.CSharp;

namespace Sunder.Package.Build.Authoring;

internal static class SunderPackageMethodAccess
{
    // Validate actual source references before closing the service-reference
    // graph. Carrying an interface in a value does not invoke its methods.
    internal static SunderPackageRolePlan Validate(SunderRpcCSharpCompilationResult compilation, SunderPackageRolePlan plan)
    {
        if (!plan.Success || compilation.MethodUses.Count == 0) return plan;
        var roles = plan.Types.ToDictionary(type => type.MetadataName, type => type.Roles, StringComparer.Ordinal);
        var hasApp = plan.Views.Count > 0 || plan.Types.Any(type => type.Roles == SunderPackageRoleMembership.App);
        var diagnostics = new List<SunderRpcCSharpCompilerDiagnostic>();
        foreach (var use in compilation.MethodUses)
        {
            var owner = use.Caller;
            while (owner?.ContainingType is { } parent) owner = parent;
            var membership = owner is null ? SunderPackageRoleMembership.None
                : roles.GetValueOrDefault(owner.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            if (membership == SunderPackageRoleMembership.None)
            {
                // Dynamic declarations are assembly-wide. At least one actual
                // consumer role must authorize each declared operation.
                if (!Permitted(use, "runtime") && !(hasApp && Permitted(use, "app"))) Deny(use, "Package");
                continue;
            }
            if ((membership & SunderPackageRoleMembership.Worker) != 0 && !use.LocalWorkerMethod && !Permitted(use, "runtime"))
                Deny(use, "Runtime");
            if ((membership & SunderPackageRoleMembership.App) != 0 && hasApp && !Permitted(use, "app"))
                Deny(use, "App");
        }
        return plan with { Diagnostics = diagnostics.Distinct().OrderBy(value => value.Path, StringComparer.Ordinal)
            .ThenBy(value => value.Line).ThenBy(value => value.Column).ToArray() };

        bool Permitted(SunderRpcMethodUse use, string role)
        {
            var owned = compilation.Contracts.FirstOrDefault(contract => contract.ContractKey == use.Contract);
            if (owned is not null)
            {
                var policy = role == "runtime" ? owned.RuntimeUse
                    : SunderRpcAuthoringDocuments.ResolveAppUse(owned.Exposure, owned.Descriptor, owned.AppUse);
                return policy?.Actions.Contains(use.Action, StringComparer.Ordinal) == true;
            }
            if (compilation.ImportedPackageApis.Any(api => api.ConsumerRoles.Contains(role, StringComparer.Ordinal)
                && api.Contracts.Any(contract => contract.ContractKey == use.Contract)
                && (api.SelectedContracts is null || api.SelectedContracts[use.Contract].Contains(use.Action, StringComparer.Ordinal)))) return true;
            return role == "runtime" && compilation.ImportedUses.Any(intent => intent.Contract.ContractKey == use.Contract
                && intent.Policy.Actions.Contains(use.Action, StringComparer.Ordinal));
        }

        void Deny(SunderRpcMethodUse use, string role)
        {
            var line = use.Location.GetLineSpan();
            diagnostics.Add(new("package-authoring.missing-action",
                $"{role} references '{use.Contract}' service '{use.Service}' method '{use.Method}' without '{use.Action}'. Review the role's actions or remove this call.",
                line.Path, line.StartLinePosition.Line + 1, line.StartLinePosition.Character + 1));
        }
    }
}
