using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Sunder.App.ViewModels;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

internal sealed class DesktopCompanionSurface : ICompanionSurface, ICompanionDrawerSurface, ICompanionWorkspaceSurface
{
    private readonly AppBrowserManager _manager;
    private readonly int _parkedDelay;
    private readonly AppWebContentServer _shell;
    private readonly IAppWebView _browser;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _readSignal = new(0, 1);
    private bool _disposed;
    private bool _blocked;
    private bool _compact;
    private bool _started;
    private bool _prepared;
    private bool _covered;
    private bool _light;
    private bool? _sentLight;
    private bool _updatingTheme;
    private Action? _dismiss;
    private Action<double, bool>? _drag;

    internal DesktopCompanionSurface() : this(new(AvaloniaUiDispatcher.Instance), 250) { }

    internal DesktopCompanionSurface(AppBrowserManager manager, int parkedDelay)
    {
        _manager = manager;
        _parkedDelay = parkedDelay;
        _shell = AppWebContentServer.StartCompanion();
        try
        {
            _browser = _manager.Create(AppLocalState.GetPath("companion-views"));
            _browser.PreventReuse();
            _browser.ConfigureNativeTab(() => { });
            _browser.RestrictToSnapshot(_shell.Origin.Port);
            _browser.NewWindowRequested += (_, e) => e.Handled = true;
            _browser.NavigationStarting += (_, e) =>
                e.Cancel = _disposed || e.Uri is null || !_shell.ContainsSnapshotFile(e.Uri, document: true);
            _browser.ResourceRequested += (_, e) =>
                e.Cancel = _disposed || e.Method != "GET" || !_shell.ContainsSnapshotFile(e.Uri, document: false);
            _browser.NavigationCompleted += (_, e) =>
            {
                if (!e.Succeeded) _loaded.TrySetException(Unavailable());
                else if (e.Uri == _shell.SnapshotEntry) _loaded.TrySetResult();
            };
            _browser.Failed += (_, _) => _loaded.TrySetException(Unavailable());
        }
        catch
        {
            AppCleanupQuarantine.Retain(DisposeAsync().AsTask(), "closing the remote package view");
            throw;
        }
    }

    public Control Content => _browser.Control;

    public void SetLightTheme(bool light)
    {
        _light = light;
        if (_sentLight.HasValue && !_updatingTheme) _ = UpdateThemeAsync();
    }

    private async Task UpdateThemeAsync()
    {
        _updatingTheme = true;
        try
        {
            // The native bridge is asynchronous. Coalesce clicks while a
            // script is outstanding so an older theme cannot arrive last.
            while (!_disposed && _sentLight != _light)
            {
                var light = _light;
                await RequireAsync($"companion.changeTheme({(light ? "true" : "false")})", CancellationToken.None);
                _sentLight = light;
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // The view may already be retiring. Never reload a live editor.
        }
        finally { _updatingTheme = false; }
    }

    // Native controls can sit above the window's compositor. Hide them
    // during overlays and pointer capture without unloading their documents.
    public void Cover(Rect? overlay, bool dim, bool dragging, bool hidden)
    {
        if (_disposed) return;
        var covered = hidden || overlay.HasValue || dim || dragging;
        if (_covered == covered && !_compact && !_blocked) return;
        _covered = covered;
        _compact = _blocked = false;
        _dismiss = null;
        _drag = null;
        Content.IsVisible = !_covered;
        if (_started)
        {
            if (!covered) WakeReader();
            _ = BlockInputAsync();
        }
    }

    public void SetDrawer(bool compact, double progress, bool blocked, Action dismiss, Action<double, bool> drag)
    {
        _dismiss = dismiss;
        _drag = drag;
        if (_blocked == blocked && _compact == compact || _disposed) return;
        _compact = compact;
        _blocked = blocked;
        if (_started) _ = BlockInputAsync();
    }

    private async Task BlockInputAsync()
    {
        try
        {
            await RequireAsync($"companion.drawer({(_compact ? "true" : "false")},{(_blocked ? "true" : "false")},{(_covered ? "true" : "false")})",
                CancellationToken.None);
            if (!_disposed) Content.IsVisible = !_covered;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed) Content.IsVisible = !_blocked && !_covered;
        }
    }

