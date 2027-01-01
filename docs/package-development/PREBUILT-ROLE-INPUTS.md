# Qualified generated-role inputs

The canonical single-project path supports prebuilt `PackSunderPackage` from exact
native Worker/App inputs. Fan-in performs no Build, Compile, Restore, source-generator
execution, package execution or Host launch. It uses the same canonical leaf inspector,
aggregator, deterministic archive writer and transactional publisher as ordinary Pack.

## Native producer

Use the reviewed source checkout, frozen public baseline when present, exact import lock and an
explicitly restored tool/dependency set. Local imports need no Registry. Freeze before
the native Build for public contracts: changing the baseline afterward invalidates its qualification.
Private-only source needs no baseline or Freeze; Core binds explicit baseline absence
and exact package-version private tuples. See [ordinary services](ORDINARY-SERVICES.md).

```sh
dotnet msbuild Package.csproj -t:FreezeSunderContracts -p:Configuration=Release
dotnet build Package.csproj --no-restore -c Release -r linux-x64
```

Ordinary Build automatically exports this bundle:

```text
bin/Release/net11.0/sunder-targets/linux-x64/
  sunder-dev/                   complete canonical Worker + optional App RID leaf
  role-inputs.v1.json            compact closed qualification evidence
  role-inputs.v1.json.sha256     lowercase evidence digest plus LF
```

`GetSunderPackageRoleInputs` depends on ordinary Build and returns its RID leaf item
with `RoleInputsPath` and `RoleInputsSha256` metadata. Native automation may use:

```sh
dotnet msbuild Package.csproj -t:GetSunderPackageRoleInputs \
  -p:Configuration=Release -p:RuntimeIdentifier=linux-x64 -getItem:_SunderBuiltRid
```

The native job retains the **whole bundle**, including every indexed file under
`sunder-dev`. Apply signing through the existing pre-index Worker signing hooks before
qualification is exported. Subsequent editing/reindexing of a leaf invalidates its
evidence. Run native tests against these retained bytes and bind the evidence digest
into the owning CI/release provenance. The digest sidecar is convenient producer
output; an unauthenticated sidecar alone is not release approval or native attestation.

### Generated Avalonia UI

