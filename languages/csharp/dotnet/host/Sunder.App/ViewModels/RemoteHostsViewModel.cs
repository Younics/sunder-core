using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

// Dispatcher-owned. Even two connections to the same enrollment and Runtime
// have distinct lifetimes. No late response can take over a newer selection.
internal sealed partial class RemoteHostsViewModel(IDesktopCompanions companions) : ViewModelBase, IAsyncDisposable
{
    private sealed class Selection
    {
        internal readonly CancellationTokenSource Stop = new();
        internal IRemoteDesktop? Connection;
        internal RuntimeShellNavigationSnapshot? Current;
    }

    private readonly CancellationTokenSource _lifetime = new();
    private Selection? _selection;
    private bool _disposed;

    public sealed class ProfileRow(RememberedHost host)
    {
        internal RememberedHost Host => host;
        public string Name => Host.Name;
        public string HostKey => CompanionAccessViewModel.Fingerprint(Host.Profile.Host.Fingerprint);
        public string DeviceKey => CompanionAccessViewModel.Fingerprint(Host.DeviceFingerprint);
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
    [ObservableProperty] private IReadOnlyList<ProfileRow> _profiles = [];
    [ObservableProperty] private ProfileRow? _selected;
    [ObservableProperty] private ProfileRow? _forgetting;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _editing;
    [ObservableProperty] private bool _pairing;
    [ObservableProperty] private bool _connecting;
    [ObservableProperty] private bool _connected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoViews))] private IReadOnlyList<ViewRow> _views = [];

    public bool Choosing => !Pairing && !Connecting && !Connected && Forgetting is null;
    public bool Verifying => Connecting && Selected is not null;
    public bool Reviewing => Forgetting is not null;
    public bool CanCancel => Pairing || Connecting || Reviewing;
    public bool NoViews => Views.Count == 0;
    public string Title => Connected ? Selected!.Name : Verifying ? "Compare fingerprints" : Connecting ? "Connecting…"
        : Reviewing ? "Forget this Host?" : Pairing ? "Pair with a Host" : "Remote Hosts";
    public string ProfileLabel => Profiles.Count == 0 ? "No Hosts saved on this device" : "Saved on this device";

    internal void ReportLaunch(AppLaunchRequest request)
    {
        if (request.Kind != AppLaunchRequestKind.None)
            Notice = "Package and stack links require local mode. Nothing was opened.";
    }

    [RelayCommand]
    internal async Task RefreshAsync()
    {
        if (_disposed || Busy || !Choosing) return;
        Busy = true;
        try
        {
            var profiles = await companions.ListAsync(_lifetime.Token);
            if (_disposed) return;
            Profiles = profiles.Select(h => new ProfileRow(h)).ToArray();
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            Profiles = [];
            Notice = "Unable to read saved Hosts. Check this device’s private app storage.";
        }
        finally
        {
            Busy = false;
            OnPropertyChanged(nameof(ProfileLabel));
        }
    }

    [RelayCommand]
    internal void Add()
    {
        if (_disposed || Busy || !Choosing) return;
        if (Profiles.Count >= 32)
        {
            Notice = "Forget a saved Host before adding another one.";
            return;
        }
        Notice = "";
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
            await companions.ForgetAsync(row.Host, _lifetime.Token);
            Notice = "Forgot this Host. To revoke access, remove this device on the Host.";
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
        var device = DeviceName.Trim();
        if (!CompanionHost.ValidName(name) || !CompanionHost.ValidName(device))
        {
            Notice = "Use 1–64 letters, numbers, spaces or simple punctuation for each name.";
            return;
        }
        CompanionInvitation invitation;
        try { invitation = CompanionInvitation.ParseLink(Link.Trim()); }
        catch (InvalidDataException)
        {
            Notice = "Paste the full private link from Remote access on the other computer.";
            return;
        }
        finally { Link = ""; }
        using (invitation)
        {
            if (Profiles.Any(p => p.Host.Profile.Host.Id == invitation.Host.Id))
            {
                Notice = "This Host is already saved. Connect to it or forget the previous pairing first.";
                return;
            }
            var attempt = Begin();
            void Staged(RememberedHost profile) => Dispatcher.UIThread.Post(() =>
            {
                if (_selection != attempt || !Connecting) return;
                Selected = new(profile);
                Changed();
            });
            await OpenAsync(attempt, token => companions.PairAsync(invitation, name, device, Staged, token));
        }
    }

    [RelayCommand]
    internal async Task ConnectAsync(ProfileRow profile)
    {
        if (_disposed || Busy || !Choosing || !Profiles.Contains(profile)) return;
        var attempt = Begin();
        await OpenAsync(attempt, token => companions.ConnectAsync(profile.Host, token));
    }

    private Selection Begin()
    {
        Notice = "";
        Pairing = false;
        Connecting = true;
        Changed();
        return _selection = new Selection();
    }

    private async Task OpenAsync(Selection attempt, Func<CancellationToken, Task<IRemoteDesktop>> open)
    {
        var token = attempt.Stop.Token;
        try
        {
            var connection = await open(token);
            if (_selection != attempt)
            {
                await connection.DisposeAsync();
                return;
            }
            attempt.Connection = connection;
            var initial = await connection.ReadAsync(token);
            if (_selection != attempt) return;
            Selected = new(connection.Host);
            Apply(attempt, initial);
            Connecting = false;
            Connected = true;
            Changed();
            _ = ObserveAsync(attempt, connection, token);
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (_selection == attempt) await LeaveAsync(Reason(error));
        }
    }

    private async Task ObserveAsync(Selection attempt, IRemoteDesktop connection, CancellationToken token)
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
            if (_selection == attempt) await LeaveAsync(Reason(error));
        }
    }

    // Only focus a view in this very snapshot. IDs are selection hints and
    // never activate a package, load an assembly or resolve a local path.
    [RelayCommand]
    internal async Task FocusAsync(ViewRow view)
    {
        if (_selection is not { Current: { } current, Connection: { } connection } attempt
            || Editing || !Views.Contains(view) || view.Primary) return;
        Editing = true;
        Notice = "";
        var token = attempt.Stop.Token;
        var edit = new RuntimeShellNavigationUpdate(current.RuntimeInstanceId, current.Revision,
            Guid.NewGuid(), current.Navigation with { PrimaryViewId = view.Name });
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
            if (_selection == attempt) await LeaveAsync(Reason(error));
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
        attempt.Current = snapshot;
        var nav = snapshot.Navigation;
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
    }

    private string Reason(Exception error) => error switch
    {
        RemoteRuntimeOfflineException => "Host authenticated. Start the Runtime on that computer, then reconnect.",
        CompanionRequestException { Code: CompanionMessage.Stale } => "The Runtime restarted. Reconnect to refresh the selection.",
        CompanionRequestException { Code: CompanionMessage.Unsupported } => "Update this Host to share its shell selection.",
        _ when Connected => "Connection lost. Check remote access on the Host, then reconnect.",
        _ when Verifying => "Approval was interrupted. If the Host approved this device, connect using its saved entry.",
        _ => "Unable to connect. Check the Host, your key store and the network. For a new pairing, use a fresh link.",
    };

    [RelayCommand]
    internal Task BackAsync() => _disposed || Busy ? Task.CompletedTask : LeaveAsync("");

    private async Task LeaveAsync(string message)
    {
        var previous = _selection;
        _selection = null;
        Busy = true;
        Link = "";
        HostName = "";
        DeviceName = "";
        Pairing = Connecting = Connected = Editing = false;
        Forgetting = Selected = null;
        Views = [];
        Notice = message;
        Changed();
        if (previous is not null)
        {
            try
            {
                await previous.Stop.CancelAsync();
                if (previous.Connection is { } connection) await connection.DisposeAsync();
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                Notice = "Connection closed. Check the Host before trying again.";
            }
            finally { previous.Stop.Dispose(); }
        }
        Busy = false;
        if (!_disposed) await RefreshAsync();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Choosing));
        OnPropertyChanged(nameof(Verifying));
        OnPropertyChanged(nameof(Reviewing));
        OnPropertyChanged(nameof(CanCancel));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _lifetime.CancelAsync();
        await LeaveAsync("");
        _lifetime.Dispose();
    }
}
