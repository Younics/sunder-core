# Core test evidence

Sunder Core does not check expanded test identities into git. The xUnit adapter's
TRX definitions/results and Node's JUnit testcases are the executable discovery
authority. Raw reports stay in ignored local paths and CI artifacts.

`eng/test-oracles/core-test-policy.json` is the small checked policy surface. It
contains component scopes, primary lanes, expected project/lane ownership, report
groups, explicit expected-skip rules with reasons and owners, and audited inert
.NET history entries. Each inert source is pinned by its LF-normalized SHA-256
and reason and must still have an unconditional literal `Compile Remove` in its
owning SDK project. Conditional, indirect or re-including project shapes fail
closed; this is not a general MSBuild evaluator or an ignore list for runnable
tests. Frozen history bytes remain untouched and are not recompiled. Source
inspection supplies declaration-level filtering, platform support, and external
prerequisites at runtime; parameterized and generated cases come only from the
test adapters. `check-core-test-policy.mjs` rejects an empty test project, an
empty lane, unreachable lane/OS assignment, ownership drift, or stale expected-skip identities. OS
eligibility comes from conditional test attributes; platform words in test names or
file paths do not restrict portable fake/content tests. It also checks every
literal workflow `--require-test` and named `--scenario`/`--require-scenario`
selection against current declarations before expensive CI work starts. Required
scenario owners live in `eng/test-oracles/ci-scenarios.json`. Scenarios select by
primary lane, declared external input, or owning suite. Every selector must match;
new and renamed cases keep their coverage without a workflow edit. The official
runtime scenario runs every `CurrentRidExecutionRuntime` case and the prepared
Worker archive cases on each supported RID. Its fixture installs only the
exact vendor runtimes a test requests.

```text
node scripts/test-oracles/check-core-test-policy.mjs
node scripts/test-oracles/run-core-test-lane.mjs --primary-lane host-platform
node scripts/test-oracles/run-core-test-lane.mjs --test Sunder.Package.Build.Tests.PackageOutputLockTests.SharedOutputLock_InteroperatesWithNodeProducerWhenAvailable
```

Primary lanes remain a disjoint execution partition. `dotnet-linux` owns
OS-neutral .NET behavior, `host-platform` owns OS-specific or process-capable
.NET behavior, `official-runtime` owns actual vendor-runtime installation and native
Worker launch, `app-packaging` owns the bundled App output contract, `node` owns
Node cases, and `release-artifact` owns fixtures and externally supplied artifact
cases. The lane gate checks the current operating system and every declared
executable, exact opt-in variable, file, and directory before reporting READY.
A lane with no runnable declaration fails. A READY-selected result that is
missing or skipped also fails.

App, Runtime and Build symbolic-link security facts/theories belong to `host-platform` and
probe the local Windows creation privilege during ordinary local runs. They report
an exact capability skip when it is unavailable. `core_ci.py platform` and the
reporter's `--native-partition` selection set `SUNDER_REQUIRE_TEST_PREREQUISITES=1`:
the fixtures execute and fail if the privilege is missing. Native evidence also
rejects skipped symbolic-link fixtures independently of that flag. Other explicit
security qualification must set the flag too. Ordinary invalid-path and malformed
evidence assertions run independently of symbolic-link availability.

Platform eligibility belongs in conditional attributes, not successful early returns.
The declaration checker rejects direct OS-return bypasses and prerequisite catches
that immediately return; fixture strings/comments do not count as executable guards.
Windows DPAPI and Windows/macOS hidden-attribute/case-alias assertions run in their
native lane rather than being reported as passing by the portable Linux lane.
Native qualification also requires the matching Linux Secret Service/macOS Keychain
integration. Linux Host uses a disposable private bus/keyring, with required
prerequisites documented in [CI setup](../../scripts/ci/README.md). Scheduling this
integration is not evidence that it passed on either Linux architecture.

Tests launching local Node declare `[Trait("Prerequisite", "Node")]` or a
`Node24Fact`/`Node24Theory` attribute. Test names such as `CrossLanguage` or `Interop`
do not imply a tool dependency; corpus-only .NET checks need no Node process.
Shell fixture execution uses Python's shared native-Bash launcher, so its declared
prerequisites include both Python and Bash.
Python release fixtures require 3.11 or newer, matching the release helpers. The
readiness gate checks the minor version rather than accepting any `python3` alias.

Component scopes are independent of those lanes. The disjoint owners are `npm`,
`dotnet`, `app`, `host`, `cli` and `repository` (CI/release tooling); their union is
`all`. `sdk` is a validation bundle of npm/.NET libraries, Host/CLI consumers and
repository checks. The same scope controls build roots, prerequisites, execution and report
auditing. Package-side Avalonia and `Sunder.App.Bridge` contracts belong to .NET libraries.
Desktop-dependent process/approval tests live in `Sunder.App.Integration.Tests`;
Runtime tests have no project reference to the desktop App. Mixed architecture
tests that inspect App source explicitly declare `[Trait("Component", "App")]`.
Public package inventory, wire schemas, byte-preserving checkout, development
toolchain and reporting/workflow contracts belong to repository validation, which
is included in the SDK validation bundle and every active release validation selection.

