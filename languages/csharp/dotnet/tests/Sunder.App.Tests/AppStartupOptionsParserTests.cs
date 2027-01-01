using Sunder.App.Models;
using Sunder.App.Services;
using Xunit;

namespace Sunder.App.Tests;

public sealed class AppStartupOptionsParserTests
{
    [Fact]
    public void RestartSelectionRequiresTheExactSavedPairingAndIsConsumedOnlyOnce()
    {
        using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-desktop-restart");
        var root = temp.RootPath;
        AppLocalState.EnsureInitialized(root);
        var host = new Sunder.Companions.RememberedHost("Studio",
            new(new(Guid.NewGuid(), new('c', 64), new('a', 32)), Guid.NewGuid()), new('b', 64));
        var ticket = DesktopHostChoice.Save(root, true, host, false)!.Value;
        Assert.Null(DesktopHostChoice.Consume(root, Guid.NewGuid(), [host]).Host);
        Assert.Equal(host, DesktopHostChoice.Consume(root, ticket, [host]).Host);
        Assert.Null(DesktopHostChoice.Consume(root, ticket, [host]).Host);
        ticket = DesktopHostChoice.Save(root, true, host, false)!.Value;
        Assert.Null(DesktopHostChoice.Consume(root, ticket, [host with { DeviceFingerprint = new('d', 64) }]).Host);
        Assert.Null(DesktopHostChoice.Consume(root, ticket, [host]).Host);
        ticket = DesktopHostChoice.Save(root, true, null, true)!.Value;
        Assert.True(DesktopHostChoice.Consume(root, ticket, []).Add);
        Assert.False(DesktopHostChoice.Consume(root, ticket, []).Add);
        ticket = DesktopHostChoice.Save(root, true, null, false, signIn: true)!.Value;
        Assert.Equal((null, false, true), DesktopHostChoice.Consume(root, ticket, [host]));
        Assert.False(DesktopHostChoice.Consume(root, ticket, [host]).SignIn);
        Assert.Throws<ArgumentException>(() => DesktopHostChoice.Save(root, true, host, false, signIn: true));
        Assert.Throws<ArgumentException>(() => DesktopHostChoice.Save(root, false, null, false, signIn: true));
    }

