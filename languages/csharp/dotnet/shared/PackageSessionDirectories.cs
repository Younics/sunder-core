using System.Diagnostics;

namespace Sunder.Package.Hosting;

internal sealed class PackageSessionDirectories(string root, Func<Exception, bool> recoverable, Action<Exception>? logFailure = null)
{
    private int _cleanupScheduled;

    internal string Create()
    {
        var name = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        return Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    }

    internal void ScheduleCleanup(Action cleanup)
    {
        if (Interlocked.Exchange(ref _cleanupScheduled, 1) == 0) _ = Task.Run(cleanup);
    }

    internal void Cleanup(string? directory = null)
    {
        directory ??= root;
        if (!Directory.Exists(directory)) return;
        try
        {
            foreach (var path in Directory.EnumerateDirectories(directory))
            {
                try
                {
                    if (!HasLiveOwner(Path.GetFileName(path))) Directory.Delete(path, recursive: true);
                }
                catch (DirectoryNotFoundException) { } // Another instance cleaned it first.
                catch (Exception error) when (recoverable(error))
                {
                    // An inaccessible owner is never evidence that a session is stale.
                    logFailure?.Invoke(error);
                }
            }
        }
        catch (Exception error) when (recoverable(error))
        {
            logFailure?.Invoke(error);
        }
    }

    private static bool HasLiveOwner(string name)
    {
        Span<Range> parts = stackalloc Range[3];
        var text = name.AsSpan();
        if (text.Split(parts, '-', StringSplitOptions.RemoveEmptyEntries) != 3
            || !int.TryParse(text[parts[1]], out var pid) || pid <= 0) return false;
        if (pid == Environment.ProcessId) return true;
        if (!Process.TryGetProcessById(pid, out var process)) return false;
        using (process) return !process.HasExited;
    }
}
