using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

public sealed partial class StacksWindowViewModel
{
    public sealed class HostStackRow
    {
        internal HostStackRow(StackLibrarySession session, Guid instance, RuntimeStackLibraryItem item)
            => (Session, Selection, Item) = (session, new(instance, item.Id, item.Revision), item);
        internal StackLibrarySession Session { get; }
        internal RuntimeStackLibrarySelection Selection { get; }
        public RuntimeStackLibraryItem Item { get; }
        public string Name => Item.Name;
        public string Summary => StackDisplayFormatters.Contents(Item.Packages, Item.Fragments);
        public string Source => Item.MarketplaceRevision.HasValue ? $"Marketplace revision {Item.MarketplaceRevision}" : "Saved on this Host";
    }

    public sealed class ShareStackReview
    {
        internal ShareStackReview(StackLibrarySession session, Guid instance, string id, string sha256)
            => (Session, Instance, Id, Sha256) = (session, instance, id, sha256);
        internal StackLibrarySession Session { get; }
        internal Guid Instance { get; }
        public string Id { get; }
        internal string Sha256 { get; }
    }
    [ObservableProperty] private ShareStackReview? _shareReview;
    [ObservableProperty] private HostStackRow? _removeReview;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHostDetails))] private HostStackRow? _hostStack;
    [ObservableProperty] private IReadOnlyList<HostStackRow> _hostStacks = [];
    [ObservableProperty] private string _hostMessage = "";

    public bool IsHostMode => BrowserMode == StackBrowserMode.Host;
    public bool ShowHostDetails => IsHostMode && HostStack is not null;
    internal Func<StackLibrarySession> BindHostReview { get; init; } =
        () => throw new InvalidOperationException("No connected Host.");

    partial void OnHostStackChanged(HostStackRow? value) => RemoveReview = null;

    [RelayCommand]
    private async Task ShowHostAsync()
    {
        if (IsBusy || _disposed) return;
        BrowserMode = StackBrowserMode.Host;
        await RefreshHostLibraryAsync();
    }

    private Task RefreshHostLibraryAsync() => RunLibraryAsync(token => LoadLibraryAsync(HostStack?.Item.Id, token));

    private async Task LoadLibraryAsync(string? selected, CancellationToken token, StackLibrarySession? session = null)
    {
        HostStack = null;
        HostStacks = [];
        HostMessage = "Opening Host library…";
        session ??= BindHostReview();
        using var client = session.Open();
        var snapshot = await client.ListStackLibraryAsync(token);
        token.ThrowIfCancellationRequested();
        if (!IsHostMode) return;
        HostStacks = snapshot.Items.Select(item => new HostStackRow(session, snapshot.RuntimeInstanceId, item)).ToArray();
        HostStack = HostStacks.FirstOrDefault(s => s.Item.Id == selected) ?? HostStacks.FirstOrDefault();
        HostMessage = HostStacks.Count == 0 ? "No saved Stacks. Share a Stack from your local library." : "";
    }

    [RelayCommand]
    private Task ReviewShareAsync()
    {
        if (!IsLocalMode || Local.SelectedStack is not { } current) return Task.CompletedTask;
        ShareReview = null;
        return RunLibraryAsync(async token =>
        {
            var session = BindHostReview();
            using var client = session.Open();
            var snapshot = await client.ListStackLibraryAsync(token);
            if (snapshot.Items.Any(i => i.Id == current.StackId))
            {
                SetStatus("This ID is already saved. Review the existing Stack in the Host library.", isError: true);
                return;
            }
            var hash = await HashAsync(current.LocalPath, token);
            if (IsLocalMode && ReferenceEquals(current, Local.SelectedStack) && !token.IsCancellationRequested)
                ShareReview = new(session, snapshot.RuntimeInstanceId, current.StackId, hash);
        });
    }

    [RelayCommand]
    private Task ShareAsync(ShareStackReview review)
    {
        if (IsBusy || !IsLocalMode || !ReferenceEquals(ShareReview, review) || Local.SelectedStack is not { } stack
            || review is null || review.Id != stack.StackId) return Task.CompletedTask;
        ShareReview = null;
        return RunLibraryAsync(async token =>
        {
            using var client = review.Session.Open();
            var saved = await client.ShareStackAsync(review.Instance, review.Id, review.Sha256, stack.LocalPath, token);
            if (saved.Id != review.Id || saved.Sha256 != review.Sha256) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            BrowserMode = StackBrowserMode.Host;
            await LoadLibraryAsync(review.Id, token, review.Session);
        });
    }

    [RelayCommand]
    private void CancelLibraryReview()
    {
        ShareReview = null;
        RemoveReview = null;
    }

    [RelayCommand]
    private void ReviewHostRemoval()
    {
        if (!IsBusy && ShowHostDetails) RemoveReview = HostStack;
    }

    [RelayCommand]
    private Task RemoveHostStackAsync(HostStackRow review)
    {
        if (IsBusy || !ShowHostDetails || !ReferenceEquals(RemoveReview, review)
            || !ReferenceEquals(HostStack, review)) return Task.CompletedTask;
        RemoveReview = null;
        return RunLibraryAsync(async token =>
        {
            using var client = review.Session.Open();
            await client.RemoveStackAsync(review.Selection, token);
            await LoadLibraryAsync(null, token, review.Session);
        });
    }

    internal async Task<UseStackWizardViewModel?> PrepareHostStackUseAsync(HostStackRow row, string directory, CancellationToken token)
    {
        if (_disposed || IsBusy || !ShowHostDetails || !ReferenceEquals(row, HostStack)) return null;
        IRuntimeStackLibraryClient? review = null;
        try
        {
            review = row.Session.Open();
            var download = await review.OpenStackAsync(row.Selection, token);
            if (download.ContentHash != row.Item.Sha256 || download.Length != row.Item.Bytes
                || download.Length is <= 0 or > RuntimeStackLibrarySnapshot.MaximumArchiveBytes
                || !Guid.TryParseExact(download.DownloadId, "N", out _) || download.DownloadUri != $"downloads/{download.DownloadId}")
                throw new InvalidDataException();
            var path = Path.Combine(directory, "review.sunderstack");
            await review.DownloadContentAsync(download, path, token);
            var staging = new LocalStackLibraryService(directory);
            var item = await staging.ImportAsync(path, token);
            if (item.StackId != row.Item.Id || await HashAsync(item.LocalPath, token) != row.Item.Sha256)
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            if (_disposed || !ShowHostDetails || !ReferenceEquals(row, HostStack)) return null;
            var wizard = new UseStackWizardViewModel(staging, item, review, _registryInstallService,
                _waitUntilPresentationAppliedAsync, Registry.CreateClient, Registry.RegistryUrlText) { OwnsRuntimeClient = true };
            review = null;
            return wizard;
        }
        catch (Exception e) when (e is not OperationCanceledException && AppPackageUiFaultPolicy.IsRecoverable(e))
        {
            SetStatus("Couldn’t open the selected Stack. Refresh the Host library and try again.", isError: true);
            return null;
        }
        finally { review?.Dispose(); }
    }

    private async Task RunLibraryAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy || _disposed) return;
        IsBusy = true;
        try { await operation(_tasks.Token); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception e) when (AppPackageUiFaultPolicy.IsRecoverable(e))
        {
            HostMessage = "";
            SetStatus("Couldn’t confirm the library operation. Check the Host version and refresh the library before retrying.", isError: true);
        }
        finally { if (!_disposed) IsBusy = false; }
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > RuntimeStackLibrarySnapshot.MaximumArchiveBytes) throw new InvalidDataException();
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }
}
