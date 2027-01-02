using System.Runtime.InteropServices.JavaScript;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Sunder.App.Themes;
using Sunder.App.ViewModels;
using Sunder.App.Views;
using Sunder.Companions;

namespace Sunder.Browser;

public sealed partial class BrowserApp : Application
{
    private static RemoteHostsViewModel? _hosts;
    private static RemoteHostsView? _view;
    private static DesktopWorkspace? _desktop;

    [JSExport]
    internal static void DragDrawer(double distance, bool released) => _view?.DragDrawer(distance, released);

    [JSExport]
    internal static void ReduceMotion(bool reduced)
    {
        if (_hosts is not null) _hosts.SystemReduceMotion = reduced;
    }

    [JSImport("setLightTheme", "launch")]
    private static partial void SetLightTheme(bool light);

    private static async Task Main()
    {
        var port = DesktopPort();
        if (Origin() != (port == 0 ? CompanionOrigin.Current : CompanionHost.DesktopOrigin(port)))
            throw new InvalidDataException("Invalid companion origin.");
        if (port != 0) _desktop = new DesktopWorkspace(port, TakeInvitation());
        try { await StartAvaloniaAsync(); }
        catch
        {
            await Suspend();
            throw;
        }
    }

    private static Task StartAvaloniaAsync()
        => AppBuilder.Configure<BrowserApp>().WithInterFont()
            .StartBrowserAppAsync("sunder", new BrowserPlatformOptions
            {
                RegisterAvaloniaServiceWorker = false,
                // The package frame owns its own GPU context. Keep the shell's
                // navigation controls visible when that frame starts or resizes.
                RenderingMode = [BrowserRenderingMode.Software2D],
            });

    [JSImport("origin", "launch")]
    private static partial string Origin();

    [JSImport("desktopPort", "launch")]
    private static partial int DesktopPort();

    [JSImport("workspaceOpened", "launch")]
    private static partial void WorkspaceOpened(bool connected);

    [JSImport("takeInvitation", "launch")]
    private static partial string TakeInvitation();

    [JSImport("requestWorkspace", "launch")]
    private static partial void RequestWorkspace();

    [JSImport("chooserActive", "launch")]
    private static partial bool ChooserActive();

    [JSExport]
    internal static void SetChooserActive(bool active) => _hosts?.SetChooserActive(active);

    [JSImport("online", "launch")]
    private static partial bool Online();

    [JSExport]
    internal static Task NetworkChanged(bool online) => _hosts?.NetworkChangedAsync(online) ?? Task.CompletedTask;

    [JSImport("ready", "launch")]
    private static partial void Ready();

    [JSImport("openHub", "launch")]
    private static partial void OpenHub(string url);

    [JSImport("waitForHub", "launch")]
    private static partial Task<string> WaitForHub(string digest);

    [JSImport("stopHub", "launch")]
    private static partial void StopHub(string digest);

    private static async Task<HubReturn> SignInAsync(HubChallenge challenge, CancellationToken token)
    {
        try
        {
            var value = await WaitForHub(challenge.Digest).WaitAsync(token);
            return challenge.ReadReturn(value) ?? throw CompanionHub.Invalid();
        }
        finally { StopHub(challenge.Digest); }
    }

    [JSExport]
    internal static async Task Suspend()
    {
        if (_desktop is not null) await _desktop.AbandonOpeningAsync();
        if (_hosts is not null) await _hosts.SuspendAsync();
    }

