import assert from "node:assert/strict";
import test from "node:test";
import { createApiToken } from "../src/api";
import { createUiContext, RpcError, runUiCallback, uiSettings, type UiCall, type UiReply, type UiServices } from "../src/ui";
import { createUiTransport } from "../src/ui-transport";
import type { RpcContentReference } from "../src/types";
import { provider, until } from "./service-binding-fixture";

type Message = { operation: string; scope: string | null; arguments: unknown; content?: boolean };
type Answer = UiReply | Promise<UiReply>;
const value = (body: unknown): UiReply => ({ kind: "value", body: JSON.stringify(body) });
const item = (body: unknown): UiReply => ({ kind: "item", body: JSON.stringify(body) });
const end: UiReply = { kind: "end", body: "" };
const failed: UiReply = { kind: "failed", body: "" };
const invalid = (error: unknown) => error instanceof RpcError && error.error.code === "rpc.ui.invalid-response"
  && error.error.retrySafety === "unsafe" && error.error.dispatchState === "possibly-dispatched";
const scope = { id: "host-scope", deadlineUtc: "9999-12-31T23:59:59.9999999+00:00" };

function fixture(answer: (request: Message, signal: AbortSignal) => Answer, next?: (request: Message, supply?: string) => Answer) {
  const stop = new AbortController();
  const messages: Message[] = [], cancelled: Message[] = [];
  const services: UiServices = {
    open(body, signal): UiCall {
      assert.ok(signal && !signal.aborted);
      const request: Message = JSON.parse(body);
      messages.push(request);
      let done = false;
      const wait = (reply: Answer) => Promise.resolve(reply).then(result => {
        done = result.kind !== "item";
        return result;
      });
      return {
        first: wait(answer(request, signal)),
        advance: () => wait(next!(request)),
        supply: bytes => wait(next!(request, bytes)),
        cancel() { if (!done) cancelled.push(request); done = true; },
      };
    },
  };
  const view = { signal: stop.signal, services };
  return { view, stop, messages, cancelled, transport: createUiTransport(view) };
}

test("UI settings have no caller or scope authority, distinguish defaults and require acknowledgement", async () => {
  const { view, stop, messages } = fixture(request => {
    switch (request.operation) {
      case "settings.get": return value("default");
      case "settings.stored": return value(null);
      case "settings.set": return value(true);
      case "settings.delete": return value(false);
      default: assert.fail();
    }
  });
  const settings = uiSettings(view);
  assert.equal(await settings.get("label"), "default");
  assert.equal(await settings.stored("label"), null);
  await settings.set("label", "mine");
  await assert.rejects(settings.delete("label"), /not confirmed/);
  assert.deepEqual(messages, ["get", "stored", "set", "delete"].map(operation => ({
    operation: "settings." + operation, scope: null, arguments: operation === "set" ? { key: "label", value: "mine" } : { key: "label" },
  })));
  stop.abort();
  await assert.rejects(settings.get("label"), { name: "AbortError" });
  assert.equal(messages.length, 4);
});

test("Desktop callbacks use an opaque ticket, reject substituted destinations and cancel an interrupted flow", async () => {
  const callbackSessionId = "ab".repeat(16);
  const launchUri = "sunder-callback:" + callbackSessionId;
  const session = { packageId: "example.login", callbackHandlerId: "test", state: 0, callbackSessionId, launchUri,
    expiresAtUtc: "2099-01-01T00:00:00+00:00" };
  const stop = new AbortController();
  let mode = "complete";
  const { view, messages } = fixture(request => {
    switch (request.operation) {
      case "callbacks.start": return value(mode === "substitute" ? { ...session, launchUri: "https://example.test/" } : session);
      case "callbacks.launch": return value(true);
      case "callbacks.status":
        if (mode === "cancel") stop.abort();
        return value({ ...session, state: 1, launchUri: null });
      case "callbacks.cancel": return value(true);
      default: assert.fail();
    }
  });
  const settings = { ...view, localDesktop: true, viewId: "example.login.settings" };
  await assert.rejects(runUiCallback({ ...settings, localDesktop: false }, "test"), /Desktop/);
  await assert.rejects(runUiCallback({ ...settings, viewId: "example.login.main" }, "test"), /Desktop/);
  assert.equal(await runUiCallback(settings, "test", { account: "example" }), "completed");
  assert.deepEqual(messages.splice(0), [
    { operation: "callbacks.start", scope: null, arguments: { callbackHandlerId: "test", parameters: { account: "example" } } },
    { operation: "callbacks.launch", scope: null, arguments: { launchUri } },
    { operation: "callbacks.status", scope: null, arguments: { callbackSessionId } },
  ]);
  mode = "substitute";
  await assert.rejects(runUiCallback(settings, "test"), invalid);
  assert.deepEqual(messages.splice(0).map(m => m.operation), ["callbacks.start", "callbacks.cancel"]);
  mode = "cancel";
  await assert.rejects(runUiCallback(settings, "test", null, stop.signal), { name: "AbortError" });
  assert.deepEqual(messages.map(m => m.operation), ["callbacks.start", "callbacks.launch", "callbacks.status", "callbacks.cancel"]);
  assert.deepEqual(messages.at(-1)?.arguments, { callbackSessionId });
});

