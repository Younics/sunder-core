using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Host.Client;
using Sunder.Host.Contracts;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class CompanionAccessViewModel
{
    public sealed partial class FieldChoice : ObservableObject
    {
        internal required string Identity { get; init; }
        public required string Label { get; init; }
        public required string Key { get; init; }
        [ObservableProperty] private bool _selected;
    }

    public sealed record FieldGroup(string Title, string Package, IReadOnlyList<FieldChoice> Choices);

    [ObservableProperty] private DeviceRow? _editingFields;
    [ObservableProperty] private IReadOnlyList<FieldGroup> _fieldGroups = [];
    [ObservableProperty] private string _fieldNotice = "";
    internal Func<RuntimeManagementClient>? CreateRuntimeClient { get; init; }
    public bool SupportsFields => _host is not null && RelayMatches && IsOpen
        && HostProtocolCompatibility.GetIncompatibility(_host, HostProtocolFeatures.CompanionWorkerSettingsV1) is null;

    private IEnumerable<FieldChoice> Choices => FieldGroups.SelectMany(group => group.Choices);
    private string SelectedFields => string.Join(' ', Choices.Where(c => c.Selected).Select(c => c.Identity).Order(StringComparer.Ordinal));
    public string FieldCount => $"{Choices.Count(c => c.Selected)} of {CompanionFieldGrants.Limit} settings selected";
    public bool CanSaveFields => SupportsFields && EditingFields is { } row && SelectedFields != (row.Device.WorkerSettings ?? "")
        && (SelectedFields.Length == 0 || CompanionFieldGrants.Valid(SelectedFields));

    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs? args)
    {
        OnPropertyChanged(nameof(FieldCount));
        OnPropertyChanged(nameof(CanSaveFields));
    }

    private void CloseFieldReview()
    {
        if (EditingFields is null) return;
        foreach (var choice in Choices) choice.PropertyChanged -= SelectionChanged;
        EditingFields = null;
        FieldGroups = [];
        FieldNotice = "";
        SelectionChanged(null, null);
    }

    [RelayCommand]
    private void ClearFields()
    {
        if (Busy || EditingFields is null) return;
        foreach (var choice in Choices.Where(c => c.Selected)) choice.Selected = false;
    }

    [RelayCommand]
    internal async Task ReviewFieldsAsync(DeviceRow row)
    {
        if (_disposed || Busy || !SupportsFields || !ShowDevices || !Devices.Contains(row)) return;
        var generation = ++_generation;
        Busy = true;
        EditingFields = row;
        Notice = "";
        FieldNotice = "Checking installed packages…";
        Changed();
        try
        {
            _owner.EnsureCurrent();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var runtime = CreateRuntimeClient?.Invoke() ?? new RuntimeManagementClient(_owner.GetConnection);
            var grants = (row.Device.WorkerSettings ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var groups = await ReadChoicesAsync(runtime, grants, deadline.Token);
            if (_disposed || generation != _generation || EditingFields != row) return;
            _owner.EnsureCurrent();
            FieldGroups = groups;
            foreach (var choice in Choices) choice.PropertyChanged += SelectionChanged;
            FieldNotice = grants.Count > 0
                ? "Some previously shared settings are unavailable or have changed. Saving removes those permissions."
                : groups.Count == 0 ? "No eligible settings in the current packages." : "";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!_disposed && EditingFields == row)
                FieldNotice = "Couldn’t load settings. Check Runtime and reopen this list. Saving now removes all settings permissions.";
        }
        finally
        {
            SelectionChanged(null, null);
            Busy = false;
        }
    }

    // Read descriptions only. Both sides of schema discovery must see the
    // same installed inventory, including a same-version replacement.
    private static async Task<IReadOnlyList<FieldGroup>> ReadChoicesAsync(RuntimeManagementClient runtime,
        HashSet<string> grants, CancellationToken token)
    {
        var hello = await runtime.GetRuntimeHandshakeAsync(token);
        if (!hello.SupportedFeatures.Contains(RuntimeProtocolFeatures.CompanionWorkerSettingsV1, StringComparer.Ordinal))
            throw new InvalidDataException();
        var packages = new Dictionary<string, RuntimeCompanionPackage>(StringComparer.Ordinal);
        var first = await runtime.GetCompanionPackagesAsync(0, token);
        for (var i = 0; ; i++)
        {
            var page = i == 0 ? first : await runtime.GetCompanionPackagesAsync(i, token);
            if (!CompanionPackageRules.ValidPage(page, i) || page.Page != i || page.TotalPackages != first.TotalPackages
                || page.TotalPackages > 4096 || page.RuntimeInstanceId != hello.RuntimeInstanceId || page.PackageOperationActive
                || page.SessionGeneration != first.SessionGeneration || page.BootstrapState != RuntimeBootstrapState.Ready)
                throw new InvalidDataException();
            foreach (var package in page.Packages) packages.Add(package.PackageId, package);
            if (packages.Count == first.TotalPackages) break;
        }
        var schemas = await runtime.GetPackageSettingsSchemasAsync(token);
        var workers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var schema in schemas)
        {
            if (!packages.TryGetValue(schema.PackageId, out var package) || package.HasApp
                || package.Readiness != PackageReadinessState.Ready
                || !schema.Sections.SelectMany(s => s.Fields).Any(f => f.Kind != PackageSettingsFieldKind.Secret)) continue;
            // A sideload can acquire only a Worker here while declaring UI
            // on another platform. Its ordinary settings still belong to that UI.
            var info = await runtime.GetPackageInformationAsync(package.PackageId, token);
            if (info.SourceKind != PackageSourceKind.Installed || info.PackageId != package.PackageId
                || info.Version != package.Version || info.ContentIdentity != package.SourceContentIdentity)
                throw new InvalidDataException();
            if (info.DeclaredTargets is { Count: > 0 } targets && targets.All(t => t.Role == "runtime"))
                workers.Add(package.PackageId);
        }
        var snapshot = await runtime.GetPackageSnapshotAsync(token);
        if (snapshot.RuntimeInstanceId != first.RuntimeInstanceId || snapshot.SessionGeneration != first.SessionGeneration
            || snapshot.BootstrapState != RuntimeBootstrapState.Ready) throw new InvalidDataException();
        var ready = snapshot.SessionPackages.Where(p => p.IsEnabled && p.Readiness == PackageReadinessState.Ready
            && (p.HostRoles & PackageHostRoles.Runtime) != 0).ToDictionary(p => p.PackageId, StringComparer.Ordinal);
        var groups = new List<FieldGroup>();
        foreach (var schema in schemas)
        {
            if (!packages.TryGetValue(schema.PackageId, out var package) || package.Readiness != PackageReadinessState.Ready
                || !ready.TryGetValue(package.PackageId, out var active) || active.Version != package.Version
                || active.SourceContentIdentity != package.SourceContentIdentity) continue;
            var choices = new List<FieldChoice>();
            foreach (var field in schema.Sections.SelectMany(s => s.Fields))
            {
                if (!CompanionSettingRules.Eligible(package, field.Kind)
                    || field.Kind != PackageSettingsFieldKind.Secret && !workers.Contains(package.PackageId)
                    || !CompanionSettingRules.ValidField(field)) continue;
                var identity = CompanionSettingRules.Identity(package, field);
                choices.Add(new()
                {
                    Identity = identity, Selected = grants.Remove(identity), Label = field.Label,
                    Key = field.Kind == PackageSettingsFieldKind.Secret ? $"{field.Key} · Secret" : field.Key,
                });
            }
            if (choices.Count > 0)
                groups.Add(new(string.IsNullOrWhiteSpace(package.DisplayName) ? package.PackageId : package.DisplayName,
                    $"{package.PackageId} · {package.Version} · {package.SourceContentIdentity[..12]}", choices));
        }
        return groups.OrderBy(group => group.Title, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
