#!/usr/bin/env node

import { createHash } from "node:crypto";
import { execFileSync } from "node:child_process";
import { lstat, readFile, readdir } from "node:fs/promises";
import { basename, dirname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const REPOSITORY_URL = "git+https://github.com/Younics/sunder-core.git";
const PUBLIC_PACKAGE_INVENTORY = resolve(
  dirname(fileURLToPath(import.meta.url)),
  "../../eng/test-oracles/core-public-packages.json",
);
const COMMON_PACKAGE_ENTRIES = ["package.json", "README.md", "LICENSE", "NOTICE"];
const CANONICAL_LICENSE = await readFile(new URL("../../LICENSE", import.meta.url), "utf8");
const REQUIRED_NODE_ENGINE = JSON.parse(await readFile(new URL("../../languages/typescript/node/package.json", import.meta.url), "utf8")).engines.node;
const PRERELEASE_IDENTIFIER = "(?:0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)";
const SEMVER = new RegExp(`^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(?:-${PRERELEASE_IDENTIFIER}(?:\\.${PRERELEASE_IDENTIFIER})*)?$`, "u");

const assert = (condition, message) => {
  if (!condition) throw new Error(message);
};
const digest = (algorithm, bytes, encoding) => createHash(algorithm).update(bytes).digest(encoding);
const readArchiveText = (archive, entry) => execFileSync(
  "tar",
  ["-xOf", archive, entry],
  { encoding: "utf8", maxBuffer: 16 * 1024 * 1024, stdio: ["ignore", "pipe", "pipe"] },
);
const readArchiveJson = (archive, entry) => {
  try {
    return JSON.parse(readArchiveText(archive, entry));
  } catch (error) {
    throw new Error(`${basename(archive)} contains invalid or missing '${entry}'.`, { cause: error });
  }
};

export async function verifyNodePackageArtifacts({
  version,
  npmVersionRange,
  viteVersion,
  artifactDirectory,
  packReportPath,
  packageInventoryPath = PUBLIC_PACKAGE_INVENTORY,
  packageNames,
}) {
  const versionMatch = SEMVER.exec(version);
  assert(versionMatch !== null, `Expected a strict SemVer release version, received '${version}'.`);
  assert(/^\d+\.\d+\.\d+$/u.test(viteVersion), `Expected an exact Vite version, received '${viteVersion}'.`);

  const directory = resolve(artifactDirectory);
  const directoryStat = await lstat(directory);
  assert(directoryStat.isDirectory() && !directoryStat.isSymbolicLink(), `npm artifact directory must be a real directory: ${directory}`);
  const allPackages = [
    { name: "@younics/sunder-sdk", archive: `younics-sunder-sdk-${version}.tgz` },
    { name: "@younics/sunder-package-tool", archive: `younics-sunder-package-tool-${version}.tgz` },
    { name: "@younics/create-sunder-package", archive: `younics-create-sunder-package-${version}.tgz` },
  ];
  if (packageNames !== undefined) {
    assert(
      Array.isArray(packageNames) && packageNames.length > 0
        && new Set(packageNames).size === packageNames.length
        && packageNames.every((name) => allPackages.some((item) => item.name === name)),
      "npm verification requires a nonempty, unique public package selection.",
    );
  }
  const packages = packageNames === undefined ? allPackages : allPackages.filter((item) => packageNames.includes(item.name));
  const expectedArchives = new Set(packages.map((item) => item.archive));
  const topLevelEntries = await readdir(directory, { withFileTypes: true });
  const actualArchives = topLevelEntries
    .filter((entry) => entry.name.endsWith(".tgz"))
    .map((entry) => entry.name)
    .sort();
  assert(
    actualArchives.length === expectedArchives.size
      && actualArchives.every((name) => expectedArchives.has(name)),
    `npm artifact paths do not match the coordinated set; found ${JSON.stringify(actualArchives)}.`,
  );

  let packReport;
  try {
    packReport = JSON.parse(await readFile(resolve(packReportPath), "utf8"));
  } catch (error) {
    throw new Error(`npm pack report is missing or invalid: ${packReportPath}`, { cause: error });
  }
  assert(Array.isArray(packReport) && packReport.length === packages.length, "npm pack must report exactly the selected package artifacts.");
  let packageInventory;
  try {
    packageInventory = JSON.parse(await readFile(resolve(packageInventoryPath), "utf8"));
  } catch (error) {
    throw new Error(`Public package inventory is missing or invalid: ${packageInventoryPath}`, { cause: error });
  }
  assert(packageInventory?.schemaVersion === 1 && Array.isArray(packageInventory.npm), "Public package inventory must use schema version 1.");
  const packageContracts = new Map(packageInventory.npm.map((contract) => [contract.name, contract]));
  assert(
    packageInventory.npm.length === allPackages.length
      && packageContracts.size === allPackages.length
      && allPackages.every((item) => packageContracts.has(item.name)),
    "Public npm package inventory does not match the coordinated release set.",
  );

  const results = [];
  const manifests = new Map();
  for (const item of packages) {
    const archivePath = resolve(directory, item.archive);
    const archiveStat = await lstat(archivePath);
    assert(archiveStat.isFile() && !archiveStat.isSymbolicLink(), `npm artifact must be a regular file: ${archivePath}`);
    const contract = packageContracts.get(item.name);
    assert(Array.isArray(contract.requiredEntries), `${item.name} public package inventory must declare requiredEntries.`);
    assert(
      Number.isSafeInteger(contract.maximumBytes) && contract.maximumBytes > 0,
      `${item.name} public package inventory must declare a positive maximumBytes.`,
    );
    assert(archiveStat.size <= contract.maximumBytes, `${item.archive} exceeds ${contract.maximumBytes} bytes.`);
    // Windows bsdtar emits CRLF for listings. Never normalize member bytes.
    const entries = execFileSync(
      "tar",
      ["-tzf", archivePath],
      { encoding: "utf8", maxBuffer: 32 * 1024 * 1024, stdio: ["ignore", "pipe", "pipe"] },
    ).split(/\r?\n/u).filter(Boolean);
    const verboseEntries = execFileSync(
      "tar",
      ["-tvzf", archivePath],
      { encoding: "utf8", maxBuffer: 32 * 1024 * 1024, stdio: ["ignore", "pipe", "pipe"] },
    ).split(/\r?\n/u).filter(Boolean);
    assert(verboseEntries.length === entries.length, `${item.archive} has an ambiguous tar member inventory.`);
    for (let index = 0; index < entries.length; index += 1) {
      assert(verboseEntries[index].startsWith("-"), `${item.archive} contains non-regular member '${entries[index]}'.`);
    }
    assert(entries.length > 0, `${item.archive} is empty.`);
    assert(new Set(entries).size === entries.length, `${item.archive} contains duplicate archive paths.`);
    assert(entries.every((entry) => {
      const parts = entry.split("/");
      return entry.startsWith("package/")
        && !entry.includes("\\")
        && !parts.includes("..")
        && !entry.startsWith("/");
    }), `${item.archive} contains an unsafe or non-package archive path.`);
    const manifest = readArchiveJson(archivePath, "package/package.json");
    assert(manifest.name === item.name, `${item.archive} package identity is '${manifest.name}', expected '${item.name}'.`);
    assert(manifest.version === version, `${item.archive} package version is '${manifest.version}', expected '${version}'.`);
    assert(manifest.license === "GPL-3.0-only", `${item.archive} must declare the GPL-3.0-only license.`);
    assert(manifest.repository?.url === REPOSITORY_URL, `${item.archive} has an unexpected repository identity.`);
    assert(manifest.engines?.node === REQUIRED_NODE_ENGINE, `${item.archive} must require Node '${REQUIRED_NODE_ENGINE}'.`);
    assert(manifest.publishConfig?.access === "public", `${item.archive} must publish with public access.`);
    assert(manifest.publishConfig?.provenance === true, `${item.archive} must require npm provenance.`);
    manifests.set(item.name, manifest);

    const expectedEntries = [...COMMON_PACKAGE_ENTRIES, ...contract.requiredEntries];
    assert(new Set(expectedEntries).size === expectedEntries.length, `${item.name} public package inventory contains duplicate entries.`);
    const archiveEntries = entries.map((entry) => entry.slice("package/".length));
    assertExactEntries(`${item.archive} archive`, archiveEntries, expectedEntries);
    assert(readArchiveText(archivePath, "package/LICENSE") === CANONICAL_LICENSE,
      `${item.archive} must include the canonical GPL-3.0 LICENSE text.`);
    assert(
      readArchiveText(archivePath, "package/NOTICE").includes("Licensed under the GNU General Public License v3.0 (GPL-3.0-only). See LICENSE."),
      `${item.archive} NOTICE must identify the GPL-3.0-only license.`);
    assert(/Licensed under \[GPL-3\.0\]\([^)]+\)\./u.test(readArchiveText(archivePath, "package/README.md")),
      `${item.archive} README must identify the GPL-3.0 license.`);

    if (item.name === "@younics/create-sunder-package") {
      for (const template of ["template", "template-react-node"]) {
        const templateManifest = readArchiveJson(archivePath, `package/${template}/package.json`);
        assert(templateManifest.engines?.node === REQUIRED_NODE_ENGINE,
          `${template} must require Node '${REQUIRED_NODE_ENGINE}'.`);
        assert(templateManifest.dependencies?.["@younics/sunder-sdk"] === npmVersionRange,
          `${template} must depend on @younics/sunder-sdk '${npmVersionRange}'.`);
        assert(typeof templateManifest.devDependencies?.["@younics/sunder-package-tool"] === "string",
          `${template} must declare its package-tool dependency independently.`);
        if (template === "template-react-node") {
          assert(templateManifest.devDependencies?.vite === `^${viteVersion}`,
            `${template} must depend on Vite '^${viteVersion}'.`);
        }
      }
    }

    const bytes = await readFile(archivePath);
    const integrity = `sha512-${digest("sha512", bytes, "base64")}`;
    const shasum = digest("sha1", bytes, "hex");
    const reportMatches = packReport.filter((entry) => entry?.name === item.name && entry?.version === version);
    assert(reportMatches.length === 1, `npm pack must report exactly one '${item.name}@${version}' artifact.`);
    const report = reportMatches[0];
    assert(Array.isArray(report.files), `npm pack did not report the file inventory for ${item.name}.`);
    assertExactEntries(
      `${item.name} npm pack report`,
      report.files.map((file) => file?.path),
      expectedEntries,
    );
    assert(report.filename === item.archive, `npm pack reported unexpected filename '${report.filename}' for ${item.name}.`);
    assert(report.size === bytes.length, `npm pack reported the wrong byte size for ${item.archive}.`);
    assert(report.integrity === integrity, `npm pack reported the wrong SHA-512 integrity for ${item.archive}.`);
    assert(report.shasum === shasum, `npm pack reported the wrong SHA-1 digest for ${item.archive}.`);
    results.push({
      name: item.name,
      version,
      path: item.archive,
      size: bytes.length,
      sha1: shasum,
      sha512: digest("sha512", bytes, "hex"),
      integrity,
    });
  }

  for (const name of ["@younics/sunder-package-tool", "@younics/create-sunder-package"]) {
    if (manifests.has(name)) assert(manifests.get(name).dependencies?.["@younics/sunder-sdk"] === npmVersionRange,
      `${name} must depend on @younics/sunder-sdk '${npmVersionRange}'.`);
  }
  if (manifests.has("@younics/sunder-package-tool")) assert(manifests.get("@younics/sunder-package-tool").dependencies?.vite === viteVersion,
    `@younics/sunder-package-tool must pin Vite '${viteVersion}'.`);

  return results;
}

