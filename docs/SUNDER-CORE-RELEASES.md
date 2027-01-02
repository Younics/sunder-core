# Sunder Core Releases

> This describes the current branch. Audit historical releases against their own
> source, workflow and retained artifacts.

## Version streams

| Tag | Published output |
| --- | --- |
| `app/vX.Y.Z` | Bundled desktop App and Full-only Velopack update feeds |
| `cli/vX.Y.Z` | Standalone self-contained CLI |
| `host/vX.Y.Z` | Current-user Supervisor with its nested Runtime worker |
| `nuget-<package>/vX.Y.Z` | One public NuGet project |
| `npm-<package>/vX.Y.Z` | One public npm project |
| `crate-sunder-sdk/vX.Y.Z` | The `sunder-sdk` crate on crates.io and its exact `.crate` download |
| `cmake-sunder/vX.Y.Z` | Six Sunder C and C++ SDK ZIPs with static libraries, headers and CMake configuration |
| `tool-sunder-native/vX.Y.Z` | Six self-contained `sunder-native` ZIPs with starters and offline documentation |

Each developer package owns its version in its `.csproj`, `package.json`,
`Cargo.toml` or `CMakeLists.txt`. The public inventory lists identities and paths.
Examples are `nuget-sunder-sdk/v1.2.0`,
`nuget-sunder-sdk-worker/v1.1.1` and `npm-younics-sunder-package-tool/v2.0.0`.
Historical combined `sdk/v*` releases remain recognizable by their package assets;
new publication does not create coordinated SDK tags.

Only the newest stable App release becomes GitHub `latest`. Package, CLI, Host and App
prerelease announcements use `make_latest=false`. npm consumer channels are
`latest` for stable versions and `next` for prereleases.

## Release workflow

**Release** is the single workflow, at `.github/workflows/sunder-sdk-release.yml`.
Its path preserves existing publisher trust and provenance. On protected `main`,
only versions increased by the merge are compared with published history.
Manual `mode: release` checks the App, Host, CLI, NuGet and npm streams and
can resume pending drafts. To publish or resume **only** the Rust, CMake and
standalone tool streams, use `mode: release`, `scope: native-sdk`.
Selection runs before toolchain setup. Each newer output selects its test owners,
then packages and publishes in the same run. Shared owners run once.

| Selected output | Required components | Additional consumers |
| --- | --- | --- |
| NuGet package | .NET packages, Host, CLI | .NET ↔ Node; generated package templates |
| npm package | Node packages, Host | .NET ↔ Node; generated package templates |
| App | App, Host, CLI | Bundled output and installer checks |
| Host | Host | Official runtimes on six native RIDs |
| CLI | CLI | Host/Runtime client contracts |
| Rust, CMake or standalone tool | Native SDK checks | Six native runners, 54 generated projects and 18 Host lifecycles |

`Sunder.Sdk.Avalonia` additionally selects App validation. Host validation already
owns client contracts, so combined selections omit the separate CLI-client scenario.
Every active selection includes release-tooling checks. A push without a version
increase finishes after selection, even if an older change is still unpublished.

PRs and main pushes that leave the version files and package inventory alone
normally start no workflow. A matching edit or merge queue entry first compares
authored versions with the event base. Without an increase only the selector runs.
On a versioned PR, read-only checks cover the release and other affected files.
SDK source changes exercise candidate packages and generated templates. CLI and
Node checks run on all six platforms, with only the Linux x64 job packing
candidates. Manual `mode: validate` accepts an explicit scope, defaulting to `all`.
Only protected-main release runs can reserve tags or publish. GitHub evaluates
path filters against at most 300 files. Keep version bumps in a small diff for
large migrations and verify that the expected run started before promotion.

For [native SDK qualification](../scripts/test/native/README.md), select
`mode: validate` and `scope: native-sdk`. The `sdk` and `all` scopes include
the same checks. This builds `sunder-sdk` once and tests the crate, CMake SDK
and standalone `sunder-native` tool on all six native runners. The retained
downloads are validation outputs. Registering these three projects in the
public inventory does not select them for publication.

The portable App job publishes the Browser shell once. It stages the files
selected by `DesktopShell.targets` with the Desktop bootstrap and identifies
the artifact by run attempt and a digest over ordered file names and SHA-256
hashes. Unsigned packaging checks and newly built App installers use that same
input from the current workflow run. Packaging checks every embedded client
resource in the bundled Supervisor before signing. An independently installed
Host needs no UI assets. Retry and recovery reuse completed platform artifacts.

