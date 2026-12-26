using Sunder.Package.Build.Rpc.Authoring.CSharp;

namespace Sunder.Package.Build.Rpc.Authoring;

internal static class SunderRpcSelectionReview
{
    // Examples are file-local and use the compiler's actual resolved names.
    // Adding an import cannot rebind any source the author already accepted.
    internal static IReadOnlyList<string> Aliases(SunderRpcCSharpImportPrepassResult imports)
    {
        var interfaces = imports.PackageApis.SelectMany(api => api.Services).Select(service => service.InterfaceMetadataName)
            .Concat(imports.ProviderSurfaces.Where(surface => !surface.IsPlatform).Select(surface => surface.InterfaceMetadataName))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return interfaces.GroupBy(name => name[(name.LastIndexOf('.') + 1)..], StringComparer.Ordinal)
            .SelectMany(group => group.Count() == 1
                ? [$"using {group.Key} = global::{group.Single()};"]
                : group.Select(name => $"// Choose a distinct alias for global::{name}"))
            .ToArray();
    }

    internal static string Intent(SunderRpcContractLock selection, string id)
    {
        var providers = selection.ProviderImports.Values.Where(value => value.PackageId == id)
            .Select(value => $"implement {value.ContractId} as {value.Key} ({value.Presence})");
        var services = "no package API consumer grants";
        if (selection.PackageImports.TryGetValue(id, out var import))
        {
            var grants = import.SelectedContracts is null ? "all public package contracts and applicable actions"
                : string.Join(", ", import.SelectedContracts.Select(pair => $"{pair.Key}:{string.Join('+', pair.Value)}"));
            services = $"{import.Presence} {import.LocalName} [{string.Join(',', import.ConsumerRoles)}]: {grants}";
            if (import.RequiredContracts.Count != 0) services += $"; required: {string.Join(',', import.RequiredContracts)}";
        }
        return string.Join("; ", providers.Append(services));
    }

    internal static IEnumerable<string> Changes(SunderRpcContractLock before, SunderRpcContractLock after)
    {
        yield return $"Lock SHA-256: {before.Sha256} -> {after.Sha256}";
        foreach (var id in before.PackageArtifacts.Keys.Union(after.PackageArtifacts.Keys).Order(StringComparer.Ordinal))
        {
            var old = before.PackageArtifacts.GetValueOrDefault(id);
            var next = after.PackageArtifacts.GetValueOrDefault(id);
            if (Pin(old) != Pin(next)) yield return $"{id} artifact: {Pin(old)} -> {Pin(next)}";
            var oldIntent = Intent(before, id);
            var newIntent = Intent(after, id);
            if (oldIntent != newIntent) yield return $"{id} intent: {oldIntent} -> {newIntent}";
            if (old is null || next is null) continue;
            var changed = old.Contracts.Keys.Union(next.Contracts.Keys).Where(key =>
                !old.Contracts.TryGetValue(key, out var a) || !next.Contracts.TryGetValue(key, out var b)
                || a.ResolvedContractVersion != b.ResolvedContractVersion || a.DescriptorSha256 != b.DescriptorSha256
                || a.AbiSha256 != b.AbiSha256 || a.AuthorityId != b.AuthorityId || a.AuthorityKind != b.AuthorityKind).Order(StringComparer.Ordinal).ToArray();
            if (changed.Length != 0) yield return $"{id} changed public contracts: {string.Join(", ", changed)}";
            else if (old.SelectedPackageContentIdentity != next.SelectedPackageContentIdentity)
                yield return $"{id} artifact changed; public descriptors and ABI unchanged; selection intent {(oldIntent == newIntent ? "unchanged" : "changed")}.";
            if (old.ModelProjectionSha256 != next.ModelProjectionSha256)
                yield return $"{id} model projection: {old.ModelProjectionSha256} -> {next.ModelProjectionSha256}";
        }
        foreach (var key in before.PlatformImports.Keys.Union(after.PlatformImports.Keys).Order(StringComparer.Ordinal))
        {
            var old = before.PlatformImports.GetValueOrDefault(key);
            var next = after.PlatformImports.GetValueOrDefault(key);
            if (old != next) yield return $"Platform {key}: {old?.SelectedAuthorityContentIdentity ?? "absent"} -> {next?.SelectedAuthorityContentIdentity ?? "absent"}";
        }

        static string Pin(SunderRpcLockedPackageArtifact? artifact) => artifact is null ? "absent"
            : $"{artifact.SelectedPackageVersion} {artifact.SelectedPackageContentIdentity} ({artifact.RegistryOrigin ?? "local"}, {artifact.RequestedVersionRange}, prerelease={artifact.IncludePrerelease})";
    }
}
