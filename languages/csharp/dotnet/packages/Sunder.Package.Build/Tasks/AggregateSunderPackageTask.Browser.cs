using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Build.Framework;
using Sunder.Companions;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Format;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Compatibility;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Build.Tasks;

public sealed partial class AggregateSunderPackageTask
{
    private static JsonDocument ReadBrowserPlan(ITaskItem input)
    {
        var path = input.GetMetadata("SnapshotPath");
        var bytes = SunderRpcDescriptorFileReader.ReadStableBytes(path, 32 * 1024 * 1024, "Browser role plan");
        if (SunderPrebuiltRoleInputs.Hash(bytes) != input.GetMetadata("Sha256"))
            throw BrowserError("The role plan changed after compilation.");
        return JsonDocument.Parse(bytes);
    }

    internal static void RequireMatchingAppManifests(SunderPackageManifest native, SunderPackageManifest portable)
    {
        if (native.Targets is not [{ Role: SunderPackageFormat.AppHostRole, Kind: SunderPackageFormat.AvaloniaTargetKind,
                RequiredHostCapabilities: { } requirements }]
            || portable.Targets is not [{ RequiredHostCapabilities: { } retained }])
            throw BrowserError("Separate compilation requires two generated Avalonia App leaves.");

        // Both leaves were independently validated. Removing Desktop code can drop
        // inferred service requirements. Project only those omissions for comparison;
        // the original native leaf still supplies the published targets and RPC policy.
        var expected = JsonSerializer.SerializeToNode(native, JsonOptions)!;
        expected["targets"]![0]!["requiredHostCapabilities"] = JsonSerializer.SerializeToNode(
            requirements.Where(value => !IsDesktopService(value) || retained.Contains(value, StringComparer.Ordinal)), JsonOptions);
        if (!JsonNode.DeepEquals(expected, JsonSerializer.SerializeToNode(portable, JsonOptions)))
            throw BrowserError("The Browser App must retain the native App identity, requirements and contract declarations.");
    }

    private static bool IsDesktopService(string? capability) => capability is
        SunderSdkCapabilities.AppActivationServicesV1 or SunderSdkCapabilities.AppStateUpdatesV1
        or SunderSdkCapabilities.BackgroundProcessesV1 or SunderSdkCapabilities.LoggingV1
        or SunderSdkCapabilities.NotificationsV1 or SunderSdkCapabilities.PackageDevelopmentV1
        or SunderSdkCapabilities.PackageDevelopmentFeedbackV1 or SunderSdkCapabilities.PackageDevelopmentLogQueriesV1
        or SunderSdkCapabilities.PackageDevelopmentLogsV1 or SunderSdkCapabilities.PackageDevelopmentReloadV1
        or SunderSdkCapabilities.PackageDevelopmentRevisionsV1 or SunderSdkCapabilities.PackageDevelopmentViewsV1
        or SunderSdkCapabilities.PackageLogNavigationV1 or SunderSdkCapabilities.RoleLocalWorkspaceV1
        or SunderSdkCapabilities.SettingsNavigationV1 or SunderSdkCapabilities.ShellViewV1
        or SunderSdkCapabilities.StorageV1 or SunderSdkCapabilities.ViewNavigationPreparationV1
        or SunderSdkCapabilities.WorkerExecutionObservationsV1;

    internal static void RequireMatchingAppPlans(JsonElement native, JsonElement portable)
    {
        foreach (var name in new[] { "schemaVersion", "hasApp", "projectIdentity", "configuration", "targetFramework",
                     "runtimeIdentifier", "assemblyName", "packageId", "packageVersion", "lockSha256", "views" })
            if (!JsonElement.DeepEquals(native.GetProperty(name), portable.GetProperty(name)))
                throw BrowserError($"The Browser App differs from the native App in '{name}'.");
        const string symbol = ManageSunderPackageRoleInputsTask.BrowserSymbol;
        var defines = native.GetProperty("defineConstants").EnumerateArray().Select(item => item.GetString()).ToArray();
        if (defines.Contains(symbol) || !defines.Append(symbol).Order(StringComparer.Ordinal)
                .SequenceEqual(portable.GetProperty("defineConstants").EnumerateArray().Select(item => item.GetString())))
            throw BrowserError($"The separate App compilation must add only the reserved {symbol} symbol.");
    }

