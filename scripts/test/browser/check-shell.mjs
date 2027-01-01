// Check the disposable CI publish before running the script fixtures. The
// public build uses a reserved origin and never receives deployment settings.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

const output = process.argv[2];
if (!output) throw new Error("Pass the published Browser wwwroot directory.");
const source = new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/", import.meta.url);
for (const name of ["index.html", "launch.js", "profiles.js", "scanner.js", "surface.js", "presentation.html",
    "shell.css", "worker.js", "manifest.webmanifest", "icons/180.png", "icons/192.png", "icons/512.png"]) {
    const bytes = readFileSync(join(output, name));
    assert.ok(bytes.length > 0, name);
    assert.deepEqual(bytes, readFileSync(new URL(name, source)), name);
}
assert.equal(readFileSync(join(output, "companion-origin.txt"), "utf8").trim(), "https://companion.invalid");
const frame = readFileSync(join(output, "presentation.html"), "utf8").replaceAll("\r\n", "\n");
const bootstrap = frame.match(/<script type="module">([^]*?)<\/script>/u)[1];
const digest = createHash("sha256").update(bootstrap).digest("base64");
assert(frame.includes(`script-src 'sha256-${digest}' 'wasm-unsafe-eval' blob:;`), "Refresh the frame bootstrap hash.");
const framework = join(output, "_framework");
const files = readdirSync(framework);
assert.ok(readFileSync(join(framework, "dotnet.js")).length > 0);
for (const module of [/^Sunder\.Browser(?:\.[\w-]+)?\.wasm$/u, /^dotnet\.native(?:\.[\w-]+)?\.wasm$/u]) {
    const matches = files.filter(name => module.test(name));
    assert.equal(matches.length, 1, String(module));
    assert.deepEqual([...readFileSync(join(framework, matches[0])).subarray(0, 4)], [0, 97, 115, 109], matches[0]);
}
console.log("Browser shell: published bootstrap, presentation loader, PWA files and WebAssembly modules verified.");
