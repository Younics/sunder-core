// Use the real authoring targets, workload and Chromium.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { copyFileSync, existsSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { runBrowserCheck } from "./run-browser-check.mjs";

const chrome = process.argv[2];
if (!chrome) throw new Error("Pass the path to a Chromium executable.");
const tasks = fileURLToPath(new URL("../../../languages/csharp/dotnet/packages/Sunder.Package.Build", import.meta.url));
const hash = data => createHash("sha256").update(data).digest("hex");
if (!process.argv.includes("--portable")) await check(false);
await check(true);

async function check(portable) {
const root = mkdtempSync(join(realpathSync(tmpdir()), "sunder-presentation-"));
const output = join(root, "bin", "Release", "net11.0");
const dev = join(output, "sunder-dev");
const stamp = randomUUID();
const workerAsset = "Worker resource " + randomUUID();
function build(target, ...args) {
    const rejection = args.at(-1) instanceof RegExp ? args.pop() : null;
    const run = () => execFileSync("dotnet", ["msbuild", "Example.csproj", `-t:${target}`, "-p:Configuration=Release",
        `-p:SunderTaskRoot=${tasks}`, `-p:SunderPackageBuildTaskShadowStamp=${stamp}`,
        `-p:SunderPackagePortable=${portable}`, "-nologo", "-warnaserror", ...args],
        // Reusable MSBuild nodes can keep the temporary task assemblies
        // locked on Windows, including in child builds of generated roles.
        { cwd: root, stdio: rejection ? "pipe" : "inherit", timeout: 900000, env: { ...process.env, MSBUILDDISABLENODEREUSE: "1" } });
    if (rejection) assert.throws(run, error => error.status === 1 && rejection.test(String(error.stdout)));
    else run();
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
    if (portable) {
        // A non-producer native job must work without publishing a presentation
        // or replacing the development aggregate with an incomplete package.
        build("BuildSunderPackageWorkerInput", "-restore", "-p:RuntimeIdentifier=linux-x64");
        const leaf = join(output, "sunder-targets/linux-x64");
        const qualification = join(leaf, "role-inputs.v1.json");
        const bytes = readFileSync(qualification);
        const worker = JSON.parse(bytes);
        assert.equal(worker.inputs.properties.AvaloniaUi, "true");
        assert(!worker.browserApp && !existsSync(join(leaf, "sunder-dev/ui")));
        assert(!existsSync(dev) && !existsSync(join(output, "sunder-roles/browser")));
        assert.deepEqual(worker.rolePlan.roles.map(role => role.role), ["worker"]);
        // The same native job may also run the managed view tests. The test
        // assembly must never enter or change the retained Worker bundle.
        const testInput = ["-p:RuntimeIdentifier=linux-x64", "-p:SunderPackageWorkerInputRid=linux-x64"];
        const result = join(output, "test-ui-reference.json");
        build("GetSunderPackageRoleReference", ...testInput, "-p:SunderPackageReferenceRole=ui",
            "-getTargetResult:GetSunderPackageRoleReference", `-getResultOutputFile:${result}`);
        const items = JSON.parse(readFileSync(result)).TargetResults.GetSunderPackageRoleReference.Items;
        assert.deepEqual(items.map(item => realpathSync(item.Identity)),
            [realpathSync(join(output, "sunder-roles/browser/linux-x64/Example.App.dll"))]);
        assert.deepEqual(readFileSync(qualification), bytes);
        assert(!existsSync(dev) && !existsSync(join(leaf, "sunder-dev/ui")));
        build("Build", "-p:RuntimeIdentifier=linux-x64", "-p:SunderPackageWorkerInputRid=osx-arm64", /package-authoring.rid-invalid/);
        build("BuildSunderPackageWorkerInput", ...testInput, /package-authoring.portable-invalid/);
        build("PackSunderPackage", ...testInput, /package-authoring.portable-invalid/);
        renameSync(leaf, join(output, "qualified-worker"));
    }
    build("PackSunderPackage", "-restore");
    const archive = hash(readFileSync(join(output, "Example.1.0.0.sunderpkg")));
    const targets = join(output, "sunder-targets");
    const inputs = ["osx-arm64", "linux-x64"].map((runtimeIdentifier, index) => {
        const path = runtimeIdentifier + "/role-inputs.v1.json";
        const bytes = readFileSync(join(targets, path));
        const sha256 = hash(bytes);
        assert.equal(readFileSync(join(targets, path + ".sha256"), "utf8").trim(), sha256);
        const evidence = JSON.parse(bytes);
        if (portable) {
            assert.equal(evidence.inputs.properties.AvaloniaUi, "true");
            assert.deepEqual(evidence.rolePlan.roles.map(role => role.role), ["worker"]);
            assert.equal(evidence.rolePlan.hasApp, false);
            assert.equal(!!evidence.browserApp, index === 0);
            assert.equal(evidence.files.some(row => row.path === "ui/objects.json"), index === 0);
            assert(!existsSync(join(output, "sunder-roles/app", runtimeIdentifier, "Example.App.dll")));
        } else assert.equal(evidence.inputs.properties.SunderPackageBrowser === "true", index === 0);
        return { runtimeIdentifier, path, sha256 };
    });
    const selection = join(targets, "selection.json");
    const repacked = join(output, "repacked.sunderpkg");
    if (portable) {
        // A no-build test reference must resolve the actual managed assembly
        // used for Wasm, even when the native App role does not exist.
        build("GetTargetPath", "-p:SunderPackageReferenceRole=ui", "-p:RuntimeIdentifier=osx-arm64",
            "-getTargetResult:GetTargetPath", `-getResultOutputFile:${join(output, "ui-reference.json")}`);
        const refs = JSON.parse(readFileSync(join(output, "ui-reference.json"), "utf8")).TargetResults.GetTargetPath.Items;
        assert.deepEqual(refs.map(item => realpathSync(item.Identity)),
            [realpathSync(join(output, "sunder-roles/browser/osx-arm64/Example.App.dll"))]);
        // Select an independently produced Worker in the real prebuilt Pack.
        rmSync(join(targets, inputs[1].runtimeIdentifier), { recursive: true });
        renameSync(join(output, "qualified-worker"), join(targets, inputs[1].runtimeIdentifier));
        const path = join(targets, inputs[1].path);
        inputs[1].sha256 = hash(readFileSync(path));
        assert.equal(readFileSync(path + ".sha256", "utf8").trim(), inputs[1].sha256);
    }
    writeFileSync(selection, JSON.stringify({ schemaVersion: 1, inputs }));
    build("PackSunderPackage", "-p:BuildProjectReferences=false", "-p:SunderPackageUsePrebuiltLeaves=true",
        `-p:SunderPackagePrebuiltRoleInputsFile=${selection}`, `-p:SunderPackageOutputPath=${repacked}`);
    assert.equal(hash(readFileSync(repacked)), archive);

    const manifest = JSON.parse(readFileSync(join(dev, "manifest/sunder-package.json")));
    assert.equal(manifest.manifestVersion, portable ? 3 : 2);
    assert.equal(manifest.targets.length, portable ? 2 : 5);
    const browser = portable ? manifest.ui : manifest.targets.find(t => t.role === "app" && t.rid === "browser-wasm");
    if (portable) {
        assert(manifest.targets.every(target => target.role === "runtime"));
        assert.equal(browser.protocol, "sunder.ui.v1");
        assert.deepEqual(browser.views.map(view => view.access.rpcMethods), [[], ["example.presentation.greeting:greeting:read"], [], []]);
        assert.deepEqual(manifest.usesContracts.map(use => [use.role, use.contractId, use.actions]),
            [["ui", "example.presentation.greeting", ["discover", "invoke"]]]);
        assert.deepEqual(browser.views.map(view => view.access.settings), [[], [], [], ["theme"]]);
        assert.deepEqual(browser.views.map(view => view.access.desktop), [undefined, undefined, undefined,
            {rpcMethods:["example.presentation.greeting:greeting:other"], settings:["endpoint"], callbackHandlers:["example.sign-in"]}]);
        assert(browser.requiredHostCapabilities.includes("callbacks.v1") &&
            manifest.targets.every(target => target.requiredHostCapabilities.includes("callbacks.v1")));
        assert.deepEqual(browser.links, [{fromPackage:"example.presentation", fromView:"example.presentation.home",
            toPackage:"example.presentation", toView:"example.presentation.other", parameters:["sessionId"]}]);
    } else assert.equal(browser.kind, "browser");
    assert.deepEqual(browser.views.map(v => [v.viewId, v.showInHotbar]), [
        ["example.presentation.home", true], ["example.presentation.other", true],
        ["example.presentation.picker", true], ["example.presentation.settings", false],
    ]);
    const prefix = "payload/app/browser-wasm/";
    const files = new Map([["/checks.js", readFileSync(new URL("presentation.js", import.meta.url))]]);
    const index = JSON.parse(readFileSync(join(dev, "manifest/content-index.json")));
    let rows = index.files.filter(file => file.path.startsWith(prefix));
    if (portable) {
        assert(!index.files.some(file => file.path.startsWith("payload/app/")));
        const bytes = readFileSync(join(dev, "ui/objects.json"));
        assert.equal(hash(bytes), browser.inventorySha256);
        const inventory = JSON.parse(bytes);
        assert.equal(inventory.entry, "avalonia.mjs");
        rows = inventory.files;
        const producer = join(targets, inputs[0].runtimeIdentifier, "sunder-dev");
        assert.deepEqual(readFileSync(join(producer, "ui/objects.json")), bytes);
        assert.equal(index.files.filter(file => file.path.startsWith("ui/objects/")).length,
            new Set(rows.map(file => file.sha256)).size);
    }
    for (const { path, sha256, size } of rows) {
        const relative = portable ? path : path.slice(prefix.length);
        assert(!relative.split("/").some(part => !part || part === "." || part === ".." || part.includes("\\")));
        assert(!/worker|\.pdb$/i.test(relative));
        const bytes = readFileSync(portable ? join(dev, "ui/objects", sha256) : resolve(dev, path));
        assert.equal(bytes.length, size);
        assert.equal(hash(bytes), sha256);
        for (const marker of [workerAsset, "Backend isolation marker", root, tasks]) {
            assert(!bytes.includes(marker) && !bytes.includes(marker, 0, "utf16le"), `Unexpected content in ${relative}`);
        }
        files.set("/package/" + relative, bytes);
    }
    if (portable) {
        assert(!files.has("/package/index.html") && !files.has("/package/presentation.js"));
        assert(!files.has("/package/sunder-view-links.v1.txt"));
        assert.deepEqual(files.get("/package/avalonia.mjs"), readFileSync(join(tasks, "Browser", "avalonia.mjs.in")));
    } else {
        assert(files.has("/package/index.html"));
        assert.equal(files.get("/package/sunder-view-links.v1.txt").toString(),
            "example.presentation:example.presentation.home:example.presentation:example.presentation.other:sessionId");
        files.set("/package/sunder-bridge-v2.mjs", readFileSync(join(tasks, "Browser", "avalonia.mjs.in")));
    }
    assert(files.has("/package/_content/Avalonia.Browser/storage.js"));
    const paths = [...files.keys()].filter(path => path.startsWith("/package/"));
    files.set("/paths.json", JSON.stringify(paths));
    const shell = new URL("../../../languages/csharp/dotnet/host/Sunder.Browser/wwwroot/", import.meta.url);
    files.set("/surface.js", readFileSync(new URL("surface.js", shell)));
    const frame = readFileSync(new URL("presentation.html", shell), "utf8");
    // Simulate file and folder selection and dismissal in the disposable frame. Keep the
    // packaged modules, the real loader, the opaque origin and the CSP intact.
    const picker = readFileSync(new URL("fixture/picker.js.in", import.meta.url), "utf8").replaceAll("\r\n", "\n");
    const pickerHash = createHash("sha256").update(picker).digest("base64");
    files.set("/presentation.html", frame.replace("script-src ", `script-src 'sha256-${pickerHash}' `)
        .replace("</body>", () => `<script type="module">${picker}</script></body>`));
    await runBrowserCheck(chrome, files, 120000);
    console.log(`Browser presentation V${manifest.manifestVersion}: source/prebuilt equality, isolation, startup, links, picker, draft handoff, rejection and shutdown passed.`);
} finally {
    rmSync(root, { recursive: true, force: true, maxRetries: 3 });
}
}
