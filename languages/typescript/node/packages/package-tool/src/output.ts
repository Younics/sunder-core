import { randomUUID } from "node:crypto";
import { lstatSync, readFileSync, readlinkSync, unlinkSync, type Stats } from "node:fs";
import {
  lstat,
  mkdir,
  open,
  readFile,
  readlink,
  readdir,
  rename,
  rm,
  stat,
  writeFile,
} from "node:fs/promises";
import { hostname, userInfo } from "node:os";
import { basename, dirname, isAbsolute, resolve } from "node:path";
import { createProcessStartIdentityProbe, ProcessStartIdentityError } from "./process-start-identity";

export const GENERATED_OUTPUT_MARKER_SUFFIX = ".sunder-generated-output";

const AGGREGATE_GENERATED_OUTPUT_MARKER_SUFFIX = ".sunder-aggregate-generated-output";
const DEVELOPMENT_IMPORTS_SUFFIX = ".imports.v1.json";
const LOCK_SUFFIX = ".sunder-output.lock";
const LOCK_OWNER_FILE = "owner.json";
const LOCK_TRANSITION_SUFFIX = ".transition";
const TARGET_LEAF_DISCOVERY_SUFFIX = ".sunder-target-leaf-container";
const DEFAULT_LOCK_WAIT_MILLISECONDS = 5 * 60_000;
const UNVERIFIABLE_OWNER_WAIT_MILLISECONDS = 1_000;
const RENAME_RETRY_MILLISECONDS = 1_000;
const TRANSACTION_SUFFIX = ".sunder-output-transaction.json";
const INSTALLED_SUFFIX = ".installed";
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/iu;
const GUID_PATTERN = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/iu;

export interface StagedOutput {
  readonly finalPath: string;
  readonly stagedPath: string;
}

export interface StagedGeneratedDirectory {
  readonly output: StagedOutput;
  readonly marker: StagedOutput;
}

interface LockOwner {
  readonly schemaVersion: 2;
  readonly token: string;
  readonly pid: number;
  readonly hostname: string;
  readonly processStartedAt: string;
  readonly platform: "linux" | "win32" | "darwin";
  readonly processMarkerPath: string;
  readonly processMarkerToken: string;
  readonly linuxBootId: string | null;
  readonly linuxPidNamespace: string | null;
  readonly acquiredAt: string;
}

interface ProcessMarker {
  readonly schemaVersion: 1;
  readonly token: string;
  readonly pid: number;
  readonly hostname: string;
  readonly processStartedAt: string;
  readonly platform: "linux" | "win32" | "darwin";
  readonly linuxBootId: string | null;
  readonly linuxPidNamespace: string | null;
  readonly createdAt: string;
}

interface ProcessMarkerRegistration {
  readonly path: string;
  readonly marker: ProcessMarker;
  ownedDirectoryCount: number;
}

interface OwnedDirectory {
  readonly path: string;
  readonly token: string;
  readonly processMarker: ProcessMarkerRegistration;
  markerReleased: boolean;
}

interface OwnerInspection {
  readonly state: "alive" | "dead" | "unknown" | "unverifiable";
  readonly diagnostic?: string;
}

interface TransactionOutput {
  readonly finalPath: string;
  readonly stagedPath: string;
  readonly backupPath: string;
  readonly existed: boolean;
}

interface OutputTransaction {
  readonly schemaVersion: 1;
  readonly token: string;
  readonly coordinatorPath: string;
  readonly outputs: readonly TransactionOutput[];
}

export async function withOutputLocks<T>(
  paths: readonly string[],
  operation: () => Promise<T>,
  waitMilliseconds = DEFAULT_LOCK_WAIT_MILLISECONDS,
): Promise<T> {
  const keys = [...new Map(paths.map((path) => { const key = resolve(path); return [process.platform === "win32" ? key.toLowerCase() : key, key]; })).values()].sort(pathOrder);
  return withOutputLeases(keys, async () => {
    await recoverOutputTransactions(keys);
    await cleanupOrphanedOutputArtifacts(keys);
    return operation();
  }, waitMilliseconds);
}

/** Mutual exclusion only. Authored baselines MUST NOT enter generated recovery/sweeps. */
export async function withOutputLeases<T>(
  paths: readonly string[],
  operation: () => Promise<T>,
  waitMilliseconds = DEFAULT_LOCK_WAIT_MILLISECONDS,
): Promise<T> {
  if (!Number.isSafeInteger(waitMilliseconds) || waitMilliseconds <= 0) {
    throw new Error("Generated output lock waitMilliseconds must be a positive safe integer.");
  }
  const unique = new Map<string, string>();
  for (const path of paths.map((item) => resolve(item))) {
    unique.set(process.platform === "win32" ? path.toLowerCase() : path, path);
  }
  const keys = [...unique.values()].sort(pathOrder);
  if (keys.length > 0) await currentProcessMarker();
  const locks: OwnedDirectory[] = [];
  const deadline = Date.now() + waitMilliseconds;
  let operationFailed = false;
  let operationError: unknown;
  try {
    for (const key of keys) locks.push(await acquireOutputLock(key, deadline, waitMilliseconds));
    return await operation();
  } catch (error) {
    operationFailed = true;
    operationError = error;
    throw error;
  } finally {
    const releaseErrors: unknown[] = [];
    for (const lock of locks.reverse()) {
      try {
        await releaseOutputLock(lock, waitMilliseconds);
      } catch (error) {
        releaseErrors.push(error);
      }
    }
    if (releaseErrors.length > 0) {
      throw new AggregateError(
        operationFailed ? [operationError, ...releaseErrors] : releaseErrors,
        "One or more generated output locks could not be released safely.",
      );
    }
  }
}

export function targetLeafDiscoveryKey(directory: string): string {
  return `${resolve(directory)}${TARGET_LEAF_DISCOVERY_SUFFIX}`;
}

