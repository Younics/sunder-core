import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const repositoryRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../..");

export function ciScenarios(components, profile, root = repositoryRoot) {
  const scenarios = JSON.parse(readFileSync(resolve(root, "eng/test-oracles/ci-scenarios.json"), "utf8"));
  return Object.entries(scenarios).filter(([, scenario]) => scenario.profile === profile && components.includes(scenario.component)
    && (scenario.consumers ?? []).every(component => components.includes(component)))
    .map(([name]) => name);
}

export function selectScenario(name, declarations, operatingSystem, root = repositoryRoot) {
  const scenarios = JSON.parse(readFileSync(resolve(root, "eng/test-oracles/ci-scenarios.json"), "utf8"));
  const scenario = scenarios[name];
  if (!scenario || !Array.isArray(scenario.selectors) || scenario.selectors.length === 0) {
    throw new Error(`Unknown or empty CI scenario '${name}'.`);
  }
  const tests = new Map();
  const projects = new Set();
  const dotnet = declarations.filter(test => test.framework === "dotnet");
  for (const selector of scenario.selectors) {
    const fields = typeof selector === "string" ? { idPrefix: selector } : selector;
    const entries = Object.entries(fields ?? {});
    if (entries.length === 0 || !entries.every(([key, value]) =>
      ["idPrefix", "primaryLane", "externalEnvironment"].includes(key) && typeof value === "string" && value.length > 0)) {
      throw new Error(`Invalid selector in scenario '${name}': ${JSON.stringify(selector)}.`);
    }
    const matches = dotnet.filter(test => entries.every(([key, value]) =>
      key === "idPrefix" ? test.id.startsWith(value) : test[key] === value));
    if (matches.length === 0) throw new Error(`Scenario '${name}' selects no declared tests for ${JSON.stringify(selector)}.`);
    for (const test of matches) {
      projects.add(test.project);
      if (operatingSystem === undefined || test.operatingSystems.includes(operatingSystem)) tests.set(test.id, test);
    }
  }
  if (tests.size === 0) throw new Error(`Scenario '${name}' has no runnable tests on ${operatingSystem}.`);
  let projectOrder;
  if (scenario.projectOrder !== undefined) {
    if (!Array.isArray(scenario.projectOrder) || scenario.projectOrder.length !== projects.size
      || new Set(scenario.projectOrder).size !== projects.size
      || scenario.projectOrder.some(project => typeof project !== "string" || !projects.has(project))) {
      throw new Error(`Scenario '${name}' projectOrder must name every selected project exactly once.`);
    }
    const runnable = new Set([...tests.values()].map(test => test.project));
    projectOrder = scenario.projectOrder.filter(project => runnable.has(project));
  }
  return { tests: [...tests.values()], environment: scenario.environment ?? {}, projectOrder };
}
