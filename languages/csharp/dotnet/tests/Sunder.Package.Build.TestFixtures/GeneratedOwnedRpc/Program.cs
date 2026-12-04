using System.Runtime.CompilerServices;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Packaging;
using Sunder.Sdk.Services;
using Sunder.Sdk.Worker;

[assembly: SunderPackage(Id = "example.generated", Name = "Implementation-First RPC Fixture")]

namespace Example.Generated;

internal static class Program
{
    public static Task Main() => SunderWorker.RunAsync(context =>
        new SunderWorkerOptions([new GreetingService(context.State).CreateSunderRpcProviderRegistration()]));
}

[SunderService]
public sealed partial class GreetingService(IPackageKeyValueStore state)
{
    private readonly TaskCompletionSource<string> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _deliveries = new(1, 1);

    public ValueTask<GreetingResult> GreetAsync(GreetingRequest request)
        => ValueTask.FromResult(new GreetingResult { Message = request.Name });

    public async IAsyncEnumerable<string> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return "Listening";
        yield return await _reply.Task.WaitAsync(cancellationToken);
    }

    public async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        await _deliveries.WaitAsync(cancellationToken);
        try
        {
            // Restarting the worker must not overwrite evidence of an earlier delivery.
            var existing = await state.ListKeysAsync("reply.", cancellationToken);
            await state.SetValueAsync($"reply.{existing.Count + 1}", message, cancellationToken);
            _reply.TrySetResult(message);
        }
        finally { _deliveries.Release(); }
    }
}

public sealed record GreetingRequest
{
    public required string Name { get; init; }
}

public sealed record GreetingResult
{
    public required string Message { get; init; }
}