export async function assertReplaceableGeneratedDirectory(path: string, allowUnmarked = false): Promise<void> {
  const output = await tryLstat(path);
  const marker = await tryLstat(markerPath(path));
  if (marker !== undefined && (!marker.isFile() || marker.isSymbolicLink())) {
    throw new Error(`Generated output marker '${markerPath(path)}' must be a regular file.`);
  }
  if (output === undefined) return;
  if (!output.isDirectory() || output.isSymbolicLink()) {
    throw new Error(`Refusing to replace generated output '${path}' because it is not a regular directory.`);
  }
  if (allowUnmarked) return;
  if (marker === undefined) {
    throw new Error(`Refusing to replace unmarked generated output '${path}'.`);
  }
}

export async function assertReplaceableGeneratedFile(path: string, label = "generated output"): Promise<void> {
  const output = await tryLstat(path);
  if (output !== undefined && (!output.isFile() || output.isSymbolicLink())) {
    throw new Error(`Refusing to replace ${label} '${path}' because it is not a regular file.`);
  }
}

export async function stageGeneratedDirectory(
  path: string,
  markerContent: string,
  populate: (stagingPath: string) => Promise<void>,
): Promise<StagedGeneratedDirectory> {
  await mkdir(dirname(path), { recursive: true });
  const stagedPath = `${path}.stage-${randomUUID()}`;
  const stagedMarkerPath = markerPath(stagedPath);
  await mkdir(stagedPath);
  try {
    await populate(stagedPath);
    await writeFile(stagedMarkerPath, markerContent, "utf8");
    return {
      output: { finalPath: path, stagedPath },
      marker: { finalPath: markerPath(path), stagedPath: stagedMarkerPath },
    };
  } catch (error) {
    await rm(stagedPath, { recursive: true, force: true });
    await rm(stagedMarkerPath, { force: true });
    throw error;
  }
}

export async function commitStagedOutputs(outputs: readonly StagedOutput[]): Promise<void> {
  if (outputs.length === 0) return;
  const token = randomUUID();
  const coordinatorPath = resolve(outputs[0]!.finalPath);
  const journalPath = transactionPath(coordinatorPath);
  const installedPath = `${journalPath}${INSTALLED_SUFFIX}`;
  const transactionOutputs: TransactionOutput[] = [];
  for (const output of outputs) {
    const finalPath = resolve(output.finalPath);
    const stagedPath = resolve(output.stagedPath);
    const stagedEntry = await tryLstat(stagedPath);
    if (stagedEntry === undefined) {
      throw new Error(`Staged generated output '${stagedPath}' is missing.`);
    }
    const markerSidecar = isMarkerSidecarPath(finalPath);
    if (markerSidecar && (!stagedEntry.isFile() || stagedEntry.isSymbolicLink())) {
      throw new Error(`Staged generated output marker '${stagedPath}' must be a regular file.`);
    }
    const finalEntry = await tryLstat(finalPath);
    if (markerSidecar && finalEntry !== undefined && (!finalEntry.isFile() || finalEntry.isSymbolicLink())) {
      throw new Error(`Generated output marker '${finalPath}' must be a regular file.`);
    }
    await mkdir(dirname(finalPath), { recursive: true });
    transactionOutputs.push({
      finalPath,
      stagedPath,
      backupPath: `${finalPath}.backup-${token}`,
      existed: finalEntry !== undefined,
    });
  }
  const transaction: OutputTransaction = {
    schemaVersion: 1,
    token,
    coordinatorPath,
    outputs: transactionOutputs,
  };
  const journalStagingPath = `${journalPath}.write-${randomUUID()}`;
  let journalCreated = false;
  try {
    if (await tryLstat(journalPath) !== undefined) throw new Error("An output transaction still requires recovery.");
    await writeDurableFile(journalStagingPath, `${JSON.stringify(transaction, null, 2)}\n`);
    await rename(journalStagingPath, journalPath);
    journalCreated = true;
    for (const output of transactionOutputs) {
      if (output.existed) await retryDeniedRename(() => rename(output.finalPath, output.backupPath));
    }
    for (const output of transactionOutputs) await rename(output.stagedPath, output.finalPath);
    await writeDurableFile(installedPath, `${token}\n`);
    await finalizeTransaction(transaction, journalPath, installedPath);
  } catch (error) {
    await rm(journalStagingPath, { force: true }).catch(() => undefined);
    const rollbackErrors: unknown[] = [];
    try {
      if (journalCreated && await tryLstat(journalPath) !== undefined) {
        const installedToken = await readTextIfPresent(installedPath);
        if (installedToken?.trim() !== token) {
          await rollbackTransaction(transaction, journalPath, installedPath);
        }
      }
    } catch (rollbackError) {
      rollbackErrors.push(rollbackError);
    }
    if (rollbackErrors.length > 0) {
      throw new AggregateError([error, ...rollbackErrors], "Generated output replacement failed and could not be fully rolled back.");
    }
    throw error;
  }
}

export async function cleanupStagedOutputs(outputs: readonly StagedOutput[]): Promise<void> {
  // An incomplete rollback still needs its stages as evidence of which
  // renames succeeded. Leave the entire set to journal recovery.
  if (outputs.length && await tryLstat(transactionPath(outputs[0]!.finalPath)) !== undefined) return;
  await Promise.all(outputs.map(async (output) => {
    try {
      if (isMarkerSidecarPath(resolve(output.finalPath))) {
        await assertOptionalRegularFile(output.stagedPath, "staged generated output marker");
        await rm(output.stagedPath, { force: true });
      } else {
        await rm(output.stagedPath, { recursive: true, force: true });
      }
    } catch {
      // Preserve the primary output result or failure.
    }
  }));
}

export function markerPath(path: string): string {
  return `${path}${GENERATED_OUTPUT_MARKER_SUFFIX}`;
}

