import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { promisify } from "node:util";
import { installFixtureSdk } from "./service-fixtures";

async function main(): Promise<void> {
  const [parent, candidate, cache, app, mode] = process.argv.slice(2);
  if (!parent || !candidate || !cache) throw new Error("Expected parent, candidate and cache paths.");
  const root = join(parent, "node-import"); await mkdir(join(root, "src"), { recursive: true });
  await installFixtureSdk(root);
  await writeFile(join(root, "sunder-contracts.owned.json"), await readFile(join(parent, "sunder-contracts.owned.json")));
  await writeFile(join(root, "sunder-contracts.lock.json"), JSON.stringify({ lockVersion: 1, packageArtifacts: {}, packageImports: {}, providerImports: {}, platformImports: {} }, null, 2) + "\n");
  await writeFile(join(root, "src/rpc.ts"), 'export {};');
  if (app === "app") { await mkdir(join(root, "app")); await writeFile(join(root, "app/index.html"), "<html><body>App</body></html>"); }
  await writeFile(join(root, "sunder.package.json"), JSON.stringify({ schemaVersion: 3, id: "example.owner", name: "Node Consumer", version: "1.0.0", workerCapabilities: [],
    services: { module: "src/rpc.ts" }, ...(app === "app" ? { app: { root: "app", entryPoint: "index.html", views: [{ viewId: "example.owner.main", displayName: "App", route: "/", defaultPlacement: "middle", showInHotbar: true }] } } : {}) }));
  const cli = resolve(__dirname, "../src/cli.js"); const run = promisify(execFile);
  const command = (...args: string[]) => run(process.execPath, [cli, ...args, "--project", root], { env: { ...process.env, SUNDER_CONTRACT_CACHE: cache }, timeout: 180_000, maxBuffer: 4_194_304 });
  if (mode === "provider") {
    await command("api", "implement", "example.dependency", "example.rpc.v1.minimal", "--version", ">=1.0.0 <2.0.0", "--registry", "https://registry.example/", "--candidate", candidate, "--local-name", "extension", "--cache-root", cache);
    await assert.rejects(command("generate"), /no defineService implementation/);
    await writeFile(join(root, "src/rpc.ts"), 'import {defineService} from "@younics/sunder-sdk"; import {Implementations} from "#sunder/api"; export const implementation=defineService({examplePing(request,context){context.signal.throwIfAborted();return request;}},{implements:Implementations.extension});');
  } else {
    const args = ["api", "add", "example.dependency", "--version", ">=1.0.0 <2.0.0", "--registry", "https://registry.example/", "--candidate", candidate, "--presence", "optional", "--cache-root", cache];
    if (mode === "scoped") {
      args.push("--consumer-roles", "runtime", "--services", "example.rpc.v1.minimal:discover");
      const before = await readFile(join(root, "sunder-contracts.lock.json"));
      const preview = await command(...args, "--preview");
      assert.match(preview.stdout, /Proposed package API changes/u);
      assert.match(preview.stdout, /\[runtime\]: example\.rpc\.v1\.minimal:discover/u);
      assert.deepEqual(await readFile(join(root, "sunder-contracts.lock.json")), before);
    }
    await command(...args);
  }
  const lock = await readFile(join(root, "sunder-contracts.lock.json"));
  await command("generate"); await command("build"); await command("package", "--discovery-root", join(root, "dist/targets"));
  assert.deepEqual(await readFile(join(root, "sunder-contracts.lock.json")), lock);
  if (app === "app") {
    const appManifest = JSON.parse(await readFile(join(root, "dist/targets", "app-" + (process.platform === "win32" ? "win" : process.platform === "darwin" ? "osx" : "linux") + "-" + process.arch, "manifest/sunder-package.json"), "utf8"));
    for (const group of ["provides", "providerImports"]) assert.deepEqual(appManifest[group], []);
    if (mode === "provider" || mode === "scoped") {
      assert.deepEqual(appManifest.usesContracts, []);
      assert.deepEqual(appManifest.packageApiImports, []);
    }
    else {assert.equal(appManifest.usesContracts.length,1);assert.equal(appManifest.usesContracts[0].role,"app");assert.equal(appManifest.packageApiImports[0].useRefs[0].role,"app");}
  }
  process.stdout.write("node-import-packed\n");
}
void main().catch(error => { process.stderr.write(String(error)); process.exitCode = 1; });
