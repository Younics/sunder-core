using Avalonia.Controls;
using Sunder.App.Bridge;
using Sunder.App.Services;
using Sunder.App.Tests.TestSupport;
using Sunder.Package.Format;
using Sunder.Sdk.Abstractions;
using Xunit;

namespace Sunder.App.Tests;

public sealed class AppBrowserManagerTests
{
    [Fact]
    public void RemotePackageFileScriptsBatchSmallAssetsAndPreserveOrderedFragments()
    {
        const int block = 192 * 1024;
        var bytes = new byte[block * 2 + 1];
        bytes[0] = 251;
        bytes[block] = 255;
        bytes[^1] = 1;
        var path = new string('a', 195) + ".wasm";
        var files = new Dictionary<string, byte[]> { [path] = bytes, ["empty"] = [], ["last"] = [2, 3] };
        var address = new Uri("http://127.0.0.1:51111/snapshot/index.html");
        const string guard = "location.href === \"http://127.0.0.1:51111/snapshot/index.html\" && ";
        var scripts = DesktopCompanionSurface.FileScripts(files, address).ToArray();

        Assert.Equal(3, scripts.Length);
        Assert.All(scripts, script => Assert.InRange(script.Length - guard.Length, 1, 256 * 1024 + 256));
        for (var i = 0; i < 2; i++)
            Assert.Equal(guard + $"companion.append(\"{path}\",{bytes.Length},'{Convert.ToBase64String(bytes, i * block, block)}')", scripts[i]);
        Assert.Equal(guard + $"companion.append(\"{path}\",{bytes.Length},'AQ==')"
            + "&&companion.append(\"empty\",0,'')&&companion.append(\"last\",2,'AgM=')", scripts[2]);

        var tiny = Enumerable.Range(0, 33).ToDictionary(i => $"asset{i}", _ => Array.Empty<byte>());
        var batches = DesktopCompanionSurface.FileScripts(tiny, address).ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(guard + string.Join("&&", tiny.Keys.Take(32).Select(name => $"companion.append(\"{name}\",0,'')")), batches[0]);
        Assert.Equal(guard + "companion.append(\"asset32\",0,'')", batches[1]);
        Assert.Empty(DesktopCompanionSurface.FileScripts(new Dictionary<string, byte[]>(), address));
    }

