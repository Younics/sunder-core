using System.Diagnostics;
using System.Text;
using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.App.Services;

// A second invocation of this executable runs no shell, update logic or Host
// client. It has only the single-use launch and its parent's anonymous pipe.
internal static class DesktopBrowserGuard
{
    internal const string Argument = "--desktop-browser-v1";

    internal static ProcessStartInfo PrivateStart(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            // Process wraps stdin in an auto-flushing StreamWriter. Its
            // preamble must never precede the binary length on the pipe.
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        // A launcher may inherit credentials or development settings.
        // Pass only the OS profile, display session and locale it needs.
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "SystemDrive", "WINDIR", "ProgramFiles",
                     "ProgramFiles(x86)", "ProgramData", "LOCALAPPDATA", "APPDATA", "USERPROFILE", "TEMP", "TMP",
                     "HOME", "USER", "LANG", "LC_ALL", "LC_CTYPE", "TMPDIR", "DISPLAY", "WAYLAND_DISPLAY",
                     "XAUTHORITY", "XDG_RUNTIME_DIR", "XDG_SESSION_TYPE", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        return start;
    }

    internal static ProcessStartInfo StartInfo()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException();
        var start = PrivateStart(path);
        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        else
        {
            // A framework-dependent apphost can be using a private SDK.
            // Propagate its runtime location only to this copy of ourselves.
            var architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
            foreach (var name in new[] { $"DOTNET_ROOT_{architecture.ToString().ToUpperInvariant()}", "DOTNET_ROOT" })
                if (Environment.GetEnvironmentVariable(name) is { } location && Path.IsPathFullyQualified(location))
                    start.Environment[name] = location;
        }
        start.ArgumentList.Add(Argument);
        start.Environment[AppLocalState.StateRootEnvironmentVariable] = AppLocalState.RootPath;
        start.WorkingDirectory = AppLocalState.RootPath;
        return start;
    }

    // A competing exit or cancellation can finish the handoff first. Keep
    // observing the pipe or request until it actually finishes, without
    // delaying the close of stdin that lets the other process exit.
    internal static async Task ObserveAsync(Task pending)
        => await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    internal static async Task<int> RunAsync(Func<string, DesktopBrowser>? create = null)
    {
        try
        {
            if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var input = Console.OpenStandardInput();
            var output = Console.OpenStandardOutput();
            var launch = await Task.Run(() =>
            {
                var size = input.ReadByte();
                if (size <= 0) throw new InvalidDataException();
                var bytes = new byte[size];
                input.ReadExactly(bytes);
                return Encoding.ASCII.GetString(bytes);
            }).WaitAsync(timeout.Token);
            CompanionHost.ParseDesktop(launch, out _, out _);
            var browser = create is null
                ? new DesktopBrowser(AppLocalState.RootPath, DesktopBrowser.Find() ?? throw new FileNotFoundException(), launch)
                : create(launch);
            await browser.RunAsync(input, output, timeout.Token);
            return 0;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // Neither the failed input nor process diagnostics are public.
            return 1;
        }
    }
}

internal sealed class DesktopBrowserWindows : IAsyncDisposable
{
    internal delegate void ShowPanel(RuntimeConnectionState.LocalHostOperation owner, HostDesktopWindow panel,
        CancellationToken lifetime);

    private readonly object _gate = new();
    private readonly Func<ProcessStartInfo> _guard;
    private ShowPanel? _show;
    private Action<ShowPanel>? _pending;
    private CancellationTokenSource? _current;
    private Task _drain = Task.CompletedTask;
    private bool _closed;

    internal DesktopBrowserWindows() : this(DesktopBrowserGuard.StartInfo) { }
    internal DesktopBrowserWindows(Func<ProcessStartInfo> guard) => _guard = guard;

    // The verified browser can open while native controls are still loading.
    // Hold at most one request until the dispatcher can take it. Retiring a
    // launch drops its request even if the native App hasn't attached yet.
    internal void BindPanels(ShowPanel show)
    {
        lock (_gate)
        {
            if (_closed) return;
            _show = show;
            var pending = _pending;
            _pending = null;
            pending?.Invoke(show);
        }
    }

    internal void RequestPanel(RuntimeConnectionState.LocalHostOperation owner, HostDesktopWindow panel,
        CancellationToken lifetime)
    {
        lock (_gate)
        {
            if (_closed || lifetime.IsCancellationRequested) return;
            if (_show is not null) _show(owner, panel, lifetime);
            else _pending ??= show =>
            {
                if (!lifetime.IsCancellationRequested) show(owner, panel, lifetime);
            };
        }
    }

    // Capture the lifetime of the confirmed launch. A replacement has its
    // own completion and must never be closed by the preceding window's exit.
    internal Task Completion { get { lock (_gate) return _drain; } }

