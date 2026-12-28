using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.Build.Framework;
using Sunder.Package.Build.Authoring;
using Sunder.Package.Format;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Compatibility;

namespace Sunder.Package.Build.Tasks;

public sealed partial class AggregateSunderPackageTask
{
    private TargetLeaf PublishBrowser(ITaskItem input, string root, SunderPackageManifest package, TargetLeaf[] targets)
    {
        var path = input.GetMetadata("SnapshotPath");
        var bytes = SunderRpcDescriptorFileReader.ReadStableBytes(path, 32 * 1024 * 1024, "Browser role plan");
        if (SunderPrebuiltRoleInputs.Hash(bytes) != input.GetMetadata("Sha256"))
            throw BrowserError("The role plan changed after compilation.");
        using var document = JsonDocument.Parse(bytes);
        var plan = document.RootElement;
        if (plan.GetProperty("schemaVersion").GetInt32() != 1 || !plan.GetProperty("hasApp").GetBoolean()
            || plan.GetProperty("packageId").GetString() != package.Id
            || plan.GetProperty("packageVersion").GetString() != package.Version
            || targets.SingleOrDefault(target => target.Key.Role == SunderPackageFormat.AppHostRole) is not { } app
            || app.Key.Rid != plan.GetProperty("runtimeIdentifier").GetString()
            || app.Manifest.TargetFramework != plan.GetProperty("targetFramework").GetString()
            || app.Manifest.EntryPoint != "lib/" + plan.GetProperty("assemblyName").GetString() + ".App.dll"
            || app.Manifest.Kind != SunderPackageFormat.AvaloniaTargetKind
            || !Version.TryParse(app.Manifest.AvaloniaVersion, out var avalonia))
            throw BrowserError("A matching generated Avalonia App role is required.");

        var views = plan.GetProperty("views").Deserialize<SunderPackageRoleView[]>()!;
        var manifest = BrowserManifest(package.Id!, app.Manifest, views);
        var icons = new Dictionary<string, LeafFile>(StringComparer.Ordinal);
        foreach (var icon in manifest.Views!.Select(view => view!.Icon).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (!icon.StartsWith("assets/", StringComparison.Ordinal) || !app.Files.TryGetValue(icon, out var file))
                throw BrowserError($"View icon '{icon}' must be an App asset.");
            icons.Add(icon, file);
        }

        CopyBrowserAssemblies(root, app, plan);
        foreach (var name in new[] { "Presentation.csproj", "BrowserPublish.targets", "Presentation.cs", "PresentationHost.cs",
                     "PresentationContent.cs", "PresentationTasks.cs", "Presentation.axaml",
                     "SunderThemeResources.cs", "SunderThemeDefinition.cs", "wwwroot/index.html", "wwwroot/presentation.js" })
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
                internal static readonly bool UsesRpc = {{JsonSerializer.Serialize(manifest.RequiredHostCapabilities!.Contains(SunderPackageFormat.RpcV1Capability))}};
                internal static readonly string[] ViewIds = {{JsonSerializer.Serialize(manifest.Views!.Select(view => view!.ViewId))}};
            }
            """);
        PublishWebAssembly(root, avalonia);
        var web = Path.Combine(root, "published", "wwwroot");
        var files = SunderPrebuiltRoleInputs.Tree(web, source: false, CancellationToken)
            .ToDictionary(file => file.Path, file => new LeafFile(SunderPrebuiltRoleInputs.Child(web, file.Path), file.Sha256, file.Bytes),
                StringComparer.Ordinal);
        if (!files.ContainsKey("index.html") || !files.ContainsKey("presentation.js") || !files.ContainsKey("_framework/dotnet.js")
            || !files.Keys.Any(file => file.StartsWith("_framework/", StringComparison.Ordinal) && file.EndsWith(".wasm", StringComparison.Ordinal)))
            throw BrowserError("Incomplete WebAssembly publish output.");
        foreach (var (name, file) in icons) files.Add(name, file);
        return new(new(SunderPackageFormat.AppHostRole, SunderPackageFormat.BrowserRid), manifest, files);
    }

    internal static SunderPackageTargetManifest BrowserManifest(string packageId, SunderPackageTargetManifest app,
        IReadOnlyList<SunderPackageRoleView> views)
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
            RequiredHostCapabilities = capabilities.Concat([SunderPackageFormat.BrowserBridgeV1Capability, "core.v1", "views.v1"])
                .Order(StringComparer.Ordinal).ToArray(),
            Views = views.Select(view =>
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
            }).OrderBy(view => view.ViewId, StringComparer.Ordinal).ToArray(),
        };
        var errors = new List<string>();
        PackageWebViewValidator.ValidateDeclarations(new()
        {
            Id = packageId, ManifestVersion = SunderPackageFormat.BrowserManifestVersion, Targets = [target],
        }, errors, "Browser");
        if (errors.Count != 0) throw BrowserError(string.Join(" | ", errors));
        return target;
    }

    private void CopyBrowserAssemblies(string root, TargetLeaf app, JsonElement plan)
    {
        // Use the App's compiled XAML, resources and generated composition. Never
        // copy a whole output directory or resolve references from the Worker.
        var references = plan.GetProperty("appRuntimeReferences").EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, file) in app.Files)
        {
            if (!name.StartsWith("lib/", StringComparison.Ordinal)) continue;
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name[4..].Contains('/'))
                throw BrowserError($"Unsupported App dependency '{name}'. Browser inputs must be portable managed assemblies.");
            var identity = Path.GetFileNameWithoutExtension(name);
            if (name != app.Manifest.EntryPoint && (!references.TryGetValue(identity, out var reference)
                || reference.GetProperty("sha256").GetString() != file.Sha256))
                throw BrowserError($"App assembly '{name}' does not match the role plan.");
            Add(identity, file);
        }
        // The native shell supplies its shared bridge. The frame needs its own
        // copy of precisely the managed contract used to compile the App role.
        const string bridge = "Sunder.App.Bridge";
        if (!references.TryGetValue(bridge, out var binding)) throw BrowserError("Missing App bridge reference.");
        var path = binding.GetProperty("path").GetString()!;
        GeneratedOutputPathSafety.EnsureRegularFile(path, "App bridge reference");
        Add(bridge, new(path, binding.GetProperty("sha256").GetString()!, new FileInfo(path).Length));

        void Add(string name, LeafFile file)
        {
            var relative = "inputs/" + name + ".dll";
            Copy(file, relative, root, paths);
            using var stream = File.OpenRead(Path.Combine(root, relative));
            RequireBrowserAssembly(stream, name, name == Path.GetFileNameWithoutExtension(app.Manifest.EntryPoint));
        }
    }

    internal static void RequireBrowserAssembly(Stream stream, string name, bool entryPoint)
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
    }

    private void PublishWebAssembly(string root, Version avalonia)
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