async function acquireOutputLock(key: string, deadline: number, waitMilliseconds: number): Promise<OwnedDirectory> {
  const lockPath = `${key}${LOCK_SUFFIX}`;
  await mkdir(dirname(lockPath), { recursive: true });
  let unverifiableSince: number | undefined;
  let waitReason = "";
  const reportedWait = new Set<string>();
  while (true) {
    throwIfLockTimedOut(deadline, waitMilliseconds, lockPath, waitReason);
    let acquired: OwnedDirectory | undefined;
    let quarantinePath: string | undefined;
    const finishTransition = await beginTransition(lockPath, deadline, waitMilliseconds);
    try {
      const lockEntry = await tryLstat(lockPath);
      if (lockEntry === undefined) {
        acquired = await tryPublishOwnedDirectory(lockPath, deadline);
        if (acquired === undefined) {
          throw new Error(`Generated output lock '${lockPath}' changed while its transition guard was held.`);
        }
      } else {
        await ensureRegularDirectory(lockPath, "generated output lock");
        const candidate = await readDirectoryOwner(lockPath);
        throwIfLockTimedOut(deadline, waitMilliseconds, lockPath, waitReason);
        const inspection = candidate === undefined ? { state: "unverifiable" as const } : await getOwnerState(candidate, deadline);
        const { state } = inspection;
        unverifiableSince = checkUnverifiableOwner(state, unverifiableSince, deadline, waitMilliseconds, lockPath);
        if (candidate !== undefined && (state === "alive" || state === "unknown")) {
          const reason = `Owner PID ${candidate.pid}: ${state}.${inspection.diagnostic === undefined ? "" : ` ${inspection.diagnostic}`}`;
          const identity = `${candidate.token}:${state}`;
          if (!reportedWait.has(identity)) {
            process.stderr.write(`Waiting for generated output lock ${JSON.stringify(lockPath)}. ${reason} Existing output is preserved.\n`);
            reportedWait.add(identity);
          }
          waitReason = reason;
        }
        if (candidate !== undefined && state === "dead") {
          const current = await readDirectoryOwner(lockPath);
          if (current?.token === candidate.token) {
            const candidateQuarantine = `${lockPath}.stale-${candidate.token}-${randomUUID()}`;
            if (await tryRenameDirectory(lockPath, candidateQuarantine, deadline)) quarantinePath = candidateQuarantine;
          }
        }
      }
    } finally {
      await finishTransition();
    }
    if (quarantinePath !== undefined) {
      await rm(quarantinePath, { recursive: true, force: true }).catch(() => undefined);
    }
    if (acquired !== undefined) return acquired;
    throwIfLockTimedOut(deadline, waitMilliseconds, lockPath, waitReason);
    await delay(25 + Math.floor(Math.random() * 75));
  }
}

async function releaseOutputLock(lock: OwnedDirectory, waitMilliseconds: number): Promise<void> {
  const deadline = Date.now() + waitMilliseconds;
  while (true) {
    let quarantinePath: string | undefined;
    let ownerUnreadable = false;
    const finishTransition = await beginTransition(lock.path, deadline, waitMilliseconds);
    try {
      const current = await readDirectoryOwner(lock.path);
      if (current === undefined) {
        if (await tryLstat(lock.path) === undefined) {
          releaseProcessMarkerOwnership(lock);
          return;
        }
        ownerUnreadable = true;
      } else if (current.token !== lock.token) {
        releaseProcessMarkerOwnership(lock);
        return;
      }
      if (!ownerUnreadable) {
        const verified = await readDirectoryOwner(lock.path);
        if (verified === undefined) {
          if (await tryLstat(lock.path) === undefined) {
            releaseProcessMarkerOwnership(lock);
            return;
          }
          ownerUnreadable = true;
        } else if (verified.token !== lock.token) {
          releaseProcessMarkerOwnership(lock);
          return;
        }
      }
      if (!ownerUnreadable) {
        const candidateQuarantine = `${lock.path}.release-${lock.token}-${randomUUID()}`;
        if (await tryRenameDirectory(lock.path, candidateQuarantine, deadline)) quarantinePath = candidateQuarantine;
      }
    } finally {
      await finishTransition();
    }
    if (quarantinePath !== undefined) {
      await rm(quarantinePath, { recursive: true, force: true }).catch(() => undefined);
      releaseProcessMarkerOwnership(lock);
      return;
    }
    throwIfLockTimedOut(deadline, waitMilliseconds, lock.path);
    await delay(25 + Math.floor(Math.random() * 75));
  }
}

// Same-process writers share an event loop. A synchronous compiler pass can
// delay a losing Windows rename until the winning guard has already moved.
// Serialize just the transition; every writer still takes the filesystem lock.
const localTransitions = new Set<string>();

async function beginTransition(lockPath: string, deadline: number, waitMilliseconds: number): Promise<() => Promise<void>> {
  const key = process.platform === "win32" ? lockPath.toLowerCase() : lockPath;
  while (localTransitions.has(key)) {
    throwIfLockTimedOut(deadline, waitMilliseconds, lockPath);
    await delay(Math.min(25, deadline - Date.now()));
  }
  throwIfLockTimedOut(deadline, waitMilliseconds, lockPath);
  localTransitions.add(key);
  try {
    const guard = await acquireTransitionGuard(lockPath, deadline, waitMilliseconds);
    return async () => {
      try {
        await releaseTransitionGuard(guard, deadline, waitMilliseconds);
      } finally {
        localTransitions.delete(key);
      }
    };
  } catch (error) {
    localTransitions.delete(key);
    throw error;
  }
}

