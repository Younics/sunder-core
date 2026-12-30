using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

internal static class CompanionAvailability
{
    // Only authenticated presence can distinguish a stopped Runtime from
    // an unreachable Host. Neither result admits an application session.
    internal static async Task<string> CheckAsync(ICompanionConnections connections, RememberedHost host, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var ready = await connections.CheckReadyAsync(host, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return ready ? "Available" : "Runtime stopped";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { return "Offline"; }
    }
}
