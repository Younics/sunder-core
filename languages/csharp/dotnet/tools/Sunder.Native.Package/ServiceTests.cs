using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Sunder.Package.Hosting;

namespace Sunder.Native.Package;

// Exercise the compiled service through real Worker pipes in a throwaway
// workspace. This peer has no connection to the user's Host or its secrets.
internal static class ServiceTests
{
    private sealed record Case(string Service, string Method, JsonElement Request, JsonElement Expected);
    private sealed record Check(Case Case, Service Service, string Label);
    private sealed class Limits : IWorkerFrameLimits
    {
        public int MaximumHeaderBytes => 64;
        public int MaximumFrameBytes => (1 << 20) + 65536;
        public int MaximumMessageDepth => 24;
    }

    private static readonly WorkerFrameProtocol<Limits> Frames = new("Worker",
        (message, inner) => new InvalidDataException(message, inner), (body, _, _) =>
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("type", out _))
                throw new InvalidDataException("Expected a Worker response.");
        }, requireFiniteNumbers: true);
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static List<Check> Load(NativeProject project)
    {
        var root = project.File("tests");
        GeneratedOutputPathSafety.EnsureRegularDirectory(root, "Worker tests");
        var checks = new List<Check>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json").Order(StringComparer.Ordinal))
        {
            var cases = Json.Read<Case[]>(path);
            if (cases.Length == 0) throw new InvalidDataException($"No test cases in {path}.");
            foreach (var item in cases)
            {
                if (checks.Count == 1024) throw new InvalidDataException("Expected at most 1024 Worker tests.");
                var label = $"{Path.GetFileName(path)}: {item.Service}.{item.Method} (case {checks.Count + 1})";
                var service = project.Services.SingleOrDefault(s => s.Name == item.Service);
                var method = service?.Descriptor.Services.Single().Methods.SingleOrDefault(m => m.MethodId == item.Method);
                if (service is null || method is null) throw new InvalidDataException($"{label}: no such method.");
                if (!service.Descriptor.IsValid(method.RequestSchemaReference, item.Request, out var error) ||
                    !service.Descriptor.IsValid(method.OutputSchemaReference, item.Expected, out error))
                    throw new InvalidDataException($"{label}: {error}");
                checks.Add(new(item, service, label));
            }
        }
        if (checks.Count == 0) throw new InvalidDataException("Add Worker cases under tests/*.json.");
        return checks;
    }

    internal static async Task<int> RunAsync(NativeProject project, byte[] worker, CancellationToken token)
    {
        var checks = Load(project);
        var root = Directory.CreateTempSubdirectory("sunder-test-");
        try
        {
            var content = root.CreateSubdirectory("content").FullName;
            var temporary = root.CreateSubdirectory("tmp");
            temporary.CreateSubdirectory("payload");
            temporary.CreateSubdirectory("rpc-content");
            var workspace = root.CreateSubdirectory("workspace").FullName;
            var executable = Path.Combine(content, Path.GetFileName(NativeWorkerProfile.EntryPoint(Tool.Rid)));
            await File.WriteAllBytesAsync(executable, worker, token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = content, UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            const string protocol = "sunder.worker.v2", sessionId = "sunder-native-tests";
            var activationId = Guid.NewGuid().ToString("N");
            var packageId = project.Package.Id;
            var packageVersion = project.Package.Version;
            var env = start.Environment;
            env.Clear();
            if (OperatingSystem.IsWindows()) env["SystemRoot"] = env["WINDIR"] = Environment.GetEnvironmentVariable("SystemRoot");
            env["TEMP"] = env["TMP"] = env["TMPDIR"] = env["SUNDER_WORKER_TEMP_ROOT"] = temporary.FullName;
            env["SUNDER_PACKAGE_CONTENT_ROOT"] = content;
            env["SUNDER_WORKER_PROTOCOL"] = protocol;
            env["SUNDER_ACTIVATION_ID"] = activationId;
            env["SUNDER_SESSION_ID"] = sessionId;
            env["SUNDER_PACKAGE_ID"] = packageId;
            env["SUNDER_PACKAGE_VERSION"] = packageVersion;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var process = Process.Start(start) ?? throw new IOException("Could not start the test Worker.");
            using var registration = timeout.Token.Register(Kill);
            void Kill()
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            var readErrors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var limits = new Limits();
            async Task Expect(object request, object response, string label)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Wire);
                var stdin = process.StandardInput.BaseStream;
                await stdin.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"), timeout.Token);
                await stdin.WriteAsync(bytes, timeout.Token);
                await stdin.FlushAsync(timeout.Token);
                using var result = await Frames.ReadAsync(process.StandardOutput.BaseStream, limits, timeout.Token);
                if (!JsonElement.DeepEquals(result.RootElement, JsonSerializer.SerializeToElement(response, Wire)))
                    throw new InvalidDataException($"{label}: unexpected Worker reply.");
            }

            try
            {
                var resourceProfile = new
                {
                    version = 1, rpcValueBytes = 1 << 20, valueDepth = 16, valueNodes = 16384, objectMembers = 256,
                    inlineDecodedBytes = 16384, contentReferenceBytes = 1 << 20,
                };
                var resourceProfileHash = Json.Hash(Json.Bytes(resourceProfile));
                var challenge = Guid.NewGuid().ToString("N");
                var providers = project.Services.OrderBy(s => s.Provider, StringComparer.Ordinal).Select(s => s.Registration).ToArray();
                await Expect(new
                {
                    type = "host.hello", protocol, protocolVersion = 2, challenge, activationId, sessionId,
                    packageId, packageVersion, providers, resourceProfile, resourceProfileHash,
                }, new
                {
                    type = "worker.ready", protocol, protocolVersion = 2, challenge, activationId, sessionId,
                    packageId, packageVersion, resourceProfileHash, contributions = new
                    {
                        settingsSchema = (object?)null, storageMigrations = Array.Empty<object>(), callbackHandlers = Array.Empty<string>(),
                        authHandler = false, rpcProviders = providers, candidateLifecycle = false,
                        generationLifecycle = false, migrationPreparationLifecycle = true,
                    },
                }, "Worker registration");
                await Expect(new { type = "host.start-candidate" }, new { type = "worker.candidate-started" }, "Start");
                await Expect(new { type = "host.commit-generation", activationId, sessionGeneration = 1 },
                    new { type = "worker.generation-committed", activationId, sessionGeneration = 1 }, "Commit");
                await Expect(new { type = "host.activate", sessionGeneration = 1, workspaceRootPath = workspace },
                    new { type = "worker.activated", sessionGeneration = 1 }, "Activation");
                foreach (var (test, service, label) in checks)
                {
                    var id = Guid.NewGuid().ToString("N");
                    var descriptor = service.Descriptor;
                    var provider = new
                    {
                        packageId, packageVersion, providerId = service.Provider, descriptor.ContractId, contractVersion = descriptor.Version,
                        descriptorSha256 = descriptor.Sha256, descriptor.AbiSha256, activationId, activationEpoch = 1,
                        sessionGeneration = 1, endpointReference = "local", catalogRevision = 1, state = "active", faultCode = (string?)null,
                    };
                    await Expect(new
                    {
                        type = "host.invoke", id, kind = "unary", provider.providerId, serviceId = test.Service,
                        methodId = test.Method, test.Request, context = new
                        {
                            callerPackageId = packageId, callerPackageVersion = packageVersion, callDepth = 1,
                            deadlineUtc = DateTimeOffset.MaxValue.ToString("O"), provider,
                        },
                    }, new { type = "worker.result", id, value = test.Expected }, label);
                }
                const string shutdownId = "done";
                await Expect(new { type = "host.shutdown", shutdownId, reason = "test-complete" },
                    new { type = "worker.shutdown-ack", shutdownId }, "Shutdown");
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                await readErrors;
                if (process.ExitCode != 0 || await process.StandardOutput.BaseStream.ReadAsync(new byte[1], timeout.Token) != 0)
                    throw new InvalidDataException("The Worker did not exit cleanly.");
                return checks.Count;
            }
            catch (Exception) when (timeout.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("Worker tests exceeded 60 seconds.");
            }
            finally
            {
                if (!process.HasExited) Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        finally { SunderArchiveFileSystem.TryDeleteDirectory(root.FullName); }
    }
}
