using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.App;
using Sunder.App.Services;
using Sunder.App.Models;
using Sunder.App.ViewModels;
using Sunder.App.Views;

// Observe the production entry point. Unlike the capture/RPC hooks this does
// not run an AppBuilder, set an apartment, replace Main or terminate before Main.
internal static class StartupHook
{
    private static int _mainThread;
    private static int _started;
    private static readonly TaskCompletionSource Forwarded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Initialize()
    {
        var mode = Environment.GetEnvironmentVariable("SUNDER_TEST_STARTUP_WEBVIEW");
        if (mode is not ("1" or "offline")) return;
        Environment.SetEnvironmentVariable("SUNDER_TEST_STARTUP_WEBVIEW", null);
        _mainThread = Environment.CurrentManagedThreadId;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var entry in AppSessionLog.Snapshot())
                Console.Error.WriteLine(entry.Message + Environment.NewLine + entry.ExceptionText);
        };
        if (mode == "offline")
        {
            Require(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) == Environment.GetEnvironmentVariable("HOME"),
                "The App must use the test-owned home for CLI installation.");
            const string viewId = "example.generated.replies";
            Control? first = null;
            Window.WindowOpenedEvent.AddClassHandler<MainWindow>((window, _) =>
            {
                var pane = window.ViewModel!.RightTopPanel;
                if (pane.ActiveViewId == viewId) first = pane.HostedView as Control;
            });
            Window.WindowClosedEvent.AddClassHandler<LoadingWindow>((_, _) =>
            {
                var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
                var model = (desktop.MainWindow as MainWindow)?.ViewModel;
                var pane = model?.RightTopPanel;
                var restored = first is { IsLoaded: true } && first.IsAttachedToVisualTree()
                    && pane?.ActiveViewId == viewId && ReferenceEquals(first, pane.HostedView);
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        Require(restored, "The saved pane was missing or replaced between the first Show and reveal.");
                        await VerifyReplyAsync(model!, first!);
                        RequestShutdown(0);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine(error);
                        RequestShutdown(1);
                    }
                });
            });
            return;
        }
        Window.WindowOpenedEvent.AddClassHandler<MainWindow>((window, _) =>
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            Console.WriteLine($"startup-webview: ui-thread={Environment.CurrentManagedThreadId}; apartment={Thread.CurrentThread.GetApartmentState()}");
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
                    await RunAsync(window, deadline.Token);
                    RequestShutdown(0);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    RequestShutdown(1);
                }
            });
        });
    }

    private static async Task VerifyReplyAsync(MainWindowViewModel model, Control original)
    {
        const string unrelated = "test.startup.webview.view";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var reply = original.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Name == "Reply");
        await UntilAsync(() => !string.IsNullOrEmpty(reply.Text), timeout.Token);
        Require(reply.Text == "Listening", "The package could not subscribe: " + reply.Text);
        Console.WriteLine("startup: listening in saved pane");
        await UntilAsync(() => model.IsViewInHotbar(unrelated), timeout.Token);
        Console.WriteLine("startup: unrelated view added");
        await UntilAsync(() => !model.IsViewInHotbar(unrelated), timeout.Token);
        Require(ReferenceEquals(original, model.RightTopPanel.HostedView) && original.IsEffectivelyVisible,
            "Publishing unrelated changes replaced or hid the original pane.");
        var send = original.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "Send");
        send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => reply.Text != "Listening", timeout.Token);
        Require(reply.Text == "Delivered" && reply.IsEffectivelyVisible, "The original view missed the reply: " + reply.Text);
        Console.WriteLine("startup: original pane received reply");
    }

    private static async Task RunAsync(MainWindow window, CancellationToken token)
    {
        // MainWindow is first shown concealed. Wait for the actual initial view
        // reveal, rather than replacing startup's own view activation sequence.
        await UntilAsync(() => ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).MainWindow == window, token);
        Require(Environment.CurrentManagedThreadId == _mainThread, "Desktop startup left the original process main thread.");
        var model = (MainWindowViewModel)window.DataContext!;
        var browser = await PageAsync(window, token);
        Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "The normal desktop dispatcher is not STA.");
        Require(browser.NativeBrowserProcessId is not null, "The normal package view did not create WebView2.");
        WindowsWebViewBrowserProcess.Record(browser.NativeBrowserProcessId!.Value);
        Require(await browser.InvokeScriptAsync("document.getElementById('press').click(); document.getElementById('press').textContent").WaitAsync(token) == "\"1\"",
            "The package's real native page did not respond to interaction.");
        Require(model.ClosePackageViewPanel("test.startup.webview.view"), "The package view did not close.");
        Require(await model.OpenPackageViewPanelAsync("test.startup.webview.view"), "The package view did not reopen.");
        browser = await PageAsync(window, token);
        Require(await browser.InvokeScriptAsync("document.getElementById('press').textContent").WaitAsync(token) == "\"0\"", "Explicit close retained the old document.");

        var retained = browser;
        await browser.InvokeScriptAsync("globalThis.moveState=123").WaitAsync(token);
        model.MovePackageView("test.startup.webview.view", RailPlacement.RightTop, null);
        browser = await PageAsync(window, token);
        Require(ReferenceEquals(retained, browser) && await browser.InvokeScriptAsync("moveState").WaitAsync(token) == "123", "Moving a shell view recreated its document.");
        model.MovePackageView("test.startup.webview.view", RailPlacement.Middle, null);
        browser = await PageAsync(window, token);
        Require(ReferenceEquals(retained, browser), "Moving a view back replaced its browser session.");

        Require(await model.ReloadPackageViewAsync("test.startup.webview.view"), "The shell did not reload its web view.");
        browser = await PageAsync(window, token);
        Require(!ReferenceEquals(retained, browser) && await browser.InvokeScriptAsync("typeof moveState").WaitAsync(token) == "\"undefined\"", "Reload retained the previous document's authority or state.");
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var old = window.GetVisualDescendants().OfType<AppWebPackageViewControl>().Single();
            Require(model.ClosePackageViewPanel("test.startup.webview.view"), "Rapid close was rejected.");
            // Reopen without waiting for old native cleanup: the facade must
            // serialize retirement, not return a cached retiring control.
            Require(await model.OpenPackageViewPanelAsync("test.startup.webview.view"), "Rapid reopen was rejected.");
            browser = await PageAsync(window, token);
            await old.Retired.WaitAsync(TimeSpan.FromSeconds(3), token);
            Require(!ReferenceEquals(old.Browser, browser), "Rapid reopen returned a retiring browser lease.");
        }

        var removed = window.GetVisualDescendants().OfType<AppWebPackageViewControl>().Single();
        Require(model.RemovePackageViewFromHotbar("test.startup.webview.view"), "Hotbar removal was rejected.");
        Require(await model.AddPackageViewToDefaultHotbarAsync("test.startup.webview.view", openPanel: true), "Hotbar re-add was rejected.");
        browser = await PageAsync(window, token);
        await removed.Retired.WaitAsync(TimeSpan.FromSeconds(3), token);
        Require(!ReferenceEquals(removed.Browser, browser), "Hotbar re-add returned a retired document.");
        Console.WriteLine("startup-webview: move-preserved; reload-retired; rapid-reopen-fenced; hotbar-removal-retired");

        // Observe the real secondary-process handoff through the production pipe.
        // The shell's Stack UI is unrelated to this regression.
        Sunder.App.Program.SingleInstanceCoordinator!.SetLaunchRequestHandler((request, _) =>
        {
            if (request.Kind == AppLaunchRequestKind.StackDetails && request.StackId == "sunder.stack.startup-probe")
                Forwarded.TrySetResult();
            return Task.CompletedTask;
        });
        Console.WriteLine("startup-webview: ready-for-forwarding");
        await Forwarded.Task.WaitAsync(token);
        Require(Environment.CurrentManagedThreadId == _mainThread && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
            "The desktop left the STA main thread after asynchronous work.");
        Console.WriteLine("startup-webview: original-main-thread; STA; native-package-page; interaction; reopen; forwarded-launch");
    }

    private static async Task<IAppWebView> PageAsync(MainWindow window, CancellationToken token)
    {
        IAppWebView? browser = null;
        await UntilAsync(() => (browser = window.GetVisualDescendants().OfType<AppWebPackageViewControl>().FirstOrDefault()?.Browser)?.CanCapture == true, token);
        while (await browser!.InvokeScriptAsync("globalThis.startupReady === true").WaitAsync(token) != "true")
            await Task.Delay(25, token);
        return browser;
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(25, token);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void RequestShutdown(int exitCode)
    {
        var app = (Sunder.App.App)Application.Current!;
        app.RequestDesktopShutdown((IClassicDesktopStyleApplicationLifetime)app.ApplicationLifetime!, exitCode);
    }
}