async function acquireTransitionGuard(
  lockPath: string,
  deadline: number,
  waitMilliseconds: number,
): Promise<OwnedDirectory> {
  const guardPath = `${lockPath}${LOCK_TRANSITION_SUFFIX}`;
  let unverifiableSince: number | undefined;
  while (true) {
    const owned = await tryPublishOwnedDirectory(guardPath, deadline);
    if (owned !== undefined) return owned;
    const guardEntry = await tryLstat(guardPath);
    if (guardEntry === undefined) {
      throwIfLockTimedOut(deadline, waitMilliseconds, guardPath);
      continue;
    }
    if (!guardEntry.isDirectory() || guardEntry.isSymbolicLink()) {
      throw new Error(`The generated output transition guard '${guardPath}' is not a regular directory.`);
    }
    const candidate = await readDirectoryOwner(guardPath);
    const { state } = candidate === undefined ? { state: "unverifiable" as const } : await getOwnerState(candidate, deadline);
    unverifiableSince = checkUnverifiableOwner(state, unverifiableSince, deadline, waitMilliseconds, guardPath);
    if (candidate !== undefined && state === "dead") {
      const current = await readDirectoryOwner(guardPath);
      if (current?.token === candidate.token) {
        // The nonempty token tombstone permanently fences contenders that paused
        // after reading this dead guard but before attempting the same rename.
        const tombstonePath = `${guardPath}.stale-${candidate.token}`;
        if (await tryLstat(tombstonePath) === undefined) {
          await tryRenameDirectory(guardPath, tombstonePath, deadline);
        }
      }
    }
    throwIfLockTimedOut(deadline, waitMilliseconds, guardPath);
    await delay(25 + Math.floor(Math.random() * 75));
  }
}

async function releaseTransitionGuard(
  guard: OwnedDirectory,
  deadline: number,
  waitMilliseconds: number,
): Promise<void> {
  while (true) {
    const current = await readDirectoryOwner(guard.path);
    if (current === undefined) {
      if (await tryLstat(guard.path) === undefined) {
        releaseProcessMarkerOwnership(guard);
        return;
      }
      throwIfLockTimedOut(deadline, waitMilliseconds, guard.path);
      await delay(25 + Math.floor(Math.random() * 75));
      continue;
    }
    if (current.token !== guard.token) {
      releaseProcessMarkerOwnership(guard);
      return;
    }
    const verified = await readDirectoryOwner(guard.path);
    if (verified === undefined) {
      if (await tryLstat(guard.path) === undefined) {
        releaseProcessMarkerOwnership(guard);
        return;
      }
      throwIfLockTimedOut(deadline, waitMilliseconds, guard.path);
      await delay(25 + Math.floor(Math.random() * 75));
      continue;
    }
    if (verified.token !== guard.token) {
      releaseProcessMarkerOwnership(guard);
      return;
    }
    const releasePath = `${guard.path}.guard-release-${guard.token}`;
    if (await tryRenameDirectory(guard.path, releasePath, deadline)) {
      await rm(releasePath, { recursive: true, force: true }).catch(() => undefined);
      releaseProcessMarkerOwnership(guard);
      return;
    }
    throwIfLockTimedOut(deadline, waitMilliseconds, guard.path);
    await delay(25 + Math.floor(Math.random() * 75));
  }
}

async function tryPublishOwnedDirectory(path: string, deadline: number): Promise<OwnedDirectory | undefined> {
  const processMarker = await currentProcessMarker();
  const owner = createLockOwner(processMarker);
  const candidatePath = `${path}.candidate-${owner.token}`;
  await mkdir(dirname(path), { recursive: true });
  await mkdir(candidatePath);
  let retained = false;
  let published = false;
  try {
    await writeDurableFile(resolve(candidatePath, LOCK_OWNER_FILE), `${JSON.stringify(owner, null, 2)}\n`);
    retainProcessMarkerOwnership(processMarker);
    retained = true;
    published = await retryDeniedRename(async () => {
      try {
        await rename(candidatePath, path);
        return true;
      } catch (error) {
        // A competing guard may have been released between rename and lstat.
        // If it still exists, inspect its owner through the normal lock path.
        if (["EEXIST", "ENOTEMPTY"].includes((error as NodeJS.ErrnoException).code ?? "")) return false;
        if (await tryLstat(path) !== undefined) return false;
        throw error;
      }
    }, deadline);
    if (!published) return undefined;
    return { path, token: owner.token, processMarker, markerReleased: false };
  } finally {
    if (retained && !published) decrementProcessMarkerOwnership(processMarker);
    await rm(candidatePath, { recursive: true, force: true }).catch(() => undefined);
  }
}

function createLockOwner(processMarker: ProcessMarkerRegistration): LockOwner {
  const marker = processMarker.marker;
  return {
    schemaVersion: 2,
    token: randomUUID(),
    pid: marker.pid,
    hostname: marker.hostname,
    processStartedAt: marker.processStartedAt,
    platform: marker.platform,
    processMarkerPath: processMarker.path,
    processMarkerToken: marker.token,
    linuxBootId: marker.linuxBootId,
    linuxPidNamespace: marker.linuxPidNamespace,
    acquiredAt: new Date().toISOString(),
  };
}

async function readDirectoryOwner(directory: string): Promise<LockOwner | undefined> {
  return await readLockOwner(resolve(directory, LOCK_OWNER_FILE));
}

async function readLockOwner(path: string): Promise<LockOwner | undefined> {
  try {
    const entry = await tryLstat(path);
    if (entry === undefined || !entry.isFile() || entry.isSymbolicLink()) return undefined;
    const value = JSON.parse(await readFile(path, "utf8")) as Partial<LockOwner>;
    if (value.schemaVersion !== 2
      || typeof value.token !== "string"
      || !UUID_PATTERN.test(value.token)
      || !Number.isSafeInteger(value.pid)
      || value.pid! <= 0
      || typeof value.hostname !== "string"
      || value.hostname.length === 0
      || typeof value.processStartedAt !== "string"
      || value.processStartedAt.length === 0
      || !isSupportedLockPlatform(value.platform)
      || typeof value.processMarkerPath !== "string"
      || value.processMarkerPath.length === 0
      || typeof value.processMarkerToken !== "string"
      || !UUID_PATTERN.test(value.processMarkerToken)
      || !validLinuxProof(value.platform, value.linuxBootId, value.linuxPidNamespace)
      || typeof value.acquiredAt !== "string") return undefined;
    return value as LockOwner;
  } catch (error) {
    if (["ENOENT", "EISDIR", "SyntaxError"].includes((error as NodeJS.ErrnoException).code ?? (error as Error).name)) return undefined;
    return undefined;
  }
}

