using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sunder.Runtime.LocalState;

// Each Runtime gets its own channel and children. Closing that channel (including
// abrupt Runtime death) retires just those groups. No process-list polling and no
// Worker messages or package credentials flow through this service.
internal sealed class UnixWorkerSupervisor(string launcher)
{
    private readonly object _gate = new();
    private readonly HashSet<int> _children = [];
    private readonly string?[] _environment = BootstrapEnvironment();

    internal static Process StartRuntime(ProcessStartInfo start, out Task drained)
    {
        var launcher = Path.Combine(start.WorkingDirectory, "Sunder.Host.Guardian");
        var server = new UnixWorkerSupervisor(launcher);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drained = completion.Task;
        var (local, remote) = UnixWorkerChannel.Pair();
        using (remote)
        {
            try
            {
                new Thread(() =>
                {
                    try
                    {
                        using (local) server.Serve(local);
                    }
                    finally
                    {
                        completion.TrySetResult();
                    }
                }) { IsBackground = true, Name = "Sunder Worker launches" }.Start();
            }
            catch
            {
                local.Dispose();
                completion.TrySetResult();
                throw;
            }
            return StartWithChannel(start, remote);
        }
    }

    internal static Process StartWithChannel(ProcessStartInfo start, SafeFileHandle remote)
    {
        var fd = checked((int)remote.DangerousGetHandle());
        start.Environment[UnixWorkerChannel.Variable] = fd.ToString(CultureInfo.InvariantCulture);
        UnixWorkerChannel.SetInherited(fd, true);
        try
        {
            return Process.Start(start) ?? throw new IOException("Could not start Worker channel owner.");
        }
        finally
        {
            remote.Dispose();
        }
    }