    internal static Version BrowserAvaloniaVersion(string? value)
    {
        // Assembly references can carry a build commit in their informational
        // version. Only the numeric release identifies the matching packages.
        if (!SemanticVersion.TryParse(value, out var version) || version.Prerelease is not null
            || !Version.TryParse($"{version.Major}.{version.Minor}.{version.Patch}", out var release))
            throw BrowserError("Browser publication requires a stable Avalonia release.");
        return release;
    }

    private static void RequireAvaloniaInput(JsonElement plan, SunderPackageManifest package, TargetLeaf app)
    {
        if (plan.GetProperty("schemaVersion").GetInt32() != 1 || !plan.GetProperty("hasApp").GetBoolean()
            || plan.GetProperty("packageId").GetString() != package.Id
            || plan.GetProperty("packageVersion").GetString() != package.Version
            || app.Key.Role != SunderPackageFormat.AppHostRole
            || app.Key.Rid != plan.GetProperty("runtimeIdentifier").GetString()
            || app.Manifest.TargetFramework != plan.GetProperty("targetFramework").GetString()
            || app.Manifest.EntryPoint != "lib/" + plan.GetProperty("assemblyName").GetString() + ".App.dll"
            || app.Manifest.Kind != SunderPackageFormat.AvaloniaTargetKind)
            throw BrowserError("A matching generated Avalonia App role is required.");
    }

    private PortablePackageWriter.Ui PublishAvalonia(string root, SunderPackageManifest package, Leaf compiled,
        PortablePackageWriter.Ui ui)
    {
        using var worker = ReadBrowserPlan(BrowserRolePlans.Single());
        using var browser = ReadBrowserPlan(BrowserAppLeaves.Single());
        var plan = browser.RootElement;
        var app = compiled.Targets.Single();
        RequireMatchingAppPlans(worker.RootElement, plan);
        RequireAvaloniaInput(plan, package, app);
        var views = plan.GetProperty("views").Deserialize<SunderPackageRoleView[]>()!;
        ui = ui.WithAvaloniaViews(WebViews(package.Id!, views).Select(view => new SunderUiView(
            view.ViewId!, view.DisplayName!, view.Route!, view.DefaultPlacement!, view.ShowInHotbar!.Value,
            new([], [], [], []), view.Icon)));
        var web = PublishPresentation(root, package, app, plan, ui.Views.Select(view => view.ViewId),
            ui.Views.Where(view => !view.Access.RpcMethods.IsEmpty).Select(view => view.ViewId), portable: true,
            ui.Views.Where(view => view.Access.RpcMethods.IsEmpty && view.Access.HasRpc).Select(view => view.ViewId),
            desktopCallbacks: ui.Views.Any(view => view.Access.Desktop?.CallbackHandlers is not null));
        return ui with { Root = web };
    }

    private TargetLeaf PublishBrowser(ITaskItem input, string root, SunderPackageManifest package, TargetLeaf[] targets, Leaf? portable)
    {
        using var document = ReadBrowserPlan(input);
        var plan = document.RootElement;
        var app = targets.SingleOrDefault(target => target.Key.Role == SunderPackageFormat.AppHostRole)
            ?? throw BrowserError("A matching generated Avalonia App role is required.");
        RequireAvaloniaInput(plan, package, app);
        var views = plan.GetProperty("views").Deserialize<SunderPackageRoleView[]>()!;
        var manifest = BrowserManifest(package.Id!, app.Manifest, views, input.GetMetadata("RpcMethods"), input.GetMetadata("Settings"),
            input.GetMetadata("StackProviders"));
        var links = BrowserLinks(package.Id!, manifest, input.GetMetadata("ViewLinks"));
        var icons = new Dictionary<string, LeafFile>(StringComparer.Ordinal);
        foreach (var icon in manifest.Views!.Select(view => view!.Icon).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (!icon.StartsWith("assets/", StringComparison.Ordinal) || !app.Files.TryGetValue(icon, out var file))
                throw BrowserError($"View icon '{icon}' must be an App asset.");
            icons.Add(icon, file);
        }

        using var browserDocument = portable is null ? null : ReadBrowserPlan(BrowserAppLeaves.Single());
        if (browserDocument is not null) RequireMatchingAppPlans(plan, browserDocument.RootElement);
        var ids = manifest.Views!.Select(view => view!.ViewId!).ToArray();
        var web = PublishPresentation(root, package, portable?.Targets.Single() ?? app, browserDocument?.RootElement ?? plan,
            ids, manifest.RequiredHostCapabilities!.Contains(SunderPackageFormat.RpcV1Capability) ? ids : [], portable: false);
        if (links.Length > 0)
        {
            using var stream = new FileStream(Path.Combine(web, BrowserViewLink.FileName), FileMode.CreateNew, FileAccess.Write);
            stream.Write(links);
        }
        var files = SunderPrebuiltRoleInputs.Tree(web, source: false, CancellationToken)
            .ToDictionary(file => file.Path, file => new LeafFile(SunderPrebuiltRoleInputs.Child(web, file.Path), file.Sha256, file.Bytes),
                StringComparer.Ordinal);
        foreach (var (name, file) in icons) files.Add(name, file);
        return new(new(SunderPackageFormat.AppHostRole, SunderPackageFormat.BrowserRid), manifest, files);
    }

