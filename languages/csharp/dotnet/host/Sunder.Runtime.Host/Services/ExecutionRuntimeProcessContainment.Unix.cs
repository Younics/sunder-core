using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Sunder.Host.Guardian;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class SystemExecutionRuntimeProcessContainmentController
{
    private static readonly Lock ChannelGate = new();
    private static SafeFileHandle? _channel;
    private static Process? _standalone;
    private readonly SafeFileHandle? _injectedChannel;

    internal SystemExecutionRuntimeProcessContainmentController(
        IExecutionRuntimeProcessController processes, SafeFileHandle channel) : this(processes)
        => _injectedChannel = channel;

    internal static void InitializeSupervision()
    {
        if (!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(UnixWorkerChannel.Variable) is not null)
            _channel = UnixWorkerChannel.TakeInherited();
    }

    // Standalone development hosts have no Supervisor. Give them one common
    // child owner, with the same protocol and lifetime as the managed service.
    private static SafeFileHandle GetChannel()
    {
        if (_standalone is { HasExited: true })
        {
            _standalone.Dispose();
            _standalone = null;
            _channel?.Dispose();
            _channel = null;
        }
        if (_channel is not null) return _channel;
        var start = new ProcessStartInfo(GetGuardianExecutablePath())
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            ArgumentList = { UnixWorkerChannel.ServeArgument },
        };
        start.Environment.Clear();
        ExecutionRuntimeGuardianEnvironment.Configure(start.Environment, RuntimeEnvironment.GetRuntimeDirectory());
        var (local, remote) = UnixWorkerChannel.Pair();
        try
        {
            _standalone = UnixWorkerSupervisor.StartWithChannel(start, remote);
            return _channel = local;
        }
        catch
        {
            remote.Dispose();
            local.Dispose();
            throw;
        }
    }

    private async Task<IExecutionRuntimePendingContainedProcess> StartUnixWorkerAsync(
        Guid generation, ProcessStartInfo start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(start.WorkingDirectory))
            throw new DirectoryNotFoundException("Worker working directory is unavailable.");
        // Freeze the approved launch inputs before yielding. The caller owns
        // ProcessStartInfo and may reuse it while the gate is pending.
        ExecutionRuntimeGuardianEnvironment.Clear(start.Environment);
        ExecutionRuntimeProcessGuardian.ConfigureUnixDisplay(start, guardian: false);
        var recipe = new UnixWorkerLauncher.Recipe(start.FileName, start.WorkingDirectory,
            start.ArgumentList.ToArray(), start.Environment.Where(pair => pair.Value is not null)
                .Select(pair => $"{pair.Key}={pair.Value}").ToArray());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(LaunchTimeout);
        var streams = new NetworkStream[UnixWorkerChannel.Count];
        var remote = new SafeFileHandle[streams.Length];
        Process? process = null;
        try
        {
            for (var index = 0; index < streams.Length; index++)
            {
                var (local, peer) = UnixWorkerChannel.Pair();
                remote[index] = peer;
                var handle = new SafeSocketHandle(local.DangerousGetHandle(), ownsHandle: true);
                local.SetHandleAsInvalid();
                streams[index] = new NetworkStream(new Socket(handle), ownsSocket: true);
            }
            lock (ChannelGate)
            {
                UnixWorkerChannel.Send(_injectedChannel ?? GetChannel(), remote.Select(fd => (int)fd.DangerousGetHandle()).ToArray());
            }
            // Keep the receiving ends referenced until recvmsg has installed
            // them. On Darwin, sockets referenced only by in-flight SCM_RIGHTS
            // can have their receive buffers flushed by Unix socket GC. The
            // lifetime endpoint is send-only and must report EOF on spawn failure.
            remote[UnixWorkerChannel.Lifetime].Dispose();
            var id = new byte[sizeof(int)];
            await streams[UnixWorkerChannel.Lifetime].ReadExactlyAsync(id, deadline.Token).ConfigureAwait(false);
            foreach (var peer in remote) peer.Dispose();
            var pid = BitConverter.ToInt32(id);
            await streams[UnixWorkerChannel.Control].ReadExactlyAsync(id, deadline.Token).ConfigureAwait(false);
            if (pid < 2 || pid != BitConverter.ToInt32(id))
                throw new InvalidDataException("The Worker gate does not match the Supervisor's child PID.");
            process = Process.GetProcessById(pid);
            var observation = processes.Observe(process);
            if (UnixProcessGroups.GetProcessGroupId(process.Id) != process.Id
                || observation.ExecutablePath != GetGuardianExecutablePath())
                throw new InvalidDataException("The Worker launch gate does not match the bundled launcher.");
            return new UnixWorker(this, generation, recipe, observation, process, streams);
        }
        catch
        {
            foreach (var peer in remote) peer?.Dispose();
            foreach (var stream in streams) stream?.Dispose();
            process?.Dispose();
            throw;
        }
    }

    private sealed class UnixWorker(
        SystemExecutionRuntimeProcessContainmentController controller, Guid generation,
        UnixWorkerLauncher.Recipe recipe, ExecutionRuntimeProcessObservation initial, Process process,
        NetworkStream[] streams) : IExecutionRuntimePendingContainedProcess, IExecutionRuntimeContainedProcess
    {
        private readonly Lock _gate = new();
        private Task? _termination;
        private UnixWorkerLauncher.Recipe? _pendingRecipe = recipe;
        private string? _submittedPath;
        public bool PreservesProcessIdentity => true;
        public string Kind => UnixProcessGroupKind;
        public string Identity => initial.ProcessId.ToString(CultureInfo.InvariantCulture);
        public ExecutionRuntimeProcessObservation ContainmentProcess => initial;
        public Process Process => process;
        public Stream StandardInput => streams[0];
        public Stream StandardOutput => streams[1];
        public Stream StandardError => streams[2];

        public async Task<IExecutionRuntimeContainedProcess> AuthorizePayloadAsync(CancellationToken cancellationToken)
        {
            var launch = Interlocked.Exchange(ref _pendingRecipe, null)
                ?? throw new InvalidOperationException("The Worker launch is no longer pending.");
            using var control = streams[UnixWorkerChannel.Control];
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(LaunchTimeout);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(launch);
            if (bytes.Length > UnixWorkerLauncher.MaximumRecipeBytes)
                throw new InvalidDataException("Worker launch recipe is too large.");
            if (streams[UnixWorkerChannel.Lifetime].Socket.Poll(0, SelectMode.SelectRead))
                throw new IOException("The Worker supervisor or launch gate exited before authorization.");
            await control.WriteAsync(BitConverter.GetBytes(bytes.Length), deadline.Token).ConfigureAwait(false);
            // A cancelled write can still have delivered the complete recipe.
            _submittedPath = launch.Path;
            await control.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
            var status = new byte[1];
            await control.ReadExactlyAsync(status, deadline.Token).ConfigureAwait(false);
            if (status[0] != 1 || await control.ReadAsync(status, deadline.Token).ConfigureAwait(false) != 0)
                throw new IOException("The Worker launch gate could not execute the selected runtime.");
            process.Refresh();
            var worker = ExecutionRuntimeProcessObservation.Capture(process);
            if (worker.BirthIdentity != initial.BirthIdentity || worker.ExecutablePath != launch.Path
                || UnixProcessGroups.GetProcessGroupId(process.Id) != initial.ProcessId)
                throw new InvalidDataException("The Worker does not match its exact launch identity.");
            return this;
        }

        public async Task WaitForPayloadExitAsync()
        {
            try
            {
                await streams[UnixWorkerChannel.Lifetime].ReadAsync(new byte[1]).ConfigureAwait(false);
            }
            finally
            {
                // A crashed supervisor also closes this descriptor. Retire only
                // the original, independently verified group in that case.
                if (!process.HasExited)
                    await TerminateAndDrainAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        public Task TerminateAndDrainAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_termination is null || _termination.IsFaulted) _termination = TerminateAsync();
                return _termination;
            }
        }

        private async Task TerminateAsync()
        {
            Interlocked.Exchange(ref _pendingRecipe, null);
            streams[UnixWorkerChannel.Control].Dispose();
            var submitted = _submittedPath;
            var owner = submitted is null ? initial : controller.ProbeWorker(initial, submitted);
            var lease = new ExecutionRuntimeProcessLeaseV1(ExecutionRuntimeProcessLeaseV1.CurrentSchemaVersion,
                generation.ToString("N"), generation, "containment.worker", "containment", generation,
                new string('a', 64), DateTimeOffset.UtcNow, ContainmentGeneration: generation, ContainmentKind: Kind,
                ContainmentIdentity: Identity, ContainmentProcessId: owner.ProcessId,
                ContainmentProcessBirthIdentity: owner.BirthIdentity, ContainmentProcessStartedAtUtc: owner.StartedAtUtc,
                ContainmentExecutablePath: owner.ExecutablePath);
            var execPath = owner.ExecutablePath == submitted ? null : submitted;
            if (!await controller.TerminateAndDrainCoreAsync(lease, CancellationToken.None, execPath).ConfigureAwait(false))
                throw new IOException("The Worker process group could not be drained.");
        }

        public ValueTask DisposeAsync()
        {
            foreach (var stream in streams) stream.Dispose();
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private ExecutionRuntimeProcessObservation ProbeWorker(ExecutionRuntimeProcessObservation initial, string worker)
        => processes.Probe(initial.ProcessId, initial.BirthIdentity, worker) == ExecutionRuntimeProcessProbe.Matching
            ? initial with { ExecutablePath = worker } : initial;
}
