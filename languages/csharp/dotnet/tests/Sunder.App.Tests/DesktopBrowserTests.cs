using System.Diagnostics;
using Sunder.App.Services;
using Sunder.Core.TestSupport;
using Xunit;

namespace Sunder.App.Tests;

public sealed class DesktopBrowserTests
{
    [Fact]
    [Trait("Capability", "Process")]
    [Trait("Prerequisite", "Node")]
    public async Task PrivateLaunchEndsWithTheChildOrOwnerAndCannotOutliveAnAbandonedHandoff()
    {
        using var root = TemporaryDirectoryScope.Create("desktop-browser");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var link = $"http://127.0.0.1:49152/#desktop-v1.{Guid.NewGuid():N}.{Guid.NewGuid():N}.{new string('a', 64)}.{new string('b', 64)}";
        using (var browser = new DesktopBrowser(root.RootPath, Environment.ProcessPath!, link))
        {
            var args = browser.StartInfo.ArgumentList;
            Assert.Contains("--proxy-server=http://127.0.0.1:49152", args);
            Assert.Contains("--proxy-bypass-list=<-loopback>;127.0.0.1:49152", args);
            Assert.DoesNotContain(args, argument => argument.Contains("#desktop-v1.") || argument.StartsWith("--host-resolver-rules"));
            Assert.DoesNotContain(browser.StartInfo.Environment.Keys, key =>
                key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("SUNDER_", StringComparison.OrdinalIgnoreCase));
        }
        var mode = "early";
        ProcessStartInfo Guard()
        {
            var host = Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path) == "dotnet"
                ? path : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            var start = DesktopBrowserGuard.PrivateStart(host);
            foreach (var argument in new[] { "exec", "--runtimeconfig",
                         Path.Combine(AppContext.BaseDirectory, "Sunder.App.Tests.runtimeconfig.json"),
                         Path.Combine(AppContext.BaseDirectory, "desktop-browser-probe/Sunder.App.Tests.dll"),
                         root.RootPath, mode })
                start.ArgumentList.Add(argument);
            return start;
        }
        string[] Profiles() => Directory.GetDirectories(root.RootPath, "browser-*");
        async Task Drain()
        {
            while (Profiles().Length != 0) await Task.Delay(10, token);
        }
        static Task Pending(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
        static Task Attach(Action ready, CancellationToken ct) { ready(); return Pending(ct); }
        await using var windows = new DesktopBrowserWindows(Guard);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => windows.OpenAsync(link, Attach, Pending, token));
        mode = "stall";
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handoff = windows.OpenAsync(link, (ready, _) => { ready(); return lost.Task; }, _ => Task.CompletedTask, token);
        var waiting = root.GetPath("waiting");
        while (!File.Exists(waiting)) await Task.Delay(10, token);
        lost.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => handoff.WaitAsync(token));
        File.Delete(waiting);
        mode = "wait";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            windows.OpenAsync(link, (_, _) => Task.CompletedTask, Pending, token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var launch = windows.OpenAsync(link, Attach, Pending, cancelled.Token);
        while (Profiles().Length == 0)
        {
            Assert.False(launch.IsCompleted, "The guard exited before preparing its private handoff.");
            await Task.Delay(10, token);
        }
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
        await Drain();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            windows.OpenAsync(link, Attach, _ => throw new IOException("private marker"), token));
        Assert.DoesNotContain("private marker", error.ToString());
        await windows.DisposeAsync().AsTask().WaitAsync(token);
        await using var active = new DesktopBrowserWindows(Guard);
        mode = OperatingSystem.IsWindows() ? "helper" : "close";
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await active.OpenAsync(link, async (ready, ct) =>
        {
            ready();
            try { await Pending(ct); }
            finally { detached.TrySetResult(); }
        }, _ => Task.CompletedTask, token);
        var closed = active.Completion;
        Assert.False(closed.IsCompleted);
        var path = Assert.Single(Profiles());
        // A Windows browser can leave a background helper after a normal
        // window close. It must retire with the window, even if detached.
        using var helper = OperatingSystem.IsWindows() ? await ReadHelperAsync() : null;
        var close = Path.Combine(path, "close");
        using (var journal = OperatingSystem.IsWindows()
            ? File.Open(Path.Combine(path, "profile.db-journal"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            : null)
        {
            File.WriteAllText(close, "");
            if (journal is not null)
            {
                // Simulate a transient lock that outlasts the browser job.
                // Wait for the first deletion pass before timing the hold.
                while (File.Exists(close)) await Task.Delay(10, token);
                await Task.Delay(TimeSpan.FromMilliseconds(1500), token);
                Assert.False(closed.IsCompleted);
            }
        }
        await detached.Task.WaitAsync(token);
        await closed.WaitAsync(token);
        Assert.Empty(Profiles());
        if (helper is not null) await helper.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        mode = "wait";
        using var dialog = CancellationTokenSource.CreateLinkedTokenSource(token);
        await active.OpenAsync(link, Attach, _ => Task.CompletedTask, dialog.Token);
        await dialog.CancelAsync();
        var directory = Assert.Single(Profiles());
        Assert.False(File.Exists(Path.Combine(directory, "open.html")));
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await active.OpenAsync(link, (attached, _) => { attached(); return retired.Task; }, _ => Task.CompletedTask, token);
        Assert.NotSame(closed, active.Completion);
        Assert.False(active.Completion.IsCompleted);
        while (Directory.Exists(directory)) await Task.Delay(10, token);
        Assert.Single(Profiles());
        retired.SetResult();
        await Drain();
        await active.OpenAsync(link, Attach, _ => Task.CompletedTask, token);
        await active.DisposeAsync().AsTask().WaitAsync(token);
        Assert.Empty(Directory.GetFileSystemEntries(root.RootPath));
        token.ThrowIfCancellationRequested();

        async Task<Process> ReadHelperAsync()
        {
            var file = Path.Combine(path, "helper");
            while (!File.Exists(file) || new FileInfo(file).Length == 0) await Task.Delay(10, token);
            return Process.GetProcessById(int.Parse(File.ReadAllText(file)));
        }
    }
}
