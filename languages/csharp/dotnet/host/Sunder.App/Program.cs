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

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    // Keep the CLR entry point synchronous. An async Main gets a generated entry
    // point without STAThread, and an await can also leave the original main
    // thread before Avalonia installs its synchronization context.
    [STAThread]
    public static void Main(string[] args)
    {
        StartupTimestamp = Stopwatch.GetTimestamp();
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
        if (TryForwardLaunchToPrimaryInstanceAsync(args).GetAwaiter().GetResult())
        {
            return;
        }

        var exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        if (exitCode == 0 && RecoveryRestartUrl is { } url)
            AppRecoveryRestart.Start(StartupOptions, url);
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
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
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
