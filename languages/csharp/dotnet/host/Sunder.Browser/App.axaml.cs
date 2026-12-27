using System.Runtime.InteropServices.JavaScript;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Sunder.App.Themes;
using Sunder.App.ViewModels;
using Sunder.Companions;

namespace Sunder.Browser;

public sealed partial class BrowserApp : Application
{
    private static RemoteHostsViewModel? _hosts;

    private static Task Main()
    {
        if (CompanionOrigin.Current != Origin()) throw new InvalidDataException("Invalid companion origin.");
        return AppBuilder.Configure<BrowserApp>().WithInterFont()
            .StartBrowserAppAsync("sunder", new BrowserPlatformOptions
            {
                RegisterAvaloniaServiceWorker = false,
                // The package frame owns its own GPU context. Keep the shell's
                // navigation controls visible when that frame starts or resizes.
                RenderingMode = [BrowserRenderingMode.Software2D],
            });
    }

    [JSImport("origin", "launch")]
    private static partial string Origin();

    [JSImport("takeInvitation", "launch")]
    private static partial string TakeInvitation();

    [JSImport("ready", "launch")]
    private static partial void Ready();

    [JSExport]
    internal static Task Suspend() => _hosts?.SuspendAsync() ?? Task.CompletedTask;

    [JSExport]
    internal static Task ProfileRemoved(string enrollment)
        => _hosts?.ProfileRemovedAsync(enrollment) ?? Task.CompletedTask;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        new SunderThemeResources(this).Apply(SunderThemeDefinition.GraphiteDark);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not ISingleViewApplicationLifetime lifetime) throw new InvalidOperationException();
        var hosts = new RemoteHostsViewModel(new CompanionConnections(new BrowserProfiles()), () => new BrowserCompanionSurface());
        _hosts = hosts;
        lifetime.MainView = new BrowserShell { DataContext = hosts };
        base.OnFrameworkInitializationCompleted();
        _ = InitializeHostsAsync(hosts);
    }

    private static async Task InitializeHostsAsync(RemoteHostsViewModel hosts)
    {
        await hosts.RefreshAsync();
        var invitation = TakeInvitation();
        if (invitation.Length != 0) hosts.OfferInvitation(invitation);
        Ready();
    }
}
