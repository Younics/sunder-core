using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Sunder.App.ViewModels;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

internal sealed class DesktopCompanionSurface : ICompanionSurface
{
    private readonly AppBrowserManager _manager = new(AvaloniaUiDispatcher.Instance);
    private readonly AppWebContentServer _shell;
    private readonly IAppWebView _browser;
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    internal DesktopCompanionSurface()
    {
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

    public async Task ShowAsync(RuntimeBrowserView view, IReadOnlyDictionary<string, byte[]> files, CancellationToken token)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromMinutes(1));
        token = startup.Token;
        _browser.Navigate(_shell.SnapshotEntry);
        await _loaded.Task.WaitAsync(token);
        while (await _browser.EvaluateJsonAsync("!!globalThis.companion").WaitAsync(token) != "true")
            await Task.Delay(25, token);

        // Keep package bytes out of loopback requests. Only the trusted top
        // document receives data, in bounded script calls with quoted values.
        const int block = 192 * 1024;
        foreach (var (name, data) in files)
        {
            var key = JsonSerializer.Serialize(name);
            for (var i = 0; i < Math.Max(data.Length, 1); i += block)
            {
                token.ThrowIfCancellationRequested();
                var encoded = Convert.ToBase64String(data, i, Math.Min(block, data.Length - i));
                await RequireAsync($"companion.append({key},{data.Length},'{encoded}')", token);
            }
        }
        var theme = Application.Current?.ActualThemeVariant == ThemeVariant.Light ? "light" : "dark";
        await RequireAsync($"companion.open({JsonSerializer.Serialize(view.ViewId)},'{theme}')", token);
        while (true)
        {
            switch (await _browser.EvaluateJsonAsync("companion.status").WaitAsync(token))
            {
                case "2": return;
                case "1": await Task.Delay(50, token); break;
                default: throw Unavailable();
            }
        }
    }

    public Task RevealAsync(CancellationToken token) => RequireAsync("companion.reveal()", token);

    public async Task<string> NextAsync(CancellationToken token)
    {
        await _loaded.Task.WaitAsync(token);
        var address = JsonSerializer.Serialize(_shell.SnapshotEntry.AbsoluteUri);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = await _browser.EvaluateJsonAsync(
                $"location.href === {address} ? (globalThis.companion?.next() ?? null) : ''").WaitAsync(token);
            if (result is not null and not "null") return JsonSerializer.Deserialize<string>(result) ?? throw Unavailable();
            await Task.Delay(50, token);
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
        var address = JsonSerializer.Serialize(_shell.SnapshotEntry.AbsoluteUri);
        if (await _browser.EvaluateJsonAsync($"location.href === {address} && {expression}").WaitAsync(token) != "true")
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