    private string PublishPresentation(string root, SunderPackageManifest package, TargetLeaf app, JsonElement plan,
        IEnumerable<string> viewIds, IEnumerable<string> rpcViews, bool portable, IEnumerable<string>? desktopRpcViews = null,
        bool desktopCallbacks = false)
    {
        var avalonia = BrowserAvaloniaVersion(app.Manifest.AvaloniaVersion);
        var satellites = CopyBrowserAssemblies(root, app, plan);
        string[] bootstrap = portable ? ["wwwroot/" + PortablePackageWriter.Ui.AvaloniaEntry] : ["wwwroot/index.html", "wwwroot/presentation.js"];
        foreach (var name in new[] { "Presentation.csproj", "BrowserPublish.targets", "Presentation.cs", "PresentationHost.cs",
                     "PresentationContent.cs", "PresentationNavigation.cs", "PresentationTasks.cs", "Presentation.axaml",
                     "SunderThemeResources.cs", "SunderThemeDefinition.cs" }.Concat(bootstrap))
        {
            using var resource = typeof(AggregateSunderPackageTask).Assembly.GetManifestResourceStream("Browser." + Path.GetFileName(name))
                ?? throw BrowserError("The installed Browser build templates are incomplete.");
            var destination = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var writer = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
            resource.CopyTo(writer);
        }
        File.WriteAllText(Path.Combine(root, "Identity.cs"), $$"""
            namespace Sunder.Presentation;
            internal static class Identity
            {
                internal const string PackageId = {{JsonSerializer.Serialize(package.Id)}};
                internal const string Version = {{JsonSerializer.Serialize(package.Version)}};
                internal const string SettingsViewId = PackageId + ".settings";
                internal static readonly string[] RpcViews = {{JsonSerializer.Serialize(rpcViews)}};
                internal static readonly string[] DesktopRpcViews = {{JsonSerializer.Serialize(desktopRpcViews ?? [])}};
                internal static readonly bool DesktopCallbacks = {{JsonSerializer.Serialize(desktopCallbacks)}};
                internal static readonly string[] ViewIds = {{JsonSerializer.Serialize(viewIds)}};
            }
            """);
        // Windows wasm-opt still uses MAX_PATH. Keep the project under its
        // original SDK/feed configuration, but shorten the native build paths.
        var intermediate = OperatingSystem.IsWindows() ? Directory.CreateTempSubdirectory("sunder-wasm-").FullName : null;
        try { PublishWebAssembly(root, avalonia, intermediate); }
        finally { TryDeleteDirectory(intermediate); }
        var web = Path.Combine(root, "published", "wwwroot");
        var files = SunderArchiveFileSystem.EnumerateFiles(web, SunderPackageFormat.MaxBrowserFiles, CancellationToken)
            .Where(item => new FileInfo(item.FullPath).Length > 0).Select(item => item.Path.ToString()).ToHashSet(StringComparer.Ordinal);
        if (bootstrap.Any(path => !files.Contains(path["wwwroot/".Length..])) || !files.Contains("_framework/dotnet.js")
            || !files.Any(file => file.StartsWith("_framework/", StringComparison.Ordinal) && file.EndsWith(".wasm", StringComparison.Ordinal)))
            throw BrowserError("Incomplete WebAssembly publish output.");
        RequirePublishedSatellites(satellites, files);
        return web;
    }

