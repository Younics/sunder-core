using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Sunder.App.Services;
using Sunder.App.Views;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Avalonia.Hosting;
using Xunit;
using static Sunder.Sdk.Abstractions.SystemPermission;
using static Sunder.Sdk.Abstractions.SystemPermissionStatus;

namespace Sunder.App.Tests;

[Collection(HeadlessAppCollection.Name)]
public sealed class SystemPermissionTests
{
    private static readonly SystemPermissionTarget Management = new(AppManagement);
    private static readonly SystemPermissionTarget Control = new(Accessibility);
    private static readonly SystemPermissionTarget Screen = new(ScreenRecording);

    [Fact]
    [Trait("Capability", "Process")]
    public async Task LocalDesktopChecksNeverRequestAccessOrAssumePortalAuthorization()
    {
        using var fixture = new Fixture();
        var platform = fixture.Platform(SystemPermissionPlatform.CurrentDesktop);
        async Task<SystemPermissionStatus> Check(SystemPermission permission) =>
            (await platform.CheckAsync(new(permission, SystemPermissionOwner.Desktop), default)).Status;
        Assert.Equal(NotApplicable, await Check(AppManagement));
        if (OperatingSystem.IsMacOS())
        {
            foreach (var permission in new[] { Accessibility, ScreenRecording, InputMonitoring })
                Assert.Contains(await Check(permission), new[] { Granted, Denied });
            Assert.Equal(Unavailable, await Check(Camera));
            Assert.Equal(Unavailable, await Check(Microphone));
        }
        else if (OperatingSystem.IsWindows())
        {
            Assert.Contains(await Check(Camera), new[] { Granted, Denied, Unknown });
            Assert.Contains(await Check(Microphone), new[] { Granted, Denied, Unknown });
            Assert.Equal(Unknown, await Check(ScreenRecording));
        }
        else
        {
            Assert.Equal(Unknown, await Check(ScreenRecording));
            foreach (var permission in new[] { Camera, Microphone })
            {
                Assert.Contains(await Check(permission), new[] { Denied, Unknown });
                var gnome = fixture.Platform(PermissionDesktop.Gnome);
                var result = await gnome.CheckAsync(new(permission, SystemPermissionOwner.Desktop), default);
                Assert.Contains(result.Status, new[] { Denied, Unknown });
                Assert.Equal(permission == Camera, result.CanOpenSettings);
            }
        }
        Assert.Empty(fixture.Probes);
        Assert.Empty(fixture.Pages);
        Assert.Null(fixture.Coordinator.Window);
    }

    [Fact]
    public Task NoStartupOrBackgroundPromptAndNoGrantCache() => Run(async fixture =>
    {
        var a = fixture.Package("example.a");
        var b = fixture.Package("example.b");
        Assert.Empty(fixture.Probes);
        fixture.Interactive = false;
        Assert.Equal(Denied, (await a.CheckAsync(Control)).Status);
        Assert.False(await a.OpenSettingsAsync(Control));
        Assert.Equal(Denied, Assert.Single(await a.RequestAsync([Control])).Status);
        Assert.Empty(fixture.Pages);
        Assert.Null(fixture.Coordinator.Window);
        fixture.Interactive = true;
        var background = await Task.Run(async () => await a.RequestAsync([Control]));
        Assert.Equal(Denied, Assert.Single(background).Status);
        Assert.Null(fixture.Coordinator.Window);
        fixture.Allowed.Add(Accessibility);
        Assert.Equal(Granted, Assert.Single(await a.RequestAsync([Control])).Status);
        Assert.Equal(Granted, Assert.Single(await b.RequestAsync([Control])).Status);
        Assert.Null(fixture.Coordinator.Window);
        fixture.Allowed.Clear();
        var request = b.RequestAsync([Control]).AsTask();
        Assert.Equal("example.b", fixture.Window.FindControl<TextBlock>("Requester")!.Text);
        fixture.Window.Close();
        Assert.Equal(Denied, Assert.Single(await request).Status);
        Assert.Null(fixture.Coordinator.Window);
    });

