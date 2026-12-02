using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.App.Services;

public sealed record AppUpdateSettings
{
    public const int DefaultCheckIntervalMinutes = 60;
    public const int MaxCheckIntervalMinutes = 30 * 24 * 60;

    public bool DownloadUpdatesAutomatically { get; init; }
    public int CheckIntervalMinutes { get; init; } = DefaultCheckIntervalMinutes;

    [JsonInclude]
    internal HashSet<string> PromptedVersions { get; init; } = [];
}

public sealed class AppUpdateSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsFilePath;
    private readonly object _syncRoot = new();

    public AppUpdateSettingsService(string? settingsFilePath = null)
    {
        _settingsFilePath = settingsFilePath ?? AppLocalState.GetPath("update-settings.json");
    }

    public AppUpdateSettings Load()
    {
        lock (_syncRoot)
        {
            try
            {
                return ReadSettings();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppSessionLog.WriteError("Failed to read Sunder update settings.", ex);
                return new AppUpdateSettings();
            }
        }
    }

    public void Save(AppUpdateSettings settings)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.CheckIntervalMinutes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(settings.CheckIntervalMinutes, AppUpdateSettings.MaxCheckIntervalMinutes);
        lock (_syncRoot)
        {
            WriteSettings(settings with { PromptedVersions = ReadSettings().PromptedVersions });
        }
    }

    public Task SaveAsync(AppUpdateSettings settings, CancellationToken cancellationToken = default)
        => Task.Run(() => Save(settings), cancellationToken);

    internal bool TryRecordPrompt(string version)
    {
        lock (_syncRoot)
        {
            var settings = ReadSettings();
            if (!settings.PromptedVersions.Add(version)) return false;
            WriteSettings(settings);
            return true;
        }
    }

    private AppUpdateSettings ReadSettings()
    {
        if (!File.Exists(_settingsFilePath)) return new AppUpdateSettings();
        try
        {
            var settings = JsonSerializer.Deserialize<AppUpdateSettings>(File.ReadAllText(_settingsFilePath), JsonOptions)
                ?? new AppUpdateSettings();
            return settings with
            {
                CheckIntervalMinutes = settings.CheckIntervalMinutes is >= 1 and <= AppUpdateSettings.MaxCheckIntervalMinutes
                    ? settings.CheckIntervalMinutes : AppUpdateSettings.DefaultCheckIntervalMinutes,
                PromptedVersions = settings.PromptedVersions ?? [],
            };
        }
        catch (JsonException)
        {
            QuarantineCorruptSettings();
            return new AppUpdateSettings();
        }
    }

    private void WriteSettings(AppUpdateSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsFilePath)!;
        Directory.CreateDirectory(directory);
        var tempFilePath = Path.Combine(directory, $"{Path.GetFileName(_settingsFilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempFilePath, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tempFilePath, _settingsFilePath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(tempFilePath);
            throw;
        }
    }

    private void QuarantineCorruptSettings()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                File.Move(_settingsFilePath, $"{_settingsFilePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.{Guid.NewGuid():N}");
            }
        }
        catch
        {
            // Corrupt update settings should never block app startup.
        }
    }

    private static void TryDeleteTempFile(string tempFilePath)
    {
        try
        {
            if (File.Exists(tempFilePath))
            {
                File.Delete(tempFilePath);
            }
        }
        catch (Exception ex)
        {
            AppSessionLog.WriteError("Failed to delete a temporary update settings file.", ex);
        }
    }
}
