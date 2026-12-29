using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    [ObservableProperty] private CompanionFieldPage? _fieldPage;
    [ObservableProperty] private string _fieldDiscoveryNotice = "";
    private CancellationTokenSource? _fieldDiscovery;
    private bool _canDiscoverFields;
    public MenuRow? FieldTabs => OnSettings
        ? PackageSettings.FirstOrDefault(row => row.Current && row.CanOpen && row.Fields.Count > 0) : null;

    // An installation can finish without changing the session generation.
    // Suspend just the shell editors: keep prepared views and artwork intact.
    private void RefreshFields(Selection attempt)
    {
        if (!_canDiscoverFields || attempt != _selection || attempt.Connection is not { } session
            || attempt.Packages is not { BootstrapState: RuntimeBootstrapState.Ready } catalog) return;
        _fieldDiscovery?.Cancel();
        if (catalog.PackageOperationActive)
        {
            CloseFields();
            foreach (var row in PackageSettings)
            {
                row.Fields = [];
                row.SettingsParentId = row.Item.SettingsParentId;
            }
            if (PackageSettings.Any(row => !row.CanOpen))
                PackageSettings = PackageSettings.Where(row => row.CanOpen).ToArray();
            else FilterSettings();
            UpdateCurrentView();
            FieldDiscoveryNotice = "";
            return;
        }
        var stop = _fieldDiscovery = CancellationTokenSource.CreateLinkedTokenSource(attempt.Stop.Token, session.ConnectionClosed);
        _ = DiscoverFieldsAsync(session, catalog, stop);
    }

    // Page zero is the optional, read-only probe. Publish labels together
    // after validating the complete list against this menu generation.
    private async Task DiscoverFieldsAsync(IRemoteSession session, RuntimeCompanionPackagePage catalog, CancellationTokenSource stop)
    {
        var token = stop.Token;
        var fields = new List<RuntimeCompanionSetting>();
        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            for (var i = 0; ; i++)
            {
                var request = new RuntimeCompanionManagementRequest(catalog.RuntimeInstanceId, "settings", Page: i)
                    { SessionGeneration = catalog.SessionGeneration };
                var result = await session.ManageAsync(request, token);
                token.ThrowIfCancellationRequested();
                var offset = i * RuntimeCompanionManagementResult.PageSize;
                if (!CompanionManagementRules.Matches(request, result) || result.Settings is not { } page
                    || page.Fields.Count > 0 && offset != fields.Count
                    || page.Groups.Count > 0 && offset != changes.Count) throw new InvalidDataException();
                fields.AddRange(page.Fields);
                foreach (var group in page.Groups) changes.Add(group.PackageId, group.ParentId);
                if (changes.Count > catalog.TotalPackages) throw new InvalidDataException();
                if (!result.HasNext) break;
            }
            if (fields.Count == 0) return;
            if (fields.DistinctBy(f => f.Identity).Count() != fields.Count
                || fields.DistinctBy(f => (f.Package.PackageId, f.Key)).Count() != fields.Count)
                throw new InvalidDataException();

            var editors = PackageSettings.ToDictionary(row => row.Item.Package.PackageId, StringComparer.Ordinal);
            var additions = new Dictionary<MenuRow, RuntimeCompanionSetting[]>();
            var known = catalog.Packages.Concat(_menu.Select(r => r.Item.Package))
                .Select(p => p.PackageId).ToHashSet(StringComparer.Ordinal);
            foreach (var group in fields.GroupBy(f => f.Package.PackageId, StringComparer.Ordinal))
            {
                var first = group.First();
                known.Add(group.Key);
                if (group.Any(f => f.Package != first.Package)
                    || known.Count > catalog.TotalPackages
                    || _menu.Any(r => r.Item.Package.PackageId == group.Key && r.Item.Package != first.Package)
                    || catalog.Packages.Any(p => p.PackageId == group.Key && p != first.Package))
                    throw new InvalidDataException();
                // A shell-only editor never joins the view catalog, pins,
                // placement or preparation. It has no Browser view ID.
                if (!editors.TryGetValue(group.Key, out var row))
                {
                    row = new(new(first.Package, null, false), -1);
                    editors.Add(group.Key, row);
                }
                additions.Add(row, group.ToArray());
            }
            // Validate the entire combined graph before changing a single
            // button. The original menu remains valid without these grants.
            string? Parent(string id) => changes.GetValueOrDefault(id, editors[id].Item.SettingsParentId);
            if (changes.Count > 0 && editors.Count == PackageSettings.Count
                || changes.Keys.Any(id => !editors.ContainsKey(id))
                || editors.Keys.Any(id => Parent(id) is { } root && (!editors.ContainsKey(root) || Parent(root) is not null)))
                throw new InvalidDataException();
            foreach (var (id, parent) in changes) editors[id].SettingsParentId = parent;
            foreach (var (row, list) in additions) row.Fields = list;
            if (editors.Count != PackageSettings.Count) PackageSettings = SortSettings(editors.Values);
            else FilterSettings();
            UpdateCurrentView();
        }
        catch (CompanionRequestException error) when (fields.Count == 0 && error.Code is CompanionMessage.Invalid or CompanionMessage.Unsupported)
        {
            // Earlier peers and devices without a grant retain the package UI.
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!token.IsCancellationRequested)
                FieldDiscoveryNotice = "Couldn’t load shared settings. Reconnect to try again.";
        }
        finally
        {
            if (_fieldDiscovery == stop) _fieldDiscovery = null;
            stop.Dispose();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    internal async Task OpenFieldsAsync(MenuRow row)
    {
        if (!Connected || !OnSettings || Busy || Editing || ChangingPage || !PackageSettings.Contains(row)
            || row.Fields.Count == 0 || FieldPage?.Row == row
            || _selection is not { Connection: { } session, Packages: { } catalog } attempt) return;
        var ticket = ++_selectionTicket;
        _pendingFollow = _follow = false;
        DrawerOpen = AppearanceRequested = false;
        CloseFields();
        await CloseViewAsync();
        if (ticket != _selectionTicket || !OnSettings || !PackageSettings.Contains(row)
            || row.Fields.Count == 0 || session.ConnectionClosed.IsCancellationRequested) return;
        FieldPage = new(row, session, catalog, attempt.Stop.Token);
        UpdateCurrentView();
    }

    private void CloseFields()
    {
        if (FieldPage is not { } page) return;
        page.Dispose();
        FieldPage = null;
        UpdateCurrentView();
    }
}
