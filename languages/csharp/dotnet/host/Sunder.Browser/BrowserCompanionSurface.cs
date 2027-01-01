using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;
using Avalonia;
using Avalonia.Controls;
using Sunder.App.ViewModels;
using Sunder.Runtime.Contracts;

namespace Sunder.Browser;

internal sealed partial class BrowserCompanionSurface(bool installedDesktop = false) : ICompanionSurface, ICompanionDrawerSurface,
    ICompanionWorkspaceSurface, ICompanionViewportSurface
{
    // The verified asset cache already scopes byte arrays to an enrollment.
    // Reuse a Blob only for the very same array and asset path, without
    // extending the lifetime of those bytes or trusting an earlier hash.
    private sealed record Attachment(string Name, JSObject Blob);
    private static readonly ConditionalWeakTable<byte[], Attachment> Blobs = new();

    internal static void RememberBlob(byte[] bytes, string name, JSObject blob)
    {
        // Different paths can name the same bytes. Only retain one.
        if (!Blobs.TryAdd(bytes, new(name, blob))) blob.Dispose();
    }

    internal static void ReleaseAsset(byte[] bytes)
    {
        // Queued rows and delivered frames have their own Blob references.
        // Eviction can release the managed handle immediately.
        if (Blobs.Remove(bytes, out var saved)) saved.Blob.Dispose();
    }

    private readonly JSObject _surface = Create();
    private Rect? _bounds;
    private Size _initialSize;
    private bool _disposed;
    private bool _light;
    private bool _parked;

    public Control Content { get; } = new Border();

    public void SetInitialSize(Size size) => _initialSize = size;

    public void SetLightTheme(bool light)
    {
        _light = light;
        if (!_disposed) ChangeTheme(_surface, light);
    }

    public void SetDrawer(bool compact, double progress, bool blocked, Action dismiss, Action<double, bool> drag)
    {
        if (!_disposed) SetDrawer(_surface, compact, progress, blocked);
    }

    public void Cover(Rect? overlay, bool dim, bool dragging, bool hidden)
    {
        if (_disposed) return;
        if (_parked != hidden)
        {
            _parked = hidden;
            if (hidden && _bounds is { } previous) _initialSize = previous.Size;
            _bounds = null;
            if (hidden) Arrange(null, EventArgs.Empty);
            else Content.InvalidateArrange();
        }
        var box = overlay.GetValueOrDefault();
        SetCover(_surface, box.X, box.Y, box.Width, box.Height, dim, dragging || overlay.HasValue, hidden);
    }

    public async Task ShowAsync(RuntimeBrowserView view, string entry, IReadOnlyDictionary<string, byte[]> files, CancellationToken token)
    {
        Content.LayoutUpdated += Arrange;
        Arrange(null, EventArgs.Empty);
        foreach (var (name, bytes) in files)
        {
            token.ThrowIfCancellationRequested();
            if (Blobs.TryGetValue(bytes, out var saved) && name == saved.Name)
            {
                AddBlob(_surface, name, saved.Blob);
            }
            else if (Add(_surface, name, bytes) is { } blob)
            {
                RememberBlob(bytes, name, blob);
            }
        }
        await Show(_surface, view.ViewId, entry, _light ? "light" : "dark",
            installedDesktop && view.ShowInHotbar, installedDesktop).WaitAsync(token);
    }

    private void Arrange(object? sender, EventArgs args)
    {
        if (_disposed) return;
        Rect bounds;
        if (_parked)
        {
            var size = _initialSize is { Width: > 0, Height: > 0 } ? _initialSize : Content.Bounds.Size;
            bounds = new Rect(size);
        }
        else if (TopLevel.GetTopLevel(Content) is { } root && Content.TranslatePoint(default, root) is { } offset)
            bounds = new Rect(offset, Content.Bounds.Size);
        else return;
        if (_bounds == bounds) return;
        _bounds = bounds;
        Place(_surface, bounds.X, bounds.Y, bounds.Width, bounds.Height, _parked);
    }

    public Task RevealAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Reveal(_surface);
        return Task.CompletedTask;
    }

    public Task<string> NextAsync(CancellationToken token) => Wait(_surface).WaitAsync(token);

    public Task ViewCommandAsync(int id, string action, string body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || !ViewCommand(_surface, id, action, body)) throw new InvalidOperationException();
        return Task.CompletedTask;
    }

    public Task ReplyAsync(int call, string kind, string body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Reply(_surface, call, kind, body);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            Content.LayoutUpdated -= Arrange;
            try { await Close(_surface); }
            finally { _surface.Dispose(); }
        }
    }

    public IDisposable? HoldLastFrame()
    {
        if (_disposed) return null;
        try { return Hold(_surface) is { } image ? new LastFrame(image) : null; }
        catch (JSException) { return null; }
    }

    public ICompanionDraft? HoldDraft()
    {
        if (_disposed) return null;
        try { return CaptureDraft(_surface) is { } draft ? new Draft(draft) : null; }
        catch (JSException) { return null; }
    }

    private sealed class Draft(JSObject saved) : ICompanionDraft
    {
        public void Restore(ICompanionSurface replacement)
        {
            if (replacement is not BrowserCompanionSurface { _disposed: false } target) return;
            try { RestoreDraft(target._surface, saved); }
            catch (JSException) { /* A missing or retired editor cannot block recovery. */ }
        }

        public void Dispose()
        {
            try { DropDraft(saved); }
            catch (JSException) { /* The browser may already have expired this draft. */ }
            finally { saved.Dispose(); }
        }
    }

    public Task WaitForInputAsync(CancellationToken token)
        => WaitForInput(_surface).WaitAsync(TimeSpan.FromSeconds(10), token);

    private sealed class LastFrame(JSObject image) : IDisposable
    {
        public void Dispose()
        {
            try { Release(image); }
            catch (JSException) { /* The browser may already have discarded the image. */ }
            finally { image.Dispose(); }
        }
    }

    [JSImport("hold", "surface")]
    private static partial JSObject? Hold(JSObject surface);
    [JSImport("holdDraft", "surface")]
    private static partial JSObject? CaptureDraft(JSObject surface);
    [JSImport("restoreDraft", "surface")]
    private static partial void RestoreDraft(JSObject surface, JSObject draft);
    [JSImport("dropDraft", "surface")]
    private static partial void DropDraft(JSObject draft);
    [JSImport("release", "surface")]
    private static partial void Release(JSObject image);
    [JSImport("waitForInput", "surface")]
    private static partial Task WaitForInput(JSObject surface);
    [JSImport("create", "surface")]
    private static partial JSObject Create();
    [JSImport("add", "surface")]
    private static partial JSObject? Add(JSObject surface, string name, byte[] bytes);
    [JSImport("add", "surface")]
    private static partial void AddBlob(JSObject surface, string name, JSObject blob);
    [JSImport("place", "surface")]
    private static partial void Place(JSObject surface, double x, double y, double width, double height, bool parked);
    [JSImport("drawer", "surface")]
    private static partial void SetDrawer(JSObject surface, bool compact, double progress, bool blocked);
    [JSImport("cover", "surface")]
    private static partial void SetCover(JSObject surface, double x, double y, double width, double height, bool dim, bool blocked, bool hidden);
    [JSImport("show", "surface")]
    private static partial Task Show(JSObject surface, string view, string entry, string theme, bool drafts, bool localDesktop);
    [JSImport("changeTheme", "surface")]
    private static partial void ChangeTheme(JSObject surface, bool light);
    [JSImport("reveal", "surface")]
    private static partial void Reveal(JSObject surface);
    [JSImport("wait", "surface")]
    private static partial Task<string> Wait(JSObject surface);
    [JSImport("reply", "surface")]
    private static partial void Reply(JSObject surface, int call, string kind, string body);
    [JSImport("viewCommand", "surface")]
    private static partial bool ViewCommand(JSObject surface, int id, string action, string body);
    [JSImport("close", "surface")]
    private static partial Task Close(JSObject surface);
}