```sh
python3 -B scripts/ci/core_ci.py portable --scope sdk --list
python3 -B scripts/ci/core_ci.py portable --scope sdk
python3 -B scripts/ci/core_ci.py portable --scope repository
```

## Runtime evidence

### Named CI scenarios

Scenarios combine existing declarations for generated templates, SDK/Host interop, App VM interop, output
locks, official runtimes and Agent-family acceptance. They share the existing
runner and evidence checker; their required environment flags are applied by the
runner. Supply the actual selected archives/directories before execution.

```sh
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --scenario interop --list
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --scenario interop --configuration Release
node scripts/test-oracles/summarize-core-test-results.mjs artifacts/test-results/scenarios/interop --allow-partial --require-scenario interop
```

Scenario reports default to their own directory. `--list` changes no reports or
environment, and required-scenario evidence rejects missing or skipped execution.

Run `native-template-host` once per standalone starter on each target platform.
Set `SUNDER_NATIVE_TEMPLATE_ARCHIVE` to a trusted generated `.sunderpkg` and
`SUNDER_NATIVE_TEMPLATE_ARCHIVE_SHA256` to the lowercase SHA-256 from the producer.
Use a separate results directory for each run. The scenario verifies the archive
before execution, then exercises installation, re-enablement, recovery, RPC,
development ownership and retirement. It executes native code with the test
account's privileges. Use an isolated runner with no production credentials.

### Local iteration

Use the smallest meaningful check first. A passing focused test does not replace the
full CI gates, but a full artifact rebuild is not needed after each source edit.

```sh
# Changed behavior first (replace the class/method selector for the task).
dotnet test languages/csharp/dotnet/tests/Sunder.Package.Build.Tests/Sunder.Package.Build.Tests.csproj --no-restore --filter FullyQualifiedName~ServiceApiEditorGeneratorTests

# Fast owning-project check: existing portable lane, including on macOS/Windows.
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --project Sunder.Package.Build.Tests --primary-lane dotnet-linux --build

# Inspect exactly which declarations are selected, without execution or report cleanup.
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --project Sunder.Package.Build.Tests --primary-lane host-platform --list

# Process/build integration when the changed boundary warrants the whole lane.
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --project Sunder.Package.Build.Tests --primary-lane host-platform --build

# Full owning project once at a coherent integration checkpoint.
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --project Sunder.Package.Build.Tests --build
```

`--build` compiles current source without restoring. Restore explicitly after dependency
changes. When source has not changed since compilation, omit `--build` to reuse those
test binaries. Project-scoped reports go under `artifacts/test-results/local/` by
default and do not remove other lanes' reports. Projects have a bounded 60-minute
watchdog, except Package.Build selections containing `host-platform`, which get
90 minutes. Hosted Package.Build runs use the method partitions described below;
the project budget applies independently to each shard.
`--timeout-ms` explicitly overrides the project budget. VSTest's per-case hang
watchdog is five minutes for ordinary/fast selections, fifteen for process-capable
ExecutionRuntime.Build selections, and twenty for Templates and Package.Build
process selections (including full-project runs). Release-only Templates selections
retain their previous ten-minute case bound. Build's fifteen-minute child
commands and ExecutionRuntime.Build's five-minute commands retain their own
bounds. Templates keeps ordinary child commands at four minutes; only universal
six-RID packing gets ten. The outer project and CI job watchdogs remain separate.

The reporter streams stdout/stderr into console and retained diagnostic files.
Its process sidecar records the command, elapsed time, exit status/signal, timeout
or spawn error, and confirmed cleanup. A dedicated Unix process group or Windows
Job Object owns descendants; Windows assigns the launcher while suspended, before
it can create children. The reporter kills and drains remaining owned processes
before advancing, even after a normal launcher exit. Unconfirmed cleanup or
cancellation stops the selection. The native platform jobs exercise these cleanup
regressions on each OS before the .NET lane, including Windows Job Object behavior.
Preflight runs before restore/build and uses the existing Node spec/JUnit reporter.
Its reports and failed process fixtures are retained under `artifacts/process-preflight/`,
separate from the .NET lane evidence; successful fixtures are removed.
The sidecar starts incomplete before launch, so a killed reporter cannot leave
apparently passing evidence. Log-write failures also go through process cleanup.

Hosted Package.Build shards enable `SUNDER_TEST_DIAGNOSTICS=1`. Set it locally to retain VSTest diagnostics and detailed test progress for
Build/transport/template selections and mini crash dumps for unexpected Package.Build
testhost failures. Normal runs retain compact command/process reports and hang
watchdogs. On Linux, process sidecars include before/after memory and cgroup OOM
counters when readable, plus available filesystem space. These are diagnostic
observations, not automatic attribution of a crash to OOM. `CapturedProcess`
fixtures record child-command start/wait/exit
timings under the reporter's diagnostic directory, so an outer abort need not erase
the last started command. No production Runtime timeouts or lifecycle behavior change.

