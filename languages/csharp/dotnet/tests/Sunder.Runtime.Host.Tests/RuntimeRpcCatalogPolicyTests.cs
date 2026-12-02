using System.Text.Json;
using Sunder.Sdk.Rpc;
using Xunit;
using static Sunder.Runtime.Host.Tests.RuntimeRpcBrokerFixture;

namespace Sunder.Runtime.Host.Tests;

[Collection("Runtime RPC broker")]
public sealed class RuntimeRpcCatalogPolicyTests
{
    [Fact]
    public async Task InstalledCallerAndProviderCommunicateWithoutRegistryEvidence()
    {
        await using var fixture = new RpcFixture();
        var count = 0;
        var activation = await fixture.PublishAsync(new TestHandler { Unary = (_, _) =>
        {
            count++;
            return ValueTask.FromResult(JsonSerializer.SerializeToElement(new { accepted = true }));
        } });
        await fixture.GrantAsync(SunderRpcProtocol.DiscoverAction);
        await fixture.GrantAsync(SunderRpcProtocol.InvokeAction);
        var client = fixture.CreateClient(activation.Caller);
        var endpoint = Assert.Single((await client.DiscoverAsync("example.rpc")).Providers).Endpoint;
        await client.InvokeAsync(endpoint, "messages", "send", JsonSerializer.SerializeToElement(new { message = "offline" }));
        Assert.Equal(1, count);
    }
}