test("UI scopes keep Host deadlines, cancel without waiting for a late ID, and close that ID once", async () => {
  let resolve!: (reply: UiReply) => void;
  const opened = new Promise<UiReply>(done => { resolve = done; });
  const { transport, messages } = fixture(request => request.operation === "rpc.close" ? value(true) : opened);
  const cancellation = new AbortController();
  const deadline = new Date("2031-02-10T00:00:00.123Z");
  const pending = transport.createCallScope!({ signal: cancellation.signal, deadline });
  cancellation.abort();
  await assert.rejects(pending, { name: "AbortError" });
  assert.deepEqual(messages, [{ operation: "rpc.scope", scope: null,
    arguments: { options: { deadlineUtc: "2031-02-10T00:00:00.1230000Z" }, receiverOwned: false } }]);
  resolve(value(scope));
  await until(() => messages.length === 2);
  assert.deepEqual(messages[1], { operation: "rpc.close", scope: scope.id, arguments: null });
  const active = await transport.createCallScope!(undefined, true);
  assert.equal(active.deadline?.toISOString(), "9999-12-31T23:59:59.999Z");
  assert.deepEqual(messages[2]?.arguments, { options: null, receiverOwned: true });
  await Promise.all([active.close(), active.close()]);
  assert.equal(messages.length, 4);
  await assert.rejects(active.discover("example.service"), { name: "AbortError" });
});

test("UI shuts down malformed scopes and preserves a Host-clamped UTC deadline", async () => {
  let deadlineUtc = "2032-02-29T04:05:06.1+00:00";
  const { transport, messages } = fixture(request =>
    request.operation === "rpc.close" ? value(true) : value({ ...scope, deadlineUtc }));
  const active = await transport.createCallScope!();
  assert.equal(active.deadline?.toISOString(), "2032-02-29T04:05:06.100Z");
  await active.close();
  for (deadlineUtc of ["2031-02-29T00:00:00Z", "00:00", "2031-01-02T03:04:05+03:00"]) {
    await assert.rejects(transport.createCallScope!(), invalid);
    assert.equal(messages.at(-1)?.operation, "rpc.close");
  }
  assert.equal(messages.length, 8);
});

test("UI broker enums, endpoint identity and exact catalog cursors survive conversion", async () => {
  const { endpointReference, ...fields } = provider;
  const wire = { ...fields, state: 0, faultCode: null, endpoint: { value: endpointReference }, providerHandle: "ignore" };
  const snapshot = { providers: [wire], revision: 8, sequence: 19, resetRequired: false };
  let reply = value(snapshot);
  const { transport, messages } = fixture(() => reply, () => end);
  assert.deepEqual(await transport.discover("example.service"), { ...snapshot, providers: [{ ...provider, faultCode: null }] });
  reply = item({ revision: 9, sequence: 20, kind: 3, provider: { ...wire, state: 1 } });
  const watch = transport.watch!(8, 19)[Symbol.asyncIterator]();
  assert.deepEqual((await watch.next()).value, { revision: 9, sequence: 20, kind: "deactivated",
    provider: { ...provider, state: "inactive", faultCode: null } });
  assert.equal((await watch.next()).done, true);
  assert.deepEqual(messages[1]?.arguments, { afterRevision: 8, afterSequence: 19 });
  reply = value(null);
  assert.equal(await transport.getProvider!("retired"), null);
  assert.deepEqual(messages[2]?.arguments, { endpoint: { value: "retired" } });
  for (const bad of [value({ ...wire, state: -1 }), value({ ...wire, endpoint: "forged" }),
    { ...value(wire), body: JSON.stringify(wire).replace('"activationEpoch":1', '"activationEpoch":1.00000000000000001') }]) {
    reply = bad;
    await assert.rejects(transport.getProvider!("endpoint"), invalid);
  }
  reply = { ...value(snapshot), body: JSON.stringify(snapshot).replace('"sequence":19', '"sequence":19.0000000000000001') };
  await assert.rejects(transport.discover("example.service"), invalid);
});

