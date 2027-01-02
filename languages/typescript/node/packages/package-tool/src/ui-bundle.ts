import { createHash } from "node:crypto";
import { lstat, mkdir, opendir, writeFile } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import { readProjectDescriptorFile } from "./descriptor-files";
import { loadProjectConfiguration, resolveInside, validatePortablePathCollisions, validateUiOutput, type LoadedProject, type UiConfig } from "./model";
import { validateUiServiceReferences } from "./rpc-owned-uses";
import { uiInventoryBytes } from "./ui-inventory";
import { validateUiIcon } from "./ui-icon";

const digest = (bytes: Buffer) => createHash("sha256").update(bytes).digest("hex");

// Each read uses the same bounded, link-free path and handle checks as a
// descriptor. Re-enumerate before publishing to catch edits and new files.
async function readBundle(root: string, ui: UiConfig) {
  const files = new Map<string, Buffer>();
  const icons = new Map<string, Buffer>();
  let remaining = 64 * 1024 * 1024;
  let directories = 0;
  let directory = root;
  for (const segment of ui.root.split("/")) {
    directory = resolve(directory, segment);
    if (!(await lstat(directory)).isDirectory()) throw new Error("ui.root requires regular directories without links.");
  }
  async function visit(path: string, prefix: string, depth: number): Promise<void> {
    if (++directories > 512 * 24 || depth > 24) throw new Error("Portable UI directory limit exceeded.");
    for await (const item of await opendir(path)) {
      const name = prefix + item.name;
      if (/^(?:node_modules|\.git|\.sunder(?:-.*)?|\.vite-temp)$/iu.test(item.name))
        throw new Error("Portable UI bundles cannot contain dependency or tooling directories.");
      const full = resolveInside(root, `${ui.root}/${name}`, "UI input");
      if (item.isDirectory()) await visit(full, name + "/", depth + 1);
      else {
        if (!item.isFile() || files.size >= 512) throw new Error("Expected at most 512 regular portable UI files.");
        const bytes = await readProjectDescriptorFile(root, full, "UI asset", Math.min(32 * 1024 * 1024, remaining),
          { rejectHardLinks: true });
        remaining -= bytes.length;
        files.set(name, bytes);
      }
    }
  }
  await visit(directory, "", 1);
  const inventory = uiInventoryBytes(ui.entry, files);
  for (const { icon } of ui.views) {
    if (icon === undefined || icons.has(icon)) continue;
    const bytes = await readProjectDescriptorFile(root, resolveInside(root, icon, "UI icon"), "UI icon", 1024 * 1024,
      { rejectHardLinks: true });
    validateUiIcon(icon, bytes);
    icons.set(icon, bytes);
  }
  return { files, inventory, icons };
}

