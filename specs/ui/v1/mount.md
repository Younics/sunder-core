# Mount a portable view

`sunder.ui.v1` runs a self-contained JavaScript module in a fresh document.
The [inventory](README.md) names the module and every asset it can use. The
[package manifest](portable-package.md) declares the views, access lists
and permitted links. The shell selects a view using the authenticated
Host's current release and projection. This describes the source client;
the published Host does not yet admit V3 packages.

## A complete module

```js
export function mount({ root, viewId, asset, release, theme, signal }) {
  const picture = document.createElement("img");
  picture.alt = "Field notes";
  const url = URL.createObjectURL(asset("notes.png"));
  release("notes.png");
  picture.src = url;
  const heading = document.createElement("h1");
  heading.textContent = viewId;
  root.append(picture, heading);
  const apply = value => {
    heading.style.color = value === "dark" ? "#ededec" : "#19191c";
  };
  apply(theme);
  return {
    theme: apply,
    dispose() {
      URL.revokeObjectURL(url);
      root.replaceChildren();
    }
  };
}
```

Include `notes.png` in the bundle when using this example. Bundle static
imports into the entry. There is no relative module base or package HTTP
server. Use `asset("engine.wasm")` with `new Response(blob)` for streaming
WebAssembly compilation, or read the Blob's `arrayBuffer()`. Any framework
adapter, including the generated Avalonia loader, belongs to the package.

## Lifetime and input

The module exports `mount(context)`. It may return a promise. Resolve with a
view object once the initial UI can be shown. `dispose()` is mandatory. A
thrown exception, rejected mount or missing disposal method fails the opening.

| Context member | Meaning |
| --- | --- |
| `root` | The view's DOM container. Keep rendered content inside it. |
| `viewId` | Exact declared view ID chosen by the shell. |
| `theme` | Initial `"dark"` or `"light"` value. |
| `localDesktop` | Display hint for controls that require the Host's local Desktop workspace. Paired sessions receive `false`. |
| `layout` | Assigned `width` and `height` in CSS pixels and device `scale`. Use CSS or a resize observer for subsequent size changes. |
| `signal` | Aborted on retirement. Link asynchronous work and event listeners to it. |
| `asset(path)` | Blob for an exact, case-sensitive inventory name. Missing or released names throw. |
| `release(path)` | Drop this document's lookup, returning whether it existed. Other aliases and the verified cache are unaffected. |
| `services` | Bounded service calls scoped to this view. The Host enforces permissions. |
| `navigation` | Request a declared link or package settings after a user action. |
| `draft` | Optional local editor handoff, described below. |

Avalonia views read `Sunder.Sdk.Avalonia.PackagePresentation.IsLocalDesktop`.
Desktop and paired views both run in the browser sandbox. Use the hint to
choose controls and requests; it conveys no permissions or filesystem
access. The Host checks [local access](portable-package.md) against the
authenticated Supervisor connection.

The shell can prepare a hidden view. Mount must work while the document is
inert, without keyboard focus, a user gesture or a visible animation frame.
Avoid irreversible work during preparation. The optional callbacks are:

- `present()` runs once on first placement.
- `resume(layout)` runs on entry, including the first entry. `suspend()`
  runs when the view is parked or blocked. These transitions run in order.
  They can return promises. Pause expensive work while parked and refresh
  observations when necessary. A suspended view may later be evicted.
- `theme(value)` applies a change to the current document.
- `prepareLink(parameters, signal)` prepares a navigation, as described below.

Input waits for current placement, matching viewport bounds and hit testing.
There is no replay of clicks, focus requests or keys from startup. Avoid
blocking first layout with nonessential work. On retirement the shell revokes
the channel immediately, aborts the view and allows up to 500 ms for
cooperative cleanup before removing the frame. `dispose()` may be async.
Release listeners, streams and object URLs there. A crash or forced removal
can interrupt cleanup; never rely on it for durable writes or authorization.

## Services

