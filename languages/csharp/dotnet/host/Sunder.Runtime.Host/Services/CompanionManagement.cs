using System.Text.Json;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Sunder.Sdk.Packaging;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Services;

internal sealed record CompanionDecision(string Title, string Description,
    Func<CancellationToken, Task<CompanionDecision>>? Apply = null, bool Failed = false, string? DownloadReview = null)
{
    internal static CompanionDecision Error(string description) => new("Check package status", description, Failed: true);
}

// A long download must not occupy the companion's last short-request slot.
// Each channel owns at most one job. Its observation ticket can never confirm
// the result. The distinct review ticket is consumed before dispatching work.
internal sealed class CompanionManagement(RuntimeSessionOwner sessions, CompanionMarketplace marketplace,
    CompanionPackageChanges changes, TimeProvider clock, IHostApplicationLifetime? lifetime = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = [];
    private bool _disposed;

    private sealed class Job(bool applying, CancellationToken stopping)
    {
        internal readonly Guid Observation = Guid.NewGuid();
        internal readonly Guid Confirmation = Guid.NewGuid();
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        internal readonly bool Applying = applying;
        internal required Task<CompanionDecision> Work;
        internal DateTimeOffset? Expires;
    }

    internal async Task<Result> ExchangeAsync(RuntimeCompanionManagementCall call, CancellationToken token)
    {
        var (channel, manage, request) = call;
        if (channel == Guid.Empty) throw Invalid();
        if (request is null)
        {
            // Only emitted by the Supervisor on disconnect or revocation.
            Job? job;
            lock (_gate) _jobs.Remove(channel, out job);
            if (job is not null) await StopAsync(job);
            return new(new(sessions.Stamp.RuntimeInstanceId, "retire"), "done", "", "", []);
        }
        if (!CompanionManagementRules.Valid(request)
            || request.Version is not null && !SemanticVersion.TryParse(request.Version, out _)) throw Invalid();
        var (snapshot, _) = sessions.CaptureSnapshot();
        if (request.RuntimeInstanceId != snapshot.RuntimeInstanceId || snapshot.BootstrapState != RuntimeBootstrapState.Ready)
            throw new RuntimeStaleGenerationException("The selected Runtime is not ready.");
        token.ThrowIfCancellationRequested();
        if (CompanionManagementRules.Browse(request.Operation))
        {
            var page = await marketplace.ReadAsync(request, token);
            if (!CompanionManagementRules.Matches(request, page)
                || page.Items.Any(item => item.Version is not null && !SemanticVersion.TryParse(item.Version, out _))) throw Invalid();
            return page with { ManagePackages = manage };
        }
        if (!manage) throw Invalid();
        var result = await ManageAsync(channel, request, token);
        return result with { ManagePackages = true };
    }

    private async Task<Result> ManageAsync(Guid channel, Request request, CancellationToken token)
    {
        Job current;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = clock.GetUtcNow();
            foreach (var pair in _jobs.Where(p => p.Value.Expires <= now).ToArray())
            {
                _jobs.Remove(pair.Key);
                pair.Value.Stop.Dispose();
            }
            var prior = _jobs.GetValueOrDefault(channel);
            if (prior is not null && request.Operation == "status" && request.Ticket == prior.Observation)
                current = prior;
            else
            {
                if (prior is { Work.IsCompleted: false } || prior is null && _jobs.Count >= 32) throw Invalid();
                Func<CancellationToken, Task<CompanionDecision>> start;
                if (request.Ticket is null) start = ct => changes.PreviewAsync(request, ct);
                else
                {
                    if (request.Operation is not ("confirm" or "discard") || prior is null
                        || request.Ticket != prior.Confirmation || prior.Expires is null
                        || prior.Work.GetAwaiter().GetResult().Apply is not { } apply) throw Invalid();
                    if (request.Operation == "discard")
                    {
                        _jobs.Remove(channel);
                        prior.Stop.Dispose();
                        return new(request, "done", "Cancelled", "No changes applied.", []);
                    }
                    start = apply;
                }
                token.ThrowIfCancellationRequested();
                prior?.Stop.Dispose();
                current = new(request.Operation == "confirm", lifetime?.ApplicationStopping ?? default) { Work = null! };
                current.Stop.CancelAfter(TimeSpan.FromMinutes(15));
                _jobs[channel] = current;
                current.Work = RunAsync(start, current);
            }
        }
        CompanionDecision decision;
        try { decision = await current.Work.WaitAsync(TimeSpan.FromSeconds(1), token); }
        catch (TimeoutException)
        {
            return new(request, "working", current.Applying ? "Applying changes…" : "Preparing review…",
                "Working on the connected Host.", [], Ticket: current.Observation);
        }
        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(channel) != current) throw Invalid();
            current.Expires ??= clock.GetUtcNow().AddMinutes(2);
        }
        return decision.Apply is null
            ? new(request, decision.Failed ? "error" : "done", decision.Title, decision.Description, [])
            : new(request, "review", decision.Title, decision.Description, [], Ticket: current.Confirmation);
    }

    private async Task<CompanionDecision> RunAsync(Func<CancellationToken, Task<CompanionDecision>> start, Job job)
    {
        await Task.Yield();
        try
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            var decision = await start(job.Stop.Token);
            // A partial list of removals, permissions or runtime downloads
            // cannot constitute a review. Fail before issuing a ticket.
            if (decision.Description.Length > 20000 || JsonSerializer.SerializeToUtf8Bytes(decision.Description).Length > 27500)
                return CompanionDecision.Error("This review is too large. Review it on the local Desktop.");
            return decision;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return CompanionDecision.Error(job.Applying
                ? "The result is uncertain. Check Installed before making another change."
                : "The Host couldn’t prepare this change. Refresh packages and review again.");
        }
        finally
        {
            lock (_gate) job.Expires = clock.GetUtcNow().AddMinutes(2);
        }
    }

    private static async Task StopAsync(Job job)
    {
        await job.Stop.CancelAsync();
        await job.Work;
        job.Stop.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var job in _jobs.Values) _ = StopAsync(job);
            _jobs.Clear();
        }
    }

    private static RuntimeValidationException Invalid() => new("Expired or invalid companion management request.");
}
