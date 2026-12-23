using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Sunder.Runtime.LocalState;
using Sunder.Sdk.Packaging;

namespace Sunder.Host.Guardian;

internal sealed record ExecutionRuntimeGuardianPayloadReportV1(
    int SchemaVersion,
    Guid Generation,
    int ProcessId,
    string ProcessBirthIdentity)
{
    public const int CurrentSchemaVersion = 2;
}

internal static class ExecutionRuntimeProcessGuardian
{
    internal const string InvocationArgument = "--execution-runtime-process-guardian-v1";
    internal const string WorkerProtocol = "sunder.worker.v2";

    private static Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (args is [UnixWorkerChannel.ServeArgument])
            {
                LinuxProcessDisplayName.Set("Sunder Guardian");
                using var channel = UnixWorkerChannel.TakeInherited();
                new UnixWorkerSupervisor(Environment.ProcessPath!).Serve(channel);
                return Task.FromResult(0);
            }
            if (args is [UnixWorkerChannel.LaunchArgument])
                return Task.FromResult(UnixWorkerLauncher.Run());
        }
        LinuxProcessDisplayName.Set("Sunder Guardian");
        return RunAsync(args);
    }

    private static async Task<int> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        if (arguments.Count < 6
            || !string.Equals(arguments[0], InvocationArgument, StringComparison.Ordinal)
            || !int.TryParse(arguments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parentProcessId)
            || parentProcessId <= 0
            || !Guid.TryParseExact(arguments[2], "N", out var generation)
            || generation == Guid.Empty
            || !Path.IsPathFullyQualified(arguments[3])
            || !Path.IsPathFullyQualified(arguments[4])
            || !int.TryParse(arguments[5], NumberStyles.None, CultureInfo.InvariantCulture, out var argumentCount)
            || argumentCount < 0
            || arguments.Count != 6 + argumentCount)
        {
            return 64;
        }

        var payloadReportPath = Path.GetFullPath(arguments[3]);
        var payloadExecutable = Path.GetFullPath(arguments[4]);
        if (!File.Exists(payloadExecutable))
        {
            return 66;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (UnixProcessGroups.CreateSession() != Environment.ProcessId)
            {
                return 70;
            }
        }
        else if (!OperatingSystem.IsWindows())
        {
            return 69;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parentMonitor = OperatingSystem.IsWindows()
            ? Task.CompletedTask
            : MonitorParentAsync(parentProcessId, lifetime.Token);
        var hostInput = Console.OpenStandardInput();
        var hostOutput = Console.OpenStandardOutput();
        var hostError = Console.OpenStandardError();
        Process? payload = null;
        try
        {
            if (!await ReadAuthorizationAsync(
                    hostInput,
                    generation,
                    cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = payloadExecutable,
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false,
                // The Windows guardian already owns a headless console. Inherit
                // it instead of allocating a second conhost for each Worker;
                // redirected IPC is unchanged. Keep the no-window fallback when
                // no parent console exists, and preserve non-Windows behavior.
                CreateNoWindow = !OperatingSystem.IsWindows() || GetConsoleCP() == 0,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // DOTNET_ROOT bootstraps only this Host-owned helper. Packages must
            // retain their sanitized environment and exact execution-runtime recipe.
            ExecutionRuntimeGuardianEnvironment.Clear(startInfo.Environment);
            for (var index = 0; index < argumentCount; index++)
            {
                startInfo.ArgumentList.Add(arguments[6 + index]);
            }
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) ConfigureUnixDisplay(startInfo);

            payload = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            if (!payload.Start())
            {
                return 71;
            }
            var payloadIdentity = ExecutionRuntimeProcessObservation.Capture(payload);
            await WritePayloadReportAsync(
                    payloadReportPath,
                    new ExecutionRuntimeGuardianPayloadReportV1(
                        ExecutionRuntimeGuardianPayloadReportV1.CurrentSchemaVersion,
                        generation,
                        payload.Id,
                        payloadIdentity.BirthIdentity),
                    cancellationToken)
                .ConfigureAwait(false);

            _ = ObserveAsync(PumpAsync(
                hostInput,
                payload.StandardInput.BaseStream,
                cancellationToken));
            var outputPump = PumpAsync(
                payload.StandardOutput.BaseStream,
                hostOutput,
                cancellationToken);
            var errorPump = PumpAsync(
                payload.StandardError.BaseStream,
                hostError,
                cancellationToken);

            await payload.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            payload.StandardInput.Close();
            if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                && UnixProcessGroups.HasMemberOtherThan(Environment.ProcessId, Environment.ProcessId))
            {
                UnixProcessGroups.Signal(Environment.ProcessId, UnixProcessGroups.SignalKill);
                Environment.FailFast("The execution-runtime payload exited while descendants remained in its process group.");
            }
            await Task.WhenAll(outputPump, errorPump).ConfigureAwait(false);
            return payload.ExitCode;
        }
        catch
        {
            if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                && (payload is { HasExited: false }
                    || UnixProcessGroups.HasMemberOtherThan(Environment.ProcessId, Environment.ProcessId)))
            {
                UnixProcessGroups.Signal(Environment.ProcessId, UnixProcessGroups.SignalKill);
                Environment.FailFast("The execution-runtime guardian could not terminate its failed process group.");
            }
            if (payload is { HasExited: false })
            {
                try
                {
                    payload.Kill(entireProcessTree: true);
                    await payload.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
            throw;
        }
        finally
        {
            lifetime.Cancel();
            await ObserveAsync(parentMonitor).ConfigureAwait(false);
            payload?.Dispose();
        }
    }

    internal static void ConfigureUnixDisplay(ProcessStartInfo worker, bool guardian = true)
    {
        if (!worker.Environment.TryGetValue("SUNDER_WORKER_PROTOCOL", out var protocol)
            || protocol != WorkerProtocol
            || !worker.Environment.TryGetValue("SUNDER_PACKAGE_ID", out var id)
            || !PackageId.TryParse(id, out var packageId)) return;

        if (guardian) MacOsProcessDisplay.Register($"Sunder Guardian ({packageId})");
        // Only decorate the two verified launch recipes after authorization.
        // Keep the installed executable, entry point and lease identity intact.
        if (Path.GetFileName(worker.FileName) == "dotnet" && worker.ArgumentList is ["exec", var entryPoint])
        {
            var hook = typeof(StartupHook).Assembly.Location;
            // ':' separates hooks on Unix. Never interpret part of a directory
            // name as a second assembly or resolve one from the package.
            if (Path.IsPathFullyQualified(hook) && !hook.Contains(Path.PathSeparator) && File.Exists(hook)
                && SupportsDisplayHook(entryPoint))
                worker.Environment[StartupHook.StartupHooks] = hook;
        }
        else if (Path.GetFileName(worker.FileName) == "node" && worker.ArgumentList.Count == 1)
        {
            worker.ArgumentList.Insert(0, "--title=" + StartupHook.WorkerName(packageId.ToString()));
        }
    }

    private static bool SupportsDisplayHook(string entryPoint)
    {
        // A disabled hook cannot remove DOTNET_STARTUP_HOOKS before package
        // code or its children run. Check both configs without modifying them.
        var dev = Path.ChangeExtension(entryPoint, ".runtimeconfig.dev.json");
        return AllowsHooks(Path.ChangeExtension(entryPoint, ".runtimeconfig.json"))
               && (!File.Exists(dev) || AllowsHooks(dev));

        static bool AllowsHooks(string path)
        {
            try
            {
                using var file = File.OpenRead(path);
                var length = file.Length;
                if (length is <= 0 or > 64 * 1024) return false;
                var bytes = new byte[(int)length];
                file.ReadExactly(bytes);
                var reader = new Utf8JsonReader(bytes);
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.PropertyName
                        && reader.ValueTextEquals("System.StartupHookProvider.IsSupported"u8)
                        && (!reader.Read() || reader.TokenType != JsonTokenType.True))
                        return false;
                }
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // Leave the normal launch and configuration diagnostics to dotnet.
                return false;
            }
        }
    }

    private static async Task<bool> ReadAuthorizationAsync(
        Stream input,
        Guid generation,
        CancellationToken cancellationToken)
    {
        var expected = generation.ToString("N");
        var bytes = new List<byte>(expected.Length);
        var singleByte = new byte[1];
        while (bytes.Count <= 64)
        {
            var read = await input.ReadAsync(singleByte, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            if (singleByte[0] == (byte)'\n')
            {
                var actual = Encoding.ASCII.GetString(bytes.ToArray());
                return string.Equals(actual, expected, StringComparison.Ordinal);
            }
            bytes.Add(singleByte[0]);
        }
        return false;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleCP();

    private static async Task MonitorParentAsync(
        int parentProcessId,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (UnixProcessGroups.GetParentProcessId() != parentProcessId)
            {
                UnixProcessGroups.Signal(Environment.ProcessId, UnixProcessGroups.SignalKill);
                return;
            }
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        await source.CopyToAsync(destination, 81920, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WritePayloadReportAsync(
        string path,
        ExecutionRuntimeGuardianPayloadReportV1 report,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                        stream,
                        report,
                        JsonSerializerOptions.Web,
                        cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
