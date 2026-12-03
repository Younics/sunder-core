using System.Text.Json;
using System.Text.Json.Nodes;
using Sunder.Sdk.Rpc;
using Sunder.Sdk.Worker.Tests.TestSupport;

namespace Sunder.Sdk.Worker.Tests;

public sealed partial class WorkerOperationalOutcomeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequiredReferenceRetiresBeforeHostCancel(bool operationalOutcomes)
    {
        var contract = SunderRpcContractDescriptor.Parse("""
            {"descriptorVersion":1,"schemaProfile":"sunder.rpc.values.v1","contractId":"test.target","version":"1.0.0",
             "errors":{},"services":{"target":{"methods":{"get":{"kind":"unary","idempotency":"none","errors":[],
             "requestSchema":{"$ref":"#/$defs/Value"},"responseSchema":{"$ref":"#/$defs/Value"}}}}},
             "$defs":{"Value":{"type":"string"}}}
            """u8);
        var activation = Guid.NewGuid();
        var locator = JsonSerializer.SerializeToNode(new
        {
            packageId = "test.target", packageVersion = "1.0.0", providerId = "test.target.provider",
            contractId = contract.ContractId, contractVersion = contract.Version,
            descriptorSha256 = contract.Sha256, abiSha256 = contract.AbiSha256,
            activationId = activation, activationEpoch = 1, sessionGeneration = 1, endpoint = "rpc1_target",
        })!.AsObject();
        var snapshot = locator.DeepClone().AsObject();
        snapshot.Remove("endpoint");
        snapshot["activationId"] = activation.ToString("N");
        snapshot["endpointReference"] = "rpc1_target";
        snapshot["catalogRevision"] = 1;
        snapshot["state"] = "active";
        snapshot["faultCode"] = null;

        SunderRpcServiceBindingLifetime? bindings = null;
        await using var worker = new WorkerHarness(context =>
        {
            bindings = new(context.Rpc);
            return new([WorkerHarness.Registration(new TestRpcHandler
            {
                Unary = (_, _, method, request, _) => method == "healthy"
                    ? ValueTask.FromResult(request.Clone())
                    : throw new OperationCanceledException(new CancellationToken(canceled: true)),
                Stream = (invocation, _, _, request, _) => Observe(invocation, request, context.Rpc),
            })]);
        }, operationalOutcomesV1: operationalOutcomes);
        await worker.HandshakeAndActivateAsync();
        await using var receiver = bindings!;
        await worker.SendInvocationAsync("outer", "server-stream", "watch", locator);
        string? watch = null;
        while (true)
        {
            using var message = await worker.ReadAsync();
            var frame = message.RootElement;
            var type = frame.GetProperty("type").GetString();
            var id = frame.GetProperty("id").GetString();
            if (type == "worker.event")
            {
                Assert.Equal("outer", id);
                Assert.Equal("enrolled", frame.GetProperty("value").GetString());
                break;
            }
            if (type == "worker.watch")
            {
                watch = id;
                continue;
            }
            if (type == "worker.get-provider")
                await worker.SendAsync(new { type = "host.result", id, value = snapshot });
            else
            {
                Assert.Equal("worker.discover", type);
                await worker.SendAsync(new { type = "host.result", id, value = new
                    { revision = 1, sequence = 1, resetRequired = false, providers = new[] { snapshot } } });
            }
        }
        Assert.NotNull(watch);
        snapshot["catalogRevision"] = 2;
        snapshot["state"] = "inactive";
        await worker.SendAsync(new { type = "host.event", id = watch, value = new
            { revision = 2, sequence = 2, kind = "deactivated", provider = snapshot } });
        if (operationalOutcomes) await AssertOperationalAsync(worker, "outer", "unavailable");
        else await AssertProviderFaultAsync(worker, "outer");
        await AssertHealthyAsync(worker);

        // A different invocation which cancels itself has no participant-retirement evidence.
        await worker.SendInvocationAsync("independent", "unary", "cancel-locally");
        await AssertProviderFaultAsync(worker, "independent");
        var stopping = receiver.DisposeAsync().AsTask();
        using (var cancelled = await worker.ReadAsync())
        {
            Assert.Equal("worker.cancel", cancelled.RootElement.GetProperty("type").GetString());
            Assert.Equal(watch, cancelled.RootElement.GetProperty("id").GetString());
        }
        await worker.SendAsync(new { type = "host.complete", id = watch });
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.ShutdownAsync();

        async IAsyncEnumerable<JsonElement> Observe(SunderRpcInvocationContext invocation, JsonElement request, ISunderRpcClient client)
        {
            await using var operation = SunderRpcMarshallingContext.ForInvocation(invocation, client, bindings);
            operation.AddServiceReference<object>(contract, "target", bindings!, static (_, _, _) => new object());
            await operation.PrepareServiceReferenceAsync<object>(request);
            yield return JsonSerializer.SerializeToElement("enrolled");
            await Task.Delay(Timeout.InfiniteTimeSpan, operation.CancellationToken);
        }
    }
}
