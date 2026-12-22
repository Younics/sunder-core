# Sunder

Sunder Core is the public core of the Sunder local-first package platform. It contains the Avalonia desktop shell, current-user Host gateway (`Sunder.Host.Supervisor`), nested Runtime worker (`Sunder.Runtime.Host`), CLI, package SDK/build pipeline, package template, package archive validation, and public Registry DTO contracts.

The canonical package model is authoring-tool neutral and Runtime packages are Worker-only. V1 uses module entry points launched by exact bound execution runtimes. The TypeScript preset emits a thin CommonJS Worker V2 module bound to the trusted Node 24 runtime; Avalonia and framework-agnostic web App modules remain role-isolated, in-process extensions of `Sunder.App`, with React/Vite as one web template. Future worker toolchains can participate when they emit the canonical format and target a Host-supported kind, protocol, and module ABI.

This document is the canonical current-state project map and architecture overview. In current documentation, **Host** or **Supervisor** means the public current-user gateway, **Runtime worker** means the nested `Sunder.Runtime.Host` process, and **standalone Runtime** means the direct-loopback development fallback. Package authoring, CLI commands, app development arguments, and Registry behavior are documented in the sibling Sunder docs.

## Project Map

Primary Sunder Core projects:

| Area | Project | Responsibility |
| --- | --- | --- |
| Desktop app | `languages/csharp/dotnet/host/Sunder.App` | Avalonia shell, package UI activation, package marketplace/install UX |
| Current-user Host (Supervisor) | `languages/csharp/dotnet/host/Sunder.Host.Supervisor` | Stable authenticated loopback API, durable Runtime worker lifecycle, private worker gateway |
| Host client/contracts | `languages/csharp/dotnet/host/Sunder.Host.Client`, `languages/csharp/dotnet/host/Sunder.Host.Contracts` | Host discovery, credentials, protocol, and lifecycle DTOs |
| Runtime worker | `languages/csharp/dotnet/host/Sunder.Runtime.Host` | Nested local package state, package install/update/uninstall, runtime activation, and private worker API; direct loopback only as a standalone development fallback |
| Process Guardian | `languages/csharp/dotnet/host/Sunder.Host.Guardian` | Starts one authorized Worker, relays its streams and monitors its lifetime within the Runtime's containment boundary |
| CLI | `languages/csharp/dotnet/host/Sunder.Cli` | Registry browse/install/publish commands and current-user Host-gatewayed Runtime worker commands |
| SDK | `languages/csharp/dotnet/packages/Sunder.Sdk` | Public package contracts, package module API, package context, theme keys |
| Stack SDK | `languages/csharp/dotnet/packages/Sunder.Sdk.Stacks` | Optional public Stack import/export and contributor contracts |
| Worker SDK | `languages/csharp/dotnet/packages/Sunder.Sdk.Worker` | Standalone .NET worker protocol and isolated Runtime authoring support |
| Avalonia SDK | `languages/csharp/dotnet/packages/Sunder.Sdk.Avalonia` | Optional App role, Avalonia contribution contracts, and themes |
| Build tooling | `languages/csharp/dotnet/packages/Sunder.Package.Build` | MSBuild targets/tasks for manifests, dev output, and `.sunderpkg` archives |
| Templates | `languages/csharp/dotnet/packages/Sunder.Package.Templates` | `dotnet new sunder-package` template |
| Package format | `languages/csharp/dotnet/libraries/Sunder.Package.Format` | Shared `.sunderpkg` archive inspection and validation |
| Registry contracts | `languages/csharp/dotnet/libraries/Sunder.Registry.Contracts` | Public DTOs and API contracts used by CLI/app/web/server |

First-party Agent packages live in the separate public `Younics/sunder-agent-package` repository. Registry implementation projects live in the separate private `Younics/sunder-registry` repository.

## Runtime Shape

Sunder has one installable runtime extension unit: `Package`.

Important related concepts:

