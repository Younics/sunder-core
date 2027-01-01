using System.Net.Sockets;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

internal sealed class RuntimeHealthProbe : IDisposable
{
    private readonly RuntimeConnectionState _connectionState;
    private readonly RuntimeClientTransport _transport;
    private readonly HttpMessageHandler _hostHandler;
    private readonly bool _ownsTransport;

    public RuntimeHealthProbe(
        RuntimeConnectionState connectionState,
        RuntimeClientTransport? transport = null,
        HttpMessageHandler? hostHandler = null)
    {
        _connectionState = connectionState;
        _ownsTransport = transport is null;
        _transport = transport ?? new RuntimeClientTransport(
            connectionState.GetConnectionInfo,
            policy: new RuntimeClientPolicyOptions { RequestTimeout = TimeSpan.FromSeconds(2) });
        _hostHandler = hostHandler ?? RuntimeHttpHandler.CreateLocal();
    }

    public async Task<RuntimeHandshakeResponse?> TryGetRuntimeHandshakeAsync(
        Uri runtimeUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var session = _connectionState.CurrentSession;
            if (session.RuntimeUrl != RuntimeUrlHelper.Normalize(runtimeUrl)
                || _connectionState.GetConnectionInfo(session) is not { } connection) return null;
            var handshake = await _transport.ProbeHandshakeAsync(connection, deadline.Token).ConfigureAwait(false);
            return connection == _connectionState.GetConnectionInfo(session) ? handshake : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task ShutdownRuntimeAsync(Uri runtimeUrl, CancellationToken cancellationToken)
    {
        var operation = _connectionState.BindLocalOperation(runtimeUrl);
        if (operation is null) return;
        using var host = CreateClient(operation);
        if (await TryGetHostHandshakeAsync(host, runtimeUrl, cancellationToken).ConfigureAwait(false) is not null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await host.ShutdownHostAsync(deadline.Token).ConfigureAwait(false);
            return;
        }

        operation.EnsureCurrent();
        try
        {
            await _transport.ShutdownWithoutProtocolNegotiationAsync(operation.GetConnection, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Direct Runtime replacement verifies that the old process actually stopped.
        }
    }

    public Task<bool> IsRuntimeHealthyAsync(Uri runtimeUrl, CancellationToken cancellationToken)
    {
        // Windows retries a refused TCP connection for several seconds. A
        // successful exclusive bind proves the literal loopback port is free
        // without ever listening. Any uncertainty takes the normal TCP path.
        if (OperatingSystem.IsWindows() && runtimeUrl.Host == "127.0.0.1" && runtimeUrl.Port > 0
            && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    { ExclusiveAddressUse = true };
                probe.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, runtimeUrl.Port));
                return Task.FromResult(false);
            }
            catch (SocketException) { }
        }
        return CanConnectAsync(runtimeUrl, cancellationToken);
    }

    internal async Task<bool?> CheckSupervisorPermissionAsync(Uri runtimeUrl, string expectedDeployment,
        string permission, CancellationToken token)
    {
        var operation = _connectionState.BindLocalOperation(runtimeUrl)
            ?? throw new InvalidOperationException("The local Supervisor is unavailable.");
        var connection = operation.GetConnection();
        if (connection.AppManagedSupervisorInstanceId is not { } instance || instance == Guid.Empty
            || connection.IpcEndpoint is not null)
            throw new InvalidOperationException("The local Supervisor is unavailable.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = CreateClient(operation);
        var host = await client.GetHandshakeAsync(deadline.Token).ConfigureAwait(false);
        if (host.SupervisorInstanceId != instance || host.DeploymentIdentity != expectedDeployment)
            throw new InvalidOperationException("The active Supervisor deployment changed.");
        var result = await client.CheckPermissionAsync(host, permission, deadline.Token).ConfigureAwait(false);
        operation.EnsureCurrent();
        return result.Granted;
    }

    internal async Task<HostRuntimeStatus?> TryGetHostStatusAsync(
        Uri runtimeUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            var operation = _connectionState.BindLocalOperation(runtimeUrl);
            if (operation is null) return null;
            using var host = CreateClient(operation);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            var status = await host.GetStatusAsync(deadline.Token).ConfigureAwait(false);
            operation.EnsureCurrent();
            return status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> TryEnsureSupervisedRuntimeStartedAsync(
        Uri runtimeUrl,
        CancellationToken cancellationToken)
        => await TrySetSupervisedRuntimeStateAsync(
                runtimeUrl,
                TimeSpan.FromMinutes(2),
                "start",
                static status => status.State == HostRuntimeState.Ready,
                static (host, request, token) => host.SubmitStartRuntimeAsync(request, token),
                cancellationToken)
            .ConfigureAwait(false);

    public async Task<bool> TryStopSupervisedRuntimeAsync(
        Uri runtimeUrl,
        CancellationToken cancellationToken)
        => await TrySetSupervisedRuntimeStateAsync(
                runtimeUrl,
                TimeSpan.FromSeconds(90),
                "stop",
                static status => status.State == HostRuntimeState.Stopped
                                 && status.DesiredState == HostRuntimeDesiredState.Stopped,
                static (host, request, token) => host.SubmitStopRuntimeAsync(request, token),
                cancellationToken)
            .ConfigureAwait(false);

    internal Task<bool> TryRestartSupervisedRuntimeAsync(Uri runtimeUrl, CancellationToken cancellationToken)
        => TrySetSupervisedRuntimeStateAsync(runtimeUrl, TimeSpan.FromMinutes(2), "restart",
            static _ => false, static (host, request, token) => host.SubmitRestartRuntimeAsync(request, token), cancellationToken);

    private async Task<bool> TrySetSupervisedRuntimeStateAsync(
        Uri runtimeUrl,
        TimeSpan timeout,
        string operationName,
        Func<HostRuntimeStatus, bool> isComplete,
        Func<HostManagementClient, HostLifecycleRequest, CancellationToken, Task<HostLifecycleSubmission>> submit,
        CancellationToken cancellationToken)
    {
        var command = _connectionState.BindLocalOperation(runtimeUrl);
        if (command is null) return false;
        using var host = CreateClient(command);
        var handshake = await TryGetHostHandshakeAsync(host, runtimeUrl, cancellationToken).ConfigureAwait(false);
        command.EnsureCurrent();
        if (handshake is null)
        {
            return false;
        }

        if (HostProtocolCompatibility.GetManagedSupervisorIncompatibility(handshake) is { } incompatibility)
        {
            throw new InvalidOperationException(incompatibility);
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var mutationId = Guid.NewGuid();
            while (true)
            {
                var status = await host.GetStatusAsync(deadline.Token).ConfigureAwait(false);
                command.EnsureCurrent();
                if (status.ActiveOperationId is not null)
                {
                    await host.WaitForOperationAsync(
                        await host.GetOperationAsync(status.ActiveOperationId, deadline.Token).ConfigureAwait(false),
                        deadline.Token).ConfigureAwait(false);
                    continue;
                }
                if (isComplete(status))
                {
                    return true;
                }
                if (IsTransitional(status.State))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token).ConfigureAwait(false);
                    continue;
                }

                var request = new HostLifecycleRequest(mutationId, status.DeploymentGeneration);
                try
                {
                    var submission = await submit(host, request, deadline.Token).ConfigureAwait(false);
                    var operation = await host.WaitForOperationAsync(submission.Operation, deadline.Token).ConfigureAwait(false);
                    command.EnsureCurrent();
                    if (operation.State != HostOperationState.Succeeded)
                        throw new HostOperationFailedException(operation);
                    return true;
                }
                catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Conflict)
                {
                    // Startup reconciliation may have advanced the generation while submission waited.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var diagnostic = exception is HostOperationFailedException failure
                ? $" ({failure.Operation.FailureCode ?? "host.lifecycle-operation-failed"}): {failure.Operation.Message ?? failure.Operation.State.ToString()}"
                : ".";
            throw new InvalidOperationException(
                $"Sunder Host at '{runtimeUrl}' could not {operationName} its Runtime worker{diagnostic}",
                exception);
        }
    }

    private HostManagementClient CreateClient(RuntimeConnectionState.LocalHostOperation operation)
        => new(operation.GetConnection, _hostHandler, disposeHandler: false);

    internal async Task<HostHandshakeResponse?> TryGetHostHandshakeAsync(
        Uri runtimeUrl, CancellationToken cancellationToken)
    {
        var operation = _connectionState.BindLocalOperation(runtimeUrl);
        if (operation is null) return null;
        using var host = CreateClient(operation);
        var handshake = await TryGetHostHandshakeAsync(host, runtimeUrl, cancellationToken).ConfigureAwait(false);
        operation.EnsureCurrent();
        return handshake;
    }

    private static async Task<HostHandshakeResponse?> TryGetHostHandshakeAsync(
        HostManagementClient host,
        Uri runtimeUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            return await host.GetHandshakeAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception exception)
        {
            if (!await CanConnectAsync(runtimeUrl, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            throw new InvalidOperationException(
                $"The service at '{runtimeUrl}' was reachable but its Sunder Host identity could not be verified.",
                exception);
        }
    }

    private static async Task<bool> CanConnectAsync(Uri runtimeUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(runtimeUrl.Host, runtimeUrl.Port, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTransitional(HostRuntimeState state)
        => state is HostRuntimeState.Starting
            or HostRuntimeState.Stopping
            or HostRuntimeState.Restarting;

    private sealed class HostOperationFailedException(HostOperationDescriptor operation)
        : InvalidOperationException($"Host lifecycle operation '{operation.OperationId}' failed"
            + (operation.FailureCode is null ? string.Empty : $" ({operation.FailureCode})")
            + $": {operation.Message ?? operation.State.ToString()}")
    {
        internal HostOperationDescriptor Operation { get; } = operation;
    }

    public void Dispose()
    {
        _hostHandler.Dispose();
        if (_ownsTransport)
        {
            _transport.Dispose();
        }
    }
}
