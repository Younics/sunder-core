using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Sunder.App.Services;

// A second state directory can be active in the same login session. The
// service manager must never reconcile its launcher against the user's Host.
internal sealed class HostServiceScope
{
    private HostServiceScope(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var identity = OperatingSystem.IsWindows() ? Root.ToUpperInvariant() : Root;
        Id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }

    public string Root { get; }
    public string Id { get; }
    public string LaunchLabel => $"dev.sunder.host.{Id}";
    public string LaunchAgentPath => Path.Combine(Root, "launchd", $"{LaunchLabel}.plist");
    public string DetachedName => $"sunder-host-{Id}";
    public string Unit => $"{DetachedName}.service";
    public string MarkerPath => Path.Combine(Root, "launcher", "detached.json");
    public string WindowsJob => $@"Local\Younics.Sunder.Host.{Id}";
    public string WindowsMutex => WindowsJob + ".Launch";
    public string WindowsMarker => Path.Combine(Root, "launcher", $"windows-{Id}.json");

    internal static HostServiceScope? Current => FromOverride(Environment.GetEnvironmentVariable("SUNDER_HOST_STATE_ROOT"));
    internal static HostServiceScope? FromOverride(string? root)
        => string.IsNullOrWhiteSpace(root) ? null : new HostServiceScope(root);
}

internal static class RuntimePersistentLauncher
{
    public static IHostServiceManager Create() => Create(HostServiceScope.Current);

    internal static IHostServiceManager Create(HostServiceScope? scope)
    {
        if (OperatingSystem.IsMacOS())
        {
            return new MacOsSessionRuntimeLauncher(launchAgentPath: scope?.LaunchAgentPath, label: scope?.LaunchLabel);
        }
        if (OperatingSystem.IsLinux())
        {
            return new LinuxSystemdRuntimeLauncher(scope: scope);
        }
        if (OperatingSystem.IsWindows())
        {
            // Replacement drains the entire durable job. An explicitly isolated
            // Host must never adopt or stop another installation's processes.
            return new WindowsBreakawayRuntimeLauncher(scope?.WindowsMarker, scope?.WindowsJob, scope?.WindowsMutex);
        }

        return new DirectRuntimeLauncher();
    }
}

internal abstract class RuntimePersistentLauncherBase : IHostServiceManager, IDisposable
{
    public abstract Task<HostServiceLaunchReceipt> ReconcileAndLaunchAsync(
        ProcessStartInfo startInfo,
        bool replaceExisting,
        CancellationToken cancellationToken);

    public abstract Task<HostServiceObservation> ObserveAsync(
        HostServiceLaunchReceipt receipt,
        CancellationToken cancellationToken);

    public abstract Task<bool> TryStopAsync(
        HostServiceLaunchReceipt receipt,
        CancellationToken cancellationToken);

    public virtual void Dispose()
    {
    }
}

internal sealed class DirectRuntimeLauncher : RuntimePersistentLauncherBase
{
    private readonly ConcurrentDictionary<int, Process> _processes = new();

    public override Task<HostServiceLaunchReceipt> ReconcileAndLaunchAsync(
        ProcessStartInfo startInfo,
        bool replaceExisting,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeLauncherProcess.SanitizeServiceEnvironment(startInfo);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Process.Start returned null.");
        if (!_processes.TryAdd(process.Id, process))
        {
            process.Dispose();
            throw new InvalidOperationException("The direct Host process could not be tracked.");
        }

        return Task.FromResult(new HostServiceLaunchReceipt("direct", "sunder-host", process.Id));
    }

    public override Task<HostServiceObservation> ObserveAsync(
        HostServiceLaunchReceipt receipt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (receipt.ProcessId is not { } processId)
        {
            return Task.FromResult(HostServiceObservation.Unknown());
        }
        if (!_processes.TryGetValue(processId, out var process))
        {
            return Task.FromResult(new HostServiceObservation(
                HostServiceState.Absent,
                processId,
                result: "process-not-found"));
        }

        if (!process.HasExited)
        {
            return Task.FromResult(new HostServiceObservation(HostServiceState.Running, processId));
        }

        var exitCode = process.ExitCode;
        if (_processes.TryRemove(processId, out var completedProcess))
        {
            completedProcess.Dispose();
        }
        return Task.FromResult(new HostServiceObservation(
            exitCode == 0 ? HostServiceState.Stopped : HostServiceState.Failed,
            processId,
            exitCode,
            result: "process-exit",
            safeDetail: "The Host process exited before its Runtime connection became ready."));
    }

