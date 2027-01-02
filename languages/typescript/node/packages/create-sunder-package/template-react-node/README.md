# SUNDER_PACKAGE_NAME

One React view for Desktop and Browser. The Node service runs on the Host.
Package ID: `SUNDER_PACKAGE_ID`.

## Get started

Use the Node version in `.node-version`, the npm version in `package.json` and a
Sunder CLI and Host with portable UI support.

```sh
npm install
npm test
npm run sunder:dev:once
sunder runtime ensure sunder.runtime.node ">=24.18.1 <25.0.0" sunder.node-worker-module.v1
sunder dev package run dist/sunder-dev --watch
```

Open this package's view in Sunder. After connecting to the worker, it displays
a greeting from `greetings.greet`. Type your name and press Enter
or choose **Say hello** to request a new greeting.

## Customize your first feature

1. Edit the heading in the `App` component in `src/views/`.
2. Edit the greeting returned by `greet` in `__SUNDER_SERVICE_SOURCE__`.
3. Update the expected greeting in `tests/package.test.cjs`.
4. Run `npm test`, rebuild, and open the view again.

The build bundles Inter for offline use. Keep the font license in
`src/views/styles.css` when distributing the font.

The component uses `useApi(Self)` to call generated services. The `main` module
creates a UI context and supplies `ApiProvider`. Make
calls in effects or event handlers and handle loading, errors, and cancellation.

Sunder generates typed APIs and Worker bootstrap. Browser code imports
`#sunder/api`, not the worker implementation. TypeScript projects use `.ts`/`.tsx`;
JavaScript projects use `.js`/`.jsx` with checked JSDoc.

## Daily commands

| Script | Purpose |
| --- | --- |
| `npm test` | Generate APIs, check worker/browser types, and test services. |
| `npm run sunder:dev` | Watch source and rebuild `dist/sunder-dev`. |
| `npm run sunder:dev:once` | Build the development package once. |
| `npm run build` | Build current-platform Node and web output. |
| `npm run smoke` | Check startup using the Sunder Host. |
| `npm run package` | Build the universal `.sunderpkg` archive. |

For live development run `npm run sunder:dev` in a second terminal. While editing
the view, run `npm run bundle -- --watch` in another terminal. Keep `bundle/`
dedicated to public browser assets: every file there goes into the package.

## Package and install

Set your extension version in `sunder.package.json`, then run `npm run package`.
The separate `package.json` version identifies the private npm project only.
Use the archive path printed by the command:

```sh
sunder dev package validate <archive.sunderpkg>
sunder package install --file <archive.sunderpkg>
```

## Configuration and source control

- Edit services, components, styles, and package configuration as ordinary source.
- To call another method, add its exact identifier to `ui.views[0].access.rpcMethods`
  in `sunder.package.json` and regenerate. A generated method alone grants no access.
- Omitted `workerCapabilities` grants no optional capabilities. List the ones you use, for example `"workerCapabilities": ["logging.v1"]`.
- Commit the npm lockfile and `sunder-contracts.lock.json`; keep `.sunder/`, `bundle/` and `dist/` untracked.

Public service APIs have an explicit accept/check/freeze workflow. The view and
Worker declare their consumer use independently. Use the tool reference when
adding cross-package calls or public extension contracts.

## Learn more

- [Add a service and call it from React](https://github.com/Younics/sunder-core/blob/main/languages/typescript/node/packages/sdk/README.md)
- [Build and packaging tutorial](https://github.com/Younics/sunder-core/blob/main/languages/typescript/node/packages/package-tool/README.md)
- [API selection and lifecycle reference](https://github.com/Younics/sunder-core/blob/main/docs/package-development/NODE-TOOL-REFERENCE.md)