| Change | Validation to select |
| --- | --- |
| Parser, compiler, planner, mapper or business rule | Changed class/method and portable owning-project lane. |
| MSBuild, dependency/resource ownership, output publication or locking | Relevant process/artifact tests; broaden to `host-platform` for shared orchestration changes. |
| Public SDK/wire/persisted contract | Public API/contract checks and affected consumers, in addition to owning tests. |
| Packed tooling/template or native asset change | Relevant fresh-package/template/native scenario with its prerequisites. |
| Migration checkpoint, broad shared refactor or release | Full affected suites and existing CI/native/release lanes. |

Run workspace Build/Rebuild for build-graph/cross-repository changes and final cutover.
Do not repeat broad checks after documentation or unrelated edits. Keep useful small
theories for distinct inputs/bounds; avoid cloning a full process fixture for the same
behavior. Identify the surviving coverage before deleting or merging a test.

Manifest/output tests consume the source-built `ManifestPackage` project under
`Sunder.Package.Build.TestFixtures`, through an ordinary project reference. Its
authored SDK calls define the capability expectations. Tests that need deliberate
dynamic reflection keep their separate fixtures and acknowledgements; unrelated
test-helper reflection is outside the manifest input.

App process-policy behavior consumes the source-built `GeneratedOwnedRpc` App/Worker
fixture through project references and a build-produced path marker. It links the
existing implementation-first sources and validates the composed package before use.
Fresh restore/build/pack coverage remains in Package.Build's build-system tests.
Host-aware policy, runtime-management and package helpers live in
`Sunder.Runtime.Host.TestSupport`, shared by Host and App integration tests;
`Sunder.Core.TestSupport` remains host-neutral. App integration has no dependency on
the Host test assembly. Shared build dependencies retain caller globals such as
`GeneratePackageOnBuild=false` and `BuildProjectReferences`; only source-lock lease
properties are removed when resolving their project references.

The normal-entry-point Windows WebView regression launches the real App executable
with an isolated profile and a policy-admitted development package. Its observer
neither replaces `Main` nor sets an apartment; it checks native page interaction,
reopen, secondary-process forwarding and ordered cleanup. CLI/Host installer payloads
are omitted from its private App copy and the test supplies an explicit external
Runtime, so it does not modify the developer's PATH or persistent Host deployment.
Dedicated STA capture probes and pre-Main RPC hooks cover different boundaries.
Capture-probe executables use the owning test project's dependency manifest so
.NET selects its native graphics assets, including the universal macOS assets.
The owning Windows capture probe also exercises the production browser manager and
package controls: one lazy environment, isolated profiles/storage/workers, repeated
controller reuse, history clearing, stale bridge authority, sibling preservation,
in-flight callback drains, genuine parent-window closure during acquisition and
final held-process/root reclamation. It also terminates the SDK/frame-selected
owned renderer and checks unavailable fallback, fresh reload and sibling survival.
The normal entry-point observer separately
checks shell move, reload, rapid close/reopen and hotbar removal. The Windows probe
observes controller acquisition, the expected navigation, and the page's worker/bridge
readiness on the original STA. Its scenario watchdog is distinct from the three-second
UI responsiveness and fifteen-second native retirement allowances. An empty SDK
process snapshot is not exit proof. WKWebView/WebKitGTK probes qualify their own native cleanup, not Windows
sharing by analogy. Test-owned homes must fit the backend's native descendant path
budget; configured roots are never silently relocated to make a run pass.
Shared Host test support records its exact Worker project output in assembly metadata
rather than guessing a build configuration from the test-output folder, including
when alternate output paths are used.

Only parallelize independent checks. The Node matrix and `core_ci.py module` build
private source/dependency trees with workspace links redirected into each copy.
After compilation the package-tool tests run up to two independent test files
at once. Builds, SDK tests, scaffolding and template generation stay sequential.
Matrix runs remove successful copies and retain failed ones for diagnosis; the
interop producer remains available for its consumers. `SUNDER_NODE_MODULE_WORKSPACE_PATH`
identifies the producer workspace alongside its archive and current-RID leaf. The
Node caller bundles the SDK, fixture source and generated RPC imports from that
workspace; official-runtime preparation returns the same explicit workspace/package
input pair. For direct commands using
checkout outputs, finish npm artifact cleanup before compiling the Node helpers:
from `languages/typescript/node`, run `npm run build` and
`npm exec -- tsc -p packages/package-tool/tsconfig.test.json` using the repository's
Node/npm versions. Run the required interop selection without another cleanup of
those outputs in parallel. After a prerequisite failure, rerun the affected cases
rather than repeating already-passed full suites.

Canonical JSON uses UTF-8 without a BOM and LF line endings. `.gitattributes` keeps
exact input bytes across checkouts; `.editorconfig` guides editable JSON without
save-time formatting rules for frozen evidence. The existing checkout-byte test
also inspects the actual tracked and non-ignored new contract, template, schema,
compatibility and test inputs, not just Git's checkout filters. Run the same quick
check directly with `node scripts/test-oracles/checkout-bytes.mjs`. The Node matrix
and shared producer preparation run it before copying/building package inputs,
report every affected path together, and never repair or regenerate files. Meaningful
LF source edits and invalid conformance JSON remain testable. Ordinary app settings,
NuGet `packages.lock.json`, ignored dependency/output files and authored deletions
do not acquire a new canonical-byte gate. Existing byte/hash assertions remain.

