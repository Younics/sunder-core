using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Sdk.Compatibility;
using Sunder.Sdk.Rpc;
using Xunit;

namespace Sunder.Core.Tests;

// Linked only into the Agent artifact consumers. Expectations come from reviewed
// CURRENT inputs, independently of the archives, owned baselines and runtime output.
internal sealed class AgentCurrentBaseline
{
    internal const string RootVariable = "SUNDER_AGENT_CURRENT_BASELINE_ROOT";
    internal const string InventoryPath = AgentCurrentInputs.InventoryPath;
    internal const string ContractsPath = AgentCurrentInputs.ContractsPath;
    internal const string AgentId = "younics.ai.agent";
    internal const string StackId = "sunder.stack.contributor";
    private readonly AgentCurrentInputs _inputs;

    private AgentCurrentBaseline(string root)
    {
        _inputs = AgentCurrentInputs.Load(root);
    }

    private AgentCurrentInputs.Inventory Inventory => _inputs.Expected;
    internal AgentCurrentInputs.ExpectedPackage[] Packages => Inventory.Packages;
    internal string PackageVersion => _inputs.PackageVersionFor(AgentId);
    internal string PackageVersionFor(string packageId) => _inputs.PackageVersionFor(packageId);
    internal string InventorySha256 => _inputs.InventorySha256;
    internal string ContractsSha256 => _inputs.ContractsSha256;
    internal IEnumerable<string> AppPackageIds => Packages.Where(package => package.HasApp).Select(package => package.PackageId).Order(StringComparer.Ordinal);

    internal static AgentCurrentBaseline Load()
    {
        var selected = Environment.GetEnvironmentVariable(RootVariable);
        if (!string.IsNullOrWhiteSpace(selected)) return new(Path.GetFullPath(selected));
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Sunder.Core.slnx")))
                return new(Path.GetFullPath(Path.Combine(directory.FullName, "..", "sunder-agent-package")));
        throw new InvalidDataException($"Set {RootVariable} to the independently reviewed Agent checkout containing {InventoryPath} and {ContractsPath}.");
    }

    internal string VerifyArchive(string path)
        => VerifyArchive(path, SunderPackageFormat.SupportedRuntimeIdentifiers);

    internal string VerifyCurrentRidArchive(string path, string rid)
    {
        Assert.Contains(rid, SunderPackageFormat.SupportedRuntimeIdentifiers);
        return VerifyArchive(path, [rid]);
    }

    private string VerifyArchive(string path, IReadOnlyList<string> expectedRids)
    {
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry(SunderPackageFormat.ManifestPath)!.Open();
        var manifest = JsonSerializer.Deserialize<SunderPackageManifest>(stream)!;
        var bundles = manifest.ContractBundles ?? throw new InvalidDataException("Current archive has no contract bundles.");
        var providers = manifest.Provides ?? throw new InvalidDataException("Current archive has no provider inventory.");
        var package = Assert.Single(Packages, package => package.PackageId == manifest.Id);
        Assert.Equal(_inputs.PackageVersionFor(package.PackageId), manifest.Version);
        VerifyTargets(package, manifest, expectedRids);
        VerifyContractSelection(manifest);
        var dependencies = manifest.DependsOn ?? [];
        if (package.PackageId == AgentId) Assert.Empty(dependencies);
        else
        {
            var dependency = Assert.Single(dependencies);
            Assert.Equal(AgentId, dependency.PackageId);
            Assert.Equal(">=2.0.0 <3.0.0", dependency.VersionRange);
            Assert.Equal(package.PackageId == "younics.sunder.package.maker" ? "optional" : "required", dependency.Presence);
        }
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("Sunder.Package.Agent.Protocol", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.Contains("Sunder.Package.Agent.Contracts", StringComparison.OrdinalIgnoreCase));
        foreach (var entry in archive.Entries.Where(entry => entry.FullName.EndsWith(".deps.json", StringComparison.Ordinal)))
        {
            using var dependenciesStream = entry.Open();
            using var dependenciesDocument = JsonDocument.Parse(dependenciesStream);
            Assert.DoesNotContain(dependenciesDocument.RootElement.GetProperty("libraries").EnumerateObject(), library =>
                library.Name.StartsWith("Sunder.Package.Agent.Protocol/", StringComparison.OrdinalIgnoreCase)
                || library.Name.StartsWith("Sunder.Package.Agent.Contracts/", StringComparison.OrdinalIgnoreCase));
        }
        Assert.Equal(package.Providers.Keys.Order(StringComparer.Ordinal), providers.Select(provider => provider!.ProviderId).Order(StringComparer.Ordinal));
        foreach (var bundle in bundles)
        {
            Assert.NotNull(bundle);
            var platform = bundle.ContractId == StackId;
            Assert.Equal(platform ? "platform" : "package", bundle.AuthorityKind);
            Assert.Equal(platform ? Inventory.Platform.AuthorityId : Contract(bundle.ContractId!).PackageId, bundle.AuthorityId);
            Assert.Equal(platform ? "public" : Contract(bundle.ContractId!).Exposure, bundle.Exposure);
            Assert.Equal(platform ? Inventory.Platform.Version : Version(Contract(bundle.ContractId!)), bundle.Version);
            Assert.Equal(bundle.AuthorityId == package.PackageId ? "owned" : "imported", bundle.Source);
            using var descriptorStream = archive.GetEntry(SunderPackageFormat.SharedPayloadRoot + bundle.DescriptorPath)!.Open();
            using var bytes = new MemoryStream();
            descriptorStream.CopyTo(bytes);
            var descriptor = SunderRpcContractDescriptor.Parse(bytes.ToArray());
            Assert.Equal(bytes.ToArray(), descriptor.GetCanonicalUtf8());
            Assert.Equal(bundle.ContractId, descriptor.ContractId);
            Assert.Equal(bundle.Version, descriptor.Version);
            Assert.Equal(bundle.DescriptorSha256, descriptor.Sha256);
            Assert.Equal(bundle.AbiSha256, descriptor.AbiSha256);
            if (!platform) Assert.Equal(_inputs.Descriptor(descriptor.ContractId).GetCanonicalUtf8(), bytes.ToArray());
        }
        foreach (var provider in providers)
        {
            Assert.NotNull(provider);
            Assert.Equal(package.Providers[provider.ProviderId!], provider.ContractId);
            var bundle = Assert.Single(bundles, bundle => bundle!.ContractId == provider.ContractId)!;
            Assert.Equal("runtime", provider.Role);
            Assert.Equal(bundle.Exposure == "public" ? "public" : "owner", provider.Audience);
            Assert.Equal(bundle.Version, provider.ContractVersion);
            Assert.Equal(bundle.DescriptorSha256, provider.DescriptorSha256);
            Assert.Equal(bundle.AbiSha256, provider.AbiSha256);
        }
        return package.PackageId;
    }

