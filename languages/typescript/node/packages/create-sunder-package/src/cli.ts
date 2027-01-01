#!/usr/bin/env node
import { copyFile, mkdir, readdir, readFile, writeFile } from "node:fs/promises";
import { basename, dirname, resolve } from "node:path";
import { isPackageId, PACKAGE_ID_MAXIMUM_LENGTH } from "@younics/sunder-sdk";

const PROVIDER_ID_SUFFIX = ".messages.provider";
const VIEW_ID_SUFFIX = ".main";
const MAXIMUM_SCAFFOLD_PACKAGE_ID_LENGTH = PACKAGE_ID_MAXIMUM_LENGTH - PROVIDER_ID_SUFFIX.length;
const LANGUAGES = { ts: "TypeScript", js: "JavaScript", rust: "Rust/Wasm", c: "C/Wasm", cpp: "C++/Wasm" } as const;
type Language = keyof typeof LANGUAGES;

const PRESETS: ReadonlyMap<string, ScaffoldPreset> = new Map([
  ["node", {
    templateDirectory: "template",
    defaultOutput: "sunder-node-package",
    label: "Node process",
  }],
  ["ui-node", {
    templateDirectory: "template-ui-node",
    defaultOutput: "sunder-ui-node-package",
    label: "portable view + Node process",
  }],
  ["react-node", {
    templateDirectory: "template-react-node",
    defaultOutput: "sunder-react-node-package",
    label: "React App + Node process",
  }],
]);

