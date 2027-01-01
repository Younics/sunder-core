# Portable package inspection

The internal `SunderPortableArchive` reader validates a candidate release or
an explicitly selected part of a previously verified release. It runs no
package code. [Portable builds](authoring.md) use the same inspection for
the development directory and the archive. The source Host and CLI
recognize V3 for local use. Registry publication still requires its own
admission checks.

## Manifest

Use archive format 1, manifest version 3 and content index 1. Keep the
existing identity, dependency, provider, contract and import fields. Omit
optional values. Reject explicit nulls, duplicate or unknown members and
missing required values. The `targets` array is required. Each member is
a `runtime` Worker for an exact supported RID. A UI-only package has
`"targets":[]`. A headless package omits `ui` and needs at least one Worker.
The portable manifest has no native App or Browser target.

The following `ui` example uses a placeholder digest. Compute the real
value over the [canonical inventory](README.md), including its final LF.
That inventory supplies the entry module and the exact decoded UI files.

```json
{
  "protocol": "sunder.ui.v1",
  "inventorySha256": "0000000000000000000000000000000000000000000000000000000000000000",
  "requiredHostCapabilities": ["core.v1", "views.v1"],
  "views": [
    {
      "viewId": "example.notes.list",
      "displayName": "Notes",
      "route": "/notes",
      "defaultPlacement": "middle",
      "showInHotbar": true,
      "access": { "rpcMethods": [], "settings": [], "stackProviders": [], "resources": [] }
    }
  ],
  "links": []
}
```

Declare 1–32 views with distinct namespaced IDs and routes. Resolve optional
icons from `payload/shared/`. Require `core.v1` and `views.v1`. Capabilities,
access lists and link parameters are distinct and sorted in ordinal order.
Every view has its own lists:

- `rpcMethods`: up to 512 exact `contract:service:method` names. Require
  `rpc.v1`, a matching `ui` contract use, the descriptor's `invoke` or
  `subscribe` action and membership in any consumer selection. Scoped
  package API imports and consumer requirements need their respective
  capabilities and verified source descriptors.
- `settings`: up to 256 valid setting keys, available only to the hidden
  `<packageId>.settings` view with `settings.v1`.
- `stackProviders`: local Runtime providers of `sunder.stack.contributor`.
- `resources`: `rpc.content.read` or `rpc.content.write` for a view with
  selected methods. The Host still checks the caller and each operation.
- Optional `desktop`: additional `rpcMethods` and `settings` arrays. Include
  both arrays and at least one entry across them. For example,
  `"desktop":{"rpcMethods":[],"settings":["connection.endpoint"]}`.
  The same capability, contract, view and ordering rules apply. Limits
  count ordinary and Desktop entries together. A Desktop method cannot
  appear in any paired view's method list in the package. A setting cannot
  appear in both lists.

The Host adds the `desktop` entries only when the authenticated Supervisor
opens a service surface for the local Desktop workspace. Connection
authority stays fixed for the lifetime of the surface. The shared UI
inventory, a client-supplied flag, and a forwarded management request
cannot authorize these entries. Secret fields remain unavailable to
package views through the settings channel.

Each of at most 64 links declares `fromPackage`, `fromView`, `toPackage`,
`toView` and `parameters`. At least one endpoint belongs to the package.
Use exact view IDs under their respective package IDs. Both views must be
public (`showInHotbar: true`). Settings endpoints, self-links and
ambiguous destinations are invalid. Use up to 16 parameter
names, each starting with an ASCII letter and containing up to 64 ASCII
letters, digits, hyphens or underscores. Casing alone cannot distinguish
parameters. Cross-package navigation still requires both parties' approval
and authorization by the active Host.

Workers retain their existing module and protocol requirements. Select the
supported .NET profile or Node major independently of the UI. All Worker
targets agree on the runtime requirement, module ABI, framework, SDK version
and entry point. The entry must resolve to a nonempty file in the exact
target's payload union. The shared model projection and contract descriptors
remain mandatory as in the existing archive format.

## Full and partial inspections

The content index includes `manifest/sunder-package.json` and every payload
and UI file, excluding the index itself. The release identity is the
lowercase SHA-256 of the concatenation of the two binary SHA-256 digests of
the original manifest and index bytes, in that order. Re-encoding metadata
changes this identity. Matching UI objects alone cannot authorize a view.

Full inspection requires exact ZIP membership and verifies every listed
size and digest. A projection requires the expected full release identity
from a trusted caller. It preserves both metadata files verbatim and always
includes `payload/shared/`. Request the `ui/` layer, one Worker RID, or
both. Selecting a Worker includes `payload/runtime/shared/` and that RID's
files. No other entries are allowed. Validate declarations and index bounds
for the entire release and file contents for every acquired layer. A
projection cannot establish the validity of omitted bytes on its own.

The inspection result reports the selected Worker RIDs and, if acquired,
the immutable view declarations and UI inventory. It conveys no launch
authority. Distribution policy, installation, current grants and the
lifetimes of callers remain Host responsibilities.

## Local installation and development

Use the CLI and Host built from the same source revision. To check a
complete archive and optionally export its public API to a new directory:

```sh
sunder dev package validate ./example.sunderpkg
sunder dev package validate ./example.sunderpkg --api-output ./example-api
```

For imports, [prepare the exact selected package archives and platform
catalogs](../../../docs/package-development/DEVELOPMENT-IMPORTS.md) first.
Choose either a local installation or a watched development session:

```sh
sunder package install --file ./example.sunderpkg
```

```sh
sunder dev package run ./bin/Release/net11.0/sunder-dev --watch
```

Installation validates every Worker in the archive. If the package has
Workers, it needs one for the Host's exact RID. The Host retains that
Worker, the shared files, the UI when present and both original metadata
files. A UI-only installation has an empty Worker selection. The trusted
installation record fixes this scope. A missing file fails verification
and requires repair or reinstallation.

Desktop and paired clients can request installed views from the Host.
The Host checks the session generation, active release, readiness and
policy before serving a view. It verifies the inventory first and each
requested object's size and digest before sending bytes. A view's service
session uses the `ui` role and only its declared methods, settings and
content operations. Required providers must be available; optional
providers may disappear. A native App grant never authorizes a `ui` call.

Watched development views are available only in the local Desktop
workspace. The Host serves files from its verified snapshot. If an edit
fails validation, the previous snapshot stays active. Changing only the
UI inventory and objects can preserve the running Worker. Changes to
view access, links, contracts or Worker inputs require fresh activation.
