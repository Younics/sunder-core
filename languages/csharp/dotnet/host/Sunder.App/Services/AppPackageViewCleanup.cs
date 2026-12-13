using Avalonia.Controls;
using Sunder.App.Bridge;
using Sunder.App.Views.Controls;

namespace Sunder.App.Services;

// One dispatcher-owned drain per package activation. Eviction, quarantine and
// settings navigation can start releases before the package is unregistered.
internal sealed class AppPackageViewCleanup
{
    private Task _pending = Task.CompletedTask;
    private int _changes;
    private TaskCompletionSource? _idle;
    private bool _proven = true;

    // Constructors, visual detachment and disposal can synchronously re-enter
    // retirement before the control or its release task has been recorded.
    internal Change BeginChange()
    {
        _changes++;
        return new(this);
    }

    internal readonly struct Change(AppPackageViewCleanup owner) : IDisposable
    {
        public void Dispose()
        {
            if (--owner._changes != 0) return;
            owner._idle?.TrySetResult();
            owner._idle = null;
        }
    }

    internal Task ReleaseAsync(Control control)
    {
        if (!Detach(control)) _proven = false;
        if (AppViewCallbacksV1.Get(control) is not IAsyncDisposable owner)
        {
            ReleaseLegacy(control);
            return Task.CompletedTask;
        }

        var release = ReleaseOwnedAsync(owner);
        if (!release.IsCompletedSuccessfully)
            _pending = _pending.IsCompletedSuccessfully ? release : Task.WhenAll(_pending, release);
        return release;
    }

    internal async Task<bool> DrainAsync()
    {
        // Other controls can leave the cache while the dispatcher awaits a release.
        while (_changes > 0 || !_pending.IsCompletedSuccessfully)
        {
            if (_changes > 0)
                await (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            else
                await _pending;
        }
        _pending = Task.CompletedTask;
        return _proven;
    }

    private async Task ReleaseOwnedAsync(IAsyncDisposable owner)
    {
        try { await owner.DisposeAsync(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            _proven = false;
            AppSessionLog.WriteError("Failed to release package view resources.", error);
        }
    }

    private static bool Detach(Control control)
    {
        var cleanupProven = HostedPackageViewBoundary.IsVisualCleanupProven(control);
        try
        {
            switch (control.Parent)
            {
                case ContentControl contentParent when ReferenceEquals(contentParent.Content, control):
                    contentParent.Content = null;
                    break;
                case Decorator decorator when ReferenceEquals(decorator.Child, control):
                    decorator.Child = null;
                    break;
                case Panel panel:
                    cleanupProven &= panel.Children.Remove(control);
                    break;
                case not null:
                    cleanupProven = false;
                    break;
            }
            if (control.Parent is not null)
                throw new InvalidOperationException("The package view still had a parent after visual detachment.");
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            AppSessionLog.WriteError("Failed to detach a cached package view from its parent.", error);
            return false;
        }
        return cleanupProven;
    }

    // Existing V1 packages have no explicit lifetime. Preserve the original
    // context-before-control order, including controls that are their own context.
    private void ReleaseLegacy(Control control)
    {
        try
        {
            if (control.DataContext is IDisposable context && !ReferenceEquals(context, control))
                context.Dispose();
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            _proven = false;
            AppSessionLog.WriteError("Failed to dispose package view data context.", error);
        }

        try { (control as IDisposable)?.Dispose(); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            _proven = false;
            AppSessionLog.WriteError("Failed to dispose package view control.", error);
        }
    }
}
