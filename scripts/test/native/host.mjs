// Recompute the per-language Host evidence on the collector from each runner's
// TRX. The generated packages all exercise the same declaration.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { selectScenario } from "../../test-oracles/ci-scenarios.mjs";
import { loadCoreTestModel } from "../../test-oracles/core-test-policy.mjs";
import { buildCoreTestEvidence, parseTrxReport } from "../../test-oracles/summarize-core-test-results.mjs";

const [root, ...rids] = process.argv.slice(2);
const model = loadCoreTestModel(undefined, undefined, "host");
const scenario = "native-template-host";
assert.ok(rids.length > 0 && new Set(rids).size === rids.length);
for (const rid of rids) {
  const operatingSystem = { win: "Windows", osx: "MacOS", linux: "Linux" }[rid.split("-")[0]];
  const tests = selectScenario(scenario, model.declarations, operatingSystem).tests;
  assert.equal(tests.length, 1);
  const project = tests[0].project;
  for (const language of ["rust", "c", "cpp"]) {
    const read = name => readFileSync(resolve(root, rid, "host", language, name), "utf8");
    const trx = `${project}.trx`;
    const report = parseTrxReport(read(trx), trx);
    const actual = buildCoreTestEvidence([report], model, {
      operatingSystem, allowPartial: true, requiredTests: [tests[0].id],
    });
    assert.deepEqual(actual.counts, { discovered: 1, executed: 1, passed: 1, failed: 0, skipped: 0 });
    assert.deepEqual(JSON.parse(read("core-test-evidence.json")), actual);
    const { status, signal, error, cleanupComplete } = JSON.parse(read(`diagnostics/${project}.process.json`));
    assert.deepEqual([status, signal, error, cleanupComplete], [0, null, null, true]);
  }
}
