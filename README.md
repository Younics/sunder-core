<div align="center">
  <img src="languages/csharp/dotnet/host/Sunder.App/Assets/Images/logo.png" alt="Sunder logo" width="128" />
  <h1>Sunder Core</h1>
  <p><strong>Local-first desktop package platform with an open, canonical package format.</strong></p>
  <p>Build installable packages that contribute UI, services, settings, background work, and runtime capabilities from managed or process toolchains.</p>
  <p>
    <a href="docs/SUNDER.md"><strong>Overview</strong></a> &middot;
    <a href="docs/SUNDER-PACKAGE-DEVELOPMENT.md"><strong>Package Development</strong></a> &middot;
    <a href="docs/SUNDER-CLI.md"><strong>CLI</strong></a> &middot;
    <a href="scripts/README.md"><strong>Scripts</strong></a> &middot;
    <a href="https://github.com/Younics/sunder-agent-package"><strong>Agent Packages</strong></a>
  </p>
  <p>
    <a href="LICENSE"><img alt="License: GPL-3.0" src="https://img.shields.io/badge/license-GPL--3.0-blue.svg"></a>
    <img alt=".NET 11" src="https://img.shields.io/badge/.NET-11.0-512BD4.svg">
    <a href="https://www.nuget.org/packages/Sunder.Sdk"><img alt="Sunder.Sdk NuGet" src="https://img.shields.io/nuget/v/Sunder.Sdk?label=Sunder.Sdk"></a>
    <a href="https://www.nuget.org/packages/Sunder.Sdk.Stacks"><img alt="Sunder.Sdk.Stacks NuGet" src="https://img.shields.io/nuget/v/Sunder.Sdk.Stacks?label=Stacks"></a>
    <a href="https://www.nuget.org/packages/Sunder.Sdk.Worker"><img alt="Sunder.Sdk.Worker NuGet" src="https://img.shields.io/nuget/v/Sunder.Sdk.Worker?label=Worker"></a>
    <a href="https://www.nuget.org/packages/Sunder.Package.Build"><img alt="Sunder.Package.Build NuGet" src="https://img.shields.io/nuget/v/Sunder.Package.Build?label=Sunder.Package.Build"></a>
    <a href="https://www.nuget.org/packages/Sunder.Package.Templates"><img alt="Sunder.Package.Templates NuGet" src="https://img.shields.io/nuget/v/Sunder.Package.Templates?label=Templates"></a>
  </p>
</div>

---

> **Source channel:** The default branch and its documentation describe current source and may be ahead of published App, CLI, NuGet, or npm releases. Use the matching `app/v*`, `cli/v*`, `host/v*`, or `sdk/v*` tag and the README shipped inside a package when evaluating a released artifact.

Sunder Core is the public foundation of Sunder: the desktop app, current-user Host gateway (`Sunder.Host.Supervisor`), nested Runtime worker (`Sunder.Runtime.Host`), CLI, package SDK, package build pipeline, package template, archive validation, and public Registry contracts.

