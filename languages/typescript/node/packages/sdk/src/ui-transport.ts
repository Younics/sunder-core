import type { ApiTransport } from "./api";
import { waitForResource } from "./content";
import type { JsonValue, RpcCallOptions } from "./core";
import { exactResourceInteger } from "./resource-integers";
import { formatUtcTimestamp, parseUtcTimestamp } from "./timestamp";
import type { RpcCatalogEvent, RpcCatalogSnapshot, RpcProviderSnapshot } from "./types";
import type { UiCall, UiContext } from "./ui";
import { uiContent } from "./ui-content";
import { invalid, member, read } from "./ui-wire";

type Surface = Pick<UiContext, "services" | "signal">;
type Provider = Omit<RpcProviderSnapshot, "state" | "endpointReference"> & {
  readonly state: number;
  readonly endpoint: { readonly value: string };
};
type Scope = ApiTransport & { close(): Promise<void> };

// The presentation broker serializes these .NET enums as numbers. The
// generated clients use the same public string names as the Worker SDK.
const states = ["active", "inactive", "faulted"] as const;
const events = ["added", "removed", "activated", "deactivated", "faulted", "reset-required"] as const;
function provider(value: Provider): RpcProviderSnapshot {
  if (!value || !value.endpoint || typeof value.endpoint.value !== "string" ||
      !exactResourceInteger(value, "catalogRevision", value.catalogRevision) ||
      !exactResourceInteger(value, "sessionGeneration", value.sessionGeneration) ||
      !exactResourceInteger(value, "activationEpoch", value.activationEpoch)) throw invalid();
  // Never take a providerHandle from a document or a service response.
  return { packageId: value.packageId, packageVersion: value.packageVersion, providerId: value.providerId,
    contractId: value.contractId, contractVersion: value.contractVersion, descriptorSha256: value.descriptorSha256,
    abiSha256: value.abiSha256, activationId: value.activationId, activationEpoch: value.activationEpoch,
    sessionGeneration: value.sessionGeneration, catalogRevision: value.catalogRevision, endpointReference: value.endpoint.value,
    state: member(states, value.state), faultCode: value.faultCode };
}
function checkCursor(value: { revision: number; sequence: number }) {
  if (!value || !exactResourceInteger(value, "revision", value.revision) ||
      !exactResourceInteger(value, "sequence", value.sequence)) throw invalid();
}
function open(view: Surface, scope: string | null, operation: string, args: unknown, signal: AbortSignal): UiCall {
  signal.throwIfAborted();
  const message = { operation, scope, arguments: args, ...(operation === "rpc.profile" ? { content: true } : {}) };
  return view.services.open(JSON.stringify(message), signal);
}
export async function request<T = unknown>(view: Surface, scope: string | null, operation: string, args: unknown,
  signal: AbortSignal): Promise<T> {
  const call = open(view, scope, operation, args, signal);
  try { return read<T>(await call.first, "value", signal); }
  finally { call.cancel(); }
}
async function* stream<T>(view: Surface, scope: string | null, operation: string, args: unknown,
  signal: AbortSignal): AsyncIterable<T> {
  const call = open(view, scope, operation, args, signal);
  try {
    for (let reply = await call.first; ; reply = await call.advance()) {
      signal.throwIfAborted();
      if (reply.kind === "end" && reply.body === "") return;
      yield read<T>(reply, "item", signal);
      signal.throwIfAborted();
    }
  } finally { call.cancel(); }
}
function options(call?: RpcCallOptions) {
  return call?.deadline ? { deadlineUtc: formatUtcTimestamp(call.deadline) } : null;
}
// Web JSON omits trailing fractional zeroes. Reuse the SDK calendar check
// before converting to the millisecond precision of a JavaScript deadline.
export function deadlineUtc(value: string): Date {
  const parts = typeof value === "string" && /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(?:Z|\+00:00)$/u.exec(value);
  return new Date(parts ? parseUtcTimestamp(`${parts[1]}.${(parts[2] ?? "").padEnd(7, "0")}Z`) : NaN);
}
function operations(view: Surface, scope: string | null, signal: AbortSignal): ApiTransport {
  const link = (call?: RpcCallOptions) => call?.signal ? AbortSignal.any([signal, call.signal]) : signal;
  return {
    signal,
    async discover(contractId, call): Promise<RpcCatalogSnapshot> {
      const result = await request<Omit<RpcCatalogSnapshot, "providers"> & { providers: Provider[] }>(
        view, scope, "rpc.discover", { contractId }, link(call));
      checkCursor(result);
      if (typeof result.resetRequired !== "boolean" || !Array.isArray(result.providers) || result.providers.length > 4096)
        throw invalid();
      return { revision: result.revision, sequence: result.sequence, resetRequired: result.resetRequired,
        providers: result.providers.map(provider) };
    },
    async getProvider(value, call) {
      const result = await request<Provider | null>(view, scope, "rpc.provider", { endpoint: { value } }, link(call));
      return result === null ? null : provider(result);
    },
    async *watch(afterRevision, afterSequence, call): AsyncIterable<RpcCatalogEvent> {
      type Change = { revision: number; sequence: number; kind: number; provider: Provider | null };
      for await (const event of stream<Change>(view, scope, "rpc.watch", { afterRevision, afterSequence }, link(call))) {
        checkCursor(event);
        yield { revision: event.revision, sequence: event.sequence, kind: member(events, event.kind),
          provider: event.provider === null ? null : provider(event.provider) };
      }
    },
    invoke<T extends JsonValue, R extends JsonValue>(value: string, serviceId: string, methodId: string, body: T, call?: RpcCallOptions) {
      return request<R>(view, scope, "rpc.invoke",
        { endpoint: { value }, serviceId, methodId, request: body, options: options(call) }, link(call));
    },
    subscribe<T extends JsonValue, R extends JsonValue>(value: string, serviceId: string, methodId: string, body: T, call?: RpcCallOptions) {
      return stream<R>(view, scope, "rpc.subscribe",
        { endpoint: { value }, serviceId, methodId, request: body, options: options(call) }, link(call));
    },
  };
}

