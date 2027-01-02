# Getting Started

Create a Sunder extension with a C# service and an optional Desktop and Browser view, run it
locally, and package it for installation. For TypeScript or JavaScript, start with
the [Node/React initializer](../../languages/typescript/node/packages/create-sunder-package/README.md).
For a standalone Rust, C or C++ Worker, see [sunder-native](../native-packages.md).

## Prerequisites

- .NET 11 SDK for building.
- Sunder App and the `sunder` CLI for package development and installation.
- Access to NuGet.org to install the templates and SDK packages.

Use a CLI and Host that support manifest V3 and scoped API selections. The
CLI checks the archive locally, and the Host checks each role at installation.

Sunder-managed execution runtimes are separate from your development SDK. Install
required package runtimes through the App or CLI when prompted.

## Create A Package

Install the template, then create a project with a starter Avalonia view:

```sh
dotnet new install Sunder.Package.Templates
dotnet new sunder-package --name MyPackage --packageId my.company.package --packageName "My Package" --withAvalonia --output MyPackage
cd MyPackage
dotnet workload install wasm-tools
dotnet build
dotnet run --file tests/check.cs
cd ..
```

Omit `--withAvalonia` and the workload installation for a headless service package. The template creates **one library project** with
package metadata, an ordinary private service and a contract lock. Sunder generates
interfaces, clients, DI, Worker entry points and an optional portable view.
Its versioned Build SDK restores declared exact contract inputs during ordinary
restore. It selects the Worker, optional UI and Stack dependencies and target platforms. Keep the NuGet and contract
locks in source control. [Preview an API selection](IMPLEMENTATION-FIRST-RPC.md#select-only-the-contracts-a-role-uses)
to inspect the grants and copy the generated service aliases.

| Option | Result |
| --- | --- |
| `--withAvalonia` | Adds Avalonia support and a starter view/view model |
| `--noDefaultView` | Omits the sample view. Adding a managed `SunderUiView` selects Avalonia. |
| `--withStacks` | Adds Stack contributor source; select its platform API before Build |
| `--withPackageDependency` | Adds an ordinary installed-package dependency |
| `--dependencyPackageId <id>` | Required dependency identity with `--withPackageDependency` |
| `--dependencyVersionRange <range>` | Required reviewed range for that package, not the SDK version |

There is no default dependency range. For example, when the selected dependency
actually supports that range:

```sh
dotnet new sunder-package --name MyExtension --packageId my.company.extension --packageName "My Extension" --output MyExtension --withPackageDependency --dependencyPackageId example.dependency --dependencyVersionRange ">=2.0.0 <3.0.0"
```

Dependencies from selected APIs are derived from reviewed locks; do not duplicate
them with ordinary dependency metadata.

See the [template README](../../languages/csharp/dotnet/packages/Sunder.Package.Templates/README.md)
for all options and the Stack selection command.

## Add Services And UI

Edit `src/services/GreetingsService.cs` in the new project. Implement ordinary public async
methods on the partial `[SunderService]` class. The starter view model shows
how to inject the generated `IGreetingsService` and send a `GreetRequest`.
The `SunderUiView` entry in the project grants only the greeting method.
Optional views use `[SunderPackageView]`. Author business values once; Sunder
handles their wire projection.

Normal packages do not write App modules, maintain explicit role leaves or bootstrap
Workers. Those are advanced integration details, not extra scaffold steps.

Private services need no Accept/Freeze step. Public export and external API selection
are explicit reviewed operations. See [ordinary services](ORDINARY-SERVICES.md) and
the compiled [Quickstart](../../languages/csharp/dotnet/samples/Sunder.Package.Quickstart/README.md).

## Run And Watch

Build emits `MyPackage/bin/Debug/net11.0/sunder-dev`. Select the execution runtime
and load that generated package:

```sh
sunder runtime ensure sunder.runtime.dotnet ">=11.0.0 <12.0.0" sunder.dotnet-worker-module.v1
sunder dev package run MyPackage/bin/Debug/net11.0/sunder-dev --watch
```

Alternatively, use `Sunder.App --dev-package <folder> --watch` (`Sunder.App.exe` on
Windows). In another terminal **inside the package project directory**, run:

```sh
dotnet watch build
```

The source watcher rebuilds C#, AXAML, resources and contract inputs. The output
watcher validates and stages complete package generations. Failed builds/reloads
preserve the previous active generation. The pinned SDK requires `dotnet watch build`
from the project directory; forwarding `--project` to its build command is unsupported.

Keep these observations separate:

| Observation | Meaning |
| --- | --- |
| Watch requested | This owner asked the Host to monitor built output |
| Producer running | A separate source producer such as `dotnet watch build` is running |
| Build succeeded | A build produced output for the Host to validate and stage |
| Output applied | The matching validated source is Runtime-ready and its applicable App activation is published |

Host `--watch` does not start the source producer. A watch request or successful build
is not proof that output was applied. App development tools observe `HostState`,
`RuntimeReadiness` and `AppReadiness` as SDK-owned enums, each with `Unknown`;
`RuntimeRevision` and `AppliedRevision` remain separate source observations. App
activation does not imply that every lazy view has opened.

Current C# local builds emit a manifest-bound import handoff beside `sunder-dev`.
Published imports and other producers may require explicit preparation; see
[development imports](DEVELOPMENT-IMPORTS.md). Load dependent development packages
together using repeated `--dev-package` options. Closing the owning invocation
releases its development lease.

## Pack And Validate

Set the strict SemVer `Version` in the authored project, then pack all declared RIDs:

```sh
dotnet msbuild MyPackage/MyPackage.csproj -t:PackSunderPackage -p:Configuration=Release
sunder dev package validate <archive.sunderpkg>
sunder package install --file <archive.sunderpkg>
```

Use the archive path reported by Pack. Generated manifests, role outputs and archives
are not source files to edit. Public API changes require their reviewed lifecycle
before publication; private-only starter packages do not.

## Next Steps

- [Package anatomy](PACKAGE-ANATOMY.md)
- [Single-project composition and role ownership](SINGLE-PROJECT-AUTHORING.md)
- [Contract selection and restore](CONTRACT-RESTORE-CACHE.md)
- [Activation and disposal](ACTIVATION-AND-DI.md)
- [Avalonia views](AVALONIA.md)
- [Build, publish and version](BUILD-PUBLISH-VERSIONING.md)
- [Troubleshooting](TROUBLESHOOTING.md)
