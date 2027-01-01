using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sunder.Companions;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Build.Rpc.Authoring;
using Sunder.Package.Format;
using static Sunder.Package.Build.Authoring.SunderPrebuiltRoleInputs;

namespace Sunder.Package.Build.Tasks;

public sealed partial class ManageSunderPackageRoleInputsTask
{
    private ITaskItem Export()
    {
        var input = CaptureWithBrowser();
        var leaf = Full(DevPackagePath); var parent = Path.GetDirectoryName(leaf)!;
        if (Path.GetFileName(leaf) != "sunder-dev") throw Invalid("The native input must be a canonical sunder-dev leaf.");
        var output = Path.Combine(parent, FileName); var digest = output + ".sha256";
        var plans = BrowserInputs.Select(item => item.GetMetadata("RolePlanPath")).Prepend(RolePlanPath).Select(path =>
        {
            var root = Path.GetDirectoryName(Full(path))!;
            var item = new TaskItem(root); item.SetMetadata("DiscoveryRoot", Path.GetDirectoryName(root)!);
            return item;
        }).ToArray();
        var planLease = new ManageSunderRpcGeneratedOutputLockTask { BuildEngine = BuildEngine, Action = "Acquire", ProjectDirectory = ProjectDirectory, OutputDirectories = plans };
        if (!planLease.Execute()) throw Invalid("Could not acquire the native role-plan lease.");
        try
        {
            using var lease = GeneratedOutputLock.Acquire([GeneratedOutputLock.TargetLeafDiscoveryKey(parent, leaf)], [leaf, output, digest], cancellationToken: _cancellation.Token);
            var native = CapturePlan(input, RolePlanPath, RolePlanSha256, GeneratedGlobalUsingsFile, browser: false);
            SunderPrebuiltBrowserApp? browserApp = null;
            if (BrowserInputs.SingleOrDefault() is { } browser)
            {
                var portable = CapturePlan(browser, browser.GetMetadata("RolePlanPath"), browser.GetMetadata("RolePlanSha256"),
                    browser.GetMetadata("GlobalUsingsFile"), browser: true);
                browserApp = new(portable.Frame, portable.Plan.InputFingerprint, portable.Plan.NativePlanSha256, portable.Plan.Roles.Single());
            }
            var files = Tree(leaf, source: false, _cancellation.Token);
            var evidence = new SunderPrebuiltEvidence(1, native.Frame, native.Plan, "sunder-dev", files, browserApp);
            _ = ValidateEvidence(evidence, input, leaf, requireFrozen: false);
            var bytes = Write(evidence); var hash = Hash(bytes);
            var result = new TaskItem(output); result.SetMetadata("Sha256", hash); result.SetMetadata("RuntimeIdentifier", native.Frame.RuntimeIdentifier);
            BindPortableLeaf(result, evidence);
            var stage = output + ".stage-" + Guid.NewGuid().ToString("N"); var digestStage = digest + ".stage-" + Guid.NewGuid().ToString("N");
            try
            {
                GeneratedOutputTransaction.RecoverAndCleanup(output, digest);
                if (!System.IO.File.Exists(output) || !SunderRpcDescriptorFileReader.ReadStableBytes(output, MaximumDocumentBytes, "role-input evidence").AsSpan().SequenceEqual(bytes)
                    || !System.IO.File.Exists(digest) || Encoding.UTF8.GetString(SunderRpcDescriptorFileReader.ReadStableBytes(digest, 65, "role-input digest")) != hash + "\n")
                {
                    System.IO.File.WriteAllBytes(stage, bytes); System.IO.File.WriteAllText(digestStage, hash + "\n", new UTF8Encoding(false));
                    VerifyCapture(input);
                    foreach (var capture in BrowserInputs) VerifyCapture(capture);
                    Equal(files, Tree(leaf, source: false, _cancellation.Token), "Native payload");
                    _cancellation.Token.ThrowIfCancellationRequested();
                    GeneratedOutputTransaction.Commit(new(output, stage), new(digest, digestStage));
                }
            }
            finally { if (System.IO.File.Exists(stage)) System.IO.File.Delete(stage); if (System.IO.File.Exists(digestStage)) System.IO.File.Delete(digestStage); }
            Log.LogMessage(MessageImportance.High, "Qualified role inputs: {0} sha256={1}", output, hash);
            return result;
        }
        finally
        {
            var release = new ManageSunderRpcGeneratedOutputLockTask { BuildEngine = BuildEngine, Action = "Release", ProjectDirectory = ProjectDirectory, LeaseId = planLease.LeaseId };
            if (!release.Execute()) throw Invalid("Could not release the native role-plan lease.");
        }

        (SunderPrebuiltFrame Frame, SunderPrebuiltPlan Plan) CapturePlan(ITaskItem capture, string planPath, string digest, string globalUsings, bool browser)
        {
            var planRoot = Path.GetDirectoryName(Full(planPath))!;
            RequireHash(digest);
            var planBytes = SunderRpcDescriptorFileReader.ReadStableBytes(planPath, 32 * 1024 * 1024, "role plan");
            if (Hash(planBytes) != digest) throw Invalid("Role plan changed.");
            using var document = JsonDocument.Parse(planBytes); var plan = document.RootElement;
            var frame = Frame(BindPrivatePackageIdentity(capture, plan.GetProperty("packageId").GetString()!));
            // Qualification includes the reviewed tree's discovery envelope. Bind
            // it here to actual compiled inputs, rather than putting unrelated
            // tree membership into the role snapshot's compilation identity.
            var compiledPaths = plan.GetProperty("sourceFiles").EnumerateArray()
                .Select(source => Full(Path.GetFullPath(source.GetProperty("path").GetString()!, ProjectDirectory))).ToHashSet(StringComparer.Ordinal);
            var sdkUsings = string.IsNullOrWhiteSpace(globalUsings) ? null : Full(Path.GetFullPath(globalUsings, ProjectDirectory));
            if (sdkUsings is not null && compiledPaths.Contains(sdkUsings))
            {
                ValidateSdkGlobalUsings(sdkUsings, frame);
                compiledPaths.Remove(sdkUsings);
            }
            if (!compiledPaths.SetEquals(frame.Items.Where(item => item.Kind == "compile").Select(item => Child(capture.GetMetadata("SourceRoot"), item.Identity))))
                throw Invalid("Compiled source membership differs from the captured authored inputs.");
            foreach (var source in plan.GetProperty("sourceFiles").EnumerateArray())
            {
                var path = Path.GetFullPath(source.GetProperty("path").GetString()!, ProjectDirectory);
                var sourceBytes = SunderRpcDescriptorFileReader.ReadStableBytes(path, 4 * 1024 * 1024, "compiled authored source");
                if (Hash(sourceBytes) != source.GetProperty("sha256").GetString()) throw Invalid("Compiled source differs from the captured reviewed source.");
            }
            foreach (var resource in plan.GetProperty("resources").EnumerateArray())
                if (File(resource.GetProperty("sourcePath").GetString()!, "resource", 64 * 1024 * 1024, _cancellation.Token).Sha256 != resource.GetProperty("sha256").GetString())
                    throw Invalid("Compiled resource differs from current reviewed input.");
            var defines = frame.Properties["DefineConstants"].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            if (!defines.SequenceEqual(plan.GetProperty("defineConstants").EnumerateArray().Select(value => value.GetString()), StringComparer.Ordinal)) throw Invalid("Role-plan compiler constants differ from the captured frame.");
            var roles = new List<SunderPrebuiltRole>();
            // The common source planner can describe a view without producing
            // a native App. Only the Wasm producer compiles that role.
            var hasApp = plan.GetProperty("hasApp").GetBoolean() && !frame.Properties.ContainsKey("AvaloniaUi");
            string[] selectedRoles = browser ? ["app"] : hasApp ? ["worker", "app"] : ["worker"];
            foreach (var role in selectedRoles)
            {
                var reader = new ReadSunderPackageRoleInputsTask { BuildEngine = BuildEngine, PlanPath = planPath, ExpectedSha256 = digest,
                    ProjectIdentity = frame.ProjectIdentity, Configuration = frame.Configuration, TargetFramework = frame.TargetFramework,
                    RuntimeIdentifier = frame.RuntimeIdentifier, PackageVersion = frame.PackageVersion, Role = role, OutputLockLeaseId = planLease.LeaseId };
                if (!reader.Execute()) throw Invalid("Native role inputs no longer match their compiled plan.");
                var dependencies = plan.GetProperty(role + "Dependencies");
                var generated = plan.GetProperty(role + "Compile").EnumerateArray()
                    .Concat(dependencies.ValueKind == JsonValueKind.Null ? [] : dependencies.GetProperty("files").EnumerateArray())
                    .Concat(plan.GetProperty("resources").EnumerateArray().Where(value => value.GetProperty("roles").GetString() is "shared" || value.GetProperty("roles").GetString() == role)
                        ).GroupBy(value => value.GetProperty("path").GetString()!, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group =>
                    {
                        var hashes = group.Select(value => value.GetProperty("sha256").GetString()!).Distinct(StringComparer.Ordinal).ToArray();
                        if (hashes.Length != 1) throw Invalid("Conflicting native generated-input hashes.");
                        return NativeFile(Child(planRoot, group.Key), group.Key, hashes[0]);
                     }).ToArray();
                var publicProjectionPath = Path.Combine(planRoot, SunderRpcAuthoringDocuments.ModelProjectionLogicalPath);
                var publicProjectionBytes = SunderRpcDescriptorFileReader.ReadStableBytes(publicProjectionPath, 4_194_304, "native model projection input");
                generated = generated.Append(NativeFile(publicProjectionPath, SunderRpcAuthoringDocuments.ModelProjectionLogicalPath, Hash(publicProjectionBytes)))
                    .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
                var receipt = System.IO.File.ReadAllText(reader.AuthoringReceipts.Single().ItemSpec, Encoding.UTF8);
                roles.Add(new(role, dependencies.ValueKind == JsonValueKind.Null ? [] : dependencies.GetProperty("libraries").EnumerateArray().Select(value => value.GetString()!).ToArray(),
                    generated, References(role + "References"), References(role + "RuntimeReferences"), receipt));
            }
            return (frame, new(plan.GetProperty("inputFingerprint").GetString()!, digest, hasApp, roles.ToArray()));

            SunderPrebuiltFile[] References(string name) => plan.GetProperty(name).EnumerateArray()
                .Select(value => NativeFile(value.GetProperty("path").GetString()!, value.GetProperty("name").GetString()!, value.GetProperty("sha256").GetString()!))
                .OrderBy(value => value.Path, StringComparer.Ordinal).ToArray();

            SunderPrebuiltFile NativeFile(string path, string identity, string expectedHash)
            {
                var file = File(path, identity, 64 * 1024 * 1024, _cancellation.Token);
                if (file.Sha256 != expectedHash) throw Invalid("Native input changed after role-plan validation.");
                return file;
            }
        }
    }

