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
    internal RuntimeCompanionStackForm? Form { get; init; }
    internal Func<IReadOnlyList<string>, CancellationToken, Task<CompanionDecision>>? Next { get; init; }
    internal Action? Release { get; init; }
    internal bool RequiresDesktop { get; init; }
}

// A long download must not occupy the companion's last short-request slot.
// Each channel owns at most one job. Its observation ticket can never confirm
// the result. The distinct review ticket is consumed before dispatching work.
internal sealed class CompanionManagement(RuntimeSessionOwner sessions, CompanionMarketplace marketplace,
    CompanionPackageChanges changes, CompanionStacks stacks, TimeProvider clock, IHostApplicationLifetime? lifetime = null,
    CompanionWorkerSettings? settings = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = [];
    private bool _disposed;

    private sealed class Job(bool applying, bool stack, bool packages, bool desktop, CancellationToken stopping)
    {
        internal readonly Guid Observation = Guid.NewGuid();
        internal readonly Guid Confirmation = Guid.NewGuid();
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        internal readonly bool Applying = applying;
        internal readonly bool Stack = stack;
        internal readonly bool RequiresPackages = packages;
        internal readonly bool Desktop = desktop;
        internal required Task<CompanionDecision> Work;
        internal DateTimeOffset? Expires;
        internal Action? Release;
        internal void Cleanup() => Interlocked.Exchange(ref Release, null)?.Invoke();
    }

    internal async Task<Result> ExchangeAsync(RuntimeCompanionManagementCall call, CancellationToken token, bool desktop = false)
    {
        var (channel, manage, request) = call;
        if (channel == Guid.Empty) throw Invalid();
        if (request is null)
        {
            // Only emitted by the Supervisor on disconnect or revocation.
            settings?.Retire(channel);
            Job? job;
            lock (_gate) _jobs.Remove(channel, out job);
            if (job is not null) await StopAsync(job);
            return new(new(sessions.Stamp.RuntimeInstanceId, "retire"), "done", "", "", []);
        }
        if (!CompanionManagementRules.Valid(request)
            || !CompanionManagementRules.Allowed(request.Operation, manage, call.ManageStacks, call.WorkerSettings is not null)
            || call.WorkerSettings is not null && (!CompanionSettingRules.Operation(request.Operation)
                || !CompanionFieldGrants.Valid(call.WorkerSettings))
            || request.Version is not null && !SemanticVersion.TryParse(request.Version, out _)) throw Invalid();
        var (snapshot, _) = sessions.CaptureSnapshot();
        if (request.RuntimeInstanceId != snapshot.RuntimeInstanceId || snapshot.BootstrapState != RuntimeBootstrapState.Ready)
            throw new RuntimeStaleGenerationException("The selected Runtime is not ready.");
        token.ThrowIfCancellationRequested();
        if (call.WorkerSettings is { } grants)
        {
            if (settings is null) throw Invalid();
            var edit = await settings.ExchangeAsync(channel, grants, request, token);
            if (!CompanionManagementRules.Matches(request, edit)) throw Invalid();
            return edit with { ManagePackages = manage, ManageStacks = call.ManageStacks };
        }
        if (CompanionManagementRules.Browse(request.Operation))
        {
            var page = (CompanionManagementRules.Stack(request.Operation)
                ? await stacks.ReadAsync(request, token)
                : await marketplace.ReadAsync(request, token)) with { ManagePackages = manage, ManageStacks = call.ManageStacks };
            if (!CompanionManagementRules.Matches(request, page)
                || page.Items.Any(item => item.Version is not null && !SemanticVersion.TryParse(item.Version, out _))) throw Invalid();
            return page;
        }
        var result = await ManageAsync(channel, request, manage, desktop, token);
        return result with { ManagePackages = manage, ManageStacks = call.ManageStacks };
    }

    private async Task<Result> ManageAsync(Guid channel, Request request, bool manage, bool desktop, CancellationToken token)
    {
        var stack = CompanionManagementRules.Stack(request.Operation);
        var operation = stack ? request.Operation["stack-".Length..] : request.Operation;
        var reply = request with { Answers = null };
        Job current;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = clock.GetUtcNow();
            foreach (var pair in _jobs.Where(p => p.Value.Work.IsCompleted && p.Value.Expires <= now).ToArray())
            {
                _jobs.Remove(pair.Key);
                pair.Value.Cleanup();
                pair.Value.Stop.Dispose();
            }
            var prior = _jobs.GetValueOrDefault(channel);
            if (request.Ticket is not null && (prior is null || prior.Desktop != desktop || prior.Stack != stack || prior.RequiresPackages && !manage
                || prior.Stop.IsCancellationRequested)) throw Invalid();
            if (prior is not null && operation == "status" && request.Ticket == prior.Observation)
                current = prior;
            else
            {
                if (prior is { Work.IsCompleted: false } || prior is null && _jobs.Count >= 32) throw Invalid();
                Func<CancellationToken, Task<CompanionDecision>> start;
                if (request.Ticket is null) start = ct => stack ? stacks.PreviewAsync(request, ct) : changes.PreviewAsync(request, ct);
                else
                {
                    if (prior is null || request.Ticket != prior.Confirmation || prior.Expires is null) throw Invalid();
                    var previous = prior.Work.GetAwaiter().GetResult();
                    if (operation == "discard" && (previous.Apply is not null || previous.Next is not null))
                    {
                        _jobs.Remove(channel);
                        prior.Cleanup();
                        prior.Stop.Dispose();
                        return new(reply, "done", "Cancelled", "No changes applied.", []);
                    }
                    if (operation == "confirm" && previous.Apply is { } apply) start = apply;
                    else if (operation == "step" && previous is { Next: { } next, Form: { } form }
                             && request.Answers is { } answers && answers.Values.Count == form.Fields.Count
                             && form.Fields.Zip(answers.Values).All(p => p.First.Kind != "option" || p.Second is "0" or "1"))
                        start = ct => next(answers.Values, ct);
                    else throw Invalid();
                }
                token.ThrowIfCancellationRequested();
                prior?.Stop.Dispose();
                if (request.Ticket is null) prior?.Cleanup();
                current = new(operation == "confirm", stack, request.Operation == "stack-packages"
                    || request.Ticket is not null && prior!.RequiresPackages, desktop, lifetime?.ApplicationStopping ?? default) { Work = null! };
                current.Stop.CancelAfter(TimeSpan.FromMinutes(15));
                _jobs[channel] = current;
                current.Work = RunAsync(start, current, prior);
            }
        }
        CompanionDecision decision;
        try { decision = await current.Work.WaitAsync(TimeSpan.FromSeconds(1), token); }
        catch (TimeoutException)
        {
            return new(reply, "working", current.Applying ? "Applying changes…" : "Preparing review…",
                "Working on the connected Host.", [], Ticket: current.Observation);
        }
        lock (_gate)
        {
            if (_jobs.GetValueOrDefault(channel) != current) throw Invalid();
            current.Expires ??= clock.GetUtcNow().AddMinutes(2);
        }
        if (decision.Form is not null)
            return new(reply, "form", decision.Title, decision.Description, [], Ticket: current.Confirmation) { Form = decision.Form };
        return decision.Apply is null
            ? new(reply, decision.Failed ? "error" : "done", decision.Title, decision.Description, [])
            : new(reply, "review", decision.Title, decision.Description, [], Ticket: current.Confirmation);
    }

    private async Task<CompanionDecision> RunAsync(Func<CancellationToken, Task<CompanionDecision>> start, Job job, Job? prior)
    {
        await Task.Yield();
        try
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            var decision = await start(job.Stop.Token);
            job.Release = decision.Release;
            job.Stop.Token.Register(job.Cleanup);
            job.Stop.Token.ThrowIfCancellationRequested();
            if (decision.RequiresDesktop && !job.Desktop)
            {
                job.Cleanup();
                return new("Local approval required", "Review native Worker execution on the Host’s Desktop.", Failed: true);
            }
            // A partial list of removals, permissions or runtime downloads
            // cannot constitute a review. Fail before issuing a ticket.
            if (decision.Description.Length > 20000 || decision.Form is not null && !CompanionManagementRules.ValidForm(decision.Form)
                || JsonSerializer.SerializeToUtf8Bytes(new { decision.Description, decision.Form }).Length > 27500)
            {
                job.Cleanup();
                return new("Review unavailable", "This review is too large or unsupported. Review it on the local Desktop.", Failed: true);
            }
            job.Stop.CancelAfter(TimeSpan.FromMinutes(2));
            return decision;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            job.Cleanup();
            if (job.Stack) return new("Check Stacks", job.Applying
                ? "The result is uncertain. Check the Host library and affected packages before trying again."
                : "The Host couldn’t prepare this Stack. Check the library, package requirements and current selection.", Failed: true);
            return CompanionDecision.Error(job.Applying
                ? "The result is uncertain. Check Installed before making another change."
                : "The Host couldn’t prepare this change. Refresh packages and review again.");
        }
        finally
        {
            prior?.Cleanup();
            lock (_gate) job.Expires = clock.GetUtcNow().AddMinutes(2);
        }
    }

    private static async Task StopAsync(Job job)
    {
        await job.Stop.CancelAsync();
        await job.Work;
        job.Cleanup();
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