async function main(): Promise<void> {
  const options = parse(process.argv.slice(2));
  const preset = PRESETS.get(options.preset);
  if (preset === undefined) throw new Error(`Unknown scaffold preset '${options.preset}'. Available presets: ${[...PRESETS.keys()].join(", ")}.`);
  const wasm = options.language !== "ts" && options.language !== "js";
  if (wasm && options.preset !== "ui-node") throw new Error("Rust, C and C++ views require --preset ui-node.");
  const script = options.language === "ts" ? "ts" : "js";
  const output = resolve(options.output ?? options.name ?? preset.defaultOutput);
  const packageId = options.packageId ?? derivePackageId(basename(output));
  const packageName = options.packageName ?? title(packageId);
  if (!isPackageId(packageId)) throw new Error("--package-id must be lowercase dot-separated ASCII of at most 128 characters.");
  const providerId = `${packageId}${PROVIDER_ID_SUFFIX}`;
  const viewId = `${packageId}${VIEW_ID_SUFFIX}`;
  if (!isPackageId(providerId) || !isPackageId(viewId)) {
    throw new Error(`--package-id must be at most ${MAXIMUM_SCAFFOLD_PACKAGE_ID_LENGTH} characters because generated provider and view IDs must fit the package-tool ${PACKAGE_ID_MAXIMUM_LENGTH}-character limit.`);
  }
  if (packageName.length === 0 || packageName.length > 256 || packageName.trim() !== packageName || /\p{Cc}/u.test(packageName)) {
    throw new Error("--package-name must be trimmed, non-empty, control-free, and at most 256 characters.");
  }
  if (options.preset !== "node" && packageName.length > 128)
    throw new Error("--package-name must fit the 128-character view name limit.");
  try {
    const existing = await readdir(output);
    if (existing.length > 0) throw new Error(`Output directory '${output}' is not empty.`);
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
  }
  const templateRoot = resolve(__dirname, "..", preset.templateDirectory);
  const replacements = new Map([
    ["__SUNDER_PACKAGE_ID_JSON__", escapeJsonString(packageId)],
    ["__SUNDER_PROVIDER_ID_JSON__", escapeJsonString(providerId)],
    ["__SUNDER_VIEW_ID_JSON__", escapeJsonString(viewId)],
    ["__SUNDER_PACKAGE_NAME_JSON__", escapeJsonString(packageName)],
    ["__SUNDER_NPM_PACKAGE_NAME_JSON__", escapeJsonString(packageId.replaceAll(".", "-"))],
    ["__SUNDER_PACKAGE_NAME_HTML__", escapeHtml(packageName)],
    ["sunderpackageidscaffoldtoken", packageId],
    ["SUNDER_PACKAGE_ID", escapeMarkdown(packageId)],
    ["SUNDER_PACKAGE_NAME", escapeMarkdown(packageName)],
  ]);
  if (options.preset === "ui-node") {
    // Keep service source, tests, lock, toolchain and API mapping identical to
    // the headless starter. Only the presentation and its build step differ.
    await copyTemplate(resolve(__dirname, "../template"), output, replacements, script);
    await copyFile(resolve(__dirname, "../template-react-node/app/src/styles.css"), resolve(output, "src/styles.css"));
    await mkdir(resolve(output, "assets"));
    await copyFile(resolve(__dirname, "../template-react-node/app/public/assets/icon.png"), resolve(output, "assets/icon.png"));
    const path = resolve(output, "package.json");
    const project = JSON.parse(await readFile(path, "utf8"));
    // The creator, SDK and package tool are released independently. These
    // minimums describe the first SDK and tool with portable UI support.
    project.dependencies["@younics/sunder-sdk"] = "^1.5.0";
    project.devDependencies["@younics/sunder-package-tool"] = "^1.5.0";
    project.devDependencies["@fontsource-variable/inter"] = "6.0.3";
    project.devDependencies.esbuild = "0.28.2";
    project.scripts.bundle = `sunder-package generate && esbuild src/view.${script} --bundle --platform=browser --target=es2023 --format=esm --loader:.woff2=dataurl --legal-comments=inline --minify --outfile=bundle/view.mjs`;
    if (wasm) {
      project.scripts.wasm = `node build-wasm.mjs ${options.language}`;
      project.scripts.test = `npm run wasm && ${project.scripts.test}`;
      project.scripts.bundle = `npm run wasm && ${project.scripts.bundle}`;
    }
    for (const task of ["sunder:dev", "sunder:dev:once", "build", "smoke", "package"])
      project.scripts[task] = `npm run bundle && ${project.scripts[task]}`;
    await writeFile(path, JSON.stringify(project, null, 2) + "\n");
  }
  await copyTemplate(templateRoot, output, replacements, script);
  if (wasm) await copyTemplate(resolve(templateRoot, "wasm"), output, replacements, options.language);
  process.stdout.write(`Created Sunder ${preset.label} ${LANGUAGES[options.language]} package at ${output}\n\nNext steps:\n  npm install\n  npm test\n  npm run sunder:dev\n  npm run build\n  npm run smoke\n  npm run package\n\nPrivate services follow your package version and need no Accept/Freeze. Review and commit sunder-contracts.lock.json. Public services require explicit contracts accept/freeze.\n`);
}

async function copyTemplate(source: string, destination: string, replacements: ReadonlyMap<string, string>, language: Language): Promise<void> {
  await mkdir(destination, { recursive: true });
  for (const entry of await readdir(source, { withFileTypes: true })) {
    if (entry.name === ".sunder" || entry.name === "wasm") continue;
    if (entry.name.endsWith(".rs") && language !== "rust") continue;
    if (entry.name.endsWith(".c") && language !== "c") continue;
    if (entry.name.endsWith(".cpp") && language !== "cpp") continue;
    if (language === "ts" && /\.(?:js|jsx)$/u.test(entry.name)) continue;
    const sharedJsx = language === "js" && entry.name === "App.tsx";
    if (language === "js" && /\.(?:ts|tsx)$/u.test(entry.name) && !entry.name.endsWith(".d.ts") && entry.name !== "vite.config.ts" && !sharedJsx) continue;
    const sourcePath = resolve(source, entry.name);
    const targetName = entry.name === "gitignore" ? ".gitignore" : sharedJsx ? "App.jsx" : entry.name;
    const targetPath = resolve(destination, targetName);
    if (entry.isDirectory()) {
      await copyTemplate(sourcePath, targetPath, replacements, language);
    } else if (entry.isFile() && entry.name.endsWith(".png")) {
      await copyFile(sourcePath, targetPath);
    } else if (entry.isFile()) {
      let content = (await readFile(sourcePath, "utf8")).replace(/__SUNDER_[A-Z0-9_]+__|SUNDER_PACKAGE_(?:ID|NAME)|sunderpackageidscaffoldtoken/gu, (token) => {
        const replacement = replacements.get(token);
        if (replacement === undefined) throw new Error(`Template contains unknown scaffold token '${token}'.`);
        return replacement;
      });
      if (language === "js" && entry.name === "sunder.package.json") content = content.replace("src/services.ts", "src/services.js");
      if (language === "js" && entry.name === "index.html") content = content.replace("/src/main.tsx", "/src/main.jsx");
      await mkdir(dirname(targetPath), { recursive: true });
      await writeFile(targetPath, content, "utf8");
    }
  }
}

