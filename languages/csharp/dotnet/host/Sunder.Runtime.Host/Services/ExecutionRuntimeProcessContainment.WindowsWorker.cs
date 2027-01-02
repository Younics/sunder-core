using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sunder.Host.Guardian;
using Sunder.Runtime.LocalState;

namespace Sunder.Runtime.Host.Services;

internal sealed partial class SystemExecutionRuntimeProcessContainmentController
{
    // The kernel assigns the private kill-on-close job as part of creation.
    // A Runtime crash even before the first lease write cannot strand a
    // suspended process. Only the three child pipe ends cross this boundary.
    private sealed class WindowsWorker : IExecutionRuntimePendingContainedProcess, IExecutionRuntimeContainedProcess
    {
        private const uint Suspended = 0x4;
        private const uint UnicodeEnvironment = 0x400;
        private const uint ExtendedStartupInfo = 0x80000;
        private const uint NoWindow = 0x8000000;
        private const uint UseStandardHandles = 0x100;
        private const nuint HandleList = 0x20002;
        private const nuint JobList = 0x2000D;

        private readonly Lock _gate = new();
        private readonly SafeFileHandle _job;
        private readonly SafeFileHandle _thread;
        private readonly AnonymousPipeServerStream[] _pipes;
        private readonly ExecutionRuntimeProcessOutput _stdout;
        private readonly ExecutionRuntimeProcessOutput _stderr;
        private Task? _termination;
        private Task? _disposal;
        public bool PreservesProcessIdentity => true;
        public string Kind => WindowsJobKind;
        public string Identity { get; }
        public ExecutionRuntimeProcessObservation ContainmentProcess { get; }
        public Process Process { get; }
        public Stream StandardInput => _pipes[0];
        public Stream StandardOutput => _stdout.Stream;
        public Stream StandardError => _stderr.Stream;

        private WindowsWorker(string jobName, SafeFileHandle job, SafeFileHandle thread, Process process,
            ExecutionRuntimeProcessObservation observation, AnonymousPipeServerStream[] pipes)
        {
            Identity = jobName;
            _job = job;
            _thread = thread;
            Process = process;
            ContainmentProcess = observation;
            _pipes = pipes;
            _stdout = new ExecutionRuntimeProcessOutput(pipes[1], "sunder-worker-stdout");
            _stderr = new ExecutionRuntimeProcessOutput(pipes[2], "sunder-worker-stderr");
        }

        internal static WindowsWorker Start(string leaseId, ProcessStartInfo start, IExecutionRuntimeProcessController processes)
        {
            var name = $@"Local\Sunder.ExecutionRuntime.{leaseId}";
            ExecutionRuntimeGuardianEnvironment.Clear(start.Environment);
            var job = WindowsJob.Create(name);
            var pipes = new AnonymousPipeServerStream[3];
            Process? process = null;
            SafeFileHandle? thread = null;
            try
            {
                for (var i = 0; i < pipes.Length; i++)
                    pipes[i] = new AnonymousPipeServerStream(i == 0 ? PipeDirection.Out : PipeDirection.In,
                        HandleInheritability.Inheritable);
                var child = CreateSuspended(start, job, pipes);
                using var nativeProcess = new SafeProcessHandle(child.Process, ownsHandle: true);
                thread = new SafeFileHandle(child.Thread, ownsHandle: true);
                foreach (var pipe in pipes) pipe.DisposeLocalCopyOfClientHandle();
                process = Process.GetProcessById(child.ProcessId);
                var observed = processes.Observe(process);
                if (!string.Equals(observed.ExecutablePath, start.FileName, StringComparison.OrdinalIgnoreCase)
                    || !WindowsJob.ContainsProcess(job, process.Id))
                    throw new InvalidDataException("The suspended Worker is outside its exact job or launcher identity.");
                return new WindowsWorker(name, job, thread, process, observed, pipes);
            }
            catch
            {
                job.Dispose();
                thread?.Dispose();
                process?.Dispose();
                foreach (var pipe in pipes)
                {
                    pipe?.DisposeLocalCopyOfClientHandle();
                    pipe?.Dispose();
                }
                throw;
            }
        }