    private static void ValidateSdkGlobalUsings(string path, SunderPrebuiltFrame frame)
    {
        var bytes = SunderRpcDescriptorFileReader.ReadStableBytes(path, 4 * 1024 * 1024, "SDK global usings");
        var tree = CSharpSyntaxTree.ParseText(new UTF8Encoding(false, true).GetString(bytes));
        var root = tree.GetCompilationUnitRoot();
        if (tree.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            || root.Members.Count != 0 || root.AttributeLists.Count != 0 || root.Externs.Count != 0 || root.ContainsDirectives
            || root.Usings.Any(value => value.GlobalKeyword.IsKind(SyntaxKind.None)))
            throw Invalid("The SDK global-using input contains non-using source.");
        var expected = frame.Items.Where(item => item.Kind == "using").Select(item =>
        {
            var isStatic = item.Metadata.TryGetValue("Static", out var flag) && string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
            var alias = item.Metadata.GetValueOrDefault("Alias");
            var text = "global using " + (isStatic ? "static " : "") + (string.IsNullOrEmpty(alias) ? "" : alias + " = ") + item.Identity + ";";
            return CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot().Usings.Single().WithoutTrivia().NormalizeWhitespace().ToFullString();
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var actual = root.Usings.Select(value => value.WithoutTrivia().NormalizeWhitespace().ToFullString()).Order(StringComparer.Ordinal);
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal)) throw Invalid("SDK global usings differ from the captured evaluated Using items. Expected: "
            + string.Join(" | ", expected.Take(16)) + "; actual: " + string.Join(" | ", actual.Take(16)));
    }

