using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;

namespace Sunder.Runtime.Host.Endpoints;

internal static class PackageSessionEndpoints
{
    public static IEndpointRouteBuilder MapPackageSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/packages");
        group.MapGet(
            "snapshot",
            (RuntimeSnapshotService snapshots) => Results.Ok(snapshots.GetSnapshot()));

        group.MapGet("companion/{page:int}", (int page, HttpContext context, CompanionServicePeer peer, RuntimeSnapshotService snapshots) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(snapshots.GetCompanionPackages(page, peer.IsDesktop(context)));
        });

        group.MapPost("companion/menu", async (RuntimeCompanionMenuRequest request, HttpContext context, CompanionServicePeer peer,
            RuntimeSnapshotService snapshots, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await snapshots.GetCompanionMenuAsync(request, token, peer.IsDesktop(context)));
        });

        group.MapPost("companion/manage", async (RuntimeCompanionManagementCall call, HttpContext context,
            CompanionServicePeer peer, CompanionManagement management, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!peer.IsSupervisor(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await management.ExchangeAsync(call, token, peer.IsDesktop(context)));
        });

        group.MapPost("companion/browser/page", async (RuntimeBrowserPageRequest request, HttpContext context, CompanionServicePeer peer,
            CompanionBrowserDelivery delivery, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await delivery.PageAsync(request, token, peer.IsDesktop(context)));
        });

        group.MapPost("companion/browser/chunk", async (RuntimeBrowserChunkRequest request, HttpContext context, CompanionServicePeer peer,
            CompanionBrowserDelivery delivery, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await delivery.ChunkAsync(request, token, peer.IsDesktop(context)));
        });

        group.MapPost("companion/browser/service", async (RuntimeBrowserServiceRequest request, HttpContext context,
            CompanionServicePeer peer, CompanionBrowserServices services, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!peer.IsSupervisor(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await services.ExchangeAsync(request, token, peer.IsDesktop(context)));
        });

        group.MapGet(
            "stages/{stageId}",
            (string stageId, RuntimeSnapshotService snapshots) => Results.Ok(
                RuntimeEndpointErrors.Required(snapshots.GetStageStatus(stageId), $"Package stage '{stageId}'")));

        group.MapGet(
            "active",
            (PackageSessionLifecycleService sessions) => Results.Ok(sessions.GetActivePackages()));

        group.MapGet(
            "session",
            (PackageSessionLifecycleService sessions) => Results.Ok(sessions.GetSessionPackages()));

        group.MapGet(
            "ui-snapshots",
            async (string appRid, RuntimePackageUiService packageUi, CancellationToken token) =>
                Results.Ok(await packageUi.GetActiveSnapshotsAsync(appRid, token)));

        group.MapGet(
            "session/stage/{stageId}/ui-snapshots",
            async (string stageId, string appRid, RuntimePackageUiService packageUi, CancellationToken token) =>
            {
                try
                {
                    return Results.Ok(await packageUi.GetStageSnapshotsAsync(stageId, appRid, token));
                }
                catch (KeyNotFoundException exception)
                {
                    throw new RuntimeNotFoundException(exception.Message);
                }
            });

        group.MapGet("ui-snapshots/{snapshotId}", (
            string snapshotId,
            HttpResponse response,
            RuntimePackageUiService packageUi) =>
        {
            var snapshot = packageUi.AcquireCurrent(snapshotId)
                ?? throw new RuntimeNotFoundException("The package UI snapshot was not found or belongs to a stale Runtime generation.");
            response.RegisterForDispose(snapshot);
            return Results.Stream(snapshot.Stream, "application/vnd.sunder.package-ui-snapshot+zip");
        });

        group.MapGet("session/stage/{stageId}/ui-snapshots/{snapshotId}", (
            string stageId,
            string snapshotId,
            HttpResponse response,
            RuntimePackageUiService packageUi) =>
        {
            var snapshot = packageUi.AcquireStage(stageId, snapshotId)
                ?? throw new RuntimeNotFoundException("The staged package UI snapshot was not found or belongs to a stale Runtime generation.");
            response.RegisterForDispose(snapshot);
            return Results.Stream(snapshot.Stream, "application/vnd.sunder.package-ui-snapshot+zip");
        });

        group.MapGet(
            "session/{packageId}/status",
            async (string packageId, PackageSessionLifecycleService sessions, CancellationToken cancellationToken) =>
                Results.Ok(RuntimeEndpointErrors.Required(
                    await sessions.GetStatusAsync(packageId, cancellationToken),
                    $"Package session '{packageId}'")));

        group.MapPost(
            "session/load",
            async (PackageSessionLoadRequest request, PackageSessionCommandService commands, CancellationToken cancellationToken) =>
            {
                var result = await commands.LoadAsync(request, cancellationToken);
                return Results.Ok(result);
            });

        group.MapPost(
            "session/stage",
            async (PackageLifecycleStageRequest request, PackageSessionLifecycleService sessions, CancellationToken cancellationToken) =>
            {
                var result = await sessions.StageAsync(request, cancellationToken);
                return Results.Ok(result);
            });

        group.MapPost(
            "session/stage/{stageId}/commit",
            async (string stageId, PackageSessionLifecycleService sessions, CancellationToken cancellationToken) =>
            {
                var result = await sessions.CommitStageAsync(stageId, cancellationToken);
                return Results.Ok(result);
            });

        group.MapDelete(
            "session/stage/{stageId}",
            async (string stageId, PackageSessionLifecycleService sessions, CancellationToken cancellationToken) =>
            {
                if (!await sessions.DiscardStageAsync(stageId, cancellationToken))
                {
                    throw new RuntimeNotFoundException($"Package lifecycle stage '{stageId}' was not found.");
                }
                return Results.NoContent();
            });

        group.MapPost(
            "session/{packageId}/unload",
            async (string packageId, PackageSessionUnloadRequest request, PackageSessionCommandService commands, CancellationToken cancellationToken) =>
            {
                var result = await commands.UnloadAsync(packageId, request.SourceKind, cancellationToken);
                return Results.Ok(result);
            });

        return endpoints;
    }
}