For [portable Avalonia packages](../../specs/ui/v1/authoring.md#generate-the-ui-from-avalonia-views),
run ordinary Build on the **first** RID selected for Pack. It exports a
Worker and the complete generated UI in that RID's `sunder-dev/` leaf.
Its `browserApp` evidence covers the separate managed compilation. It
has no native App role. Each other native job uses the following target
after locked restore, substituting its own RID:

```sh
dotnet msbuild Package.csproj -t:BuildSunderPackageWorkerInput \
  -p:Configuration=Release -p:RuntimeIdentifier=win-x64
```

This target exports the Worker and its qualification bundle under
`sunder-targets/win-x64/`. It skips Wasm publication and leaves the
top-level development package untouched. Keep the whole RID bundle
from each job and select them in the usual prebuilt Pack. Every RID
must match the evaluated source and UI policy. Only the first may
contribute compiled UI files. Fan-in verifies and copies those bytes
without running a compiler. Use ordinary Build for local development.

When a non-producer job builds a solution with managed view tests, pass the
job's RID to Build after restore:

```sh
dotnet build Tests.slnx -c Release --no-restore -p:SunderPackageWorkerInputRid=linux-x64
```

For portable Worker projects this selects the same Worker input and compiles
the managed `Role="ui"` assembly for tests. The job needs no Wasm workload.
The RID must match the build RID. Read the Worker manifest under
`sunder-targets/<rid>/sunder-dev`; the top-level development package stays
untouched. Omit the property on the UI producer and when running or packing.

For tests that exercise generated API consumers, `GetSunderPackageRoleInputs`
returns the qualified leaf directory and its `WorkerContentIdentity` metadata.
An intermediate archive of that directory can supply the local candidate for
`ManageSunderPackageApiTask`. Compare its `SelectedPackageContentIdentity` output
with the returned identity before generating consumers. A Worker-only test
candidate must stay private to the test build; release composition still
requires the complete selection including the UI producer.

### Browser inputs

For a [Browser-enabled package](SINGLE-PROJECT-AUTHORING.md#browser-presentations-experimental),
select the producer first in the RID list used for Pack. Run its native Build
with `SunderPackageBrowser=true` and the WASM workload installed. Run each
other native Build with `-p:SunderPackageBrowser=false`. For example, with
`linux-x64;win-x64` in that order, retain the Linux bundle containing
`payload/app/browser-wasm/` and a native-only Windows bundle.

Use `SunderPackageBrowser=true` at fan-in. Select the same native RIDs in
the same order. The producer's qualification records the option, the evaluated
`SunderBrowserRpcMethod`, `SunderBrowserSetting`, `SunderBrowserStackProvider`
and `SunderBrowserViewLink` items, and the complete presentation by path,
size and hash. Fan-in checks the generated view link file against those
declarations. Changing any selection requires a fresh producer build.
There is no additional Browser
selection entry. Missing, extra or misplaced presentations fail validation.
Fan-in needs neither the WASM workload nor a second publication step.

If the producer uses `SunderPackageBrowserCompile=true`, retain that property
at fan-in too. Its existing `role-inputs.v1.json` includes `browserApp` with
the evaluated source and resource items, compiler constants, dependency
closure, App receipt and plan hashes. Fan-in evaluates the project a second
time to check those inputs without compiling either App. Changing just the
Browser source selection, resources or references invalidates the evidence.
Transfer the same qualified bundle as above. The intermediate Browser App
directory stays on the producer.

## Portable reviewed inputs

`SunderPackageRoleInputSourceRoot` identifies the reviewed source tree. Its default
is the nearest Git root, or the common project/source/resource ancestor outside Git. Set it explicitly for
detached fixtures or linked sources outside the package directory. The project,
owned baseline, import lock and authored Compile/resource paths must remain beneath
this root. Relocated checkouts retain the same relative layout and exact file bytes.

Evidence binds:

- Source/configuration file bytes and membership beneath that root; evaluated Compile,
  resource, reference, package/project dependency and global-using items.
- Exact owned baseline and import lock hashes, package/project/assembly identity,
  configuration, TFM, RID, compiler/framework-generator properties and SDK version.
- The exact restored framework/RID dependency graph, including transitive library
  versions, package content hashes and asset selection, with host-local restore paths removed.
- The managed Sunder task toolset, its shipped targets and props, generator inputs, external imports,
  explicit assembly references and source-reference project trees.
- Native role-plan identity, generated-source/resource/restore-input hashes, library
  selection, compile/runtime reference closures and complete Worker/App RPC receipts.
- Every canonical leaf file, including manifest and content index, by path, size and
  SHA-256. Both the independently validated index and qualification must match.

### Host-specific SDK inputs

Capture also records `SdkHostRuntimeIdentifier`. Cross-host composition still
requires the same SDK version, exact Sunder toolset, source generators, authored
inputs and restored RID selection. Two SDK distribution details have portable
comparisons while retaining their original native hashes in `externalInputs`:

- The SDK's two built-in .NET diagnostic analyzer assemblies have host-specific
  native images/signatures. Only their canonical SDK locations and matching assembly
  identities qualify, and metadata inspection must find no source generators.
  `sdk-diagnostic-bytes:` retains raw bytes; `sdk-diagnostic-identity:` binds the
  assembly identity. Diagnostics continue running during native compilation.
- SDK `.props`/`.targets` imports retain their raw `import:` records and add
  `sdk-import-xml:` records with XML's CRLF/CR-to-LF normalization. All other content
  stays bound. Authored and NuGet imports retain exact-byte comparison.

Raw records remain exact on the same SDK host and are rechecked throughout every
capture/export/validation/publication operation. On a different supported host,
only those paired raw SDK records vary; their membership and portable identities
still match. Source generators and the Sunder toolset never receive this exemption.
Existing captures without these records remain strict and require recapture for
cross-host portability; old evidence is never rewritten into a new qualification.

Restore-input qualification accepts NuGet `project.assets.json` formats **3 and 4**
only. [NuGet's V4 alias format](https://github.com/NuGet/Home/blob/dev/accepted/2025/Multiple-Equivalent-Framework-Support-TFM-As-Aliases.md)
is emitted by SDK-aware restore at `SDKAnalysisLevel` 10.0.300 and later (including
.NET SDK 10.0.402). V3 keys targets by effective TFM; V4 keys them by the evaluated
target alias and records the effective TFM in `project.frameworks[alias].framework`.
Qualification selects the exact alias and RID, never another alias sharing its TFM.
Equivalent V3/V4 selections normalize that representation difference while retaining
the alias, effective TFM, complete selected compile/runtime/native/build asset metadata,
package content hashes and runtime-identifier graph content. Unknown versions,
inconsistent aliases, missing RID/library evidence and restore errors are rejected.
Qualification and role dependency projection share this format/alias validation.
Generated role assets retain the input format and selected alias; original restore
files are never rewritten or downgraded. Inputs from different SDK/toolset versions
remain separately bound and are not made interchangeable by format compatibility.

Source membership includes `.cs`, project/props/targets, JSON/configuration,
XAML/Avalonia, resx/ruleset/editorconfig files. Explicit resources bind their bytes
regardless of extension. The complete `SunderPackageAssetsDirectory` tree (default
`Assets`) also binds every file and its membership, including binary images.
Generated/cache directories `bin`, `obj`, `artifacts`,
`TestResults`, `node_modules`, `.sunder`, `.git`, `.vs`, `.idea`, `.opencode` and output
lease bookkeeping are excluded. Keep artifact handoffs outside reviewed source inputs.
Source references outside the root have separately bound source-directory trees;
external source links should use a reviewed common source root.

No build-machine path is an artifact locator or release authority. Portable records
use source-relative paths, generated-relative paths and content-bound external names.
The native role-plan digest is opaque retained identity: import never dereferences
the native machine's plan, generated tree, restore cache or compiler output paths.

## Fan-in selection and command

Create one compact UTF-8 selection file at the retained artifacts root. Property order
is significant; no BOM, whitespace or terminal LF is emitted by the canonical writer.
Each RID and evidence path occurs exactly once. Paths are portable relative paths
beneath the selection file's directory and end in `role-inputs.v1.json`.

```json
{"schemaVersion":1,"inputs":[{"runtimeIdentifier":"linux-x64","path":"linux-x64/role-inputs.v1.json","sha256":"<reviewed 64-character lowercase SHA-256>"},{"runtimeIdentifier":"osx-arm64","path":"osx-arm64/role-inputs.v1.json","sha256":"<reviewed 64-character lowercase SHA-256>"}]}
```

```sh
dotnet msbuild Package.csproj -t:PackSunderPackage \
  -p:Configuration=Release \
  -p:SunderPackageUsePrebuiltLeaves=true \
  -p:BuildProjectReferences=false \
  '-p:SunderPackageComposeRuntimeIdentifiers="linux-x64;osx-arm64"' \
  -p:SunderPackagePrebuiltRoleInputsFile=/artifacts/native-inputs/selection.json
```

Select one RID with `RuntimeIdentifier`, a subset with
`SunderPackageComposeRuntimeIdentifiers`, or omit both to require every declared RID.
The list's double quotes must reach MSBuild; percent-escaped semicolons form one item.
There is no current-machine role fallback. Missing or extra selections fail. The
current project must already have its dependency/tool inputs available from an explicit
restore; the fan-in command never restores them. It reevaluates current authored inputs
for every requested RID without resolving/building project-reference outputs.

Prebuilt mode requires an installed `Sunder.Package.Build` package or an explicitly
supplied complete immutable task set. Source-workspace callers can supply
`SunderPackageBuildTaskAssembly` and `SunderPackageBuildTaskSourceIsImmutable=true` after
building and retaining that exact toolset separately. Prebuilt Pack never bootstraps
mutable tooling. Ordinary Build/Compile remain rejected when prebuilt mode is selected.

Prebuilt Pack publishes only the final archive at `SunderPackageOutputPath` (the normal
package archive path by default). Composition uses a private temporary canonical tree;
the existing development aggregate and all native inputs remain unchanged. Input
leases cover the selection, evidence, leaves, baseline and lock through publication.
Source membership, input/tool bytes and artifact bytes are checked again after waiting
and at the final archive-publication fence. Cancellation, tampering, mixed/stale inputs
or malformed metadata preserve the prior archive.

## Closed format and scope

Schemas: [evidence V1](../../specs/package/v1/prebuilt-role-inputs/evidence.schema.json)
and [selection V1](../../specs/package/v1/prebuilt-role-inputs/selection.schema.json).
Semantic checks additionally enforce exact role/RID sets, ordinal/case-safe paths,
complete canonical package validity, matching role-scoped import projections, frozen
public tuples and exact current package-version private tuples.

Evidence is bounded to 64 MiB, depth 16 and the shared 262,144-value/property JSON
budget; selections to 32 KiB and six entries. Trees have at most 16,384 files, 65,536
discovered entries and depth 32. Reviewed source bytes are bounded to 512 MiB and one
native canonical leaf to 2 GiB. Symbolic links/reparse points are rejected. Unknown,
duplicate/case-colliding, null/incomplete, reordered or noncanonical documents fail.

Portable fixture passes qualify the handoff/validation boundary, not six-RID native
execution, signer approval, Registry publication or the complete release program.
