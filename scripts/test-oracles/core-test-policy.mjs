import { existsSync, readFileSync, readdirSync } from "node:fs";
import { createHash } from "node:crypto";
import { dirname, extname, relative, resolve, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { csharpTestDeclarations } from "./csharp-test-declarations.mjs";
import { ciScenarios, selectScenario } from "./ci-scenarios.mjs";
import { nativePartitionNames, selectNativePartition } from "./native-test-partitions.mjs";

export const repositoryRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../..");
const policyRelativePath = "eng/test-oracles/core-test-policy.json";

export function loadCoreTestModel(root = repositoryRoot, policyOverride, scope = "all") {
  const policy = policyOverride ?? JSON.parse(readFileSync(resolve(root, policyRelativePath), "utf8"));
  validatePolicyShape(policy);
  const declarations = discoverTestDeclarations(root, policy);
  validateDeclarationIdentity(declarations);
  validateExpectedSkipPolicy(declarations, policy);
  const model = scopeModel({ policy, declarations }, scope);
  const selectedProjects = new Set(model.declarations.map(test => test.project));
  const projects = listDotnetTestProjects(root).filter(project => scope === "all" || selectedProjects.has(project)
    || policy.scopes[scope].includes(componentFor({ project }, policy)));
  validateProjectLaneOwnership(model.declarations, model.policy, projects, scope === "all");
  validateLaneReachability(model.declarations);
  for (const partition of nativePartitionNames(model).filter(name => name !== "main")) {
    for (const os of ["Windows", "Linux", "MacOS"]) {
      if (selectNativePartition(model, partition, os).length === 0) throw new Error(`Native partition '${partition}' is empty on ${os}.`);
    }
  }
  return { ...model, allDeclarations: declarations };
}

export function validateLaneReachability(declarations) {
  for (const test of declarations) {
    const runners = test.primaryLane === "dotnet-linux" ? ["Linux"] : ["Windows", "Linux", "MacOS"];
    if (!test.operatingSystems.some(os => runners.includes(os))) {
      throw new Error(`Test '${test.id}' is unreachable: lane '${test.primaryLane}' has no runner for ${test.operatingSystems.join(", ")}.`);
    }
  }
}

export function componentFor(declaration, policy) {
  return (policy.componentRules ?? []).find(rule => ["project", "source", "attributes"].every(key =>
    rule[key] === undefined || new RegExp(rule[key], "u").test(declaration[key] ?? "")))?.component ?? policy.defaultComponent ?? "sdk";
}

export function scopeModel(model, scope = "all") {
  if (scope === "all") return { ...model, scope };
  const owners = model.policy.scopes?.[scope];
  if (!owners) throw new Error(`Unknown validation scope '${scope}'.`);
  const declarations = model.declarations.filter(test => owners.includes(test.component ?? componentFor(test, model.policy)));
  const ids = new Set(declarations.map(test => test.id));
  const sources = new Set(declarations.map(test => test.source));
  const pairs = new Set(declarations.map(test => `${test.project}\0${test.primaryLane}`));
  const allPairs = new Set(model.declarations.map(test => `${test.project}\0${test.primaryLane}`));
  const projectLanes = Object.fromEntries(Object.entries(model.policy.projectLanes)
    .map(([project, lanes]) => [project, lanes.filter(lane => pairs.has(`${project}\0${lane}`)
      // A missing owned lane is an error, not an empty selection to prune.
      || !allPairs.has(`${project}\0${lane}`) && owners.includes(componentFor({ project }, model.policy)))])
    .filter(([, lanes]) => lanes.length > 0));
  return { scope, declarations, policy: { ...model.policy, projectLanes,
    expectedSkips: (model.policy.expectedSkips ?? []).filter(skip =>
      (skip.declarationId === undefined || ids.has(skip.declarationId)) && (skip.source === undefined || sources.has(skip.source))) } };
}

export function expectedScriptReports(model) {
  if (!model.policy.scopes) return [...model.policy.reports.node, model.policy.reports.releaseFixtures];
  const reports = new Set();
  for (const test of model.declarations) {
    if (test.framework === "node") reports.add(test.source.startsWith("scripts/") ? "node-core-oracles.junit.xml"
      : `node-${test.project}.junit.xml`);
    else if (["python", "shell"].includes(test.framework)) reports.add(model.policy.reports.releaseFixtures);
  }
  return [...reports].sort();
}

export function validateWorkflowTestSelections(workflows, declarations) {
  const ids = new Set(declarations.map((item) => item.id));
  for (const { source, content } of workflows) {
    for (const match of content.matchAll(/--require-test(?:=|\s+)(?:"([^"]+)"|'([^']+)'|([^\s\\()]+))/gu)) {
      const id = match[1] ?? match[2] ?? match[3];
      if (!ids.has(id)) throw new Error(`${source}: required workflow test '${id}' is not declared.`);
    }
    for (const match of content.matchAll(/--(?:require-)?scenario(?:=|\s+)(?:"([^"]+)"|'([^']+)'|([^\s\\()]+))/gu)) {
      const name = match[1] ?? match[2] ?? match[3];
      // Matrix scenarios are validated by the selection policy and the runner's
      // explicit CLI choices. Static workflow selections must still resolve here.
      if (!/^\$[A-Z_][A-Z0-9_]*$/u.test(name)) selectScenario(name, declarations);
    }
  }
}

export function discoverTestDeclarations(root, policy) {
  const declarations = [];
  const inertSources = validatedInertDotnetSources(root, policy);
  for (const source of testSourceFiles(root)) {
    if (inertSources.has(source)) continue;
    const content = readFileSync(resolve(root, source), "utf8");
    if (source.endsWith(".cs")) declarations.push(...discoverDotnetTests(source, content, policy));
    else if (source.endsWith(".ts") || source.endsWith(".mjs")) declarations.push(...discoverNodeTests(source, content));
    else if (source.endsWith(".py")) declarations.push(...discoverPythonTests(source, content));
    else if (source.endsWith(".fixture.sh")) declarations.push(discoverShellFixture(source));
  }
  return declarations.map(test => ({ ...test, component: test.component ?? componentFor(test, policy) }))
    .sort((left, right) => ordinal(left.id, right.id));
}

export function validateProjectLaneOwnership(declarations, policy, dotnetProjects = [], requireAllLanes = true) {
  const actual = {};
  for (const declaration of declarations) {
    actual[declaration.project] ??= [];
    if (!actual[declaration.project].includes(declaration.primaryLane)) {
      actual[declaration.project].push(declaration.primaryLane);
      actual[declaration.project].sort(ordinal);
    }
  }
  const expected = Object.fromEntries(Object.entries(policy.projectLanes)
    .sort(([left], [right]) => ordinal(left, right))
    .map(([project, lanes]) => [project, [...lanes].sort(ordinal)]));
  const normalizedActual = Object.fromEntries(Object.entries(actual).sort(([left], [right]) => ordinal(left, right)));
  if (JSON.stringify(normalizedActual) !== JSON.stringify(expected)) {
    throw new Error(`Core project/lane ownership drift: expected=${JSON.stringify(expected)} actual=${JSON.stringify(normalizedActual)}`);
  }

  const declaredDotnetProjects = [...new Set(declarations
    .filter((item) => item.framework === "dotnet")
    .map((item) => item.project))].sort(ordinal);
  if (JSON.stringify(declaredDotnetProjects) !== JSON.stringify(dotnetProjects)) {
    throw new Error(`Every .NET test project must declare at least one test: projects=${dotnetProjects.join(",")} declarations=${declaredDotnetProjects.join(",")}`);
  }
  for (const lane of requireAllLanes ? policy.primaryLanes : []) {
    if (!declarations.some((item) => item.primaryLane === lane)) {
      throw new Error(`Primary lane '${lane}' has zero declared tests.`);
    }
  }
}

export function listDotnetTestProjects(root = repositoryRoot) {
  const testRoot = resolve(root, "languages/csharp/dotnet/tests");
  return readdirSync(testRoot, { withFileTypes: true })
    .filter((entry) => entry.isDirectory() && entry.name.endsWith(".Tests"))
    .filter((entry) => existsSync(resolve(testRoot, entry.name, `${entry.name}.csproj`)))
    .map((entry) => entry.name)
    .sort(ordinal);
}

function validatePolicyShape(policy) {
  if (policy.schemaVersion !== 1) throw new Error("Core test policy schemaVersion must be 1.");
  if (policy.scopes !== undefined) {
    const components = policy.scopes.all;
    if (!Array.isArray(components) || !components.includes(policy.defaultComponent)
        || !Array.isArray(policy.componentRules) || policy.componentRules.some(rule => !components.includes(rule.component))
        || Object.values(policy.scopes).some(owners => !Array.isArray(owners) || owners.length === 0
          || new Set(owners).size !== owners.length || owners.some(owner => !components.includes(owner)))) {
      throw new Error("Invalid component scope ownership.");
    }
  }
  if (!Array.isArray(policy.primaryLanes) || policy.primaryLanes.length === 0
      || new Set(policy.primaryLanes).size !== policy.primaryLanes.length) {
    throw new Error("Core test policy must declare unique primary lanes.");
  }
  const allowedLanes = new Set(policy.primaryLanes);
  if (!allowedLanes.has(policy.defaultDotnetLane)) throw new Error("The default .NET lane is not allowed.");
  if (!Array.isArray(policy.dotnetLaneRules) || !policy.dotnetLaneRules.every((rule) => allowedLanes.has(rule.lane))) {
    throw new Error("Every .NET lane rule must name an allowed primary lane.");
  }
  if (policy.projectLanes === null || typeof policy.projectLanes !== "object") {
    throw new Error("Core test policy must declare projectLanes.");
  }
  for (const [project, lanes] of Object.entries(policy.projectLanes)) {
    if (lanes.length === 0 || new Set(lanes).size !== lanes.length || lanes.some((lane) => !allowedLanes.has(lane))) {
      throw new Error(`Project '${project}' must name one or more unique allowed lanes.`);
    }
  }
  if (!Array.isArray(policy.reports?.node) || typeof policy.reports?.releaseFixtures !== "string") {
    throw new Error("Core test policy must declare Node and release-fixture reports.");
  }
  if (!Array.isArray(policy.inertDotnetSources ?? [])) throw new Error("Inert .NET sources must be an explicit array.");
  const partitions = policy.nativePartitions ?? [];
  if (!Array.isArray(partitions) || new Set(partitions.map(rule => rule.name)).size !== partitions.length
      || new Set(partitions.map(rule => rule.project)).size !== partitions.length
      || partitions.some(rule => !/^[a-z]+(?:-[a-z]+)*$/u.test(rule.name) || rule.name === "main"
        || !policy.scopes?.all.includes(rule.component) || !policy.projectLanes[rule.project]?.includes("host-platform")
        || !Number.isSafeInteger(rule.shards) || rule.shards < 2 || rule.shards > 16)) {
    throw new Error("Native partitions require unique names/projects, a component owner and 2–16 shards.");
  }
  const inertSources = new Set();
  for (const item of policy.inertDotnetSources ?? []) {
    if (item === null || typeof item !== "object" || Object.keys(item).sort().join(",") !== "reason,sha256Lf,source"
        || typeof item.source !== "string"
        || !/^languages\/csharp\/dotnet\/tests\/[A-Za-z0-9_.-]+\.Tests\/(?:[A-Za-z0-9_.-]+\/)*[A-Za-z0-9_.-]+\.cs$/u.test(item.source)
        || item.source.split("/").some((part) => part === "." || part === "..")
        || typeof item.sha256Lf !== "string" || !/^[a-f0-9]{64}$/u.test(item.sha256Lf)
        || typeof item.reason !== "string" || item.reason.trim() === "") {
      throw new Error("Every inert .NET source must declare an exact source path, LF-normalized hash and reason.");
    }
    if (inertSources.has(item.source)) throw new Error("Inert .NET source paths must be unique.");
    inertSources.add(item.source);
  }
}

function validatedInertDotnetSources(root, policy) {
  const sources = new Set();
  for (const item of policy.inertDotnetSources ?? []) {
    const content = readFileSync(resolve(root, item.source), "utf8");
    if (createHash("sha256").update(content.replaceAll(/\r\n?/gu, "\n")).digest("hex") !== item.sha256Lf) {
      throw new Error(`Inert .NET source hash drift: ${item.source}`);
    }
    const segments = item.source.split("/");
    const project = resolve(root, ...segments.slice(0, 5), `${segments[4]}.csproj`);
    if (!hasUnconditionalLiteralCompileRemoval(readFileSync(project, "utf8"), segments.slice(5).join("/"))) {
      throw new Error(`Inert .NET source requires an unconditional literal Compile Remove in its owning project: ${item.source}`);
    }
    sources.add(item.source);
  }
  return sources;
}

function hasUnconditionalLiteralCompileRemoval(xml, source) {
  // This is a proof for an explicitly reviewed history entry, not an MSBuild
  // evaluator. Refuse conditional/indirect or re-including project shapes rather
  // than guessing which tests a build might compile. --list remains tool-free.
  const content = xml.replaceAll(/<!--[\s\S]*?-->/gu, "");
  if (content.includes("<!")) return false;
  const stack = [];
  let removed = false;
  let sdkProject = false;
  for (const [tag] of content.matchAll(/<(?:"[^"]*"|'[^']*'|[^'">])*>/gu)) {
    if (tag.startsWith("<?")) continue;
    const name = /^<\/?([A-Za-z_][\w:.-]*)/u.exec(tag)?.[1]?.toLowerCase();
    if (name === undefined) return false;
    if (tag.startsWith("</")) {
      if (stack.pop()?.name !== name) return false;
      continue;
    }
    const attributes = new Map([...tag.matchAll(/([A-Za-z_][\w:.-]*)\s*=\s*(?:"([^"]*)"|'([^']*)')/gu)]
      .map((match) => [match[1].toLowerCase(), match[2] ?? match[3]]));
    if (name === "project" && stack.length === 0) sdkProject = attributes.get("sdk") === "Microsoft.NET.Sdk";
    if (["import", "target", "choose"].includes(name) || name === "compile" && attributes.has("include")) return false;
    if (name === "compile" && attributes.size === 1 && attributes.get("remove")?.replaceAll("\\", "/") === source
        && stack.length === 2 && stack[0].name === "project" && stack[1].name === "itemgroup"
        && stack.every((item) => !item.attributes.has("condition")) && tag.endsWith("/>")) {
      removed = true;
    }
    if (!tag.endsWith("/>")) stack.push({ name, attributes });
  }
  return sdkProject && stack.length === 0 && removed;
}