    internal static byte[] BrowserLinks(string package, SunderPackageTargetManifest target, string declarations)
    {
        try
        {
            return BrowserViewLink.Encode(package, target.Views!.Where(v => v!.ShowInHotbar == true)
                .Select(v => v!.ViewId!), declarations);
        }
        catch (InvalidDataException error) { throw BrowserError(error.Message); }
    }

    internal static SunderPackageBrowserAccessManifest BrowserAccess(string methods, string settings, string stackProviders)
    {
        static string[] Names(string value) => value.Length == 0 ? [] : value.Split(';').Order(StringComparer.Ordinal).ToArray();
        var access = new SunderPackageBrowserAccessManifest(Names(methods), Names(settings));
        return stackProviders.Length == 0 ? access : access with { StackProviders = Names(stackProviders) };
    }

    internal static SunderPackageTargetManifest BrowserManifest(string packageId, SunderPackageTargetManifest app,
        IReadOnlyList<SunderPackageRoleView> views, string rpcMethods = "", string settings = "", string stackProviders = "")
    {
        var hasSettings = views.Any(view => view.IsSettings);
        var capabilities = (app.RequiredHostCapabilities ?? []).Where(value => hasSettings && value == SunderSdkCapabilities.SettingsV1
            || value is SunderPackageFormat.RpcV1Capability
            or SunderPackageFormat.RpcCallOwnershipV1Capability or SunderPackageFormat.RpcConsumerRequirementsV1Capability
            or SunderPackageFormat.RpcExtendedDeadlineV1Capability);
        var target = new SunderPackageTargetManifest
        {
            Role = SunderPackageFormat.AppHostRole, Rid = SunderPackageFormat.BrowserRid, Kind = SunderPackageFormat.BrowserTargetKind,
            EntryPoint = SunderPackageFormat.BrowserEntryPoint, SdkVersion = app.SdkVersion,
            BrowserAccess = BrowserAccess(rpcMethods, settings, stackProviders),
            RequiredHostCapabilities = capabilities.Concat([SunderPackageFormat.BrowserBridgeV1Capability, "core.v1", "views.v1"])
                .Order(StringComparer.Ordinal).ToArray(),
            Views = WebViews(packageId, views),
        };
        var errors = new List<string>();
        errors.AddRange(SunderPackageManifestValidator.ValidateTargetMetadata(target));
        PackageWebViewValidator.ValidateDeclarations(new()
        {
            Id = packageId, ManifestVersion = SunderPackageFormat.BrowserManifestVersion, Targets = [target],
        }, errors, "Browser");
        if (errors.Count != 0) throw BrowserError(string.Join(" | ", errors));
        return target;
    }

    private static SunderPackageWebViewManifest[] WebViews(string packageId, IReadOnlyList<SunderPackageRoleView> views)
        => views.Select(view =>
            {
                var id = view.IsSettings ? packageId + ".settings" : view.ViewId;
                var placement = view.IsSettings ? PackageViewPlacement.Middle : (PackageViewPlacement)view.DefaultPlacement;
                return new SunderPackageWebViewManifest
                {
                    ViewId = id, DisplayName = view.IsSettings ? "Settings" : view.DisplayName,
                    Route = "/" + id, Icon = view.IconPath is { } icon && icon.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
                        ? "assets/" + icon["assets/".Length..] : view.IconPath,
                    ShowInHotbar = !view.IsSettings,
                    DefaultPlacement = JsonNamingPolicy.CamelCase.ConvertName(placement.ToString()),
                };
            }).OrderBy(view => view.ViewId, StringComparer.Ordinal).ToArray();

