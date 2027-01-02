using System.IO.Compression;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Xunit;
using static Sunder.Package.Build.Tests.PackageManifestFixture;
using static Sunder.Package.Build.Tests.PackageOutputFixture;
using TaskItem = Microsoft.Build.Utilities.TaskItem;

namespace Sunder.Package.Build.Tests;

public sealed partial class PackageArchiveTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PortableBuildAndPackProduceTheSameReleaseWithoutNativeApp(bool ui, bool worker)
    {
        var (build, pack) = PortableTasks(ui, worker);
        Assert.True(build.Execute(), Errors(build));
        var dev = await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath);
        Assert.Equal(dev.ContentIdentity, build.PortableContentIdentity);
        pack.PortableContentIdentity = build.PortableContentIdentity;
        Assert.True(pack.Execute(), Errors(pack));
        var original = await File.ReadAllBytesAsync(pack.PackageOutputPath);
        using var stream = new MemoryStream(original);
        var release = await SunderPortableArchive.InspectAsync(stream);
        Assert.Equal(dev.ContentIdentity, release.ContentIdentity);
        Assert.Equal(3, release.Package.ManifestVersion);
        Assert.Equal(worker ? ["linux-x64", "win-x64"] : Array.Empty<string>(), release.WorkerRids);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.DoesNotContain(zip.Entries, entry => entry.FullName.StartsWith("payload/app/", StringComparison.Ordinal));
        Assert.DoesNotContain(zip.Entries, entry => entry.FullName.StartsWith("payload/shared/", StringComparison.Ordinal)
            && !entry.FullName.StartsWith("payload/shared/contracts/", StringComparison.Ordinal));
        if (ui)
        {
            Assert.Equal("panel.mjs", release.Inventory!.Entry);
            Assert.Equal(3, release.Inventory.Files.Count);
            Assert.Equal(2, zip.Entries.Count(entry => entry.FullName.StartsWith(SunderUiInventory.ObjectRoot, StringComparison.Ordinal)));
            Assert.Equal<string>(["a", "z"], Assert.Single(release.Ui!.Links).Parameters);
            Assert.Equal<string>(["font", "theme"], release.Ui.Views[1].Access.Settings);
            Assert.Empty(release.Ui.Views[1].Access.RpcMethods);
            if (worker)
            {
                Assert.Contains("rpc.extended-deadline.v1", release.Ui.RequiredHostCapabilities);
                Assert.Contains("rpc.call-ownership.v1", release.Ui.RequiredHostCapabilities);
                var use = Assert.Single(release.Package.UsesContracts!, item => item!.Role == "ui")!;
                Assert.True(use.Required);
                Assert.Equal(["discover", "invoke"], use.Actions!);
                Assert.Equal("example.rpc.v1.minimal:example:ping", Assert.Single(release.Ui.Views[0].Access.RpcMethods));
            }
        }
        else Assert.Null(release.Ui);
        Assert.False((await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(build.OutputPath)).Success);
        Array.Reverse(build.TargetLeaves);
        Assert.True(build.Execute(), Errors(build));
        Assert.True(pack.Execute(), Errors(pack));
        Assert.Equal(original, await File.ReadAllBytesAsync(pack.PackageOutputPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PortableBuildBindsDesktopOnlyMethodsAndSettingsToTheRelease(bool worker)
    {
        var (build, pack) = PortableTasks(ui: true, worker: worker);
        const string method = "example.rpc.v1.minimal:example:ping";
        build.UiViews[0].RemoveMetadata("RpcMethods");
        var editor = build.UiViews[1];
        editor.RemoveMetadata("Settings");
        editor.SetMetadata("DesktopSettings", "endpoint");
        if (worker)
        {
            editor.SetMetadata("DesktopRpcMethods", method);
            editor.SetMetadata("DesktopCallbackHandlers", "signin;auth");
        }
        Assert.True(build.Execute(), Errors(build));
        pack.PortableContentIdentity = build.PortableContentIdentity;
        Assert.True(pack.Execute(), Errors(pack));
        var release = await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath);
        var access = release.Ui!.Views[1].Access;
        Assert.Null(release.Ui.Views[0].Access.Desktop);
        Assert.Empty(access.ForConnection(desktop: false).Settings);
        Assert.Empty(access.ForConnection(desktop: false).RpcMethods);
        Assert.Equal("endpoint", Assert.Single(access.ForConnection(desktop: true).Settings));
        Assert.Contains("settings.v1", release.Ui.RequiredHostCapabilities);
        if (worker)
        {
            Assert.Contains("rpc.v1", release.Ui.RequiredHostCapabilities);
            Assert.Contains("callbacks.v1", release.Ui.RequiredHostCapabilities);
            Assert.Equal<string>(["auth", "signin"], access.Desktop!.CallbackHandlers!.Value);
            Assert.Null(access.ForConnection(desktop: false).Desktop);
            Assert.Equal(method, Assert.Single(access.ForConnection(desktop: true).RpcMethods));
            Assert.True(Assert.Single(release.Package.UsesContracts!, item => item!.Role == "ui")!.Required);
        }
        if (worker) editor.SetMetadata("DesktopCallbackHandlers", "other");
        else
        {
            editor.RemoveMetadata("DesktopSettings");
            editor.SetMetadata("Settings", "endpoint");
        }
        Assert.False(pack.Execute());
        Assert.Contains("differs from the project", Errors(pack), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*", "access list")]
    [InlineData("example.rpc.v1.minimal:example:missing", "Unknown UI service method")]
    [InlineData("example.rpc.v1.other:example:ping", "owned contract")]
    [InlineData(null, "Worker targets only")]
    public void PortableBuildRejectsInvalidInputAndDoesNotReplaceGoodDevelopmentFiles(string? method, string reason)
    {
        var (build, _) = PortableTasks(ui: true, worker: true);
        Assert.True(build.Execute(), Errors(build));
        var before = File.ReadAllBytes(Path.Combine(build.OutputPath, SunderPackageFormat.ContentIndexPath));
        if (method is not null) build.UiViews[0].SetMetadata("RpcMethods", method);
        else build.TargetLeaves = [TargetLeafItem(CreateCanonicalLeaf(build.ProjectDirectory, "app", "linux-x64", "native"))];
        Assert.False(build.Execute());
        Assert.Contains(reason, Errors(build), StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(build.OutputPath, SunderPackageFormat.ContentIndexPath)));
    }

    [Theory]
    [InlineData("public", false, true)]
    [InlineData("public", false, false)]
    [InlineData("public", true, true)]
    [InlineData("package", false, true)]
    public async Task PortableExtensionsRequireAnExplicitOwnedPublicContractWithoutALocalProvider(
        string exposure, bool provider, bool extension)
    {
        var (build, pack) = PortableTasks(ui: true, worker: true, provider, exposure);
        const string method = "example.rpc.v1.minimal:example:ping";
        if (extension)
        {
            build.UiViews[0].RemoveMetadata("RpcMethods");
            build.UiViews[0].SetMetadata("ExtensionMethods", method);
        }
        if (provider || !extension || exposure != "public")
        {
            Assert.False(build.Execute());
            Assert.Contains("owned Worker provider or explicit public extension", Errors(build), StringComparison.Ordinal);
            return;
        }
        Assert.True(build.Execute(), Errors(build));
        pack.PortableContentIdentity = build.PortableContentIdentity;
        Assert.True(pack.Execute(), Errors(pack));
        await using var stream = File.OpenRead(pack.PackageOutputPath);
        var release = await SunderPortableArchive.InspectAsync(stream);
        var use = Assert.Single(release.Package.UsesContracts!, item => item!.Role == "ui")!;
        Assert.False(use.Required);
        Assert.Equal(["discover", "invoke"], use.Actions!);
        Assert.Equal(method, Assert.Single(release.Ui!.Views[0].Access.RpcMethods));
        Assert.Empty(release.Ui.Views[1].Access.RpcMethods);
        build.UiViews[1].SetMetadata("RpcMethods", method);
        Assert.False(build.Execute());
        Assert.Contains("both a Worker method and an optional extension", Errors(build), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("declare")]
    [InlineData("edit")]
    [InlineData("add")]
    [InlineData("cancel")]
    [InlineData("source")]
    [InlineData("aggregate")]
    [InlineData("project")]
    public void PortablePackRejectsStaleInputsAndCancellationBeforeReplacingTheArchive(string change)
    {
        var (build, pack) = PortableTasks(ui: true, worker: change == "source");
        pack.ProjectFile = Path.Combine(build.ProjectDirectory, "portable.csproj");
        File.WriteAllText(pack.ProjectFile, "<Project />");
        Assert.True(build.Execute(), Errors(build));
        pack.PortableContentIdentity = build.PortableContentIdentity;
        Assert.True(pack.Execute(), Errors(pack));
        var before = File.ReadAllBytes(pack.PackageOutputPath);
        if (change == "declare") pack.UiViews[1].SetMetadata("Settings", "theme");
        if (change == "source") pack.ContractBundles = [];
        if (change == "aggregate")
        {
            build.PackageName = pack.PackageName = "Other build";
            Assert.True(build.Execute(), Errors(build));
            Assert.NotEqual(pack.PortableContentIdentity, build.PortableContentIdentity);
        }
        pack.BeforeArchivePublication = () =>
        {
            if (change == "edit") File.WriteAllText(Path.Combine(pack.UiRoot, "panel.mjs"), "different");
            if (change == "add") File.WriteAllText(Path.Combine(pack.UiRoot, "another.mjs"), "added");
            if (change == "cancel") pack.Cancel();
            if (change == "project") File.WriteAllText(pack.ProjectFile, "<Project><PropertyGroup /></Project>");
        };
        Assert.False(pack.Execute());
        Assert.Contains(change switch
        {
            "declare" => "manifest differs",
            "source" => "Artifact-only RPC packing is disabled",
            "project" => "changed after it was read",
            "aggregate" => "differs from the verified aggregate",
            "cancel" => "canceled",
            _ => "input files or entry changed",
        }, Errors(pack), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(pack.PackageOutputPath));
        Assert.Empty(Directory.GetFileSystemEntries(build.TargetDirectory, "*.stage-*"));
    }

    [Theory]
    [InlineData("sources", "different source trees")]
    [InlineData("ui", "different portable UI")]
    [InlineData("leaf", "Worker leaf changed")]
    public async Task PortableWorkerSelectionRequiresTheExactQualifiedMetadataAndUiForEachRid(string change, string reason)
    {
        var (build, _) = PortableTasks(ui: true, worker: true);
        Assert.True(build.Execute(), Errors(build));
        var original = await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath);
        build.GeneratePackageRoles = true;
        var binding = PortablePackageWriter.Binding(original.Ui);
        foreach (var item in build.TargetLeaves)
        {
            var leaf = await SunderPackageArchiveInspector.InspectDevelopmentAsync(item.ItemSpec);
            Assert.True(leaf.Success);
            item.SetMetadata("WorkerContentIdentity", leaf.SourceContentIdentity);
            item.SetMetadata("WorkerSourcesSha256", new string('a', 64));
            item.SetMetadata("PortableBinding", binding);
        }
        Assert.True(build.Execute(), Errors(build));
        var last = build.TargetLeaves[^1];
        if (change == "sources") last.SetMetadata("WorkerSourcesSha256", new string('b', 64));
        else if (change == "ui") last.SetMetadata("PortableBinding", "headless");
        else
        {
            var path = Path.Combine(last.ItemSpec, SunderPackageFormat.ManifestPath);
            await File.AppendAllTextAsync(path, "\n");
            PackageContentIndexer.Write(last.ItemSpec);
            Assert.True((await SunderPackageArchiveInspector.ValidateExtractedPackageAsync(last.ItemSpec)).Success);
        }
        Assert.False(build.Execute());
        Assert.Contains(reason, Errors(build), StringComparison.Ordinal);
        Assert.Equal(original.ContentIdentity, (await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath)).ContentIdentity);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("grant")]
    [InlineData("object")]
    public async Task PortableAvaloniaCompositionRequiresOneProducerAndPreservesItsExactObjectsAndViewPolicy(string change)
    {
        var (build, _) = PortableTasks(ui: true, worker: true);
        var other = build.TargetLeaves[1];
        build.TargetLeaves = [build.TargetLeaves[0]];
        const string entry = PortablePackageWriter.Ui.AvaloniaEntry;
        File.Move(Path.Combine(build.UiRoot, build.UiEntry), Path.Combine(build.UiRoot, entry));
        build.UiEntry = entry;
        Assert.True(build.Execute(), Errors(build));
        var release = await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath);
        var producer = TargetLeafItem(build.OutputPath);
        producer.SetMetadata("WorkerContentIdentity", release.ContentIdentity);
        producer.SetMetadata("AvaloniaProducer", "true");
        other.SetMetadata("WorkerContentIdentity",
            (await SunderPackageArchiveInspector.InspectDevelopmentAsync(other.ItemSpec)).SourceContentIdentity);
        build.TargetDirectory = build.OutputDiscoveryRoot = Path.Combine(build.ProjectDirectory, "composed");
        build.OutputPath = Path.Combine(build.TargetDirectory, "sunder-dev");
        build.TargetLeaves = [producer, other];
        build.GeneratePackageRoles = true;
        build.UiEntry = build.UiRoot = "";
        foreach (var view in build.UiViews)
            foreach (var key in new[] { "DisplayName", "Route", "DefaultPlacement", "ShowInHotbar" })
                view.RemoveMetadata(key);
        var ui = PortablePackageWriter.Ui.FromProject(build.ProjectDirectory, "", "", build.UiViews, build.UiLinks, build.UiCapabilities)!;
        foreach (var leaf in build.TargetLeaves)
        {
            leaf.SetMetadata("WorkerSourcesSha256", new string('a', 64));
            leaf.SetMetadata("PortableBinding", ui.AvaloniaPolicy());
        }
        Assert.True(build.Execute(), Errors(build));
        var combined = await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath);
        Assert.Equal(["linux-x64", "win-x64"], combined.WorkerRids);
        Assert.Equal(PortablePackageWriter.Binding(release.Ui), PortablePackageWriter.Binding(combined.Ui));
        Assert.Equal(release.Inventory!.ToCanonicalUtf8(), combined.Inventory!.ToCanonicalUtf8());
        foreach (var file in Directory.GetFiles(Path.Combine(producer.ItemSpec, SunderUiInventory.ObjectRoot)))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(build.OutputPath, SunderUiInventory.ObjectRoot, Path.GetFileName(file))));

        if (change == "missing") producer.RemoveMetadata("AvaloniaProducer");
        if (change == "duplicate") other.SetMetadata("AvaloniaProducer", "true");
        if (change == "grant") build.UiViews[1].SetMetadata("Settings", "theme");
        if (change == "object")
            File.AppendAllText(Directory.GetFiles(Path.Combine(producer.ItemSpec, SunderUiInventory.ObjectRoot))[0], "altered");
        Assert.False(build.Execute());
        Assert.NotEmpty(Errors(build));
        if (change != "object")
            Assert.Contains(change == "grant" ? "differs from the declared view access" : "exactly one qualified producer",
                Errors(build), StringComparison.Ordinal);
        Assert.Equal(combined.ContentIdentity, (await SunderPortableArchive.InspectDirectoryAsync(build.OutputPath)).ContentIdentity);
    }

    [Fact]
    public void PortableBuildAndPackProtectAuthoredInputsBeforeRecoveringOrphanedOutputs()
    {
        var (build, pack) = PortableTasks(ui: true, worker: false);
        Assert.True(build.Execute(), Errors(build));
        var stage = build.OutputPath + ".stage-source";
        Directory.Move(build.UiRoot, stage);
        build.UiRoot = stage;
        Assert.False(build.Execute());
        Assert.Contains("separate from generated package outputs", Errors(build), StringComparison.Ordinal);
        Directory.Move(stage, pack.UiRoot);
        var backup = pack.PackageOutputPath + ".backup-source";
        pack.AssetsDirectory = Directory.CreateDirectory(backup).FullName;
        var file = Path.Combine(backup, "input");
        File.WriteAllText(file, "preserve");
        Assert.False(pack.Execute());
        Assert.Contains("separate from generated package outputs", Errors(pack), StringComparison.Ordinal);
        Assert.Equal("preserve", File.ReadAllText(file));
        Assert.False(File.Exists(pack.PackageOutputPath));
        Assert.Throws<InvalidDataException>(() => PortablePackageWriter.RequireSeparateWorkers(
            pack.PackageOutputPath, pack.PackageOutputPath, []));
        Assert.Throws<InvalidDataException>(() => PortablePackageWriter.RequireSeparateWorkers(
            pack.PackageOutputPath, "selection.json", [Path.Combine(backup, "worker", "sunder-dev")]));
        Assert.Throws<InvalidDataException>(() => PortablePackageWriter.RequireSeparateInputs(
            build.ProjectDirectory, stage.ToUpperInvariant(), "Assets", build.TargetDirectory));
    }

    [Fact]
    public async Task PortableUiOnlyCopiesOnlyReferencedIconsAndChecksThemAgainBeforePublication()
    {
        var (build, pack) = PortableTasks(ui: true, worker: false);
        var assets = Directory.CreateDirectory(Path.Combine(build.ProjectDirectory, "Assets")).FullName;
        var icon = Path.Combine(assets, "home.png");
        File.WriteAllBytes(icon, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        File.WriteAllText(Path.Combine(assets, "unrelated.txt"), "unrelated");
        build.PackageIcon = pack.PackageIcon = "assets/home.png";
        build.UiViews[0].SetMetadata("Icon", build.PackageIcon);
        Assert.True(build.Execute(), Errors(build));
        pack.PortableContentIdentity = build.PortableContentIdentity;
        Assert.True(pack.Execute(), Errors(pack));
        var bytes = File.ReadAllBytes(pack.PackageOutputPath);
        using var stream = new MemoryStream(bytes);
        var result = await SunderPortableArchive.InspectAsync(stream);
        Assert.Equal(build.PackageIcon, result.Package.Icon);
        Assert.Equal(build.PackageIcon, result.Ui!.Views[0].Icon);
        Assert.Equal("payload/shared/assets/home.png", Assert.Single(result.Index.Files!,
            entry => entry.Path!.StartsWith("payload/shared/assets/", StringComparison.Ordinal)).Path);
        pack.BeforeArchivePublication = () => File.WriteAllText(icon, "changed");
        Assert.False(pack.Execute());
        Assert.Contains("changed after it was read", Errors(pack), StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(pack.PackageOutputPath));
    }

    private static string Errors(Microsoft.Build.Framework.ITask task)
        => string.Join(Environment.NewLine, ((TestBuildEngine)task.BuildEngine).Errors);

    private static (AggregateSunderPackageTask Build, PackSunderPackageTask Pack) PortableTasks(
        bool ui, bool worker, bool provider = true, string exposure = "public")
    {
        var root = CreateTempDirectory();
        var output = Path.Combine(root, "bin");
        var dev = Path.Combine(output, "sunder-dev");
        const string id = "test.package.build.fixture";
        var build = new AggregateSunderPackageTask
        {
            BuildEngine = new TestBuildEngine(), ProjectDirectory = root, OutputPath = dev,
            TargetDirectory = output, OutputDiscoveryRoot = output, ExpectedPackageVersion = "1.2.3",
            Portable = true, UiOnly = !worker, PackageId = id, PackageName = "Test",
        };
        var pack = new PackSunderPackageTask
        {
            BuildEngine = new TestBuildEngine(), ProjectDirectory = root, DevPackagePath = dev,
            DevPackageDiscoveryRoot = output, PackageOutputPath = Path.Combine(output, "test.sunderpkg"),
            Portable = true, UiOnly = !worker, PackageId = id, PackageName = "Test", PackageVersion = "1.2.3",
        };
        if (worker)
        {
            string Leaf(string rid) => CreateRpcLeaf(root, "runtime", rid, exposure: exposure, includeProvider: provider);
            var first = Leaf("linux-x64");
            build.TargetLeaves = [TargetLeafItem(first), TargetLeafItem(Leaf("win-x64"))];
            pack.ContractBundles = [ContractBundle(Path.Combine(Path.GetDirectoryName(first)!, "minimal.rpc.json"), exposure)];
            pack.UsesContracts = [ContractUse("runtime")];
            if (provider) pack.RpcProviders = [RpcProvider("runtime")];
        }
        if (ui)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "bundle")).FullName;
            File.WriteAllText(Path.Combine(directory, "panel.mjs"), "export function mount() {}");
            File.WriteAllText(Path.Combine(directory, "a.css"), "body{}");
            File.WriteAllText(Path.Combine(directory, "b.css"), "body{}");
            build.UiRoot = pack.UiRoot = directory;
            build.UiEntry = pack.UiEntry = "panel.mjs";
            var panel = View("panel", true);
            if (worker)
            {
                panel.SetMetadata("RpcMethods", "example.rpc.v1.minimal:example:ping");
                build.UiCapabilities = pack.UiCapabilities = [new TaskItem("rpc.extended-deadline.v1"), new TaskItem("rpc.call-ownership.v1")];
            }
            var settings = View("settings", false);
            settings.SetMetadata("Settings", "theme; font");
            build.UiViews = pack.UiViews = [panel, settings];
            var link = new TaskItem(panel.ItemSpec);
            link.SetMetadata("FromPackage", id);
            link.SetMetadata("ToPackage", "example.other");
            link.SetMetadata("ToView", "example.other.home");
            link.SetMetadata("Parameters", "z;a");
            build.UiLinks = pack.UiLinks = [link];
        }
        return (build, pack);

        static TaskItem View(string suffix, bool hotbar)
        {
            var view = new TaskItem(id + "." + suffix);
            view.SetMetadata("DisplayName", suffix);
            view.SetMetadata("Route", "/" + suffix);
            view.SetMetadata("DefaultPlacement", "middle");
            view.SetMetadata("ShowInHotbar", hotbar.ToString());
            return view;
        }
    }
}
