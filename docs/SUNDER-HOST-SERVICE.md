# Sunder Current-User Host Service

## Scope

This is the canonical documentation for implemented current-user Host behavior. The Host is the public current-user gateway implemented by `Sunder.Host.Supervisor`; its nested Runtime worker is `Sunder.Runtime.Host`. A direct-loopback standalone Runtime is a development fallback and is not the managed Host.

Opening Sunder in local mode starts its managed current-user Host when needed. Closing a desktop window or choosing **Quit Sunder** leaves it running. A manually stopped Runtime stays stopped when the App reopens or starts at login. Starting automatically at login is opt-in under **Settings → General**.

The Host remains bound to `http://127.0.0.1:5275/`. Optional remote access uses an outbound connection and leaves this listener on loopback. Because loopback TCP ports are not user-namespaced, simultaneous Sunder Hosts in multiple logged-in user sessions are not supported by this first current-user implementation.

Only the default Supervisor listener advertises `companion-loopback.v1`.
While the owner has remote access open, the isolated `/companion/v1/local`
WebSocket endpoint accepts the [Browser companion](COMPANION-RELAY.md#connect-on-this-device)
from the configured HTTPS origin. It checks both loopback addresses, the exact
authority, path and subprotocol, and rejects cookies and authorization headers.
It uses companion authentication and the same admission and session limits as
the relay. Other Host and Runtime requests still require the local bearer token.

No App distribution requires administrator privileges, a dedicated operating-system account, or a companion MSI, DEB, or PKG. Runtime packages execute with the current desktop user's permissions.

## Payload

Each App artifact contains the Host Supervisor and nested Runtime worker under `RuntimeHost/`. Before launch, the App copies that payload into a versioned current-user directory under the platform local-application-data root:

```text
Sunder/host/payloads/host-<version-hash>/
```

The App rejects links and reparse points while staging, preserves executable modes on Unix, and writes the active payload descriptor atomically. This stable location prevents AppImage unmounts, moved macOS bundles, Velopack version cleanup, or App replacement from invalidating a running Host path.

On macOS the App also prepares a verified launch copy at
`Sunder/host/payloads/.active-supervisor/Sunder Supervisor.app`. It swaps the
whole directory atomically. The versioned copies remain available for validation
and pre-submission recovery. The Supervisor has its own Sunder icon and
`dev.sunder.supervisor` bundle identifier. Release packaging checks its Developer
ID designated requirement against the enclosing App's signing policy. The native
launcher loads the self-contained Host from `Contents/Resources`, where the
bundle seals managed files by content. Release packaging extracts the Supervisor
from the Full update package and verifies its signature and launcher against the
DMG source. This also covers updates that drop extended attributes. Moving
from a bare executable to the signed bundle can require a new App Management
approval. macOS controls the decision and the name shown in System Settings.

### App Management on macOS

App Management lets Sunder Supervisor update or delete other apps on your Mac.
On macOS 13 or later, use the setup action in the package that needs access.
The [package permission guide](package-development/SYSTEM-PERMISSIONS.md)
identifies the requesting package. Sunder never asks for this access at startup.

1. Select **Open Settings** next to **App Management**. If the pane doesn't open, go to **System
   Settings → Privacy & Security → App Management**.
2. Drag **Sunder Supervisor** from the small window into the list. **Show in
   Finder** reveals the same verified active bundle if you prefer to drag it
   from Finder. If it is listed already, use the existing switch.
3. Enable the switch, confirm any macOS prompt and click **Done** in Sunder.

macOS provides no supported silent check for this switch. **Done** remembers
that you finished setup for this App profile across packages and upgrades.
Closing the guide or dragging the tile alone doesn't save that preference.
If access fails later, the package can offer setup again on your next request.
The guide needs no Accessibility, screen recording or Full Disk Access permission.

### System permission checks

For [package requests](package-development/SYSTEM-PERMISSIONS.md) the desktop
checks its own access locally. App-managed Supervisors on macOS and Windows
advertise `HostProtocolFeatures.PermissionChecksV1` and check their own process
through authenticated `GET /api/host/v1/permissions/{instanceId}/{permission}`.
The App verifies the connection, Supervisor instance, committed deployment and
returned permission. The route accepts fixed controls only. It cannot open
Settings, change access, inspect an arbitrary PID or request elevation.

### Host upgrades

When the bundled Host version changes, the App:

1. Stages the new payload without changing the active descriptor.
2. Authenticates to and stops the previous Host Supervisor.
3. Starts the staged Supervisor and confirms a compatible ready Runtime worker or the user's durable stopped state.
4. Commits the new active descriptor and removes old payloads.
5. Restores the previous payload only when typed pre-launch evidence proves that the candidate was not submitted. After candidate submission, activation is forward-only: the App preserves the candidate and failure evidence for a later retry instead of rolling back.

Durable Host and Runtime state are not stored with executable payloads and survive payload replacement.

For isolated development, give each session its own `SUNDER_HOST_STATE_ROOT`,
`SUNDER_RUNTIME_STATE_ROOT`, `SUNDER_APP_STATE_ROOT` and loopback port. An explicit
Host state root scopes the launchd label and definition, systemd user unit and
detached launcher marker. The staged payload defaults to `payloads` inside that
root unless `SUNDER_HOST_PAYLOAD_ROOT` is also set. Use the same absolute roots
across restarts. Without these overrides the installed service names and paths
stay unchanged.

## Session Launch

- Windows launches the staged Host Supervisor as an independent current-user process.
- Linux uses a transient `systemd-run --user` service with restart-on-failure and falls back to `setsid` when no user systemd manager is available.
- macOS submits a `launchctl` job in the current login session from an app-private definition.

The optional login registration runs the installed App with a single argument. `--background` uses normal Host installation and startup checks without creating an Avalonia lifetime or activating a desktop. `--open-at-login` takes the usual desktop path. Neither mode rebinds a running Host at a different address on sign-in. You can still choose **Start Host** to change its address later. A stopped Runtime stays stopped until you choose **Start Runtime**. The entry contains no credentials, development paths or versioned Host path.

The current user's registration is the `Sunder` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` on Windows, `~/Library/LaunchAgents/com.younics.sunder.login.plist` on macOS, or `autostart/com.younics.sunder.login.desktop` under the XDG configuration directory on Linux. Turning off startup removes the matching entry. Windows uninstall also removes it. Disable startup before moving or deleting an AppImage or macOS app bundle. An externally removed entry stays removed.

### Identifying background processes

**Sunder Supervisor** owns the session and **Sunder Runtime** manages packages.
Each active package has its own `Sunder Worker (<package ID>)` running in
the selected .NET or Node runtime. With twelve Workers the background session
has fourteen Sunder processes, excluding OS services and package-created children.
The Runtime communicates directly with each Worker and owns its durable lease.

On Unix, the Supervisor launches each Worker in its own session. A short-lived
`Sunder.Host.Guardian` process waits for Runtime authorization and then becomes
the Worker, keeping its PID. The Supervisor drains the group on root exit or
Runtime loss. Standalone Unix development sessions start one shared Guardian
when the first Worker starts. On Windows the Runtime creates each Worker
suspended in a separate kill-on-close Job and authorizes it by resuming its
primary thread.

- **macOS:** Search for `Sunder` in Activity Monitor. The desktop build supplies
  the Sunder icon for the Supervisor, Runtime and managed Workers.
  Node sets its own process title and retains its launcher icon. Background
  registration uses an optional Launch Services entry point. If unavailable,
  process tools can show the executable name instead.
- **Windows:** The background Host processes show as `Sunder Supervisor` and
  `Sunder Runtime`, or `Sunder.Host.Supervisor.exe` and `Sunder.Runtime.Host.exe`
  in tools that show image names. Workers retain the signed vendor launcher identity.
- **Linux:** Tools that read `/proc/<pid>/comm` show `Sunder Supervis` (the
  15-byte limit), `Sunder Runtime` and `Sunder Worker` for
  managed Workers. For Node, use the command line to see the full Worker title.
  Desktop icons depend on the process viewer.

For managed Workers on macOS and Linux the Host uses a startup hook that clears
its configuration before package code runs. Workers that disable startup hooks
keep the launcher name. The Runtime startup log records both PIDs for each
package. Match PIDs from the same activation when comparing resource usage.
Recovery checks the executable and process birth identity independently of
display names.

### Idle activity

The Guardian watches its parent and Runtime independently watches the Worker
using `kqueue` on macOS or a process descriptor on Linux. If the OS denies
the native watch, the Guardian checks its parent every 50 ms and Runtime
uses the standard process wait. Parent loss still terminates the process
group even if a Worker blocks or ignores its input.

Automatic execution-runtime checks group identical requirements for each
installed runtime. The Host checks vendor metadata outside the package
operation lock. It only reads and verifies installed package files for a
potential update, after reacquiring the lock. Download and activation still
require current bindings, valid update selections and enabled automatic updates.

While the desktop is open, policy supervision checks the gateway and private
Runtime every second. The status bar refreshes its display details about every
ten seconds while the same Runtime remains healthy. A change in supervision
or connection identity restores the two-second checks. **Refresh** is immediate.

Compare idle measurements with the same packages, view and network conditions.
Separate startup and update activity from sustained idle time. Measure CPU time
and wakeups for the entire process tree, then repeat after exiting the desktop.

## State And Authentication

Host state defaults to:

```text
<LocalApplicationData>/Sunder/host/v1/
```

Runtime-worker and package state defaults to:

```text
<LocalApplicationData>/Sunder/runtime/v2/
```

The Host Supervisor creates a stable Host identity and a new external bearer credential when it starts. The private connection document is available only to the current user. Windows protects its token with DPAPI CurrentUser; Unix connection directories and files use current-user-only modes. App and CLI clients resolve this Host connection before the direct standalone Runtime connection.

`RuntimeWorkerCoordinator` is the sole mutable owner of the Runtime worker process, private IPC and pipe leases, worker connection publication, durable lifecycle state, termination, and crash recovery. The stateless `RuntimeWorkerLaunchProbe` creates launch metadata, returns a launched process for immediate coordinator adoption, and borrows process and diagnostic handles only while probing readiness; it never retains or disposes those resources or mutates lifecycle state. Authenticated Host shutdown remains available for App-owned payload replacement.

Only an App-managed Supervisor advertises `app-managed-quit.v1` for older clients.
That endpoint still requires the correct Supervisor instance. Current desktop
Quit does not send a Host shutdown request. While the desktop drains, the
App bridge reports `Unavailable` (`rpc.app.stopping`) for ordinary package
calls blocked by shutdown. Caller cancellation stays distinct. The retiring
package can still complete authorized cleanup within its deadline.

### Shared shell selection

The optional Runtime feature `shell-navigation.v1` lets authenticated clients
share selected package views. Each of the five panels holds a package ID and
view ID, or is empty. The middle panel can remember an explicitly closed
view. The primary view, when supplied, identifies one of the open views for
compact displays. Window dimensions, scroll positions, credentials and the
selected Host stay on the device.

1. Read `GET /api/v1/shell/navigation`. Revision zero means the Host has no
   saved selection. Subscribe to Runtime events from the returned `sequenceId`.
   Read again on `ShellNavigationChanged`, a replay gap, or a new Runtime
   instance. Other Runtime events advance the cursor independently of the
   selection revision.
2. To replace the selection, `POST` a JSON object to the same route with
   `runtimeInstanceId`, `expectedRevision`, a fresh `mutationId` and the full
   `navigation`. The request limit is 32 KiB. A successful response includes
   `acceptedRevision` and the current snapshot. Within the last 64 commits
   on this Runtime, an exact retry returns the original accepted revision.
   A reused ID with different input or a stale revision returns HTTP 409 and
   the current snapshot in `details`.
3. After a lost response, read back the selection and `lastMutationId` before
   deciding whether to make another change. A Runtime replacement rejects
   requests for the old instance, even when the revision still matches.

The Runtime stores the committed selection in `catalog/shell-navigation.json`
and preserves it across data-safe resets. A remembered view grants no access.
Resolve both IDs against the current authenticated package registrations
before displaying anything. A missing presentation on one client must not
erase another client's selection.

#### Desktop behavior

Desktop reads the selection for the authenticated Runtime before attaching
the first package views. With no committed selection it uses the device's
initial layout. Opening the shell, resizing a panel or receiving another
device's selection never publishes a change. Safe mode and sessions with
development package folders use local selections. Older Runtimes that lack
`shell-navigation.v1` continue to work locally.

After reveal, Desktop refreshes the selection on connection, reconnect,
snapshot and navigation events. Only affected panels change. For example,
closing a view on one device cancels a pending switch in that panel on
another device. When a user opens a view, Desktop marks it as primary for
compact clients. Edits to other panels preserve selections that this device
cannot display. The Host stores view identities only; navigation parameters
and package-specific data such as the active conversation have separate
lifetimes.

Desktop serializes writes against the last confirmed revision. A conflict or
an uncertain reply forces a fresh read, even if the first read fails. Desktop
discards queued changes from that attempt. The user can select again after
the refresh. Changing Hosts or replacing the Runtime retires the previous
selection session. A new session uses the replacement catalog only after it
has been published successfully. While displaying a nonlocal catalog,
Desktop preserves the local Host's saved package layout on disk.

## Package Session Startup

The Runtime worker validates the complete package dependency graph before activation. It prepares independent packages concurrently and partitions valid packages into stable dependency waves. The required-provider scheduler can start a Worker as soon as its package dependencies and required providers are ready. It need not wait for unrelated Workers or additional provider alternatives. The trace records each wave from the first new Worker start through the last new Worker becoming ready, so waves can overlap. Continuing Workers do not count as new starts.

Publication remains sequential. Runtime commits the candidate generation after its Workers are ready. A candidate failure cancels pending starts, stops attempted Workers in reverse order, and leaves the previous generation recoverable.

Revoking a required portable view action keeps that package's presentation unavailable across restarts. The Runtime can still start and recover its Worker when the required provider is present and compatible. The package stays `Degraded` until all required actions are granted again. Both Desktop and paired clients must open a new view. Required Worker permissions and provider compatibility remain prerequisites for Worker startup.

Package preparation and Worker startup have separate conservative concurrency limits. Both default to `2`, accept integers from `1` through `8`, and can be configured for the Runtime process with:

| Command-line option | Environment variable |
| --- | --- |
| `--package-preparation-concurrency <1-8>` | `SUNDER_PACKAGE_PREPARATION_CONCURRENCY` |
| `--package-worker-startup-concurrency <1-8>` | `SUNDER_PACKAGE_WORKER_STARTUP_CONCURRENCY` |

An explicit command-line value takes precedence over its environment value. These controls bound work; they do not alter dependency ordering or generation commit semantics.

For startup diagnostics and benchmark evidence, `SUNDER_RUNTIME_TRACE_PATH` enables append-only NDJSON from the Runtime process. Trace schema `2` preserves the canonical `package.session.load.started` to `package.generation.committed` interval and records source discovery, graph planning, projection-cache lookup/build, projection preparation, exact execution-runtime binding, Worker wave boundaries, process start, protocol readiness, candidate readiness, and a terminal commit or failure. Package events include monotonic elapsed time, queue/active duration, byte counters, cache result, activation identity, exact runtime identity, process ID/birth identity, outcome, and generation correlation. The trace contains no package file paths, process arguments, credentials, or environment values.

### Workspace ownership after interruption

Worker V2 starts against the `runtime/v2` profile. The Host acquires its exclusive
Runtime lease and reconciles orphaned execution processes before launching a writer.
It passes the existing package workspace in `host.activate`, after the preceding
writer and its calls have retired. A failed candidate cannot rewind files or
Host-mediated writes made by an owner. Each package recovers its own interrupted
operations before opening dispatch. Only declared key migrations use a completion
journal. Installed-catalog and immutable package-payload transactions are separate.

The default V2 profile starts empty; the Host does not import or repair a V1 profile.

## Distribution And Removal

- The Windows App release workflow requires Azure Trusted Signing for the Velopack `Setup.exe`.
- The macOS App release workflow requires Developer ID signing and notarization for the DMG containing `Sunder.app` and an Applications shortcut.
- Linux distributes an unsigned Velopack AppImage.

App updates require no elevation. The updated App stages and activates its matching Host payload on the next start.

Windows uninstall stops the current-user Host and removes staged executable payloads. Deleting a macOS app bundle or Linux AppImage has no operating-system uninstall callback; Host and Runtime state remain user data, and a running Host naturally ends with the login session.