    private static void BindPortableLeaf(ITaskItem result, SunderPrebuiltEvidence evidence)
    {
        if (!evidence.Inputs.Properties.TryGetValue("PortableBinding", out var binding)) return;
        var avalonia = evidence.Inputs.Properties.GetValueOrDefault("AvaloniaUi") == "true";
        if (evidence.RolePlan.HasApp || !avalonia && evidence.BrowserApp is not null)
            throw Invalid("A portable package cannot select a native or legacy Browser App.");
        if (avalonia && evidence.BrowserApp is not null) result.SetMetadata("AvaloniaProducer", "true");
        if (binding != "headless") RequireHash(binding);
        byte[] Digest(string path) => Convert.FromHexString(evidence.Files.Single(file => file.Path == path).Sha256);
        result.SetMetadata("PortableBinding", binding);
        result.SetMetadata("WorkerSourcesSha256", Hash(Write(evidence.Inputs.Sources)));
        result.SetMetadata("WorkerContentIdentity", SunderPackageInspectionFiles.ContentIdentity(
            Digest(SunderPackageFormat.ManifestPath), Digest(SunderPackageFormat.ContentIndexPath)));
    }

    private ITaskItem Validate()
    {
        var input = CaptureWithBrowser(); var frame = Frame(input);
        var selectionPath = Full(SelectionFile);
        var selectionBytes = SunderRpcDescriptorFileReader.ReadStableBytes(selectionPath, 32768, "prebuilt selection");
        var selection = Read<SunderPrebuiltSelection>(selectionBytes, 32768);
        ValidateSelection(selection);
        var selected = selection.Inputs.SingleOrDefault(value => value.RuntimeIdentifier == frame.RuntimeIdentifier)
            ?? throw Invalid("The requested exact RID has no qualified native input.");
        var path = Child(Path.GetDirectoryName(selectionPath)!, selected.Path);
        var leaf = Path.Combine(Path.GetDirectoryName(path)!, "sunder-dev");
        using var lease = GeneratedOutputLock.Acquire([GeneratedOutputLock.TargetLeafDiscoveryKey(Path.GetDirectoryName(path)!, leaf)], [path, leaf, selectionPath], cancellationToken: _cancellation.Token);
        var evidence = ReadEvidence(path, selected.Sha256);
        _ = ValidateEvidence(evidence, input, leaf, requireFrozen: true);
        var result = new TaskItem(input) { ItemSpec = path };
        result.SetMetadata("EvidenceSha256", selected.Sha256); result.SetMetadata("SelectionFile", selectionPath);
        result.SetMetadata("SelectionSha256", Hash(selectionBytes)); result.SetMetadata("RuntimeIdentifier", frame.RuntimeIdentifier);
        return result;
    }