    [Fact]
    public void RemoteChoiceDoesNotPassAConnectionOrPairingSecretToLocalStartup()
    {
        using var environment = PreserveRuntimeEnvironment();
        using var temp = Sunder.Core.TestSupport.TemporaryDirectoryScope.Create("sunder-desktop-choice");
        var root = temp.RootPath;
        AppLocalState.EnsureInitialized(root);
        static bool Remote(params string[] args) => AppStartupOptionsParser.Parse(args).RemoteHosts == true;
        Assert.False(Remote());
        Assert.True(Remote("--remote"));
        Assert.False(Directory.Exists(Path.Combine(root, "companions")));
        DesktopHostChoice.Save(root, true, null, true);
        Assert.False(Remote());
        Assert.False(Remote("--open-at-login"));
        Assert.False(Remote("--background"));
        Assert.False(Remote("--local"));
        Assert.False(Remote("--dev-package", "."));
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_URL", "http://127.0.0.1:5000");
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_HOST_PATH", "inherited");
        Assert.False(Remote());
        Assert.False(Remote("--runtime-url=http://localhost:4000"));
        var local = AppStartupOptionsParser.Parse(["--local"]);
        Uri Resolve(string preference) => ShellStartupCoordinator.ResolveRuntimeUrl(
            local, new ShellState { PreferredRuntimeUrl = preference }, []);
        Assert.Equal(new Uri("http://localhost:6000/"), Resolve("http://localhost:6000"));
        Assert.Equal(AppStartupOptions.DefaultRuntimeUrl, Resolve("https://remote.invalid/"));
        Assert.Null(local.RuntimeHostPath);
        File.WriteAllText(Path.Combine(root, "companions", "desktop.v1"), "bad");
        Assert.False(Remote());
        Assert.True(Remote("--remote"));

        foreach (var fragment in new[] { "pair-v1", "pair-v2", "local-v1", "desktop-v1", "hub-v1" })
        {
            var link = $"https://companion.invalid/#{fragment}.private";
            Assert.False(RuntimeUrlHelper.TryParse(link, out _));
            Environment.SetEnvironmentVariable("SUNDER_RUNTIME_URL", link);
            Environment.SetEnvironmentVariable("SUNDER_RUNTIME_HOST_PATH", "test");
            foreach (var options in new[] { AppStartupOptionsParser.Parse(["--remote"]), AppStartupOptionsParser.Parse([]),
                         AppStartupOptionsParser.Parse(["--runtime-url", link]), AppStartupOptionsParser.Parse([link]) })
            {
                Assert.True(options.RemoteHosts);
                Assert.Equal(AppStartupOptions.DefaultRuntimeUrl, options.RuntimeUrl);
                Assert.Null(options.RuntimeHostPath);
                Assert.DoesNotContain(options.ParseErrors, error => error.Contains("private", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void BrowserWorkspaceRequestIsFixedAndCannotConfigureTheHostOrReturnAddress()
    {
        using var environment = PreserveRuntimeEnvironment();
        const string link = "sunder://workspace/open";
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_URL", "http://127.0.0.1:6000");
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_HOST_PATH", "custom");
        var options = AppStartupOptionsParser.Parse([link]);
        Assert.False(options.RemoteHosts);
        Assert.Equal(AppStartupOptions.DefaultRuntimeUrl, options.RuntimeUrl);
        Assert.Null(options.RuntimeHostPath);
        Assert.Equal(new AppLaunchRequest(AppLaunchRequestKind.BrowserWorkspace), options.LaunchRequest);
        foreach (var suffix in new[] { "/", "?return=https://example.invalid", "#secret", "/../open" })
            Assert.Equal(AppLaunchRequestKind.Invalid, AppLaunchRequestParser.Parse(link + suffix).Kind);
        foreach (var argument in new[] { "--remote", "https://companion.invalid/#local-v1.private" })
        {
            var mixed = AppStartupOptionsParser.Parse([link, argument]);
            Assert.True(mixed.RemoteHosts);
            Assert.Equal(AppLaunchRequestKind.Invalid, mixed.LaunchRequest.Kind);
            Assert.Null(mixed.RuntimeHostPath);
        }
        Assert.Equal(AppLaunchRequestKind.Invalid, AppLaunchRequestParser.Parse(["--dev-package", "test", link]).Kind);
    }

    [Fact]
    public void InstalledDesktopStartupIsLimitedToOrdinaryLocalLaunches()
    {
        using var environment = PreserveRuntimeEnvironment();
        var address = new Uri("http://127.0.0.1:6100/");
        bool Launch(params string[] args) => DesktopStartup.Eligible(AppStartupOptionsParser.Parse(args), address);
        Assert.True(Launch());
        Assert.True(Launch("--local"));
        Assert.True(Launch("--open-at-login"));
        Assert.False(Launch("--background"));
        Assert.False(Launch("--remote"));
        Assert.False(Launch("sunder://workspace/open"));
        Assert.False(Launch("sunder://packages/details/demo"));
        Assert.False(Launch("test.sunderstack"));
        Assert.False(Launch("--dev-package", "."));
        Assert.False(Launch("--runtime-host-path", "."));
        Assert.False(Launch("--runtime-url", address.AbsoluteUri));
        Assert.False(Launch("--unknown"));
        foreach (var url in new[] { "https://example.invalid/", "https://localhost/", "http://localhost/other",
                     "http://name@localhost/", "http://localhost/?next", "http://localhost/#local" })
            Assert.False(DesktopStartup.Eligible(new(), new Uri(url)));
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_URL", address.AbsoluteUri);
        Assert.False(Launch());
        Assert.True(Launch("--local"));
    }

    [Fact]
    public void LoginModesAreExclusiveAndIgnoreDevelopmentEnvironment()
    {
        using var environment = PreserveRuntimeEnvironment();
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_URL", "http://127.0.0.1:6000");
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_HOST_PATH", "custom");
        var background = AppStartupOptionsParser.Parse(["--background"]);
        Assert.Equal(LoginMode.Background, background.Login);
        Assert.Null(background.RuntimeHostPath);
        Assert.Equal(AppStartupOptions.DefaultRuntimeUrl, background.RuntimeUrl);
        Assert.False(background.HasExplicitRuntimeUrl);
        Assert.Equal(LoginMode.Window, AppStartupOptionsParser.Parse(["--open-at-login"]).Login);
        Assert.Equal(LoginMode.Disabled, AppStartupOptionsParser.Parse([]).Login);
        var mixed = AppStartupOptionsParser.Parse(["--background", "--dev-package", "untrusted"]);
        Assert.Equal(LoginMode.Disabled, mixed.Login);
        Assert.NotEmpty(mixed.ParseErrors);
    }

    [Fact]
    public void Parse_WhenRuntimeUrlArgumentIsValid_NormalizesUrlAndMarksExplicit()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["--runtime-url", "http://127.0.0.1:6000"]);

        Assert.True(options.HasExplicitRuntimeUrl);
        Assert.Equal(new Uri("http://127.0.0.1:6000/"), options.RuntimeUrl);
        Assert.Empty(options.ParseErrors);
    }

    [Fact]
    public void Parse_WhenRuntimeUrlArgumentIsInvalid_KeepsDefaultAndRecordsError()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["--runtime-url", "file:///tmp/runtime"]);

        Assert.True(options.HasExplicitRuntimeUrl);
        Assert.Equal(RuntimeUrlHelper.Normalize(AppStartupOptions.DefaultRuntimeUrl), options.RuntimeUrl);
        Assert.Contains(options.ParseErrors, error => error.Contains("file:///tmp/runtime", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_WhenEnvironmentRuntimeUrlIsSet_UsesEnvironmentValue()
    {
        using var environment = PreserveRuntimeEnvironment();
        Environment.SetEnvironmentVariable("SUNDER_RUNTIME_URL", "https://runtime.example.test/api");

        var options = AppStartupOptionsParser.Parse([]);

        Assert.True(options.HasExplicitRuntimeUrl);
        Assert.Equal(new Uri("https://runtime.example.test/api/"), options.RuntimeUrl);
    }

    [Fact]
    public void Parse_WhenRuntimeHostPathArgumentIsMissing_RecordsError()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["--runtime-host-path"]);

        Assert.Null(options.RuntimeHostPath);
        Assert.Contains("--runtime-host-path requires a file or directory path.", options.ParseErrors);
    }

    [Fact]
    public void Parse_WhenDevPackagesRepeat_DeduplicatesFullPaths()
    {
        using var environment = PreserveRuntimeEnvironment();
        var currentDirectory = Directory.GetCurrentDirectory();

        var options = AppStartupOptionsParser.Parse([
            "--dev-package", ".",
            "--dev-package=.",
        ]);

        Assert.Equal([currentDirectory], options.DevPackageFolders);
    }

    [Fact]
    public void Parse_WhenWatchIsSet_EnablesWatchMode()
    {
        using var environment = PreserveRuntimeEnvironment();
        var currentDirectory = Directory.GetCurrentDirectory();

        var options = AppStartupOptionsParser.Parse(["--dev-package", ".", "--watch"]);

        Assert.True(options.WatchDevPackages);
        Assert.Equal([currentDirectory], options.DevPackageFolders);
        Assert.Empty(options.ParseErrors);
    }

    [Fact]
    public void Parse_WhenWatchHasNoDevPackage_RecordsError()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["--watch"]);

        Assert.True(options.WatchDevPackages);
        Assert.Contains("--watch requires at least one --dev-package folder.", options.ParseErrors);
    }