    [JSExport]
    internal static Task ProfileRemoved(string enrollment)
        => _hosts?.ProfileRemovedAsync(enrollment) ?? Task.CompletedTask;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        new SunderThemeResources(this).Apply(SunderThemeDefinition.GraphiteDark);
        // Moving straight into an opaque frame can leave Avalonia hovering
        // the same button. Watch from the first move, including the show delay.
        InputElement.PointerMovedEvent.AddClassHandler<Button>((button, e) =>
        {
            if (e.Pointer.Type == PointerType.Touch || e.Pointer.Captured is not null ||
                !button.IsEffectivelyEnabled || ToolTip.GetTip(button) is null || !ToolTip.GetServiceEnabled(button)) return;
            var returning = _tipOwner == button;
            if (returning && !_overPackage) return;
            BeginHover(button);
            // The native service only starts a new timer when the owner changes.
            if (returning) ToolTip.SetIsOpen(button, true);
        });
        InputElement.PointerExitedEvent.AddClassHandler<Button>((button, _) => EndHover(button));
        InputElement.PointerPressedEvent.AddClassHandler<Button>((button, _) => EndHover(button), handledEventsToo: true);
        Control.UnloadedEvent.AddClassHandler<Button>((button, _) => EndHover(button));
        ToolTip.ToolTipOpeningEvent.AddClassHandler<Button>((button, e) =>
        {
            if (_overPackage && _tipOwner == button) e.Cancel = true;
            // Navigation can recreate the toolbar under a stationary pointer.
            // That button has an opening event without a preceding move.
            else if (_tipOwner != button && !e.Cancel) BeginHover(button);
        });
        Control.LoadedEvent.AddClassHandler<ToolTip>((tip, _) =>
        {
            _tip = tip;
            tip.LayoutUpdated += PositionTip;
            PositionTip(tip, EventArgs.Empty);
        });
        Control.UnloadedEvent.AddClassHandler<ToolTip>((tip, _) =>
        {
            tip.LayoutUpdated -= PositionTip;
            if (_tip != tip) return;
            _tip = null;
            _tipBounds = default;
            ToolTipBounds(0, 0, 0, 0);
        });
    }

    private ToolTip? _tip;
    private Rect _tipBounds;
    private static Button? _tipOwner;
    private static bool _overPackage;

    [JSImport("watchTip", "surface")]
    private static partial void WatchTip(bool active);

    private static void BeginHover(Button button)
    {
        _tipOwner = button;
        _overPackage = false;
        WatchTip(true);
    }

    private static void EndHover(Button button)
    {
        if (_tipOwner != button) return;
        _tipOwner = null;
        _overPackage = false;
        WatchTip(false);
    }

    [JSExport]
    internal static void DismissTip()
    {
        if (_tipOwner is not { } owner) return;
        _overPackage = true;
        ToolTip.SetIsOpen(owner, false);
    }

    [JSImport("toolTipBounds", "surface")]
    private static partial void ToolTipBounds(double x, double y, double width, double height);

    private void PositionTip(object? sender, EventArgs args)
    {
        if (sender is not ToolTip tip || tip != _tip || TopLevel.GetTopLevel(tip) is not { } root ||
            tip.TranslatePoint(default, root) is not { } origin) return;
        var bounds = new Rect(origin, tip.Bounds.Size);
        if (_tipBounds == bounds) return;
        _tipBounds = bounds;
        ToolTipBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not ISingleViewApplicationLifetime lifetime) throw new InvalidOperationException();
        var hosts = _desktop is null ? Hosted(new BrowserProfiles()) : Local(_desktop);
        _hosts = hosts;
        var shell = new BrowserShell { DataContext = hosts };
        _view = shell.FindControl<RemoteHostsView>("HostsView");
        lifetime.MainView = shell;
        base.OnFrameworkInitializationCompleted();
        _ = InitializeHostsAsync(hosts);
    }

    private static RemoteHostsViewModel Local(DesktopWorkspace workspace)
        => new(workspace, () => new BrowserCompanionSurface(installedDesktop: true), workspace)
        {
            InstalledDesktop = true,
            Workspace = workspace.OpenAsync,
            StartRuntime = workspace.StartAsync,
            ShowDesktopPanel = workspace.ShowAsync,
            ApplyTheme = SwitchTheme,
        };

    private static RemoteHostsViewModel Hosted(BrowserProfiles profiles)
        => new(new CompanionConnections(profiles), () => new BrowserCompanionSurface(), profiles,
            new CompanionAccount(profiles, new CompanionHub(BrowserProfiles.ExchangeAsync)))
        {
            Loopback = new CompanionConnections(profiles, loopback: CompanionRelaySocket.OpenLocalAsync),
            Workspace = profiles.OpenWorkspaceAsync,
            RequestWorkspace = RequestWorkspace,
            LaunchHub = uri => { OpenHub(uri.AbsoluteUri); return Task.FromResult(true); },
            Authenticate = SignInAsync,
            ScanInvitation = ScanInvitationAsync,
            ApplyTheme = SwitchTheme,
        };

    private static void SwitchTheme(bool light)
    {
        new SunderThemeResources(Current!).Apply(light ? SunderThemeDefinition.GraphiteLight : SunderThemeDefinition.GraphiteDark);
        SetLightTheme(light);
    }

    private static async Task InitializeHostsAsync(RemoteHostsViewModel hosts)
    {
        hosts.SetChooserActive(ChooserActive());
        await hosts.NetworkChangedAsync(Online());
        var invitation = hosts.InstalledDesktop ? "" : TakeInvitation();
        Ready();
        if (!hosts.InstalledDesktop) await hosts.RefreshAsync();
        if (invitation.Length == 0 || invitation.StartsWith(CompanionHost.WorkspacePrefix, StringComparison.Ordinal))
        {
            await hosts.OpenWorkspaceAsync(invitation.Length == 0 ? null : invitation);
            WorkspaceOpened(hosts.Connected);
        }
        else hosts.OfferInvitation(invitation);
    }
}