Use the language SDK's generated binding for package services. The low-level
interface for adapters is `services.open(json, optionalAbortSignal)`. The
argument is a JSON string containing `operation`, `scope` and `arguments`.
The Host supplies the caller identity. `scope` starts as `null`; only a
scope ID issued on this channel can be used. No session key, file path,
provider handle or caller ID is supplied by the shell to the module.

The result has a `first` promise, `advance()`, `supply(base64)` and
`cancel()`. Replies have `kind` and a string `body`. `value` terminates a
unary call; `item` requires one `advance()` for another stream result or
one `supply()` for an upload credit. Each returns a promise for the next
reply. An upload credit is the maximum byte count for that fragment, up
to 20 KiB. Empty supply signals EOF. `end` completes a stream. `error`
contains a sanitized service failure; `failed` has no usable result. Cancel
abandoned calls. Never replay a mutation on an uncertain outcome.

Each view has up to 32 live calls. A request is at most 1 MiB of UTF-8.
The parent queue holds up to 64 messages and 1,048,576 body characters.
The Host applies its own limits, profile, per-view access and current
grants. A cached file or another view's permission conveys no authority.

## Desktop sign-in

Declare the Worker's handler ID in the hidden Settings view's
[`access.desktop.callbackHandlers`](portable-package.md). Start from a user
action in that view. In JavaScript or TypeScript, import `runUiCallback` from
`@younics/sunder-sdk/ui` and call `await runUiCallback(view, "auth", null, signal)`.
The result is `completed`, `failed`, `cancelled` or `expired`. An interrupted
request, rejected launch or blocked popup rejects the promise. In Avalonia,
use `IPackageContext.Callbacks`. Check `IsAvailable`, call `StartAsync`, pass
its pending `LaunchUri` unchanged to `OpenLaunchUriAsync`, then await completion.
Cancel a pending session if the operation is abandoned.

The Host permits one active sign-in per Settings document. A start takes a
declared handler ID and an optional dictionary of up to 16 strings (64 code
units per key, 2,048 per value and 8,192 total). The returned session ID
and `sunder-callback:` URI are opaque tickets bound to this document. Never
open, save or replay them. A paired view cannot use this service.

The trusted Desktop shell shows the package ID and destination origin for
confirmation. It accepts HTTPS and loopback HTTP on `localhost`, `127.0.0.1`
or `[::1]`, without credentials or fragments. Leaving the view before
confirmation dismisses the prompt. After approval, opening the site and
completing authentication are separate steps. The Worker handles the
loopback redirect. The document receives status with an empty message;
the provider URL, redirect state and callback query stay outside the view.
Retiring the document cancels any unfinished sign-in.

## Links and editor recovery

Call `await navigation.open({viewId, parameters}, signal)` during a primary
click or Enter/Space activation. The optional signal cancels the request.
`parameters` is a record of declared keys with string or null values.
Send `{}` for a parameterless link. Each string is at most 512 UTF-16 code
units without control characters. The entire request is bounded to 8192
code units. Only one request may be pending. Both public views must declare
the same direction, owners and key list. The shell checks visibility,
focus, activation, current permissions and destination before placement.
A private package settings request uses `{packageId, parameters: null}`.
The returned Boolean reports whether the shell accepted the navigation.

The destination's `prepareLink(parameters, signal)` may asynchronously
return a function that commits the selection and returns `true` on success.
Return no function to decline. Keep preparation cancellable, release staged
work on abort and wait for the commit before changing the displayed selection.

When offered, `draft(capture, restore)` registers synchronous callbacks
during mount. Use it only for ordinary unsent text. Return `undefined` if
the selection is changing, the text is private or the command may already
have been sent. The installed client may hold up to 16,384 UTF-16 code
units in memory for 30 seconds across a transient reconnect. It checks the
same view, release, authority and navigation before offering the text once.
The package must also check its own session and that the editor is still
untouched. Never include attachments, credentials or pending operations.

## Isolation

The shell owns the opaque `allow-scripts` frame. It provides no ambient
Host credentials, origin storage, worker permission or direct service
network connection. The frame policy blocks `fetch`, inline scripts and
external resources. Do not send sensitive data in navigation parameters,
log it or forward it to other windows. The Host and parent independently
check each request and can close a misbehaving view.
