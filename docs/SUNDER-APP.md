# Sunder App

`Sunder.App` is the Avalonia desktop shell for Sunder. It launches or connects to the current-user `Sunder.Host.Supervisor`, loads package UI contributions, and presents local package management and Registry browsing UX.

## Responsibilities

`Sunder.App` owns:

- desktop shell windows and workspace layout
- app-side package module activation
- package view and settings view creation
- package view caching
- package icon loading and fallback rendering
- shell notifications
- client-local app-side package fault containment
- observation of Runtime package/session generations and package logs through authenticated bounded streams
- package execution-runtime compatibility, lifecycle, integrity, and repair presentation
- visual theme resources and app branding

`Sunder.App` does not own installed package state, dev-package directory watching, or package-log discovery. Those responsibilities belong to `Sunder.Runtime.Host`.

App-to-Runtime HTTP endpoints are versioned under `/api/v1` and reached through the authenticated Supervisor gateway. The Supervisor publishes its loopback URL and generated bearer token through the per-user private Host connection file after binding. It gives each nested Runtime worker a separate credential and private IPC endpoint. The App passes only the external connection-file path through the launcher environment; tokens are never command-line arguments.

The App stages the bundled Supervisor and Runtime worker under current-user application data and starts the Supervisor independently from the App UI. It uses a transient `launchctl` job on macOS, a user `systemd` transient service with a detached fallback on Linux, and an independent breakaway process on Windows. Closing a window hides it. **Quit Sunder** exits the desktop and closes package views. The Host, Runtime and background package workers keep running. Use **Devices → This device → Stop Runtime** to pause workers.

**Settings → General** opens first. **Start Sunder when I sign in** is off by default. Enable it and save to start the local Host in the background at your next sign-in. Select **Also open the Sunder window** to launch the desktop too. Turning off startup clears the window option. An explicit **Stop Runtime** remains in effect until **Start Runtime**, including across sign-ins. Background startup skips remote addresses. Login registration belongs to the current user and can be removed by turning startup off and saving.

Open **Devices** beside the bell and select **This device** to see the Host, Runtime and address. Use **Start Host** to reconnect a disconnected local Host, or **Start Runtime**, **Stop Runtime** and **Restart Runtime** to control its worker. While Runtime is running, the displayed address and the **Stop**, **Restart** and **Refresh** actions use the current connection, even if the address editor has an unapplied edit. An explicit Stop persists across desktop launches. During connection loss the status bar shows an amber dot and `Runtime reconnecting...`. Open views remain interactive. After reconnect, the App obtains fresh permits and RPC clients for unchanged package views; changed, disabled or removed views retire. Actions can wait for a connection before dispatch, subject to cancellation, deadline, target availability and Quit. An action whose delivery is uncertain reports an interruption.

Desktop opens **This device** on every normal launch, including offline.
When the main pane is empty, **Welcome to Sunder** offers **Browse Stacks**
and **Browse Packages**. Choose **Pair a device** to open the same **Devices**
popover as the toolbar. On compact screens this opens the menu and popover
together.