async function getOwnerState(owner: LockOwner, deadline: number): Promise<OwnerInspection> {
  if (!await hasValidLocalProcessMarker(owner)) return { state: "unverifiable" };
  const actual = await processIdentity.ownerIdentity(owner.pid, deadline - Date.now());
  if (actual.state === "absent") return { state: "dead" };
  if (actual.state === "unknown") return actual;
  if (actual.identity !== owner.processStartedAt) return { state: "dead" };
  return { state: owner.platform === "darwin" ? "unknown" : "alive" };
}

async function ensureRegularDirectory(path: string, label: string): Promise<void> {
  const entry = await tryLstat(path);
  if (entry === undefined || !entry.isDirectory() || entry.isSymbolicLink()) {
    throw new Error(`The ${label} '${path}' is not a regular directory.`);
  }
}

// A closing Windows handle can briefly prevent moving an output or its lock.
// Start the retry window at the first denial, capped by the original lock
// deadline. Time spent awaiting the initial result isn't a retry.
async function retryDeniedRename<T>(move: () => Promise<T>, deadline = Infinity): Promise<T> {
  let retryUntil: number | undefined;
  while (true) {
    try {
      return await move();
    } catch (error) {
      const code = (error as NodeJS.ErrnoException).code ?? "";
      if (!["EACCES", "EPERM"].includes(code)) throw error;
      const now = performance.now();
      retryUntil ??= now + Math.min(RENAME_RETRY_MILLISECONDS, deadline - Date.now());
      const remaining = retryUntil - now;
      if (remaining <= 0) throw error;
      await delay(Math.min(remaining, 25 + Math.floor(Math.random() * 75)));
      if (performance.now() >= retryUntil || Date.now() >= deadline) throw error;
    }
  }
}

async function tryRenameDirectory(source: string, destination: string, deadline: number): Promise<boolean> {
  try {
    await retryDeniedRename(() => rename(source, destination), deadline);
    return true;
  } catch (error) {
    const code = (error as NodeJS.ErrnoException).code ?? "";
    if (["ENOENT", "EEXIST", "ENOTEMPTY"].includes(code)) return false;
    if (!["EACCES", "EPERM"].includes(code)) throw error;
    throw new Error(`Cannot retire generated output lock ${JSON.stringify(source)}: ${code}. `
      + "The filesystem denied the rename (permissions or an open handle). Close processes holding this lock directory and retry. "
      + "The lock was preserved; do not delete the generated output.", { cause: error });
  }
}

function throwIfLockTimedOut(deadline: number, waitMilliseconds: number, path: string, reason = ""): void {
  if (Date.now() >= deadline) {
    throw new Error(`Timed out after ${waitMilliseconds} ms waiting for generated output lock '${path}'.${reason === "" ? "" : ` ${reason}`}`);
  }
}

function checkUnverifiableOwner(state: string, since: number | undefined, deadline: number, waitMilliseconds: number, path: string): number | undefined {
  if (state !== "unverifiable") return undefined;
  const started = since ?? performance.now();
  throwIfLockTimedOut(deadline, waitMilliseconds, path);
  if (performance.now() - started >= UNVERIFIABLE_OWNER_WAIT_MILLISECONDS) {
    throw new Error(`Generated output lock '${path}' has unverifiable ownership evidence (possibly a legacy Worker temp marker). `
      + "The lock was preserved; PID or age alone is not safe recovery authority. Inspect its owner.json and independently confirm "
      + "that no producer uses this output before moving only this lock directory aside and retrying. Do not remove the generated output.");
  }
  return started;
}

const processIdentity = createProcessStartIdentityProbe();
let currentHostIdentityPromise: Promise<Pick<ProcessMarker, "hostname" | "platform" | "linuxBootId" | "linuxPidNamespace">> | undefined;
let currentProcessMarkerPromise: Promise<ProcessMarkerRegistration> | undefined;

function currentProcessMarker(): Promise<ProcessMarkerRegistration> {
  if (currentProcessMarkerPromise === undefined) {
    const pending = createProcessMarker();
    currentProcessMarkerPromise = pending;
    void pending.catch((error: unknown) => {
      // Identity failed before createProcessMarker could write any marker.
      if (error instanceof ProcessStartIdentityError && currentProcessMarkerPromise === pending) currentProcessMarkerPromise = undefined;
    });
  }
  return currentProcessMarkerPromise;
}

async function createProcessMarker(): Promise<ProcessMarkerRegistration> {
  const [processStartedAt, hostIdentity] = await Promise.all([
    processIdentity.currentIdentity(),
    currentHostIdentity(),
  ]);
  const token = randomUUID();
  const marker: ProcessMarker = {
    schemaVersion: 1,
    token,
    pid: process.pid,
    hostname: hostIdentity.hostname,
    processStartedAt,
    platform: hostIdentity.platform,
    linuxBootId: hostIdentity.linuxBootId,
    linuxPidNamespace: hostIdentity.linuxPidNamespace,
    createdAt: new Date().toISOString(),
  };
  const root = processMarkerRoot();
  const path = resolve(root, `${token}.json`);
  await ensureMarkerAncestors(root);
  await mkdir(root, { recursive: true, mode: 0o700 });
  await ensureRegularDirectory(root, "generated output process marker root");
  await ensurePrivateMarkerRoot(root);
  await writeDurableFile(path, `${JSON.stringify(marker, null, 2)}\n`, 0o600);
  const registration: ProcessMarkerRegistration = { path, marker, ownedDirectoryCount: 0 };
  process.once("exit", () => cleanupProcessMarkerAtExit(registration));
  return registration;
}

function currentHostIdentity(): Promise<Pick<ProcessMarker, "hostname" | "platform" | "linuxBootId" | "linuxPidNamespace">> {
  currentHostIdentityPromise ??= readCurrentHostIdentity();
  return currentHostIdentityPromise;
}

