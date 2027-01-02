import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFile, readdir } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "../../..");
const directory = resolve(root, ".github/workflows");
const owned = async name => (await readFile(resolve(root, name), "utf8")).replaceAll("\r\n", "\n");
const workflow = await owned(".github/workflows/sunder-sdk-release.yml");
const jobs = Object.fromEntries([...workflow.slice(workflow.indexOf("\njobs:\n")).matchAll(/\n  ([\w-]+):\n([\s\S]*?)(?=\n  [\w-]+:\n|$)/gu)]
  .map(([, name, definition]) => [name, definition]));

function dependencies(name) {
  const value = /^    needs: (.*)$/mu.exec(jobs[name])?.[1] ?? "";
  return value.replaceAll(/[\[\]]/gu, "").split(",").map(value => value.trim()).filter(Boolean);
}

function mayRun(name, needs) {
  const expression = /^    if: (.+(?:\n      .+)*)$/mu.exec(jobs[name])?.[1];
  const success = dependencies(name).every(name => needs[name]?.result === "success");
  if (expression === undefined) return success;
  if (!/\b(?:always|cancelled|success|failure)\(/u.test(expression) && !success) return false;
  const code = expression.replace(/^\$\{\{\s*|\s*\}\}$/gu, "").replaceAll(/needs\.([\w-]+)/gu, 'needs["$1"]');
  return new Function("needs", "always", "cancelled", `return (${code});`)(needs, () => true, () => false);
}

function state(outputs = {}) {
  const needs = Object.fromEntries(Object.keys(jobs).map(name => [name, { result: "skipped", outputs: {} }]));
  needs.select = { result: "success", outputs: { work: "false", selected_count: "0", nuget_count: "0", npm_count: "0", recover: "false",
    native_count: "0", native_build_count: "0", app_packages: "false", binary_packages: "false", ...outputs } };
  return needs;
}

function workflowStep(source, name) {
  const start = source.indexOf(`      - name: ${name}\n`);
  assert.ok(start >= 0, `Missing workflow step: ${name}`);
  const end = source.indexOf("\n      - ", start + 1);
  return source.slice(start, end < 0 ? undefined : end);
}

function shellBlocks(source) {
  const lines = source.split("\n");
  const blocks = [];
  for (let index = 0; index < lines.length; index++) {
    const match = /^( *)run:\s*\|[-+]?\s*$/u.exec(lines[index]);
    if (!match) continue;
    const indent = match[1].length;
    let start = index - 1;
    while (start >= 0 && !/^\s*- /u.test(lines[start])) start--;
    const shell = lines.slice(start, index).find(line => /^\s*shell:/u.test(line))?.trim().slice(7);
    let end = index + 1;
    while (end < lines.length && (!lines[end].trim() || /^ */u.exec(lines[end])[0].length > indent)) end++;
    const script = lines.slice(index + 1, end).map(line => line.slice(indent + 2)).join("\n")
      .replaceAll(/\$\{\{[\s\S]*?\}\}/gu, "GITHUB_EXPRESSION");
    if (shell !== "pwsh") blocks.push({ line: index + 1, script });
    index = end - 1;
  }
  return blocks;
}

test("one publisher retains its identity and uses pinned actions and valid Bash", async () => {
  assert.deepEqual((await readdir(directory)).filter(name => /\.ya?ml$/u.test(name)).sort(),
    ["sunder-hosted-retry.yml", "sunder-sdk-release.yml"]);
  assert.match(workflow, /^name: Release\n/u);
  assert.doesNotMatch(workflow, /uses: \.\/\.github\/workflows\/|workflow_call:|schedule:|tags:|dispatches|rerun-failed|--clobber|overwrite:\s*true/u);
  for (const { line, script } of shellBlocks(workflow)) {
    const result = spawnSync("python3", ["-B", resolve(root, "scripts/ci/bash_runtime.py"), "--run", "-n", "-s"], { input: script, encoding: "utf8" });
    assert.equal(result.status, 0, `line ${line}: ${result.stderr}`);
  }
  for (const [, action] of workflow.matchAll(/uses:\s+([^\s#]+)/gu)) {
    assert.match(action, /^(?:\.\/\.github\/actions\/[\w.-]+|[\w-]+\/[\w-]+@[a-f0-9]{40})$/u);
  }
  assert.match(workflow, /'release-main'/u);
  assert.match(workflow, /queue: \$\{\{ github.event_name == 'pull_request' && 'single' \|\| 'max' \}\}/u);
  assert.match(workflow, /cancel-in-progress: \$\{\{ github.event_name == 'pull_request' \}\}/u);
});

test("the retry observer runs trusted source without release authority", async () => {
  const retry = await owned(".github/workflows/sunder-hosted-retry.yml");
  assert.match(retry, /workflow_run:\s+workflows: \[Release\]\s+types: \[completed\]/u);
  assert.match(retry, /ref: \$\{\{ github.workflow_sha \}\}/u);
  assert.match(retry, /actions: write/u);
  assert.doesNotMatch(retry, /environment:|contents: write|id-token: write|secrets\.|schedule:/u);
  assert.match(jobs.validation, /name: sunder-test-summary-\$\{\{ github.run_attempt \}\}/u);
  assert.match(jobs.validation, /artifact-ids: \$\{\{ steps.report-artifacts.outputs.ids \}\}/u);
  assert.match(jobs.validation, /report\.py arrange-reports/u);
  for (const name of ["components", "platform", "native-consumers", "package-consumers"]) {
    assert.match(jobs[name], /name: sunder-\$\{\{ job\.status == 'success' && 'results' \|\| 'diagnostics' \}\}-selected-[^\n]+-attempt-\$\{\{ github.run_attempt \}\}/u);
  }
  assert.match(jobs["publish-native"], /artifact-ids: \$\{\{ steps.native-artifacts.outputs.ids \}\}/u);
  assert.doesNotMatch(jobs["publish-native"], /pattern:/u);
});

test("selection is toolchain-free and PR checks never receive a write-capable job", () => {
  assert.match(jobs.select, /github.ref == 'refs\/heads\/main'/u);
  assert.match(jobs.select, /github.repository == 'Younics\/sunder-core'/u);
  assert.match(jobs.select, /contents: write/u);
  assert.match(jobs["select-checks"], /contents: read/u);
  assert.doesNotMatch(jobs["select-checks"], /contents: write|GH_TOKEN:|environment:|secrets\.|id-token:/u);
  for (const name of ["select", "select-checks"]) {
    assert.match(jobs[name], /select_releases.py select/u);
    assert.doesNotMatch(jobs[name], /setup-dotnet|setup-node|\.github\/actions\/setup|npm (?:ci|install|pack)|dotnet (?:restore|build|test)/u);
  }
  for (const name of ["components", "platform", "native-consumers", "package-consumers", "sdk-inputs", "sdk-build", "sdk-platform", "validation"]) {
    assert.match(jobs[name], /contents: read/u);
    assert.doesNotMatch(jobs[name], /contents: write|environment:|secrets\.|id-token:/u);
  }
});

test("native tools cross a protected signing job and return to unprivileged native consumers", () => {
  const build = jobs["sdk-build"], signing = jobs["sign-sdk"], consumers = jobs["sdk-platform"];
  assert.match(build, /&sdk-cmake[\s\S]+install --yes cmake ninja-build[\s\S]+native_sdk\.py build/u);
  assert.match(consumers, /\*sdk-cmake[\s\S]+native_sdk\.py consumers/u);
  assert.match(signing, /environment: sunder-app-signing/u);
  assert.doesNotMatch(signing, /contents: write|native_sdk\.py (?:consumers|build|host)|sunder-native(?:\.exe)? --version|npm ci|cargo (?:build|install)|dotnet (?:build|publish)/u);
  assert.ok(signing.indexOf("native_sdk.py sign-input") < signing.indexOf("Azure login"));
  assert.ok(signing.indexOf("native_sdk.py sign-input") < signing.indexOf("Configure Apple signing"));
  assert.ok(signing.indexOf("native_sdk.py sign-output") < signing.indexOf("notarytool submit"));
  assert.ok(signing.indexOf("notarytool submit") < signing.indexOf("actions/upload-artifact"));
  assert.match(signing, /jq -e '\.status == "Accepted"'/u);
  assert.match(signing, /codesign --force --options runtime --timestamp[\s\S]+--identifier com\.younics\.sunder\.native[\s\S]+--entitlements scripts\/release\/macos\/native-tool\.entitlements\.plist/u);
  assert.ok(signing.includes('grep -Fx "TeamIdentifier=$APPLE_TEAM_ID"'));
  assert.match(signing, /sign-native-tool.ps1 artifacts\/native-sdk\/sunder-native.exe/u);
  assert.equal(signing.match(/steps\.verified\.outputs\.unsigned/gu)?.length, 2);
  assert.ok(signing.includes("SDK_SIGNED_EXECUTABLE_SHA256: ${{ steps.win.outputs.signed || steps.mac.outputs.signed }}"));
  for (const rid of ["win-x64", "win-arm64", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64"]) {
    assert.ok(build.includes(`${rid}: \${{ steps.build.outputs.${rid} }}`));
    assert.equal(signing.includes(`${rid}: \${{ steps.pack.outputs.${rid} }}`), !rid.startsWith("linux-"));
  }
  for (const job of [signing, consumers]) assert.ok(job.includes("SDK_BUILD_SHA256: ${{ needs.sdk-build.outputs[matrix.rid] }}"));
  assert.ok(consumers.includes("SDK_SIGNED_SHA256: ${{ needs.sign-sdk.outputs[matrix.rid] }}"));
  assert.ok(jobs.validation.includes("SDK_SIGNATURES: ${{ toJSON(needs.sign-sdk.outputs) }}"));
  const needs = state({ work: "true", sign_tool: "true" });
  needs.preflight = { result: "success", outputs: { native_sdk: "true", sign_tool: "true" } };
  assert.equal(mayRun("sdk-inputs", needs), true);
  needs["sdk-inputs"].result = "success";
  assert.equal(mayRun("sdk-build", needs), true);
  needs["sdk-build"].result = "success";
  assert.equal(mayRun("sign-sdk", needs), true);
  for (const result of ["success", "failure", "cancelled", "skipped"]) {
    needs["sign-sdk"].result = result;
    assert.equal(mayRun("sdk-platform", needs), result === "success");
  }
  needs.select.result = "skipped";
  needs.preflight.outputs.sign_tool = "";
  assert.equal(mayRun("sign-sdk", needs), false);
  assert.equal(mayRun("sdk-platform", needs), true);
  needs["sdk-build"].result = "failure";
  assert.equal(mayRun("sdk-platform", needs), false);
});

test("native SDK publication waits for all selected releases and confines Rust credentials to exact uploads", () => {
  const publisher = jobs["publish-sdk"];
  const needs = state({ work: "true", sdk_publication: "true", selected_count: "1", native_count: "1" });
  for (const name of dependencies("publish-sdk")) needs[name].result = "success";
  assert.equal(mayRun("publish-sdk", needs), true);
  for (const name of dependencies("publish-sdk")) {
    for (const result of ["skipped", "failure", "cancelled"]) {
      needs[name].result = result;
      assert.equal(mayRun("publish-sdk", needs), false, `${name}: ${result}`);
    }
    needs[name].result = "success";
  }
  const recovered = state({ sdk_publication: "true", sdk_recover: "true" });
  assert.equal(mayRun("publish-sdk", recovered), true);
  recovered.select.outputs.sdk_recover = "false";
  assert.equal(mayRun("publish-sdk", recovered), false);
  assert.match(publisher, /environment: sunder-core-release/u);
  assert.match(publisher, /attestations: write/u);
  assert.match(publisher, /subject-checksums: artifacts\/native-sdk\/subjects.txt/u);
  assert.match(publisher, /name: sunder-tested-native-sdk-\$\{\{ needs.validation.outputs.qualification \}\}/u);
  assert.doesNotMatch(publisher, /cargo (?:package|publish|build|install)|native_sdk\.py |npm (?:ci|install)|dotnet (?:build|publish)|--clobber/u);
  const bootstrap = workflowStep(publisher, "Bootstrap sunder-sdk once");
  const trusted = workflowStep(publisher, "Publish the retained crate");
  assert.match(bootstrap, /outputs.credential == 'bootstrap' && github.event_name == 'workflow_dispatch' && inputs.scope == 'native-sdk'/u);
  assert.match(bootstrap, /secrets\.CRATES_IO_BOOTSTRAP_TOKEN/u);
  assert.match(trusted, /outputs.credential == 'trusted'/u);
  assert.match(trusted, /steps\.rust-login\.outputs\.token/u);
  for (const step of [bootstrap, trusted]) {
    assert.match(step, /native_sdk_release\.py publish/u);
    assert.doesNotMatch(step, /GH_TOKEN|actions\/checkout|uses:/u);
  }
  assert.doesNotMatch(workflow.replace(bootstrap, "").replace(trusted, ""), /CARGO_REGISTRY_TOKEN|CRATES_IO_BOOTSTRAP_TOKEN|rust-login\.outputs\.token/u);
  const order = ["py prepare", "actions/attest-build-provenance@", "py stage", "py recover", "py authorize", bootstrap,
    "rust-lang/crates-io-auth-action@", trusted, "py finalize"];
  const positions = order.map(step => publisher.indexOf(step));
  assert.ok(positions.every((p, index) => p >= 0 && (!index || p > positions[index - 1])), positions.join(", "));
});

test("portable App and .NET jobs qualify the Browser without configuring a deployment", () => {
  const tools = workflowStep(jobs.components, "Install Browser build tools");
  const checks = workflowStep(jobs.components, "Test Browser shell or package presentation");
  for (const step of [tools, checks]) {
    assert.match(step, /if: matrix.scope == 'app' \|\| matrix.scope == 'dotnet'/u);
    assert.doesNotMatch(step, /continue-on-error|SunderCompanionOriginFile|--no-sandbox/u);
  }
  assert.match(tools, /dotnet workload install wasm-tools --skip-manifest-update/u);
  assert.match(checks, /core_ci.py browser --scope "\$CI_COMPONENT"/u);
  assert.match(checks, /--work artifacts\/desktop/u);
  const retain = workflowStep(jobs.components, "Retain the checked Desktop client");
  assert.match(retain, /if: matrix.scope == 'app'/u);
  assert.match(retain, /name: sunder-desktop-\$\{\{ steps.browser_test.outputs.desktop \}\}/u);
  assert.match(jobs.components, /desktop: \$\{\{ steps.browser_test.outputs.desktop \}\}/u);
  for (const job of ["native-consumers", "package-app"]) {
    assert.ok(dependencies(job).includes("components"));
    const fetch = workflowStep(jobs[job], "Download the checked Desktop client");
    assert.match(fetch, /name: sunder-desktop-\$\{\{ needs.components.outputs.desktop \}\}/u);
    assert.match(fetch, /path: artifacts\/desktop/u);
    assert.match(jobs[job], /SUNDER_DESKTOP_ID: \$\{\{ needs.components.outputs.desktop \}\}/u);
  }
  const signed = jobs["package-app"];
  const download = workflowStep(signed, "Download the checked Desktop client");
  const verify = workflowStep(signed, "Verify the Desktop client before signing setup");
  for (const step of [download, verify]) {
    assert.match(step, /if: steps.retained.outputs.reuse != 'true'/u);
    assert.doesNotMatch(step, /continue-on-error/u);
  }
  assert.match(verify, /app-desktop\.ps1 -Root artifacts\/desktop/u);
  assert.ok(signed.indexOf(download) < signed.indexOf(verify));
  assert.ok(signed.indexOf(verify) < signed.indexOf("Azure login for Windows signing"));
  assert.ok(signed.indexOf(verify) < signed.indexOf("Configure Apple signing and notarization"));
  assert.ok(jobs.components.indexOf(tools) < jobs.components.indexOf(checks));
  assert.ok(jobs.components.indexOf(checks) < jobs.components.indexOf("core_ci.py pack"));
  const templateTools = workflowStep(jobs.platform, "Prepare the portable Avalonia template compiler");
  assert.match(templateTools, /if: matrix.scope == 'dotnet' && matrix.partition == 'main'\s+run: dotnet workload install wasm-tools --skip-manifest-update/u);
  assert.doesNotMatch(templateTools, /continue-on-error|SunderCompanionOriginFile/u);
  assert.ok(jobs.platform.indexOf(templateTools) < jobs.platform.indexOf("core_ci.py platform"));
  assert.doesNotMatch(jobs.platform.replace(templateTools, "") + jobs["native-consumers"], /wasm-tools/u);
});

test("no-op pushes stop after selection and failed selection cannot start validation", () => {
  const needs = state();
  for (const name of Object.keys(jobs).filter(name => !["select", "select-checks"].includes(name))) {
    assert.equal(mayRun(name, needs), false, name);
  }
  needs.select.outputs.work = "true";
  needs.select.result = "failure";
  assert.equal(mayRun("preflight", needs), false);
  assert.equal(mayRun("summary", needs), true);
});

test("selected checks cross the skipped entry job and stop at failed prerequisites", () => {
  for (const entry of ["select", "select-checks"]) {
    const needs = state();
    needs.select.result = "skipped";
    needs[entry] = { result: "success", outputs: { work: "true" } };
    assert.equal(mayRun("preflight", needs), true);
    needs.preflight = { result: "success", outputs: { platform_tests: "true", consumer_tests: "true", scenario_tests: "true" } };
    for (const name of ["components", "platform", "native-consumers", "package-consumers"]) {
      assert.match(jobs[name], /if: \$\{\{ !cancelled\(\)/u);
      needs.components.result = "success";
      needs.platform.result = "success";
      assert.equal(mayRun(name, needs), true);
      for (const dependency of dependencies(name)) {
        const broken = structuredClone(needs);
        broken[dependency].result = "skipped";
        assert.equal(mayRun(name, broken), false, `${name}: ${dependency}`);
      }
    }
  }
});

test("native promotion and SDK staging both wait for every selected native build", () => {
  for (const [app, binary] of [[true, false], [false, true], [true, true]]) {
    const count = String(Number(app) + Number(binary));
    const needs = state({ work: "true", native_count: count, native_build_count: count,
      app_packages: String(app), binary_packages: String(binary) });
    needs.validation.result = "success";
    needs.components.result = "success";
    const builds = ["prepare-native"];
    if (binary) builds.push("package-native");
    if (app) builds.push("package-app");
    for (const name of builds) {
      assert.equal(mayRun(name, needs), true, name);
      needs[name].result = "success";
    }
    assert.equal(mayRun("publish-native", needs), true);
    assert.equal(mayRun("stage", needs), false);
    Object.assign(needs.select.outputs, { selected_count: "2", npm_count: "1", nuget_count: "1" });
    for (const gate of ["stage", "publish-native"]) {
      assert.equal(mayRun(gate, needs), true, gate);
      for (const job of ["validation", ...builds]) {
        for (const result of ["failure", "cancelled", "skipped", "abandoned"]) {
          const broken = structuredClone(needs);
          broken[job].result = result;
          assert.equal(mayRun(gate, broken), false, `${gate} after ${job}: ${result}`);
        }
        assert.ok(dependencies(gate).includes(job), `${gate} must wait for ${job}`);
      }
    }
  }
});

test("single-registry publication skips only unselected uploads and failed validation blocks staging", () => {
  for (const registry of ["npm", "nuget"]) {
    const needs = state({ work: "true", selected_count: "1", [`${registry}_count`]: "1" });
    needs.validation.result = "success";
    assert.equal(mayRun("stage", needs), true);
    needs.stage.result = "success";
    assert.equal(mayRun(`publish-${registry}`, needs), true);
    const other = registry === "npm" ? "nuget" : "npm";
    assert.equal(mayRun(`publish-${other}`, needs), false);
    for (const result of ["success", "failure", "cancelled", "skipped"]) {
      needs[`publish-${registry}`].result = result;
      assert.equal(mayRun("finalize", needs), result === "success");
    }
    needs.validation.result = "failure";
    assert.equal(mayRun("stage", needs), false);
  }
  const mixed = state({ work: "true", selected_count: "2", npm_count: "1", nuget_count: "1" });
  mixed.stage.result = "success";
  assert.equal(mayRun("publish-nuget", mixed), false);
  mixed["publish-npm"].result = "success";
  assert.equal(mayRun("publish-nuget", mixed), true);
});

test("retained-only recovery skips builds but still requires successful selected checks", () => {
  const needs = state({ selected_count: "1", nuget_count: "1", recover: "true", native_count: "1" });
  assert.equal(mayRun("stage", needs), true);
  assert.equal(mayRun("publish-native", needs), true);
  assert.equal(mayRun("prepare-native", needs), false);
  needs.select.outputs.work = "true";
  for (const result of ["failure", "cancelled", "skipped", "success"]) {
    needs.validation.result = result;
    assert.equal(mayRun("stage", needs), result === "success");
    assert.equal(mayRun("publish-native", needs), result === "success");
  }
});

test("SDK publication consumes tested archives and scopes registry credentials to uploads", () => {
  assert.match(jobs.components, /core_ci.py pack --scope/u);
  assert.ok(jobs.components.indexOf("core_ci.py pack") > jobs.components.indexOf("core_ci.py test"));
  assert.match(jobs["package-consumers"], /pattern: sunder-candidate-\*/u);
  assert.ok(jobs["package-consumers"].indexOf("core_ci.py template-consumers") < jobs["package-consumers"].indexOf("name: sunder-tested-sdk"));
  assert.match(jobs.stage, /name: sunder-tested-sdk/u);
  assert.match(jobs.stage, /sdk_release.py stage --directory artifacts\/retained-packages/u);
  assert.doesNotMatch(workflow, /\b(?:dotnet (?:pack|publish)|npm pack)\b/u);
  assert.match(jobs["publish-npm"], /NODE_AUTH_TOKEN: \$\{\{ secrets.NPM_TOKEN \}\}/u);
  assert.match(jobs["publish-nuget"], /uses: NuGet\/login@[a-f0-9]{40}/u);
  assert.match(jobs["publish-nuget"], /NUGET_API_KEY: \$\{\{ steps.nuget-login.outputs.NUGET_API_KEY \}\}/u);
  const download = jobs["publish-nuget"].indexOf("sdk_release.py download");
  const login = jobs["publish-nuget"].indexOf("uses: NuGet/login@");
  const publish = jobs["publish-nuget"].indexOf("sdk_release.py nuget");
  assert.ok(download >= 0 && login > download && publish > login);
  assert.doesNotMatch(jobs["publish-nuget"].slice(login, publish), /sdk_release.py download|dotnet (?:build|pack)|npm (?:install|pack)/u);
  assert.equal([...workflow.matchAll(/secrets.NPM_TOKEN\b/gu)].length, 1);
  assert.doesNotMatch(workflow, /secrets.NUGET_API_KEY|NPM_DIST_TAG_TOKEN/u);
  assert.doesNotMatch(jobs.finalize, /id-token: write|secrets\.|NODE_AUTH_TOKEN|setup-dotnet/u);
  for (const name of ["select", "stage", "publish-npm", "publish-nuget", "finalize", "publish-native"]) {
    assert.match(jobs[name], /fetch-depth: 0/u, name);
  }
  for (const [, directory] of workflow.matchAll(/(?:sdk_release|github_release|native_release).py [^\n]+--directory ([^\s]+)/gu)) {
    assert.equal(spawnSync("git", ["check-ignore", "-q", "--no-index", `${directory}/archive.zip`], { cwd: root }).status, 0);
  }
});

test("native validation preserves all partitions, vendor runtimes and the six-runner budget", async () => {
  assert.deepEqual(dependencies("platform"), ["preflight"]);
  assert.deepEqual(dependencies("package-consumers"), ["preflight", "components"]);
  for (const name of ["platform", "components", "native-consumers", "package-consumers"]) {
    assert.ok(dependencies("validation").includes(name), `Missing validation prerequisite: ${name}`);
  }
  assert.deepEqual(dependencies("native-consumers"), ["preflight", "platform", "components"]);
  for (const name of ["platform", "native-consumers", "package-native", "package-app"]) assert.match(jobs[name], /max-parallel: 6/u);
  assert.match(jobs.platform, /--partition "\$NATIVE_PARTITION"/u);
  assert.match(jobs["native-consumers"], /core_ci.py official --scope[^\n]+--rid/u);
  assert.match(jobs["native-consumers"], /core_ci.py packaging --scope app/u);
  const preflight = jobs.platform.indexOf("Verify owned test process cleanup");
  assert.ok(preflight < jobs.platform.indexOf("actions/setup-dotnet@"));
  assert.ok(preflight < jobs.platform.indexOf("Build and test selected native component"));
  assert.match(jobs.platform, /owned-test-process.test.mjs/u);
  const keystore = workflowStep(jobs.platform, "Install Linux Secret Service prerequisites");
  assert.match(keystore, /runner.os == 'Linux' && matrix.scope == 'host' && matrix.partition == 'main'/u);
  assert.match(keystore, /apt-get -o Acquire::Retries=2 install --yes dbus gnome-keyring libsecret-tools libglib2.0-bin/u);
  assert.ok(jobs.platform.indexOf(keystore) < jobs.platform.indexOf("Build and test selected native component"));
  const browser = workflowStep(jobs.platform, "Install Linux App browser prerequisites");
  assert.match(browser, /runner.os == 'Linux' && matrix.scope == 'app' && matrix.partition == 'main'/u);
  assert.match(browser, /libwebkit2gtk-4\.1-0/u);
  assert.match(browser, /dbus xvfb xauth/u);
  assert.ok(jobs.platform.indexOf(browser) < jobs.platform.indexOf("Build and test selected native component"));
  const smoke = await owned("scripts/test/release/smoke-app-packaging.sh");
  assert.match(smoke, /--strict-release/u);
  assert.match(smoke, /SunderDesktopShellRoot[\s\S]+app-desktop\.ps1[\s\S]+-Assembly/u);
  assert.match(smoke, /create-sunder-dmg.sh/u);
  const diagnostics = workflowStep(jobs.platform, "Retain process preflight diagnostics");
  assert.match(diagnostics, /continue-on-error: true/u);
  assert.doesNotMatch(jobs.platform.replace(diagnostics, "") + jobs["native-consumers"],
    /continue-on-error|--allow-missing|--allow-empty/u);
});

test("native packaging reserves its original run and retries reuse its verified platform bytes", () => {
  assert.deepEqual(dependencies("prepare-native"), ["select", "validation"]);
  assert.match(jobs["prepare-native"], /native_release.py reserve/u);
  for (const name of ["package-native", "package-app"]) {
    const definition = jobs[name];
    assert.match(definition, /native_release.py retained/u);
    assert.match(definition, /native_release.py check/u);
    assert.ok(definition.indexOf("native_release.py retained") < definition.indexOf("Verify evaluated"));
    assert.match(definition, /retention-days: 90/u);
  }
  assert.match(jobs["publish-native"], /native_release.py download/u);
  assert.match(jobs["publish-native"], /github_release.py stage "\$RELEASE_TAG"/u);
  assert.match(jobs["publish-native"], /github_release.py finalize "\$RELEASE_TAG"/u);
  assert.match(jobs["publish-native"], /environment: sunder-github-release-promotion/u);
  assert.doesNotMatch(jobs["publish-native"], /GITHUB_REF_NAME|GITHUB_REF:/u);
});

test("failed and cancelled execution retains diagnostics and selection-driven audits do not rebuild", async () => {
  const retain = await owned(".github/actions/retain-test-report/action.yml");
  assert.equal((retain.match(/uses: actions\/upload-artifact@[a-f0-9]{40}/gu) ?? []).length, 2);
  assert.equal((retain.match(/if-no-files-found: error/gu) ?? []).length, 2);
  assert.equal((retain.match(/retention-days: 14/gu) ?? []).length, 2);
  assert.match(retain, /!cancelled\(\) && steps\.lookup\.outcome == 'success' && steps\.lookup\.outputs\.artifact_id == ''/u);
  assert.match(retain, /!cancelled\(\) && steps\.retry\.outcome == 'failure'/u);
  assert.equal((retain.match(/--allow-absent/gu) ?? []).length, 1);
  assert.doesNotMatch(retain, /overwrite:|dotnet test|actions: write/u);
  for (const job of ["components", "platform", "native-consumers", "package-consumers"]) {
    assert.match(jobs[job], /actions: read/u);
    assert.match(jobs[job], /uses: \.\/\.github\/actions\/retain-test-report\n +with:\n +name: sunder-.*'results' \|\| 'diagnostics'.*-attempt-/u);
  }
  for (const [name, identity] of [["Retain process preflight diagnostics", "process_preflight"], ["Retain platform test results", "platform_tests"]]) {
    const block = workflowStep(jobs.platform, name);
    const condition = /\n\s+if: ([^\n]+)/u.exec(block)[1];
    const shouldRun = new Function("always", "steps", `return (${condition});`);
    for (const outcome of ["success", "failure", "cancelled", "skipped", ""]) {
      assert.equal(shouldRun(() => true, { [identity]: { outcome } }), ["success", "failure", "cancelled"].includes(outcome));
    }
    if (identity === "process_preflight") assert.match(block, /if-no-files-found: error/u);
  }
  for (const [job, name] of [["components", "Retain component reports"], ["package-consumers", "Retain consumer reports"]]) {
    assert.match(workflowStep(jobs[job], name), /if: always\(\)/u);
  }
  assert.match(jobs.validation, /--selection artifacts\/validation-selection.json --aggregate --component-layout/u);
  assert.match(jobs.validation, /SUNDER_CI_JOB_RESULTS: \$\{\{ toJSON\(needs\) \}\}/u);
  assert.doesNotMatch(jobs.validation, /dotnet (?:build|test)|npm (?:ci|run)|run-.*tests/u);
  assert.match(jobs.validation, /core-test-summary.json/u);
});

test("strict App packaging retains signing notarization mounted-DMG inspection and Full-only feeds", async () => {
  const source = jobs["package-app"];
  assert.match(source, /environment: sunder-app-signing/u);
  assert.match(source, /-StrictRelease/u);
  assert.match(source, /configure-windows-signing.ps1/u);
  const signing = await owned("scripts/release/configure-windows-signing.ps1");
  const settings = /foreach \(\$name in @\(([^)]+)\)\)/u.exec(signing)?.[1] ?? "";
  assert.deepEqual([...settings.matchAll(/'([^']+)'/gu)].map(match => match[1]), [
    "AZURE_TRUSTED_SIGNING_ENDPOINT", "AZURE_TRUSTED_SIGNING_ACCOUNT_NAME", "AZURE_TRUSTED_SIGNING_CERTIFICATE_PROFILE_NAME",
  ]);
  assert.doesNotMatch(signing, /WINDOWS_PUBLISHER_SUBJECT/u);
  assert.match(source, /-WindowsPublisherSubject \$env:WINDOWS_PUBLISHER_SUBJECT/u);
  assert.match(source, /-WindowsSignParams "[^\n]+\/dlib [^\n]+\/dmdf/u);
  for (const name of ["Package Sunder for Windows", "Package Sunder for Unix", "Inspect the signed and notarized mounted DMG"]) {
    assert.match(workflowStep(source, name), /steps.retained.outputs.reuse != 'true'/u);
  }
  const dmg = await owned("scripts/release/macos/verify-sunder-dmg.sh");
  assert.match(dmg, /codesign --verify --deep --strict/u);
  assert.match(dmg, /stapler validate/u);
  assert.match(dmg, /dmg_image.py" attach/u);
  assert.match(dmg, /dmg_image.py" detach/u);
  assert.doesNotMatch(dmg, /hdiutil detach.*\|\| true/u);
  const feeds = await owned("scripts/release/generate-app-feeds.py");
  assert.match(jobs["publish-native"], /generate-app-feeds.py/u);
  assert.match(feeds, /"vpk", "upload", "local"/u);
  assert.doesNotMatch(feeds, /"upload", "github"/u);
  const shell = await owned("scripts/release/package-sunder.sh");
  const powershell = await owned("scripts/release/package-sunder.ps1");
  const verify = workflowStep(source, "Verify the Desktop client before signing setup");
  assert.match(verify, /steps.retained.outputs.reuse != 'true'/u);
  assert.ok(source.indexOf(verify) < source.indexOf("Azure login"));
  for (const script of [shell, powershell]) {
    assert.match(script, /SunderDesktopShellRoot=[^\n]+[\s\S]+app-desktop\.ps1[^\n]+-Assembly [^\n]+RuntimeHost\/Sunder.Host.Supervisor\.dll/u);
  }
  assert.match(powershell, /Get-AuthenticodeSignature[\s\S]+System.Management.Automation.SignatureStatus\]::Valid/u);
  assert.match(powershell, /SignerCertificate.Subject -cne \$WindowsPublisherSubject/u);
  const central = await owned("languages/csharp/dotnet/Directory.Packages.props");
  const version = /Include="Velopack" Version="([^"]+)"/u.exec(central)[1];
  const versions = JSON.parse(spawnSync("python3", ["-B", "scripts/ci/metadata.py", "toolchains", "--packaging"], { cwd: root, encoding: "utf8" }).stdout);
  assert.equal(versions.velopack, version);
  assert.match(await owned("scripts/release/install-velopack.ps1"), /vpk --version \$versions.velopack --allow-roll-forward/u);
  assert.doesNotMatch(await owned(".github/actions/setup/action.yml"), /dotnet-version:|DOTNET_ROLL_FORWARD/u);
  for (const script of [shell, powershell]) assert.equal(/dotnet tool install --global vpk --version ([\d.]+) --allow-roll-forward/u.exec(script)?.[1], version);
  assert.match(shell, /strict_delta_packages[\s\S]+history-dependent delta/u);
  assert.match(powershell, /strictDeltaPackages[\s\S]+history-dependent delta/u);
});