| Concept | Current meaning |
| --- | --- |
| Package | Runtime unit installed, loaded, enabled, disabled, updated, and uninstalled by the Runtime worker (`Sunder.Runtime.Host`) |
| Dev package | Unpacked `sunder-dev` build output used for local package development |
| `.sunderpkg` | Distributable package archive produced from the dev output |
| Protocol helper package | NuGet package that distributes RPC descriptors and optional compile-time DTOs, bindings, or package-local adapters |
| Bundle | Registry install recipe that points to multiple packages, not a runtime package kind |
| Theme | App-side UI styling data, not managed by the Runtime worker as a runtime package |

## App, Host, And Runtime Worker Boundary

`Sunder.App`, the current-user Host gateway (`Sunder.Host.Supervisor`), and its nested Runtime worker (`Sunder.Runtime.Host`) are separate processes. The App stages and launches the versioned Host payload for the current user without installing a machine service or requiring elevation. The Host may remain alive after the App UI closes and owns:

- the stable authenticated loopback endpoint and per-user Host identity
- durable Runtime desired state and lifecycle operations
- nested Runtime worker startup, crash recovery, and shutdown
- a private per-worker Unix socket or current-user-only named pipe
- credential separation and selective forwarding of Runtime APIs

The nested Runtime worker (`Sunder.Runtime.Host`) owns:

- installed package records
- package archive validation
- package graph activation
- supervised package workers and their staged lifecycle
- package configuration, secrets, auth callbacks, and runtime faults
- package asset serving for active or installed packages
- dev-package watching, debounce/stability checks, and generation-fenced reloads
- package-log discovery, bounded parsing, snapshots, and live streaming

`Sunder.App` owns:

- Avalonia shell UI
- app-side package view activation
- package workspace view caching
- settings views and view placement
- desktop notifications and client-local app-side fault containment
- visual theme resources and app branding

App and CLI Runtime-worker requests normally pass through the public current-user Host gateway. The Host remains reachable while the worker is stopped or replaced and returns typed unavailability responses instead of exposing the private worker endpoint. A standalone Runtime uses direct loopback only as a development fallback.

Development packages are coordinated by the Runtime worker. The Runtime worker validates and activates runtime contributions, owns directory watching and reload transactions, and publishes bounded sequence-based lifecycle events. The App observes session generations and activates app-side views/settings from authenticated UI snapshots without reading dev package or package-log directories.

## Registry Boundary

The Registry is remote catalog and distribution infrastructure. It is not the source of truth for what is installed on a local machine. This repository contains only the public Registry DTO contracts used by the app and CLI; Registry implementation lives outside this repository.

The Registry owns:

- package catalog metadata
- immutable package versions
- artifact storage for `.sunderpkg` files
- extracted package icon media
- publisher ownership and package management permissions
- dist tags such as `latest`
- search, details, download, install-plan, and update-resolution APIs

The local Runtime worker owns:

- installed versions
- enabled or disabled state
- local configuration and secrets
- active runtime package session state

## Build Notes

Sunder and its C# packages target `net11.0`. Use the .NET 11 SDK pinned in `global.json`.

If an app or runtime process locks normal build outputs, build affected projects to alternate output and intermediate paths:

```powershell
dotnet build .\languages\csharp\dotnet\host\Sunder.App\Sunder.App.csproj --no-restore -p:OutputPath=.\artifacts\tmp\sunder-app\bin\ -p:IntermediateOutputPath=.\artifacts\tmp\sunder-app\obj\
```

For managed package development, `dotnet build` emits `sunder-dev`; the canonical `PackSunderPackage` target emits `.sunderpkg` beside the target output, and `dotnet publish` also emits an archive when normal publish output is required.

## Current Docs

- `docs/SUNDER-PACKAGE-STANDARD.md`: package metadata, generated manifest, dev output, and package archive shape.
- `docs/SUNDER-PACKAGE-DEVELOPMENT.md`: package author workflow from template to publish.
- `docs/SUNDER-CLI.md`: implemented CLI command reference.
- `docs/SUNDER-APP.md`: desktop app behavior, dev arguments, package icons, and theme/branding notes.
- `docs/SUNDER-HOST-SERVICE.md`: canonical current-user Host gateway launch, payload activation, state, distribution, and removal.

## Future Design Docs

- `docs/design/SUNDER-HOST-ARCHITECTURE.md`: proposed future Host architecture. It does not describe current behavior.
