using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Sunder.Runtime.Contracts;
using Sunder.Runtime.Host.Services;

namespace Sunder.Runtime.Host.Endpoints;

internal static class ShellNavigationEndpoints
{
    public static IEndpointRouteBuilder MapShellNavigationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var navigation = endpoints.MapGroup("/shell/navigation");
        navigation.MapGet("", async (HttpContext context, ShellNavigationStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await store.GetAsync(context.RequestAborted));
        });
        navigation.MapPost("", UpdateAsync).WithMetadata(new RequestSizeLimitAttribute(ShellNavigationStore.MaxBytes));
        return endpoints;
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, ShellNavigationStore store)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        RuntimeShellNavigationUpdate? update;
        try
        {
            update = await context.Request.ReadFromJsonAsync<RuntimeShellNavigationUpdate>(
                ShellNavigationStore.Json, context.RequestAborted);
        }
        catch (JsonException)
        {
            throw new RuntimeValidationException("Invalid shell navigation request.");
        }
        if (update is null) throw new RuntimeValidationException("A shell navigation update is required.");
        return Results.Ok(await store.UpdateAsync(update, context.RequestAborted));
    }
}
