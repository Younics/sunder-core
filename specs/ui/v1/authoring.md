# Build a portable package

The source version of `Sunder.Package.Build` can generate [manifest V3](portable-package.md).
Use a private test feed containing a fresh build of the SDK and pin that
build in the project or `global.json`. Published SDK 1.5.0 predates these
options. This step produces files for inspection. Current Hosts and
Registries cannot install or run the result.

## UI only

Put a bundled JavaScript module at `bundle/entry.mjs` and its data, Wasm
and other resources under `bundle/`. Use a separate directory for package
icons. Start with this project, replacing `VERSION` with the exact local
SDK version:

```xml
<Project Sdk="Sunder.Package.Build/VERSION">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Version>1.0.0</Version>
    <SunderPackagePortable>true</SunderPackagePortable>
    <SunderPackageUiOnly>true</SunderPackageUiOnly>
    <SunderPackageId>example.notes</SunderPackageId>
    <SunderPackageName>Notes</SunderPackageName>
    <SunderUiRoot>bundle</SunderUiRoot>
    <SunderUiEntry>entry.mjs</SunderUiEntry>
  </PropertyGroup>
  <ItemGroup>
    <SunderUiView Include="example.notes.list" DisplayName="Notes"
                  Route="/notes" DefaultPlacement="middle" ShowInHotbar="true" />
  </ItemGroup>
</Project>
```

The .NET SDK runs the build tasks. A UI-only restore needs no Worker
package or native runtime identifiers. `SunderPackageSummary` and
`SunderPackageIcon` are optional. The SDK includes only referenced icons
from `Assets` (override with `SunderPackageAssetsDirectory`), using paths
such as `assets/notes.png` in the declarations.

```sh
dotnet restore Notes.csproj
dotnet build Notes.csproj -c Release --no-restore
dotnet msbuild Notes.csproj -t:PackSunderPackage -p:Configuration=Release
```

Review the generated NuGet lock and use `dotnet restore --locked-mode` on
subsequent builds. `Build` produces `bin/Release/net11.0/sunder-dev`.
`PackSunderPackage` can run directly after restore. It also produces
`Notes.1.0.0.sunderpkg` beside that directory. Keep inputs outside the
output and intermediate directories and use a separate output directory
for an overridden `SunderPackageOutputPath`.

The UI directory is the **complete published file set**. Build it first
with the chosen toolchain. Everything under it goes into the
[inventory](README.md), including accidental source or private files.
Check the file list before distributing any archive. The packer does not
run a bundler or rewrite imports. Keep the entry self-contained and use
exact names when looking up resources. The shell supplies the document.

## With a .NET Worker

Use the [single-project Worker conventions](../../../docs/package-development/SINGLE-PROJECT-AUTHORING.md).
Set `SunderPackagePortable` to `true`, keep the assembly package identity,
service declarations, reviewed locks and Worker source, and omit
`SunderPackageUiOnly`. For a headless Worker, omit all UI inputs. Otherwise
add the root, entry and view items above. Keep native App declarations,
`SunderPackageBrowser` and `SunderBrowser*` items out of this project.

The SDK generates one Worker per selected RID and one portable UI for the
whole archive. `Build` selects the local RID by default; `PackSunderPackage`
uses the declared selection. To compare the outputs, use the same
`RuntimeIdentifier` on both commands.

## Access and navigation

Specify `DisplayName`, `Route`, `DefaultPlacement` and `ShowInHotbar` on each
`SunderUiView`. Optional `Icon` uses the same convention as the package icon.
Use semicolon-separated lists for the following metadata:

| Name | Example | Rule |
| --- | --- | --- |
| `RpcMethods` | `example.notes.query:notes:list` | Exact contract, service and method on this package's Worker. |
| `Resources` | `rpc.content.read;rpc.content.write` | Requires an RPC method on this view. |
| `Settings` | `theme;font` | Only on a hidden `example.notes.settings` view. |
| `StackProviders` | `example.notes.stack` | Must resolve to a local Runtime stack contributor. |

The build derives `core.v1`, `views.v1`, `settings.v1` and `rpc.v1` as
needed. Declare additional required RPC capabilities with
`<SunderUiCapability Include="rpc.call-ownership.v1" />` or
`<SunderUiCapability Include="rpc.extended-deadline.v1" />`. Each method
must resolve in the owned descriptor. The build records the exact ABI,
version, discovery and applicable call actions. Worker imports remain
scoped to the Worker. This authoring path rejects UI calls to imported
contracts until it can bind an explicit reviewed UI selection.

Use `SunderUiLink` for each permitted direction:

```xml
<SunderUiLink Include="example.notes.list" FromPackage="example.notes"
              ToPackage="example.notes" ToView="example.notes.detail"
              Parameters="noteId" />
```

Declare both local views with `ShowInHotbar="true"`. Cross-package links require matching approval
from both packages. See [manifest validation](portable-package.md) for
complete endpoint, list and capability rules.

## Qualification and publication

[Prebuilt Worker selection](../../../docs/package-development/PREBUILT-ROLE-INPUTS.md)
retains the existing RID, toolset, source and payload evidence. Each
Worker also records `PortableBinding`: `headless` or the SHA-256 of the
serialized UI declaration including the inventory digest. All selected
Workers must agree with the files, entry, views, links and grants at
aggregation. A UI-only package has no RID evidence to select.

The final pack step checks the archive against the aggregate identity,
the evaluated declarations, the exact UI file set, referenced icons and
Worker authoring or prebuilt evidence. Cancellation, changed inputs or
invalid metadata stop publication and preserve the previous archive.
`Clean` removes the marked development output. Keep the original bundle
and prebuilt evidence separate from generated output being cleaned.