    private void Pack()
    {
        if (ValidatedInputs.Length is < 1 or > 6 || ExpectedRuntimeIdentifiers.Length is < 1 or > 6
            || ExpectedRuntimeIdentifiers.Distinct(StringComparer.Ordinal).Count() != ExpectedRuntimeIdentifiers.Length
            || !ExpectedRuntimeIdentifiers.Order(StringComparer.Ordinal).SequenceEqual(ValidatedInputs.Select(input => input.GetMetadata("RuntimeIdentifier")).Order(StringComparer.Ordinal)))
            throw Invalid("Prebuilt fan-in requires exactly one complete native input for every selected RID.");
        var selectionPath = Full(SelectionFile);
        var selectionBytes = SunderRpcDescriptorFileReader.ReadStableBytes(selectionPath, 32768, "prebuilt selection");
        var selection = Read<SunderPrebuiltSelection>(selectionBytes, 32768); ValidateSelection(selection);
        if (!selection.Inputs.Select(input => input.RuntimeIdentifier).Order(StringComparer.Ordinal).SequenceEqual(ExpectedRuntimeIdentifiers.Order(StringComparer.Ordinal)))
            throw Invalid("Prebuilt selection contains missing or extra RIDs.");
        var leafPaths = ValidatedInputs.Select(input => Path.Combine(Path.GetDirectoryName(Full(input.ItemSpec))!, "sunder-dev")).ToArray();
        if (Portable)
        {
            var destination = Full(PackageOutputPath);
            PortablePackageWriter.RequireSeparateWorkers(destination, selectionPath, leafPaths);
            PortablePackageWriter.RequireSeparateInputs(ProjectDirectory, UiRoot, AssetsDirectory, Path.GetDirectoryName(destination)!);
        }
        var keys = leafPaths.Select(leaf => GeneratedOutputLock.TargetLeafDiscoveryKey(Path.GetDirectoryName(leaf)!, leaf));
        var authoredPaths = ValidatedInputs.SelectMany(input => new[] { Child(input.GetMetadata("SourceRoot"), Frame(input).OwnedBaseline), Child(input.GetMetadata("SourceRoot"), Frame(input).ContractLock) });
        using var leases = GeneratedOutputLock.Acquire(keys,
            leafPaths.Concat(ValidatedInputs.Select(input => input.ItemSpec)).Concat(authoredPaths).Append(selectionPath),
            cancellationToken: _cancellation.Token, waitingForOutput: WaitingForInputLease);
        var leaves = leafPaths.Select(path =>
        {
            var item = new TaskItem(path);
            item.SetMetadata("DiscoveryRoot", Path.GetDirectoryName(path)!);
            return (ITaskItem)item;
        }).ToArray();
        var manifests = VerifyAll();
        var stage = Path.Combine(Path.GetTempPath(), "sunder-prebuilt-pack-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stage);
        try
        {
            var aggregate = new AggregateSunderPackageTask { BuildEngine = BuildEngine, TargetLeaves = leaves,
                Portable = Portable, UiRoot = UiRoot, UiEntry = UiEntry, UiViews = UiViews, UiLinks = UiLinks,
                UiCapabilities = UiCapabilities, AssetsDirectory = AssetsDirectory,
                OutputPath = Path.Combine(stage, "sunder-dev"), OutputDiscoveryRoot = stage, TargetDirectory = stage,
                // Archive fan-in uses qualified native evidence, never the source
                // compiler's cache or a development-loading handoff.
                ProjectDirectory = ProjectDirectory, ExpectedPackageVersion = PackageVersion, InputsAlreadyLeased = true,
                EmitDevelopmentImports = false, CancellationToken = _cancellation.Token };
            if (!aggregate.Execute()) throw Invalid("Prebuilt composition failed; the prior archive was retained.");
            var pack = new PackSunderPackageTask { BuildEngine = BuildEngine, DevPackagePath = aggregate.NormalizedOutputPath,
                Portable = Portable, UiRoot = UiRoot, UiEntry = UiEntry, UiViews = UiViews, UiLinks = UiLinks,
                UiCapabilities = UiCapabilities, AssetsDirectory = AssetsDirectory, PackageVersion = PackageVersion,
                PortableContentIdentity = aggregate.PortableContentIdentity,
                DevPackageDiscoveryRoot = stage, PackageOutputPath = PackageOutputPath, ProjectDirectory = ProjectDirectory,
                QualifiedPrebuiltValidation = manifest =>
                {
                    _ = VerifyAll();
                    PackSunderPackageTask.RequireMatchingProjection(manifests[0], manifest);
                }, BeforeArchivePublication = BeforeArchivePublication, CancellationToken = _cancellation.Token };
            if (!pack.Execute()) throw Invalid("Prebuilt archive publication failed; the prior archive was retained.");
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }

        SunderPackageManifest[] VerifyAll()
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            if (!SunderRpcDescriptorFileReader.ReadStableBytes(selectionPath, 32768, "prebuilt selection").AsSpan().SequenceEqual(selectionBytes)) throw Invalid("Prebuilt selection changed while waiting/packing.");
            var output = new SunderPackageManifest[ValidatedInputs.Length];
            for (var i = 0; i < ValidatedInputs.Length; i++)
            {
                var input = ValidatedInputs[i];
                if (input.GetMetadata("SelectionSha256") != Hash(selectionBytes) || Full(input.GetMetadata("SelectionFile")) != selectionPath) throw Invalid("Mixed selection frames.");
                var selected = selection.Inputs.Single(value => value.RuntimeIdentifier == input.GetMetadata("RuntimeIdentifier"));
                if (Full(input.ItemSpec) != Full(Child(Path.GetDirectoryName(selectionPath)!, selected.Path)) || input.GetMetadata("EvidenceSha256") != selected.Sha256) throw Invalid("A validated artifact locator changed.");
                var evidence = ReadEvidence(input.ItemSpec, selected.Sha256);
                output[i] = ValidateEvidence(evidence, input, leafPaths[i], requireFrozen: true);
                if (Portable != evidence.Inputs.Properties.ContainsKey("PortableBinding"))
                    throw Invalid("The selected role inputs use a different package format.");
                if (Portable) BindPortableLeaf(leaves[i], evidence);
            }
            return output;
        }
    }

