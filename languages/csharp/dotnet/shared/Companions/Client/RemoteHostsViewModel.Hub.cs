using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;

namespace Sunder.App.ViewModels;

internal sealed partial class RemoteHostsViewModel
{
    private HubChallenge? _challenge;
    private CancellationTokenSource? _signIn;
    private bool _exchanging;
    internal Func<Uri, Task<bool>>? LaunchHub { get; set; }
    internal Func<HubChallenge, CancellationToken, Task<HubReturn>>? Authenticate { get; set; }
    public bool HubAvailable => account is not null;
    public bool SigningIn => _challenge is not null;
    public bool CanReopenHub => OperatingSystem.IsBrowser() && SigningIn && !_exchanging;
    public bool HasGuestPairings => Selected?.Host.Profile is { LinkId: null } || Profiles.Any(row => row.Host.Profile.LinkId is null);
    public string HubAction => HasSyncedHosts ? "Refresh linked Hosts" : "Connect linked Hosts";
    public string HubDescription => HasSyncedHosts
        ? "Refresh to add new linked Hosts or renew access. Guest pairings stay separate."
        : "Authorize this device to connect to Hosts you’ve linked to Hub. Requires two-factor authentication.";
    public string PairingsDescription => "Pairings stay local, even when signed in. Sync once to save names and public fingerprints of confirmed guest Hosts in Hub. Requires two-factor authentication and grants no access.";
    private bool SyncingPairings => _challenge?.Purpose == "pairings";
    public string HubPrompt => SyncingPairings
        ? _exchanging ? "Saving your device list…" : "Confirm Sync devices in Hub. If prompted, set up an authenticator app first."
        : _exchanging ? "Loading your Hosts…" : "Authorize this device in Hub to connect to your linked Hosts.";
    private static string ClientName => OperatingSystem.IsBrowser() ? "Browser" : "Desktop";

    [RelayCommand]
    internal Task ConnectLinkedHostsAsync() => RequestHubAsync(savePairings: false);

    [RelayCommand]
    internal Task SyncDevicesAsync() => RequestHubAsync(savePairings: true);

    private async Task RequestHubAsync(bool savePairings)
    {
        var session = _selection;
        if (_disposed || Busy || SigningIn || StorageUnavailable || account is null || Authenticate is null
            || savePairings && !HasGuestPairings || !Choosing && !(Connected && OnProfile && ShowHome)) return;
        using var challenge = new HubChallenge(savePairings ? "pairings" : "device");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        stop.CancelAfter(HubChallenge.Lifetime);
        _challenge = challenge;
        _signIn = stop;
        // Pairing opens a session before the chooser has reloaded its list.
        var expected = Profiles.Select(row => row.Host).ToHashSet();
        if (session?.Connection is { } active) expected.Add(active.Host);
        Notice = "";
        Changed();
        string result;
        try
        {
            _ = CompanionOrigin.Current;
            var response = await Authenticate(challenge, stop.Token);
            if (_disposed || _challenge != challenge) return;
            stop.Token.ThrowIfCancellationRequested();
            if (response.Account is not null || challenge.Expired) throw CompanionHub.Invalid();
            _exchanging = true;
            if (session is null) Busy = true;
            OnPropertyChanged(nameof(CanReopenHub));
            OnPropertyChanged(nameof(HubPrompt));
            await DrainDeviceChecksAsync(stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            var current = await companions.ListAsync(stop.Token);
            if (current.Length != expected.Count || !expected.SetEquals(current)) throw CompanionHub.Invalid();
            stop.Token.ThrowIfCancellationRequested();
            if (savePairings)
            {
                var confirmed = await companions.ConfirmedGuestsAsync(current, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                if (confirmed.Any(h => !expected.Contains(h) || h.Profile.LinkId is not null)) throw CompanionHub.Invalid();
                if (confirmed.Length == 0) result = "No confirmed pairings to sync. Connect to a guest Host first.";
                else
                {
                    await account.SavePairingsAsync(response, challenge, confirmed, stop.Token);
                    result = confirmed.Length == current.Count(h => h.Profile.LinkId is null)
                        ? "Device list saved in Hub. Guest access is unchanged."
                        : "Confirmed pairings saved in Hub. Connect to any unconfirmed Hosts before syncing them.";
                }
            }
            else
            {
                var (synced, guests) = await account.SyncAsync(ClientName, response.Approval, challenge, current, stop.Token);
                if (session is not null)
                {
                    var saved = await companions.ListAsync(stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                    if (_disposed || _challenge != challenge || _selection != session) return;
                    Profiles = saved.Select(SavedRow).ToArray();
                }
                result = (synced, guests) switch
                {
                    (0, 0) => "No Hosts linked. On your computer, open Devices → Remote access → Link to Hub.",
                    (0, _) => "Your linked Hosts are already saved on this device.",
                    _ when session is not null => "Linked Hosts updated. Open Devices to switch.",
                    _ => "Device authorized. Choose a Host to connect.",
                };
            }
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            result = savePairings ? _exchanging ? "Couldn’t confirm the sync. Check saved pairings in Hub before trying again."
                    : "Sync didn’t finish. Your local pairings are unchanged."
                : challenge.Expired && !_exchanging ? "Sign-in expired. Try again."
                : _exchanging && HasSyncedHosts ? "Couldn’t refresh access. Check devices in Hub. Forget any revoked Hosts here before signing in again."
                : _exchanging ? "Couldn’t confirm access. Check your devices in Hub before signing in again."
                : "Couldn’t finish signing in. Check your browser and try again.";
        }
        if (_disposed || _challenge != challenge || _selection != session) return;
        if (session is null) await LeaveAsync(result);
        else
        {
            ClearSignIn();
            Notice = result;
            Changed();
        }
    }

    [RelayCommand]
    internal async Task OpenHubAsync()
    {
        if (_disposed || Busy || !HubAvailable || !(CanReopenHub || Choosing || Connected && OnProfile && !SigningIn)) return;
        var current = _challenge;
        try
        {
            if (LaunchHub is not null && await LaunchHub(current?.Address ?? HubChallenge.Management)) return;
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        if (!_disposed && current == _challenge) Notice = "Couldn’t open Hub. Check your browser settings.";
    }

    [RelayCommand]
    internal void CancelSignIn()
    {
        if (!Connected || !SigningIn) return;
        if (_exchanging) _signIn?.Cancel();
        else
        {
            ClearSignIn();
            Changed();
        }
    }

    private void ClearSignIn()
    {
        var stop = _signIn;
        _signIn = null;
        _exchanging = false;
        _challenge?.Dispose();
        _challenge = null;
        stop?.Cancel();
    }
}
