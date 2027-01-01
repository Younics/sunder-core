using System.Diagnostics;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Features.Shell.State;
using Sunder.App.Models;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.App.Views;

namespace Sunder.App;

public partial class App
{
    private DesktopEntry? _desktopEntry;

    private async Task<bool> TryStartDesktopAsync(Task<RuntimeConnectionState.LocalHostOperation?> opening,
        IClassicDesktopStyleApplicationLifetime desktop, LoadingWindow loading, LoadingWindowViewModel progress,
        CancellationToken token)
    {
        var entry = new DesktopEntry(OpenNativeAsync);
        _desktopEntry = entry;
        DesktopWindows.BindPanels(ShowDesktopWindow);
        RuntimeConnectionState.LocalHostOperation? owner = null;
        try
        {
            progress.StatusMessage = "Opening this device…";
            owner = await opening;
        }
        finally
        {
            entry.Ready(owner);
            if (owner is null) _desktopEntry = null;
        }
        token.ThrowIfCancellationRequested();
        if (owner is null) return false;

        var closed = DesktopWindows.Completion;
        loading.Hide();
        AppSessionLog.WriteInfo($"Installed Desktop handoff confirmed after {Stopwatch.GetElapsedTime(Program.StartupTimestamp).TotalMilliseconds:0} ms.");
        Program.SingleInstanceCoordinator!.SetLaunchRequestHandler((request, _) =>
        {
            Dispatcher.UIThread.Post(() => _tasks.Run(ct => entry.ForwardAsync(request, ct), "handling a Desktop launch"));
            return Task.CompletedTask;
        });
        try { await closed.WaitAsync(token); }
        finally
        {
            // Opening the native shell transfers shutdown and single-instance
            // ownership to that shell. Do not exit on its original browser's close.
            if (!token.IsCancellationRequested && !entry.OpeningNative && _desktopShutdownTask is null)
                RequestDesktopShutdown(desktop);
        }
        return true;

        async Task<DesktopEntry.ForwardLaunch?> OpenNativeAsync()
        {
            token.ThrowIfCancellationRequested();
            loading.Show();
            loading.Activate();
            try
            {
                ShellStateSnapshotFactory.BeginDesktopManagement(_serviceProvider!.GetRequiredService<ShellState>());
                if (await CompleteStartupSafelyAsync(desktop, loading, progress, token)) return null;
                return _session is { } session ? session.WindowLauncher.HandleLaunchRequestAsync : null;
            }
            finally
            {
                if (_session is null && _desktopShutdownTask is null) RequestDesktopShutdown(desktop, 1);
            }
        }
    }
}
