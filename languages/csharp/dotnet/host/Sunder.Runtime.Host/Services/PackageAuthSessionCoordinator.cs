using Sunder.Runtime.Contracts;
using Sunder.Sdk.Callbacks;
using static Sunder.Runtime.Host.Services.PackageProtocolMapper;
using ProtocolCallbackState = Sunder.Runtime.Contracts.PackageCallbackSessionState;

namespace Sunder.Runtime.Host.Services;

internal sealed class PackageAuthSessionCoordinator(
    PackageSessionState sessionState,
    PackageCallbackSessionCoordinator callbacks,
    Func<string, PackageActivationIdentity, long, Exception, string, bool> tryHandleAuthFault)
{
    public Task<PackageAuthStatusResponse?> GetPackageAuthStatusAsync(
        PackageSessionLease lease,
        string packageId,
        CancellationToken cancellationToken = default)
        => RunAuthOperationAsync(lease, packageId, disconnect: false, cancellationToken);

    public Task<PackageAuthStatusResponse?> DisconnectPackageAsync(
        PackageSessionLease lease,
        string packageId,
        CancellationToken cancellationToken = default)
        => RunAuthOperationAsync(lease, packageId, disconnect: true, cancellationToken);

    private async Task<PackageAuthStatusResponse?> RunAuthOperationAsync(
        PackageSessionLease lease,
        string packageId,
        bool disconnect,
        CancellationToken cancellationToken)
    {
        var loadedPackage = sessionState.GetLoadedPackage(lease, packageId);
        if (loadedPackage?.AuthHandler is null) return null;
        lease.ThrowIfRetired();
        var activationIdentity = lease.GetPackageActivationIdentity(loadedPackage);
        using var linked = lease.CreateLinkedCancellation(cancellationToken);
        try
        {
            var status = disconnect
                ? await loadedPackage.AuthHandler.DisconnectAsync(linked.Token)
                : await loadedPackage.AuthHandler.GetStatusAsync(linked.Token);
            lease.ThrowIfRetired();
            return ToProtocolAuthStatus(status);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            var action = disconnect ? "disconnect package authorization" : "read package auth status";
            if (!tryHandleAuthFault(packageId, activationIdentity, lease.Generation, exception, action))
                lease.ThrowIfRetired();
            return new PackageAuthStatusResponse(
                packageId,
                Sunder.Runtime.Contracts.PackageAuthStatusKind.Failed,
                exception.Message,
                CanAuthorize: false,
                CanDisconnect: false);
        }
    }

    public async Task<PackageAuthSessionStartResponse?> StartPackageAuthAsync(
        PackageSessionLease lease,
        string packageId,
        PackageCallbackServer callbackServer,
        CancellationToken cancellationToken = default)
    {
        var status = await callbacks.StartAsync(
            lease,
            packageId,
            PackageCallbackHandlerIds.Authentication,
            parameters: null,
            callbackServer,
            cancellationToken);
        return status is null ? null : new PackageAuthSessionStartResponse(
            status.PackageId,
            status.CallbackSessionId,
            PackageAuthFlowKind.Browser,
            status.LaunchUri ?? string.Empty,
            status.Message,
            status.ExpiresAtUtc);
    }

    public PackageAuthSessionStatusResponse? GetPackageAuthSessionStatus(
        PackageSessionLease lease,
        string packageId,
        string authSessionId)
    {
        var status = callbacks.GetStatus(lease, packageId, authSessionId);
        return status is null ? null : new PackageAuthSessionStatusResponse(
            status.PackageId,
            status.CallbackSessionId,
            status.State switch
            {
                ProtocolCallbackState.Pending => PackageAuthSessionState.Pending,
                ProtocolCallbackState.Completed => PackageAuthSessionState.Connected,
                ProtocolCallbackState.Cancelled => PackageAuthSessionState.Cancelled,
                ProtocolCallbackState.Expired => PackageAuthSessionState.Expired,
                _ => PackageAuthSessionState.Failed,
            },
            status.Message,
            status.LaunchUri,
            status.ExpiresAtUtc);
    }

    public Task<bool> CompletePackageAuthSessionAsync(
        PackageSessionLease lease,
        string authSessionId,
        IReadOnlyDictionary<string, string?> queryValues,
        CancellationToken cancellationToken = default)
        => callbacks.CompleteAsync(lease, authSessionId, queryValues, cancellationToken);
}