function parse(argumentsList: readonly string[]): Options {
  let name: string | undefined;
  let output: string | undefined;
  let packageId: string | undefined;
  let packageName: string | undefined;
  let preset = "node";
  let language: Language = "ts";
  for (let index = 0; index < argumentsList.length; index++) {
    const argument = argumentsList[index];
    if (argument === "--yes" || argument === "-y") continue;
    if (argument === "--output") output = value(argumentsList, ++index, argument);
    else if (argument === "--language") {
      const configured = value(argumentsList, ++index, argument);
      if (!Object.hasOwn(LANGUAGES, configured)) throw new Error("--language must be ts, js, rust, c or cpp.");
      language = configured as Language;
    }
    else if (argument === "--package-id") packageId = value(argumentsList, ++index, argument);
    else if (argument === "--package-name") packageName = value(argumentsList, ++index, argument);
    else if (argument === "--preset" || argument === "--template") {
      const configured = value(argumentsList, ++index, argument);
      preset = configured;
    }
    else if (argument?.startsWith("-") === true) throw new Error(`Unknown option '${argument}'.`);
    else if (name === undefined) name = argument;
    else throw new Error(`Unexpected argument '${argument}'.`);
  }
  return { name, output, packageId, packageName, preset, language };
}

function value(argumentsList: readonly string[], index: number, option: string): string {
  const result = argumentsList[index];
  if (result === undefined || result.startsWith("-")) throw new Error(`${option} requires a value.`);
  return result;
}

function derivePackageId(value: string): string {
  const result = value.toLowerCase().replace(/[^a-z0-9]+/gu, ".").replace(/^\.+|\.+$/gu, "");
  return result.length === 0 ? "example.sunder.package" : result;
}

function title(value: string): string {
  return value.split(/[.-]/u).map((part) => `${part.slice(0, 1).toUpperCase()}${part.slice(1)}`).join(" ");
}

function escapeMarkdown(value: string): string {
  return value.replace(/[\\`*_{}\[\]()<>#+.!|~-]/gu, "\\$&");
}

function escapeJsonString(value: string): string {
  return JSON.stringify(value).slice(1, -1);
}

function escapeHtml(value: string): string {
  return value.replace(/[&<>"']/gu, (character) => ({
    "&": "&amp;",
    "<": "&lt;",
    ">": "&gt;",
    "\"": "&quot;",
    "'": "&#39;",
  })[character]!);
}

interface Options {
  readonly name?: string;
  readonly output?: string;
  readonly packageId?: string;
  readonly packageName?: string;
  readonly preset: string;
  readonly language: Language;
}

interface ScaffoldPreset {
  readonly templateDirectory: string;
  readonly defaultOutput: string;
  readonly label: string;
}

void main().catch((error: unknown) => {
  process.stderr.write(`${error instanceof Error ? error.message : String(error)}\n`);
  process.exitCode = 1;
});