    [Fact]
    public Task GroupShowsOneActionOrCheckPerApplicableControlAndReturnsInOriginalOrder() => Run(async fixture =>
    {
        fixture.Allowed.Add(ScreenRecording);
        var request = fixture.Package().RequestAsync([Screen, Control, new(Camera), new(InputMonitoring)]).AsTask();
        Assert.Equal([ScreenRecording, Accessibility, InputMonitoring], fixture.Rows.Select(row => row.Target.Permission));
        Assert.Equal([true, false, false], fixture.Rows.Select(row => row.Complete));
        fixture.AssertVisibleActions("Open Settings", "Open Settings");
        fixture.Allowed.Add(Accessibility);
        fixture.Window.CheckAgain();
        await fixture.Window.PendingAction;
        Assert.Equal([true, true, false], fixture.Rows.Select(row => row.Complete));
        fixture.AssertVisibleActions("Open Settings");
        Assert.False(request.IsCompleted);
        fixture.Allowed.Add(InputMonitoring);
        fixture.Window.CheckAgain();
        Assert.Equal([Granted, Granted, Unavailable, Granted], (await request).Select(item => item.Status));
        Assert.Null(fixture.Coordinator.Window);
        Assert.Empty(fixture.Pages);
    });

    [Fact]
    public Task UnverifiableSetupIsSharedAndRecoverableButNeverAuthorizesAnOperation() => Run(async fixture =>
    {
        var a = fixture.Package("example.a");
        var b = fixture.Package("example.b");
        fixture.Allowed.Add(AppManagement); // even a mistaken positive cannot establish this switch
        var request = a.RequestAsync([Management]).AsTask();
        fixture.AssertVisibleActions("Open Settings");
        await fixture.Window.OpenHelperAsync(Assert.Single(fixture.Rows), _ => Task.FromResult(fixture.Root),
            () => Task.FromResult(true));
        fixture.Click("Done");
        Assert.True(Assert.Single(await request).SetupAcknowledged);
        var repeated = Assert.Single(await b.RequestAsync([Management]));
        Assert.Equal(Unknown, repeated.Status);
        Assert.True(repeated.SetupAcknowledged);
        Assert.Null(fixture.Coordinator.Window);
        var failed = b.RequestAsync([Management], afterAccessDenied: true).AsTask();
        Assert.Equal("example.b", fixture.Window.FindControl<TextBlock>("Requester")!.Text);
        fixture.Window.CheckAgain();
        await fixture.Window.PendingAction;
        fixture.AssertVisibleActions("Open Settings");
        Assert.Equal(Management, Assert.Single(fixture.Rows).Target);
        Assert.True(Assert.Single(fixture.Rows).CanOpen);
        fixture.Window.Close();
        Assert.False(Assert.Single(await failed).SetupAcknowledged);
        Assert.False((await a.CheckAsync(Management)).SetupAcknowledged);
    });

    [Fact]
    public Task SettingsWithoutPreflightOnlyOffersDoneAfterLaunchAndNeverClaimsAGrant() => Run(async fixture =>
    {
        fixture.Probe = _ => Task.FromResult<bool?>(null);
        fixture.Coordinator.Attach(fixture.Platform(PermissionDesktop.Windows), (_, _, _) => () => true);
        var package = fixture.Package();
        var camera = new SystemPermissionTarget(Camera);
        var request = package.RequestAsync([camera]).AsTask();
        fixture.AssertVisibleActions("Open Settings");
        fixture.Click("Open Settings");
        await fixture.Window.PendingAction;
        fixture.AssertVisibleActions("Done");
        Assert.False((await package.CheckAsync(camera)).SetupAcknowledged);
        fixture.Click("Done");
        Assert.True(Assert.Single(await request).SetupAcknowledged);
        Assert.Equal(Unknown, (await package.CheckAsync(camera)).Status);
        Assert.Single(fixture.Pages);
    });