function validateDeclarationIdentity(declarations) {
  const seen = new Set();
  for (const declaration of declarations) {
    if (seen.has(declaration.id)) throw new Error(`Duplicate declared test id '${declaration.id}'.`);
    seen.add(declaration.id);
  }
}

function validateExpectedSkipPolicy(declarations, policy) {
  const allowedLanes = new Set(policy.primaryLanes);
  const ids = new Set();
  for (const expected of policy.expectedSkips ?? []) {
    if (typeof expected.id !== "string" || ids.has(expected.id)) throw new Error("Expected skip ids must be unique strings.");
    ids.add(expected.id);
    if (!allowedLanes.has(expected.owner) || typeof expected.reason !== "string" || expected.reason.trim() === "") {
      throw new Error(`Expected skip '${expected.id}' must declare a reason and allowed owner.`);
    }
    if (expected.runnerReasonPattern !== undefined) new RegExp(expected.runnerReasonPattern, "u");
    if (expected.declarationId !== undefined) {
      const declaration = declarations.find((item) => item.id === expected.declarationId);
      if (declaration === undefined) throw new Error(`Expected skip '${expected.id}' references missing test '${expected.declarationId}'.`);
      if (declaration.primaryLane !== expected.owner) {
        throw new Error(`Expected skip '${expected.id}' is owned by '${expected.owner}', not '${declaration.primaryLane}'.`);
      }
    }
    if (expected.framework === "node" && expected.name !== undefined
        && !declarations.some((item) => item.framework === "node" && item.source === expected.source && item.name === expected.name)) {
      throw new Error(`Expected skip '${expected.id}' references a missing Node declaration.`);
    }
  }
}