// Portable access is selected by each view. Never project all Worker
// contracts or the permissions of an unrelated App into the UI.
function declare(project: LoadedProject, ui: UiConfig, inventorySha256: string) {
  const capabilities = new Set(["core.v1", "views.v1", ...ui.requiredHostCapabilities ?? []]);
  const methods = new Map<string, Set<string>>();
  function select(name: string, extension: boolean): void {
    const [contractId, serviceId, methodId] = name.split(":") as [string, string, string];
    const contract = project.contracts.find(c => !c.imported && c.descriptor.contractId === contractId);
    const local = project.config.providers.some(p => p.role === "runtime" && p.contractId === contractId);
    const services = contract?.descriptor.services;
    const members = services && Object.hasOwn(services, serviceId) ? services[serviceId]?.methods : undefined;
    const method = members && Object.hasOwn(members, methodId) ? members[methodId] : undefined;
    if (!contract || !method || extension === local
        || extension && contract.exposure !== "public")
      throw new Error(`UI method '${name}' requires an owned Worker service or an explicit public extension.`);
    capabilities.add("rpc.v1");
    if (contract.methodPolicies) capabilities.add("rpc.extended-deadline.v1");
    const actions = methods.get(contractId) ?? new Set(["discover"]);
    actions.add(method.kind === "unary" ? "invoke" : "subscribe");
    methods.set(contractId, actions);
  }
  const views = ui.views.map(({ access, ...view }) => {
    for (const name of [...access.rpcMethods ?? [], ...access.desktop?.rpcMethods ?? []]) select(name, false);
    for (const name of access.extensionMethods ?? []) select(name, true);
    if (access.settings?.length || access.desktop?.settings?.length) capabilities.add("settings.v1");
    if (access.desktop?.callbackHandlers?.length) {
      if (!project.config.workerCapabilities.includes("callbacks.v1"))
        throw new Error("Desktop callbacks require callbacks.v1 on the Worker.");
      capabilities.add("callbacks.v1");
    }
    for (const id of access.stackProviders ?? [])
      if (!project.config.providers.some(p => p.role === "runtime" && p.providerId === id && p.contractId === "sunder.stack.contributor"))
        throw new Error(`Unresolved Stack provider '${id}'.`);
    const { extensionMethods, ...other } = access;
    const rpcMethods = [...access.rpcMethods ?? [], ...extensionMethods ?? []].sort();
    validateUiServiceReferences(project.contracts, rpcMethods);
    if (access.desktop?.rpcMethods?.length)
      validateUiServiceReferences(project.contracts, [...rpcMethods, ...access.desktop.rpcMethods]);
    return { ...view, access: { ...other, rpcMethods } };
  });
  const uses = [...methods.keys()].sort().map(contractId => {
    const contract = project.contracts.find(c => c.descriptor.contractId === contractId)!;
    return { role: "ui", contractId, contractVersion: contract.descriptor.version, abiSha256: contract.abiSha256,
      required: project.config.providers.some(p => p.role === "runtime" && p.contractId === contractId),
      actions: [...methods.get(contractId)!].sort() };
  });
  return { uses, declaration: { protocol: "sunder.ui.v1", inventorySha256, requiredHostCapabilities: [...capabilities].sort(),
    views, links: ui.links ?? [] } };
}

export async function prepareUi(project: LoadedProject) {
  const { root, config: { ui } } = project;
  if (!ui) return undefined;
  const { inventory, files, icons } = await readBundle(root, ui);
  validatePortablePathCollisions([...icons.keys()]);
  for (const assets of Object.values(project.config.nativeAssets ?? {}))
    validatePortablePathCollisions([...icons.keys(), ...assets.map(asset => asset.targetPath)]);
  return {
    ...declare(project, ui, digest(inventory)),
    async write(staging: string): Promise<void> {
      const objects = resolve(staging, "ui/objects");
      await mkdir(objects, { recursive: true });
      await writeFile(resolve(staging, "ui/objects.json"), inventory, { flag: "wx" });
      const written = new Set<string>();
      for (const bytes of files.values()) {
        const hash = digest(bytes);
        if (written.has(hash)) continue;
        await writeFile(resolve(objects, hash), bytes, { flag: "wx" });
        written.add(hash);
      }
      for (const [icon, bytes] of icons) {
        const path = resolveInside(staging, `payload/shared/${icon}`, "UI icon");
        await mkdir(dirname(path), { recursive: true });
        await writeFile(path, bytes, { flag: "wx" });
      }
    },
    async revalidate(): Promise<void> {
      await validateUiOutput(root, project.config.outputDirectory);
      const current = await readBundle(root, ui);
      if (!inventory.equals(current.inventory) || [...icons].some(([name, data]) => !data.equals(current.icons.get(name)!)))
        throw new Error("The portable UI bundle changed during the build.");
      // Service analysis already compares the original config bytes at commit.
      if (!project.ownedRpc && JSON.stringify((await loadProjectConfiguration(root)).project.config) !== JSON.stringify(project.config))
        throw new Error("Portable package configuration changed during the build.");
    },
  };
}
