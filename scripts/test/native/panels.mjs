// Maintainer check. Run after the Node-free authoring process has exited.
// Exercise the actual compiler outputs and then mount the shipped JS bundle.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import test from "node:test";
import { setImmediate } from "node:timers/promises";
import { createPanel } from "../../../languages/typescript/node/native/wasm.mjs";

const [root, expected] = process.argv.slice(2);
async function verified(file, hash) {
  const bytes = await readFile(resolve(root, file));
  assert.equal(createHash("sha256").update(bytes).digest("hex"), hash, file);
  return bytes;
}
const receipt = JSON.parse(await verified("starters.json", expected));
const languages = ["rust", "c", "cpp"];
for (const language of languages) {
  const { files, sha256, scalars } = receipt.projects[language];
  await verified(`${language}/example.copper.1.0.0.sunderpkg`, sha256);
  assert.deepEqual(Object.keys(files).sort(), ["bindings.json", "panel.wasm", "view.css", "view.mjs"]);
  const assets = Object.fromEntries(await Promise.all(Object.entries(files).map(async ([name, hash]) =>
    [name, await verified(`${language}/${name}`, hash)])));
  const metadata = JSON.parse(assets["bindings.json"]);
  const bytes = assets["panel.wasm"];
  const bundle = await import(`data:text/javascript;base64,${assets["view.mjs"].toString("base64")}`);

  test(`${language}: typed scalar callback and explicit method selection`, async () => {
    const methods = JSON.parse(await verified(`${language}/scalar-bindings.json`, scalars.files["bindings.json"])).methods;
    assert.deepEqual(methods.map(m => [m.identity.contractId, m.service, m.name]), [["example.copper.time", "time", "score"]]);
    let result = -4;
    const calls = [];
    const wasm = await verified(`${language}/scalar-panel.wasm`, scalars.files["panel.wasm"]);
    const bridge = await createPanel(wasm, methods, (method, request) => {
      assert.equal(method, methods[0]);
      calls.push({ ...request });
      return result;
    }, new AbortController().signal);
    try {
      assert.equal(await bridge.send("🌻\0a"), "OK");
      assert.deepEqual(calls, [{ label: "🌻\0a", itemCount: -4, ratio: 0.5, enabled: true }]);
      await assert.rejects(bridge.send("🌻".repeat(4)), /Request rejected/);
      assert.equal(calls.length, 1);
      for (result of [-5, 5, 0.5, NaN, true, "0"])
        await assert.rejects(bridge.send(""), /Panel request failed/);
      assert.equal(calls.length, 7);
    } finally { bridge.dispose(); }
  });

  test(`${language}: compiled fields, scalar bounds, single completion and retirement`, { timeout: 5000 }, async t => {
    const module = await WebAssembly.compile(bytes);
    assert.deepEqual(WebAssembly.Module.imports(module).map(({ module, name, kind }) => `${module}.${name}:${kind}`).sort(),
      ["sunder.display:function", "sunder.field:function", "sunder.submit:function"]);
    const completions = [];
    // Observe the arguments entering the real module, including error and
    // cancellation callbacks whose displayed text is deliberately discarded.
    const instantiate = WebAssembly.instantiate;
    t.mock.method(WebAssembly, "instantiate", async (...args) => {
      const { instance } = await instantiate(...args);
      const { memory, sunder_complete: complete } = instance.exports;
      assert.equal(memory.buffer.byteLength, 131072);
      assert.throws(() => memory.grow(1), RangeError);
      return { instance: { exports: { ...instance.exports, sunder_complete(...values) {
        completions.push(values.slice(0, 3));
        return complete(...values);
      } } } };
    });
    const stop = new AbortController();
    const sent = [];
    let reply;
    const bridge = await createPanel(bytes, metadata.methods, (method, args) => {
      assert.equal(method, metadata.methods[0]);
      assert.deepEqual(Object.keys(args), ["name"]);
      sent.push(args.name);
      return reply;
    }, stop.signal);
    assert.deepEqual([bridge.labels.heading, bridge.labels.placeholder, bridge.labels.action(false), bridge.labels.action(true)],
      ["Worker reply", "Sunder App", "Say hello", "Sending…"]);
    for (const name of ["\ufeffAda", "a\0b", "🌻".repeat(256)]) {
      reply = `\ufeffHello: ${name}`;
      assert.equal(await bridge.send(name), reply);
      assert.equal(sent.at(-1), name);
    }
    for (const name of ["", "🌻".repeat(257), "\ud800", "x".repeat(32769)])
      await assert.rejects(bridge.send(name));
    assert.equal(sent.length, 3);
    assert.deepEqual(completions, [[1, 0, 0], [2, 0, 0], [3, 0, 0]]);
    for (reply of [false, null, {}, "", "🌻".repeat(1025), "\udc00"])
      await assert.rejects(bridge.send("invalid"), /Panel request failed/);
    reply = Promise.reject(new Error("private diagnostic"));
    await assert.rejects(bridge.send("failure"), /Panel request failed/);
    reply = "🌻".repeat(1024);
    assert.equal(await bridge.send("retry"), reply);
    const late = Promise.withResolvers();
    reply = late.promise;
    const pending = bridge.send("disposal");
    await assert.rejects(bridge.send("duplicate"), /unavailable/);
    assert.equal(sent.at(-1), "disposal");
    stop.abort();
    await assert.rejects(pending, /Panel request failed/);
    bridge.dispose();
    late.resolve("late");
    await setImmediate();
    await assert.rejects(bridge.send("retired"), /unavailable/);
    assert.deepEqual(completions.map(row => row[2]), [0, 0, 0, 3, 3, 3, 3, 3, 3, 1, 0, 2]);
    assert.equal(new Set(completions.map(row => row[0])).size, sent.length);
    assert.equal(sent.length, completions.length);
  });

  test(`${language}: shipped view, current provider, denial, retry and cancellation`, { timeout: 5000 }, async t => {
    const elements = new Map();
    const element = key => {
      if (!elements.has(key)) elements.set(key, { value: "", style: {}, querySelector: element,
        prepend() {}, remove() { this.removed = true; } });
      return elements.get(key);
    };
    // The full layout and input journeys run separately in the Browser.
    globalThis.document = { createElement: element };
    t.after(() => { delete globalThis.document; });
    const stop = new AbortController();
    const opened = [], released = [], calls = [], live = new Set();
    const [method] = metadata.methods;
    const provider = { ...method.identity, packageVersion: "1.0.0", providerId: "example.copper.greetings.provider",
      endpoint: { value: "endpoint" }, activationId: "a".repeat(32), activationEpoch: 1, sessionGeneration: 1,
      catalogRevision: 8, state: 0, faultCode: null };
    const value = body => ({ kind: "value", body: JSON.stringify(body) });
    const retired = { kind: "failed", body: "" };
    let mode = "ok", watching = false;
    function answer({ operation, arguments: args, scope }, signal) {
      switch (operation) {
        case "rpc.scope": return value({ id: "local", deadlineUtc: "9999-12-31T23:59:59.9999999+00:00" });
        case "rpc.discover": return value({ revision: 8, sequence: 19, resetRequired: false, providers: [provider] });
        case "rpc.watch":
          watching = true;
          return new Promise(resolve => signal.addEventListener("abort", () => { watching = false; resolve(retired); },
            { once: true }));
        case "rpc.provider": return value(mode === "stale" ? { ...provider, activationId: "b".repeat(32) } : provider);
        case "rpc.close": return value(true);
        case "rpc.invoke":
          calls.push({ scope, ...args });
          if (mode === "hold") return new Promise(resolve =>
            signal.addEventListener("abort", () => resolve(retired), { once: true }));
          if (mode === "deny") return { kind: "error", body: JSON.stringify({ error: {
            kind: 1, code: "rpc.permission-denied", message: "private diagnostic", dispatchState: 1, retrySafety: 1,
          } }) };
          return value(`Hello from ${metadata.name}: ${args.request.name}`);
        default: throw new Error(`Unexpected operation ${operation}`);
      }
    }
    const view = {
      viewId: "example.copper.main", signal: stop.signal, theme: "dark",
      root: { replaceChildren(node) { assert.equal(node, element("main")); } },
      asset(name) { opened.push(name); return new Blob([assets[name]]); },
      release(name) { released.push(name); },
      services: { open(body, signal) {
        const request = JSON.parse(body);
        live.add(request);
        return { first: Promise.resolve(answer(request, signal)), cancel() { live.delete(request); } };
      } },
    };
    const mounted = await bundle.mount(view);
    const input = element("input"), button = element("button"), output = element("output");
    await setImmediate();
    assert.deepEqual(opened.sort(), ["bindings.json", "panel.wasm", "view.css"]);
    assert.deepEqual(released.sort(), opened);
    assert.equal(output.textContent, "Hello from Copper & Ink: Sunder App");
    assert.equal(watching, true);
    assert.deepEqual(calls, [{ scope: "local", endpoint: { value: "endpoint" }, serviceId: "greetings",
      methodId: "greet", request: { name: "Sunder App" }, options: null }]);
    mounted.theme("light");
    assert.equal(element("main").style.colorScheme, "light");
    input.value = "🌻".repeat(257);
    await button.onclick();
    assert.match(output.textContent, /256/);
    assert.equal(calls.length, 1);
    input.value = "\u0085Ada  🌻\u0085";
    mode = "deny";
    await button.onclick();
    assert.equal(calls.length, 2);
    assert.equal(calls.at(-1).request.name, "Ada  🌻");
    assert.match(output.textContent, /permissions/);
    assert.doesNotMatch(output.textContent, /private/);
    mode = "ok";
    await button.onclick();
    assert.equal(output.textContent, "Hello from Copper & Ink: Ada  🌻");
    mode = "stale";
    await button.onclick();
    assert.match(output.textContent, /permissions/);
    assert.equal(calls.length, 3);
    mode = "hold";
    provider.activationId = "c".repeat(32);
    const pending = button.onclick();
    await setImmediate();
    assert.equal(calls.length, 4);
    assert.equal(button.disabled, true);
    stop.abort();
    await mounted.dispose();
    await pending;
    assert.equal(live.size, 0);
    assert.equal(watching, false);
    assert.equal(element("main").removed, true);
    await button.onclick();
    assert.equal(calls.length, 4);
  });
}
