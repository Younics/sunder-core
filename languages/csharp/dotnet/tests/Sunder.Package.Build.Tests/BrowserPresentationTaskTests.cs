using System.Collections.Concurrent;
using System.Text.Json;
using Sunder.Presentation;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.Package.Build.Tests;

public sealed class BrowserPresentationTaskTests
{
    private static JsonElement Request(string group, bool canCancel = true, bool parallel = false)
        => JsonSerializer.SerializeToElement(new
        {
            title = "Synchronize", groupKey = group, indicator = BackgroundTaskIndicator.Settings,
            concurrencyMode = parallel ? BackgroundTaskConcurrencyMode.ParallelWithinGroup : BackgroundTaskConcurrencyMode.SequentialWithinGroup,
            canCancel, metadata = new Dictionary<string, string> { ["job"] = "test" },
        });

    private static BackgroundTaskSnapshot Read(JsonElement element)
        => element.Deserialize<BackgroundTaskSnapshot>(JsonSerializerOptions.Web)!;

    private static BackgroundTaskSnapshot[] List(PresentationTasks tasks, string? group = null)
        => tasks.List(group).Deserialize<BackgroundTaskSnapshot[]>(JsonSerializerOptions.Web)!;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task GroupWaitsForDelegateCleanupAndCancellationCannotCrossFrames()
    {
        await using var tasks = new PresentationTasks();
        await using var sibling = new PresentationTasks();
        var ready = Signal();
        var stopping = Signal();
        var release = Signal();
        var next = Signal();
        var completed = Signal();
        var seen = new ConcurrentQueue<BackgroundTaskSnapshot>();
        using var broken = tasks.Subscribe(_ => throw new InvalidOperationException());
        using var observer = tasks.Subscribe(value =>
        {
            var snapshot = Read(value);
            seen.Enqueue(snapshot);
            if (snapshot.State == BackgroundTaskState.Completed) completed.TrySetResult();
        });
        var first = Read(tasks.Enqueue(Request("pull"), async context =>
        {
            context.ReportProgress(25, "Starting download");
            context.ReportStatus("Receiving");
            ready.SetResult();
            try { await Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken); }
            finally { stopping.SetResult(); await release.Task.WaitAsync(Timeout); }
        }));
        Assert.Equal(BackgroundTaskState.Queued, first.State);
        await ready.Task.WaitAsync(Timeout);
        var current = Assert.Single(List(tasks, "PULL"));
        Assert.Equal("Receiving", current.StatusText);
        Assert.Equal(25d, current.ProgressPercent);
        Assert.Equal("test", current.Metadata["JOB"]);
        Assert.Empty(List(tasks, "other"));
        Assert.Empty(List(sibling));
        Assert.False(sibling.Cancel(first.TaskId));
        var second = Read(tasks.Enqueue(Request("Pull"), context =>
        {
            context.ReportIndeterminate("Downloading");
            next.SetResult();
            return Task.CompletedTask;
        }));
        Assert.True(tasks.Cancel(first.TaskId));
        Assert.False(tasks.Cancel(first.TaskId));
        await stopping.Task.WaitAsync(Timeout);
        Assert.False(next.Task.IsCompleted);
        Assert.Equal([BackgroundTaskState.Cancelling, BackgroundTaskState.Queued], List(tasks).Select(s => s.State));
        release.SetResult();
        await completed.Task.WaitAsync(Timeout);
        Assert.True(next.Task.IsCompletedSuccessfully);
        Assert.Equal([first.TaskId, second.TaskId], seen.Where(s => s.IsTerminal).Select(s => s.TaskId));
        Assert.Equal([BackgroundTaskState.Cancelled, BackgroundTaskState.Completed], List(tasks).Select(s => s.State));
        Assert.All(List(tasks), s => Assert.False(s.CanCancel));
    }

    [Fact]
    public async Task ClosingStopsAdmissionCancelsQueuedWorkAndJoinsUncancellableDelegates()
    {
        await using var tasks = new PresentationTasks();
        var started = Signal();
        var stopping = Signal();
        var release = Signal();
        var unexpected = Signal();
        var active = Read(tasks.Enqueue(Request("work", canCancel: false), async context =>
        {
            started.SetResult();
            using var registration = context.CancellationToken.Register(() => stopping.TrySetResult());
            await release.Task.WaitAsync(Timeout);
        }));
        await started.Task.WaitAsync(Timeout);
        Assert.False(tasks.Cancel(active.TaskId));
        var waiting = Read(tasks.Enqueue(Request("work"), _ => { unexpected.SetResult(); return Task.CompletedTask; }));
        var retire = tasks.DisposeAsync().AsTask();
        await stopping.Task.WaitAsync(Timeout);
        Assert.False(retire.IsCompleted);
        Assert.False(tasks.Cancel(waiting.TaskId));
        Assert.Throws<ObjectDisposedException>(() => tasks.Enqueue(Request("other"), _ => Task.CompletedTask));
        release.SetResult();
        await retire.WaitAsync(Timeout);
        Assert.False(unexpected.Task.IsCompleted);
        Assert.Equal(2, List(tasks).Length);
        Assert.All(List(tasks), s => Assert.Equal(BackgroundTaskState.Cancelled, s.State));
    }

    [Fact]
    public async Task RetirementFromATerminalListenerJoinsDeliveryToTheRemainingListeners()
    {
        await using var tasks = new PresentationTasks();
        var observed = Signal();
        Task? retiring = null;
        var premature = false;
        using var first = tasks.Subscribe(value =>
        {
            if (!Read(value).IsTerminal) return;
            retiring = tasks.DisposeAsync().AsTask();
            premature = retiring.IsCompleted;
        });
        using var second = tasks.Subscribe(value =>
        {
            if (Read(value).IsTerminal) observed.TrySetResult();
        });
        tasks.Enqueue(Request("status"), _ => Task.CompletedTask);
        await observed.Task.WaitAsync(Timeout);
        Assert.False(premature);
        Assert.Same(retiring, tasks.DisposeAsync().AsTask());
        await retiring!.WaitAsync(Timeout);
    }

    [Fact]
    public async Task QueueIsBoundedAndReentrantQueuedCancellationPreservesEventOrder()
    {
        await using var tasks = new PresentationTasks();
        var release = Signal();
        var unexpected = Signal();
        var finished = Signal();
        var states = new ConcurrentQueue<BackgroundTaskState>();
        using var cancel = tasks.Subscribe(value =>
        {
            var snapshot = Read(value);
            if (snapshot.GroupKey == "other" && snapshot.State == BackgroundTaskState.Queued)
                tasks.Cancel(snapshot.TaskId);
        });
        using var record = tasks.Subscribe(value =>
        {
            var snapshot = Read(value);
            if (snapshot.GroupKey == "other") states.Enqueue(snapshot.State);
            if (snapshot.State == BackgroundTaskState.Failed) finished.TrySetResult();
        });
        for (var i = 0; i < 32; i++)
            tasks.Enqueue(Request("pull", parallel: true), _ => release.Task.WaitAsync(Timeout));
        Assert.Equal(4, List(tasks).Count(s => s.State == BackgroundTaskState.Running));
        Assert.Throws<InvalidOperationException>(() => tasks.Enqueue(Request("full"), _ => Task.CompletedTask));
        Assert.True(tasks.Cancel(List(tasks).Last().TaskId));
        for (var i = 0; i < 40; i++)
            tasks.Enqueue(Request("other"), _ => { unexpected.TrySetResult(); return Task.CompletedTask; });
        Assert.Equal(32, List(tasks, "other").Length);
        Assert.Equal(Enumerable.Range(0, 40).SelectMany(_ => new[] { BackgroundTaskState.Queued, BackgroundTaskState.Cancelled }), states);
        Assert.False(unexpected.Task.IsCompleted);
        tasks.Enqueue(Request("failure"), _ => throw new InvalidOperationException("private peer data"));
        release.SetResult();
        await finished.Task.WaitAsync(Timeout);
        Assert.Equal("Background task failed.", Assert.Single(List(tasks, "failure")).ErrorMessage);
        Assert.Throws<InvalidOperationException>(() => tasks.Enqueue(Request(new string('a', 8193)), _ => Task.CompletedTask));
    }
}
