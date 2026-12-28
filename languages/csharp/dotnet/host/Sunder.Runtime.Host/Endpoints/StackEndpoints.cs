using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;

namespace Sunder.Runtime.Host.Endpoints;

internal static class StackEndpoints
{
    public static IEndpointRouteBuilder MapStackEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/stacks");

        group.MapGet("library", (StackLibraryOperations library, CancellationToken token) => library.ListAsync(token));
        group.MapPost("library/save", (RuntimeStackLibrarySave request, StackLibraryOperations library,
            CancellationToken token) => library.SaveAsync(request, token));
        group.MapPost("library/open", (RuntimeStackLibrarySelection request, StackLibraryOperations library,
            CancellationToken token) => library.OpenAsync(request, token));
        group.MapPost("library/remove", (RuntimeStackLibrarySelection request, StackLibraryOperations library,
            CancellationToken token) => library.RemoveAsync(request, token));

        group.MapGet(
            "export/items",
            async (RuntimeStackExportService stackExport, CancellationToken cancellationToken) =>
                Results.Ok(await stackExport.ListItemsAsync(cancellationToken)));

        group.MapPost(
            "export",
            async (RuntimeStackExportRequest request, RuntimeStackExportService stackExport, CancellationToken cancellationToken) =>
            {
                var operation = await stackExport.ExportAsync(request, cancellationToken);
                if (operation.Failure is not null) RuntimeEndpointErrors.ThrowFailure(operation.Failure);
                return Results.Ok(operation.Response);
            });

        group.MapPost(
            "import/preview",
            async (RuntimeStackImportPreviewRequest request, RuntimeStackImportService stackImport, CancellationToken cancellationToken) =>
            {
                var operation = await stackImport.PreviewAsync(request, cancellationToken);
                return PreviewResult(operation);
            });

        group.MapPost(
            "import/apply",
            async (RuntimeStackImportRequest request, RuntimeStackImportService stackImport, CancellationToken cancellationToken) =>
            {
                var result = await stackImport.ImportAsync(request, cancellationToken);
                return Results.Ok(result);
            });

        group.MapDelete(
            "import/plans/{planId}",
            (string planId, RuntimeStackImportService stackImport) =>
                stackImport.DiscardPlan(planId) ? Results.NoContent() : Results.NotFound());

        return endpoints;
    }

    internal static IResult PreviewResult(RuntimeStackOperationResult<RuntimeStackImportPreviewResponse> operation)
    {
        // Expected preview rejection is a structured review result, not a transport failure.
        if (operation.Failure is { Category: not (RuntimeStackFailureCategory.PackageValidation or RuntimeStackFailureCategory.Validation or RuntimeStackFailureCategory.NotFound) } failure)
            RuntimeEndpointErrors.ThrowFailure(failure);
        return Results.Ok(operation.Response);
    }
}