async function readCurrentHostIdentity(): Promise<Pick<ProcessMarker, "hostname" | "platform" | "linuxBootId" | "linuxPidNamespace">> {
  if (!isSupportedLockPlatform(process.platform)) {
    throw new Error("Generated output process identity is unavailable on this operating system.");
  }
  const currentHostname = canonicalHostname(hostname());
  if (currentHostname.length === 0) throw new Error("Could not establish the current host identity for generated output locking.");
  if (process.platform !== "linux") {
    return { hostname: currentHostname, platform: process.platform, linuxBootId: null, linuxPidNamespace: null };
  }
  const [bootIdText, pidNamespace] = await Promise.all([
    readFile("/proc/sys/kernel/random/boot_id", "utf8"),
    readlink("/proc/self/ns/pid"),
  ]);
  const linuxBootId = bootIdText.trim().toLowerCase();
  if (!GUID_PATTERN.test(linuxBootId) || !/^pid:\[\d+\]$/u.test(pidNamespace)) {
    throw new Error("Could not establish the current Linux boot and PID namespace identity for generated output locking.");
  }
  return { hostname: currentHostname, platform: process.platform, linuxBootId, linuxPidNamespace: pidNamespace };
}

async function hasValidLocalProcessMarker(owner: LockOwner): Promise<boolean> {
  try {
    // Do not follow a path supplied by owner.json. Only the private, stable
    // process-marker root can establish ownership.
    const markerRoot = processMarkerRoot();
    if (pathOrder(normalizeMarkerPath(owner.processMarkerPath), resolve(markerRoot, `${owner.processMarkerToken}.json`)) !== 0) return false;
    await ensureMarkerAncestors(markerRoot);
    await ensurePrivateMarkerRoot(markerRoot);
    const rootEntry = await tryLstat(markerRoot);
    if (rootEntry === undefined || !rootEntry.isDirectory() || rootEntry.isSymbolicLink()) return false;
    const expectedMarkerPath = resolve(markerRoot, `${owner.processMarkerToken}.json`);
    if (pathOrder(normalizeMarkerPath(owner.processMarkerPath), expectedMarkerPath) !== 0) return false;
    const entry = await tryLstat(expectedMarkerPath);
    if (entry === undefined || !entry.isFile() || entry.isSymbolicLink()) return false;
    const marker = JSON.parse(await readFile(expectedMarkerPath, "utf8")) as Partial<ProcessMarker>;
    if (marker.schemaVersion !== 1
      || marker.token !== owner.processMarkerToken
      || marker.pid !== owner.pid
      || marker.hostname !== owner.hostname
      || marker.processStartedAt !== owner.processStartedAt
      || marker.platform !== owner.platform
      || marker.linuxBootId !== owner.linuxBootId
      || marker.linuxPidNamespace !== owner.linuxPidNamespace
      || typeof marker.createdAt !== "string") return false;
    const local = await currentHostIdentity();
    return local.platform === owner.platform
      && canonicalHostname(local.hostname) === canonicalHostname(owner.hostname)
      && local.linuxBootId === owner.linuxBootId
      && local.linuxPidNamespace === owner.linuxPidNamespace;
  } catch {
    return false;
  }
}

function isSupportedLockPlatform(value: unknown): value is ProcessMarker["platform"] {
  return value === "linux" || value === "win32" || value === "darwin";
}

function canonicalHostname(value: string): string {
  const normalized = value.trim().replace(/\.$/u, "").toLowerCase();
  return normalized.endsWith(".local") ? normalized.slice(0, -".local".length) : normalized;
}

function validLinuxProof(
  platform: ProcessMarker["platform"],
  bootId: string | null | undefined,
  pidNamespace: string | null | undefined,
): boolean {
  return platform === "linux"
    ? typeof bootId === "string" && GUID_PATTERN.test(bootId) && typeof pidNamespace === "string" && /^pid:\[\d+\]$/u.test(pidNamespace)
    : bootId === null && pidNamespace === null;
}

function processMarkerRoot(): string {
  // Match GeneratedOutputLock.cs. HOME/USERPROFILE may be an isolated Maker
  // configuration directory; only the OS account home is shared with Shell.
  const home = userInfo().homedir;
  if (!isAbsolute(home)) throw new Error("Could not establish a private user profile for generated output locking.");
  return normalizeMarkerPath(resolve(home, ".sunder", "generated-output", "processes"));
}

function normalizeMarkerPath(path: string): string {
  const full = resolve(path);
  if (process.platform === "darwin") {
    for (const name of ["var", "tmp", "etc"]) {
      const alias = `/${name}`;
      if (full === alias || full.startsWith(`${alias}/`)) {
        try {
          if (readlinkSync(alias) === `private/${name}` || readlinkSync(alias) === `/private/${name}`) return `/private${full}`;
        } catch { /* An unverified system alias is not trusted. */ }
      }
    }
  }
  return full;
}

async function ensureMarkerAncestors(path: string): Promise<void> {
  for (let current = normalizeMarkerPath(path); ; current = dirname(current)) {
    const entry = await tryLstat(current);
    if (entry !== undefined && (!entry.isDirectory() || entry.isSymbolicLink())) {
      throw new Error(`Generated output process marker ancestor '${current}' is not a regular directory.`);
    }
    if (dirname(current) === current) return;
  }
}

async function ensurePrivateMarkerRoot(root: string): Promise<void> {
  if (process.platform === "win32") return; // User profile directories inherit the user's ACL.
  const home = normalizeMarkerPath(userInfo().homedir);
  for (let current = root; ; current = dirname(current)) {
    const entry = await lstat(current);
    if ((entry.mode & (current === root ? 0o077 : 0o022)) !== 0 || entry.uid !== process.getuid!()) {
      throw new Error(`Generated output process marker directory '${current}' must be private to the current user (root mode 0700).`);
    }
    if (pathOrder(current, home) === 0) return;
    if (dirname(current) === current) throw new Error("Generated output process marker root is outside the user profile.");
  }
}

function retainProcessMarkerOwnership(registration: ProcessMarkerRegistration): void {
  registration.ownedDirectoryCount++;
}

function decrementProcessMarkerOwnership(registration: ProcessMarkerRegistration): void {
  if (registration.ownedDirectoryCount <= 0) throw new Error("Generated output process marker ownership underflowed.");
  registration.ownedDirectoryCount--;
}

