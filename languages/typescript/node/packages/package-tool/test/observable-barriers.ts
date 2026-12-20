import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { watch } from "node:fs";
import { basename, dirname } from "node:path";

export interface ObservableOperation<T> {
  readonly attempting: Promise<void>;
  readonly completion: Promise<T>;
}

export function startOutputLockContender<T>(
  outputPath: string,
  operation: () => Promise<T>,
  diagnostics: () => string,
  timeoutMilliseconds = 20_000,
): ObservableOperation<T> {
  const lockPrefix = `${basename(outputPath)}.sunder-output.lock.transition`;
  let signal!: () => void;
  const observed = new Promise<void>((resolvePromise) => { signal = resolvePromise; });
  const watcher = watch(dirname(outputPath), { persistent: false }, (_event, fileName) => {
    if (fileName?.toString().startsWith(lockPrefix) === true) signal();
  });
  const attempting = withWatchdog(
    observed,
    timeoutMilliseconds,
    `output-lock transition for '${outputPath}'`,
    diagnostics,
  ).finally(() => watcher.close());
  const completion = Promise.resolve().then(operation);
  return { attempting, completion };
}

export async function assertPendingAfterTurn(operation: Promise<unknown>, diagnostics: () => string): Promise<void> {
  let outcome: "pending" | "resolved" | "rejected" = "pending";
  let rejection: unknown;
  void operation.then(
    () => { outcome = "resolved"; },
    (error: unknown) => { outcome = "rejected"; rejection = error; },
  );
  await immediate();
  await immediate();
  if (outcome !== "pending") {
    const detail = outcome === "rejected" ? `: ${String(rejection)}` : "";
    throw new Error(`Expected operation to remain pending, but it ${outcome}${detail}. ${diagnostics()}`);
  }
}

function outputProcess(args: string[]) {
  const child = spawn(process.execPath, args);
  let stdout = "", stderr = "";
  child.stdout.on("data", data => { stdout += data; });
  child.stderr.on("data", data => { stderr += data; });
  child.once("error", error => { stderr += String(error); });
  const closed = new Promise<number | null>(done => child.once("close", done));
  const diagnostics = () => `${args.join(" ")} pid=${child.pid} exit=${child.exitCode} signal=${child.signalCode}\n${stdout}\n${stderr}`;
  const exited = () => withWatchdog(closed, 120_000, "output process exit", diagnostics);
  return {
    child, diagnostics,
    running: () => child.pid !== undefined && child.exitCode === null && child.signalCode === null,
    async success() { assert.equal(await exited(), 0, diagnostics()); },
    async kill() { assert.ok(child.kill("SIGKILL"), diagnostics()); await exited(); },
    // A process marker is created for the very first lease, often for unrelated
    // build inputs. Only the lock diagnostic identifies the actual blocked writer.
    waitingFor: (path: string, pid: number | undefined) =>
      stderr.includes(`${basename(path)}.sunder-output.lock". Owner PID ${pid}:`),
  };
}

export function outputProcesses() {
  const children: ReturnType<typeof outputProcess>[] = [];
  function start(...args: string[]) {
    const run = outputProcess(args);
    children.push(run);
    return run;
  }
  async function wait(condition: () => boolean | Promise<boolean>, label: string, ...expected: typeof children) {
    // Allow for the full 30s Windows identity bootstrap plus build and owner inspection.
    const deadline = performance.now() + 90_000;
    while (!await condition()) {
      const stopped = expected.some(run => !run.running());
      if (stopped || performance.now() >= deadline) {
        throw new Error(`${stopped ? "Process exited" : "Timed out"} waiting for ${label}.\n${expected.map(run => run.diagnostics()).join("\n")}`);
      }
      await new Promise(done => setTimeout(done, 25));
    }
  }
  async function close() {
    await Promise.all(children.filter(run => run.running()).map(run => run.kill()));
  }
  return { start, wait, close };
}

async function withWatchdog<T>(
  operation: Promise<T>,
  milliseconds: number,
  label: string,
  diagnostics: () => string,
): Promise<T> {
  let timer: NodeJS.Timeout | undefined;
  try {
    return await Promise.race([
      operation,
      new Promise<never>((_resolve, reject) => {
        timer = setTimeout(() => reject(new Error(`Timed out waiting for ${label}. ${diagnostics()}`)), milliseconds);
      }),
    ]);
  } finally {
    if (timer !== undefined) clearTimeout(timer);
  }
}

async function immediate(): Promise<void> {
  await new Promise<void>((resolvePromise) => setImmediate(resolvePromise));
}
