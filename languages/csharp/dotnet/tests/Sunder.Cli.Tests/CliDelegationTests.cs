using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Sunder.Cli;
using Sunder.Core.TestSupport;
using Sunder.Package.Format;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Compatibility;

namespace Sunder.Cli.Tests;

public sealed class CliDelegationTests
{
    [Fact]
    public async Task Auth_login_polls_runtime_without_receiving_credentials()
    {
        var polls = 0;
        var browser = new FakeBrowserLauncher();
        var runtime = new FakeRuntimeClient
        {
            AuthStart = (_, _) => Task.FromResult(new RuntimeRegistryAuthStartResponse(
                "session-1", "https://registry.test/", "https://registry.test/login?code=public", DateTimeOffset.UtcNow.AddMinutes(1))),
            AuthSession = (_, _) => Task.FromResult<RuntimeRegistryAuthSessionStatus?>(++polls == 1
                ? new("session-1", "https://registry.test/", RuntimeRegistryAuthSessionState.Pending, null, null, RuntimeRegistryErrorCode.None, null)
                : new("session-1", "https://registry.test/", RuntimeRegistryAuthSessionState.Succeeded,
                    new RuntimeRegistryUser("user-1", "User", null, "tester", null), DateTimeOffset.UnixEpoch, RuntimeRegistryErrorCode.None, null)),
        };
        var result = await CliTestHost.RunAsync(["registry", "auth", "login"], runtime, browser: browser);
        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(2, polls);
        Assert.Equal("https://registry.test/login?code=public", browser.Opened?.AbsoluteUri);
        Assert.DoesNotContain("token", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_install_is_delegated_as_one_runtime_request()
    {
        RuntimeRegistryPackageRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            InstallRegistry = (request, _) =>
            {
                captured = request;
                return Task.FromResult(Success("Installed."));
            },
        };
        var result = await CliTestHost.RunAsync(
            ["package", "install", "demo", "--version", "1.2.3", "--allow-downgrade", "--reinstall", "--yes"], runtime);
        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("demo", captured?.PackageId);
        Assert.Equal("1.2.3", captured?.Version);
        Assert.Null(captured?.Tag);
        Assert.True(captured?.AllowDowngrade);
        Assert.True(captured?.Reinstall);
        Assert.Equal(ResolutionFingerprint, captured?.ExpectedResolutionFingerprint);
    }

    [Fact]
    public async Task Registry_install_approval_preflights_and_forwards_exact_sensitive_capability_fences()
    {
        var consent = new PackageCapabilityConsent(
            "demo",
            "1.2.3",
            new string('a', 64),
            ["docker-environment.v1"]);
        RuntimeRegistryPackageRequest? captured = null;
        var preflightCalls = 0;
        var runtime = new FakeRuntimeClient
        {
            ResolveRegistry = (request, _) =>
            {
                preflightCalls++;
                Assert.Equal("demo", Assert.Single(request.Packages).PackageId);
                return Task.FromResult(new RuntimeRegistryResolveInstallPlanResponse(
                    true,
                    [],
                    [],
                    [],
                    [],
                    [],
                    [consent],
                    ResolutionFingerprint: ResolutionFingerprint));
            },
            InstallRegistry = (request, _) =>
            {
                captured = request;
                return Task.FromResult(Success("Installed."));
            },
        };

        var result = await CliTestHost.RunAsync([
            "package", "install", "demo", "--version", "1.2.3", "--yes", "--approve-sensitive-capabilities",
        ], runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(1, preflightCalls);
        Assert.Equal([consent], captured?.CapabilityConsents);
        Assert.Equal(ResolutionFingerprint, captured?.ExpectedResolutionFingerprint);
        Assert.Contains("Approved sensitive capability fences", result.Output, StringComparison.Ordinal);
        Assert.Contains(consent.ManifestSha256, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_install_requires_each_reviewed_release_digest_and_separate_Docker_consent()
    {
        var first = new string('a', 64);
        var second = new string('b', 64);
        var stale = new string('c', 64);
        PackageCapabilityConsent[] consents =
        [
            new("demo", "1.2.3", new('d', 64), ["native-worker.v1", "docker-environment.v1"], first),
            new("dependency", "2.0.0", new('e', 64), ["native-worker.v1"], second),
        ];
        var applied = new List<RuntimeRegistryPackageRequest>();
        var runtime = new FakeRuntimeClient
        {
            ResolveRegistry = (_, _) => Task.FromResult(new RuntimeRegistryResolveInstallPlanResponse(
                true, [], [], [], [], [], consents, ResolutionFingerprint: ResolutionFingerprint)),
            InstallRegistry = (request, _) =>
            {
                applied.Add(request);
                return Task.FromResult(Success("Installed."));
            },
        };
        const string approve = "--approve-native-worker", sensitive = "--approve-sensitive-capabilities";
        string[] command = ["package", "install", "demo", "--yes"];
        string[][] invalid =
        [
            [.. command, approve, first, approve, first], [.. command, approve, first.ToUpperInvariant()],
            [.. command, approve, "abc"], ["package", "install", "demo", "--dry-run", approve, first],
        ];
        foreach (var args in invalid) Assert.Null(new CliCommandParser().Parse(args).Invocation);
        string[][] insufficient =
        [
            [sensitive], [sensitive, approve, first], [sensitive, approve, first, approve, stale],
            [sensitive, approve, first, approve, second, approve, stale], [approve, first, approve, second],
        ];
        foreach (var args in insufficient)
        {
            var rejected = await CliTestHost.RunAsync([.. command, .. args], runtime);
            Assert.Equal(CliExitCodes.Conflict, rejected.ExitCode);
            Assert.Contains("without a sandbox", rejected.Output);
            Assert.Contains($"{approve} {first}", rejected.Output);
            Assert.Contains($"{approve} {second}", rejected.Output);
            Assert.Empty(applied);
        }
        var result = await CliTestHost.RunAsync([.. command, sensitive, approve, second, approve, first, "--json"], runtime);
        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(consents, Assert.Single(applied).CapabilityConsents);
        Assert.Contains(first, result.Output);
        Assert.Contains(second, result.Output);
    }

    [Fact]
    public async Task Registry_install_without_approval_surfaces_runtime_consent_requirement()
    {
        var consent = new PackageCapabilityConsent(
            "demo",
            "1.2.3",
            new string('b', 64),
            ["docker-environment.v1"]);
        RuntimeRegistryPackageRequest? captured = null;
        var installCalls = 0;
        var runtime = new FakeRuntimeClient
        {
            ResolveRegistry = (_, _) => Task.FromResult(new RuntimeRegistryResolveInstallPlanResponse(
                true,
                [],
                [],
                [],
                [],
                [],
                [consent],
                ResolutionFingerprint: ResolutionFingerprint)),
            InstallRegistry = (request, _) =>
            {
                installCalls++;
                captured = request;
                throw new InvalidOperationException("Unapproved preflight must not be applied.");
            },
        };

        var result = await CliTestHost.RunAsync([
            "package", "install", "demo", "--version", "1.2.3", "--yes",
        ], runtime);

        Assert.Equal(CliExitCodes.Conflict, result.ExitCode);
        Assert.Equal(0, installCalls);
        Assert.Null(captured);
        Assert.Contains("Required sensitive capability consent", result.Output, StringComparison.Ordinal);
        Assert.Contains("--approve-sensitive-capabilities", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_upgrade_inherits_sensitive_capabilities_without_redundant_consent(bool approve)
    {
        var package = CreateSensitivePackageArchive();
        var applyCalls = 0;
        var runtime = new FakeRuntimeClient
        {
            Installed = _ => Task.FromResult<IReadOnlyList<InstalledPackageDescriptor>>([
                InstalledPackage("demo.sensitive", [SunderSdkCapabilities.DockerEnvironmentV1]),
            ]),
            ApplyLocal = (_, packageId, _, _, _) =>
            {
                applyCalls++;
                Assert.Equal("demo.sensitive", packageId);
                return Task.FromResult(PackageSuccess("Updated."));
            },
            ApplyLocalWithConsent = (_, _, _, _, _, _) =>
                throw new InvalidOperationException("Inherited capabilities must not send redundant consent."),
        };
        try
        {
            var arguments = new List<string> { "package", "install", "--file", package.ArchivePath };
            if (approve) arguments.Add("--approve-sensitive-capabilities");

            var result = await CliTestHost.RunAsync(arguments.ToArray(), runtime);

            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            Assert.Equal(1, applyCalls);
            Assert.DoesNotContain("Required sensitive capability consent", result.Output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(package.RootPath, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_upgrade_requires_exact_manifest_fenced_consent_only_for_escalation(bool approve)
    {
        var package = CreateSensitivePackageArchive();
        PackageCapabilityConsent? captured = null;
        var runtime = new FakeRuntimeClient
        {
            Installed = _ => Task.FromResult<IReadOnlyList<InstalledPackageDescriptor>>([
                InstalledPackage("demo.sensitive", []),
            ]),
            ApplyLocal = (_, _, _, _, _) =>
                throw new InvalidOperationException("An unapproved escalation must not be applied."),
            ApplyLocalWithConsent = (_, _, _, _, consent, _) =>
            {
                captured = consent;
                return Task.FromResult(PackageSuccess("Updated."));
            },
        };
        try
        {
            var arguments = new List<string> { "package", "install", "--file", package.ArchivePath };
            if (approve) arguments.Add("--approve-sensitive-capabilities");

            var result = await CliTestHost.RunAsync(arguments.ToArray(), runtime);

            Assert.Equal(approve ? CliExitCodes.Success : CliExitCodes.Conflict, result.ExitCode);
            if (!approve)
            {
                Assert.Null(captured);
                Assert.Contains("Required sensitive capability consent", result.Output, StringComparison.Ordinal);
                return;
            }
            var consent = Assert.IsType<PackageCapabilityConsent>(captured);
            Assert.Equal("demo.sensitive", consent.PackageId);
            Assert.Equal("2.0.0", consent.PackageVersion);
            Assert.Equal(package.ManifestSha256, consent.ManifestSha256);
            Assert.Equal([SunderSdkCapabilities.DockerEnvironmentV1], consent.Capabilities);
        }
        finally
        {
            Directory.Delete(package.RootPath, recursive: true);
        }
    }

    [Fact]
    public async Task Validated_development_identity_approves_only_the_matching_local_native_archive()
    {
        var package = CreateSensitivePackageArchive(native: true);
        try
        {
            var source = Path.Combine(package.RootPath, "source");
            var index = HashFile(Path.Combine(source, SunderPackageFormat.ContentIndexPath));
            var expected = Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(package.ManifestSha256 + index)));
            var result = await CliTestHost.RunAsync(["dev", "package", "validate", source, "--json"]);
            Assert.True(result.ExitCode == CliExitCodes.Success, result.Output + result.Error);
            using var json = JsonDocument.Parse(result.Output);
            Assert.Equal(expected, json.RootElement.GetProperty("data").GetProperty("sourcePackageContentIdentity").GetString());
            var export = Path.Combine(package.RootPath, "api");
            result = await CliTestHost.RunAsync(["dev", "package", "validate", source, "--api-output", export]);
            Assert.NotEqual(CliExitCodes.Success, result.ExitCode);
            Assert.False(Directory.Exists(export));
            File.Delete(Assert.Single(Directory.GetFiles(Path.Combine(source, "payload", "runtime"), "*", SearchOption.AllDirectories)));
            result = await CliTestHost.RunAsync(["dev", "package", "validate", source]);
            Assert.NotEqual(CliExitCodes.Success, result.ExitCode);
            Assert.DoesNotContain(expected, result.Output + result.Error);
            result = await CliTestHost.RunAsync(["dev", "package", "validate", package.ArchivePath]);
            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            Assert.Contains($"Package content: {expected}", result.Output);
            Assert.Contains("without a sandbox", result.Output + result.Error);
            PackageCapabilityConsent? captured = null;
            var runtime = new FakeRuntimeClient
            {
                Installed = _ => Task.FromResult<IReadOnlyList<InstalledPackageDescriptor>>([]),
                ApplyLocalWithConsent = (_, _, _, _, consent, _) =>
                {
                    captured = consent;
                    return Task.FromResult(PackageSuccess("Installed."));
                },
            };
            string[] install = ["package", "install", "--file", package.ArchivePath];
            result = await CliTestHost.RunAsync([.. install, "--approve-native-worker", package.ManifestSha256], runtime);
            Assert.Equal(CliExitCodes.Conflict, result.ExitCode);
            Assert.Null(captured);
            result = await CliTestHost.RunAsync([.. install, "--approve-native-worker", expected], runtime);
            Assert.True(result.ExitCode == CliExitCodes.Success, result.Output + result.Error);
            Assert.Equal(expected, captured?.SourcePackageContentIdentity);
            Assert.Equal(package.ManifestSha256, captured?.ManifestSha256);
            Assert.Equal(SunderPackageFormat.NativeWorkerV1Capability, Assert.Single(captured!.Capabilities));
        }
        finally { Directory.Delete(package.RootPath, recursive: true); }
    }

    [Fact]
    public async Task Update_is_delegated_to_runtime_without_registry_queries()
    {
        RuntimeRegistryUpdateRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            UpdateRegistry = (request, _) =>
            {
                if (request.DryRun) return Task.FromResult(UpdatePreview(includePrerelease: true));
                captured = request;
                return Task.FromResult(Success("Updated."));
            },
        };
        var result = await CliTestHost.RunAsync(["package", "update", "demo", "--include-prerelease", "--yes"], runtime);
        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("demo", captured?.PackageId);
        Assert.True(captured?.IncludePrerelease);
        Assert.Null(captured?.RegistryOrigin);
        var expectedPlan = Assert.Single(captured!.ExpectedPlans);
        Assert.Equal("https://registry.test/", expectedPlan.RegistryOrigin);
        Assert.True(expectedPlan.IncludePrerelease);
        Assert.Equal(ResolutionFingerprint, expectedPlan.ExpectedResolutionFingerprint);
    }

    [Fact]
    public async Task Explicit_all_update_is_delegated_as_an_unscoped_runtime_request()
    {
        RuntimeRegistryUpdateRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            UpdateRegistry = (request, _) =>
            {
                if (request.DryRun) return Task.FromResult(UpdatePreview());
                captured = request;
                return Task.FromResult(Success("Updated."));
            },
        };

        var result = await CliTestHost.RunAsync(["package", "update", "--all", "--yes"], runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Null(captured?.PackageId);
        Assert.Null(captured?.RegistryOrigin);
        Assert.Equal(ResolutionFingerprint, Assert.Single(captured!.ExpectedPlans).ExpectedResolutionFingerprint);
    }

    [Fact]
    public async Task Update_uses_an_origin_filter_only_when_explicitly_requested()
    {
        RuntimeRegistryUpdateRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            UpdateRegistry = (request, _) =>
            {
                if (request.DryRun) return Task.FromResult(UpdatePreview("https://other.example/"));
                captured = request;
                return Task.FromResult(Success("Updated."));
            },
        };

        var result = await CliTestHost.RunAsync([
            "package", "update", "demo", "--registry-origin", "https://other.example/", "--yes",
        ], runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("https://other.example/", captured?.RegistryOrigin);
        Assert.Equal("https://other.example/", Assert.Single(captured!.ExpectedPlans).RegistryOrigin);
    }

    [Fact]
    public async Task Update_requires_runtime_configuration_only()
    {
        CliConfigurationRequirements? requirements = null;
        var runtime = new FakeRuntimeClient
        {
            UpdateRegistry = (request, _) => Task.FromResult(request.DryRun
                ? UpdatePreview()
                : Success("Updated.")),
        };

        var result = await CliTestHost.RunAsync(
            ["package", "update", "--all", "--yes"],
            runtime,
            optionsFactory: (_, selectedRequirements) =>
            {
                requirements = selectedRequirements;
                return new CliOptions(
                    RegistryApiUrl: null,
                    RegistryWebUrl: null,
                    RuntimeUrl: new Uri("http://127.0.0.1:5275/"),
                    RequestTimeout: CliOptions.DefaultRequestTimeout);
            });

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(CliConfigurationRequirements.Runtime, requirements);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Package_source_adoption_is_delegated_with_explicit_policy_and_safety_mode(bool dryRun)
    {
        RuntimeRegistrySourceAdoptionRequest? captured = null;
        var requests = new List<RuntimeRegistrySourceAdoptionRequest>();
        var runtime = new FakeRuntimeClient
        {
            AdoptRegistrySource = (request, _) =>
            {
                requests.Add(request);
                captured = request;
                var result = Success(request.DryRun ? "Previewed." : "Adopted.");
                if (request.DryRun)
                {
                    result = result with
                    {
                        RuntimeSessionApplied = false,
                        PlanExpectations =
                        [
                            new RuntimeRegistryPackagePlanExpectation(
                                "https://other.example/",
                                true,
                                ResolutionFingerprint),
                        ],
                    };
                }
                return Task.FromResult(result);
            },
        };
        var mode = dryRun ? "--dry-run" : "--yes";

        var result = await CliTestHost.RunAsync([
            "package", "source", "adopt", "demo",
            "--registry-origin", "https://other.example/",
            "--tag", "beta",
            "--include-prerelease",
            "--allow-downgrade",
            mode,
        ], runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("demo", captured?.PackageId);
        Assert.Equal("https://other.example/", captured?.RegistryOrigin);
        Assert.Equal("beta", captured?.Tag);
        Assert.Null(captured?.Version);
        Assert.True(captured?.IncludePrerelease);
        Assert.True(captured?.AllowDowngrade);
        Assert.Equal(dryRun, captured?.DryRun);
        Assert.Equal(!dryRun, captured?.Confirm);
        Assert.Equal(dryRun ? 1 : 2, requests.Count);
        Assert.Null(requests[0].ExpectedResolutionFingerprint);
        Assert.Equal(
            dryRun ? null : ResolutionFingerprint,
            captured?.ExpectedResolutionFingerprint);
    }

    [Theory]
    [InlineData(RuntimeRegistryAuthSessionState.Pending, RuntimeRegistryErrorCode.None, CliExitCodes.Timeout)]
    [InlineData(RuntimeRegistryAuthSessionState.Expired, RuntimeRegistryErrorCode.None, CliExitCodes.Timeout)]
    [InlineData(RuntimeRegistryAuthSessionState.Failed, RuntimeRegistryErrorCode.AuthenticationRequired, CliExitCodes.Authentication)]
    [InlineData(RuntimeRegistryAuthSessionState.Failed, RuntimeRegistryErrorCode.NotFound, CliExitCodes.NotFound)]
    [InlineData(RuntimeRegistryAuthSessionState.Failed, RuntimeRegistryErrorCode.RegistryUnavailable, CliExitCodes.Unavailable)]
    public async Task Auth_login_terminal_state_has_stable_exit_semantics(
        RuntimeRegistryAuthSessionState state,
        RuntimeRegistryErrorCode errorCode,
        int expectedExitCode)
    {
        var runtime = new FakeRuntimeClient
        {
            AuthStart = (_, _) => Task.FromResult(new RuntimeRegistryAuthStartResponse(
                "session-1", "https://registry.test/", "https://registry.test/login", DateTimeOffset.UtcNow.AddSeconds(-1))),
            AuthSession = (_, _) => Task.FromResult<RuntimeRegistryAuthSessionStatus?>(new(
                "session-1", "https://registry.test/", state, null, null, errorCode, "Sign-in did not complete.")),
        };

        var result = await CliTestHost.RunAsync(["registry", "auth", "login"], runtime);

        Assert.Equal(expectedExitCode, result.ExitCode);
    }

    [Fact]
    public async Task Auth_status_propagates_typed_registry_unavailable_result()
    {
        var runtime = new FakeRuntimeClient
        {
            AuthStatus = (_, _) => Task.FromResult(new RuntimeRegistryAuthStatus(
                "https://registry.test/", false, null, null, RuntimeRegistryErrorCode.RegistryUnavailable, "Registry unavailable.")),
        };

        var result = await CliTestHost.RunAsync(["registry", "auth", "status"], runtime);

        Assert.Equal(CliExitCodes.Unavailable, result.ExitCode);
        Assert.Equal("Registry unavailable.\n", result.Error);
    }

    [Fact]
    public async Task Package_search_creates_only_the_registry_client()
    {
        var result = await CliTestHost.RunAsync(
            ["package", "search"],
            registry: new FakeRegistryClient(),
            runtimeFactory: _ => throw new InvalidOperationException("Runtime client must not be created."));

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
    }

    [Fact]
    public async Task Package_list_creates_only_the_runtime_client()
    {
        var result = await CliTestHost.RunAsync(
            ["package", "list"],
            runtime: new FakeRuntimeClient(),
            registryFactory: _ => throw new InvalidOperationException("Registry client must not be created."));

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
    }

    [Fact]
    public async Task Registry_yank_is_delegated_through_runtime_authentication()
    {
        RuntimeRegistryYankRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            Yank = (request, _) =>
            {
                captured = request;
                return Task.FromResult(new RegistryPackageManagementOperationResponse(true, "Yanked.", []));
            },
        };

        var result = await CliTestHost.RunAsync(
            ["registry", "package", "yank", "demo", "1.2.3"],
            runtime,
            registryFactory: _ => throw new InvalidOperationException("Direct Registry client must not be created."));

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("https://registry.test/", captured?.RegistryOrigin);
        Assert.Equal("demo", captured?.PackageId);
        Assert.Equal("1.2.3", captured?.Version);
        Assert.True(captured?.IsYanked);
    }

    [Fact]
    public async Task Registry_stack_delete_is_delegated_through_runtime_authentication()
    {
        RuntimeRegistryStackVisibilityRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            DeleteStack = (request, _) =>
            {
                captured = request;
                return Task.FromResult(new RegistryStackManagementOperationResponse(true, "Deleted.", []));
            },
        };

        var result = await CliTestHost.RunAsync(["registry", "stack", "unlist", "demo"], runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("demo", captured?.StackId);
    }

    [Fact]
    public async Task Registry_tag_list_uses_only_the_anonymous_registry_client()
    {
        var registry = new FakeRegistryClient
        {
            DistTags = (packageId, _) => Task.FromResult<RegistryPackageDistTagsResponse?>(new(
                packageId,
                [new RegistryPackageDistTag("latest", "1.0.0", DateTimeOffset.UnixEpoch)])),
        };

        var result = await CliTestHost.RunAsync(
            ["registry", "package", "tag", "list", "demo"],
            registry: registry,
            runtimeFactory: _ => throw new InvalidOperationException("Runtime client must not be created."));

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("latest", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("enable", true)]
    [InlineData("disable", false)]
    public async Task Package_enabled_state_is_delegated_to_runtime(string commandName, bool expectedEnabled)
    {
        string? packageId = null;
        bool? enabled = null;
        var runtime = new FakeRuntimeClient
        {
            SetEnabled = (id, value, _) =>
            {
                packageId = id;
                enabled = value;
                return Task.FromResult(new PackageOperationResult(true, "Applied.", true, false, [], []));
            },
        };

        var result = await CliTestHost.RunAsync(["package", commandName, "demo"], runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal("demo", packageId);
        Assert.Equal(expectedEnabled, enabled);
    }

    [Fact]
    public async Task Package_uninstall_dry_run_returns_plan_without_mutation()
    {
        var uninstallCalled = false;
        var runtime = new FakeRuntimeClient
        {
            UninstallPlan = (_, _) => Task.FromResult(UninstallPlan(withCascade: true)),
            Uninstall = (_, _, _) =>
            {
                uninstallCalled = true;
                throw new InvalidOperationException("Dry run must not uninstall.");
            },
        };

        var result = await CliTestHost.RunAsync(
            ["package", "uninstall", "demo", "--dry-run", "--json"],
            runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.False(uninstallCalled);
        Assert.Contains("dependent", result.Output, StringComparison.Ordinal);
        Assert.Contains("\"dryRun\":true", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Package_uninstall_requires_explicit_cascade_consent()
    {
        var runtime = new FakeRuntimeClient
        {
            UninstallPlan = (_, _) => Task.FromResult(UninstallPlan(withCascade: true)),
        };

        var result = await CliTestHost.RunAsync(
            ["package", "uninstall", "demo", "--yes"],
            runtime);

        Assert.Equal(CliExitCodes.Conflict, result.ExitCode);
        Assert.Contains("--cascade", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Package_uninstall_applies_exact_runtime_plan_token()
    {
        PackageUninstallRequest? captured = null;
        var runtime = new FakeRuntimeClient
        {
            UninstallPlan = (_, _) => Task.FromResult(UninstallPlan(withCascade: true)),
            Uninstall = (_, request, _) =>
            {
                captured = request;
                return Task.FromResult(new PackageOperationResult(true, "Uninstalled.", true, false, [], [])
                {
                    ChangeSet = new PackageLifecycleChangeSet([], [], [], ["demo", "dependent"], false),
                });
            },
        };

        var result = await CliTestHost.RunAsync(
            ["package", "uninstall", "demo", "--yes", "--cascade"],
            runtime);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.True(captured?.AllowCascade);
        Assert.Equal("confirmation-token", captured?.ConfirmationToken);
    }

    private static PackageUninstallPlan UninstallPlan(bool withCascade)
        => new(
            "demo",
            [new PackageUninstallPlanPackage("demo", "Demo", "1.0.0")],
            withCascade ? [new PackageUninstallPlanPackage("dependent", "Dependent", "1.0.0")] : [],
            withCascade ? ["demo", "dependent"] : ["demo"],
            new PackageLifecycleChangeSet([], [], [], withCascade ? ["demo", "dependent"] : ["demo"], false),
            PackageUninstallDataBehavior.Retain,
            withCascade ? ["demo", "dependent"] : ["demo"],
            "confirmation-token");

    private static RuntimeRegistryPackageChangeResult Success(string message)
        => new(true, RuntimeRegistryErrorCode.None, message, true, false, [], [], ["demo"], []);

    private static RuntimeRegistryPackageChangeResult UpdatePreview(
        string registryOrigin = "https://registry.test/",
        bool includePrerelease = false)
        => new RuntimeRegistryPackageChangeResult(
            true,
            RuntimeRegistryErrorCode.None,
            "Previewed.",
            false,
            false,
            [],
            [],
            [],
            [new RuntimeRegistryPackageInstallPlanItem(
                "demo",
                "1.0.0",
                "2.0.0",
                new string('f', 64),
                RegistryPackageActionKinds.PackageUpdate,
                null,
                [],
                [],
                [])])
        {
            PlanExpectations =
            [
                new RuntimeRegistryPackagePlanExpectation(
                    registryOrigin,
                    includePrerelease,
                    ResolutionFingerprint),
            ],
        };

    private static string ResolutionFingerprint => new('f', 64);

    private static PackageOperationResult PackageSuccess(string message)
        => new(true, message, true, false, [], []);

    private static InstalledPackageDescriptor InstalledPackage(
        string packageId,
        IReadOnlyList<string> capabilities)
        => new(
            packageId,
            packageId,
            "1.0.0",
            PackageHostRoles.Runtime,
            Summary: null,
            Icon: null,
            IsEnabled: true,
            DependsOn: [],
            DateTimeOffset.UnixEpoch,
            StatusMessage: null,
            GrantedSensitiveCapabilities: capabilities);

    private static SensitivePackageArchive CreateSensitivePackageArchive(bool native = false)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "sunder-cli-capability-tests",
            Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var manifestDirectory = Path.Combine(source, "manifest");
        var rid = RuntimeInformation.RuntimeIdentifier;
        const string executableName = "worker.dll";
        var standaloneEntry = OperatingSystem.IsWindows() ? "bin/worker.exe" : "bin/worker";
        Directory.CreateDirectory(manifestDirectory);
        if (native)
        {
            var path = Path.Combine(source, "payload", "runtime", rid, standaloneEntry);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, NativeWorkerImage.Inert(rid));
        }
        else WriteModule(source, rid, executableName);
        var manifest = new SunderPackageManifest
        {
            ArchiveFormatVersion = SunderPackageFormat.CurrentArchiveFormatVersion,
            ManifestVersion = native ? 3 : SunderPackageFormat.CurrentManifestVersion,
            Id = "demo.sensitive",
            Name = "Sensitive Demo",
            Version = "2.0.0",
            DependsOn = [],
            ContractBundles = [],
            UsesContracts = [],
            Provides = [],
            PackageArtifactImports = [],
            PackageApiImports = [],
            ProviderImports = [],
            PlatformImports = [],
            Targets =
            [
                native ? new SunderPackageTargetManifest
                {
                    Role = "runtime", Rid = rid, Kind = SunderPackageFormat.NativeWorkerTargetKind,
                    EntryPoint = standaloneEntry, SdkVersion = "1.0.0",
                    RequiredHostCapabilities = ["core.v1", "native-worker.v1", "rpc.v1", "worker-protocol.v2"],
                } : new SunderPackageTargetManifest
                {
                    Role = SunderPackageFormat.RuntimeHostRole,
                    Rid = rid,
                    Kind = SunderPackageFormat.WorkerTargetKind,
                    EntryPoint = $"lib/{executableName}",
                    TargetFramework = "net11.0",
                    SdkVersion = "1.1.0",
                    ExecutionRuntime = new SunderPackageExecutionRuntimeManifest
                    {
                        Id = "sunder.runtime.dotnet",
                        VersionRange = ">=11.0.0 <12.0.0",
                        ModuleAbi = "sunder.dotnet-worker-module.v1",
                    },
                    RequiredHostCapabilities =
                    [
                        "core.v1",
                        SunderSdkCapabilities.DockerEnvironmentV1,
                        "execution-runtime.v1",
                        "rpc.v1",
                        "worker-protocol.v2",
                    ],
                },
            ],
        };
        var manifestPath = Path.Combine(source, SunderPackageFormat.ManifestPath);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        }));
        return PackSensitiveArchive(root, source, manifest, manifestPath);
    }

    private static void WriteModule(string source, string rid, string executableName)
    {
        var payloadDirectory = Path.Combine(source, "payload", "runtime", rid, "lib");
        Directory.CreateDirectory(payloadDirectory);
        File.WriteAllBytes(Path.Combine(payloadDirectory, executableName), [0x53, 0x55, 0x4e, 0x44, 0x45, 0x52]);
        File.WriteAllText(
            Path.Combine(payloadDirectory, "worker.runtimeconfig.json"),
            JsonSerializer.Serialize(new
            {
                runtimeOptions = new
                {
                    tfm = "net11.0",
                    framework = new { name = "Microsoft.NETCore.App", version = "11.0.0" },
                },
            }));
        var runtimeTarget = $".NETCoreApp,Version=v11.0/{rid}";
        File.WriteAllText(
            Path.Combine(payloadDirectory, "worker.deps.json"),
            JsonSerializer.Serialize(new
            {
                runtimeTarget = new { name = runtimeTarget },
                targets = new Dictionary<string, object> { [runtimeTarget] = new { } },
                libraries = new { },
            }));
    }

    private static SensitivePackageArchive PackSensitiveArchive(string root, string source, SunderPackageManifest manifest, string manifestPath)
    {
        // This capability-consent fixture declares no RPC contracts or source models.
        var projectionPath = Path.Combine(source, SunderPackageFormat.SharedPayloadRoot, "contracts", "rpc-model-projection.v1.json");
        Directory.CreateDirectory(Path.GetDirectoryName(projectionPath)!);
        File.WriteAllBytes(projectionPath, [.. JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, packageId = manifest.Id, packageVersion = manifest.Version, contracts = Array.Empty<object>(),
        }, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }), (byte)'\n']);
        var manifestSha256 = HashFile(manifestPath);
        var indexPath = Path.Combine(
            source,
            SunderPackageFormat.ContentIndexPath.Replace('/', Path.DirectorySeparatorChar));
        var entries = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, indexPath, StringComparison.Ordinal))
            .Select(path => new FileInfo(path))
            .Select(file => new SunderPackageContentIndexEntry(
                Path.GetRelativePath(source, file.FullName).Replace('\\', '/'),
                HashFile(file.FullName),
                file.Length))
            .OrderBy(static entry => entry.Path, StringComparer.Ordinal)
            .ToArray();
        File.WriteAllText(
            indexPath,
            JsonSerializer.Serialize(new SunderPackageContentIndex(
                SunderPackageFormat.CurrentContentIndexVersion,
                entries)));
        var archivePath = Path.Combine(root, "demo.sensitive.sunderpkg");
        ZipFile.CreateFromDirectory(source, archivePath);
        return new SensitivePackageArchive(root, archivePath, manifestSha256);
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private sealed record SensitivePackageArchive(
        string RootPath,
        string ArchivePath,
        string ManifestSha256);
}
