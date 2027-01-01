# SUNDER_PACKAGE_NAME

This Sunder package has one view for Desktop and Browser. The Node service runs
on the Host. Its package ID is `SUNDER_PACKAGE_ID`.

Use the Node version in `.node-version`, the npm version in `package.json` and a
Sunder CLI and Host with portable UI support.

```sh
npm install
npm test
npm run sunder:dev:once
sunder runtime ensure sunder.runtime.node ">=24.18.1 <25.0.0" sunder.node-worker-module.v1
sunder dev package run dist/sunder-dev --watch
```

Open the panel, type your name and press Enter or **Send**. The greeting comes
from `messages.send` in `src/services`. `src/view` binds the generated API to
this view. `src/screen.mjs` renders the controls and handles theme changes.

`npm run sunder:dev` watches the Worker and the finished bundle. While editing
the view, run `npm run bundle -- --watch` in another terminal. Keep `bundle/`
dedicated to public browser assets: every file there goes into the package.

The view runs in a sandbox. Use explicit button actions and the supplied API.
To call another method, add its exact identifier to `ui.views[0].access.rpcMethods`
in `sunder.package.json` and regenerate. A generated method alone grants no access.

Commit source, `sunder-contracts.lock.json` and `package-lock.json`. Run
`npm run package` for a universal archive, then `sunder dev package validate`
with the reported path before installing or sharing it.