test("UI generated owners retire stale bindings and suppress unsafe retries after dispatch", async () => {
  const { endpointReference, ...fields } = provider;
  const wire = { ...fields, endpoint: { value: endpointReference }, state: 0, faultCode: null };
  let active = true;
  let observed = false;
  const { view, stop, messages } = fixture((request, signal) => {
    switch (request.operation) {
      case "rpc.scope": return value(scope);
      case "rpc.close": return value(true);
      case "rpc.discover": return value({ revision: 8, sequence: 19, resetRequired: false, providers: [wire] });
      case "rpc.watch": return new Promise(resolve => {
        signal.addEventListener("abort", () => { observed = true; resolve(failed); }, { once: true });
      });
      case "rpc.provider": return value(active ? wire : null);
      case "rpc.invoke": return { kind: "error", body: JSON.stringify({ error: {
        kind: 1, code: "rpc.permission-denied", message: "Denied", dispatchState: 1, retrySafety: 1,
      } }) };
      default: assert.fail(request.operation);
    }
  });
  const token = createApiToken(provider.packageId, owner => () => owner.unary(provider, (transport, target, options) =>
    transport.invoke(target, "example", "send", { text: "once" }, options)), "current");
  const owner = createUiContext(token, view);
  assert.equal(messages.length, 0);
  assert.throws(() => owner.api(createApiToken(provider.packageId, () => ({}), "stale")), /stale/);
  try {
    const send = owner.api(token);
    await assert.rejects(send(), error => {
      assert.ok(error instanceof RpcError);
      assert.deepEqual(error.error, { kind: "permission-denied", code: "rpc.permission-denied", message: "Denied",
        dispatchState: "possibly-dispatched", retrySafety: "unsafe" });
      return true;
    });
    active = false;
    await assert.rejects(send(), error => error instanceof RpcError && error.isBindingRetired);
    assert.deepEqual(messages.filter(row => row.operation === "rpc.invoke"), [{ operation: "rpc.invoke", scope: scope.id,
      arguments: { endpoint: { value: endpointReference }, serviceId: "example", methodId: "send", request: { text: "once" }, options: null } }]);
    assert.equal(messages.filter(row => row.operation === "rpc.close").length, 2);
    stop.abort();
    await assert.rejects(send(), { name: "AbortError" });
  } finally { await owner.disposeAsync(); }
  assert.ok(observed);
});

const bound = { id: "rpc-content-1", length: 3, sha256: "c".repeat(64), mediaType: "text/plain", fileName: "letter.txt" };
const reference: RpcContentReference = { ...bound, repeatability: "single-use", expiresAtUtc: "2031-01-02T03:04:05.1234567Z" };
const registration = { ...bound, repeatability: 0, expiresAtUtc: "2031-01-02T03:04:05.1234567+00:00" };
const options = { fileName: bound.fileName, mediaType: bound.mediaType, length: 3 };
async function* bytes() { yield new Uint8Array(); yield new Uint8Array([0, 1, 255]); }

test("UI content is pulled by credit, admitted before iteration and released on early return", async () => {
  const supplied: string[] = [];
  let reads = 0;
  const { transport, messages, cancelled } = fixture(request => {
    switch (request.operation) {
      case "rpc.scope": return value(scope);
      case "rpc.profile": return value({ maximumContentReferenceBytes: 3 });
      case "rpc.content.write": return item(2);
      case "rpc.content.read": reads++; return item("AAE=");
      case "rpc.close": return value(true);
      default: assert.fail();
    }
  }, (request, data) => {
    if (request.operation === "rpc.content.write") {
      supplied.push(data!);
      return data ? item(1) : value(registration);
    }
    return ++reads === 2 ? item("/w==") : end;
  });
  const active = await transport.createCallScope!();
  assert.equal(messages.length, 1);
  const content = active.content!;
  assert.deepEqual(await content.register("endpoint", bytes(), options), reference);
  assert.deepEqual(supplied, ["AAE=", "/w==", ""]);
  assert.deepEqual(messages[1], { operation: "rpc.profile", scope: null, arguments: null, content: true });
  assert.deepEqual(messages[2], { operation: "rpc.content.write", scope: scope.id,
    arguments: { endpoint: { value: "endpoint" }, options: { ...options, expiresAtUtc: null, repeatability: 0, maximumUses: 1 } } });
  const admitted = await content.open(reference);
  assert.equal(reads, 1);
  assert.deepEqual(messages[3], { operation: "rpc.content.read", scope: scope.id, arguments: { reference: { ...reference, repeatability: 0 } } });
  const received = [];
  for await (const part of admitted.stream) received.push(...part);
  assert.deepEqual(received, [0, 1, 255]);
  assert.equal(reads, 3);
  const early = await content.open({ ...reference, repeatability: "repeatable" });
  for await (const first of early.stream) { assert.deepEqual([...first], [0, 1]); break; }
  await early.discard();
  assert.equal(reads, 4);
  assert.equal(cancelled.length, 1);
  assert.equal(messages.filter(message => message.operation === "rpc.profile").length, 1);
  await active.close();
});

