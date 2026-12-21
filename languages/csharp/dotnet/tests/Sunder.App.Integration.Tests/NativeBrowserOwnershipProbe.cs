using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Sunder.App.Bridge;
using Sunder.App.Services;
using Sunder.Package.Format;

namespace Sunder.App.Integration.Tests;

internal static class NativeBrowserOwnershipProbe
{
    internal static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop, string root)
    {
        var started = Stopwatch.GetTimestamp();
        void Stage(string stage) => Console.WriteLine($"native-tab: {stage}; elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0}");
        Stage("preparing");
        var content = Directory.CreateDirectory(Path.Combine(root, "page")).FullName;
        await File.WriteAllTextAsync(Path.Combine(content, "index.html"),
            "<!doctype html><title>Shared native tab</title><button id='count' style='position:fixed;inset:0;width:100%;height:100%'>0</button><script src='page.js'></script>");
        await File.WriteAllTextAsync(Path.Combine(content, "page.js"),
            "document.querySelector('button').onclick = event => { window.trusted = event.isTrusted; event.target.textContent = Number(event.target.textContent) + 1; };");
        var target = new SunderPackageTargetManifest
        {
            Role = "app", Rid = RuntimeInformation.RuntimeIdentifier, Kind = "web",
            EntryPoint = "index.html", RequiredHostCapabilities = ["core.v1"],
            Views =
            [
                new() { ViewId = "native", DisplayName = "Native", Route = "/", DefaultPlacement = "middle", ShowInHotbar = true },
                new() { ViewId = "next", DisplayName = "Next", Route = "/next", DefaultPlacement = "middle", ShowInHotbar = true },
            ],
        };
        await using var server = await AppWebContentServer.StartAsync(content, target, default);
        var ui = AvaloniaUiDispatcher.Instance;
        var publication = new AppPackageGenerationPublication();
        publication.Publish();
        await using var manager = new AppBrowserManager(ui);
        await using var browser = new AppNativeBrowserService(manager, ui, publication);
        await using var tab = await browser.CreateTabAsync();
        var window = new Window { Title = "Sunder native tab ownership", Width = 560, Height = 360, Content = tab.View };
        desktop.MainWindow = window;
        window.Show();
        Stage("attached");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        try
        {
            var navigation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.StateChanged += (_, _) =>
            {
                if (navigation.Task.IsCompleted || tab.DocumentRevision == 0) return;
                if (tab.IsNavigating) Stage("website navigation started");
                else if (tab.Address == server.BaseUri) navigation.TrySetResult();
                else navigation.TrySetException(new InvalidOperationException("The first website navigation did not reach the fixture."));
            };
            await tab.NavigateAsync(server.BaseUri, deadline.Token);
            await navigation.Task.WaitAsync(deadline.Token);
            Stage("website loaded");
            var revision = tab.DocumentRevision;
            Require(!await tab.NavigateHistoryAsync(AppNativeBrowserHistoryActionV1.Forward, deadline.Token)
                    && tab.DocumentRevision == revision, "A missing history entry changed the live document.");
            Stage("empty history checked");
            const string count = "Number(document.querySelector('button').textContent)";
            var initialMouseTarget = OperatingSystem.IsMacOS() ? HitTestMacTab(tab.View) : 0;
            if (OperatingSystem.IsMacOS())
            {
                Require(initialMouseTarget != 0, "The native document did not accept pointer hit tests.");
                Require(MacPageHasFocus(tab.View, focus: true), "The native tab could not acquire keyboard focus.");
            }

            var entered = new TaskCompletionSource<IAppNativeBrowserAutomationV1>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var automation = tab.AutomateAsync(async (owner, token) =>
            {
                try
                {
                    Stage("input locked");
                    Require(await owner.EvaluateAsync(revision, "typeof window.sunder") == "\"undefined\"",
                        "An external document received the package bridge.");
                    Stage("bridge absent");
                    while (await owner.EvaluateAsync(revision, "typeof document.querySelector('button')?.onclick === 'function'") != "true")
                        await Task.Delay(25, token);
                    Require(await owner.EvaluateAsync(revision, "(document.querySelector('button').click(), " + count + ")")
                            == "1",
                        "Automation did not change the displayed document.");
                    Stage("automation clicked");
                    // Change the actual package viewport after submission, before
                    // the UI thread can process the native completion callback.
                    var before = tab.View.Bounds;
                    var capture = owner.CaptureAsync(revision, 160);
                    tab.View.Margin = new Avalonia.Thickness(0, 36, 72, 0);
                    window.UpdateLayout();
                    Require(before.Width > tab.View.Bounds.Width && before.Height > tab.View.Bounds.Height,
                        "The in-flight capture fixture did not resize the native tab.");
                    var image = AppDevelopmentViewOperations.ValidatePng(await capture);
                    Require(Math.Max(image.Width, image.Height) is > 0 and <= 160 && tab.DocumentRevision == revision,
                        "A resize invalidated the tab image or changed the document.");
                    var second = owner.CaptureAsync(revision, 160);
                    tab.View.Margin = default;
                    window.UpdateLayout();
                    Require((await second).Length > 0 && tab.View.Bounds == before, "The restored tab could not be captured.");
                    Stage("captured during shrink and expand");
                    entered.TrySetResult(owner);
                    await Task.Delay(Timeout.Infinite, token);
                    return true;
                }
                finally
                {
                    // Only the accepted operation is held for the hand-back
                    // check. Propagate earlier failures to the waiting probe.
                    if (entered.Task.IsCompletedSuccessfully) await settle.Task;
                }
            }, deadline.Token);
            try
            {
                if (await Task.WhenAny(entered.Task, automation).WaitAsync(deadline.Token) == automation) await automation;
                var lease = await entered.Task.WaitAsync(deadline.Token);
                Require(tab.IsAutomating, "The tab handed back input before the automation owner released it.");
                if (OperatingSystem.IsMacOS())
                {
                    Require(HitTestMacTab(tab.View) != initialMouseTarget,
                        "The native document was still the pointer target during automation.");
                    SendMacClick(tab.View);
                    await Task.Delay(150, deadline.Token);
                    Require(!MacPageHasFocus(tab.View, focus: false), "The native document retained keyboard focus during automation.");
                }
                var handback = tab.TakeBackControlAsync();
                Require(!handback.IsCompleted && tab.IsAutomating, "Take back did not wait for accepted work.");
                try
                {
                    await lease.EvaluateAsync(revision, "document.querySelector('button').click()");
                    throw new InvalidOperationException("Revoked automation applied a late command.");
                }
                catch (OperationCanceledException) { }
                settle.TrySetResult();
                await handback.WaitAsync(deadline.Token);
                try { await automation; throw new InvalidOperationException("Revoked automation returned success."); }
                catch (OperationCanceledException) { }
                Require(!tab.IsAutomating, "The tab did not hand control back to the user.");
                Stage("handed back");
                var value = await tab.AutomateAsync((owner, _) =>
                    owner.EvaluateAsync(revision, count), deadline.Token);
                Require(value == "1", $"Expected one automation click and no user clicks while locked; observed {value}.");
                if (OperatingSystem.IsMacOS())
                {
                    Require(HitTestMacTab(tab.View) == initialMouseTarget,
                        "The native document did not regain its pointer target after hand-back.");
                    SendMacClick(tab.View);
                    var native = (NativeWebView)((Decorator)tab.View).Child!;
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    while (await native.InvokeScript($"String(window.trusted) + ':' + {count}") is var response && response != "true:2")
                    {
                        Require(timer.Elapsed < TimeSpan.FromSeconds(5), $"WebKit did not see exactly one trusted user click: {response}.");
                        await Task.Delay(40, deadline.Token);
                    }
                    Require(tab.DocumentRevision == revision, "Pointer input replaced the document.");
                    Console.WriteLine("native-pointer: blocked during automation, trusted click after hand-back");
                }
                try
                {
                    await tab.AutomateAsync((owner, _) => owner.EvaluateAsync(revision - 1, "document.title"), deadline.Token);
                    throw new Exception("An older approved document revision reached the displayed tab.");
                }
                catch (InvalidOperationException) { }
            }
            finally { settle.TrySetResult(); }
            await tab.AutomateAsync(async (owner, token) =>
            {
                var next = server.GetRouteUri("/next");
                await owner.NavigateAsync(next);
                Stage("next document");
                Require(tab.Address == next, "The native navigation did not settle on its requested document.");
                Require(await owner.NavigateHistoryAsync(tab.DocumentRevision, AppNativeBrowserHistoryActionV1.Back)
                        && tab.Address == server.BaseUri, "Native back did not follow this tab's history.");
                Stage("back");
                Require(await owner.NavigateHistoryAsync(tab.DocumentRevision, AppNativeBrowserHistoryActionV1.Forward)
                        && tab.Address == next, "Native forward did not follow this tab's history.");
                Stage("forward");
                Require(await owner.NavigateHistoryAsync(tab.DocumentRevision, AppNativeBrowserHistoryActionV1.Reload)
                        && tab.Address == next, "Native reload did not settle on this tab's document.");
                Stage("reloaded");
                var parent = new Uri(Environment.GetEnvironmentVariable("SUNDER_TEST_FRAME_SITE")!);
                await owner.NavigateAsync(parent);
                var approved = tab.DocumentRevision;
                await owner.EvaluateAsync(approved, """
                    (() => {
                        const frame = document.createElement('iframe');
                        frame.src = '/child';
                        document.body.append(frame);
                        return true;
                    })()
                    """);
                while (await owner.EvaluateAsync(approved, "document.querySelector('iframe').contentDocument?.title === 'Child'") != "true")
                    await Task.Delay(25, token);
                Require(tab.Address == parent && !tab.IsNavigating && tab.DocumentRevision == approved
                    && (await owner.CaptureAsync(approved, 160)).Length > 0, "An iframe invalidated its approved parent.");
                Stage("captured after child navigation");
                // The very same URL in the main frame must invalidate approval.
                var child = new Uri(parent, "/child");
                await owner.NavigateAsync(child);
                Require(tab.Address == child && tab.DocumentRevision > approved, "A top-level load retained the previous approval.");
                try
                {
                    await owner.EvaluateAsync(approved, "document.title");
                    throw new Exception("An approval survived a top-level document change.");
                }
                catch (InvalidOperationException) { }
                return true;
            }, deadline.Token);
            await using var local = await browser.CreateTabAsync(deadline.Token);
            var siteRevision = tab.DocumentRevision;
            const string mark = "globalThis.retained = 'same page'";
            await tab.AutomateAsync((owner, _) => owner.EvaluateAsync(siteRevision, mark), deadline.Token);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var other = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/forbidden";
            var entry = await local.SetLocalContentAsync("index.html", new Dictionary<string, string>
            {
                ["index.html"] = "<!doctype html><button>0</button><script src='sub/local.js'></script>",
                ["sub/local.js"] = "document.querySelector('button').onclick = e => e.target.textContent = '1';" +
                    $"fetch('{other}').then(() => window.probe = 'sent', () => window.probe = 'blocked');",
            }, deadline.Token);
            window.Content = local.View;
            window.UpdateLayout();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Loaded);
            var popups = 0;
            Stage("snapshot attached");
            local.NewTabRequested += _ => popups++;
            await local.AutomateAsync(async (owner, token) =>
            {
                // A newly selected tab can be under Agent control from its very first navigation.
                await owner.NavigateAsync(entry);
                Stage("snapshot loaded");
                var revision = local.DocumentRevision;
                Require(await owner.EvaluateAsync(revision, "(document.querySelector('button').click(), " + count + ")") == "1",
                    "The local tab did not execute an explicitly supplied script.");
                while (await owner.EvaluateAsync(revision, "typeof window.probe") == "\"undefined\"")
                    await Task.Delay(25, token);
                Require(await owner.EvaluateAsync(revision, "window.probe") == "\"blocked\"" && !listener.Pending(),
                    "A local tab could contact an unrelated HTTP server.");
                try { await owner.NavigateAsync(new Uri(other)); throw new Exception("Local tab left its snapshot."); }
                catch (ArgumentException) { }
                await owner.EvaluateAsync(revision, $"(window.open('{other}'),location.assign('{other}'),true)");
                await Task.Delay(200, token);
                Require(popups == 0 && local.DocumentRevision == revision &&
                    await owner.EvaluateAsync(revision, count) == "1", "Page script escaped the local tab.");
                return true;
            }, deadline.Token);
            Require(!listener.Pending(), "A rejected navigation opened a network connection outside the snapshot.");
            Require(local.Address == entry, "The local document changed after a rejected navigation.");
            Stage("snapshot isolated");
            window.Content = tab.View;
            window.UpdateLayout();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, Avalonia.Threading.DispatcherPriority.Loaded);
            Require(await tab.AutomateAsync((owner, _) => owner.EvaluateAsync(siteRevision, "globalThis.retained"), deadline.Token)
                == "\"same page\"", "Switching tabs reloaded the website.");
            Stage("website reattached");
            await local.DisposeAsync();
            Stage("detached snapshot retired");
            await tab.DisposeAsync();
            Stage("website retired");
            Console.WriteLine("shared-native-tab; no-package-bridge; automation-canceled; same-document; local-snapshot");
        }
        finally
        {
            await tab.DisposeAsync();
            window.Close();
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static nint HitTestMacTab(Control control)
    {
        var native = (NativeWebView)((Decorator)control).Child!;
        var handle = (IAppleWKWebViewPlatformHandle)native.TryGetPlatformHandle()!;
        var view = handle.WKWebView;
        var parent = Message(view, Selector("superview"));
        var local = new NativePoint(22, IsFlipped(view, Selector("isFlipped")) ? 17 : native.Bounds.Height - 17);
        var location = ConvertPoint(view, Selector("convertPoint:toView:"), local, parent);
        return HitTest(view, Selector("hitTest:"), location);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static bool MacPageHasFocus(Control control, bool focus)
    {
        var native = (NativeWebView)((Decorator)control).Child!;
        var view = ((IAppleWKWebViewPlatformHandle)native.TryGetPlatformHandle()!).WKWebView;
        var window = Message(view, Selector("window"));
        if (focus && !Query(window, Selector("makeFirstResponder:"), view)) return false;
        var responder = Message(window, Selector("firstResponder"));
        return responder == view || responder != 0 && Query(responder, Selector("isKindOfClass:"), Class("NSView"))
            && Query(responder, Selector("isDescendantOf:"), view);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static void SendMacClick(Control control)
    {
        // Dispatch both events in this process, addressed only to our own test window.
        // AppKit performs the hit test and WebKit receives a trusted pointer event.
        var native = (NativeWebView)((Decorator)control).Child!;
        var view = ((IAppleWKWebViewPlatformHandle)native.TryGetPlatformHandle()!).WKWebView;
        var window = Message(view, Selector("window"));
        var point = new NativePoint(native.Bounds.Width / 2, native.Bounds.Height / 2);
        var location = ConvertPoint(view, Selector("convertPoint:toView:"), point, 0);
        var number = Message(window, Selector("windowNumber"));
        var time = Uptime(Message(Class("NSProcessInfo"), Selector("processInfo")), Selector("systemUptime"));
        var eventNumber = (nint)(time * 1000);
        var create = Selector("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:");
        for (var type = 1; type <= 2; type++)
        {
            var input = MouseEvent(Class("NSEvent"), create, type, location, 0, time + type * 0.001,
                number, 0, eventNumber, 1, type == 1 ? 1f : 0f);
            Require(input != 0 && window != 0, "The test window could not receive an AppKit event.");
            SendEvent(window, Selector("sendEvent:"), input);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(double X, double Y);
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [DllImport(ObjC, EntryPoint = "objc_getClass")] private static extern nint Class(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Query(nint target, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint MouseEvent(nint target, nint selector, nint type, NativePoint point, nint flags,
        double time, nint window, nint context, nint number, nint clicks, float pressure);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendEvent(nint target, nint selector, nint input);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern double Uptime(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "sel_registerName")] private static extern nint Selector(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Message(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool IsFlipped(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern NativePoint ConvertPoint(nint target, nint selector, NativePoint point, nint view);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint HitTest(nint target, nint selector, NativePoint point);
}
