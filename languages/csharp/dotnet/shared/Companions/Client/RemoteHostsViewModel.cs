using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

// Dispatcher-owned. Even two connections to the same enrollment and Runtime
// have distinct lifetimes. No late response can take over a newer selection.
internal sealed partial class RemoteHostsViewModel(ICompanionConnections companions, Func<ICompanionSurface>? createSurface = null,
    ICompanionLayout? layout = null, CompanionAccount? account = null)
    : ObservableObject, IAsyncDisposable
{
    private sealed class Selection
    {
        internal readonly CancellationTokenSource Stop = new();
        internal bool Local;
        internal bool Workspace;
        internal bool RequiresInternet;
        internal int RecoveryAttempts;
        internal long? RecoveredAt;
        internal Guid? Enrollment;
        // A forget notification can arrive after storage commits the pairing
        // but before either the posted approval prompt or admission runs.
        internal HashSet<Guid>? RemovedBeforeEnrollment;
        internal IRemoteSession? Connection;
        internal RuntimeShellNavigationSnapshot? Current;
        internal (Guid MutationId, CancellationTokenSource Stop)? Link;
        internal RuntimeCompanionPackagePage? Packages;
        internal CancellationTokenSource? PageStop;
        internal Task PageObservation = Task.CompletedTask;
        internal CancellationTokenSource? MenuStop;
    }

    private readonly CancellationTokenSource _lifetime = new();
    private Selection? _selection;
    private long _profileRevision;
    private RememberedHost[] _inventory = [];
    private CompanionInvitation? _invitation;
    private CancellationTokenSource? _expiry;
    private bool _disposed;

    public sealed class ProfileRow(RememberedHost host, bool local = false)
    {
        internal RememberedHost Host => host;
        public string Name => Host.Name;
        public bool Local => local;
        public string HostKey => Fingerprint(Host.Profile.Host.Fingerprint);
        public string DeviceKey => Fingerprint(Host.DeviceFingerprint);
        public string Access => Host.Workspace ? "Local workspace" : Host.Profile.LinkId.HasValue ? "Synced · Sunder Tunnel"
            : Host.Profile.Direct is not null ? "Direct · LAN or VPN" : "Legacy pairing";
        public string ForgetHelp => Host.Profile.LinkId is null
            ? "This removes the saved key from this device. Revoke this device on the Host to end its access. You’ll need a new invitation to connect again."
            : "This removes the saved key here. Revoke this device in Hub to end access across linked Hosts. Signing in again can add this Host back.";
    }

    public sealed class ViewRow(string panel, RuntimeShellView view, bool primary)
    {
        public string Panel => panel;
        public string Package => view.PackageId;
        public string Name => view.ViewId;
        public bool Primary => primary;
    }

    [ObservableProperty] private string _hostName = "";
    [ObservableProperty] private string _deviceName = "";
    [ObservableProperty] private string _link = "";
    [ObservableProperty] private string _notice = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSyncedHosts), nameof(HubAction), nameof(HubDescription))]
    private IReadOnlyList<ProfileRow> _profiles = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeviceNameLabel))]
    private ProfileRow? _selected;
    [ObservableProperty] private ProfileRow? _forgetting;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCancel))] private bool _busy;
    [ObservableProperty] private bool _storageUnavailable;
    [ObservableProperty] private bool _editing;
    [ObservableProperty] private bool _pairing;
    [ObservableProperty] private bool _connecting;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CompactConnected), nameof(WideConnected), nameof(ShowHome), nameof(ShowStandard))] private bool _connected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoViews))] private IReadOnlyList<ViewRow> _views = [];

    public bool Choosing => !SigningIn && !Pairing && !Connecting && !Connected && _recovery is null && Forgetting is null;
    public bool Verifying => Connecting && Selected is not null;
    public bool Reviewing => Forgetting is not null;
    public bool CanCancel => SigningIn || !Busy && (Pairing || Connecting || Reviewing);
    public bool HasSyncedHosts => Profiles.Any(row => row.Host.Profile.LinkId is not null);
    public bool HasInvitation => _invitation is not null;
    public string InvitationKey => Fingerprint(_invitation?.Host.Fingerprint);
    public string InvitationAddresses => _invitation?.Direct ?? "";
    public bool NoViews => Views.Count == 0;
    public string Title => HasWorkspace ? Selected!.Name : Verifying ? "Waiting for approval" : Connecting ? "Connecting…"
        : Reviewing ? "Forget this Host?" : Pairing ? PairingHere ? "Pair on this device" : "Pair a device"
        : SigningIn ? "Sign in with Hub" : "Sunder";

    internal static string Fingerprint(string? key)
        => key is null ? "" : string.Join(" ", Enumerable.Range(0, 8).Select(i => key.Substring(i * 8, 8)));

    // A QR launch pre-fills only the intended peer. Never bind the URL to a
    // control or contact a Host until the user explicitly requests pairing.
    internal void OfferInvitation(string link)
    {
        if (_disposed || Busy || StorageUnavailable || !Choosing) return;
        CompanionInvitation invitation;
        try { invitation = CompanionInvitation.ParseLink(link); }
        catch (InvalidDataException)
        {
            Notice = "Invalid pairing link. Request a new link from the Host.";
            return;
        }
        ReviewInvitation(invitation);
    }

    private void ReviewInvitation(CompanionInvitation invitation)
    {
        if (Profiles.Any(p => p.Host.Profile.Host.Id == invitation.Host.Id))
        {
            invitation.Dispose();
            Notice = "This Host is already saved. Connect from Devices.";
            return;
        }
        Add();
        if (!Pairing)
        {
            invitation.Dispose();
            return;
        }
        _invitation = invitation;
        _expiry = new();
        OnPropertyChanged(nameof(HasInvitation));
        OnPropertyChanged(nameof(InvitationKey));
        OnPropertyChanged(nameof(InvitationAddresses));
        _ = ExpireAsync(_expiry.Token);
    }

    private async Task ExpireAsync(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (!token.IsCancellationRequested) await LeaveAsync("The invitation expired. Request a new one from the Host.");
    }

    private CompanionInvitation? TakeInvitation()
    {
        var result = _invitation;
        if (result is null) return null;
        _invitation = null;
        _expiry!.Cancel();
        _expiry.Dispose();
        _expiry = null;
        OnPropertyChanged(nameof(HasInvitation));
        OnPropertyChanged(nameof(InvitationKey));
        OnPropertyChanged(nameof(InvitationAddresses));
        return result;
    }

    // Load only local metadata. Presence checks belong to the visible device picker.
    internal async Task RefreshAsync()
    {
        if (_disposed || Busy || !Choosing) return;
        Busy = true;
        try
        {
            await DrainDeviceChecksAsync(_lifetime.Token);
            if (_disposed) return;
            // Another tab can remove a profile while storage is returning
            // the previous snapshot. Never publish or probe the stale list.
            RememberedHost[] profiles;
            long revision;
            do
            {
                revision = _profileRevision;
                profiles = await companions.ListAsync(_lifetime.Token);
                if (_disposed) return;
            } while (revision != _profileRevision);
            if (StorageUnavailable) Notice = "";
            StorageUnavailable = false;
            _downloads.Retain(profiles.ToHashSet());
            SetInventory(profiles);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            SetInventory([]);
            StorageUnavailable = true;
            Notice = "Check private app storage, then refresh Devices to load saved Hosts.";
        }
        finally { Busy = false; }
    }

    private void SetInventory(RememberedHost[] saved)
    {
        _inventory = saved;
        Profiles = RememberedHost.Preferred(saved).Select(SavedRow).ToArray();
    }

    [RelayCommand]
    internal void Add() => AddDevice(false);

    private void AddDevice(bool local)
    {
        if (_disposed || Busy || StorageUnavailable || !Choosing) return;
        if (_inventory.Length >= RememberedHost.Capacity)
        {
            Notice = "Forget a saved Host before adding another one.";
            return;
        }
        Notice = "";
        PairingHere = local;
        Pairing = true;
        Changed();
    }

    [RelayCommand]
    internal void ReviewForget(ProfileRow profile)
    {
        if (_disposed || Busy || !Choosing || !Profiles.Contains(profile)) return;
        Notice = "";
        Forgetting = profile;
        Changed();
    }

    [RelayCommand]
    internal async Task ForgetAsync()
    {
        if (_disposed || Busy || Forgetting is not { } row) return;
        Busy = true;
        try
        {
            await DrainDeviceChecksAsync(_lifetime.Token);
            if (_disposed) return;
            await companions.ForgetAsync(row.Host, _lifetime.Token);
            _downloads.Forget(row.Host.Profile.DeviceId);
            ForgetLayout(row.Host.Profile.DeviceId);
            Notice = row.Host.Profile.LinkId is null ? "Forgot this Host. To revoke access, remove this device on the Host."
                : "Forgot this Host. To revoke access across linked Hosts, remove this device in Hub.";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            Notice = "Could not confirm removal from this device. Check the key store and revoke access on the Host.";
        }
        finally
        {
            Forgetting = null;
            Busy = false;
            Changed();
        }
        await RefreshAsync();
    }

    [RelayCommand]
    internal async Task PairAsync()
    {
        if (_disposed || !Pairing || Busy) return;
        var name = HostName.Trim();
        var device = string.IsNullOrWhiteSpace(DeviceName) ? ClientName : DeviceName.Trim();
        if (name.Length > 0 && !CompanionHost.ValidName(name) || !CompanionHost.ValidName(device))
        {
            Notice = "Use 1–64 letters, numbers, spaces or simple punctuation for each name.";
            return;
        }
        CompanionInvitation invitation;
        try { invitation = TakeInvitation() ?? CompanionInvitation.ParseLink(Link.Trim()); }
        catch (InvalidDataException)
        {
            Notice = "Paste the full private link from Remote access on the Host.";
            return;
        }
        finally { Link = ""; }
        using (invitation)
        {
            if (name.Length == 0) name = $"Host {invitation.Host.Id.ToString("N")[..6]}";
            DeviceName = device;
            if (Profiles.Any(p => p.Host.Profile.Host.Id == invitation.Host.Id))
            {
                Notice = "This Host is already saved. Connect to it or forget the previous pairing first.";
                return;
            }
            var attempt = Begin(PairingHere, invitation.Direct);
            void Staged(RememberedHost profile) => Dispatcher.UIThread.Post(() =>
            {
                if (_selection != attempt || !Connecting) return;
                if (attempt.RemovedBeforeEnrollment?.Contains(profile.Profile.DeviceId) == true)
                {
                    _ = LeaveAsync(ForgottenPairing);
                    return;
                }
                attempt.Enrollment = profile.Profile.DeviceId;
                Selected = new(profile, attempt.Local);
                Changed();
            });
            await OpenAsync(attempt, token => Route(attempt.Local).PairAsync(invitation, name, device, Staged, token));
        }
    }

    [RelayCommand]
    internal Task ConnectAsync(ProfileRow profile) => ConnectSavedAsync(profile, profile.Local);

    private async Task ConnectSavedAsync(ProfileRow profile, bool local)
    {
        if (_disposed || Busy || !Choosing || !Profiles.Contains(profile)) return;
        var attempt = Begin(local, profile.Host.Profile.Direct);
        attempt.Enrollment = profile.Host.Profile.DeviceId;
        await OpenAsync(attempt, token => Route(local).ConnectAsync(profile.Host, token));
    }

    private Selection Begin(bool local, string? direct = null, bool workspace = false)
    {
        var attempt = _selection = new Selection { Local = local, Workspace = workspace, RequiresInternet = !local && direct is null };
        Notice = "";
        Pairing = false;
        Connecting = true;
        Changed();
        return attempt;
    }

    private async Task OpenAsync(Selection attempt, Func<CancellationToken, Task<IRemoteSession>> open)
    {
        var token = attempt.Stop.Token;
        try
        {
            await DrainDeviceChecksAsync(token);
            if (_selection != attempt) return;
            var connection = await open(token);
            if (_selection != attempt)
            {
                await connection.DisposeAsync();
                return;
            }
            attempt.Connection = connection;
            // A fast approval can finish before the staged UI notification.
            attempt.Enrollment = connection.Host.Profile.DeviceId;
            if (attempt.RemovedBeforeEnrollment?.Contains(connection.Host.Profile.DeviceId) == true)
            {
                await LeaveAsync(ForgottenPairing);
                return;
            }
            attempt.RemovedBeforeEnrollment = null;
            var initial = await connection.ReadAsync(token);
            if (_selection != attempt) return;
            var packages = await connection.ReadPackagesAsync(initial.RuntimeInstanceId, 0, token);
            if (_selection != attempt) return;
            await RememberRouteAsync(attempt, connection.Host);
            if (_selection != attempt) return;
            Activate(attempt, initial, packages, restoreLayout: false);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await ConnectionLostAsync(attempt, error);
        }
    }

    private void Activate(Selection attempt, RuntimeShellNavigationSnapshot initial, RuntimeCompanionPackagePage packages,
        bool restoreLayout)
    {
        var connection = attempt.Connection!;
        var token = attempt.Stop.Token;
        Selected = new(connection.Host, attempt.Local);
        void Scroll(bool stacks)
        {
            if (_selection == attempt && ShowHome && (stacks ? OnStacks : OnPackages)) HomeScrollRequested?.Invoke();
        }
        var previousMarket = restoreLayout && (ShowingPackages || OnStacks) ? Market : null;
        PackagesMarket = new(connection, initial.RuntimeInstanceId, false, token, () => Scroll(false), layout);
        StacksMarket = new(connection, initial.RuntimeInstanceId, true, token, () => Scroll(true));
        Apply(attempt, initial);
        ApplyPackages(attempt, packages, 0);
        Connecting = false;
        Connected = true;
        Changed();
        if (restoreLayout) RefreshMenu(attempt);
        else EnterLayout();
        if (previousMarket is not null) Market?.RestoreBrowse(previousMarket);
        attempt.PageObservation = ObservePackagesAsync(attempt, connection);
        if (_selection == attempt) _ = ObserveAsync(attempt, connection, token);
    }

    private async Task ObserveAsync(Selection attempt, IRemoteSession connection, CancellationToken token)
    {
        try
        {
            while (_selection == attempt)
            {
                var snapshot = await connection.WaitAsync(attempt.Current!, token);
                if (_selection == attempt) Apply(attempt, snapshot);
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await ConnectionLostAsync(attempt, error);
        }
    }

    // Only focus a view in this very snapshot. IDs are selection hints and
    // never activate a package, load an assembly or resolve a local path.
    [RelayCommand]
    internal async Task FocusAsync(ViewRow view)
    {
        if (_selection is not { Current: { } current, Connection: { } connection } attempt
            || ShowHome || Editing || !Views.Contains(view) || view.Primary) return;
        attempt.Link?.Stop.Cancel();
        await CommitNavigationAsync(attempt, connection, current, current.Navigation with { PrimaryViewId = view.Name });
    }

    private async Task CommitNavigationAsync(Selection attempt, IRemoteSession connection,
        RuntimeShellNavigationSnapshot current, RuntimeShellNavigation navigation, Guid? mutationId = null)
    {
        ClearLastFrames();
        Editing = true;
        Notice = "";
        var token = attempt.Stop.Token;
        var edit = new RuntimeShellNavigationUpdate(current.RuntimeInstanceId, current.Revision,
            mutationId ?? Guid.NewGuid(), navigation);
        try
        {
            RuntimeShellNavigationSnapshot next;
            try { next = (await connection.UpdateAsync(edit, token)).Current; }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                if (_selection != attempt) return;
                // The edit may already be committed. Never replay the write.
                next = await connection.ReadAsync(token);
                if (_selection != attempt) return;
                Notice = "The selection may have changed on another device. Showing the latest Host state.";
            }
            if (_selection == attempt) Apply(attempt, next);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await ConnectionLostAsync(attempt, error);
        }
        finally { if (_selection == attempt) Editing = false; }
    }

    private void Apply(Selection attempt, RuntimeShellNavigationSnapshot snapshot)
    {
        if (attempt.Current is { } prior)
        {
            if (snapshot.RuntimeInstanceId != prior.RuntimeInstanceId) throw new InvalidDataException();
            // Observation and the edit receipt can arrive in either order.
            if (snapshot.Revision < prior.Revision) return;
            if (snapshot.Revision == prior.Revision)
            {
                if (snapshot.Navigation != prior.Navigation || snapshot.LastMutationId != prior.LastMutationId)
                    throw new InvalidDataException();
                if (snapshot.SequenceId > prior.SequenceId) attempt.Current = snapshot;
                return;
            }
        }
        var previousPrimary = Views.FirstOrDefault(row => row.Primary);
        attempt.Current = snapshot;
        // A heartbeat can advance the event cursor. A new selection, even
        // one back to the same pane, ends the previous editor's handoff.
        if (_capturedLayout is { } captured && (snapshot.Revision != captured.Revision
            || snapshot.LastMutationId != captured.LastMutationId || snapshot.Navigation != captured.Navigation))
            ClearLastFrames();
        if (attempt.Link is { } link && snapshot.LastMutationId != link.MutationId) link.Stop.Cancel();
        var nav = snapshot.Navigation;
        if (_opening is { View.ShowInHotbar: true } opening && !IsFocused(opening, nav))
        {
            Notice = "The selection changed on another device.";
            _ = CloseViewAsync();
        }
        var rows = new List<ViewRow>(5);
        void AddView(string panel, RuntimeShellView? view)
        {
            if (view is not null) rows.Add(new(panel, view,
                string.Equals(nav.PrimaryViewId, view.ViewId, StringComparison.OrdinalIgnoreCase)));
        }
        AddView("Left", nav.LeftTop);
        AddView("Middle", nav.Middle);
        AddView("Right", nav.RightTop);
        AddView("Lower left", nav.LeftBottom);
        AddView("Lower right", nav.RightBottom);
        Views = rows;
        if (WideConnected) SyncWorkspace();
        else if (_panes.Count != 0 && PrimaryPane() is null) _ = ClearWorkspaceAsync();
        var nextPrimary = rows.FirstOrDefault(row => row.Primary);
        if (CompactConnected && (previousPrimary?.Name != nextPrimary?.Name || previousPrimary?.Package != nextPrimary?.Package))
            FollowPrimary();
    }

    private string Reason(Exception error) => error switch
    {
        RemoteRuntimeOfflineException { StoppedAt: not null } when InstalledDesktop => "The local Runtime is stopped.",
        RemoteRuntimeOfflineException when InstalledDesktop => "The local Runtime isn’t ready yet.",
        RemoteRuntimeOfflineException => "Host authenticated. Start the Runtime on that computer, then reconnect.",
        CompanionRequestException { Code: CompanionMessage.Stale } => "The Runtime restarted. Reconnect to refresh the selection.",
        CompanionRequestException { Code: CompanionMessage.Unsupported } => "Update this Host to share views and installed packages.",
        _ when Profiles.Any(row => row.Host.Profile.LinkId is not null && row.Host.Profile.DeviceId == _selection?.Enrollment)
            => "Check remote access on the Host and your connection. If your Hub session expired, sign in with Hub again.",
        _ when _selection?.Connection?.Host.Workspace == true => WorkspaceHelp,
        _ when _selection?.Local == true && !Verifying => LocalUnavailable,
        _ when Connected => "Connection lost. Check remote access on the Host, then reconnect.",
        _ when Verifying => "Approval was interrupted. If the Host approved this device, connect using its saved entry.",
        _ => "Unable to connect. Check the Host, your key store and the network. For a new pairing, use a fresh link.",
    };

    [RelayCommand]
    internal Task BackAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (!Busy) return LeaveAsync("");
        // Stop before enrolling if only the inventory was sent. Once submitted,
        // the result may be uncertain; let the original operation reconcile it.
        _signIn?.Cancel();
        return Task.CompletedTask;
    }

    internal async Task SuspendAsync()
    {
        SetChooserActive(false);
        _scan?.Cancel();
        Link = "";
        if (Busy) _signIn?.Cancel();
        if (_disposed || Busy) return;
        if (Choosing)
        {
            CloseDevices();
            await StopCheckingAsync();
        }
        else await LeaveAsync(Connected || Connecting ? "Connection closed. Reconnect to refresh the Host state." : "");
    }

    private const string ForgottenPairing = "Another tab forgot this Host. Pair again to reconnect.";

    internal Task ProfileRemovedAsync(string enrollment)
    {
        if (_disposed || !Guid.TryParseExact(enrollment, "D", out var removed) || removed == Guid.Empty) return Task.CompletedTask;
        ++_profileRevision;
        _scan?.Cancel();
        _downloads.Forget(removed);
        ForgetLayout(removed);
        if (SigningIn && Busy) _signIn?.Cancel();
        if (Busy) return Task.CompletedTask;
        if (SigningIn)
        {
            if (!Connected) return LeaveAsync("Saved Hosts changed in another tab. Sign in again.");
            CancelSignIn();
            Notice = "Saved Hosts changed in another tab. Sign in again.";
        }
        if (Choosing && Picker is null) return RefreshAsync();
        if (_selection is { Enrollment: null } pending)
        {
            var removals = pending.RemovedBeforeEnrollment ??= [];
            if (removals.Add(removed) && removals.Count > RememberedHost.Capacity)
                return LeaveAsync("Saved Hosts changed in another tab. Reconnect to refresh the list.");
        }
        var current = _selection?.Enrollment ?? _recovery?.Host?.Profile.DeviceId ?? Forgetting?.Host.Profile.DeviceId;
        if (current != removed)
        {
            // The next Hub sign-in compares this inventory with private storage.
            // Drop the removed enrollment even when the picker is closed.
            SetInventory(_inventory.Where(h => h.Profile.DeviceId != removed).ToArray());
            if (Picker?.Detail?.Host?.Profile.DeviceId == removed) CloseDevices();
            else if (Picker is { } picker) _checkingDevices = picker.SetActive(_chooserActive);
            return Task.CompletedTask;
        }
        return LeaveAsync(Selected?.Host.Profile.LinkId is not null || Forgetting?.Host.Profile.LinkId is not null
            ? "Another tab forgot this Host. Sign in with Hub to restore access."
            : ForgottenPairing);
    }

    private string? UnconfirmedChange() => PackagesMarket?.Applying == true
        ? "A package change may have been applied. Check Installed when you reconnect."
        : StacksMarket?.Applying == true
            ? "A Stack change may have been applied. Check the Host library and packages when you reconnect."
            : FieldPage?.Applying == true ? "A setting may have changed. Check it when you reconnect." : null;

    private async Task LeaveAsync(string message, CancellationTokenSource? completingScan = null)
    {
        if (_scan != completingScan) _scan?.Cancel();
        ClearSignIn();
        var previous = _selection;
        var recovery = _recovery;
        _recovery = null;
        recovery?.Pending?.Cancel();
        message = UnconfirmedChange() ?? message;
        StacksMarket?.ClearInputs();
        _selection = null;
        var cancelling = previous?.Stop.CancelAsync();
        PackagesMarket?.ShowIcons(null);
        PackagesMarket = StacksMarket = null;
        Busy = true;
        var documents = RetireDocumentsAsync();
        var panes = ClearWorkspaceAsync();
        ResetLayout(previous);
        await CloseViewAsync();
        await Task.WhenAll(panes, documents);
        TakeInvitation()?.Dispose();
        Link = "";
        HostName = "";
        DeviceName = "";
        Pairing = Connecting = Connected = Editing = false;
        PairingHere = false;
        Forgetting = Selected = null;
        Views = [];
        Catalog = null;
        ShowingPackages = ChangingPage = false;
        Notice = message;
        Changed();
        if (previous is not null)
        {
            try
            {
                await cancelling!;
                if (previous.Connection is { } connection) await connection.DisposeAsync();
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                Notice = "Connection closed. Check the Host before trying again.";
            }
            finally { previous.Stop.Dispose(); }
        }
        Busy = false;
        if (!_disposed && previous?.Workspace != true && recovery?.Workspace != true) await RefreshAsync();
    }

    private void Changed()
    {
        if (!Choosing && !HasWorkspace)
        {
            CloseDevices();
            _scan?.Cancel();
        }
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Choosing));
        OnPropertyChanged(nameof(ShowStandard));
        ConnectionChanged();
        OnPropertyChanged(nameof(Verifying));
        OnPropertyChanged(nameof(Reviewing));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(SigningIn));
        OnPropertyChanged(nameof(CanReopenHub));
        OnPropertyChanged(nameof(HubPrompt));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _lifetime.CancelAsync();
        await LeaveAsync("");
        await StopCheckingAsync();
        _lifetime.Dispose();
    }
}
