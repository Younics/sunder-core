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
    public string HubAction => HasSyncedHosts ? "Refresh linked Hosts" : "Sign in with Hub";
    public string HubDescription => HasSyncedHosts
        ? "Your linked Hosts are saved here. Refresh to add new Hosts or renew access."
        : "Sign in to see the Hosts linked to your account.";
    public string HubPrompt => _exchanging ? "Loading your Hosts…" : OperatingSystem.IsBrowser()
        ? "Finish signing in on the Hub tab. Your linked Hosts will appear automatically."
        : "Complete sign-in in your browser. Your linked Hosts will appear automatically.";
    private static string ClientName => OperatingSystem.IsBrowser() ? "Browser" : "Desktop";

    [RelayCommand]
    internal async Task SignInAsync()
    {
        var session = _selection;
        if (_disposed || Busy || SigningIn || StorageUnavailable || account is null || Authenticate is null
            || !Choosing && !(Connected && OnProfile && ShowHome)) return;
        using var challenge = new HubChallenge("device");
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
            var (synced, guests) = await account.SyncAsync(ClientName, response.Approval, challenge, current, stop.Token);
            if (session is not null)
            {
                var saved = await companions.ListAsync(stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                if (_disposed || _challenge != challenge || _selection != session) return;
                Profiles = saved.Select(h => new ProfileRow(h)).ToArray();
            }
            result = (synced, guests) switch
            {
                (0, 0) => "No Hosts linked. On your computer, open Devices → Remote access → Link to Hub.",
                (0, _) => "Your linked Hosts are already saved on this device.",
                _ when session is not null => "Linked Hosts updated. Open Devices to switch.",
                _ => "Signed in. Choose a Host to connect.",
            };
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            result = challenge.Expired && !_exchanging ? "Sign-in expired. Try again."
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

    partial void OnDestinationChanged(string value)
    {
        if (value != "profile" && SigningIn && Connected) CancelSignIn();
        if (value != "stacks") StacksMarket?.ClearInputs();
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