function releaseProcessMarkerOwnership(owned: OwnedDirectory): void {
  if (owned.markerReleased) return;
  owned.markerReleased = true;
  decrementProcessMarkerOwnership(owned.processMarker);
}

function cleanupProcessMarkerAtExit(registration: ProcessMarkerRegistration): void {
  if (registration.ownedDirectoryCount !== 0) return;
  try {
    const entry = lstatSync(registration.path);
    if (!entry.isFile() || entry.isSymbolicLink()) return;
    const marker = JSON.parse(readFileSync(registration.path, "utf8")) as Partial<ProcessMarker>;
    if (marker.schemaVersion === 1 && marker.token === registration.marker.token) unlinkSync(registration.path);
  } catch {
    // A missing or replaced marker must not be modified during process shutdown.
  }
}

async function recoverOutputTransactions(protectedPaths: readonly string[]): Promise<void> {
  for (const coordinatorPath of protectedPaths) {
    const journalPath = transactionPath(coordinatorPath);
    const journal = await tryLstat(journalPath);
    if (journal === undefined) continue;
    if (!journal.isFile() || journal.isSymbolicLink() || journal.size > 1024 * 1024)
      throw new Error(`Invalid generated output transaction journal '${journalPath}'.`);
    const transaction = await readTransaction(journalPath, protectedPaths);
    const installedPath = `${journalPath}${INSTALLED_SUFFIX}`;
    const installedToken = await readTextIfPresent(installedPath);
    if (installedToken?.trim() === transaction.token) {
      await finalizeTransaction(transaction, journalPath, installedPath);
    } else {
      await rollbackTransaction(transaction, journalPath, installedPath);
    }
  }
}

// Node stages use UUIDs with hyphens; .NET stages use 32 hexadecimal digits.
// A filename prefix alone never establishes ownership of a sibling.
function temporary(path: string, prefix: string): boolean {
  if (!path.startsWith(prefix)) return false;
  const token = path.slice(prefix.length);
  return UUID_PATTERN.test(token) || /^[0-9a-f]{32}$/iu.test(token);
}

function staged(path: string, output: string): boolean {
  return temporary(path, `${output}.stage-`)
    || output.endsWith(GENERATED_OUTPUT_MARKER_SUFFIX) && path.endsWith(GENERATED_OUTPUT_MARKER_SUFFIX)
      && temporary(path.slice(0, -GENERATED_OUTPUT_MARKER_SUFFIX.length), `${output.slice(0, -GENERATED_OUTPUT_MARKER_SUFFIX.length)}.stage-`);
}

async function readTransaction(path: string, protectedPaths: readonly string[]): Promise<OutputTransaction> {
  let value: Partial<OutputTransaction>;
  try {
    const { parseContractWireJson } = await import("./rpc-contract-lock.js");
    value = parseContractWireJson(await readFile(path), 1024 * 1024) as Partial<OutputTransaction>;
  } catch (error) {
    throw new Error(`Generated output transaction journal '${path}' is unreadable; refusing unsafe recovery.`, { cause: error });
  }
  if (!value || value.schemaVersion !== 1 || Object.keys(value).length !== 4
    || typeof value.token !== "string"
    || !UUID_PATTERN.test(value.token)
    || typeof value.coordinatorPath !== "string"
    || resolve(value.coordinatorPath) !== value.coordinatorPath
    || transactionPath(resolve(value.coordinatorPath)) !== path
    || !Array.isArray(value.outputs)
    || value.outputs.length === 0) {
    throw new Error(`Generated output transaction journal '${path}' is invalid; refusing unsafe recovery.`);
  }
  const allowed = new Set(protectedPaths.flatMap((item) => [
    resolve(item),
    resolve(markerPath(item)),
    resolve(`${item}${AGGREGATE_GENERATED_OUTPUT_MARKER_SUFFIX}`),
    ...(basename(resolve(item)) === "sunder-dev" ? [resolve(`${item}${DEVELOPMENT_IMPORTS_SUFFIX}`)] : []),
  ]));
  const seen = new Set<string>();
  for (const raw of value.outputs) {
    const output = raw as Partial<TransactionOutput>;
    const finalPath = typeof output?.finalPath === "string" ? resolve(output.finalPath) : "";
    if (typeof output?.finalPath !== "string"
      || output.finalPath !== finalPath || Object.keys(output).length !== 4
      || typeof output.stagedPath !== "string"
      || typeof output.backupPath !== "string"
      || typeof output.existed !== "boolean"
      || !allowed.has(finalPath)
      || seen.has(finalPath) || seen.size === 0 && finalPath !== resolve(value.coordinatorPath)
      || resolve(output.stagedPath) !== output.stagedPath
      || !staged(output.stagedPath, finalPath)
      || output.backupPath !== `${finalPath}.backup-${value.token}`) {
      throw new Error(`Generated output transaction journal '${path}' contains unsafe paths; refusing recovery.`);
    }
    seen.add(finalPath);
    if (isMarkerSidecarPath(finalPath)) {
      await assertOptionalRegularFile(finalPath, "generated output marker");
      await assertOptionalRegularFile(output.stagedPath, "staged generated output marker");
      await assertOptionalRegularFile(output.backupPath, "backed-up generated output marker");
    }
  }
  return value as OutputTransaction;
}

async function rollbackTransaction(
  transaction: OutputTransaction,
  journalPath: string,
  installedPath: string,
): Promise<void> {
  // Keep uninstalled stages until the journal is retired. A second recovery
  // must still be able to identify a move that never happened.
  for (const output of transaction.outputs) {
    const backupExists = await tryLstat(output.backupPath) !== undefined;
    if (output.existed && backupExists) {
      if (await tryLstat(output.finalPath) !== undefined) {
        if (await tryLstat(output.stagedPath) !== undefined)
          throw new Error(`Output '${output.finalPath}' appeared during replacement; preserving both versions.`);
        await rename(output.finalPath, output.stagedPath);
      }
      await rename(output.backupPath, output.finalPath);
    } else if (!output.existed && await tryLstat(output.stagedPath) === undefined && await tryLstat(output.finalPath) !== undefined) {
      await rename(output.finalPath, output.stagedPath);
    }
  }
  await rm(journalPath, { force: true });
  await rm(installedPath, { force: true }).catch(() => undefined);
  for (const output of transaction.outputs) await deleteTransactionPath(output, output.stagedPath);
}

