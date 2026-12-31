using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Sunder.Companions;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.LocalState;

namespace Sunder.App.Services;

// Keep even the short-lived proof out of process arguments. A fresh browser
// profile also prevents an earlier occupant of this port from intercepting
// the launch with a service worker, extension, or cached document.
internal sealed class DesktopBrowser : IDisposable
{
    private readonly string _directory;
    private readonly string _identity;
    private readonly string _entry;
    internal ProcessStartInfo StartInfo { get; }
    internal static bool IsOpen => Avalonia.Application.Current is App app && !app.DesktopWindows.Completion.IsCompleted;

    internal static string? Find()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft/Edge/Application/msedge.exe"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft/Edge/Application/msedge.exe"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google/Chrome/Application/chrome.exe")]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                   "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"]
                : ["/usr/bin/google-chrome-stable", "/usr/bin/microsoft-edge-stable", "/usr/bin/chromium"];
        return candidates.FirstOrDefault(path => Path.IsPathFullyQualified(path) && File.Exists(path));
    }

    internal DesktopBrowser(string root, string executable, string launch)
    {
        CompanionHost.ParseDesktop(launch, out var port, out _);
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new FileNotFoundException();
        _directory = Path.Combine(root, $"browser-{Guid.NewGuid():N}");
        CompanionStateFile.EnsurePrivateDirectory(root, _directory);
        _identity = RuntimeOwnedFileSystem.GetMutableDirectoryIdentity(_directory);
        _entry = Path.Combine(_directory, "open.html");
        try
        {
            // The canonical launch parser above admits only a fixed loopback
            // URL with decimal port and hexadecimal fields. No executable JS.
            using var file = OperatingSystem.IsWindows()
                ? RuntimeOwnedFileSystem.CreateFile(_entry, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None)
                : new FileStream(_entry, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
            file.Write(Encoding.UTF8.GetBytes($"""
                <!doctype html><meta name="referrer" content="no-referrer">
                <meta http-equiv="Content-Security-Policy" content="default-src 'none'; base-uri 'none'; form-action 'none'">
                <meta http-equiv="refresh" content="0;url={launch}"><title>Sunder</title>
                """));
            StartInfo = DesktopBrowserGuard.PrivateStart(executable);
            StartInfo.WorkingDirectory = _directory;
            if (OperatingSystem.IsWindows())
            {
                // Edge may start background helpers without --user-data-dir.
                // Keep their default data and temporary files private too.
                var home = Directory.CreateDirectory(Path.Combine(_directory, "home")).FullName;
                foreach (var name in new[] { "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP" })
                    StartInfo.Environment[name] = home;
            }
            // Only the launch's own listener is direct. Route browser HTTP
            // proxy requests to that same listener, which rejects CONNECT and
            // absolute targets. Do not rely on browser switches for authority:
            // the shell enforces its own CSP and authenticated channel.
            foreach (var argument in new[] { "--no-first-run", "--no-default-browser-check",
                         "--disable-background-networking", "--disable-background-mode", "--disable-extensions", "--disable-component-update",
                         "--disable-sync", "--disable-quic", "--proxy-server=" + CompanionHost.DesktopOrigin(port),
                         $"--proxy-bypass-list=<-loopback>;127.0.0.1:{port}",
                         "--user-data-dir=" + Path.Combine(_directory, "profile"), "--app=" + new Uri(_entry).AbsoluteUri })
                StartInfo.ArgumentList.Add(argument);
        }
        catch { Dispose(); throw; }
    }

    internal static async Task LaunchAsync(string browser, RuntimeConnectionState.LocalHostOperation owner,
        HostManagementClient client, HostHandshakeResponse host, HostCompanionStatus status, CancellationToken token,
        Func<string, string, Func<CancellationToken, Task>, CancellationToken, Task>? open = null,
        DesktopBrowserWindows? windows = null)
    {
        token.ThrowIfCancellationRequested();
        owner.EnsureCurrent();
        var reply = await client.SubmitCompanionCommandAsync(host,
            new(status.HostId, status.OwnerRevision, HostCompanionActions.LaunchDesktop), token);
        var id = reply.DesktopLaunchId ?? throw new InvalidDataException();
        try
        {
            owner.EnsureCurrent();
            token.ThrowIfCancellationRequested();
            Task Confirm(CancellationToken ct) => client.DesktopHandoffAsync(host, id, abandon: false, ct);
            if (open is null) await OpenAsync(reply.BrowserLink!, owner, host, id, Confirm, token, windows);
            else await open(browser, reply.BrowserLink!, Confirm, token);
            owner.EnsureCurrent();
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                owner.EnsureCurrent();
                await client.DesktopHandoffAsync(host, id, abandon: true, stop.Token);
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
            throw;
        }
    }

    private static Task OpenAsync(string launch, RuntimeConnectionState.LocalHostOperation owner,
        HostHandshakeResponse host, Guid id, Func<CancellationToken, Task> confirm, CancellationToken token,
        DesktopBrowserWindows? windows)
    {
        token.ThrowIfCancellationRequested();
        windows ??= (Avalonia.Application.Current as App)?.DesktopWindows ?? throw new InvalidOperationException();
        async Task Attach(Action ready, CancellationToken lifetime)
        {
            // The issuing client is disposed after handoff. Keep this connection
            // tied to the original owner for as long as the window is open.
            using var client = owner.CreateOwnerClient();
            await client.WatchDesktopAsync(host, id, ready,
                panel => windows.RequestPanel(owner, panel, lifetime), lifetime).ConfigureAwait(false);
        }
        return windows.OpenAsync(launch, Attach, confirm, token);
    }

    // The guard owns this one browser from creation through profile removal.
    // Only the native App can keep the anonymous pipe open. The browser has
    // separate standard handles and never receives that pipe or its messages.
    internal async Task RunAsync(Stream control, Stream status, CancellationToken deadline)
    {
        Process? process = null;
        SafeFileHandle? job = null;
        try
        {
            deadline.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows())
            {
                job = WindowsJobProcess.CreateTemporaryJob();
                process = WindowsJobProcess.StartTemporary(StartInfo, job);
            }
            else
            {
                process = Process.Start(StartInfo) ?? throw new InvalidOperationException();
                process.StandardInput.Close();
                _ = DesktopBrowserGuard.ObserveAsync(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null));
                _ = DesktopBrowserGuard.ObserveAsync(process.StandardError.BaseStream.CopyToAsync(Stream.Null));
            }
            var exit = process.WaitForExitAsync();
            var confirmed = Task.Run(control.ReadByte);
            if (await Task.WhenAny(exit, confirmed).WaitAsync(deadline) == exit || await confirmed != 1) return;
            RemoveEntry();
            status.WriteByte(1);
            status.Flush();
            // No further commands. EOF, unexpected input and a user closing
            // the browser all end this window, including after an App crash.
            await Task.WhenAny(exit, Task.Run(control.ReadByte));
        }
        finally
        {
            if (process is null)
            {
                job?.Dispose();
                Dispose();
            }
            else await CleanupAsync(process, job).ConfigureAwait(false);
        }
    }

    private void RemoveEntry()
    {
        RuntimeOwnedFileSystem.ValidateMutableDirectoryIdentity(_directory, _identity);
        File.Delete(_entry);
    }

    private async Task CleanupAsync(Process process, SafeFileHandle? job)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using (process)
        {
            try
            {
                try
                {
                    if (job is null)
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                    }
                    else if (!process.HasExited && process.CloseMainWindow())
                        await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                }
                finally { job?.Dispose(); }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                AppSessionLog.WriteInfo("Could not close the Desktop browser.");
                if (job is null) return;
            }
            // Profile journals can remain locked after the main process exits.
            // Leave room for the two-second window close and the owner's
            // eight-second guard deadline. Revalidate the directory on each pass.
            var started = Stopwatch.GetTimestamp();
            var delay = 50;
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(4))
            {
                try { RemoveProfile(); return; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    delay = Math.Min(400, 2 * delay);
                }
            }
            Dispose();
        }
    }

    private void RemoveProfile()
    {
        RuntimeOwnedFileSystem.ValidateMutableDirectoryIdentity(_directory, _identity);
        Directory.Delete(_directory, recursive: true);
    }

    public void Dispose()
    {
        try { RemoveProfile(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            AppSessionLog.WriteInfo("Could not remove a temporary Desktop browser profile.");
        }
    }
}