    [Fact]
    public Task ConcurrentCallersShareOneGuideAndRetireIndependently() => Run(async fixture =>
    {
        using var stop = new CancellationTokenSource();
        var first = fixture.Package("example.a").RequestAsync([Control, Screen], cancellationToken: stop.Token).AsTask();
        var window = fixture.Window;
        var publication = new AppPackageGenerationPublication();
        var second = fixture.Package("example.b", publication);
        var other = second.RequestAsync([Control, Management]).AsTask();
        Assert.Same(window, fixture.Window);
        Assert.Equal(3, fixture.Rows.Length);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Same(window, fixture.Window);
        Assert.Equal([Control, Management], fixture.Rows.Select(row => row.Target));
        publication.Revoke();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
        Assert.Null(fixture.Coordinator.Window);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.OpenSettingsAsync(Control).AsTask());
        Assert.Empty(fixture.Pages);
    });

    [Fact]
    public Task ChecksInFlightCannotBorrowLaterInputOrOutliveHide() => Run(async fixture =>
    {
        var ready = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Probe = _ => ready.Task;
        var package = fixture.Package();
        fixture.Interactive = false;
        var background = package.RequestAsync([Control]).AsTask();
        fixture.Interactive = true;
        ready.SetResult(false);
        Assert.Equal(Denied, Assert.Single(await background).Status);
        Assert.Null(fixture.Coordinator.Window);

        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = package.RequestAsync([Control]).AsTask();
        var launch = package.OpenSettingsAsync(Control).AsTask();
        fixture.Coordinator.Close();
        ready.SetResult(false);
        Assert.Equal(Denied, Assert.Single(await request).Status);
        Assert.False(await launch);
        Assert.Null(fixture.Coordinator.Window);
        Assert.Empty(fixture.Pages);
    });

    [Fact]
    public Task LateCheckCannotLaunchSettingsOrAWindowAfterCancellation() => Run(async fixture =>
    {
        var ready = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Probe = _ => ready.Task;
        var publication = new AppPackageGenerationPublication();
        var package = fixture.Package("example.a", publication);
        var request = package.RequestAsync([Control]).AsTask();
        var launch = package.OpenSettingsAsync(Control).AsTask();
        publication.Revoke();
        ready.SetResult(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
        Assert.Null(fixture.Coordinator.Window);
        Assert.Empty(fixture.Pages);
    });

    [Fact]
    public Task BridgeBindsPackageAndRejectsUnknownOrDuplicateTargetsBeforeProbing() => Run(async fixture =>
    {
        var publication = new AppPackageGenerationPublication();
        await using var context = await AppPackageContext.CreateAsync("example.bridge", "1.0.0", fixture.Root, null, publication, default);
        var permissions = new AppPackageSystemPermissions(context.PackageId, Guid.NewGuid(), publication, fixture.Coordinator);
        await using var services = new ServiceCollection().AddSingleton<IPackageSystemPermissions>(permissions).BuildServiceProvider();
        await using var host = new AppPackageBridgeHost(services, context, UnavailableManagedAppRpcClient.Instance);
        var sdk = new AppSystemPermissionsAdapter(new AppChannel(host));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sdk.RequestAsync([Control]).AsTask());
        publication.Publish();
        await Assert.ThrowsAsync<ArgumentException>(() => sdk.RequestAsync([Control, Control]).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sdk.RequestAsync([]).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sdk.CheckAsync(new((SystemPermission)999)).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sdk.OpenSettingsAsync(new(AppManagement, (SystemPermissionOwner)0)).AsTask());
        Assert.Empty(fixture.Probes);
        Assert.Equal(Denied, (await sdk.CheckAsync(Control)).Status);
        Assert.True(await sdk.OpenSettingsAsync(Control));
        Assert.EndsWith("?Privacy_Accessibility", Assert.Single(fixture.Pages).AbsoluteUri);
        var request = sdk.RequestAsync([Screen, Management]).AsTask();
        Assert.Equal("example.bridge", fixture.Window.FindControl<TextBlock>("Requester")!.Text);
        fixture.Window.Close();
        Assert.Equal([Denied, Unknown], (await request).Select(result => result.Status));
    });

    [Fact]
    public Task PlatformAndOwnerBoundariesNeverInventGrantsOrAnElevationPage() => Run(async fixture =>
    {
        var windows = fixture.Platform(PermissionDesktop.Windows);
        var linux = fixture.Platform(PermissionDesktop.Linux);
        var mac = fixture.Platform(PermissionDesktop.Mac);
        foreach (var platform in new[] { windows, linux })
        {
            Assert.Equal(NotApplicable, (await platform.CheckAsync(Management, default)).Status);
            Assert.False(await platform.OpenAsync(Management, default));
        }
        Assert.Empty(fixture.Pages);
        Assert.Equal(Denied, (await windows.CheckAsync(new(Camera), default)).Status);
        fixture.Allowed.Add(Camera);
        Assert.Equal(Granted, (await windows.CheckAsync(new(Camera), default)).Status);
        fixture.Probe = _ => Task.FromResult<bool?>(null);
        Assert.Equal(Unknown, (await windows.CheckAsync(new(Camera), default)).Status);
        Assert.True(await windows.OpenAsync(new(Camera), default));
        Assert.True(await windows.OpenAsync(new(Microphone), default));
        Assert.Equal(["ms-settings:privacy-webcam", "ms-settings:privacy-microphone"], fixture.Pages.Select(uri => uri.OriginalString));
        Assert.False((await linux.CheckAsync(Screen, default)).CanOpenSettings);
        Assert.NotNull(fixture.Platform(PermissionDesktop.Gnome).Page(new(Camera)));
        Assert.Equal(4, new[] { Management, Control, Screen, new(InputMonitoring) }.Select(target => mac.Page(target)!.Uri).Distinct().Count());
        Assert.False(mac.Page(new(Accessibility, SystemPermissionOwner.Desktop))!.UseSupervisorTile);
        Assert.True(mac.Page(Control)!.UseSupervisorTile);
        var disconnected = new SystemPermissionPlatform(PermissionDesktop.Mac, fixture.Root, () => null, _ => throw new Exception());
        Assert.Equal(Unavailable, (await disconnected.CheckAsync(Control, default)).Status);
        Assert.Equal(["Camera", "Camera", "Camera"], fixture.Probes);
    });

    private static Task Run(Func<Fixture, Task> test) => HeadlessAppCollection.DispatchAsync(async () =>
    {
        using var fixture = new Fixture();
        await test(fixture);
    });

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
        internal string Root => _root.FullName;
        internal readonly SystemPermissionCoordinator Coordinator = new(AvaloniaUiDispatcher.Instance);
        internal readonly HashSet<SystemPermission> Allowed = [];
        internal readonly List<Uri> Pages = [];
        internal readonly List<string> Probes = [];
        internal Func<string, Task<bool?>>? Probe;
        internal bool Interactive = true;
        internal SystemPermissionsWindow Window => Assert.IsType<SystemPermissionsWindow>(Coordinator.Window);
        internal PermissionRow[] Rows => Window.FindControl<ItemsControl>("Rows")!.Items.Cast<PermissionRow>().ToArray();

        internal Fixture() => Coordinator.Attach(Platform(PermissionDesktop.Mac), (_, _, _) => Interactive ? () => Interactive : null);

        internal SystemPermissionPlatform Platform(PermissionDesktop desktop) => new(desktop, Root,
            () => new MacOsAppManagementGuide(() => null), uri => { Pages.Add(uri); return Task.FromResult(true); }, (name, _) =>
            {
                Probes.Add(name);
                return Probe?.Invoke(name) ?? Task.FromResult<bool?>(Allowed.Contains(Enum.Parse<SystemPermission>(name)));
            });

        internal IPackageSystemPermissions Package(string id = "example.panel", AppPackageGenerationPublication? publication = null)
        {
            publication ??= new();
            publication.Publish();
            return new AppPackageSystemPermissions(id, Guid.NewGuid(), publication, Coordinator);
        }

        internal void Click(string text)
        {
            Window.UpdateLayout();
            var button = Assert.Single(Window.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.IsEnabled && Equals(b.Content, text));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        internal void AssertVisibleActions(params string[] expected)
        {
            Window.UpdateLayout();
            var rows = Window.FindControl<ItemsControl>("Rows")!;
            Assert.Equal(expected, rows.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible).Select(b => b.Content));
            Assert.Equal(Rows.Count(row => row.Complete), rows.GetVisualDescendants()
                .OfType<Avalonia.Controls.Shapes.Path>().Count(path => path.IsEffectivelyVisible));
        }

        public void Dispose()
        {
            Coordinator.Close(shutdown: true);
            _root.Delete(true);
        }
    }
}
