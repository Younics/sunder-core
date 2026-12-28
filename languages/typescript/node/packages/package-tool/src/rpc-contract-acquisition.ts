import { mkdtemp, open, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { cachePath, contractCacheFiles } from "./rpc-contract-cache";
import { inspectContractCandidate, type InspectedContractCandidate } from "./rpc-contract-candidate";
import { downloadResponse, type ContractRestoreOptions } from "./rpc-contract-restore";

/** Explicit authoring acquisition only; installation keeps shared/current-RID transport. */
export async function acquireContractCandidate(packageId: string, version: string, origin: string, options: ContractRestoreOptions): Promise<InspectedContractCandidate & { dispose(): Promise<void> }> {
  const temporary = await mkdtemp(join(tmpdir(), "sunder-authoring-candidate-"));
  const dispose = (): Promise<void> => rm(temporary, { recursive: true, force: true });
  try {
    const url = new URL(`api/v1/packages/${encodeURIComponent(packageId)}/versions/${encodeURIComponent(version)}/canonical`, origin);
    const path = join(await cachePath(temporary), "candidate.sunderpkg");
    await contractCacheFiles.safePath(path);
    const file = await open(path, "wx", 0o600);
    try {
      await downloadResponse(url, "application/octet-stream", 536_870_912, undefined, options.fetchImplementation ?? fetch,
        (chunk, signal) => file.writeFile(chunk, { signal }), options.signal, undefined, "package-api.package-not-found", options.allowDevelopmentRegistryOrigin);
    } finally { await file.close(); }
    options.signal?.throwIfAborted();
    return { ...await inspectContractCandidate(path, options.signal), dispose };
  } catch (error) { await dispose(); throw error; }
}