    internal static void RequireBrowserAccess(IReadOnlyDictionary<string, string> properties, SunderPackageTargetManifest target)
    {
        if (!properties.TryGetValue("SunderBrowserRpcMethod", out var methods)
            || !properties.TryGetValue("SunderBrowserSetting", out var settings)
            || !properties.TryGetValue("SunderBrowserStackProvider", out var stackProviders))
            throw Invalid("The source frame lacks the Browser method, settings or Stack provider selection.");
        Equal(AggregateSunderPackageTask.BrowserAccess(methods, settings, stackProviders), target.BrowserAccess,
            "Browser method, settings and Stack provider selections");
    }

    internal static void RequireBrowserLinks(string package, IReadOnlyDictionary<string, string> properties,
        SunderPackageTargetManifest target, SunderPrebuiltFile[] files)
    {
        if (!properties.TryGetValue("SunderBrowserViewLink", out var links))
            throw Invalid("The source frame lacks the Browser link selection.");
        var expected = AggregateSunderPackageTask.BrowserLinks(package, target, links);
        var path = "payload/app/" + SunderPackageFormat.BrowserRid + "/" + BrowserViewLink.FileName;
        var file = files.SingleOrDefault(f => f.Path == path);
        if (file != (expected.Length == 0 ? null : new SunderPrebuiltFile(path, expected.Length, Hash(expected))))
            throw Invalid("The Browser links differ from the source frame.");
    }

