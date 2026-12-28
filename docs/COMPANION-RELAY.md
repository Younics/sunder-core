# Self-hosting the companion relay

**Preview.** [Sunder Tunnel](https://github.com/Younics/sunder-tunnel)
connects paired Desktop and Browser devices to a
[Sunder Host](SUNDER-HOST-SERVICE.md). It runs independently. The Host makes
an outbound connection only when the local owner opens remote access. Leave
access off to use Desktop locally, including offline.

This preview supports pairing, shared navigation, the installed package
catalog and isolated Browser presentations on both companions. Compatible
views can call package services on the Host. The owner can also approve
package management separately for each device.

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
limit connections to the same origin and its WSS endpoint, and forbid embedding
the shell (`frame-ancestors 'none'`). Allow only the exact presentation frame
as a child, for example `frame-src https://companion.invalid/presentation.html`.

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
3. On the companion, name the Host and device. Compare both full fingerprints
   on the two screens before approving locally. Approval grants owner-level
   access to application data. Leave package management unchecked unless you
   trust this device to install and run code on the Host.
4. Reconnect through **Devices** or the Browser chooser. **Forget** removes
   a saved profile on one device. **Revoke** on the Host disconnects all
   sessions for that enrollment. **Turn off remote access** closes every
   session and preserves pairings.

To change relays, turn off access, update the settings, restart Desktop and
the Supervisor, and verify the new address. Use **Replace keys or change
relay** and pair each device again. A changed setting alone cannot move
existing registration credentials. To keep using the original pairings,
restore the original setting before replacing keys.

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
pairing has changed or the switch expires, choose the Host again. Browser
lists only paired Hosts. **Label as this device** adds a local label to an
existing pairing and grants no access to local services.

## Manage packages

**Packages** shows enabled packages, the installed catalog and the Host's
Marketplace. **Stacks** lists contributors and lets you browse the catalog
and inspect requirements. Browsing uses the Registry configured on the Host.
The companion cannot choose a Registry origin or supply a download URL.

Package management is off for existing pairings and by default for new ones.
To change the grant, revoke the device and pair it again. This permission
controls installation and package lifecycle changes. Paired devices can still
use package views, including their supported settings.

With approval you can install a compatible release, follow a tag or pin
a version, adopt a source, enable, disable, update or remove packages.
Check the version, dependencies, permissions and impact on other packages
before confirming. The Host keeps the plan, checks it again and accepts
each confirmation once on the original connection. If the connection
drops during a change, reconnect and check **Installed** before trying again.
Runtime and remote access administration stay on the local Desktop.

## Open a package

Select **Packages → Open views** on an enabled, ready package with a compatible
`app/browser-wasm` target. **Local Desktop UI** means that the installed version
has only a native UI. **Host service** packages run without a view. Selecting a
hotbar view updates the shared selection. A settings panel stays on the device
that opened it. Select **‹ Back** in a wide window, or open the menu on a
narrow screen, to return to another view.

The Host checks the installed version and generation, reads the retained local
projection or obtains the exact Registry projection, and returns a bounded
inventory and file ranges over the encrypted connection. The companion checks
each digest and revalidates the selection before revealing the view. Files can
be reused in memory on the same enrollment. A change of package generation,
loss of access or a disconnect retires the running view. The relay never needs
the package archive or a Registry token.

## Package services

The first service request opens a channel for the selected view. The Host
checks the authenticated connection, installation, generation, projection,
view declaration and capabilities. For `rpc.v1`, the installed package's
App contract uses and grants determine what that caller can discover,
invoke and subscribe to. The frame receives no enrollment keys, local paths or
management credentials. Standalone previews have no service connection.

The package's `<package-id>.settings` view can read effective and stored
values, set a value or delete a stored value through `IPackageSettings`.
Both the acquired Avalonia App with a settings view and the Browser target
must declare `settings.v1`. The Host selects the package, checks the current
generation and enforces its schema. Secret fields, arbitrary state and other
packages' settings are inaccessible. Keep credentials and validation that
requires privileged access in the Worker. A settings-only channel has no
RPC caller.

`companion-services.v1` isolates up to six views per connection (five workspace
panes and a private settings view), subject to the Runtime's overall caller
limit and a maximum of 32 companion views. An idle pane yields when a sibling
has a reply. A pane can close independently. Disconnecting retires every
caller on that connection, including views still opening.

Each view carries up to 32 calls, with a 1 MiB limit
per message and 20 KiB fragments. The next item in a stream waits until
the consumer advances. Closing the view, revoking the device or changing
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