function assertExactEntries(label, actual, expected) {
  assert(actual.every((entry) => typeof entry === "string"), `${label} contains an invalid entry path.`);
  assert(new Set(actual).size === actual.length, `${label} contains duplicate entries.`);
  const actualSorted = actual.slice().sort(ordinal);
  const expectedSorted = expected.slice().sort(ordinal);
  assert(
    actualSorted.length === expectedSorted.length
      && actualSorted.every((entry, index) => entry === expectedSorted[index]),
    `${label} entry closure drifted; expected ${JSON.stringify(expectedSorted)}, found ${JSON.stringify(actualSorted)}.`,
  );
}

function ordinal(left, right) {
  return left < right ? -1 : left > right ? 1 : 0;
}

async function main() {
  const [version, npmVersionRange, viteVersion, artifactDirectory, packReportPath, ...selected] = process.argv.slice(2);
  if ([version, npmVersionRange, viteVersion, artifactDirectory, packReportPath].some((value) => value === undefined)
      || process.argv.length < 7) {
    throw new Error("Usage: verify-node-package-artifacts.mjs <version> <npm-version-range> <vite-version> <artifact-directory> <npm-pack.json> [package-name ...]");
  }
  const result = await verifyNodePackageArtifacts({ version, npmVersionRange, viteVersion, artifactDirectory, packReportPath,
    packageNames: selected.length === 0 ? undefined : selected });
  console.log(JSON.stringify({ packages: result }));
}

if (process.argv[1] !== undefined && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  await main();
}
