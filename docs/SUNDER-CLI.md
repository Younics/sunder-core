# Sunder CLI

> **Source channel:** This reference tracks the current source command tree and can be ahead of a released CLI. Use the document from the matching `cli/v*` tag for a released binary. Removed top-level aliases are intentionally not documented or accepted.

`Sunder.Cli` is a thin command-line client for Registry discovery/management and local package operations through the current-user Host gateway. A direct-loopback standalone Runtime remains a development fallback.

## Command Tree

The public roots are deliberately capability-oriented:

```text
sunder
  runtime status|start|stop|restart|reset|settings|update|install|remove|list|info|ensure|verify|repair|gc
  package search|info|list|status|install|update|enable|disable|uninstall
  package source adopt
  package config schema|list|get|set|unset
  package secret status|set|unset
  package auth status|login|logout
  stack search|info|download|open|import|export
  registry auth login|status|logout
  registry package publish|yank|unyank|deprecate|undeprecate|tag
  registry stack publish|unlist|relist
  dev package validate|prepare-imports|run|smoke
  dev stack inspect
  dev registry package publish-local
  dev registry stack publish-local
  config show
  version
```

Use `sunder --help` or help on any group/leaf for the exact arguments. There are no top-level `search`, `install`, `publish`, `auth`, `validate`, `dist-tag`, or `system` aliases.

## Configuration

Default production settings come from `languages/csharp/dotnet/host/Sunder.Cli/appsettings.json`:

| Setting | Default |
| --- | --- |
| `Registry:ApiUrl` | `https://hub.sunderapp.io/` |
| `Registry:WebUrl` | `https://hub.sunderapp.io/` |
| `Runtime:Url` | `http://127.0.0.1:5275/` current-user Host gateway, or a standalone Runtime during development |

Debug builds load `appsettings.Development.json` by default. Environment selection checks `SUNDER_ENVIRONMENT`, `DOTNET_ENVIRONMENT`, and `ASPNETCORE_ENVIRONMENT` in that order.

Global options:

| Option | Meaning |
| --- | --- |
| `--registry-api-url <url>` | Registry API URL. |
| `--registry-web-url <url>` | Registry web URL used by browser sign-in. |
| `--runtime-url <url>` | Current-user Host gateway, or standalone Runtime URL during development. |
| `--timeout <duration>` | Request timeout; default `15m`. Accepts `15m`, `900s`, `900`, or `00:15:00`. |
| `--json` | Emit one versioned machine-readable result. |

Environment URL overrides are `SUNDER_REGISTRY_API_URL`, `SUNDER_REGISTRY_WEB_URL`, and `SUNDER_RUNTIME_URL`. `sunder config show` displays the effective endpoints and timeout without contacting either service.

Runtime-bound commands authenticate through the current user's private Host connection document. Before a versioned Runtime call, the CLI performs the authenticated `/api/handshake` and rejects missing, malformed, unauthenticated, or incompatible protocol data. The configured URL must exactly match that connection document; the CLI does not fall back to an unauthenticated request.

## Output And Exit Codes

Text collections are deterministically sorted, timestamps use UTC ISO-8601, and untrusted server text is sanitized. Tokens, Runtime secrets, stack traces, raw HTML responses, and local Runtime paths are not printed.

```powershell
sunder package search agent --json
```

`--json` emits one object with `schemaVersion`, `command`, `exitCode`, `success`, `messages`, and `data`. Stable exit codes are:

| Code | Meaning |
| --- | --- |
| `0` | Success |
| `1` | Operation failed |
| `2` | Usage or argument error |
| `3` | Resource not found |
| `4` | Authentication required |
| `5` | Forbidden or conflicting operation |
| `6` | Runtime or Registry unavailable |
| `124` | Request timed out |
| `130` | Cancelled with Ctrl+C |

## Runtime

Start, stop, or restart the current user's Runtime through the authenticated Host gateway and wait for the generation-bound operation to complete:

```powershell
sunder runtime start
sunder runtime stop
sunder runtime restart
```

Show Host and Runtime status. This remains useful while Runtime is stopped:

```powershell
sunder runtime status
```

Deliberately drain the Runtime and delete validated Runtime V2 state:

```powershell
sunder runtime reset --yes
```

Reset is rejected without `--yes`. It acquires a one-time authenticated challenge from the default local Host. The Host durably stops Runtime, retains lifecycle ownership while it holds the exclusive state lease, validates the exact V2 root identity, and operates only on fixed reset categories. It never scans legacy roots. The response contains bounded category summaries; the durable receipt contains detailed paths. Partial reset results retain schema/key metadata and are safe to retry.

To clear only package UI snapshots, projections and execution runtime health
markers, use `sunder runtime reset --scope startup-cache --yes`. This preserves
installed packages, official runtime files, prepared development imports,
package data and credentials. A full reset removes the prepared imports.

After clearing health markers, run `sunder runtime start`. Dependent Workers
stay unavailable until you explicitly verify their execution runtimes.
Use `sunder runtime list --json` to find each affected `data[].identity`,
then run the following command once per identity:

```text
sunder runtime verify <source-id> <runtime-id> <vendor-version> <rid> <module-abi> <checksum-algorithm> <checksum-digest>
```

Verification checks the installed files locally. Once it succeeds, run
`sunder runtime restart` to load the packages. If verification fails,
review the reported integrity error before considering repair.

Manage official .NET/Node runtimes used by package Workers:

```powershell
sunder runtime list
sunder runtime settings
sunder runtime settings --automatic-updates false
sunder runtime install sunder.runtime.dotnet ">=11.0.0 <12.0.0" sunder.dotnet-worker-module.v1
sunder runtime ensure sunder.runtime.dotnet ">=11.0.0 <12.0.0" sunder.dotnet-worker-module.v1
sunder runtime update
sunder runtime gc
```

`install` previews acquisition from Host-configured official sources. Repeat it
with `--yes` to install and retain the runtime until you remove it.
`ensure` explicitly resolves/acquires a compatible current-RID runtime. Neither uses
Registry runtime distribution. Installed roots are retained until safe removal.
Exact `info`, `verify`, `repair` and `remove` use the identity reported by `list`:

```text
sunder runtime info <source-id> <runtime-id> <vendor-version> <rid> <module-abi> <checksum-algorithm> <checksum-digest>
```

Sources are `dotnet`/`node`; checksums are vendor SHA-512/SHA-256 respectively. The
same seven identity arguments apply to verify/repair/remove. Repair and remove use
their normal confirmation (`--yes` for explicit noninteractive approval).

`verify` performs complete content validation. `repair` is accepted only with `--yes` because Runtime first blocks dependent package launches, stops and drains their Workers, then rebuilds the unhealthy root from its immutable cached archive and reloads installed packages. `gc` is lease- and reference-safe and observes the runtime-store grace interval. Startup and package activation do not implicitly download, repair, garbage-collect, or deeply hash execution runtimes.

Automatic updates default ON. `update` prepares compatible supported releases and
applies when stopped; `--restart` requires fresh restart-impact consent. Package and
platform security refresh remains active when binary updates are off. See
[official runtime management](OFFICIAL-RUNTIME-HANDOFF.md) for the API/store contract.

## Packages

Anonymous Registry discovery:

```powershell
sunder package search
sunder package search agent --skip 20 --take 20
sunder package info younics.ai.agent
sunder package info younics.ai.agent --version 2.0.0
```

List installed packages and their source/version policy, or inspect one package's installed and current-session state:

```powershell
sunder package list
sunder package status younics.ai.agent
```

