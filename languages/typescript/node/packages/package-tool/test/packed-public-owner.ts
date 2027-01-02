import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdtemp, readFile, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { resolve } from "node:path";
import { promisify } from "node:util";
import { currentRid } from "../src/model";
import { exerciseOwnedWorker } from "./owned-rpc-worker";
import { exercisePackedView } from "./packed-view";
import { execNpm } from "./npm-process";
import { disposePackedProject } from "./packed-service-tools";

const exec = promisify(execFile);

/** Making a service public preserves its generated contract and the private
 * view's explicit, required grant. The Worker acquires no consumer rights. */
export async function exercisePackedPublicOwner(archives: readonly string[], creator: string): Promise<void> {
  for (const language of ["ts", "js"] as const) {
    const root = await mkdtemp(resolve(tmpdir(), "sunder-packed-public-owner-")); const name = `Public ${language}`;
    try {
      await exec(process.execPath, [creator, root, "--preset", "react-node", "--language", language, "--package-id", `packed.public.${language}`, "--package-name", name]);
      await execNpm(["install", "--ignore-scripts", "--no-audit", "--no-fund", ...archives], {cwd:root});
      const tool = resolve(root, "node_modules/@younics/sunder-package-tool/dist/cli.js");
      const run = (...args:string[]) => exec(process.execPath, [tool, ...args, "--project", root], {maxBuffer:4_194_304});
      const typecheck = () => execNpm(["run", "typecheck"], {cwd:root,maxBuffer:4_194_304});
      const appPath = resolve(root, `src/views/App.${language}x`); const appSource = await readFile(appPath);
      const sourcePath = resolve(root, `src/services/greetings.${language}`); const source = await readFile(sourcePath, "utf8");
      assert.doesNotMatch(source, /appUse|runtimeUse/);
      await typecheck();
      const receiptPath = resolve(root, ".sunder/generated/rpc/authoring-receipt.v1.json");
      const previous = JSON.parse(await readFile(receiptPath, "utf8")); assert.deepEqual(previous.uses, []);
      const publicSource = source.replace("}, {", '}, {\n  exposure: "public",'); assert.notEqual(publicSource, source);
      await writeFile(sourcePath, publicSource);
      await run("contracts", "accept"); await run("contracts", "freeze"); await typecheck();
      await execNpm(["run", "bundle", "--", "--metafile=.sunder/view-inputs.json"], { cwd: root });
      const inputs = Object.keys(JSON.parse(await readFile(resolve(root, ".sunder/view-inputs.json"), "utf8")).inputs);
      assert.ok(inputs.includes(`src/views/App.${language}x`));
      assert.ok(inputs.every(path => !path.startsWith("src/services/") && !path.includes("node:")));
      await run("build");
      const packageArgs = ["package", "--discovery-root", resolve(root, "dist/targets")]; await run(...packageArgs);
      const manifest = JSON.parse(await readFile(resolve(root, "dist/package/manifest/sunder-package.json"), "utf8"));
      const runtime = JSON.parse(await readFile(resolve(root, "dist/targets", currentRid(), "manifest/sunder-package.json"), "utf8"));
      assert.equal(manifest.targets.length, 1); assert.equal(manifest.provides[0].role, "runtime"); assert.equal(manifest.provides[0].audience, "public");
      assert.deepEqual(runtime.usesContracts, []);
      const receipt = JSON.parse(await readFile(receiptPath, "utf8"));
      assert.deepEqual(receipt.contracts[0].appUse, {required:false,actions:["discover", "invoke"]});
      for (const field of ["canonicalDescriptor", "descriptorSha256", "abiSha256"]) assert.equal(receipt.contracts[0][field], previous.contracts[0][field]);
      const descriptor = await readFile(resolve(root, "dist/package/payload/shared", manifest.contractBundles[0].descriptorPath));
      assert.equal(descriptor.toString(), previous.contracts[0].canonicalDescriptor);
      assert.deepEqual(await readFile(appPath), appSource, "Making the service public must not rewrite its UI.");
      await exerciseOwnedWorker(root, false, "1.0.0", {packageName:name,ui:true}, undefined,
        invoke => exercisePackedView(root, invoke));
      const archivePath = resolve(root, `dist/${manifest.id}.1.0.0.sunderpkg`); const archive = await readFile(archivePath);
      const baselinePath = resolve(root,"sunder-contracts.owned.json"); const frozen = await readFile(baselinePath);
      await writeFile(sourcePath, publicSource.replace('exposure: "public",','exposure: "public", appUse: {actions:["discover"]},'));
      await assert.rejects(run(...packageArgs), /match|source|leaf/i);
      assert.deepEqual(await readFile(archivePath),archive); assert.deepEqual(await readFile(baselinePath),frozen);
    } finally { await disposePackedProject(root); }
  }
}