        public Task<IExecutionRuntimeContainedProcess> AuthorizePayloadAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_thread.IsClosed || _termination is not null || _disposal is not null)
                    throw new InvalidOperationException("The Worker launch is no longer pending.");
                if (cancellationToken.IsCancellationRequested)
                {
                    _thread.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (ResumeThread(_thread) != 1)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not resume the suspended Worker.");
                _thread.Dispose();
                return Task.FromResult<IExecutionRuntimeContainedProcess>(this);
            }
        }

        public Task TerminateAndDrainAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_termination is null || _termination.IsFaulted)
                    _termination = TerminateWindowsJobAsync(_job, CancellationToken.None);
                return _termination;
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate) return new ValueTask(_disposal ??= DisposeCoreAsync());
        }

        private async Task DisposeCoreAsync()
        {
            _stdout.Stop();
            _stderr.Stop();
            _thread.Dispose();
            _job.Dispose();
            Process.Dispose();
            foreach (var pipe in _pipes) pipe.Dispose();
            await Task.WhenAll(_stdout.Drained, _stderr.Drained).ConfigureAwait(false);
        }

        private static Child CreateSuspended(ProcessStartInfo start, SafeFileHandle job, AnonymousPipeServerStream[] pipes)
        {
            var handles = pipes.Select(pipe => pipe.ClientSafePipeHandle.DangerousGetHandle()).ToArray();
            var command = new StringBuilder(string.Join(' ', start.ArgumentList.Prepend(start.FileName)
                .Select(WindowsCommandLine.Quote)));
            var environment = string.Join('\0', start.Environment.Where(pair => pair.Value is not null)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
            nuint length = 0;
            InitializeProcThreadAttributeList(0, 2, 0, ref length);
            if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var buffer = Marshal.AllocHGlobal(checked((nint)length + 4 * IntPtr.Size));
            try
            {
                if (!InitializeProcThreadAttributeList(buffer, 2, 0, ref length))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                try
                {
                    var values = buffer + (nint)length;
                    Marshal.Copy(handles, 0, values, handles.Length);
                    var jobValue = values + 3 * IntPtr.Size;
                    Marshal.WriteIntPtr(jobValue, job.DangerousGetHandle());
                    if (!UpdateProcThreadAttribute(buffer, 0, HandleList, values, (nuint)(3 * IntPtr.Size), 0, 0)
                        || !UpdateProcThreadAttribute(buffer, 0, JobList, jobValue, (nuint)IntPtr.Size, 0, 0))
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    var info = new Startup
                    {
                        Size = Marshal.SizeOf<Startup>(), Attributes = buffer, Flags = UseStandardHandles,
                        Input = handles[0], Output = handles[1], Error = handles[2],
                    };
                    if (!CreateProcessW(start.FileName, command, 0, 0, true,
                            Suspended | UnicodeEnvironment | ExtendedStartupInfo | NoWindow,
                            environment, start.WorkingDirectory, ref info, out var child))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        // CreateProcessW still limits lpCurrentDirectory on long-path-aware Hosts.
                        if (error == 267 /* ERROR_DIRECTORY */ && start.WorkingDirectory.Length >= 259
                            && Directory.Exists(start.WorkingDirectory))
                            throw new Win32Exception(error, "Windows rejected the long Worker working directory. Use a shorter Runtime state path.");
                        throw new Win32Exception(error);
                    }
                    return child;
                }
                finally { DeleteProcThreadAttributeList(buffer); }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                GC.KeepAlive(job);
                GC.KeepAlive(pipes);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Startup
        {
            public int Size;
            public nint Reserved, Desktop, Title;
            public uint X, Y, Width, Height, XChars, YChars, Fill, Flags;
            public ushort ShowWindow, ReservedSize;
            public nint ReservedBytes, Input, Output, Error, Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Child
        {
            public nint Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value,
            nuint size, nint previous, nint returned);
        [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(nint list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(string path, StringBuilder command, nint processAttributes,
            nint threadAttributes, bool inherit, uint flags, string environment, string directory,
            ref Startup startup, out Child child);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(SafeFileHandle thread);
    }
}