export function discoverDotnetTests(source, content, policy) {
  const output = [];
  for (const { id, name, attributes, policyAttributes, attributeNames, externalAttribute, body } of csharpTestDeclarations(content)) {
    if (/\bif\s*\([^;{}]*\bOperatingSystem\s*\.[^;{}]*\)\s*\{?\s*return\s*;/u.test(body)
        || /\bcatch\s*\([^{};]*(?:UnauthorizedAccessException|PlatformNotSupportedException|IOException)[^{};]*\)\s*(?:when\s*\([^{};]*\)\s*)?\{\s*return\s*;/u.test(body)) {
      throw new Error(`Test '${id}' can silently return without exercising its platform/prerequisite assertions. Declare platform/capability ownership instead.`);
    }
    const project = source.split("/")[4];
    const externalArguments = [...(externalAttribute ?? "").matchAll(/"([^"]+)"/gu)]
      .map((argument) => argument[1]);
    const operatingSystems = operatingSystemsFor(attributeNames.join(" "));
    const nativePrerequisite = attributeNames.some(name => /^SymbolicLink(?:Fact|Theory)(?:Attribute)?$/u.test(name))
      ? "symbolic-link" : attributeNames.some(name => /^(?:Linux|MacOs)ExternalKeyStoreFact(?:Attribute)?$/u.test(name))
        ? "external-keystore" : undefined;
    const declaration = {
      id,
      framework: "dotnet",
      project,
      source,
      name,
      attributes,
      operatingSystems,
      externalEnvironment: externalArguments[0],
      externalPrerequisites: dotnetPrerequisites(policyAttributes, attributeNames, externalArguments),
      nativePrerequisite,
      requiredInNativeQualification: nativePrerequisite !== undefined,
    };
    const ownership = { ...declaration, attributes: policyAttributes };
    output.push({ ...declaration, component: componentFor(ownership, policy), primaryLane: dotnetLaneFor(ownership, policy) });
  }
  return output;
}

function discoverNodeTests(source, content) {
  const output = [];
  const patterns = [
    /\btest\s*\(\s*"((?:\\.|[^"\\])*)"/gu,
    /\btest\s*\(\s*'((?:\\.|[^'\\])*)'/gu,
    /\btest\s*\(\s*`((?:\\.|[^`\\])*)`/gu,
  ];
  const seen = new Set();
  for (const pattern of patterns) {
    for (const match of content.matchAll(pattern)) {
      const name = match[1].replaceAll(/\\([\\"'`])/gu, "$1");
      const id = `node:${source}:${name}`;
      if (seen.has(id)) continue;
      seen.add(id);
      output.push({
        id,
        framework: "node",
        project: nodeProject(source),
        source,
        name,
        dynamicTemplate: name.includes("${"),
        operatingSystems: ["Windows", "Linux", "MacOS"],
        externalPrerequisites: [{ kind: "executable", name: "node", minimumMajorVersion: 24, requiredWhenSelected: true }],
        primaryLane: "node",
      });
    }
  }
  return output;
}

