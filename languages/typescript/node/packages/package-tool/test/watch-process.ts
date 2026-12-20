import assert from "node:assert/strict";
import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { readdir } from "node:fs/promises";
import { resolve } from "node:path";

function startWatchCli(cli: string, root: string, environment = process.env): ChildProcessWithoutNullStreams {
  const arguments_ = [cli, "dev", "--watch", "--project", root];
  if (process.platform === "win32") arguments_.unshift(resolve(__dirname, "watch-cli-child.js"));
  return spawn(process.execPath, arguments_, {
    env: environment,
    stdio: process.platform === "win32" ? ["pipe", "pipe", "pipe", "ipc"] : "pipe",
  }) as ChildProcessWithoutNullStreams;
}

function interruptWatchCli(child: ChildProcessWithoutNullStreams): void {
  // Node's Windows kill(SIGINT) uses TerminateProcess; it cannot test graceful
  // cleanup. Dispatch to the real CLI signal handler in this subprocess instead.
  // Unix keeps actual OS signal delivery. Neither path accepts a killed exit.
  if (process.platform === "win32") child.send("SIGINT");
  else child.kill("SIGINT");
}

export function watch(root: string, progress = false) {
  const cli = resolve(__dirname, "../../dist/cli.js");
  const child = startWatchCli(cli, root, { ...process.env, SUNDER_BUILDER_WATCH_PROGRESS: progress ? "1" : "0" });
  let output = "";
  let standardOutput = "";
  child.stdout.on("data", data => { output += data; standardOutput += data; });
  child.stderr.on("data", data => { output += data; });
  const exited = new Promise<number | null>(done => child.once("exit", done));
  const count = () => [...output.matchAll(/Sunder dev package:/gu)].length;
  const webCount = () => [...output.matchAll(/WATCH_WEB_BUILD/gu)].length;
  const states = () => standardOutput.split(/\r?\n/u).slice(0, -1).filter(line => line.startsWith("sunder.package.watch:"))
    .map(line => JSON.parse(line.slice("sunder.package.watch:".length)) as { schemaVersion: number; state: string });
  const wait = async (condition: () => Promise<boolean> | boolean, label: string): Promise<void> => {
    const end = Date.now() + 90_000;
    while (!await condition()) {
      if (child.exitCode !== null || child.signalCode !== null || Date.now() > end) throw new Error(`${label}\n${output}`);
      await new Promise(done => setTimeout(done, 20));
    }
  };
  return {
    child, count, webCount, wait, states, output: () => output,
    async edit(change: () => Promise<void>): Promise<void> {
      const next = count() + 1;
      await change();
      await wait(() => count() >= next, "watch publication");
    },
    async failed(change: () => Promise<void>): Promise<void> {
      const start = output.length;
      const before = count();
      await change();
      await wait(() => /(?:error|Error|ERROR|failed|rpc-authoring\.)/u.test(output.slice(start)), "watch build failure");
      assert.equal(count(), before, output);
      assert.equal(child.exitCode, null, output);
    },
    async close(): Promise<void> {
      interruptWatchCli(child);
      const timeout = setTimeout(() => child.kill("SIGKILL"), 90_000);
      try {
        assert.equal(await exited, 0, output);
        assert.deepEqual((await readdir(resolve(root, "dist"))).filter(name => /(?:\.stage-|\.sunder-output\.lock)/u.test(name)), [],
          "Graceful shutdown must release private staging and output locks.");
      }
      finally { clearTimeout(timeout); }
    },
    async kill(): Promise<void> {
      if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
      await exited;
    },
  };
}
