# Build a portable package

`Sunder.Package.Build` 1.6.0 can generate [manifest V3](portable-package.md).
The next project SDK defaults to V3 and lowercase `assets/`. It selects the
Avalonia library when you declare a managed `SunderUiView` without a supplied
bundle. The 1.6.0 examples below show the explicit settings for that release.
Pin the build SDK in the project or `global.json`. For a working Avalonia
example, use [the .NET starter](../../../languages/csharp/dotnet/packages/Sunder.Package.Templates/README.md).
For TypeScript, JavaScript, Rust, C or C++, use [the Node starter](../../../languages/typescript/node/packages/create-sunder-package/README.md#start-a-portable-panel).
Use a CLI and Host with V3 support for
[local installation and development](portable-package.md#local-installation-and-development).
For [Registry distribution](portable-package.md#registry-distribution),
publish the complete archive to a Registry with manifest V3 support.

## UI only

Put a bundled JavaScript module at `bundle/entry.mjs` and its data, Wasm
and other resources under `bundle/`. Use a separate directory for package
icons. Start with this project:

```xml
<Project Sdk="Sunder.Package.Build/1.6.0">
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
`SunderPackageUiOnly`. For a headless Worker, omit all UI inputs. For an
existing bundle add the root, entry and view items above. For managed views
follow the Avalonia instructions below. Remove `SunderPackageBrowser`,
`SunderPackageBrowserCompile` and `SunderBrowser*` items in either case.

The SDK generates one Worker per selected RID and one portable UI for the
whole archive. `Build` selects the local RID by default; `PackSunderPackage`
uses the declared selection. To compare the outputs, use the same
`RuntimeIdentifier` on both commands.

## Generate the UI from Avalonia views

Use the Avalonia SDK reference and the usual C# view declarations and AXAML
resources in the Worker project. Install the matching .NET `wasm-tools`
workload. Omit `SunderUiRoot` and `SunderUiEntry`. Declare one `SunderUiView`
for **every** C# view ID, including any hidden Settings view. An empty item
grants no operations. For example:

```xml
<PropertyGroup>
  <SunderPackagePortable>true</SunderPackagePortable>
</PropertyGroup>
<ItemGroup>
  <SunderUiView Include="example.notes.help" />
  <SunderUiView Include="example.notes.list"
                RpcMethods="example.notes.query:notes:list"
                ExtensionMethods="example.notes.editor:editor:describe" />
  <SunderUiView Include="example.notes.settings" Settings="theme"
                DesktopSettings="connection.endpoint" />
</ItemGroup>
```

The role plan supplies display names, icons and placement. The generated
route is `/` followed by the view ID. Settings uses `<package-id>.settings`
and stays out of the hotbar. The compiler defines `SUNDER_BROWSER` for
the managed UI. Use `SunderBrowserApp` in MSBuild conditions to select
browser-compatible dependencies or resources. Keep package identity, views,
contracts and access declarations consistent across evaluations.

The SDK publishes a single Wasm application with `avalonia.mjs` as its
[entry module](mount.md). A view opens an RPC profile only if its own
access list includes RPC methods. The intermediate managed assembly is a
compiler input. The archive contains the UI inventory and objects plus
the selected Workers, with no native App target.

For managed unit tests, use `<SunderPackageReference Include="…"
Role="ui" />` with the [test reference targets](../../../docs/package-development/MSBUILD-REFERENCE.md).
This selects the managed assembly used for Wasm on the producer RID.
`Role="worker"` selects the Worker. A supplied JS or Wasm bundle has
no managed UI test assembly. Exercise browser interop in a browser.

## Access and navigation

For a supplied bundle, specify `DisplayName`, `Route`, `DefaultPlacement`
and `ShowInHotbar` on each `SunderUiView`. Optional `Icon` uses the same
convention as the package icon. Omit all five fields for generated views.
Use semicolon-separated lists for the following metadata:

| Name | Example | Rule |
| --- | --- | --- |
| `RpcMethods` | `example.notes.query:notes:list` | Exact contract, service and method on this package's Worker. |
| `DesktopRpcMethods` | `example.notes.query:notes:choose-storage` | Additional Worker methods for the local Desktop workspace only. |
| `ExtensionMethods` | `example.notes.editor:editor:describe` | Optional external providers of a public contract owned by this package. The package must have no local provider for that contract. |
| `Resources` | `rpc.content.read;rpc.content.write` | Requires an RPC method on this view. |
| `Settings` | `theme;font` | Only on a hidden `example.notes.settings` view. |
| `DesktopSettings` | `connection.endpoint` | Additional keys in that Settings view for the local Desktop workspace only. |
| `DesktopCallbackHandlers` | `auth;example.oauth` | Allow these Worker callback handlers in local Desktop Settings. See [sign-in](mount.md#desktop-sign-in). |
| `StackProviders` | `example.notes.stack` | Must resolve to a local Runtime stack contributor. |

Keep sensitive operations, such as changing the destination of requests
that carry a stored credential, separate from ordinary methods and settings.
Use [the local Desktop hint](mount.md) to show their controls. The Host
checks each service surface using the connection that opened it. A paired
client on the same computer still receives only the ordinary access lists.

The build derives `core.v1`, `views.v1`, `settings.v1`, `callbacks.v1` and `rpc.v1` as
needed. Declare additional required RPC capabilities with
`<SunderUiCapability Include="rpc.call-ownership.v1" />` or
`<SunderUiCapability Include="rpc.extended-deadline.v1" />`. Each method
must resolve in the owned descriptor. The build records the exact ABI,
version, discovery and applicable call actions for role `ui`. A Worker method
requires an available provider. Extension providers may be absent, so the
view must handle an empty discovery result. A method cannot appear in both
lists, even across views. Worker imports remain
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
Worker also records `PortableBinding`: `headless`, the SHA-256 of the
declaration including the inventory digest for a supplied bundle, or
the SHA-256 of the authored view access, extension selections, entry,
links and capabilities for generated Avalonia. All selected Workers
must agree on this binding and the reviewed source tree. For Avalonia
the first selected RID additionally binds the managed compilation,
derived views and exact published UI files. See [distributed qualification](../../../docs/package-development/PREBUILT-ROLE-INPUTS.md#generated-avalonia-ui)
for the commands. A UI-only package has no RID evidence to select.

The final pack step checks the archive against the aggregate identity,
the evaluated declarations, the exact UI file set, referenced icons and
Worker authoring or prebuilt evidence. Cancellation, changed inputs or
invalid metadata stop publication and preserve the previous archive.
`Clean` removes the marked development output. Keep the original bundle
and prebuilt evidence separate from generated output being cleaned.
