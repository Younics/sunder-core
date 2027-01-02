# Self-hosting the companion relay

**Preview.** Desktop and Browser offer three ways to use a
[Sunder Host](SUNDER-HOST-SERVICE.md):

- **This device** opens the local workspace without pairing or an account.
  Desktop works offline. See [local Browser access](#connect-on-this-device).
- **Pair a device** uses a private LAN or VPN connection. The pairing stays
  on the endpoints. No account or relay is involved.
- **Sync devices** uses [Sunder Tunnel](https://github.com/Younics/sunder-tunnel)
  for Hosts explicitly linked to Hub. Linking and syncing require an
  authenticator app. Signing in alone does neither.

This preview supports pairing, shared navigation, the installed package
catalog and isolated Browser presentations on both companions. Compatible
views can call package services on the Host. The owner can also approve
package and Stack management independently for each device.

## Try the complete connection locally

Clone Sunder Tunnel separately and follow its
[build and test instructions](https://github.com/Younics/sunder-tunnel#build-and-test).
From the Core checkout with the repository's .NET SDK, set `TUNNEL` to the
absolute path of that checkout:

```sh
dotnet restore languages/csharp/dotnet/tests/Sunder.Host.Supervisor.Tests --locked-mode
dotnet test languages/csharp/dotnet/tests/Sunder.Host.Supervisor.Tests -c Release --no-restore \
  --filter FullyQualifiedName~CompanionRelayTests \
  -p:SunderTunnelAssembly="$TUNNEL/artifacts/tunnel/Sunder.Tunnel.dll"
```

This runs the specified relay assembly on loopback with a pinned disposable
certificate. The tests pair devices and exercise a real Runtime, registration
loss, reconnect, revocation and rejection of management requests. Only use
an assembly you trust. Without `SunderTunnelAssembly` the tests use paired
loopback WebSockets and simulate registration. Tunnel's own tests cover
HTTP/1.1 and HTTP/2, origin checks and wire limits. Neither suite requires
a public address or an installed Sunder instance.

## Configure a relay

1. Choose one HTTPS origin you control. The example `https://companion.invalid`
   is a reserved placeholder. Use lower-case ASCII DNS labels and an optional
   non-default port. Omit the trailing slash, user information, path, query
   and fragment. The origin can be up to 115 characters.
2. Set `SUNDER_COMPANION_ORIGIN` to that exact value in the environments of
   the relay, the Supervisor and each Desktop before starting them. Desktop
   passes its setting to a Supervisor it starts. Restart an already running
   Supervisor to pick up changes. The default is the reserved placeholder.
3. Follow the [Tunnel self-hosting guide](https://github.com/Younics/sunder-tunnel#self-hosting)
   to configure an HTTPS endpoint and run the server.
   The relay accepts only secure WebSocket upgrades. Keep the Host's management
   listener on loopback. Never expose that listener through a reverse proxy.
4. Route only `/<route>/listen` and `/<route>/connect` WebSocket requests to
   the relay. Preserve the exact path and `Origin` header, keep TLS enabled,
   and send both sides of a route to the same process. The relay stores
   waiting sockets and active pairs in memory. Restarting it disconnects
   pairs; an open, linked Host registers again automatically. A Host that
   only allows direct access never registers with Tunnel.

The relay has bounded registrations and buffers. Anyone can create a fresh
route with their own credential. Limit connection and registration rates at
ingress before offering a shared service. Disable logging of request paths,
headers and payloads. Never log pairing links.

## Add the Browser companion

Serve the Browser shell independently of the relay under the chosen HTTPS
origin. Restrict write access to trusted publishers: a party that can replace
the client can read data after decryption. The relay has no static file handler.

Use the `wasm-tools` workload. Create a UTF-8 text file containing the reviewed
origin on one line. Pass its absolute path at publish time and use an empty
output directory:

```sh
dotnet restore languages/csharp/dotnet/host/Sunder.Browser --locked-mode
dotnet publish languages/csharp/dotnet/host/Sunder.Browser -c Release --no-restore \
  -p:SunderCompanionOriginFile=/path/to/companion-origin.txt -o artifacts/browser
```

Serve `artifacts/browser/wwwroot` at the root. Return `index.html` directly
for `/` and `/<route>` with no redirect. Keep missing assets as errors. Serve
`companion-origin.txt`, the document and the service worker with `Cache-Control:
no-store`. Use `Referrer-Policy: no-referrer`. Restrict scripts to the published
application and the exact hash of its inline bootstrap, allow WebAssembly,
restrict connections with `connect-src`, and forbid embedding
the shell (`frame-ancestors 'none'`). Allow only the exact presentation frame
as a child, for example `frame-src https://companion.invalid/presentation.html`.
For in-app QR scanning, permit the shell to request video from this device
with `Permissions-Policy: camera=(self), microphone=()`. Keep camera and
microphone disabled in package frames.
Allow the shell origin, the local workspace endpoint and the direct
WebSocket port and path. The `/local` path supports older loopback pairings.
Include WSS and the Hub exchange for [optional Hub access](#sign-in-with-hub).
For example:

```text
connect-src 'self' wss://companion.invalid ws://127.0.0.1:5275/companion/v1/workspace ws://127.0.0.1:5275/companion/v1/local ws://*:5276/companion/v1/direct https://hub.sunderapp.io/api/v1/remote/connect
```

Replace the example WSS origin with your own. The built-in Hub accepts only
its configured companion origin. Direct pairing needs no Hub configuration.
CSP cannot restrict the wildcard to private addresses. The client accepts
only canonical private IP literals from the invitation. Omit paths for
features you do not offer. Keep these destinations out of the package frame policy.

Serve `/presentation.html` directly, without redirects, on the shell origin.
This is a trusted bootstrap for an **opaque** frame. Give this one resource
its own `Content-Security-Policy` response header:

```text
sandbox allow-scripts; frame-ancestors 'self'; default-src 'none'; base-uri 'none'; form-action 'none'; script-src 'unsafe-inline' blob: 'wasm-unsafe-eval'; style-src 'unsafe-inline'; img-src blob: data:; font-src blob: data:; worker-src 'none'; connect-src 'none'
```

Keep the bootstrap and shell scripts out of caches. Never serve package
scripts or documents on this origin. The companion transfers verified bytes
directly to the isolated frame. Desktop uses the same bootstrap inside a
private loopback document with native messaging disabled.

The bootstrap clears the invitation or local launch from the address bar before it fetches
the origin file. It verifies that the file matches the current origin before
loading the application. A link cannot change the configured destination.

## Pair and disconnect

Sunder opens the workspace directly. If the main pane is empty, **Welcome
to Sunder** shows **Browse Stacks** and **Browse Packages** when connected.
Use **Pair a device** there, or **Choose a device** when disconnected, to
open **Devices**. The same popover is available from the top bar. On compact
screens the welcome action opens the menu with the popover already visible.
You can also open the menu and select the device name.

1. On the Host computer, open **Devices → Remote access**. Check the
   companion origin and confirm you want to allow other devices. Choose
   **Set up remote access** once, then **Open access** on subsequent starts.
2. Select **Find addresses** or enter up to four comma-separated private
   IP addresses belonging to this Host. Keep only the LAN and VPN interfaces
   you want to share. Choose **Allow direct connections**, then **Pair a
   device**. Each QR code or private link works once for up to two minutes.
   The fragment holds the addresses, Host identity and invitation secret.
   Share it only with the intended device.
3. In Browser, open **Devices → Add device**, select **Scan QR code**
   and allow camera access. Center the entire code in the preview. Scanning
   happens on this device and stops when you leave the page. You can also
   open the private link or paste it under **Use pairing link**. Choose
   **Pair device** to send the request. Device names are optional. This flow
   needs no account or authenticator.
4. On the Host, choose **Approve device** only for the request you just made.
   If you are unsure who opened the link, compare both fingerprints under
   **Connection details** on the two screens or cancel the invitation. Approval
   grants access to packages, conversations and settings. Leave package
   management unchecked unless you trust this device to install and run code
   on the Host. Leave Stack management unchecked unless you trust the device
   to share package data and change setup.
5. Reconnect through **Devices**. **Forget device** removes
   a saved profile on one device. **Revoke** on the Host disconnects all
   sessions for that enrollment. **Turn off remote access** closes every
   remote session and preserves pairings. When reopening access, enable
   the desired interfaces again. If none of the saved addresses still
   reaches this Host, revoke the old grant, forget it and pair again.

Direct access supports private IPv4 networks (`10.0.0.0/8`, `172.16.0.0/12`,
`192.168.0.0/16`), shared addresses (`100.64.0.0/10`, including Tailscale)
and IPv6 unique-local addresses. Enter IP literals without a port, DNS name
or scope ID. To use a VPN away from home, include the Host's VPN address
when pairing and allow the client's VPN traffic to reach TCP port 5276.
Keep that port private. The listener serves only the direct WebSocket path.
The peers verify pinned keys inside TLS 1.3 before sending the invitation
secret or application data. A failed direct connection never tries Tunnel.

Browser may ask for local network permission. Some browsers block WebSockets
from an HTTPS page to a private address. If the browser blocks this connection,
use Desktop for direct access.

To change relays, turn off access, update the settings, restart Desktop and
the Supervisor, and verify the new address. Use **Replace keys or change
relay** and pair each device again. A changed setting alone cannot move
existing registration credentials. To keep using the original pairings,
restore the original setting before replacing keys.

### Connect on this device

Normal Desktop launches open the local workspace, including after a remote
session. You can leave **Remote access** off when using this computer.

#### Installed workspace preview

On Windows, an App built with the installed shell opens its local Avalonia
workspace in a private Edge or Chrome window. **Welcome to Sunder** works
with no installed packages, hosted site, pairing or Hub account. If the
browser is missing or the handoff fails, the native window opens instead.
Other platforms keep their native startup. With a matching Supervisor you
can also use **Devices → This device → Open in browser**.

Launch Desktop again to open **Devices** without disturbing the current
workspace. The native picker checks the Runtime on opening and on refresh.
Choose **Manage Host and Runtime…** in this computer's details or **Manage
packages…** in Welcome to open the full native shell. Closing the workspace
ends the launcher session unless the native shell has taken over. An accepted
**Manage packages…** request finishes opening even if you close the browser
during startup. Closing the browser discards any further queued requests.
The Host keeps running.

Packages opens on **Installed**. You can inspect local packages without
contacting the Registry. Choose **Marketplace** to browse or **Refresh**
to check for updates. Opening native management this way skips the startup
package update check and waits for the configured interval before the first
automatic App update check. The browser keeps the workspace selection.
Installing or enabling a package leaves its native views closed until you
choose one. You can use those views independently in the native window.

Opening a package, Stack or `sunder://` link goes through the
native handlers, including confirmation for `sunder://workspace/open`.
Background startup, `--remote` and explicit development options keep their
usual behavior.

The window keeps its access key in memory. Reopen Desktop after a reload
or Supervisor restart. The Supervisor remembers the local profile,
appearance, pins and pane layout for this Host in private storage. A failed
save leaves changes in this window only. Open a new window before trying
again. The local workspace has no access to the browser's saved pairings.

The installers carry the checked client inside the bundled Supervisor.
To build it locally, install `wasm-tools`, set `CHROMIUM` to a supported
Chromium executable and run `python3 -B scripts/ci/core_ci.py browser --scope
app --work artifacts/desktop` with an unused output directory. The App
packaging scripts use that directory. For a development build, pass
`-p:SunderDesktopShellRoot=<absolute path to artifacts/desktop>` to the
matching `Sunder.App` Release build. Only use trusted, matching output.
The build embeds a fixed selection of files and a separate Desktop entry
point. It excludes the hosted entry point and service worker. Ordinary
development builds without that property keep their native startup.

The primary launcher verifies the bundled and installed Host files while
Avalonia starts. On Windows, it opens up to eight files concurrently and
hashes their bytes in the original order. After the managed Host authenticates,
the launcher rechecks the installation before using that deployment. The
same connection state and services support native management and fallback.

The authenticated owner requests `desktop-workspace.v1`. The Supervisor
opens a separate, temporary IPv4 loopback listener. It serves the embedded
files and `/companion/v1/desktop` only. A private launch file carries a
single-use, two-minute ticket. The page removes the fragment before loading
the application. The shell checks the Supervisor key and proves the Host,
Supervisor instance, ticket and browser key over the encrypted channel.
A separate instance of the native executable receives the launch over
a private pipe, removes the file after authentication and owns this
browser's temporary profile. Closing Desktop or losing the pipe closes
the window and removes its profile. A new launch replaces the previous
window's access. Loss of the launcher's authenticated connection to the
Supervisor retires the listener. Two minutes without a connected browser
session also ends it. On Windows, a private job contains the browser and
its helpers. The browser uses its own profile and temporary directories.
Only the launch listener is configured for direct HTTP access. It rejects
proxy requests, including CONNECT and absolute request targets. The shell
also restricts connections with its content security policy.

The installed shell can ask Desktop to show **Devices**, **Remote access**
or **Packages**. The launcher checks the current Host and window before
opening native controls. Installation, device changes, credentials and
approval stay in those controls. Package frames have no access to these
window requests.

If the Runtime is stopped at launch, choose **Start Runtime** in Welcome.
If it stops while you're working, open **Devices → This device** and
choose **Start Runtime**. The Supervisor checks the deployment generation
before accepting the start. **Reconnect** checks again without starting anything.
Paired, hosted and package connections have no access to this start operation.

#### Hosted Browser

With the standard Supervisor build, use the default local Host address
`http://127.0.0.1:5275/` to make the workspace available in Browser.

Choose **Devices → This device → Open in browser** in Desktop. You can
also choose **Devices → This device** in Browser and confirm in Desktop
when the system has registered Sunder links. This request has no arguments
or return address. Only confirm a request you just made. Desktop opens
the configured HTTPS origin in your default browser. Allow local network
access if prompted. Never share the launch link.

The Supervisor issues a single-use ticket valid for two minutes through
authenticated local management. The Browser presents it over an encrypted
loopback channel pinned to that Supervisor. A sealed browser key resumes
the workspace automatically while that Supervisor runs. A new accepted
launch replaces the previous browser. Restarting the Host requires a fresh
launch. This creates no paired device and grants no remote management,
package installation, Stack management or protected settings permissions.
The local session is independent of remote access and Hub.

An open workspace can stay connected without internet. Opening Browser
or a new presentation still needs the HTTPS shell resources. For offline
startup, open Desktop locally.

### Saved Host availability

Opening **Devices** checks each saved Host in turn. Opening Sunder alone
doesn't contact your saved remote Hosts. **Available**
means the Host authenticated and its Runtime is running. **Runtime stopped**
means you need to start the Runtime on that computer. **Offline** means
the check couldn't confirm access. Choose **Refresh** to try again.
The Browser checks again when you return to the list after going offline
or hiding the tab. These checks do not open your workspace, load package
views or send pairing requests. Select a Host to connect, or open its
details and choose **Switch device**.

## Sign in with Hub

Sync is optional, including when you are already signed in. Hub requires
verified authenticator MFA for linking, device authorization and management.
If you have no authenticator, set one up in Hub before continuing. This
requirement applies to sync operations. Local and direct access work without
an account.

1. On the computer you want to share, open **Devices → Remote access**,
   open access and choose **Link to Hub**. Finish sign-in and two-factor
   verification with Clerk in your browser. Choose **Continue to Sunder** only
   if you started the request on this computer. Review the name and approve
   sharing on the local Desktop.
2. On another device, choose **Sync devices** in **Devices → Sunder Hub** or your
   connected profile. From local Desktop, use **Devices → This device →
   Sync devices** and confirm the restart. Finish sign-in with Clerk.
   Return to the original window. No code or account reference needs to be
   copied between windows.
3. Select a linked Host. The connection automatically uses Sunder Tunnel.
   **Refresh linked Hosts** adds newly linked Hosts or renews access.
   If the same Host was paired directly, sync creates a separate key,
   view library and permission grant. **Devices** prefers the synced entry
   and an active direct connection switches to it. Removing the synced key
   reveals the independent direct pairing again. A Tunnel outage never
   switches permissions or falls back to another grant.

**Manage in Hub** lets you unlink a Host or revoke a device across linked
Hosts. It is available even if a first sign-in was interrupted. To tell two
devices with the same name apart, open **Connection details** in Hub and
compare the device fingerprint for a Host with **Profile → Connection details**
on that device while connected to the same Host.

Each synchronized session needs a live Clerk session and ongoing
authenticator enrollment. The Host checks at connection and renews access
within 60 seconds. An expired session, rejected check or unreachable Hub
ends synchronized access. If a saved enrollment was revoked, forget it
before signing in again. If sign-in was interrupted, review the devices in
Hub before retrying.

On the local Host, **Revoke** immediately blocks the selected enrollment.
**Disconnect Hub** ends all synchronized sessions on this Host. Remove its
listing in Hub before linking it again. Guest pairings remain independent.

### What Hub can see and authorize

Hub keeps account and session identifiers, linked Host and synced device names,
routes, public key fingerprints and enrollment identifiers. Sync never uploads
the list of direct pairings, their addresses or device keys. A new client generates
a separate private key for each Host. The Host checks that the key presented
inside the encrypted connection matches the exact enrollment authorized by
Hub. The relay and directory do not receive package data, conversations,
settings or private keys through this protocol. Linking delegates authority
to admit new devices to Hub. A compromised Hub could authorize a new device
to read Host data, though it cannot decrypt previously captured sessions.

The sign-in response returns automatically to the configured companion
origin or a temporary Desktop loopback listener. The initiating window holds
a single-use verifier. The response expires within five minutes and the
window stops waiting after ten minutes. Browser clears the URL fragment
before loading other resources, forwards the response to the waiting window
and skips application startup. Only the intended Hub exchange accepts a
cross-origin POST. It sends no cookies, Clerk session token or referrer.

## Connection recovery

If a connection drops, the workspace stays on the current screen.
**Reconnecting…** replaces the status beside the lower-left dot. If the
Host is offline, the Runtime is stopped or three attempts fail, the same
label becomes a clickable **Reconnect**. On a narrow screen the
status row appears only while connecting or disconnected. A synchronized
connection also retries when the network returns. A local connection or a
direct LAN or VPN pairing can keep working without internet access.

The window retries the same Host, key and route. An explicit disconnect,
device switch, forgotten pairing or suspended session cancels pending
retries. A retry never redeems a launch ticket or pairs a device.

The shell keeps your pane layout, open section and local edits such as
the profile name and Settings search. On supported browsers, installed
Desktop can show a dimmed, noninteractive image of a visible local pane
for up to ten seconds. Resizing or hiding the window clears the image.
Paired sessions and private editors never show these images. Otherwise
panes show their titles while the connection is down.

The shell closes the previous package documents and checks the Host's
current selection, installation and permissions before opening replacements.
On installed Desktop, a visible local package view can opt in to recover
an unsent text edit. The shell keeps it in memory for up to 30 seconds.
Hiding the window, changing devices, starting a package operation or
changing the selection discards the handoff. This includes switching
away and back while disconnected. Other unsaved changes can be lost.
Check the result of an interrupted change before submitting it again.

The local presentation bootstrap offers `sunderPresentationDraft(capture, restore)`
only to hotbar views. Register once before reporting ready. During a transient
disconnect the shell retires the service channel first. `capture` may return
a string of at most 16,384 UTF-16 code units within the normal bounded close.
The shell offers it once, before input, to the same Host, Runtime generation,
package source, projection, view and pane after fresh authorization. Both
callbacks are synchronous. The package must verify its current editor and
selection, protect newer edits and exclude credentials, attachments, commands
and submissions awaiting confirmation. Restoring text must never trigger a
service request or submit a form.

In the native app, **Reconnect** checks the selected address immediately.
It leaves an address being edited in Devices untouched. The app continues
to check availability in the background. Use the controls in **Devices**
to start a stopped Host or Runtime.

## Compact navigation

In a connected window up to 900 units wide, use the menu button or swipe
from the left edge. Select a view to open it, or choose **Edit pins** and
tap views to add or remove their shortcuts. The top bar scrolls sideways.
Tap the dimmed page, swipe left or press Escape to close the menu.

The drawer lists available views across all pages of the Host catalog.
Opening it does not launch any package. The Host provides the declared
artwork from verified installed assets. Saved pins always resolve against
the current view list. Your pin choices and optional display name and
thumbnail are local to this pairing. Forgetting the Host removes them.

Select the connected device in the footer to check other pairings, switch
Hosts, disconnect or **Add device**. Reachability checks authenticate the
saved device without opening any of its packages. Pairing and reconnecting
work without a Registry account.

### Wide workspace

Above 900 units, Browser and paired Desktop show the Host’s workspace. The
top toolbar has Stacks, Packages, Settings, a view list, middle shortcuts,
Devices, activity and profile. Each side rail has a top and a bottom group.
Choose a shortcut to open or collapse its pane. Drag it to another group
to move the view. Use a splitter or focus it and press the arrow keys to
resize. Double-click a splitter to restore its default.

The Host shares the selection in each of the five regions. Sizes, shortcut
order and closed views’ last positions stay on this device. When the window
narrows, the primary view can stay open. Returning to the wide layout
restores the other selected views from the Host. Opening Settings doesn't
change the shared selection. Press Escape or use the close button to return.

The device name beside the bell opens **Devices**. Desktop always offers
**This device**. Returning to it or leaving it requires a confirmed Desktop
restart. A switch to a saved pairing is valid once, for two minutes. If the
pairing has changed or the switch expires, choose the Host again. In Browser,
choose **This device** to [open the local workspace](#connect-on-this-device).
A label from an older client
cannot select a connection or grant access.

### Settings on this device

Open **Settings** from the toolbar or the compact menu. On wide screens,
the menu stays on the left. Select another package there to switch editors,
or drag the divider to resize the menu. On narrow screens, Settings opens to
the menu first. Choose **Appearance** or a package to see the full-width
editor. **Back** restores your position, expanded groups and search.

In **Appearance**, choose **Dark** or **Light** for the Graphite theme.
**Reduce drawer motion** skips the slide when the menu opens or closes.
Browser also respects your device’s reduced
motion setting. **Reset** restores the default theme and motion settings
and keeps your profile, pins and pane sizes.

These choices stay on this device for this pairing. Choosing **Disconnect** restores
the default appearance. Reconnecting restores your choices, and forgetting
the Host removes them. If storage is unavailable, changes last for the
current session. Changing themes keeps open views running. Views built with
older tooling pick up the new theme the next time they open.

Under **Packages**, select a package name to open its settings. Select
the arrow beside it to show dependent packages. For example, expand
**AI Agent** to find **LM Studio**. Sunder follows required dependencies
just as it does on local Desktop. Independent packages and packages with
no single settings parent stay at the top level. Older Hosts show a flat
list. With more than six packages, search by name, package ID or a shared
setting’s label to reveal matches inside collapsed groups.

Close Settings to return to the workspace. On a phone,
Sunder keeps the primary view open behind Settings while it remains selected
and available. Opening a settings panel leaves the Host’s shared selection
alone. Changes you save inside it can affect the package on every device.

### Share individual settings

On local Desktop, open **Devices → Remote access → Settings permissions**
for the paired device. Check the device key, package ID, version and build.
Select up to 32 settings and choose **Save permissions**. The device
disconnects. Reconnect with its saved key to use the new permissions.
Choose **Select none** and save to remove them, even if Runtime is stopped.
Changing the package build or the field declaration requires fresh approval.

This permission starts empty for both guest and Hub devices. It is
independent of package and Stack management. Packages with their own App
keep their existing settings page, even if the App targets a different
platform. For packages without an App, you can also share individual
text, switch and list settings. Use local Desktop for multiline values
and large forms. Shared values must fit on one line and in a 4 KiB request
after JSON encoding, with a maximum of 2,048 characters.

On the paired device, open **Settings** and select the package. If it has
both its own editor and shared secrets, choose **Credentials**. Sunder
shows whether each selected secret is saved when you open it. You can
replace it or, where allowed, choose **Clear… → Clear value**. Sunder
never sends the saved secret back. The package on the Host can use the
new value. Enter credentials only for packages you trust.

The shell requests labels first and reads a single field when you open it.
Each edit expires after two minutes and can be saved once. If someone
else changes the same settings document, reopen the field before saving.
After a connection loss, check the setting before trying again.

## Manage packages

**Packages** shows enabled packages, the installed catalog and the Host's
Marketplace. **Stacks** lists contributors and lets you browse the catalog
and inspect requirements. Browsing uses the Registry configured on the Host.
The companion cannot choose a Registry origin or supply a download URL.

Package management is off by default. Hub sign-in cannot grant it. After
the device connects, open **Devices → Remote access → Package permissions**
on the local Host and review the device and key. Changing its permission
closes that device’s sessions. Reconnect with the saved key. This permission
controls installation and package lifecycle changes. Devices without it can
still use package views, including their supported settings.

With approval you can install a compatible release, follow a tag or pin
a version, adopt a source, enable, disable, update or remove packages.
Check the version, dependencies, permissions and impact on other packages
before confirming. The Host keeps the plan, checks it again and accepts
each confirmation once on the original connection. If the connection
drops during a change, reconnect and check **Installed** before trying again.
Runtime and remote access administration stay on the local Desktop.

## Manage Stacks

Each Host has a shared library. On the local Desktop, open **Devices →
Remote access → Stack permissions** for a paired device to grant or remove
access. The permission starts off, including for devices linked through Hub.
Changing it disconnects that device. Reconnect to use the new permissions.

- **Stacks → Marketplace → Save to Host library** saves the reviewed
  revision after the Host verifies the download. Saving leaves packages
  and settings unchanged.
- **Stacks → Library → Create a Stack** saves selected requirements and
  setup items. Only active packages that opt in can contribute setup.
  Review the selected fields before saving. Other devices with Stack
  access can use the result. Creating a Stack does not publish it.
- Open a saved Stack and choose **Review packages** to check installation.
  This step also requires package management permission. Installed packages
  stay installed if you skip setup or setup fails.
- Choose **Preview setup** to select items and actions. The named packages
  receive your inputs on the Host for preview before confirmation. Enter
  sensitive values only for packages you trust. Review warnings and confirm
  the changes. If interrupted, check the library and affected packages
  before starting another review.
- **Remove from library** removes that Host's copy for all devices. It
  leaves installed packages and applied setup in place.

On local Desktop, **Stacks → Host library** opens the same saved archives.
Existing local Stacks stay private. Choose **Share with Host…** on a local
Stack to copy the reviewed archive into the library. Local publication
records and later edits stay on the original device.

The Host supports 128 saved Stacks totaling up to 1 GiB. A review lasts
two minutes and belongs to its connection. Use local Desktop for reviews
that exceed the paired form limits (80 fields or a 4 KiB request), and for
contributors that require local access.

## Open a package

Select **Packages → Open views** on an enabled, ready package with a compatible
`app/browser-wasm` target. **Local Desktop UI** means that the installed version
has only a native UI. **Host service** packages run without a view. Selecting a
hotbar view updates the shared selection. A settings panel stays on the device
that opened it. Switch editors in the [Settings menu](#settings-on-this-device).
On a narrow screen, select **‹ Back** to return to that menu.

On connection and after a package change, the companion opens the restored
panes. In the background it prepares verified files for each remaining
package, starting with pins, then other views and package Settings. Views
that share a projection need only one transfer. Preparation creates no
view, runs no package UI code and opens no package service channel.
The progress count refers to packages. You can select a view at any time.
It joins a matching transfer or takes priority after outstanding ranges
finish. A slow selected view delays further preparation by at most five
seconds.

Only selection, restoration or an authorized link can start a document.
Switching away cancels an unfinished opening. A completed menu view can
keep its draft and service channel while hidden. The companion keeps up
to 32 documents per connection, retiring the least recently used hidden
view when necessary. Save important edits before changing Hosts or packages.
When a view returns, the shell checks access and waits for the destination
to accept input. Taps and keys intercepted during placement are discarded.

When you follow a [link between package views](package-development/SINGLE-PROJECT-AUTHORING.md#opening-another-view-on-a-paired-device),
the companion checks that both packages declare the link and that you still
have access to both views. Only a visible workspace view can request a link
after a click, tap or keyboard activation. Other devices see the shared
workspace selection. Link parameters stay on the device that opened the
view. Package actions, such as selecting a conversation, can still update
shared data. A link to package settings stays private and cannot select a
credential field.

When you install an App that includes a Browser presentation, the Host verifies
and saves its presentation files with the installation. For Registry installs
the download total includes these files. Installing only a Worker does not
download the presentation or grant App access. An installed view can open after
a restart without contacting the Registry. If the Host's files are missing or
damaged, reinstall the package from its original source. This also applies to
older Registry installations that did not save the presentation.

The Host checks the installed version, permissions, readiness and generation,
reads the verified local projection, and returns a bounded inventory and file
ranges over the encrypted connection. Each pairing can
keep up to 2,048 verified UI files (256 MiB) on the device, including framework
files common to several packages and menu artwork. Switching Hosts closes
the previous Host's documents and service connections. Returning to a Host
reuses only files acquired for that pairing. The companion checks file lengths
and SHA-256 digests against the authenticated inventory on reconnect. Missing
or damaged files download again. Large WASM modules with different headers can
reuse matching bytes from a complete local file only if the resulting file
passes the same full digest check. If local storage is unavailable, views can
still start from the Host. Forgetting a Host clears its cache. On Desktop, a
locked file may remain after the enrollment and its key are removed.

The Browser reuses an IndexedDB connection for presentation files. Each
transaction checks the pairing again. After a power loss, recently cached
files may need to download again. Pairing, credentials, route preferences
and forgetting a Host use separate transactions with strict durability.

The companion keeps up to 96 MiB of file data and 64 completed inventories
in memory across pairings. For each package it asks the Host for the first
page again. It can reuse the rest of an inventory only if the pairing, Runtime
instance and generation, package ID, version, source identity, projection and
first page all match. An interrupted transfer can resume only for the same
installation and projection.

The first inventory page and access checks use the original eight-entry
pages. After the last view declaration, a companion can request up to 80
file records per reply with `companion-browser-file-batches.v1`. Each
continuation uses the same projection identity and generation. If an older
Host rejects the first batch, the companion resumes at that offset with
eight-entry pages. The 32 KiB message limit still applies.

With `companion-browser-zlib.v1`, a companion can ask for an independent
zlib stream covering up to 42 KiB of one file. The Host sends at most 21 KiB
of data per reply. If compression does not fit or save space, it sends a
plain range instead. All offsets refer to the original file. An older Host
can reject the first request, in which case the companion retries the same
offset without compression for the rest of the connection. The companion
checks that the stream consumes the entire reply and produces exactly the
requested number of bytes. It verifies the complete file digest before reuse.
Small files can share the eight outstanding range requests. When one of
these transfers fails, the companion cancels and drains the remaining
requests. It checks each completed file again before reusing it on retry.

The companion rechecks access before showing a prepared view. A change of
package generation, loss of access or a disconnect retires running documents.
Cached files cannot open a view offline. The relay never needs the package
archive or a Registry token.

## Package services

The first service request from an opening or running view opens its channel.
The Host checks the authenticated connection, installation, generation, projection,
view declaration and capabilities. For `rpc.v1`, the installed package's
App contract uses and grants still apply. Both Browser and paired Desktop can
discover only contracts with selected methods. The Host checks each invocation
or subscription against the installed [Browser selection](SUNDER-PACKAGE-STANDARD.md#browser-presentation-draft),
including the package's own services. Omitting the selection allows no methods
or settings. The frame receives no enrollment keys, local paths or
management credentials. Standalone previews have no service connection.

The package's `<package-id>.settings` view can read effective and stored
values, set a value or delete a stored value through `IPackageSettings`.
Both the acquired Avalonia App with a settings view and the Browser target
must declare `settings.v1`. The Host selects the package, checks the current
generation and requires each key in both `browserAccess.settings` and the
Worker schema. Secret fields, arbitrary state and other
packages' settings are inaccessible. Keep credentials and validation that
requires privileged access in the Worker. A settings-only channel has no
RPC caller.

The companion checks for preparation support with a read-only `preload`
request on `companion-services.v1`. On an older Host it starts views on
demand and retires closed documents to leave the six service slots available
for five workspace panes and one private editor. Older clients continue to
use the shared `take` operation.

After negotiation the four ordinary requests can run alongside up to eight
asset ranges and one outstanding `observe` read per service channel. An idle
view cannot delay a reply to another view. The Host allows up to 32 channels
per connection, subject to the Runtime's overall caller limit and a maximum
of 128 companion channels. Each document keeps its own service channel across
switches. Disconnecting retires every caller on that connection, including
views still opening.

Each view carries up to 32 calls, with a 1 MiB limit
per message and 20 KiB fragments. The next item in a stream waits until
the consumer advances. Retiring the document, revoking the device or changing
the package generation retires its calls and scopes. A Worker may continue
work it already accepted. Read back the current state after a disconnect
before deciding whether to submit another change.

Use typed Worker methods for shared state. Before activating a view that
declares `rpc.v1`, the generated presentation reads the Host's effective
RPC limits. `ISunderRpcClient.ResourceProfile` reports at most 1,032,192
bytes per value, reserving 16 KiB for framing. Size pages and stream items
for each caller independently: a local Desktop can be using a different
limit at the same time.

Use `SunderContent` for larger payloads. Check `MaximumContentReferenceBytes`
before offering a transfer. It is zero with older adapters and otherwise
limited to the smaller of 32 MiB and the Host's per-reference policy.
The Host checks the scope, endpoint and permissions before requesting any
upload bytes. Reads use the same scope and audience as the original call.
Each side waits for the consumer before sending another fragment. Dispose
the content and its asynchronous read stream when finished. Closing the
scope cancels unfinished transfers. The bridge does not expose file paths
on the Host, raw package storage, native background tasks or development
operations.

## What crosses the relay

Both ends offer `sunder-relay-v1`. The Host sends a random 32-byte registration
credential as its first binary message. The route is the first 16 bytes of
its SHA-256 digest in lower-case hex. One waiting socket can hold that route.
The relay acknowledges registration with `01` and a match with `02`. A
companion consumes one registration; the Host can register again while the
first pair remains connected. Each direction forwards binary messages of at
most 16 KiB with backpressure. A missing listener returns HTTP 503.

The relay sees the route, registration credential, addresses, sizes and timing.
It can interrupt or misroute traffic. Inside the WebSockets, the Host and
companion authenticate each other with TLS 1.3 and pinned device keys. The
registration credential grants no application authority. The Host checks
enrollment and revocation, and accepts only supported companion operations.
Only synced devices can use this route. Direct pairing and local Browser
launches send no credentials to Tunnel. A route alone never grants access.
