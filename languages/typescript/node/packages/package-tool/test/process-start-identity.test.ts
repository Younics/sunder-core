import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtemp, readFile, realpath, rm, stat } from "node:fs/promises";
import * as os from "node:os";
import { resolve } from "node:path";
import test, { mock } from "node:test";
import * as identityModule from "../src/process-start-identity";
import { createProcessStartIdentityProbe, PROCESS_IDENTITY_BOOTSTRAP_MILLISECONDS } from "../src/process-start-identity";

const ticks = "639318872000000001";

test("macOS only falls back for denied ps execution and bounds both reads by the owner deadline", async () => {
  let elapsed = 0;
  let failure = "EPERM";
  let seconds = "1700000000\n";
  const calls: { file: string; args: string[]; timeout: number }[] = [];
  const probe = createProcessStartIdentityProbe({
    platform: "darwin", pid: 1234, environment: {},
    read: async () => { throw new Error("Unexpected read"); },
    exists: () => true, now: () => elapsed,
    execute: async (file, args, timeout) => {
      calls.push({ file, args, timeout });
      elapsed += 10;
      if (file === "/bin/ps") throw Object.assign(new Error("denied"), { code: failure });
      return { stdout: file === "/usr/bin/xcode-select" ? "/Developer Tools\n" : seconds, stderr: "" };
    },
  });
  assert.deepEqual(await probe.ownerIdentity(4567, 50), { state: "known", identity: "darwin:2023-11-14T22:13:20.000Z" });
  assert.deepEqual(calls.map(call => [call.file, call.timeout]), [
    ["/bin/ps", 50], ["/usr/bin/xcode-select", 40], ["/Developer Tools/usr/bin/python3", 30],
  ]);
  assert.deepEqual(calls[2]!.args.slice(0, 3), ["-I", "-S", "-c"]);
  assert.equal(calls[2]!.args.at(-1), "4567");
  calls.length = 0;
  assert.equal((await probe.ownerIdentity(4567, 20)).state, "unknown");
  assert.equal(calls.length, 2);
  seconds = "1700000000\nother";
  await assert.rejects(probe.currentIdentity(), /Invalid macOS process-start output/u);
  failure = "ENOENT";
  calls.length = 0;
  assert.equal((await probe.ownerIdentity(4567)).state, "unknown");
  assert.equal(calls.length, 1);
});

test("macOS sandbox and ps agree on the same live output owner", { skip: process.platform !== "darwin" }, async () => {
  const owner = await createProcessStartIdentityProbe().currentIdentity();
  const script = `
    const probe = require(process.argv[1]).createProcessStartIdentityProbe();
    Promise.all([probe.ownerIdentity(process.ppid), probe.currentIdentity(), probe.ownerIdentity(process.pid)])
      .then(results => console.log(JSON.stringify(results)));
  `;
  const output = execFileSync("/usr/bin/sandbox-exec", [
    "-p", '(version 1)(allow default)(deny network*)(deny process-exec (literal "/bin/ps"))',
    "--", process.execPath, "-e", script, require.resolve("../src/process-start-identity"),
  ], { encoding: "utf8", timeout: 40_000, env: { ...process.env, DEVELOPER_DIR: "/untrusted", PYTHONHOME: "/untrusted" } });
  const [parent, self, observed] = JSON.parse(output);
  assert.deepEqual(parent, { state: "known", identity: owner });
  assert.match(self, /^darwin:.*\.000Z$/u);
  assert.deepEqual(observed, { state: "known", identity: self });
});

function fixture(execute: (file: string, args: string[], timeout: number) => Promise<{ stdout: string; stderr: string }>,
  exists: () => boolean | undefined = () => true, now = () => 6_001) {
  return createProcessStartIdentityProbe({
    platform: "win32", pid: 1234, environment: { SystemRoot: "C:\\Windows" },
    execute, exists, now, read: async () => { throw new Error("Unexpected read"); },
  });
}