    [Fact]
    public Task RejectedPackageFragmentStopsTransferBeforeOpeningTheView() => RunAsync(async () =>
    {
        var browser = new Browser();
        Uri? address = null;
        browser.OnNavigate = uri => browser.CompleteNavigation(address = uri);
        var fragments = new List<string>();
        var opened = false;
        browser.Script = script =>
        {
            if (script.Contains("companion.open(")) opened = true;
            if (script.Contains("companion.status")) return "2";
            if (!script.Contains("companion.append(")) return "true";
            fragments.Add(script);
            return fragments.Count == 1 ? "true" : "false";
        };
        await using var surface = new DesktopCompanionSurface(
            new AppBrowserManager(new InlineDispatcher(), _ => browser), Timeout.Infinite);
        var files = new Dictionary<string, byte[]> { ["part.wasm"] = new byte[2 * 192 * 1024 + 1] };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => surface.ShowAsync(new("transcript", "Transcript"), "entry.js", files, deadline.Token));
        Assert.False(opened);
        Assert.Equal(2, fragments.Count);
        Assert.All(fragments, script => Assert.Contains($"location.href === \"{address!.AbsoluteUri}\" && companion.append(", script));
    });

    [Fact]
    public Task ParkedLinkWakesTheReaderAndCanRequestServicesBeforeAcknowledging() => RunAsync(async () =>
    {
        var browser = new Browser();
        browser.OnNavigate = browser.CompleteNavigation;
        var queue = new Queue<string>();
        browser.Script = script =>
        {
            if (script.Contains("companion.status")) return "2";
            if (script.Contains("companion?.next()")) return queue.TryDequeue(out var entry) ? entry : "null";
            if (script.Contains("companion.viewCommand("))
            {
                queue.Enqueue("\"link\"");
                queue.Enqueue("\"1:submit:request\"");
            }
            if (script.Contains("companion.reply("))
            {
                queue.Enqueue("\"link\"");
                queue.Enqueue("\"view:1:yes:prepare\"");
            }
            return "true";
        };
        // An idle timer must not be needed to make progress, even on a
        // destination that has never been visible.
        await using var surface = new DesktopCompanionSurface(
            new AppBrowserManager(new InlineDispatcher(), _ => browser), Timeout.Infinite);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        surface.Cover(null, false, false, hidden: true);
        await surface.ShowAsync(new("transcript", "Transcript"), "entry.js", new Dictionary<string, byte[]>(), token);
        var reading = surface.NextAsync(token);
        Assert.False(reading.IsCompleted);
        await surface.ViewCommandAsync(1, "prepare", "{}", token);
        Assert.Equal("1:submit:request", await reading);
        await surface.ReplyAsync(1, "value", "{}", token);
        Assert.Equal("view:1:yes:prepare", await surface.NextAsync(token));
        Assert.False(surface.Content.IsVisible);
        var idle = surface.NextAsync(token);
        Assert.False(idle.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle);
    });

    [Fact]
    public async Task RemotePackageSurfaceServesOnlyEmbeddedShellFilesWithSeparateFramePolicies()
    {
        await using var server = AppWebContentServer.StartCompanion();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = server.SnapshotEntry };
        using var page = await client.GetAsync(server.SnapshotEntry);
        using var frame = await client.GetAsync("presentation.html");
        page.EnsureSuccessStatusCode();
        frame.EnsureSuccessStatusCode();
        var shellPolicy = Assert.Single(page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("frame-ancestors 'none'", shellPolicy);
        Assert.Contains("frame-src 'self'", shellPolicy);
        Assert.DoesNotContain("wasm-unsafe-eval", shellPolicy);
        var framePolicy = Assert.Single(frame.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("sandbox allow-scripts;", framePolicy);
        Assert.Contains("frame-ancestors 'self'", framePolicy);
        Assert.DoesNotContain("allow-same-origin", framePolicy);
        foreach (var response in new[] { page, frame })
        {
            Assert.Contains("connect-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
            Assert.True(response.Headers.CacheControl!.NoStore);
        }
        foreach (var name in new[] { "desktop.js", "surface.js" })
        {
            using var script = await client.GetAsync(name);
            script.EnsureSuccessStatusCode();
            Assert.Equal("text/javascript", script.Content.Headers.ContentType!.MediaType);
            Assert.False(server.ContainsSnapshotFile(new Uri(server.SnapshotEntry, name), document: true));
        }
        foreach (var name in new[] { "/desktop.html", "desktop.html?other", "index.html", "profiles.js", "_framework/dotnet.js" })
        {
            using var other = await client.GetAsync(name);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, other.StatusCode);
        }
    }

    [Fact]
    public Task ChildNavigationChecksPolicyWithoutChangingAnInFlightParent() => RunAsync(async () =>
    {
        var ui = new InlineDispatcher();
        var browser = new Browser();
        var publication = new AppPackageGenerationPublication();
        publication.Publish();
        await using var manager = new AppBrowserManager(ui, _ => browser);
        await using var service = new AppNativeBrowserService(manager, ui, publication);
        await using var tab = await service.CreateTabAsync();
        var parent = new Uri("https://example.invalid/");
        Assert.True(browser.CheckPolicy(parent));
        browser.StartDocument();
        var revision = tab.DocumentRevision;
        Assert.False(browser.CheckPolicy(new Uri("file:///private.txt")));
        Assert.False(browser.CheckPolicy(new Uri("https://user@example.invalid/")));
        Assert.True(browser.CheckPolicy(new Uri("https://other.invalid/")));
        Assert.Equal(revision, tab.DocumentRevision);
        Assert.True(tab.IsNavigating);
        Assert.Null(tab.Address);
        browser.CompleteNavigation(parent);
        Assert.Equal(parent, tab.Address);
        Assert.False(tab.IsNavigating);
    });

    [Fact]
    public Task NativeTabDrainsAnAcceptedHistoryCheckBeforeReleasingTheView() => RunAsync(async () =>
    {
        var ui = new InlineDispatcher();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = new Browser { History = pending.Task };
        var publication = new AppPackageGenerationPublication();
        publication.Publish();
        await using var manager = new AppBrowserManager(ui, _ => browser);
        await using var service = new AppNativeBrowserService(manager, ui, publication);
        var tab = await service.CreateTabAsync();
        var address = new Uri("https://example.invalid/");
        Assert.True(browser.CheckPolicy(address));
        browser.StartDocument();
        browser.CompleteNavigation(address);
        var history = tab.NavigateHistoryAsync(AppNativeBrowserHistoryActionV1.Forward);
        Task retirement;
        try
        {
            Assert.False(history.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tab.AutomateAsync((_, _) => Task.FromResult(true)));
            retirement = tab.DisposeAsync().AsTask();
            Assert.False(retirement.IsCompleted);
            Assert.False(browser.Closed);
        }
        finally { pending.TrySetResult(false); }
        Assert.False(await history);
        await retirement;
        Assert.True(browser.Closed);
    });

    [Fact]
    public Task UnregisteringWebPackageDrainsItsNativeLeaseWithoutPreparingItForReuse() => RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("sunder-unregister-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "index.html"), "<!doctype html>");
            await using var server = await AppWebContentServer.StartAsync(root.FullName,
                new SunderPackageTargetManifest { EntryPoint = "index.html" }, default);
            var ui = new InlineDispatcher();
            var created = new List<Browser>();
            await using var manager = new AppBrowserManager(ui, _ => { var browser = new Browser(); created.Add(browser); return browser; });
            var registry = new AppPackageViewRegistry(ui);
            var catalog = AppWebRpcContractCatalog.Load(root.FullName, new SunderPackageManifest { ContractBundles = [] },
                new SunderPackageContentIndex(SunderPackageFormat.CurrentContentIndexVersion, []));
            registry.RegisterPackageView("target", new PackageViewRegistration("view", "View"), () =>
                new AppWebPackageViewControl(server.BaseUri, Path.Combine(root.FullName, "target"), server, manager,
                    UnavailableAppWebRpcClient.Instance, catalog, new ExternalBrowserService()), isWebView: true);
            var view = Assert.IsType<AppWebPackageViewControl>(registry.GetOrCreateView("view", _ => false, (_, _, _) => false));
            var sibling = manager.Create(Path.Combine(root.FullName, "sibling"));
            var nativeExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            created[0].NativeDrain = nativeExit.Task;
            try
            {
                Assert.Equal(["view"], registry.UnregisterPackage("target"));
                Assert.Equal(0, created[0].Resets);
                Assert.True(created[0].Closed);
                Assert.Null(view.Content);
                Assert.False(view.Retired.IsCompleted);
                Assert.False(created[1].Closed);
            }
            finally { nativeExit.TrySetResult(); }
            await view.Retired;
            Assert.Equal(1, manager.NativeSessionCount);
            await sibling.RetireAsync();
        }
        finally { root.Delete(recursive: true); }
    });

    [Fact]
    public Task NoDemandDoesNotCreateBrowserAndOnlyCleanSameViewIsReused() => RunAsync(async () =>
    {
        var created = new List<Browser>();
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ => { var view = new Browser(); created.Add(view); return view; });
        Assert.Empty(created);
        var first = manager.Create(Path.Combine(Path.GetTempPath(), "browser-owner", "a"));
        Assert.Single(created);
        var control = first.Control;
        await first.RetireAsync();
        Assert.Equal(1, created[0].Resets);
        Assert.False(created[0].Closed);
        var second = manager.Create(Path.Combine(Path.GetTempPath(), "browser-owner", "a"));
        Assert.Same(control, second.Control);
        var sibling = manager.Create(Path.Combine(Path.GetTempPath(), "browser-owner", "b"));
        Assert.Equal(2, created.Count);
        Assert.NotSame(control, sibling.Control);
        await second.RetireAsync();
        await sibling.RetireAsync();
        Assert.True(created[0].Closed); // The single spare was replaced, not accumulated.
        Assert.False(created[1].Closed);
        await manager.RetireActivationAsync(Path.Combine(Path.GetTempPath(), "browser-owner"));
        Assert.True(created[1].Closed);
    });

    [Fact]
    public Task FailedResetIsNeverCachedAndActivationRetirementPreservesSibling() => RunAsync(async () =>
    {
        var created = new List<Browser>();
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ => { var view = new Browser(); created.Add(view); return view; });
        var aRoot = Path.Combine(Path.GetTempPath(), "owner-a");
        var a = manager.Create(Path.Combine(aRoot, "view"));
        var b = manager.Create(Path.Combine(Path.GetTempPath(), "owner-b", "view"));
        created[0].FailReset = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.RetireAsync());
        Assert.True(created[0].Closed);
        Assert.False(created[1].Closed);
        var replacement = manager.Create(Path.Combine(aRoot, "view"));
        Assert.Equal(3, created.Count);
        await manager.RetireActivationAsync(aRoot);
        Assert.True(created[2].Closed);
        Assert.False(created[1].Closed);
        Assert.Throws<ObjectDisposedException>(() => manager.Create(Path.Combine(aRoot, "another")));
        await b.RetireAsync();
        await replacement.RetireAsync();
    });

    [Fact]
    public Task SynchronousSessionClosureCannotMutateTheShutdownEnumeration() => RunAsync(async () =>
    {
        var closed = new List<Browser>();
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ =>
        {
            var browser = new Browser { Reusable = false }; closed.Add(browser); return browser;
        });
        manager.Create(Path.Combine(Path.GetTempPath(), "first"));
        manager.Create(Path.Combine(Path.GetTempPath(), "second"));
        await manager.DisposeAsync();
        Assert.All(closed, browser => Assert.True(browser.Closed));
        Assert.Equal(0, manager.NativeSessionCount);
    });

    [Fact]
    public Task ConcurrentResetAndActivationRetirementCannotOverwriteOrRecacheAView() => RunAsync(async () =>
    {
        var evicted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new List<Browser>();
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ =>
        {
            var browser = new Browser(); created.Add(browser); return browser;
        });
        var root = Path.Combine(Path.GetTempPath(), "browser-concurrent-retirement");
        var first = manager.Create(Path.Combine(root, "first"));
        var second = manager.Create(Path.Combine(root, "second"));
        var third = manager.Create(Path.Combine(root, "third"));
        created[0].NativeDrain = evicted.Task;
        await first.RetireAsync();
        var secondRelease = second.RetireAsync(); // Evicts first and yields.
        Assert.False(secondRelease.IsCompleted);
        await third.RetireAsync(); // Installs a different idle slot.
        var retirement = manager.RetireActivationAsync(root);
        Assert.False(retirement.IsCompleted);
        evicted.SetResult();
        await Task.WhenAll(secondRelease, retirement);
        Assert.All(created, browser => Assert.True(browser.Closed));
        Assert.Equal(0, manager.NativeSessionCount);
    });

    [Fact]
    public Task FailedIdleEvictionDoesNotSkipOtherViewsOrEngineShutdown() => RunAsync(async () =>
    {
        var created = new List<Browser>();
        var engineClosed = false;
        var manager = new AppBrowserManager(new InlineDispatcher(), _ =>
        {
            var browser = new Browser(); created.Add(browser); return browser;
        }, () => { engineClosed = true; return Task.CompletedTask; });
        var idle = manager.Create(Path.Combine(Path.GetTempPath(), "browser-failed-idle"));
        await idle.RetireAsync();
        created[0].NativeDrain = Task.FromException(new InvalidOperationException("native drain failed"));
        manager.Create(Path.Combine(Path.GetTempPath(), "browser-live-sibling"));
        await Assert.ThrowsAsync<AggregateException>(() => manager.DisposeAsync().AsTask());
        Assert.All(created, browser => Assert.True(browser.Closed));
        Assert.True(engineClosed);
    });

    [Fact]
    public Task IdleExpiryStillOwnsNativeDrainWhenItsActivationRetires() => RunAsync(async () =>
    {
        var nativeDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = new Browser { NativeDrain = nativeDrain.Task };
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ => browser,
            idleRetention: TimeSpan.FromMilliseconds(10));
        var root = Path.Combine(Path.GetTempPath(), "browser-expired-activation");
        var view = manager.Create(Path.Combine(root, "view"));
        await view.RetireAsync();
        while (!browser.Closed) await Task.Delay(5);
        var retirement = manager.RetireActivationAsync(root);
        Assert.False(retirement.IsCompleted);
        nativeDrain.SetResult();
        await retirement;
        Assert.Equal(0, manager.NativeSessionCount);
    });

    [Fact]
    public Task EngineShutdownWaitsForActualSessionDrain() => RunAsync(async () =>
    {
        var nativeDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = new Browser { NativeDrain = nativeDrain.Task, Reusable = false };
        var engineClosed = false;
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ => browser, () => { engineClosed = true; return Task.CompletedTask; });
        var view = manager.Create(Path.Combine(Path.GetTempPath(), "browser-drain"));
        var retirement = view.RetireAsync();
        var shutdown = manager.DisposeAsync().AsTask();
        Assert.True(browser.Closed);
        Assert.False(retirement.IsCompleted);
        Assert.False(shutdown.IsCompleted);
        Assert.False(engineClosed);
        nativeDrain.SetResult();
        await Task.WhenAll(retirement, shutdown);
        Assert.True(engineClosed);
    });

    [Fact]
    public Task ReopenWaitsForCleanupAndSkippedReopensNeverCreateNativeViews() => RunAsync(async () =>
    {
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new List<Browser>();
        await using var manager = new AppBrowserManager(new InlineDispatcher(), _ =>
        {
            var browser = new Browser { DocumentDrain = reset.Task, OnNavigate = _ => navigated.TrySetResult() };
            created.Add(browser); return browser;
        });
        var key = Path.Combine(Path.GetTempPath(), "browser-pending-reopen");
        var old = manager.Create(key);
        var documentCleanup = old.RetireDocumentAsync();
        Assert.False(documentCleanup.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => old.Navigate(new Uri("https://retired.invalid")));
        var skipped = new List<Task>();
        for (var i = 0; i < 12; i++)
        {
            var abandoned = manager.Create(key);
            abandoned.Navigate(new Uri("https://abandoned.invalid"));
            skipped.Add(abandoned.RetireAsync());
        }
        var reopened = manager.Create(key);
        reopened.Navigate(new Uri("https://current.invalid"));
        Assert.Single(created);
        Assert.False(navigated.Task.IsCompleted);
        var oldCleanup = old.RetireAsync();
        reset.SetResult();
        await Task.WhenAll(skipped.Append(oldCleanup));
        await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(created); // The cleaned original is reused, not a replacement for every click.
        Assert.False(created[0].Closed);
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var nextReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            created[0].DocumentDrain = nextReset.Task;
            navigated = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = reopened.RetireDocumentAsync();
            var next = manager.Create(key);
            next.Navigate(new Uri("https://current.invalid"));
            var previousCleanup = reopened.RetireAsync();
            nextReset.SetResult();
            await previousCleanup;
            await navigated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(created[0].Control, Assert.IsType<ContentControl>(next.Control).Content);
            reopened = next;
        }
        await reopened.RetireAsync();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WatchdogTimeoutRetainsTheActualDrainAndNeverClaimsCompletion(bool delayEngine) => RunAsync(async () =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var browser = new Browser { Reusable = false, NativeDrain = delayEngine ? Task.CompletedTask : release.Task };
        var engineEntered = false;
        var manager = new AppBrowserManager(new InlineDispatcher(), _ => browser, () =>
        {
            engineEntered = true;
            return delayEngine ? release.Task : Task.CompletedTask;
        });
        var lease = manager.Create(Path.Combine(Path.GetTempPath(), "browser-watchdog"));
        var cleanup = manager.DisposeAsync().AsTask();
        Assert.False(lease.CanCapture);
        Assert.Throws<ObjectDisposedException>(() => lease.Navigate(new Uri("https://retired.invalid")));
        Assert.False(await BoundedCleanup.RunAsync("testing retained browser cleanup", () => cleanup, TimeSpan.FromTicks(1)));
        Assert.False(cleanup.IsCompleted);
        Assert.True(AppCleanupQuarantine.IsRetained(cleanup));
        Assert.Same(cleanup, manager.DisposeAsync().AsTask());
        Assert.Equal(delayEngine, engineEntered);
        release.SetResult();
        await cleanup;
        Assert.True(engineEntered);
        Assert.Equal(0, manager.NativeSessionCount);
    });

    [Fact]
    public Task FailedPredecessorDoesNotCreateOrPublishAReplacement() => RunAsync(async () =>
    {
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = 0;
        var manager = new AppBrowserManager(new InlineDispatcher(), _ =>
        {
            created++;
            return new Browser { DocumentDrain = reset.Task };
        });
        var key = Path.Combine(Path.GetTempPath(), "browser-failed-reopen");
        var first = manager.Create(key);
        var documentCleanup = first.RetireDocumentAsync();
        var reopened = manager.Create(key);
        reopened.Failed += (_, _) => failure.TrySetResult();
        var cleanup = first.RetireAsync();
        reset.SetException(new InvalidOperationException("native reset failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => documentCleanup);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cleanup);
        await failure.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, created);
        Assert.False(reopened.CanCapture);
        await Assert.ThrowsAsync<AggregateException>(() => manager.DisposeAsync().AsTask());
    });

    private static Task RunAsync(Func<Task> work)
    {
        var previous = SynchronizationContext.Current;
        using var context = new SingleThreadSynchronizationContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var task = work(); context.RunUntilCompleted(task); task.GetAwaiter().GetResult();
            return Task.CompletedTask;
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> action) => action();
        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
        public Task<T> InvokeAsync<T>(Func<Task<T>> action) => action();
    }
    private sealed class Browser : IAppWebView
    {
        public Control Control { get; } = new Border();
        public bool CanReset => Reusable;
        internal bool Reusable = true, Closed, FailReset;
        internal int Resets;
        internal Task NativeDrain = Task.CompletedTask;
        internal Task DocumentDrain = Task.CompletedTask;
        internal Task<bool> History = Task.FromResult(false);
        internal Action<Uri>? OnNavigate;
        internal Func<string, string>? Script;
        public Task ResetAsync() { Resets++; return FailReset ? Task.FromException(new InvalidOperationException("reset failed")) : DocumentDrain; }
        public Task DrainNativeRetirementAsync() => NativeDrain;
        public void Dispose() => Closed = true;
        public void Navigate(Uri uri) => OnNavigate?.Invoke(uri);
        public Task<bool> TryNavigateHistoryAsync(AppNativeBrowserHistoryActionV1 action) => History;
        private Action? _documentStarted;
        public void ConfigureNativeTab(Action documentStarted) => _documentStarted = documentStarted;
        internal void StartDocument() => _documentStarted!.Invoke();
        internal bool CheckPolicy(Uri uri)
        {
            var args = new AppWebNavigationStartingEventArgs(uri);
            NavigationStarting?.Invoke(this, args);
            return !args.Cancel;
        }
        internal void CompleteNavigation(Uri uri) => NavigationCompleted?.Invoke(this, new(uri, true));
        public void Stop() { }
        public Task<string?> InvokeScriptAsync(string script) => Task.FromResult<string?>(Script?.Invoke(script) ?? "true");
        public event EventHandler<AppWebNavigationStartingEventArgs>? NavigationStarting;
        public event EventHandler<AppWebNavigationCompletedEventArgs>? NavigationCompleted;
        public event EventHandler<AppWebNewWindowRequestedEventArgs>? NewWindowRequested { add { } remove { } }
        public event EventHandler<AppWebResourceRequestedEventArgs>? ResourceRequested { add { } remove { } }
        public event EventHandler<AppWebMessageReceivedEventArgs>? MessageReceived { add { } remove { } }
    }
}
