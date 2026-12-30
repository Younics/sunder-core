# Self-hosting the companion relay

**Preview.** [Sunder Tunnel](https://github.com/Younics/sunder-tunnel)
connects paired Desktop and Browser devices to a
[Sunder Host](SUNDER-HOST-SERVICE.md). It runs independently. The Host makes
an outbound connection only when the local owner opens remote access. A
[Browser on the same computer](#connect-on-this-device) can also connect
directly while access is open. Leave access off to use Desktop locally,
including offline.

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
   pairs; an open Host registers again automatically.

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
Allow the shell origin and its WSS endpoint. Include the exact loopback
path for direct Browser connections and the exact Hub exchange paths for
[optional Hub access](#sync-devices). For example, with both enabled:

```text
connect-src 'self' wss://companion.invalid ws://127.0.0.1:5275/companion/v1/local https://hub.sunderapp.io/api/v1/remote/connect https://hub.sunderapp.io/api/v1/remote/pairings
```

Replace the example WSS origin with your own. The built-in Hub accepts only
its configured companion origin. A privately hosted relay can support guest
pairing independently. Omit paths for features you do not offer. Keep all
of these destinations out of the package frame policy.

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

The bootstrap clears the invitation from the address bar before it fetches
the origin file. It verifies that the file matches the current origin before
loading the application. A link cannot change the configured destination.

## Pair and disconnect

1. On the local Desktop, open **Devices → Remote access**. Check the
   relay address and confirm you want to allow connections. Choose **Set up
   remote access** once, then **Open access** on subsequent starts.
2. When the Host is ready, choose **Pair a device**. Scan the QR code or
   privately share the link. Each invitation works once for up to two minutes.
3. In the Browser chooser or **Devices → Add device**, select **Scan QR code**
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
5. Reconnect through **Devices** or the Browser chooser. **Forget** removes
   a saved profile on one device. **Revoke** on the Host disconnects all
   sessions for that enrollment. **Turn off remote access** closes every
   session and preserves pairings.

To change relays, turn off access, update the settings, restart Desktop and
the Supervisor, and verify the new address. Use **Replace keys or change
relay** and pair each device again. A changed setting alone cannot move
existing registration credentials. To keep using the original pairings,
restore the original setting before replacing keys.

### Connect on this device

1. In **Devices → Remote access** on Desktop, open access. Use the default
   Host address `http://127.0.0.1:5275/`. A compatible Host can issue an
   invitation for a browser on this computer even while waiting for the relay.
2. Open the configured HTTPS Browser app on that computer. Choose **Find
   local Host** and allow local network access if your browser asks. If you
   already paired this Host or linked it through Hub, the Browser checks its
   saved fingerprint and authenticates the pairing again.
3. For a new pairing, choose **Pair a device** in Desktop and paste the
   private link in the Browser. If you opened the link or scanned the QR
   code instead, select **Connect on this device** before **Pair device**.
   Approve the request in Desktop. A phone scanning a computer's QR code
   should leave this option off: “this device” means the device running the
   browser.
4. Use **Connect** on the saved **This device** entry next time. To switch
   that pairing back to the relay, choose **Use relay**. A successful
   connection saves your choice for that pairing. If a direct connection
   fails, check the Host address, remote access and browser permissions.
   Sunder won't switch the connection to the relay automatically.

The Browser checks one fixed loopback address. It does not scan the network.
The Supervisor accepts `sunder-companion-local-v1` WebSocket upgrades only
from the configured shell origin on the default listener. The direct path
uses the same encrypted, authenticated companion protocol, per-device grants
and revocation as a relay connection. It exposes no local bearer token, Host
administration or Runtime lifecycle commands.

An open Browser session can keep using a local guest pairing when the
internet connection drops. Opening the Browser app or a new presentation
still requires its HTTPS shell resources. Hub-linked access requires an
active Hub lease. For offline startup, open Desktop locally.

### Saved Host availability

Opening the saved Hosts list checks each pairing in turn. **Available**
means the Host authenticated and its Runtime is running. **Runtime stopped**
means you need to start the Runtime on that computer. **Offline** means
the check couldn't confirm access. Choose **Refresh** to try again.
The Browser checks again when you return to the list after going offline
or hiding the tab. These checks do not open your workspace, load package
views or send pairing requests. Choose **Connect** to open a Host.

## Sync devices

QR and link pairings stay local, even when you're signed in. To save a list
in Hub, select **Sync devices** from one of these places:

- **Remote Hosts** or the connected **Profile** in Desktop or Browser saves
  the names and public fingerprints of confirmed guest Hosts remembered on this device.
  A pending or interrupted request is excluded until a successful connection
  or availability check confirms the pairing. You can then sync it even while
  that Host is offline.
  From local Desktop, open **Devices → This device → Saved Hosts and sync**.
- **Devices → Remote access** in Desktop saves the names and public
  fingerprints of guest devices paired to this Host.

Hub requires two-factor authentication. If prompted, open your Clerk profile,
add an authenticator app under **Security** and sign in again with a code.
Confirm **Sync devices** in Hub. Cancel before confirming to leave your
account unchanged. You can continue using Desktop and guest pairing without
setting up an authenticator.

Each confirmation saves the current list once. Run sync again to add devices
or update names. Hub matches entries by fingerprint. In **Manage in Hub →
Saved pairings**, you can remove a saved entry independently of the local
pairing. Forgetting or revoking a local pairing also leaves the saved entry
in Hub until you remove it. Saved entries grant no access. On another device,
pair again or use a linked Host.

## Connect linked Hosts

Use this option to make a Host available on other devices through your
account. It requires compatible Host, companion and Hub versions and an
authenticator app enrolled with Clerk. Local Desktop and guest pairing work
without it.

1. On the computer you want to share, open **Devices → Remote access**,
   open access and choose **Link to Hub**. Finish sign-in and two-factor
   verification with Clerk in your browser. Choose **Continue to Sunder** only
   if you started the request on this computer. Review the name and approve
   sharing on the local Desktop.
2. On another device, choose **Connect linked Hosts** in Remote Hosts or your
   connected profile. From local Desktop, use **Devices → This device →
   Connect linked Hosts** and confirm the restart. Finish sign-in with Clerk
   and confirm **Authorize this device** in Hub.
   Return to the original window. No code or account reference needs to be
   copied between windows.
3. Select a linked Host to connect. **Refresh linked Hosts** can add newly
   linked Hosts or renew access. An existing guest pairing to the same Host
   keeps its local name, key and permissions. Signing in while connected
   leaves the current workspace open.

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

For linked Host access, Hub keeps account and session identifiers, Host and device names, routes,
public key fingerprints and enrollment identifiers. A new client generates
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
and skips application startup. Only the two configured exchanges accept a
cross-origin POST. Neither sends cookies, a Clerk session token or a referrer.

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
choose **Sunder Desktop** to [find the local Host](#connect-on-this-device)
or select its saved **This device** entry. A label from an older client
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
motion setting. **Reset** restores the chooser’s theme and motion defaults
and keeps your profile, pins and pane sizes.

These choices stay on this device for this pairing. Disconnecting restores
the chooser’s appearance. Reconnecting restores your choices, and forgetting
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

On connection and after a package change, Browser and paired Desktop prepare
the selected workspace first, then pins, other views and package Settings.
While the workspace opens, the companion can fetch the next package’s files.
If a selected view takes longer than five seconds to open, preparation of
the other views continues. You can select any available view immediately.
The status bar or compact menu shows how many views have been checked.
You can start working while this runs. Selecting a view that's still starting
joins that work. A background transfer finishes its outstanding ranges and
then gives the selected view priority. Switching away keeps the document and
unsaved edits alive until the view is retired.
Prepared views stay hidden and cannot take input until selected. Preparation
doesn't change the shared selection. Each connection keeps up to 32 documents.
For larger menus the companion also fetches the remaining packages' UI files
without starting more views or opening service channels. Opening one of those
views can replace the least recently used hidden view.

When you follow a [link between package views](package-development/SINGLE-PROJECT-AUTHORING.md#opening-another-view-on-a-paired-device),
the companion checks that both packages declare the link and that you still
have access to both views. Only a visible workspace view can request a link
after a click, tap or keyboard activation. Other devices see the shared
workspace selection. Link parameters stay on the device that opened the
view. Package actions, such as selecting a conversation, can still update
shared data. A link to package settings stays private and cannot select a
credential field.

The Host checks the installed version and generation, reads the retained local
projection or obtains the exact Registry projection, and returns a bounded
inventory and file ranges over the encrypted connection. Each pairing can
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

The first service request, including during preparation, opens a channel for
that view. The Host checks the authenticated connection, installation, generation, projection,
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
The invitation secret travels in the link fragment and inside the encrypted
session. A route alone never grants access.
