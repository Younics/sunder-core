<p><img src="https://raw.githubusercontent.com/Younics/sunder-core/main/languages/csharp/dotnet/packages/Sunder.Sdk/icon.png" alt="Sunder" width="96" height="96" /></p>

# Sunder.Package.Build

**Build, develop, and distribute Sunder packages with standard .NET commands.**

This MSBuild package turns a C# project into a [Sunder](https://sunderapp.io)
extension. It generates service APIs, worker and optional App composition, package
metadata, local development output, and distributable `.sunderpkg` archives.

Use it when you want to add services or views to Sunder while keeping your
source in one normal .NET project.

## What it handles

- Generates typed clients and registration from `[SunderService]` classes.
- Builds isolated Worker and portable UI outputs from the authored project.
- Produces a `sunder-dev` folder for local execution and reload.
- Packages declared Windows, macOS, and Linux targets into one archive.
- Copies package assets, calculates content hashes, and validates the final archive.

## Install

Requires the **.NET 11 SDK**. Running the result also requires Sunder and its CLI.

Use its versioned MSBuild SDK entry point. It includes `Microsoft.NET.Sdk` and
loads the package tooling on the first restore, before NuGet build imports exist:

```xml
<Project Sdk="Sunder.Package.Build/X.Y.Z">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Use the exact SDK version supplied by your template in place of `X.Y.Z`.
The new project SDK selects manifest V3, `assets/`, nullable annotations and implicit
usings. It restores the exact Worker dependency for all six supported platforms.
Declaring a managed `SunderUiView` adds Avalonia. For Stack support set
`<SunderStacks>true</SunderStacks>` and select the platform API separately.
An explicit reference or compatible central `PackageVersion` takes precedence.
Commit `packages.lock.json` and the contract lock.

To share one UI between Desktop and Browser, start with `--withAvalonia`
and install the .NET `wasm-tools` workload. Build generates a manifest V3
package with an Avalonia WebAssembly view and Host Workers. The
[portable package guide](../../../../../specs/ui/v1/authoring.md) also covers
prebuilt JavaScript and WebAssembly modules and UI-only packages.
Use a Host and CLI that support manifest V3.

For the complete project setup, use [Sunder.Package.Templates](../Sunder.Package.Templates/README.md).

### Offline package inspection

Tools that inspect local builds can opt into the validator shipped with this
SDK. Add the reference only in the inspecting tool:

```xml
<ItemGroup>
  <Reference Include="Sunder.Package.Format" HintPath="$(SunderPackageFormatAssembly)" Private="true" />
</ItemGroup>
```

Use `Sunder.Package.Format.SunderPackageArchiveInspector.InspectDevelopmentAsync`
for a development folder or `InspectArchiveAsync` for an archive. Neither runs
the project or its payload. Check `Success` before using `Manifest` or
`SourceContentIdentity`. For an archive, `ArchiveSha256` identifies the exact
compressed bytes inspected. Check that digest again if you reopen the file.
Keep the SDK version pinned and revalidate the tool when upgrading it.

## Tutorial: from source to an installable extension

### 1. Create a package

```sh
dotnet new install Sunder.Package.Templates
dotnet new sunder-package --name HelloSunder --packageId example.hello --packageName "Hello Sunder" --output HelloSunder
cd HelloSunder
```

The project contains a service in `src/services/`
and declares package identity in `src/PackageMetadata.cs`. Add `--withAvalonia`
when creating the project to include a view for Desktop and Browser.

### 2. Build development output

```sh
dotnet build
```

The folder `bin/Debug/net11.0/sunder-dev` is the loadable development package.
It contains generated metadata and payload files for your current platform.
Edit your C# source and assets; generated manifests are build outputs.
Ordinary restore (including Build's restore prepass) fills missing contract-cache
inputs for the existing lock. No preparation script or API acceptance is required.

### 3. Run and rebuild on changes

Prepare the execution runtime, then load the development package:

```sh
sunder runtime ensure sunder.runtime.dotnet ">=11.0.0 <12.0.0" sunder.dotnet-worker-module.v1
dotnet run --no-build -- --watch
```

In a second terminal, inside `HelloSunder`, run:

```sh
dotnet watch build
```

The build watcher produces new output; Sunder's watcher loads successful package
updates. These are two processes, so keep both running while developing.

### 4. Create the archive

Set your package's `<Version>` in `HelloSunder.csproj`, then run:

```sh
dotnet msbuild -t:PackSunderPackage -p:Configuration=Release
```

Pack builds the declared targets and reports the `.sunderpkg` path. By default,
the template declares `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`,
and `osx-arm64`. If you add native dependencies, supply the corresponding assets
for every platform you declare.

### 5. Validate and install

Use the archive path printed by Pack:

```sh
sunder dev package validate <archive.sunderpkg>
sunder package install --file <archive.sunderpkg>
```

Validation checks package structure and content integrity. Installation makes the
package available to Sunder through its normal package-management flow.

## Add assets and package metadata

Put an image at `assets/icon.png`, then reference its package-relative path in
`PackageMetadata.cs`:

```csharp
using Sunder.Sdk.Packaging;