    internal Task OpenAsync(string launch, Func<Action, CancellationToken, Task> attach,
        Func<CancellationToken, Task> confirm, CancellationToken token)
    {
        CompanionHost.ParseDesktop(launch, out _, out _);
        lock (_gate)
        {
            if (_closed || token.IsCancellationRequested) throw new OperationCanceledException();
            Retire();
            _current = new();
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = RunAsync(launch, opened, attach, confirm, token, _current.Token);
            _drain = _drain.IsCompletedSuccessfully ? window : Task.WhenAll(_drain, window);
            return opened.Task;
        }
    }

    private async Task RunAsync(string launch, TaskCompletionSource opened, Func<Action, CancellationToken, Task> attach,
        Func<CancellationToken, Task> confirm, CancellationToken request, CancellationToken lifetime)
    {
        Process? guard = null;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Task watch = Task.CompletedTask;
        Task? pending = null;
        try
        {
            Task exit;
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(request, lifetime))
            {
                stop.CancelAfter(TimeSpan.FromMinutes(2));
                stop.Token.ThrowIfCancellationRequested();
                var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                watch = attach(() => attached.TrySetResult(), owner.Token);
                await Task.WhenAny(watch, attached.Task).WaitAsync(stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (watch.IsCompleted) throw new InvalidOperationException();
                guard = Process.Start(_guard()) ?? throw new InvalidOperationException();
                exit = guard.WaitForExitAsync();
                _ = DesktopBrowserGuard.ObserveAsync(guard.StandardError.BaseStream.CopyToAsync(Stream.Null));
                var control = guard.StandardInput.BaseStream;
                // Frame the entire launch in one write. Mixing buffered
                // WriteByte and asynchronous pipe writes can reorder them.
                var data = new byte[launch.Length + 1];
                data[0] = checked((byte)Encoding.ASCII.GetBytes(launch, data.AsSpan(1)));
                try
                {
                    await control.WriteAsync(data, stop.Token).ConfigureAwait(false);
                    await control.FlushAsync(stop.Token).ConfigureAwait(false);
                }
                finally { Array.Clear(data); }
                pending = confirm(stop.Token);
                if (await Task.WhenAny(exit, watch, pending).WaitAsync(stop.Token).ConfigureAwait(false) != pending)
                    await stop.CancelAsync().ConfigureAwait(false);
                await pending.WaitAsync(stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (exit.IsCompleted || watch.IsCompleted) throw new InvalidOperationException();
                // Only an authenticated handoff permits removal of the bootstrap.
                // Require the guard to acknowledge removal before dismissing UI.
                await control.WriteAsync(new byte[] { 1 }, stop.Token).ConfigureAwait(false);
                await control.FlushAsync(stop.Token).ConfigureAwait(false);
                var reply = new byte[1];
                pending = guard.StandardOutput.BaseStream.ReadExactlyAsync(reply, stop.Token).AsTask();
                // A pipe read can remain pending until the guard exits. Drop
                // stdin on owner loss even if the guard has yet to reply.
                if (await Task.WhenAny(pending, exit, watch).WaitAsync(stop.Token).ConfigureAwait(false) != pending)
                    throw new InvalidOperationException();
                await pending.ConfigureAwait(false);
                pending = null;
                stop.Token.ThrowIfCancellationRequested();
                if (reply[0] != 1 || exit.IsCompleted || watch.IsCompleted) throw new InvalidOperationException();
                opened.TrySetResult();
            }
            // The dialog can now close. Quitting the App, replacing the window
            // or losing the Supervisor ends both independent connections.
            await Task.WhenAny(exit, watch).WaitAsync(lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { opened.TrySetCanceled(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            opened.TrySetException(new InvalidOperationException("The Desktop window could not open."));
        }
        catch (Exception error)
        {
            opened.TrySetException(error);
            throw;
        }
        finally
        {
            if (pending is not null) _ = DesktopBrowserGuard.ObserveAsync(pending);
            if (guard is not null)
            {
                try { guard.StandardInput.Close(); }
                catch (IOException) { }
            }
            await owner.CancelAsync().ConfigureAwait(false);
            try { await watch.ConfigureAwait(false); }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
            if (guard is not null)
            {
                using (guard)
                {
                    try { await guard.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        if (!guard.HasExited) guard.Kill(entireProcessTree: true);
                        AppSessionLog.WriteInfo("Desktop browser cleanup timed out.");
                    }
                }
            }
        }
    }

    private void Retire()
    {
        _pending = null;
        _current?.Cancel();
        _current?.Dispose();
        _current = null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true;
            _show = null;
            Retire();
            return new(_drain);
        }
    }
}