/** @internal The Host owns the view identity and all access checks. */
export function createUiTransport(view: Surface): ApiTransport {
  let capacity: Promise<number> | undefined;
  const contentLimit = () => capacity ??= request<{ maximumContentReferenceBytes: number }>(
    view, null, "rpc.profile", null, view.signal).then(result => {
    const limit = result?.maximumContentReferenceBytes;
    if (!result || !exactResourceInteger(result, "maximumContentReferenceBytes", limit) || limit > 32 * 1024 * 1024)
      throw invalid();
    return limit;
  }).catch(error => { capacity = undefined; throw error; });
  async function acquire(call?: RpcCallOptions, receiverOwned = false): Promise<Scope> {
    const opened = await request<{ id: string; deadlineUtc: string }>(view, null, "rpc.scope",
      { options: options(call), receiverOwned }, view.signal);
    const id = opened?.id;
    if (!id || typeof id !== "string" || id.length > 256) throw invalid();
    const stop = new AbortController();
    const signal = AbortSignal.any([view.signal, stop.signal, ...(call?.signal ? [call.signal] : [])]);
    let closing: Promise<void> | undefined;
    const close = () => closing ??= Promise.resolve().then(async () => {
      stop.abort();
      if (!view.signal.aborted && await request(view, id, "rpc.close", null, view.signal) !== true) throw invalid();
    });
    const deadline = deadlineUtc(opened.deadlineUtc);
    if (!Number.isFinite(deadline.getTime())) {
      await close();
      throw invalid();
    }
    return { ...operations(view, id, signal), close, deadline,
      content: uiContent(signal, contentLimit, (operation, args, token) => open(view, id, operation, args, token)) };
  }
  return {
    ...operations(view, null, view.signal),
    async createCallScope(call, receiverOwned) {
      const signal = call?.signal ?? view.signal;
      signal.throwIfAborted();
      // Collect a late scope ID after cancellation so a receiver-owned
      // observation cannot outlive its owner for the rest of the session.
      const pending = acquire(call, receiverOwned);
      try { return await waitForResource(pending, signal); }
      catch (error) {
        void pending.then(scope => scope.close()).catch(() => {});
        throw error;
      }
    },
  };
}
