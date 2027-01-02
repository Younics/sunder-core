using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Sunder.Core.TestSupport;
using Sunder.Host.Guardian;
using Sunder.Package.Projections;
using Sunder.Runtime.Host.Services;
using Sunder.Runtime.LocalState;
using Xunit;

namespace Sunder.Runtime.Host.Tests;

public sealed class ExecutionRuntimeProcessContainmentTests
{
    [UnixTheory]
    [Trait("Capability", "Process")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedOwner_RetiresOnlyItsChildrenAndNeverAuthorizesPendingLaunchOnLoss(bool loseRuntime)
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-shared-owner");
        await File.WriteAllTextAsync(scope.GetPath("mode.txt"), "containment-echo");
        var launcher = Path.Combine(AppContext.BaseDirectory, "Sunder.Host.Guardian");
        var start = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            ArgumentList = { UnixWorkerChannel.ServeArgument },
        };
        var (local, remote) = UnixWorkerChannel.Pair();
        using var connection = local;
        using var owner = UnixWorkerSupervisor.StartWithChannel(start, remote);
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController(), connection);
        Task<IExecutionRuntimePendingContainedProcess> LaunchAsync()
        {
            var worker = TestWorkerFixture.CreateProcessStartInfo(scope.RootPath);
            worker.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
            return controller.StartAsync(Guid.NewGuid().ToString("N"), Guid.NewGuid(), worker,
                scope.GetPath(Guid.NewGuid().ToString("N")), CancellationToken.None);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var launches = await Task.WhenAll(LaunchAsync(), LaunchAsync(), LaunchAsync()).WaitAsync(deadline.Token);
        await using var first = launches[0];
        await using var second = launches[1];
        await using var pending = launches[2];
        using var gate = Process.GetProcessById(pending.ContainmentProcess.ProcessId);
        try
        {
            var a = await first.AuthorizePayloadAsync(deadline.Token);
            var b = await second.AuthorizePayloadAsync(deadline.Token);
            Assert.Equal(first.ContainmentProcess.ProcessId, a.Process.Id);
            Assert.Equal(second.ContainmentProcess.ProcessId, b.Process.Id);
            Assert.NotEqual(first.Identity, second.Identity);
            Assert.Equal(b.Process.Id, UnixProcessGroups.GetProcessGroupId(b.Process.Id));
            var exit = b.WaitForPayloadExitAsync();
            await a.TerminateAndDrainAsync(deadline.Token);
            Assert.False(exit.IsCompleted);
            var bytes = "sibling"u8.ToArray();
            await b.StandardInput.WriteAsync(bytes, deadline.Token);
            var reply = new byte[bytes.Length];
            await b.StandardOutput.ReadExactlyAsync(reply, deadline.Token);
            Assert.Equal(bytes, reply);
            Assert.Equal(launcher, ExecutionRuntimeProcessObservation.Capture(gate).ExecutablePath);

            if (loseRuntime) connection.Dispose(); // same kernel EOF as Runtime death
            else owner.Kill();
            await owner.WaitForExitAsync(deadline.Token);
            if (!loseRuntime)
                await Assert.ThrowsAsync<IOException>(() => pending.AuthorizePayloadAsync(deadline.Token));
            await exit.WaitAsync(deadline.Token);
            await b.Process.WaitForExitAsync(deadline.Token);
            await gate.WaitForExitAsync(deadline.Token);
            Assert.True(UnixProcessGroups.IsAbsent(b.Process.Id));
        }
        finally
        {
            connection.Dispose();
            await Task.WhenAll(first.TerminateAndDrainAsync(), second.TerminateAndDrainAsync(),
                pending.TerminateAndDrainAsync()).WaitAsync(TimeSpan.FromSeconds(10));
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [UnixFact]
    [Trait("Capability", "Process")]
    public async Task Worker_RequiresMatchingSupervisorAndGateIdentitiesBeforeAuthorization()
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-worker-gate");
        var (local, remote) = UnixWorkerChannel.Pair();
        using var runtime = local;
        using var owner = remote;
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController(), runtime);
        var start = TestWorkerFixture.CreateProcessStartInfo(scope.RootPath);
        start.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var launching = controller.StartAsync(Guid.NewGuid().ToString("N"), Guid.NewGuid(), start,
            scope.GetPath("payload.report"), deadline.Token);
        var descriptors = new int[UnixWorkerChannel.Count];
        Assert.True(await Task.Run(() => UnixWorkerChannel.Receive(owner, descriptors)).WaitAsync(deadline.Token));
        try
        {
            Assert.True(UnixWorkerChannel.ReportChild(descriptors[UnixWorkerChannel.Lifetime], Environment.ProcessId));
            Assert.True(UnixWorkerChannel.ReportChild(descriptors[UnixWorkerChannel.Control], Environment.ProcessId + 1));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => launching);
            Assert.Contains("child PID", error.Message);
        }
        finally
        {
            foreach (var fd in descriptors) new SafeFileHandle(fd, ownsHandle: true).Dispose();
        }
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task Worker_CancelledAuthorizationDrainsThePendingProcessWithoutStartingThePayload()
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-worker-cancel");
        await File.WriteAllTextAsync(scope.GetPath("mode.txt"), "containment-child");
        var start = TestWorkerFixture.CreateProcessStartInfo(scope.RootPath);
        start.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        var controller = new SystemExecutionRuntimeProcessContainmentController(new SystemExecutionRuntimeProcessController());
        await using var pending = await controller.StartAsync(Guid.NewGuid().ToString("N"), Guid.NewGuid(), start,
            scope.GetPath("payload.report"), CancellationToken.None);
        using var gate = Process.GetProcessById(pending.ContainmentProcess.ProcessId);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pending.AuthorizePayloadAsync(cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.AuthorizePayloadAsync());
        await pending.TerminateAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await gate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(scope.GetPath("containment-child.pid")));
    }

    [UnixTheory]
    [Trait("Capability", "Process")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_ExecDuringTerminationRequiresFreshWorkerIdentity(bool loseIdentity)
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-worker-exec");
        await File.WriteAllTextAsync(scope.GetPath("mode.txt"), "containment-hang");
        var start = TestWorkerFixture.CreateProcessStartInfo(scope.RootPath);
        start.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        var processes = new ExecTransition(loseIdentity);
        var signals = 0;
        var controller = new SystemExecutionRuntimeProcessContainmentController(processes, (group, signal) =>
        {
            Assert.False(loseIdentity);
            Assert.Equal(processes.Gate.ProcessId, group);
            Assert.Equal(UnixProcessGroups.SignalKill, signal);
            Assert.Equal(1, ++signals);
            UnixProcessGroups.Signal(group, signal);
        });
        await using var pending = await controller.StartAsync(Guid.NewGuid().ToString("N"), Guid.NewGuid(), start,
            scope.GetPath("payload.report"), CancellationToken.None);
        var worker = await pending.AuthorizePayloadAsync();
        try
        {
            var drain = pending.TerminateAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (loseIdentity)
            {
                await Assert.ThrowsAsync<IOException>(() => drain);
                Assert.Equal(0, signals);
                Assert.False(worker.Process.HasExited);
            }
            else
            {
                await drain;
                Assert.Equal(1, signals);
                await worker.WaitForPayloadExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(UnixProcessGroups.IsAbsent(worker.Process.Id));
            }
        }
        finally
        {
            if (!worker.Process.HasExited) worker.Process.Kill();
            await worker.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class ExecTransition(bool loseIdentity) : IExecutionRuntimeProcessController
    {
        private readonly SystemExecutionRuntimeProcessController _system = new();
        private bool _gateObserved;
        internal ExecutionRuntimeProcessObservation Gate { get; private set; } = null!;

        public ExecutionRuntimeProcessObservation Observe(Process process)
            => Gate = _system.Observe(process);

        public ExecutionRuntimeProcessProbe Probe(int pid, string birth, string path)
        {
            // Replay the real pre-exec image until the controller checks the
            // group. At the final check exec has replaced it under the same PID.
            Assert.Equal(Gate.ProcessId, pid);
            Assert.Equal(Gate.BirthIdentity, birth);
            if (!_gateObserved)
            {
                if (path != Gate.ExecutablePath) return ExecutionRuntimeProcessProbe.AttachmentMismatch;
                _gateObserved = true;
                return ExecutionRuntimeProcessProbe.Matching;
            }
            return loseIdentity ? ExecutionRuntimeProcessProbe.BirthMismatch : _system.Probe(pid, birth, path);
        }
    }

    [WindowsFact]
    [Trait("Capability", "Process")]
    public async Task SuspendedWorker_RejectsAnotherJobAndDiesWithItsOwnLastJobHandle()
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-worker-jobs");
        await File.WriteAllTextAsync(scope.GetPath("mode.txt"), "containment-hang");
        var controller = new SystemExecutionRuntimeProcessContainmentController(new SystemExecutionRuntimeProcessController());
        Task<IExecutionRuntimePendingContainedProcess> LaunchAsync(string id)
        {
            var start = TestWorkerFixture.CreateProcessStartInfo(scope.RootPath);
            start.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
            return controller.StartAsync(id, Guid.NewGuid(), start, scope.GetPath(id), CancellationToken.None);
        }

        var leaseId = Guid.NewGuid().ToString("N");
        await using var first = await LaunchAsync(leaseId);
        await using var other = await LaunchAsync(Guid.NewGuid().ToString("N"));
        var root = first.ContainmentProcess;
        using var suspended = Process.GetProcessById(root.ProcessId);
        using var sibling = Process.GetProcessById(other.ContainmentProcess.ProcessId);
        var lease = new ExecutionRuntimeProcessLeaseV1(ExecutionRuntimeProcessLeaseV1.CurrentSchemaVersion,
            leaseId, Guid.NewGuid(), "containment.test", "test", Guid.NewGuid(), new string('a', 64),
            DateTimeOffset.UtcNow, ContainmentKind: first.Kind, ContainmentIdentity: first.Identity,
            ContainmentProcessId: root.ProcessId, ContainmentProcessBirthIdentity: root.BirthIdentity,
            ContainmentExecutablePath: root.ExecutablePath);
        Assert.Equal(ExecutionRuntimeContainmentProbe.Active, controller.Probe(lease));
        var wrongJob = lease with { ContainmentIdentity = other.Identity };
        Assert.Equal(ExecutionRuntimeContainmentProbe.IdentityMismatch, controller.Probe(wrongJob));
        Assert.False(await controller.TerminateAndDrainAsync(wrongJob, CancellationToken.None));
        await first.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await suspended.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(sibling.HasExited);
        await other.AuthorizePayloadAsync();
        await other.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await sibling.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [WindowsFact]
    public async Task PayloadReport_ReadsPublishedBytesWhileAtomicRenameHandleRemainsOpen()
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-guardian-report-rename");
        var temporary = scope.GetPath("payload.tmp");
        var published = scope.GetPath("payload.report");
        var report = new ExecutionRuntimeGuardianPayloadReportV1(
            ExecutionRuntimeGuardianPayloadReportV1.CurrentSchemaVersion, Guid.NewGuid(), 123, "exact-birth");
        await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(report, ExecutionRuntimeStore.JsonOptions));

        // Windows exposes the new name before the atomic mover closes its DELETE
        // handle. Retain that access deterministically instead of timing a race.
        using var moving = OpenRenameHandle(temporary, 0x00010000 /* DELETE */,
            FileShare.Read | FileShare.Write | FileShare.Delete, 0, FileMode.Open, 0, 0);
        if (moving.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        File.Move(temporary, published);

        Assert.Equal(report, await SystemExecutionRuntimeProcessContainmentController.ReadPayloadReportAsync(published, default));
        moving.Dispose();
        Assert.False(File.Exists(temporary));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(report, ExecutionRuntimeStore.JsonOptions), await File.ReadAllBytesAsync(published));

        using var writing = OpenRenameHandle(published, 0x40000000 /* GENERIC_WRITE */,
            FileShare.Read | FileShare.Write | FileShare.Delete, 0, FileMode.Open, 0, 0);
        if (writing.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        await Assert.ThrowsAsync<IOException>(() => SystemExecutionRuntimeProcessContainmentController.ReadPayloadReportAsync(published, default));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenRenameHandle(string path, uint access, FileShare share, nint security,
        FileMode creation, uint flags, nint template);

    [Fact]
    [Trait("Capability", "Process")]
    public async Task GuardianStartFailure_PreservesNativeErrorBeforeProcessAssociation()
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-guardian-start-failure");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(scope.GetPath("missing-working-directory"));
        var report = scope.GetPath("payload.report");
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController());

        var failure = await Assert.ThrowsAsync<Win32Exception>(() => controller.StartAsync(
            Guid.NewGuid().ToString("N"), Guid.NewGuid(), startInfo, report, CancellationToken.None));

        Assert.NotEqual(0, failure.NativeErrorCode);
        Assert.False(File.Exists(report));
        if (OperatingSystem.IsWindows())
        {
            var longPath = scope.GetPath(new string('a', 150), new string('b', 120));
            Directory.CreateDirectory(longPath);
            startInfo.WorkingDirectory = longPath;
            startInfo.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
            var rejected = await Assert.ThrowsAsync<Win32Exception>(() => controller.StartAsync(
                Guid.NewGuid().ToString("N"), Guid.NewGuid(), startInfo, report, CancellationToken.None));
            Assert.Equal(267, rejected.NativeErrorCode);
            Assert.Contains("shorter Runtime state path", rejected.Message);
            Assert.DoesNotContain(longPath, rejected.Message);
        }
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task PayloadIdentity_AllowsRecoveryWhenGuardianDiesFirst()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".sunder-runtime-containment-guardian-loss-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "mode.txt"), "containment-hang");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(root);
        var processes = new SystemExecutionRuntimeProcessController();
        var controller = new SystemExecutionRuntimeProcessContainmentController(processes);
        var leaseId = Guid.NewGuid().ToString("N");
        var generation = Guid.NewGuid();
        var reportPath = Path.Combine(root, "payload.report");
        IExecutionRuntimePendingContainedProcess? pending = null;
        try
        {
            pending = await controller.StartAsync(
                leaseId,
                generation,
                startInfo,
                reportPath,
                CancellationToken.None);
            var guardianPath = pending.ContainmentProcess.ExecutablePath;
            Assert.Equal(OperatingSystem.IsWindows() ? "Sunder.Host.Guardian.exe" : "Sunder.Host.Guardian",
                Path.GetFileName(guardianPath));
            if (OperatingSystem.IsWindows())
                Assert.Equal("Sunder Guardian", FileVersionInfo.GetVersionInfo(guardianPath).FileDescription);
            if (OperatingSystem.IsLinux())
                Assert.Equal("Sunder Guardian\n", await File.ReadAllTextAsync($"/proc/{pending.ContainmentProcess.ProcessId}/comm"));
            var contained = await pending.AuthorizePayloadAsync();
            var payload = processes.Observe(contained.Process);
            if (!OperatingSystem.IsWindows()) Assert.False(contained.Process.EnableRaisingEvents);
            var exited = contained.WaitForPayloadExitAsync();
            var now = DateTimeOffset.UtcNow;
            var lease = new ExecutionRuntimeProcessLeaseV1(
                ExecutionRuntimeProcessLeaseV1.CurrentSchemaVersion,
                leaseId,
                Guid.NewGuid(),
                "containment.test",
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid(),
                new string('a', 64),
                now,
                ProcessStartRequestedAtUtc: now,
                ContainmentGeneration: generation,
                ContainmentKind: pending.Kind,
                ContainmentIdentity: pending.Identity,
                ContainmentProcessId: pending.ContainmentProcess.ProcessId,
                ContainmentProcessBirthIdentity: pending.ContainmentProcess.BirthIdentity,
                ContainmentProcessStartedAtUtc: pending.ContainmentProcess.StartedAtUtc,
                ContainmentExecutablePath: pending.ContainmentProcess.ExecutablePath,
                ContainmentAttachedAtUtc: now,
                ProcessId: payload.ProcessId,
                ProcessBirthIdentity: payload.BirthIdentity,
                ProcessStartedAtUtc: payload.StartedAtUtc,
                ExecutablePath: payload.ExecutablePath,
                RuntimeRootPath: root,
                AttachedAtUtc: now);

            using (var guardian = Process.GetProcessById(pending.ContainmentProcess.ProcessId))
            {
                guardian.Kill();
                await guardian.WaitForExitAsync();
            }

            Assert.Equal(ExecutionRuntimeContainmentProbe.Active, controller.Probe(lease));
            Assert.False(exited.IsCompleted);
            Assert.True(await controller.TerminateAndDrainAsync(lease, CancellationToken.None));
            await exited.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(contained.Process.HasExited);
        }
        finally
        {
            if (pending is not null)
            {
                await pending.TerminateAndDrainAsync();
                await pending.DisposeAsync();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [UnixFact]
    public void UnixProcessGroupLookup_DoesNotCountPidZeroAsTheCaller()
    {
        Assert.True(UnixProcessGroups.GetProcessGroupId(Environment.ProcessId) > 0);
        Assert.Equal(-1, UnixProcessGroups.GetProcessGroupId(0));
    }

    [UnixTheory]
    [Trait("Capability", "Process")]
    [InlineData(1, true)]  // Darwin EPERM as the last verified member exits
    [InlineData(1, false)] // A live denied group must keep the original failure
    [InlineData(5, true)]  // EIO is not a terminal race
    public async Task DeniedGroupSignal_RequiresConfirmedMacOsRetirement(int errno, bool retire)
    {
        using var scope = TemporaryDirectoryScope.Create("sunder-guardian-signal-race");
        var failure = new Win32Exception(errno);
        var guardianId = 0;
        var calls = 0;
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController(), (groupId, signal) =>
            {
                Assert.Equal(guardianId, groupId);
                Assert.Equal(UnixProcessGroups.SignalKill, signal);
                Assert.Equal(1, ++calls);
                if (retire)
                {
                    // Fix the ordering at the syscall boundary, after real lease and
                    // group verification. This guardian has not launched a payload.
                    using var exiting = Process.GetProcessById(guardianId);
                    exiting.Kill();
                    Assert.True(exiting.WaitForExit(5000));
                }
                throw failure;
            });
        await using var pending = await controller.StartAsync(
            Guid.NewGuid().ToString("N"), Guid.NewGuid(), TestWorkerFixture.CreateProcessStartInfo(scope.RootPath),
            scope.GetPath("payload.report"), CancellationToken.None);
        guardianId = pending.ContainmentProcess.ProcessId;
        using var guardian = Process.GetProcessById(guardianId);
        try
        {
            if (OperatingSystem.IsMacOS() && errno == 1 && retire)
                await pending.TerminateAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            else
                Assert.Same(failure, await Assert.ThrowsAsync<Win32Exception>(() =>
                    pending.TerminateAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(5))));
            Assert.Equal(1, calls);
            Assert.Equal(retire, guardian.HasExited);
        }
        finally
        {
            if (!guardian.HasExited) guardian.Kill();
            await guardian.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [UnixFact]
    [Trait("Capability", "Process")]
    public async Task DetachedPayload_IsIdentityMismatchAndGroupIsNotSignaled()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".sunder-runtime-containment-detach-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "mode.txt"), "containment-detach");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(root);
        var processes = new SystemExecutionRuntimeProcessController();
        var controller = new SystemExecutionRuntimeProcessContainmentController(processes);
        var leaseId = Guid.NewGuid().ToString("N");
        var generation = Guid.NewGuid();
        var reportPath = Path.Combine(root, "payload.report");
        IExecutionRuntimePendingContainedProcess? pending = null;
        IExecutionRuntimeContainedProcess? contained = null;
        try
        {
            pending = await controller.StartAsync(
                leaseId,
                generation,
                startInfo,
                reportPath,
                CancellationToken.None);
            contained = await pending.AuthorizePayloadAsync();
            await Eventually.ObserveAsync(
                _ => ValueTask.FromResult(File.Exists(Path.Combine(root, "containment-detach.ready"))),
                static ready => ready,
                TimeSpan.FromSeconds(5));
            var payload = processes.Observe(contained.Process);
            var now = DateTimeOffset.UtcNow;
            var lease = new ExecutionRuntimeProcessLeaseV1(
                ExecutionRuntimeProcessLeaseV1.CurrentSchemaVersion,
                leaseId,
                Guid.NewGuid(),
                "containment.test",
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid(),
                new string('a', 64),
                now,
                ProcessStartRequestedAtUtc: now,
                ContainmentGeneration: generation,
                ContainmentKind: pending.Kind,
                ContainmentIdentity: pending.Identity,
                ContainmentProcessId: pending.ContainmentProcess.ProcessId,
                ContainmentProcessBirthIdentity: pending.ContainmentProcess.BirthIdentity,
                ContainmentProcessStartedAtUtc: pending.ContainmentProcess.StartedAtUtc,
                ContainmentExecutablePath: pending.ContainmentProcess.ExecutablePath,
                ContainmentAttachedAtUtc: now,
                ProcessId: payload.ProcessId,
                ProcessBirthIdentity: payload.BirthIdentity,
                ProcessStartedAtUtc: payload.StartedAtUtc,
                ExecutablePath: payload.ExecutablePath,
                RuntimeRootPath: root,
                AttachedAtUtc: now);

            Assert.Equal(ExecutionRuntimeContainmentProbe.IdentityMismatch, controller.Probe(lease));
            Assert.False(await controller.TerminateAndDrainAsync(lease, CancellationToken.None));
            Assert.False(contained.Process.HasExited);

            contained.Process.Kill();
            await contained.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await controller.TerminateAndDrainAsync(lease, CancellationToken.None));
        }
        finally
        {
            if (contained?.Process is { HasExited: false } payload)
            {
                payload.Kill();
                await payload.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (pending is not null)
            {
                try
                {
                    await pending.TerminateAndDrainAsync();
                }
                catch
                {
                }
                await pending.DisposeAsync();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task Guardian_DrainsDescendantsAfterPayloadRootStartsThem()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".sunder-runtime-containment-child-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "mode.txt"), "containment-child");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(root);
        startInfo.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        var reportPath = Path.Combine(root, "payload.report");
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController());
        IExecutionRuntimePendingContainedProcess? pending = null;
        Process? child = null;
        try
        {
            pending = await controller.StartAsync(
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid(),
                startInfo,
                reportPath,
                CancellationToken.None);
            var contained = await pending.AuthorizePayloadAsync();
            var childPidPath = Path.Combine(root, "containment-child.pid");
            var childPid = await Eventually.ObserveAsync<int>(
                async cancellationToken =>
                {
                    if (!File.Exists(childPidPath)) return 0;
                    var content = await File.ReadAllTextAsync(childPidPath, cancellationToken);
                    return int.TryParse(
                        content,
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var processId) && processId > 0
                            ? processId
                            : 0;
                },
                static processId => processId > 0,
                TimeSpan.FromSeconds(5),
                describe: (processId, error) =>
                    $"path={childPidPath}; processId={processId}; error={error?.Message}");
            child = Process.GetProcessById(childPid);
            Assert.False(child.HasExited);

            await contained.TerminateAndDrainAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(child.HasExited);
        }
        finally
        {
            child?.Dispose();
            if (pending is not null)
            {
                await pending.TerminateAndDrainAsync();
                await pending.DisposeAsync();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [UnixFact]
    [Trait("Capability", "Process")]
    public async Task Guardian_DrainsDescendantsWhenPayloadRootExitsFirst()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".sunder-runtime-containment-root-exit-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "mode.txt"), "containment-child-exit");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(root);
        startInfo.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        var reportPath = Path.Combine(root, "payload.report");
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController());
        IExecutionRuntimePendingContainedProcess? pending = null;
        Process? child = null;
        try
        {
            pending = await controller.StartAsync(
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid(),
                startInfo,
                reportPath,
                CancellationToken.None);
            var contained = await pending.AuthorizePayloadAsync();
            var childPidPath = Path.Combine(root, "containment-child.pid");
            var childPid = await Eventually.ObserveAsync<int>(
                async cancellationToken =>
                {
                    if (!File.Exists(childPidPath)) return 0;
                    var content = await File.ReadAllTextAsync(childPidPath, cancellationToken);
                    return int.TryParse(content, out var processId) ? processId : 0;
                },
                static processId => processId > 0,
                TimeSpan.FromSeconds(5));
            child = Process.GetProcessById(childPid);

            await contained.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(child.HasExited);
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            child?.Dispose();
            if (pending is not null)
            {
                try
                {
                    await pending.TerminateAndDrainAsync();
                }
                catch
                {
                }
                await pending.DisposeAsync();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [UnixFact]
    [Trait("Capability", "Process")]
    public async Task Guardian_ForceKillsDescendantWithoutAnUnanchoredEscalationDelay()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            ".sunder-runtime-containment-stubborn-child-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "mode.txt"), "containment-child-ignore-term");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(root);
        startInfo.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        var reportPath = Path.Combine(root, "payload.report");
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController());
        IExecutionRuntimePendingContainedProcess? pending = null;
        Process? child = null;
        try
        {
            pending = await controller.StartAsync(
                Guid.NewGuid().ToString("N"),
                Guid.NewGuid(),
                startInfo,
                reportPath,
                CancellationToken.None);
            var contained = await pending.AuthorizePayloadAsync();
            var childPidPath = Path.Combine(root, "containment-child.pid");
            var childReadyPath = Path.Combine(root, "containment-child.ready");
            var childPid = await Eventually.ObserveAsync<int>(
                async cancellationToken =>
                {
                    if (!File.Exists(childPidPath) || !File.Exists(childReadyPath)) return 0;
                    var content = await File.ReadAllTextAsync(childPidPath, cancellationToken);
                    return int.TryParse(
                        content,
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var processId) && processId > 0
                            ? processId
                            : 0;
                },
                static processId => processId > 0,
                TimeSpan.FromSeconds(5),
                describe: (processId, error) =>
                    $"pidPath={childPidPath}; readyPath={childReadyPath}; processId={processId}; error={error?.Message}");
            child = Process.GetProcessById(childPid);
            Assert.False(child.HasExited);

            await contained.TerminateAndDrainAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(child.HasExited);
            Assert.False(File.Exists(Path.Combine(root, "containment-child.sigterm")));
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            child?.Dispose();
            if (pending is not null)
            {
                try
                {
                    await pending.TerminateAndDrainAsync();
                }
                catch
                {
                }
                await pending.DisposeAsync();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task DurableLease_AttachesContainmentBeforePayloadAndReleasesAfterDrain()
    {
        // CreateProcess cannot use the >MAX_PATH working directory produced by
        // nesting a content-addressed runtime below the Windows CI build output.
        var stateRoot = Path.Combine(
            OperatingSystem.IsWindows() ? Path.GetTempPath() : AppContext.BaseDirectory,
            "sunder-contained",
            Guid.NewGuid().ToString("N"));
        var layout = new ExecutionRuntimeStoreLayout(stateRoot);
        foreach (var path in layout.DurableRootPaths)
        {
            Directory.CreateDirectory(path);
        }
        var contentIdentity = new string('a', 64);
        var runtimeRoot = layout.GetContentRootPath(contentIdentity);
        Directory.CreateDirectory(runtimeRoot);
        TestWorkerFixture.CopyPayload(runtimeRoot);
        await File.WriteAllTextAsync(Path.Combine(runtimeRoot, "mode.txt"), "containment-echo");
        var launcherPath = TestWorkerFixture.CopyAppHost(runtimeRoot);
        var registry = new ExecutionRuntimeLeaseRegistry(
            layout,
            Guid.NewGuid(),
            TimeProvider.System);

        try
        {
            await using var lease = await registry.ReserveAsync(
                new ExecutionRuntimeLeaseOwner(
                    "containment.test",
                    Guid.NewGuid().ToString("N"),
                    Guid.NewGuid()),
                contentIdentity,
                runtimeRoot,
                launcherPath,
                CancellationToken.None);
            var startInfo = TestWorkerFixture.CreateAppHostProcessStartInfo(launcherPath, runtimeRoot);
            startInfo.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
            await using var contained = await lease.LaunchAsync(startInfo);

            var document = JsonSerializer.Deserialize<ExecutionRuntimeProcessLeaseV1>(
                await File.ReadAllBytesAsync(layout.GetLeasePath(lease.LeaseId)),
                ExecutionRuntimeStore.JsonOptions);
            Assert.NotNull(document);
            Assert.True(document.HasContainment);
            Assert.True(document.IsAttached);
            Assert.Null(contained.GuardianProcessId);
            Assert.Equal(contained.Process.Id, document.ContainmentProcessId);
            Assert.Equal(document.ProcessBirthIdentity, document.ContainmentProcessBirthIdentity);
            Assert.Equal(document.ExecutablePath, document.ContainmentExecutablePath);
            await Assert.ThrowsAsync<InvalidOperationException>(() => lease.DisposeAsync().AsTask());
            Assert.True(File.Exists(layout.GetLeasePath(lease.LeaseId)));
            Assert.False(File.Exists(layout.GetLeasePayloadReportPath(lease.LeaseId)));

            var expected = new byte[] { 0x10, 0x20, 0x30 };
            await contained.StandardInput.WriteAsync(expected);
            await contained.StandardInput.FlushAsync();
            var actual = new byte[expected.Length];
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await contained.StandardOutput.ReadExactlyAsync(actual, timeout.Token);
            }
            Assert.Equal(expected, actual);

            await contained.TerminateAndDrainAsync();
            await lease.ReleaseAfterProcessTreeTerminationAsync();
            Assert.False(File.Exists(layout.GetLeasePath(lease.LeaseId)));
        }
        finally
        {
            try
            {
                Directory.Delete(stateRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class ObservingProcessController(Action observed) : IExecutionRuntimeProcessController
    {
        private readonly SystemExecutionRuntimeProcessController _inner = new();

        public ExecutionRuntimeProcessObservation Observe(Process process)
        {
            var result = _inner.Observe(process);
            observed();
            return result;
        }

        public ExecutionRuntimeProcessProbe Probe(int processId, string birthIdentity, string executablePath)
            => _inner.Probe(processId, birthIdentity, executablePath);
    }

    [Theory]
    [InlineData(false, false)] // Previous versions persisted separate Guardian and Worker identities.
    [InlineData(true, false)]
    [InlineData(true, true)]   // Runtime dies after exec/resume, before final attachment.
    [Trait("Capability", "Process")]
    public async Task RuntimeProjectionLease_SurvivesOrphanWorkerUntilDurableContainmentRecovery(
        bool direct, bool interruptedAttachment)
    {
        var testRoot = Path.Combine(
            OperatingSystem.IsWindows() ? Path.GetTempPath() : AppContext.BaseDirectory,
            "sunder-projection",
            Guid.NewGuid().ToString("N"));
        var stateRoot = Path.Combine(testRoot, "state");
        var sourceRoot = Path.Combine(testRoot, "projection-source");
        Directory.CreateDirectory(sourceRoot);
        var modePath = Path.Combine(sourceRoot, "mode.txt");
        await File.WriteAllTextAsync(modePath, "containment-hang");
        var modeBytes = await File.ReadAllBytesAsync(modePath);
        var projectionCache = new PackageProjectionCache(stateRoot);
        PackageProjectionAcquisition? projection = null;
        IExecutionRuntimeProcessLease? runtimeLease = null;
        IExecutionRuntimeContainedProcess? contained = null;
        try
        {
            projection = await projectionCache.GetOrBuildAndLeaseAsync(
                new PackageProjectionRequest(
                    sourceRoot,
                    "projection.containment",
                    Convert.ToHexStringLower(SHA256.HashData("projection-source"u8)),
                    PackageProjectionRole.Runtime,
                    PackageProjectionCache.DefaultRulesIdentity,
                    ["runtime/test-rid"],
                    [new PackageProjectionSourceFile(
                        "mode.txt",
                        "mode.txt",
                        Convert.ToHexStringLower(SHA256.HashData(modeBytes)),
                        modeBytes.LongLength)],
                    ["mode.txt"]),
                new PackageProjectionOwner(
                    "runtime-host",
                    Guid.NewGuid(),
                    "projection.containment",
                    Guid.NewGuid().ToString("N")));
            var projectionLeasePath = Assert.Single(Directory.EnumerateFiles(
                Path.Combine(projectionCache.RootPath, "leases"),
                "*.json",
                SearchOption.AllDirectories));

            var layout = new ExecutionRuntimeStoreLayout(stateRoot);
            foreach (var path in layout.DurableRootPaths)
            {
                Directory.CreateDirectory(path);
            }
            var contentIdentity = new string('a', 64);
            var runtimeRoot = layout.GetContentRootPath(contentIdentity);
            Directory.CreateDirectory(runtimeRoot);
            TestWorkerFixture.CopyPayload(runtimeRoot);
            var launcherPath = TestWorkerFixture.CopyAppHost(runtimeRoot);
            var originalHostInstance = Guid.NewGuid();
            byte[]? pendingLease = null;
            var registry = new ExecutionRuntimeLeaseRegistry(
                layout,
                originalHostInstance,
                TimeProvider.System,
                new ObservingProcessController(() =>
                {
                    if (interruptedAttachment)
                        pendingLease = File.ReadAllBytes(layout.GetLeasePath(runtimeLease!.LeaseId));
                }));
            runtimeLease = await registry.ReserveAsync(
                new ExecutionRuntimeLeaseOwner(
                    "projection.containment",
                    Guid.NewGuid().ToString("N"),
                    Guid.NewGuid()),
                contentIdentity,
                runtimeRoot,
                launcherPath,
                CancellationToken.None);
            var start = TestWorkerFixture.CreateAppHostProcessStartInfo(launcherPath, projection.RootPath);
            if (direct) start.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
            contained = await runtimeLease.LaunchAsync(start, CancellationToken.None, projection);
            if (interruptedAttachment)
            {
                Assert.NotNull(pendingLease);
                await File.WriteAllBytesAsync(layout.GetLeasePath(runtimeLease.LeaseId), pendingLease);
            }

            var runtimeDocument = JsonSerializer.Deserialize<ExecutionRuntimeProcessLeaseV1>(
                await File.ReadAllBytesAsync(layout.GetLeasePath(runtimeLease.LeaseId)),
                ExecutionRuntimeStore.JsonOptions);
            Assert.NotNull(runtimeDocument);
            Assert.True(runtimeDocument.HasContainment);
            Assert.Equal(!interruptedAttachment, runtimeDocument.IsAttached);
            if (direct)
            {
                Assert.Equal(contained.Process.Id, runtimeDocument.ContainmentProcessId);
                Assert.Equal(Path.GetFullPath(launcherPath), runtimeDocument.ContainmentExecutablePath);
            }
            using (var projectionDocument = JsonDocument.Parse(
                       await File.ReadAllBytesAsync(projectionLeasePath)))
            {
                var root = projectionDocument.RootElement;
                Assert.Equal(runtimeLease.LeaseId, root.GetProperty("processTreeLeaseId").GetString());
                Assert.Equal(direct ? 1 : 2, root.GetProperty("processTreeProcesses").GetArrayLength());
                if (direct)
                    Assert.Equal(contained.Process.Id, root.GetProperty("processTreeProcesses")[0].GetProperty("processId").GetInt32());
                Assert.Equal(Environment.ProcessId, root.GetProperty("ownerProcessId").GetInt32());
            }

            var recoveringProjectionCache = new PackageProjectionCache(stateRoot);
            Assert.Equal(0, await recoveringProjectionCache.RecoverLeasesAsync());
            Assert.True(File.Exists(projectionLeasePath));

            if (!direct)
            {
                using var guardian = Process.GetProcessById(runtimeDocument.ContainmentProcessId!.Value);
                guardian.Kill();
                await guardian.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            contained.Process.Refresh();
            Assert.False(contained.Process.HasExited);
            Assert.Equal(0, await recoveringProjectionCache.RecoverLeasesAsync());
            Assert.True(File.Exists(projectionLeasePath));

            var recoveringRegistry = new ExecutionRuntimeLeaseRegistry(
                layout,
                Guid.NewGuid(),
                TimeProvider.System);
            await recoveringRegistry.RecoverAsync(CancellationToken.None);
            await contained.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await runtimeLease.ReleaseAfterProcessTreeTerminationAsync();

            Assert.False(File.Exists(layout.GetLeasePath(runtimeLease.LeaseId)));
            Assert.Equal(1, await recoveringProjectionCache.RecoverLeasesAsync());
            Assert.False(File.Exists(projectionLeasePath));
            Assert.True(Directory.Exists(projection.RootPath));
        }
        finally
        {
            if (contained is not null)
            {
                try
                {
                    await contained.TerminateAndDrainAsync();
                }
                catch
                {
                }
                await contained.DisposeAsync();
            }
            if (runtimeLease is not null)
            {
                try
                {
                    await runtimeLease.ReleaseAfterProcessTreeTerminationAsync();
                }
                catch
                {
                }
                try
                {
                    await runtimeLease.DisposeAsync();
                }
                catch
                {
                }
            }
            if (projection is not null)
            {
                try
                {
                    await projectionCache.RecoverLeasesAsync();
                    await projection.DisposeAsync();
                }
                catch
                {
                }
            }
            try
            {
                await using (var reset = await projectionCache.AcquireOfflineResetScopeAsync())
                {
                    await reset.ValidateAsync();
                    await reset.PrepareForDeletionAsync();
                    if (Directory.Exists(projectionCache.RootPath))
                    {
                        Directory.Delete(projectionCache.RootPath, recursive: true);
                    }
                }
                Directory.Delete(testRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [UnixFact]
    [Trait("Capability", "Process")]
    public async Task Guardian_TerminatesTheGroupOnParentLossEvenWhenPayloadIgnoresInput()
    {
        using var scope = TemporaryDirectoryScope.Create("guardian-parent");
        var report = scope.GetPath("report");
        var generation = Guid.NewGuid().ToString("N");
        // Only the shell is killed. The Guardian is in a different session,
        // and sleep does not exit on EOF, so cleanup requires parent observation.
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList =
            {
                "-c", """
                printf '%s\n' "$3" | "$1" "$2" "$$" "$3" "$4" /bin/sleep 1 60 &
                echo "$!"
                wait
                """, "guardian-parent", Path.Combine(AppContext.BaseDirectory, "Sunder.Host.Guardian"),
                ExecutionRuntimeProcessGuardian.InvocationArgument, generation, report,
            },
        };
        using var shell = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var id = int.Parse((await shell.StandardOutput.ReadLineAsync(timeout.Token))!);
            using var guardian = Process.GetProcessById(id);
            await FileSignal.WaitForAsync(report, TimeSpan.FromSeconds(10));
            var published = await SystemExecutionRuntimeProcessContainmentController.ReadPayloadReportAsync(report, timeout.Token);
            using var payload = Process.GetProcessById(published.ProcessId);
            Assert.Equal(id, UnixProcessGroups.GetProcessGroupId(payload.Id));
            shell.Kill();
            await Task.WhenAll(guardian.WaitForExitAsync(timeout.Token), payload.WaitForExitAsync(timeout.Token));
        }
        finally
        {
            if (!shell.HasExited) shell.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    [Trait("Capability", "Process")]
    public async Task Worker_GatesPayloadAndDrainsPlatformContainment()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "sunder-runtime-containment-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "mode.txt"), "containment-echo");
        var startInfo = TestWorkerFixture.CreateProcessStartInfo(root);
        startInfo.Environment.Clear();
        foreach (var variable in WorkerProcessEnvironment.CreateBaseline(
                     Environment.GetEnvironmentVariable,
                     root,
                     WorkerProcessEnvironment.GetCurrentPlatform(),
                     allowDockerEnvironment: false))
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }
        startInfo.Environment["SUNDER_WORKER_PROTOCOL"] = ExecutionRuntimeProcessGuardian.WorkerProtocol;
        var generation = Guid.NewGuid();
        var reportPath = Path.Combine(root, "payload.report");
        var controller = new SystemExecutionRuntimeProcessContainmentController(
            new SystemExecutionRuntimeProcessController());
        IExecutionRuntimePendingContainedProcess? pending = null;
        try
        {
            pending = await controller.StartAsync(
                Guid.NewGuid().ToString("N"),
                generation,
                startInfo,
                reportPath,
                CancellationToken.None);

            Assert.Equal(
                OperatingSystem.IsWindows()
                    ? SystemExecutionRuntimeProcessContainmentController.WindowsJobKind
                    : SystemExecutionRuntimeProcessContainmentController.UnixProcessGroupKind,
                pending.Kind);
            Assert.False(File.Exists(reportPath));
            Assert.False(File.Exists(Path.Combine(root, "containment-console.json")));

            // Changing the caller's objects after dispatch must never replace
            // the leased image or change the gate's argument list.
            startInfo.FileName = Path.Combine(root, "unexpected-launcher");
            startInfo.ArgumentList.Clear();
            var contained = await pending.AuthorizePayloadAsync();
            Assert.False(contained.Process.HasExited);
            Assert.Equal(pending.ContainmentProcess.ProcessId, contained.Process.Id);
            Assert.False(File.Exists(reportPath));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pending.AuthorizePayloadAsync());
            var expected = new byte[] { 0x00, 0x01, 0x7f, 0xff };
            await contained.StandardInput.WriteAsync(expected);
            await contained.StandardInput.FlushAsync();
            var actual = new byte[expected.Length];
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await contained.StandardOutput.ReadExactlyAsync(actual, timeout.Token);
            }
            Assert.Equal(expected, actual);

            if (OperatingSystem.IsWindows())
            {
                // One headless console, owned directly by this Worker.
                using var console = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "containment-console.json")));
                Assert.NotEqual(0u, console.RootElement.GetProperty("codePage").GetUInt32());
                Assert.False(console.RootElement.GetProperty("visible").GetBoolean());
                Assert.Equal(1, console.RootElement.GetProperty("count").GetInt32());
                Assert.Equal(contained.Process.Id,
                    Assert.Single(console.RootElement.GetProperty("processIds").EnumerateArray()).GetInt32());
            }

            await contained.TerminateAndDrainAsync();
            contained.Process.Refresh();
            Assert.True(contained.Process.HasExited);
        }
        finally
        {
            if (pending is not null)
            {
                await pending.TerminateAndDrainAsync();
                await pending.DisposeAsync();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

}
