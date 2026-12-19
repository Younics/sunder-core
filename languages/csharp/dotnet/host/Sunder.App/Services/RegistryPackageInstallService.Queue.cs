using Sunder.Sdk.Abstractions;

namespace Sunder.App.Services;

public sealed partial class RegistryPackageInstallService
{
    private readonly object _reviewGate = new();
    private CancellationTokenSource? _queueLifetime = new();

    internal void CancelQueuedReviews(bool dispose = false)
    {
        CancellationTokenSource? previous;
        lock (_reviewGate)
        {
            previous = _queueLifetime;
            if (previous is null) return;
            _queueLifetime = dispose ? null : new();
        }
        previous.Cancel();
        previous.Dispose();
    }

    internal (BackgroundTaskSnapshot PackageJob, Task<PackageInstallationCompletion> Completion) EnqueuePrepared(
        PreparedRegistryPackageInstallation prepared, string title, PackageOperationMetadata metadata, CancellationToken token,
        Func<ValueTask> release, Func<BackgroundTaskContext, RegistryPackageInstallExecutionResult, Task>? applied = null)
    {
        CancellationTokenSource lifetime;
        lock (_reviewGate)
        {
            ObjectDisposedException.ThrowIf(_queueLifetime is null, this);
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _queueLifetime.Token);
        }
        RegistryReviewRequiredException? revisedPlan = null;
        try
        {
            var first = Enqueue(prepared);
            return (first.PackageJob, CompleteAsync(first));
        }
        catch
        {
            lifetime.Dispose();
            throw; // The caller still owns release if initial enrollment failed.
        }

        PackageInstallationCohort Enqueue(PreparedRegistryPackageInstallation approved)
        {
            revisedPlan = null;
            var taskId = Guid.NewGuid();
            return PackageInstallationCohort.Enqueue(_queue, title, (metadata with { PackageIds = approved.PackageIds }).ToMetadata(),
                approved.NeedsRuntimeInstallation ? context => RunPhaseAsync(context, approved.InstallRuntimesAsync) : null,
                context => RunPhaseAsync(context, ApplyAsync), lifetime.Token, () => ValueTask.CompletedTask, packageTaskId: taskId);

            async Task ApplyAsync(BackgroundTaskContext context)
            {
                var result = ToAppResult(await approved.ApplyAsync(context, progress => _queue.ReportRegistryProgress(taskId, progress))
                    .ConfigureAwait(false));
                if (applied is not null) await applied(context, result).ConfigureAwait(false);
                else context.ReportProgress(100, result.Message);
            }
        }

        async Task RunPhaseAsync(BackgroundTaskContext context, Func<BackgroundTaskContext, Task> phase)
        {
            // The two phases are sequential. If the runtime check requested review,
            // the package phase must also release its slot without applying anything.
            if (revisedPlan is null)
            {
                try { await phase(context).ConfigureAwait(false); return; }
                catch (RegistryReviewRequiredException changed) { revisedPlan = changed; }
            }
            context.ReportIndeterminate("Revised approval required; the package was not changed.");
        }

        async Task<PackageInstallationCompletion> CompleteAsync(PackageInstallationCohort attempt)
        {
            try
            {
                while (true)
                {
                    var completed = await attempt.Completion.ConfigureAwait(false);
                    if (!completed.Success || revisedPlan is not { } changed)
                    {
                        if (completed.Failure is not null) await ReportAsync(completed.Failure).ConfigureAwait(false);
                        return completed;
                    }
                    // The old attempt has released BOTH queue slots. Other approved work
                    // continues while the user reviews the delta, even with maxParallelism=1.
                    lifetime.Token.ThrowIfCancellationRequested();
                    var current = changed.Current;
                    var review = RegistryPackageChangePreflight.Create(current.ConfirmationPlan ?? current.Plan, [], current.ExpectedPlans, current.Runtimes);
                    review.ChangesSinceApproval = changed.Changes;
                    AppSessionLog.WriteInfo($"{title} ({attempt.PackageJob.TaskId}) requires review: {string.Join(" ", changed.Changes)}");
                    if (_confirmation is null || !await _confirmation(review, lifetime.Token).WaitAsync(lifetime.Token).ConfigureAwait(false))
                        return new(false, true, null);
                    attempt = Enqueue(prepared.WithApproval(current));
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return new(false, true, null); }
            catch (Exception error)
            {
                await ReportAsync(error).ConfigureAwait(false);
                return new(false, false, error);
            }
            finally
            {
                lifetime.Dispose();
                try { await release().ConfigureAwait(false); }
                catch (Exception error) { AppSessionLog.WriteError("Installation resource cleanup failed.", error); }
            }

            async Task ReportAsync(Exception error)
            {
                if (error is PackageOperationAlreadyReportedException) return;
                AppSessionLog.WriteError($"{title} ({attempt.PackageJob.TaskId}) failed.", error);
                if (_notifyFailure is null) return;
                try { await _notifyFailure(new InvalidOperationException($"{title}: {error.Message}", error)).ConfigureAwait(false); }
                catch (Exception notificationError) { AppSessionLog.WriteError("Could not publish an installation failure.", notificationError); }
            }
        }
    }
}
