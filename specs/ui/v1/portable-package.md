# Portable package inspection

The internal `SunderPortableArchive` reader validates a candidate release or
an explicitly selected part of a previously verified release. It runs no
package code. [Portable builds](authoring.md) use the same inspection for
the development directory and the archive. The source Host and CLI
recognize V3. Registry publication additionally checks the full release,
ownership, dependencies and distribution policy.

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
- Optional `desktop`: additional `rpcMethods` and `settings` arrays and
  optional `callbackHandlers`. Include both required arrays and at least
  one entry across the Desktop lists. For example,
  `"desktop":{"rpcMethods":[],"settings":["connection.endpoint"]}`.
  The same capability, contract, view and ordering rules apply. Limits
  count ordinary and Desktop entries together. A Desktop method cannot
  appear in any paired view's method list in the package. A setting cannot
  appear in both lists.
- `desktop.callbackHandlers`: 1–16 handler IDs, each 1–128 ASCII letters,
  digits, periods, underscores or hyphens. Sort in ordinal order and reject
  case-insensitive duplicates. Only the hidden `<packageId>.settings` view
  can request handlers. The UI and every Worker must require `callbacks.v1`.
  A [sign-in](mount.md#desktop-sign-in) uses a handler on this package's Worker.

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
size and digest. A partial acquisition requires the expected full release identity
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

## Registry distribution

Publish a complete `.sunderpkg`. Manifest V3 uses projection format 2,
with archive and content index format 1. Each projection carries its
descriptor, the original manifest and the complete original index. A
projection's file list is determined by its key:

| Key | Files in addition to metadata |
| --- | --- |
| `shared` | `payload/shared/` and all of `ui/` when declared |
| `runtime/<rid>` | `payload/runtime/shared/` and `payload/runtime/<rid>/` |

The Host requests `shared` and, for any package with Workers, exactly
the Worker for the Host RID. A UI-only package has no native target.
The portable UI needs a single compatibility profile with role `ui`,
kind `sunder.ui.v1`, manifest versions `[3]` and every required UI
capability. Its SDK major and target framework lists are empty. A Worker
must independently match the Runtime profile. The UI has no separate
platform download.

The Host verifies the selected artifacts, layer membership and release
identity before combining them. The original index can describe other
Workers; their bytes are excluded from the installation. Installed views
can reopen without contacting the Registry. A damaged object fails the
Host's read checks. An exact reinstall from the same Registry can use the
intact manifest, index and installation receipt to plan a replacement.
It requires current acquisition authority and must download and verify
the original release again. If the receipt or metadata fails validation,
remove the installation before acquiring a new copy.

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

On the Host, `ui/objects.json` stays in the installed package alongside
the release metadata. Each distinct `ui/objects/<sha256>` file is stored
once in `catalog/browser-projections/<sha256>.ui`. The original index
still names every object. The Host checks membership, size and digest for
each release. A copy inside the installed package is an unexpected file.
Archives and development directories remain self-contained.

The Host publishes verified objects before switching the installed catalog.
Cleanup uses the committed catalog, including disabled packages. A failed
commit can leave unreferenced objects for startup recovery. A reset of
the startup cache keeps all installed objects.

Reinstalling the exact Registry release can also restore a missing or
damaged object used by other packages. The Host checks the original
metadata and acquisition identity during review. Before committing, it
verifies each retained owner against its own index and the staged files.
Any additional damage must be repaired as well. Sharing files grants no
access to another package's views or services.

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
