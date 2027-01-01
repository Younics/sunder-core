using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Sunder.App.Services;
using Xunit;

namespace Sunder.App.Tests;

public sealed class RuntimePersistentLauncherTests
{
    [Fact]
    public void CustomHostRootScopesServiceNamesAndLauncherFiles()
    {
        Assert.Null(HostServiceScope.FromOverride(null));
        Assert.Null(HostServiceScope.FromOverride(" "));
        var root = Path.Combine(Path.GetTempPath(), "test host");
        var first = HostServiceScope.FromOverride(root)!;
        var second = HostServiceScope.FromOverride(root + "-other")!;
        Assert.Equal(first.Id, HostServiceScope.FromOverride(Path.Combine(root, ".") + Path.DirectorySeparatorChar)!.Id);
        Assert.NotEqual(first.Unit, second.Unit);
        Assert.NotEqual(first.LaunchLabel, second.LaunchLabel);
        Assert.Matches(@"^sunder-host-[0-9a-f]{32}\.service$", first.Unit);
        Assert.Matches(@"^dev\.sunder\.host\.[0-9a-f]{32}$", first.LaunchLabel);
        Assert.Equal(Path.Combine(first.Root, "launchd", first.LaunchLabel + ".plist"), first.LaunchAgentPath);
        Assert.Equal(Path.Combine(first.Root, "launcher", "detached.json"), first.MarkerPath);
        Assert.NotEqual(first.WindowsJob, second.WindowsJob);
        Assert.NotEqual(first.WindowsMutex, second.WindowsMutex);
        Assert.Equal(Path.Combine(first.Root, "launcher", $"windows-{first.Id}.json"), first.WindowsMarker);
        if (OperatingSystem.IsWindows())
            Assert.Equal(first.WindowsJob, HostServiceScope.FromOverride(root.ToUpperInvariant())!.WindowsJob);
    }

