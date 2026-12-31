using System.Diagnostics;
using Avalonia;
using Sunder.App.Models;
using Sunder.App.Services;
using Velopack;

namespace Sunder.App;

sealed class Program
{
    internal static long StartupTimestamp { get; private set; } = Stopwatch.GetTimestamp();

    public static AppStartupOptions StartupOptions { get; private set; } = new();

    internal static AppSingleInstanceCoordinator? SingleInstanceCoordinator { get; private set; }
    internal static Uri? RecoveryRestartUrl { get; set; }
    internal static bool? RestartRemoteHosts { get; set; }
    internal static Guid? RestartSelection { get; set; }
    internal static Guid? InitialSelection { get; private set; }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    // Keep the CLR entry point synchronous. An async Main gets a generated entry
    // point without STAThread, and an await can also leave the original main
    // thread before Avalonia installs its synchronization context.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [DesktopBrowserGuard.Argument])
        {
            Environment.ExitCode = DesktopBrowserGuard.RunAsync().GetAwaiter().GetResult();
            return;
        }
        StartupTimestamp = Stopwatch.GetTimestamp();
        var selection = AppRecoveryRestart.ReadHostTicket();
        if (args is [DesktopHostChoice.Remote]) InitialSelection = selection;
        if (!AppRecoveryRestart.WaitForPreviousProcess()) return;
        var velopackApp = VelopackApp
            .Build()
            .OnFirstRun(_ => RegisterShellAssociationsForCurrentUser());

        if (OperatingSystem.IsWindows())
        {
            velopackApp
                .OnAfterInstallFastCallback(_ =>
                    WindowsShellAssociationService.RegisterForCurrentUser()
                )
                .OnBeforeUninstallFastCallback(_ =>
                {
                    var cleanup = Task.Run(() =>
                    {
                        WindowsShellAssociationService.UnregisterForCurrentUser();
                        try { LoginStartup.ForCurrentUser().Save(LoginMode.Disabled); }
                        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
                        {
                            AppSessionLog.WriteError("Could not remove Sunder login startup.", error);
                        }
                        UserHostPayloadStore.StopAndRemoveForUninstall();
                    });
                    if (Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromSeconds(25)))
                            .GetAwaiter()
                            .GetResult() == cleanup)
                    {
                        cleanup.GetAwaiter().GetResult();
                    }
                }
                );
        }

        velopackApp.Run();
        StartupOptions = AppStartupOptionsParser.Parse(args);
        AppLocalState.EnsureInitialized();
        if (StartupOptions.Login == LoginMode.Background)
        {
            // Never activate an existing desktop or create a hidden Avalonia
            // lifetime. The normal Host launcher owns the independent services.
            Environment.ExitCode = StartBackgroundAsync().GetAwaiter().GetResult();
            return;
        }
        // Invitation secrets are only accepted by the masked pairing field.
        if (args.Any(RuntimeUrlHelper.ContainsInvitation)) args = [DesktopHostChoice.Remote];
        if (TryForwardLaunchToPrimaryInstanceAsync(args).GetAwaiter().GetResult())
        {
            return;
        }

        using var preparation = DesktopStartup.Included && SingleInstanceCoordinator is { IsPrimary: true }
            && DesktopStartup.Eligible(StartupOptions, StartupOptions.RuntimeUrl)
            ? new DesktopPreparation(StartupOptions)
            : null;
        var exitCode = BuildAvaloniaApp(preparation).StartWithClassicDesktopLifetime(args);
        if (exitCode == 0 && RestartRemoteHosts is { } remote)
            AppRecoveryRestart.SwitchHost(remote, RestartSelection);
        else if (exitCode == 0 && RecoveryRestartUrl is { } url)
            AppRecoveryRestart.Start(StartupOptions, url);
    }

    private static async Task<int> StartBackgroundAsync()
    {
        try
        {
            using var state = new ShellStateService();
            var url = ShellStartupCoordinator.ResolveRuntimeUrl(StartupOptions, state.Load(), new List<string>());
            if (!url.IsLoopback)
            {
                AppSessionLog.WriteInfo("Skipped background startup for an external runtime address.");
                return 0;
            }
            using var manager = new RuntimeAvailabilityManager(StartupOptions);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await manager.ConnectForStartupAsync(url, deadline.Token).ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            AppSessionLog.WriteError("Could not start Sunder in the background.", error);
            return 1;
        }
        finally { await AppSessionLog.FlushAsync().ConfigureAwait(false); }
    }

    private static async Task<bool> TryForwardLaunchToPrimaryInstanceAsync(string[] args)
    {
        try
        {
            SingleInstanceCoordinator = AppSingleInstanceCoordinator.CreateForCurrentUser();
            if (SingleInstanceCoordinator.IsPrimary)
            {
                SingleInstanceCoordinator.StartListening();
                return false;
            }

            var forwarded = await SingleInstanceCoordinator.TryForwardLaunchArgumentsAsync(args)
                .ConfigureAwait(false);
            if (!forwarded)
            {
                AppSessionLog.WriteInfo(
                    "Another Sunder instance is running, but the launch request could not be forwarded."
                );
            }

            SingleInstanceCoordinator.Dispose();
            SingleInstanceCoordinator = null;
            return true;
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError(
                "Failed to initialize Sunder single-instance launch handoff.",
                ex
            );
            SingleInstanceCoordinator?.Dispose();
            SingleInstanceCoordinator = null;
            return false;
        }
    }

    private static void RegisterShellAssociationsForCurrentUser()
    {
        WindowsShellAssociationService.RegisterForCurrentUser();
        LinuxShellAssociationService.RegisterForCurrentUser();
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(DesktopPreparation? preparation) =>
        AppBuilder
            .Configure(() => new App(preparation))
            .UsePlatformDetect()
            .With(
                new AvaloniaNativePlatformOptions
                {
                    RenderingMode =
                    [
                        AvaloniaNativeRenderingMode.Metal,
                        AvaloniaNativeRenderingMode.OpenGl,
                        AvaloniaNativeRenderingMode.Software,
                    ],
                }
            )
            .WithInterFont()
            .LogToTrace();
}