    private SunderPackageManifest ValidateEvidence(SunderPrebuiltEvidence evidence, ITaskItem input, string leaf, bool requireFrozen)
    {
        if (evidence.SchemaVersion != 1 || evidence.Leaf != "sunder-dev" || evidence.RolePlan is null || evidence.Inputs is null
            || evidence.Files is null || evidence.Files.Length is < 1 or > MaximumFiles) throw Invalid("Unsupported or incomplete role-input evidence.");
        input = BindPrivatePackageIdentity(input, evidence.Inputs.PackageId);
        var frame = Frame(input);
        SunderPrebuiltSdkInputs.RequireEqual(frame, evidence.Inputs); VerifyCapture(input);
        RequireHash(evidence.RolePlan.NativePlanSha256); RequireHash(evidence.RolePlan.InputFingerprint);
        if (evidence.RolePlan.Roles is not { Length: >= 1 and <= 2 } || evidence.RolePlan.Roles.Any(role => role is null))
            throw Invalid("Invalid native role set.");
        var names = evidence.RolePlan.Roles.Select(role => role.Role).ToArray();
        if (!names.SequenceEqual(evidence.RolePlan.HasApp ? new[] { "worker", "app" } : ["worker"])) throw Invalid("The complete Worker/App role set is required.");
        Equal(evidence.Files, Tree(leaf, source: false, _cancellation.Token), "Native leaf bytes/membership");
        SunderPackageManifest manifest;
        var avalonia = frame.Properties.GetValueOrDefault("AvaloniaUi") == "true";
        if (avalonia && evidence.BrowserApp is not null)
        {
            var inspected = SunderPortableArchive.InspectDirectoryAsync(leaf, _cancellation.Token).GetAwaiter().GetResult();
            var ui = PortablePackageWriter.Ui.FromProject(ProjectDirectory, UiRoot, UiEntry, UiViews, UiLinks, UiCapabilities);
            if (ui is not { IsAvalonia: true } || ui.AvaloniaPolicy() != frame.Properties["PortableBinding"])
                throw Invalid("The selected Avalonia policy changed.");
            manifest = PortablePackageWriter.WorkerManifest(inspected.Package);
            PortablePackageWriter.VerifyManifest(leaf, manifest, ui.FromProducer(inspected), inspected);
        }
        else
        {
            var validation = SunderPackageArchiveInspector.ValidateExtractedPackageAsync(leaf, _cancellation.Token).GetAwaiter().GetResult();
            if (!validation.Success) throw Invalid("Canonical native leaf validation failed: " + string.Join(" | ", validation.Errors));
            manifest = validation.Manifest!;
        }
        var browser = frame.Properties.GetValueOrDefault("SunderPackageBrowser") == "true";
        var native = manifest.Targets!.Where(target => target!.Rid != SunderPackageFormat.BrowserRid).ToArray();
        if (manifest.Id != frame.PackageId || manifest.Version != frame.PackageVersion
            || browser != (manifest.ManifestVersion == SunderPackageFormat.BrowserManifestVersion)
            || native.Any(target => target!.Rid != frame.RuntimeIdentifier || target.TargetFramework != frame.TargetFramework)
            || !native.Select(target => target!.Role!).Order(StringComparer.Ordinal).SequenceEqual((evidence.RolePlan.HasApp ? new[] { "app", "runtime" } : ["runtime"])))
            throw Invalid("The native package/version/framework/RID/role closure differs from its source frame.");
        if (browser)
        {
            var target = manifest.Targets!.Single(target => target!.Rid == SunderPackageFormat.BrowserRid)!;
            RequireBrowserAccess(frame.Properties, target);
            RequireBrowserLinks(frame.PackageId, frame.Properties, target, evidence.Files);
        }
        var baselinePath = Child(input.GetMetadata("SourceRoot"), frame.OwnedBaseline);
        var baseline = GeneratedOutputPathSafety.PathExists(baselinePath) ? SunderRpcAuthoringDocuments.ReadOwnedPackageBaseline(baselinePath)
            : new SunderRpcOwnedPackageBaseline(frame.PackageId, new Dictionary<string, SunderRpcOwnedContractBaseline>(), [], Hash([]));
        if (baseline.Sha256 != frame.OwnedBaselineSha256 || baseline.PackageId != frame.PackageId) throw Invalid("Owned baseline changed.");
        foreach (var entry in baseline.Contracts.Where(entry => entry.Value.Current is not null && !SunderRpcAuthoringDocuments.HasPublicEvidence(entry.Value)))
            throw Invalid($"rpc-authoring.private-baseline-unsupported: '{entry.Key}' requires the current reviewed baseline.");
        var currentLock = SunderRpcAuthoringDocuments.ReadContractLock(Child(input.GetMetadata("SourceRoot"), frame.ContractLock), AllowDevelopmentRegistryOrigin);
        var presentRoles = new HashSet<string>(evidence.RolePlan.HasApp ? new[] { "app", "runtime" } : ["runtime"], StringComparer.Ordinal);
        if (ValidateBrowserCapture(input, frame, evidence) is { } portable)
            ValidateRoleFiles(portable);
        var projections = evidence.RolePlan.Roles.Select(role =>
        {
            ValidateRoleFiles(role);
            using var receipt = JsonDocument.Parse(role.Receipt);
            var appReceipt = receipt.RootElement.TryGetProperty("role", out var receiptRole);
            if ((role.Role == "app") != appReceipt || appReceipt && receiptRole.GetString() != "app") throw Invalid("Mixed Worker/App receipt roles.");
            if (receipt.RootElement.GetProperty("inputFingerprint").GetString() != evidence.RolePlan.InputFingerprint) throw Invalid("Mixed role-plan/receipt source frames.");
            var projected = SunderRpcAuthoringDocuments.ParseAuthoringReceiptProjection(Encoding.UTF8.GetBytes(role.Receipt), frame.ContractLockSha256, frame.PackageId, frame.PackageVersion);
            SunderRpcAuthoringDocuments.ValidateReceiptConsumerRoles(currentLock, projected.Manifest, role.Role == "worker" ? "runtime" : "app", presentRoles, projected.RoleUses);
            return projected;
        }).ToArray();
        var expected = SunderRpcAuthoringDocuments.MergeReceiptProjections(projections);
        var owned = expected.Manifest.ContractBundles!.Where(bundle => bundle!.Source == "owned" && (bundle.Exposure == "public"
            || baseline.Contracts.Values.Any(contract => SunderRpcAuthoringDocuments.HasPublicEvidence(contract) && contract.ContractId == bundle.ContractId))).Select(bundle => bundle!.ContractId!).Order(StringComparer.Ordinal);
        if (!owned.SequenceEqual(baseline.Contracts.Values.Where(contract => contract.Current is not null && SunderRpcAuthoringDocuments.HasPublicEvidence(contract)).Select(contract => contract.ContractId).Order(StringComparer.Ordinal))) throw Invalid("Public API membership differs from the reviewed baseline.");
        foreach (var (key, contract) in baseline.Contracts.Where(pair => pair.Value.Current is not null && SunderRpcAuthoringDocuments.HasPublicEvidence(pair.Value)))
        {
            if (requireFrozen && contract.Current!.State is not ("release-frozen" or "published")) throw Invalid("Prebuilt packing requires frozen/published owned APIs.");
            if (!expected.Contracts.TryGetValue(key, out var descriptor) || !descriptor.GetCanonicalUtf8().AsSpan().SequenceEqual(contract.Current!.Descriptor.GetCanonicalUtf8())) throw Invalid("Owned descriptor/ABI identity differs from the reviewed baseline.");
            SunderRpcAuthoringDocuments.RequireReviewedProjection(key, contract.Current!, descriptor, expected.ModelProjections[key], expected.MethodPolicies[key]);
            var bundle = expected.Manifest.ContractBundles!.Single(value => value!.ContractId == descriptor.ContractId)!;
            if (bundle.Exposure != contract.Current!.Exposure.ToString().ToLowerInvariant()) throw Invalid("Owned API exposure differs from the reviewed baseline.");
        }
        if (evidence.RolePlan.HasApp || avalonia && evidence.BrowserApp is not null)
        {
            var workerReceipt = JsonNode.Parse(evidence.RolePlan.Roles[0].Receipt)!;
            var appReceipt = JsonNode.Parse(avalonia ? evidence.BrowserApp!.App.Receipt : evidence.RolePlan.Roles[1].Receipt)!;
            var appContracts = workerReceipt["contracts"]!.AsArray()
                .Where(contract => projections[0].Manifest.ContractBundles!.Any(bundle => bundle!.Source == "owned" && bundle.ContractId == contract!["contractId"]!.GetValue<string>()))
                .Select(contract => { var copy = contract!.DeepClone().AsObject(); copy.Remove("runtimeUse"); return copy; })
                .ToDictionary(contract => contract["contractId"]!.GetValue<string>(), StringComparer.Ordinal);
            foreach (var contract in appReceipt["contracts"]!.AsArray().Where(contract => avalonia || projections[1].Manifest.ContractBundles!.Any(bundle =>
                bundle!.Source == "owned" && bundle.ContractId == contract!["contractId"]!.GetValue<string>())))
                if (appContracts.TryGetValue(contract!["contractId"]!.GetValue<string>(), out var worker) ? !JsonNode.DeepEquals(worker, contract) : avalonia)
                    throw Invalid("App and Worker receipts disagree on shared owned API/model projection or App-use policy.");
        }
        PackSunderPackageTask.RequireMatchingProjection(expected.Manifest, manifest);
        var projectionPath = ArchiveRelativePath.Parse(SunderRpcAuthoringDocuments.ModelProjectionArchivePath).ToPlatformPath(leaf);
        if (!SunderRpcDescriptorFileReader.ReadStableBytes(projectionPath, 4_194_304, "qualified public model projection").AsSpan()
            .SequenceEqual(SunderRpcAuthoringDocuments.PublicModelProjectionBytes(expected)))
            throw Invalid("Qualified role payload model projection differs from its original role receipts; requalify the changed source inputs.");
        return expected.Manifest;

        static void ValidateRoleFiles(SunderPrebuiltRole role)
        {
            ValidateFiles(role.GeneratedInputs, MaximumFiles, requireNonempty: true);
            ValidateFiles(role.References, 4096, requireNonempty: false);
            ValidateFiles(role.RuntimeReferences, 4096, requireNonempty: false);
            if (role.Libraries is null || role.Libraries.Length > 8192 || role.Libraries.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 1024)
                || role.Libraries.Distinct(StringComparer.OrdinalIgnoreCase).Count() != role.Libraries.Length) throw Invalid("Invalid role library closure.");
        }