test("Windows bootstrap shares a cold probe, preserves exact .NET ticks, and caches only success", async () => {
  let complete!: (value: { stdout: string; stderr: string }) => void;
  let calls = 0;
  const probe = fixture(async (file, args, timeout) => {
    calls++;
    assert.equal(file, "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe");
    assert.equal(timeout, 20_000);
    assert.ok(args.includes("-NoProfile") && args.includes("-NonInteractive"));
    assert.match(args.at(-1)!, /GetProcessById\(1234\).*StartTime.ToUniversalTime\(\).Ticks/u);
    return new Promise((done) => { complete = done; });
  });
  const first = probe.currentIdentity();
  assert.equal(probe.currentIdentity(), first);
  complete({ stdout: `\r\n${ticks}\r\n`, stderr: "" });
  assert.equal(await first, `windows:${ticks}`);
  assert.equal(await probe.currentIdentity(), `windows:${ticks}`);
  assert.equal(calls, 1);
});

const silentTimeout = () => Object.assign(new Error("timed out"), {
  killed: true, signal: "SIGTERM", code: null, stdout: "", stderr: "",
});

test("a silent Windows bootstrap timeout gets one fresh read within the original deadline", async () => {
  let elapsed = 0;
  const calls: { file: string; args: string[]; timeout: number }[] = [];
  const probe = fixture(async (file, args, timeout) => {
    calls.push({ file, args, timeout });
    if (calls.length === 1) {
      elapsed += timeout + 144.25; // Time spent terminating the first child also counts.
      throw silentTimeout();
    }
    return { stdout: ticks, stderr: "" };
  }, undefined, () => elapsed);
  const first = probe.currentIdentity();
  assert.equal(probe.currentIdentity(), first);
  assert.equal(await first, `windows:${ticks}`);
  assert.equal(await probe.currentIdentity(), `windows:${ticks}`);
  assert.equal(calls.length, 2);
  assert.ok(elapsed < PROCESS_IDENTITY_BOOTSTRAP_MILLISECONDS);
  assert.deepEqual(calls[1], { ...calls[0], timeout: 9_855 });
});

test("Windows bootstrap stops at two reads or deadline and never retries a contended owner", async () => {
  for (const [overrun, attempts] of [[0, 2], [10_000, 1], [-1_000, 1]] as const) {
    let elapsed = 0;
    const timeouts: number[] = [];
    const probe = fixture(async (_file, _args, timeout) => {
      timeouts.push(timeout);
      elapsed += timeout + overrun;
      throw silentTimeout();
    }, undefined, () => elapsed);
    await assert.rejects(probe.currentIdentity(), (error: Error) => {
      assert.match(error.message, /budget=30000ms.*signal=SIGTERM; killed=true/u);
      assert.equal(error.message.includes("first read timed out"), attempts === 2);
      return true;
    });
    assert.equal(timeouts.length, attempts);
    assert.ok(timeouts.every(t => t > 0) && timeouts.reduce((a, b) => a + b) <= 30_000);
    timeouts.length = 0;
    assert.equal((await probe.ownerIdentity(1234, 73)).state, "unknown");
    assert.deepEqual(timeouts, [73]);
  }
});