function discoverPythonTests(source, content) {
  const output = [];
  let className;
  for (const line of content.split(/\r?\n/u)) {
    const classMatch = /^class\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(/u.exec(line);
    if (classMatch !== null) className = classMatch[1];
    const testMatch = /^\s+def\s+(test_[A-Za-z0-9_]+)\s*\(/u.exec(line);
    if (testMatch === null || className === undefined) continue;
    output.push({
      id: `python:${source}:${testMatch[1]}`,
      framework: "python",
      project: "scripts/test/release",
      source,
      name: testMatch[1],
      runnerSelector: `${className}.${testMatch[1]}`,
      operatingSystems: ["Windows", "Linux", "MacOS"],
      externalPrerequisites: [{ kind: "executable", name: "python3", minimumVersion: "3.11", requiredWhenSelected: true }],
      primaryLane: "release-artifact",
    });
  }
  return output;
}

function discoverShellFixture(source) {
  const name = source.split("/").at(-1);
  return {
    id: `shell:${source}`,
    framework: "shell",
    project: "scripts/test/release",
    source,
    name,
    operatingSystems: ["Windows", "Linux", "MacOS"],
    externalPrerequisites: [
      { kind: "executable", name: "python3", requiredWhenSelected: true },
      { kind: "executable", name: "bash", requiredWhenSelected: true },
    ],
    primaryLane: "release-artifact",
  };
}

function dotnetLaneFor(declaration, policy) {
  for (const rule of policy.dotnetLaneRules) {
    if (rule.project !== undefined && declaration.project !== rule.project) continue;
    if (rule.source !== undefined && !new RegExp(rule.source, "u").test(declaration.source)) continue;
    if (rule.attributes !== undefined && !new RegExp(rule.attributes, "u").test(declaration.attributes)) continue;
    if (rule.name !== undefined && !new RegExp(rule.name, "u").test(declaration.name)) continue;
    return rule.lane;
  }
  return policy.defaultDotnetLane;
}

function dotnetPrerequisites(attributes, attributeNames, externalArguments) {
  const prerequisites = [{ kind: "executable", name: "dotnet", requiredWhenSelected: true }];
  const tools = [...attributes.matchAll(/Trait\(\s*"Prerequisite"\s*,\s*"([^"\r\n]+)"\s*\)/gu)].map(match => match[1]);
  for (const tool of tools) if (tool !== "Node") throw new Error(`Unknown .NET test prerequisite '${tool}'.`);
  if (tools.includes("Node")
      || attributeNames.some(name => /^Node24(?:Fact|Theory)(?:Attribute)?$/u.test(name))) {
    prerequisites.push({ kind: "executable", name: "node", minimumMajorVersion: 24, requiredWhenSelected: true });
  }
  if (externalArguments[0] !== undefined) {
    prerequisites.push({
      kind: "environment",
      name: externalArguments[0],
      expectedValue: "1",
      requiredWhenSelected: true,
    });
    for (const variable of externalArguments.slice(1)) {
      prerequisites.push(externalInputPrerequisite(variable));
    }
  }
  return [...new Map(prerequisites.map((item) => [`${item.kind}:${item.name}:${item.pathKind ?? ""}`, item])).values()];
}

function operatingSystemsFor(attributes) {
  if (/WindowsOrMacOs(?:Fact|Theory)/u.test(attributes)) return ["Windows", "MacOS"];
  if (/\bMacOs[A-Za-z0-9_]*(?:Fact|Theory)\b/u.test(attributes)) return ["MacOS"];
  if (/Windows[A-Za-z0-9_]*(?:Fact|Theory)/u.test(attributes)) return ["Windows"];
  if (/Linux[A-Za-z0-9_]*(?:Fact|Theory)/u.test(attributes)) return ["Linux"];
  if (/Unix[A-Za-z0-9_]*(?:Fact|Theory)/u.test(attributes)) return ["Linux", "MacOS"];
  return ["Windows", "Linux", "MacOS"];
}

function externalInputPrerequisite(name) {
  const kinds = {
    SUNDER_AGENT_CURRENT_BASELINE_ROOT: "directory",
    SUNDER_AGENT_UI_SNAPSHOT_DIR: "directory",
    SUNDER_AGENT_PACKAGE_ARCHIVE_DIR: "directory",
    SUNDER_AGENT_PLATFORM_CATALOG: "file",
    SUNDER_AGENT_IMPORT_CANDIDATE: "file",
    SUNDER_MAKER_PACKAGE_ARCHIVE: "file",
    SUNDER_MAKER_IMPORT_CANDIDATE: "file",
    SUNDER_MAKER_PLATFORM_CATALOG: "file",
    SUNDER_NODE_MODULE_PACKAGE_PATH: "file",
    SUNDER_NODE_MODULE_LEAF_PATH: "directory",
    SUNDER_NODE_MODULE_WORKSPACE_PATH: "directory",
    SUNDER_NODE_TEMPLATE_DEV_PATH: "directory",
    SUNDER_NATIVE_TEMPLATE_ARCHIVE: "file",
    SUNDER_NATIVE_TEMPLATE_ARCHIVE_SHA256: "environment",
    SUNDER_DOTNET_WORKER_ARCHIVE_PATH: "file",
    SUNDER_DOTNET_TEMPLATE_DEV_PATH: "directory",
    SUNDER_LIVE_PLATFORM_INPUT: "file",
    SUNDER_LIVE_REGISTRY_IMPORTS_INPUT: "file",
    SUNDER_REGISTRY_UPDATE_INVENTORY: "file",
    SUNDER_LIVE_INSTALLATION_INPUT: "file",
    SUNDER_COMPATIBILITY_CONTEXT: "file",
    SUNDER_LIVE_PLATFORM_PHASE: "environment",
    SUNDER_LIVE_REGISTRY_IMPORTS_PHASE: "environment",
    SUNDER_REGISTRY_UPDATE_PHASE: "environment",
    SUNDER_LIVE_INSTALLATION_PHASE: "environment",
  };
  const kind = kinds[name];
  if (kind === undefined) throw new Error(`External artifact input '${name}' has no declared kind.`);
  return kind === "environment"
    ? { kind, name, requiredWhenSelected: true }
    : { kind: "environmentPath", name, pathKind: kind, requiredWhenSelected: true };
}

function testSourceFiles(root) {
  const paths = [];
  walk(resolve(root, "languages/csharp/dotnet/tests"), (path) => extname(path) === ".cs", paths, root);
  walk(resolve(root, "languages/typescript/node"), (path) =>
    extname(path) === ".ts" && path.split(sep).includes("test"), paths, root);
  walk(resolve(root, "scripts"), (path) =>
    path.endsWith(".test.mjs")
    || path.endsWith(".fixture.sh")
    || /^test_.*\.py$/u.test(path.split(sep).at(-1) ?? ""), paths, root);
  return [...new Set(paths)].sort(ordinal);
}

function walk(directory, include, output, root) {
  if (!existsSync(directory)) return;
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    if (entry.isDirectory() && ["bin", "obj", "node_modules", "dist", "dist-test"].includes(entry.name)) continue;
    const path = resolve(directory, entry.name);
    if (entry.isDirectory()) walk(path, include, output, root);
    else if (entry.isFile() && include(path)) output.push(relative(root, path).split(sep).join("/"));
  }
}

export function nodeProject(source) {
  const match = /languages\/typescript\/node\/packages\/([^/]+)\//u.exec(source);
  if (match !== null) return match[1];
  return source.startsWith("scripts/test-oracles/") ? "scripts/test-oracles" : "scripts/test/release";
}

function ordinal(left, right) {
  return left < right ? -1 : left > right ? 1 : 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const args = process.argv.slice(2);
  if (args.length !== 2 || args[0] !== "--scope") throw new Error("Usage: core-test-policy.mjs --scope <scope>");
  const model = loadCoreTestModel(repositoryRoot, undefined, args[1]);
  const components = model.policy.scopes[model.scope];
  console.log(JSON.stringify({ scope: model.scope, components,
    nativePartitions: nativePartitionNames(model),
    scenarios: Object.fromEntries(["portable", "candidate", "official"].map(profile => [profile, ciScenarios(components, profile)])),
    projects: [...new Set(model.declarations.filter(test => test.framework === "dotnet").map(test => test.project))].sort(),
    lanes: [...new Set(model.declarations.map(test => test.primaryLane))].sort(),
    reports: expectedScriptReports(model), declarations: model.declarations.length }));
}
