using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

public sealed partial class RuntimeApiClient
{
    public Task<RuntimeRegistryAuthStartResponse> StartRegistryAuthAsync(RuntimeRegistryAuthStartRequest request, CancellationToken cancellationToken = default)
        => _management.StartRegistryAuthAsync(request, cancellationToken);

    public Task<RuntimeRegistryAuthSessionStatus?> GetRegistryAuthSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        => _management.GetRegistryAuthSessionAsync(sessionId, cancellationToken);

    public Task<RuntimeRegistryAuthStatus> GetRegistryAuthStatusAsync(string registryOrigin, CancellationToken cancellationToken = default)
        => _management.GetRegistryAuthStatusAsync(registryOrigin, cancellationToken);

    public Task<RuntimeRegistryAuthStatus> LogoutRegistryAsync(string registryOrigin, CancellationToken cancellationToken = default)
        => _management.LogoutRegistryAsync(registryOrigin, cancellationToken);

    public Task<RuntimeRegistryResolveInstallPlanResponse> ResolveRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        => _management.ResolveRegistryPackagePlanAsync(request, cancellationToken);

    public Task<RuntimeRegistryPackageChangeResult> InstallRegistryPackageAsync(RuntimeRegistryPackageRequest request, CancellationToken cancellationToken = default)
        => _management.InstallRegistryPackageAsync(request, cancellationToken);

    public Task<RuntimeRegistryPackageChangeResult> ApplyRegistryPackagePlanAsync(RuntimeRegistryPackageBatchRequest request, CancellationToken cancellationToken = default)
        => _management.ApplyRegistryPackagePlanAsync(request, cancellationToken);

    public Task<RuntimeRegistryPackageChangeResult> UpdateRegistryPackagesAsync(RuntimeRegistryUpdateRequest request, CancellationToken cancellationToken = default)
        => _management.UpdateRegistryPackagesAsync(request, cancellationToken);

    public async Task<IReadOnlyList<RuntimePackageUpdateObservation>?> DiscoverPackageUpdatesAsync(CancellationToken token)
    {
        if (!(await GetRuntimeHandshakeAsync(token)).SupportedFeatures.Contains(RuntimeProtocolFeatures.BulkPackageUpdateDiscoveryV1))
            return null;
        var result = await _management.UpdateRegistryPackagesAsync(new(DryRun: true) { DiscoverUpdates = true, ReviewDependents = true }, token);
        if (!result.Success && result.ErrorCode != RuntimeRegistryErrorCode.NotFound) throw new InvalidOperationException(result.Message);
        return result.UpdateObservations;
    }

    public Task<RuntimeRegistryPackageChangeResult> AdoptRegistryPackageSourceAsync(RuntimeRegistrySourceAdoptionRequest request, CancellationToken cancellationToken = default)
        => _management.AdoptRegistryPackageSourceAsync(request, cancellationToken);

    public Task<RegistryPackageStarResponse> SetRegistryPackageStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default)
        => _management.SetRegistryPackageStarAsync(request, cancellationToken);

    public Task<RegistryStackStarResponse> SetRegistryStackStarAsync(RuntimeRegistryStarRequest request, CancellationToken cancellationToken = default)
        => _management.SetRegistryStackStarAsync(request, cancellationToken);

    public Task<RegistryPublishStackResponse> PublishRegistryStackAsync(RuntimeRegistryPublishRequest request, CancellationToken cancellationToken = default)
        => _management.PublishRegistryStackAsync(request, cancellationToken);

    public Task<RegistryStackManagementOperationResponse> SetRegistryStackVisibilityAsync(RuntimeRegistryStackVisibilityRequest request, CancellationToken cancellationToken = default)
        => _management.SetRegistryStackVisibilityAsync(request, cancellationToken);
}