    internal void Serve(SafeFileHandle channel)
    {
        try
        {
            var descriptors = new int[UnixWorkerChannel.Count];
            while (UnixWorkerChannel.Receive(channel, descriptors))
            {
                try
                {
                    Start(descriptors);
                }
                catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
                {
                    // Closing the launch socket reports failure to this caller only.
                    Console.Error.WriteLine($"Worker launcher failed ({error.GetType().Name}, {error.HResult}).");
                }
                finally
                {
                    foreach (var fd in descriptors)
                        if (fd >= 0) close(fd);
                }
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidDataException)
        {
            Console.Error.WriteLine($"Worker supervision channel closed ({error.GetType().Name}).");
        }
        finally
        {
            lock (_gate)
            {
                foreach (var pid in _children)
                {
                    kill(pid, 9); // includes a launch still waiting for setsid
                    kill(-pid, 9);
                }
                while (_children.Count != 0) Monitor.Wait(_gate);
            }
        }
    }

    private void Start(int[] descriptors)
    {
        // Opaque libc storage (pointer on Darwin, inline on glibc). Do not use
        // Process.Start: its SIGCHLD handler can reap the group leader before
        // the remaining members have been signalled.
        var actions = Marshal.AllocHGlobal(256);
        var attributes = Marshal.AllocHGlobal(512);
        try
        {
            Check(posix_spawn_file_actions_init(actions));
            try
            {
                UnixWorkerChannel.SetInherited(descriptors[UnixWorkerChannel.Lifetime], false);
                for (var index = 0; index < UnixWorkerChannel.Lifetime; index++)
                {
                    if (descriptors[index] < UnixWorkerChannel.Lifetime)
                        throw new Win32Exception(9);
                    UnixWorkerChannel.SetInherited(descriptors[index], false);
                    Check(posix_spawn_file_actions_adddup2(actions, descriptors[index], index));
                }
                Check(posix_spawnattr_init(attributes));
                try
                {
                    if (OperatingSystem.IsMacOS())
                        Check(posix_spawnattr_setflags(attributes, 0x4000)); // CLOEXEC_DEFAULT
                    else
                        CloseLinuxDescriptors(actions);
                    Check(posix_spawn(out var pid, launcher, actions, attributes,
                        [launcher, UnixWorkerChannel.LaunchArgument, null], _environment));
                    lock (_gate) _children.Add(pid);
                    var lifetime = descriptors[UnixWorkerChannel.Lifetime];
                    descriptors[UnixWorkerChannel.Lifetime] = -1;
                    try
                    {
                        if (!UnixWorkerChannel.ReportChild(lifetime, pid))
                            kill(pid, 9); // Runtime abandoned this launch before authorization.
                        new Thread(() => Reap(pid, lifetime)) { IsBackground = true, Name = "Sunder Worker exit" }.Start();
                    }
                    catch
                    {
                        kill(pid, 9);
                        Reap(pid, lifetime);
                        throw;
                    }
                }
                finally { posix_spawnattr_destroy(attributes); }
            }
            finally { posix_spawn_file_actions_destroy(actions); }
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(actions);
        }
    }

    private static void CloseLinuxDescriptors(nint actions)
    {
        try
        {
            Check(posix_spawn_file_actions_addclosefrom_np(actions, UnixWorkerChannel.Lifetime));
        }
        catch (EntryPointNotFoundException)
        {
            // glibc before 2.34. The channel and received sockets are already
            // close-on-exec. Explicitly exclude ambient inherited handles too.
            foreach (var path in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
                if (int.TryParse(Path.GetFileName(path), out var fd) && fd >= UnixWorkerChannel.Lifetime)
                    Check(posix_spawn_file_actions_addclose(actions, fd));
        }
    }

    private void Reap(int pid, int lifetime)
    {
        // P_PID, WEXITED | WNOWAIT. Keep the kernel's unreaped child as proof
        // that this PGID cannot be reused, even if only grandchildren remain.
        var options = OperatingSystem.IsMacOS() ? 0x24 : 0x01000004;
        var info = Marshal.AllocHGlobal(256);
        try
        {
            int result;
            do { result = waitid(1, pid, info, options); }
            while (result < 0 && Marshal.GetLastPInvokeError() == 4);
            lock (_gate)
            {
                if (result == 0)
                {
                    kill(-pid, 9);
                    while (waitpid(pid, out _, 0) == -1 && Marshal.GetLastPInvokeError() == 4) { }
                }
                else
                {
                    Console.Error.WriteLine("Lost Worker child identity; leaving cleanup to Runtime recovery.");
                }
                _children.Remove(pid);
                Monitor.PulseAll(_gate);
            }
        }
        finally
        {
            // Runtime watches this endpoint independently of stdout/stderr. EOF
            // also wakes the exact Worker if the Supervisor itself crashes.
            close(lifetime);
            Marshal.FreeHGlobal(info);
        }
    }

    private static string?[] BootstrapEnvironment()
    {
        var runtime = new DirectoryInfo(Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()));
        return runtime.Parent is { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } root } }
            ? [$"DOTNET_ROOT={root.FullName}", null] : [null];
    }

    private static void Check(int error)
    {
        if (error != 0) throw new Win32Exception(error);
    }

    [DllImport("libc")] private static extern int posix_spawn_file_actions_init(nint actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_destroy(nint actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_adddup2(nint actions, int fd, int target);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addclose(nint actions, int fd);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addclosefrom_np(nint actions, int first);
    [DllImport("libc")] private static extern int posix_spawnattr_init(nint attributes);
    [DllImport("libc")] private static extern int posix_spawnattr_destroy(nint attributes);
    [DllImport("libc")] private static extern int posix_spawnattr_setflags(nint attributes, short flags);
    [DllImport("libc")] private static extern int posix_spawn(out int pid, string path, nint actions, nint attributes,
        [In] string?[] arguments, [In] string?[] environment);
    [DllImport("libc", SetLastError = true)] private static extern int waitid(int type, int pid, nint info, int options);
    [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);
    [DllImport("libc")] private static extern int kill(int pid, int signal);
    [DllImport("libc")] private static extern int close(int fd);
}