    private void VerifyTargets(AgentCurrentInputs.ExpectedPackage package, SunderPackageManifest manifest, IReadOnlyList<string> rids)
    {
        var targets = manifest.Targets ?? throw new InvalidDataException("Current archive has no targets.");
        var project = _inputs.ProjectFor(package.PackageId);
        string[] Includes(string item) => project.Root!.Elements("ItemGroup").Elements(item)
            .Select(element => element.Attribute("Include")!.Value).Order(StringComparer.Ordinal).ToArray();

        // Every companion App declares its own RPC allowlist in the canonical project.
        // Native-only checkouts have no such declarations.
        var methods = Includes("SunderBrowserRpcMethod");
        var expected = rids.Select(rid => $"runtime/{rid}/worker").ToList();
        if (package.HasApp) expected.AddRange(rids.Select(rid => $"app/{rid}/avalonia"));
        if (methods.Length > 0)
        {
            Assert.True(package.HasApp);
            expected.Add($"app/{SunderPackageFormat.BrowserRid}/{SunderPackageFormat.BrowserTargetKind}");
            var browser = Assert.Single(targets, t => t?.Rid == SunderPackageFormat.BrowserRid)!;
            Assert.Equal("index.html", browser.EntryPoint);
            Assert.NotEmpty(browser.Views!);
            Assert.Contains(SunderPackageFormat.BrowserBridgeV1Capability, browser.RequiredHostCapabilities!);
            Assert.NotNull(browser.BrowserAccess);
            Assert.Equal(methods, browser.BrowserAccess.RpcMethods);
            Assert.Equal(Includes("SunderBrowserSetting"), browser.BrowserAccess.Settings);
            Assert.Equal(Includes("SunderBrowserStackProvider"), browser.BrowserAccess.StackProviders ?? []);
        }
        Assert.Equal(methods.Length > 0 ? SunderPackageFormat.BrowserManifestVersion : SunderPackageFormat.CurrentManifestVersion,
            manifest.ManifestVersion);
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            targets.Select(t => $"{t?.Role}/{t?.Rid}/{t?.Kind}").Order(StringComparer.Ordinal));
        Assert.All(targets, target =>
        {
            Assert.NotNull(target);
            if (target.Rid != SunderPackageFormat.BrowserRid) Assert.Null(target.BrowserAccess);
            Assert.Equal(target.Role == "runtime" && package.SelectedContracts is { Count: > 0 },
                target.RequiredHostCapabilities!.Contains(SunderSdkCapabilities.PackageApiSelectionV1));
        });
    }

    internal void VerifyContractSelection(SunderPackageManifest manifest)
    {
        var package = _inputs.Package(manifest.Id!);
        VerifyApiImports(package, manifest);
        VerifyUses(package, manifest);

        // A provider can implement an imported contract without requesting
        // permission to invoke it. No unrelated bundle should enter the archive.
        var owned = Inventory.Contracts.Where(c => c.PackageId == package.PackageId).Select(c => c.ContractId);
        var imported = package.Providers.Values.Concat((manifest.UsesContracts ?? []).Select(u => u!.ContractId!)).Except(owned);
        var bundles = manifest.ContractBundles!;
        Assert.Equal(owned.Order(StringComparer.Ordinal),
            bundles.Where(b => b!.Source == "owned").Select(b => b!.ContractId).Order(StringComparer.Ordinal));
        Assert.Equal(imported.Order(StringComparer.Ordinal),
            bundles.Where(b => b!.Source == "imported").Select(b => b!.ContractId).Order(StringComparer.Ordinal));
    }

    private void VerifyApiImports(AgentCurrentInputs.ExpectedPackage package, SunderPackageManifest manifest)
    {
        var imports = manifest.PackageApiImports ?? [];
        if (package.PackageApi != true && package.SelectedContracts is not { Count: > 0 })
        {
            Assert.Empty(imports);
            return;
        }
        var import = Assert.Single(imports)!;
        Assert.Equal(AgentId, import.PackageId);
        Assert.Equal(package.Key == "agent-builder" ? "optional" : "required", import.Presence);
        Assert.Equal(package.SelectedContracts is null ? null : "contracts", import.Selection);
        var ids = package.SelectedContracts?.Keys.AsEnumerable()
            ?? Inventory.Contracts.Where(c => c.Exposure == "public").Select(c => c.ContractId).Order(StringComparer.Ordinal);
        var selected = ids.Select(id => (id, Version(Contract(id)))).ToArray();
        Assert.Equal(selected, import.BundleRefs!.Select(r => (r!.ContractId!, r.ContractVersion!)));
        Assert.Equal(selected, import.UseRefs!.Select(r => (r!.ContractId!, r.ContractVersion!)));
        Assert.All(import.UseRefs!, reference => Assert.Equal("runtime", reference!.Role));
    }

    private void VerifyUses(AgentCurrentInputs.ExpectedPackage package, SunderPackageManifest manifest)
    {
        // Check the full grant set independently of the import references. Owned
        // calls and Web's discovery-only use do not require a package API import.
        var expected = new Dictionary<(string Role, string Id), (bool Required, string[] Actions)>();
        foreach (var contract in Inventory.Contracts)
        {
            var id = contract.ContractId;
            string[] actions = contract.Streams.Length > 0 ? ["discover", "invoke", "subscribe"] : ["discover", "invoke"];
            if (contract.PackageId == package.PackageId && contract.App)
                expected.Add(("app", id), (contract.Exposure == "package", actions));
            if (contract.Exposure != "public") continue;
            if (package.PackageApi == true || (package.PackageId == AgentId && contract.Runtime))
                expected.Add(("runtime", id), (package.RequiredRuntime.Contains(id), actions));
            else if (package.SelectedContracts?.TryGetValue(id, out var grants) == true)
                expected.Add(("runtime", id), (package.RequiredRuntime.Contains(id), grants));
        }
        if (package.Key == "agent-tools-web")
            expected.Add(("runtime", "younics.ai.agent.execution.target"), (false, ["discover"]));
        foreach (var use in manifest.UsesContracts ?? [])
        {
            Assert.NotNull(use);
            Assert.True(expected.Remove((use.Role!, use.ContractId!), out var grant),
                $"Unexpected or duplicate use by {package.PackageId}: {use.Role}/{use.ContractId}.");
            Assert.Equal(Version(Contract(use.ContractId!)), use.ContractVersion);
            Assert.Equal(_inputs.Descriptor(use.ContractId!).AbiSha256, use.AbiSha256);
            Assert.Equal(grant.Required, use.Required);
            Assert.Equal(grant.Actions, use.Actions);
        }
        Assert.Empty(expected);
    }

    internal void VerifyProviders(IReadOnlyList<SunderRpcProviderSnapshot> providers)
    {
        Assert.Equal(Packages.SelectMany(package => package.Providers.Keys.Select(id => $"{package.PackageId}/{id}")).Order(StringComparer.Ordinal),
            providers.Select(provider => $"{provider.PackageId}/{provider.ProviderId}").Order(StringComparer.Ordinal));
        foreach (var provider in providers)
        {
            var package = Assert.Single(Packages, package => package.PackageId == provider.PackageId);
            Assert.Equal(package.Providers[provider.ProviderId], provider.ContractId);
            Assert.Equal(_inputs.PackageVersionFor(provider.PackageId), provider.PackageVersion);
            Assert.Equal(SunderRpcProviderState.Active, provider.State);
            if (provider.ContractId == StackId) Assert.Equal(Inventory.Platform.Version, provider.ContractVersion);
            else
            {
                var descriptor = _inputs.Descriptor(provider.ContractId);
                Assert.Equal(descriptor.Version, provider.ContractVersion);
                Assert.Equal(descriptor.Sha256, provider.DescriptorSha256);
                Assert.Equal(descriptor.AbiSha256, provider.AbiSha256);
            }
        }
    }

    private AgentCurrentInputs.ExpectedContract Contract(string id) => _inputs.Contract(id);
    private string Version(AgentCurrentInputs.ExpectedContract contract) => _inputs.Version(contract);
}