test("UI transfers reject malformed fragments, early completion and over-budget sources", async () => {
  let reply = end;
  const { transport, messages } = fixture(request => {
    if (request.operation === "rpc.scope") return value(scope);
    if (request.operation === "rpc.profile") return value({ maximumContentReferenceBytes: 3 });
    if (request.operation === "rpc.close") return value(true);
    return reply;
  }, () => value(registration));
  const active = await transport.createCallScope!();
  const content = active.content!;
  await assert.rejects(content.open({ ...reference, length: 4 }), RangeError);
  await assert.rejects(content.register("endpoint", bytes(), { ...options, length: 4 }), RangeError);
  assert.equal(messages.length, 2);
  for (const bad of [item(""), item("AQ"), item("invalid"), item("AAAAAA=="), end, value("unknown")]) {
    reply = bad;
    await assert.rejects(content.open(reference), invalid);
  }
  for (const bad of [item(0), item(20481), item(2.5), { ...item(3), body: "3.00000000000000001" },
    item(3), value(registration), failed]) {
    reply = bad;
    await assert.rejects(content.register("endpoint", bytes(), options), invalid);
  }
  reply = item(3);
  await assert.rejects(content.register("endpoint", bytes(), { ...options, length: 2 }), RangeError);
  await active.close();
});

test("UI zero-byte content needs an EOF in both directions and keeps the Host's normalized metadata", async () => {
  let ticket = value({ ...registration, length: 0, fileName: "content.bin", expiresAtUtc: "2031-01-02T03:04:05+00:00" });
  const { transport } = fixture(request => {
    switch (request.operation) {
      case "rpc.scope": return value(scope);
      case "rpc.profile": return value({ maximumContentReferenceBytes: 32 * 1024 * 1024 });
      case "rpc.content.write": return item(1);
      case "rpc.content.read": return end;
      case "rpc.close": return value(true);
      default: assert.fail();
    }
  }, (_, data) => { assert.equal(data, ""); return ticket; });
  const active = await transport.createCallScope!();
  const content = active.content!;
  async function* empty() { yield new Uint8Array(); }
  const write = () => content.register("endpoint", empty(), { ...options, length: 0, fileName: "" });
  const registered = await write();
  assert.equal(registered.fileName, "content.bin");
  assert.equal(registered.expiresAtUtc, "2031-01-02T03:04:05Z");
  const read = await content.open(registered);
  assert.equal((await read.stream[Symbol.asyncIterator]().next()).done, true);
  const good = ticket;
  for (ticket of [{ ...good, body: good.body.replace('"length":0', '"length":1e-500') },
    value({ ...registration, length: 0, repeatability: 1 }), value({ ...registration, length: 0, other: true }),
    value({ ...registration, length: 0, expiresAtUtc: "2031-02-29T03:04:05Z" })])
    await assert.rejects(write(), invalid);
  await active.close();
});

test("UI cancels a credit request while the author's stream is waiting", async () => {
  let waiting = false, returned = false;
  const source: AsyncIterable<Uint8Array> = { [Symbol.asyncIterator]() {
    return { next() { waiting = true; return new Promise<IteratorResult<Uint8Array>>(() => {}); },
      async return() { returned = true; return { done: true, value: undefined }; } };
  } };
  const { transport, cancelled } = fixture(request => {
    if (request.operation === "rpc.scope") return value(scope);
    if (request.operation === "rpc.profile") return value({ maximumContentReferenceBytes: 3 });
    if (request.operation === "rpc.close") return value(true);
    return item(1);
  });
  const active = await transport.createCallScope!();
  const pending = active.content!.register("endpoint", source, options);
  await until(() => waiting);
  await active.close();
  await assert.rejects(pending, { name: "AbortError" });
  assert.ok(returned);
  assert.deepEqual(cancelled.map(row => row.operation), ["rpc.content.write"]);
});
