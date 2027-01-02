using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Sunder.App;
using Sunder.App.Services;
using Sunder.App.Models;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.App.Views.Controls;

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
        if (mode is not ("1" or "offline" or "react" or "browser-failure" or "reconnect" or "withdraw-send" or "upgrade-keep" or "upgrade-quit" or "remote")) return;
        Environment.SetEnvironmentVariable("SUNDER_TEST_STARTUP_WEBVIEW", null);
        _mainThread = Environment.CurrentManagedThreadId;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var entry in AppSessionLog.Snapshot())
                Console.Error.WriteLine(entry.Message + Environment.NewLine + entry.ExceptionText);
        };
        if (mode == "remote")
        {
            Console.WriteLine("startup: watching for remote window");
            Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
            {
                Require(window is RemoteHostsWindow, "A local window opened in remote mode.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                        var model = (RemoteHostsViewModel)window.DataContext!;
                        await UntilAsync(() => model.Choosing && !model.Busy, timeout.Token);
                        Require(model.Profiles.Count == 0 && model.Notice.Length == 0 && !model.ShowStandard && !model.DevicesOpen,
                            "Unexpected initial selection.");
                        Require(Sunder.App.Program.SingleInstanceCoordinator is { IsPrimary: true },
                            "The remote workspace did not acquire its launch scope.");
                        Console.WriteLine("startup: remote workspace ready");
                        await UntilAsync(() => model.Notice.Contains("require local mode", StringComparison.Ordinal), timeout.Token);
                        var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
                        Require(lifetime.Windows.Single() == window && model.Choosing && !model.Connected,
                            "Forwarded activation changed the selected Host.");
                        Console.WriteLine("startup: local activation refused");
                        window.Close();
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
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(mode == "reconnect" ? 180 : 75));
                    // Let startup finish revealing its own initial view before operating the pane.
                    await UntilAsync(() => ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).MainWindow == window, deadline.Token);
                    if (mode is "upgrade-keep" or "upgrade-quit")
                    {
                        await VerifyUpgradedDesktopAsync(window, mode, deadline.Token);
                        return;
                    }
                    if (mode == "reconnect")
                        await VerifyReconnectAsync(window, deadline.Token);
                    else if (mode == "withdraw-send")
                        await VerifyWithdrawnSendAsync(window, deadline.Token);
                    else if (mode is "react" or "browser-failure")
                        await VerifyPublishedStarterAsync(window, mode == "browser-failure", deadline.Token);
                    else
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

    private static async Task VerifyUpgradedDesktopAsync(MainWindow window, string mode, CancellationToken token)
    {
        const string view = "test.startup.webview.view";
        var model = window.ViewModel!;
        var firstLaunch = mode == "upgrade-keep";
        if (firstLaunch)
        {
            await UntilAsync(() => model.ShowStartRuntimeButton && model.RuntimeStatusText == "Runtime stopped", token);
            await UseServerButtonAsync("Start Runtime");
        }
        await UntilAsync(() => model.IsRuntimeReady && model.ShowStopRuntimeButton && model.IsViewInHotbar(view), token);
        Require(model.ListHotbarViews().Single(item => item.ViewId == view).Placement == Sunder.Sdk.Abstractions.PackageViewPlacement.LeftBottom,
            "Upgrade lost the layout written by the shipped App.");
        if (firstLaunch)
        {
            Require(await model.OpenPackageViewPanelAsync(view), "The installed view could not be opened.");
            var original = await PageAsync(window, token);
            await original.InvokeScriptAsync("globalThis.upgradeDraft = 'retained'").WaitAsync(token);
            var connectedAddress = model.ConnectedRuntimeAddress;
            // An unapplied edit can remain when the Runtime comes online and hides the editor.
            model.RuntimeAddressText = "unfinished address";
            await UseServerButtonAsync("Stop Runtime");
            await UntilAsync(() => model.ShowStartRuntimeButton, token);
            Require(await original.InvokeScriptAsync("globalThis.upgradeDraft === 'retained'").WaitAsync(token) == "true", "Stop discarded the web document.");
            model.RuntimeAddressText = connectedAddress;
            await UseServerButtonAsync("Start Runtime");
            await UntilAsync(() => model.ShowRestartRuntimeButton, token);
            model.RuntimeAddressText = "http://127.0.0.1:1/";
            await UseServerButtonAsync("Restart Runtime");
            await UntilAsync(() => model.IsRuntimeReady, token);
            Require(ReferenceEquals(original, await PageAsync(window, token))
                && await original.InvokeScriptAsync("globalThis.upgradeDraft === 'retained'").WaitAsync(token) == "true", "Restart replaced the open document.");
            window.Close();
            await UntilAsync(() => !window.IsVisible, token);
            window.Show();
            await model.RefreshRuntimeCommand.ExecuteAsync(null);
            Require(model.IsRuntimeReady && model.ConnectedRuntimeAddress == connectedAddress,
                "Reopening and refreshing the window lost the running Host connection.");
        }
        model.OpenSettingsCommand.Execute(null);
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var settingsWindow = desktop.Windows.OfType<SettingsWindow>().Single();
        var settings = (SettingsWindowViewModel)settingsWindow.DataContext!;
        Require(settings.IsGeneralSelection, "Settings did not open on General.");
        settingsWindow.ShowDetails();
        var preference = settingsWindow.FindControl<CheckBox>("StartAtLogin")!;
        await UntilAsync(() => preference.IsEffectivelyVisible, token);
        Require(await settings.SelectCoreSectionAsync("advanced", token), "Advanced settings did not open.");
        Require(!settingsWindow.GetVisualDescendants().OfType<CheckBox>()
            .Any(box => Equals(box.Content, "Keep package workers running after quitting Sunder")), "Obsolete quit option remains.");
        Console.WriteLine(mode + ": passed");
        if (OperatingSystem.IsMacOS()) desktop.TryShutdown();
        else
        {
            var quit = model.GetMainMenuItems().Single(item => item.Title == "File").Children.Single(item => item.Title == "Quit Sunder");
            await quit.ExecuteAsync!(token);
        }

        async Task UseServerButtonAsync(string caption)
        {
            var trigger = window.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("server-status-button"));
            var flyout = (Flyout)trigger.Flyout!;
            flyout.ShowAt(trigger);
            try
            {
                var picker = (DevicePicker)flyout.Content!;
                await UntilAsync(() => picker.DataContext is DevicePickerViewModel { Listing: true, Rows.Count: > 0 }, token);
                var devices = (DevicePickerViewModel)picker.DataContext!;
                var local = devices.Rows.Single(d => d.Local && d.Selected);
                await devices.SelectCommand.ExecuteAsync(local).WaitAsync(token);
                Require(devices.LocalDetails, "Local device details did not open.");
                picker.UpdateLayout();
                var details = picker.GetVisualDescendants().OfType<LocalDeviceDetails>().Single();
                var button = details.GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, caption));
                await UntilAsync(() => button.IsEffectivelyVisible && button.IsEffectivelyEnabled && button.Command is IAsyncRelayCommand, token);
                await ((IAsyncRelayCommand)button.Command!).ExecuteAsync(button.CommandParameter).WaitAsync(token);
                Require(string.IsNullOrEmpty(model.RuntimeLastError), $"{caption}: {model.RuntimeLastError}");
            }
            finally { flyout.Hide(); }
        }
    }

    private static Task WaitForRuntimeLossAsync(MainWindowViewModel model, CancellationToken token)
        => UntilAsync(() => !model.IsRuntimeRunning && !model.IsRuntimeReady && !model.IsRuntimeBusy, token);

    private static async Task VerifyReconnectAsync(MainWindow window, CancellationToken token)
    {
        var model = window.ViewModel!;
        var native = (Control)model.RightTopPanel.HostedView!;
        var draft = native.GetVisualDescendants().OfType<TextBox>().Single(control => control.Name == "Draft");
        var reply = native.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Name == "Reply");
        var sent = native.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Name == "Sent");
        var send = native.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "Send");
        await UntilAsync(() => reply.Text == "Listening", token);
        var browser = await PageAsync(window, token);
        await browser.InvokeScriptAsync("globalThis.probeDraft = 'before outage'").WaitAsync(token);
        draft.Text = "before outage";
        Console.WriteLine("reconnect: views ready");

        await WaitForRuntimeLossAsync(model, token);
        var cancel = native.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "CancelSend");
        var shortDeadline = native.GetVisualDescendants().OfType<CheckBox>().Single(control => control.Name == "ShortDeadline");
        draft.Text = "cancel before dispatch";
        send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => sent.Text == "Send cancelled.", token);
        shortDeadline.IsChecked = true;
        draft.Text = "expire before dispatch";
        send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => sent.Text == "Send timed out.", token);
        shortDeadline.IsChecked = false;
        draft.Text = "offline message";
        send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        draft.Text = "next draft";
        draft.SelectionStart = 5;
        draft.SelectionEnd = 10;
        Require(await browser.InvokeScriptAsync("document.getElementById('press').click(); probeDraft === 'before outage'").WaitAsync(token) == "true",
            "The web document did not respond during Runtime loss.");
        Console.WriteLine("reconnect: Send clicked while offline");

        await UntilAsync(() => !string.IsNullOrEmpty(sent.Text), token);
        Require(sent.Text == "offline message", "The pending Send did not finish through the package binding: " + sent.Text);
        await UntilAsync(() => reply.Text != "Listening", token);
        Require(reply.Text == "offline message", "The retained view missed the replacement worker's event: " + reply.Text);
        Require(ReferenceEquals(model.RightTopPanel.HostedView, native) && native.IsEffectivelyVisible
            && draft.Text == "next draft" && draft.SelectedText == "draft", "The native draft, selection or view changed.");
        Require(ReferenceEquals(browser, await PageAsync(window, token))
            && await browser.InvokeScriptAsync("probeDraft === 'before outage' && document.getElementById('press').textContent === '1'").WaitAsync(token) == "true",
            "The original web document did not survive Runtime replacement.");
        await UntilAsync(() => model.IsRuntimeReady, token);
        var web = window.GetVisualDescendants().OfType<AppWebPackageViewControl>().Single();
        Console.WriteLine("reconnect: original views and selection; Send and fresh subscription completed");
        draft.Text = "lost reply";
        send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => !string.IsNullOrEmpty(sent.Text), token);
        Require(sent.Text!.Contains("interrupted", StringComparison.OrdinalIgnoreCase), "Expected a visible interruption: " + sent.Text);
        draft.Text = "next draft";
        draft.SelectionStart = 5;
        draft.SelectionEnd = 10;
        Console.WriteLine("reconnect: lost Send reply reported as interrupted");
        await WaitForRuntimeLossAsync(model, token);
        Console.WriteLine("reconnect: awaiting changed catalog");
        await UntilAsync(() => !model.IsViewInHotbar("test.startup.webview.view"), token);
        await web.Retired.WaitAsync(token);
        Require(!web.IsAttachedToVisualTree() && ReferenceEquals(native, model.RightTopPanel.HostedView)
            && draft.SelectedText == "draft" && draft.Text == "next draft", "Retirement changed the unaffected view or left the disabled view attached.");
        Console.WriteLine("reconnect: disabled web view retired; original native draft retained");
    }

    private static async Task VerifyWithdrawnSendAsync(MainWindow window, CancellationToken token)
    {
        const string id = "example.generated.replies";
        var model = window.ViewModel!;
        var original = await OpenViewAsync();
        Console.WriteLine("withdraw: view ready");
        await ClickOfflineAsync(original, "withdrawn action");
        Console.WriteLine("withdraw: Send pending before disable");
        await UntilAsync(() => !model.IsViewInHotbar(id) && !original.IsAttachedToVisualTree(), token);
        Console.WriteLine("withdraw: target retired");
        var replacement = await OpenViewAsync();
        Require(!ReferenceEquals(original, replacement), "Re-enabling the package revived a revoked view.");
        Console.WriteLine("withdraw: replacement ready");
        await ClickOfflineAsync(replacement, "action before quit");
        Console.WriteLine("withdraw: Quit with Send pending");

        async Task<Control> OpenViewAsync()
        {
            await UntilAsync(() => model.IsRuntimeReady && model.IsViewInHotbar("example.generated.developer"), token);
            Require(await model.OpenPackageViewPanelAsync(id), "The generated view did not open.");
            TextBox? draft = null;
            await UntilAsync(() => (draft = window.GetVisualDescendants().OfType<TextBox>().SingleOrDefault(control => control.Name == "Draft")) is not null, token);
            return draft!.GetVisualAncestors().OfType<UserControl>().First();
        }

        async Task ClickOfflineAsync(Control view, string text)
        {
            await WaitForRuntimeLossAsync(model, token);
            view.GetVisualDescendants().OfType<TextBox>().Single(control => control.Name == "Draft").Text = text;
            view.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "Send").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(string.IsNullOrEmpty(view.GetVisualDescendants().OfType<TextBlock>().Single(control => control.Name == "Sent").Text),
                "The offline action completed before its target was available.");
        }
    }

    private static async Task VerifyPublishedStarterAsync(MainWindow window, bool expectFailure, CancellationToken token)
    {
        const string id = "test.startup.react.main";
        var model = window.ViewModel!;
        await UntilAsync(() => model.IsViewInHotbar(id), token);
        Require(await model.OpenPackageViewPanelAsync(id), "The shell could not open the generated React starter.");
        AppWebPackageViewControl? view = null;
        await UntilAsync(() => (view = window.GetVisualDescendants().OfType<AppWebPackageViewControl>().SingleOrDefault()) is not null, token);
        if (expectFailure)
        {
            if (Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER") is { } blockedData)
                Require(File.Exists(blockedData), "The blocked WebView2 data path is missing.");
            await UntilAsync(() => view!.CanCapture
                || view.Content is TextBlock { IsEffectivelyVisible: true } message && TopLevel.GetTopLevel(message) == window, token);
            Require(!view!.CanCapture, "WebView2 opened a working page despite its unusable data path.");
            var text = ((TextBlock)view!.Content!).Text!;
            var original = AppSessionLog.Snapshot().First(entry => entry.Message == "Native package browser initialization failed.");
            const string prefix = "This package view is unavailable: ";
            Require(text.StartsWith(prefix, StringComparison.Ordinal), text);
            var cause = text[prefix.Length..].Split("\nReload the view", StringSplitOptions.None)[0];
            Require(cause.Length > 0 && original.ExceptionText!.Contains(cause, StringComparison.Ordinal),
                "The pane lost the original WebView2 error: " + text);
            Console.WriteLine("Visible browser initialization error: " + cause);
            return;
        }

        var browser = view!.Browser;
        await UntilAsync(() => browser.CanCapture, token);
        WindowsWebViewBrowserProcess.Record(browser.NativeBrowserProcessId!.Value);
        using var process = Process.GetCurrentProcess();
        var loader = process.Modules.Cast<ProcessModule>().Single(m => string.Equals(m.ModuleName, "WebView2Loader.dll", StringComparison.OrdinalIgnoreCase));
        Require(string.Equals(loader.FileName, Path.Combine(AppContext.BaseDirectory, "WebView2Loader.dll"), StringComparison.OrdinalIgnoreCase),
            "WebView2 resolved a loader outside the published App: " + loader.FileName);
        const string rendered = "document.querySelector('h1')?.innerText === 'Windows starter' && document.querySelector('.status--ready .status__message')?.innerText === 'Hello from Windows starter: Sunder App'";
        while (await browser.InvokeScriptAsync(rendered).WaitAsync(token) != "true") await Task.Delay(25, token);
        Console.WriteLine("Published React starter: Hello from Windows starter: Sunder App; loader=" + loader.FileName);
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
        AppWebPackageViewControl? view = null;
        // The native surface can be visible before navigation to the package document completes.
        await UntilAsync(() => (view = window.GetVisualDescendants().OfType<AppWebPackageViewControl>().FirstOrDefault())
            is { CanCapture: true, Bridge.CurrentDevelopmentDocument: not null }, token);
        var browser = view!.Browser;
        // The bridge's document identity becomes observable before the page's
        // own script is necessarily ready. Require the exact page to finish
        // initializing before the upgrade test starts interacting with it.
        try
        {
            while (await browser.InvokeScriptAsync("globalThis.startupReady === true").WaitAsync(token) != "true")
                await Task.Delay(25, token);
            return browser;
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            throw new TimeoutException("The startup fixture did not run its page script.", error);
        }
    }

    private static async Task UntilAsync(Func<bool> ready, CancellationToken token,
        [CallerArgumentExpression(nameof(ready))] string? condition = null)
    {
        try
        {
            while (!ready()) await Task.Delay(25, token);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            throw new TimeoutException($"Startup observer timed out waiting for {condition}.", error);
        }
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
