import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { resolve } from "node:path";

// Generate real consumers below the locked workspace so they resolve its
// compiler and package links. Never write bindings into the shipped templates.
const run = (...args) => execFileSync(process.execPath, args, { stdio: "inherit" });
const workspace = mkdtempSync(resolve(".starter-check-"));
try {
  for (const [preset, language, worker] of [
    ["node", "ts", "ts"],
    ["ui-node", "js", "ts"],
    ["ui-node", "ts", "js"],
    ["ui-node", "cpp", "js"],
    ["react-node", "ts", "ts"],
    ["react-node", "js", "js"],
  ]) {
    const root = resolve(workspace, `${preset}-${language}`);
    run("packages/create-sunder-package/dist/cli.js", root, "--package-id", "example.copper",
      "--package-name", "Copper & Ink", "--preset", preset, "--language", language, "--service-language", worker);
    run("packages/package-tool/dist/cli.js", "generate", "--project", root);
    run("node_modules/typescript/bin/tsc", "-p", resolve(root, "tsconfig.json"));
    if (preset !== "node") run("node_modules/typescript/bin/tsc", "-p", resolve(root, "tsconfig.browser.json"));
  }
} finally {
  rmSync(workspace, { recursive: true, force: true });
}