    private IReadOnlyCollection<string> CopyBrowserAssemblies(string root, TargetLeaf app, JsonElement plan)
    {
        // Use the App's compiled XAML, resources and generated composition. Never
        // copy a whole output directory or resolve references from the Worker.
        var references = plan.GetProperty("appRuntimeReferences").EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assemblies = new Dictionary<string, (Version Version, string Key)>(StringComparer.Ordinal);
        var satellites = new Dictionary<string, LeafFile>(StringComparer.Ordinal);
        foreach (var (name, file) in app.Files)
        {
            if (!name.StartsWith("lib/", StringComparison.Ordinal)) continue;
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw BrowserError($"Unsupported App dependency '{name}'. Browser inputs must be portable managed assemblies.");
            if (name[4..].Contains('/'))
            {
                satellites.Add(name[4..], file);
                continue;
            }
            var identity = Path.GetFileNameWithoutExtension(name);
            if (name != app.Manifest.EntryPoint && (!references.TryGetValue(identity, out var reference)
                || reference.GetProperty("sha256").GetString() != file.Sha256))
                throw BrowserError($"App assembly '{name}' does not match the role plan.");
            assemblies.Add(identity, Add(identity, file));
        }
        if (satellites.Count != 0)
        {
            var inputs = BrowserRuntimeInputs(plan);
            foreach (var (relative, file) in satellites)
            {
                var (parent, culture) = RequireSatelliteInput(relative, file.Sha256, references, inputs);
                if (!assemblies.TryGetValue(parent, out var expected) || Add(parent + ".resources", file, culture) != expected)
                    throw BrowserError($"Resource '{relative}' requires its matching App dependency.");
            }
        }
        // The native shell supplies its shared bridge. The frame needs its own
        // copy of precisely the managed contract used to compile the App role.
        const string bridge = "Sunder.App.Bridge";
        if (!references.TryGetValue(bridge, out var binding)) throw BrowserError("Missing App bridge reference.");
        var path = binding.GetProperty("path").GetString()!;
        GeneratedOutputPathSafety.EnsureRegularFile(path, "App bridge reference");
        Add(bridge, new(path, binding.GetProperty("sha256").GetString()!, new FileInfo(path).Length));
        return satellites.Keys;

        (Version Version, string Key) Add(string name, LeafFile file, string? culture = null)
        {
            var relative = "inputs/" + (culture is null ? "" : culture + "/") + name + ".dll";
            Copy(file, relative, root, paths);
            using var stream = File.OpenRead(Path.Combine(root, relative));
            return RequireBrowserAssembly(stream, name, name == Path.GetFileNameWithoutExtension(app.Manifest.EntryPoint), culture);
        }
    }

    internal static void RequirePublishedSatellites(IReadOnlyCollection<string> satellites, IEnumerable<string> files)
    {
        if (satellites.Count == 0) return;
        // The SDK can insert a fingerprint before .wasm. Require exactly one
        // output for each culture and assembly, even when names share a prefix.
        var assets = files.Where(path => path.EndsWith(".wasm", StringComparison.Ordinal)).ToArray();
        foreach (var satellite in satellites)
        {
            var prefix = "_framework/" + satellite[..^"dll".Length];
            if (assets.Count(path => path.StartsWith(prefix, StringComparison.Ordinal)
                && (path == prefix + "wasm" || path.Length > prefix.Length + ".wasm".Length
                    && path[prefix.Length..^".wasm".Length].All(char.IsAsciiLetterOrDigit))) != 1)
                throw BrowserError($"WebAssembly publish requires one App resource for '{satellite}'.");
        }
    }

