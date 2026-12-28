using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Client;

public sealed partial class RuntimeManagementClient
{
    public async Task<bool> IsRuntimeHealthyAsync(CancellationToken token = default)
    {
        try
        {
            using var response = await _transport.GetAsync(
                CreateUri("health"),
                cancellationToken: token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task ShutdownAsync(CancellationToken token = default)
    {
        using var response = await _transport.PostAsync(CreateUri("system/shutdown"), null, token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ActivePackageDescriptor>> GetActivePackagesAsync(CancellationToken token = default)
        => GetRequiredAsync<IReadOnlyList<ActivePackageDescriptor>>("packages/active", token);

    public Task<IReadOnlyList<SessionPackageDescriptor>> GetSessionPackagesAsync(CancellationToken token = default)
        => GetRequiredAsync<IReadOnlyList<SessionPackageDescriptor>>("packages/session", token);

    public Task<RuntimeHandshakeResponse> GetRuntimeHandshakeAsync(CancellationToken token = default)
        => _transport.RefreshHandshakeAsync(token);

    public Task<DevPackageOwnerLeaseResponse> ReplaceDevPackageOwnerAsync(
        string ownerId,
        DevPackageOwnerMutationRequest request,
        CancellationToken token = default)
        => SendDevPackageOwnerAsync<DevPackageOwnerMutationRequest, DevPackageOwnerLeaseResponse>(
            HttpMethod.Put,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}",
            request,
            token);

    public Task<DevPackageOwnerLeaseResponse> HeartbeatDevPackageOwnerAsync(
        string ownerId,
        DevPackageOwnerHeartbeatRequest request,
        CancellationToken token = default)
        => SendDevPackageOwnerAsync<DevPackageOwnerHeartbeatRequest, DevPackageOwnerLeaseResponse>(
            HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/heartbeat",
            request,
            token);

    public async Task ReleaseDevPackageOwnerAsync(
        string ownerId,
        DevPackageOwnerReleaseRequest request,
        CancellationToken token = default)
    {
        using var message = CreateDevPackageOwnerRequest(
            HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/release",
            request);
        using var response = await _transport.SendAsync(message, cancellationToken: token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
    }

    public Task<PackageLifecycleStageResult> StageDevPackageOwnerReleaseAsync(
        string ownerId, DevPackageOwnerReleaseStageRequest request, CancellationToken token = default)
        => SendDevPackageOwnerAsync<DevPackageOwnerReleaseStageRequest, PackageLifecycleStageResult>(HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/release/stage", request, token);

    public Task<DevPackageOwnerReleaseResult> CommitDevPackageOwnerReleaseAsync(
        string ownerId, DevPackageOwnerReleaseCommitRequest request, CancellationToken token = default)
        => SendDevPackageOwnerAsync<DevPackageOwnerReleaseCommitRequest, DevPackageOwnerReleaseResult>(HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/release/commit", request, token);

    public Task<DevPackageOwnerReloadStageResult> StageDevPackageOwnerReloadAsync(
        string ownerId, DevPackageOwnerReloadStageRequest request, CancellationToken token = default)
        => SendDevPackageOwnerAsync<DevPackageOwnerReloadStageRequest, DevPackageOwnerReloadStageResult>(HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/reload/stage", request, token);

    public Task<DevPackageOwnerReloadResult> CommitDevPackageOwnerReloadAsync(
        string ownerId, DevPackageOwnerReloadCommitRequest request, CancellationToken token = default)
        => SendDevPackageOwnerAsync<DevPackageOwnerReloadCommitRequest, DevPackageOwnerReloadResult>(HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/reload/commit", request, token);

    public async Task DiscardDevPackageOwnerReloadAsync(
        string ownerId, DevPackageOwnerReloadCommitRequest request, CancellationToken token = default)
    {
        using var message = CreateDevPackageOwnerRequest(HttpMethod.Post,
            $"dev-package-owners/{Uri.EscapeDataString(ownerId)}/reload/discard", request);
        using var response = await _transport.SendAsync(message, cancellationToken: token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
    }

    public Task<RuntimeShellNavigationSnapshot> GetShellNavigationAsync(
        CancellationToken token = default, Func<RuntimeConnectionInfo>? expectedConnection = null)
        => GetRequiredAsync<RuntimeShellNavigationSnapshot>(
            "shell/navigation", RuntimeProtocolFeatures.ShellNavigationV1, token, expectedConnection);

    public Task<RuntimeShellNavigationCommit> UpdateShellNavigationAsync(
        RuntimeShellNavigationUpdate update, CancellationToken token = default, Func<RuntimeConnectionInfo>? expectedConnection = null)
        => PostAsync<RuntimeShellNavigationUpdate, RuntimeShellNavigationCommit>(
            "shell/navigation", update, RuntimeProtocolFeatures.ShellNavigationV1, token, expectedConnection);

    public Task<RuntimeEventSnapshot> GetRuntimeEventSnapshotAsync(
        long afterSequenceId = 0,
        CancellationToken token = default)
        => GetRequiredAsync<RuntimeEventSnapshot>(
            $"runtime-events/snapshot?after={Math.Max(0, afterSequenceId)}",
            token);

    public IAsyncEnumerable<RuntimeEventDescriptor> StreamRuntimeEventsAsync(
        long afterSequenceId,
        CancellationToken token = default)
        => ReadSseAsync<RuntimeEventDescriptor>("runtime-events/stream", afterSequenceId, token);

    public Task<PackageLogSnapshot> GetPackageLogSnapshotAsync(
        long afterSequenceId = 0,
        int limit = 500,
        CancellationToken token = default)
        => GetRequiredAsync<PackageLogSnapshot>(
            $"package-logs/snapshot?after={Math.Max(0, afterSequenceId)}&limit={Math.Clamp(limit, 1, 1000)}",
            token);

    public IAsyncEnumerable<PackageLogEntryDescriptor> StreamPackageLogsAsync(
        long afterSequenceId,
        CancellationToken token = default)
        => ReadSseAsync<PackageLogEntryDescriptor>("package-logs/stream", afterSequenceId, token);

    public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetActivePackageUiSnapshotsAsync(
        string appRid,
        CancellationToken token = default)
        => GetRequiredAsync<IReadOnlyList<PackageUiSnapshotDescriptor>>(
            $"packages/ui-snapshots?appRid={Uri.EscapeDataString(appRid)}",
            RuntimeProtocolFeatures.TargetAwarePackageSnapshotsV1,
            token);

    public Task<IReadOnlyList<PackageUiSnapshotDescriptor>> GetStagedPackageUiSnapshotsAsync(
        string stageId,
        string appRid,
        CancellationToken token = default)
        => GetRequiredAsync<IReadOnlyList<PackageUiSnapshotDescriptor>>(
            $"packages/session/stage/{Uri.EscapeDataString(stageId)}/ui-snapshots?appRid={Uri.EscapeDataString(appRid)}",
            RuntimeProtocolFeatures.TargetAwarePackageSnapshotsV1,
            token);

    public async Task DownloadPackageUiSnapshotAsync(
        PackageUiSnapshotDescriptor snapshot,
        Stream destination,
        long maxBytes,
        CancellationToken token = default)
    {
        if (snapshot.SourceKind == PackageSourceKind.Installed || snapshot.ProjectionReference is not null)
        {
            throw new InvalidOperationException(
                "Installed package UI projections are acquired from the shared Runtime cache and cannot be downloaded.");
        }
        if (string.IsNullOrWhiteSpace(snapshot.SnapshotUri))
        {
            throw new InvalidDataException("Development package UI snapshot has no transfer URI.");
        }
        using var response = await _transport.GetAsync(
            CreateUri(snapshot.SnapshotUri),
            HttpCompletionOption.ResponseHeadersRead,
            token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
        await CopyBoundedAsync(response.Content, destination, maxBytes, token).ConfigureAwait(false);
    }

    public Uri CreatePackageAssetUri(string packageId, string assetPath)
        => CreateUri($"packages/{Uri.EscapeDataString(packageId)}/assets/{EscapeRelativePath(assetPath)}");

    public async Task DownloadContentAsync(
        ContentDownloadDescriptor download,
        string destinationPath,
        CancellationToken token = default)
    {
        if (download.Length < 0)
        {
            throw new InvalidDataException("Runtime download declared an invalid length.");
        }

        using var response = await _transport.GetAsync(
            CreateUri(download.DownloadUri),
            HttpCompletionOption.ResponseHeadersRead,
            token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await VerifiedFileTransfer.PublishAsync(
            source,
            destinationPath,
            Math.Max(1, download.Length),
            download.Length,
            download.ContentHash,
            "Runtime download",
            token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<PackageSettingsSchemaDescriptor>> GetPackageSettingsSchemasAsync(CancellationToken token = default)
        => GetRequiredAsync<IReadOnlyList<PackageSettingsSchemaDescriptor>>("packages/settings/schemas", token);

    public async Task<PackageSettingsValuesResponse?> GetPackageSettingsValuesAsync(
        string packageId,
        CancellationToken token = default)
    {
        using var response = await _transport.GetAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/settings/values"),
            cancellationToken: token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        return await _responses.ReadRequiredJsonAsync<PackageSettingsValuesResponse>(response, token).ConfigureAwait(false);
    }

    public async Task SavePackageSettingsValuesAsync(
        string packageId,
        IReadOnlyDictionary<string, string?> values,
        CancellationToken token = default)
    {
        using var response = await _transport.PutAsJsonAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/settings/values"),
            new UpdatePackageSettingsRequest(values),
            token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
    }

    public Task<PackageSettingValueResponse> GetPackageSettingValueAsync(
        string packageId,
        string key,
        CancellationToken token = default)
        => GetRequiredAsync<PackageSettingValueResponse>(
            $"packages/{Uri.EscapeDataString(packageId)}/settings/{Uri.EscapeDataString(key)}",
            token);

    public async Task SetPackageSettingValueAsync(
        string packageId,
        string key,
        string value,
        CancellationToken token = default)
    {
        using var response = await _transport.PutAsJsonAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/settings/{Uri.EscapeDataString(key)}"),
            new SetPackageSettingValueRequest(value),
            token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
    }

    public async Task DeletePackageSettingValueAsync(
        string packageId,
        string key,
        CancellationToken token = default)
    {
        using var response = await _transport.DeleteAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/settings/{Uri.EscapeDataString(key)}"),
            token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
    }

    public Task<PackageAuthStatusResponse> GetPackageAuthStatusAsync(string packageId, CancellationToken token = default)
        => GetRequiredAsync<PackageAuthStatusResponse>($"packages/{Uri.EscapeDataString(packageId)}/auth/status", token);

    public async Task<PackageAuthSessionStartResponse> StartPackageAuthAsync(string packageId, CancellationToken token = default)
    {
        using var response = await _transport.PostAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/auth/start"),
            null,
            token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<PackageAuthSessionStartResponse>(response, token).ConfigureAwait(false);
    }

    public Task<PackageAuthSessionStatusResponse> GetPackageAuthSessionStatusAsync(
        string packageId,
        string authSessionId,
        CancellationToken token = default)
        => GetRequiredAsync<PackageAuthSessionStatusResponse>(
            $"packages/{Uri.EscapeDataString(packageId)}/auth/sessions/{Uri.EscapeDataString(authSessionId)}",
            token);

    public async Task<PackageAuthStatusResponse> DisconnectPackageAuthAsync(string packageId, CancellationToken token = default)
    {
        using var response = await _transport.PostAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/auth/disconnect"),
            null,
            token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<PackageAuthStatusResponse>(response, token).ConfigureAwait(false);
    }

    public async Task<bool> CancelPackageAuthSessionAsync(
        string packageId,
        string authSessionId,
        CancellationToken token = default)
    {
        using var response = await _transport.DeleteAsync(
            CreateUri($"packages/{Uri.EscapeDataString(packageId)}/callbacks/sessions/{Uri.EscapeDataString(authSessionId)}"),
            token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<bool>(response, token).ConfigureAwait(false);
    }

    public Task<RuntimeStackLibrarySnapshot> ListStackLibraryAsync(CancellationToken token = default)
        => GetRequiredAsync<RuntimeStackLibrarySnapshot>("stacks/library", RuntimeProtocolFeatures.StackLibraryV1, token);

    public async Task<RuntimeStackLibraryItem> ShareStackAsync(Guid instance, string id, string sha256, string path,
        CancellationToken token = default)
    {
        // Pin the connection before preflight. The upload itself contains private
        // data, so checking the instance only when saving would be too late.
        const string feature = RuntimeProtocolFeatures.StackLibraryV1;
        if (instance == Guid.Empty || sha256 is not { Length: 64 } || string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Review the Stack before sharing it.");
        var connection = _transport.GetConnectionInfo() ?? throw new InvalidOperationException("No connected Host.");
        var library = await GetRequiredAsync<RuntimeStackLibrarySnapshot>("stacks/library", feature, token, () => connection)
            .ConfigureAwait(false);
        if (library.RuntimeInstanceId != instance || library.Items.Any(s => s.Id == id))
            throw new InvalidOperationException("Refresh the Host library before sharing this Stack.");
        var upload = await UploadAsync(path, "uploads/stacks", "application/vnd.sunder.stack", token, feature,
            () => connection, sha256).ConfigureAwait(false);
        if (upload.ContentHash != sha256) throw new InvalidDataException("Stack transfer failed validation.");
        return await PostAsync<RuntimeStackLibrarySave, RuntimeStackLibraryItem>("stacks/library/save",
            new(instance, id, upload.UploadId, sha256), feature, token, () => connection).ConfigureAwait(false);
    }

    public Task<ContentDownloadDescriptor> OpenStackAsync(RuntimeStackLibrarySelection request, CancellationToken token = default)
        => PostAsync<RuntimeStackLibrarySelection, ContentDownloadDescriptor>("stacks/library/open", request, RuntimeProtocolFeatures.StackLibraryV1, token);

    public Task<RuntimeStackLibraryItem> RemoveStackAsync(RuntimeStackLibrarySelection request, CancellationToken token = default)
        => PostAsync<RuntimeStackLibrarySelection, RuntimeStackLibraryItem>("stacks/library/remove", request, RuntimeProtocolFeatures.StackLibraryV1, token);

    public Task<RuntimeStackExportDiscoveryResponse> ListStackExportItemsAsync(CancellationToken token = default)
        => GetRequiredAsync<RuntimeStackExportDiscoveryResponse>("stacks/export/items", token);

    public Task<RuntimeStackExportResponse> ExportStackAsync(RuntimeStackExportRequest request, CancellationToken token = default)
        => PostAsync<RuntimeStackExportRequest, RuntimeStackExportResponse>("stacks/export", request, token);

    public Task<RuntimeStackImportPreviewResponse> PreviewStackImportAsync(
        RuntimeStackImportPreviewRequest request,
        CancellationToken token = default)
        => PostAsync<RuntimeStackImportPreviewRequest, RuntimeStackImportPreviewResponse>("stacks/import/preview", request, token);

    public Task<RuntimeStackImportResponse> ImportStackAsync(RuntimeStackImportRequest request, CancellationToken token = default)
        => PostAsync<RuntimeStackImportRequest, RuntimeStackImportResponse>("stacks/import/apply", request, token);

    public async Task DiscardStackImportPlanAsync(string planId, CancellationToken token = default)
    {
        using var response = await _transport.DeleteAsync(
            CreateUri($"stacks/import/plans/{Uri.EscapeDataString(planId)}"),
            token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<T> ReadSseAsync<T>(
        string endpoint,
        long afterSequenceId,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            CreateUri($"{endpoint}?after={Math.Max(0, afterSequenceId)}"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (afterSequenceId > 0)
        {
            request.Headers.TryAddWithoutValidation(
                "Last-Event-ID",
                afterSequenceId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await _transport.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            token).ConfigureAwait(false);
        await _responses.EnsureSuccessAsync(response, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var limits = _transport.ResourceLimits;
        var maximumEventBytes = Math.Min(
            _transport.Policy.MaxStreamEventBytes,
            limits.MaximumJsonEnvelopeBytes);
        var reader = new RuntimeBoundedUtf8LineReader(stream);
        var data = new StringBuilder();
        var dataBytes = 0;
        while (await reader.ReadLineAsync(maximumEventBytes, token).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return JsonSerializer.Deserialize<T>(data.ToString(), limits.CreateJsonOptions())
                                 ?? throw new InvalidDataException("Runtime stream returned an empty event.");
                    data.Clear();
                    dataBytes = 0;
                }
                continue;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var value = line.AsSpan(5).TrimStart();
            var valueBytes = Encoding.UTF8.GetByteCount(value);
            var separatorBytes = data.Length > 0 ? 1 : 0;
            if ((long)dataBytes + separatorBytes + valueBytes > maximumEventBytes)
            {
                throw new InvalidDataException("Runtime stream event exceeded the client parser limit.");
            }
            if (data.Length > 0)
            {
                data.Append('\n');
            }
            data.Append(value);
            dataBytes = checked(dataBytes + separatorBytes + valueBytes);
        }
    }

    private static string EscapeRelativePath(string path)
        => string.Join(
            '/',
            path.Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Uri.EscapeDataString));

    private async Task<TResponse> SendDevPackageOwnerAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest payload,
        CancellationToken token)
    {
        using var request = CreateDevPackageOwnerRequest(method, path, payload);
        using var response = await _transport.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        return await _responses.ReadRequiredJsonAsync<TResponse>(response, token).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateDevPackageOwnerRequest<TRequest>(
        HttpMethod method,
        string path,
        TRequest payload)
    {
        var request = new HttpRequestMessage(method, CreateUri(path))
        {
            Content = JsonContent.Create(payload),
        };
        request.Options.Set(
            RuntimeAuthenticatedHttpMessageHandler.RequiredFeaturesKey,
            payload is DevPackageOwnerReleaseStageRequest { AwaitingAppActivations.Count: > 0 }
                ? new[] { RuntimeProtocolFeatures.DevPackageOwnerLeasesV1, RuntimeProtocolFeatures.DevPackageOwnerReleasePreflightV1 }
                : new[] { RuntimeProtocolFeatures.DevPackageOwnerLeasesV1 });
        return request;
    }

    private static async Task CopyBoundedAsync(
        HttpContent content,
        Stream destination,
        long maxBytes,
        CancellationToken token)
    {
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }
        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            throw new InvalidDataException($"Runtime response payload exceeds the {maxBytes} byte limit.");
        }

        await using var source = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var remaining = maxBytes - total;
            var readLength = (int)Math.Min(buffer.Length, remaining + 1);
            var read = await source.ReadAsync(buffer.AsMemory(0, readLength), token).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }
            if (read > remaining)
            {
                throw new InvalidDataException($"Runtime response payload exceeds the {maxBytes} byte limit.");
            }
            total += read;
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }
}
