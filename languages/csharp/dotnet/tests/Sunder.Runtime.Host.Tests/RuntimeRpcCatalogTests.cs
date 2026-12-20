using Sunder.Runtime.Host.Services;
using Sunder.Sdk.Rpc;
using Xunit;
using static Sunder.Runtime.Host.Tests.RuntimeRpcBrokerFixture;
using static Sunder.Runtime.Host.Tests.RuntimeRpcTestPackages;

namespace Sunder.Runtime.Host.Tests;

[Collection("Runtime RPC broker")]
public sealed class RuntimeRpcCatalogTests
{
    [Fact]
    public async Task Catalog_ReportsReplayGapAndEvictsSlowSubscriber()
    {
        await using var fixture = new RpcFixture();
        var activation = await fixture.PublishAsync(new TestHandler());
        var subscription = fixture.Catalog.Subscribe(
            fixture.Catalog.Revision,
            fixture.Catalog.GetSnapshot().Sequence);
        await using (subscription)
        {
            for (var generation = 2; generation < 80; generation++)
            {
                fixture.Catalog.DeactivatePackage("provider.package", activation.Provider.ActivationId, faulted: false);
                fixture.Catalog.ActivateSession(activation.Session, generation);
            }
            await Assert.ThrowsAsync<SlowRuntimeStreamConsumerException>(() =>
                DrainAsync(subscription.Reader));
        }

        var page = fixture.Catalog.GetEventPage(afterRevision: 1, afterSequence: 1);
        Assert.True(page.ResetRequired);
        Assert.Empty(page.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogWatch_OverflowRequiresRediscoveryUnlessCancelled(bool cancel)
    {
        await using var fixture = new RpcFixture();
        var activation = await fixture.PublishAsync(new TestHandler());
        await fixture.GrantAsync(SunderRpcProtocol.DiscoverAction);
        var client = fixture.CreateClient(activation.Caller);
        using var cancellation = new CancellationTokenSource();
        await using var watch = client.WatchAsync(0, 0, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await watch.MoveNextAsync());
        Assert.Equal(SunderRpcCatalogEventKind.Added, watch.Current.Kind);

        // Pause the subscriber across a burst larger than its bounded queue.
        for (var i = 0; i <= RuntimeRpcCatalog.SubscriberCapacity / 4; i++)
        {
            fixture.Catalog.DeactivatePackage("provider.package", activation.Provider.ActivationId, faulted: false);
            fixture.Catalog.ActivateSession(activation.Session, fixture.Owner.Generation);
        }
        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.MoveNextAsync().AsTask());
            return;
        }

        do
        {
            Assert.True(await watch.MoveNextAsync());
        }
        while (watch.Current.Kind != SunderRpcCatalogEventKind.ResetRequired);
        Assert.Null(watch.Current.Provider);
        var snapshot = await client.DiscoverAsync("example.rpc");
        Assert.Equal((snapshot.Revision, snapshot.Sequence), (watch.Current.Revision, watch.Current.Sequence));
        Assert.False(await watch.MoveNextAsync());
    }

    [Fact]
    public async Task Catalog_DuplicateProviderIdsFailAtomically()
    {
        var descriptor = Contract();
        var first = CreatePackage("first.package", descriptor, new TestHandler(), usesContract: false);
        var second = CreatePackage("second.package", descriptor, new TestHandler(), usesContract: false);
        var session = CreateSession(first, second);
        using var catalog = new RuntimeRpcCatalog();

        var exception = Assert.Throws<InvalidOperationException>(() => catalog.ActivateSession(session, 1));
        Assert.Contains("more than one", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, catalog.Revision);
        Assert.Empty(catalog.GetSnapshot().Providers);
        await session.DisposeAsync();
    }
}