First-party AI Agent packages live in [`Younics/sunder-agent-package`](https://github.com/Younics/sunder-agent-package). The private Registry implementation is not part of this repository.

**Upgrading to Sunder 1.3?** Managed packages now require .NET 11. Check for
compatible package releases before updating the App. See [Package runtimes](docs/PACKAGE-RUNTIMES.md)
for installed packages, pinned versions and local projects.

## What You Get

| Area | What it does |
| --- | --- |
| Desktop shell | Avalonia app that hosts package views, settings views, marketplace/install UX, and Sunder visual theme resources. |
| Current-user Host | Public authenticated loopback gateway, private Runtime worker lifecycle, durable lifecycle intent, and per-user Host identity. |
| [Remote access](docs/COMPANION-RELAY.md) (preview) | Connect paired Desktop and Browser devices through [Sunder Tunnel](https://github.com/Younics/sunder-tunnel). Local Desktop works offline without a relay. |
| Runtime worker | Nested package worker that owns local package state, archive validation, install/update/uninstall, activation, runtime services, and package asset serving. |
| CLI | Commands for Registry discovery/publishing and local package operations through the Host gateway. |
| SDK | C#, JavaScript, TypeScript, Rust, C and C++ services, portable views, RPC and Host capabilities. |
| Build tooling | MSBuild and npm tooling that emit canonical manifests, `sunder-dev`, exact targets, and distributable `.sunderpkg` archives. |
| Templates | Managed .NET/Avalonia and Node/React presets that demonstrate supported authoring routes without defining separate package formats. |

## Quick Start

Create the current managed .NET Runtime preset with the public template:

```powershell
dotnet new install Sunder.Package.Templates
dotnet new sunder-package --name MyPackage --packageId my.company.package --packageName "My Package"
dotnet restore .\MyPackage\MyPackage.csproj
dotnet build .\MyPackage\MyPackage.csproj --no-restore
```

The build emits an unpacked development package:

```text
MyPackage/bin/Debug/net11.0/sunder-dev/
```

Load it into Sunder App during development:

```powershell
Sunder.App.exe --dev-package .\MyPackage\bin\Debug\net11.0\sunder-dev
```

Set the package version in `MyPackage/MyPackage.csproj` and create the archive.
The starter service is private and needs no Accept/Freeze step:

```powershell
dotnet msbuild .\MyPackage\MyPackage.csproj -t:PackSunderPackage -p:Configuration=Release
sunder dev package validate .\MyPackage\bin\Release\net11.0\MyPackage.1.0.0.sunderpkg
```

Runtime services use Worker V2. The managed and Node presets emit modules launched by their selected execution runtimes. A manifest V3 package can instead ship a standalone Worker executable for each supported target. Native execution requires explicit approval of the exact package content and runs with the Host account's access. An optional portable view uses `sunder.ui.v1` and declares its own service permissions.

## Architecture

```text
Sunder.App / Sunder.Cli
  |  authenticated current-user Host API
  v
Sunder.Host.Supervisor (Host gateway)
  |  private Unix socket or current-user-only named pipe
  v
Sunder.Runtime.Host (Runtime worker)
  |  local install state, validation, activation, package services
  v
installed packages / dev packages / .sunderpkg archives

Sunder.App / Sunder.Cli <-> Registry API
```

`Sunder.App`, the current-user Host gateway (`Sunder.Host.Supervisor`), and its nested Runtime worker (`Sunder.Runtime.Host`) are separate processes. The App stages and starts the versioned Host payload without elevation. The Host may outlive the UI for the login session, owns the stable authenticated loopback endpoint and durable worker lifecycle, and gives each Runtime worker a separate credential and private IPC endpoint. The Runtime worker owns installed package state and activation; the App owns shell UI and app-side package views. A direct-loopback standalone Runtime is a development fallback, not the normal App or CLI path.

## Project Boundaries

[`docs/SUNDER.md`](docs/SUNDER.md) is the canonical current project map and ownership reference. The concise process view above is intentionally the only architecture summary in this README.

## Public Package Author Surface

These are the public NuGet packages intended for package authors:

| Package | Purpose |
| --- | --- |
| [`Sunder.Sdk`](https://www.nuget.org/packages/Sunder.Sdk) | Host-neutral Runtime/App roles, package services, configuration, background work, operations, callbacks, and extension APIs. |
| [`Sunder.Sdk.Avalonia`](https://www.nuget.org/packages/Sunder.Sdk.Avalonia) | Avalonia views/settings and Sunder theme resources for App roles. |
| [`Sunder.Sdk.Stacks`](https://www.nuget.org/packages/Sunder.Sdk.Stacks) | Optional Stack import/export models and Stack contributor contracts. |
| [`Sunder.Sdk.Worker`](https://www.nuget.org/packages/Sunder.Sdk.Worker) | Standalone .NET worker protocol host for isolated Runtime targets. |
| [`Sunder.Package.Build`](https://www.nuget.org/packages/Sunder.Package.Build) | Build-time targets and tasks for Sunder manifests, dev output, and archives. |
| [`Sunder.Package.Templates`](https://www.nuget.org/packages/Sunder.Package.Templates) | `dotnet new sunder-package` project template. |

`Sunder.Runtime.Contracts`, `Sunder.Package.Format`, and `Sunder.Registry.Contracts` are source projects used by Sunder, but they are not the public package-author SDK surface.

For Node worker Runtime and web App authoring, use [`@younics/sunder-sdk`](https://www.npmjs.com/package/@younics/sunder-sdk), [`@younics/sunder-package-tool`](https://www.npmjs.com/package/@younics/sunder-package-tool), and [`@younics/create-sunder-package`](https://www.npmjs.com/package/@younics/create-sunder-package). The TypeScript SDK is a deliberate RPC/worker/browser subset, not a port of every managed `Sunder.Sdk` capability.

The [Rust crate `sunder-sdk`](languages/rust/README.md) and [C17 and C++20 CMake package](languages/cpp/README.md) share a Worker V2 transport. The standalone [`sunder-native` tool](docs/native-packages.md) creates, tests and packages a native Worker and an optional Wasm view. Authors can choose each role's language independently, with no Node or .NET installation. These tools are in source ahead of their first release. See [native SDK checks](scripts/test/native/README.md) for local builds and staged consumer tests.

## Build From Source

```powershell
dotnet restore Sunder.Core.slnx
dotnet build Sunder.Core.slnx --no-restore
```

Use the .NET 11 SDK pinned in `global.json`. C# packages target `net11.0`.

## Tests

```powershell
dotnet test languages/csharp/dotnet/tests/Sunder.App.Tests/Sunder.App.Tests.csproj --no-restore
dotnet test languages/csharp/dotnet/tests/Sunder.Host.Supervisor.Tests/Sunder.Host.Supervisor.Tests.csproj --no-restore
dotnet test languages/csharp/dotnet/tests/Sunder.Runtime.Host.Tests/Sunder.Runtime.Host.Tests.csproj --no-restore
dotnet test languages/csharp/dotnet/tests/Sunder.Package.Format.Tests/Sunder.Package.Format.Tests.csproj --no-restore
dotnet test languages/csharp/dotnet/tests/Sunder.Package.Build.Tests/Sunder.Package.Build.Tests.csproj --no-restore
```

## Documentation

| Document | Start here for |
| --- | --- |
| [`docs/SUNDER.md`](docs/SUNDER.md) | Canonical current architecture and project overview |
| [`docs/SUNDER-PACKAGE-DEVELOPMENT.md`](docs/SUNDER-PACKAGE-DEVELOPMENT.md) | Creating, debugging, packaging, validating, and publishing packages |
| [`docs/SUNDER-PACKAGE-STANDARD.md`](docs/SUNDER-PACKAGE-STANDARD.md) | Package metadata, manifest, dev output, and archive shape |
| [`docs/SUNDER-SDK-COMPATIBILITY.md`](docs/SUNDER-SDK-COMPATIBILITY.md) | Host/SDK/package compatibility policy |
| [`docs/SUNDER-CLI.md`](docs/SUNDER-CLI.md) | CLI command reference |
| [`docs/SUNDER-APP.md`](docs/SUNDER-APP.md) | Desktop app behavior, dev arguments, package icons, and theme guidance |
| [`docs/SUNDER-HOST-SERVICE.md`](docs/SUNDER-HOST-SERVICE.md) | Canonical current-user Host gateway behavior, payload activation, state, distribution, and removal |
| [`docs/design/SUNDER-HOST-ARCHITECTURE.md`](docs/design/SUNDER-HOST-ARCHITECTURE.md) | Future Host design; not current behavior |

## Releases

Immutable publication is tag-driven; production acceptance and public promotion are separate gates:

| Tag prefix | Release |
| --- | --- |
| `app/v*` | Sunder desktop app |
| `host/v*` | Standalone current-user Host archive (Supervisor gateway with nested Runtime worker) |
| `cli/v*` | Sunder CLI |
| `sdk/v*` | Six coordinated NuGet packages, including `Sunder.Sdk.Worker`, and three coordinated npm packages for SDKs, build tooling, and templates |

See [`docs/SUNDER-CORE-RELEASES.md`](docs/SUNDER-CORE-RELEASES.md) for publication evidence, the currently blocked external production-acceptance gate, protected promotion, workflow checks, and signing status.

## Contributing

Issues and pull requests are welcome. Please read [`CONTRIBUTING.md`](CONTRIBUTING.md) before opening a larger change, and discuss substantial API or architecture changes first.

For vulnerability reports, use the private process in [`SECURITY.md`](SECURITY.md).

## License

Sunder Core and its published .NET and Node developer packages are distributed under the [GNU General Public License v3.0](LICENSE). Every developer package includes the same GPL-3.0 license text; Node packages also include a `NOTICE` file.
