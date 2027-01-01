// Use the real authoring targets, workload and Chromium.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { copyFileSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { runBrowserCheck } from "./run-browser-check.mjs";

const chrome = process.argv[2];
if (!chrome) throw new Error("Pass the path to a Chromium executable.");
const tasks = fileURLToPath(new URL("../../../languages/csharp/dotnet/packages/Sunder.Package.Build", import.meta.url));
const hash = data => createHash("sha256").update(data).digest("hex");
const root = mkdtempSync(join(realpathSync(tmpdir()), "sunder-presentation-"));
const output = join(root, "bin", "Release", "net11.0");
const dev = join(output, "sunder-dev");
const stamp = randomUUID();
const workerAsset = "Worker resource " + randomUUID();
function pack(...args) {
    execFileSync("dotnet", ["msbuild", "Example.csproj", "-t:PackSunderPackage", "-p:Configuration=Release",
        `-p:SunderTaskRoot=${tasks}`, `-p:SunderPackageBuildTaskShadowStamp=${stamp}`, "-nologo", "-warnaserror", ...args],
        // Reusable MSBuild nodes can keep the temporary task assemblies
        // locked on Windows, including in child builds of generated roles.
        { cwd: root, stdio: "inherit", timeout: 900000, env: { ...process.env, MSBUILDDISABLENODEREUSE: "1" } });
}

try {
    // The disposable project is outside the checkout. Keep its SDK selection
    // identical to the Release build even on runners with multiple SDKs.
    copyFileSync(new URL("../../../global.json", import.meta.url), join(root, "global.json"));
    for (const name of ["Example.csproj", "Example.cs", "MainView.axaml"]) {
        copyFileSync(new URL(`fixture/${name}.in`, import.meta.url), join(root, name));
    }
    writeFileSync(join(root, "greeting.txt"), "Shared Avalonia view");
    writeFileSync(join(root, "worker.txt"), workerAsset);
    writeFileSync(join(root, "sunder-contracts.lock.json"), JSON.stringify({
        lockVersion: 1, packageArtifacts: {}, packageImports: {}, providerImports: {}, platformImports: {},
    }, null, 2) + "\n");
    pack("-restore");
    const archive = hash(readFileSync(join(output, "Example.1.0.0.sunderpkg")));
    const targets = join(output, "sunder-targets");
    const inputs = ["osx-arm64", "linux-x64"].map((runtimeIdentifier, index) => {
        const path = runtimeIdentifier + "/role-inputs.v1.json";
        const bytes = readFileSync(join(targets, path));
        const sha256 = hash(bytes);
        assert.equal(readFileSync(join(targets, path + ".sha256"), "utf8").trim(), sha256);
        assert.equal(JSON.parse(bytes).inputs.properties.SunderPackageBrowser === "true", index === 0);
        return { runtimeIdentifier, path, sha256 };
    });
    const selection = join(targets, "selection.json");
    writeFileSync(selection, JSON.stringify({ schemaVersion: 1, inputs }));
    const repacked = join(output, "repacked.sunderpkg");
    pack("-p:BuildProjectReferences=false", "-p:SunderPackageUsePrebuiltLeaves=true",
        `-p:SunderPackagePrebuiltRoleInputsFile=${selection}`, `-p:SunderPackageOutputPath=${repacked}`);
    assert.equal(hash(readFileSync(repacked)), archive);

    const manifest = JSON.parse(readFileSync(join(dev, "manifest/sunder-package.json")));
    assert.equal(manifest.manifestVersion, 2);
    assert.equal(manifest.targets.length, 5);
    const browser = manifest.targets.find(t => t.role === "app" && t.rid === "browser-wasm");
    assert.equal(browser.kind, "browser");
    assert.deepEqual(browser.views.map(v => [v.viewId, v.showInHotbar]), [
        ["example.presentation.home", true], ["example.presentation.other", true],
        ["example.presentation.picker", true], ["example.presentation.settings", false],
    ]);
    const prefix = "payload/app/browser-wasm/";
    const files = new Map([["/checks.js", readFileSync(new URL("presentation.js", import.meta.url))]]);
    const index = JSON.parse(readFileSync(join(dev, "manifest/content-index.json")));
    for (const { path, sha256, size } of index.files.filter(file => file.path.startsWith(prefix))) {
        const relative = path.slice(prefix.length);
        assert(!relative.split("/").some(part => !part || part === "." || part === ".." || part.includes("\\")));
        assert(!/worker|\.pdb$/i.test(relative));
        const bytes = readFileSync(resolve(dev, path));
        assert.equal(bytes.length, size);
        assert.equal(hash(bytes), sha256);
        for (const marker of [workerAsset, "Backend isolation marker", root, tasks]) {
            assert(!bytes.includes(marker) && !bytes.includes(marker, 0, "utf16le"), `Unexpected content in ${relative}`);
        }
        files.set("/package/" + relative, bytes);
    }
    assert(files.has("/package/index.html"));
    assert.equal(files.get("/package/sunder-view-links.v1.txt").toString(),
        "example.presentation:example.presentation.home:example.presentation:example.presentation.other:sessionId");
    assert(files.has("/package/_content/Avalonia.Browser/storage.js"));
    files.set("/package/sunder-bridge-v2.mjs", readFileSync(join(tasks, "Browser", "avalonia.mjs.in")));
    const paths = [...files.keys()].filter(path => path.startsWith("/package/"));
    files.set("/paths.json", JSON.stringify(paths));
    const shell = new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/", import.meta.url);
    files.set("/surface.js", readFileSync(new URL("surface.js", shell)));
    const frame = readFileSync(new URL("presentation.html", shell), "utf8");
    // Simulate the user's two decisions in the disposable frame. Keep the
    // packaged modules, the real loader, the opaque origin and the CSP intact.
    const picker = readFileSync(new URL("fixture/picker.js.in", import.meta.url), "utf8").replaceAll("\r\n", "\n");
    const pickerHash = createHash("sha256").update(picker).digest("base64");
    files.set("/presentation.html", frame.replace("script-src ", `script-src 'sha256-${pickerHash}' `)
        .replace("</body>", () => `<script type="module">${picker}</script></body>`));
    await runBrowserCheck(chrome, files, 120000);
    console.log("Browser presentation: source/prebuilt equality, isolation, startup, links, picker, draft handoff, rejection and shutdown passed.");
} finally {
    rmSync(root, { recursive: true, force: true, maxRetries: 3 });
}