### Browser companion checks

The portable App job publishes the Browser shell for a reserved test origin
and checks its assets, profile storage and QR scanner. The portable .NET job
checks a generated presentation. These steps run in the existing Linux jobs.
The App job retains the installed subset and the Desktop bootstrap for native
packaging. Hosted settings, service workers and the hosted entry point stay on
the runner. The default local Browser check removes all temporary output.

For a local run, set `CHROMIUM` to the executable path. Each Chromium check
starts a fresh profile and serves only the selected files on loopback. The storage and
scanner checks need Node and Chromium. The presentation check also needs the .NET
SDK, `wasm-tools`, the Release task binaries and access to the fixture's NuGet
dependencies. From the repository root:

```sh
dotnet workload install wasm-tools --skip-manifest-update
CHROMIUM="$CHROMIUM" python3 -B scripts/ci/core_ci.py browser --scope app --work artifacts/desktop
dotnet build languages/csharp/dotnet/packages/Sunder.Package.Build -c Release
CHROMIUM="$CHROMIUM" python3 -B scripts/ci/core_ci.py browser --scope dotnet
```

The scanner check substitutes a synthetic video stream for the camera and
tests permission denial, late grants, cancellation and track cleanup.

The presentation check builds a disposable [single-project package](../package-development/SINGLE-PROJECT-AUTHORING.md#browser-presentations-experimental)
for two RIDs, compares source and prebuilt archives, checks the indexed
Browser files and launches each declared view in an opaque sandbox. The picker
view uses the companion loader with in-memory files, dismisses one selection
and reads a synthetic file on the second attempt. The check verifies input
cleanup after both decisions, rejection when the picker module is absent,
early shutdown and a rejected view ID. It needs no installed Host.

### Owning-job CI evidence

`run-dotnet-tests-with-results.mjs` executes selected .NET projects serially and
writes one TRX per project. `run-node-test-matrix-with-results.mjs` starts with
isolated generated output, builds the selected workspaces, and routes their Node
groups through the dual spec/JUnit reporter. Selected Python and shell release fixtures
write a separate JUnit report. Python runs are batched once per source module while preserving
per-method timings, failures and skips. The [CI commands](../../scripts/ci/README.md)
own preparation, execution order, temporary cleanup and artifact retention.

The Node matrix builds the SDK, package tool, and scaffolder before enabling the
packed closure and service scenarios. The optional-reference Worker child case
belongs to the package-tool `service-resources` tests: both TS and JS parents
generate their provider and require exactly one passing child case with no skips.
The standalone SDK run does not register that fixture-only child case.

Node inspector fixtures invoke the native Node executable with an entry-point-scoped
preload; `.cjs` files are not Windows executables. Watch fixtures retain the real CLI
and require its graceful zero exit and staging/lock cleanup. Unix sends OS SIGINT;
Windows dispatches the installed signal handler through test-only IPC because Node's
`child.kill("SIGINT")` uses forced termination there. This tests watch shutdown, not
native Windows console Ctrl+C delivery, and adds no production IPC or inspector hook.
Packed fixtures share `scripts/npm-command.mjs`; isolated producers copy that helper
alongside their source tree. Direct package-tool runs that select Worker-transport
cases also require `tsc -p packages/sdk/tsconfig.test.json` first, as in workspace test order.
The matrix prepares that SDK harness automatically for a separately selected
package-tool test job too; the all-in-one run compiles it only once.

```text
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --configuration Release
node scripts/test-oracles/run-node-test-matrix-with-results.mjs
node scripts/test-oracles/run-release-fixtures-with-results.mjs
node scripts/test-oracles/summarize-core-test-results.mjs
```

The summarizer writes accepted `core-test-evidence.json`, not a second case inventory. It
contains aggregate discovered, executed, passed, failed, and skipped counts for
each report, project/lane pair, and lane. The only individual test identities in
the compact evidence are tests that actually skipped; each must match an
explicit policy rule and is recorded with its reason and owning lane. An unknown
skip, unknown result, missing report, missing project/lane owner, omitted selected
.NET declaration, inconsistent TRX counter, failed/aborted run, failed command
sidecar (even beside a passing TRX), failed test, or report containing zero tests
fails evidence generation. Raw TRX/JUnit artifacts retain individual
outcomes and durations for diagnosis.

Every attempted summary also writes `core-test-summary.json` with observed counts,
failed cases, invalid reports, failed/incomplete command sidecars and missing coverage.
Only explicit `--github-summary` calls append diagnostics to the GitHub step summary;
reporter unit tests, including in-process and child-process fault injection, have
no implicit hosted presentation side effects. Restore/build
commands retain binlogs and execution sidecars even when tests have not started;
profile sidecars begin incomplete so cancellation cannot imply successful execution.

The single **Release** workflow at `.github/workflows/sunder-sdk-release.yml` selects
checks before toolchain setup. Main pushes compare version increases since the
push's `before` commit against published history. Read-only PR and merge-queue
checks require an authored version increase against their base commit. Manual
`mode: validate` selects a scope, defaulting to `all`. The policy's
`releaseValidation` and `packageConsumers` entries map selected versions to existing
owners and exact consumer scenarios, deduplicating shared coverage. On a versioned
PR, source and test changes also select their owners; SDK changes exercise candidate
packages and generated templates. Path filters skip unrelated PRs and main pushes.

The [native SDK checks](../../scripts/test/native/README.md) run for the
`native-sdk`, `sdk` and `all` validation scopes and native developer package
version increases. `sdk-inputs` prepares one Rust crate and browser adapter.
`sdk-build` records the SDK, executable and notices for each RID. During a
tool release, `sign-sdk` signs Windows and macOS executables and notarizes
the macOS ZIPs. Standalone validation has no signing credentials.

Each `sdk-platform` runner checks its input digests before running three
matching starters, three mixed-language starters and three headless Workers.
For each matching starter, `native-template-host` requires an actual install,
activation, recovery and retirement. The collector checks the reserved
distribution hashes, archive, installed identity, platform, report attempt
and independent TRX evidence for all 18 executions. The ordinary aggregate
requires every selected job, including signing when requested. Only the
[protected publisher](../SUNDER-CORE-RELEASES.md#rust-cmake-and-standalone-tool-publication)
can attest and promote the qualified downloads.

The **Verify tests** job runs with `always()` when checks were selected, downloads
available reports and runs `summarize-core-test-results.mjs <directory> --selection
artifacts/validation-selection.json --aggregate --component-layout --github-summary`.
It requires only the selected component jobs and exact additional scenarios, including
`cli-clients` when CLI is selected without Host. PR and merge-queue validation
run the CLI and Node component tests on each supported RID. The Linux x64 job
owns candidate packing; the aggregate checks each additional RID separately.
Report paths and artifact names include `selected`, the component and partition.
This checks selected ordinary .NET declarations, required CI scenarios, script fixtures,
Node source coverage and owning reports without rebuilding or rerunning suites.
Downloaded reports resolve absolute paths against complete declared source paths,
so different checkout roots retain component ownership. Native
jobs enforce their own per-architecture required execution and platform-specific
skip rules; the aggregate does not reinterpret Windows/macOS skips as Linux results.
The aggregate additionally requires accepted lane evidence under every selected native
RID artifact. It reconciles each native partition's actual TRX reports against its
OS-specific selection, rejecting missing declarations, foreign/overlapping partition
results, duplicate project reports and counts that disagree with the reports.
Passing results from another architecture cannot cover a missing runner or shard.
Upstream job results also reject failures outside test execution, such as packaging
or artifact upload failures. Its summary is retained when a producer fails or is cancelled.
Externally gated live Registry, Agent and retained-release tests retain their
explicit inputs and owning acceptance lanes, rather than pretending an unselected
skip is execution evidence. The two App web-bridge JavaScript VM tests are required
by the App-owned `app-interop` scenario; SDK/Host interop has its own scenario.

Native/process and App packaging checks use the workflow's **platform** and
**native-consumers** matrices. All selected partitions produce the same compact
evidence. The policy's `nativePartitions` assigns Package.Build's native methods to
three shards per RID, selected only with .NET package validation. Sorted declaration identities are distributed round-robin before OS
filtering, including methods in partial classes; each theory stays intact. `main`
owns that component's remaining native projects and App/Windows side scenarios.
Names include `Test Host · Linux ARM64` and `Test package builds · macOS x64 · shard 2/3`.
Every partition
runs in a separate checkout with its own result/artifact suffix; the matrix admits
at most six concurrent jobs. Official-runtime and unsigned-packaging validation
share a subsequent six-runner matrix after platform jobs finish.

```sh
node scripts/test-oracles/run-dotnet-tests-with-results.mjs --scope sdk --native-partition package-build-1 --list
python3 -B scripts/ci/core_ci.py platform --scope sdk --partition package-build-1
node scripts/test-oracles/summarize-core-test-results.mjs artifacts/test-results/sdk/platform/package-build-1 --scope sdk --allow-partial --require-native-partition package-build-1
```

The unpartitioned local `--primary-lane host-platform` selection still runs the whole
owning lane. Project tests run sequentially, with ordinary
parallel MSBuild inside each build; race-sensitive test collections retain their
own serialization. Package.Build caps compiler-heavy collection concurrency at two
to fit alongside build processes on CI workers. Linux .NET test commands default
`MALLOC_ARENA_MAX` to `2`, preserving an explicit caller value, to bound glibc arena
retention across repeated compiler metadata loads. Node artifact cleanup completes
before Node outputs are rebuilt
for .NET interop.

The Windows x64/ARM64 platform jobs additionally require the real .NET/Node
generated-output-lock interoperability case. Mocked Node process-identity regressions
run once in the ordinary Node suite, not again as native Windows evidence. Windows
self-identity bootstrap has a separate, one-time 30-second budget before contention
waiting starts. If the first PowerShell read times out after 20 seconds with no
output on either stream, a fresh process can read the same start time once within
the remaining budget. Owner probes run once per inspection, capped at five seconds
and the remaining lock wait. Node contention tests wait for the blocked writer to
report the output lock and holder PID. A process marker alone can belong to an
earlier build step. The 90-second test watchdog covers startup, building and owner
inspection; a premature child exit fails immediately with diagnostics. Unknown
owners retain their locks. Windows qualification requires native execution.

Windows platform/process and App-output validation runs natively on both `win-x64`
(`windows-2025`) and `win-arm64` (`windows-11-arm`), with RID-labelled jobs and
report artifacts. The six native vendor-runtime checks remain separate required
coverage. App release signing still uses an x64 runner for both Windows package
targets because its signing client is x64. Hosted-runner allocation failures are
infrastructure failures, not test passes or a reason to drop a required lane.
Official-runtime and unsigned packaging jobs wait for the platform matrix to finish,
reducing simultaneous native runner demand while retaining every required RID.

The Supervisor reset/drain fixture uses `TemporaryDirectoryScope.RunAsync` so a
cleanup failure cannot hide the original test/process diagnostics. Both failures
are retained when action and cleanup fail; cleanup remains mandatory. Windows
reset deletion grants inheritable user-only directory access while traversing
validated owned trees, avoiding loss of inherited child access without changing
foreign ownership or relaxing path/identity checks.

Platform, official-runtime, App packaging and Windows output-lock evidence are
summarized after their execution step was attempted, including a failed attempt,
but not after a skipped step when an earlier prerequisite or test failed.
This avoids a misleading missing-directory error without accepting missing reports:
successful native validation requires every lane owned by its scope. SDK/Host scopes
require platform/process and official-runtime checks; App scopes require platform,
bundled-output and installer checks. App releases require both App and Host validation.
Superseded PR runs are cancelled. Main releases queue in a shared concurrency
group so a later push preserves earlier version increases. Manual validation
uses independent run groups.

The historical Core/Stack migration ledgers are inert preserved archives. Current API snapshots
and independently retained supported-release references keep their own gates.
`core-public-packages.json`, the npm artifact checks, and
`CorePublicPackageContractTests` continue to protect public/package contracts.
The separate `Sunder.Sdk.PublicApi.Tests/ApiFidelity/Sunder.Package.Build.txt`
test-only snapshot records accessor visibility and functional MSBuild
`[Required]` and `[Output]` attributes, with mutation probes for both dimensions.

### Current Agent consumers

The Runtime/App `AgentPackageReleaseSmokeTests` link `tests/AgentCurrentBaseline.cs`
and `tests/AgentCurrentInputs.cs`. Workspace harnesses link the same test-only input
reader, without adding a public SDK surface. It reads two independent Agent-owned inputs: `compatibility/agent-current-inventory.json`
(16 exact package/project pairs, 14 App roles including Browser and Shell, 20 public / 15 private APIs and 73
providers) and `compatibility/agent-current-contracts.json` (reviewed canonical
descriptor/ABI records bound to the exact inventory bytes). Missing records fail
the selected artifact lane; tests never generate them from the output under test.

The default location is the sibling `sunder-agent-package` checkout. Standalone
Core consumers can select the reviewed checkout with `SUNDER_AGENT_CURRENT_BASELINE_ROOT`.
The existing `SUNDER_REQUIRE_AGENT_PACKAGE_RELEASE` and
`SUNDER_REQUIRE_AGENT_UI_SNAPSHOT` required-input gates remain. Universal archives
must have the exact six-RID roles and current dependencies; their descriptor bytes
and runtime provider tuples are checked against the reviewed current input.

The pre-publication `agent-family` scenario uses production **local development
imports**, official execution-runtime acquisition and native App IPC, without
publication/read credentials or invented installed/Registry policy. Its explicit
`projectOrder` runs the Runtime exporter before `Sunder.App.Integration.Tests`;
preview and execution share that order, and a failed producer stops the consumer.
The Runtime gate loads/unloads/reloads/replaces all sixteen families, checks their
providers/App membership and SQLite bytes, then writes schema-3 snapshot metadata
bound to both reviewed-input hashes, every archive's exact bytes, the selected
Agent import and the Core catalog.

Both family scenarios require `SUNDER_AGENT_PACKAGE_ARCHIVE_DIR` (the sixteen
universal archives), `SUNDER_AGENT_PLATFORM_CATALOG` and `SUNDER_AGENT_IMPORT_CANDIDATE`
(the exact Agent archive selected by the extensions). Keep an earlier selected
version outside the family directory. Host verifies the selected public inventory
and catalog against each consumer before activation. For `agent-family`, also set
a fresh `SUNDER_AGENT_UI_SNAPSHOT_DIR` and the standalone Maker inputs documented below.

The App artifact gate validates the exported bytes, then reacquires genuine admission
in a new Runtime from the identical inputs: aliases, generations and permits from an
expired Runtime cannot be relabeled. A real App OS peer materializes the exported
snapshot and activates its module under production policy. Its pre-Main test hook
does **not** qualify ordinary startup, package-view construction, Maker UI, or
installed acceptance. Stale snapshots must be recollected, not relabeled.

The retained installed lifecycle has the separate `agent-family-installed` scenario
and `SUNDER_REQUIRE_AGENT_INSTALLED_FAMILY=1` selection. Pre-publication development
results do not qualify it. Authenticated published-installed native acceptance remains
mandatory after publication; neither a build nor managed six-RID projections establish
native acceptance on the six supported platforms.

`AgentCurrentInputsTests` selects current-RID qualification explicitly with
`SUNDER_REQUIRE_AGENT_CURRENT_INPUTS=1`, `SUNDER_AGENT_CURRENT_BASELINE_ROOT` and
`SUNDER_AGENT_PACKAGE_ARCHIVE_DIR`. It checks all sixteen current-RID archives and
independent input/ABI/tamper boundaries; it also proves those archives cannot satisfy
the separate universal-release helper. The universal-release
activation/App snapshot cases retain their required inputs; current-RID evidence does
not qualify universal six-RID native behavior, cold inputs or releases.

## Cross-language contracts

The .NET and Node implementations consume the same checked-in corpora:

- RPC V1 values: `specs/rpc/v1/conformance/instances.json`
- Worker V2 envelopes: `specs/worker/v2/conformance/corpus.json`
- Worker V2 transport: `specs/worker/v2/conformance/transport-vectors.json`
- generated-output documents: `specs/generated-output/v1/conformance/documents.json`

Each oracle includes a seeded mutation probe. A parser that merely reads a
corpus but no longer enforces its expected property, frame boundary, encoding,
or document ownership must therefore fail the probe.

## Behavioral contracts

The behavior tests enforce these observable contracts directly. This table is
explanatory documentation, not a second CI-maintained inventory of test names.

| Object | Inputs and outputs | Errors and cancellation | Ordering and authority | Persistence, logging, and cleanup |
| --- | --- | --- | --- | --- |
| `ProcessRuntimeWorker` | Accepts Worker V2 handshake, lifecycle, invocation, stream, callback, package-data, content, and payload-handle messages; its lifecycle codec returns typed bounded envelopes and deterministically rejects malformed fields. | Bounds startup and shutdown, forwards cancellation in protocol order, rejects callback identity spoofing and protocol violations, and fences crashes/fault reports to the exact generation. | Compose precedes commit and activation; provider dispatch waits for activation acknowledgement; recovery-candidate package-data authority ends at exact revocation. | Consumes stale upload handles, releases invocation-bound content, drains shutdown, and captures bounded stderr diagnostics. |
| `RuntimeRpcBroker` | Admits unary/stream RPC calls through one acquisition policy for endpoint, generation, contract, permission, frame, and bounded lease outcomes. | Default-denies permission, preserves unary/stream setup-failure parity, schema-validates outputs, cancels exact calls on retirement/deadline, and isolates provider-generation faults. | Binds content to sibling endpoints, marks dispatched idempotent failures retry-safe without replaying them, and drains retired leases before replacement disposal. | Tears call leases down authority-first; scope retirement, deadline, and explicit close use their characterized discard/revoke order and release timers, content, and capacity exactly once. |
| `PackageSessionState` | Publishes and leases package-session generations and emits deep, read-only publication snapshots. | Aborted publication reopens admission; a foreign publication handle is rejected before mutation; post-swap callback failure leaves the committed candidate authoritative. | Drains the old generation before publishing replacement, and owner-fences each pending publication handle. | Later session mutation cannot alter a captured descriptor graph; prior leases retire deterministically. |
| `PackageViewHostService` | Loads, applies, navigates, disables, and disposes package UI generations while candidate registrations stay invisible until commit. | Quarantines attributed failures, permits one fresh automatic recovery, and does not start recovery when boundary cleanup is unproven. | Commits replacement before retiring detached UI, then revalidates navigation after waiting on its gate. | Unloads resources/load contexts; timed-out cleanup remains retained until completion; notifications are sanitized and deduplicated. |
| `MainWindowViewModel` | Stages package navigation, selection, dock, panel, presentation revisions, and lifecycle candidates. | Rejects or supersedes candidates without presenting stale state; caller cancellation during optional auxiliary refresh does not revoke an already committed shell result. | Only the latest deferred request may navigate; selected lifecycle views stabilize before visible commit. | Rolls selection, panel, and dock state back when commit is rejected and unstages superseded candidates. |
| `AppWebBridge` | Admits native bridge requests and emits JavaScript bootstrap/invocation responses; the exact emitted bootstrap executes in a Node `vm` browser model against native-generated response scripts. | Rejects wrong nonce/origin before allocating pending work, carries browser deadlines to authenticated deadline failures, and enforces exact UTF-8/depth resource limits. | Navigation rotates document trust; the pending registry owner-fences completion so duplicate, completed, and prior-document requests cannot remove replacements. | Bounds pending capacity and request-id history, then detaches under bridge authority and cancels or disposes outside it. |
| `RuntimeWorkerCoordinator` | Reconciles durable desired worker state, policy, launch payload, readiness, stop, reset, and restart operations. | A pre-launch persistence fault abandons only the candidate; an actual Runtime Host launch fault retains Running intent so repaired-payload reconciliation advances forward. | Pure desired-state and completion transitions advance deployment generation exactly once; durable intent precedes the Runtime lease and competing ownership is refused. | Readiness probing distinguishes typed startup failure, malformed diagnostics, timeout, and caller cancellation; failed launches clear process/connection/lease ownership without losing desired intent. |

### Ownership boundaries

Extracted helpers may supply evidence for their characterized parent, but they do
not become parallel mutable owners:

- `ProcessRuntimeWorker` owns process I/O, call/lifecycle state, and exact-generation
  cancellation. `ProcessRuntimeWorkerLifecycleEnvelopeCodec` is stateless input
  validation and cannot advance lifecycle state.
- `RuntimeRpcBroker` owns call orchestration against catalog, permission, and
  session authorities. `RuntimeRpcCallAcquisitionPolicy` and
  `RuntimeRpcCallFrameCalculator` are pure failure/deadline policy;
  `RuntimeRpcCallScopeRegistry` owns only scope slots, timers, revocation, and
  content teardown. None persists grants or package-session state.
- `PackageSessionState` is the synchronization authority for admission,
  publication handles, generation leases, and immutable publication snapshots.
  Retirement is selected under its lock and cancellation/drain runs outside it;
  durable package installation remains outside this process-local state owner.
- `PackageViewHostService` owns package generation publication and resources.
  `AppPackageQuarantineCoordinator` owns the lock-protected quarantine and pending
  candidate fence, while `AppPackageUiRecoveryCoordinator` coalesces one
  process-lifetime attempt per package content and waits for cleanup proof outside
  the publication gate. Unproven or timed-out cleanup is retained, never treated
  as successful cancellation.
- `MainWindowViewModel` delegates package-view request revisions, staging, and
  supersession to `ShellPackageViewPresentationCoordinator`. That coordinator
  owns visible shell commit only; package loading stays with
  `PackageViewHostService`, and auxiliary-window refresh remains post-commit work.
- `AppWebBridge` owns the nonce/origin/document gate. Its pending registry must be
  accessed under that same gate so authentication and reservation are atomic;
  detached request cancellation and disposal run after the gate is released. The
  bootstrap generator is a pure protocol output boundary.
- `RuntimeWorkerCoordinator` is the sole mutable Supervisor owner of process,
  endpoint lease, connection, operation, and in-memory lifecycle state.
  `HostLifecycleTransitions` computes immutable state replacements,
  `RuntimeWorkerLaunchProbe` performs stateless launch/readiness I/O, and
  `HostLifecycleStore` alone persists desired state and the operation ledger.

These coordinators remain separate because their linearization points differ:
generation publication, UI presentation, fault recovery, RPC scope teardown, and
durable Host intent cannot safely share a gate or a cancellation policy merely
because each sequences lifecycle work.

## Deterministic harnesses

The source-channel standalone Maker probe is a separate explicit artifact scope:
select `SUNDER_REQUIRE_MAKER_STANDALONE=1`, `SUNDER_MAKER_PACKAGE_ARCHIVE` (the exact
current-RID `.sunderpkg` to validate and extract), `SUNDER_MAKER_IMPORT_CANDIDATE` (its exact local
Agent API archive selection), and `SUNDER_MAKER_PLATFORM_CATALOG` (the selected Core
catalog). Run `AgentPackageReleaseSmokeTests.MakerStandalone_CurrentArchiveActivatesAndRejectsInvalidArgumentsWithoutAgent`.
Only Maker is loaded into the disposable Host. The Agent archive supplies metadata,
not an installed/running Agent. The probe retains import/permission guards, launches
the actual Worker and checks its private backend's argument rejection and clean exit.
The installed-family probe exercises `maker.tools` through the Agent caller when
the optional owner is present.
It does not qualify the native App, a released execution-runtime binding, screenshots,
or the complete sixteen-family release matrix.

`Sunder.Core.TestSupport` supplies manual time, bounded eventual assertions,
observable gates and files, loopback streaming HTTP, captured child-process
diagnostics with tree cleanup, temporary-directory cleanup diagnostics,
package archive builders, and output-lock contender barriers. Lock barriers
receive contender-local notification from the lock's post-attempt waiting
callback (or confirmed acquisition for a winning reclaimer). Filesystem events
from another owner's acquisition/release cannot impersonate that checkpoint.
The delayed no-lock fault probe injects an unrelated transition. It and the other
timing, cleanup, archive, and HTTP mutations detect silently weakened harnesses.

## Delay audit

Observe lock-entry, Worker lifecycle, file publication, navigation, retirement,
process readiness and output-swap checkpoints before relying on a diagnostic watchdog.

Retained delays fall into separate categories: infinite cancellation sentinels,
intentional fake-backend latency, retry-loop backoff inside the bounded
`Eventually` helper, and watchdog timers that report the last observed state.
Legacy finite polling without an available production checkpoint remains
visible for later conversion; proposed narrow hooks are view-model `WhenIdle`,
dispatcher entered/completed signals, store write checkpoints, and explicit
process ready/exit signals. A watchdog is never treated as proof that an
operation entered the state under test.
