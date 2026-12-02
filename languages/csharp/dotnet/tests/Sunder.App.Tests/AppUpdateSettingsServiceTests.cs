using Sunder.App.Services;
using static Sunder.App.Tests.TestSupport.TestPaths;
using Xunit;

namespace Sunder.App.Tests;

public sealed class AppUpdateSettingsServiceTests
{
    [Fact]
    public void Save_WritesReloadableSettingsWithoutLeavingTemporaryFiles()
    {
        var rootPath = CreateTempDirectory();
        var settingsPath = Path.Combine(rootPath, "update-settings.json");
        var service = new AppUpdateSettingsService(settingsPath);

        var edited = service.Load() with { DownloadUpdatesAutomatically = true, CheckIntervalMinutes = 15 };
        Assert.True(service.TryRecordPrompt("1.2.3"));
        service.Save(edited);

        var restarted = new AppUpdateSettingsService(settingsPath);
        var reloaded = restarted.Load();
        Assert.True(reloaded.DownloadUpdatesAutomatically);
        Assert.Equal(15, reloaded.CheckIntervalMinutes);
        Assert.False(restarted.TryRecordPrompt("1.2.3"));
        Assert.Empty(Directory.EnumerateFiles(rootPath, "update-settings.json.*.tmp"));
    }

    [Theory]
    [InlineData("""{"DownloadUpdatesAutomatically":true}""")]
    [InlineData("""{"DownloadUpdatesAutomatically":true,"CheckIntervalMinutes":0}""")]
    [InlineData("""{"DownloadUpdatesAutomatically":true,"CheckIntervalMinutes":2147483647}""")]
    public void MissingOrInvalidIntervalDefaultsToHourlyWithoutLosingDownloadPreference(string json)
    {
        var path = Path.Combine(CreateTempDirectory(), "update-settings.json");
        File.WriteAllText(path, json);
        var settings = new AppUpdateSettingsService(path).Load();
        Assert.True(settings.DownloadUpdatesAutomatically);
        Assert.Equal(60, settings.CheckIntervalMinutes);
    }

    [Fact]
    public void Load_WhenSettingsAreCorrupt_QuarantinesCorruptFileAndReturnsDefaults()
    {
        var rootPath = CreateTempDirectory();
        var settingsPath = Path.Combine(rootPath, "update-settings.json");
        File.WriteAllText(settingsPath, "not json");
        var service = new AppUpdateSettingsService(settingsPath);

        var settings = service.Load();

        Assert.False(settings.DownloadUpdatesAutomatically);
        Assert.False(File.Exists(settingsPath));
        Assert.Single(Directory.EnumerateFiles(rootPath, "update-settings.json.corrupt.*"));
    }

}
