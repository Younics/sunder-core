using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Client;

public sealed partial class RuntimeManagementClient
{
    public Task<PackageInformationDescriptor> GetPackageInformationAsync(string packageId, CancellationToken token = default)
        => GetRequiredAsync<PackageInformationDescriptor>($"packages/{Uri.EscapeDataString(packageId)}/information", token);

    public async Task<IReadOnlyList<InstalledPackageDescriptor>> GetInstalledPackagesAsync(CancellationToken token = default)
        => await GetRequiredAsync<IReadOnlyList<InstalledPackageDescriptor>>("packages/installed", token).ConfigureAwait(false);

    public async Task<PackageOperationResult> ApplyLocalPackageAsync(
        string packagePath,
        string packageId,
        bool allowDowngrade,
        bool reinstall,
        CancellationToken token = default)
        => await ApplyLocalPackageAsync(
            packagePath,
            packageId,
            allowDowngrade,
            reinstall,
            capabilityConsent: null,
            token).ConfigureAwait(false);

    public async Task<PackageOperationResult> ApplyLocalPackageAsync(
        string packagePath,
        string packageId,
        bool allowDowngrade,
        bool reinstall,
        PackageCapabilityConsent? capabilityConsent,
        CancellationToken token = default)
    {
        var installed = await GetInstalledPackagesAsync(token).ConfigureAwait(false);
        var kind = installed.Any(item => string.Equals(item.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
            ? PackageStoreMutationKind.Upgrade
            : PackageStoreMutationKind.Install;
        var upload = await UploadAsync(packagePath, "uploads/packages", "application/vnd.sunder.package", token).ConfigureAwait(false);
        using var stageResponse = await _transport.PostAsJsonAsync(
            CreateUri("packages/store/stage"),
            new PackageStoreStageRequest([new PackageStoreMutationRequest(
                kind,
                kind == PackageStoreMutationKind.Upgrade ? packageId : null,
                upload.UploadId,
                allowDowngrade,
                reinstall,
                CapabilityConsent: capabilityConsent)]),
            token).ConfigureAwait(false);
        var stage = await _responses.ReadRequiredJsonAsync<PackageStoreStageResult>(stageResponse, token).ConfigureAwait(false);
        if (!stage.Success || stage.StageId is null)
        {
            return stage.OperationResult;
        }

        return await CommitPackageStageAsync(stage.StageId, stage.OperationResult, token).ConfigureAwait(false);
    }

    private async Task<ContentUploadDescriptor> UploadAsync(
        string filePath,
        string endpoint,
        string contentType,
        CancellationToken token,
        string? requiredFeature = null,
        Func<RuntimeConnectionInfo>? expectedConnection = null,
        string? reviewedHash = null)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (reviewedHash is not null && stream.Length is <= 0 or > RuntimeStackLibrarySnapshot.MaximumArchiveBytes)
            throw new InvalidDataException("The reviewed Stack size is invalid.");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).ToLowerInvariant();
        if (reviewedHash is not null && hash != reviewedHash)
            throw new InvalidDataException("The reviewed Stack has changed.");
        stream.Position = 0;
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Headers.ContentLength = stream.Length;
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            { FileNameStar = reviewedHash is null ? Path.GetFileName(filePath) : "shared.sunderstack" };
        content.Headers.Add("X-Content-SHA256", hash);
        using var request = new HttpRequestMessage(HttpMethod.Post, CreateUri(endpoint)) { Content = content };
        if (expectedConnection is not null)
            request.Options.Set(RuntimeAuthenticatedHttpMessageHandler.ExpectedConnectionKey, expectedConnection);
        if (requiredFeature is not null)
        {
            request.Options.Set(
                RuntimeAuthenticatedHttpMessageHandler.RequiredFeaturesKey,
                new[] { requiredFeature });
        }
        using var response = await _transport.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<ContentUploadDescriptor>(response, token).ConfigureAwait(false);
    }

}