### Configuration ownership

Routine source, package-version and toolchain changes do not require workflow edits:

| Owner | Configuration |
| --- | --- |
| Project files and public package inventory | Package identities, independent versions and dependency constraints |
| `eng/toolchains.json`, `global.json` | Development .NET/Node/npm versions and native SDK distribution compiler; the Rust crate declares its minimum supported compiler |
| `eng/ci/platforms.json` | Native RIDs, runner labels, signing runner exceptions and packaging-smoke platforms |
| `Directory.Packages.props`, `eng/release/tooling.json` | Velopack version and Windows signing client version and checksum |
| `eng/test-oracles/ci-scenarios.json`, `template-smoke.json` | Required test scenarios and generated-template variants |
| `eng/test-oracles/core-test-policy.json` | Release-to-component coverage, package consumers, test/lane ownership, native shards and expected skips |

`scripts/ci/core_ci.py` prepares source, templates and interop inputs using project
metadata and generated output identities. `scripts/release/` owns component packaging,
signing setup, DMG verification and Full-only feeds. Workflows retain job order,
permissions, protected environments, credential scopes, artifact transport and action
SHA pins. Test additions under a scenario's declared owner are discovered automatically.
Build roots, prerequisites and report audits use the same scope. Ordinary setup reads
only development toolchains; App packaging explicitly requests Velopack/signing metadata.

Selected validation retains:

- locked restore, ordinary parallel Release build, portable .NET/public API tests;
- Node SDK/tooling/artifact tests, then rebuilt outputs for .NET interop;
- exact selected NuGet/npm archive identity, contents and digest checks, including
  GPL-3.0-only metadata, the canonical repository `LICENSE`, and matching documentation/notices;
- generated .NET and Node/React template builds and Host lifecycle tests;
- universal six-RID modules and cross-language Host integration;
- supported-surface comparisons against the protected PR/pre-push Git base;
- release-script fixtures and actual TRX/JUnit report auditing.

Template tests combine the selected archives with published dependencies. Different
package versions and exact older SDK dependencies are not rewritten into one version.
The test feed also retains literal first-party MSBuild SDK and package references
declared in the shipped .NET templates, even when those are older than a candidate.
An older authored version that was never published is not backfilled for testing.
The test feed is separate from the archives eligible for publication.

The workflow's platform and native-consumer jobs provide process and App packaging
checks, including actual official .NET/Node installation and Worker launch on all
six RIDs when Host is selected. Package.Build retains three disjoint method shards
per RID, selected only with .NET package validation. Names such as
`Test package builds · macOS x64 · shard 2/3` identify the work directly.
Sorted test identities are distributed round-robin; shards are concurrent partitions.
The native matrices retain their six-runner concurrency limit. Standalone packaging
executes every produced CLI binary and exercises authenticated Host readiness and
shutdown before retaining its bytes.

Supported RIDs are `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`
and `osx-arm64`. Executable tests use actual native architectures. Windows ARM64
App signing uses the x64 Azure signing client on Windows x64.

The supported Linux package browser backend is **WebKitGTK**, including on machines
that also have WPE installed. Install GTK 3, WebKitGTK 4.1 and libsoup 3; use an X11
or XWayland desktop session. On Debian/Ubuntu these are `libgtk-3-0`,
`libwebkit2gtk-4.1-0` and `libsoup-3.0-0`. Package capture uses WebKit's own viewport
snapshot, with bounded output, selected-region cropping and callback-safe retirement.
Optional WPE support is deferred: its current adapter cannot provide the required
capture/retirement guarantees. It is not silently selected as a reduced-function backend.

These checks do not fabricate deployed Registry recovery, whole-product performance
or production installer acceptance. Those retain their owning requirements. See
[the official runtime contract](OFFICIAL-RUNTIME-HANDOFF.md) and
[SDK compatibility](SUNDER-SDK-COMPATIBILITY.md).

## Publish developer packages

Change only the relevant project versions, review their real dependency constraints,
run `node scripts/release/check-sdk-version.mjs`, then merge the reviewed PR into `main`.
Dependencies and template dependency ranges are authored independently; increasing
a template's own version does not replace its dependency versions. Stable assembly
identity is reviewed separately from NuGet package versions.

