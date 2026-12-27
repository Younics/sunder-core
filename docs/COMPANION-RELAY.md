# Self-hosting the companion relay

**Preview.** [Sunder Tunnel](https://github.com/Younics/sunder-tunnel)
connects paired Desktop and Browser devices to a
[Sunder Host](SUNDER-HOST-SERVICE.md). It runs independently. The Host makes
an outbound connection only when the local owner opens remote access. Leave
access off to use Desktop locally, including offline.

This preview supports pairing, shared navigation and the installed package
catalog. Package views and remote package management are still in development.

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
limit connections to the same origin and its WSS endpoint, and forbid framing.

The bootstrap clears the invitation from the address bar before it fetches
the origin file. It verifies that the file matches the current origin before
loading the application. A link cannot change the configured destination.

## Pair and disconnect

1. On the local Desktop, open **Sunder Server → Remote access…**. Check the
   relay address and confirm you want to allow connections. Choose **Set up
   remote access** once, then **Open access** on subsequent starts.
2. When the Host is ready, choose **Pair a device**. Scan the QR code or
   privately share the link. Each invitation works once for up to two minutes.
3. On the companion, name the Host and device. Compare both full fingerprints
   on the two screens before approving locally. Approval grants owner-level
   access to application data. Keep OS and service management local.
4. Reconnect through **Remote Hosts…** or the Browser chooser. **Forget** removes
   a saved profile on one device. **Revoke** on the Host disconnects all
   sessions for that enrollment. **Turn off remote access** closes every
   session and preserves pairings.

To change relays, turn off access, update the settings, restart Desktop and
the Supervisor, and verify the new address. Use **Replace keys or change
relay** and pair each device again. A changed setting alone cannot move
existing registration credentials. To keep using the original pairings,
restore the original setting before replacing keys.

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
