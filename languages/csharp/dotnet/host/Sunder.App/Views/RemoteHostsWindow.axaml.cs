using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Sunder.App.Services;
using Sunder.App.ViewModels;
using Sunder.Companions;

namespace Sunder.App.Views;

public partial class RemoteHostsWindow : Window
{
    public RemoteHostsWindow()
    {
        InitializeComponent();
        HostsView.SetWindowButtons(new Controls.WindowChromeControls { Margin = new Thickness(8, 0, 12, 0) });
        HostsView.SetWideButtons(new Controls.WindowChromeControls());
    }

    internal RemoteHostsWindow(RemoteHostsViewModel hosts, Guid? ticket = null) : this()
    {
        hosts.SwitchToLocal = () => ChangeModeAsync(this, remote: false);
        hosts.LaunchHub = uri => Launcher.LaunchUriAsync(uri);
        hosts.Authenticate = (challenge, token) => NativeHubSignIn.ReceiveAsync(challenge, uri => Launcher.LaunchUriAsync(uri), token);
        DataContext = hosts;
        Opened += async (_, _) =>
        {
            await hosts.LoadProfilesAsync(checkAvailability: ticket is null);
            if (ticket is not { } id || !IsVisible || !hosts.Choosing || hosts.StorageUnavailable) return;
            ticket = null;
            try
            {
                var (target, add, signIn) = DesktopHostChoice.Consume(AppLocalState.RootPath, id, hosts.Profiles.Select(p => p.Host));
                if (signIn) { await hosts.ConnectLinkedHostsAsync(); return; }
                if (add) hosts.Add();
                else if (target is not null) { await hosts.ConnectAsync(hosts.Profiles.Single(p => p.Host == target)); return; }
                else hosts.Notice = "The saved pairing changed or the switch expired. Choose a device.";
            }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                hosts.Notice = "Couldn’t restore your selection. Check saved devices and try again.";
            }
            if (hosts.Choosing) hosts.CheckSavedHosts();
        };
    }

    private async void Local_OnClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is RemoteHostsViewModel { Choosing: true, Busy: false })
            await ChangeModeAsync(this, remote: false);
    }

    internal static async Task ChangeModeAsync(Window owner, bool remote, RememberedHost? target = null, bool add = false,
        bool signIn = false)
    {
        if (Application.Current is not App app) return;
        var confirmation = new RuntimeConfirmationViewModel(
            target is not null ? $"Switch to {target.Name}?" : remote ? "Switch to Remote Hosts?" : "Use the local Host?",
            "Sunder will restart Desktop and remember this choice for the next launch.",
            "Restart Desktop",
            remote ? ["Close local package views.", target is not null ? $"Connect to the saved pairing for {target.Name}."
                : add ? "Open the pairing form." : signIn ? "Open Hub to authorize this device for linked Hosts." : "Open the saved Hosts list."]
                : ["Open the local Desktop.", "Start or reconnect to this computer’s Host."],
            "Local and remote modes use separate Desktop processes so package permissions stay with their original Host.",
            Impact: remote ? "Save any unfinished edits first. Your local Host will keep running." : null);
        if (!await new RuntimeConfirmationWindow(confirmation).ShowDialog<bool>(owner) || !owner.IsVisible) return;
        try { Program.RestartSelection = DesktopHostChoice.Save(AppLocalState.RootPath, remote, target, add, signIn); }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            await new RuntimeConfirmationWindow(new RuntimeConfirmationViewModel(
                "Could not save the Host choice", "Check this device’s private app storage and try again.",
                "Restart Desktop", [], "To choose a mode for one launch, start Sunder with --local or --remote.",
                CanConfirm: false)).ShowDialog<bool>(owner);
            return;
        }
        app.RestartForHostChoice(remote);
    }
}