Registry installs and updates require exactly one of `--dry-run` (preview) or
`--yes` (apply). Review the preview before applying. If a required runtime is
missing, [install it first](PACKAGE-RUNTIMES.md#upgrading-to-sunder-13) and repeat
the preview. An install defaults to the `latest` tag:

```powershell
sunder package install younics.ai.agent --dry-run
sunder package install younics.ai.agent --yes
```

To select a different tag or pin an exact version, use one of these alternatives:

```powershell
sunder package install younics.ai.agent --tag beta --dry-run
sunder package install younics.ai.agent --version 2.4.0 --dry-run
```

The CLI sends the user's exact/tag selection to Runtime for resolution. Runtime adds its supported manifest versions, Worker V2 capabilities and current exact native RID to every Registry plan request. Anonymous CLI search and version-detail commands remain historical browse operations and do not advertise Host compatibility.

Install a local archive, with explicit downgrade/reinstall consent when needed:

```powershell
sunder package install --file .\MyPackage.1.0.0.sunderpkg
sunder package install --file .\MyPackage.1.0.0.sunderpkg --allow-downgrade --reinstall
```

Local archives are validated and streamed into Runtime-owned temporary storage; Runtime DTOs never carry the CLI's local path.

### Approving standalone Workers

A `native-worker` executable runs with the Host account's access. Process
supervision provides **no sandbox**. Check the source, publisher and package
contents before approving execution. For a Registry change, read the
`--dry-run` plan. For a local file, use `sunder dev package validate` first.
The displayed **Package content** SHA-256 identifies the complete release,
including the files for other platforms. JSON output uses
`sourcePackageContentIdentity`. The archive and manifest hashes serve different purposes.

```powershell
sunder package install example.copper --dry-run
sunder package install example.copper --yes --approve-native-worker <reviewed-content-sha256>
sunder package install --file .\example.copper.1.0.0.sunderpkg --approve-native-worker <reviewed-content-sha256>
```

For install, update, source adoption and Stack import, repeat
`--approve-native-worker` once per requested release. Use the exact lowercase
digests from the review. Missing, stale, duplicate or extra approvals stop the
change. An identical reinstall retains the existing permission. Any change to
the release requires a new review, even under the same package version.
`--yes` and `--approve-sensitive-capabilities` cannot grant native execution.
Additional sensitive permissions, such as Docker environment access, still
require their own approval. RPC grants are independent.

### Updating packages

Update one managed package or all eligible managed packages:

```powershell
sunder package update younics.ai.agent --dry-run
sunder package update --all --dry-run
sunder package update --all --yes
sunder package update --all --include-prerelease --dry-run
sunder package update --all --registry-origin https://hub.sunderapp.io/ --dry-run
```

If a vendor omits the runtime download size, the preview shows **unknown size**
for affected totals. In `--json` output, byte counts sum known sizes only.
Check `preflight.hasUnknownIncrementalSize` and `preflight.hasUnknownReusedSize`
before treating those counts as exact.

Updates are provenance-aware and do not require the CLI's configured Registry. Runtime resolves each Registry-managed, follow-tag package from its recorded Registry origin, source package id, tag, range, and prerelease policy. Resolver-added transitive dependencies can move with their parent plan, while versions explicitly selected by the user remain pinned. Local archives, development packages, legacy unknown records, origin mismatches, and incomplete policies are skipped with warnings rather than silently adopted. `--registry-origin` is only an explicit filter. `--include-prerelease` is an additive one-run preference; neither option rewrites provenance or converts a pinned/unmanaged install into a managed one. Multi-origin updates are prepared before one installed-package commit.

Adopt an explicit Registry source and update policy for a migrated, local, or otherwise unmanaged package. Preview and apply are separate operations:

```powershell
sunder package source adopt younics.ai.agent --registry-origin https://hub.sunderapp.io/ --tag latest --dry-run
sunder package source adopt younics.ai.agent --registry-origin https://hub.sunderapp.io/ --tag latest --yes
sunder package source adopt younics.ai.agent --registry-origin https://hub.sunderapp.io/ --version 2.4.0 --yes
```

Exactly one of `--tag` and `--version`, and exactly one of `--dry-run` and `--yes`, is required. `--include-prerelease` applies only to a tag policy. Adoption resolves the proposed replacement before Runtime records the new source; it is never inferred from global configuration.

Enable or disable an installed package:

```powershell
sunder package enable younics.ai.agent
sunder package disable younics.ai.agent
```

Uninstall is always plan-first. Review the Runtime-generated plan without mutation:

```powershell
sunder package uninstall younics.ai.agent --dry-run
```

Apply a freshly generated exact plan:

```powershell
sunder package uninstall younics.ai.agent --yes
sunder package uninstall younics.ai.agent --yes --cascade
```

Exactly one of `--dry-run` and `--yes` is required. If dependents must also be removed, apply is rejected without `--cascade`. Runtime binds apply to a confirmation token for the displayed package set/reload impact, rejects a stale plan, and retains package data.

Inspect and change only configuration fields declared by the package schema:

```powershell
sunder package config schema younics.ai.agent
sunder package config list younics.ai.agent
sunder package config get younics.ai.agent mode
sunder package config set younics.ai.agent mode fast
sunder package config unset younics.ai.agent mode
```

Secret values are never accepted as command arguments and are never readable through the CLI. Status reports presence only; writes must come from one environment variable or redirected standard input:

```powershell
sunder package secret status younics.ai.agent
sunder package secret set younics.ai.agent api-key --from-env SUNDER_AGENT_API_KEY
Get-Content .\api-key.txt | sunder package secret set younics.ai.agent api-key --stdin
sunder package secret unset younics.ai.agent api-key
```

Manage a package's declared browser-auth capability independently from Registry auth:

```powershell
sunder package auth status younics.ai.agent
sunder package auth login younics.ai.agent
sunder package auth logout younics.ai.agent
```

Login launches the Runtime-issued browser URL, waits only until the bounded session reaches a terminal state, and cancels the Runtime session when the CLI is cancelled.

## Stacks

Public Stack browse/open/download operations are anonymous:

```powershell
sunder stack search agent
sunder stack info example.agent-stack
sunder stack open example.agent-stack
sunder stack download example.agent-stack --output .\agent.sunderstack
```

`--force` is required to replace an existing download destination. Downloads are bounded and verified against Registry artifact metadata before replacement.

Preview a local Stack import through Runtime without applying package or contributor changes:

```powershell
sunder stack import --file .\agent.sunderstack --dry-run
```

Apply requires `--yes`; it cannot be combined with `--dry-run`. Default fragments/actions
are used unless explicit selections are supplied:

```powershell
sunder stack import --file .\agent.sunderstack --yes
sunder stack import --file .\agent.sunderstack --yes --fragment agent-profile.example --action <scoped-action-id> --input-env <scoped-input-id>=AGENT_KEY
```

Repeat `--fragment`, `--action`, or `--input-env` for multiple selections. Obtain scoped
action/input ids from the preview; they are not contributor-local ids. `--inputs-stdin`
instead reads a bounded JSON object mapping scoped input ids to string values from
redirected stdin. Raw values are never command arguments. Supplied values are omitted
from output and redacted from returned diagnostic text. Public defaults are rebound
through a fresh preview, not injected after a plan is approved.

When a Registry is configured, package requirements go through normal package/runtime
preflight, exact resolution fingerprints, and sensitive-capability consent. Use
`--approve-sensitive-capabilities` only after reviewing that preflight. Standalone
Workers also require [exact release approval](#approving-standalone-workers). Without a Registry,
Runtime requires compatible active local packages and installs nothing. `--no-actions`
can install packages and reveal the fresh setup preview without applying setup; this is
useful when contributors are not available for the initial dry run. `--no-fragments`
selects package requirements only. Package installation is not rolled back if later
contributor setup fails. Plans are discarded after use or preview.

Export Runtime-discovered default Stack content, or explicitly include all discovered items and details:

```powershell
sunder stack export example.agent-stack --output .\agent.sunderstack
sunder stack export example.agent-stack --all --output .\agent-full.sunderstack --force
sunder stack export example.agent-stack --dry-run --json
sunder stack export example.agent-stack --item younics.ai.agent/younics.ai.agent.profiles/example --output .\selected.sunderstack
```

Runtime owns discovery and archive creation. The CLI sends item identities rather than projecting discovered values and verifies the bounded download before replacing the destination.

Export dry run lists item selection ids and detail metadata without exporting content or
printing discovered values. Repeat `--item` to choose exact items; `--all` includes all
their details rather than defaults. Local `dev stack inspect --json` also exposes fragment
ids and schemas without executing contributors. Stack info includes system-format requirements,
which are independent of Registry publication revisions and package versions.

## Local Artifact Validation

Inspect package and Stack archives locally without Runtime or Registry configuration:

```powershell
sunder dev package validate .\MyPackage.1.0.0.sunderpkg
sunder dev package validate .\dist\sunder-dev --json
sunder dev stack inspect .\MyStack.sunderstack
```

These commands validate canonical format and integrity. They do not execute package code, prove publisher identity, establish source trust, or make an archive safe to install.

Package tooling can request a bounded public API inspection export:

```powershell
sunder dev package validate .\MyPackage.1.0.0.sunderpkg --api-output .\inspection --json
```

The output directory must not exist and its parent must already exist. Format
validates a private archive snapshot, then publishes a versioned inspection receipt
and canonical public descriptor files together. The receipt binds raw archive,
manifest/content-index and public-inventory identities. Private descriptor bodies
are omitted. This is temporary inspection data for tooling, not an authored
contract inventory or a publication receipt. The Node tool uses it for offline
candidate restore through the existing `SUNDER_CLI` executable setting.

## Human Registry Authentication

```powershell
sunder registry auth login
sunder registry auth status
sunder registry auth logout
```

Browser login is for a human user. Runtime owns, protects, refreshes, supplies, revokes, and deletes the saved Registry credential. The CLI receives only a browser launch URL and typed status; it never receives the credential. Package/Stack management and the default publication path use this Runtime-owned identity.

## Registry Package Management

Publish a validated archive with human Runtime-owned auth:

```powershell
sunder registry package publish --file .\MyPackage.1.0.0.sunderpkg
```

Stable versions set/promote `latest` by default. Prerelease versions do not change `latest` by default. Override either decision explicitly:

```powershell
sunder registry package publish --file .\MyPackage.1.1.0-beta.1.sunderpkg --set-latest
sunder registry package publish --file .\MyPackage.1.1.0.sunderpkg --no-latest
```

`latest` is a movable Registry dist tag, not special installed state. An installed record retains its exact version and provenance; follow-tag update resolution consults the recorded tag later.

Manage immutable versions and tags:

```powershell
sunder registry package yank younics.ai.agent 2.0.0
sunder registry package unyank younics.ai.agent 2.0.0
sunder registry package deprecate younics.ai.agent 2.0.0 --message "Use 2.1.0 instead."
sunder registry package undeprecate younics.ai.agent 2.0.0
sunder registry package tag list younics.ai.agent
sunder registry package tag set younics.ai.agent beta 2.1.0-beta.1
sunder registry package tag delete younics.ai.agent beta
```

Tag listing is anonymous. Mutation commands require Runtime-owned human auth.

## Registry Stack Management

```powershell
sunder registry stack publish --file .\MyStack.sunderstack
sunder registry stack unlist example.agent-stack
sunder registry stack relist example.agent-stack
```

Stack management uses Runtime-owned human auth. Visibility changes retain immutable
revisions and ownership; there is no package/Stack hard-delete command.

## CI Publication Credentials

Create a scoped **API key** in the Registry's **Dashboard → API keys** page. Select
the exact package/Stack IDs and permissions, then copy the one-time secret into
your protected CI environment. Existing `sunder_pub_v1_...` credentials and the
`SUNDER_REGISTRY_PUBLISH_TOKEN` variable remain supported; key management uses
`/api/v1/me/api-keys`.

Protected automation may publish a package or Stack directly with this API key.
Do not put it in an option, process argument, repository file, or log. Direct
stable publication that sets `latest` needs both `package:publish` and
`package:promote-latest`; use `--no-latest` for publish-only access.

Environment input:

```bash
SUNDER_REGISTRY_PUBLISH_TOKEN="$PUBLISH_TOKEN" \
  sunder registry package publish --file ./MyPackage.1.0.0.sunderpkg --credential-source environment
```

Redirected standard input:

```bash
printf '%s' "$PUBLISH_TOKEN" | \
  sunder registry stack publish --file ./MyStack.sunderstack --credential-source stdin
```

`--credential-source` accepts only `runtime`, `environment`, or `stdin` and defaults to `runtime`. Environment mode reads `SUNDER_REGISTRY_PUBLISH_TOKEN` and clears it from the CLI process after capture. Stdin mode requires redirected input and accepts one bounded credential with an optional trailing newline. CLI automation credentials apply only to package/Stack publication; other CLI management commands remain Runtime-owned human operations. The Registry's atomic release API separately accepts keys with `package:release`.

## Development Package Imports And Loading

Current C# local builds emit their manifest-bound import handoff automatically.
For other producers or explicit preparation, prepare a canonical development folder,
then smoke or run it through the managed Runtime:

```powershell
sunder dev package prepare-imports ./dist/sunder-dev --candidate ./owner.sunderpkg --platform-catalog ./catalog.json
sunder dev package smoke ./dist/sunder-dev
sunder dev package run ./dist/sunder-dev --watch
```

For a [standalone Worker](#approving-standalone-workers), inspect the development
output and supply its reviewed content digest. Use one explicit launch per build:

```powershell
sunder dev package validate ./dist/sunder-dev
sunder dev package smoke ./dist/sunder-dev --approve-native-worker <reviewed-content-sha256>
sunder dev package run ./dist/sunder-dev --approve-native-worker <reviewed-content-sha256>
```

`--watch` is unavailable with native approval. Rebuilding the output cannot
replace a running executable or transfer permission to changed bytes.

`prepare-imports` requires the Runtime feature `dev-package-imports.v1`. Supply repeated
`--candidate` paths for local package imports and `--platform-catalog` for local Core
contracts, as needed by the manifest. This local path makes no Registry calls. To
prepare published dependencies, use `--registry https://registry.example/` instead.
Runtime verifies complete selected inventories, ultimate authority and original catalog
bytes, then retains manifest-bound evidence explicitly marked local or Registry-backed.
Local code remains unpublished. The operation installs nothing and changes no source
lock. Required dependencies must already be available to the session.

Loading and hot reload read retained evidence offline. Payload-only rebuilds can reuse
it; a changed manifest requires preparation again. Optional omission grants no uses,
and required-provider readiness is checked independently. Registry distribution
decisions apply when acquiring inputs. Loading verified local inputs does not
require a current Registry lease. See the complete
[unpublished-development workflow](package-development/DEVELOPMENT-IMPORTS.md).

## Development Registry Publication

Loopback-only development endpoints are explicit and do not accept production auth options:

```powershell
sunder dev registry package publish-local --file .\MyPackage.1.0.0.sunderpkg --registry-api-url http://localhost:5288/
sunder dev registry stack publish-local --file .\MyStack.sunderstack --registry-api-url http://localhost:5288/
```

Package `publish-local` uses the same stable/prerelease `latest` default and accepts `--set-latest` or `--no-latest`. These commands call development-only Registry endpoints and must remain loopback-only.

## Client Boundaries

`Sunder.Cli` owns parsing, rendering, local archive inspection, anonymous Registry browse/download, direct scoped-token publication, and loopback development publication. `Sunder.Runtime.Client` owns Runtime authentication, handshake negotiation, endpoint paths, bounded transport, uploads, and Problem Details. Runtime owns human Registry credentials, provenance-aware install/update plans, artifact downloads, package mutations, uninstall plans, and Registry management delegation.
