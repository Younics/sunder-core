using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Sunder.Runtime.Contracts;

namespace Sunder.Runtime.Host.Services;

internal sealed class PackageSessionReconciler(
    InstalledPackageStore installedPackageStore,
    PackageSessionLoadService loader,
    ILogger<PackageSessionReconciler> logger,
    PackageSessionStartupTraceWriter? startupTraceWriter = null)
{
    internal async Task<PackageSessionLoadResult> LoadOwnerWithdrawalAsync(ActivePackageSession? previous,
        IReadOnlyCollection<PackageSessionDevOverlay> overlays, long baseGeneration, CancellationToken token)
    {
        // Read the current installed catalog even for an all-development session:
        // a newly available/disabled/policy-bound fallback must use normal admission.
        var installed = await installedPackageStore.ListAsync(token).ConfigureAwait(false);
        if (installed.Count == 0 && previous is not null
            && await loader.TryRetainOwnerWithdrawalAsync(previous, overlays, token).ConfigureAwait(false) is { } retained)
            return new(retained, [], []);
        return await LoadMergedSessionAsync(installed, overlays, baseGeneration, cancellationToken: token).ConfigureAwait(false);
    }

    public async Task<PackageSessionLoadResult> LoadMergedSessionAsync(
        IReadOnlyCollection<PackageSessionDevOverlay> devOverlays,
        long baseGeneration,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var startupTrace = startupTraceWriter?.BeginAttempt(baseGeneration);
        IReadOnlyList<InstalledPackageRecord> installedPackages;
        try
        {
            installedPackages = await installedPackageStore.ListAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            startupTrace?.TryFail("canceled");
            throw;
        }
        catch
        {
            startupTrace?.TryFail();
            throw;
        }
        return await LoadMergedSessionCoreAsync(
            installedPackages,
            devOverlays,
            null,
            baseGeneration,
            started,
            startupTrace,
            cancellationToken);
    }

    public async Task<PackageSessionLoadResult> LoadMergedSessionAsync(
        IReadOnlyList<InstalledPackageRecord> installedPackages,
        IReadOnlyCollection<PackageSessionDevOverlay> devOverlays,
        long baseGeneration,
        PackageStorePreparedStage? stage = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var startupTrace = startupTraceWriter?.BeginAttempt(baseGeneration);
        return await LoadMergedSessionCoreAsync(
            installedPackages,
            devOverlays,
            stage,
            baseGeneration,
            started,
            startupTrace,
            cancellationToken);
    }

    private async Task<PackageSessionLoadResult> LoadMergedSessionCoreAsync(
        IReadOnlyList<InstalledPackageRecord> installedPackages,
        IReadOnlyCollection<PackageSessionDevOverlay> devOverlays,
        PackageStorePreparedStage? stage,
        long baseGeneration,
        long started,
        PackageSessionStartupTraceAttempt? startupTrace,
        CancellationToken cancellationToken)
    {
        try
        {
            startupTrace?.RecordSourceDiscovery(installedPackages, devOverlays);
            using var preparationScope = logger.BeginScope(
                "Preparing merged package session with {InstalledPackageCount} installed package(s) and {DevPackageCount} dev overlay(s)",
                installedPackages.Count,
                devOverlays.Count);
            var devFolders = devOverlays.Select(overlay => new DevPackageOwnerFolder(overlay.Folder, overlay.Watch)
                { ApprovedNativeContentIdentity = overlay.ApprovedNativeContentIdentity }).ToArray();
            PackageSessionLoadResult result;
            if (installedPackages.Count == 0 && devFolders.Length == 0)
            {
                result = new PackageSessionLoadResult(ActivePackageSession.CreateEmpty(startupTrace), [], []);
            }
            else
            {
                result = devFolders.Length == 0
                    ? await loader.LoadInstalledAsync(
                        installedPackages,
                        stage,
                        cancellationToken,
                        startupTrace)
                    : await loader.LoadInstalledWithDevOverlaysAsync(
                        installedPackages,
                        devFolders,
                        stage,
                        cancellationToken,
                        startupTrace);
            }

            logger.LogInformation(
                "Prepared merged package session from {InstalledPackageCount} installed package(s) and {DevPackageCount} dev overlay(s) with {SessionPackageCount} session package(s), {WarningCount} warning(s), and {ErrorCount} error(s) in {ElapsedMilliseconds} ms",
                installedPackages.Count,
                devOverlays.Count,
                result.Session?.GetSessionPackages().Count ?? 0,
                result.Warnings.Count,
                result.Errors.Count,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
        catch (OperationCanceledException)
        {
            startupTrace?.TryFail("canceled");
            throw;
        }
        catch
        {
            startupTrace?.TryFail();
            throw;
        }
    }
}