    public async Task ShowAsync(RuntimeBrowserView view, string entry, IReadOnlyDictionary<string, byte[]> files, CancellationToken token)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromMinutes(1));
        token = startup.Token;
        _browser.Navigate(_shell.SnapshotEntry);
        await _loaded.Task.WaitAsync(token);
        while (await _browser.EvaluateJsonAsync("!!globalThis.companion").WaitAsync(token) != "true")
            await Task.Delay(25, token);
        _started = true;
        if (_compact || _blocked || _covered) await BlockInputAsync();

        // Keep package bytes out of loopback requests. Only the trusted top
        // document receives data, in bounded script calls with quoted values.
        foreach (var script in FileScripts(files, _shell.SnapshotEntry))
        {
            token.ThrowIfCancellationRequested();
            if (await _browser.EvaluateJsonAsync(script).WaitAsync(token) != "true")
                throw Unavailable();
        }
        var light = _light;
        await RequireAsync($"companion.open({JsonSerializer.Serialize(view.ViewId)},{JsonSerializer.Serialize(entry)},'{(light ? "light" : "dark")}')", token);
        _opened.TrySetResult();
        _sentLight = light;
        if (_light != light) _ = UpdateThemeAsync();
        while (true)
        {
            switch (await _browser.EvaluateJsonAsync("companion.status").WaitAsync(token))
            {
                case "2": _prepared = true; return;
                case "1": await Task.Delay(50, token); break;
                default: throw Unavailable();
            }
        }
    }

    private static string DocumentGuard(Uri address) => $"location.href === {JsonSerializer.Serialize(address.AbsoluteUri)} && ";

    internal static IEnumerable<string> FileScripts(IReadOnlyDictionary<string, byte[]> files, Uri address)
    {
        // Small assemblies can share a native round trip. Keep the same upper
        // bound as one full fragment plus its quoted path, and stop the batch
        // on the first rejected append.
        const int block = 192 * 1024;
        const int maxLength = 256 * 1024 + 256;
        const string separator = "&&";
        const string suffix = "')";
        var guard = DocumentGuard(address);
        var batch = new List<(string Header, ReadOnlyMemory<byte> Bytes)>(32);
        var length = 0;
        foreach (var (name, data) in files)
        {
            var header = $"companion.append({JsonSerializer.Serialize(name)},{data.Length},'";
            for (var i = 0; i < Math.Max(data.Length, 1); i += block)
            {
                var bytes = data.AsMemory(i, Math.Min(block, data.Length - i));
                var appendLength = header.Length + (bytes.Length + 2) / 3 * 4 + suffix.Length;
                if (batch.Count != 0 && (batch.Count == 32 || length + separator.Length + appendLength > maxLength))
                {
                    yield return Script();
                    batch.Clear();
                    length = 0;
                }
                length += (batch.Count == 0 ? 0 : separator.Length) + appendLength;
                batch.Add((header, bytes));
            }
        }
        if (batch.Count != 0) yield return Script();

        // Encode directly into the guarded script. Materializing each base64
        // fragment and then prefixing the script would copy every large asset twice.
        string Script() => string.Create(guard.Length + length, (guard, batch), static (output, state) =>
        {
            state.guard.CopyTo(output);
            output = output[state.guard.Length..];
            foreach (var (header, bytes) in state.batch)
            {
                header.CopyTo(output);
                output = output[header.Length..];
                if (!Convert.TryToBase64Chars(bytes.Span, output, out var written)) throw Unavailable();
                output = output[written..];
                suffix.CopyTo(output);
                output = output[suffix.Length..];
                if (output.IsEmpty) break;
                separator.CopyTo(output);
                output = output[separator.Length..];
            }
            if (!output.IsEmpty) throw Unavailable();
        });
    }

    public Task RevealAsync(CancellationToken token) => RequireAsync("companion.reveal()", token);

    public async Task ViewCommandAsync(int id, string action, string body, CancellationToken token)
    {
        await RequireAsync($"companion.viewCommand({id},{JsonSerializer.Serialize(action)},{JsonSerializer.Serialize(body)})", token);
        if (action is "prepare" or "present") WakeReader();
    }

    private void WakeReader()
    {
        // All signals come from the dispatcher. Keep one wakeup even if the
        // command arrives while a previous empty native read is in flight.
        if (_readSignal.CurrentCount == 0) _readSignal.Release();
    }

    public async Task<string> NextAsync(CancellationToken token)
    {
        // No package can make a request during the script/file transfer.
        await _opened.Task.WaitAsync(token);
        var address = JsonSerializer.Serialize(_shell.SnapshotEntry.AbsoluteUri);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = await _browser.EvaluateJsonAsync(
                $"location.href === {address} ? (globalThis.companion?.next() ?? null) : ''").WaitAsync(token);
            if (result == "\"dismiss\"")
            {
                if (_blocked && !_disposed) _dismiss?.Invoke();
                continue;
            }
            var linking = result == "\"link\"";
            if (!linking && result is not null and not "null")
            {
                var value = JsonSerializer.Deserialize<string>(result) ?? throw Unavailable();
                if (!value.StartsWith("drag:", StringComparison.Ordinal)
                    && !value.StartsWith("release:", StringComparison.Ordinal)) return value;
                if (_compact && !_disposed && int.TryParse(value.AsSpan(value.IndexOf(':') + 1), out var dx))
                    _drag?.Invoke(dx, value[0] == 'r');
                continue;
            }
            // A link can need several service replies before the parked
            // destination acknowledges it. Use startup timing for that phase.
            await _readSignal.WaitAsync(!_prepared || linking ? 10 : _covered ? _parkedDelay : 50, token);
        }
    }

    public async Task ReplyAsync(int call, string kind, string body, CancellationToken token)
    {
        // JSON encoded service payloads can span several native script calls.
        const int block = 24 * 1024;
        for (var start = 0; start < Math.Max(body.Length, 1);)
        {
            var end = Math.Min(body.Length, start + block);
            if (end < body.Length && char.IsHighSurrogate(body[end - 1])) end--;
            var text = JsonSerializer.Serialize(body[start..end]);
            var last = end == body.Length ? "true" : "false";
            await RequireAsync($"companion.reply({call},{JsonSerializer.Serialize(kind)},{text},{last})", token);
            if (end == body.Length) break;
            start = end;
        }
    }

    private async Task RequireAsync(string expression, CancellationToken token)
    {
        if (await _browser.EvaluateJsonAsync(DocumentGuard(_shell.SnapshotEntry) + expression).WaitAsync(token) != "true")
            throw Unavailable();
    }

    private static InvalidOperationException Unavailable() => new("The package view could not start.");

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_loaded.Task.IsCompletedSuccessfully) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
            var address = JsonSerializer.Serialize(_shell.SnapshotEntry.AbsoluteUri);
            while (await _browser.EvaluateJsonAsync($"location.href === {address} && globalThis.companion?.shutdown()")
                .WaitAsync(deadline.Token) == "false")
                await Task.Delay(25, deadline.Token);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        finally
        {
            try { await _manager.DisposeAsync(); }
            finally { await _shell.DisposeAsync(); }
        }
    }
}
