using System.Runtime.CompilerServices;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Sdk.Logging;
using Xunit;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class DeveloperLogServiceTests
{
    [Fact]
    public async Task Enable_IncludesRecentApplicationErrors()
    {
        var marker = $"app-error-{Guid.NewGuid():N}";
        var (exception, text) = WriteApplicationError(marker);
        using var developerLog = new DeveloperLogService();

        developerLog.Enable();

        var entry = Assert.Single(
            developerLog.Snapshot(),
            entry => entry.Scope == DeveloperLogEntryScope.Application
                     && entry.Source == "application"
                     && entry.Message.Contains(marker, StringComparison.Ordinal));
        Assert.Equal($"{marker}{Environment.NewLine}{text}", entry.Message);
        await AppSessionLog.FlushAsync();
        for (var attempt = 0; attempt < 20 && exception.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(25);
        }
        Assert.False(exception.IsAlive, "Recent and queued logs must retain exception text, not live package objects or stacks.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Exception, string Text) WriteApplicationError(string marker)
    {
        try
        {
            throw new InvalidOperationException("expected developer log exception", new FormatException("inner developer log exception"));
        }
        catch (Exception error)
        {
            AppSessionLog.WriteError(marker, error);
            return (new WeakReference(error), error.ToString());
        }
    }

    [Fact]
    public async Task WritePackageLog_PreservesReplayedTimeAndSeverityWithoutDuplicatingTheApplicationEntry()
    {
        var marker = $"package-error-{Guid.NewGuid():N}";
        using var developerLog = new DeveloperLogService();
        developerLog.Enable();

        var originalTime = DateTimeOffset.Parse("2025-10-01T03:04:05+02:00");
        developerLog.WritePackageLog(PackageLogLevel.Warning, "local.package", marker, originalTime);

        var matchingEntries = developerLog.Snapshot()
            .Where(entry => entry.Message.Contains(marker, StringComparison.Ordinal))
            .ToArray();
        var entry = Assert.Single(matchingEntries);
        Assert.Equal(DeveloperLogEntryScope.Package, entry.Scope);
        Assert.Equal("local.package", entry.Source);
        Assert.Equal(originalTime, entry.Timestamp);
        Assert.Equal(PackageLogLevel.Warning, entry.Level);
        await AppSessionLog.FlushAsync();
        var files = Directory.GetFiles(AppLocalState.GetPath("logs"), $"app-*-{Environment.ProcessId}.log");
        var line = Assert.Single(files.SelectMany(File.ReadLines), l => l.Contains(marker, StringComparison.Ordinal));
        Assert.Equal($"{originalTime:O} level=Warning mirror=package [local.package] {marker}", line);
    }

    [Fact]
    public void Enable_ClassifiesPackageScopedApplicationErrorsUnderPackageSource()
    {
        var marker = $"package-scoped-app-error-{Guid.NewGuid():N}";
        AppSessionLog.WriteError(
            marker,
            developerLogScope: DeveloperLogEntryScope.Package,
            developerLogSource: "faulted.package");
        using var developerLog = new DeveloperLogService();

        developerLog.Enable();

        var entry = Assert.Single(
            developerLog.Snapshot(),
            entry => entry.Message.Contains(marker, StringComparison.Ordinal));
        Assert.Equal(DeveloperLogEntryScope.Package, entry.Scope);
        Assert.Equal("faulted.package", entry.Source);
    }

    [Fact]
    public Task DeveloperLogWindowViewModel_FiltersApplicationPackageAndSearchResults()
        => HeadlessAppCollection.Session.Dispatch(() =>
        {
            var marker = $"filter-{Guid.NewGuid():N}";
            using var developerLog = new DeveloperLogService();
            developerLog.Enable();
            developerLog.Info("package.session", $"{marker} application");
            developerLog.WritePackageLog(PackageLogLevel.Information, "package.one", $"{marker} first package");
            developerLog.WritePackageLog(PackageLogLevel.Error, "package.two", $"{marker} second package");
            using var viewModel = new DeveloperLogWindowViewModel(developerLog);

            viewModel.SearchText = marker;
            Assert.Equal(3, viewModel.FilteredEntries.Count);

            viewModel.SelectedFilter = FindFilter(viewModel, "app");
            var appEntry = Assert.Single(viewModel.FilteredEntries);
            Assert.Equal(DeveloperLogEntryScope.Application, appEntry.Scope);

            viewModel.SelectedFilter = FindFilter(viewModel, "packages");
            Assert.Equal(2, viewModel.FilteredEntries.Count);

            viewModel.SelectedFilter = FindFilter(viewModel, "package:package.one");
            var packageEntry = Assert.Single(viewModel.FilteredEntries);
            Assert.Equal("package.one", packageEntry.Source);

            viewModel.SelectedFilter = FindFilter(viewModel, "all");
            viewModel.SearchText = "second package";
            var searchedEntry = Assert.Single(viewModel.FilteredEntries);
            Assert.Equal("package.two", searchedEntry.Source);
        }, default);

    private static DeveloperLogFilterOptionViewModel FindFilter(DeveloperLogWindowViewModel viewModel, string key)
        => viewModel.FilterOptions.Single(option => string.Equals(option.Key, key, StringComparison.Ordinal));

    [Fact]
    public Task ExactPackageNavigationSurvivesEmptyResetAndRefreshAndClearsStaleSearch()
        => HeadlessAppCollection.DispatchAsync(async () =>
        {
            var packageId = $"empty.package.{Guid.NewGuid():N}";
            using var logs = new DeveloperLogService();
            using var model = new DeveloperLogWindowViewModel(logs);
            // Reproduce a bound ComboBox resetting SelectedItem as its options change.
            model.FilterOptions.CollectionChanged += (_, _) => model.SelectedFilter = null;
            model.SearchText = "stale search";
            model.SelectPackage(packageId);
            Assert.Empty(model.FilteredEntries);
            Assert.Empty(model.SearchText);
            AppSessionLog.WriteInfo("Force a nonempty initial log replay.");
            logs.Enable(); // Initial replay raises Reset, with no entries for this package.
            Assert.Equal(packageId, model.SelectedFilter!.PackageId);
            logs.WritePackageLog(PackageLogLevel.Information, packageId + ".other", "not this package");
            Assert.Empty(model.FilteredEntries);
            Assert.Equal(packageId, model.SelectedFilter.PackageId);

            var deliveredOnUi = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            model.FilteredEntries.CollectionChanged += (_, _) => deliveredOnUi.TrySetResult(AvaloniaUiDispatcher.Instance.CheckAccess());
            await Task.Run(() => logs.WritePackageLog(PackageLogLevel.Information, packageId, "first exact entry"));
            Assert.True(await deliveredOnUi.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("first exact entry", Assert.Single(model.FilteredEntries).Message);
        });
}