async function finalizeTransaction(
  transaction: OutputTransaction,
  journalPath: string,
  installedPath: string,
): Promise<void> {
  for (const output of transaction.outputs) {
    const finalEntry = await tryLstat(output.finalPath);
    if (finalEntry === undefined) {
      throw new Error(`Committed generated output '${output.finalPath}' is missing during crash recovery.`);
    }
    if (isMarkerSidecarPath(output.finalPath) && (!finalEntry.isFile() || finalEntry.isSymbolicLink())) {
      throw new Error(`Committed generated output marker '${output.finalPath}' is not a regular file.`);
    }
  }
  for (const output of transaction.outputs) {
    await deleteTransactionPath(output, output.backupPath);
    await deleteTransactionPath(output, output.stagedPath);
  }
  await rm(journalPath, { force: true });
  await rm(installedPath, { force: true }).catch(() => undefined);
}

async function cleanupOrphanedOutputArtifacts(keys: readonly string[]): Promise<void> {
  const finals = [...new Set(keys.flatMap((key) => [
    resolve(key),
    resolve(markerPath(key)),
    resolve(`${key}${AGGREGATE_GENERATED_OUTPUT_MARKER_SUFFIX}`),
  ]))];
  for (const finalPath of finals) {
    const markerSidecar = isMarkerSidecarPath(finalPath);
    if (markerSidecar) await assertOptionalRegularFile(finalPath, "generated output marker");
    const parent = dirname(finalPath);
    let entries;
    try {
      entries = await readdir(parent, { withFileTypes: true });
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ENOENT") continue;
      throw error;
    }
    const name = basename(finalPath);
    const stages = entries.filter((entry) => staged(entry.name, name)
      || temporary(entry.name, `${name}${TRANSACTION_SUFFIX}.write-`)
      || entry.name === `${name}${TRANSACTION_SUFFIX}${INSTALLED_SUFFIX}`);
    for (const entry of stages) {
      const path = resolve(parent, entry.name);
      if (isMarkerSidecarPath(path) || markerSidecar || !entry.name.startsWith(`${name}.stage-`)) {
        await assertOptionalRegularFile(path, "orphaned staged generated output marker");
        await rm(path, { force: true });
      } else {
        await rm(path, { recursive: true, force: true });
      }
    }
    const prefix = `${name}.backup-`;
    const backups = entries.filter((entry) => entry.name.startsWith(prefix) && UUID_PATTERN.test(entry.name.slice(prefix.length)));
    if (backups.length === 0) continue;
    const candidates = await Promise.all(backups.map(async (entry) => {
      const path = resolve(parent, entry.name);
      if (markerSidecar) await assertOptionalRegularFile(path, "orphaned backed-up generated output marker");
      return { path, mtimeMs: (await stat(path)).mtimeMs };
    }));
    candidates.sort((left, right) => right.mtimeMs - left.mtimeMs || pathOrder(left.path, right.path));
    if (await tryLstat(finalPath) === undefined) await rename(candidates[0]!.path, finalPath);
    for (const candidate of candidates) {
      if (candidate.path !== candidates[0]!.path || await tryLstat(candidate.path) !== undefined) {
        await rm(candidate.path, markerSidecar ? { force: true } : { recursive: true, force: true });
      }
    }
  }
}

function isMarkerSidecarPath(path: string): boolean {
  return path.endsWith(GENERATED_OUTPUT_MARKER_SUFFIX)
    || path.endsWith(AGGREGATE_GENERATED_OUTPUT_MARKER_SUFFIX)
    || path.endsWith(DEVELOPMENT_IMPORTS_SUFFIX);
}

async function assertOptionalRegularFile(path: string, label: string): Promise<void> {
  const entry = await tryLstat(path);
  if (entry !== undefined && (!entry.isFile() || entry.isSymbolicLink())) {
    throw new Error(`The ${label} '${path}' must be a regular file.`);
  }
}

async function deleteTransactionPath(output: TransactionOutput, path: string): Promise<void> {
  if (isMarkerSidecarPath(output.finalPath)) {
    await assertOptionalRegularFile(path, "generated output marker transaction artifact");
    await rm(path, { force: true });
  } else {
    await rm(path, { recursive: true, force: true });
  }
}

async function writeDurableFile(path: string, content: string, mode?: number): Promise<void> {
  const handle = await open(path, "wx", mode);
  try {
    await handle.writeFile(content, "utf8");
    await handle.sync();
  } finally {
    await handle.close();
  }
}

function transactionPath(coordinatorPath: string): string {
  return `${resolve(coordinatorPath)}${TRANSACTION_SUFFIX}`;
}

async function readTextIfPresent(path: string): Promise<string | undefined> {
  try {
    const entry = await tryLstat(path);
    if (!entry) return undefined;
    if (!entry.isFile() || entry.isSymbolicLink() || entry.size > 128)
      throw new Error(`Invalid output transaction completion marker '${path}'.`);
    return await readFile(path, "utf8");
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
    throw error;
  }
}

async function tryLstat(path: string): Promise<Stats | undefined> {
  try {
    return await lstat(path);
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
    throw error;
  }
}

function pathOrder(left: string, right: string): number {
  const normalizedLeft = process.platform === "win32" ? left.toLowerCase() : left;
  const normalizedRight = process.platform === "win32" ? right.toLowerCase() : right;
  return normalizedLeft < normalizedRight ? -1 : normalizedLeft > normalizedRight ? 1 : 0;
}

async function delay(milliseconds: number): Promise<void> {
  await new Promise((resolvePromise) => setTimeout(resolvePromise, milliseconds));
}
