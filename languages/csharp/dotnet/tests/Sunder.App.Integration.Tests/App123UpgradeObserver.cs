using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.Views;

// Compiled against the verified 1.2.3 image so the old desktop writes its own profile.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SUNDER_TEST_STARTUP_WEBVIEW") != "upgrade-before") return;
        Environment.SetEnvironmentVariable("SUNDER_TEST_STARTUP_WEBVIEW", null);
        var started = false;
        Window.WindowOpenedEvent.AddClassHandler<MainWindow>((window, _) =>
        {
            if (started) return;
            started = true;
            Dispatcher.UIThread.Post(async () =>
            {
                var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
                try
                {
                    if (SunderAppVersion.CurrentDisplayText != "v1.2.3")
                        throw new InvalidOperationException($"Expected App v1.2.3, found {SunderAppVersion.CurrentDisplayText}.");
                    const string viewId = "test.startup.webview.view";
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                    while (desktop.MainWindow != window || !window.ViewModel!.IsViewInHotbar(viewId))
                        await Task.Delay(25, deadline.Token);
                    window.ViewModel.MovePackageView(viewId, RailPlacement.LeftBottom, null);
                    Console.WriteLine("upgrade-before: passed");
                    desktop.TryShutdown();
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    desktop.Shutdown(1);
                }
            });
        });
    }
}
