using System.Collections.Concurrent;
using System.Diagnostics;

namespace Sunder.App.Services;

internal static class AppCleanupQuarantine
{
    private static readonly ConcurrentDictionary<Task, string> PendingTasks = new();
    private static readonly ConcurrentDictionary<object, string> RetainedResources = new();

    internal static int Count => PendingTasks.Count;

    internal static bool IsRetained(Task task) => PendingTasks.ContainsKey(task);

    public static void Retain(object resource, string reason)
    {
        ArgumentNullException.ThrowIfNull(resource);
        RetainedResources.TryAdd(resource, reason);
    }

    public static void Retain(Task task, string operation)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (!PendingTasks.TryAdd(task, operation))
        {
            return;
        }

        task.ContinueWith(
            completed =>
            {
                PendingTasks.TryRemove(completed, out var retainedOperation);
                if (completed.Exception is { } exception)
                {
                    AppSessionLog.WriteError(
                        $"Quarantined cleanup failed after its budget expired while {retainedOperation ?? operation}.",
                        exception.Flatten());
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

internal static class AppShutdownBudgets
{
    // Native creation/teardown and file reclamation are not UI responsiveness.
    // One caller allowance covers the whole browser drain, not each native step.
    public static readonly TimeSpan BrowserCleanup = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan OwnedTasks = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan RuntimeSubscription = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan BackgroundTasks = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan UiCleanup = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan PackageHost = TimeSpan.FromSeconds(10) + BrowserCleanup;
    // Withdrawing the last overlay can stage and activate the installed package graph.
    public static readonly TimeSpan DevPackageOwnerRelease = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ServiceProvider = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan GenerationRetirement = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetirementDrain = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LogFlush = TimeSpan.FromSeconds(2);
}

internal static class BoundedCleanup
{
    public static async Task<bool> RunAsync(
        string operation,
        Func<Task> cleanup,
        TimeSpan budget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);

        var started = Stopwatch.GetTimestamp();
        var outcome = "failed";
        AppSessionLog.WritePolicySupervisionDiagnostic($"App cleanup operation={operation}; phase=started.");
        Task cleanupTask;
        try
        {
            cleanupTask = cleanup();
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError($"Failed while {operation}.", ex);
            ReportCompletion();
            return false;
        }

        try
        {
            await cleanupTask.WaitAsync(budget).ConfigureAwait(false);
            outcome = "completed";
            return true;
        }
        catch (TimeoutException ex)
        {
            outcome = "timed-out";
            AppSessionLog.WriteError(
                $"Cleanup exceeded its {budget.TotalSeconds:0.###} second budget while {operation}; it was quarantined.",
                ex);
            AppCleanupQuarantine.Retain(cleanupTask, operation);
            return false;
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError($"Failed while {operation}.", ex);
            return false;
        }
        finally { ReportCompletion(); }

        void ReportCompletion() => AppSessionLog.WritePolicySupervisionDiagnostic(
            $"App cleanup operation={operation}; phase={outcome}; elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}.");
    }
}
