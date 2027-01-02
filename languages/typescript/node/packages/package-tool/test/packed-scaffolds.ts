import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdtemp, readFile, readdir, rm, stat, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { resolve } from "node:path";
import { promisify } from "node:util";
import { canonicalRpcDescriptorBytes, computeRpcAbiSha256 } from "@younics/sunder-sdk";
import { exerciseOwnedWorker } from "./owned-rpc-worker";
import { exercisePackedView } from "./packed-view";
import { execNpm } from "./npm-process";

const exec = promisify(execFile);

/** Exercise the actual npm entry point and installed template dependency graph outside the checkout. */
export async function exercisePackedScaffolds(archives: readonly string[], creator: string): Promise<void> {
  const greeting = JSON.parse(await readFile(resolve(__dirname, "../../../../../../../specs/starters/greetings.rpc.json"), "utf8"));
  for (const preset of ["node", "ui-node", "react-node"]) for (const language of ["ts", "js"]) {
    const root = await mkdtemp(resolve(tmpdir(), "sunder-packed-scaffold-"));
    const id = `packed.${preset.replaceAll("-", ".")}`;
    const name = `Packed ${preset}`;
    try {
      await exec(process.execPath, [creator, root, "--preset", preset, "--language", language, "--package-id", id, "--package-name", name]);
      await assert.rejects(stat(resolve(root, "sunder-contracts.owned.json")), { code: "ENOENT" });
      const config = await readFile(resolve(root, "sunder.package.json"));
      const modulePath = resolve(root, `src/services/greetings.${language}`);
      const source = await readFile(modulePath);
      const lock = await readFile(resolve(root, "sunder-contracts.lock.json"));
      await execNpm(["install", "--ignore-scripts", "--no-audit", "--no-fund", ...archives], { cwd: root });
      // Both compilers must coexist in a real consumer install. Resolving the
      // project compiler from the analyzer (or vice versa) breaks one of them.
      const project = createRequire(resolve(root, "package.json"));
      const analyzer = createRequire(project.resolve("@younics/sunder-package-tool"));
      assert.equal(project("typescript").version, "7.1.2");
      assert.equal(analyzer("typescript").version, "6.0.3");
      const sdkRoot = resolve(root, "node_modules/@younics/sunder-sdk");
      const sdk = JSON.parse(await readFile(resolve(sdkRoot, "package.json"), "utf8"));
      assert.equal(sdk.peerDependenciesMeta.react.optional, true);
      if (preset !== "react-node") await assert.rejects(stat(resolve(root, "node_modules/react")), { code: "ENOENT" });
      for (const retired of ["dist/authoring.js", "test/historical-authoring.ts", "dist-test/test/historical-authoring.js"])
        await assert.rejects(stat(resolve(sdkRoot, retired)), { code: "ENOENT" });
      const run = (script: string) => execNpm(["run", script], { cwd: root, maxBuffer: 4 * 1024 * 1024 });
      await run("contracts:check");
      const baselinePath = resolve(root, "sunder-contracts.owned.json");
      await assert.rejects(stat(baselinePath), { code: "ENOENT" });
      await execNpm(["test"], { cwd: root });
      // Check the emitted declaration closure with no Node ambient types and no
      // skipLibCheck; a browser facade must not leak the Worker SDK entry point.
      await writeFile(resolve(root, "browser-declarations.ts"), `import {Self} from "#sunder/api";
import {createBrowserContext} from "@younics/sunder-sdk/browser";
import {createUiContext, type UiContext} from "@younics/sunder-sdk/ui";
declare const view: UiContext;
for (const owner of [createBrowserContext(Self), createUiContext(Self, view)]) {
  const result: Promise<string> = owner.api(Self).greetings.greet({name:"browser"}, {signal:view.signal});
  void result; owner.dispose();
}
`);
      await writeFile(resolve(root, "tsconfig.browser-declarations.json"), JSON.stringify({ compilerOptions: {
        target: "ES2023", module: "ESNext", moduleResolution: "Bundler", lib: ["ES2023", "DOM", "DOM.Iterable"], types: [], strict: true, noEmit: true, skipLibCheck: false,
      }, files: ["browser-declarations.ts"] }));
      await execNpm(["exec", "--offline", "--", "tsc", "-p", "tsconfig.browser-declarations.json"], { cwd: root });
      await run("sunder:dev:once");
      const scaffold = { packageName: name, ui: preset !== "node" };
      await exerciseOwnedWorker(root, true, "1.0.0", scaffold);
      await run("build");
      await assert.rejects(stat(baselinePath), { code: "ENOENT" });
      await run("package");
      assert.ok((await stat(resolve(root, `dist/${id}.1.0.0.sunderpkg`))).size > 0);
      const manifest = JSON.parse(await readFile(resolve(root, "dist/package/manifest/sunder-package.json"), "utf8"));
      assert.equal(manifest.targets.length, 6);
      assert.equal(manifest.usesContracts.length, scaffold.ui ? 1 : 0);
      assert.equal(manifest.provides.length, 1);
      assert.equal(manifest.provides[0].role, "runtime");
      assert.equal(manifest.provides[0].contractId, `${id}.greetings`);
      assert.equal(manifest.provides[0].audience, "owner");
      assert.equal(manifest.provides[0].contractVersion, "1.0.0");
      const expected = { ...greeting, contractId: `${id}.greetings` };
      assert.deepEqual(await readFile(resolve(root, "dist/package/payload/shared/contracts/greetings.rpc.json")),
        Buffer.from(canonicalRpcDescriptorBytes(expected)));
      assert.equal(manifest.provides[0].abiSha256, await computeRpcAbiSha256(expected));
      if (scaffold.ui) {
        assert.equal(manifest.manifestVersion, 3);
        assert.equal(manifest.usesContracts[0].role, "ui");
        assert.equal(manifest.usesContracts[0].required, true);
        assert.deepEqual(manifest.usesContracts[0].actions, ["discover", "invoke"]);
      }
      await exerciseOwnedWorker(root, false, "1.0.0", scaffold, undefined,
        preset === "ui-node" ? invoke => exercisePackedView(root, invoke) : undefined);
      await assert.rejects(stat(baselinePath), { code: "ENOENT" });
      assert.deepEqual(await readFile(resolve(root, "sunder.package.json")), config);
      assert.deepEqual(await readFile(modulePath), source);
      assert.deepEqual(await readFile(resolve(root, "sunder-contracts.lock.json")), lock);
      assert.equal((await readdir(resolve(root, ".sunder/generated/rpc"))).includes("example-greetings.g.ts"), false);
      // A strict project typecheck and the source prepass both reject invalid ordinary handlers.
      await writeFile(modulePath, source.toString().replace("return `Hello from ${packageName}: ${request.name}`;", "return 42;"));
      await assert.rejects(run("build"), /handler-incomplete/);
      await assert.rejects(stat(baselinePath), { code: "ENOENT" });
    } finally { await rm(root, { recursive: true, force: true }); }
  }
}