| Project state | Publication action |
| --- | --- |
| Never published | Pack/test and publish |
| Authored version strictly exceeds the highest published SemVer | Pack/test and publish |
| Equal to or below the highest published SemVer | Skip publication for that project |

History comes from NuGet's version index, npm's complete version history and
published GitHub package archives, not mutable dist tags or exact-version absence.
For example, unpublished `1.9.0` is skipped after `1.10.0`. Prereleases participate
in SemVer precedence; build metadata cannot make a version newer. For source
changes without a version increase, run focused tests locally or dispatch validation.
Native versions and tooling checks are selected independently.
Only HTTP 404 means absent. Authentication, rate-limit and service failures stop.

The six public NuGets are `Sunder.Sdk`, `Sunder.Sdk.Avalonia`, `Sunder.Sdk.Stacks`,
`Sunder.Sdk.Worker`, `Sunder.Package.Build` and `Sunder.Package.Templates`.
The npm packages are `@younics/sunder-sdk`, `@younics/sunder-package-tool` and `@younics/create-sunder-package`.
Pins remain owned by [the toolchain policy](package-toolchains.md).

### Tested-byte handoff

For NuGet and npm the generated plan captures the workflow source and selected project metadata.
CI packs selected projects once and consumes those archives in its artifact tests.
Release documentation is bound to the same committed source before packing, then
source inputs are restored. Publication never rebuilds, repacks or edits an archive.

When a release also builds App, Host or CLI, SDK staging waits for every selected
native package, including App signing. A failed or unassigned packaging job can
then be retried without an SDK approval pending. SDK-only releases and recovery
from retained archives skip native builds unless the release plan selects one.
Native promotion and SDK publication keep separate approvals.

After these checks, staging creates immutable project tags and numeric GitHub drafts.
Each draft retains its tested archive, plan, checksums, provenance, SBOM and toolchain
record. `Sunder.Sdk.Stacks` also retains the source-exported
`sunder-platform-contracts.v1.json`. Catalog retention neither imports it into a
Registry nor grants Registry authority; no manually configured origin/catalog
receipt is needed to publish NuGet/npm packages.

Before every publication/finalization, the helpers verify actual remote bytes,
uploaded SHA-256 metadata, exact inventories, original source and remote tags.
Duplicate/case-colliding names, changed source and conflicting retries fail.
Source SHAs, asset IDs and hashes are derived provenance, not operator inputs.
See [retained handoffs](../scripts/release/RETAINED-HANDOFFS.md).

### Rust, CMake and standalone tool publication

The three native developer packages have independent stable versions. The private
`sunder-c` bridge tracks the CMake SDK version and pins the Rust crate. The tool
project pins both SDK versions. Update those pins together with their owners.
An increase on `main` selects the changed streams after the initial publication.
Publishing a new generator against unchanged SDKs retrieves their exact signed
GitHub downloads and checks the public crate against crates.io. The consumers
use the crate's own lock. The embedded C and C++ view headers must match the
published SDK. When building a new CMake distribution, keep its Rust sources,
manifest and locked dependencies aligned with the selected crate.

1. Run `mode: validate`, `scope: native-sdk` first. Check the Rust API, headers,
   minimum compiler, native consumers and the three Host tests for each RID.
   This dispatch has no signing or registry credentials.
2. Before the first release, protect `crate-sunder-sdk/v*`, `cmake-sunder/v*`
   and `tool-sunder-native/v*` against updates and deletion. Permit creation by
   the release workflow. Use the existing `sunder-app-signing` and
   `sunder-core-release` environments restricted to protected `main` for these jobs.
3. In `sunder-core-release`, set `CRATES_IO_OWNER_ID` to the approved account's
   numeric crates.io **user** ID. For initial registration only, set the
   `CRATES_IO_BOOTSTRAP_TOKEN` secret to a short-lived token issued by that
   account with permission to publish a new crate. Verify the account and name
   before approval. An occupied name, including `sunder_sdk`, stops bootstrap.