[assembly: SunderPackage(
    Id = "example.hello",
    Name = "Hello Sunder",
    Summary = "A greeting tool for your Sunder workspace.",
    Icon = "assets/icon.png")]
```

The build copies `assets/` into the package's shared asset layer. Keep the package
ID stable after publication. Your extension's version is independent of the
version of this build-tool NuGet.

## Common configuration

| Property | Purpose |
| --- | --- |
| `Version` | Your extension's version. |
| `SunderPackageRuntimeIdentifiers` | Semicolon-separated target platforms. |
| `SunderPackageAssetsDirectory` | Source asset directory; defaults to `Assets`. |
| `SunderPackageFileName` | Overrides the generated archive filename. |
| `SunderPackageOutputPath` | Overrides the explicit Pack target's output path. |
| `SunderRestoreContracts` | Defaults to `true`; `false` disables restore-time contract acquisition. |
| `SunderPackageCandidatePath` | Exact local dependency archive(s); semicolon-separated paths in project XML. |
| `SunderPlatformCatalogPath` | Exact local catalog for selected platform contracts. |

Use the [MSBuild reference](../../../../../docs/package-development/MSBUILD-REFERENCE.md)
for advanced properties, API selection, generated-role test references, native
signing, and retained-artifact packaging.

## Dependencies and public APIs

NuGet references supply build-time libraries. A dependency on another installed
Sunder package is a separate concept. Select a package API through the build targets
and keep `sunder-contracts.lock.json` in source control; the tooling generates
the corresponding clients and package requirements.

Published selections restore from their locked Registry origin. For local
unpublished selections, declare the exact archive and catalog paths in the project
or repository build configuration. Hashes cannot locate absent source bytes, and
a freshly rebuilt same-version archive is not a substitute for the locked input.
Warm restores verify existing evidence without needing those sources. Compilation,
`--no-restore`, design-time builds and Pack never fetch contract inputs, update
selections, accept APIs or repair corruption. Explicit `RestoreSunderContracts`
remains available for deliberate cache recovery. See the
[restore reference](../../../../../docs/package-development/CONTRACT-RESTORE-CACHE.md).

Private starter services build directly. Public service contracts use the explicit
accept/check/freeze workflow described in the
[service authoring guide](../../../../../docs/package-development/ORDINARY-SERVICES.md).

## Troubleshooting

| Symptom | Next step |
| --- | --- |
| No development package appears | Check the project SDK and build the package project for the current platform. |
| Generated-output lock is blocked | Stop or observe the owning build. Recovery requires its matching private process marker and exact process-start identity; PID or lock age alone is insufficient. C# and Node tooling share markers under the OS account's `.sunder/generated-output/processes`, independent of Maker's isolated settings home. Unverifiable historical markers remain protected; follow the reported recovery guidance without deleting generated output. |
| Editing source does not reload | Run both `dotnet watch build` and the Sunder output watcher. |
| Contract cache input is missing | Run ordinary restore with the declared exact local inputs or locked Registry origin; check the reported effective cache root. |
| A platform's native library is missing | Supply that RID's asset or narrow your declared supported platforms. |

## More resources

- [Create a .NET package](../Sunder.Package.Templates/README.md)
- [C# SDK tutorial](../Sunder.Sdk/README.md)
- [Build, validate, publish, and version](../../../../../docs/package-development/BUILD-PUBLISH-VERSIONING.md)
- [Troubleshooting guide](../../../../../docs/package-development/TROUBLESHOOTING.md)
- [Report an issue](https://github.com/Younics/sunder-core/issues)

Licensed under [GPL-3.0](LICENSE).
