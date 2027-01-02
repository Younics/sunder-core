<p><img src="https://raw.githubusercontent.com/Younics/sunder-core/main/languages/csharp/dotnet/packages/Sunder.Sdk/icon.png" alt="Sunder" width="96" height="96" /></p>

# @younics/sunder-sdk

**Build Sunder extensions with TypeScript, JavaScript, and optional web UI.**

[Sunder](https://sunderapp.io) is an extensible desktop workspace. This SDK lets
your package define services in Node, call them through generated typed APIs, and
connect a browser or React interface to its backend.

Use ordinary functions and business types. Sunder's package tooling generates the
service contracts, clients, registration, and worker bootstrap. The main SDK has
**zero runtime dependencies**; React is an optional peer for the React entry point.

## What can I build?

- A React panel backed by a Node service.
- A headless integration, automation tool, or data-processing service.
- A package that streams progress or returns downloadable content.
- A reusable API consumed by other Sunder packages.

## Install and prerequisites

Use **Node 24.18.1 or newer within Node 24**, npm, and Sunder with the `sunder` CLI.
The generated project specifies its npm/toolchain versions.

```sh
npm install @younics/sunder-sdk
```

For a new extension, use the initializer in the tutorial. It configures both this
SDK and `@younics/sunder-package-tool`.

## Tutorial: call a Node service from React

### 1. Create a package

```sh
npm create @younics/sunder-package@latest hello-sunder -- --preset react-node --package-id example.hello --package-name "Hello Sunder"
cd hello-sunder
npm install
```

The project has Node service code in `src/services/greetings.ts` and React code in
`src/views/`. Its generated API is available through `#sunder/api`.

### 2. Read the service

The starter declares a named request, a single private method and its limits:

```ts
import { defineService, type ServiceContext } from "@younics/sunder-sdk";

export interface GreetRequest { name: string }

export const greetings = defineService({
  async greet(request: GreetRequest, context: ServiceContext): Promise<string> {
    context.signal.throwIfAborted();
    return `Hello from Hello Sunder: ${request.name}`;
  },
}, {
  methods: { greet: { idempotency: "idempotent" } },
  constraints: {
    "GreetRequest.name": { minLength: 1, maxLength: 256 },
    "greet.result": { minLength: 1, maxLength: 1024 },
  },
});
```

The view requests `example.hello.greetings:greetings:greet` in `sunder.package.json`.
Constraints describe accepted values, and cancellation
comes from the current invocation's `ServiceContext`.

### 3. Display its result

The generated project already has an interactive form. For a minimal version
that calls the Worker once, replace `src/views/App.tsx` with:

```tsx
import { useEffect, useState } from "react";
import { useApi } from "@younics/sunder-sdk/react";
import { Self } from "#sunder/api";

export function App() {
  const api = useApi(Self);
  const [message, setMessage] = useState("Connecting...");

  useEffect(() => {
    const cancellation = new AbortController();
    void api.greetings.greet({ name: "Sunder App" }, { signal: cancellation.signal }).then(
      result => { if (!cancellation.signal.aborted) setMessage(result); },
      () => { if (!cancellation.signal.aborted) setMessage("Check the package logs and try again."); },
    );
    return () => cancellation.abort();
  }, [api]);

  return <main><h1>Hello Sunder</h1><p role="status">{message}</p></main>;
}
```

Keep `src/views/main.tsx`. It creates the view context with `createUiContext`
and supplies it through `ApiProvider`. The generated client handles Worker calls.

### 4. Check and run

```sh
npm test
npm run sunder:dev:once
sunder runtime ensure sunder.runtime.node ">=24.18.1 <25.0.0" sunder.node-worker-module.v1
sunder dev package run dist/sunder-dev --watch
```

Open **Hello Sunder** in the workspace. The view should display
**Hello from Hello Sunder: Sunder App**

For live development, run `npm run sunder:dev` in a second terminal. It rebuilds
the development package while Sunder watches the resulting output. When editing
the UI, also run `npm run bundle -- --watch` for updated browser assets.

## JavaScript works too

Create the same React preset with `--language js`. Services use checked JSDoc,
and the view uses `.jsx`. The equivalent `src/services/greetings.js` contains:

```js
// @ts-check
import { defineService } from "@younics/sunder-sdk";

/** @typedef {{name: string}} GreetRequest */
export const greetings = defineService({
  /**
   * @param {GreetRequest} request
   * @param {import("@younics/sunder-sdk").ServiceContext} context
   * @returns {Promise<string>}
   */
  async greet(request, context) {
    context.signal.throwIfAborted();
    return `Hello from Hello Sunder: ${request.name}`;
  },
}, {
  methods: { greet: { idempotency: "idempotent" } },
  constraints: {
    "GreetRequest.name": { minLength: 1, maxLength: 256 },
    "greet.result": { minLength: 1, maxLength: 1024 },
  },
});
```

The React example above also works as `App.jsx`. Both languages use the same
service generation and validation workflow.

## Use generated APIs

| Import | Purpose |
| --- | --- |
| `@younics/sunder-sdk` | Node service authoring, worker APIs, and natural content values |
| `@younics/sunder-sdk/browser` | Framework-neutral browser context and browser-safe APIs |
| `@younics/sunder-sdk/ui` | Portable `sunder.ui.v1` module, view lifetime, generated client and settings |
| `@younics/sunder-sdk/react` | `ApiProvider` and `useApi` for React |
| `#sunder/api` | Generated `Self`, selected-package tokens, models, and clients |

Worker code uses `context.api(Self)` when it has explicitly declared Runtime
consumer use. Portable views use `createUiContext(Self, view)` and React components
use `useApi(Self)`. Call services in effects or event handlers. The owning context
controls call lifetimes and should be disposed when its UI root is removed.

### Portable views

Use SDK and package tool 1.6.0 or later for this starter and a Host with manifest V3 support.
Bundle an ES module that exports `mount`. Generate `Self` from your service
source and resolve `#sunder/api` to the generated API module in your bundler.
The [initializer](../create-sunder-package/README.md#start-a-portable-panel)
sets this up with `--preset ui-node`.

```ts
import { createUiContext, type UiMount } from "@younics/sunder-sdk/ui";
import { Self } from "#sunder/api";

export const mount: UiMount = (view) => {
  const owner = createUiContext(Self, view);
  const api = owner.api(Self);
  const refresh = document.createElement("button");
  refresh.textContent = "Refresh";
  const output = document.createElement("output");
  refresh.addEventListener("click", async () => {
    refresh.disabled = true;
    try {
      const reply = await api.greetings.greet({ name: "Sunder App" }, { signal: view.signal });
      if (!view.signal.aborted) output.textContent = reply;
    } catch {
      if (!view.signal.aborted) output.textContent = "Message unavailable";
    } finally { if (!view.signal.aborted) refresh.disabled = false; }
  }, { signal: view.signal });
  view.root.append(refresh, output);
  return { async dispose() { refresh.remove(); output.remove(); await owner.disposeAsync(); } };
};
```

This example uses the same `greetings.greet` service. Declare the exact method on this view. The
Host checks the active package, view, grants and provider on each operation.
The same module works in JavaScript with a `@type` annotation for `UiMount`.
Use `uiSettings(view)` in an authorized settings view to read defaults
(`get`), inspect saved overrides (`stored`), `set` or `delete` a non-secret
value. The Host controls upload and download access separately. Consume and
dispose received `SunderContent` while the view is alive. Never retry a
mutation automatically after a disconnect or a failed acknowledgement.

Select another package through the package tool before using its generated token.
Selection records its API and consumer roles in `sunder-contracts.lock.json`.
See [package selection](../../../../../docs/package-development/NODE-TOOL-REFERENCE.md#package-selection-and-consumer-roles).

## Second example: stream greetings

Add this method next to `greet` in the TypeScript service:

```ts
async *watch(request: GreetRequest, context: ServiceContext): AsyncIterable<string> {
  for (const prefix of ["Welcome", "Hello"]) {
    context.signal.throwIfAborted();
    yield `${prefix}, ${request.name}`;
  }
},
```

Add `example.hello.greetings:greetings:watch` to `ui.views[0].access.rpcMethods`
and rebuild. The generated view client can consume the stream with
`for await (const text of api.greetings.watch({ name: "Ada" }, { signal: view.signal }))`.
The extra method requests `subscribe` access in addition to the starter's
`discover` and `invoke`.

## Add richer behavior

- **Streaming:** use an async generator to report progress or watch changes.
- **Files and content:** return `SunderContent`; consumers open and dispose it.
- **Settings, state, secrets, and logs:** declare the required `workerCapabilities`
  and use the Host-backed worker context.
- **Initialization and cleanup:** export `configure(context)` for lifecycle hooks;
  generated bootstrap continues to own service registration.
- **Public APIs:** opt into public exposure and use the tool's contract-versioning workflow.

The [SDK reference](../../../../../docs/package-development/NODE-SDK-REFERENCE.md)
contains examples for content, provider selection, errors, cancellation, and lifetimes.

## Package and share

```sh
npm run package
```

This builds the declared platform targets and reports a `.sunderpkg` archive.
Use `sunder dev package validate <archive.sunderpkg>` to validate it, then
`sunder package install --file <archive.sunderpkg>` to install it locally.

## Troubleshooting

| Symptom | Next step |
| --- | --- |
| `#sunder/api` cannot be resolved | Run `npm run typecheck`; it generates APIs before checking source. |
| Browser context is unavailable | Load the packaged view in Sunder; it needs the Sunder bridge. |
| Worker cannot start | Ensure the Sunder-managed Node runtime is installed. |
| Calls are denied | Check the selected API's consumer roles and package permissions. |

## Learn more

- [Project initializer](../create-sunder-package/README.md)
- [Build and package tooling](../package-tool/README.md)
- [Node package development](../../../../../docs/SUNDER-NODE-PROCESS-PACKAGES.md)
- [Report an issue](https://github.com/Younics/sunder-core/issues)

Licensed under [GPL-3.0](LICENSE).
