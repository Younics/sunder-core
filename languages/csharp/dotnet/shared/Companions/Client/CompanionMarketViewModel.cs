using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Item = Sunder.Runtime.Contracts.RuntimeCompanionManagementItem;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.App.ViewModels;

// One instance per section and connection. Never point an old command, ticket
// or pending completion at the next selected Host (even on a reconnect).
internal sealed partial class CompanionMarketViewModel(IRemoteSession session, Guid instance, bool stacks,
    CancellationToken lifetime, Action scrollToTop, ICompanionLayout? layout = null) : ObservableObject
{
    public sealed class Row(Item item, bool allowed)
    {
        internal Item Item => item;
        public string Name => item.Name;
        public string Description => item.Description;
        public string Id => item.Kind is "enabled" or "disabled" or "package" or "stack" or "stack-entry" or "requirement" ? item.Id : "";
        public bool CanChoose => item.Kind switch
        {
            "enabled" or "disabled" or "package" or "stack" or "stack-entry" or "versions" => true,
            "incompatible" or "requirement" => false,
            _ => allowed,
        };
        public bool Destructive => item.Kind == "uninstall";
        public bool CanPin => allowed && item.Kind == "track";
        public CompanionPackageIcon? Artwork { get; } = item.Kind is "enabled" or "disabled" or "package"
            ? new(item.Name, item.Id, item.Version, item.Kind == "package") : null;
    }

    private Request? _list;
    private Request? _current;
    private bool _refreshPending;
    private RemoteHostsViewModel.PackagePage? _visible;
    private IReadOnlyList<RemoteHostsViewModel.MenuRow>? _settings;
    private CancellationTokenSource? _loadingIcons;
    private CompanionPackageIcon[] _icons = [];
    // One compressed image per connection. Each row owns its decoded bitmap.
    private CompanionPackageIcon.Artwork? _lastArtwork;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Active), nameof(Installed), nameof(Marketplace))]
    private string _tab = "active";
    [ObservableProperty] private string _query = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Downloads), nameof(Recent), nameof(Stars))]
    private string _sort = "downloads";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private IReadOnlyList<Row> _rows = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasReview), nameof(HasOutcome), nameof(HasForm))]
    private Result? _decision;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPrevious), nameof(HasNext), nameof(Paginated),
        nameof(PageNumber), nameof(CanUpdate), nameof(ReadOnly), nameof(Empty), nameof(CanSaveStack),
        nameof(CanExportStack), nameof(SavedStack), nameof(CanInstallRequirements))]
    private Result? _page;
    [ObservableProperty] private bool _details;

    public bool Packages => !stacks;
    internal bool Applying { get; private set; }
    public bool Active => Tab == "active";
    public bool Installed => Tab is "installed" or "stack-library";
    public string InstalledLabel => stacks ? "Library" : "Installed";
    public string ReturnLabel => stacks ? "View Host library" : "View installed packages";
    public bool Marketplace => Tab is "packages" or "stacks";
    public string ActiveLabel => stacks ? "Contributors" : "Enabled";
    public bool Downloads => Sort == "downloads";
    public bool Recent => Sort == "updated";
    public bool Stars => Sort == "stars";
    public bool HasReview => Decision?.State == "review";
    public bool HasOutcome => Decision?.State is "done" or "error";
    public bool CanUpdate => Page is { ManagePackages: true, Request.Operation: "installed" };
    public bool ReadOnly => stacks ? Page is { ManageStacks: false } : Page is { ManagePackages: false };
    public string PermissionHint => session.Host.Workspace
        ? "Use Sunder Desktop on this computer to install packages or apply Stacks."
        : stacks
        ? "View only. To use the Host library, allow Stack management in Remote access on the Host."
        : "View only. To make changes, allow package management in Remote access on the Host.";
    public bool Empty => Page is { Items.Count: 0, Request.Id: null };
    public bool HasPrevious => Page?.Request.Page > 0;
    public bool HasNext => Page is { HasNext: true, Request.Page: < 10000 };
    public bool Paginated => HasPrevious || HasNext;
    public string PageNumber => $"Page {(Page?.Request.Page ?? 0) + 1}";

    internal void RestoreBrowse(CompanionMarketViewModel previous)
    {
        if (previous.Packages != Packages || previous.Active) return;
        Tab = previous.Tab;
        Query = previous.Query;
        Sort = previous.Sort;
        // Only restore a read. Never carry a review, a form or a continuation
        // ticket to a new connection, even if it is the same Runtime.
        Request? Browse(Request? prior) => prior is not null && CompanionManagementRules.Browse(prior.Operation)
            ? new(instance, prior.Operation, prior.Id, Query: prior.Query, Page: prior.Page, Sort: prior.Sort)
            : null;
        _list = Browse(previous._list);
        if ((Browse(previous._current) ?? _list) is { } page) _ = SendAsync(page);
    }

    internal const int MaxSettingsIcons = 64;

    // Prioritize the visible package list over Settings artwork. Load one
    // at a time so an edit never queues behind a page of thumbnails.
    internal void ShowIcons(RemoteHostsViewModel.PackagePage? visible,
        IReadOnlyList<RemoteHostsViewModel.MenuRow>? settings = null)
    {
        _visible = visible;
        _settings = settings;
        // Losing a surface can briefly reveal the package list before the
        // navigation observer processes the same channel closure.
        IEnumerable<CompanionPackageIcon> page = visible is null ? []
            : Active ? visible.Rows.Select(row => row.Artwork)
            : Rows.Select(row => row.Artwork).OfType<CompanionPackageIcon>();
        CompanionPackageIcon[] next = lifetime.IsCancellationRequested || session.ConnectionClosed.IsCancellationRequested ? []
            : [.. page, .. (settings ?? []).Take(MaxSettingsIcons).Select(row => row.Artwork)];
        if (_icons.SequenceEqual(next)) return;
        _loadingIcons?.Cancel();
        foreach (var icon in _icons.Except(next)) icon.Clear();
        _icons = next;
        if (next.Length != 0)
            _ = LoadIconsAsync(next, _loadingIcons = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session.ConnectionClosed));
    }

    partial void OnRowsChanged(IReadOnlyList<Row> value) => ShowIcons(_visible, _settings);
    partial void OnTabChanged(string value) => ShowIcons(_visible, _settings);

    private async Task LoadIconsAsync(CompanionPackageIcon[] icons, CancellationTokenSource stop)
    {
        try
        {
            foreach (var icon in icons)
            {
                if (stop.IsCancellationRequested) return;
                if (icon.Image is not null) continue;
                try
                {
                    var artwork = await icon.LoadAsync(session, instance, stop.Token, _lastArtwork);
                    if (!stop.IsCancellationRequested && artwork is not null) _lastArtwork = artwork;
                }
                catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
                {
                    if (stop.IsCancellationRequested) return;
                    layout?.IconFailed();
                }
            }
        }
        finally
        {
            if (_loadingIcons == stop) _loadingIcons = null;
            stop.Dispose();
        }
    }

    [RelayCommand]
    internal Task SwitchAsync(string tab)
    {
        if (Busy || Decision is not null || lifetime.IsCancellationRequested
            || tab is not ("active" or "installed" or "marketplace"))
            return Task.CompletedTask;
        Tab = tab switch
        {
            "marketplace" => stacks ? "stacks" : "packages",
            "installed" when stacks => "stack-library",
            _ => tab,
        };
        _refreshPending = false;
        Message = Query = "";
        _current = _list = null;
        Details = false;
        Page = null;
        Rows = [];
        if (!Active) return SearchAsync();
        scrollToTop();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task OrderByAsync(string sort)
    {
        if (!Marketplace || Busy || sort is not ("downloads" or "updated" or "stars")) return Task.CompletedTask;
        Sort = sort;
        return SearchAsync();
    }

    [RelayCommand]
    internal Task SearchAsync()
    {
        if (Active || Details) return Task.CompletedTask;
        var query = Query?.Trim() ?? "";
        return SendAsync(new(instance, Tab, Query: query.Length == 0 ? null : query,
            Sort: Installed ? null : Sort));
    }

    [RelayCommand]
    internal Task BackToListAsync() => _list is null ? Task.CompletedTask : SendAsync(_list);

    [RelayCommand]
    internal Task MoveAsync(string direction)
    {
        if (Page is not { Request: { } request } || direction is not ("next" or "previous")
            || !(direction == "next" ? HasNext : HasPrevious))
            return Task.CompletedTask;
        return SendAsync(request with { Page = request.Page + (direction == "next" ? 1 : -1) });
    }

    [RelayCommand]
    internal Task ChooseAsync(Row row)
    {
        if (!Rows.Contains(row) || !row.CanChoose) return Task.CompletedTask;
        var item = row.Item;
        var operation = item.Kind switch { "enabled" or "disabled" => "details", "versions" => "package", _ => item.Kind };
        return SendAsync(new(instance, operation, item.Id, CompanionManagementRules.Browse(operation) ? null : item.Version));
    }

    [RelayCommand]
    internal Task PinAsync(Row row) => Rows.Contains(row) && row.CanPin
        ? SendAsync(new(instance, "install", row.Item.Id, row.Item.Version))
        : Task.CompletedTask;

    [RelayCommand]
    internal Task UpdateAllAsync() => CanUpdate ? SendAsync(new(instance, "update-all")) : Task.CompletedTask;

    [RelayCommand]
    internal Task ConfirmAsync(Result review) => DecideAsync(review, "confirm");

    [RelayCommand]
    internal Task DiscardAsync(Result review) => DecideAsync(review, "discard");

    private Task DecideAsync(Result review, string operation)
    {
        if (Busy || !(HasReview || HasForm && operation == "discard")
            || !ReferenceEquals(Decision, review) || lifetime.IsCancellationRequested)
            return Task.CompletedTask;
        Decision = null;
        return SendAsync(new(instance, stacks ? $"stack-{operation}" : operation, Ticket: review.Ticket));
    }

    [RelayCommand]
    internal Task ReturnAsync()
    {
        if (!HasOutcome || Busy || lifetime.IsCancellationRequested) return Task.CompletedTask;
        Decision = null;
        return SwitchAsync("installed");
    }

    internal void ChangedOnHost()
    {
        if (!Installed || lifetime.IsCancellationRequested) return;
        if (Busy || Decision is not null) _refreshPending = true;
        else if (_list is not null) _ = SendAsync(_list);
    }

    private async Task SendAsync(Request request)
    {
        if (lifetime.IsCancellationRequested || Busy || Decision is not null) return;
        var browse = CompanionManagementRules.Browse(request.Operation);
        var applying = request.Operation is "confirm" or "stack-confirm";
        Applying = applying;
        Busy = true;
        Message = browse ? "Loading…" : applying ? "Applying changes…" : "Contacting the Host…";
        if (browse)
        {
            Details = request.Id is not null;
            _current = request;
            if (!Details)
            {
                // A fresh list already includes changes observed during the
                // review. Only queue a refresh for events after this request.
                _refreshPending = false;
                _list = request;
            }
            Rows = [];
            Page = null;
        }
        scrollToTop();
        try
        {
            var next = request;
            while (true)
            {
                var reply = await session.ManageAsync(next, lifetime);
                lifetime.ThrowIfCancellationRequested();
                if (!CompanionManagementRules.Matches(next, reply)) throw new InvalidDataException();
                if (reply.State == "working")
                {
                    Message = reply.Title;
                    await Task.Delay(250, lifetime);
                    next = new(instance, stacks ? "stack-status" : "status", Ticket: reply.Ticket);
                    continue;
                }
                Message = "";
                if (reply.State == "page")
                {
                    Page = reply;
                    Rows = reply.Items.Select(item => new Row(item, reply.ManagePackages)).ToArray();
                }
                else if (request.Operation is not ("discard" or "stack-discard")) Decision = reply;
                break;
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (lifetime.IsCancellationRequested) return;
            if (applying)
            {
                Decision = stacks
                    ? new(request, "error", "Check Stacks",
                        "The Host did not confirm the result. Check the library and affected packages before making another change.", [])
                    : new(request, "error", "Check Installed",
                        "The Host did not confirm the result. Check Installed before making another change.", []);
                Message = "";
            }
            else Message = error is CompanionRequestException { Code: CompanionMessage.Unsupported }
                ? stacks ? "To use the library, allow Stack management for this device in Remote access on an updated Host."
                    : "Package management is unavailable for this device. Check the Host version and pairing permissions."
                : browse ? "Couldn’t load this page. Check the Host connection and try again."
                : "The review is unavailable. Refresh and review the current selection.";
        }
        finally
        {
            Applying = false;
            Busy = false;
            if (!lifetime.IsCancellationRequested)
            {
                scrollToTop();
                if (_refreshPending && Decision is null)
                {
                    _refreshPending = false;
                    ChangedOnHost();
                }
            }
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => _current is null ? Task.CompletedTask : SendAsync(_current);
}
