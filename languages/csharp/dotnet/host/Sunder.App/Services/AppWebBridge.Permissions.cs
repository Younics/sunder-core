using System.Text.Json;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Rpc;

namespace Sunder.App.Services;

internal sealed partial class AppWebBridge
{
    private async Task<object> HandlePermissionAsync(AppPackageSystemPermissions permissions,
        BridgeRequest request, AppWebPendingRequest pending)
    {
        var token = pending.Token;
        if (request.Method == "permissions.check")
            return Describe(await permissions.CheckAsync(ReadTarget(request.Payload), token).ConfigureAwait(false));

        if (request.Method == "permissions.settings")
        {
            var target = ReadTarget(request.Payload);
            return await TakeInputAsync().ConfigureAwait(false)
                && await permissions.ForWebInput(_webView.Control).OpenSettingsAsync(target, token).ConfigureAwait(false);
        }

        var payload = RequireObject(request.Payload, "permission request", "targets", "afterAccessDenied");
        if (payload.EnumerateObject().Count() != 2 || !payload.TryGetProperty("targets", out var items) || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() is 0 or > 12 || !payload.TryGetProperty("afterAccessDenied", out var after)
            || after.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Validation("permissions.request.invalid", "Invalid system permission request.");
        var targets = items.EnumerateArray().Select(ReadTarget).ToArray();
        if (targets.Distinct().Count() != targets.Length)
            throw Validation("permissions.request.duplicate", "Duplicate system permission target.");

        var results = await TakeInputAsync().ConfigureAwait(false)
            ? await permissions.ForWebInput(_webView.Control).RequestAsync(targets, after.GetBoolean(), token).ConfigureAwait(false)
            : await Task.WhenAll(targets.Select(target => permissions.CheckAsync(target, token).AsTask())).ConfigureAwait(false);
        return results.Select(Describe).ToArray();

        async Task<bool> TakeInputAsync()
        {
            var script = $"window.__sunderTakePermissionInput?.({JsonSerializer.Serialize(request.Nonce)}, {JsonSerializer.Serialize(request.RequestId)}) === true";
            var response = await _webView.InvokeScriptAsync(script).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (response != "true" || CurrentDevelopmentDocument != request.Nonce) return false;
            pending.MarkPossiblyDispatched(SunderRpcRetrySafety.Unsafe);
            return true;
        }
    }

    private static SystemPermissionTarget ReadTarget(JsonElement value)
    {
        RequireObject(value, "permission target", "permission", "owner");
        if (value.EnumerateObject().Count() != (value.TryGetProperty("owner", out _) ? 2 : 1))
            throw Validation("permissions.target.invalid", "Invalid system permission target.");
        var permission = RequiredText(value, "permission", 32);
        var owner = value.TryGetProperty("owner", out _) ? RequiredText(value, "owner", 16) : "supervisor";
        return new(Parse<SystemPermission>(permission), Parse<SystemPermissionOwner>(owner));

        static T Parse<T>(string name) where T : struct, Enum
        {
            foreach (var item in Enum.GetValues<T>())
                if (Name(item) == name) return item;
            throw Validation("permissions.target.unknown", "Unknown system permission or owner.");
        }
    }

    private static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static object Describe(SystemPermissionResult result) => new
    {
        target = new { permission = Name(result.Target.Permission), owner = Name(result.Target.Owner) },
        status = Name(result.Status), result.SetupAcknowledged, result.CanOpenSettings,
    };
}
