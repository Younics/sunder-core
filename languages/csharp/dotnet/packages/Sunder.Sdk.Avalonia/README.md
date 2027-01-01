<p><img src="https://raw.githubusercontent.com/Younics/sunder-core/main/languages/csharp/dotnet/packages/Sunder.Sdk/icon.png" alt="Sunder" width="96" height="96" /></p>

# Sunder.Sdk.Avalonia

**Build Avalonia views for Sunder Desktop and Browser.**

Add Avalonia views, custom settings pages, navigation, and theme-aware controls to
a [Sunder](https://sunderapp.io) package. This SDK connects your Avalonia UI to the
Sunder shell and supplies semantic colors, spacing, and control styles.

Use it for dashboards, editors, integration panels, and other interactive
tools. Your UI calls typed package services while the backend runs in a managed
worker process.

## Install and prerequisites

Use the **.NET 11 SDK**, Sunder, and the `sunder` CLI. The package uses **Avalonia 12**.
For a new project, the `--withAvalonia` template option supplies the appropriate
references and view registration. For an existing Sunder package:

```sh
dotnet add package Sunder.Sdk.Avalonia
```

Keep the reference scoped to the generated App role, as the template does:

```xml
<PackageReference Include="Sunder.Sdk.Avalonia" Version="[1.5.0]" SunderPackageAssetRole="app" />
```

## Tutorial: a themed greeting panel

### 1. Create the UI package

```sh
dotnet new install Sunder.Package.Templates
dotnet new sunder-package --name HelloSunder --packageId example.hello --packageName "Hello Sunder" --withAvalonia --portable --output HelloSunder
cd HelloSunder
dotnet workload install wasm-tools
```

The starter contains a service, view model, and working button handler. The view
model receives the generated service API:

```csharp
using Sunder.Generated.Packages.Example_Hello_Services;
using Sunder.Sdk.Abstractions;

namespace HelloSunder.Views;

public sealed class DefaultPackageViewModel(IPackageContext packageContext, ISampleService sample)
{
    public string PackageId { get; } = packageContext.PackageId.ToUpperInvariant();

    public Task<string> GreetAsync(string name, CancellationToken cancellationToken)
        => sample.GreetAsync(name, cancellationToken);
}
```

### 2. Style the view

In `Views/DefaultPackageView.axaml`, try changing the introductory text
above the name field. Keep the named controls and handlers so the generated
code can update the button, status indicator and Worker reply.

```xml
<TextBlock Classes="lede" Text="Who should the Worker greet?"
           Foreground="{DynamicResource Sunder.Brush.Foreground.Secondary}"
           TextWrapping="Wrap" />
```

`DynamicResource` uses the active Sunder theme. The generated view model
and code-behind work with both compact and wide layouts.

### 3. Run it

```sh
dotnet build
sunder runtime ensure sunder.runtime.dotnet ">=11.0.0 <12.0.0" sunder.dotnet-worker-module.v1
dotnet run --no-build
```

Use a Host and CLI that support manifest V3. Open **Hello Sunder** in Desktop,
enter a name, and choose **Say hello**. The response comes from the Worker's
`SampleService` through the generated interface. Install the packaged archive
on the Host to open the same view in a paired Browser.

The generated project declares the greeting method in `SunderUiView`.
Declare access for each view separately. `PackagePresentation.IsLocalDesktop`
can control which buttons to show. The Host checks access to Desktop-only
operations on its authenticated connection. See the
[portable UI guide](../../../../../specs/ui/v1/authoring.md#access-and-navigation).

## Register views and settings

Template-created controls use `SunderPackageView` from `Sunder.Sdk.Packaging`:

```csharp
[SunderPackageView("example.hello.default", "Hello Sunder",
    ViewModel = typeof(DefaultPackageViewModel), IconPath = "assets/icon.png")]
```

This attribute belongs on the view class. Use a stable, package-prefixed view ID;
Sunder uses it for navigation and saved workspace layout. Build tooling generates
the App registration and dependency injection.

For preferences, choose the simplest fit:

- **Standard fields:** implement a Worker settings-schema provider. Sunder renders
  text, boolean, secret, and select fields for you.
- **Custom settings UI:** mark an Avalonia control with `SunderPackageSettingsView`
  and persist values through package settings/secrets.

## Native App capabilities

The following APIs are for native App projects. Portable views run in the
browser sandbox on both clients. Use their declared services and navigation.

| Capability | Use it for |
| --- | --- |
| `IPackageViewNavigationTarget` | Load data when a view is opened or navigated to. |
| `IPackageViewNavigationPreparationTarget` | Prepare authoritative state before showing an interactive view. |
| `IPackageViewWarmupTarget` | Cancellable, read-only preparation before first presentation. |
| `IPackageShellViewService` | Open views and work with shell panels. |
| `IPackageSettingsNavigationService` | Open global or package settings. |
| `IPackageSystemPermissions` | Check system access and [offer setup from a view action](https://github.com/Younics/sunder-core/blob/main/docs/package-development/SYSTEM-PERMISSIONS.md). |

Views are created lazily and cached for their App activation. Refresh data on
navigation when appropriate, keep the UI thread responsive, and cancel/unsubscribe
owned work during disposal.

## Interactive native tabs

Inject `IPackageNativeBrowser` into an App service to opt into
`native-browser-tabs.v1`. Create a tab after activation starts and attach its
`View` to a visible control. The package owns tab selection and navigation.
Each tab has an isolated profile. Treat page content as untrusted; websites
cannot call the package bridge.

Use `NavigateAsync` for user navigation. During `AutomateAsync`, disable your
navigation controls, offer `TakeBackControlAsync`, and honor the callback's
cancellation token. Check `DocumentRevision` before acting on a previous
selection. Hand-back waits for accepted operations to settle on the same view.
Dispose closed tabs, including any that are no longer attached.

For an offline preview, call `SetLocalContentAsync` on a fresh tab and navigate
to its returned URI. Supply at most 25 relative HTML, CSS, JavaScript or JSON
files totaling 1 MiB of UTF-8 text. The snapshot has no filesystem access;
navigation is confined to its supplied HTML documents.

## Theme building blocks

Use `workspace-surface`, `card-surface`, `page-title`, `section-title`, `muted`,
`primary-action`, and `secondary-action` classes for common UI elements.

Semantic resources include `Sunder.Brush.Foreground.Primary`,
`Sunder.Brush.Foreground.Secondary`, `Sunder.Brush.Surface.Raised`,
`Sunder.Brush.Accent`, `Sunder.Radius.Medium`, and `Sunder.Spacing.Medium`.
Sunder loads the resources; your package consumes them.

## Troubleshooting and more examples

- **Binding fails to compile:** check `x:DataType`, the namespace, and the public property name.
- **View is absent:** check the view attribute, its ID, and the generated App output.
- **View shows old data on reopen:** cached controls need explicit refresh behavior.
- [Avalonia lifecycle, navigation, and theme reference](../../../../../docs/package-development/AVALONIA.md)
- [Complete compiled example](../../samples/Sunder.Package.Quickstart/README.md)
- [C# service tutorial](../Sunder.Sdk/README.md)
- [Report an issue](https://github.com/Younics/sunder-core/issues)

Licensed under [GPL-3.0](../Sunder.Sdk/LICENSE).