    [Fact]
    public void Parse_WhenArgumentDelimiterIsProvided_IgnoresIt()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["--"]);

        Assert.Empty(options.ParseErrors);
    }

    [Theory]
    [InlineData("--dev")]
    [InlineData("--dev-packages")]
    [InlineData("--unknown")]
    public void Parse_WhenOptionIsUnknown_RecordsError(string option)
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse([option]);

        Assert.Contains(
            options.ParseErrors,
            error => error.Contains($"Unrecognized startup option '{option}'", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_WhenWatchIsFollowedByPath_RecordsUnrecognizedArgument()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["--watch", "."]);

        Assert.True(options.WatchDevPackages);
        Assert.Empty(options.DevPackageFolders);
        Assert.Contains(options.ParseErrors, error => error.Contains("Unrecognized startup argument", StringComparison.Ordinal));
        Assert.Contains("--watch requires at least one --dev-package folder.", options.ParseErrors);
    }

    [Fact]
    public void Parse_WhenStackFileArgumentIsProvided_CapturesLaunchRequestWithoutParseError()
    {
        using var environment = PreserveRuntimeEnvironment();

        var options = AppStartupOptionsParser.Parse(["demo.sunderstack"]);

        Assert.Equal(AppLaunchRequestKind.StackFile, options.LaunchRequest.Kind);
        Assert.EndsWith("demo.sunderstack", options.LaunchRequest.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(options.ParseErrors);
    }

    [Fact]
    public void Parse_WhenStackFileLikeValueBelongsToOption_DoesNotCaptureLaunchRequest()
    {
        using var environment = PreserveRuntimeEnvironment();
        var expectedPath = Path.GetFullPath("demo.sunderstack");

        var options = AppStartupOptionsParser.Parse(["--dev-package", "demo.sunderstack"]);

        Assert.Equal(AppLaunchRequestKind.None, options.LaunchRequest.Kind);
        Assert.Equal([expectedPath], options.DevPackageFolders);
        Assert.Empty(options.ParseErrors);
    }

    private static EnvironmentScope PreserveRuntimeEnvironment()
        => new("SUNDER_RUNTIME_URL", "SUNDER_RUNTIME_HOST_PATH");

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly Dictionary<string, string?> _originalValues;

        public EnvironmentScope(params string[] names)
        {
            _originalValues = names.ToDictionary(
                name => name,
                Environment.GetEnvironmentVariable,
                StringComparer.OrdinalIgnoreCase);

            foreach (var name in names)
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }

        public void Dispose()
        {
            foreach (var (name, value) in _originalValues)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