    public override async Task<bool> TryStopAsync(
        HostServiceLaunchReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (receipt.ProcessId is not { } processId
            || !_processes.TryGetValue(processId, out var process))
        {
            return false;
        }
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (_processes.TryRemove(processId, out var completed))
        {
            completed.Dispose();
        }
        return true;
    }

    public override void Dispose()
    {
        foreach (var pair in _processes)
        {
            if (_processes.TryRemove(pair.Key, out var process))
            {
                process.Dispose();
            }
        }
    }
}

internal static class RuntimeLauncherProcess
{
    private static readonly HostServiceCommandRunner CommandRunner = new();
    private static readonly HashSet<string> ExplicitEnvironmentVariables = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "SUNDER_RUNTIME_CONNECTION_FILE",
        Sunder.Companions.CompanionOrigin.Variable,
        Sunder.Package.Hosting.RegistryBrowse.OriginVariable,
        "SUNDER_HOST_RUNTIME_PATH",
        "SUNDER_HOST_STATE_ROOT",
        "SUNDER_RUNTIME_STATE_ROOT",
        "SUNDER_RUNTIME_DEVELOPMENT_RELEASE_KEY_ID",
        "SUNDER_RUNTIME_DEVELOPMENT_RELEASE_PUBLIC_KEY_BASE64",
        "SUNDER_RUNTIME_DEVELOPMENT_TRUST_GENERATION",
        "SUNDER_RUNTIME_DEVELOPMENT_ALLOW_INSECURE_LOOPBACK_REGISTRY",
        RuntimeResourcePolicyEnvironment.PolicyFilePathVariable,
        "DOTNET_ENVIRONMENT",
        "ASPNETCORE_ENVIRONMENT",
        "DOTNET_ROOT",
        "PATH",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "XDG_DATA_HOME",
        "XDG_CONFIG_HOME",
        "XDG_CACHE_HOME",
    };
    private static readonly HashSet<string> SafeInheritedEnvironmentVariables = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "HOME",
        "USER",
        "LOGNAME",
        "TMPDIR",
        "TMP",
        "TEMP",
        "LANG",
        "LC_ALL",
        "TZ",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "XDG_RUNTIME_DIR",
        "SystemRoot",
        "WINDIR",
        "ComSpec",
        "USERPROFILE",
        "LOCALAPPDATA",
        "APPDATA",
        "PROGRAMDATA",
        "PROGRAMFILES",
        "PROGRAMFILES(X86)",
        "COMMONPROGRAMFILES",
        "COMMONPROGRAMFILES(X86)",
        "PATHEXT",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
    };

    public static IEnumerable<KeyValuePair<string, string>> GetExplicitEnvironment(ProcessStartInfo startInfo)
        => startInfo.Environment
            .Where(pair => pair.Value is not null && ExplicitEnvironmentVariables.Contains(pair.Key))
            .Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value!));

    public static IEnumerable<KeyValuePair<string, string>> GetServiceEnvironment(ProcessStartInfo startInfo)
        => startInfo.Environment
            .Where(pair => pair.Value is not null
                           && (ExplicitEnvironmentVariables.Contains(pair.Key)
                               || SafeInheritedEnvironmentVariables.Contains(pair.Key)
                               || pair.Key.StartsWith("LC_", StringComparison.OrdinalIgnoreCase)))
            .Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value!));

    public static void SanitizeServiceEnvironment(ProcessStartInfo startInfo)
    {
        var environment = GetServiceEnvironment(startInfo).ToArray();
        startInfo.Environment.Clear();
        foreach (var pair in environment)
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }
    }

    public static string ResolveExecutable(string fileName)
    {
        if (Path.IsPathFullyQualified(fileName))
        {
            return fileName;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = OperatingSystem.IsWindows()
                         && string.IsNullOrEmpty(Path.GetExtension(fileName))
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.GetFullPath(Path.Combine(directory, fileName + extension));
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return fileName;
    }

    public static async Task RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool throwOnFailure = true)
    {
        var result = await RunResultAsync(fileName, arguments, cancellationToken).ConfigureAwait(false);
        if (throwOnFailure && result.ExitCode != 0)
        {
            var diagnostic = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput
                : result.StandardError;
            throw new InvalidOperationException(
                $"Host service command '{HostServiceDiagnostics.SanitizeCommandName(fileName)}' exited with code {result.ExitCode}"
                + (string.IsNullOrWhiteSpace(diagnostic) ? "." : $": {diagnostic.Trim()}"));
        }
    }

    public static Task<HostServiceCommandResult> RunResultAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
        => CommandRunner.RunAsync(fileName, arguments, cancellationToken);
}
