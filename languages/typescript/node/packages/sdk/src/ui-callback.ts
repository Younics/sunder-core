import { waitForResource } from "./content";
import type { UiContext } from "./ui";
import { deadlineUtc, request } from "./ui-transport";
import { invalid, member } from "./ui-wire";

const states = ["pending", "completed", "failed", "cancelled", "expired"] as const;
export type UiCallbackResult = Exclude<typeof states[number], "pending">;
type Status = {
  packageId: string; callbackHandlerId: string; callbackSessionId: string; state: number;
  launchUri: string | null; expiresAtUtc: string;
};

/** Call from a user action in local Desktop Settings. The shell opens the site after confirmation. */
export async function runUiCallback(view: Pick<UiContext, "services" | "signal" | "localDesktop" | "viewId">,
  callbackHandlerId: string, parameters: Readonly<Record<string, string>> | null = null,
  signal?: AbortSignal): Promise<UiCallbackResult> {
  if (!view.localDesktop || !view.viewId.endsWith(".settings")) throw new Error("Sign in on the Host's Desktop.");
  const stop = signal ? AbortSignal.any([signal, view.signal]) : view.signal;
  const started = await request<Status>(view, null, "callbacks.start", { callbackHandlerId, parameters }, stop);
  if (!started || typeof started.callbackSessionId !== "string" || !/^[0-9a-f]{32}$/u.test(started.callbackSessionId))
    throw invalid();
  const { callbackSessionId, launchUri } = started;
  const session = { callbackSessionId };
  function state(status: Status) {
    if (!status || status.callbackSessionId !== callbackSessionId || status.callbackHandlerId !== callbackHandlerId ||
        status.packageId + ".settings" !== view.viewId) throw invalid();
    return member(states, status.state);
  }
  try {
    const expires = deadlineUtc(started.expiresAtUtc).getTime();
    if (state(started) !== "pending" || launchUri !== "sunder-callback:" + callbackSessionId ||
        !Number.isFinite(expires) || expires <= Date.now()) throw invalid();
    if (await request(view, null, "callbacks.launch", { launchUri }, stop) !== true) throw invalid();
    for (;;) {
      const current = state(await request<Status>(view, null, "callbacks.status", session, stop));
      if (current !== "pending") return current;
      const remaining = expires - Date.now();
      if (remaining <= 0) return "expired";
      await waitForResource(new Promise(resolve => setTimeout(resolve, Math.min(500, remaining))), stop);
    }
  } catch (error) {
    // Cancel only this ticket. Never repeat the original request on a lost reply.
    const cleanup = AbortSignal.any([view.signal, AbortSignal.timeout(2000)]);
    try { await request(view, null, "callbacks.cancel", session, cleanup); }
    catch { /* The Host retires the document's sessions on disconnect. */ }
    throw error;
  }
}