    [Fact]
    public void ServiceEnvironmentPersistsPublicDevelopmentTrustButNotPrivateOrUnrelatedSunderValues()
    {
        var startInfo = new ProcessStartInfo("sunder-host");
        startInfo.Environment[RuntimeResourcePolicyEnvironment.PolicyFilePathVariable] = "/app/v1/policy.json";
        startInfo.Environment[RuntimeResourcePolicyEnvironment.LaunchPayloadVariable] = "stale-payload";
        startInfo.Environment["SUNDER_REGISTRY_TOKEN"] = "secret";
        startInfo.Environment["SUNDER_COMPANION_ORIGIN"] = "https://companion.invalid:8443";
        startInfo.Environment["SUNDER_HOST_MARKETPLACE_ORIGIN"] = "https://registry.invalid/";
        startInfo.Environment["SUNDER_RUNTIME_DEVELOPMENT_RELEASE_KEY_ID"] = "development-release-key";
        startInfo.Environment["SUNDER_RUNTIME_DEVELOPMENT_RELEASE_PUBLIC_KEY_BASE64"] = "public-key";
        startInfo.Environment["SUNDER_RUNTIME_DEVELOPMENT_TRUST_GENERATION"] = "2";
        startInfo.Environment["SUNDER_RUNTIME_DEVELOPMENT_ALLOW_INSECURE_LOOPBACK_REGISTRY"] = "true";
        startInfo.Environment["SUNDER_EXECUTION_RUNTIME_DEVELOPMENT_STATE_ROOT"] = "/private/key-state";
        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Development";
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

        var environment = RuntimeLauncherProcess.GetServiceEnvironment(startInfo).ToArray();
        Assert.Contains(environment, pair => pair is
            { Key: "SUNDER_COMPANION_ORIGIN", Value: "https://companion.invalid:8443" });
        Assert.Contains(environment, pair => pair is
            { Key: "SUNDER_HOST_MARKETPLACE_ORIGIN", Value: "https://registry.invalid/" });

        Assert.Contains(environment, pair =>
            string.Equals(
                pair.Key,
                RuntimeResourcePolicyEnvironment.PolicyFilePathVariable,
                StringComparison.OrdinalIgnoreCase)
            && pair.Value == "/app/v1/policy.json");
        Assert.DoesNotContain(environment, pair => string.Equals(
            pair.Key,
            RuntimeResourcePolicyEnvironment.LaunchPayloadVariable,
            StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(environment, pair => string.Equals(
            pair.Key,
            "SUNDER_REGISTRY_TOKEN",
            StringComparison.OrdinalIgnoreCase));
        Assert.Contains(environment, pair => pair is
            { Key: "SUNDER_RUNTIME_DEVELOPMENT_RELEASE_KEY_ID", Value: "development-release-key" });
        Assert.Contains(environment, pair => pair is
            { Key: "SUNDER_RUNTIME_DEVELOPMENT_RELEASE_PUBLIC_KEY_BASE64", Value: "public-key" });
        Assert.Contains(environment, pair => pair is
            { Key: "SUNDER_RUNTIME_DEVELOPMENT_TRUST_GENERATION", Value: "2" });
        Assert.Contains(environment, pair => pair is
            { Key: "SUNDER_RUNTIME_DEVELOPMENT_ALLOW_INSECURE_LOOPBACK_REGISTRY", Value: "true" });
        Assert.Contains(environment, pair => pair is
            { Key: "DOTNET_ENVIRONMENT", Value: "Development" });
        Assert.Contains(environment, pair => pair is
            { Key: "ASPNETCORE_ENVIRONMENT", Value: "Development" });
        Assert.DoesNotContain(environment, pair => string.Equals(
            pair.Key,
            "SUNDER_EXECUTION_RUNTIME_DEVELOPMENT_STATE_ROOT",
            StringComparison.OrdinalIgnoreCase));
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_BootstrapsPrivateCurrentSessionAgent()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-launchd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var commands = new List<(string FileName, string[] Arguments)>();
        var loaded = false;
        var launcher = new MacOsSessionRuntimeLauncher(
            (fileName, arguments, _) =>
            {
                var command = arguments.ToArray();
                commands.Add((fileName, command));
                if (fileName == "/bin/launchctl" && command[0] == "print")
                {
                    return Task.FromResult(LaunchdPrintResult(
                        command[1].EndsWith("/dev.sunder.host", StringComparison.Ordinal) && loaded));
                }
                if (fileName == "/bin/launchctl" && command[0] == "bootstrap")
                {
                    loaded = true;
                }
                return Task.FromResult(CommandResult(
                    standardOutput: command[0] == "kickstart" ? "4321\n" : string.Empty));
            },
            Path.Combine(root, "launchd", "dev.sunder.host.plist"),
            userId: 501);
        var startInfo = CreateMacStartInfo(root);
        var policyPath = Path.Combine(root, "app", "v1", "runtime-resource-policy.json");
        startInfo.Environment[RuntimeResourcePolicyEnvironment.PolicyFilePathVariable] = policyPath;
        startInfo.Environment[RuntimeResourcePolicyEnvironment.LaunchPayloadVariable] = "must-not-be-persisted";
        startInfo.Environment["SUNDER_REGISTRY_TOKEN"] = "must-not-be-persisted";
        startInfo.Environment["HTTPS_PROXY"] = "http://proxy.example:8080";
        startInfo.Environment["XDG_DATA_HOME"] = Path.Combine(root, "xdg-data");

        try
        {
            var receipt = await launcher.ReconcileAndLaunchAsync(
                startInfo,
                replaceExisting: false,
                CancellationToken.None);

            Assert.DoesNotContain(commands, command => command.Arguments[0] is "submit" or "remove");
            Assert.Contains(commands, command => command.Arguments.SequenceEqual(
                ["bootstrap", "gui/501", Path.Combine(root, "launchd", "dev.sunder.host.plist")]));
            Assert.Contains(commands, command => command.Arguments.SequenceEqual(
                ["kickstart", "-p", "gui/501/dev.sunder.host"]));
            var definition = await File.ReadAllTextAsync(
                Path.Combine(root, "launchd", "dev.sunder.host.plist"));
            Assert.Contains("<key>Program</key>", definition, StringComparison.Ordinal);
            Assert.Contains(startInfo.FileName, definition, StringComparison.Ordinal);
            Assert.Contains("SUNDER_RUNTIME_CONNECTION_FILE", definition, StringComparison.Ordinal);
            Assert.Contains("HTTPS_PROXY", definition, StringComparison.Ordinal);
            Assert.Contains("http://proxy.example:8080", definition, StringComparison.Ordinal);
            Assert.Contains("XDG_DATA_HOME", definition, StringComparison.Ordinal);
            Assert.Contains(RuntimeResourcePolicyEnvironment.PolicyFilePathVariable, definition, StringComparison.Ordinal);
            Assert.Contains(policyPath, definition, StringComparison.Ordinal);
            Assert.DoesNotContain(
                $"<key>{RuntimeResourcePolicyEnvironment.LaunchPayloadVariable}</key>",
                definition,
                StringComparison.Ordinal);
            Assert.DoesNotContain("SUNDER_REGISTRY_TOKEN", definition, StringComparison.Ordinal);
            Assert.DoesNotContain("must-not-be-persisted", definition, StringComparison.Ordinal);
            Assert.Equal("launchd", receipt.Backend);
            Assert.Equal("dev.sunder.host", receipt.ServiceName);
            Assert.Equal(4321, receipt.ProcessId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_WhenReplacementBootstrapFails_PreservesSubmittedCandidateDefinition()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-launchd-tests", Guid.NewGuid().ToString("N"));
        var definitionPath = Path.Combine(root, "launchd", "dev.sunder.host.plist");
        Directory.CreateDirectory(Path.GetDirectoryName(definitionPath)!);
        var previousDefinition = "previous-definition";
        await File.WriteAllTextAsync(definitionPath, previousDefinition);
        var loaded = true;
        var bootstrapCount = 0;
        var launcher = new MacOsSessionRuntimeLauncher(
            (_, arguments, _) =>
            {
                var command = arguments.ToArray();
                if (command[0] == "print")
                {
                    return Task.FromResult(LaunchdPrintResult(
                        command[1].EndsWith("/dev.sunder.host", StringComparison.Ordinal) && loaded));
                }
                if (command[0] == "bootout")
                {
                    loaded = false;
                }
                if (command[0] == "bootstrap")
                {
                    bootstrapCount++;
                    if (bootstrapCount == 1)
                    {
                        return Task.FromResult(CommandResult(5, standardError: "bootstrap rejected"));
                    }
                    loaded = true;
                }
                return Task.FromResult(CommandResult(
                    standardOutput: command[0] == "kickstart" ? "4323" : string.Empty));
            },
            definitionPath,
            userId: 501);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.ReconcileAndLaunchAsync(
                CreateMacStartInfo(root),
                replaceExisting: true,
                CancellationToken.None));

            Assert.Equal(1, bootstrapCount);
            Assert.False(loaded);
            Assert.NotEqual(previousDefinition, await File.ReadAllTextAsync(definitionPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_WhenUnloadedBootstrapFails_PreservesSubmittedCandidateDefinition()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-launchd-tests", Guid.NewGuid().ToString("N"));
        var definitionPath = Path.Combine(root, "launchd", "dev.sunder.host.plist");
        Directory.CreateDirectory(Path.GetDirectoryName(definitionPath)!);
        var previousDefinition = "previous-unloaded-definition";
        await File.WriteAllTextAsync(definitionPath, previousDefinition);
        var bootstrapCount = 0;
        var launcher = new MacOsSessionRuntimeLauncher(
            (_, arguments, _) =>
            {
                var command = arguments.ToArray();
                if (command[0] == "print")
                {
                    return Task.FromResult(LaunchdPrintResult(loaded: false));
                }
                if (command[0] == "bootstrap")
                {
                    bootstrapCount++;
                    return Task.FromResult(CommandResult(5, standardError: "bootstrap rejected"));
                }
                return Task.FromResult(CommandResult());
            },
            definitionPath,
            userId: 501);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.ReconcileAndLaunchAsync(
                CreateMacStartInfo(root),
                replaceExisting: false,
                CancellationToken.None));

            Assert.Equal(1, bootstrapCount);
            Assert.NotEqual(previousDefinition, await File.ReadAllTextAsync(definitionPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_WhenSubmittedReplacementFails_DoesNotReportPreLaunchDisplacement()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-launchd-tests", Guid.NewGuid().ToString("N"));
        var definitionPath = Path.Combine(root, "launchd", "dev.sunder.host.plist");
        Directory.CreateDirectory(Path.GetDirectoryName(definitionPath)!);
        var loaded = true;
        var launcher = new MacOsSessionRuntimeLauncher(
            (_, arguments, _) =>
            {
                var command = arguments.ToArray();
                if (command[0] == "print")
                {
                    return Task.FromResult(LaunchdPrintResult(
                        loaded
                        && command[1].EndsWith("/dev.sunder.host", StringComparison.Ordinal)));
                }
                if (command[0] == "bootout"
                    && command[1].EndsWith("/dev.sunder.host", StringComparison.Ordinal))
                {
                    loaded = false;
                    return Task.FromResult(CommandResult());
                }
                if (command[0] == "bootstrap")
                {
                    return Task.FromResult(CommandResult(5, standardError: "bootstrap rejected"));
                }
                return Task.FromResult(CommandResult());
            },
            definitionPath,
            userId: 501);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.ReconcileAndLaunchAsync(
                CreateMacStartInfo(root),
                replaceExisting: true,
                CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [MacOsTheory]
    [InlineData("\"PID\" = 4330;\n\"LastExitStatus\" = 17;\n", (int)HostServiceState.Running, 4330, null)]
    [InlineData("\"LastExitStatus\" = 17;\n", (int)HostServiceState.Starting, null, 17)]
    [InlineData("\"LastExitStatus\" = 0;\n", (int)HostServiceState.Stopped, null, 0)]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_ObservesLaunchdState(
        string listOutput,
        int expectedState,
        int? expectedProcessId,
        int? expectedExitCode)
    {
        var launcher = new MacOsSessionRuntimeLauncher(
            (_, arguments, _) => Task.FromResult(
                arguments[0] == "print"
                    ? CommandResult()
                    : CommandResult(standardOutput: listOutput)),
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "host.plist"),
            userId: 501);

        var observation = await launcher.ObserveAsync(
            new HostServiceLaunchReceipt("launchd", "dev.sunder.host"),
            CancellationToken.None);

        Assert.Equal((HostServiceState)expectedState, observation.State);
        Assert.Equal(expectedProcessId, observation.ProcessId);
        Assert.Equal(expectedExitCode, observation.ExitCode);
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_RealLaunchdReplacementRemainsObservable()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-launchd-integration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var scope = HostServiceScope.FromOverride(root)!;
        using var launcher = Assert.IsType<MacOsSessionRuntimeLauncher>(RuntimePersistentLauncher.Create(scope));
        Assert.EndsWith("/" + scope.LaunchLabel, launcher.ServiceTarget);
        Assert.NotEqual("dev.sunder.host", scope.LaunchLabel);
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("sleep 30");
        var commandRunner = new HostServiceCommandRunner();

        try
        {
            var first = await launcher.ReconcileAndLaunchAsync(startInfo, false, CancellationToken.None);
            Assert.Equal(scope.LaunchLabel, first.ServiceName);
            Assert.True(File.Exists(scope.LaunchAgentPath));
            Assert.True(File.Exists(scope.LaunchAgentPath + ".lock"));
            var foreign = new HostServiceLaunchReceipt("launchd", "dev.sunder.host", first.ProcessId);
            Assert.Equal(HostServiceState.Absent, (await launcher.ObserveAsync(foreign, CancellationToken.None)).State);
            Assert.False(await launcher.TryStopAsync(foreign, CancellationToken.None));
            var current = first;
            for (var attempt = 0; attempt < 10; attempt++)
            {
                current = await launcher.ReconcileAndLaunchAsync(startInfo, true, CancellationToken.None);
                var currentObservation = await launcher.ObserveAsync(current, CancellationToken.None);
                Assert.Equal(HostServiceState.Running, currentObservation.State);
                Assert.Equal(current.ProcessId, currentObservation.ProcessId);
            }

            Assert.NotNull(first.ProcessId);
            Assert.NotNull(current.ProcessId);
            Assert.NotEqual(first.ProcessId, current.ProcessId);
        }
        finally
        {
            await commandRunner.RunAsync(
                "/bin/launchctl",
                ["bootout", launcher.ServiceTarget],
                TimeSpan.FromSeconds(15));
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [MacOsFact]
    [SupportedOSPlatform("macos")]
    public async Task MacSessionLauncher_ReplacementObservesBootoutBeforeBootstrap()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-launchd-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var commands = new List<string[]>();
        var loaded = true;
        var launcher = new MacOsSessionRuntimeLauncher(
            (_, arguments, _) =>
            {
                var command = arguments.ToArray();
                commands.Add(command);
                if (command[0] == "print")
                {
                    return Task.FromResult(LaunchdPrintResult(
                        command[1].EndsWith("/dev.sunder.host", StringComparison.Ordinal) && loaded));
                }
                if (command[0] == "bootout")
                {
                    loaded = false;
                }
                if (command[0] == "bootstrap")
                {
                    loaded = true;
                }
                return Task.FromResult(CommandResult(
                    standardOutput: command[0] == "kickstart" ? "4322" : string.Empty));
            },
            Path.Combine(root, "launchd", "dev.sunder.host.plist"),
            userId: 501);

        try
        {
            await launcher.ReconcileAndLaunchAsync(
                CreateMacStartInfo(root),
                replaceExisting: true,
                CancellationToken.None);

            var bootoutIndex = commands.FindIndex(command => command[0] == "bootout");
            var absentObservationIndex = commands.FindIndex(
                bootoutIndex + 1,
                command => command[0] == "print" && command[1] == "gui/501/dev.sunder.host");
            var bootstrapIndex = commands.FindIndex(command => command[0] == "bootstrap");
            Assert.True(bootoutIndex >= 0);
            Assert.True(absentObservationIndex > bootoutIndex);
            Assert.True(bootstrapIndex > absentObservationIndex);
            Assert.DoesNotContain(commands, command => command[0] is "submit" or "remove");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SupportedOSPlatform("linux")]
    public async Task LinuxSessionLauncher_ReplacementClearsExistingUnitBeforeRun(bool custom)
    {
        var scope = HostServiceScope.FromOverride(custom ? Path.Combine(Path.GetTempPath(), "other host") : null);
        var unit = scope?.Unit ?? "sunder-host.service";
        var commands = new List<(string FileName, string[] Arguments)>();
        var unitLoaded = true;
        var generation = "existing-generation";
        var launcher = new LinuxSystemdRuntimeLauncher(
            (fileName, arguments, _) =>
            {
                var command = arguments.ToArray();
                commands.Add((fileName, command));
                if (fileName == "systemctl" && command.Contains("--property=Version"))
                {
                    return Task.FromResult(CommandResult(standardOutput: "Version=255\n"));
                }
                if (fileName == "systemctl" && command.Contains("show"))
                {
                    return Task.FromResult(CommandResult(
                        standardOutput: unitLoaded
                            ? SystemdState(processId: 4242, generation: generation)
                            : "LoadState=not-found\n"));
                }
                if (fileName == "systemctl" && command.Contains("stop"))
                {
                    unitLoaded = false;
                }
                if (fileName == "systemd-run")
                {
                    generation = command
                        .Single(argument => argument.StartsWith("--description=Sunder current-user Host ", StringComparison.Ordinal))
                        ["--description=Sunder current-user Host ".Length..];
                    unitLoaded = true;
                }
                return Task.FromResult(CommandResult());
            }, scope: scope);
        var startInfo = CreateLinuxStartInfo();

        var receipt = await launcher.ReconcileAndLaunchAsync(
            startInfo,
            replaceExisting: true,
            CancellationToken.None);

        var stopIndex = commands.FindIndex(command => command.Arguments.Contains("stop"));
        var resetIndex = commands.FindIndex(command => command.Arguments.Contains("reset-failed"));
        var absentIndex = commands.FindIndex(
            resetIndex + 1,
            command => command.Arguments.Contains("show"));
        var launchIndex = commands.FindIndex(command => command.FileName == "systemd-run");
        Assert.True(stopIndex >= 0);
        Assert.True(resetIndex > stopIndex);
        Assert.True(absentIndex > resetIndex);
        Assert.True(launchIndex > absentIndex);
        Assert.Contains($"--unit={unit}", commands[launchIndex].Arguments);
        Assert.Contains(unit, commands[stopIndex].Arguments);
        Assert.Contains(unit, commands[resetIndex].Arguments);
        Assert.DoesNotContain("--collect", commands[launchIndex].Arguments);
        Assert.Contains("--property=KillMode=mixed", commands[launchIndex].Arguments);
        Assert.Contains(startInfo.FileName, commands[launchIndex].Arguments);
        Assert.Contains($"--working-directory={startInfo.WorkingDirectory}", commands[launchIndex].Arguments);
        Assert.Equal("systemd-user", receipt.Backend);
        Assert.Equal(unit, receipt.ServiceName);
        Assert.Equal(4242, receipt.ProcessId);
        Assert.Equal(generation, receipt.InstanceId);
        if (custom)
        {
            var other = new HostServiceLaunchReceipt("systemd-user", "sunder-host.service", 4242, generation);
            Assert.False(await launcher.TryStopAsync(other, CancellationToken.None));
            Assert.Equal(HostServiceState.Absent, (await launcher.ObserveAsync(other, CancellationToken.None)).State);
            Assert.True(unitLoaded);
        }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxSessionLauncher_WhenSubmittedReplacementFails_PreservesForwardOnlyFailure()
    {
        var unitLoaded = true;
        using var launcher = new LinuxSystemdRuntimeLauncher((fileName, arguments, _) =>
        {
            if (fileName == "systemctl" && arguments.Contains("--property=Version"))
            {
                return Task.FromResult(CommandResult(standardOutput: "Version=255\n"));
            }
            if (fileName == "systemctl" && arguments.Contains("show"))
            {
                return Task.FromResult(CommandResult(
                    standardOutput: unitLoaded
                        ? SystemdState(processId: 4242, generation: "existing-generation")
                        : "LoadState=not-found\n"));
            }
            if (fileName == "systemctl" && arguments.Contains("stop"))
            {
                unitLoaded = false;
                return Task.FromResult(CommandResult());
            }
            if (fileName == "systemd-run")
            {
                return Task.FromResult(CommandResult(1, standardError: "launch rejected"));
            }
            return Task.FromResult(CommandResult());
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.ReconcileAndLaunchAsync(
                CreateLinuxStartInfo(),
                replaceExisting: true,
                CancellationToken.None));

        Assert.Contains("launch rejected", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxSessionLauncher_RejectsPersistentUnitNameCollision()
    {
        var commands = new List<string>();
        using var launcher = new LinuxSystemdRuntimeLauncher((fileName, arguments, _) =>
        {
            commands.Add(fileName);
            return Task.FromResult(arguments.Contains("--property=Version")
                ? CommandResult(standardOutput: "Version=255\n")
                : CommandResult(standardOutput: SystemdState(transient: false)));
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.ReconcileAndLaunchAsync(
            CreateLinuxStartInfo(),
            replaceExisting: true,
            CancellationToken.None));

        Assert.Contains("not a Sunder transient unit", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("systemd-run", commands);
    }

    [Theory]
    [InlineData("activating", "exit-code", 0, 1, 17, (int)HostServiceState.Starting, null)]
    [InlineData("active", "success", 4340, 1, 0, (int)HostServiceState.Running, 4340)]
    [InlineData("failed", "exit-code", 0, 1, 17, (int)HostServiceState.Failed, null)]
    [SupportedOSPlatform("linux")]
    public async Task LinuxSessionLauncher_ObservesSystemdState(
        string activeState,
        string result,
        int processId,
        int execMainCode,
        int execMainStatus,
        int expectedState,
        int? expectedProcessId)
    {
        using var launcher = new LinuxSystemdRuntimeLauncher((_, _, _) => Task.FromResult(CommandResult(
            standardOutput: SystemdState(
                activeState,
                result,
                processId,
                execMainCode,
                execMainStatus))));

        var observation = await launcher.ObserveAsync(
            new HostServiceLaunchReceipt("systemd-user", "sunder-host.service"),
            CancellationToken.None);

        Assert.Equal((HostServiceState)expectedState, observation.State);
        Assert.Equal(expectedProcessId, observation.ProcessId);
        Assert.Equal(execMainCode == 1 ? execMainStatus : null, observation.ExitCode);
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxSessionLauncher_AutomaticRestartKeepsLaunchGeneration()
    {
        using var launcher = new LinuxSystemdRuntimeLauncher((_, _, _) => Task.FromResult(CommandResult(
            standardOutput: SystemdState(
                activeState: "activating",
                result: "exit-code",
                processId: 0,
                execMainStatus: 17,
                generation: "stable-generation"))));

        var observation = await launcher.ObserveAsync(
            new HostServiceLaunchReceipt(
                "systemd-user",
                "sunder-host.service",
                instanceId: "stable-generation"),
            CancellationToken.None);

        Assert.Equal(HostServiceState.Starting, observation.State);
        Assert.False(observation.IsTerminal);
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxSessionLauncher_UsesFallbackOnlyWhenUserManagerIsUnavailable()
    {
        var fallback = new RecordingHostServiceManager(
            new HostServiceLaunchReceipt("test-fallback", "sunder-host", 4350));
        using var launcher = new LinuxSystemdRuntimeLauncher(
            (_, _, _) => Task.FromResult(CommandResult(
                1,
                standardError: "Failed to connect to bus: No medium found")),
            fallback);

        var receipt = await launcher.ReconcileAndLaunchAsync(
            CreateLinuxStartInfo(),
            replaceExisting: false,
            CancellationToken.None);

        Assert.Equal("test-fallback", receipt.Backend);
        Assert.Equal(1, fallback.LaunchCount);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void WindowsLauncher_QuotesArgumentsForCreateProcess()
    {
        Assert.Equal("plain", WindowsBreakawayRuntimeLauncher.QuoteWindowsArgument("plain"));
        Assert.Equal("\"\"", WindowsBreakawayRuntimeLauncher.QuoteWindowsArgument(string.Empty));
        Assert.Equal("\"two words\"", WindowsBreakawayRuntimeLauncher.QuoteWindowsArgument("two words"));
        Assert.Equal("\"a\\\"b\"", WindowsBreakawayRuntimeLauncher.QuoteWindowsArgument("a\"b"));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsLauncher_ObservesExactProcessExit()
    {
        var root = Path.Combine(Path.GetTempPath(), "sunder-windows-launcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var scope = HostServiceScope.FromOverride(root)!;
        using var launcher = Assert.IsType<WindowsBreakawayRuntimeLauncher>(RuntimePersistentLauncher.Create(scope));
        var startInfo = new ProcessStartInfo(
            Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe")
        {
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("exit 23");

        try
        {
            // Hosted Windows agents can prohibit breakaway. That is a real
            // durability boundary, not permission to launch an attached Host.
            if (CurrentJobProhibitsBreakaway())
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    launcher.ReconcileAndLaunchAsync(startInfo, false, CancellationToken.None));
                Assert.Equal("The Sunder App is running inside a Windows job that does not allow a durable Host process. Launch Sunder outside that job.", error.Message);
                Assert.False(File.Exists(scope.WindowsMarker));
                Assert.True(await launcher.TryStopAsync(new HostServiceLaunchReceipt("windows-job", "sunder-host"), CancellationToken.None));
                return;
            }
            var receipt = await launcher.ReconcileAndLaunchAsync(startInfo, false, CancellationToken.None);
            Assert.True(File.Exists(scope.WindowsMarker));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            HostServiceObservation observation;
            do
            {
                observation = await launcher.ObserveAsync(receipt, timeout.Token);
                if (!observation.IsTerminal)
                {
                    await Task.Delay(10);
                }
            } while (!observation.IsTerminal);

            Assert.Equal(HostServiceState.Failed, observation.State);
            Assert.Equal(23, observation.ExitCode);
            Assert.Equal(receipt.ProcessId, observation.ProcessId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool CurrentJobProhibitsBreakaway()
    {
        Assert.True(IsProcessInJob(new IntPtr(-1), IntPtr.Zero, out var inJob));
        if (!inJob) return false;
        Assert.True(QueryInformationJobObject(IntPtr.Zero, 2, out var limits,
            (uint)Marshal.SizeOf<WindowsJobBasicLimits>(), out _));
        return (limits.LimitFlags & (0x800u | 0x1000u)) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsJobBasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int informationClass,
        out WindowsJobBasicLimits information, uint length, out uint returnLength);

    [UnixFact]
    public async Task HostServiceCommandRunner_ReturnsBoundedSanitizedOutputAndExitCode()
    {
        var runner = new HostServiceCommandRunner(maxCapturedCharacters: 64);

        var result = await runner.RunAsync(
            "/bin/sh",
            [
                "-c",
                "printf '{\"accessToken\":\"stdout-secret\"}\\nabcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789'; "
                + "printf 'password=stderr-secret\\nabcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789' >&2; exit 7",
            ],
            TimeSpan.FromSeconds(5));

        Assert.Equal(7, result.ExitCode);
        Assert.True(result.StandardOutputTruncated);
        Assert.True(result.StandardErrorTruncated);
        Assert.True(result.StandardOutput.Length <= 64);
        Assert.True(result.StandardError.Length <= 64);
        Assert.Contains("accessToken\":[redacted]", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("password=[redacted]", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("stdout-secret", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("stderr-secret", result.StandardError, StringComparison.Ordinal);
    }

    [UnixFact]
    public async Task HostServiceCommandRunner_TimeoutTerminatesChildProcess()
    {
        var runner = new HostServiceCommandRunner();
        var started = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() => runner.RunAsync(
            "/bin/sh",
            ["-c", "sleep 30"],
            TimeSpan.FromMilliseconds(100)));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
    }

    [UnixFact]
    public async Task DirectLauncher_ObservesTerminalProcessExit()
    {
        using var launcher = new DirectRuntimeLauncher();
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exit 23");

        var receipt = await launcher.ReconcileAndLaunchAsync(
            startInfo,
            replaceExisting: false,
            CancellationToken.None);
        HostServiceObservation observation;
        do
        {
            observation = await launcher.ObserveAsync(receipt, CancellationToken.None);
            if (!observation.IsTerminal)
            {
                await Task.Delay(10);
            }
        } while (!observation.IsTerminal);

        Assert.Equal("direct", receipt.Backend);
        Assert.NotNull(receipt.ProcessId);
        Assert.Equal(HostServiceState.Failed, observation.State);
        Assert.Equal(receipt.ProcessId, observation.ProcessId);
        Assert.Equal(23, observation.ExitCode);
        Assert.Equal("process-exit", observation.Result);
    }

    [UnixFact]
    public async Task LauncherCommandCancellationTerminatesChildProcess()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var started = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RuntimeLauncherProcess.RunAsync(
            "/bin/sh",
            ["-c", "sleep 30"],
            cancellation.Token));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
    }

    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxDetachedFallback_HelperExitLeavesServiceReachable()
    {
        Assert.True(File.Exists("/bin/sh"), "Required Linux fixture executable is missing: /bin/sh");
        Assert.True(
            File.Exists("/usr/bin/setsid") || File.Exists("/bin/setsid"),
            "Required Linux fixture executable is missing: setsid");
        var python = new[] { "/usr/bin/python3", "/usr/local/bin/python3" }.FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrWhiteSpace(python), "Required Linux fixture executable is missing: python3");

        var root = Path.Combine(Path.GetTempPath(), "sunder-detached-launcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var pidPath = Path.Combine(root, "server.pid");
        var port = ReservePort();
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("\"$1\" -m http.server \"$2\" --bind 127.0.0.1 >/dev/null 2>&1 & printf '%s' \"$!\" > \"$3\"");
        startInfo.ArgumentList.Add("sunder-runtime-parent-helper");
        startInfo.ArgumentList.Add(python!);
        startInfo.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(pidPath);
        using var launcher = new UnixDetachedRuntimeLauncher(Path.Combine(root, "launcher.json"));
        try
        {
            var receipt = await launcher.ReconcileAndLaunchAsync(
                startInfo,
                replaceExisting: false,
                CancellationToken.None);
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
            var reachable = false;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (!reachable && DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    using var response = await client.GetAsync($"http://127.0.0.1:{port}/");
                    reachable = response.StatusCode == HttpStatusCode.OK;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(50);
                }
                catch (TaskCanceledException)
                {
                    await Task.Delay(50);
                }
            }

            Assert.True(reachable, "Detached service was not reachable after its launching helper exited.");
            launcher.Dispose();
            using var cleanupLauncher = new UnixDetachedRuntimeLauncher(
                Path.Combine(root, "launcher.json"));
            Assert.True(await cleanupLauncher.TryStopAsync(receipt, CancellationToken.None));

            var childExited = false;
            var childExitDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (!childExited && DateTimeOffset.UtcNow < childExitDeadline)
            {
                if (!File.Exists(pidPath)
                    || !int.TryParse(await File.ReadAllTextAsync(pidPath), out var childProcessId))
                {
                    break;
                }
                try
                {
                    using var child = Process.GetProcessById(childProcessId);
                    childExited = child.HasExited;
                }
                catch (ArgumentException)
                {
                    childExited = true;
                }
                if (!childExited)
                {
                    await Task.Delay(50);
                }
            }
            Assert.True(childExited, "The detached child survived exact cross-instance cleanup.");
        }
        finally
        {
            if (File.Exists(pidPath)
                && int.TryParse(await File.ReadAllTextAsync(pidPath), out var processId))
            {
                try
                {
                    using var process = Process.GetProcessById(processId);
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                {
                }
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxDetachedFallback_RejectsOtherRootsBeforeLookingUpAProcess()
    {
        var scope = HostServiceScope.FromOverride(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))!;
        using var launcher = new LinuxSystemdRuntimeLauncher(
            (_, _, _) => throw new InvalidOperationException("Unexpected systemd lookup."), scope: scope);
        var other = new HostServiceLaunchReceipt("setsid", "sunder-host", 4242, Guid.NewGuid().ToString("N"));
        Assert.Equal(HostServiceState.Absent, (await launcher.ObserveAsync(other, CancellationToken.None)).State);
        Assert.False(await launcher.TryStopAsync(other, CancellationToken.None));
        Assert.False(Directory.Exists(scope.Root));
    }

    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public async Task LinuxDetachedFallback_ReconcilesAcrossLauncherInstances()
    {
        var sleep = new[] { "/usr/bin/sleep", "/bin/sleep" }.FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrWhiteSpace(sleep), "Required Linux fixture executable is missing: sleep");
        Assert.True(
            File.Exists("/usr/bin/setsid") || File.Exists("/bin/setsid"),
            "Required Linux fixture executable is missing: setsid");

        var root = Path.Combine(Path.GetTempPath(), "sunder-detached-launcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var scope = HostServiceScope.FromOverride(root)!;
        var startInfo = new ProcessStartInfo(sleep!)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("30");
        HostServiceLaunchReceipt? replacement = null;
        using var firstLauncher = new UnixDetachedRuntimeLauncher(scope.MarkerPath, scope.DetachedName);
        using var secondLauncher = new UnixDetachedRuntimeLauncher(scope.MarkerPath, scope.DetachedName);
        try
        {
            var first = await firstLauncher.ReconcileAndLaunchAsync(startInfo, false, CancellationToken.None);
            Assert.Equal(scope.DetachedName, first.ServiceName);
            Assert.True(File.Exists(scope.MarkerPath));
            firstLauncher.Dispose();
            var adopted = await secondLauncher.ReconcileAndLaunchAsync(startInfo, false, CancellationToken.None);
            replacement = await secondLauncher.ReconcileAndLaunchAsync(startInfo, true, CancellationToken.None);

            Assert.Equal(first.ProcessId, adopted.ProcessId);
            Assert.Equal(first.InstanceId, adopted.InstanceId);
            Assert.NotEqual(first.ProcessId, replacement.ProcessId);
        }
        finally
        {
            if (replacement is not null)
            {
                await secondLauncher.TryStopAsync(replacement, CancellationToken.None);
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static int ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static HostServiceCommandResult CommandResult(
        int exitCode = 0,
        string standardOutput = "",
        string standardError = "")
        => new(exitCode, standardOutput, standardError, false, false);

    private static HostServiceCommandResult LaunchdPrintResult(bool loaded)
        => loaded
            ? CommandResult()
            : CommandResult(3, standardError: "Could not find service in domain");

    private static string SystemdState(
        string activeState = "active",
        string result = "success",
        int processId = 4242,
        int execMainCode = 1,
        int execMainStatus = 0,
        bool transient = true,
        string generation = "test-generation")
        => $"LoadState=loaded\nActiveState={activeState}\nSubState=running\nMainPID={processId}\n"
           + $"Result={result}\nExecMainCode={execMainCode}\nExecMainStatus={execMainStatus}\n"
           + $"InvocationID=test-invocation\nTransient={(transient ? "yes" : "no")}\n"
           + $"Description=Sunder current-user Host {generation}\n";

    private static ProcessStartInfo CreateLinuxStartInfo()
    {
        // Commands are faked, but the launcher validates paths on the test host.
        var directory = Path.Combine(Path.GetTempPath(), "sunder-systemd-fixture");
        var startInfo = new ProcessStartInfo(Path.Combine(directory, "Sunder.Host.Supervisor"))
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add("http://127.0.0.1:5275");
        return startInfo;
    }

    private static ProcessStartInfo CreateMacStartInfo(string root)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(root, "Sunder.Runtime.Host"))
        {
            WorkingDirectory = root,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add("http://127.0.0.1:5275");
        startInfo.Environment["SUNDER_RUNTIME_CONNECTION_FILE"] = Path.Combine(root, "runtime", "connection.json");
        return startInfo;
    }

    private sealed class RecordingHostServiceManager(HostServiceLaunchReceipt receipt)
        : IHostServiceManager
    {
        public int LaunchCount { get; private set; }

        public Task<HostServiceLaunchReceipt> ReconcileAndLaunchAsync(
            ProcessStartInfo startInfo,
            bool replaceExisting,
            CancellationToken cancellationToken)
        {
            LaunchCount++;
            return Task.FromResult(receipt);
        }

        public Task<HostServiceObservation> ObserveAsync(
            HostServiceLaunchReceipt launchReceipt,
            CancellationToken cancellationToken)
            => Task.FromResult(HostServiceObservation.Unknown(launchReceipt.ProcessId));

        public Task<bool> TryStopAsync(
            HostServiceLaunchReceipt launchReceipt,
            CancellationToken cancellationToken)
            => Task.FromResult(false);
    }
}