    // Satellite resources do not appear in the parent's AssemblyRefs. Bind them
    // to the selected App runtime assets and the exact hashes captured at restore.
    internal static Dictionary<string, string> BrowserRuntimeInputs(JsonElement plan)
    {
        if (!plan.TryGetProperty("appDependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            throw BrowserError("Satellite resources require an App dependency plan.");
        var runtime = dependencies.GetProperty("runtimePaths").EnumerateArray()
            .Select(item => item.GetString()).ToHashSet(StringComparer.Ordinal);
        return dependencies.GetProperty("inputs").EnumerateArray()
            .Where(item => runtime.Contains(item.GetProperty("path").GetString()))
            .ToDictionary(item => item.GetProperty("path").GetString()!, item => item.GetProperty("sha256").GetString()!, StringComparer.Ordinal);
    }

    internal static (string Parent, string Culture) RequireSatelliteInput(string relative, string sha256,
        IReadOnlyDictionary<string, JsonElement> references, IReadOnlyDictionary<string, string> inputs)
    {
        const string suffix = ".resources.dll";
        if (relative.Split('/') is not [var culture, var file] || !file.EndsWith(suffix, StringComparison.Ordinal)
            || culture.Length == 0 || culture.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw BrowserError($"Unsupported App dependency 'lib/{relative}'.");
        var parent = file[..^suffix.Length];
        try
        {
            if (CultureInfo.GetCultureInfo(culture).Name == culture && references.TryGetValue(parent, out var reference)
                && reference.GetProperty("path").GetString() is { } path && Path.GetFileName(path) == parent + ".dll"
                && inputs.TryGetValue(path, out var digest) && digest == reference.GetProperty("sha256").GetString()
                && inputs.TryGetValue(Path.Combine(Path.GetDirectoryName(path)!, culture, file), out var selected) && selected == sha256)
                return (parent, culture);
        }
        catch (CultureNotFoundException) { /* Fail closed below. */ }
        throw BrowserError($"Resource '{relative}' does not match the App dependency plan.");
    }

    internal static (Version Version, string Key) RequireBrowserAssembly(Stream stream, string name, bool entryPoint, string? culture = null)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata || pe.PEHeaders.CoffHeader.Machine != Machine.I386
            || pe.PEHeaders.CorHeader is not { } header || !header.Flags.HasFlag(CorFlags.ILOnly)
            || header.Flags.HasFlag(CorFlags.Requires32Bit) || header.ManagedNativeHeaderDirectory.Size != 0)
            throw BrowserError($"'{name}' is not a portable App dependency.");
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != name
            || name is "Sunder.Sdk.Worker" or "Sunder.Presentation"
            || metadata.AssemblyReferences.Any(reference => metadata.GetString(metadata.GetAssemblyReference(reference).Name) == "Sunder.Sdk.Worker")
            || metadata.MethodDefinitions.Any(method => !metadata.GetMethodDefinition(method).GetImport().Module.IsNil))
            throw BrowserError($"'{name}' requires unsupported native or Worker behavior.");
        if (entryPoint && pe.ReadDebugDirectory().Any(entry => entry.Type is DebugDirectoryEntryType.CodeView or DebugDirectoryEntryType.EmbeddedPortablePdb))
            throw BrowserError("The generated Browser App must be built without debug symbols.");
        var assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Culture) != (culture ?? string.Empty)
            || culture is not null && (metadata.MethodDefinitions.Count != 0 || metadata.TypeDefinitions.Count != 1
                || metadata.AssemblyFiles.Count != 0 || metadata.ExportedTypes.Count != 0 || metadata.ManifestResources.Count == 0
                || metadata.ManifestResources.Any(handle => !metadata.GetManifestResource(handle).Implementation.IsNil)))
            throw BrowserError($"'{name}' has an unexpected culture or is not a resource-only satellite.");
        return (assembly.Version, Convert.ToHexStringLower(metadata.GetBlobBytes(assembly.PublicKey)));
    }

    private void PublishWebAssembly(string root, Version avalonia, string? intermediate)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var start = new ProcessStartInfo(string.IsNullOrEmpty(host) ? "dotnet" : host)
        {
            WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                "publish", "Presentation.csproj", "-c", "Release", "-o", "published", "--nologo",
                "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false", "-p:ImportDirectoryPackagesProps=false",
                "-p:PresentationAvaloniaVersion=" + avalonia, "-warnaserror",
            },
        };
        if (intermediate is not null) start.ArgumentList.Add("-p:BaseIntermediateOutputPath=" + intermediate + "/");
        Log.LogMessage(MessageImportance.High, "Publishing isolated Browser presentation.");
        CancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw BrowserError("Could not start the .NET SDK.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Log.LogMessage(MessageImportance.Normal, e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log.LogMessage(MessageImportance.High, e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit();
            CancellationToken.ThrowIfCancellationRequested();
            throw BrowserError("The WebAssembly publish timed out.");
        }
        if (process.ExitCode != 0)
            throw BrowserError($"WebAssembly publish failed (exit {process.ExitCode}). Check the wasm-tools workload and App dependencies.");
    }

    private static InvalidDataException BrowserError(string message) => new("package-authoring.browser-invalid: " + message);
}
