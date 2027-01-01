using Velopack;

namespace Sunder.App.Services;

public sealed class SunderUpdateService
{
    private readonly SunderAppSettings _appSettings;
    private readonly AppUpdateSettingsService _settingsService;
    private readonly object _syncRoot = new();
    private readonly SemaphoreSlim _operation = new(1, 1);
    private UpdateManager? _updateManager;
    private PeriodicTimer? _timer;

    public SunderUpdateService(
        SunderAppSettings? appSettings = null,
        AppUpdateSettingsService? settingsService = null)
    {
        _appSettings = appSettings ?? SunderAppSettings.Load();
        _settingsService = settingsService ?? new AppUpdateSettingsService();
    }

    internal SunderUpdateService(SunderAppSettings appSettings, AppUpdateSettingsService settingsService, UpdateManager manager)
        : this(appSettings, settingsService) => _updateManager = manager;

    internal event Action? AvailableUpdateChanged;
    internal SunderUpdateInfo? AvailableUpdate { get; private set; }

    public AppUpdateSettings LoadSettings() => _settingsService.Load();

    internal bool TryRecordPrompt(string version) => _settingsService.TryRecordPrompt(version);

    public async Task SaveSettingsAsync(AppUpdateSettings settings, CancellationToken cancellationToken = default)
    {
        await _settingsService.SaveAsync(settings, cancellationToken);
        lock (_syncRoot)
        {
            if (_timer is null) return;
            var period = TimeSpan.FromMinutes(LoadSettings().CheckIntervalMinutes);
            if (_timer.Period != period) _timer.Period = period;
        }
    }

