using System.Text.Json;
using Sunder.Package.Format;
using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Rpc;
using Xunit;
using static Sunder.Runtime.Host.Tests.RuntimeRpcBrokerFixture;
using static Sunder.Runtime.Host.Tests.RuntimeRpcTestPackages;

namespace Sunder.Runtime.Host.Tests;

[Collection("Runtime RPC broker")]
public sealed class RuntimeRpcCatalogPublicationTests
{
    [Fact]
    public async Task ForeignPublicationCannotRetireTheReceivingOwnersRpcActivations()
    {
        await using var owner = new RpcFixture();
        await using var other = new RpcFixture();
        await owner.PublishAsync(new TestHandler());
        await other.PublishAsync(new TestHandler());
        var original = Assert.Single(owner.Catalog.GetSnapshot().Providers);
        var publication = await other.Owner.PreparePublicationAsync(ActivePackageSession.CreateEmpty(), other.Owner.Generation, default);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await owner.Owner.CommitPublicationAsync(publication, owner.Owner.Sources.Snapshot(), [], []));
            Assert.Equal(original.Endpoint, Assert.Single(owner.Catalog.GetSnapshot().Providers).Endpoint);
            Assert.Equal(other.Owner.Generation, owner.Owner.Generation);
        }
        finally { other.Owner.DiscardPublication(publication); }
    }

    [Fact]
    public async Task AppCallReturningContentWhileItsWorkerIsBeingReplacedDoesNotFaultTheProvider()
    {
        await using var fixture = new RpcFixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contentFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = 0;
        var handler = new TestHandler
        {
            UnaryWithContext = async (context, _, token) =>
            {
                Interlocked.Increment(ref dispatches);
                entered.TrySetResult();
                await finish.Task.WaitAsync(token);
                using var response = new MemoryStream([1]);
                try { await context.RegisterContentAsync(response, new("application/octet-stream", "reply.bin", 1), token); }
                catch (Exception error) { contentFailure.TrySetResult(error); throw; }
                return JsonSerializer.SerializeToElement(new { accepted = true });
            },
        };
        var active = await fixture.PublishAsync(handler, webCaller: true, transform: package =>
            package with { Worker = new PublicationWorker(), ActivationSessionGeneration = 1 });
        var app = await fixture.OpenAppCallerAsync();
        await fixture.GrantAsync("caller.package", app.ManifestSha256, SunderRpcProtocol.InvokeAction, SunderPackageFormat.AppHostRole);
        var endpoint = Assert.Single(fixture.Catalog.GetSnapshot().Providers).Endpoint;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<JsonElement> Invoke() => fixture.Broker.InvokeAppAsync(app.Session.SessionId, endpoint, "messages", "send",
            JsonSerializer.SerializeToElement(new { message = "read" }), null, timeout.Token).AsTask();
        var inFlight = Invoke();
        await entered.Task.WaitAsync(timeout.Token);
        var previous = active.Session.LoadedPackageMap["provider.package"];
        var candidate = CreateSession(active.Session.LoadedPackageMap["caller.package"],
            previous with { Worker = new PublicationWorker(), RuntimeActivationId = Guid.NewGuid(), ActivationSessionGeneration = 2 });
        var publication = await fixture.Owner.PreparePublicationAsync(candidate, fixture.Owner.Generation, timeout.Token);
        try
        {
            finish.SetResult();
            var completed = await Assert.ThrowsAsync<SunderRpcException>(() => inFlight);
            var nested = await contentFailure.Task.WaitAsync(timeout.Token);
            Assert.True(nested is SunderRpcException { Error.Kind: SunderRpcErrorKind.Unavailable }, nested.ToString());
            Assert.Equal(SunderRpcErrorKind.Unavailable, completed.Error.Kind);
            Assert.Equal(SunderRpcDispatchState.PossiblyDispatched, completed.Error.DispatchState);
            Assert.Equal(SunderRpcRetrySafety.Unsafe, completed.Error.RetrySafety);
            var rejected = await Assert.ThrowsAsync<SunderRpcException>(Invoke);
            Assert.Equal("rpc.provider-retired", rejected.Error.Code);
            Assert.True(rejected.IsHostAuthenticated);
            Assert.Equal(SunderRpcDispatchState.NotDispatched, rejected.Error.DispatchState);
            Assert.Equal(SunderRpcRetrySafety.Safe, rejected.Error.RetrySafety);
            Assert.Equal(1, dispatches);
        }
        finally
        {
            fixture.Owner.DiscardPublication(publication);
            await candidate.DisposeAsync();
        }
        Assert.True((await Invoke()).GetProperty("accepted").GetBoolean());
        Assert.Equal(2, dispatches);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("birth")]
    [InlineData("published-generation")]
    [InlineData("activation")]
    [InlineData("worker")]
    [InlineData("successor-birth")]
    [InlineData("successor-worker")]
    [InlineData("retired")]
    public async Task PublicationDrainRequiresExactPreviousAndSuccessorAuthorityAndCancellationReopensAdmission(string mismatch)
    {
        await using var fixture = new RpcFixture();
        await fixture.Owner.State.PublishSessionAsync(ActivePackageSession.CreateEmpty());
        var worker = new PublicationWorker();
        var activation = await fixture.PublishAsync(new TestHandler(), transform: package =>
            package.Descriptor.PackageId == "caller.package"
                ? package with { Worker = worker, ActivationSessionGeneration = 1 }
                : package);
        await fixture.GrantAsync(SunderRpcProtocol.DiscoverAction);
        var previous = activation.Session.LoadedPackageMap["caller.package"];
        var next = mismatch switch
        {
            "successor-birth" => previous with { ActivationSessionGeneration = 2 },
            "successor-worker" => previous with { Worker = new PublicationWorker() },
            _ => previous,
        };
        var successor = CreateSession(next);
        var callerPackage = mismatch switch
        {
            "activation" => previous with { RuntimeActivationId = Guid.NewGuid() },
            "worker" => previous with { Worker = new PublicationWorker() },
            _ => previous,
        };
        var caller = new RuntimeRpcPackageActivation(callerPackage,
            sessionGeneration: mismatch == "published-generation" ? 1 : fixture.Owner.Generation,
            activationGeneration: mismatch == "birth" ? 2 : 1);
        if (mismatch == "retired") await caller.Retire();
        using var held = fixture.Owner.State.AcquireLease();
        using var cancel = new CancellationTokenSource();
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = held.RetirementToken.Register(() => drain.TrySetResult());
        var preparation = fixture.Owner.State.PreparePublicationAsync(successor, fixture.Owner.Generation, cancel.Token);
        try
        {
            await drain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(preparation.IsCompleted);
            Assert.True(fixture.Owner.Generation > previous.ActivationSessionGeneration);
            Assert.Throws<RuntimeUnavailableException>(() => fixture.Owner.State.AcquireLease());
            if (mismatch == "exact")
            {
                using var continuing = fixture.Owner.State.AcquireRpcLease(caller);
                Assert.NotNull(continuing);
                Assert.False(continuing.RetirementToken.IsCancellationRequested);
                Assert.Single((await fixture.CreateClient(activation.Caller).DiscoverAsync("example.rpc")).Providers);
                var forged = await Assert.ThrowsAsync<SunderRpcException>(async () =>
                    await fixture.CreateClient(new("caller.package", Guid.NewGuid())).DiscoverAsync("example.rpc"));
                Assert.Equal(SunderRpcErrorKind.StaleEndpoint, forged.Error.Kind);
            }
            else
            {
                // Only an exact continuing birth gets the temporary-fence mapping;
                // ordinary unavailable/stale handling remains for every mismatch.
                Assert.Throws<RuntimeUnavailableException>(() => fixture.Owner.State.AcquireRpcLease(caller));
            }
        }
        finally
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation);
            held.Dispose();
            await successor.DisposeAsync();
        }
        Assert.Single((await fixture.CreateClient(activation.Caller).DiscoverAsync("example.rpc")).Providers);
        using var reopened = fixture.Owner.State.AcquireRpcLease(new(previous, fixture.Owner.Generation, activationGeneration: 1));
        Assert.NotNull(reopened);
        Assert.Same(activation.Session, reopened.Session);
    }
}
