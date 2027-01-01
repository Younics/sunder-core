using System.Diagnostics;
using Sunder.App.Models;
using Sunder.Host.Client;
using Sunder.Host.Contracts;

namespace Sunder.App.Services;

internal static class DesktopStartup
{
    // The preview requires both the embedded payload and a qualified browser
    // lifetime. Other builds keep their ordinary native startup.
#if SUNDER_INSTALLED_DESKTOP
    internal static bool Included => OperatingSystem.IsWindows();
#else
    internal static bool Included => false;
#endif

    internal static bool Eligible(AppStartupOptions options, Uri address) =>
        options is { Login: not LoginMode.Background, RemoteHosts: not true, RuntimeHostPath: null,
            HasExplicitRuntimeUrl: false, DevPackageFolders.Count: 0, WatchDevPackages: false,
            LaunchRequest.Kind: AppLaunchRequestKind.None, ParseErrors.Count: 0 }
        && address is { IsLoopback: true, Scheme: "http", AbsolutePath: "/", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0 };

    internal static async Task<RuntimeConnectionState.LocalHostOperation?> TryOpenAsync(
        RuntimeAvailabilityManager manager, RuntimeConnectionState state, Uri address, DesktopBrowserWindows windows,
        CancellationToken token)
    {
        if (DesktopBrowser.Find() is not { } browser) return null;
        var started = Stopwatch.GetTimestamp();
        // A stopped Runtime still has a managed Supervisor. Leave the start
        // decision to the explicit, generation-bound action in the workspace.
        await manager.ConnectForStartupAsync(address, token).ConfigureAwait(false);
        AppSessionLog.WriteInfo($"Installed Desktop connected to Host in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.");
        if (state.BindLocalOperation(address) is not { } owner) return null;
        using var client = owner.CreateOwnerClient();
        return await TryLaunchAsync(browser, owner, client, manager.CommittedDeploymentIdentity, token, windows: windows)
            ? owner : null;
    }

    internal static async Task<bool> TryLaunchAsync(string browser, RuntimeConnectionState.LocalHostOperation owner,
        HostManagementClient client, string? deployment, CancellationToken token,
        Func<string, string, Func<CancellationToken, Task>, CancellationToken, Task>? open = null,
        DesktopBrowserWindows? windows = null)
    {
        token.ThrowIfCancellationRequested();
        if (!HostDeploymentIdentity.IsValid(deployment) ||
            owner.GetConnection() is not { IpcEndpoint: null, AppManagedSupervisorInstanceId: { } instance } ||
            instance == Guid.Empty) return false;
        var host = await client.GetHandshakeAsync(token);
        owner.EnsureCurrent();
        if (host.SupervisorInstanceId != instance || host.DeploymentIdentity != deployment ||
            HostProtocolCompatibility.GetManagedSupervisorIncompatibility(host) is not null ||
            HostProtocolCompatibility.GetIncompatibility(host, HostProtocolFeatures.CompanionManagementV1,
                HostProtocolFeatures.DesktopWorkspaceV1) is not null) return false;
        var status = await client.GetCompanionStatusAsync(host, token);
        await DesktopBrowser.LaunchAsync(browser, owner, client, host, status, token, open, windows);
        return true;
    }
}
