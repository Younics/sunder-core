import { execFile } from "node:child_process";
import { readFile } from "node:fs/promises";
import { promisify } from "node:util";

// Bootstrap is paid once, before the contention wait starts. In particular, a
// cold Windows PowerShell is not a five-second lock-owner probe. Callers still
// bound the complete tool process; do not retry whole build/publish operations.
export const PROCESS_IDENTITY_BOOTSTRAP_MILLISECONDS = 30_000;
const WINDOWS_FIRST_READ_MILLISECONDS = 20_000;
const OWNER_PROBE_MILLISECONDS = 5_000;
const execFileAsync = promisify(execFile);

// macOS can prohibit executing setuid /bin/ps in a build sandbox. Read the
// same whole-second start time without leaving that sandbox. sys/proc_info.h:
// proc_bsdinfo on arm64 and x86_64, including pbi_comm and pbi_name.
const DARWIN_START_SECONDS = `
import ctypes as c, struct, sys
pid = int(sys.argv[1])
info = struct.Struct("=12I16s32s6IQQ")
buf = c.create_string_buffer(info.size)
read = c.CDLL("/usr/lib/libproc.dylib").proc_pidinfo
read.argtypes = (c.c_int, c.c_int, c.c_uint64, c.c_void_p, c.c_int)
PROC_PIDTBSDINFO = 3
if read(pid, PROC_PIDTBSDINFO, 0, buf, info.size) != info.size:
    sys.exit("No complete proc_bsdinfo record")
_, _, _, reported_pid, *_, seconds, micros = info.unpack(buf.raw)
if reported_pid != pid or micros >= 1000000:
    sys.exit("Invalid proc_bsdinfo record")
print(seconds)
`;

export type ProcessStartIdentity =
  | { readonly state: "known"; readonly identity: string }
  | { readonly state: "absent" }
  | { readonly state: "unknown"; readonly diagnostic: string };

export class ProcessStartIdentityError extends Error {}

type ProbeError = Error & { code?: unknown; signal?: unknown; killed?: unknown; stdout?: unknown; stderr?: unknown };

