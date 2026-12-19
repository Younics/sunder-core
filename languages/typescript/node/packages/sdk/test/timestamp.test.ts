import assert from "node:assert/strict";
import test from "node:test";
import {
  formatUtcTimestamp,
  getSunder,
  type BrowserCallOptions,
  type BrowserJsonValue,
  type SunderBrowserApi,
} from "../src/browser";

test("UTC formatter emits exactly seven fractional digits", () => {
  assert.equal(formatUtcTimestamp(new Date("2026-08-01T12:34:56.789Z")), "2026-08-01T12:34:56.7890000Z");
  assert.throws(() => formatUtcTimestamp(new Date(Number.NaN)), /valid Date/u);
  assert.throws(() => formatUtcTimestamp(new Date("0000-01-01T00:00:00Z")), /year/u);
});

test("all advertised browser calls use the host round-trip deadline shape", async () => {
  const received = new Map<string, BrowserCallOptions | undefined>();
  const candidate: SunderBrowserApi = {
    version: 1,
    protocol: "sunder.bridge.v1",
    signal: new AbortController().signal,
    resourceProfile: {
      reportedByRuntime: true,
      runtimeInstanceId: "11111111-1111-1111-1111-111111111111",
      effectiveProfileHash: "0".repeat(64),
      effectivePolicy: {
        rpcValueBytes: 8 * 1024 * 1024,
        valueDepth: 64,
        valueNodes: 100_000,
        objectMembers: 4_096,
        inlineDecodedBytes: 8 * 1024 * 1024,
        contentReferenceBytes: 512 * 1024 * 1024,
      },
    },
    rpc: {
      discover: async (_contractId, options) => {
        received.set("discover", options);
        return { revision: 0, sequence: 0, providers: [], resetRequired: false };
      },
      watch: (_afterRevision, _afterSequence, options) => {
        received.set("watch", options);
        return emptyStream();
      },
      invoke: async <TRequest extends BrowserJsonValue, TResponse extends BrowserJsonValue>(
        _providerHandle: string,
        _serviceId: string,
        _methodId: string,
        _request: TRequest,
        options?: BrowserCallOptions,
      ): Promise<TResponse> => {
        received.set("invoke", options);
        return null as TResponse;
      },
      subscribe: <TRequest extends BrowserJsonValue, TEvent extends BrowserJsonValue>(
        _providerHandle: string,
        _serviceId: string,
        _methodId: string,
        _request: TRequest,
        options?: BrowserCallOptions,
      ) => {
        received.set("subscribe", options);
        return emptyStream<TEvent>();
      },
    },
    systemPermissions: {
      check: async (target, options) => {
        received.set("check", options);
        return { target: { ...target, owner: target.owner ?? "supervisor" }, status: "unknown", setupAcknowledged: true, canOpenSettings: true };
      },
      request: async (targets, options) => {
        received.set("request", options);
        assert.equal(options?.afterAccessDenied, true);
        assert.deepEqual(targets, [{ permission: "appManagement" }]);
        return [];
      },
      openSettings: async (_target, options) => {
        received.set("openSettings", options);
        return false;
      },
    },
    openExternal: async (_url, options) => {
      received.set("openExternal", options);
      return { opened: true };
    },
    getNavigationState: async (options) => {
      received.set("getNavigationState", options);
      return { route: "/" };
    },
    navigate: async (_route, options) => {
      received.set("navigate", options);
      return { accepted: true };
    },
  };
  Object.defineProperty(globalThis, "sunder", { configurable: true, value: candidate });
  try {
    const options = { deadline: new Date("2026-08-01T12:34:56.789Z") };
    const api = getSunder();
    assert.equal(api.resourceProfile, candidate.resourceProfile);
    await api.rpc.discover("contract", options);
    api.rpc.watch(0, 0, options);
    await api.rpc.invoke("provider", "service", "method", null, options);
    api.rpc.subscribe("provider", "service", "method", null, options);
    const permissions = api.systemPermissions!;
    assert.ok(Object.isFrozen(permissions));
    assert.equal((await permissions.check({ permission: "appManagement" }, options)).status, "unknown");
    await permissions.request([{ permission: "appManagement" }], { ...options, afterAccessDenied: true });
    assert.equal(await permissions.openSettings({ permission: "camera", owner: "desktop" }, options), false);
    await api.openExternal("https://example.test", options);
    await api.getNavigationState(options);
    await api.navigate("/next", options);
    assert.deepEqual([...received.keys()], [
      "discover",
      "watch",
      "invoke",
      "subscribe",
      "check",
      "request",
      "openSettings",
      "openExternal",
      "getNavigationState",
      "navigate",
    ]);
    for (const receivedOptions of received.values()) {
      assert.equal(receivedOptions?.deadline?.toISOString(), "2026-08-01T12:34:56.7890000Z");
    }
  } finally {
    delete (globalThis as typeof globalThis & { sunder?: SunderBrowserApi }).sunder;
  }
});

test("browser bridge rejects an unknown version without fallback", () => {
  Object.defineProperty(globalThis, "sunder", { configurable: true, value: { version: 99 } });
  try {
    assert.throws(() => getSunder(), /browser bridge is not available/u);
  } finally {
    delete (globalThis as typeof globalThis & { sunder?: SunderBrowserApi }).sunder;
  }
});

async function* emptyStream<T>(): AsyncIterable<T> {
  await Promise.resolve();
}
