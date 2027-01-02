<p><img src="https://raw.githubusercontent.com/Younics/sunder-core/main/languages/csharp/dotnet/packages/Sunder.Sdk/icon.png" alt="Sunder" width="96" height="96" /></p>

# @younics/create-sunder-package

**Start a Sunder extension with a Node service and an optional interactive view.**

Choose a TypeScript, JavaScript, Rust, C or C++ view. The initializer sets up the SDK, build scripts, generated API
imports, sample services, and tests for [Sunder](https://sunderapp.io).

Use it for a headless integration, a personal automation tool, or an interactive
panel inside the Sunder workspace.

## Choose a preset

| Preset | Best for | Includes |
| --- | --- | --- |
| `node` (default) | Headless services and integrations | Node worker, sample service, tests |
| `ui-node` | Desktop and Browser | Node worker, generated client, portable view, esbuild, tests |
| `react-node` | Desktop and Browser with React | Node Worker, generated client, React view, esbuild, tests |

All presets support TypeScript (`--language ts`, the default) and checked
JavaScript (`--language js`). JavaScript projects use `.js`/`.jsx` with JSDoc.
For a Rust, C or C++ view, choose `ui-node` and `--language rust`, `c` or `cpp`.
These compile the panel to WebAssembly and use a JavaScript Worker by default.
Select the Worker language independently with `--service-language ts` or `js`.
For example, `--preset ui-node --language js --service-language ts` pairs a
JavaScript view with a TypeScript service.
For a standalone Rust, C or C++ Worker, use
[sunder-native](https://github.com/Younics/sunder-core/blob/main/docs/native-packages.md).

## Prerequisites

- **Node 24.18.1 or newer within Node 24** and npm.
- **Sunder Host and its CLI** to run, smoke-test, and install the package.
  Portable views require manifest V3 support.
- A Sunder-managed **Node 24 runtime**, selected before running the package.

## Start a portable panel

```sh
npm create @younics/sunder-package@latest hello-panel -- --preset ui-node --package-id example.panel
cd hello-panel
npm install
npm test
npm run sunder:dev:once
```

The `ui-node` preset bundles `view.mjs` and `view.css` with an offline Inter font. It uses
`@younics/sunder-sdk/ui` and the generated `#sunder/api` client. Its only
service permission is `example.panel.greetings:greetings:greet`. Use a Host
and CLI with V3 support. Follow the generated README for running and packaging.

### Rust, C and C++ panels

```sh
npm create @younics/sunder-package@latest hello-rust -- --preset ui-node --language rust --package-id example.rust
npm create @younics/sunder-package@latest hello-c -- --preset ui-node --language c --package-id example.c
npm create @younics/sunder-package@latest hello-cpp -- --preset ui-node --language cpp --package-id example.cpp
```

For Rust, install Rust 1.85 or later and run `rustup target add wasm32-unknown-unknown`.
For C or C++, use Clang (`clang` or `clang++`) with the WebAssembly target
and `wasm-ld`. The C++20 example is freestanding. Run `npm install`
and `npm test` inside the generated project. The tests compile the panel and
check its controls, imports and memory limit. `npm run bundle` writes
`view.mjs`, `view.css` and `panel.wasm`. The adapter reads the verified module from
`view.asset("panel.wasm")` and renders its labels into the view. Opening the
panel requests a greeting for “Sunder App”. Type your name and press Enter or
choose **Say hello** to see a new reply.

## Tutorial: your first React and Node extension

### 1. Create the project

```sh
npm create @younics/sunder-package@latest hello-sunder -- --preset react-node --package-id example.hello --package-name "Hello Sunder"
cd hello-sunder
npm install
```

The name before `--` selects the destination. Options after `--` are forwarded to
the initializer. Use an empty destination directory.

```text
hello-sunder/
  src/services/greetings.ts
  src/views/App.tsx
  src/views/main.tsx
  src/views/name.mjs
  src/views/styles.css
  assets/icon.png
  tests/package.test.cjs
  tests/name.test.cjs
  package.json
  sunder.package.json
  sunder-contracts.lock.json
```

### 2. Understand the connection

`src/services/greetings.ts` exports the private `greetings` service.
`src/views/App.tsx` calls its idempotent `greet` method through the generated API:

```tsx
import { useApi } from "@younics/sunder-sdk/react";
import { Self } from "#sunder/api";

// Inside your component:
const api = useApi(Self);
// Inside an effect or event handler:
const reply = await api.greetings.greet({ name: "Sunder App" });
```

`src/views/main.tsx` exports `mount(view)`. It creates a context for that view
and supplies `ApiProvider`. The starter component includes
loading, success, error, and cancellation handling. Keep calls in effects or
event handlers so rendering stays side-effect free.

### 3. Test and build

```sh
npm test
npm run sunder:dev:once
```

Tests generate APIs, check worker/browser types, and verify the starter service's
greeting, input limits and cancellation behavior. The development build creates
`dist/sunder-dev`.

### 4. Load it in Sunder

```sh
sunder runtime ensure sunder.runtime.node ">=24.18.1 <25.0.0" sunder.node-worker-module.v1
sunder dev package run dist/sunder-dev --watch
```

Open **Hello Sunder** in the workspace. Its view displays
**Hello from Hello Sunder: Sunder App** after the worker responds. Enter a
name and choose **Say hello** to call it again.

In a second terminal, run `npm run sunder:dev`. Change the service in
`src/services/greetings.ts` and update its expected result in `tests/package.test.cjs`.
To edit `src/views/App.tsx`, also run `npm run bundle -- --watch`. The producer
rebuilds the package and Sunder loads completed updates. The view may only call
methods listed under `ui.views[0].access.rpcMethods` in `sunder.package.json`.

### 5. Package it

```sh
npm run build
npm run smoke
npm run package
```

Use the `.sunderpkg` path printed by the package command:

```sh
sunder dev package validate <archive.sunderpkg>
sunder package install --file <archive.sunderpkg>
```

The archive contains one view shared by Desktop and Browser, plus the Worker
for the declared platforms. Sunder provides the execution runtime. Install
the archive on your Host to open the view in a paired Browser.

## Other starting points

Headless TypeScript service:

```sh
npm create @younics/sunder-package@latest my-service -- --package-id example.service --package-name "My Service"
```

React plus JavaScript:

```sh
npm create @younics/sunder-package@latest my-panel -- --preset react-node --language js --package-id example.panel --package-name "My Panel"
```

## Initializer options

| Option | Purpose |
| --- | --- |
| Positional name | Destination folder. |
| `--output <directory>` | Explicit destination; takes precedence over the positional name. |
| `--preset node\|ui-node\|react-node` | Headless service, portable view or portable React view. |
| `--language ts\|js\|rust\|c\|cpp` | TypeScript or checked JavaScript; Rust, C and C++ are available for `ui-node` views. |
| `--service-language ts\|js` | Override the Node Worker language independently of the view. |
| `--package-id <id>` | Stable lowercase dotted package identity, such as `example.panel`. |
| `--package-name <name>` | User-facing display name. |

If omitted, the package ID and display name are derived from the destination.
Choose an explicit ID for a package you plan to distribute. Use up to 109 characters
so `<id>.greetings.provider` fits the full 128-character ID limit.

## Your daily commands

| Script | Purpose |
| --- | --- |
| `npm test` | Generate APIs, type-check, and run service tests. |
| `npm run sunder:dev` | Watch source and rebuild the development package. |
| `npm run sunder:dev:once` | Build the development package once. |
| `npm run build` | Build current-platform output. |
| `npm run smoke` | Verify startup through the Sunder Host. |
| `npm run package` | Build the universal distribution archive. |

Commit your source, configuration, lockfile, and `sunder-contracts.lock.json`.
Generated `.sunder/`, `bundle/` and `dist/` content stays untracked. The extension's version
lives in `sunder.package.json`; it is independent of the initializer's npm version.

## Troubleshooting and next steps

- **Destination is not empty:** choose a new folder or `--output` path.
- **Unsupported Node version:** install Node 24 within the declared engine range.
- **View cannot connect in a regular browser:** load it inside Sunder to provide the bridge.
- **No view appears for the Node preset:** that preset is headless; choose `ui-node` for a portable view.
- [Add your own typed service](../sdk/README.md)
- [Tool commands and package configuration](../package-tool/README.md)
- [Node development guide](../../../../../docs/SUNDER-NODE-PROCESS-PACKAGES.md)
- [Report an issue](https://github.com/Younics/sunder-core/issues)

Licensed under [GPL-3.0](LICENSE).