test("Windows probe failures retain bounded CLI-visible diagnostics and permit later initialization", async () => {
  for (const failure of [
    Object.assign(new Error("timed out"), { killed: true, signal: "SIGTERM", code: null }),
    Object.assign(silentTimeout(), { stdout: ticks }),
    Object.assign(silentTimeout(), { stderr: "access denied" }),
    Object.assign(silentTimeout(), { code: 1 }),
    Object.assign(silentTimeout(), { signal: "SIGKILL" }),
    Object.assign(silentTimeout(), { killed: false }),
    Object.assign(new Error("spawn failed"), { code: "ENOENT" }),
    Object.assign(new Error("PowerShell failed"), { code: 1, stderr: "access denied\n" + "x".repeat(10_000) }),
  ]) {
    let calls = 0;
    let elapsed = 0;
    const probe = fixture(async (_file, _args, timeout) => {
      elapsed += timeout;
      if (++calls === 1) throw failure;
      return { stdout: ticks, stderr: "" };
    }, undefined, () => elapsed);
    await assert.rejects(probe.currentIdentity(), (error: Error) => {
      assert.match(error.message, /current process start identity.*powershell.exe.*elapsed=.*budget=30000ms/u);
      assert.ok(error.message.includes(failure.message));
      assert.ok(error.message.length < 2_000);
      assert.ok(!error.message.includes("\n"));
      if ("signal" in failure) assert.ok(error.message.includes(`signal=${failure.signal}; killed=${failure.killed}`));
      if (failure.message === "spawn failed") assert.match(error.message, /code=ENOENT/u);
      return true;
    });
    assert.equal(await probe.currentIdentity(), `windows:${ticks}`);
    assert.equal(calls, 2);
  }
});

test("invalid Windows output and inaccessible owners are unknown, never dead-process evidence", async () => {
  for (const output of ["", "0", "-1", "3155378976000000000", `${ticks}\nother`, "not ticks"]) {
    const probe = fixture(async () => ({ stdout: output, stderr: "" }));
    const result = await probe.ownerIdentity(4321, 73);
    assert.equal(result.state, "unknown");
    await assert.rejects(probe.currentIdentity(), /Invalid Windows process-start output/u);
  }
  for (const exists of [true, undefined, false]) {
    const probe = fixture(async (_file, _args, timeout) => {
      assert.equal(timeout, 73);
      throw Object.assign(new Error("denied"), { code: "EACCES" });
    }, () => exists);
    assert.equal((await probe.ownerIdentity(4321, 73)).state, exists === false ? "absent" : "unknown");
  }
});

test("failed identity publishes no lock or marker and the same lease module can recover without stealing an unknown owner", { timeout: 30_000 }, async t => {
  const home = await realpath(await mkdtemp(resolve(os.tmpdir(), "sunder-identity-")));
  const output = resolve(home, "output");
  let fail = true;
  let now = Date.now();
  const probe = fixture(async (_file, _args, timeout) => {
    if (fail) {
      now += timeout;
      throw new Error("temporary bootstrap failure");
    }
    return { stdout: ticks, stderr: "" };
  }, undefined, () => now);
  const factory = mock.method(identityModule, "createProcessStartIdentityProbe", () => probe);
  const account = os.userInfo();
  const profile = mock.method(require("node:os") as typeof os, "userInfo", () => ({ ...account, homedir: home }));
  const modulePath = require.resolve("../src/output");
  delete require.cache[modulePath];
  const leases = require(modulePath) as typeof import("../src/output");
  try {
    await assert.rejects(leases.withOutputLeases([output], async () => assert.fail("must not run")), /bootstrap failure/u);
    await assert.rejects(stat(`${output}.sunder-output.lock`), { code: "ENOENT" });
    await assert.rejects(stat(resolve(home, ".sunder/generated-output/processes")), { code: "ENOENT" });
    fail = false;
    await leases.withOutputLeases([output], async () => {
      const path = `${output}.sunder-output.lock/owner.json`;
      const before = await readFile(path);
      fail = true; // Self identity is cached; the owner's inspection now fails.
      // Only the failing probe consumes the wait budget, even on a slow filesystem.
      t.mock.method(Date, "now", () => now);
      await assert.rejects(leases.withOutputLeases([output], async () => assert.fail("must not steal"), 50), /Timed out.*Owner PID.*unknown.*temporary bootstrap failure/u);
      assert.deepEqual(await readFile(path), before);
    });
    await assert.rejects(stat(`${output}.sunder-output.lock`), { code: "ENOENT" });
  } finally {
    factory.mock.restore(); profile.mock.restore(); delete require.cache[modulePath];
    await rm(home, { recursive: true, force: true });
  }
});