To open the [local workspace in Browser](COMPANION-RELAY.md#connect-on-this-device),
choose **Devices → This device → Open in browser**. You can also choose
**Devices → This device** in Browser and confirm in Desktop. No pairing or
account is needed. Browser resumes the workspace while the same Host is running.

**Devices → Add device** opens direct pairing after you confirm the switch
to a remote workspace. On the other computer, open **Remote access**, select the
private LAN or VPN addresses to share and choose **Allow direct connections**.
Scan its QR code or use the private link and approve the request there.
Direct pairings work on reachable networks, including Tailscale, without Hub
or Sunder Tunnel. **Remote access**
manages incoming connections, per-device package and Stack permissions
and [access to individual settings](COMPANION-RELAY.md#share-individual-settings)
on this computer. **Stacks → Host library** shows the archives shared with
this Host. Select **Share with Host…** to copy a private local Stack after
review. [Manage Stacks](COMPANION-RELAY.md#manage-stacks) explains how
paired devices use these archives.
See [pairing and the wide workspace](COMPANION-RELAY.md#pair-and-disconnect).

Signing in leaves your direct pairings on this device. To use
[Hosts linked to your account](COMPANION-RELAY.md#sign-in-with-hub), link
each Host in **Remote access**, then choose **Sync devices** on your client.
Hub requires authenticator verification. Synced Hosts automatically connect
through Sunder Tunnel and have their own permissions.

An unoccupied custom loopback URL can host the managed Runtime during development; non-loopback URLs are connect-only and require matching authenticated connection information.

Quitting fences new App package loads and stops view preloading before ordered
cleanup. Process-policy supervision and its private transport remain alive while
shell state is saved, views retire, development owners release, ordinary services
dispose, logs flush, and the dispatcher reaches the final exit callback. Only that
callback requests policy-session shutdown and stops heartbeats, immediately before
desktop shutdown. This process owner is not disposed by the service container.
Cleanup stages record bounded phase/duration diagnostics. An actual policy denial
still enforces the original fixed five-second watchdog deadline; neither normal
cleanup nor repeated Quit requests renew a denied session's grace. Loss of
connection proof fences Runtime access until the App is readmitted.

## Local state

The Runtime and App own separate profiles under the current user's local application data directory:

- `Sunder/runtime/v2` owns the installed catalog and payloads, transactions/tombstones, package state/files/secrets/logs, uploads, persistent immutable package UI snapshot objects under `cache`, Registry credentials, Runtime lease, and Runtime connection document.
- `Sunder/app/v1` owns shell/UI state, notifications and update settings, local Stack library data, package workspaces, validated package content under `package-content-cache`, image caches, and App logs.
- Runtime and App package snapshot/session materialization uses explicitly named `V1` temporary roots.

The shared Stack library lives under `Sunder/runtime/v2/catalog/stack-library`.
Runtime reset preserves the library. To delete a shared archive, remove it
from the Host library.

Each profile's `schema.json` identifies the product `Sunder` and the owning API. The Runtime expects schema `2`; the App expects schema `1`. A fresh empty root is initialized with an atomic create. A non-empty root with missing, malformed, or incompatible metadata is rejected. Startup never imports a previous profile.

Package and Registry secrets use Runtime-V2-specific DPAPI entropy and macOS Keychain/Linux Secret Service namespaces.

### App updates

Installed Sunder releases check for a new App version after the shell opens and then every 60 minutes.
Use **Settings → Updates** to change the interval (1 minute to 30 days) or check immediately.
With manual downloads, each exact version opens the update prompt once. After dismissal, the download
button immediately left of Runtime status reopens it, including after a restart when the release
is still available. Automatic downloads stage the update for the next start without interrupting work.

### Package browser ownership

One App-owned browser manager acquires native views only on presentation demand.
Registration and hotbar preloading do not start hidden web documents. Ordinary
switching or moving a view retains its document; explicit close, hotbar removal,
reload and activation retirement revoke its bridge and retire that document.
Package authors need no browser initialization or shutdown hooks.

Each removable view has isolated transient browser storage and worker ownership.
Cookies, local/session storage, IndexedDB, caches and shared/service workers are
not a communication channel between views, even within the same package. Use
Host-mediated package state/RPC for shared or persistent data.

A Browser tab screenshot captures a complete frame from the embedded browser.
Dragging a splitter or resizing the window during capture can change which
frame is returned. It does not invalidate the image. Detaching the tab, changing
documents or revoking control still invalidates pending work. Element crops and
composed development screenshots require stable layout coordinates throughout.

- **Windows:** independent WebView2 controllers and unique InPrivate profiles use
  one lazily acquired environment per App session. After document/worker/data/history
  cleanup, at most one cleaned controller is retained App-wide for **60 seconds**,
  reusable only for the original activation and view. It retains no document or
  bridge authority. Package retirement deletes its profiles, not the shared engine.
  Pending controllers are acquired under the engine's stable hidden window, then
  attached to the view; closing a presenting window cannot replace that acquisition root.
  Retirement with a submitted native capture revokes document authority, preserves
  native render state until its real callback drains, then discards that controller/profile
  before the view slot can be reused. A later presentation
  acquires a fresh controller; quiescent, cleaned controllers retain the bounded reuse above.
- **macOS/Linux:** WKWebView/WebKitGTK own their native process-sharing model.
  Each view has an isolated ephemeral data store/context. Sunder clears that store
  and destroys the native view rather than advertising unqualified controller reuse.

In a native browser tab, automation approval follows the main document.
On macOS and Linux, Sunder checks the navigation policy for every frame.
macOS identifies the main frame from WebKit’s navigation target. Linux
tracks the start of the main document through WebKitGTK’s `load-changed`
signal. Loading an iframe leaves the parent available for screenshots and
input. Opening the same URL as the main page requires a new approval.

View retirement joins actual bridge handlers and submitted script/capture callbacks;
cancellation, blank navigation or visual detachment alone is not cleanup proof.
Closing a view revokes its bridge and detaches its presentation before waiting for
native cleanup. A reopen while cleanup is pending shows a loading view; abandoned
reopens do not create additional native controllers. Only a fully cleaned controller
is reusable. Late initialization of a closed view never starts its package document.
If final Windows retirement wins before a pending reset can submit native work,
it still joins controller acquisition and deletes the late controller's profile.
Unregistering a package closes its live view leases directly, without preparing
their controllers for reuse. An already submitted reset or capture must still drain.

The three-second UI allowance measures presentation responsiveness, not WebView2
startup or browser-process exit. Browser cleanup has a separate **15-second** caller
allowance, including pending initialization, callback drain and reclamation. Final App
shutdown keeps the UI dispatcher running during that drain; its allowance is shared
across generation cleanup and final engine shutdown, not restarted for each step.
Bounded caller waits do not cancel the underlying cleanup. Failed or incomplete
cleanup remains failed and is retained by the cleanup owner. Watchdog expiry permits
bounded App exit, not successful-cleanup acknowledgement or deletion of live data.

On Windows, the compact shared user-data root is under `webview-engines` inside the
configured App state root. The complete shared-root path is limited to **147
characters**: the prior 170-character UDF budget additionally reserves the 23 extra
characters in an independent profile's name. This leaves room for native database/
cache descendants. An overlong root fails before creation
with guidance to shorten `SUNDER_APP_STATE_ROOT`; it is never silently relocated.
WebView2 may defer physical profile-directory removal until its shared process exits.
Final manager shutdown observes held browser-process identities before reclaiming
the shared root. Package unload therefore does not require a sibling's browser
process to exit. A timeout or unreclaimed quarantine is not successful reclamation.

Native renderer/browser failures show an unavailable-view message. Reload acquires
a fresh view; if native recovery fails, restart the App. The shared engine also
shares browser-process failure/resource boundaries; it is not per-package process
isolation. Worker task-host isolation, RPC/Registry permissions and supervision
deadlines remain independent and unchanged.

### Workspace restoration

`shell-state.json` remembers the selected view (or intentionally closed state) in
all five regions, hotbar placement/order, top side widths in device-independent
pixels, top/bottom row ratio, and bottom-column ratio. The middle width is the
remaining space, not an independently persisted constraint. Main-window normal
bounds and maximized/fullscreen mode are recorded separately. A changed or removed
monitor can clamp the restored window to a visible working area.

Side widths have no fixed upper cap: the available workspace and adjacent panes
limit dragging. The middle minimum is 320 DIPs and each visible top side minimum is
180 DIPs. Automatic window compression consumes preferred space above those minima
first; if even the minima cannot fit, they scale together. Window resizing never
overwrites preferred widths. The row ratio is bounded to 10–90%, and the bottom
split to 1–99%, consistently for input, rendering and loading.

Startup and committed package changes reconcile saved views against the completed
App registration catalog. Removed views lose their placement, order, ownership,
hidden-hotbar entries and selections. Their side/bottom regions close, retaining
preferred dimensions. If there is no saved middle selection, or the selected view
was removed, the first eligible view in middle-bar order opens. This also happens
when the first package with a middle view is installed in an empty workspace.
Welcome remains visible if there is no eligible view or the user explicitly closed
the last open middle view and it is still in the bar.

Core Shell mode and explicitly failed App packages do not establish view removal:
their selections and preferences are preserved with availability placeholders.
Runtime identifies those packages but its incomplete App view list is never used
as the view catalog. Legacy version-2 records without ownership are pruned after a
completed catalog without unavailable packages; no package is guessed from a view
id. Maker owner release uses the reconciled catalog, so another owner or an
installed package may continue to supply the same view.

All shell/window writes use one ordered snapshot writer per App session. Debounced
snapshots are captured on the UI thread; workers neither read nor mutate live UI
state. Close-to-hide captures before macOS exits fullscreen, and actual shutdown
flushes the final arrangement before package cleanup. Atomic file replacement
protects against incomplete writes; abrupt process termination is not equivalent
to a completed graceful close.

The V1 boundary does not assume a shared filesystem. Runtime package UI is exposed as bounded, generation-scoped snapshot descriptors and authenticated ZIP streams. Runtime aliases share persistent deterministic archive objects keyed by a source fingerprint and format revision. The App verifies each immutable SHA-256 revision, atomically fills a validated content-addressed cache, and copies it into a generation-owned tree; cache files are never loaded directly. Old generation directories are deleted only after views, services, assembly probes, and load contexts detach. Package and Stack mutations upload bytes to Runtime-owned temporary storage and use opaque handles. Runtime install, dev, staging, workspace, and transfer paths are never returned in API JSON.

Exact-target selection keeps dependency readiness and order while avoiding unnecessary activation. Runtime creates no providers, modules, processes, or collectible load contexts for packages without a Runtime target. App activates only the matching App target while materializing shared dependency content in its closure. Runtime-only and shared-only packages produce App snapshots only when that closure requires their content.

## Startup Arguments

Load a development package folder:

```powershell
Sunder.App.exe --dev-package C:\Packages\MyPackage\bin\Debug\net11.0\sunder-dev
```

Load multiple development package folders:

```powershell
Sunder.App.exe --dev-package C:\Packages\Host\bin\Debug\net11.0\sunder-dev --dev-package C:\Packages\Extension\bin\Debug\net11.0\sunder-dev
```

Connect to an explicit runtime URL:

```powershell
Sunder.App.exe --runtime-url http://127.0.0.1:5276 --dev-package C:\Packages\MyPackage\bin\Debug\net11.0\sunder-dev
```

Point the app at a runtime host executable or folder:

```powershell
Sunder.App.exe --runtime-host-path C:\Sunder\Sunder.Host.Supervisor.exe
```

Argument forms:

- `--local` or `--remote` (use alone to open the local Desktop or an empty remote workspace for this session)
- `--dev-package <folder>`
- `--dev-package=<folder>`
- `--watch` (requires at least one `--dev-package`)
- `--runtime-url <url>`
- `--runtime-url=<url>`
- `--runtime-host-path <path>`
- `--runtime-host-path=<path>`

Environment variables:

| Variable | Meaning |
| --- | --- |
| `SUNDER_RUNTIME_URL` | Runtime URL used by the app and CLI |
| `SUNDER_RUNTIME_HOST_PATH` | Host Supervisor executable or folder used by the app |
| `SUNDER_HOST_PAYLOAD_ROOT` | Release-mode current-user root for versioned Host payloads |
| `SUNDER_APP_STATE_ROOT` | Explicit App V1 state root; Windows browser profiles must fit the native path budget described above |

Default runtime URL:

```text
http://127.0.0.1:5275/
```

## Runtime Host Debugging

Start the runtime host and wait for debugger attach:

```powershell
Sunder.Runtime.Host.exe --wait-for-debugger --urls http://127.0.0.1:5276
```

Start the app against that runtime:

```powershell
Sunder.App.exe --runtime-url http://127.0.0.1:5276 --dev-package C:\Packages\MyPackage\bin\Debug\net11.0\sunder-dev
```

Runtime host also supports:

| Option or variable | Meaning |
| --- | --- |
| `--wait-for-debugger` | Blocks runtime startup until a debugger is attached |
| `SUNDER_WAIT_FOR_DEBUGGER=1` | Enables debugger wait through environment |
| `--urls <url>` | ASP.NET Core URL binding passed through to the web host |
| `--development-allow-non-loopback-runtime-listen` | Development-only override permitting a non-loopback Runtime listen URL |
| `SUNDER_DEVELOPMENT_ALLOW_NON_LOOPBACK_RUNTIME_LISTEN=1` | Environment form of the development-only non-loopback override |

The Runtime defaults to `http://127.0.0.1:5275` and rejects wildcard or non-loopback listen URLs unless the explicitly named development override is supplied. Managed App launches never supply that override. A directly launched Runtime generates its own instance token and atomically publishes private connection information for the current user. On Unix, the connection directory/file modes are `0700`/`0600`; on Windows, the file is under Local App Data and its token is protected with current-user DPAPI.

## Dev Package Flow

When `--dev-package` is used:

1. The app normalizes each dev package folder path.
2. Runtime boots its installed package set independently of App startup arguments.
3. After connecting to the warm Runtime, the App acquires an invocation-owned dev lease and atomically replaces that owner's complete folder/watch set before fetching its initial package snapshot.
4. The runtime host shadow-materializes and validates the selected Runtime package content.
5. The runtime host activates each selected Runtime target by loading a managed module or starting a supervised worker process, including exact Worker V2 targets, and reports active descriptors.
6. The app downloads generation-scoped package UI snapshots without inspecting the dev directories.
7. The app activates app-side package modules and registers package UI contributions.

Each App invocation uses a random owner id and owner token distinct from the Runtime bearer token. Owner mutations carry a monotonic revision, idempotency mutation id, and `RuntimeInstanceId` fence. Heartbeats renew a memory-only TTL lease; graceful App shutdown releases it, and Runtime reaps expired or dead-process owners. Releasing the last owner of an overlay restores an installed package with the same id or removes a dev-only package. Multiple owners may share the same folder, while a package id mapped to different folders is rejected without changing the active session.

With `--watch`, the watch bit is part of that owner's complete desired set; there is no process-global watch intent. Runtime aggregates same-folder owner requests and owns recursive and parent-folder watchers, debounce, stability polling, stage/commit generation fencing, and reload result publication. SSE disconnect does not unload a dev package. The App keeps one cancellable Runtime event subscription and reconciles package UI on its dispatcher when the session generation changes.

Runtime lifecycle events and package logs use authenticated SSE feeds with monotonic sequence IDs, bounded replay, and snapshot fallback after a replay gap. Package log files are discovered and tailed only by Runtime. The App developer log combines its own `AppSessionLog` entries with structured, safely truncated package entries received through the Runtime API; API payloads do not contain package log paths.

Installed package changes still save to local runtime state while dev-package override mode is active. The runtime reports a warning when local changes are saved during a dev-package session.

## Package Icons

Package icons come from package metadata `Icon` asset paths.

Current behavior:

- Installed package descriptors expose package icon asset paths.
- The app turns package icon paths into runtime asset URLs.
- Runtime serves authenticated icon assets through `/api/v1/packages/{packageId}/assets/{assetPath}`.
- Raster icons load through Avalonia bitmap support.
- Package validation requires a matching raster extension and signature before activation.
- Package image icons render directly at full size in package lists/details.
- Glyph fallback uses the first character of the package name.
- Rounded dark icon containers are used only for glyph fallback.
- Icon load failures are written to `AppSessionLog`.

Supported icon formats in current runtime/app paths:

- BMP
- GIF
- ICO
- JPG/JPEG
- PNG
- WebP

SVG and SVGZ are intentionally unsupported for untrusted package icons because the current renderer has no complete script/external-resource sanitizer. Runtime assets do not follow redirects; anonymous media and Registry artifacts reject redirects/final URLs that leave their validated origin.

## Branding

The app uses two different branding assets:

- `app.ico` for Windows executable, taskbar, and window chrome icons.
- `logo.png` for in-app Sunder branding badges.

Do not replace executable/window icons with padded logo artwork. Use `app.ico` for OS chrome and `logo.png` for app branding surfaces.

## Theme Direction

The current app visual direction is graphite/gray with subtle amber accenting.

Package UI guidance:

- Use Sunder semantic resources for shell-sensitive colors, surfaces, spacing, and typography.
- Avoid hardcoding shell palette values in package views.
- Keep package UI independent of `Sunder.App` implementation details.
- Use regular Avalonia controls and layout patterns inside package views.

Semantic theme keys are exposed in `Sunder.Sdk.Avalonia.Theming.SunderThemeKeys`.

Common keys:

- `Sunder.Brush.Background.App`
- `Sunder.Brush.Surface.Base`
- `Sunder.Brush.Surface.Raised`
- `Sunder.Brush.Surface.Workspace`
- `Sunder.Brush.Foreground.Primary`
- `Sunder.Brush.Foreground.Secondary`
- `Sunder.Brush.Foreground.Muted`
- `Sunder.Brush.Accent`
- `Sunder.Brush.Warning`
- `Sunder.Brush.Danger`
- `Sunder.Radius.Medium`
- `Sunder.Spacing.Medium`
- `Sunder.FontSize.Body`

Themes are app-side UI data. They are not runtime packages managed by `Sunder.Runtime.Host`.

## Package Management UI

The package window shows Registry marketplace packages and locally installed packages.

Current package UI actions include:

- browse Registry packages
- view package details and versions
- install from Registry
- install local `.sunderpkg` files
- update installed packages
- explicitly adopt a Registry source for an unmanaged installed package
- enable installed packages
- disable installed packages
- uninstall installed packages
- inspect package readiness and faults
- inspect exact execution-runtime compatibility and repair an unhealthy runtime

Marketplace search and version details send the exact RID and the same complete role profiles that the bundled Host uses for installation. Hub ranks packages with a compatible Listed release first, preserving the chosen sort within each group. Incompatible releases remain inspectable in Versions, with a reason. If the stored `latest` tag is incompatible, the Marketplace offers the best compatible version by exact version. Registries that omit compatibility can still be inspected, but do not enable installation from the Marketplace.

Local installed state, dependency planning and runtime readiness come from `Sunder.Runtime.Host`. Install, update and Stack preview continue to use the Host's own compatibility profile.

You can approve several Marketplace installs or updates in succession. Each job checks
its plan again before applying it. If an earlier job installed the exact approved
package or dependency, the Host verifies and reuses it. Update All keeps the package
selection you reviewed. A new version, permission, runtime download, tracking change
or dependent impact opens a revised review showing what changed. Other approved
jobs can finish while that review is open. A policy denial or failed file check
stops the affected job and reports the reason. Older Hosts retain their original
plan checks and can require a new review after the installed catalog changes.

If an installed package can't close its views and the Host discards the change,
choose **Restart Sunder** in Packages or quit and reopen the App. On that next
launch Sunder opens Installed with only the affected builds' views paused.
Retry the update or uninstall and review the new plan. A replacement build can
open immediately. To resume unchanged views instead, restart normally. This
one-launch recovery expires after a day and does not disable package workers.

Choose **Install from Disk**, review the `.sunderpkg` and any required runtime download,
then select **Trust and install this build**. Approval covers the exact package contents;
a changed build needs fresh confirmation even at the same version. Once installed,
enabled packages run offline across restarts. Use **Disable** or **Uninstall** to stop them.

Current unmanaged packages retain their explicit provenance, including `Unknown`; Sunder never guesses that local bytes came from the configured Registry. Select **Adopt source & update** to explicitly bind an unmanaged package to that Registry's `latest` tag. Dependency planning may replace related packages together, but source adoption remains explicit.

Installed-package details show exact target bindings and runtime compatibility/health.
[Package Runtimes](PACKAGE-RUNTIMES.md) provides .NET/Node installation, updates,
verification, repair and uninstall. Vendor support is distinct from package/platform
policy. Host owns launch fencing, Worker/lease drain, verified-byte repair and reload;
the App does not inspect runtime-store files.

## Build Output Locks

If `Sunder.App`, `Sunder.Runtime.Host`, or `Sunder.Registry.Server` is running, normal build outputs can be locked on Windows.

Use alternate output and intermediate paths for validation builds when needed:

```powershell
dotnet build .\languages\csharp\dotnet\host\Sunder.App\Sunder.App.csproj --no-restore -p:OutputPath=.\artifacts\tmp\sunder-app\bin\ -p:IntermediateOutputPath=.\artifacts\tmp\sunder-app\obj\
```
