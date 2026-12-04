using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;

namespace Sunder.App.Services;

internal static class AppManagedHostQuit
{
    internal static async Task RequestAsync(RuntimeConnectionInfo? connection, CancellationToken token, HttpMessageHandler? handler = null)
    {
        if (connection?.AppManagedSupervisorInstanceId is not { } instanceId || instanceId == Guid.Empty
            || !connection.RuntimeUrl.IsLoopback || connection.IpcEndpoint is not null) return;
        // Cleanup can outlive the Host. Both requests use the connection captured
        // on Quit, including its instance even if a replacement reuses the token.
        using var host = new HostManagementClient(() => connection, handler);
        HostHandshakeResponse handshake;
        try { handshake = await host.GetHandshakeAsync(token).ConfigureAwait(false); }
        catch (HttpRequestException) { return; } // Offline, standalone or already exited.
        if (handshake.SupervisorInstanceId != instanceId
            || HostProtocolCompatibility.GetIncompatibility(handshake, HostProtocolFeatures.AppManagedQuitV1) is not null) return;
        await host.ShutdownAppManagedHostAsync(instanceId, token).ConfigureAwait(false);
    }
}
