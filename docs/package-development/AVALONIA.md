# Avalonia Views

> **Applies to:** Sunder SDK 1.x, `Sunder.Sdk.Avalonia` 1.x, Avalonia 12, package manifest V1, and Runtime protocol revision 1. See [Disposal](#disposal) for the versions that support generated view ownership.

Avalonia UI belongs to the App role. Headless packages should not reference `Sunder.Sdk.Avalonia` or Avalonia.

For the experimental Manifest V2 [Browser presentation](SINGLE-PROJECT-AUTHORING.md#browser-presentations-experimental),
the same generated view runs in an isolated frame. It receives the initial theme,
warms up and prepares or navigates with empty parameters before attachment. The
presentation calls `OnNavigationPresentedAsync` after attachment and disposes the
view before its activation on close. Design for a single resizable panel. The
Desktop shell services, view cache and recovery behavior below are Desktop-specific.

## Add An App View

The template option is the shortest path:

```powershell
dotnet new sunder-package `
  --name MyPackage `
  --packageId my.company.package `
  --packageName "My Package" `
  --withAvalonia
```

For an existing package, add an App-scoped `Sunder.Sdk.Avalonia` reference as shown
in the [themed view tutorial](../../languages/csharp/dotnet/packages/Sunder.Sdk.Avalonia/README.md).
Mark the control with `SunderPackageView` from `Sunder.Sdk.Packaging`:

```csharp
[SunderPackageView("my.company.package.main", "My Package",
    ViewModel = typeof(MyViewModel), IconPath = "assets/icon.png")]
public partial class MyView : UserControl
{
    public MyView() => InitializeComponent();
}
```

Generated composition registers the view. For custom App modules, the explicit
`RegisterPackageView` API remains available in the [.NET SDK reference](DOTNET-SDK-REFERENCE.md#advanced-explicit-contribution-registration).
View ids are persistent shell/navigation identities. Make them stable, globally unique, and package-prefixed. The current App treats collisions case-insensitively. Placement defaults apply before the user customizes the shell.

The App creates a view on demand. The generated factory calls the constructors selected
at build time and resolves their dependencies from the package App provider. The App
can reuse a cached view across navigations and retain it while the same activation
stays current. Do not assume a new control for each navigation.

## Settings UI

Prefer a Runtime `PackageSettingsSchema` when standard text, secret, boolean, or select fields are sufficient. The host renders and validates those fields.

For package-specific UI, register one custom settings control:

```csharp
registry.RegisterSettingsView<MyPackageSettingsView>();
```

Generated settings controls use the same factory and [ownership rules](#disposal) as workspace views. Persist values through `IPackageSettings` or `IPackageSecrets`, not through control fields or App-local files. Host-rendered schemas are Runtime contributions; custom settings controls are App contributions and may coexist.

## Navigation

Implement `IPackageViewNavigationTarget` on the control or its data context:

```csharp
public async ValueTask OnNavigatedToAsync(
    PackageViewNavigationContext context,
    CancellationToken cancellationToken = default)
{
    var itemId = context.Parameters.GetValueOrDefault("itemId");
    await LoadInitialStateAsync(itemId, cancellationToken);
}
```

The control takes precedence when both it and its data context implement the interface. App calls the target for initial presentation, restored/direct selection, and programmatic navigation. Parameters are an immutable, case-sensitive snapshot and values may be `null`.

Navigation starts on the App UI dispatcher and operations for one view are serialized. A later navigation to that view or closing/resetting it cancels the current call. Return after the view has a stable initial presentation; move continuing work to a cancellable background task or package service. If an `await` opts out of the captured context, dispatch subsequent control access explicitly.

Sunder automatically contains recoverable managed exceptions that escape through host-observed view construction, warmup, navigation, attachment, layout, or dispatcher boundaries. When the exact view is known, only that view is quarantined and replaced with a host-owned fallback. When only the package can be attributed safely, Sunder quarantines that package's App UI activation while leaving its installation and Runtime worker unchanged. After cleanup is proven and the exact package content is authoritative again, App makes one automatic fresh-activation recovery attempt for that content. A failed or repeated same-content fault remains on the host-owned fallback instead of entering a reload loop. The host logs the exception and publishes a sanitized error notification; package code does not need to report the fault explicitly.

Avalonia package controls still execute inside `Sunder.App`. Process-fatal exceptions, native failures, UI-thread hangs, and deadlocks cannot be isolated reliably by an in-process exception boundary. Avoid blocking the dispatcher and move privileged or long-running work to the Worker V2 role.

## Prepared Navigation

Implement `IPackageViewNavigationPreparationTarget` on a control or its data context when authoritative state must be loaded before the first visible or interactive frame. This is the preferred lifecycle for Runtime-backed custom settings views.

```csharp
public async ValueTask<bool> PrepareNavigationAsync(
    PackageViewNavigationContext context,
    CancellationToken cancellationToken = default)
{
    await InitializeAsync(cancellationToken);
    return true;
}

public ValueTask OnNavigationPresentedAsync(
    PackageViewNavigationContext context,
    CancellationToken cancellationToken = default)
    => ValueTask.CompletedTask;
```

App attaches the destination to a transparent, non-interactive layout slot at its final panel size, keeps the current destination presented, and awaits preparation. Returning `false` rejects navigation. After promotion, App invokes `OnNavigationPresentedAsync`; that callback must not redo hydration or initial layout. Initialization should be idempotent, disposal-owned, retryable after a presented domain failure, and guarded so a stale refresh cannot overwrite newer input or selection. Cached views may refresh during later preparation, but should reconcile keyed rows and field revisions rather than clear and replace editable state.

## Warmup

Implement `IPackageViewWarmupTarget` on the control or data context for parameter-free preparation before first presentation:

```csharp
public ValueTask WarmupAsync(CancellationToken cancellationToken = default)
    => cache.EnsureLoadedAsync(cancellationToken);
```

Warmup may run while the cached view is hidden and before visual attachment. It runs on the UI dispatcher, normally once for that cached view/generation, and normal navigation still runs when the view is shown. It must be idempotent, promptly cancellable, and independent of visual-tree attachment. Do not navigate the shell, show prompts, or make durable mutations during speculative warmup.

## Shell Navigation

Inject `IPackageShellViewService` to add/move hotbar entries or open/close panels. Methods marshal mutations to the UI thread and return `false` when the view is unknown or no state changed. Before App generation publication, snapshots are empty and mutations do not run.

```csharp
await shell.OpenViewPanelAsync(
    "my.company.package.main",
    new Dictionary<string, string?> { ["itemId"] = itemId },
    cancellationToken);
```

Inject `IPackageSettingsNavigationService` to open global settings or a package settings page. A `false` result means navigation was unavailable or no matching page exists.

## Disposal

For generated views, use `Sunder.Package.Build` 1.3.0 and `Sunder.Sdk.Avalonia` 1.3.0
or later with App 1.2.8 or later. The App detaches a cached control and awaits its
release on the UI thread, then releases the model declared with `ViewModel = typeof(...)`.
This also applies to settings views that are replaced or never presented. Implement
`IAsyncDisposable` for work that must drain, or `IDisposable` for synchronous cleanup.
If both are present, asynchronous cleanup takes precedence.

The view **borrows** its generated model and injected services. Unsubscribe handlers
and cancel view-owned work, but do not dispose those dependencies. Replacing
`DataContext` does not transfer ownership. If the view constructs its own model,
the view must dispose it. The package provider owns shared services and instances
resolved directly from DI; it is disposed after view cleanup and before unloading.

Older generated packages and Apps use the legacy V1 path: the App disposes the
current disposable data context and control, and the provider also tracks disposable
transients. Keep disposal idempotent when supporting those versions.

## Semantic Theme Resources

Sunder App loads `Sunder.Sdk.Avalonia` theme resources and package styles. Package UI should consume them with `DynamicResource`; do not hardcode the shell palette or merge a private copy of the Sunder dictionaries.

```xml
<Border Classes="workspace-surface">
  <TextBlock Classes="page-title"
             Text="My Package"
             Foreground="{DynamicResource Sunder.Brush.Foreground.Primary}" />
</Border>
```

The [compiled quickstart view](../../languages/csharp/dotnet/samples/Sunder.Package.Quickstart/Views/QuickstartView.axaml) uses these resources.

### Resource Families

| Family | Keys |
| --- | --- |
| Background/surfaces | `Sunder.Brush.Background.App`, `Surface.Base`, `Surface.Raised`, `Surface.Popover`, `Surface.Workspace`, `Surface.Hover`, `Surface.Selected`, `Surface.DragOver`, `Surface.Code` |
| Borders | `Sunder.Brush.Border.Subtle`, `Strong`, `Warning`, `Danger`, `Focus` |
| Foreground | `Sunder.Brush.Foreground.Primary`, `Secondary`, `Muted`, `OnAccent`, `OnDanger`, `Code` |
| State/accent | `Sunder.Brush.Accent`, `Accent.Soft`, `Accent.Overlay`, `Success`, `Success.Soft`, `Warning`, `Warning.Soft`, `Danger`, `Danger.Soft`, `Error`, `Error.Soft`, `Info`, `Info.Soft` |
| Interaction/overlay | `Sunder.Brush.Focus`, `Selection`, `Disabled`, `Transparent`, `Overlay.Backdrop`, `Overlay.Backdrop.Strong`, `Overlay.Surface`, `Overlay.Border` |
| Raw colors | `Sunder.Color.Background.App`, `Surface.Base`, `Surface.Raised`, `Surface.Workspace`, `AppGradient.Start`, `Middle`, `End`, `Loading.Overlay.Start`, `Middle`, `Soft`, `End` |
| Radius | `Sunder.Radius.Small`, `Medium`, `Large`, `Full` |
| Spacing | `Sunder.Spacing.XSmall`, `Small`, `Medium`, `Large`, `XLarge` |
| Padding | `Sunder.Padding.Card`, `Panel`, `ActionButton` |
| Typography | `Sunder.FontSize.Caption`, `Body`, `SectionTitle`, `PageTitle` |
| Shadows | `Sunder.Shadow.WorkspacePanel`, `ShellPanel`, `Toast`, `Prompt`, `WelcomeLogo`, `PackagePanel`, `PackageCard`, `Overlay` |

`Sunder.Sdk.Avalonia.Theming.SunderThemeKeys` exposes public constants for the color, brush, radius, spacing, font-size, and shadow families; the padding resources currently use their stable string keys directly. `BrushKeys` contains the semantic brush-key set. The SDK style classes are `panel-surface`, `workspace-surface`, `card-surface`, `primary-action`, `secondary-action`, `danger-action`, `compact-action`, `page-title`, `section-title`, `caption`, and `muted`.

Referencing Sunder resources in source or compiled Avalonia XAML causes build tooling to infer `theming.v1`. If generated/dynamic XAML cannot be classified, follow the build diagnostic and declare the capability explicitly rather than bypassing inference.

Package icons are untrusted assets with their own validation policy. See the [Sunder Package Standard](../SUNDER-PACKAGE-STANDARD.md#package-icons) rather than duplicating theming or icon-format rules here.