        static void ValidateFiles(SunderPrebuiltFile[] files, int maximum, bool requireNonempty)
        {
            if (files is null || files.Length > maximum || requireNonempty && files.Length == 0) throw Invalid("Invalid role-input file count.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); string? previous = null; long total = 0;
            foreach (var file in files)
            {
                if (file is null || !ArchiveRelativePath.TryParse(file.Path, 1024, 32, out _, out _) || !seen.Add(file.Path)
                    || previous is not null && string.CompareOrdinal(previous, file.Path) >= 0 || file.Bytes < 0
                    || file.Bytes > 64 * 1024 * 1024 || (total += file.Bytes) > MaximumSourceBytes) throw Invalid("Invalid role-input path/order/size closure.");
                RequireHash(file.Sha256); previous = file.Path;
            }
        }
    }

    private static SunderPrebuiltEvidence ReadEvidence(string path, string hash)
    {
        RequireHash(hash); var bytes = SunderRpcDescriptorFileReader.ReadStableBytes(path, MaximumDocumentBytes, "qualified role-input evidence");
        if (Hash(bytes) != hash) throw Invalid("Role-input evidence differs from the explicitly selected SHA-256.");
        return Read<SunderPrebuiltEvidence>(bytes);
    }
    private static void ValidateSelection(SunderPrebuiltSelection selection)
    {
        if (selection.SchemaVersion != 1 || selection.Inputs is null || selection.Inputs.Length is < 1 or > 6 || selection.Inputs.Any(input => input is null)
            || selection.Inputs.Select(input => input.RuntimeIdentifier).Distinct(StringComparer.Ordinal).Count() != selection.Inputs.Length
            || selection.Inputs.Select(input => input.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selection.Inputs.Length) throw Invalid("Invalid prebuilt input selection.");
        foreach (var input in selection.Inputs)
        {
            if (!Rids.Contains(input.RuntimeIdentifier) || !ArchiveRelativePath.TryParse(input.Path, 1024, 32, out _, out _) || Path.GetFileName(input.Path) != FileName) throw Invalid("Invalid exact-RID artifact locator.");
            RequireHash(input.Sha256);
        }
    }
}