/** Internal dependency boundary, also used to exercise Windows failures off Windows. */
export function createProcessStartIdentityProbe(dependencies = {
  platform: process.platform,
  pid: process.pid,
  environment: process.env,
  execute: async (file: string, args: string[], timeout: number) => {
    const pending = execFileAsync(file, args, {
      encoding: "utf8", timeout, windowsHide: true, maxBuffer: 4_096,
      env: process.platform === "darwin" ? { LANG: "C", LC_ALL: "C", TZ: "UTC", PATH: "/usr/bin:/bin" } : process.env,
    });
    // The complete PowerShell command is in argv. Never leave a redirected input open.
    if (process.platform === "win32") pending.child.stdin?.end();
    return pending;
  },
  read: (path: string) => readFile(path, "utf8"),
  exists: processExists,
  now: () => performance.now(),
}) {
  let current: Promise<string> | undefined;

  async function probe(pid: number, ownerTimeout?: number): Promise<ProcessStartIdentity> {
    const timeout = ownerTimeout ?? PROCESS_IDENTITY_BOOTSTRAP_MILLISECONDS;
    const started = dependencies.now();
    let executable = "process metadata";
    let retried = false;
    try {
      if (!Number.isSafeInteger(pid) || pid <= 0) throw new Error("Invalid process id.");
      if (timeout <= 0) throw new Error("The lock-owner probe deadline expired.");
      if (dependencies.platform === "linux") {
        const [stat, boot] = await Promise.all([
          dependencies.read(`/proc/${pid}/stat`), dependencies.read("/proc/sys/kernel/random/boot_id"),
        ]);
        const closing = stat.lastIndexOf(")");
        const ticks = closing < 0 ? undefined : stat.slice(closing + 1).trim().split(/\s+/u)[19];
        const bootId = boot.trim().toLowerCase();
        if (ticks === undefined || !/^\d+$/u.test(ticks) || !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u.test(bootId)) {
          throw new Error("Invalid Linux process-start metadata.");
        }
        return { state: "known", identity: `linux:${bootId}:${ticks}` };
      }
      if (dependencies.platform === "win32") {
        const systemRoot = dependencies.environment.SystemRoot ?? dependencies.environment.SYSTEMROOT ?? dependencies.environment.WINDIR;
        if (systemRoot === undefined || !/^[a-z]:[\\/]/iu.test(systemRoot)) {
          throw new Error("SystemRoot must identify the Windows system directory.");
        }
        // Do not resolve a package-controlled powershell.exe shim through PATH.
        executable = `${systemRoot.replace(/[\\/]$/u, "")}\\System32\\WindowsPowerShell\\v1.0\\powershell.exe`;
        const script = [
          "$ErrorActionPreference = 'Stop'",
          `$p = [System.Diagnostics.Process]::GetProcessById(${pid})`,
          "$p.StartTime.ToUniversalTime().Ticks.ToString([System.Globalization.CultureInfo]::InvariantCulture)",
        ].join("; ");
        const args = ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script];
        const { stdout } = await dependencies.execute(executable, args, ownerTimeout ?? WINDOWS_FIRST_READ_MILLISECONDS)
          .catch((error: unknown) => {
            // Only a silent timeout reading our own immutable start time can be
            // repeated. No owner inspection, lock mutation or build is replayed.
            const elapsed = dependencies.now() - started;
            const remaining = Math.floor(timeout - elapsed);
            if (ownerTimeout !== undefined || elapsed < WINDOWS_FIRST_READ_MILLISECONDS || remaining <= 0
              || !isSilentTimeout(error)) throw error;
            retried = true;
            return dependencies.execute(executable, args, remaining);
          });
        const ticks = stdout.trim();
        // Keep the exact .NET ticks as text: a JS number would lose precision.
        if (!/^\d{1,19}$/u.test(ticks) || BigInt(ticks) <= 0n || BigInt(ticks) > 3155378975999999999n) {
          throw new Error(`Invalid Windows process-start output: ${boundedText(stdout)}`);
        }
        return { state: "known", identity: `windows:${ticks}` };
      }
      if (dependencies.platform === "darwin") {
        if (pid > 0x7fffffff) throw new Error("Invalid macOS process id.");
        executable = "/bin/ps";
        let value: number;
        try {
          const { stdout } = await dependencies.execute(executable, ["-p", String(pid), "-o", "lstart="], timeout);
          value = Date.parse(`${stdout.trim()} UTC`);
        } catch (error) {
          if ((error as ProbeError)?.code !== "EPERM") throw error;
          const remaining = () => {
            const budget = Math.floor(timeout - (dependencies.now() - started));
            if (budget <= 0) throw new Error("The macOS process-start probe deadline expired.");
            return budget;
          };
          // Use the configured developer tools directly. Never ask macOS to
          // install them or run a project-supplied interpreter or site module.
          executable = "/usr/bin/xcode-select";
          const developer = (await dependencies.execute(executable, ["-p"], remaining())).stdout.trim();
          if (!/^\/[^\r\n]+$/u.test(developer)) throw new Error("Missing macOS developer directory.");
          executable = `${developer}/usr/bin/python3`;
          const { stdout } = await dependencies.execute(executable, ["-I", "-S", "-c", DARWIN_START_SECONDS, String(pid)], remaining());
          value = /^[1-9]\d{0,11}$/u.test(stdout.trim()) ? Number(stdout.trim()) * 1_000 : NaN;
        }
        if (!Number.isFinite(value) || value <= 0 || value > 253_402_300_799_999) throw new Error("Invalid macOS process-start output.");
        return { state: "known", identity: `darwin:${new Date(Math.floor(value / 1_000) * 1_000).toISOString()}` };
      }
      throw new Error("Unsupported process identity platform.");
    } catch (error) {
      // Failure to inspect a process is never evidence that its PID is dead.
      if (dependencies.exists(pid) === false) return { state: "absent" };
      const details = error as ProbeError;
      return { state: "unknown", diagnostic: `${executable}; elapsed=${Math.round(dependencies.now() - started)}ms; budget=${timeout}ms; `
        + (retried ? "first read timed out without output; " : "")
        + `code=${boundedText(details.code)}; signal=${boundedText(details.signal)}; killed=${details.killed === true}; `
        + `${boundedText(details.message)}; stdout=${boundedText(details.stdout)}; stderr=${boundedText(details.stderr)}` };
    }
  }

  function currentIdentity(): Promise<string> {
    if (current !== undefined) return current;
    const pending = probe(dependencies.pid).then((result) => {
      if (result.state !== "known") {
        throw new ProcessStartIdentityError("Could not establish the current process start identity for generated output locking. "
          + (result.state === "unknown" ? result.diagnostic : "The current process was reported absent."));
      }
      return result.identity;
    });
    current = pending;
    // A successful identity is immutable. A failed initialization has published
    // no ownership evidence and must not poison every later operation/watch turn.
    void pending.catch(() => { if (current === pending) current = undefined; });
    return pending;
  }

  return {
    currentIdentity,
    ownerIdentity: (pid: number, remainingMilliseconds = OWNER_PROBE_MILLISECONDS) =>
      probe(pid, Math.min(OWNER_PROBE_MILLISECONDS, remainingMilliseconds)),
  };
}

function isSilentTimeout(error: unknown): boolean {
  if (!(error instanceof Error)) return false;
  const failure = error as ProbeError;
  return failure.killed === true && failure.signal === "SIGTERM" && failure.code === null
    && failure.stdout === "" && failure.stderr === "";
}

function boundedText(value: unknown): string {
  return (typeof value === "string" || typeof value === "number" ? String(value) : "<none>")
    .replace(/[\x00-\x1f\x7f]/gu, " ").slice(0, 512);
}

function processExists(pid: number): boolean | undefined {
  try { process.kill(pid, 0); return true; }
  catch (error) {
    const code = (error as NodeJS.ErrnoException).code;
    return code === "ESRCH" ? false : code === "EPERM" ? true : undefined;
  }
}