    internal async Task RunAutomaticChecksAsync(CancellationToken cancellationToken, TimeProvider? clock = null,
        bool deferFirstCheck = false)
    {
        if (!GetRuntimeStatus().CanCheckForUpdates) return;
        PeriodicTimer timer;
        lock (_syncRoot)
        {
            if (_timer is not null) return;
            timer = new PeriodicTimer(TimeSpan.FromMinutes(LoadSettings().CheckIntervalMinutes), clock ?? TimeProvider.System);
            _timer = timer;
        }
        try
        {
            // Opening local management from Desktop should not require a
            // network request. Keep the configured periodic schedule.
            if (deferFirstCheck && !await timer.WaitForNextTickAsync(cancellationToken)) return;
            do
            {
                await CheckForUpdatesAsync(automatic: true, cancellationToken);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        finally
        {
            lock (_syncRoot)
            {
                _timer = null;
                timer.Dispose();
            }
        }
    }

    public SunderUpdateRuntimeStatus GetRuntimeStatus()
    {
        var manager = GetUpdateManager();
        var source = string.IsNullOrWhiteSpace(_appSettings.UpdateGitHubRepositoryUrl)
            ? "Not configured"
            : _appSettings.UpdateGitHubRepositoryUrl.Trim();
        var currentVersion = manager?.CurrentVersion?.ToFullString() ?? SunderAppVersion.CurrentText;

        if (manager is null)
        {
            return new SunderUpdateRuntimeStatus(
                IsConfigured: false,
                IsInstalled: false,
                CanCheckForUpdates: false,
                CurrentVersion: currentVersion,
                Source: source,
                Message: "GitHub Releases update source is not configured.");
        }

        if (!manager.IsInstalled)
        {
            return new SunderUpdateRuntimeStatus(
                IsConfigured: true,
                IsInstalled: false,
                CanCheckForUpdates: false,
                CurrentVersion: currentVersion,
                Source: source,
                Message: "App updates are available from packaged Sunder releases.");
        }

        return new SunderUpdateRuntimeStatus(
            IsConfigured: true,
            IsInstalled: true,
            CanCheckForUpdates: true,
            CurrentVersion: currentVersion,
            Source: source,
            Message: "Ready to check GitHub Releases for Sunder updates.");
    }

    public Task<SunderUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
        => CheckForUpdatesAsync(automatic: false, cancellationToken);

    private async Task<SunderUpdateCheckResult> CheckForUpdatesAsync(bool automatic, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = GetRuntimeStatus();
        if (!status.CanCheckForUpdates || GetUpdateManager() is not { } manager)
        {
            return new SunderUpdateCheckResult(status, Update: null, status.Message);
        }

        await _operation.WaitAsync(cancellationToken);
        try
        {
            var update = await manager.CheckForUpdatesAsync().WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var pending = manager.UpdatePendingRestart;
            if (pending is not null && (update is null || pending.Version > update.TargetFullRelease.Version
                || pending.Version.ToFullString() == update.TargetFullRelease.Version.ToFullString()))
            {
                SetAvailableUpdate(null);
                return new(status, null, $"Sunder {pending.Version.ToFullString()} is downloaded and will be applied on the next start.");
            }
            if (update is null)
            {
                SetAvailableUpdate(null);
                return new SunderUpdateCheckResult(status, Update: null, "Sunder is up to date.");
            }

            var availableUpdate = new SunderUpdateInfo(update);
            if (LoadSettings().DownloadUpdatesAutomatically)
            {
                SetAvailableUpdate(null);
                if (automatic)
                {
                    var download = await DownloadUpdateAsync(availableUpdate, cancellationToken: cancellationToken);
                    return new(status, null, download.Message);
                }
            }
            else
            {
                SetAvailableUpdate(availableUpdate);
            }

            return new SunderUpdateCheckResult(
                status,
                availableUpdate,
                $"Sunder {availableUpdate.Version} is available.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError("Failed to check for Sunder app updates.", ex);
            return new SunderUpdateCheckResult(status, Update: null, $"Update check failed: {ex.Message}");
        }
        finally
        {
            _operation.Release();
        }
    }

    private void SetAvailableUpdate(SunderUpdateInfo? update)
    {
        var previousVersion = AvailableUpdate?.Version;
        AvailableUpdate = update;
        if (previousVersion != update?.Version) AvailableUpdateChanged?.Invoke();
    }

    public async Task<SunderUpdateDownloadResult> DownloadUpdateAsync(
        SunderUpdateInfo update,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var manager = GetUpdateManager() ?? throw new InvalidOperationException("Sunder updates are not configured.");
        await manager.DownloadUpdatesAsync(update.UpdateInfo, progress, cancellationToken);
        return new SunderUpdateDownloadResult(
            update,
            "Update downloaded. It will be applied the next time Sunder starts.");
    }

    public async Task DownloadUpdateAndRestartAsync(
        SunderUpdateInfo update,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var manager = GetUpdateManager() ?? throw new InvalidOperationException("Sunder updates are not configured.");
        await _operation.WaitAsync(cancellationToken);
        try
        {
            if (AvailableUpdate is not { } current || current.Version != update.Version)
                throw new InvalidOperationException("The available Sunder update has changed.");
            await manager.DownloadUpdatesAsync(current.UpdateInfo, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            manager.ApplyUpdatesAndRestart(current.UpdateInfo.TargetFullRelease, []);
        }
        finally
        {
            _operation.Release();
        }
    }

    private UpdateManager? GetUpdateManager()
    {
        if (string.IsNullOrWhiteSpace(_appSettings.UpdateGitHubRepositoryUrl))
        {
            return null;
        }

        lock (_syncRoot)
        {
            if (_updateManager is not null)
            {
                return _updateManager;
            }

            _updateManager = new UpdateManager(new PaginatedGithubSource(
                _appSettings.UpdateGitHubRepositoryUrl.Trim(),
                accessToken: null,
                prerelease: _appSettings.IncludePrereleaseUpdates == true));
            return _updateManager;
        }
    }
}

public sealed record SunderUpdateRuntimeStatus(
    bool IsConfigured,
    bool IsInstalled,
    bool CanCheckForUpdates,
    string CurrentVersion,
    string Source,
    string Message);

public sealed record SunderUpdateCheckResult(
    SunderUpdateRuntimeStatus RuntimeStatus,
    SunderUpdateInfo? Update,
    string Message)
{
    public bool HasUpdate => Update is not null;
}

public sealed record SunderUpdateDownloadResult(SunderUpdateInfo Update, string Message);

public sealed class SunderUpdateInfo
{
    internal SunderUpdateInfo(UpdateInfo updateInfo)
    {
        UpdateInfo = updateInfo;
    }

    internal UpdateInfo UpdateInfo { get; }

    public string Version => UpdateInfo.TargetFullRelease.Version.ToFullString();

    public long SizeBytes => UpdateInfo.TargetFullRelease.Size;
}