4. Dispatch `mode: release`, `scope: native-sdk` from protected `main` for that
   first publication. It selects all three streams. The signing environment
   signs and timestamps Windows executables and signs and notarizes the exact
   macOS ZIPs. Both Mac producers exercise the hardened runtime with an ad hoc
   signature and only the .NET JIT entitlement. Distribution requires a
   timestamped Developer ID Application signature from the configured team.
   Separate native runners test the resulting distributions without signing
   credentials. Windows ARM64 signing uses the x64 signing client;
   qualification runs on ARM64. Both Windows jobs require the approved
   publisher's DER-encoded certificate subject SHA-256 in `eng/release/tooling.json`.
   Review that identity against previously verified public installers before
   any change. Short-lived certificate renewal alone does not change it.
5. After successful registration, revoke and remove the bootstrap token. Set up
   [crates.io Trusted Publishing](https://crates.io/docs/trusted-publishing)
   for `Younics/sunder-core`, workflow `sunder-sdk-release.yml`, environment
   `sunder-core-release`. Subsequent uploads require that trust and the configured
   owner. They use a short-lived OIDC exchange.

The protected publisher checks all thirteen audited downloads before signing the
selected file names and SHA-256 digests, plan and qualification with GitHub build
provenance. This includes the Linux ZIPs and all CMake SDKs. It retains drafts
before uploading the tested `.crate` through the registry API. It verifies the
sparse-index checksum, yanked state, owner and downloaded bytes before promoting
the crate release, CMake SDK and finally the generator. Check the
[author guide](native-packages.md) for client-side verification.

For a lost upload response, preserve the original run. The publisher checks the
registry for the same bytes and never automatically repeats an uncertain upload.
Re-run failed jobs for an incomplete stage. A fully staged batch can be resumed
by an explicit `native-sdk` release dispatch with matching versions on the same
source or a descendant. Recovery verifies the original signed subjects, tags,
source and run, including any streams already promoted. Reject conflicting
downloads and preserve the original evidence.

### Registry authentication

Use the protected `sunder-core-release` environment and its configured approvals.
Release selection derives source commits and asset locations automatically.
Protect `main`, and protect `nuget-*/v*` and `npm-*/v*` against updates and
deletion while permitting the workflow token to create them. App/CLI/Host keep their
own restricted creation/signing policies. Keep release jobs serialized.

Package jobs need `contents: write` because GitHub hides drafts from read-only
tokens. Build/test and metadata evaluation receive no publication secrets. Only
the registry's publishing step receives its credential; finalization receives
neither registry credential.

#### NuGet Trusted Publishing

Create a [NuGet.org trusted publishing policy](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing):

| Field | Value |
| --- | --- |
| Repository Owner | `Younics` |
| Repository | `sunder-core` |
| Workflow File | `sunder-sdk-release.yml` (filename only) |
| Environment | `sunder-core-release` |
| Package Owner | The actual NuGet owner of the six public packages |

Permit pushing new packages and versions for the six exact names above, not
unlisting/relisting. Store `NUGET_USER` as an environment variable or existing
environment secret: it is the policy creator's individual NuGet username, not an
email address or organization name. The workflow prefers the variable.

After downloading retained bytes, the pinned official `NuGet/login` action exchanges
GitHub OIDC (`id-token: write`) for a short-lived key passed only to the publish step.
There is no stored-key fallback. A successful `dotnet nuget push` completes the
publication step; NuGet validation, signing and indexing continue asynchronously.
The pipeline does not wait for registry downloads or perform post-publish readback.
Revoke any old long-lived publishing key only after a successful replacement.
Local tests do not prove OIDC exchange or production publication.

#### npm token authentication

Store `NPM_TOKEN` in `sunder-core-release` (or the existing repository secret).
The npm account needs publishing rights to all three packages in the `@younics`
organization scope. Use a granular token with package write permission
and 2FA bypass for unattended CI. Initial package creation may require broader
package access; restrict it to the three exact names after successful bootstrap.
Do not grant organization-management permissions. Rotate before expiry.

The token is passed as `NODE_AUTH_TOKEN` only to npm publication.
`id-token: write` supplies Sigstore provenance, not npm authentication. No npm
trusted-publisher setup or placeholder publication is required.

For a missing selected version, preflight validates the archive, protected-main
workflow and provenance context, authenticates with `npm whoami`, then performs
`npm publish --dry-run` with scripts disabled. Actual publication uses public access,
provenance and the final consumer channel: `latest` for stable versions, `next` for
prereleases. A successful publish completes the step without registry polling,
reinstallation, signature/attestation readback or a separate channel-promotion phase.
A pre-publish version-history lookup skips existing versions and refuses to backfill
below a newer publication. Publishing failures propagate immediately.
Automatic npm provenance names this repository, main workflow and its source commit.

The finalization job requires successful publishing jobs (or no selected packages
for that registry), then publishes the retained GitHub drafts. It checks their
original artifact evidence and tags, without querying npm or NuGet again. A green
release means the registries accepted the uploads; package availability can follow
later as each registry finishes processing.

### Recovery and historical cleanup

Prefer **Re-run failed jobs** on the original run. Preserve successful build/stage
artifacts. A new dispatch of the same protected-main source can recover a fully
staged draft batch from retained releases, skipping builds. Incomplete staging
requires the original failed job and its tested Actions artifact; missing/conflicting
bytes never permit a rebuild under the same published version.

A later protected-main commit can also recover a complete staged batch when its
package identities/versions still match the retained plan and the original source
is an ancestor of the workflow commit. This lets a publishing-tool fix resume an
interrupted release. The workflow fetches full history, reuses the original plan,
archives, tags and evidence, and reports both artifact and workflow source commits.
It does not pack or stage replacement artifacts. Versions already in the registry
are skipped; finalized GitHub releases are also skipped even if registry indexing
has not caught up. Remaining NuGets are uploaded from the retained archives.

Unpublished npm archives still require their original source workflow: npm's
automatic provenance binds the publishing workflow commit. Later-source recovery
can skip already-published npm versions, but cannot sign an older tarball as if it
were built from the new workflow source. For a batch whose npm publication already
succeeded, the corrected workflow can finish the outstanding NuGets and drafts.

npm and NuGet are not a cross-registry transaction. A failure can leave a published
prefix and private GitHub drafts. On retry, a pre-publish metadata lookup skips
versions already present; NuGet also accepts an exact-version duplicate push via
`--skip-duplicate`. An unsuccessful command fails the run, including an ambiguous
lost acknowledgement; retry after the registry has processed the upload. There is
no registry-availability waiting loop. Do not move a tag or clobber an asset to
recover. Investigate irrecoverable conflicts and use a new authored version where
necessary.

Historical releases/tags are not automatically deleted. Cleanup follows successful
replacement publication and explicit confirmation of the deletion scope.

If an initial publication fails because its npm scope is unavailable, a rename
requires freshly built and tested archives. Retained plans, archives and provenance
must not be relabeled. The unchanged NuGet versions can still collide with the old
batch's drafts/tags: recovery requires matching package metadata and a complete
retained batch from an ancestor of the workflow source.
Before restarting those unpublished versions, retain the failed batch's assets and
digests, verify absence in both registries, and explicitly approve removal of the
conflicting unpublished drafts/tags. Any already-published version keeps its original
bytes and source; use a new authored version for changed payloads.

## Publish App, CLI or standalone Host

App, CLI and Host author independent `<Version>` values in `Sunder.App.csproj`,
`Sunder.Cli.csproj` and `BundledHostVersion.props` under `languages/csharp/dotnet/host/`.
Supervisor, Runtime and Guardian import the shared Host version at restore and
build time. Older tags declare it in `Sunder.Host.Supervisor.csproj`. Selection
reads one unconditional literal version; packaging verifies its evaluated Release
value. The bundled CLI keeps its CLI version. Strict App packaging checks all
three Host dependency manifests and the Runtime's Guardian reference before signing.
The .NET SDK's implicit `1.0.0`
default is not a release version owner. The integrated-workflow cutover authored
App `1.0.1`, Host `1.0.0` and CLI `1.0.0`; developer packages are versioned independently.

On protected-main pushes, only components whose versions increased in the merge
enter the native selection. A release dispatch considers all three components.
Selection compares each candidate with its published `app/v*`, `cli/v*` or
`host/v*` releases. Stable releases ignore prereleases as
their baseline; prereleases also respect already published stable versions.
An established major may receive a newer maintenance release alongside a newer
major, but it cannot replace that newer stable App as GitHub `latest`. A previously
unpublished older major is not backfilled. Drafts do not count as publications.

Native selection is independent of SDK publication and SDK artifact recovery.
An App-only increase runs Host and CLI checks and reserves only the App tag.
After required validation, **Prepare native releases** creates immutable tags and
drafts and retains `native-release-plan.json`, binding component, version, source,
workflow and original run ID before packaging starts. Tag policies must permit
workflow creation of `app/v*`, `cli/v*` and `host/v*`, while preventing updates and
deletion. Native packaging and publication remain in this same **Release** run.

**Re-run failed jobs** preserves successful platform artifacts, retained for 90 days.
A retry after successful artifact upload reuses those bytes, including failures in
later cleanup/reporting. An incomplete reservation requires its original run.
Expired, missing required or conflicting retained inputs fail rather than replacing
already retained bytes. A complete draft can recover on later protected `main`
when the original source is an ancestor and the authored version still matches.
Recovery verifies the original plan, complete inventory, hashes, tag and provenance
and publishes those retained bytes without packaging or signing again.

Older exact-tag workflows remain historical evidence. Existing tags keep their
original source; a draft without the integrated reservation must finish through its
original workflow or use a newly authored version. The original `app/v1.0.0` release
is therefore separate from the `1.0.1` cutover. New releases start from `main`.

Permit protected `main` in `sunder-github-release-promotion` and `sunder-app-signing`.
Preserve the configured environment protections and signing identities. Release
runs serialize selection and promotion, including maintenance-major `latest` checks.
CLI/Host archives have no OS signing step. Stable App versions use the `stable`
Velopack channel; prereleases use `beta`.

App packaging produces Full-only Velopack channels such as `app-win-x64-stable`:
signed Windows Setup executables, unsigned Linux AppImages and signed/notarized
macOS drag-to-install DMGs. The Host archive contains `Sunder.Host.Supervisor`,
`RuntimeHost/Sunder.Runtime.Host` and `RuntimeHost/Sunder.Host.Guardian`.

## App Bundle Versions

The App contains CLI, Supervisor, Runtime and Guardian from its own source commit. On first
use it copies the Host bundle into a stable, versioned current-user payload directory.
Standalone CLI/Host versions remain independent.

On macOS the desktop launcher is `Contents/MacOS/Sunder.App`. Its managed
entry point, self-contained runtime, settings, `Cli/` and `RuntimeHost/` live
in `Contents/Resources/`. `RuntimeHost/Sunder Supervisor.app` uses the same
layout and contains `RuntimeHost/Sunder Runtime.app` in its Resources. The
Runtime's Resources include the Guardian executable. Sign the Guardian before
the Runtime, then the Supervisor, then the App. This lets macOS seal managed
bytes without extended attributes that would disappear from a Full update.
Packaging verifies signatures and bundle requirements again from the actual
Full archive, restoring only Velopack's `sq.version` link.

Strict packaging imports no mutable Velopack history and rejects Delta packages.
The release contains six Full nupkgs, six channel manifests, two Windows Setups,
two Linux AppImages and two macOS DMGs. Portable ZIPs are local macOS intermediates
only. Install scripts check checksums and platform signatures. Updates install no
privileged Host companion; protected App directories can still require OS authorization.

## App Signing And Notarization

Configure `Younics/sunder-core` → Settings → Environments → `sunder-app-signing`.
Windows values may be variables or secrets (`vars` wins); Apple material must be
environment secrets. Workspace signing Terraform provisions Azure account/OIDC
trust separately and is not run during release.

Windows: `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`,
`AZURE_TRUSTED_SIGNING_ENDPOINT`, `AZURE_TRUSTED_SIGNING_ACCOUNT_NAME` and
`AZURE_TRUSTED_SIGNING_CERTIFICATE_PROFILE_NAME`. Azure OIDC supplies signing access;
no private key/PFX is stored in GitHub. Optional `WINDOWS_PUBLISHER_SUBJECT` adds an
exact certificate-subject check; omitting it does not disable signature validation.
Protect the signing environment with reviewers and restricted protected-main access.

Apple: `APPLE_BUILD_CERTIFICATE_BASE64`, `APPLE_CERTIFICATE_PASSWORD`, `APPLE_ID`,
`APPLE_APP_SPECIFIC_PASSWORD`, `APPLE_TEAM_ID`, `APPLE_SIGNING_KEYCHAIN_PASSWORD` and
`APPLE_SIGN_APP_IDENTITY`. Use Developer ID Application with `com.younics.sunder`.
Packaging signs/notarizes/staples the App, then packages those unchanged bytes in
a signed/notarized/stapled DMG. No Installer certificate is required;
`APPLE_INSTALLER_CERTIFICATE_BASE64` and `APPLE_SIGN_INSTALL_IDENTITY` are not prerequisites.
