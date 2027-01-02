# SUNDER_PACKAGE_NAME

This Sunder package has one view for Desktop and Browser. The Node service runs
on the Host. Its package ID is `SUNDER_PACKAGE_ID`.

Use the Node version in `.node-version`, the npm version in `package.json` and a
Sunder CLI and Host with portable UI support.

If the project contains `src/views/panel.rs`, use Rust 1.85 or newer and install
`rustup target add wasm32-unknown-unknown`. For `src/views/panel.c` or `src/views/panel.cpp`,
put Clang (`clang` for C, `clang++` for C++20) with the WebAssembly target
and `wasm-ld` on PATH. Only the build needs the compiler.

```sh
npm install
npm test
npm run sunder:dev:once
sunder runtime ensure sunder.runtime.node ">=24.18.1 <25.0.0" sunder.node-worker-module.v1
sunder dev package run dist/sunder-dev --watch
```

Open the panel to see a live greeting for “Sunder App”. Type your name and
press Enter or choose **Say hello**. The greeting comes
from `greetings.greet` in `__SUNDER_SERVICE_SOURCE__`. Change the greeting and
its expected value in `tests/package.test.cjs`, then run `npm test`.

The `main` module in `src/views/` binds the generated API to this view.
`src/views/screen.mjs` renders the controls and handles theme changes.
Edit `src/views/styles.css` to change the colors, layout and typography.
The build includes Inter in `bundle/view.css` so the view works offline.
Keep the font license in the stylesheet when distributing it.

In the Rust, C and C++ starters the panel supplies the reply label, default name
and button text while a request is pending. `src/views/labels.mjs` reads the compiled `panel.wasm`
from the verified UI assets. `npm test` builds and exercises the module in
addition to the service. Run `npm run wasm` again after editing the panel
source. The build, development and packaging commands include this step.

`npm run sunder:dev` watches the Worker and the finished bundle. While editing
the view, run `npm run bundle -- --watch` in another terminal. Keep `bundle/`
dedicated to public browser assets: every file there goes into the package.

The view runs in a sandbox. Use explicit button actions and the supplied API.
To call another method, add its exact identifier to `ui.views[0].access.rpcMethods`
in `sunder.package.json` and regenerate. A generated method alone grants no access.

Commit source, `sunder-contracts.lock.json` and `package-lock.json`. Run
`npm run package` for a universal archive, then `sunder dev package validate`
with the reported path before installing or sharing it.
